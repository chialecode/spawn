using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Spawn.Contracts;
using Spawn.Core;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.JobObjects;
using Windows.Win32.System.Threading;

namespace Spawn.TrainerWorker;

/// <summary>
/// Temporary pure-ASCII NTFS Directory Junction bridge used strictly as a non-ASCII path fallback when launching
/// a sandboxed <c>.ct</c>/<c>.cetrainer</c> via Cheat Engine Mode C on volumes where 8.3 short names are disabled.
/// Keeps a <c>FILE_SHARE_READ</c>-only handle open on the junction reparse point across verification,
/// <c>CreateProcessW</c>, and the Mode C session to prevent same-user Medium-IL retarget/replace TOCTOU attacks.
/// Removal strictly verifies both <see cref="FileAttributes.ReparsePoint"/> and <c>IO_REPARSE_TAG_MOUNT_POINT</c>
/// before invoking non-recursive <c>RemoveDirectoryW</c> (never recursive delete, never touches regular directories).
/// </summary>
internal sealed partial class AsciiTablePathBridge : IDisposable
{
    private const uint FileReadAttributes = 0x00000080u;
    private const uint GenericWrite = 0x40000000u;
    private const uint FileShareRead = 0x00000001u;
    private const uint FileShareAll = 0x00000007u;
    private const uint OpenExisting = 3u;
    private const uint FileFlagBackupSemantics = 0x02000000u;
    private const uint FileFlagOpenReparsePoint = 0x00200000u;
    private const uint FsctlSetReparsePoint = 0x000900A4u;
    private const uint FsctlGetReparsePoint = 0x000900A8u;
    private const uint IoReparseTagMountPoint = 0xA0000003u;
    private const int MaximumReparseDataBufferSize = 16384;

    private string? _junctionDirectory;
    private nint _junctionLockHandle;
    private int _disposed;

    public string LaunchTablePath { get; }
    public string LaunchWorkingDirectory { get; }
    public bool UsedShortPath { get; }
    public bool UsedTemporaryJunction { get; }
    internal string? TemporaryJunctionDirectory => _junctionDirectory;
    internal bool IsJunctionLocked => Volatile.Read(ref _junctionLockHandle) != nint.Zero;

    private AsciiTablePathBridge(
        string launchTablePath,
        string launchWorkingDirectory,
        bool usedShortPath,
        bool usedTemporaryJunction,
        string? junctionDirectory,
        nint junctionLockHandle)
    {
        LaunchTablePath = launchTablePath;
        LaunchWorkingDirectory = launchWorkingDirectory;
        UsedShortPath = usedShortPath;
        UsedTemporaryJunction = usedTemporaryJunction;
        _junctionDirectory = junctionDirectory;
        _junctionLockHandle = junctionLockHandle;
    }

