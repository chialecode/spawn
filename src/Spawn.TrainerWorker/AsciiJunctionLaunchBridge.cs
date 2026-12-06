using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Spawn.Core;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Spawn.TrainerWorker;

/// <summary>
/// Strategy selected by <see cref="AsciiJunctionLaunchBridge"/> when preparing a trainer executable
/// and working directory for <c>CreateProcessW</c>.
/// </summary>
internal enum AsciiLaunchPathMode
{
    /// <summary>Original validated paths were already pure 7-bit ASCII; no junction created.</summary>
    OriginalPureAscii,

    /// <summary>Win32 <c>GetShortPathNameW</c> resolved pure-ASCII 8.3 paths; no junction created.</summary>
    ShortPath83,

    /// <summary>Temporary pure-ASCII NTFS Directory Junction created to bridge a non-ASCII directory.</summary>
    TemporaryNtfsJunction,

    /// <summary>Short path and NTFS junction were both unavailable; fell back cleanly to the validated path.</summary>
    FallbackOriginalPath,
}

/// <summary>
/// Summary of an orphan startup sweep performed by <see cref="AsciiJunctionLaunchBridge.CleanupStaleJunctions"/>.
/// </summary>
internal sealed record StaleJunctionCleanupReport(
    int RemovedCount,
    int SkippedLiveCount,
    int SkippedNonReparseCount,
    int FailedCount,
    IReadOnlyList<string> RemovedPaths);

/// <summary>
/// Disposable launch lease returned by <see cref="AsciiJunctionLaunchBridge.PrepareLaunchPath"/>.
/// Disposing removes ONLY the temporary NTFS Directory Junction reparse point via non-recursive
/// <c>RemoveDirectoryW</c>, leaving the real trainer sandbox directory and all its files untouched.
/// </summary>
internal sealed class AsciiJunctionLaunchLease : IDisposable
{
    private readonly Action? _teardownAction;
    private readonly Action<nint>? _closeHandleAction;
    private nint _junctionLockHandle;
    private int _disposed;

    public AsciiLaunchPathMode Mode { get; }
    public string LaunchExecutablePath { get; }
    public string LaunchWorkingDirectory { get; }
    public string? JunctionPath { get; }
    public string? LeaseMetadataPath { get; }
    public string? TargetDirectory { get; }
    public bool HasNonAsciiFileName { get; }
    public bool Sha256VerificationFailed { get; }
    public string? DiagnosticMessage { get; }

    public bool IsLaunchLockHeld => Volatile.Read(ref _junctionLockHandle) != nint.Zero;
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal AsciiJunctionLaunchLease(
        AsciiLaunchPathMode mode,
        string launchExecutablePath,
        string launchWorkingDirectory,
        string? junctionPath = null,
        string? leaseMetadataPath = null,
        string? targetDirectory = null,
        bool hasNonAsciiFileName = false,
        bool sha256VerificationFailed = false,
        string? diagnosticMessage = null,
        nint junctionLockHandle = default,
        Action<nint>? closeHandleAction = null,
        Action? teardownAction = null)
    {
        Mode = mode;
        LaunchExecutablePath = launchExecutablePath;
        LaunchWorkingDirectory = launchWorkingDirectory;
        JunctionPath = junctionPath;
        LeaseMetadataPath = leaseMetadataPath;
        TargetDirectory = targetDirectory;
        HasNonAsciiFileName = hasNonAsciiFileName;
        Sha256VerificationFailed = sha256VerificationFailed;
        DiagnosticMessage = diagnosticMessage;
        _junctionLockHandle = junctionLockHandle;
        _closeHandleAction = closeHandleAction;
        _teardownAction = teardownAction;
    }

    /// <summary>
    /// Releases the <c>FILE_SHARE_READ</c> reparse-point handle held across SHA-256 verification and
    /// <c>CreateProcessW</c> so the temporary junction remains usable by the running trainer and can be
    /// cleanly unlinked via non-recursive <c>RemoveDirectoryW</c> when the session ends.
    /// </summary>
    public void ReleaseLaunchLock()
    {
        nint handle = Interlocked.Exchange(ref _junctionLockHandle, nint.Zero);
        if (handle == nint.Zero)
        {
            return;
        }

        try
        {
            _closeHandleAction?.Invoke(handle);
        }
        catch
        {
            // Handle cleanup must never throw during teardown.
        }
    }

    public void Dispose()
    {
        // Always release the junction lock handle BEFORE attempting non-recursive RemoveDirectoryW.
        ReleaseLaunchLock();

        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _teardownAction?.Invoke();
        }
        catch
        {
            // Teardown must never throw; any residual orphan is swept on next startup.
        }
    }
}

/// <summary>
/// Resolves pure-ASCII launch paths for legacy external trainers when the validated sandbox resides
/// under a non-ASCII path (for example, a localized Windows user profile):
/// <list type="number">
/// <item><description>Pass-through when executable path and working directory are already pure ASCII;</description></item>
/// <item><description>Win32 <c>GetShortPathNameW</c> 8.3 short-path probe when available;</description></item>
/// <item><description>Temporary pure-ASCII NTFS Directory Junction created directly via Win32
/// <c>DeviceIoControl(FSCTL_SET_REPARSE_POINT)</c> (<c>IO_REPARSE_TAG_MOUNT_POINT</c>, zero <c>cmd.exe</c>),
/// re-verifying the pinned executable <c>SHA-256</c> through the junction before launch;</description></item>
/// <item><description>Graceful fallback to the original validated path with clear diagnostics if no pure-ASCII
/// writable NTFS root is available.</description></item>
/// </list>
/// <para>
/// <b>Non-recursive removal invariant:</b> removing any temporary junction ALWAYS verifies
/// <see cref="FileAttributes.ReparsePoint"/> and <c>IO_REPARSE_TAG_MOUNT_POINT</c> first and removes ONLY the
/// reparse point shell via non-recursive <c>RemoveDirectoryW</c> — NEVER recursive deletion.
/// </para>
/// </summary>
internal sealed partial class AsciiJunctionLaunchBridge
{
    public const string JunctionRootFolderName = "spawn_tr_j";

