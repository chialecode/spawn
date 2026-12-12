using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Win32;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Host;
using Spawn.Host.Services;
using Spawn.Host.ViewModels;
using Spawn.Host.Views;
using Spawn.Modules.Launcher;
using Xunit;

namespace Spawn.Architecture.GateTests;

/// <summary>
/// Headless STA integration &amp; UX gate tests for automatic Steam game library detection across
/// startup background probing, Settings selection/re-import, Library banner/empty-state prompts,
/// dedicated <c>Steam</c> sidebar group/filter chip, and opt-in startup auto-import.
/// </summary>
[Collection(WpfStaHeadlessCollection.Name)]
public sealed class SteamLibraryAutoDetectHostGateTests
{
    [Fact]
    public async Task MainWindowViewModel_AutoDetectsSteamLibraryOnStartup_SupportsSelectiveAndOneClickImportAndSteamSidebarGroup()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-steam-lib-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string steamRoot = CreateSyntheticSteamInstall(tempRoot);
            var paths = new SpawnPaths(explicitDataDir: Path.Combine(tempRoot, "data"), explicitIdentity: "spawn-dev-test");
            paths.EnsureDirectoriesExist();

            var services = new ServiceCollection();
            App.RegisterHostCoreAndModuleServices(services, paths);
            services.Replace(ServiceDescriptor.Singleton<ISteamEnvironmentProbe>(new FakeSteamProbe(steamRoot)));
            services.Replace(ServiceDescriptor.Singleton(new GameScanOptions { AllowOnlineMetadataLookup = false }));

            await using ServiceProvider sp = services.BuildServiceProvider();
            var db = sp.GetRequiredService<SpawnDatabase>();
            await db.InitializeAsync();

            var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            await mainVm.InitializeAsync();
            await mainVm.SteamLibraryAutoDetectTask;

            // 1. Zero-config startup detection finds both games, leaves auto-import OFF by default, and shows empty-state prompt.
            Assert.False(mainVm.Settings.SteamAutoImportOnStartup);
            Assert.Empty(mainVm.AllGames);
            Assert.True(mainVm.Settings.IsSteamLibraryDetected);
            Assert.Equal(2, mainVm.UnimportedSteamGamesCount);
            Assert.True(mainVm.ShowLibraryEmptySteamGamesHint);
            Assert.False(mainVm.ShowUnimportedSteamGamesBanner); // Empty state shows card, not duplicate top banner
            Assert.Single(mainVm.Settings.DiscoveredSteamLibraries);
            Assert.Equal(2, mainVm.Settings.DiscoveredSteamGames.Count);
            Assert.Equal(2, mainVm.Settings.SelectedSteamGameCount);

            // 2. Selective import in Settings: uncheck Hollow Knight, import only Celeste.
            DiscoveredSteamGameViewModel hkVm = Assert.Single(mainVm.Settings.DiscoveredSteamGames, g => g.AppId == 367520);
            hkVm.IsSelected = false;
            Assert.Equal(1, mainVm.Settings.SelectedSteamGameCount);

            var observedImportNotifications = new List<string>();
            void OnSettingsPropertyChanged(object? _, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (!string.IsNullOrEmpty(e.PropertyName))
                {
                    observedImportNotifications.Add(e.PropertyName);
                }
            }

            mainVm.Settings.PropertyChanged += OnSettingsPropertyChanged;
            try
            {
                await mainVm.Settings.ImportSelectedSteamGamesCommand.ExecuteAsync(null);
            }
            finally
            {
                mainVm.Settings.PropertyChanged -= OnSettingsPropertyChanged;
            }

            // IsImportingSteamGames transitions must notify CanClearSelectedSteamGames alongside other command guards.
            Assert.Contains(nameof(SettingsViewModel.CanClearSelectedSteamGames), observedImportNotifications);
            Assert.Contains(nameof(SettingsViewModel.CanImportSelectedSteamGames), observedImportNotifications);
            Assert.Contains(nameof(SettingsViewModel.CanSelectAllSteamGames), observedImportNotifications);
            Assert.Contains(nameof(SettingsViewModel.CanRefreshSteamLibrary), observedImportNotifications);

            Assert.Single(mainVm.AllGames);
            GameListItemViewModel celesteItem = Assert.Single(mainVm.AllGames, g => g.Record.SteamAppId == 504230);
            Assert.Equal(PlatformSource.SteamLocal, celesteItem.PlatformSource);
            Assert.True(celesteItem.IsSteamLaunchConfigured);
            Assert.Equal("通过 Steam 启动", celesteItem.LaunchModeBadgeText);