    public static AsciiTablePathBridge Prepare(
        string verifiedTableFullPath,
        string verifiedWorkingDirectory,
        string? junctionParentRootOverride = null,
        bool skipShortPathLookupForTest = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verifiedTableFullPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(verifiedWorkingDirectory);

        string normalizedTable = Path.GetFullPath(verifiedTableFullPath);
        string normalizedWorkDir = Path.GetFullPath(verifiedWorkingDirectory);

        if (SpawnPaths.IsPureAsciiPath(normalizedTable) && SpawnPaths.IsPureAsciiPath(normalizedWorkDir))
        {
            return new AsciiTablePathBridge(
                normalizedTable,
                normalizedWorkDir,
                usedShortPath: false,
                usedTemporaryJunction: false,
                junctionDirectory: null,
                junctionLockHandle: nint.Zero);
        }

        // 1. Prefer NTFS 8.3 short path via GetShortPathNameW (zero filesystem side effects).
        if (!skipShortPathLookupForTest)
        {
            string shortTable = TrainerSandboxJob.TryResolveShortPathIfNonAscii(normalizedTable);
            string shortWorkDir = TrainerSandboxJob.TryResolveShortPathIfNonAscii(normalizedWorkDir);
            if (SpawnPaths.IsPureAsciiPath(shortTable) && File.Exists(shortTable))
            {
                return new AsciiTablePathBridge(
                    shortTable,
                    SpawnPaths.IsPureAsciiPath(shortWorkDir) ? shortWorkDir : normalizedWorkDir,
                    usedShortPath: !string.Equals(shortTable, normalizedTable, StringComparison.OrdinalIgnoreCase),
                    usedTemporaryJunction: false,
                    junctionDirectory: null,
                    junctionLockHandle: nint.Zero);
            }
        }

        // 2. Fallback: create a locked temporary pure-ASCII NTFS Directory Junction pointing to the table's parent folder.
        string? tableDir = Path.GetDirectoryName(normalizedTable);
        string tableFileName = Path.GetFileName(normalizedTable);
        if (!string.IsNullOrWhiteSpace(tableDir)
            && !string.IsNullOrWhiteSpace(tableFileName)
            && SpawnPaths.IsPureAsciiPath(tableFileName))
        {
            string? asciiRoot = ResolvePureAsciiBridgeRoot(junctionParentRootOverride);
            if (!string.IsNullOrWhiteSpace(asciiRoot))
            {
                string junctionDir = Path.Combine(asciiRoot, $"ce-{Guid.NewGuid():N}");
                if (TryCreateLockedNtfsDirectoryJunction(junctionDir, tableDir, asciiRoot, out nint lockHandle))
                {
                    string aliasedTable = Path.Combine(junctionDir, tableFileName);
                    if (SpawnPaths.IsPureAsciiPath(aliasedTable) && File.Exists(aliasedTable))
                    {
                        string workDir = string.Equals(
                            Path.TrimEndingDirectorySeparator(normalizedWorkDir),
                            Path.TrimEndingDirectorySeparator(tableDir),
                            StringComparison.OrdinalIgnoreCase)
                            ? junctionDir
                            : TrainerSandboxJob.TryResolveShortPathIfNonAscii(normalizedWorkDir);

                        return new AsciiTablePathBridge(
                            aliasedTable,
                            workDir,
                            usedShortPath: false,
                            usedTemporaryJunction: true,
                            junctionDirectory: junctionDir,
                            junctionLockHandle: lockHandle);
                    }

                    CloseLockHandleSafe(lockHandle);
                    _ = TryDeleteMountPointOnly(junctionDir);
                }
            }
        }

        // 3. Graceful fallback to verified Unicode long path.
        return new AsciiTablePathBridge(
            normalizedTable,
            normalizedWorkDir,
            usedShortPath: false,
            usedTemporaryJunction: false,
            junctionDirectory: null,
            junctionLockHandle: nint.Zero);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Release the FILE_SHARE_READ-only junction lock handle strictly before non-recursive mount-point removal.
        nint lockHandle = Interlocked.Exchange(ref _junctionLockHandle, nint.Zero);
        CloseLockHandleSafe(lockHandle);

        string? junction = Interlocked.Exchange(ref _junctionDirectory, null);
        if (!string.IsNullOrWhiteSpace(junction))
        {
            _ = TryDeleteMountPointOnly(junction);
        }
    }

    private static string? ResolvePureAsciiBridgeRoot(string? explicitRoot)
    {
        // Strict D-17 test isolation: when an explicit override root is supplied, evaluate ONLY that root
        // and fail closed (return null) if unusable — NEVER silently fall back to global host directories.
        if (explicitRoot is not null)
        {
            return TryPreparePureAsciiRoot(explicitRoot);
        }

        string[] defaultCandidates =
        [
            Path.Combine(Path.GetTempPath(), "spawn-ce-bridge"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "spawn-ce-bridge"),
        ];

        foreach (string raw in defaultCandidates)
        {
            string? prepared = TryPreparePureAsciiRoot(raw);
            if (!string.IsNullOrWhiteSpace(prepared))
            {
                return prepared;
            }
        }

        return null;
    }

    private static string? TryPreparePureAsciiRoot(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            if (!SpawnPaths.IsPureAsciiPath(full))
            {
                return null;
            }

            Directory.CreateDirectory(full);
            if (Directory.Exists(full) && !IsReparsePointDirectory(full))
            {
                return full;
            }
        }
        catch
        {
            // Unusable bridge root.
        }

