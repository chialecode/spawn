using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Spawn.Core;

/// <summary>
/// Dedicated per-child Windows Job Object that launches a managed companion or helper process
/// atomically using <c>CREATE_SUSPENDED -&gt; AssignProcessToJobObject(KILL_ON_JOB_CLOSE) -&gt; ResumeThread</c>.
/// <para>
/// <b>Scope Boundary</b>: Intended strictly for SPAWN's own managed child/companion/helper processes
/// (such as <c>Spawn.OverlayHost.exe</c> or non-elevated worker/helper tools) so OS kernel cleanup
/// reaps the entire child tree on parent crash or disposal. <b>NEVER</b> use this class for player games
/// (game lifecycle tracking lives in <c>Spawn.Modules.Launcher.JobObjectProcessTracker</c> without kill-on-close).
/// </para>
/// </summary>
public sealed partial class ManagedChildProcessJob : IDisposable
{
    public const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    private const uint CreateSuspended = 0x00000004;
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint StartfUseShowWindow = 0x00000001;
    private const ushort SwHide = 0;
    private const int JobObjectExtendedLimitInformationClass = 9;
    private const uint StillActive = 259;
    private const uint WaitObject0 = 0x00000000;

    private readonly object _gate = new();
    private nint _jobHandle;
    private nint _processHandle;
    private int _disposed;

    public int ProcessId { get; }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private ManagedChildProcessJob(nint jobHandle, nint processHandle, int processId)
    {
        _jobHandle = jobHandle;
        _processHandle = processHandle;
        ProcessId = processId;
    }

    /// <summary>
    /// Atomically creates a non-inheritable Job Object configured with <see cref="JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE"/>,
    /// spawns <paramref name="executablePath"/> suspended (<c>CREATE_SUSPENDED</c>), assigns it to the job before any
    /// user-mode code executes, and resumes its primary thread (<c>ResumeThread</c>).
    /// If job assignment or thread resume fails, the suspended child is terminated immediately so zero orphans escape.
    /// </summary>
    public static ManagedChildProcessJob Launch(
        string executablePath,
        string? arguments = null,
        string? workingDirectory = null,
        bool createNoWindow = true,
        bool hideWindow = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("ManagedChildProcessJob requires Windows.");
        }

        string fullExePath = Path.GetFullPath(executablePath.Trim());
        string effectiveWorkDir = string.IsNullOrWhiteSpace(workingDirectory)
            ? (Path.GetDirectoryName(fullExePath) ?? Environment.CurrentDirectory)
            : Path.GetFullPath(workingDirectory.Trim());