            // Dedicated Steam sidebar group and SteamLocal filter chip surface the imported game cleanly.
            Assert.Contains(mainVm.VisibleLibraryGroups, g => g.GroupKey == "steam" && g.Items.Any(i => i.GameId == celesteItem.GameId));
            mainVm.SelectedLibrarySourceFilter = LibrarySourceFilter.SteamLocal;
            Assert.Single(mainVm.VisibleLibraryGroups);
            Assert.Equal(celesteItem.GameId, mainVm.VisibleLibraryGroups[0].Items.Single().GameId);
            mainVm.SelectedLibrarySourceFilter = LibrarySourceFilter.All;

            // Remaining 1 unimported Steam game surfaces the dismissible top banner when library is non-empty.
            Assert.Equal(1, mainVm.UnimportedSteamGamesCount);
            Assert.True(mainVm.ShowUnimportedSteamGamesBanner);

            mainVm.DismissSteamGamesBannerCommand.Execute(null);
            Assert.False(mainVm.ShowUnimportedSteamGamesBanner);

            // 3. One-click import remaining game cleanly imports Hollow Knight and clears pending count.
            await mainVm.ImportAllDetectedSteamGamesCommand.ExecuteAsync(null);
            Assert.Equal(2, mainVm.AllGames.Count);
            Assert.Equal(0, mainVm.UnimportedSteamGamesCount);
            Assert.False(mainVm.ShowUnimportedSteamGamesBanner);
            Assert.False(mainVm.ShowLibraryEmptySteamGamesHint);
            Assert.All(mainVm.Settings.DiscoveredSteamGames, g => Assert.False(g.CanSelect));

            // 4. Removing Celeste marks it PreviouslyRemoved in Settings (unchecked by default, manually re-importable!).
            var libraryService = sp.GetRequiredService<IGameLibraryService>();
            Assert.True(await libraryService.RemoveGameAsync(celesteItem.GameId));
            await mainVm.Settings.RefreshSteamLibraryDiscoveryAsync();

            Assert.Equal(0, mainVm.UnimportedSteamGamesCount);
            DiscoveredSteamGameViewModel removedCelesteVm = Assert.Single(mainVm.Settings.DiscoveredSteamGames, g => g.AppId == 504230);
            Assert.Equal(SteamDiscoveredGameStatus.PreviouslyRemoved, removedCelesteVm.Status);
            Assert.True(removedCelesteVm.CanSelect);
            Assert.False(removedCelesteVm.IsSelected);

