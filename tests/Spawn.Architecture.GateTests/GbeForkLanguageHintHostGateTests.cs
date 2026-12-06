using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Host;
using Spawn.Host.Helpers;
using Spawn.Host.Services;
using Spawn.Host.ViewModels;
using Spawn.Host.Views;
using Xunit;

namespace Spawn.Architecture.GateTests;

/// <summary>
/// Headless Host ViewModel &amp; WPF STA integration tests for Issue #104:
/// verifies the clickable status-banner「切换语言」shortcut after activating the offline achievement patch
/// when a pre-existing non-Chinese <c>configs.user.ini</c> was preserved untouched (covering both Library
/// and Achievements Center views, <c>FocusLanguageSection</c> routing, banner action cleanup, and D-37 compliance).
/// </summary>
[Collection(WpfStaHeadlessCollection.Name)]
public sealed class GbeForkLanguageHintHostGateTests
{
    private static readonly string[] BannedPlayerJargon =
    [
        "gbe_fork", "Goldberg", "GSE", "DLL", "INI", "configs.user.ini", "SHA-256", "Tier", "steam_api",
    ];

    [Fact]
    public async Task ActivateGbeFork_PreservedNonChineseConfig_LibraryAndAchievementsCenter_WiresDirectLanguageShortcut()
    {
        bool previousShowTechnicalDetails = UiPreferences.Instance.ShowTechnicalDetails;
        UiPreferences.Instance.ShowTechnicalDetails = false;

        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-gbe-hint-host-{Guid.NewGuid():N}");
        string dataDir = Path.Combine(tempRoot, "data");
        string gameADir = Path.Combine(tempRoot, "games", "EnglishTitle");
        string gameBDir = Path.Combine(tempRoot, "games", "ChineseTitle");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(gameADir);
        Directory.CreateDirectory(gameBDir);

        try
        {
            await File.WriteAllBytesAsync(Path.Combine(gameADir, "EnglishTitle.exe"), [0x4D, 0x5A]);
            string gameASettings = Directory.CreateDirectory(Path.Combine(gameADir, "steam_settings")).FullName;
            string gameAUserIni = Path.Combine(gameASettings, "configs.user.ini");
            await File.WriteAllTextAsync(
                gameAUserIni,
                "[user::general]\r\naccount_name=Player\r\naccount_steamid=76561198000012345\r\nlanguage=english\r\n",
                Encoding.UTF8);

            await File.WriteAllBytesAsync(Path.Combine(gameBDir, "ChineseTitle.exe"), [0x4D, 0x5A]);
            string gameBSettings = Directory.CreateDirectory(Path.Combine(gameBDir, "steam_settings")).FullName;
            await File.WriteAllTextAsync(
                Path.Combine(gameBSettings, "configs.user.ini"),
                "[user::general]\r\naccount_name=Player\r\nlanguage=schinese\r\n",
                Encoding.UTF8);

            var paths = SpawnPaths.CreateIsolated(dataDir, workspaceRootHint: tempRoot);
            paths.EnsureDirectoriesExist();

            var fakeAchievements = new ControllableAchievementService();
            var services = new ServiceCollection();
            App.RegisterHostCoreAndModuleServices(services, paths);
            services.Replace(ServiceDescriptor.Singleton<IAchievementService>(fakeAchievements));

            await using ServiceProvider sp = services.BuildServiceProvider();
            var db = sp.GetRequiredService<SpawnDatabase>();
            await db.InitializeAsync();

            var gameA = new GameRecord
            {
                GameId = "game-hint-a",
                Title = "English Title",
                SortTitle = "English Title",
                InstallDir = gameADir,
                ExecutableRelPath = "EnglishTitle.exe",
                PlatformSource = PlatformSource.Steamrip,
                AntiCheatTier = AntiCheatTier.Tier0,
                AchievementCaptureMode = AchievementCaptureMode.PendingGbeForkActivation,
            };
            var gameB = new GameRecord
            {
                GameId = "game-hint-b",
                Title = "Chinese Title",
                SortTitle = "Chinese Title",
                InstallDir = gameBDir,
                ExecutableRelPath = "ChineseTitle.exe",
                PlatformSource = PlatformSource.Steamrip,
                AntiCheatTier = AntiCheatTier.Tier0,
                AchievementCaptureMode = AchievementCaptureMode.PendingGbeForkActivation,
            };
            await db.UpsertGameAsync(gameA);
            await db.UpsertGameAsync(gameB);

            var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            mainVm.ConfirmPromptHandler = _ => true;
            await mainVm.InitializeAsync();

            GameListItemViewModel vmA = Assert.Single(mainVm.AllGames, g => g.GameId == gameA.GameId);
            GameListItemViewModel vmB = Assert.Single(mainVm.AllGames, g => g.GameId == gameB.GameId);

            // 1. Library view activation with preserved English config -> D-37 banner + clickable「切换语言」shortcut.
            mainVm.ActiveSection = PrimaryNavSection.Library;
            mainVm.SelectLibraryGameCommand.Execute(vmA);
            fakeAchievements.NextActivationResult = GbeForkActivationResult.Ok(
                "已成功备份原始 DLL 并无损激活 gbe_fork 离线成就引擎。",
                preservedConfigLanguageCode: "english");

            await mainVm.ActivateGbeForkPatchCommand.ExecuteAsync(null);

            Assert.False(mainVm.IsStatusBannerError);
            Assert.Contains("英语", mainVm.StatusBannerMessage, StringComparison.Ordinal);
            Assert.Contains("切换语言", mainVm.StatusBannerMessage, StringComparison.Ordinal);
            Assert.Equal("切换语言", mainVm.StatusBannerActionLabel);
            Assert.False(string.IsNullOrWhiteSpace(mainVm.StatusBannerActionToolTip));
            foreach (string banned in BannedPlayerJargon)
            {
                Assert.DoesNotContain(banned, mainVm.StatusBannerMessage, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(banned, mainVm.StatusBannerActionLabel, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(banned, mainVm.StatusBannerActionToolTip, StringComparison.OrdinalIgnoreCase);
            }

            // Even after selecting a different game in the sidebar, clicking「切换语言」opens the activated game (gameA)
            // with FocusLanguageSection == true!
            mainVm.SelectLibraryGameCommand.Execute(vmB);
            GamePropertiesEditRequest? capturedRequest = null;
            mainVm.EditGamePropertiesHandler = req =>
            {
                capturedRequest = req;
                // Simulate player switching language inside the dialog and closing without pressing Save.
                GameLanguageInspectionResult inspected = req.InspectGameLanguageAsync!(CancellationToken.None).GetAwaiter().GetResult();
                Assert.Equal("english", inspected.CurrentLanguageCode);
                GameLanguageSwitchResult switched = req.SwitchGameLanguageAsync!("schinese", false, CancellationToken.None).GetAwaiter().GetResult();
                Assert.True(switched.Succeeded, switched.Message);
                return null;
            };

            await mainVm.ExecuteStatusBannerActionCommand.ExecuteAsync(null);

            Assert.NotNull(capturedRequest);
            Assert.Equal(gameA.GameId, capturedRequest!.GameId);
            Assert.True(capturedRequest.FocusLanguageSection);
            Assert.Contains("language=schinese", await File.ReadAllTextAsync(gameAUserIni, Encoding.UTF8), StringComparison.Ordinal);
            // Stale non-Chinese banner & shortcut clear automatically after player switched language inside the dialog.
            Assert.Equal(string.Empty, mainVm.StatusBannerMessage);
            Assert.Equal(string.Empty, mainVm.StatusBannerActionLabel);

            // 2. Achievements Center single-game view (where header ⋯ menu has no Game Properties entry!):
            //    activating on gameA while Library SelectedGame is still gameB must open gameA's language card directly.
            mainVm.ActiveSection = PrimaryNavSection.Achievements;
            mainVm.SelectAchievementsGameItemCommand.Execute(Assert.Single(mainVm.AllGames, g => g.GameId == gameA.GameId));
            Assert.True(mainVm.ShowAchievementsSingleGamePanel);
            Assert.Equal(gameB.GameId, mainVm.SelectedGame?.GameId);

            fakeAchievements.NextActivationResult = GbeForkActivationResult.Ok(
                "已成功备份原始 DLL 并无损激活 gbe_fork 离线成就引擎。",
                preservedConfigLanguageCode: "japanese");

            await mainVm.ActivateGbeForkPatchCommand.ExecuteAsync(null);

            Assert.False(mainVm.IsStatusBannerError);
            Assert.Contains("日语", mainVm.StatusBannerMessage, StringComparison.Ordinal);
            Assert.Equal("切换语言", mainVm.StatusBannerActionLabel);

            capturedRequest = null;
            int handlerCallCount = 0;
            mainVm.EditGamePropertiesHandler = req =>
            {
                handlerCallCount++;
                capturedRequest = req;
                return null;
            };

            await mainVm.ExecuteStatusBannerActionCommand.ExecuteAsync(null);

            Assert.Equal(1, handlerCallCount);
            Assert.NotNull(capturedRequest);
            Assert.Equal(gameA.GameId, capturedRequest!.GameId);
            Assert.True(capturedRequest.FocusLanguageSection);

            // 3. DismissStatusBannerCommand clears action label, tooltip, and callback (no stale leakage).
            mainVm.DismissStatusBannerCommand.Execute(null);
            Assert.Equal(string.Empty, mainVm.StatusBannerMessage);
            Assert.Equal(string.Empty, mainVm.StatusBannerActionLabel);
            Assert.Equal(string.Empty, mainVm.StatusBannerActionToolTip);

            await mainVm.ExecuteStatusBannerActionCommand.ExecuteAsync(null);
            Assert.Equal(1, handlerCallCount);

            // 4. Subsequent activation without preserved non-Chinese config clears any previous banner action.
            fakeAchievements.NextActivationResult = GbeForkActivationResult.Ok(
                "已成功备份原始 DLL 并无损激活 gbe_fork 离线成就引擎。",
                preservedConfigLanguageCode: "japanese");
            await mainVm.ActivateGbeForkPatchCommand.ExecuteAsync(null);
            Assert.Equal("切换语言", mainVm.StatusBannerActionLabel);

            fakeAchievements.NextActivationResult = GbeForkActivationResult.Ok(
                "已成功备份原始 DLL 并无损激活 gbe_fork 离线成就引擎。",
                preservedConfigLanguageCode: "schinese");
            await mainVm.ActivateGbeForkPatchCommand.ExecuteAsync(null);
            Assert.Equal(string.Empty, mainVm.StatusBannerActionLabel);
            Assert.Equal(string.Empty, mainVm.StatusBannerActionToolTip);

            await mainVm.ExecuteStatusBannerActionCommand.ExecuteAsync(null);
            Assert.Equal(1, handlerCallCount);

            // 5. Regular EditGamePropertiesCommand keeps FocusLanguageSection == false by default.
            capturedRequest = null;
            await mainVm.EditGamePropertiesCommand.ExecuteAsync(null);
            Assert.NotNull(capturedRequest);
            Assert.False(capturedRequest!.FocusLanguageSection);
        }
        finally
        {
            UiPreferences.Instance.ShowTechnicalDetails = previousShowTechnicalDetails;
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Fact]
    public void MainWindow_HeadlessSta_StatusBannerActionButton_BindsLabelCommandToolTipAndVisibility()
    {
        Exception? staException = null;
        var staThread = new Thread(() =>
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-gbe-hint-sta-{Guid.NewGuid():N}");
            string dataDir = Path.Combine(tempRoot, "data");
            Directory.CreateDirectory(dataDir);
            try
            {
                var paths = SpawnPaths.CreateIsolated(dataDir, workspaceRootHint: tempRoot);
                paths.EnsureDirectoriesExist();

                var services = new ServiceCollection();
                App.RegisterHostCoreAndModuleServices(services, paths);
                ServiceProvider sp = services.BuildServiceProvider();
                try
                {
                    var db = sp.GetRequiredService<SpawnDatabase>();
                    db.InitializeAsync().GetAwaiter().GetResult();

                    var mainVm = sp.GetRequiredService<MainWindowViewModel>();
                    using var tray = new TrayIconService();
                    var window = new MainWindow(mainVm, tray, () => { });
                    try
                    {
                        window.Measure(new Size(1280, 800));
                        window.Arrange(new Rect(0, 0, 1280, 800));
                        window.UpdateLayout();

                        var actionBtn = Assert.IsType<Button>(window.FindName("StatusBannerActionButton"));

                        Binding? contentBinding = BindingOperations.GetBinding(actionBtn, ContentControl.ContentProperty);
                        Assert.NotNull(contentBinding);
                        Assert.Equal(nameof(MainWindowViewModel.StatusBannerActionLabel), contentBinding!.Path.Path);

                        Binding? toolTipBinding = BindingOperations.GetBinding(actionBtn, FrameworkElement.ToolTipProperty);
                        Assert.NotNull(toolTipBinding);
                        Assert.Equal(nameof(MainWindowViewModel.StatusBannerActionToolTip), toolTipBinding!.Path.Path);

                        Binding? commandBinding = BindingOperations.GetBinding(actionBtn, Button.CommandProperty);
                        Assert.NotNull(commandBinding);
                        Assert.Equal(nameof(MainWindowViewModel.ExecuteStatusBannerActionCommand), commandBinding!.Path.Path);

                        Binding? visBinding = BindingOperations.GetBinding(actionBtn, UIElement.VisibilityProperty);
                        Assert.NotNull(visBinding);
                        Assert.Equal(nameof(MainWindowViewModel.StatusBannerActionLabel), visBinding!.Path.Path);

                        static void FlushBindings() =>
                            Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.Background);

                        // Initially hidden when no action label is set.
                        FlushBindings();
                        Assert.Equal(Visibility.Collapsed, actionBtn.Visibility);

                        // Visible when StatusBannerActionLabel is populated.
                        mainVm.StatusBannerActionLabel = "切换语言";
                        FlushBindings();
                        Assert.Equal(Visibility.Visible, actionBtn.Visibility);
                        Assert.Equal("切换语言", actionBtn.Content);

                        // Collapses again when cleared.
                        mainVm.DismissStatusBannerCommand.Execute(null);
                        FlushBindings();
                        Assert.Equal(Visibility.Collapsed, actionBtn.Visibility);
                    }
                    finally
                    {
                        window.PrepareForApplicationExit();
                        window.Close();
                    }
                }
                finally
                {
                    sp.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            }
            catch (Exception ex)
            {
                staException = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                try
                {
                    if (Directory.Exists(tempRoot))
                    {
                        Directory.Delete(tempRoot, recursive: true);
                    }
                }
                catch
                {
                    // Best-effort temp cleanup.
                }
            }
        });

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.IsBackground = true;
        staThread.Start();
        Assert.True(staThread.Join(TimeSpan.FromSeconds(60)), "STA headless test timed out.");
        if (staException is not null)
        {
            ExceptionDispatchInfo.Capture(staException).Throw();
        }
    }

    private sealed class ControllableAchievementService : IAchievementService
    {
        public GbeForkActivationResult NextActivationResult { get; set; } = GbeForkActivationResult.Ok("ok");

        public event EventHandler<AchievementUnlockedNotification>? AchievementUnlocked
        {
            add { }
            remove { }
        }

        public Task<GameAchievementSummaryDto> GetGameAchievementsAsync(string gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GameAchievementSummaryDto { GameId = gameId, CanActivateGbeFork = true });

        public Task<IReadOnlyList<AchievementUnlockDto>> GetRecentUnlocksAsync(int limit = 20, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AchievementUnlockDto>>([]);

        public Task<GameAchievementSummaryDto> SyncGameSchemaAsync(string gameId, bool forceRefresh = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GameAchievementSummaryDto { GameId = gameId, CanActivateGbeFork = true });

        public Task<int> ScanLocalUnlocksAsync(string gameId, bool silentSeed = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<bool> SetAchievementUnlockedAsync(string gameId, string apiName, bool unlocked, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<GbeForkActivationResult> ActivateGbeForkAsync(string gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult(NextActivationResult);

        public Task<GbeForkActivationResult> RestoreOriginalDllAsync(string gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult(GbeForkActivationResult.Ok("restored"));

        public Task SendTestToastAsync(string? gameId = null, OverlayThemeKind? themeOverride = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task StartMonitoringAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopMonitoringAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
