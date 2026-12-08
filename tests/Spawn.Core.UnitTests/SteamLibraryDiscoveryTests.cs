using System.Text;
using Microsoft.Win32;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Modules.Launcher;
using Xunit;

namespace Spawn.Core.UnitTests;

/// <summary>
/// 100% offline, isolated tests for manifest-driven Steam library auto-detection
/// (<c>libraryfolders.vdf</c> + <c>appmanifest_*.acf</c>), non-game filtering, local <c>librarycache</c>
/// artwork extraction, AppId + path deduplication, removed-game ignore memory, and host test isolation.
/// </summary>
public sealed class SteamLibraryDiscoveryTests
{
    [Fact]
    public void ParseLibraryFoldersVdf_HandlesModernNestedAppsEscapedPathsInlineBracesUnmountedAndLegacyFormat()
    {
        const string modernVdf = "\uFEFF" + """
            // Steam generated library folders
            "libraryfolders"
            {
                "0"
                {
                    "path"      "C:\\Program Files (x86)\\Steam"
                    "label"     "System Drive"
                    "mounted"   "1"
                    "apps"
                    {
                        "504230"    "1234567"
                        "367520"    "7654321"
                    }
                }
                "1" { "path" "D:\\SteamLibrary" "label" "Games SSD" "mounted" "1" "apps" { "1145360" "9999" } }
                "2"
                {
                    "path"      "E:/OfflineDrive/SteamLib"
                    "mounted"   "0"
                }
                "3"
                {
                    // Duplicate path with different casing & trailing slash should deduplicate
                    "path"      "d:\\steamlibrary\\"
                }
            }
            """;

        IReadOnlyList<ParsedSteamLibraryFolder> modern = SteamLibraryDiscoveryService.ParseLibraryFoldersVdf(modernVdf);
        Assert.Equal(3, modern.Count);

        Assert.Equal(@"C:\Program Files (x86)\Steam", modern[0].LibraryRootPath, ignoreCase: true);
        Assert.Equal("System Drive", modern[0].Label);
        Assert.True(modern[0].IsMounted);
        Assert.Contains(504230, modern[0].DeclaredAppIds);
        Assert.Contains(367520, modern[0].DeclaredAppIds);

        Assert.Equal(@"D:\SteamLibrary", modern[1].LibraryRootPath, ignoreCase: true);
        Assert.Equal("Games SSD", modern[1].Label);
        Assert.True(modern[1].IsMounted);
        Assert.Contains(1145360, modern[1].DeclaredAppIds);

        Assert.Equal(@"E:\OfflineDrive\SteamLib", modern[2].LibraryRootPath, ignoreCase: true);
        Assert.False(modern[2].IsMounted);

        const string legacyVdf = """
            "LibraryFolders"
            {
                "TimeNextStatsReport" "1590000000"
                "ContentStatsID" "-123456"
                "1" "D:\\LegacySteamLib"
                "2" "F:\\Games\\SteamTwo"
            }
            """;

        IReadOnlyList<ParsedSteamLibraryFolder> legacy = SteamLibraryDiscoveryService.ParseLibraryFoldersVdf(legacyVdf);
        Assert.Equal(2, legacy.Count);
        Assert.Contains(legacy, f => string.Equals(f.LibraryRootPath, @"D:\LegacySteamLib", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(legacy, f => string.Equals(f.LibraryRootPath, @"F:\Games\SteamTwo", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ParseLibraryFoldersVdf_PreservesUncNetworkPaths_InModernAndLegacyFormats()
    {
        const string modernUncVdf = """
            "libraryfolders"
            {
                "0"
                {
                    "path"      "\\\\NAS\\SteamLibrary"
                    "label"     "NAS Primary"
                    "mounted"   "1"
                }
                "1"
                {
                    "path"      "\\\\\\\\NAS2\\\\Games\\\\Steam\\"
                    "label"     "NAS Double Escaped"
                    "mounted"   "1"
                }
                "2"
                {
                    "path"      "//NAS3/SteamLib/"
                    "label"     "NAS Forward Slash"
                    "mounted"   "0"
                }
                "3"
                {
                    // Duplicate of NAS Primary with different casing
                    "path"      "\\\\nas\\steamlibrary\\"
                }
                "4"
                {
                    // Invalid UNC paths lacking a share must be ignored
                    "path"      "\\\\InvalidHostOnly\\"
                }
                "5"
                {
                    "path"      "\\\\"
                }
            }
            """;

        IReadOnlyList<ParsedSteamLibraryFolder> modern = SteamLibraryDiscoveryService.ParseLibraryFoldersVdf(modernUncVdf);
        Assert.Equal(3, modern.Count);
        Assert.Equal(@"\\NAS\SteamLibrary", modern[0].LibraryRootPath, ignoreCase: true);
        Assert.True(modern[0].IsMounted);
        Assert.Equal(@"\\NAS2\Games\Steam", modern[1].LibraryRootPath, ignoreCase: true);
        Assert.Equal(@"\\NAS3\SteamLib", modern[2].LibraryRootPath, ignoreCase: true);
        Assert.False(modern[2].IsMounted);

        const string legacyUncVdf = """
            "LibraryFolders"
            {
                "1" "\\\\NAS-Legacy\\SteamApps"
                "2" "//NAS-Legacy2/SteamLib/"
                "3" "\\\\HostWithoutShare"
            }
            """;

        IReadOnlyList<ParsedSteamLibraryFolder> legacy = SteamLibraryDiscoveryService.ParseLibraryFoldersVdf(legacyUncVdf);
        Assert.Equal(2, legacy.Count);
        Assert.Contains(legacy, f => string.Equals(f.LibraryRootPath, @"\\NAS-Legacy\SteamApps", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(legacy, f => string.Equals(f.LibraryRootPath, @"\\NAS-Legacy2\SteamLib", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ParseAppManifest_ExtractsMetadataStateFlagsSizeAndLanguage_AndValidatesInstallBitmask()
    {
        const string acf = """
            "AppState"
            {
                "appid"         "1245620"
                "name"          "ELDEN RING \"Shadow\""
                "StateFlags"    "4"
                "installdir"    "ELDEN RING"
                "LastUpdated"   "1720000000"
                "SizeOnDisk"    "68500000000"
                "buildid"       "14900001"
                "UserConfig"
                {
                    "language"  "schinese"
                }
            }
            """;

        SteamAppManifestMetadata? meta = SteamLibraryDiscoveryService.ParseAppManifest(acf, "appmanifest_1245620.acf");
        Assert.NotNull(meta);
        Assert.Equal(1245620, meta!.AppId);
        Assert.Equal("ELDEN RING \"Shadow\"", meta.Name);
        Assert.Equal("ELDEN RING", meta.InstallDir);
        Assert.Equal(4, meta.StateFlags);
        Assert.Equal(68500000000L, meta.SizeOnDiskBytes);
        Assert.Equal("14900001", meta.BuildId);
        Assert.Equal("schinese", meta.Language);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1720000000), meta.LastUpdatedUtc);
        Assert.True(SteamLibraryDiscoveryService.IsFullyInstalledManifest(meta));

        // StateFlags bitmask verification: FullyInstalled (4) required; Uninstalled (1) & Uninstalling (2048) rejected.
        Assert.True(SteamLibraryDiscoveryService.IsFullyInstalledManifest(meta with { StateFlags = 4 }));
        Assert.True(SteamLibraryDiscoveryService.IsFullyInstalledManifest(meta with { StateFlags = 6 }));    // FullyInstalled | UpdateRequired
        Assert.True(SteamLibraryDiscoveryService.IsFullyInstalledManifest(meta with { StateFlags = 68 }));   // FullyInstalled | AppRunning
        Assert.True(SteamLibraryDiscoveryService.IsFullyInstalledManifest(meta with { StateFlags = 516 }));  // FullyInstalled | UpdatePaused
        Assert.False(SteamLibraryDiscoveryService.IsFullyInstalledManifest(meta with { StateFlags = 0 }));
        Assert.False(SteamLibraryDiscoveryService.IsFullyInstalledManifest(meta with { StateFlags = 1 }));    // Uninstalled
        Assert.False(SteamLibraryDiscoveryService.IsFullyInstalledManifest(meta with { StateFlags = 2 }));    // UpdateRequired only
        Assert.False(SteamLibraryDiscoveryService.IsFullyInstalledManifest(meta with { StateFlags = 1026 })); // Downloading first install
        Assert.False(SteamLibraryDiscoveryService.IsFullyInstalledManifest(meta with { StateFlags = 2052 })); // FullyInstalled | Uninstalling
    }

    [Fact]
    public async Task DiscoverSteamLibraryAsync_ScansMultiDriveVdfFiltersNonGamesAndHandlesOfflineDrives()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        string steamMain = sandbox.CreateSubDirectory("steam-main");
        await File.WriteAllBytesAsync(Path.Combine(steamMain, "steam.exe"), [0x4D, 0x5A]);
        string mainSteamApps = Directory.CreateDirectory(Path.Combine(steamMain, "steamapps")).FullName;
        string mainCommon = Directory.CreateDirectory(Path.Combine(mainSteamApps, "common")).FullName;

        string steamSecondary = sandbox.CreateSubDirectory("steam-secondary");
        string secondarySteamApps = Directory.CreateDirectory(Path.Combine(steamSecondary, "steamapps")).FullName;
        string secondaryCommon = Directory.CreateDirectory(Path.Combine(secondarySteamApps, "common")).FullName;

        string offlineDrive = Path.Combine(sandbox.RootDirectory, "disconnected-drive-z", "SteamLibrary");

        // Write modern libraryfolders.vdf covering main, secondary, and offline drives.
        string vdf = $$"""
            "libraryfolders"
            {
                "0"
                {
                    "path" "{{steamMain.Replace(@"\", @"\\", StringComparison.Ordinal)}}"
                    "label" "Main SSD"
                    "mounted" "1"
                }
                "1"
                {
                    "path" "{{steamSecondary.Replace(@"\", @"\\", StringComparison.Ordinal)}}"
                    "label" "Secondary Drive"
                    "mounted" "1"
                }
                "2"
                {
                    "path" "{{offlineDrive.Replace(@"\", @"\\", StringComparison.Ordinal)}}"
                    "label" "USB Drive"
                    "mounted" "1"
                }
            }
            """;
        await File.WriteAllTextAsync(Path.Combine(mainSteamApps, "libraryfolders.vdf"), vdf, Encoding.UTF8);

        // 1. Valid Unity game (Celeste)
        string celesteDir = Directory.CreateDirectory(Path.Combine(mainCommon, "Celeste")).FullName;
        Directory.CreateDirectory(Path.Combine(celesteDir, "Celeste_Data"));
        await File.WriteAllBytesAsync(Path.Combine(celesteDir, "Celeste.exe"), new byte[32768]);
        await WriteManifestAsync(mainSteamApps, 504230, "Celeste", "Celeste", stateFlags: 4, buildId: "11001");

        // 2. Valid multi-exe game (Hollow Knight: Launcher.exe vs hollow_knight.exe + _Data)
        string hkDir = Directory.CreateDirectory(Path.Combine(mainCommon, "Hollow Knight")).FullName;
        Directory.CreateDirectory(Path.Combine(hkDir, "hollow_knight_Data"));
        await File.WriteAllBytesAsync(Path.Combine(hkDir, "Launcher.exe"), new byte[4096]);
        await File.WriteAllBytesAsync(Path.Combine(hkDir, "hollow_knight.exe"), new byte[65536]);
        await WriteManifestAsync(mainSteamApps, 367520, "Hollow Knight", "Hollow Knight", stateFlags: 6, buildId: "22002");

        // 3. Valid Unreal game on secondary library drive (Hades)
        string hadesDir = Directory.CreateDirectory(Path.Combine(secondaryCommon, "Hades")).FullName;
        Directory.CreateDirectory(Path.Combine(hadesDir, "Engine", "Binaries", "Win64"));
        string hadesBin = Directory.CreateDirectory(Path.Combine(hadesDir, "Hades", "Binaries", "Win64")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(hadesBin, "Hades-Win64-Shipping.exe"), new byte[65536]);
        await WriteManifestAsync(secondarySteamApps, 1145360, "Hades", "Hades", stateFlags: 4, buildId: "33003");

        // 4. Non-games / runtimes / tools that MUST be filtered out:
        string redistDir = Directory.CreateDirectory(Path.Combine(mainCommon, "Steamworks Shared")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(redistDir, "tool.exe"), new byte[8192]);
        await WriteManifestAsync(mainSteamApps, 228980, "Steamworks Common Redistributables", "Steamworks Shared", stateFlags: 4);

        string protonDir = Directory.CreateDirectory(Path.Combine(mainCommon, "Proton - Experimental")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(protonDir, "proton.exe"), new byte[8192]);
        await WriteManifestAsync(mainSteamApps, 1493710, "Proton Experimental", "Proton - Experimental", stateFlags: 4);

        string serverDir = Directory.CreateDirectory(Path.Combine(mainCommon, "GameDedicatedServer")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(serverDir, "GameServer.exe"), new byte[8192]);
        await WriteManifestAsync(mainSteamApps, 900101, "Palworld Dedicated Server", "GameDedicatedServer", stateFlags: 4);

        string ostDir = Directory.CreateDirectory(Path.Combine(mainCommon, "Celeste Soundtrack")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(ostDir, "player.exe"), new byte[4096]);
        await WriteManifestAsync(mainSteamApps, 900102, "Celeste - Official Soundtrack", "Celeste Soundtrack", stateFlags: 4);

        // 5. Not fully installed (downloading) & uninstalling manifests -> MUST be skipped
        string dlDir = Directory.CreateDirectory(Path.Combine(mainCommon, "DownloadingGame")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(dlDir, "Downloading.exe"), new byte[8192]);
        await WriteManifestAsync(mainSteamApps, 900103, "Downloading Game", "DownloadingGame", stateFlags: 1026);

        // 6. Audio-only DLC folder with valid StateFlags=4 but NO playable .exe -> skipped cleanly
        string noExeDir = Directory.CreateDirectory(Path.Combine(mainCommon, "BonusFiles")).FullName;
        await File.WriteAllTextAsync(Path.Combine(noExeDir, "readme.txt"), "bonus", Encoding.UTF8);
        await WriteManifestAsync(mainSteamApps, 900104, "Bonus Art Pack", "BonusFiles", stateFlags: 4);

        // 7. Path traversal installdir -> rejected safely
        await WriteManifestAsync(mainSteamApps, 900105, "Traversal Test", @"..\..\Outside", stateFlags: 4);

        // 8. Leftover uninstalled folder without any appmanifest_*.acf -> NOT discovered
        string leftoverDir = Directory.CreateDirectory(Path.Combine(mainCommon, "OldUninstalledGame")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(leftoverDir, "OldGame.exe"), new byte[16384]);

        var probe = new FakeSteamProbe(hkcuSteamPath: steamMain);
        var locator = new SteamClientLocator(probe);
        using var guard = new AntiCheatGuardService(residualProcessProbe: static () => []);
        var scanner = new GameDirectoryScanner(
            guard,
            new GameArtworkExtractor(sandbox.Paths),
            options: new GameScanOptions { AllowOnlineMetadataLookup = false });
        var library = new GameLibraryService(
            sandbox.Database,
            sandbox.Paths,
            scanner,
            new InMemorySpawnEventBus(),
            steamClientLocator: locator);

        SteamLibraryDiscoveryResult result = await library.DiscoverSteamLibraryAsync();

        Assert.True(result.IsSteamDetected);
        Assert.Equal(SteamPathDiscoverySource.RegistryCurrentUser, result.Source);
        Assert.Equal(3, result.LibraryFolders.Count);
        Assert.Equal(2, result.AccessibleLibraryCount);
        Assert.Equal(1, result.OfflineLibraryCount);

        Assert.Equal(3, result.Games.Count);
        Assert.Equal(3, result.NewGameCount);
        Assert.Equal(4, result.SkippedNonGameCount);
        Assert.Equal(1, result.SkippedNoExecutableCount);
        Assert.True(result.SkippedNotInstalledCount >= 2); // downloading + path traversal

        SteamDiscoveredGame hk = Assert.Single(result.Games, g => g.AppId == 367520);
        Assert.Equal("Hollow Knight", hk.Title);
        Assert.Equal("hollow_knight.exe", hk.ExecutableRelPath, ignoreCase: true);

        SteamDiscoveredGame hades = Assert.Single(result.Games, g => g.AppId == 1145360);
        Assert.Equal(Path.Combine("Hades", "Binaries", "Win64", "Hades-Win64-Shipping.exe"), hades.ExecutableRelPath, ignoreCase: true);

        Assert.DoesNotContain(result.Games, g => g.AppId is 228980 or 1493710 or 900101 or 900102 or 900103 or 900104 or 900105);
        Assert.DoesNotContain(result.Games, g => g.Title.Contains("OldUninstalledGame", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ImportSteamGamesAsync_DeduplicatesByPathAndAppId_PreservesUserEdits_AndExtractsLocalLibraryCacheArtwork()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        string steamMain = sandbox.CreateSubDirectory("steam-dedup");
        await File.WriteAllBytesAsync(Path.Combine(steamMain, "steam.exe"), [0x4D, 0x5A]);
        string steamApps = Directory.CreateDirectory(Path.Combine(steamMain, "steamapps")).FullName;
        string common = Directory.CreateDirectory(Path.Combine(steamApps, "common")).FullName;

        // Seed Steam local librarycache (nested format for 1145360 Hades).
        string nestedCache = Directory.CreateDirectory(Path.Combine(steamMain, "appcache", "librarycache", "1145360")).FullName;
        byte[] fakeJpg = new byte[512];
        fakeJpg[0] = 0xFF;
        fakeJpg[1] = 0xD8;
        fakeJpg[2] = 0xFF;
        await File.WriteAllBytesAsync(Path.Combine(nestedCache, "library_600x900.jpg"), fakeJpg);
        await File.WriteAllBytesAsync(Path.Combine(nestedCache, "library_hero.jpg"), fakeJpg);

        // Game 1: Celeste (already imported at same InstallDir with custom title/exe/launch args/playtime)
        string celesteDir = Directory.CreateDirectory(Path.Combine(common, "Celeste")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(celesteDir, "Celeste.exe"), new byte[32768]);
        await File.WriteAllBytesAsync(Path.Combine(celesteDir, "CelesteCustom.exe"), new byte[16384]);
        await WriteManifestAsync(steamApps, 504230, "Celeste", "Celeste", stateFlags: 4);

        // Game 2: Hollow Knight (already imported from another folder as Steamrip with same SteamAppId 367520)
        string hkSteamDir = Directory.CreateDirectory(Path.Combine(common, "Hollow Knight")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(hkSteamDir, "hollow_knight.exe"), new byte[32768]);
        await WriteManifestAsync(steamApps, 367520, "Hollow Knight", "Hollow Knight", stateFlags: 4);

        string hkSteamripDir = sandbox.CreateSubDirectory("other-games", "HollowKnightRip");
        await File.WriteAllBytesAsync(Path.Combine(hkSteamripDir, "hollow_knight.exe"), new byte[32768]);
        await File.WriteAllTextAsync(Path.Combine(hkSteamripDir, "steam_appid.txt"), "367520\n", Encoding.UTF8);

        // Game 3: Hades (genuinely new Steam game)
        string hadesDir = Directory.CreateDirectory(Path.Combine(common, "Hades")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(hadesDir, "Hades.exe"), new byte[32768]);
        await WriteManifestAsync(steamApps, 1145360, "Hades", "Hades", stateFlags: 4, buildId: "998877");

        var locator = new SteamClientLocator(new FakeSteamProbe(hkcuSteamPath: steamMain));
        using var guard = new AntiCheatGuardService(residualProcessProbe: static () => []);
        var scanner = new GameDirectoryScanner(
            guard,
            new GameArtworkExtractor(sandbox.Paths),
            options: new GameScanOptions { AllowOnlineMetadataLookup = false });
        var library = new GameLibraryService(
            sandbox.Database,
            sandbox.Paths,
            scanner,
            new InMemorySpawnEventBus(),
            steamClientLocator: locator);

        // Pre-import Celeste & customize title, exe, args, and playtime.
        GameRecord? existingCeleste = await library.ImportGameAsync(celesteDir);
        Assert.NotNull(existingCeleste);
        await library.UpdateGameMetadataAsync(existingCeleste!.GameId, new GameMetadataUpdate
        {
            Title = "我的蔚蓝自定义标题",
            ExecutableRelPath = "CelesteCustom.exe",
            LaunchArguments = "-fullscreen",
        });
        await sandbox.Database.UpdateGamePlaytimeAsync(existingCeleste.GameId, 3600, 0, 0, DateTimeOffset.UtcNow);

        // Pre-import Hollow Knight from Steamrip folder.
        GameRecord? existingHkRip = await library.ImportGameAsync(hkSteamripDir);
        Assert.NotNull(existingHkRip);
        Assert.Equal(367520, existingHkRip!.SteamAppId);

        // Discovery classifies all 3 accurately.
        SteamLibraryDiscoveryResult discovery = await library.DiscoverSteamLibraryAsync();
        Assert.Equal(3, discovery.Games.Count);
        Assert.Equal(1, discovery.NewGameCount);
        Assert.Equal(2, discovery.AlreadyImportedCount);

        SteamDiscoveredGame celesteCandidate = Assert.Single(discovery.Games, g => g.AppId == 504230);
        Assert.Equal(SteamDiscoveredGameStatus.AlreadyImported, celesteCandidate.Status);
        Assert.Equal(existingCeleste.GameId, celesteCandidate.ExistingGameId);

        SteamDiscoveredGame hkCandidate = Assert.Single(discovery.Games, g => g.AppId == 367520);
        Assert.Equal(SteamDiscoveredGameStatus.AlreadyImportedByAppId, hkCandidate.Status);
        Assert.Equal(existingHkRip.GameId, hkCandidate.ExistingGameId);

        SteamDiscoveredGame hadesCandidate = Assert.Single(discovery.Games, g => g.AppId == 1145360);
        Assert.Equal(SteamDiscoveredGameStatus.NewGame, hadesCandidate.Status);

        // Default one-click incremental import adds ONLY Hades, never duplicates or overwrites Celeste / Hollow Knight.
        SteamLibraryImportResult importResult = await library.ImportSteamGamesAsync();
        Assert.True(importResult.Succeeded);
        Assert.Equal(1, importResult.AddedCount);
        Assert.Equal(2, importResult.SkippedAlreadyImportedCount);
        Assert.Equal(0, importResult.FailedCount);

        GameRecord importedHades = Assert.Single(importResult.ImportedGames);
        Assert.Equal(PlatformSource.SteamLocal, importedHades.PlatformSource);
        Assert.Equal(1145360, importedHades.SteamAppId);
        Assert.Equal("998877", importedHades.SteamBuildId);
        Assert.Equal(AchievementCaptureMode.SteamLocalCache, importedHades.AchievementCaptureMode);
        Assert.NotNull(importedHades.CoverImagePath);
        Assert.True(File.Exists(importedHades.CoverImagePath!));
        Assert.StartsWith("poster_600x900", Path.GetFileName(importedHades.CoverImagePath), StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(importedHades.HeroImagePath);
        Assert.True(File.Exists(importedHades.HeroImagePath!));

        // Verify Celeste customizations & playtime are 100% intact.
        GameRecord? celesteAfter = await library.GetGameByIdAsync(existingCeleste.GameId);
        Assert.NotNull(celesteAfter);
        Assert.Equal("我的蔚蓝自定义标题", celesteAfter!.Title);
        Assert.Equal("CelesteCustom.exe", celesteAfter.ExecutableRelPath);
        Assert.Equal("-fullscreen", celesteAfter.LaunchArguments);
        Assert.Equal(3600, celesteAfter.TotalActiveSec);

        // Verify total library count is 3 (no duplicate Hollow Knight!).
        Assert.Equal(3, (await library.GetAllGamesAsync()).Count);

        // Re-running ImportSteamGamesAsync is completely idempotent.
        SteamLibraryImportResult secondImport = await library.ImportSteamGamesAsync();
        Assert.False(secondImport.Succeeded);
        Assert.Equal(0, secondImport.AddedCount);
        Assert.Equal(3, secondImport.SkippedAlreadyImportedCount);
    }

    [Fact]
    public async Task RemovingSteamLocalGame_RecordsIgnoredAppId_SkipsAutoImport_AndAllowsManualReimport()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        string steamMain = sandbox.CreateSubDirectory("steam-ignore");
        await File.WriteAllBytesAsync(Path.Combine(steamMain, "steam.exe"), [0x4D, 0x5A]);
        string steamApps = Directory.CreateDirectory(Path.Combine(steamMain, "steamapps")).FullName;
        string common = Directory.CreateDirectory(Path.Combine(steamApps, "common")).FullName;

        string celesteDir = Directory.CreateDirectory(Path.Combine(common, "Celeste")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(celesteDir, "Celeste.exe"), new byte[16384]);
        await WriteManifestAsync(steamApps, 504230, "Celeste", "Celeste", stateFlags: 4);

        var locator = new SteamClientLocator(new FakeSteamProbe(hkcuSteamPath: steamMain));
        using var guard = new AntiCheatGuardService(residualProcessProbe: static () => []);
        var scanner = new GameDirectoryScanner(
            guard,
            new GameArtworkExtractor(sandbox.Paths),
            options: new GameScanOptions { AllowOnlineMetadataLookup = false });
        var library = new GameLibraryService(
            sandbox.Database,
            sandbox.Paths,
            scanner,
            new InMemorySpawnEventBus(),
            steamClientLocator: locator);

        SteamLibraryImportResult first = await library.ImportSteamGamesAsync();
        Assert.Equal(1, first.AddedCount);
        string gameId = first.ImportedGames[0].GameId;

        // User explicitly removes the Steam game from SPAWN.
        Assert.True(await library.RemoveGameAsync(gameId));

        // Discovery marks it PreviouslyRemoved (NOT NewGame!) so startup prompts & auto-import don't nag.
        SteamLibraryDiscoveryResult afterRemove = await library.DiscoverSteamLibraryAsync();
        Assert.Equal(0, afterRemove.NewGameCount);
        Assert.Equal(1, afterRemove.PreviouslyRemovedCount);
        SteamDiscoveredGame removedCandidate = Assert.Single(afterRemove.Games);
        Assert.Equal(SteamDiscoveredGameStatus.PreviouslyRemoved, removedCandidate.Status);
        Assert.True(removedCandidate.IsImportable);

        // Default auto-import (selectedAppIds: null) respects user removal.
        SteamLibraryImportResult autoAgain = await library.ImportSteamGamesAsync(selectedAppIds: null);
        Assert.Equal(0, autoAgain.AddedCount);
        Assert.Empty(await library.GetAllGamesAsync());

        // Explicit manual selection in Settings re-imports the game and clears the ignore entry.
        SteamLibraryImportResult manualReimport = await library.ImportSteamGamesAsync(selectedAppIds: [504230]);
        Assert.Equal(1, manualReimport.AddedCount);
        Assert.Single(await library.GetAllGamesAsync());
        Assert.DoesNotContain(504230, await sandbox.Database.GetSteamIgnoredAppIdsAsync());
    }

    [Fact]
    public async Task IsolatedSandbox_WithDefaultHostLocatorAndNoOverride_NeverLeaksHostSteamLibraries()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();
        Assert.True(sandbox.Paths.IsIsolatedOverride);

        using var guard = new AntiCheatGuardService(residualProcessProbe: static () => []);
        var scanner = new GameDirectoryScanner(
            guard,
            new GameArtworkExtractor(sandbox.Paths),
            options: new GameScanOptions { AllowOnlineMetadataLookup = false });
        var library = new GameLibraryService(
            sandbox.Database,
            sandbox.Paths,
            scanner,
            new InMemorySpawnEventBus(),
            steamClientLocator: new SteamClientLocator());

        SteamLibraryDiscoveryResult discovery = await library.DiscoverSteamLibraryAsync();
        Assert.False(discovery.IsSteamDetected);
        Assert.Empty(discovery.LibraryFolders);
        Assert.Empty(discovery.Games);
        Assert.Empty(library.DiscoverLocalPlatformLibraries());
    }

    private static Task WriteManifestAsync(
        string steamAppsDir,
        int appId,
        string name,
        string installDir,
        int stateFlags = 4,
        string buildId = "10001")
    {
        string content = $$"""
            "AppState"
            {
                "appid"         "{{appId}}"
                "name"          "{{name}}"
                "StateFlags"    "{{stateFlags}}"
                "installdir"    "{{installDir}}"
                "LastUpdated"   "1720000000"
                "SizeOnDisk"    "1073741824"
                "buildid"       "{{buildId}}"
                "UserConfig"
                {
                    "language"  "schinese"
                }
            }
            """;
        return File.WriteAllTextAsync(Path.Combine(steamAppsDir, $"appmanifest_{appId}.acf"), content, Encoding.UTF8);
    }

    private sealed class FakeSteamProbe(string? hkcuSteamPath) : ISteamEnvironmentProbe
    {
        public string? ReadRegistryString(RegistryHive hive, RegistryView view, string subKeyPath, string valueName)
        {
            if (hive == RegistryHive.CurrentUser
                && string.Equals(subKeyPath, @"Software\Valve\Steam", StringComparison.OrdinalIgnoreCase)
                && string.Equals(valueName, "SteamPath", StringComparison.OrdinalIgnoreCase))
            {
                return hkcuSteamPath;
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