            removedCelesteVm.IsSelected = true;
            await mainVm.Settings.ImportSelectedSteamGamesCommand.ExecuteAsync(null);
            Assert.Equal(2, mainVm.AllGames.Count);
            Assert.DoesNotContain(504230, await db.GetSteamIgnoredAppIdsAsync());
        }
        finally
        {
            TryDeleteTempDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task MainWindowViewModel_OptInSteamAutoImportOnStartup_AutomaticallyImportsNewGamesAndSkipsRemovedOnes()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-steam-auto-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string steamRoot = CreateSyntheticSteamInstall(tempRoot);
            var paths = new SpawnPaths(explicitDataDir: Path.Combine(tempRoot, "data"), explicitIdentity: "spawn-dev-test");
            paths.EnsureDirectoriesExist();

            var services = new ServiceCollection();
            App.RegisterHostCoreAndModuleServices(services, paths);
            services.Replace(ServiceDescriptor.Singleton<ISteamEnvironmentProbe>(new FakeSteamProbe(steamRoot)));
            services.Replace(ServiceDescriptor.Singleton(new GameScanOptions { AllowOnlineMetadataLookup = false }));

            await using ServiceProvider sp = services.BuildServiceProvider();
            var db = sp.GetRequiredService<SpawnDatabase>();
            await db.InitializeAsync();
            await db.SetSteamAutoImportOnStartupAsync(true);
            await db.AddSteamIgnoredAppIdAsync(367520); // Previously removed by user

            var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            await mainVm.InitializeAsync();
            await mainVm.SteamLibraryAutoDetectTask;

            Assert.True(mainVm.Settings.SteamAutoImportOnStartup);
            GameListItemViewModel onlyImported = Assert.Single(mainVm.AllGames);
            Assert.Equal(504230, onlyImported.Record.SteamAppId);
            Assert.Equal(PlatformSource.SteamLocal, onlyImported.PlatformSource);
            Assert.True(onlyImported.IsSteamLaunchConfigured);
            Assert.Equal(0, mainVm.UnimportedSteamGamesCount);
        }
        finally
        {
            TryDeleteTempDirectory(tempRoot);
        }
    }

    [Fact]
    public void HostXaml_TechnicalDetailMarkers_NeverConflictWithVisibilityOnSameElement()
    {
        string hostRoot = Path.Combine(LocateRepositoryRoot(), "src", "Spawn.Host");
        var offenders = new List<string>();

        foreach (string file in Directory.EnumerateFiles(hostRoot, "*.xaml", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }

            XDocument doc = XDocument.Load(file, LoadOptions.SetLineInfo);
            foreach (XElement el in doc.Descendants())
            {
                bool hasTechnicalVisibilityMarker = el.Attributes().Any(a =>
                    (a.Name.LocalName == "TechnicalDetail.Only" || a.Name.LocalName == "TechnicalDetail.PlayerOnly")
                    && string.Equals(a.Value, "True", StringComparison.OrdinalIgnoreCase));
                if (!hasTechnicalVisibilityMarker)
                {
                    continue;
                }

                bool hasDirectVisibility =
                    el.Attributes().Any(a => a.Name.LocalName == "Visibility")
                    || el.Elements().Any(c => c.Name.LocalName.EndsWith(".Visibility", StringComparison.Ordinal));
                if (hasDirectVisibility)
                {
                    int line = ((System.Xml.IXmlLineInfo)el).LineNumber;
                    offenders.Add($"{Path.GetFileName(file)}:{line} <{el.Name.LocalName}> combines TechnicalDetail.Only/PlayerOnly with Visibility on the same element");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "TechnicalDetail.Only/PlayerOnly owns UIElement.Visibility; wrap elements that also bind Visibility in a parent Border/Panel:\n"
            + string.Join('\n', offenders));
    }

    [Fact]
    public void MainWindow_HeadlessSta_SteamLibraryTechnicalSummary_RespectsShowTechnicalDetailsPreference()
    {
        Exception? staException = null;
        var staThread = new Thread(() =>
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-steam-tech-sta-{Guid.NewGuid():N}");
            string dataDir = Path.Combine(tempRoot, "data");
            Directory.CreateDirectory(dataDir);
            bool previousShowTechnical = UiPreferences.Instance.ShowTechnicalDetails;
            try
            {
                UiPreferences.Instance.ShowTechnicalDetails = false;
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
                    var window = new MainWindow(mainVm, tray, static () => { });
                    try
                    {
                        window.Measure(new Size(1280, 800));
                        window.Arrange(new Rect(0, 0, 1280, 800));
                        window.UpdateLayout();

                        var container = Assert.IsType<Border>(window.FindName("SteamLibraryTechnicalSummaryContainer"));
                        var textBlock = Assert.IsType<TextBlock>(window.FindName("SteamLibraryTechnicalSummaryTextBlock"));

                        Binding? containerVisBinding = BindingOperations.GetBinding(container, UIElement.VisibilityProperty);
                        Assert.NotNull(containerVisBinding);
                        Assert.Equal(nameof(UiPreferences.ShowTechnicalDetails), containerVisBinding!.Path.Path);
                        Assert.Same(UiPreferences.Instance, containerVisBinding.Source);

                        Binding? textVisBinding = BindingOperations.GetBinding(textBlock, UIElement.VisibilityProperty);
                        Assert.NotNull(textVisBinding);
                        Assert.Equal(nameof(SettingsViewModel.HasSteamLibraryTechnicalSummary), textVisBinding!.Path.Path);

                        static void FlushBindings() =>
                            Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.Background);

                        // Even when technical summary text is populated, outer container stays collapsed while ShowTechnicalDetails is OFF.
                        mainVm.Settings.SteamLibraryTechnicalSummaryText = @"Steam 根目录：C:\Steam · 已过滤 1 项运行库/工具";
                        UiPreferences.Instance.ShowTechnicalDetails = false;
                        FlushBindings();
                        Assert.Equal(Visibility.Collapsed, container.Visibility);
                        Assert.Equal(Visibility.Visible, textBlock.Visibility);

                        // Enabling ShowTechnicalDetails exposes the populated technical summary.
                        UiPreferences.Instance.ShowTechnicalDetails = true;
                        FlushBindings();
                        Assert.Equal(Visibility.Visible, container.Visibility);
                        Assert.Equal(Visibility.Visible, textBlock.Visibility);

                        // Clearing technical summary collapses the inner TextBlock even while ShowTechnicalDetails is ON.
                        mainVm.Settings.SteamLibraryTechnicalSummaryText = string.Empty;
                        FlushBindings();
                        Assert.Equal(Visibility.Visible, container.Visibility);
                        Assert.Equal(Visibility.Collapsed, textBlock.Visibility);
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
                UiPreferences.Instance.ShowTechnicalDetails = previousShowTechnical;
                TryDeleteTempDirectory(tempRoot);
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        Assert.True(staThread.Join(TimeSpan.FromSeconds(60)), "Headless STA Steam technical summary test timed out.");

        if (staException is not null)
        {
            ExceptionDispatchInfo.Capture(staException).Throw();
        }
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

    private static string CreateSyntheticSteamInstall(string tempRoot)
    {
        string steamRoot = Directory.CreateDirectory(Path.Combine(tempRoot, "Steam")).FullName;
        File.WriteAllBytes(Path.Combine(steamRoot, "steam.exe"), [0x4D, 0x5A]);
        string steamApps = Directory.CreateDirectory(Path.Combine(steamRoot, "steamapps")).FullName;
        string common = Directory.CreateDirectory(Path.Combine(steamApps, "common")).FullName;

        string celesteDir = Directory.CreateDirectory(Path.Combine(common, "Celeste")).FullName;
        Directory.CreateDirectory(Path.Combine(celesteDir, "Celeste_Data"));
        File.WriteAllBytes(Path.Combine(celesteDir, "Celeste.exe"), new byte[24576]);
        File.WriteAllText(
            Path.Combine(steamApps, "appmanifest_504230.acf"),
            """
            "AppState"
            {
                "appid" "504230"
                "name" "Celeste"
                "StateFlags" "4"
                "installdir" "Celeste"
                "SizeOnDisk" "1280000000"
                "buildid" "5001"
            }
            """,
            Encoding.UTF8);

        string hkDir = Directory.CreateDirectory(Path.Combine(common, "Hollow Knight")).FullName;
        Directory.CreateDirectory(Path.Combine(hkDir, "hollow_knight_Data"));
        File.WriteAllBytes(Path.Combine(hkDir, "hollow_knight.exe"), new byte[32768]);
        File.WriteAllText(
            Path.Combine(steamApps, "appmanifest_367520.acf"),
            """
            "AppState"
            {
                "appid" "367520"
                "name" "Hollow Knight"
                "StateFlags" "4"
                "installdir" "Hollow Knight"
                "SizeOnDisk" "9000000000"
                "buildid" "6002"
            }
            """,
            Encoding.UTF8);

        // Include Steamworks Common Redistributables to verify it is filtered out end-to-end.
        string redistDir = Directory.CreateDirectory(Path.Combine(common, "Steamworks Shared")).FullName;
        File.WriteAllBytes(Path.Combine(redistDir, "redist.exe"), new byte[8192]);
        File.WriteAllText(
            Path.Combine(steamApps, "appmanifest_228980.acf"),
            """
            "AppState"
            {
                "appid" "228980"
                "name" "Steamworks Common Redistributables"
                "StateFlags" "4"
                "installdir" "Steamworks Shared"
            }
            """,
            Encoding.UTF8);

        return steamRoot;
    }

    private static void TryDeleteTempDirectory(string dir)
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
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

    private sealed class FakeSteamProbe(string steamRoot) : ISteamEnvironmentProbe
    {
        public string? ReadRegistryString(RegistryHive hive, RegistryView view, string subKeyPath, string valueName)
        {
            if (hive == RegistryHive.CurrentUser
                && string.Equals(subKeyPath, @"Software\Valve\Steam", StringComparison.OrdinalIgnoreCase)
                && string.Equals(valueName, "SteamPath", StringComparison.OrdinalIgnoreCase))
            {
                return steamRoot;
            }

            return null;
        }

        public int? ReadRegistryDword(RegistryHive hive, RegistryView view, string subKeyPath, string valueName) => null;
        public bool DirectoryExists(string path) => !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);
        public bool FileExists(string path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        public IEnumerable<string> EnumerateDirectories(string path) => Directory.Exists(path) ? Directory.EnumerateDirectories(path) : [];
        public string? TryReadAllText(string path) => File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
        public DateTimeOffset? TryGetLastWriteTimeUtc(string path) => null;
        public string GetFolderPath(Environment.SpecialFolder folder) => string.Empty;
        public bool IsSteamProcessRunning(int? candidatePid, string? expectedSteamExePath, out int? resolvedPid)
        {
            resolvedPid = null;
            return false;
        }
    }
}
