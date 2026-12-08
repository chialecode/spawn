using System.IO;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Win32;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Host;
using Spawn.Host.ViewModels;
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

            await mainVm.Settings.ImportSelectedSteamGamesCommand.ExecuteAsync(null);

            Assert.Single(mainVm.AllGames);
            GameListItemViewModel celesteItem = Assert.Single(mainVm.AllGames, g => g.Record.SteamAppId == 504230);
            Assert.Equal(PlatformSource.SteamLocal, celesteItem.PlatformSource);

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
            Assert.Equal(0, mainVm.UnimportedSteamGamesCount);
        }
        finally
        {
            TryDeleteTempDirectory(tempRoot);
        }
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
