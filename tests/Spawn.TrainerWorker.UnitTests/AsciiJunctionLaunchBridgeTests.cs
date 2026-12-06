using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Core.AntiCheat;
using Spawn.Core.Ipc;
using Xunit;

namespace Spawn.TrainerWorker.UnitTests;

/// <summary>
/// Offline, foreground-quiet, real-NTFS isolated temp-dir verification for Issue #119:
/// pure-ASCII pass-through, 8.3 short-path preference, Win32 <c>FSCTL_SET_REPARSE_POINT</c>
/// temporary pure-ASCII NTFS Directory Junction fallback, SHA-256 re-verification through the junction,
/// ironclad non-recursive <c>RemoveDirectoryW</c> teardown, crash orphan recovery, and end-to-end
/// <see cref="TrainerWorkerApplication"/> integration.
/// </summary>
public sealed class AsciiJunctionLaunchBridgeTests
{
    [Fact]
    public void PrepareLaunchPath_PureAsciiPath_PassesThroughWithoutCreatingJunction()
    {
        using var fixture = new IsolatedJunctionTestFixture();
        string targetDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "ascii-trainer"));
        string exePath = IsolatedJunctionTestFixture.StageDummyFile(targetDir, "Trainer.exe", "MZ-pure-ascii-test");
        string sha256 = TrainerLaunchValidator.ComputeFileSha256Hex(exePath);

        var bridge = new AsciiJunctionLaunchBridge(
            shortPathResolver: static _ => throw new InvalidOperationException("Short-path resolver must not run for pure-ASCII paths."),
            explicitBaseDirectories: [fixture.JunctionBaseDir]);

        using AsciiJunctionLaunchLease lease = bridge.PrepareLaunchPath(exePath, targetDir, sha256, "sess-ascii");

        Assert.Equal(AsciiLaunchPathMode.OriginalPureAscii, lease.Mode);
        Assert.Equal(exePath, lease.LaunchExecutablePath);
        Assert.Equal(targetDir, lease.LaunchWorkingDirectory);
        Assert.Null(lease.JunctionPath);
        Assert.False(lease.Sha256VerificationFailed);
        Assert.False(Directory.Exists(fixture.JunctionBaseDir));
    }

    [Fact]
    public void PrepareLaunchPath_ShortPath83Available_UsesShortPathWithoutCreatingJunction()
    {
        using var fixture = new IsolatedJunctionTestFixture();
        string nonAsciiDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "中文修改器目录"));
        string nonAsciiExe = IsolatedJunctionTestFixture.StageDummyFile(nonAsciiDir, "Trainer.exe", "MZ-short-path-test");
        string sha256 = TrainerLaunchValidator.ComputeFileSha256Hex(nonAsciiExe);

        // Simulate an NTFS volume returning valid pure-ASCII 8.3 aliases for the target directory & executable.
        string simulatedShortDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "SHORTD~1"));
        string simulatedShortExe = IsolatedJunctionTestFixture.StageDummyFile(simulatedShortDir, "TRAINE~1.EXE", "MZ-short-path-test");

        var bridge = new AsciiJunctionLaunchBridge(
            shortPathResolver: path => string.Equals(path, nonAsciiExe, StringComparison.OrdinalIgnoreCase)
                ? simulatedShortExe
                : string.Equals(path, nonAsciiDir, StringComparison.OrdinalIgnoreCase)
                    ? simulatedShortDir
                    : null,
            explicitBaseDirectories: [fixture.JunctionBaseDir]);

        using AsciiJunctionLaunchLease lease = bridge.PrepareLaunchPath(nonAsciiExe, nonAsciiDir, sha256, "sess-short83");

        Assert.Equal(AsciiLaunchPathMode.ShortPath83, lease.Mode);
        Assert.Equal(simulatedShortExe, lease.LaunchExecutablePath);
        Assert.Equal(simulatedShortDir, lease.LaunchWorkingDirectory);
        Assert.True(SpawnPaths.IsPureAsciiPath(lease.LaunchExecutablePath));
        Assert.True(SpawnPaths.IsPureAsciiPath(lease.LaunchWorkingDirectory));
        Assert.Null(lease.JunctionPath);
        Assert.False(lease.Sha256VerificationFailed);
        Assert.False(Directory.Exists(fixture.JunctionBaseDir));
    }

    [Fact]
    public void PrepareLaunchPath_NonAsciiDirectoryWithShortPathUnavailable_CreatesRealNtfsJunctionVerifiesSha256AndPreservesTargetOnDispose()
    {
        using var fixture = new IsolatedJunctionTestFixture();
        string nonAsciiDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "中文沙箱", "中文修改器目录"));
        string exePath = IsolatedJunctionTestFixture.StageDummyFile(nonAsciiDir, "LegacyTrainer.exe", "MZ-real-ntfs-junction-payload");
        string sentinelPath = IsolatedJunctionTestFixture.StageDummyFile(nonAsciiDir, "sentinel.txt", "DO-NOT-DELETE-SENTINEL");
        string nestedDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(nonAsciiDir, "nested", "sub"));
        string nestedFile = IsolatedJunctionTestFixture.StageDummyFile(nestedDir, "config.ini", "[Settings]\nOnLoadMusic=False\n");
        string readOnlyFile = IsolatedJunctionTestFixture.StageDummyFile(nonAsciiDir, "readonly.dat", "READONLY-BYTES");
        File.SetAttributes(readOnlyFile, FileAttributes.ReadOnly);

        string sha256 = TrainerLaunchValidator.ComputeFileSha256Hex(exePath);

        var bridge = new AsciiJunctionLaunchBridge(
            shortPathResolver: static _ => null,
            explicitBaseDirectories: [fixture.JunctionBaseDir]);

        string? createdJunctionPath;
        string? createdLeasePath;

        // Also hold TrainerLaunchValidator's deny-write TOCTOU lock simultaneously to prove full coexistence.
        using (FileStream? imageLock = TrainerLaunchValidator.OpenVerifiedImageLock(exePath, sha256))
        {
            Assert.NotNull(imageLock);

            using AsciiJunctionLaunchLease lease = bridge.PrepareLaunchPath(exePath, nonAsciiDir, sha256, "sess-ntfs");
            createdJunctionPath = lease.JunctionPath;
            createdLeasePath = lease.LeaseMetadataPath;

            Assert.Equal(AsciiLaunchPathMode.TemporaryNtfsJunction, lease.Mode);
            Assert.False(lease.Sha256VerificationFailed);
            Assert.False(lease.HasNonAsciiFileName);
            Assert.NotNull(createdJunctionPath);
            Assert.True(SpawnPaths.IsPureAsciiPath(createdJunctionPath));
            Assert.True(SpawnPaths.IsPureAsciiPath(lease.LaunchExecutablePath));
            Assert.True(SpawnPaths.IsPureAsciiPath(lease.LaunchWorkingDirectory));
            Assert.Equal(createdJunctionPath, lease.LaunchWorkingDirectory);
            Assert.Equal(Path.Combine(createdJunctionPath!, "LegacyTrainer.exe"), lease.LaunchExecutablePath);

            // Verify real kernel NTFS Directory Junction reparse attributes and target.
            FileAttributes attrs = File.GetAttributes(createdJunctionPath!);
            Assert.NotEqual(0, (int)(attrs & FileAttributes.ReparsePoint));
            Assert.NotEqual(0, (int)(attrs & FileAttributes.Directory));
            Assert.True(AsciiJunctionLaunchBridge.IsNtfsMountPoint(createdJunctionPath!));
            Assert.True(AsciiJunctionLaunchBridge.TryReadMountPointTarget(createdJunctionPath!, out string? resolvedTarget));
            Assert.Equal(nonAsciiDir, resolvedTarget, StringComparer.OrdinalIgnoreCase);

            // Verify target executable & files are readable through the junction with exact SHA-256.
            Assert.True(File.Exists(lease.LaunchExecutablePath));
            Assert.Equal(sha256, TrainerLaunchValidator.ComputeFileSha256Hex(lease.LaunchExecutablePath));
            Assert.Equal("DO-NOT-DELETE-SENTINEL", File.ReadAllText(Path.Combine(createdJunctionPath!, "sentinel.txt"), Encoding.UTF8));
            Assert.NotNull(createdLeasePath);
            Assert.True(File.Exists(createdLeasePath!));

            // Explicitly test idempotent double-Dispose.
            lease.Dispose();
            lease.Dispose();
        }

        // After Dispose: junction shell & sidecar lease MUST be gone.
        Assert.False(Directory.Exists(createdJunctionPath!));
        Assert.False(AsciiJunctionLaunchBridge.IsNtfsMountPoint(createdJunctionPath!));
        Assert.False(File.Exists(createdLeasePath!));

        // CRITICAL RED LINE: every single real file and nested subdirectory inside the sandbox MUST survive 100% intact.
        Assert.True(Directory.Exists(nonAsciiDir));
        Assert.True(File.Exists(exePath));
        Assert.Equal(sha256, TrainerLaunchValidator.ComputeFileSha256Hex(exePath));
        Assert.Equal("DO-NOT-DELETE-SENTINEL", File.ReadAllText(sentinelPath, Encoding.UTF8));
        Assert.Equal("[Settings]\nOnLoadMusic=False\n", File.ReadAllText(nestedFile, Encoding.UTF8));
        Assert.Equal("READONLY-BYTES", File.ReadAllText(readOnlyFile, Encoding.UTF8));

        // Clear read-only attribute so temp fixture teardown can clean up normally.
        File.SetAttributes(readOnlyFile, FileAttributes.Normal);
    }

    [Fact]
    public void PrepareLaunchPath_NonAsciiDirectoryAndNonAsciiFileName_CreatesRealNtfsJunctionPreservesOriginalExeAndReportsDiagnostic()
    {
        using var fixture = new IsolatedJunctionTestFixture();
        string nonAsciiDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "中文修改器目录"));
        string exePath = IsolatedJunctionTestFixture.StageDummyFile(nonAsciiDir, "测试修改器.exe", "MZ-non-ascii-filename-payload");
        string sentinelPath = IsolatedJunctionTestFixture.StageDummyFile(nonAsciiDir, "keep-me.txt", "INTACT");
        string sha256 = TrainerLaunchValidator.ComputeFileSha256Hex(exePath);

        var bridge = new AsciiJunctionLaunchBridge(
            shortPathResolver: static _ => null,
            explicitBaseDirectories: [fixture.JunctionBaseDir]);

        string? junctionPath;
        using (AsciiJunctionLaunchLease lease = bridge.PrepareLaunchPath(exePath, nonAsciiDir, sha256, "sess-cn-exe"))
        {
            junctionPath = lease.JunctionPath;

            Assert.Equal(AsciiLaunchPathMode.TemporaryNtfsJunction, lease.Mode);
            Assert.False(lease.Sha256VerificationFailed);
            Assert.True(lease.HasNonAsciiFileName);
            Assert.NotNull(junctionPath);
            Assert.True(SpawnPaths.IsPureAsciiPath(lease.LaunchWorkingDirectory));
            Assert.StartsWith(junctionPath! + Path.DirectorySeparatorChar, lease.LaunchExecutablePath, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(lease.LaunchExecutablePath));
            Assert.Equal(sha256, TrainerLaunchValidator.ComputeFileSha256Hex(lease.LaunchExecutablePath));
            Assert.False(string.IsNullOrWhiteSpace(lease.DiagnosticMessage));
        }

        Assert.False(Directory.Exists(junctionPath!));
        Assert.True(File.Exists(exePath));
        Assert.Equal(sha256, TrainerLaunchValidator.ComputeFileSha256Hex(exePath));
        Assert.Equal("INTACT", File.ReadAllText(sentinelPath, Encoding.UTF8));
    }

    [Fact]
    public void PrepareLaunchPath_Sha256MismatchThroughJunction_TearsDownJunctionAndFailsClosed()
    {
        using var fixture = new IsolatedJunctionTestFixture();
        string nonAsciiDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "中文校验失败目录"));
        string exePath = IsolatedJunctionTestFixture.StageDummyFile(nonAsciiDir, "Trainer.exe", "MZ-actual-bytes");
        string wrongSha = new string('f', 64);

        var bridge = new AsciiJunctionLaunchBridge(
            shortPathResolver: static _ => null,
            explicitBaseDirectories: [fixture.JunctionBaseDir]);

        using AsciiJunctionLaunchLease lease = bridge.PrepareLaunchPath(exePath, nonAsciiDir, wrongSha, "sess-badhash");

        Assert.True(lease.Sha256VerificationFailed);
        Assert.Null(lease.JunctionPath);
        Assert.Empty(Directory.GetFileSystemEntries(fixture.JunctionBaseDir));
        Assert.True(File.Exists(exePath));
    }

    [Fact]
    public void TryRemoveJunctionNonRecursive_RefusesRegularNonReparseDirectories()
    {
        using var fixture = new IsolatedJunctionTestFixture();
        string emptyRegularDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "regular-empty"));
        string nonEmptyRegularDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "regular-nonempty"));
        string sentinelFile = IsolatedJunctionTestFixture.StageDummyFile(nonEmptyRegularDir, "important.sav", "SAVE-DATA");

        Assert.False(AsciiJunctionLaunchBridge.IsNtfsMountPoint(emptyRegularDir));
        Assert.False(AsciiJunctionLaunchBridge.IsNtfsMountPoint(nonEmptyRegularDir));

        Assert.False(AsciiJunctionLaunchBridge.TryRemoveJunctionNonRecursive(emptyRegularDir));
        Assert.False(AsciiJunctionLaunchBridge.TryRemoveJunctionNonRecursive(nonEmptyRegularDir));

        Assert.True(Directory.Exists(emptyRegularDir));
        Assert.True(Directory.Exists(nonEmptyRegularDir));
        Assert.Equal("SAVE-DATA", File.ReadAllText(sentinelFile, Encoding.UTF8));
    }

    [Fact]
    public void CleanupStaleJunctions_RemovesDeadPidAndDanglingOrphans_SkipsLivePidAndRegularDirectories()
    {
        using var fixture = new IsolatedJunctionTestFixture();
        Directory.CreateDirectory(fixture.JunctionBaseDir);

        // 1. Dead-PID orphan junction pointing to a real non-empty sandbox directory.
        string deadTargetDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "中文目标_dead"));
        string deadSentinel = IsolatedJunctionTestFixture.StageDummyFile(deadTargetDir, "trainer.dat", "MUST-SURVIVE");
        string deadNested = IsolatedJunctionTestFixture.StageDummyFile(
            IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(deadTargetDir, "sub")),
            "inner.txt",
            "NESTED-SURVIVE");
        string deadJunction = Path.Combine(fixture.JunctionBaseDir, "j_999999_deadbeef");
        (bool deadCreated, int deadErr) = AsciiJunctionLaunchBridge.CreateNtfsDirectoryJunctionWin32(deadJunction, deadTargetDir);
        Assert.True(deadCreated, $"Failed to create dead-PID test junction (Win32 error {deadErr}).");
        string deadLeaseFile = deadJunction + ".lease.json";
        File.WriteAllText(
            deadLeaseFile,
            JsonSerializer.Serialize(new AsciiJunctionLaunchBridge.SidecarLeaseRecord(999999, "Spawn.TrainerWorker.exe", "old-sess", deadTargetDir, DateTimeOffset.UtcNow)),
            Encoding.UTF8);

        // 2. Dangling dead-PID orphan junction whose target directory no longer exists.
        string vanishedTargetDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "中文目标_vanished"));
        string danglingJunction = Path.Combine(fixture.JunctionBaseDir, "j_999998_cafebabe");
        (bool danglingCreated, int danglingErr) = AsciiJunctionLaunchBridge.CreateNtfsDirectoryJunctionWin32(danglingJunction, vanishedTargetDir);
        Assert.True(danglingCreated, $"Failed to create dangling test junction (Win32 error {danglingErr}).");
        Directory.Delete(vanishedTargetDir, recursive: false);

        // 3. Live-PID junction owned by the currently running process -> MUST be skipped.
        string liveTargetDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "中文目标_live"));
        string liveJunction = Path.Combine(fixture.JunctionBaseDir, $"j_{Environment.ProcessId}_11223344");
        (bool liveCreated, int liveErr) = AsciiJunctionLaunchBridge.CreateNtfsDirectoryJunctionWin32(liveJunction, liveTargetDir);
        Assert.True(liveCreated, $"Failed to create live-PID test junction (Win32 error {liveErr}).");
        string liveLeaseFile = liveJunction + ".lease.json";
        File.WriteAllText(
            liveLeaseFile,
            JsonSerializer.Serialize(new AsciiJunctionLaunchBridge.SidecarLeaseRecord(Environment.ProcessId, Path.GetFileName(Environment.ProcessPath), "live-sess", liveTargetDir, DateTimeOffset.UtcNow)),
            Encoding.UTF8);

        // 4. Regular (non-reparse) directory intentionally named like a junction -> MUST be skipped.
        string fakeRegularDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.JunctionBaseDir, "j_999997_00112233"));
        string fakeRegularSentinel = IsolatedJunctionTestFixture.StageDummyFile(fakeRegularDir, "not-a-junction.txt", "KEEP-REGULAR");

        // 5. Dangling orphaned lease file whose junction was already removed.
        string orphanLeaseFile = Path.Combine(fixture.JunctionBaseDir, "j_999996_abcdef01.lease.json");
        File.WriteAllText(
            orphanLeaseFile,
            JsonSerializer.Serialize(new AsciiJunctionLaunchBridge.SidecarLeaseRecord(999996, "Spawn.TrainerWorker.exe", "gone", null, DateTimeOffset.UtcNow)),
            Encoding.UTF8);

        try
        {
            var bridge = new AsciiJunctionLaunchBridge(explicitBaseDirectories: [fixture.JunctionBaseDir]);
            StaleJunctionCleanupReport report = bridge.CleanupStaleJunctions();

            Assert.Equal(2, report.RemovedCount);
            Assert.Equal(1, report.SkippedLiveCount);
            Assert.Equal(1, report.SkippedNonReparseCount);
            Assert.Equal(0, report.FailedCount);

            // Dead-PID & dangling junctions removed; real target files 100% preserved!
            Assert.False(Directory.Exists(deadJunction));
            Assert.False(File.Exists(deadLeaseFile));
            Assert.False(Directory.Exists(danglingJunction));
            Assert.False(AsciiJunctionLaunchBridge.IsNtfsMountPoint(danglingJunction));
            Assert.Equal("MUST-SURVIVE", File.ReadAllText(deadSentinel, Encoding.UTF8));
            Assert.Equal("NESTED-SURVIVE", File.ReadAllText(deadNested, Encoding.UTF8));

            // Live-PID junction and regular directory untouched!
            Assert.True(AsciiJunctionLaunchBridge.IsNtfsMountPoint(liveJunction));
            Assert.True(File.Exists(liveLeaseFile));
            Assert.True(Directory.Exists(fakeRegularDir));
            Assert.Equal("KEEP-REGULAR", File.ReadAllText(fakeRegularSentinel, Encoding.UTF8));

            // Orphaned sidecar lease file swept.
            Assert.False(File.Exists(orphanLeaseFile));
        }
        finally
        {
            // Explicitly remove the live-PID junction non-recursively before fixture disposal.
            _ = AsciiJunctionLaunchBridge.TryRemoveJunctionNonRecursive(liveJunction);
        }
    }

    [Fact]
    public void PrepareLaunchPath_GracefulFallback_WhenBaseDirectoryInvalidOrJunctionCreationFails()
    {
        using var fixture = new IsolatedJunctionTestFixture();
        string nonAsciiDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "中文降级测试"));
        string exePath = IsolatedJunctionTestFixture.StageDummyFile(nonAsciiDir, "Trainer.exe", "MZ-fallback-test");
        string sha256 = TrainerLaunchValidator.ComputeFileSha256Hex(exePath);

        // Case 1: Only non-ASCII base directory available -> graceful fallback, no crash.
        string nonAsciiBase = Path.Combine(fixture.RootDir, "中文临时根目录", "spawn_tr_j");
        var nonAsciiBaseBridge = new AsciiJunctionLaunchBridge(
            shortPathResolver: static _ => null,
            explicitBaseDirectories: [nonAsciiBase]);

        using (AsciiJunctionLaunchLease fallback1 = nonAsciiBaseBridge.PrepareLaunchPath(exePath, nonAsciiDir, sha256, "sess-fb1"))
        {
            Assert.Equal(AsciiLaunchPathMode.FallbackOriginalPath, fallback1.Mode);
            Assert.Equal(exePath, fallback1.LaunchExecutablePath);
            Assert.Equal(nonAsciiDir, fallback1.LaunchWorkingDirectory);
            Assert.Null(fallback1.JunctionPath);
            Assert.False(fallback1.Sha256VerificationFailed);
            Assert.False(string.IsNullOrWhiteSpace(fallback1.DiagnosticMessage));
        }

        // Case 2: Junction creator fails (e.g., non-NTFS / ERROR_INVALID_FUNCTION = 1) -> graceful fallback.
        var failedCreatorBridge = new AsciiJunctionLaunchBridge(
            shortPathResolver: static _ => null,
            explicitBaseDirectories: [fixture.JunctionBaseDir],
            junctionCreator: static (_, _) => (false, 1));

        using (AsciiJunctionLaunchLease fallback2 = failedCreatorBridge.PrepareLaunchPath(exePath, nonAsciiDir, sha256, "sess-fb2"))
        {
            Assert.Equal(AsciiLaunchPathMode.FallbackOriginalPath, fallback2.Mode);
            Assert.Equal(exePath, fallback2.LaunchExecutablePath);
            Assert.Equal(nonAsciiDir, fallback2.LaunchWorkingDirectory);
            Assert.Null(fallback2.JunctionPath);
            Assert.Contains("Win32 错误 1", fallback2.DiagnosticMessage, StringComparison.Ordinal);
        }

        // Case 3: First candidate is non-ASCII (skipped), second candidate is valid pure-ASCII NTFS -> succeeds on second!
        var multiBaseBridge = new AsciiJunctionLaunchBridge(
            shortPathResolver: static _ => null,
            explicitBaseDirectories: [nonAsciiBase, fixture.JunctionBaseDir]);

        using (AsciiJunctionLaunchLease multiLease = multiBaseBridge.PrepareLaunchPath(exePath, nonAsciiDir, sha256, "sess-fb3"))
        {
            Assert.Equal(AsciiLaunchPathMode.TemporaryNtfsJunction, multiLease.Mode);
            Assert.NotNull(multiLease.JunctionPath);
            Assert.StartsWith(fixture.JunctionBaseDir + Path.DirectorySeparatorChar, multiLease.JunctionPath!, StringComparison.OrdinalIgnoreCase);
            Assert.True(SpawnPaths.IsPureAsciiPath(multiLease.LaunchExecutablePath));
        }
    }

    [Fact]
    public void DiscoverDefaultPureAsciiBaseDirectories_ReturnsOnlyPureAsciiSpawnTrJPaths()
    {
        IReadOnlyList<string> candidates = AsciiJunctionLaunchBridge.DiscoverDefaultPureAsciiBaseDirectories();

        Assert.NotEmpty(candidates);
        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in candidates)
        {
            Assert.True(Path.IsPathFullyQualified(dir), $"Expected fully qualified path: {dir}");
            Assert.True(SpawnPaths.IsPureAsciiPath(dir), $"Expected pure-ASCII path: {dir}");
            Assert.Equal(AsciiJunctionLaunchBridge.JunctionRootFolderName, Path.GetFileName(dir));
            Assert.True(distinct.Add(dir), $"Duplicate base directory candidate returned: {dir}");
        }
    }

    [Fact]
    public void PrepareLaunchPath_AncestorWorkingDirectoryWithPureAsciiSubpath_BridgesBothViaSingleJunction()
    {
        using var fixture = new IsolatedJunctionTestFixture();
        string workDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "中文工作根"));
        string binDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(workDir, "bin"));
        string exePath = IsolatedJunctionTestFixture.StageDummyFile(binDir, "Trainer.exe", "MZ-ancestor-workdir");
        string sha256 = TrainerLaunchValidator.ComputeFileSha256Hex(exePath);

        var bridge = new AsciiJunctionLaunchBridge(
            shortPathResolver: static _ => null,
            explicitBaseDirectories: [fixture.JunctionBaseDir]);

        string? junctionPath;
        using (AsciiJunctionLaunchLease lease = bridge.PrepareLaunchPath(exePath, workDir, sha256, "sess-ancestor"))
        {
            junctionPath = lease.JunctionPath;
            Assert.Equal(AsciiLaunchPathMode.TemporaryNtfsJunction, lease.Mode);
            Assert.NotNull(junctionPath);
            Assert.Equal(junctionPath, lease.LaunchWorkingDirectory);
            Assert.Equal(Path.Combine(junctionPath!, "bin", "Trainer.exe"), lease.LaunchExecutablePath);
            Assert.True(SpawnPaths.IsPureAsciiPath(lease.LaunchExecutablePath));
            Assert.True(SpawnPaths.IsPureAsciiPath(lease.LaunchWorkingDirectory));
            Assert.Equal(sha256, TrainerLaunchValidator.ComputeFileSha256Hex(lease.LaunchExecutablePath));
        }

        Assert.False(Directory.Exists(junctionPath!));
        Assert.Equal(sha256, TrainerLaunchValidator.ComputeFileSha256Hex(exePath));
    }

    [Fact]
    public async Task TrainerWorkerApplication_NonAsciiSandbox_CleansUpJunctionOnStartupOrphanNaturalExitFailedLaunchAndStop()
    {
        using var fixture = new IsolatedJunctionTestFixture();
        Directory.CreateDirectory(fixture.JunctionBaseDir);

        // Pre-plant a stale dead-PID orphan junction to verify TrainerWorkerApplication sweeps it at startup!
        string orphanTarget = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "启动清理目标"));
        string orphanSentinel = IsolatedJunctionTestFixture.StageDummyFile(orphanTarget, "keep.txt", "ORPHAN-TARGET-SAFE");
        string orphanJunction = Path.Combine(fixture.JunctionBaseDir, "j_999999_deadbeef");
        (bool orphanOk, int orphanErr) = AsciiJunctionLaunchBridge.CreateNtfsDirectoryJunctionWin32(orphanJunction, orphanTarget);
        Assert.True(orphanOk, $"Failed to create startup orphan junction (Win32 error {orphanErr}).");

        // Build an isolated sandbox whose SandboxRoot itself contains Chinese characters.
        string nonAsciiDataRoot = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "中文用户数据"));
        SpawnPaths paths = SpawnPaths.CreateIsolated(nonAsciiDataRoot);
        paths.EnsureDirectoriesExist();

        string pipeName = paths.CreateTrainerSessionPipeName();
        string currentExe = Environment.ProcessPath!;
        int currentPid = Environment.ProcessId;

        await using var server = new TrainerPipeServer(new TrainerPipeServerOptions
        {
            PipeName = pipeName,
            ExpectedWorkerExecutablePaths = [currentExe],
        });
        server.StartListening();

        var sessionEndedEvents = new ConcurrentQueue<TrainerSessionEndedNotification>();
        var naturalExitTcs = new TaskCompletionSource<TrainerSessionEndedNotification>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.RegisterNotificationHandler<TrainerSessionEndedNotification>(
            TrainerIpcMethods.SessionEnded,
            (notification, _) =>
            {
                if (notification is not null)
                {
                    sessionEndedEvents.Enqueue(notification);
                    if (notification.SessionId == "sess-natural")
                    {
                        naturalExitTcs.TrySetResult(notification);
                    }
                }

                return Task.CompletedTask;
            });

        var bridge = new AsciiJunctionLaunchBridge(
            shortPathResolver: static _ => null,
            explicitBaseDirectories: [fixture.JunctionBaseDir]);

        var app = new TrainerWorkerApplication(
            new TrainerWorkerCliOptions(currentPid, pipeName, server.LaunchNonce, currentExe),
            antiCheatProbe: new CleanAntiCheatProbe(),
            junctionBridge: bridge);

        Task<int> workerRunTask = app.RunAsync();
        _ = await server.WaitForAuthenticatedClientAsync(currentPid, TimeSpan.FromSeconds(5));

        // 0. Post-auth startup orphan sweep MUST remove the stale dead-PID junction and preserve target files!
        bool orphanSwept = await WaitUntilAsync(() => !Directory.Exists(orphanJunction), TimeSpan.FromSeconds(3));
        Assert.True(orphanSwept, "Expected post-auth startup orphan sweep to remove stale dead-PID junction.");
        Assert.Equal("ORPHAN-TARGET-SAFE", File.ReadAllText(orphanSentinel, Encoding.UTF8));

        // 1. Natural trainer exit: stage TestStub inside a Chinese subdirectory with a stop-signal file.
        string pidDir1 = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "pids-natural"));
        string stopSignal1 = Path.Combine(fixture.RootDir, "stop-natural.flag");
        string stubDir1 = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(paths.TrainerSandboxDirectory, "中文游戏", "中文修改器_自然退出"));
        string stubExe1 = IsolatedJunctionTestFixture.StageTestStub(stubDir1, new
        {
            depth = 0,
            childrenPerNode = 0,
            pidDirectory = pidDir1,
            stopSignalFile = stopSignal1,
            maxLifetimeMs = 20000,
        });
        string sentinel1 = IsolatedJunctionTestFixture.StageDummyFile(stubDir1, "sentinel.txt", "NATURAL-EXIT-SAFE");
        string sha1 = TrainerLaunchValidator.ComputeFileSha256Hex(stubExe1);

        TrainerLaunchResponse? launch1 = await server.InvokeAsync<TrainerLaunchRequest, TrainerLaunchResponse>(
            TrainerIpcMethods.Launch,
            new TrainerLaunchRequest
            {
                SessionId = "sess-natural",
                SandboxRoot = paths.TrainerSandboxDirectory,
                SandboxRelativePath = Path.GetRelativePath(paths.TrainerSandboxDirectory, stubExe1),
                Sha256 = sha1,
                HideOriginalWindow = true,
            });
        Assert.NotNull(launch1);
        Assert.True(launch1!.Succeeded, launch1.ErrorMessage);
        Assert.True(launch1.TrainerPid > 4);

        AsciiJunctionLaunchLease? activeLease1 = app.ActiveJunctionLease;
        Assert.NotNull(activeLease1);
        Assert.Equal(AsciiLaunchPathMode.TemporaryNtfsJunction, activeLease1!.Mode);
        Assert.NotNull(activeLease1.JunctionPath);
        Assert.False(activeLease1.IsLaunchLockHeld);
        Assert.True(SpawnPaths.IsPureAsciiPath(activeLease1.LaunchExecutablePath));
        Assert.True(SpawnPaths.IsPureAsciiPath(activeLease1.LaunchWorkingDirectory));
        Assert.True(AsciiJunctionLaunchBridge.IsNtfsMountPoint(activeLease1.JunctionPath!));

        // Wait until TestStub writes its PID file (proving it ran and read teststub.config.json via the junction!).
        int[] pids1 = await TrainerSandboxJobAndWorkerTests.WaitForPidCountAsync(pidDir1, 1, TimeSpan.FromSeconds(15));
        Assert.Contains(launch1.TrainerPid, pids1);

        // Verify 0x1000 image path inspection resolves back inside TrainerSandboxDirectory for TrainerAudioController matching.
        string? observedImagePath = SafeProcessInspector.TryGetProcessExecutablePath(launch1.TrainerPid);
        Assert.False(string.IsNullOrWhiteSpace(observedImagePath));
        string normalizedSandboxPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.TrainerSandboxDirectory))
            + Path.DirectorySeparatorChar;
        Assert.StartsWith(normalizedSandboxPrefix, Path.GetFullPath(observedImagePath!), StringComparison.OrdinalIgnoreCase);

        string junctionPath1 = activeLease1.JunctionPath!;

        // Trigger natural exit of TestStub -> ActiveProcessZero must tear down the temporary junction BEFORE SessionEnded!
        File.WriteAllText(stopSignal1, "stop", Encoding.UTF8);
        TrainerSessionEndedNotification ended1 = await naturalExitTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(TrainerShutdownReason.TrainerExitedNaturally, ended1.Reason);

        Assert.False(Directory.Exists(junctionPath1));
        Assert.Null(app.ActiveJunctionLease);
        Assert.True(File.Exists(stubExe1));
        Assert.Equal(sha1, TrainerLaunchValidator.ComputeFileSha256Hex(stubExe1));
        Assert.Equal("NATURAL-EXIT-SAFE", File.ReadAllText(sentinel1, Encoding.UTF8));

        _ = await server.InvokeAsync<TrainerStopRequest, TrainerStopResponse>(
            TrainerIpcMethods.Stop,
            new TrainerStopRequest { SessionId = "sess-natural", GracefulTimeoutMs = 150 });
        Assert.Equal(0, await workerRunTask.WaitAsync(TimeSpan.FromSeconds(5)));

        // --- Fresh Worker #2: verify launch failure tears down junction immediately ---
        string pipeName2 = paths.CreateTrainerSessionPipeName();
        await using var server2 = new TrainerPipeServer(new TrainerPipeServerOptions
        {
            PipeName = pipeName2,
            ExpectedWorkerExecutablePaths = [currentExe],
        });
        server2.StartListening();

        var app2 = new TrainerWorkerApplication(
            new TrainerWorkerCliOptions(currentPid, pipeName2, server2.LaunchNonce, currentExe),
            antiCheatProbe: new CleanAntiCheatProbe(),
            junctionBridge: bridge);
        Task<int> workerRunTask2 = app2.RunAsync();
        _ = await server2.WaitForAuthenticatedClientAsync(currentPid, TimeSpan.FromSeconds(5));

        string corruptDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(paths.TrainerSandboxDirectory, "中文游戏", "中文损坏目录"));
        string corruptExe = IsolatedJunctionTestFixture.StageDummyFile(corruptDir, "NotAValidPe.exe", "NOT-A-VALID-PE-BINARY-CONTENT");
        string corruptSentinel = IsolatedJunctionTestFixture.StageDummyFile(corruptDir, "keep-corrupt.txt", "CORRUPT-DIR-SAFE");
        string corruptSha = TrainerLaunchValidator.ComputeFileSha256Hex(corruptExe);

        TrainerLaunchResponse? failedLaunch = await server2.InvokeAsync<TrainerLaunchRequest, TrainerLaunchResponse>(
            TrainerIpcMethods.Launch,
            new TrainerLaunchRequest
            {
                SessionId = "sess-fail",
                SandboxRoot = paths.TrainerSandboxDirectory,
                SandboxRelativePath = Path.GetRelativePath(paths.TrainerSandboxDirectory, corruptExe),
                Sha256 = corruptSha,
                HideOriginalWindow = true,
            });
        Assert.NotNull(failedLaunch);
        Assert.False(failedLaunch!.Succeeded);
        Assert.Equal("CREATE_PROCESS_FAILED", failedLaunch.ErrorCode);
        Assert.Null(app2.ActiveJunctionLease);
        Assert.Empty(Directory.GetFileSystemEntries(fixture.JunctionBaseDir));
        Assert.Equal("CORRUPT-DIR-SAFE", File.ReadAllText(corruptSentinel, Encoding.UTF8));

        // 3. Explicit stop via trainer.stop on same worker #2 (failed launch released the job slot cleanly):
        string pidDir3 = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "pids-stop"));
        string stubDir3 = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(paths.TrainerSandboxDirectory, "中文游戏", "中文修改器_主动停止"));
        string stubExe3 = IsolatedJunctionTestFixture.StageTestStub(stubDir3, new
        {
            depth = 0,
            childrenPerNode = 0,
            pidDirectory = pidDir3,
            maxLifetimeMs = 20000,
        });
        string sentinel3 = IsolatedJunctionTestFixture.StageDummyFile(stubDir3, "sentinel-stop.txt", "STOP-SAFE");
        string sha3 = TrainerLaunchValidator.ComputeFileSha256Hex(stubExe3);

        TrainerLaunchResponse? launch3 = await server2.InvokeAsync<TrainerLaunchRequest, TrainerLaunchResponse>(
            TrainerIpcMethods.Launch,
            new TrainerLaunchRequest
            {
                SessionId = "sess-stop",
                SandboxRoot = paths.TrainerSandboxDirectory,
                SandboxRelativePath = Path.GetRelativePath(paths.TrainerSandboxDirectory, stubExe3),
                Sha256 = sha3,
                HideOriginalWindow = true,
            });
        Assert.NotNull(launch3);
        Assert.True(launch3!.Succeeded, launch3.ErrorMessage);

        _ = await TrainerSandboxJobAndWorkerTests.WaitForPidCountAsync(pidDir3, 1, TimeSpan.FromSeconds(15));
        string? junctionPath3 = app2.ActiveJunctionLease?.JunctionPath;
        Assert.NotNull(junctionPath3);
        Assert.True(AsciiJunctionLaunchBridge.IsNtfsMountPoint(junctionPath3!));

        TrainerStopResponse? stop3 = await server2.InvokeAsync<TrainerStopRequest, TrainerStopResponse>(
            TrainerIpcMethods.Stop,
            new TrainerStopRequest { SessionId = "sess-stop", GracefulTimeoutMs = 150 });
        Assert.NotNull(stop3);
        Assert.True(stop3!.Succeeded);

        // Immediately after trainer.stop returns: trainer is dead, temporary junction is gone, target files 100% intact!
        Assert.False(SafeProcessInspector.IsProcessAlive(launch3.TrainerPid));
        Assert.False(Directory.Exists(junctionPath3!));
        Assert.Empty(Directory.GetFileSystemEntries(fixture.JunctionBaseDir));
        Assert.True(File.Exists(stubExe3));
        Assert.Equal(sha3, TrainerLaunchValidator.ComputeFileSha256Hex(stubExe3));
        Assert.Equal("STOP-SAFE", File.ReadAllText(sentinel3, Encoding.UTF8));

        Assert.Equal(0, await workerRunTask2.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task PrepareLaunchPath_JunctionLockHandle_BlocksRetargetRemoveAndBaseRenameWhileAllowingLaunchAtomically()
    {
        using var fixture = new IsolatedJunctionTestFixture();
        string pidDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "pids-toctou"));
        string stopSignal = Path.Combine(fixture.RootDir, "stop-toctou.flag");
        string nonAsciiDir = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "中文锁定沙箱", "中文锁定目录"));
        string stubExe = IsolatedJunctionTestFixture.StageTestStub(nonAsciiDir, new
        {
            depth = 0,
            childrenPerNode = 0,
            pidDirectory = pidDir,
            stopSignalFile = stopSignal,
            maxLifetimeMs = 15000,
        });
        string sentinelPath = IsolatedJunctionTestFixture.StageDummyFile(nonAsciiDir, "locked-sentinel.txt", "LOCKED-INTACT");
        string sha256 = TrainerLaunchValidator.ComputeFileSha256Hex(stubExe);

        var bridge = new AsciiJunctionLaunchBridge(
            shortPathResolver: static _ => null,
            explicitBaseDirectories: [fixture.JunctionBaseDir]);

        string? junctionPath;
        using (FileStream? imageLock = TrainerLaunchValidator.OpenVerifiedImageLock(stubExe, sha256))
        {
            Assert.NotNull(imageLock);

            using AsciiJunctionLaunchLease lease = bridge.PrepareLaunchPath(stubExe, nonAsciiDir, sha256, "sess-toctou");
            junctionPath = lease.JunctionPath;

            Assert.Equal(AsciiLaunchPathMode.TemporaryNtfsJunction, lease.Mode);
            Assert.NotNull(junctionPath);
            Assert.True(lease.IsLaunchLockHeld);

            // 1. While FILE_SHARE_READ lock is held, concurrent GENERIC_WRITE retarget probe MUST fail with ERROR_SHARING_VIOLATION (32).
            (bool openedForWrite, int writeErr) = AsciiJunctionLaunchBridge.TryOpenReparsePointForWriteProbe(junctionPath!);
            Assert.False(openedForWrite);
            Assert.Equal(32, writeErr);

            // 2. Concurrent RemoveDirectoryW probe MUST also fail with ERROR_SHARING_VIOLATION (32).
            (bool removedWhileLocked, int removeErr) = AsciiJunctionLaunchBridge.TryRemoveDirectoryDirectProbe(junctionPath!);
            Assert.False(removedWhileLocked);
            Assert.Equal(32, removeErr);

            // 3. Parent base directory CANNOT be renamed/swapped while the child junction lock handle is open.
            string swappedBase = fixture.JunctionBaseDir + "_swapped";
            Assert.ThrowsAny<IOException>(() => Directory.Move(fixture.JunctionBaseDir, swappedBase));
            Assert.False(Directory.Exists(swappedBase));

            // 4. SHA-256 read verification and atomic LaunchAtomically inside KILL_ON_JOB_CLOSE Job MUST succeed while locked!
            Assert.Equal(sha256, TrainerLaunchValidator.ComputeFileSha256Hex(lease.LaunchExecutablePath));

            using var job = new TrainerSandboxJob();
            SandboxLaunchResult launch = job.LaunchAtomically(
                lease.LaunchExecutablePath,
                lease.LaunchWorkingDirectory,
                hideOriginalWindow: true);
            Assert.True(launch.Succeeded, launch.ErrorMessage);

            // 5. Release launch lock immediately after CreateProcessW -> junction stays alive while stub runs.
            lease.ReleaseLaunchLock();
            Assert.False(lease.IsLaunchLockHeld);
            Assert.True(AsciiJunctionLaunchBridge.IsNtfsMountPoint(junctionPath!));

            int[] pids = await TrainerSandboxJobAndWorkerTests.WaitForPidCountAsync(pidDir, 1, TimeSpan.FromSeconds(15));
            Assert.Contains(launch.RootProcessId, pids);

            File.WriteAllText(stopSignal, "stop", Encoding.UTF8);
            _ = await job.ActiveProcessZeroTask.WaitAsync(TimeSpan.FromSeconds(15));

            // 6. Teardown after unlock cleanly removes ONLY the reparse point.
            lease.Dispose();
        }

        Assert.False(Directory.Exists(junctionPath!));
        Assert.Equal(sha256, TrainerLaunchValidator.ComputeFileSha256Hex(stubExe));
        Assert.Equal("LOCKED-INTACT", File.ReadAllText(sentinelPath, Encoding.UTF8));
    }

    [Fact]
    public async Task TrainerWorkerApplication_UnauthenticatedRejection_DoesNotTriggerStaleJunctionSweep()
    {
        using var fixture = new IsolatedJunctionTestFixture();
        Directory.CreateDirectory(fixture.JunctionBaseDir);

        string orphanTarget = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "未鉴权隔离目标"));
        string orphanJunction = Path.Combine(fixture.JunctionBaseDir, "j_999999_deadbeef");
        (bool ok, int err) = AsciiJunctionLaunchBridge.CreateNtfsDirectoryJunctionWin32(orphanJunction, orphanTarget);
        Assert.True(ok, $"Failed to create orphan test junction (Win32 error {err}).");

        try
        {
            string dataRoot = IsolatedJunctionTestFixture.CreateDirectory(Path.Combine(fixture.RootDir, "data"));
            SpawnPaths paths = SpawnPaths.CreateIsolated(dataRoot);
            paths.EnsureDirectoriesExist();

            string pipeName = paths.CreateTrainerSessionPipeName();
            int currentPid = Environment.ProcessId;
            string currentExe = Environment.ProcessPath!;

            await using var server = new TrainerPipeServer(new TrainerPipeServerOptions
            {
                PipeName = pipeName,
                ExpectedWorkerExecutablePaths = [currentExe],
            });
            server.StartListening();

            var bridge = new AsciiJunctionLaunchBridge(explicitBaseDirectories: [fixture.JunctionBaseDir]);

            // Wrong ExpectedHostExecutablePath forces mutual authentication failure (exit code 4).
            var app = new TrainerWorkerApplication(
                new TrainerWorkerCliOptions(
                    currentPid,
                    pipeName,
                    server.LaunchNonce,
                    ExpectedHostExecutablePath: Path.Combine(fixture.RootDir, "NonExistentExpectedHost.exe")),
                antiCheatProbe: new CleanAntiCheatProbe(),
                junctionBridge: bridge);

            int exitCode = await app.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(4, exitCode);

            // Unauthenticated worker MUST NOT touch the filesystem or sweep stale junctions!
            Assert.True(AsciiJunctionLaunchBridge.IsNtfsMountPoint(orphanJunction));
        }
        finally
        {
            _ = AsciiJunctionLaunchBridge.TryRemoveJunctionNonRecursive(orphanJunction);
        }
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate())
            {
                return true;
            }

            await Task.Delay(25);
        }

        return predicate();
    }

    private sealed class CleanAntiCheatProbe : IAntiCheatSystemProbe
    {
        public IReadOnlyList<SafeProcessEntry> EnumerateProcesses(bool resolveFullPaths) => [];
        public IReadOnlyList<string> EnumerateLoadedDriverBaseNames() => [];
        public IReadOnlyList<ActiveKernelDriverInfo> EnumerateActiveDriverServices() => [];
    }

    private sealed class IsolatedJunctionTestFixture : IDisposable
    {
        public string RootDir { get; }
        public string JunctionBaseDir { get; }

        public IsolatedJunctionTestFixture()
        {
            string asciiTempBase = ResolvePureAsciiTempBase();
            RootDir = Path.Combine(asciiTempBase, $"spawn-j119-{Guid.NewGuid():N}");
            Directory.CreateDirectory(RootDir);
            JunctionBaseDir = Path.Combine(RootDir, AsciiJunctionLaunchBridge.JunctionRootFolderName);
        }

        public static string CreateDirectory(string path)
        {
            Directory.CreateDirectory(path);
            return path;
        }

        public static string StageDummyFile(string directory, string fileName, string content)
        {
            Directory.CreateDirectory(directory);
            string fullPath = Path.Combine(directory, fileName);
            File.WriteAllText(fullPath, content, Encoding.UTF8);
            return fullPath;
        }

        public static string StageTestStub(string targetDirectory, object config)
        {
            Directory.CreateDirectory(targetDirectory);
            string sourceDir = Path.Combine(AppContext.BaseDirectory, "TestStub");
            foreach (string file in Directory.GetFiles(sourceDir, "Spawn.TrainerWorker.TestStub.*"))
            {
                File.Copy(file, Path.Combine(targetDirectory, Path.GetFileName(file)), overwrite: true);
            }

            File.WriteAllText(
                Path.Combine(targetDirectory, "teststub.config.json"),
                JsonSerializer.Serialize(config),
                Encoding.UTF8);

            string stagedExe = Path.Combine(targetDirectory, "Spawn.TrainerWorker.TestStub.exe");
            Assert.True(File.Exists(stagedExe), $"Staged TestStub missing at {stagedExe}");
            return stagedExe;
        }

        public void Dispose()
        {
            // Explicitly strip any remaining NTFS junctions non-recursively before cleaning up the temp tree.
            if (Directory.Exists(JunctionBaseDir))
            {
                try
                {
                    foreach (string dir in Directory.EnumerateDirectories(JunctionBaseDir))
                    {
                        if (AsciiJunctionLaunchBridge.IsNtfsMountPoint(dir))
                        {
                            _ = AsciiJunctionLaunchBridge.TryRemoveJunctionNonRecursive(dir);
                        }
                    }
                }
                catch
                {
                    // Ignore best-effort pre-cleanup errors.
                }
            }

            for (int i = 0; i < 15; i++)
            {
                try
                {
                    if (Directory.Exists(RootDir))
                    {
                        Directory.Delete(RootDir, recursive: true);
                    }

                    return;
                }
                catch
                {
                    Thread.Sleep(60);
                }
            }
        }

        private static string ResolvePureAsciiTempBase()
        {
            string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            if (SpawnPaths.IsPureAsciiPath(temp))
            {
                return temp;
            }

            string? pub = Environment.GetEnvironmentVariable("PUBLIC");
            if (!string.IsNullOrWhiteSpace(pub) && SpawnPaths.IsPureAsciiPath(pub))
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(pub));
            }

            return temp;
        }
    }
}
