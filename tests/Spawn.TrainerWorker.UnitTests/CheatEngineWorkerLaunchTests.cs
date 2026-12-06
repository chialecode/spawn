using System.Text;
using System.Text.Json;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Core.AntiCheat;
using Spawn.Core.Ipc;
using Xunit;

namespace Spawn.TrainerWorker.UnitTests;

/// <summary>
/// Offline unit &amp; JobObject tests for Issue #120 Cheat Engine Mode C launch inside <c>Spawn.TrainerWorker</c>:
/// <see cref="TrainerLaunchValidator"/> dual validation (official CE PE + pinned sandbox <c>.ct</c>/<c>.cetrainer</c>),
/// strict command-line quoting, locked pure-ASCII temporary NTFS junction fallback with non-recursive removal,
/// <c>KILL_ON_JOB_CLOSE</c> JobObject isolation, and persisted guard-lock rejection.
/// </summary>
public sealed class CheatEngineWorkerLaunchTests
{
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const uint JobObjectLimitBreakawayOk = 0x00000800;
    private const uint JobObjectLimitSilentBreakawayOk = 0x00001000;
    private const int ErrorSharingViolation = 32;

    [Fact]
    public void TrainerLaunchValidator_ModeC_ValidatesCeExeAndPinnedTable_AndRejectsTamperTraversalNonPeUnc()
    {
        using var temp = new TrainerSandboxJobAndWorkerTests.TempWorkerSandbox();
        string fakeCeExe = temp.StageTestStubWithConfig(new { depth = 0, maxLifetimeMs = 100 });
        string ceOutsideSandbox = Path.Combine(temp.RootDir, "OfficialCE", "cheatengine-x86_64.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(ceOutsideSandbox)!);
        File.Copy(fakeCeExe, ceOutsideSandbox);

        string tableDir = Path.Combine(temp.SandboxRoot, "game-1", "tr-ce-1");
        Directory.CreateDirectory(tableDir);
        string tablePath = Path.Combine(tableDir, "demo.ct");
        File.WriteAllText(tablePath, "<CheatTable CheatEngineTableVersion=\"45\"/>", Encoding.UTF8);
        string tableRel = Path.GetRelativePath(temp.SandboxRoot, tablePath);
        string tableSha = TrainerLaunchValidator.ComputeFileSha256Hex(tablePath);

        // 1. Valid Mode C request passes and returns CE exe + pinned table path.
        ValidatedTrainerLaunchTarget ok = TrainerLaunchValidator.Validate(new TrainerLaunchRequest
        {
            SessionId = "ce-1",
            SandboxRoot = temp.SandboxRoot,
            SandboxRelativePath = tableRel,
            Sha256 = tableSha,
            ArtifactKind = TrainerArtifactKind.CheatTable,
            CheatEngineExecutablePath = ceOutsideSandbox,
        });
        Assert.True(ok.Succeeded, ok.ErrorMessage);
        Assert.Equal(Path.GetFullPath(ceOutsideSandbox), ok.ExecutableFullPath);
        Assert.Equal(Path.GetFullPath(tablePath), ok.PinnedTableFullPath);
        Assert.Equal(TrainerArtifactKind.CheatTable, ok.ArtifactKind);

        // 2. Missing CE exe rejected.
        ValidatedTrainerLaunchTarget missingCe = TrainerLaunchValidator.Validate(new TrainerLaunchRequest
        {
            SessionId = "ce-2",
            SandboxRoot = temp.SandboxRoot,
            SandboxRelativePath = tableRel,
            Sha256 = tableSha,
            ArtifactKind = TrainerArtifactKind.CheatTable,
            CheatEngineExecutablePath = null,
        });
        Assert.False(missingCe.Succeeded);
        Assert.Equal("CHEAT_ENGINE_NOT_CONFIGURED", missingCe.ErrorCode);

        // 3. UNC CE path rejected.
        ValidatedTrainerLaunchTarget uncCe = TrainerLaunchValidator.Validate(new TrainerLaunchRequest
        {
            SessionId = "ce-3",
            SandboxRoot = temp.SandboxRoot,
            SandboxRelativePath = tableRel,
            Sha256 = tableSha,
            ArtifactKind = TrainerArtifactKind.CheatTable,
            CheatEngineExecutablePath = @"\\server\share\cheatengine-x86_64.exe",
        });
        Assert.False(uncCe.Succeeded);
        Assert.Equal("CHEAT_ENGINE_EXECUTABLE_INVALID", uncCe.ErrorCode);

        // 4. Non-PE file pretending to be CE exe rejected.
        string badCeExe = Path.Combine(temp.RootDir, "fake_ce.exe");
        File.WriteAllText(badCeExe, "not a real PE binary", Encoding.UTF8);
        ValidatedTrainerLaunchTarget nonPe = TrainerLaunchValidator.Validate(new TrainerLaunchRequest
        {
            SessionId = "ce-4",
            SandboxRoot = temp.SandboxRoot,
            SandboxRelativePath = tableRel,
            Sha256 = tableSha,
            ArtifactKind = TrainerArtifactKind.CheatTable,
            CheatEngineExecutablePath = badCeExe,
        });
        Assert.False(nonPe.Succeeded);
        Assert.Equal("CHEAT_ENGINE_NOT_PE", nonPe.ErrorCode);

        // 5. Path traversal on table rejected.
        ValidatedTrainerLaunchTarget traversal = TrainerLaunchValidator.Validate(new TrainerLaunchRequest
        {
            SessionId = "ce-5",
            SandboxRoot = temp.SandboxRoot,
            SandboxRelativePath = @"..\outside.ct",
            Sha256 = tableSha,
            ArtifactKind = TrainerArtifactKind.CheatTable,
            CheatEngineExecutablePath = ceOutsideSandbox,
        });
        Assert.False(traversal.Succeeded);
        Assert.Equal("PATH_TRAVERSAL_REJECTED", traversal.ErrorCode);

        // 6. Tampered table SHA-256 rejected.
        ValidatedTrainerLaunchTarget badSha = TrainerLaunchValidator.Validate(new TrainerLaunchRequest
        {
            SessionId = "ce-6",
            SandboxRoot = temp.SandboxRoot,
            SandboxRelativePath = tableRel,
            Sha256 = new string('f', 64),
            ArtifactKind = TrainerArtifactKind.CheatTable,
            CheatEngineExecutablePath = ceOutsideSandbox,
        });
        Assert.False(badSha.Succeeded);
        Assert.Equal("SHA256_MISMATCH", badSha.ErrorCode);

        // 7. Mismatched extension (.exe passed under CheatTable mode) rejected.
        ValidatedTrainerLaunchTarget wrongExt = TrainerLaunchValidator.Validate(new TrainerLaunchRequest
        {
            SessionId = "ce-7",
            SandboxRoot = temp.SandboxRoot,
            SandboxRelativePath = Path.GetRelativePath(temp.SandboxRoot, fakeCeExe),
            Sha256 = TrainerLaunchValidator.ComputeFileSha256Hex(fakeCeExe),
            ArtifactKind = TrainerArtifactKind.CheatTable,
            CheatEngineExecutablePath = ceOutsideSandbox,
        });
        Assert.False(wrongExt.Succeeded);
        Assert.Equal("INVALID_TABLE_EXTENSION", wrongExt.ErrorCode);
    }

    [Fact]
    public void CheatEngineLaunchHelper_BuildSafeCommandLine_QuotesSpacesAndRejectsControlOrQuoteChars()
    {
        string cmd = CheatEngineLaunchHelper.BuildSafeCommandLine(
            @"C:\Program Files\Cheat Engine 7.5\cheatengine-x86_64.exe",
            @"D:\Spawn Sandbox\g1\t1\my table.ct");
        Assert.Equal(
            "\"C:\\Program Files\\Cheat Engine 7.5\\cheatengine-x86_64.exe\" \"D:\\Spawn Sandbox\\g1\\t1\\my table.ct\"",
            cmd);

        Assert.Throws<ArgumentException>(() => CheatEngineLaunchHelper.BuildSafeCommandLine(
            @"C:\CE\ce.exe",
            "D:\\table.ct\" --evil"));
        Assert.Throws<ArgumentException>(() => CheatEngineLaunchHelper.BuildSafeCommandLine(
            "C:\\CE\\ce.exe\n--evil",
            @"D:\table.ct"));
    }

    [Fact]
    public void AsciiTablePathBridge_NonAsciiDirectory_CreatesAndNonRecursivelyRemovesTemporaryJunction()
    {
        using var temp = new TrainerSandboxJobAndWorkerTests.TempWorkerSandbox();
        string nonAsciiDir = Path.Combine(temp.SandboxRoot, "中文路径测试", "修改表目录");
        Directory.CreateDirectory(nonAsciiDir);
        string ctPath = Path.Combine(nonAsciiDir, "demo_table.ct");
        File.WriteAllText(ctPath, "<CheatTable CheatEngineTableVersion=\"45\"/>", Encoding.UTF8);

        string bridgeBase = Path.Combine(temp.RootDir, "ascii-bridge");
        Directory.CreateDirectory(bridgeBase);

        string? createdJunction;
        using (AsciiTablePathBridge bridge = AsciiTablePathBridge.Prepare(
            ctPath,
            nonAsciiDir,
            junctionParentRootOverride: bridgeBase,
            skipShortPathLookupForTest: true))
        {
            Assert.True(bridge.UsedTemporaryJunction);
            Assert.True(SpawnPaths.IsPureAsciiPath(bridge.LaunchTablePath));
            Assert.True(File.Exists(bridge.LaunchTablePath));
            createdJunction = bridge.TemporaryJunctionDirectory;
            Assert.False(string.IsNullOrWhiteSpace(createdJunction));
            Assert.True((File.GetAttributes(createdJunction!) & FileAttributes.ReparsePoint) != 0);
            Assert.True(AsciiTablePathBridge.IsMountPointReparseTag(createdJunction!));
        }

        // CRITICAL: Disposal must remove ONLY the junction non-recursively while preserving the real .ct file untouched!
        Assert.False(Directory.Exists(createdJunction!));
        Assert.True(File.Exists(ctPath));

        // Regular directory MUST be refused by TryDeleteMountPointOnly (never deletes regular dirs or their files).
        string regularDir = Path.Combine(temp.RootDir, "regular-non-junction-dir");
        Directory.CreateDirectory(regularDir);
        string sentinelFile = Path.Combine(regularDir, "keep.ct");
        File.WriteAllText(sentinelFile, "<CheatTable/>", Encoding.UTF8);
        Assert.False(AsciiTablePathBridge.TryDeleteMountPointOnly(regularDir));
        Assert.True(Directory.Exists(regularDir));
        Assert.True(File.Exists(sentinelFile));
    }

    [Fact]
    public async Task AsciiTablePathBridge_LockedJunction_BlocksExternalRetargetAndRemoveWithSharingViolation_AllowsLaunchAndCleansUp()
    {
        using var temp = new TrainerSandboxJobAndWorkerTests.TempWorkerSandbox();
        string stubExe = temp.StageTestStubWithConfig(new { depth = 0, maxLifetimeMs = 15000 });
        string ceDir = Path.Combine(temp.RootDir, "MockCELockedJunction");
        Directory.CreateDirectory(ceDir);
        string mockCeExe = Path.Combine(ceDir, "cheatengine-x86_64.exe");
        foreach (string f in Directory.EnumerateFiles(Path.GetDirectoryName(stubExe)!))
        {
            string destName = string.Equals(Path.GetFileName(f), Path.GetFileName(stubExe), StringComparison.OrdinalIgnoreCase)
                ? "cheatengine-x86_64.exe"
                : Path.GetFileName(f);
            File.Copy(f, Path.Combine(ceDir, destName), overwrite: true);
        }

        string nonAsciiDir = Path.Combine(temp.SandboxRoot, "中文沙箱路径", "修改表隔离目录");
        Directory.CreateDirectory(nonAsciiDir);
        string ctPath = Path.Combine(nonAsciiDir, "locked_demo.ct");
        const string ctXml = "<CheatTable CheatEngineTableVersion=\"45\"/>";
        File.WriteAllText(ctPath, ctXml, Encoding.UTF8);
        string ctSha = TrainerLaunchValidator.ComputeFileSha256Hex(ctPath);

        string bridgeBase = Path.Combine(temp.RootDir, "isolated-ascii-bridge");
        Directory.CreateDirectory(bridgeBase);
        Assert.True(SpawnPaths.IsPureAsciiPath(bridgeBase), "Test temp root must be pure ASCII to test isolated junction.");

        // 1. Direct bridge lock check: external GENERIC_WRITE (retarget) and RemoveDirectoryW MUST fail with ERROR_SHARING_VIOLATION (32).
        string? directJunction;
        using (AsciiTablePathBridge bridge = AsciiTablePathBridge.Prepare(
            ctPath,
            nonAsciiDir,
            junctionParentRootOverride: bridgeBase,
            skipShortPathLookupForTest: true))
        {
            Assert.True(bridge.UsedTemporaryJunction);
            Assert.True(bridge.IsJunctionLocked);
            directJunction = bridge.TemporaryJunctionDirectory;
            Assert.False(string.IsNullOrWhiteSpace(directJunction));
            Assert.StartsWith(bridgeBase, directJunction!, StringComparison.OrdinalIgnoreCase);

            AssertJunctionLockedAgainstExternalWriteAndRemove(directJunction!);
        }

        Assert.False(Directory.Exists(directJunction!));
        Assert.True(File.Exists(ctPath));

        // 2. End-to-end CheatEngineSandboxJob.LaunchAtomically through locked junction:
        //    succeeds, keeps junction locked across launch & session, and cleans up non-recursively on StopAsync.
        string? activeJunction;
        using (var job = new CheatEngineSandboxJob())
        {
            SandboxLaunchResult launch = job.LaunchAtomically(
                mockCeExe,
                ctPath,
                nonAsciiDir,
                hideOriginalWindow: true,
                expectedTableSha256: ctSha,
                junctionParentRootOverride: bridgeBase,
                skipShortPathLookupForTest: true);
            Assert.True(launch.Succeeded, launch.ErrorMessage);
            Assert.True(launch.RootProcessId > 4);

            activeJunction = job.ActiveTemporaryJunctionDirectory;
            Assert.False(string.IsNullOrWhiteSpace(activeJunction));
            Assert.StartsWith(bridgeBase, activeJunction!, StringComparison.OrdinalIgnoreCase);
            Assert.True(AsciiTablePathBridge.IsMountPointReparseTag(activeJunction!));

            AssertJunctionLockedAgainstExternalWriteAndRemove(activeJunction!);

            SandboxStopResult stop = await job.StopAsync(gracefulTimeoutMs: 200);
            Assert.True(stop.Succeeded);
        }

        Assert.False(Directory.Exists(activeJunction!));
        Assert.True(File.Exists(ctPath));
        Assert.Equal(ctXml, File.ReadAllText(ctPath, Encoding.UTF8));
    }

    [Fact]
    public void AsciiTablePathBridge_ExplicitOverrideRoot_FailsClosedWithoutFallingBackToGlobalDirectories()
    {
        using var temp = new TrainerSandboxJobAndWorkerTests.TempWorkerSandbox();
        string nonAsciiDir = Path.Combine(temp.SandboxRoot, "中文路径隔离测试");
        Directory.CreateDirectory(nonAsciiDir);
        string ctPath = Path.Combine(nonAsciiDir, "isolated.ct");
        File.WriteAllText(ctPath, "<CheatTable CheatEngineTableVersion=\"45\"/>", Encoding.UTF8);

        string globalTempBridge = Path.Combine(Path.GetTempPath(), "spawn-ce-bridge");
        string globalProgramDataBridge = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "spawn-ce-bridge");

        HashSet<string> tempBefore = SnapshotExistingSubdirs(globalTempBridge);
        HashSet<string> progDataBefore = SnapshotExistingSubdirs(globalProgramDataBridge);

        // 1. Non-ASCII explicit override root MUST fail closed (no fallback to global host directories).
        string nonAsciiOverride = Path.Combine(temp.RootDir, "非ASCII隔离根");
        using (AsciiTablePathBridge bridge1 = AsciiTablePathBridge.Prepare(
            ctPath,
            nonAsciiDir,
            junctionParentRootOverride: nonAsciiOverride,
            skipShortPathLookupForTest: true))
        {
            Assert.False(bridge1.UsedTemporaryJunction);
            Assert.False(bridge1.IsJunctionLocked);
            Assert.Null(bridge1.TemporaryJunctionDirectory);
            Assert.Equal(Path.GetFullPath(ctPath), bridge1.LaunchTablePath);
        }

        // 2. Empty explicit override root MUST also fail closed.
        using (AsciiTablePathBridge bridge2 = AsciiTablePathBridge.Prepare(
            ctPath,
            nonAsciiDir,
            junctionParentRootOverride: string.Empty,
            skipShortPathLookupForTest: true))
        {
            Assert.False(bridge2.UsedTemporaryJunction);
            Assert.False(bridge2.IsJunctionLocked);
            Assert.Null(bridge2.TemporaryJunctionDirectory);
        }

        Assert.Equal(tempBefore, SnapshotExistingSubdirs(globalTempBridge));
        Assert.Equal(progDataBefore, SnapshotExistingSubdirs(globalProgramDataBridge));
    }