    private const uint IoReparseTagMountPoint = 0xA0000003u;
    private const uint FsctlSetReparsePoint = 0x000900A4u;
    private const uint FsctlGetReparsePoint = 0x000900A8u;
    private const int MaxReparseDataBufferSize = 16 * 1024;

    private const uint GenericWrite = 0x40000000u;
    private const uint FileReadAttributes = 0x00000080u;
    private const uint FileShareRead = 0x00000001u;
    private const uint FileShareAll = 0x00000007u;
    private const uint OpenExisting = 3u;
    private const uint FileFlagBackupSemantics = 0x02000000u;
    private const uint FileFlagOpenReparsePoint = 0x00200000u;

    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;
    private const int ErrorAlreadyExists = 183;

    private static readonly nint InvalidHandleValue = new(-1);

    private static readonly JsonSerializerOptions LeaseJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
    };

    [GeneratedRegex(@"^j_(?<pid>[1-9][0-9]{0,9})_(?<nonce>[0-9a-f]{8})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JunctionEntryNameRegex();

    private readonly Func<string, string?> _shortPathResolver;
    private readonly Func<IReadOnlyList<string>> _baseDirectoryProvider;
    private readonly Func<string, string, (bool Succeeded, int Win32Error, nint LockHandle)> _junctionCreator;
    private readonly Func<int, string?, bool> _ownerProcessAliveChecker;
    private readonly Func<int> _currentPidProvider;
    private readonly TimeProvider _timeProvider;

    public AsciiJunctionLaunchBridge(
        Func<string, string?>? shortPathResolver = null,
        IReadOnlyList<string>? explicitBaseDirectories = null,
        Func<string, string, (bool Succeeded, int Win32Error)>? junctionCreator = null,
        Func<int, string?, bool>? ownerProcessAliveChecker = null,
        Func<int>? currentPidProvider = null,
        TimeProvider? timeProvider = null)
    {
        _shortPathResolver = shortPathResolver ?? TryResolveWin32ShortPath;
        _baseDirectoryProvider = explicitBaseDirectories is not null
            ? () => explicitBaseDirectories
            : DiscoverDefaultPureAsciiBaseDirectories;
        _junctionCreator = junctionCreator is not null
            ? (jPath, tDir) =>
            {
                (bool ok, int err) = junctionCreator(jPath, tDir);
                return (ok, err, nint.Zero);
            }
            : CreateLockedNtfsDirectoryJunctionWin32;
        _ownerProcessAliveChecker = ownerProcessAliveChecker ?? IsOwnerProcessStillAlive;
        _currentPidProvider = currentPidProvider ?? (static () => Environment.ProcessId);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Prepares the launch executable path and working directory for <c>CreateProcessW</c>, creating a
    /// disposable temporary pure-ASCII NTFS Directory Junction only when needed.
    /// </summary>
    public AsciiJunctionLaunchLease PrepareLaunchPath(
        string executableFullPath,
        string workingDirectory,
        string? expectedSha256,
        string? sessionId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executableFullPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        string normalizedExe = Path.GetFullPath(executableFullPath.Trim());
        string normalizedWorkDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory.Trim()));
        string? exeDirRaw = Path.GetDirectoryName(normalizedExe);
        if (string.IsNullOrWhiteSpace(exeDirRaw))
        {
            return new AsciiJunctionLaunchLease(
                AsciiLaunchPathMode.FallbackOriginalPath,
                normalizedExe,
                normalizedWorkDir,
                diagnosticMessage: "无法解析修改器父目录，已回退至原始路径启动。");
        }

        string normalizedExeDir = Path.TrimEndingDirectorySeparator(exeDirRaw);
        string exeFileName = Path.GetFileName(normalizedExe);
        bool exeNameIsPureAscii = SpawnPaths.IsPureAsciiPath(exeFileName);

        // 1. Pass-through when both executable and working directory are already pure ASCII.
        if (SpawnPaths.IsPureAsciiPath(normalizedExe) && SpawnPaths.IsPureAsciiPath(normalizedWorkDir))
        {
            return new AsciiJunctionLaunchLease(
                AsciiLaunchPathMode.OriginalPureAscii,
                normalizedExe,
                normalizedWorkDir);
        }

        // 2. Prefer Win32 8.3 short paths when enabled on the volume (zero junction created).
        string? shortExe = SpawnPaths.IsPureAsciiPath(normalizedExe)
            ? normalizedExe
            : TryResolveVerifiedPureAsciiShortPath(normalizedExe, expectDirectory: false);
        string? shortWorkDir = SpawnPaths.IsPureAsciiPath(normalizedWorkDir)
            ? normalizedWorkDir
            : TryResolveVerifiedPureAsciiShortPath(normalizedWorkDir, expectDirectory: true);

        if (!string.IsNullOrWhiteSpace(shortExe) && !string.IsNullOrWhiteSpace(shortWorkDir))
        {
            if (!VerifyOptionalSha256(shortExe, expectedSha256))
            {
                return new AsciiJunctionLaunchLease(
                    AsciiLaunchPathMode.ShortPath83,
                    shortExe,
                    shortWorkDir,
                    sha256VerificationFailed: true,
                    diagnosticMessage: "通过 8.3 短路径复核修改器 SHA-256 失败，已拒绝启动。");
            }

            return new AsciiJunctionLaunchLease(
                AsciiLaunchPathMode.ShortPath83,
                shortExe,
                shortWorkDir);
        }

        // 3. Create a temporary pure-ASCII NTFS Directory Junction pointing to the validated sandbox directory.
        (string targetDir, string relExeUnderTarget, string? relWorkDirUnderTarget) = ResolveJunctionMapping(
            normalizedExe,
            normalizedExeDir,
            normalizedWorkDir,
            exeFileName);

        if (IsDriveRoot(targetDir) || !Directory.Exists(targetDir) || IsReparsePoint(targetDir))
        {
            return new AsciiJunctionLaunchLease(
                AsciiLaunchPathMode.FallbackOriginalPath,
                shortExe ?? normalizedExe,
                shortWorkDir ?? normalizedWorkDir,
                hasNonAsciiFileName: !exeNameIsPureAscii,
                diagnosticMessage: "修改器目标目录不符合 NTFS 临时联接安全前提，已回退原始路径启动；可在「设置 → 修改器」配置纯 ASCII 沙箱目录。");
        }

        IReadOnlyList<string> candidateBases = _baseDirectoryProvider();
        var failureReasons = new List<string>();
        int ownerPid = Math.Max(5, _currentPidProvider());

        foreach (string rawBase in candidateBases)
        {
            if (string.IsNullOrWhiteSpace(rawBase))
            {
                continue;
            }

            string baseDir;
            try
            {
                baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawBase.Trim()));
            }
            catch
            {
                continue;
            }

            if (!SpawnPaths.IsPureAsciiPath(baseDir))
            {
                failureReasons.Add($"候选目录非纯 ASCII：{baseDir}");
                continue;
            }

            if (!IsLocalNtfsVolume(baseDir))
            {
                failureReasons.Add($"候选目录所在卷非本地 NTFS：{baseDir}");
                continue;
            }

            if (Directory.Exists(baseDir) && IsReparsePoint(baseDir))
            {
                failureReasons.Add($"候选目录本身为重解析点，已安全跳过：{baseDir}");
                continue;
            }

            try
            {
                Directory.CreateDirectory(baseDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failureReasons.Add($"候选目录不可写（{ex.Message}）：{baseDir}");
                continue;
            }

            if (IsReparsePoint(baseDir))
            {
                failureReasons.Add($"候选目录创建后检测到重解析点，已安全跳过：{baseDir}");
                continue;
            }

            if (!TryCreateUniqueJunction(baseDir, targetDir, ownerPid, out string? junctionPath, out nint junctionLockHandle, out int win32Err))
            {
                failureReasons.Add($"在 {baseDir} 创建 NTFS Directory Junction 失败（Win32 错误 {win32Err}）");
                continue;
            }

            string createdJunction = junctionPath!;
            string? leasePath = null;
            bool handedOffToLease = false;

            try
            {
                // While holding the FILE_SHARE_READ reparse-point handle (which blocks concurrent retargeting,
                // deletion, and parent baseDir renaming), re-verify baseDir itself is not a reparse point.
                if (IsReparsePoint(baseDir))
                {
                    CloseSafeHandle(ref junctionLockHandle);
                    TeardownJunctionAndLease(createdJunction, leasePath);
                    failureReasons.Add($"候选目录持锁复核时检测到重解析点，已安全跳过：{baseDir}");
                    continue;
                }

                leasePath = WriteSidecarLeaseBestEffort(createdJunction, ownerPid, sessionId, targetDir);

                // Resolve launch executable & working directory strictly through the newly created pure-ASCII junction.
                string junctionExePath = Path.Combine(createdJunction, relExeUnderTarget);
                string junctionWorkDir = relWorkDirUnderTarget is null
                    ? (shortWorkDir ?? normalizedWorkDir)
                    : string.IsNullOrEmpty(relWorkDirUnderTarget)
                        ? createdJunction
                        : Path.Combine(createdJunction, relWorkDirUnderTarget);

                // If the executable filename itself contains non-ASCII characters (without renaming or altering the EXE),
                // opportunistically probe GetShortPathNameW through the junction path in case the target volume has 8.3 names.
                if (!SpawnPaths.IsPureAsciiPath(junctionExePath))
                {
                    string? shortThroughJunction = TryResolveVerifiedPureAsciiShortPath(junctionExePath, expectDirectory: false);
                    if (!string.IsNullOrWhiteSpace(shortThroughJunction))
                    {
                        junctionExePath = shortThroughJunction;
                    }
                }

                // Defense-in-depth: while BOTH OpenVerifiedImageLock (target file) AND junctionLockHandle
                // (reparse point, FILE_SHARE_READ) are held, re-verify the executable exists and matches pinned SHA-256.
                if (!File.Exists(junctionExePath) || !VerifyOptionalSha256(junctionExePath, expectedSha256))
                {
                    CloseSafeHandle(ref junctionLockHandle);
                    TeardownJunctionAndLease(createdJunction, leasePath);
                    return new AsciiJunctionLaunchLease(
                        AsciiLaunchPathMode.TemporaryNtfsJunction,
                        normalizedExe,
                        normalizedWorkDir,
                        hasNonAsciiFileName: !exeNameIsPureAscii,
                        sha256VerificationFailed: true,
                        diagnosticMessage: "通过临时纯 ASCII NTFS Junction 复核修改器 SHA-256 失败，已立即非递归摘除临时联接并拒绝启动。");
                }

                string? diagnostic = null;
                if (!SpawnPaths.IsPureAsciiPath(junctionExePath))
                {
                    diagnostic =
                        "已建立临时纯 ASCII NTFS Junction 化解父目录非 ASCII 路径；但修改器可执行文件名自身包含非 ASCII 字符，为保全 SHA-256 钉扎未重命名原文件。";
                }

                string? capturedLeasePath = leasePath;
                var lease = new AsciiJunctionLaunchLease(
                    AsciiLaunchPathMode.TemporaryNtfsJunction,
                    junctionExePath,
                    junctionWorkDir,
                    junctionPath: createdJunction,
                    leaseMetadataPath: capturedLeasePath,
                    targetDirectory: targetDir,
                    hasNonAsciiFileName: !exeNameIsPureAscii,
                    sha256VerificationFailed: false,
                    diagnosticMessage: diagnostic,
                    junctionLockHandle: junctionLockHandle,
                    closeHandleAction: CloseNativeHandle,
                    teardownAction: () => TeardownJunctionAndLease(createdJunction, capturedLeasePath));
                handedOffToLease = true;
                return lease;
            }
            catch
            {
                if (!handedOffToLease)
                {
                    CloseSafeHandle(ref junctionLockHandle);
                    TeardownJunctionAndLease(createdJunction, leasePath);
                }

                throw;
            }
        }

        // 4. Graceful fallback when no pure-ASCII writable NTFS base directory succeeded.
        string reasonSummary = failureReasons.Count > 0 ? string.Join("；", failureReasons) : "未找到可用的纯 ASCII 可写 NTFS 目录";
        return new AsciiJunctionLaunchLease(
            AsciiLaunchPathMode.FallbackOriginalPath,
            shortExe ?? normalizedExe,
            shortWorkDir ?? normalizedWorkDir,
            hasNonAsciiFileName: !exeNameIsPureAscii,
            diagnosticMessage: $"无法建立临时纯 ASCII NTFS Junction（{reasonSummary}），已降级回原路径启动；若老修改器无法运行，请在「设置 → 修改器」配置纯 ASCII 沙箱目录。");
    }

    /// <summary>
    /// Sweeps stale orphan SPAWN junctions (<c>j_&lt;pid&gt;_&lt;8hex&gt;</c>) left behind by crashed workers.
    /// Strictly skips regular non-reparse directories and junctions owned by any still-running worker process,
    /// and removes stale mount points strictly via non-recursive <c>RemoveDirectoryW</c>.
    /// </summary>
    public StaleJunctionCleanupReport CleanupStaleJunctions(string? singleBaseDirectoryOverride = null)
    {
        IReadOnlyList<string> roots = !string.IsNullOrWhiteSpace(singleBaseDirectoryOverride)
            ? [singleBaseDirectoryOverride]
            : _baseDirectoryProvider();

        int removedCount = 0;
        int skippedLiveCount = 0;
        int skippedNonReparseCount = 0;
        int failedCount = 0;
        var removedPaths = new List<string>();
        var visitedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawRoot in roots)
        {
            if (string.IsNullOrWhiteSpace(rawRoot))
            {
                continue;
            }

            string baseDir;
            try
            {
                baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawRoot.Trim()));
            }
            catch
            {
                continue;
            }

            if (!visitedRoots.Add(baseDir) || !Directory.Exists(baseDir) || IsReparsePoint(baseDir))
            {
                continue;
            }

            IEnumerable<string> childDirs;
            try
            {
                childDirs = Directory.EnumerateDirectories(baseDir, "j_*", SearchOption.TopDirectoryOnly).ToArray();
            }
            catch
            {
                continue;
            }

            foreach (string childDir in childDirs)
            {
                string dirName = Path.GetFileName(childDir);
                Match match = JunctionEntryNameRegex().Match(dirName);
                if (!match.Success)
                {
                    continue;
                }

                // Red line: NEVER remove a regular directory that is not an NTFS Directory Junction mount point.
                if (!IsNtfsMountPoint(childDir))
                {
                    skippedNonReparseCount++;
                    continue;
                }

                if (!int.TryParse(match.Groups["pid"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int ownerPid))
                {
                    continue;
                }

                string leasePath = GetLeaseFilePath(childDir);
                SidecarLeaseRecord? lease = TryReadSidecarLease(leasePath);
                int effectiveOwnerPid = lease is { OwnerPid: > 4 } ? lease.OwnerPid : ownerPid;
                string? expectedExeName = lease?.OwnerProcessName;

                if (_ownerProcessAliveChecker(effectiveOwnerPid, expectedExeName))
                {
                    skippedLiveCount++;
                    continue;
                }

                if (TryRemoveJunctionNonRecursive(childDir))
                {
                    removedCount++;
                    removedPaths.Add(childDir);
                    TryDeleteSidecarLeaseFile(leasePath);
                }
                else
                {
                    failedCount++;
                }
            }

            // Also sweep dangling orphaned .lease.json files whose junction is already gone and owner PID is dead.
            SweepDanglingLeaseFiles(baseDir);
        }

        return new StaleJunctionCleanupReport(
            removedCount,
            skippedLiveCount,
            skippedNonReparseCount,
            failedCount,
            removedPaths);
    }

    /// <summary>
    /// Removes a directory ONLY if it is verified to be an NTFS Directory Junction
    /// (<see cref="FileAttributes.ReparsePoint"/> + <c>IO_REPARSE_TAG_MOUNT_POINT</c>), strictly using
    /// non-recursive <c>RemoveDirectoryW</c>. Refuses and returns <see langword="false"/> for any normal directory.
    /// </summary>
    internal static bool TryRemoveJunctionNonRecursive(string junctionPath, int maxTransientRetries = 8)
    {
        if (string.IsNullOrWhiteSpace(junctionPath))
        {
            return false;
        }

        string normalized;
        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(junctionPath));
        }
        catch
        {
            return false;
        }

        if (IsDriveRoot(normalized))
        {
            return false;
        }

        int attempts = Math.Max(1, maxTransientRetries);
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            if (!IsNtfsMountPoint(normalized))
            {
                return false;
            }

            if (RemoveDirectoryW(normalized))
            {
                return true;
            }

            int err = Marshal.GetLastPInvokeError();
            if ((err == ErrorSharingViolation || err == ErrorAccessDenied) && attempt + 1 < attempts)
            {
                Thread.Sleep(30);
                continue;
            }

            return false;
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> only when <paramref name="path"/> is an existing directory with
    /// <see cref="FileAttributes.ReparsePoint"/> AND reparse tag <c>IO_REPARSE_TAG_MOUNT_POINT (0xA0000003)</c>.
    /// </summary>
    internal static bool IsNtfsMountPoint(string path)
    {
        if (!IsReparsePointDirectory(path))
        {
            return false;
        }

        return TryReadReparsePointTag(path, out uint tag) && tag == IoReparseTagMountPoint;
    }

    /// <summary>
    /// Reads the raw <c>SubstituteName</c> target stored inside an NTFS Directory Junction mount point
    /// via <c>DeviceIoControl(FSCTL_GET_REPARSE_POINT)</c> (for diagnostics and unit test verification).
    /// </summary>
    internal static unsafe bool TryReadMountPointTarget(string junctionPath, out string? targetPath)
    {
        targetPath = null;
        if (!IsReparsePointDirectory(junctionPath))
        {
            return false;
        }

        nint handle = CreateFileW(
            junctionPath,
            FileReadAttributes,
            FileShareAll,
            nint.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            nint.Zero);

        if (handle == nint.Zero || handle == InvalidHandleValue)
        {
            return false;
        }

        try
        {
            byte[] buffer = new byte[MaxReparseDataBufferSize];
            uint returned = 0;
            bool ok;
            fixed (byte* pOut = buffer)
            {
                ok = DeviceIoControl(
                    handle,
                    FsctlGetReparsePoint,
                    null,
                    0,
                    pOut,
                    (uint)buffer.Length,
                    out returned,
                    nint.Zero);
            }

            if (!ok || returned < 16)
            {
                return false;
            }

            uint tag = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(0, 4));
            if (tag != IoReparseTagMountPoint)
            {
                return false;
            }

            ushort subOffset = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(8, 2));
            ushort subLength = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(10, 2));
            int start = 16 + subOffset;
            if (subLength == 0 || start + subLength > returned || start + subLength > buffer.Length)
            {
                return false;
            }

            string rawSub = Encoding.Unicode.GetString(buffer, start, subLength);
            targetPath = rawSub.StartsWith(@"\??\", StringComparison.Ordinal)
                ? rawSub[4..]
                : rawSub;
            return true;
        }
        finally
        {
            _ = CloseHandle(handle);
        }
    }

    /// <summary>
    /// Creates an NTFS Directory Junction (<c>IO_REPARSE_TAG_MOUNT_POINT</c>) directly via Win32
    /// <c>CreateDirectoryW</c> + <c>CreateFileW(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)</c>
    /// + <c>DeviceIoControl(FSCTL_SET_REPARSE_POINT)</c> without spawning <c>cmd.exe</c> or requiring elevation,
    /// closing the handle upon success.
    /// </summary>
    internal static (bool Succeeded, int Win32Error) CreateNtfsDirectoryJunctionWin32(
        string junctionPath,
        string targetDirectory)
    {
        (bool succeeded, int win32Error, nint lockHandle) = CreateLockedNtfsDirectoryJunctionWin32(junctionPath, targetDirectory);
        CloseSafeHandle(ref lockHandle);
        return (succeeded, win32Error);
    }

    /// <summary>
    /// Creates an NTFS Directory Junction (<c>IO_REPARSE_TAG_MOUNT_POINT</c>) and keeps the
    /// <c>GENERIC_WRITE | FILE_READ_ATTRIBUTES</c> handle open with <c>FILE_SHARE_READ</c> ONLY (denying
    /// concurrent write/retarget/delete and parent-directory rename until the caller releases the handle).
    /// </summary>
    internal static unsafe (bool Succeeded, int Win32Error, nint LockHandle) CreateLockedNtfsDirectoryJunctionWin32(
        string junctionPath,
        string targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(junctionPath) || string.IsNullOrWhiteSpace(targetDirectory))
        {
            return (false, 87, nint.Zero); // ERROR_INVALID_PARAMETER
        }

        string normalizedJunction = Path.TrimEndingDirectorySeparator(Path.GetFullPath(junctionPath));
        string normalizedTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
        if (normalizedTarget.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            normalizedTarget = normalizedTarget[4..];
        }

        string printName = normalizedTarget;
        string substituteName = @"\??\" + normalizedTarget;

        byte[] subBytes = Encoding.Unicode.GetBytes(substituteName);
        byte[] printBytes = Encoding.Unicode.GetBytes(printName);
        int pathBufferBytes = subBytes.Length + 2 + printBytes.Length + 2;
        int reparseDataLength = 8 + pathBufferBytes;
        int totalBufferBytes = 8 + reparseDataLength;
        if (totalBufferBytes > MaxReparseDataBufferSize || reparseDataLength > ushort.MaxValue)
        {
            return (false, 206, nint.Zero); // ERROR_FILENAME_EXCED_RANGE
        }

        // Atomic create: fails with ERROR_ALREADY_EXISTS if anything already occupies junctionPath.
        if (!CreateDirectoryW(normalizedJunction, nint.Zero))
        {
            return (false, Marshal.GetLastPInvokeError(), nint.Zero);
        }

        // Open strictly with FILE_SHARE_READ (no write/delete share) so concurrent processes cannot retarget,
        // delete, or replace the junction (or rename its parent directory) before CreateProcessW completes.
        nint handle = CreateFileW(
            normalizedJunction,
            GenericWrite | FileReadAttributes,
            FileShareRead,
            nint.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            nint.Zero);

        if (handle == nint.Zero || handle == InvalidHandleValue)
        {
            int openErr = Marshal.GetLastPInvokeError();
            _ = RemoveDirectoryW(normalizedJunction);
            return (false, openErr, nint.Zero);
        }

        bool succeeded = false;
        try
        {
            byte[] reparseBuffer = new byte[totalBufferBytes];
            BinaryPrimitives.WriteUInt32LittleEndian(reparseBuffer.AsSpan(0, 4), IoReparseTagMountPoint);
            BinaryPrimitives.WriteUInt16LittleEndian(reparseBuffer.AsSpan(4, 2), (ushort)reparseDataLength);
            BinaryPrimitives.WriteUInt16LittleEndian(reparseBuffer.AsSpan(6, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(reparseBuffer.AsSpan(8, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(reparseBuffer.AsSpan(10, 2), (ushort)subBytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(reparseBuffer.AsSpan(12, 2), (ushort)(subBytes.Length + 2));
            BinaryPrimitives.WriteUInt16LittleEndian(reparseBuffer.AsSpan(14, 2), (ushort)printBytes.Length);

            Buffer.BlockCopy(subBytes, 0, reparseBuffer, 16, subBytes.Length);
            Buffer.BlockCopy(printBytes, 0, reparseBuffer, 16 + subBytes.Length + 2, printBytes.Length);

            bool ok;
            fixed (byte* pIn = reparseBuffer)
            {
                ok = DeviceIoControl(
                    handle,
                    FsctlSetReparsePoint,
                    pIn,
                    (uint)reparseBuffer.Length,
                    null,
                    0,
                    out _,
                    nint.Zero);
            }

            if (!ok)
            {
                int ioctlErr = Marshal.GetLastPInvokeError();
                CloseSafeHandle(ref handle);
                // Remove only the empty directory we just created (non-recursive).
                _ = RemoveDirectoryW(normalizedJunction);
                return (false, ioctlErr, nint.Zero);
            }

            succeeded = true;
            return (true, 0, handle);
        }
        finally
        {
            if (!succeeded)
            {
                CloseSafeHandle(ref handle);
            }
        }
    }

    /// <summary>
    /// Diagnostic helper used by tests to prove a concurrent process cannot open a locked junction with
    /// <c>GENERIC_WRITE</c> (to retarget via <c>FSCTL_SET_REPARSE_POINT</c>) while the launch lock is held.
    /// </summary>
    internal static (bool Opened, int Win32Error) TryOpenReparsePointForWriteProbe(string junctionPath)
    {
        nint handle = CreateFileW(
            junctionPath,
            GenericWrite,
            FileShareAll,
            nint.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            nint.Zero);

        if (handle == nint.Zero || handle == InvalidHandleValue)
        {
            return (false, Marshal.GetLastPInvokeError());
        }

        _ = CloseHandle(handle);
        return (true, 0);
    }

    /// <summary>
    /// Diagnostic helper used by tests to probe single-shot <c>RemoveDirectoryW</c> error code on a locked junction.
    /// </summary>
    internal static (bool Removed, int Win32Error) TryRemoveDirectoryDirectProbe(string junctionPath)
    {
        if (!IsNtfsMountPoint(junctionPath))
        {
            return (false, 87);
        }

        if (RemoveDirectoryW(junctionPath))
        {
            return (true, 0);
        }

        return (false, Marshal.GetLastPInvokeError());
    }

    /// <summary>
    /// Discovers candidate pure-ASCII base directories for temporary NTFS junctions in priority order:
    /// <list type="number">
    /// <item><description><c>%TEMP%\spawn_tr_j</c> (only when <c>%TEMP%</c> itself is pure ASCII);</description></item>
    /// <item><description><c>%PUBLIC%\spawn_tr_j</c> (only when pure ASCII, handles localized user profiles);</description></item>
    /// <item><description><c>CommonDocuments\spawn_tr_j</c> (only when pure ASCII, final public fallback).</description></item>
    /// </list>
    /// </summary>
    internal static IReadOnlyList<string> DiscoverDefaultPureAsciiBaseDirectories()
    {
        var candidates = new List<string>(3);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? parentDir)
        {
            if (string.IsNullOrWhiteSpace(parentDir))
            {
                return;
            }

            try
            {
                string full = Path.TrimEndingDirectorySeparator(
                    Path.GetFullPath(Path.Combine(parentDir.Trim(), JunctionRootFolderName)));
                if (SpawnPaths.IsPureAsciiPath(full) && seen.Add(full))
                {
                    candidates.Add(full);
                }
            }
            catch
            {
                // Ignore malformed environment paths.
            }
        }

        TryAdd(Path.GetTempPath());
        TryAdd(Environment.GetEnvironmentVariable("PUBLIC"));

        string commonDocs = Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments);
        if (!string.IsNullOrWhiteSpace(commonDocs))
        {
            TryAdd(Directory.GetParent(Path.TrimEndingDirectorySeparator(commonDocs))?.FullName);
            TryAdd(commonDocs);
        }

        return candidates;
    }

    internal static unsafe string? TryResolveWin32ShortPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            fixed (char* pLong = path)
            {
                uint required = PInvoke.GetShortPathName(new PCWSTR(pLong), default, 0);
                if (required == 0 || required > 32768)
                {
                    return null;
                }

                char[] buffer = new char[required];
                fixed (char* pShort = buffer)
                {
                    uint written = PInvoke.GetShortPathName(new PCWSTR(pLong), new PWSTR(pShort), required);
                    if (written > 0 && written < required)
                    {
                        return new string(buffer, 0, checked((int)written));
                    }
                }
            }
        }
        catch
        {
            // Volume has 8.3 short names disabled or query failed.
        }

        return null;
    }

    private string? TryResolveVerifiedPureAsciiShortPath(string originalPath, bool expectDirectory)
    {
        string? resolved = _shortPathResolver(originalPath);
        if (string.IsNullOrWhiteSpace(resolved) || !SpawnPaths.IsPureAsciiPath(resolved))
        {
            return null;
        }

        return expectDirectory
            ? (Directory.Exists(resolved) ? Path.TrimEndingDirectorySeparator(resolved) : null)
            : (File.Exists(resolved) ? resolved : null);
    }

    private static (string TargetDir, string RelExeUnderTarget, string? RelWorkDirUnderTarget) ResolveJunctionMapping(
        string normalizedExe,
        string normalizedExeDir,
        string normalizedWorkDir,
        string exeFileName)
    {
        if (string.Equals(normalizedExeDir, normalizedWorkDir, StringComparison.OrdinalIgnoreCase))
        {
            return (normalizedExeDir, exeFileName, string.Empty);
        }

        if (IsStrictlyInsideDirectory(normalizedExe, normalizedWorkDir))
        {
            string relExe = Path.GetRelativePath(normalizedWorkDir, normalizedExe);
            if (SpawnPaths.IsPureAsciiPath(relExe))
            {
                return (normalizedWorkDir, relExe, string.Empty);
            }
        }

        if (IsStrictlyInsideDirectory(normalizedWorkDir, normalizedExeDir))
        {
            string relWork = Path.GetRelativePath(normalizedExeDir, normalizedWorkDir);
            if (SpawnPaths.IsPureAsciiPath(relWork))
            {
                return (normalizedExeDir, exeFileName, relWork);
            }
        }

        return (normalizedExeDir, exeFileName, null);
    }

    private bool TryCreateUniqueJunction(
        string baseDir,
        string targetDir,
        int ownerPid,
        out string? createdJunctionPath,
        out nint lockHandle,
        out int lastWin32Error)
    {
        createdJunctionPath = null;
        lockHandle = nint.Zero;
        lastWin32Error = 0;

        Span<byte> nonceBytes = stackalloc byte[4];
        for (int attempt = 0; attempt < 4; attempt++)
        {
            RandomNumberGenerator.Fill(nonceBytes);
            string name = string.Create(
                CultureInfo.InvariantCulture,
                $"j_{ownerPid}_{Convert.ToHexStringLower(nonceBytes)}");
            string candidatePath = Path.Combine(baseDir, name);

            (bool succeeded, int win32Err, nint handle) = _junctionCreator(candidatePath, targetDir);
            if (succeeded)
            {
                createdJunctionPath = candidatePath;
                lockHandle = handle;
                return true;
            }

            CloseSafeHandle(ref handle);
            lastWin32Error = win32Err;
            if (win32Err != ErrorAlreadyExists)
            {
                return false;
            }
        }

        return false;
    }

    private string WriteSidecarLeaseBestEffort(
        string junctionPath,
        int ownerPid,
        string? sessionId,
        string targetDir)
    {
        string leasePath = GetLeaseFilePath(junctionPath);
        try
        {
            string? processName = !string.IsNullOrWhiteSpace(Environment.ProcessPath)
                ? Path.GetFileName(Environment.ProcessPath)
                : null;
            var record = new SidecarLeaseRecord(
                OwnerPid: ownerPid,
                OwnerProcessName: processName,
                SessionId: sessionId,
                TargetDirectory: targetDir,
                CreatedAtUtc: _timeProvider.GetUtcNow());

            byte[] utf8Bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(record, LeaseJsonOptions));
            // Use atomic FileMode.CreateNew so an elevated worker never follows or overwrites a pre-planted symlink.
            using var fs = new FileStream(leasePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            fs.Write(utf8Bytes, 0, utf8Bytes.Length);
        }
        catch
        {
            // Sidecar lease metadata is best-effort; PID is also embedded in the junction folder name.
        }

        return leasePath;
    }

    private static void TeardownJunctionAndLease(string junctionPath, string? leasePath)
    {
        bool removed = TryRemoveJunctionNonRecursive(junctionPath);
        // Only delete sidecar lease once the junction is actually gone; keep metadata on failure for next sweep.
        if (!string.IsNullOrWhiteSpace(leasePath) && (removed || !IsNtfsMountPoint(junctionPath)))
        {
            TryDeleteSidecarLeaseFile(leasePath);
        }
    }

    private static void CloseSafeHandle(ref nint handle)
    {
        nint toClose = handle;
        handle = nint.Zero;
        CloseNativeHandle(toClose);
    }

    private static void CloseNativeHandle(nint handle)
    {
        if (handle != nint.Zero && handle != InvalidHandleValue)
        {
            _ = CloseHandle(handle);
        }
    }

    private void SweepDanglingLeaseFiles(string baseDir)
    {
        string[] leaseFiles;
        try
        {
            leaseFiles = Directory.GetFiles(baseDir, "j_*.lease.json", SearchOption.TopDirectoryOnly);
        }
        catch
        {
            return;
        }

        foreach (string leaseFile in leaseFiles)
        {
            string fileName = Path.GetFileName(leaseFile);
            const string suffix = ".lease.json";
            if (!fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string stem = fileName[..^suffix.Length];
            Match match = JunctionEntryNameRegex().Match(stem);
            if (!match.Success)
            {
                continue;
            }

            string siblingJunction = Path.Combine(baseDir, stem);
            if (Directory.Exists(siblingJunction) || IsReparsePoint(siblingJunction))
            {
                continue;
            }

            if (!int.TryParse(match.Groups["pid"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int ownerPid))
            {
                continue;
            }

            SidecarLeaseRecord? lease = TryReadSidecarLease(leaseFile);
            int effectivePid = lease is { OwnerPid: > 4 } ? lease.OwnerPid : ownerPid;
            if (!_ownerProcessAliveChecker(effectivePid, lease?.OwnerProcessName))
            {
                TryDeleteSidecarLeaseFile(leaseFile);
            }
        }
    }

    private static bool IsOwnerProcessStillAlive(int ownerPid, string? expectedExeName)
    {
        if (ownerPid <= 4)
        {
            return false;
        }

        if (ownerPid == Environment.ProcessId)
        {
            return true;
        }

        // Uses strictly OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION = 0x1000) via SafeProcessInspector.
        if (!SafeProcessInspector.IsProcessAlive(ownerPid))
        {
            return false;
        }

        string? exePath = SafeProcessInspector.TryGetProcessExecutablePath(ownerPid);
        if (string.IsNullOrWhiteSpace(exePath))
        {
            // Process is alive and image path could not be queried; fail-safe by treating it as live.
            return true;
        }

        string actualFileName = Path.GetFileName(exePath);
        if (string.Equals(actualFileName, "Spawn.TrainerWorker.exe", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(expectedExeName)
            && string.Equals(actualFileName, expectedExeName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // PID was recycled by an unrelated process after the owning worker exited.
        return false;
    }

    private static bool VerifyOptionalSha256(string filePath, string? expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            return File.Exists(filePath);
        }

        string expectedHex = NormalizeSha256Hex(expectedSha256);
        if (expectedHex.Length != 64)
        {
            return false;
        }

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            string actualHex = Convert.ToHexStringLower(SHA256.HashData(fs));
            return CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(expectedHex),
                Encoding.ASCII.GetBytes(actualHex));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string NormalizeSha256Hex(string raw)
    {
        string trimmed = raw.Trim().ToLowerInvariant();
        if (trimmed.Length != 64)
        {
            return string.Empty;
        }

        foreach (char c in trimmed)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
            {
                return string.Empty;
            }
        }

        return trimmed;
    }

    private static bool IsLocalNtfsVolume(string path)
    {
        try
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return false;
            }

            string? root = Path.GetPathRoot(path);
            if (string.IsNullOrWhiteSpace(root))
            {
                return false;
            }

            var drive = new DriveInfo(root);
            return drive.IsReady && string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsDriveRoot(string normalizedPath)
    {
        string? root = Path.GetPathRoot(normalizedPath);
        return string.IsNullOrWhiteSpace(root)
            || string.Equals(Path.TrimEndingDirectorySeparator(root), normalizedPath, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStrictlyInsideDirectory(string fullCandidate, string normalizedRoot)
    {
        string prefix = normalizedRoot + Path.DirectorySeparatorChar;
        return fullCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            FileAttributes attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsReparsePointDirectory(string path)
    {
        try
        {
            FileAttributes attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0
                && (attrs & FileAttributes.Directory) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static unsafe bool TryReadReparsePointTag(string path, out uint reparseTag)
    {
        reparseTag = 0;
        nint handle = CreateFileW(
            path,
            FileReadAttributes,
            FileShareAll,
            nint.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            nint.Zero);

        if (handle == nint.Zero || handle == InvalidHandleValue)
        {
            return false;
        }

        try
        {
            byte[] buffer = new byte[MaxReparseDataBufferSize];
            uint returned = 0;
            bool ok;
            fixed (byte* pOut = buffer)
            {
                ok = DeviceIoControl(
                    handle,
                    FsctlGetReparsePoint,
                    null,
                    0,
                    pOut,
                    (uint)buffer.Length,
                    out returned,
                    nint.Zero);
            }

            if (!ok || returned < 4)
            {
                return false;
            }

            reparseTag = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(0, 4));
            return true;
        }
        finally
        {
            _ = CloseHandle(handle);
        }
    }

    private static string GetLeaseFilePath(string junctionPath) => junctionPath + ".lease.json";

    private static SidecarLeaseRecord? TryReadSidecarLease(string leasePath)
    {
        if (!File.Exists(leasePath) || IsReparsePoint(leasePath))
        {
            return null;
        }

        try
        {
            string json = File.ReadAllText(leasePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<SidecarLeaseRecord>(json, LeaseJsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static void TryDeleteSidecarLeaseFile(string leasePath)
    {
        try
        {
            if (File.Exists(leasePath) && !IsReparsePoint(leasePath))
            {
                File.Delete(leasePath);
            }
        }
        catch
        {
            // Best-effort sidecar cleanup.
        }
    }

    internal sealed record SidecarLeaseRecord(
        int OwnerPid,
        string? OwnerProcessName,
        string? SessionId,
        string? TargetDirectory,
        DateTimeOffset CreatedAtUtc);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateDirectoryW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateDirectoryW(string lpPathName, nint lpSecurityAttributes);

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
    private static unsafe partial bool DeviceIoControl(
        nint hDevice,
        uint dwIoControlCode,
        byte* lpInBuffer,
        uint nInBufferSize,
        byte* lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        nint lpOverlapped);

    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);
}
