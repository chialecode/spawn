using System.Diagnostics;
using Xunit;

namespace Spawn.Core.UnitTests;

public sealed class ManagedChildProcessJobTests
{
    private const uint BreakawayOkFlag = 0x00000800;

    [Fact]
    public void Launch_SetsKillOnJobCloseWithoutBreakaway_AndDisposingReapsChildWithinOneSecond()
    {
        string comSpec = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
        if (!File.Exists(comSpec))
        {
            comSpec = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        }

        int childPid;
        using (ManagedChildProcessJob job = ManagedChildProcessJob.Launch(
            comSpec,
            "/c \"ping -n 30 127.0.0.1 >nul\"",
            Environment.SystemDirectory,
            createNoWindow: true,
            hideWindow: true))
        {
            childPid = job.ProcessId;
            Assert.True(childPid > 4, $"Expected valid child PID, got {childPid}.");

            uint flags = job.QueryConfiguredLimitFlags();
            Assert.NotEqual(0u, flags & ManagedChildProcessJob.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE);
            Assert.Equal(0u, flags & BreakawayOkFlag);
            Assert.False(job.TryCheckExited(out _));
            Assert.True(SafeProcessInspector.IsProcessAlive(childPid));
        }

        // After job handle closes (simulating disposal or parent crash), OS kernel must reap child < 1s.
        var sw = Stopwatch.StartNew();
        while (SafeProcessInspector.IsProcessAlive(childPid) && sw.Elapsed < TimeSpan.FromSeconds(1))
        {
            Thread.Sleep(25);
        }

        Assert.False(
            SafeProcessInspector.IsProcessAlive(childPid),
            $"Managed child PID {childPid} survived job close beyond {sw.Elapsed.TotalMilliseconds:0}ms.");
    }

    [Fact]
    public void QuoteArgumentAndBuildArgumentString_FollowsWindowsCommandLineToArgvWRules()
    {
        Assert.Equal("\"\"", ManagedChildProcessJob.QuoteArgument(""));
        Assert.Equal("--pipe", ManagedChildProcessJob.QuoteArgument("--pipe"));
        // Internal backslashes in paths with spaces MUST NOT be doubled.
        Assert.Equal("\"C:\\Program Files\\SPAWN\"", ManagedChildProcessJob.QuoteArgument("C:\\Program Files\\SPAWN"));
        // Trailing backslashes immediately before the closing quote MUST be doubled.
        Assert.Equal("\"C:\\Program Files\\SPAWN\\\\\"", ManagedChildProcessJob.QuoteArgument("C:\\Program Files\\SPAWN\\"));
        // UNC paths with spaces preserve leading \\ verbatim and double only trailing \.
        Assert.Equal("\"\\\\server\\share\\my folder\\\\\"", ManagedChildProcessJob.QuoteArgument("\\\\server\\share\\my folder\\"));
        // Embedded quotes and backslashes preceding quotes follow 2n+1 escaping.
        Assert.Equal("\"say \\\"hello\\\"\"", ManagedChildProcessJob.QuoteArgument("say \"hello\""));
        Assert.Equal("\"a\\\\\\\"b\"", ManagedChildProcessJob.QuoteArgument("a\\\"b"));
        Assert.Equal(
            "--pipe spawn-ipc \"C:\\Program Files\\SPAWN\" \"a b\"",
            ManagedChildProcessJob.BuildArgumentString(["--pipe", "spawn-ipc", "C:\\Program Files\\SPAWN", "a b"]));
    }
}