    [Fact]
    public async Task CheatEngineSandboxJob_LimitFlagsAndAtomicLaunch_EnforcesKillOnJobCloseAndStopsCleanly()
    {
        using var temp = new TrainerSandboxJobAndWorkerTests.TempWorkerSandbox();
        string stubExe = temp.StageTestStubWithConfig(new { depth = 0, maxLifetimeMs = 15000 });
        string ceDir = Path.Combine(temp.RootDir, "MockCE");
        Directory.CreateDirectory(ceDir);
        string mockCeExe = Path.Combine(ceDir, "cheatengine-x86_64.exe");
        // Copy all TestStub companion runtime files so the synthetic PE launches cleanly.
        foreach (string f in Directory.EnumerateFiles(Path.GetDirectoryName(stubExe)!))
        {
            string destName = string.Equals(Path.GetFileName(f), Path.GetFileName(stubExe), StringComparison.OrdinalIgnoreCase)
                ? "cheatengine-x86_64.exe"
                : Path.GetFileName(f);
            File.Copy(f, Path.Combine(ceDir, destName), overwrite: true);
        }

        string tableDir = Path.Combine(temp.SandboxRoot, "g-ce", "tr-1");
        Directory.CreateDirectory(tableDir);
        string tablePath = Path.Combine(tableDir, "sample.ct");
        File.WriteAllText(tablePath, "<CheatTable CheatEngineTableVersion=\"45\"/>", Encoding.UTF8);

        using var job = new CheatEngineSandboxJob();
        uint flags = job.QueryLimitFlags();
        Assert.NotEqual(0u, flags & JobObjectLimitKillOnJobClose);
        Assert.Equal(0u, flags & JobObjectLimitBreakawayOk);
        Assert.Equal(0u, flags & JobObjectLimitSilentBreakawayOk);

        SandboxLaunchResult launch = job.LaunchAtomically(mockCeExe, tablePath, tableDir, hideOriginalWindow: true);
        Assert.True(launch.Succeeded, launch.ErrorMessage);
        Assert.True(launch.RootProcessId > 4);

        SandboxStopResult stop = await job.StopAsync(gracefulTimeoutMs: 200);
        Assert.True(stop.Succeeded);
    }