        nint jobHandle = CreateJobObjectW(nint.Zero, null);
        if (jobHandle == nint.Zero)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "CreateJobObjectW failed for managed child process.");
        }

        nint processHandle = nint.Zero;
        nint threadHandle = nint.Zero;
        nint cmdLineBuffer = nint.Zero;

        try
        {
            // Strictly enforce kill-on-job-close with NO breakaway flags so managed children cannot escape reaping.
            JobObjectExtendedLimitInformation limits = default;
            limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;

            if (!SetInformationJobObjectExtendedLimit(
                    jobHandle,
                    JobObjectExtendedLimitInformationClass,
                    ref limits,
                    (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
            {
                throw new Win32Exception(
                    Marshal.GetLastPInvokeError(),
                    "SetInformationJobObject(JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE) failed.");
            }

            string commandLine = string.IsNullOrWhiteSpace(arguments)
                ? $"\"{fullExePath}\""
                : $"\"{fullExePath}\" {arguments}";
            cmdLineBuffer = Marshal.StringToHGlobalUni(commandLine);

            var si = new StartupInfoW
            {
                cb = (uint)Marshal.SizeOf<StartupInfoW>(),
            };
            if (hideWindow)
            {
                si.dwFlags = StartfUseShowWindow;
                si.wShowWindow = SwHide;
            }

            uint creationFlags = CreateSuspended | CreateUnicodeEnvironment;
            if (createNoWindow)
            {
                creationFlags |= CreateNoWindow;
            }

            bool created = CreateProcessW(
                fullExePath,
                cmdLineBuffer,
                nint.Zero,
                nint.Zero,
                bInheritHandles: false,
                dwCreationFlags: creationFlags,
                lpEnvironment: nint.Zero,
                lpCurrentDirectory: effectiveWorkDir,
                ref si,
                out ProcessInformation pi);

            if (!created)
            {
                throw new Win32Exception(
                    Marshal.GetLastPInvokeError(),
                    $"CreateProcessW(CREATE_SUSPENDED) failed for '{Path.GetFileName(fullExePath)}'.");
            }

            processHandle = pi.hProcess;
            threadHandle = pi.hThread;

            if (!AssignProcessToJobObject(jobHandle, processHandle))
            {
                int err = Marshal.GetLastPInvokeError();
                _ = TerminateProcess(processHandle, 1);
                throw new Win32Exception(
                    err,
                    $"AssignProcessToJobObject failed for PID {pi.dwProcessId}; suspended child was terminated.");
            }

            uint prevSuspendCount = ResumeThread(threadHandle);
            if (prevSuspendCount == uint.MaxValue)
            {
                int err = Marshal.GetLastPInvokeError();
                _ = TerminateJobObject(jobHandle, 1);
                throw new Win32Exception(
                    err,
                    $"ResumeThread failed for PID {pi.dwProcessId}; child job was terminated.");
            }

            _ = CloseHandle(threadHandle);
            threadHandle = nint.Zero;

            nint ownedJob = jobHandle;
            nint ownedProc = processHandle;
            jobHandle = nint.Zero;
            processHandle = nint.Zero;

            return new ManagedChildProcessJob(ownedJob, ownedProc, checked((int)pi.dwProcessId));
        }
        finally
        {
            if (cmdLineBuffer != nint.Zero)
            {
                Marshal.FreeHGlobal(cmdLineBuffer);
            }

            if (threadHandle != nint.Zero)
            {
                _ = CloseHandle(threadHandle);
            }

            if (processHandle != nint.Zero)
            {
                _ = CloseHandle(processHandle);
            }

            if (jobHandle != nint.Zero)
            {
                _ = TerminateJobObject(jobHandle, 1);
                _ = CloseHandle(jobHandle);
            }
        }
    }

    /// <summary>
    /// Queries the live OS kernel <c>BasicLimitInformation.LimitFlags</c> on this Job Object.
    /// </summary>
    public uint QueryConfiguredLimitFlags()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_jobHandle == nint.Zero, this);
            if (!QueryInformationJobObjectExtendedLimit(
                    _jobHandle,
                    JobObjectExtendedLimitInformationClass,
                    out JobObjectExtendedLimitInformation info,
                    (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>(),
                    out _))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "QueryInformationJobObject failed.");
            }

            return info.BasicLimitInformation.LimitFlags;
        }
    }

    public bool TryCheckExited(out int exitCode)
    {
        exitCode = 0;
        lock (_gate)
        {
            if (_processHandle == nint.Zero)
            {
                return true;
            }

            if (GetExitCodeProcess(_processHandle, out uint rawCode) && rawCode != StillActive)
            {
                exitCode = unchecked((int)rawCode);
                return true;
            }

            return false;
        }
    }

    public bool WaitForExit(TimeSpan timeout)
    {
        nint procHandle;
        lock (_gate)
        {
            procHandle = _processHandle;
        }

        if (procHandle == nint.Zero)
        {
            return true;
        }

        uint ms = timeout <= TimeSpan.Zero
            ? 0u
            : (uint)Math.Min(timeout.TotalMilliseconds, int.MaxValue);
        return WaitForSingleObject(procHandle, ms) == WaitObject0;
    }

    public void TerminateNow()
    {
        lock (_gate)
        {
            if (_jobHandle != nint.Zero)
            {
                _ = TerminateJobObject(_jobHandle, 1);
            }
        }
    }

    public static string QuoteArgument(string arg)
    {
        if (string.IsNullOrEmpty(arg))
        {
            return "\"\"";
        }

        bool needsQuotes = false;
        foreach (char c in arg)
        {
            if (char.IsWhiteSpace(c) || c == '"')
            {
                needsQuotes = true;
                break;
            }
        }

        if (!needsQuotes)
        {
            return arg;
        }

        // Standard Windows CommandLineToArgvW / MSVCRT quoting rules:
        // backslashes are literal unless immediately followed by '"' or the closing '"'.
        var sb = new StringBuilder(arg.Length + 4);
        sb.Append('"');
        int backslashCount = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                backslashCount++;
            }
            else if (c == '"')
            {
                sb.Append('\\', (backslashCount * 2) + 1);
                sb.Append('"');
                backslashCount = 0;
            }
            else
            {
                if (backslashCount > 0)
                {
                    sb.Append('\\', backslashCount);
                    backslashCount = 0;
                }

                sb.Append(c);
            }
        }

        if (backslashCount > 0)
        {
            sb.Append('\\', backslashCount * 2);
        }

        sb.Append('"');
        return sb.ToString();
    }

    public static string BuildArgumentString(IEnumerable<string> arguments) =>
        string.Join(' ', arguments.Select(QuoteArgument));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        nint jobToClose;
        nint procToClose;
        lock (_gate)
        {
            jobToClose = _jobHandle;
            _jobHandle = nint.Zero;
            procToClose = _processHandle;
            _processHandle = nint.Zero;
        }

        if (jobToClose != nint.Zero)
        {
            // Closing the handle enforces JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE immediately in the OS kernel.
            _ = CloseHandle(jobToClose);
        }

        if (procToClose != nint.Zero)
        {
            _ = CloseHandle(procToClose);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoW
    {
        public uint cb;
        public nint lpReserved;
        public nint lpDesktop;
        public nint lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public nint lpReserved2;
        public nint hStdInput;
        public nint hStdOutput;
        public nint hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint hProcess;
        public nint hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [LibraryImport("kernel32.dll", EntryPoint = "SetInformationJobObject", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObjectExtendedLimit(
        nint hJob,
        int jobObjectInformationClass,
        ref JobObjectExtendedLimitInformation lpJobObjectInformation,
        uint cbJobObjectInformationLength);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryInformationJobObjectExtendedLimit(
        nint hJob,
        int jobObjectInformationClass,
        out JobObjectExtendedLimitInformation lpJobObjectInformation,
        uint cbJobObjectInformationLength,
        out uint lpReturnLength);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessW(
        string? lpApplicationName,
        nint lpCommandLine,
        nint lpProcessAttributes,
        nint lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        nint lpEnvironment,
        string? lpCurrentDirectory,
        ref StartupInfoW lpStartupInfo,
        out ProcessInformation lpProcessInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint ResumeThread(nint hThread);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(nint hProcess, uint uExitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(nint hJob, uint uExitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(nint hProcess, out uint lpExitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);
}