        return null;
    }

    private static bool IsReparsePointDirectory(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }

    private static void CloseLockHandleSafe(nint handle)
    {
        if (handle != nint.Zero && handle != new nint(-1))
        {
            _ = CloseHandleNative(handle);
        }
    }

    private static unsafe bool TryCreateLockedNtfsDirectoryJunction(
        string junctionDirectory,
        string targetDirectory,
        string expectedParentRoot,
        out nint lockHandle)
    {
        lockHandle = nint.Zero;
        nint handle = nint.Zero;
        bool reparsePointSet = false;
        try
        {
            string fullTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
            if (Directory.Exists(junctionDirectory))
            {
                return false;
            }

            Directory.CreateDirectory(junctionDirectory);

            // Hold GENERIC_WRITE | FILE_READ_ATTRIBUTES with FILE_SHARE_READ ONLY (denying concurrent write/delete/retarget)
            // so same-user Medium-IL processes receive ERROR_SHARING_VIOLATION (32) if they attempt to retarget or replace the junction.
            handle = CreateFileW(
                junctionDirectory,
                GenericWrite | FileReadAttributes,
                FileShareRead,
                nint.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                nint.Zero);

            if (handle == nint.Zero || handle == new nint(-1))
            {
                handle = nint.Zero;
                TryRemoveEmptyDirectory(junctionDirectory);
                return false;
            }

            string substituteName = @"\??\" + fullTarget;
            string printName = fullTarget;

            byte[] subBytes = Encoding.Unicode.GetBytes(substituteName);
            byte[] printBytes = Encoding.Unicode.GetBytes(printName);

            int reparseDataLength = 8 + subBytes.Length + 2 + printBytes.Length + 2;
            if (8 + reparseDataLength > MaximumReparseDataBufferSize)
            {
                CloseLockHandleSafe(handle);
                handle = nint.Zero;
                TryRemoveEmptyDirectory(junctionDirectory);
                return false;
            }

            byte[] buffer = new byte[8 + reparseDataLength];

            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), IoReparseTagMountPoint);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4, 2), checked((ushort)reparseDataLength));
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(8, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(10, 2), checked((ushort)subBytes.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(12, 2), checked((ushort)(subBytes.Length + 2)));
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(14, 2), checked((ushort)printBytes.Length));

            subBytes.CopyTo(buffer, 16);
            printBytes.CopyTo(buffer, 16 + subBytes.Length + 2);

            fixed (byte* pBuf = buffer)
            {
                bool ok = DeviceIoControl(
                    handle,
                    FsctlSetReparsePoint,
                    (nint)pBuf,
                    checked((uint)buffer.Length),
                    nint.Zero,
                    0,
                    out _,
                    nint.Zero);
                if (!ok)
                {
                    CloseLockHandleSafe(handle);
                    handle = nint.Zero;
                    TryRemoveEmptyDirectory(junctionDirectory);
                    return false;
                }
            }

            reparsePointSet = true;

            // Post-creation TOCTOU check: ensure parent root did not become a reparse point while creating the junction.
            if (IsReparsePointDirectory(expectedParentRoot))
            {
                CloseLockHandleSafe(handle);
                handle = nint.Zero;
                _ = TryDeleteMountPointOnly(junctionDirectory);
                return false;
            }

            // Ownership of the lock handle transfers to AsciiTablePathBridge until Dispose().
            lockHandle = handle;
            handle = nint.Zero;
            return true;
        }
        catch
        {
            CloseLockHandleSafe(handle);
            if (!reparsePointSet || !TryDeleteMountPointOnly(junctionDirectory))
            {
                TryRemoveEmptyDirectory(junctionDirectory);
            }

            return false;
        }
    }

    /// <summary>
    /// Strict SPAWN redline: verifies BOTH <see cref="FileAttributes.ReparsePoint"/> AND
    /// <c>IO_REPARSE_TAG_MOUNT_POINT</c> before invoking non-recursive <c>RemoveDirectoryW</c>.
    /// Refuses to delete regular directories or non-junction symlinks.
    /// </summary>
    internal static unsafe bool TryDeleteMountPointOnly(string junctionDirectory)
    {
        if (string.IsNullOrWhiteSpace(junctionDirectory))
        {
            return false;
        }

        try
        {
            if (!Directory.Exists(junctionDirectory))
            {
                return false;
            }

            FileAttributes attrs = File.GetAttributes(junctionDirectory);
            if ((attrs & FileAttributes.Directory) == 0 || (attrs & FileAttributes.ReparsePoint) == 0)
            {
                return false;
            }

            if (!IsMountPointReparseTag(junctionDirectory))
            {
                return false;
            }

            return RemoveDirectoryW(junctionDirectory);
        }
        catch
        {
            return false;
        }
    }

    internal static unsafe bool IsMountPointReparseTag(string directoryPath)
    {
        nint handle = CreateFileW(
            directoryPath,
            FileReadAttributes,
            FileShareAll,
            nint.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            nint.Zero);

        if (handle == nint.Zero || handle == new nint(-1))
        {
            return false;
        }

        try
        {
            byte[] buffer = new byte[MaximumReparseDataBufferSize];
            fixed (byte* pBuf = buffer)
            {
                bool ok = DeviceIoControl(
                    handle,
                    FsctlGetReparsePoint,
                    nint.Zero,
                    0,
                    (nint)pBuf,
                    (uint)buffer.Length,
                    out uint returned,
                    nint.Zero);
                if (!ok || returned < 4)
                {
                    return false;
                }
            }

            uint tag = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(0, 4));
            return tag == IoReparseTagMountPoint;
        }
        finally
        {
            _ = CloseHandleNative(handle);
        }
    }

    private static void TryRemoveEmptyDirectory(string directoryPath)
    {
        try
        {
            if (Directory.Exists(directoryPath))
            {
                // RemoveDirectoryW strictly refuses to delete non-empty regular directories.
                _ = RemoveDirectoryW(directoryPath);
            }
        }
        catch
        {
            // Best-effort rollback of an empty newly created staging directory.
        }
    }

    internal static (bool Opened, int Win32Error) ProbeExternalReparseWriteOpenForTest(string junctionDirectory)
    {
        nint handle = CreateFileW(
            junctionDirectory,
            GenericWrite,
            FileShareAll,
            nint.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            nint.Zero);
        int err = Marshal.GetLastPInvokeError();
        if (handle != nint.Zero && handle != new nint(-1))
        {
            _ = CloseHandleNative(handle);
            return (true, 0);
        }

        return (false, err);
    }

    internal static (bool Removed, int Win32Error) ProbeExternalRemoveDirectoryForTest(string junctionDirectory)
    {
        bool ok = RemoveDirectoryW(junctionDirectory);
        int err = ok ? 0 : Marshal.GetLastPInvokeError();
        return (ok, err);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "RemoveDirectoryW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveDirectoryW(string lpPathName);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [LibraryImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        nint hDevice,
        uint dwIoControlCode,
        nint lpInBuffer,
        uint nInBufferSize,
        nint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        nint lpOverlapped);

    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandleNative(nint hObject);
}

