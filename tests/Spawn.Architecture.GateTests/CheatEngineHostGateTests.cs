using System.Buffers.Binary;
using System.IO;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Host;
using Spawn.Host.Services;
using Spawn.Host.ViewModels;
using Spawn.Modules.Progress.Catalog;
using Xunit;

namespace Spawn.Architecture.GateTests;

/// <summary>
/// Host DI wiring, <see cref="SettingsViewModel"/> Cheat Engine Mode C persistence,
/// <see cref="TrainerWorkbenchViewModel"/> badge / companion readme / local missing-CE notice,
/// zero external CE download-link regression assertions, and D-37 compliance gate tests for Issue #120.
/// </summary>
public sealed class CheatEngineHostGateTests
{
    [Fact]
    public async Task HostDiContainer_ResolvesCheatEngineLocatorAndViewModels()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"spawn-ce-di-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var paths = SpawnPaths.CreateIsolated(tempDir, workspaceRootHint: tempDir);
            paths.EnsureDirectoriesExist();

            var services = new ServiceCollection();
            App.RegisterHostCoreAndModuleServices(services, paths);
            await using ServiceProvider provider = services.BuildServiceProvider(validateScopes: true);

            ICheatEngineLocator locator = provider.GetRequiredService<ICheatEngineLocator>();
            Assert.NotNull(locator);
            Assert.IsType<CheatEngineLocator>(locator);

            SettingsViewModel settings = provider.GetRequiredService<SettingsViewModel>();
            Assert.NotNull(settings);