    [Fact]
    public async Task TrainerWorkerApplication_ModeC_EnforcesGuardLockAndLaunchesValidatedTableOverPipe()
    {
        using var temp = new TrainerSandboxJobAndWorkerTests.TempWorkerSandbox();
        string stubExe = temp.StageTestStubWithConfig(new { depth = 0, maxLifetimeMs = 5000 });
        string ceDir = Path.Combine(temp.RootDir, "MockCEPipe");
        Directory.CreateDirectory(ceDir);
        string mockCeExe = Path.Combine(ceDir, "cheatengine-x86_64.exe");
        foreach (string f in Directory.EnumerateFiles(Path.GetDirectoryName(stubExe)!))
        {
            string destName = string.Equals(Path.GetFileName(f), Path.GetFileName(stubExe), StringComparison.OrdinalIgnoreCase)
                ? "cheatengine-x86_64.exe"
                : Path.GetFileName(f);
            File.Copy(f, Path.Combine(ceDir, destName), overwrite: true);
        }

        string tableDir = Path.Combine(temp.SandboxRoot, "g-pipe", "tr-pipe");
        Directory.CreateDirectory(tableDir);
        string tablePath = Path.Combine(tableDir, "pipe_test.ct");
        File.WriteAllText(tablePath, "<CheatTable CheatEngineTableVersion=\"45\"/>", Encoding.UTF8);
        string tableRel = Path.GetRelativePath(temp.SandboxRoot, tablePath);
        string tableSha = TrainerLaunchValidator.ComputeFileSha256Hex(tablePath);

        string guardFile = Path.Combine(temp.RootDir, "guard-state.json");
        DateTimeOffset now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        File.WriteAllText(
            guardFile,
            JsonSerializer.Serialize(new
            {
                Phase = AntiCheatGuardPhase.CooldownLocked,
                CooldownEndsAtUtc = now.AddSeconds(12),
                WrittenAtUtc = now,
            }),
            Encoding.UTF8);

        string pipeName = temp.Paths.CreateTrainerSessionPipeName();
        string selfExe = Environment.ProcessPath!;
        await using var server = new TrainerPipeServer(new TrainerPipeServerOptions
        {
            PipeName = pipeName,
            ExpectedWorkerExecutablePaths = [selfExe],
        });
        server.StartListening();

        var workerApp = new TrainerWorkerApplication(
            new TrainerWorkerCliOptions(
                HostPid: Environment.ProcessId,
                PipeName: pipeName,
                LaunchNonce: server.LaunchNonce,
                ExpectedHostExecutablePath: selfExe,
                SkipLiveAntiCheatProbeForTest: false),
            antiCheatProbe: new ClearAntiCheatProbe(),
            timeProvider: new FixedTimeProvider(now));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<int> workerTask = workerApp.RunAsync(cts.Token);

        _ = await server.WaitForAuthenticatedClientAsync(Environment.ProcessId, TimeSpan.FromSeconds(10));

        // 1. CooldownLocked guard state MUST block Mode C launch independently on Worker side!
        TrainerLaunchResponse? blocked = await server.InvokeAsync<TrainerLaunchRequest, TrainerLaunchResponse>(
            TrainerIpcMethods.Launch,
            new TrainerLaunchRequest
            {
                SessionId = "ce-pipe-1",
                SandboxRoot = temp.SandboxRoot,
                SandboxRelativePath = tableRel,
                Sha256 = tableSha,
                ArtifactKind = TrainerArtifactKind.CheatTable,
                CheatEngineExecutablePath = mockCeExe,
                GuardStateFilePath = guardFile,
                HideOriginalWindow = true,
            },
            TimeSpan.FromSeconds(10));
        Assert.NotNull(blocked);
        Assert.False(blocked!.Succeeded);
        Assert.Equal("GUARD_LOCKED", blocked.ErrorCode);

        // 2. Clear guard state -> Mode C launches cleanly inside Worker JobObject and stops cleanly.
        File.WriteAllText(
            guardFile,
            JsonSerializer.Serialize(new
            {
                Phase = AntiCheatGuardPhase.IdleSafe,
                WrittenAtUtc = now,
            }),
            Encoding.UTF8);

        TrainerLaunchResponse? launched = await server.InvokeAsync<TrainerLaunchRequest, TrainerLaunchResponse>(
            TrainerIpcMethods.Launch,
            new TrainerLaunchRequest
            {
                SessionId = "ce-pipe-2",
                SandboxRoot = temp.SandboxRoot,
                SandboxRelativePath = tableRel,
                Sha256 = tableSha,
                ArtifactKind = TrainerArtifactKind.CheatTable,
                CheatEngineExecutablePath = mockCeExe,
                GuardStateFilePath = guardFile,
                HideOriginalWindow = true,
            },
            TimeSpan.FromSeconds(10));
        Assert.NotNull(launched);
        Assert.True(launched!.Succeeded, launched.ErrorMessage);
        Assert.True(launched.TrainerPid > 4);

        TrainerStopResponse? stopped = await server.InvokeAsync<TrainerStopRequest, TrainerStopResponse>(
            TrainerIpcMethods.Stop,
            new TrainerStopRequest
            {
                SessionId = "ce-pipe-2",
                GracefulTimeoutMs = 200,
                Reason = TrainerShutdownReason.UserRequested,
            },
            TimeSpan.FromSeconds(10));
        Assert.NotNull(stopped);
        Assert.True(stopped!.Succeeded);

        int exitCode = await workerTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, exitCode);
    }

    private static void AssertJunctionLockedAgainstExternalWriteAndRemove(string junctionPath)
    {
        // External attempt to open junction for GENERIC_WRITE (required by FSCTL_SET_REPARSE_POINT retarget)
        // MUST fail with ERROR_SHARING_VIOLATION (32).
        (bool writeOpened, int writeErr) = AsciiTablePathBridge.ProbeExternalReparseWriteOpenForTest(junctionPath);
        Assert.False(writeOpened);
        Assert.Equal(ErrorSharingViolation, writeErr);

        // External RemoveDirectoryW on locked junction MUST also fail with ERROR_SHARING_VIOLATION (32).
        (bool removed, int removeErr) = AsciiTablePathBridge.ProbeExternalRemoveDirectoryForTest(junctionPath);
        Assert.False(removed);
        Assert.Equal(ErrorSharingViolation, removeErr);
    }

    private static HashSet<string> SnapshotExistingSubdirs(string dir)
    {
        if (!Directory.Exists(dir))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            return Directory.EnumerateDirectories(dir).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private sealed class ClearAntiCheatProbe : IAntiCheatSystemProbe
    {
        public IReadOnlyList<SafeProcessEntry> EnumerateProcesses(bool resolveFullPaths) => [];
        public IReadOnlyList<string> EnumerateLoadedDriverBaseNames() => [];
        public IReadOnlyList<ActiveKernelDriverInfo> EnumerateActiveDriverServices() => [];
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