/// <summary>
/// Dedicated Cheat Engine Mode C Job Object enforcing <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = ON</c>,
/// <c>BREAKAWAY_OK = OFF</c>, <c>SILENT_BREAKAWAY_OK = OFF</c>, atomic <c>PROC_THREAD_ATTRIBUTE_JOB_LIST</c>
/// process enrollment, strict single-argument quoting for the pinned <c>.ct</c>/<c>.cetrainer</c> path,
/// pure-ASCII path handling, and IOCP <c>NEW_PROCESS</c> / <c>ACTIVE_PROCESS_ZERO</c> monitoring.
/// </summary>
internal sealed class CheatEngineSandboxJob : IDisposable
{
    private const uint JobObjectMsgActiveProcessZero = 4;
    private const uint JobObjectMsgNewProcess = 6;
    private const uint JobObjectMsgExitProcess = 7;
    private const uint JobObjectMsgAbnormalExitProcess = 8;

    private const nuint ProcThreadAttributeJobList = 0x0002000D;
    private const nuint ShutdownCompletionKey = 0x53504345u; // "SPCE" sentinel
    private const uint ErrorMoreData = 234;
    private const uint Infinite = 0xFFFFFFFF;
    private const uint StillActive = 259;

    private static unsafe HANDLE InvalidHandleValue => new((void*)-1);
    private static bool IsValidHandle(HANDLE handle) => !handle.IsNull && handle != InvalidHandleValue;

    private readonly Lock _stateGate = new();
    private readonly ConcurrentDictionary<int, byte> _trackedPids = new();
    private readonly TaskCompletionSource<int?> _activeProcessZeroTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private HANDLE _jobHandle;
    private HANDLE _iocpHandle;
    private HANDLE _rootProcessHandle;
    private AsciiTablePathBridge? _asciiBridge;
    private Thread? _iocpThread;
    private int _disposed;
    private int _launched;