            TrainerWorkbenchViewModel workbench = provider.GetRequiredService<TrainerWorkbenchViewModel>();
            Assert.NotNull(workbench);
        }
        finally
        {
            TryDeleteTempDir(tempDir);
        }
    }

    [Fact]
    public async Task SettingsViewModel_CheatEnginePathAndElevation_ValidatePersistAutoDetectAndClear()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"spawn-ce-settings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var paths = SpawnPaths.CreateIsolated(tempDir, workspaceRootHint: tempDir);
            paths.EnsureDirectoriesExist();
            await using var db = new SpawnDatabase(paths);
            await db.InitializeAsync();

            string pfRoot = Path.Combine(tempDir, "FakeProgramFiles");
            string ceDir = Path.Combine(pfRoot, "Cheat Engine 7.5");
            Directory.CreateDirectory(ceDir);
            string autoCeExe = Path.Combine(ceDir, "cheatengine-x86_64.exe");
            File.WriteAllBytes(autoCeExe, CreateMinimalValidPe64());

            string manualCeExe = Path.Combine(tempDir, "ManualCE", "Cheat Engine.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(manualCeExe)!);
            File.WriteAllBytes(manualCeExe, CreateMinimalValidPe64());

            var locator = new CheatEngineLocator([pfRoot], static () => []);
            var openedUrls = new List<string>();
            var keyProvider = new SteamApiKeyProvider(paths, allowLocalDevFallback: false);
            await using var ipcClient = new OverlayIpcClient(paths);
            using var guard = new AntiCheatGuardService(
                residualProcessProbe: static () => [],
                highRiskEnvironmentProbe: static () => new HighRiskEnvironmentReport([], []));

            using (var vm = new SettingsViewModel(
                paths,
                db,
                keyProvider,
                ipcClient,
                guard,
                new ThemeManagerService(),
                openExternalUrl: url => openedUrls.Add(url),
                cheatEngineLocator: locator))
            {
                await vm.InitializeAsync();
                Assert.True(vm.IsCheatEngineAvailable);
                Assert.Equal("已检测到", vm.CheatEngineStatusBadgeText);
                Assert.True(vm.CheatEnginePreferElevated);

                // Reject invalid non-PE file without overwriting persisted setting.
                string invalidFile = Path.Combine(tempDir, "broken.exe");
                File.WriteAllText(invalidFile, "not a pe", Encoding.UTF8);
                vm.CheatEngineExecutablePathInput = invalidFile;
                await vm.ApplyCheatEnginePathCommand.ExecuteAsync(null);
                Assert.False(vm.IsCheatEngineAvailable);
                Assert.Equal("路径无效", vm.CheatEngineStatusBadgeText);
                Assert.Null(vm.AppliedCheatEngineExecutablePath);

                // Browse valid PE stub -> persists immediately.
                vm.CheatEngineExecutablePickerHandler = () => manualCeExe;
                await vm.BrowseCheatEngineExecutableCommand.ExecuteAsync(null);
                Assert.True(vm.IsCheatEngineAvailable);
                Assert.Equal("已配置", vm.CheatEngineStatusBadgeText);
                Assert.Equal(Path.GetFullPath(manualCeExe), vm.AppliedCheatEngineExecutablePath);

                // Toggle independent elevation preference to false (Level 1 Medium IL).
                vm.CheatEnginePreferElevated = false;
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while ((await db.GetTrainerSettingsAsync()).CheatEnginePreferElevated)
                {
                    Assert.True(DateTime.UtcNow < deadline, "CheatEnginePreferElevated=false was not persisted.");
                    await Task.Delay(20);
                }

                // Never opens external CE download links.
                Assert.Empty(openedUrls);
            }

            // Reload fresh SettingsViewModel -> verifies persistence across restart + Clear reverts to auto-detect.
            using (var reloaded = new SettingsViewModel(
                paths,
                db,
                keyProvider,
                ipcClient,
                guard,
                new ThemeManagerService(),
                cheatEngineLocator: locator))
            {
                await reloaded.InitializeAsync();
                Assert.Equal(Path.GetFullPath(manualCeExe), reloaded.AppliedCheatEngineExecutablePath);
                Assert.False(reloaded.CheatEnginePreferElevated);

                await reloaded.ClearCheatEnginePathCommand.ExecuteAsync(null);
                Assert.Null(reloaded.AppliedCheatEngineExecutablePath);
                Assert.True(reloaded.IsCheatEngineAvailable);
                Assert.Equal("已检测到", reloaded.CheatEngineStatusBadgeText);
            }

            // Missing Cheat Engine state -> calm local browse prompt, strictly zero cheatengine.org / download prompts.
            string emptyPfRoot = Path.Combine(tempDir, "EmptyProgramFiles");
            Directory.CreateDirectory(emptyPfRoot);
            var emptyLocator = new CheatEngineLocator([emptyPfRoot], static () => []);
            var missingFeedbacks = new List<string>();
            using (var missingVm = new SettingsViewModel(
                paths,
                db,
                keyProvider,
                ipcClient,
                guard,
                new ThemeManagerService(),
                openExternalUrl: url => openedUrls.Add(url),
                cheatEngineLocator: emptyLocator))
            {
                missingVm.StatusFeedbackRequested += msg => missingFeedbacks.Add(msg);
                await missingVm.InitializeAsync();
                Assert.False(missingVm.IsCheatEngineAvailable);
                Assert.Equal("未检测到", missingVm.CheatEngineStatusBadgeText);
                Assert.Contains("浏览选择", missingVm.CheatEngineStatusSummaryText, StringComparison.Ordinal);
                Assert.DoesNotContain("cheatengine.org", missingVm.CheatEngineStatusSummaryText, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("官网", missingVm.CheatEngineStatusSummaryText, StringComparison.Ordinal);
                Assert.DoesNotContain("下载", missingVm.CheatEngineStatusSummaryText, StringComparison.Ordinal);

                await missingVm.AutoDetectCheatEngineCommand.ExecuteAsync(null);
                Assert.NotEmpty(missingFeedbacks);
                Assert.All(missingFeedbacks, msg =>
                {
                    Assert.DoesNotContain("cheatengine.org", msg, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("官网", msg, StringComparison.Ordinal);
                    Assert.DoesNotContain("下载", msg, StringComparison.Ordinal);
                });
                Assert.Empty(openedUrls);
            }
        }
        finally
        {
            TryDeleteTempDir(tempDir);
        }
    }

    [Fact]
    public async Task TrainerWorkbenchViewModel_CheatEngineTable_ShowsBadgeReadmePreviewAndLocalMissingCeNotice()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"spawn-ce-wb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var paths = SpawnPaths.CreateIsolated(tempDir, workspaceRootHint: tempDir);
            paths.EnsureDirectoriesExist();
            await using var db = new SpawnDatabase(paths);
            await db.InitializeAsync();

            var game = new GameRecord
            {
                GameId = "game-ce-wb-1",
                Title = "Elden Demo",
                InstallDir = Path.Combine(tempDir, "Game"),
                ExecutableRelPath = "game.exe",
                AntiCheatTier = AntiCheatTier.Tier0,
            };
            await db.UpsertGameAsync(game);

            var ctRecord = new TrainerCatalogRecord
            {
                TrainerId = "tr-ct-1",
                GameId = game.GameId,
                Provider = TrainerProviderKind.LocalImport,
                DisplayName = "Elden Demo Table",
                SandboxRelativePath = @"game-ce-wb-1\tr-ct-1\elden.ct",
                FileSha256 = new string('b', 64),
                FileSize = 4096,
                ParseMode = TrainerParseMode.FreeHosted,
            };

            var readme = new TrainerCompanionReadmeDto
            {
                RelativePath = "README.txt",
                Content = "Disable anti-cheat and launch offline before attaching.",
                OriginalByteSize = 55,
                IsTruncated = false,
            };

            var openedUrls = new List<string>();
            using var guard = new AntiCheatGuardService(
                residualProcessProbe: static () => [],
                highRiskEnvironmentProbe: static () => new HighRiskEnvironmentReport([], []));

            using var vm = new TrainerWorkbenchViewModel(
                paths,
                db,
                new CeTestCatalogService(ctRecord, [readme]),
                new CeMissingRuntimeService(),
                new CeNoOpSnapshotService(),
                new CeAllowSafetyGate(),
                guard,
                new CeTestLibraryService(db),
                new CeNoOpLaunchService(),
                openExternalUrl: url => openedUrls.Add(url));

            await vm.LoadForGameAsync(new GameListItemViewModel(game));

            Assert.True(vm.HasBoundTrainer);
            Assert.True(vm.IsActiveTrainerCheatEngineTable);
            Assert.Equal("修改表", vm.ActiveTrainerArtifactBadgeText);
            Assert.Equal("本地导入 · Cheat Engine 表格", vm.TrainerSourceDomainText);
            Assert.Equal("使用 Cheat Engine 启动", vm.PrimaryActionButtonText);

            // Companion readme preview
            Assert.True(vm.HasCompanionReadmes);
            Assert.Equal("随包说明 · README.txt", vm.CompanionReadmeHeaderText);
            Assert.Contains("launch offline", vm.ActiveCompanionReadmeContent, StringComparison.Ordinal);

            // Launch when CE is missing displays local Settings notice with strictly zero external download URLs.
            await vm.ExecutePrimaryActionCommand.ExecuteAsync(null);
            Assert.True(vm.ShowCheatEngineMissingCard);
            Assert.Contains("设置 → 修改器", vm.CheatEngineMissingMessage, StringComparison.Ordinal);
            Assert.DoesNotContain("cheatengine.org", vm.CheatEngineMissingMessage, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("http://", vm.CheatEngineMissingMessage, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("https://", vm.CheatEngineMissingMessage, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("官网", vm.CheatEngineMissingMessage, StringComparison.Ordinal);
            Assert.DoesNotContain("下载", vm.CheatEngineMissingMessage, StringComparison.Ordinal);
            Assert.Empty(openedUrls);

            // ManagedTrainerItemViewModel also exposes CE badge & source label.
            var managedRow = new ManagedTrainerItemViewModel(
                ctRecord,
                new GameListItemViewModel(game),
                isRunning: false,
                isGuardLocked: false,
                isSafetyBlocked: false,
                onPrimaryAction: static _ => Task.CompletedTask,
                onOpenWorkbench: static _ => { },
                onOpenSandboxFolder: static _ => Task.CompletedTask,
                onVerifyIntegrity: static _ => Task.CompletedTask,
                onOpenVirusTotal: static _ => { },
                onRemove: static _ => Task.CompletedTask);
            Assert.True(managedRow.IsCheatEngineTable);
            Assert.Equal("修改表", managedRow.ArtifactKindBadgeText);
            Assert.Equal("本地导入 · Cheat Engine 表格", managedRow.ProviderLabel);
            Assert.Equal("CE 启动", managedRow.PrimaryActionText);
        }
        finally
        {
            TryDeleteTempDir(tempDir);
        }
    }

    [Fact]
    public void MainWindowXaml_CheatEngineSettingsAndWorkbenchBindings_AreWiredCleanlyWithZeroExternalDownloadLinks()
    {
        string repoRoot = LocateRepositoryRoot();
        string xaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Spawn.Host", "Views", "MainWindow.xaml"), Encoding.UTF8);

        Assert.Contains("Cheat Engine（.ct 修改表）", xaml, StringComparison.Ordinal);
        Assert.Contains("BrowseCheatEngineExecutableCommand", xaml, StringComparison.Ordinal);
        Assert.Contains("AutoDetectCheatEngineCommand", xaml, StringComparison.Ordinal);
        Assert.Contains("ClearCheatEnginePathCommand", xaml, StringComparison.Ordinal);
        Assert.Contains("CheatEnginePreferElevated", xaml, StringComparison.Ordinal);
        Assert.Contains("ShowCheatEngineMissingCard", xaml, StringComparison.Ordinal);
        Assert.Contains("CompanionReadmeHeaderText", xaml, StringComparison.Ordinal);
        Assert.Contains("ActiveCompanionReadmeContent", xaml, StringComparison.Ordinal);

        // Regression gate: strictly zero cheatengine.org download URLs, website commands, or download guidance banners.
        Assert.DoesNotContain("cheatengine.org", xaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("OpenCheatEngineOfficialWebsite", xaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CheatEngineOfficialWebsite", xaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("IsCheatEngineMissing", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("前往官网", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("打开官网", xaml, StringComparison.Ordinal);

        // Regression gate on public contracts and ViewModels: zero CE website / download guidance members.
        Type[] auditedTypes =
        [
            typeof(CheatEngineDetectionResult),
            typeof(TrainerLaunchOutcome),
            typeof(CheatEngineLocator),
            typeof(SettingsViewModel),
            typeof(TrainerWorkbenchViewModel),
        ];
        foreach (Type type in auditedTypes)
        {
            string[] memberNames = type.GetMembers().Select(static m => m.Name).ToArray();
            Assert.DoesNotContain(memberNames, static n => n.Contains("OfficialWebsite", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(memberNames, static n => n.Contains("OfficialDownload", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(memberNames, static n => n.Contains("OpenCheatEngine", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(memberNames, static n => string.Equals(n, "GuidanceUrl", StringComparison.OrdinalIgnoreCase));
        }

        // Regression gate on module spec documentation: zero cheatengine.org download links.
        string trainerDoc = File.ReadAllText(
            Path.Combine(repoRoot, "docs", "modules", "progress-saves-and-trainer.md"),
            Encoding.UTF8);
        Assert.DoesNotContain("cheatengine.org", trainerDoc, StringComparison.OrdinalIgnoreCase);
    }

    private static byte[] CreateMinimalValidPe64()
    {
        byte[] buf = new byte[512];
        buf[0] = 0x4D;
        buf[1] = 0x5A;
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x3C, 4), 0x80);
        buf[0x80] = (byte)'P';
        buf[0x81] = (byte)'E';
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x84, 2), 0x8664); // AMD64
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x86, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x94, 2), 0xF0);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x96, 2), 0x0002); // Executable
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x98, 2), 0x020B); // PE32+
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x98 + 32, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x98 + 36, 4), 0x200);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x98 + 56, 4), 0x2000);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x98 + 60, 4), 0x200);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0x98 + 68, 2), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0x98 + 108, 4), 16);
        return buf;
    }

    private static string LocateRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Spawn.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing Spawn.sln.");
    }

    private static void TryDeleteTempDir(string path)
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private sealed class CeTestCatalogService(TrainerCatalogRecord rec, IReadOnlyList<TrainerCompanionReadmeDto> readmes) : ITrainerCatalogService
    {
        public Task<TrainerMatchResult> MatchAsync(string gameId, string? userSearchOverride = null, CancellationToken ct = default) =>
            Task.FromResult(new TrainerMatchResult { GameId = gameId, EffectiveQuery = string.Empty });
        public Task<TrainerImportResult> DownloadAsync(string gameId, TrainerCandidate candidate, IProgress<TrainerDownloadProgress>? progress = null, CancellationToken ct = default) =>
            Task.FromResult(new TrainerImportResult { Succeeded = false });
        public Task<TrainerImportResult> ImportLocalAsync(string gameId, string userSelectedPath, CancellationToken ct = default) =>
            Task.FromResult(new TrainerImportResult { Succeeded = true, Trainer = rec, CompanionReadmes = readmes });
        public Task<TrainerIntegrityReport> VerifyAsync(string trainerId, CancellationToken ct = default) =>
            Task.FromResult(new TrainerIntegrityReport { TrainerId = trainerId, IsValid = true, FileExists = true, HashMatches = true, IsInsideSandbox = true });
        public Task RemoveAsync(string trainerId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<TrainerCatalogRecord>> ListForGameAsync(string gameId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TrainerCatalogRecord>>([rec]);
        public Task<IReadOnlyList<TrainerCompanionReadmeDto>> GetCompanionReadmesAsync(string trainerId, CancellationToken ct = default) =>
            Task.FromResult(readmes);
    }

    private sealed class CeMissingRuntimeService : ITrainerRuntimeService
    {
        public TrainerRuntimeState State => TrainerRuntimeState.Ready;
        public TrainerSessionHandle? ActiveSession => null;
        public event EventHandler<TrainerRuntimeStateChanged>? StateChanged { add { } remove { } }

        public Task<TrainerLaunchOutcome> LaunchAsync(string trainerId, TrainerLaunchOptions options, CancellationToken ct = default) =>
            Task.FromResult(new TrainerLaunchOutcome
            {
                Succeeded = false,
                FailureKind = TrainerLaunchFailureKind.CheatEngineNotConfigured,
                Message = "未找到本机 Cheat Engine 程序，请先在「设置 → 修改器」中指定已安装路径后再启动。",
            });

        public Task TriggerHotkeyAsync(string sessionId, string entryId, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOriginalWindowVisibleAsync(string sessionId, bool visible, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(string sessionId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class CeNoOpSnapshotService : IPreTrainerSaveSnapshotService
    {
        public Task<PreTrainerSnapshotResult> CreateAsync(string gameId, string? trainerId, CancellationToken ct = default) =>
            Task.FromResult(new PreTrainerSnapshotResult { Succeeded = true, Status = PreTrainerSnapshotStatus.Skipped });
        public Task<IReadOnlyList<PreTrainerSnapshotRecord>> ListAsync(string gameId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PreTrainerSnapshotRecord>>([]);
        public Task<PreTrainerRestoreResult> RestoreAsync(string snapshotId, CancellationToken ct = default) =>
            Task.FromResult(new PreTrainerRestoreResult { Succeeded = false });
    }

    private sealed class CeAllowSafetyGate : ITrainerSafetyGate
    {
        public bool IsWatchdogActive => false;
        public event EventHandler<TrainerEmergencyStopEvent>? EmergencyStopTriggered { add { } remove { } }
        public Task<FourLayerAntiCheatReport> InspectGameFourLayerAsync(GameRecord game, bool allowOnlineLookup = true, CancellationToken ct = default) =>
            Task.FromResult(new FourLayerAntiCheatReport { EffectiveTier = AntiCheatTier.Tier0, HasSinglePlayerCategory = true });
        public Task<LiveAntiCheatProbeReport> ProbeLiveAntiCheatAsync(CancellationToken ct = default) =>
            Task.FromResult(new LiveAntiCheatProbeReport());
        public Task<VerifiedOfflineBypass> EvaluateOfflineBypassAsync(GameRecord game, CancellationToken ct = default) =>
            Task.FromResult(new VerifiedOfflineBypass { GameId = game.GameId, StaticAntiCheatTier = AntiCheatTier.Tier0, IsLiveAntiCheatClear = true });
        public Task<TrainerAllowanceDecision> EvaluateTrainerAllowanceAsync(GameRecord game, bool strictVanguardMode = false, CancellationToken ct = default) =>
            Task.FromResult(new TrainerAllowanceDecision { Outcome = TrainerAllowanceOutcome.Allowed, IsAllowed = true, Message = "Tier 0" });
        public void NotifyTrainerSessionStarted(string sessionId, string gameId) { }
        public void NotifyTrainerSessionEnded(string sessionId) { }
    }

    private sealed class CeTestLibraryService(SpawnDatabase db) : IGameLibraryService
    {
        public Task<IReadOnlyList<GameRecord>> GetAllGamesAsync(CancellationToken cancellationToken = default) => db.GetAllGamesAsync(cancellationToken);
        public Task<GameRecord?> GetGameByIdAsync(string gameId, CancellationToken cancellationToken = default) => db.GetGameByIdAsync(gameId, cancellationToken);
        public Task<GameRecord?> ImportGameAsync(string directoryOrExePath, CancellationToken cancellationToken = default) => Task.FromResult<GameRecord?>(null);
        public Task<IReadOnlyList<GameRecord>> ScanLibraryDirectoryAsync(string rootDirectory, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GameRecord>>([]);
        public Task<GameRecord?> RescanGameAsync(string gameId, CancellationToken cancellationToken = default) => db.GetGameByIdAsync(gameId, cancellationToken);
        public Task<GameRecord?> UpdateGameMetadataAsync(string gameId, GameMetadataUpdate update, CancellationToken cancellationToken = default) => db.GetGameByIdAsync(gameId, cancellationToken);
        public Task<bool> RemoveGameAsync(string gameId, CancellationToken cancellationToken = default) => db.DeleteGameAsync(gameId, cancellationToken);
    }

    private sealed class CeNoOpLaunchService : IGameLaunchService
    {
        public IReadOnlyDictionary<string, ActiveGameSession> ActiveSessions { get; } = new Dictionary<string, ActiveGameSession>();
        public event EventHandler<ActiveGameSessionChangedEvent>? SessionChanged { add { } remove { } }
        public ActiveGameSession? GetActiveSession(string gameId) => null;
        public Task<GameLaunchResult> LaunchGameAsync(string gameId, CancellationToken cancellationToken = default) => Task.FromResult(GameLaunchResult.Failure("STUB", "stub"));
        public Task<bool> StopGameAsync(string gameId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public void RegisterTrustedOverlayWindow(nint windowHandle, int processId) { }
        public void UnregisterTrustedOverlayWindow(nint windowHandle) { }
    }
}
