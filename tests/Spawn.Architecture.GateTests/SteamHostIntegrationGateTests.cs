using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Host;
using Spawn.Host.ViewModels;
using Spawn.OverlayHost.Audio;
using Xunit;

namespace Spawn.Architecture.GateTests;

/// <summary>
/// Headless integration tests covering Host DI composition for Steam launch services,
/// <see cref="MainWindowViewModel"/> Steam shortcut sync failure cleanup (preventing permanently locked launch buttons),
/// and <see cref="SynthesizedUnlockSoundPlayer"/> propagation of <see cref="OverlayToastRequest.SteamInstallDirectoryOverride"/>.
/// </summary>
[Collection(WpfStaHeadlessCollection.Name)]
public sealed class SteamHostIntegrationGateTests
{
    [Fact]
    public async Task HostDiComposition_RegistersAndResolvesSteamServicesAndMainWindowViewModelCleanly()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-steam-di-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var paths = new SpawnPaths(explicitDataDir: Path.Combine(tempRoot, "data"), explicitIdentity: "spawn-dev-test");
            paths.EnsureDirectoriesExist();

            var services = new ServiceCollection();
            App.RegisterHostCoreAndModuleServices(services, paths);

            await using ServiceProvider sp = services.BuildServiceProvider();
            var db = sp.GetRequiredService<SpawnDatabase>();
            await db.InitializeAsync();

            var locator = sp.GetRequiredService<ISteamClientLocator>();
            var shortcutService = sp.GetRequiredService<ISteamShortcutService>();
            var launchService = sp.GetRequiredService<IGameLaunchService>();
            var achievementService = sp.GetRequiredService<IAchievementService>();
            var gameDataService = sp.GetRequiredService<IGameDataManagementService>();
            var settingsVm = sp.GetRequiredService<SettingsViewModel>();
            var mainVm = sp.GetRequiredService<MainWindowViewModel>();