    public int RootProcessId { get; private set; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    public Task<int?> ActiveProcessZeroTask => _activeProcessZeroTcs.Task;
    internal string? ActiveTemporaryJunctionDirectory
    {
        get
        {
            lock (_stateGate)
            {
                return _asciiBridge?.TemporaryJunctionDirectory;
            }
        }
    }

    public event Action<int, string?>? ProcessCreated;
    public event Action<int?>? ActiveProcessZero;

    public unsafe CheatEngineSandboxJob()
    {
        _jobHandle = PInvoke.CreateJobObject(null, default(PCWSTR));
        if (!IsValidHandle(_jobHandle))
        {
            int err = Marshal.GetLastPInvokeError();
            throw new InvalidOperationException($"CreateJobObjectW failed with Win32 error {err}.");
        }

        try
        {
            JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits = default;
            limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;

            if (!PInvoke.SetInformationJobObject(
                _jobHandle,
                JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation,
                &limits,
                (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION)))
            {
                int err = Marshal.GetLastPInvokeError();
                throw new InvalidOperationException($"SetInformationJobObject(ExtendedLimitInformation) failed with Win32 error {err}.");
            }

            _iocpHandle = PInvoke.CreateIoCompletionPort(InvalidHandleValue, HANDLE.Null, 0, 1);
            if (!IsValidHandle(_iocpHandle))
            {
                int err = Marshal.GetLastPInvokeError();
                throw new InvalidOperationException($"CreateIoCompletionPort failed with Win32 error {err}.");
            }

            JOBOBJECT_ASSOCIATE_COMPLETION_PORT assoc = new()
            {
                CompletionKey = (void*)_jobHandle.Value,
                CompletionPort = _iocpHandle,
            };

            if (!PInvoke.SetInformationJobObject(
                _jobHandle,
                JOBOBJECTINFOCLASS.JobObjectAssociateCompletionPortInformation,
                &assoc,
                (uint)sizeof(JOBOBJECT_ASSOCIATE_COMPLETION_PORT)))
            {
                int err = Marshal.GetLastPInvokeError();
                throw new InvalidOperationException($"SetInformationJobObject(AssociateCompletionPort) failed with Win32 error {err}.");
            }

            _iocpThread = new Thread(IocpPumpLoop)
            {
                Name = "Spawn.CheatEngineSandboxJob.IOCP",
                IsBackground = true,
            };
            _iocpThread.Start();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public unsafe uint QueryLimitFlags()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        JOBOBJECT_EXTENDED_LIMIT_INFORMATION info = default;
        uint returned = 0;
        if (!PInvoke.QueryInformationJobObject(
            _jobHandle,
            JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation,
            &info,
            (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION),
            &returned))
        {
            int err = Marshal.GetLastPInvokeError();
            throw new InvalidOperationException($"QueryInformationJobObject(ExtendedLimitInformation) failed with Win32 error {err}.");
        }

        return (uint)info.BasicLimitInformation.LimitFlags;
    }

    public unsafe IReadOnlySet<int> QueryActiveProcessIds()
    {
        var result = new HashSet<int>();
        if (IsDisposed || _jobHandle.IsNull)
        {
            return result;
        }

        uint capacity = 64;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            nuint bytes = (nuint)(sizeof(uint) * 2) + (nuint)capacity * (nuint)sizeof(nuint);
            byte* buffer = (byte*)NativeMemory.AllocZeroed(bytes);
            try
            {
                uint returned = 0;
                bool ok = PInvoke.QueryInformationJobObject(
                    _jobHandle,
                    JOBOBJECTINFOCLASS.JobObjectBasicProcessIdList,
                    buffer,
                    checked((uint)bytes),
                    &returned);

                if (!ok)
                {
                    int err = Marshal.GetLastPInvokeError();
                    if (err == ErrorMoreData)
                    {
                        uint assigned = *(uint*)buffer;
                        capacity = Math.Max(capacity * 2, assigned + 16);
                        continue;
                    }

                    break;
                }

                uint count = *((uint*)buffer + 1);
                nuint* pids = (nuint*)(buffer + 8);
                for (uint i = 0; i < count; i++)
                {
                    if (pids[i] > 4 && pids[i] <= int.MaxValue)
                    {
                        result.Add(checked((int)pids[i]));
                    }
                }

                return result;
            }
            finally
            {
                NativeMemory.Free(buffer);
            }
        }

        foreach (int tracked in _trackedPids.Keys)
        {
            result.Add(tracked);
        }

        return result;
    }

    public unsafe SandboxLaunchResult LaunchAtomically(
        string ceExecutableFullPath,
        string pinnedTableFullPath,
        string workingDirectory,
        bool hideOriginalWindow = false,
        string? expectedTableSha256 = null,
        string? junctionParentRootOverride = null,
        bool skipShortPathLookupForTest = false)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(ceExecutableFullPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(pinnedTableFullPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        if (Interlocked.Exchange(ref _launched, 1) != 0)
        {
            return new SandboxLaunchResult(false, ErrorMessage: "CheatEngineSandboxJob already launched a root process.");
        }

        AsciiTablePathBridge bridge = AsciiTablePathBridge.Prepare(
            pinnedTableFullPath,
            workingDirectory,
            junctionParentRootOverride,
            skipShortPathLookupForTest);

        // Hold verifiedViaJunction (FileShare.Read) across CreateProcessW alongside the locked junction handle.
        FileStream? verifiedViaJunction = null;
        if (bridge.UsedTemporaryJunction && !string.IsNullOrWhiteSpace(expectedTableSha256))
        {
            verifiedViaJunction = TrainerLaunchValidator.OpenVerifiedImageLock(bridge.LaunchTablePath, expectedTableSha256);
            if (verifiedViaJunction is null)
            {
                bridge.Dispose();
                return new SandboxLaunchResult(false, ErrorMessage: "临时 ASCII 目录联接路径 SHA-256 复验未通过，已按安全闭锁原则拒绝启动。");
            }
        }

        string launchCePath = TrainerSandboxJob.TryResolveShortPathIfNonAscii(ceExecutableFullPath);
        string launchTablePath = bridge.LaunchTablePath;
        string launchWorkDir = bridge.LaunchWorkingDirectory;

        string commandLine;
        try
        {
            commandLine = CheatEngineLaunchHelper.BuildSafeCommandLine(launchCePath, launchTablePath);
        }
        catch (Exception ex)
        {
            verifiedViaJunction?.Dispose();
            bridge.Dispose();
            return new SandboxLaunchResult(false, ErrorMessage: $"构建 Cheat Engine 安全启动命令失败：{ex.Message}");
        }

        nuint attrListSize = 0;
        _ = PInvoke.InitializeProcThreadAttributeList(default, 1, 0, &attrListSize);
        if (attrListSize == 0)
        {
            verifiedViaJunction?.Dispose();
            bridge.Dispose();
            int err = Marshal.GetLastPInvokeError();
            return new SandboxLaunchResult(false, Win32ErrorCode: err, ErrorMessage: $"InitializeProcThreadAttributeList size query failed ({err}).");
        }

        void* attrListMem = NativeMemory.AllocZeroed(attrListSize);
        bool attrListInitialized = false;
        bool committedBridge = false;
        try
        {
            var attrList = new LPPROC_THREAD_ATTRIBUTE_LIST(attrListMem);
            if (!PInvoke.InitializeProcThreadAttributeList(attrList, 1, 0, &attrListSize))
            {
                int err = Marshal.GetLastPInvokeError();
                return new SandboxLaunchResult(false, Win32ErrorCode: err, ErrorMessage: $"InitializeProcThreadAttributeList failed ({err}).");
            }

            attrListInitialized = true;

            nint jobHandleValue = (nint)_jobHandle.Value;
            if (!PInvoke.UpdateProcThreadAttribute(
                attrList,
                0,
                ProcThreadAttributeJobList,
                &jobHandleValue,
                (nuint)sizeof(nint),
                null,
                null))
            {
                int err = Marshal.GetLastPInvokeError();
                return new SandboxLaunchResult(false, Win32ErrorCode: err, ErrorMessage: $"UpdateProcThreadAttribute(JOB_LIST) failed ({err}).");
            }

            STARTUPINFOEXW siEx = default;
            siEx.StartupInfo.cb = (uint)sizeof(STARTUPINFOEXW);
            siEx.lpAttributeList = attrList;
            if (hideOriginalWindow)
            {
                siEx.StartupInfo.dwFlags = STARTUPINFOW_FLAGS.STARTF_USESHOWWINDOW;
                siEx.StartupInfo.wShowWindow = 0; // SW_HIDE
            }

            char[] cmdLineBuffer = (commandLine + "\0").ToCharArray();
            PROCESS_INFORMATION pi = default;
            PROCESS_CREATION_FLAGS creationFlags =
                PROCESS_CREATION_FLAGS.EXTENDED_STARTUPINFO_PRESENT
                | PROCESS_CREATION_FLAGS.CREATE_NO_WINDOW;

            bool created;
            fixed (char* pAppName = launchCePath)
            fixed (char* pCmdLine = cmdLineBuffer)
            fixed (char* pWorkDir = launchWorkDir)
            {
                created = PInvoke.CreateProcess(
                    new PCWSTR(pAppName),
                    new PWSTR(pCmdLine),
                    null,
                    null,
                    false,
                    creationFlags,
                    null,
                    new PCWSTR(pWorkDir),
                    &siEx.StartupInfo,
                    &pi);
            }

            if (!created)
            {
                int err = Marshal.GetLastPInvokeError();
                return new SandboxLaunchResult(
                    Succeeded: false,
                    Win32ErrorCode: err,
                    ErrorMessage: $"CreateProcessW (Cheat Engine Mode C) failed with Win32 error {err}.");
            }

            _ = PInvoke.CloseHandle(pi.hThread);

            int rootPid = checked((int)pi.dwProcessId);
            lock (_stateGate)
            {
                RootProcessId = rootPid;
                _rootProcessHandle = pi.hProcess;
                _asciiBridge = bridge;
                committedBridge = true;
            }

            _trackedPids.TryAdd(rootPid, 0);
            return new SandboxLaunchResult(Succeeded: true, RootProcessId: rootPid);
        }
        finally
        {
            verifiedViaJunction?.Dispose();
            if (!committedBridge)
            {
                bridge.Dispose();
            }

            if (attrListInitialized)
            {
                PInvoke.DeleteProcThreadAttributeList(new LPPROC_THREAD_ATTRIBUTE_LIST(attrListMem));
            }

            NativeMemory.Free(attrListMem);
        }
    }

    public int SetWindowVisibility(bool visible, ITrainerWindowInterop? windowInterop = null)
    {
        if (IsDisposed)
        {
            return 0;
        }

        ITrainerWindowInterop interop = windowInterop ?? Win32TrainerWindowInterop.Instance;
        IReadOnlySet<int> pids = QueryActiveProcessIds();
        if (pids.Count == 0)
        {
            return 0;
        }

        IReadOnlyList<nint> windows = interop.EnumerateTopLevelWindowsForProcesses(pids);
        int affected = 0;
        foreach (nint hwnd in windows)
        {
            if (interop.SetWindowVisibility(hwnd, visible))
            {
                affected++;
            }
        }

        return affected;
    }

    public async Task<SandboxStopResult> StopAsync(
        int gracefulTimeoutMs,
        ITrainerWindowInterop? windowInterop = null,
        CancellationToken cancellationToken = default)
    {
        if (IsDisposed)
        {
            return new SandboxStopResult(Succeeded: true, TerminatedForcefully: false, TerminatedProcessCount: 0);
        }

        ITrainerWindowInterop interop = windowInterop ?? Win32TrainerWindowInterop.Instance;
        IReadOnlySet<int> pidsBefore = QueryActiveProcessIds();
        int initialCount = pidsBefore.Count;

        if (initialCount == 0 && _activeProcessZeroTcs.Task.IsCompleted)
        {
            Dispose();
            return new SandboxStopResult(Succeeded: true, TerminatedForcefully: false, TerminatedProcessCount: 0);
        }

        int postedWindows = 0;
        if (pidsBefore.Count > 0 && gracefulTimeoutMs > 0)
        {
            IReadOnlyList<nint> windows = interop.EnumerateTopLevelWindowsForProcesses(pidsBefore);
            foreach (nint hwnd in windows)
            {
                if (interop.PostCloseMessage(hwnd))
                {
                    postedWindows++;
                }
            }
        }

        bool exitedGracefully = false;
        if (postedWindows > 0 && gracefulTimeoutMs > 0)
        {
            try
            {
                await _activeProcessZeroTcs.Task
                    .WaitAsync(TimeSpan.FromMilliseconds(gracefulTimeoutMs), cancellationToken)
                    .ConfigureAwait(false);
                exitedGracefully = true;
            }
            catch (TimeoutException)
            {
                exitedGracefully = false;
            }
            catch (OperationCanceledException)
            {
                exitedGracefully = false;
            }
        }

        bool terminatedForcefully = false;
        if (!exitedGracefully)
        {
            IReadOnlySet<int> remainingBeforeKill = QueryActiveProcessIds();
            if (remainingBeforeKill.Count > 0 || !_activeProcessZeroTcs.Task.IsCompleted)
            {
                terminatedForcefully = true;
                initialCount = Math.Max(initialCount, remainingBeforeKill.Count);
                TerminateNow();

                try
                {
                    await _activeProcessZeroTcs.Task
                        .WaitAsync(TimeSpan.FromMilliseconds(1500), CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Proceed to CloseHandle which enforces KILL_ON_JOB_CLOSE.
                }
            }
        }

        Dispose();
        return new SandboxStopResult(
            Succeeded: true,
            TerminatedForcefully: terminatedForcefully,
            TerminatedProcessCount: initialCount);
    }

    public void TerminateNow()
    {
        lock (_stateGate)
        {
            if (IsValidHandle(_jobHandle))
            {
                _ = PInvoke.TerminateJobObject(_jobHandle, 1);
            }
        }
    }

    private unsafe void IocpPumpLoop()
    {
        while (true)
        {
            uint msgId = 0;
            nuint completionKey = 0;
            NativeOverlapped* overlapped = null;

            bool ok = PInvoke.GetQueuedCompletionStatus(
                _iocpHandle,
                &msgId,
                &completionKey,
                &overlapped,
                Infinite);

            if (!ok || completionKey == ShutdownCompletionKey)
            {
                break;
            }

            switch (msgId)
            {
                case JobObjectMsgNewProcess:
                {
                    int pid = checked((int)(nint)overlapped);
                    if (pid > 4)
                    {
                        _trackedPids.TryAdd(pid, 0);
                        string? imagePath = SafeProcessInspector.TryGetProcessExecutablePath(pid);
                        try
                        {
                            ProcessCreated?.Invoke(pid, imagePath);
                        }
                        catch
                        {
                            // Never break IOCP loop on subscriber exceptions.
                        }
                    }

                    break;
                }

                case JobObjectMsgExitProcess:
                case JobObjectMsgAbnormalExitProcess:
                {
                    int pid = checked((int)(nint)overlapped);
                    _trackedPids.TryRemove(pid, out _);
                    break;
                }

                case JobObjectMsgActiveProcessZero:
                {
                    _trackedPids.Clear();
                    int? exitCode = TryReadRootExitCode();
                    DisposeAsciiBridgeSafe();
                    if (_activeProcessZeroTcs.TrySetResult(exitCode))
                    {
                        try
                        {
                            ActiveProcessZero?.Invoke(exitCode);
                        }
                        catch
                        {
                            // Never break IOCP loop on subscriber exceptions.
                        }
                    }

                    break;
                }
            }
        }
    }

    private unsafe int? TryReadRootExitCode()
    {
        lock (_stateGate)
        {
            if (!IsValidHandle(_rootProcessHandle))
            {
                return null;
            }

            uint code = 0;
            if (PInvoke.GetExitCodeProcess(_rootProcessHandle, &code) && code != StillActive)
            {
                return unchecked((int)code);
            }

            return null;
        }
    }

    private void DisposeAsciiBridgeSafe()
    {
        AsciiTablePathBridge? bridge;
        lock (_stateGate)
        {
            bridge = _asciiBridge;
            _asciiBridge = null;
        }

        bridge?.Dispose();
    }

    public unsafe void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        HANDLE jobToClose;
        HANDLE rootToClose;
        HANDLE iocpToSignal;
        AsciiTablePathBridge? bridgeToDispose;

        lock (_stateGate)
        {
            jobToClose = _jobHandle;
            _jobHandle = HANDLE.Null;
            rootToClose = _rootProcessHandle;
            _rootProcessHandle = HANDLE.Null;
            iocpToSignal = _iocpHandle;
            bridgeToDispose = _asciiBridge;
            _asciiBridge = null;
        }

        if (IsValidHandle(jobToClose))
        {
            _ = PInvoke.TerminateJobObject(jobToClose, 1);
            _ = PInvoke.CloseHandle(jobToClose);
        }

        if (IsValidHandle(rootToClose))
        {
            _ = PInvoke.CloseHandle(rootToClose);
        }

        if (IsValidHandle(iocpToSignal))
        {
            _ = PInvoke.PostQueuedCompletionStatus(iocpToSignal, 0, ShutdownCompletionKey, null);
        }

        if (_iocpThread is { IsAlive: true } && Thread.CurrentThread != _iocpThread)
        {
            _ = _iocpThread.Join(TimeSpan.FromSeconds(1));
        }

        lock (_stateGate)
        {
            HANDLE iocpToClose = _iocpHandle;
            _iocpHandle = HANDLE.Null;
            if (IsValidHandle(iocpToClose))
            {
                _ = PInvoke.CloseHandle(iocpToClose);
            }
        }

        bridgeToDispose?.Dispose();
        _activeProcessZeroTcs.TrySetResult(null);
    }
}

/// <summary>
/// Clean encapsulation of Cheat Engine Mode C command-line boundary quoting and launch dispatch inside
/// <c>Spawn.TrainerWorker</c>, keeping <see cref="TrainerWorkerApplication"/> minimal and isolated.
/// </summary>
internal static class CheatEngineLaunchHelper
{
    /// <summary>
    /// Builds a strictly bounded Windows command line containing ONLY the validated Cheat Engine executable
    /// and the single validated, SHA-256-pinned sandbox <c>.ct</c>/<c>.cetrainer</c> path.
    /// </summary>
    public static string BuildSafeCommandLine(string executablePath, string tableFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableFilePath);

        ValidateNoControlOrQuoteChars(executablePath, nameof(executablePath));
        ValidateNoControlOrQuoteChars(tableFilePath, nameof(tableFilePath));

        return $"{QuoteWin32Argument(executablePath)} {QuoteWin32Argument(tableFilePath)}";
    }

    public static SandboxLaunchResult LaunchValidated(
        CheatEngineSandboxJob job,
        ValidatedTrainerLaunchTarget validated,
        bool hideOriginalWindow,
        string? expectedTableSha256 = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(validated);

        if (!validated.Succeeded
            || string.IsNullOrWhiteSpace(validated.ExecutableFullPath)
            || string.IsNullOrWhiteSpace(validated.PinnedTableFullPath)
            || string.IsNullOrWhiteSpace(validated.WorkingDirectory))
        {
            return new SandboxLaunchResult(false, ErrorMessage: "Cheat Engine Mode C 启动参数未通过校验。");
        }

        return job.LaunchAtomically(
            validated.ExecutableFullPath!,
            validated.PinnedTableFullPath!,
            validated.WorkingDirectory!,
            hideOriginalWindow,
            expectedTableSha256);
    }

    private static void ValidateNoControlOrQuoteChars(string value, string paramName)
    {
        foreach (char ch in value)
        {
            if (ch == '\0' || ch < 0x20 || ch == '"')
            {
                throw new ArgumentException($"Parameter '{paramName}' contains disallowed control or quote characters.", paramName);
            }
        }
    }

    private static string QuoteWin32Argument(string arg)
    {
        // Escape any trailing backslashes so the closing quote is never interpreted as an escaped literal quote.
        int trailingBackslashes = 0;
        for (int i = arg.Length - 1; i >= 0 && arg[i] == '\\'; i--)
        {
            trailingBackslashes++;
        }

        return trailingBackslashes == 0
            ? $"\"{arg}\""
            : $"\"{arg}{new string('\\', trailingBackslashes)}\"";
    }
}