            Assert.NotNull(locator);
            Assert.NotNull(shortcutService);
            Assert.NotNull(launchService);
            Assert.NotNull(achievementService);
            Assert.NotNull(gameDataService);
            Assert.NotNull(settingsVm);
            Assert.Same(locator, mainVm.SteamClientLocator);
            Assert.Same(shortcutService, mainVm.SteamShortcutService);
        }
        finally
        {
            TryDeleteTempDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task MainWindowViewModel_SteamSyncFailureAndException_ClearLaunchingStateWithoutLockingPrimaryButton()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-steam-vm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var paths = new SpawnPaths(explicitDataDir: Path.Combine(tempRoot, "data"), explicitIdentity: "spawn-dev-test");
            paths.EnsureDirectoriesExist();

            string gameDir = Path.Combine(tempRoot, "games", "SyncFailureGame");
            Directory.CreateDirectory(gameDir);
            File.WriteAllBytes(Path.Combine(gameDir, "game.exe"), [0x4D, 0x5A]);

            var stubLocator = new StubSteamClientLocator();
            var stubShortcutService = new StubFailingSteamShortcutService();

            var services = new ServiceCollection();
            App.RegisterHostCoreAndModuleServices(services, paths);
            services.Replace(ServiceDescriptor.Singleton<ISteamClientLocator>(stubLocator));
            services.Replace(ServiceDescriptor.Singleton<ISteamShortcutService>(stubShortcutService));

            await using ServiceProvider sp = services.BuildServiceProvider();
            var db = sp.GetRequiredService<SpawnDatabase>();
            await db.InitializeAsync();

            var gameRecord = new GameRecord
            {
                GameId = SpawnId.NewUlid(),
                Title = "Sync Failure Recovery Game",
                InstallDir = gameDir,
                ExecutableRelPath = "game.exe",
                PlatformSource = PlatformSource.Standalone,
                AntiCheatTier = AntiCheatTier.Tier0,
            };
            await db.UpsertGameAsync(gameRecord);

            var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            mainVm.ConfirmPromptHandler = _ => true;
            await mainVm.InitializeAsync();

            GameListItemViewModel gameVm = Assert.Single(mainVm.AllGames, g => g.GameId == gameRecord.GameId);
            mainVm.SelectLibraryGameCommand.Execute(gameVm);
            Assert.Equal(GameLaunchButtonPhase.Idle, mainVm.PrimaryLaunchButtonPhase);
            Assert.True(mainVm.IsPrimaryLaunchButtonEnabled);

            // Case 1: NeedsSteamRestartToSync -> sync returns Succeeded = false -> button MUST NOT stay stuck in Launching.
            stubShortcutService.NextPrepareStatus = SteamLaunchPreparationStatus.NeedsSteamRestartToSync;
            stubShortcutService.ThrowOnApply = false;
            await mainVm.LaunchGameWithModeAsync(gameVm, GameLaunchMode.Steam);

            Assert.Equal(GameLaunchButtonPhase.Idle, mainVm.PrimaryLaunchButtonPhase);
            Assert.True(mainVm.IsPrimaryLaunchButtonEnabled);
            Assert.False(mainVm.IsSyncingSteamShortcutForSelected);
            Assert.True(mainVm.IsStatusBannerError);

            // Case 2: NeedsSteamRestartToSync -> sync throws exception -> button MUST NOT stay stuck in Launching.
            stubShortcutService.ThrowOnApply = true;
            await mainVm.LaunchGameWithModeAsync(gameVm, GameLaunchMode.Steam);

            Assert.Equal(GameLaunchButtonPhase.Idle, mainVm.PrimaryLaunchButtonPhase);
            Assert.True(mainVm.IsPrimaryLaunchButtonEnabled);
            Assert.False(mainVm.IsSyncingSteamShortcutForSelected);
            Assert.True(mainVm.IsStatusBannerError);

            // Case 3: NeedsShortcutWriteSteamClosed -> sync returns Succeeded = false -> button MUST NOT stay stuck in Launching.
            stubShortcutService.NextPrepareStatus = SteamLaunchPreparationStatus.NeedsShortcutWriteSteamClosed;
            stubShortcutService.ThrowOnApply = false;
            await mainVm.LaunchGameWithModeAsync(gameVm, GameLaunchMode.Steam);

            Assert.Equal(GameLaunchButtonPhase.Idle, mainVm.PrimaryLaunchButtonPhase);
            Assert.True(mainVm.IsPrimaryLaunchButtonEnabled);
            Assert.False(mainVm.IsSyncingSteamShortcutForSelected);
            Assert.True(mainVm.IsStatusBannerError);
        }
        finally
        {
            TryDeleteTempDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task MainWindowViewModel_DoubleClickDuringAsyncSteamPreparation_BlocksReentrantSecondLaunch()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-steam-reentrant-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var paths = new SpawnPaths(explicitDataDir: Path.Combine(tempRoot, "data"), explicitIdentity: "spawn-dev-test");
            paths.EnsureDirectoriesExist();

            string gameDir = Path.Combine(tempRoot, "games", "ReentrantGame");
            Directory.CreateDirectory(gameDir);
            File.WriteAllBytes(Path.Combine(gameDir, "game.exe"), [0x4D, 0x5A]);

            var stubLocator = new StubSteamClientLocator();
            var gatedShortcutService = new GatedPreparationSteamShortcutService();

            var services = new ServiceCollection();
            App.RegisterHostCoreAndModuleServices(services, paths);
            services.Replace(ServiceDescriptor.Singleton<ISteamClientLocator>(stubLocator));
            services.Replace(ServiceDescriptor.Singleton<ISteamShortcutService>(gatedShortcutService));

            await using ServiceProvider sp = services.BuildServiceProvider();
            var db = sp.GetRequiredService<SpawnDatabase>();
            await db.InitializeAsync();

            var gameRecord = new GameRecord
            {
                GameId = SpawnId.NewUlid(),
                Title = "Reentrant Guard Game",
                InstallDir = gameDir,
                ExecutableRelPath = "game.exe",
                PlatformSource = PlatformSource.Standalone,
                AntiCheatTier = AntiCheatTier.Tier0,
            };
            await db.UpsertGameAsync(gameRecord);

            var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            await mainVm.InitializeAsync();
            GameListItemViewModel gameVm = Assert.Single(mainVm.AllGames, g => g.GameId == gameRecord.GameId);
            mainVm.SelectLibraryGameCommand.Execute(gameVm);

            // Fire first launch — pauses inside async PrepareLaunchAsync BEFORE launch starts.
            Task firstLaunch = mainVm.LaunchGameWithModeAsync(gameVm, GameLaunchMode.Steam);
            await gatedShortcutService.EnteredPrepare.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(GameLaunchButtonPhase.Launching, mainVm.PrimaryLaunchButtonPhase);
            Assert.False(mainVm.IsPrimaryLaunchButtonEnabled);

            // Second rapid click while first is still awaiting DB/PrepareLaunchAsync MUST be ignored immediately!
            Task secondLaunch = mainVm.LaunchGameWithModeAsync(gameVm, GameLaunchMode.Steam);
            await secondLaunch.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, gatedShortcutService.PrepareCallCount);

            // Release first launch (blocked result) -> state resets cleanly to Idle.
            gatedShortcutService.ReleasePrepare.TrySetResult(new SteamLaunchPreparationResult
            {
                Status = SteamLaunchPreparationStatus.BlockedSteamNotFound,
                ErrorMessage = "Simulated blocked result.",
            });
            await firstLaunch.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(1, gatedShortcutService.PrepareCallCount);
            Assert.Equal(GameLaunchButtonPhase.Idle, mainVm.PrimaryLaunchButtonPhase);
            Assert.True(mainVm.IsPrimaryLaunchButtonEnabled);
        }
        finally
        {
            TryDeleteTempDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task MainWindowViewModel_MissingInstallFolder_DisablesAlternateLaunchAndRechecksBeforeSteamLaunch()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-steam-missing-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var paths = new SpawnPaths(explicitDataDir: Path.Combine(tempRoot, "data"), explicitIdentity: "spawn-dev-test");
            paths.EnsureDirectoriesExist();

            string missingGameDir = Path.Combine(tempRoot, "games", "MovedSteamGame");
            var stubLocator = new StubSteamClientLocator();
            var gatedShortcutService = new GatedPreparationSteamShortcutService();
            gatedShortcutService.ReleasePrepare.TrySetResult(new SteamLaunchPreparationResult
            {
                Status = SteamLaunchPreparationStatus.BlockedSteamNotFound,
                ErrorMessage = "Simulated post-recheck stop.",
            });

            var services = new ServiceCollection();
            App.RegisterHostCoreAndModuleServices(services, paths);
            services.Replace(ServiceDescriptor.Singleton<ISteamClientLocator>(stubLocator));
            services.Replace(ServiceDescriptor.Singleton<ISteamShortcutService>(gatedShortcutService));

            await using ServiceProvider sp = services.BuildServiceProvider();
            var db = sp.GetRequiredService<SpawnDatabase>();
            await db.InitializeAsync();

            var gameRecord = new GameRecord
            {
                GameId = SpawnId.NewUlid(),
                Title = "Moved Steam Game",
                InstallDir = missingGameDir,
                ExecutableRelPath = "game.exe",
                PlatformSource = PlatformSource.Standalone,
                AntiCheatTier = AntiCheatTier.Tier0,
            };
            await db.UpsertGameAsync(gameRecord);

            var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            await mainVm.InitializeAsync();
            await mainVm.MissingInstallRefreshTask;

            GameListItemViewModel gameVm = Assert.Single(mainVm.AllGames, g => g.GameId == gameRecord.GameId);
            mainVm.SelectLibraryGameCommand.Execute(gameVm);

            Assert.True(gameVm.IsInstallMissing);
            Assert.False(mainVm.IsPrimaryLaunchButtonEnabled);
            Assert.False(mainVm.CanExecuteAlternateLaunchForSelected);
            Assert.Contains("找不到游戏文件", mainVm.AlternateLaunchMenuItemToolTip, StringComparison.Ordinal);

            // Alternate Steam launch MUST NOT bypass the missing-folder guard.
            await mainVm.LaunchGameWithModeAsync(gameVm, GameLaunchMode.Steam);
            Assert.Equal(0, gatedShortcutService.PrepareCallCount);
            Assert.True(mainVm.IsStatusBannerError);
            Assert.True(gameVm.IsInstallMissing);

            // Once the folder comes back on disk, LaunchGameWithModeAsync rechecks, clears IsInstallMissing, and proceeds.
            Directory.CreateDirectory(missingGameDir);
            File.WriteAllBytes(Path.Combine(missingGameDir, "game.exe"), [0x4D, 0x5A]);

            await mainVm.LaunchGameWithModeAsync(gameVm, GameLaunchMode.Steam);
            await mainVm.MissingInstallRefreshTask;

            Assert.False(gameVm.IsInstallMissing);
            Assert.Equal(1, gatedShortcutService.PrepareCallCount);
            Assert.True(mainVm.IsPrimaryLaunchButtonEnabled);
            Assert.True(mainVm.CanExecuteAlternateLaunchForSelected);
        }
        finally
        {
            TryDeleteTempDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task MainWindowViewModel_ExistingSteamLocalGame_DefaultsToSteamLaunch_SupportsAlternateDirectAndPersistedOverride()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-steam-default-vm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var paths = new SpawnPaths(explicitDataDir: Path.Combine(tempRoot, "data"), explicitIdentity: "spawn-dev-test");
            paths.EnsureDirectoriesExist();

            string gameDir = Path.Combine(tempRoot, "games", "OfficialSteamDefault");
            Directory.CreateDirectory(gameDir);
            File.WriteAllBytes(Path.Combine(gameDir, "game.exe"), [0x4D, 0x5A]);

            var stubLocator = new StubSteamClientLocator();
            var officialShortcutService = new StubOfficialSteamShortcutService();
            var recordingLaunchService = new RecordingHostGameLaunchService();

            var services = new ServiceCollection();
            App.RegisterHostCoreAndModuleServices(services, paths);
            services.Replace(ServiceDescriptor.Singleton<ISteamClientLocator>(stubLocator));
            services.Replace(ServiceDescriptor.Singleton<ISteamShortcutService>(officialShortcutService));
            services.Replace(ServiceDescriptor.Singleton<IGameLaunchService>(recordingLaunchService));

            await using ServiceProvider sp = services.BuildServiceProvider();
            var db = sp.GetRequiredService<SpawnDatabase>();
            await db.InitializeAsync();

            var steamRecord = new GameRecord
            {
                GameId = SpawnId.NewUlid(),
                Title = "Official Steam Default Game",
                InstallDir = gameDir,
                ExecutableRelPath = "game.exe",
                PlatformSource = PlatformSource.SteamLocal,
                SteamAppId = 4115450,
                AntiCheatTier = AntiCheatTier.Tier0,
            };
            await db.UpsertGameAsync(steamRecord);

            // No launcher.launch_mode.<gameId> row exists (simulating already-imported Steam games in spawn.db).
            Assert.Null(await db.GetSettingAsync(AppSettingKeys.GetGameLaunchModeKey(steamRecord.GameId)));

            var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            await mainVm.InitializeAsync();
            await mainVm.MissingInstallRefreshTask;

            GameListItemViewModel gameVm = Assert.Single(mainVm.AllGames, g => g.GameId == steamRecord.GameId);
            mainVm.SelectLibraryGameCommand.Execute(gameVm);

            // 1. Default UI state reflects Steam launch with player-friendly copy (no raw protocol URI in tooltip).
            Assert.True(gameVm.IsOfficialSteamLaunchTarget);
            Assert.True(gameVm.IsSteamLaunchConfigured);
            Assert.Equal("通过 Steam 启动", gameVm.LaunchModeBadgeText);
            Assert.DoesNotContain("steam://rungameid", gameVm.LaunchModeBadgeToolTip, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("直接启动", mainVm.AlternateLaunchMenuItemText);
            Assert.True(mainVm.CanExecuteAlternateLaunchForSelected);

            // 2. Primary launch button routes through official Steam URI without writing shortcuts.vdf.
            await mainVm.PrimaryLaunchOrStopCommand.ExecuteAsync(null);
            Assert.Equal(1, officialShortcutService.PrepareCallCount);
            Assert.Single(recordingLaunchService.Calls);
            Assert.Equal(GameLaunchMode.Steam, recordingLaunchService.Calls[0].Options?.LaunchModeOverride);
            Assert.Equal("steam://rungameid/4115450", recordingLaunchService.Calls[0].Options?.SteamLaunchUri);

            // 3. Alternate launch menu item triggers one-off Direct launch without mutating default Steam setting.
            await mainVm.LaunchSelectedGameAlternateModeCommand.ExecuteAsync(null);
            Assert.Equal(2, recordingLaunchService.Calls.Count);
            Assert.Equal(GameLaunchMode.Direct, recordingLaunchService.Calls[1].Options?.LaunchModeOverride);
            Assert.True(gameVm.IsSteamLaunchConfigured);

            // 4. Editing game properties to Direct persists "Direct" across reload and switches primary launch to Direct.
            GamePropertiesEditRequest? capturedReq = null;
            mainVm.EditGamePropertiesHandler = req =>
            {
                capturedReq = req;
                return new GamePropertiesEditResult(
                    Title: req.Title,
                    ExecutableRelPath: req.ExecutableRelPath,
                    LaunchArguments: req.LaunchArguments,
                    SteamAppId: req.SteamAppId,
                    GogGameId: req.GogGameId,
                    CoverImagePath: req.CoverImagePath,
                    IconPath: req.IconPath,
                    LaunchMode: GameLaunchMode.Direct,
                    UseSteamAppIdAsShortcutName: false);
            };
            await mainVm.EditGamePropertiesCommand.ExecuteAsync(gameVm);

            Assert.NotNull(capturedReq);
            Assert.Equal(GameLaunchMode.Steam, capturedReq!.SteamLaunchSettings?.LaunchMode);
            Assert.Equal("Direct", await db.GetSettingAsync(AppSettingKeys.GetGameLaunchModeKey(steamRecord.GameId)));
            Assert.False(gameVm.IsSteamLaunchConfigured);
            Assert.Equal(string.Empty, gameVm.LaunchModeBadgeText);
            Assert.Equal("通过 Steam 启动", mainVm.AlternateLaunchMenuItemText);

            await mainVm.PrimaryLaunchOrStopCommand.ExecuteAsync(null);
            Assert.Equal(3, recordingLaunchService.Calls.Count);
            Assert.Null(recordingLaunchService.Calls[2].Options); // Direct default path (no Steam URI)

            // 5. Switching back to Steam clears the override key and restores Steam default.
            mainVm.EditGamePropertiesHandler = req => new GamePropertiesEditResult(
                Title: req.Title,
                ExecutableRelPath: req.ExecutableRelPath,
                LaunchArguments: req.LaunchArguments,
                SteamAppId: req.SteamAppId,
                GogGameId: req.GogGameId,
                CoverImagePath: req.CoverImagePath,
                IconPath: req.IconPath,
                LaunchMode: GameLaunchMode.Steam,
                UseSteamAppIdAsShortcutName: false);
            await mainVm.EditGamePropertiesCommand.ExecuteAsync(gameVm);

            Assert.Null(await db.GetSettingAsync(AppSettingKeys.GetGameLaunchModeKey(steamRecord.GameId)));
            Assert.True(gameVm.IsSteamLaunchConfigured);
            Assert.Equal("直接启动", mainVm.AlternateLaunchMenuItemText);

            // 6. Missing Steam client shows actionable guidance mentioning settings and temporary direct launch.
            ShellSteamBlockedPrompt? capturedBlockedPrompt = null;
            mainVm.SteamBlockedPromptHandler = prompt =>
            {
                capturedBlockedPrompt = prompt;
                return false;
            };
            officialShortcutService.SimulateMissingSteam = true;

            await mainVm.PrimaryLaunchOrStopCommand.ExecuteAsync(null);
            Assert.NotNull(capturedBlockedPrompt);
            Assert.True(capturedBlockedPrompt!.CanOpenSteamSettings);
            Assert.Contains("直接启动", capturedBlockedPrompt.Message, StringComparison.Ordinal);
            Assert.Equal(3, recordingLaunchService.Calls.Count);
        }
        finally
        {
            TryDeleteTempDirectory(tempRoot);
        }
    }

    [Fact]
    public void SynthesizedUnlockSoundPlayer_SteamAuthentic_ForwardsSteamInstallDirectoryOverrideAndReprobesOnChange()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-steam-sound-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string steamDirA = Directory.CreateDirectory(Path.Combine(tempRoot, "SteamA")).FullName;
            string steamDirB = Directory.CreateDirectory(Path.Combine(tempRoot, "SteamB")).FullName;
            string wavA = Path.Combine(steamDirA, "toast_a.wav");
            string wavB = Path.Combine(steamDirB, "toast_b.wav");
            File.WriteAllBytes(wavA, SynthesizedUnlockSoundPlayer.SynthesizeWavBytes(SynthesizedUnlockSoundPlayer.ChimePreset.SteamCrystal, 0.5f));
            File.WriteAllBytes(wavB, SynthesizedUnlockSoundPlayer.SynthesizeWavBytes(SynthesizedUnlockSoundPlayer.ChimePreset.Ps5Trophy, 0.5f));

            var probedOverrides = new List<string?>();
            using var player = new SynthesizedUnlockSoundPlayer(
                forceSilent: true,
                steamProbe: overrideDir =>
                {
                    probedOverrides.Add(overrideDir);
                    string? wav = string.Equals(overrideDir, steamDirA, StringComparison.OrdinalIgnoreCase)
                        ? wavA
                        : (string.Equals(overrideDir, steamDirB, StringComparison.OrdinalIgnoreCase) ? wavB : null);
                    return new SteamClientSoundProbeResult(
                        IsSteamInstalled: wav is not null,
                        SteamInstallDirectory: overrideDir,
                        AchievementToastWavPath: wav,
                        GamepadUiAchievementToastWavPath: null,
                        StatusMessage: wav is not null ? "ok" : "missing");
                });

            var reqA = new OverlayToastRequest
            {
                GameTitle = "Test",
                AchievementApiName = "ACH_A",
                DisplayName = "A",
                SoundPreset = OverlaySoundPreset.SteamAuthentic,
                SteamInstallDirectoryOverride = steamDirA,
                EnhanceRareAndPlatinumSound = false,
            };

            var clipA1 = player.TryResolveDecodedExternalClip(reqA);
            Assert.NotNull(clipA1);
            Assert.Single(probedOverrides);
            Assert.Equal(steamDirA, probedOverrides[0]);

            // Repeated call with identical override reuses cached clip without re-probing.
            var clipA2 = player.TryResolveDecodedExternalClip(reqA);
            Assert.NotNull(clipA2);
            Assert.Single(probedOverrides);

            // Switching SteamInstallDirectoryOverride invalidates cache and re-probes with steamDirB!
            var reqB = reqA with { AchievementApiName = "ACH_B", SteamInstallDirectoryOverride = steamDirB };
            var clipB = player.TryResolveDecodedExternalClip(reqB);
            Assert.NotNull(clipB);
            Assert.Equal(2, probedOverrides.Count);
            Assert.Equal(steamDirB, probedOverrides[1]);
        }
        finally
        {
            TryDeleteTempDirectory(tempRoot);
        }
    }

    private static void TryDeleteTempDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private sealed class StubSteamClientLocator : ISteamClientLocator
    {
        public SteamClientDiscoveryResult Discover(string? explicitInstallDirOverride = null, uint? preferredAccountId = null) =>
            new()
            {
                IsDetected = true,
                InstallDirectory = @"C:\FakeSteam",
                SteamExecutablePath = @"C:\FakeSteam\steam.exe",
                Source = SteamPathDiscoverySource.UserOverride,
                IsUserOverride = true,
                IsSteamRunning = true,
                SteamProcessId = 9999,
                ActiveAccountId = 12345,
            };

        public bool TryNormalizeInstallDirectory(
            string? rawPathOrExe,
            out string? normalizedInstallDir,
            out string? steamExePath,
            out string? errorMessage)
        {
            normalizedInstallDir = rawPathOrExe;
            steamExePath = rawPathOrExe is null ? null : Path.Combine(rawPathOrExe, "steam.exe");
            errorMessage = null;
            return !string.IsNullOrWhiteSpace(rawPathOrExe);
        }
    }

    private sealed class StubFailingSteamShortcutService : ISteamShortcutService
    {
        public SteamLaunchPreparationStatus NextPrepareStatus { get; set; } = SteamLaunchPreparationStatus.NeedsSteamRestartToSync;
        public bool ThrowOnApply { get; set; }

        public Task<SteamLaunchPreparationResult> PrepareLaunchAsync(
            GameRecord game,
            GameSteamLaunchSettings settings,
            string? steamInstallDirOverride = null,
            uint? preferredAccountId = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new SteamLaunchPreparationResult
            {
                Status = NextPrepareStatus,
                TargetKind = SteamLaunchTargetKind.NonSteamShortcut,
                TargetAccountId = 12345,
                ShortcutAppName = game.Title,
            });

        public Task<SteamShortcutSyncResult> ApplyShortcutAndRestartIfNeededAsync(
            GameRecord game,
            GameSteamLaunchSettings settings,
            bool allowGracefulSteamRestart,
            string? steamInstallDirOverride = null,
            uint? preferredAccountId = null,
            CancellationToken cancellationToken = default)
        {
            if (ThrowOnApply)
            {
                throw new InvalidOperationException("Simulated Steam sync transport failure.");
            }

            return Task.FromResult(new SteamShortcutSyncResult
            {
                Succeeded = false,
                ErrorMessage = "模拟 Steam 重启同步超时。",
            });
        }
    }

    private sealed class GatedPreparationSteamShortcutService : ISteamShortcutService
    {
        private int _prepareCalls;
        public int PrepareCallCount => Volatile.Read(ref _prepareCalls);
        public TaskCompletionSource<bool> EnteredPrepare { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<SteamLaunchPreparationResult> ReleasePrepare { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<SteamLaunchPreparationResult> PrepareLaunchAsync(
            GameRecord game,
            GameSteamLaunchSettings settings,
            string? steamInstallDirOverride = null,
            uint? preferredAccountId = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _prepareCalls);
            EnteredPrepare.TrySetResult(true);
            return ReleasePrepare.Task;
        }

        public Task<SteamShortcutSyncResult> ApplyShortcutAndRestartIfNeededAsync(
            GameRecord game,
            GameSteamLaunchSettings settings,
            bool allowGracefulSteamRestart,
            string? steamInstallDirOverride = null,
            uint? preferredAccountId = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new SteamShortcutSyncResult { Succeeded = false, ErrorMessage = "unused" });
    }

    private sealed class StubOfficialSteamShortcutService : ISteamShortcutService
    {
        private int _prepareCalls;
        public int PrepareCallCount => Volatile.Read(ref _prepareCalls);
        public bool SimulateMissingSteam { get; set; }

        public Task<SteamLaunchPreparationResult> PrepareLaunchAsync(
            GameRecord game,
            GameSteamLaunchSettings settings,
            string? steamInstallDirOverride = null,
            uint? preferredAccountId = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _prepareCalls);
            if (SimulateMissingSteam)
            {
                return Task.FromResult(new SteamLaunchPreparationResult
                {
                    Status = SteamLaunchPreparationStatus.BlockedSteamNotFound,
                    ErrorMessage = "未检测到本机 Steam 客户端，请在「设置 → 常规与游戏库」中手动指定 Steam 路径。",
                });
            }

            return Task.FromResult(new SteamLaunchPreparationResult
            {
                Status = SteamLaunchPreparationStatus.ReadyOfficialSteam,
                TargetKind = SteamLaunchTargetKind.OfficialSteamApp,
                LaunchUri = SteamShortcutsVdfSerializer.BuildOfficialRunGameIdUri(game.SteamAppId ?? 0),
                TargetAccountId = 12345,
            });
        }

        public Task<SteamShortcutSyncResult> ApplyShortcutAndRestartIfNeededAsync(
            GameRecord game,
            GameSteamLaunchSettings settings,
            bool allowGracefulSteamRestart,
            string? steamInstallDirOverride = null,
            uint? preferredAccountId = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new SteamShortcutSyncResult { Succeeded = true, LaunchUri = SteamShortcutsVdfSerializer.BuildOfficialRunGameIdUri(game.SteamAppId ?? 0) });
    }

    private sealed class RecordingHostGameLaunchService : IGameLaunchService
    {
        public List<(string GameId, GameLaunchExecutionOptions? Options)> Calls { get; } = [];
        public IReadOnlyDictionary<string, ActiveGameSession> ActiveSessions { get; } = new Dictionary<string, ActiveGameSession>();

        public event EventHandler<ActiveGameSessionChangedEvent>? SessionChanged { add { } remove { } }

        public ActiveGameSession? GetActiveSession(string gameId) => null;

        public Task<GameLaunchResult> LaunchGameAsync(string gameId, CancellationToken cancellationToken = default)
        {
            Calls.Add((gameId, null));
            return Task.FromResult(GameLaunchResult.Failure("RECORDED_ONLY", "Recorded direct launch"));
        }

        public Task<GameLaunchResult> LaunchGameAsync(
            string gameId,
            GameLaunchExecutionOptions options,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((gameId, options));
            return Task.FromResult(GameLaunchResult.Failure("RECORDED_ONLY", "Recorded options launch"));
        }

        public Task<bool> StopGameAsync(string gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<GameStopResult> StopGameAsync(
            string gameId,
            bool forceKill,
            TimeSpan? gracefulTimeout = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(GameStopResult.NotRunning());

        public void RegisterTrustedOverlayWindow(nint windowHandle, int processId) { }
        public void UnregisterTrustedOverlayWindow(nint windowHandle) { }
    }
}
