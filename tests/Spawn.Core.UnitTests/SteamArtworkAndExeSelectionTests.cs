using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection.PortableExecutable;
using System.Text;
using Microsoft.Win32;
using SkiaSharp;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Modules.Launcher;
using Xunit;

namespace Spawn.Core.UnitTests;

/// <summary>
/// 100% offline, isolated regression tests for modern Steam <c>librarycache</c> nested SHA1/localized artwork
/// extraction, multi-size <c>steam\games\*.ico</c> high-res PNG extraction, iconless PE default-icon suppression,
/// PE <c>WINDOWS_CUI</c> console utility penalization in <see cref="GameDirectoryScanner.SelectBestMainExecutable"/>,
/// online CDN mirror failover + <c>appdetails</c> hashed header fallback, and non-destructive self-healing via
/// <see cref="GameLibraryService.RepairIncompleteArtworkAsync"/>.
/// </summary>
public sealed class SteamArtworkAndExeSelectionTests
{
    [Fact]
    public async Task EnrichFromSteamLocalLibraryCache_ModernSha1SubdirsAndLocalizedAssets_ExtractsPosterHeroAnd256IcoAndSkipsBlur()
    {
        await using var sandbox = new TestSandbox();
        string steamRoot = sandbox.CreateSubDirectory("steam-modern-cache");
        const int appId = 4115450;
        const string iconSha1 = "ce420dc458dd3d7af276f48fbaa44a05876760dc";

        string appCacheDir = Directory.CreateDirectory(
            Path.Combine(steamRoot, "appcache", "librarycache", appId.ToString())).FullName;
        string capsuleHashDir = Directory.CreateDirectory(
            Path.Combine(appCacheDir, "b42db0199ac5f681ea604e8a2abd62253debae38")).FullName;
        string heroHashDir = Directory.CreateDirectory(
            Path.Combine(appCacheDir, "1cd52ca84a3d974c4206e9cb90231956324c5999")).FullName;
        string headerHashDir = Directory.CreateDirectory(
            Path.Combine(appCacheDir, "40b2044606b59e0cdd9fb89738895fea8a22067c")).FullName;
        string steamGamesDir = Directory.CreateDirectory(
            Path.Combine(steamRoot, "steam", "games")).FullName;

        byte[] capsuleBytes = CreateSolidJpegBytes(300, 450, SKColors.DarkSlateBlue);
        byte[] heroBytes = CreateSolidJpegBytes(640, 200, SKColors.DarkOliveGreen);
        byte[] blurBytes = CreateSolidJpegBytes(64, 24, SKColors.Gray);
        byte[] headerBytes = CreateSolidJpegBytes(460, 215, SKColors.DarkGoldenrod);
        byte[] smallIconJpgBytes = CreateSolidJpegBytes(32, 32, SKColors.OrangeRed);
        byte[] hdIcon256PngBytes = CreateSolidPngBytes(256, 256, SKColors.Crimson);
        byte[] multiSizeIcoBytes = CreateSyntheticMultiSizeIcoBytes(hdIcon256PngBytes);

        await File.WriteAllBytesAsync(Path.Combine(capsuleHashDir, "library_capsule_schinese.jpg"), capsuleBytes);
        await File.WriteAllBytesAsync(Path.Combine(heroHashDir, "library_hero_blur_schinese.jpg"), blurBytes);
        await File.WriteAllBytesAsync(Path.Combine(heroHashDir, "library_hero_schinese.jpg"), heroBytes);
        await File.WriteAllBytesAsync(Path.Combine(headerHashDir, "library_header_schinese.jpg"), headerBytes);
        await File.WriteAllBytesAsync(Path.Combine(appCacheDir, iconSha1 + ".jpg"), smallIconJpgBytes);
        await File.WriteAllBytesAsync(Path.Combine(steamGamesDir, iconSha1 + ".ico"), multiSizeIcoBytes);

        var extractor = new GameArtworkExtractor(sandbox.Paths);
        ExtractedGameArtwork result = extractor.EnrichFromSteamLocalLibraryCache(
            steamRoot,
            appId,
            gameId: "game-pbz-modern",
            existing: new ExtractedGameArtwork(null, null, null));

        Assert.NotNull(result.CoverImagePath);
        Assert.StartsWith("poster_600x900", Path.GetFileName(result.CoverImagePath), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(capsuleBytes, await File.ReadAllBytesAsync(result.CoverImagePath!));

        Assert.NotNull(result.HeroImagePath);
        Assert.Equal("hero.jpg", Path.GetFileName(result.HeroImagePath), ignoreCase: true);
        Assert.Equal(heroBytes, await File.ReadAllBytesAsync(result.HeroImagePath!));
        Assert.NotEqual(blurBytes, await File.ReadAllBytesAsync(result.HeroImagePath!));

        Assert.NotNull(result.IconPath);
        Assert.Equal("steam_icon.png", Path.GetFileName(result.IconPath), ignoreCase: true);
        using SKBitmap? decodedIcon = SKBitmap.Decode(result.IconPath!);
        Assert.NotNull(decodedIcon);
        Assert.Equal(256, decodedIcon!.Width);
        Assert.Equal(256, decodedIcon.Height);
    }

    [Fact]
    public async Task EnrichFromSteamLocalLibraryCache_RootLocalizedPosterAndHeroOnly_UpgradesIconFallbackCover()
    {
        await using var sandbox = new TestSandbox();
        string steamRoot = sandbox.CreateSubDirectory("steam-localized-root");

        // Case 1: Root localized library_600x900_schinese.jpg (Vampire Survivors layout).
        string vsCacheDir = Directory.CreateDirectory(
            Path.Combine(steamRoot, "appcache", "librarycache", "1794680")).FullName;
        byte[] posterBytes = CreateSolidJpegBytes(300, 450, SKColors.MediumPurple);
        byte[] heroBytes = CreateSolidJpegBytes(640, 200, SKColors.MidnightBlue);
        await File.WriteAllBytesAsync(Path.Combine(vsCacheDir, "library_600x900_schinese.jpg"), posterBytes);
        await File.WriteAllBytesAsync(Path.Combine(vsCacheDir, "library_hero.jpg"), heroBytes);

        string vsArtDir = sandbox.Paths.GetGameArtworkDirectory("game-vs");
        string existingExeIcon = Path.Combine(vsArtDir, "icon.png");
        await File.WriteAllBytesAsync(existingExeIcon, CreateSolidPngBytes(64, 64, SKColors.DarkRed));

        var extractor = new GameArtworkExtractor(sandbox.Paths);
        ExtractedGameArtwork vsResult = extractor.EnrichFromSteamLocalLibraryCache(
            steamRoot,
            1794680,
            "game-vs",
            existing: new ExtractedGameArtwork(
                CoverImagePath: existingExeIcon,
                IconPath: existingExeIcon,
                HeroImagePath: null));

        Assert.NotNull(vsResult.CoverImagePath);
        Assert.StartsWith("poster_600x900", Path.GetFileName(vsResult.CoverImagePath), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(posterBytes, await File.ReadAllBytesAsync(vsResult.CoverImagePath!));
        Assert.Equal(existingExeIcon, vsResult.IconPath);
        Assert.NotNull(vsResult.HeroImagePath);
        Assert.Equal(heroBytes, await File.ReadAllBytesAsync(vsResult.HeroImagePath!));

        // Case 2: Only library_hero.jpg exists -> icon-fallback CoverImagePath must upgrade to hero.jpg instead of sticking on icon.png.
        string heroOnlyCacheDir = Directory.CreateDirectory(
            Path.Combine(steamRoot, "appcache", "librarycache", "222333")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(heroOnlyCacheDir, "library_hero.jpg"), heroBytes);

        string heroOnlyArtDir = sandbox.Paths.GetGameArtworkDirectory("game-hero-only");
        string heroOnlyExeIcon = Path.Combine(heroOnlyArtDir, "icon.png");
        await File.WriteAllBytesAsync(heroOnlyExeIcon, CreateSolidPngBytes(64, 64, SKColors.SteelBlue));

        ExtractedGameArtwork heroOnlyResult = extractor.EnrichFromSteamLocalLibraryCache(
            steamRoot,
            222333,
            "game-hero-only",
            existing: new ExtractedGameArtwork(
                CoverImagePath: heroOnlyExeIcon,
                IconPath: heroOnlyExeIcon,
                HeroImagePath: null));

        Assert.NotNull(heroOnlyResult.CoverImagePath);
        Assert.NotEqual(heroOnlyExeIcon, heroOnlyResult.CoverImagePath);
        Assert.Equal("hero.jpg", Path.GetFileName(heroOnlyResult.CoverImagePath), ignoreCase: true);
        Assert.Equal(heroOnlyExeIcon, heroOnlyResult.IconPath);
    }

    [Fact]
    public async Task TryExtractExeIconToPng_IconlessPeExecutable_ReturnsNullWithoutWritingGenericWindowsIcon()
    {
        await using var sandbox = new TestSandbox();
        string gameDir = sandbox.CreateSubDirectory("iconless-pe");
        string iconlessExe = Path.Combine(gameDir, "8za_v2.exe");
        await File.WriteAllBytesAsync(
            iconlessExe,
            CreateSyntheticPeBytes(Subsystem.WindowsCui, includeGroupIconResource: false, padToBytes: 4096));

        string artworkDir = sandbox.CreateSubDirectory("artwork-iconless");
        string? extracted = GameArtworkExtractor.TryExtractExeIconToPng(iconlessExe, artworkDir);

        Assert.Null(extracted);
        Assert.False(File.Exists(Path.Combine(artworkDir, "icon.png")));
    }

    [Fact]
    public async Task SelectBestMainExecutable_UnrealLayoutWithConsoleArchiveToolAndCrashpad_PicksGuiGameBinary()
    {
        await using var sandbox = new TestSandbox();
        string pbzDir = sandbox.CreateSubDirectory("PBZ");
        string engineBin = Directory.CreateDirectory(Path.Combine(pbzDir, "Engine", "Binaries", "Win64")).FullName;
        string projectBin = Directory.CreateDirectory(Path.Combine(pbzDir, "ProjectPBZ", "Binaries", "Win64")).FullName;
        string platformSteamDir = Directory.CreateDirectory(Path.Combine(pbzDir, "platform", "steam")).FullName;

        await File.WriteAllBytesAsync(
            Path.Combine(engineBin, "EpicWebHelper.exe"),
            CreateSyntheticPeBytes(Subsystem.WindowsGui, includeGroupIconResource: false, padToBytes: 128 * 1024));
        await File.WriteAllBytesAsync(
            Path.Combine(projectBin, "8za_v2.exe"),
            CreateSyntheticPeBytes(Subsystem.WindowsCui, includeGroupIconResource: false, padToBytes: 512 * 1024));
        await File.WriteAllBytesAsync(
            Path.Combine(projectBin, "CheckEnv.exe"),
            CreateSyntheticPeBytes(Subsystem.WindowsCui, includeGroupIconResource: false, padToBytes: 64 * 1024));
        await File.WriteAllBytesAsync(
            Path.Combine(projectBin, "crashpad_handler.exe"),
            CreateSyntheticPeBytes(Subsystem.WindowsGui, includeGroupIconResource: false, padToBytes: 256 * 1024));
        await File.WriteAllBytesAsync(
            Path.Combine(platformSteamDir, "PBZ.exe"),
            CreateSyntheticPeBytes(Subsystem.WindowsGui, includeGroupIconResource: true, padToBytes: 1024 * 1024));

        string? selected = GameDirectoryScanner.SelectBestMainExecutable(pbzDir);
        Assert.Equal(Path.Combine("platform", "steam", "PBZ.exe"), selected, ignoreCase: true);

        Assert.Equal(
            PeExecutableRole.RedirectorOrPrerequisiteStub,
            GameTitleCleaner.ClassifyPeVersionMetadata("8za_v2.exe", "8za_v2", "8-Zip", "8-Zip Standalone Console"));
    }

    [Fact]
    public async Task EnrichOnlineArtworkAsync_Unhashed404FallsBackToAppDetailsHashedHeader_AndSlowHostFailsOverToNextMirror()
    {
        await using var sandbox = new TestSandbox();
        byte[] hashedHeaderBytes = CreateSolidJpegBytes(460, 215, SKColors.Teal);
        byte[] hashedBgBytes = CreateSolidJpegBytes(640, 200, SKColors.DarkSlateGray);
        byte[] mirrorPosterBytes = CreateSolidJpegBytes(300, 450, SKColors.ForestGreen);

        const string hashedHeaderUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/4115450/7f882f889630270d3d3fb93825ac6f55b55e7a6c/header.jpg?t=1793261976";
        const string hashedBgUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/4115450/1cd52ca84a3d974c4206e9cb90231956324c5999/page_bg_raw.jpg";

        // Subtest A: Unhashed CDN URLs return 404 -> falls back to appdetails hashed header_image & background_raw.
        using (var httpClient = new HttpClient(new StubHttpHandler(async (req, _) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("store.steampowered.com/api/appdetails?appids=4115450", StringComparison.OrdinalIgnoreCase))
            {
                string json = $$"""
                    {
                      "4115450": {
                        "success": true,
                        "data": {
                          "name": "Phantom Blade Zero",
                          "header_image": "{{hashedHeaderUrl}}",
                          "background_raw": "{{hashedBgUrl}}"
                        }
                      }
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }

            if (string.Equals(url, hashedHeaderUrl, StringComparison.OrdinalIgnoreCase))
            {
                return CreateImageResponse(hashedHeaderBytes, "image/jpeg");
            }

            if (string.Equals(url, hashedBgUrl, StringComparison.OrdinalIgnoreCase))
            {
                return CreateImageResponse(hashedBgBytes, "image/jpeg");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        })))
        {
            var extractor = new GameArtworkExtractor(sandbox.Paths, httpClient);
            ExtractedGameArtwork enriched = await extractor.EnrichOnlineArtworkAsync(
                gameId: "online-hashed-4115450",
                steamAppId: 4115450,
                gogGameId: null,
                existing: new ExtractedGameArtwork(null, null, null),
                timeout: TimeSpan.FromSeconds(3));

            Assert.NotNull(enriched.CoverImagePath);
            Assert.Equal("header.jpg", Path.GetFileName(enriched.CoverImagePath), ignoreCase: true);
            Assert.Equal(hashedHeaderBytes, await File.ReadAllBytesAsync(enriched.CoverImagePath!));

            Assert.NotNull(enriched.HeroImagePath);
            Assert.Equal("hero.jpg", Path.GetFileName(enriched.HeroImagePath), ignoreCase: true);
            Assert.Equal(hashedBgBytes, await File.ReadAllBytesAsync(enriched.HeroImagePath!));
        }

        // Subtest B: First CDN host stalls past per-host attempt timeout -> cleanly fails over to second mirror.
        using (var httpClient = new HttpClient(new StubHttpHandler(async (req, ct) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("shared.fastly.steamstatic.com", StringComparison.OrdinalIgnoreCase))
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }

            if (url.Contains("shared.akamai.steamstatic.com", StringComparison.OrdinalIgnoreCase)
                && url.EndsWith("/library_600x900_2x.jpg", StringComparison.OrdinalIgnoreCase))
            {
                return CreateImageResponse(mirrorPosterBytes, "image/jpeg");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        })))
        {
            var extractor = new GameArtworkExtractor(sandbox.Paths, httpClient);
            ExtractedGameArtwork enriched = await extractor.EnrichOnlineArtworkAsync(
                gameId: "online-failover-1794680",
                steamAppId: 1794680,
                gogGameId: null,
                existing: new ExtractedGameArtwork(null, null, null),
                timeout: TimeSpan.FromMilliseconds(600));

            Assert.NotNull(enriched.CoverImagePath);
            Assert.StartsWith("poster_600x900", Path.GetFileName(enriched.CoverImagePath), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(mirrorPosterBytes, await File.ReadAllBytesAsync(enriched.CoverImagePath!));
        }
    }

    [Fact]
    public async Task RepairIncompleteArtworkAsync_HealsBrokenSteamRows_PreservesCustomArtworkAndPinnedExe_AndHonorsIsolation()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        string steamRoot = sandbox.CreateSubDirectory("steam-repair");
        await File.WriteAllBytesAsync(Path.Combine(steamRoot, "steam.exe"), [0x4D, 0x5A]);
        string steamApps = Directory.CreateDirectory(Path.Combine(steamRoot, "steamapps")).FullName;
        string common = Directory.CreateDirectory(Path.Combine(steamApps, "common")).FullName;

        // Seed modern Steam librarycache + steam\games\<sha1>.ico for 4115450.
        const string iconSha1 = "ce420dc458dd3d7af276f48fbaa44a05876760dc";
        string pbzCacheDir = Directory.CreateDirectory(Path.Combine(steamRoot, "appcache", "librarycache", "4115450")).FullName;
        string pbzCapsuleDir = Directory.CreateDirectory(Path.Combine(pbzCacheDir, "b42db0199ac5f681ea604e8a2abd62253debae38")).FullName;
        string pbzHeroDir = Directory.CreateDirectory(Path.Combine(pbzCacheDir, "1cd52ca84a3d974c4206e9cb90231956324c5999")).FullName;
        string steamGamesDir = Directory.CreateDirectory(Path.Combine(steamRoot, "steam", "games")).FullName;

        byte[] capsuleBytes = CreateSolidJpegBytes(300, 450, SKColors.DarkBlue);
        byte[] heroBytes = CreateSolidJpegBytes(640, 200, SKColors.DarkGreen);
        byte[] hdIcon256PngBytes = CreateSolidPngBytes(256, 256, SKColors.DarkRed);

        await File.WriteAllBytesAsync(Path.Combine(pbzCapsuleDir, "library_capsule_schinese.jpg"), capsuleBytes);
        await File.WriteAllBytesAsync(Path.Combine(pbzHeroDir, "library_hero_schinese.jpg"), heroBytes);
        await File.WriteAllBytesAsync(Path.Combine(pbzCacheDir, iconSha1 + ".jpg"), CreateSolidJpegBytes(32, 32, SKColors.Orange));
        await File.WriteAllBytesAsync(Path.Combine(steamGamesDir, iconSha1 + ".ico"), CreateSyntheticMultiSizeIcoBytes(hdIcon256PngBytes));

        // Game 1: Pre-existing broken SteamLocal PBZ row (unpinned CUI 8za_v2.exe, stale generic icon.png on all 3 artwork columns).
        // NOTE: platform\steam\PBZ.exe here is a synthetic GUI PE with NO real Win32 shell icon image so icon falls back cleanly to steam\games\<sha1>.ico -> steam_icon.png!
        string pbzDir = Directory.CreateDirectory(Path.Combine(common, "PBZ")).FullName;
        Directory.CreateDirectory(Path.Combine(pbzDir, "Engine"));
        string pbzProjBin = Directory.CreateDirectory(Path.Combine(pbzDir, "ProjectPBZ", "Binaries", "Win64")).FullName;
        string pbzPlatformDir = Directory.CreateDirectory(Path.Combine(pbzDir, "platform", "steam")).FullName;
        await File.WriteAllBytesAsync(
            Path.Combine(pbzProjBin, "8za_v2.exe"),
            CreateSyntheticPeBytes(Subsystem.WindowsCui, includeGroupIconResource: false, padToBytes: 256 * 1024));
        await File.WriteAllBytesAsync(
            Path.Combine(pbzPlatformDir, "PBZ.exe"),
            CreateSyntheticPeBytes(Subsystem.WindowsGui, includeGroupIconResource: false, padToBytes: 512 * 1024));

        const string pbzGameId = "01TESTBROKENPBZ00000000001";
        string pbzArtDir = sandbox.Paths.GetGameArtworkDirectory(pbzGameId);
        string staleGenericIcon = Path.Combine(pbzArtDir, "icon.png");
        await File.WriteAllBytesAsync(staleGenericIcon, CreateSolidPngBytes(256, 256, SKColors.LightGray));

        await sandbox.Database.UpsertGameAsync(new GameRecord
        {
            GameId = pbzGameId,
            Title = "Phantom Blade Zero",
            SortTitle = "Phantom Blade Zero",
            InstallDir = pbzDir,
            ExecutableRelPath = Path.Combine("ProjectPBZ", "Binaries", "Win64", "8za_v2.exe"),
            PlatformSource = PlatformSource.SteamLocal,
            SteamAppId = 4115450,
            AchievementCaptureMode = AchievementCaptureMode.SteamLocalCache,
            CoverImagePath = staleGenericIcon,
            IconPath = staleGenericIcon,
            HeroImagePath = staleGenericIcon,
            TotalActiveSec = 3600,
            CreatedUtc = DateTimeOffset.UtcNow,
        });

        // Game 2: User-customized artwork OUTSIDE artwork/<gameId> + user-pinned exe -> MUST stay 100% untouched!
        string customDir = Directory.CreateDirectory(Path.Combine(common, "CustomGame")).FullName;
        await File.WriteAllBytesAsync(
            Path.Combine(customDir, "custom_cli.exe"),
            CreateSyntheticPeBytes(Subsystem.WindowsCui, includeGroupIconResource: false, padToBytes: 64 * 1024));
        await File.WriteAllBytesAsync(
            Path.Combine(customDir, "CustomGame.exe"),
            CreateSyntheticPeBytes(Subsystem.WindowsGui, includeGroupIconResource: true, padToBytes: 128 * 1024));

        string externalArtDir = sandbox.CreateSubDirectory("user-custom-art");
        string userCustomCover = Path.Combine(externalArtDir, "my_cover.png");
        string userCustomIcon = Path.Combine(externalArtDir, "my_icon.png");
        await File.WriteAllBytesAsync(userCustomCover, CreateSolidPngBytes(120, 180, SKColors.Purple));
        await File.WriteAllBytesAsync(userCustomIcon, CreateSolidPngBytes(64, 64, SKColors.Gold));

        const string customGameId = "01TESTCUSTOMGAME0000000002";
        await sandbox.Database.UpsertGameAsync(new GameRecord
        {
            GameId = customGameId,
            Title = "My Custom Steam Game",
            SortTitle = "My Custom Steam Game",
            InstallDir = customDir,
            ExecutableRelPath = "custom_cli.exe",
            PlatformSource = PlatformSource.SteamLocal,
            SteamAppId = 4115450,
            AchievementCaptureMode = AchievementCaptureMode.SteamLocalCache,
            CoverImagePath = userCustomCover,
            IconPath = userCustomIcon,
            HeroImagePath = userCustomCover,
            CreatedUtc = DateTimeOffset.UtcNow,
        });
        await sandbox.Database.SetSettingAsync($"launcher.user_pinned_exe.{customGameId}", "1");

        var locator = new SteamClientLocator(new FakeSteamProbe(steamRoot));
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

        // First repair pass heals PBZ while leaving CustomGame completely untouched.
        IReadOnlyList<GameRecord> repaired = await library.RepairIncompleteArtworkAsync();
        GameRecord healedPbz = Assert.Single(repaired);
        Assert.Equal(pbzGameId, healedPbz.GameId);
        Assert.Equal(Path.Combine("platform", "steam", "PBZ.exe"), healedPbz.ExecutableRelPath, ignoreCase: true);
        Assert.Equal("Phantom Blade Zero", healedPbz.Title);
        Assert.Equal(3600, healedPbz.TotalActiveSec);

        Assert.NotNull(healedPbz.CoverImagePath);
        Assert.StartsWith("poster_600x900", Path.GetFileName(healedPbz.CoverImagePath), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(capsuleBytes, await File.ReadAllBytesAsync(healedPbz.CoverImagePath!));

        Assert.NotNull(healedPbz.HeroImagePath);
        Assert.Equal("hero.jpg", Path.GetFileName(healedPbz.HeroImagePath), ignoreCase: true);
        Assert.Equal(heroBytes, await File.ReadAllBytesAsync(healedPbz.HeroImagePath!));

        Assert.NotNull(healedPbz.IconPath);
        Assert.Equal("steam_icon.png", Path.GetFileName(healedPbz.IconPath), ignoreCase: true);
        Assert.True(File.Exists(healedPbz.IconPath!));
        Assert.False(File.Exists(staleGenericIcon)); // Stale generic icon.png cleaned up inside artwork/<gameId>

        GameRecord? customAfter = await library.GetGameByIdAsync(customGameId);
        Assert.NotNull(customAfter);
        Assert.Equal("custom_cli.exe", customAfter!.ExecutableRelPath);
        Assert.Equal(userCustomCover, customAfter.CoverImagePath);
        Assert.Equal(userCustomIcon, customAfter.IconPath);
        Assert.Equal(userCustomCover, customAfter.HeroImagePath);

        // Second repair pass is 100% idempotent (zero redundant repairs/writes).
        IReadOnlyList<GameRecord> secondPass = await library.RepairIncompleteArtworkAsync();
        Assert.Empty(secondPass);

        // Isolation guard: default SteamClientLocator inside isolated TestSandbox never probes host Steam!
        var isolatedLibrary = new GameLibraryService(
            sandbox.Database,
            sandbox.Paths,
            scanner,
            new InMemorySpawnEventBus(),
            steamClientLocator: new SteamClientLocator());
        await sandbox.Database.UpsertGameAsync(new GameRecord
        {
            GameId = "01TESTISOLATION00000000003",
            Title = "Isolated Steamrip Game",
            SortTitle = "Isolated Steamrip Game",
            InstallDir = sandbox.CreateSubDirectory("isolated-game"),
            ExecutableRelPath = "Game.exe",
            PlatformSource = PlatformSource.Steamrip,
            SteamAppId = 4115450,
            CoverImagePath = null,
            IconPath = null,
            HeroImagePath = null,
            CreatedUtc = DateTimeOffset.UtcNow,
        });

        IReadOnlyList<GameRecord> isolatedRepaired = await isolatedLibrary.RepairIncompleteArtworkAsync();
        Assert.Empty(isolatedRepaired);
    }

    [Fact]
    public async Task RepairIncompleteArtworkAsync_ExcludesGogOfflineGamesWithSteamAppId_PreservingWebcacheIconAndCover()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        string steamRoot = sandbox.CreateSubDirectory("steam-gog-guard");
        await File.WriteAllBytesAsync(Path.Combine(steamRoot, "steam.exe"), [0x4D, 0x5A]);
        string steamCache48000 = Directory.CreateDirectory(
            Path.Combine(steamRoot, "appcache", "librarycache", "48000")).FullName;
        await File.WriteAllBytesAsync(
            Path.Combine(steamCache48000, "library_600x900.jpg"),
            CreateSolidJpegBytes(300, 450, SKColors.DarkMagenta));

        // GogOffline game (e.g. LIMBO cross-mapped to SteamAppId=48000) with iconless EXE + webcache-extracted icon.png & cover.jpg.
        string gogDir = sandbox.CreateSubDirectory("gog-games", "LIMBO");
        await File.WriteAllBytesAsync(
            Path.Combine(gogDir, "LIMBO.exe"),
            CreateSyntheticPeBytes(Subsystem.WindowsGui, includeGroupIconResource: false, padToBytes: 4096));

        const string gogGameId = "01TESTGOGOFFLINE0000000001";
        string gogArtDir = sandbox.Paths.GetGameArtworkDirectory(gogGameId);
        byte[] gogIconBytes = CreateSolidPngBytes(64, 64, SKColors.Black);
        byte[] gogCoverBytes = CreateSolidJpegBytes(240, 320, SKColors.DimGray);
        string gogIconPath = Path.Combine(gogArtDir, "icon.png");
        string gogCoverPath = Path.Combine(gogArtDir, "cover.jpg");
        await File.WriteAllBytesAsync(gogIconPath, gogIconBytes);
        await File.WriteAllBytesAsync(gogCoverPath, gogCoverBytes);

        await sandbox.Database.UpsertGameAsync(new GameRecord
        {
            GameId = gogGameId,
            Title = "LIMBO",
            SortTitle = "LIMBO",
            InstallDir = gogDir,
            ExecutableRelPath = "LIMBO.exe",
            PlatformSource = PlatformSource.GogOffline,
            SteamAppId = 48000,
            GogGameId = "1724299977",
            AchievementCaptureMode = AchievementCaptureMode.GogNativeSave,
            CoverImagePath = gogCoverPath,
            IconPath = gogIconPath,
            HeroImagePath = gogCoverPath,
            CreatedUtc = DateTimeOffset.UtcNow,
        });

        var locator = new SteamClientLocator(new FakeSteamProbe(steamRoot));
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

        IReadOnlyList<GameRecord> repaired = await library.RepairIncompleteArtworkAsync();
        Assert.Empty(repaired);

        Assert.True(File.Exists(gogIconPath));
        Assert.Equal(gogIconBytes, await File.ReadAllBytesAsync(gogIconPath));
        Assert.True(File.Exists(gogCoverPath));
        Assert.Equal(gogCoverBytes, await File.ReadAllBytesAsync(gogCoverPath));

        GameRecord? after = await library.GetGameByIdAsync(gogGameId);
        Assert.NotNull(after);
        Assert.Equal(gogIconPath, after!.IconPath);
        Assert.Equal(gogCoverPath, after.CoverImagePath);
        Assert.Equal(gogCoverPath, after.HeroImagePath);
    }

    [Fact]
    public async Task EnrichOnlineArtworkAsync_StalledLastMirrorsDoNotStarveAppDetailsFallback_AndTimedOutHostsAreNotRetried()
    {
        await using var sandbox = new TestSandbox();
        byte[] hashedHeaderBytes = CreateSolidJpegBytes(460, 215, SKColors.DarkCyan);
        byte[] hashedBgBytes = CreateSolidJpegBytes(640, 200, SKColors.DarkSlateBlue);

        const string hashedHeaderUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/4115450/abcdef0123456789/header.jpg";
        const string hashedBgUrl = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/4115450/fedcba9876543210/page_bg_raw.jpg";
        var hostRequestCounts = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        using var httpClient = new HttpClient(new StubHttpHandler(async (req, ct) =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            string host = req.RequestUri.Host;
            hostRequestCounts.AddOrUpdate(host, 1, static (_, c) => c + 1);

            // Simulate stalled mirrors: both shared.cloudflare (also last in heroUrls) and cdn.akamai (last in coverUrls) hang!
            if (host.Equals("shared.cloudflare.steamstatic.com", StringComparison.OrdinalIgnoreCase)
                || host.Equals("cdn.akamai.steamstatic.com", StringComparison.OrdinalIgnoreCase))
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }

            if (url.Contains("store.steampowered.com/api/appdetails?appids=4115450", StringComparison.OrdinalIgnoreCase))
            {
                string json = $$"""
                    {
                      "4115450": {
                        "success": true,
                        "data": {
                          "name": "Phantom Blade Zero",
                          "header_image": "{{hashedHeaderUrl}}",
                          "background_raw": "{{hashedBgUrl}}"
                        }
                      }
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }

            if (string.Equals(url, hashedHeaderUrl, StringComparison.OrdinalIgnoreCase))
            {
                return CreateImageResponse(hashedHeaderBytes, "image/jpeg");
            }

            if (string.Equals(url, hashedBgUrl, StringComparison.OrdinalIgnoreCase))
            {
                return CreateImageResponse(hashedBgBytes, "image/jpeg");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var extractor = new GameArtworkExtractor(sandbox.Paths, httpClient);
        ExtractedGameArtwork enriched = await extractor.EnrichOnlineArtworkAsync(
            gameId: "online-stalled-last-mirror",
            steamAppId: 4115450,
            gogGameId: null,
            existing: new ExtractedGameArtwork(null, null, null),
            timeout: TimeSpan.FromMilliseconds(1200));

        Assert.NotNull(enriched.CoverImagePath);
        Assert.Equal("header.jpg", Path.GetFileName(enriched.CoverImagePath), ignoreCase: true);
        Assert.Equal(hashedHeaderBytes, await File.ReadAllBytesAsync(enriched.CoverImagePath!));

        Assert.NotNull(enriched.HeroImagePath);
        Assert.Equal("hero.jpg", Path.GetFileName(enriched.HeroImagePath), ignoreCase: true);
        Assert.Equal(hashedBgBytes, await File.ReadAllBytesAsync(enriched.HeroImagePath!));

        // Each timed-out host must be probed only once and skipped for the remainder of the enrichment call.
        Assert.Equal(1, hostRequestCounts.GetValueOrDefault("shared.cloudflare.steamstatic.com"));
        Assert.Equal(1, hostRequestCounts.GetValueOrDefault("cdn.akamai.steamstatic.com"));
    }

    [Fact]
    public async Task PeInspectionAndClassicBmpDibIco_MalformedFilesNeverThrow_AndClassicDibIcoExtractsToPng()
    {
        await using var sandbox = new TestSandbox();
        string badPeDir = sandbox.CreateSubDirectory("malformed-pe");
        string artworkDir = sandbox.CreateSubDirectory("artwork-malformed");

        // Zero-byte, tiny garbage, truncated MZ header with bogus e_lfanew, and valid PE with out-of-bounds .rsrc count.
        string zeroExe = Path.Combine(badPeDir, "zero.exe");
        string tinyExe = Path.Combine(badPeDir, "tiny.exe");
        string badLfanewExe = Path.Combine(badPeDir, "bad_lfanew.exe");
        string corruptRsrcExe = Path.Combine(badPeDir, "corrupt_rsrc.exe");

        await File.WriteAllBytesAsync(zeroExe, []);
        await File.WriteAllBytesAsync(tinyExe, [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00]);

        byte[] badLfanew = new byte[128];
        badLfanew[0] = (byte)'M';
        badLfanew[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(badLfanew.AsSpan(0x3C, 4), 0x7FFF_0000);
        await File.WriteAllBytesAsync(badLfanewExe, badLfanew);

        byte[] corruptRsrc = CreateSyntheticPeBytes(Subsystem.WindowsGui, includeGroupIconResource: true);
        BinaryPrimitives.WriteUInt16LittleEndian(corruptRsrc.AsSpan(0x200 + 14, 2), 60000); // exceeds MaxRootResourceEntries & file bounds
        await File.WriteAllBytesAsync(corruptRsrcExe, corruptRsrc);

        foreach (string probe in new[] { zeroExe, tinyExe, badLfanewExe, corruptRsrcExe })
        {
            Assert.Null(GameArtworkExtractor.TryExtractExeIconToPng(probe, artworkDir));
        }

        // SelectBestMainExecutable tolerates malformed executables cleanly without throwing.
        Assert.NotNull(GameDirectoryScanner.SelectBestMainExecutable(badPeDir));

        // Classic non-PNG BMP/DIB .ico frame (32x32 32bpp BITMAPINFOHEADER + pixels + AND mask) decodes cleanly to PNG.
        string steamRoot = sandbox.CreateSubDirectory("steam-classic-dib-ico");
        const int appId = 555666;
        const string iconSha1 = "0123456789abcdef0123456789abcdef01234567";
        string appCache = Directory.CreateDirectory(
            Path.Combine(steamRoot, "appcache", "librarycache", appId.ToString())).FullName;
        string steamGamesDir = Directory.CreateDirectory(Path.Combine(steamRoot, "steam", "games")).FullName;

        await File.WriteAllBytesAsync(Path.Combine(appCache, iconSha1 + ".jpg"), CreateSolidJpegBytes(32, 32, SKColors.Gray));
        await File.WriteAllBytesAsync(Path.Combine(steamGamesDir, iconSha1 + ".ico"), CreateSyntheticClassicBmpDibIcoBytes(32, 32));

        var extractor = new GameArtworkExtractor(sandbox.Paths);
        ExtractedGameArtwork result = extractor.EnrichFromSteamLocalLibraryCache(
            steamRoot,
            appId,
            gameId: "game-classic-dib-ico",
            existing: new ExtractedGameArtwork(null, null, null));

        Assert.NotNull(result.IconPath);
        Assert.Equal("steam_icon.png", Path.GetFileName(result.IconPath), ignoreCase: true);
        using SKBitmap? decoded = SKBitmap.Decode(result.IconPath!);
        Assert.NotNull(decoded);
        Assert.Equal(32, decoded!.Width);
        Assert.Equal(32, decoded.Height);
    }

    /// <summary>
    /// Builds a minimal, spec-compliant 64-bit PE32+ executable with the requested <see cref="Subsystem"/>
    /// and optional Win32 <c>RT_GROUP_ICON</c> (type 14) resource directory entry.
    /// </summary>
    internal static byte[] CreateSyntheticPeBytes(
        Subsystem subsystem,
        bool includeGroupIconResource,
        int padToBytes = 2048)
    {
        int totalSize = Math.Max(0x400, padToBytes);
        byte[] buf = new byte[totalSize];
        Span<byte> span = buf;

        // DOS header
        span[0] = (byte)'M';
        span[1] = (byte)'Z';
        const int peOffset = 0x80;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(0x3C, 4), peOffset);

        // PE signature + COFF header (20 bytes)
        span[peOffset] = (byte)'P';
        span[peOffset + 1] = (byte)'E';
        int coff = peOffset + 4;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(coff + 0, 2), 0x8664); // AMD64
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(coff + 2, 2), 1);      // NumberOfSections = 1
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(coff + 16, 2), 240);   // SizeOfOptionalHeader (PE32+)
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(coff + 18, 2), 0x0022); // EXECUTABLE_IMAGE | LARGE_ADDRESS_AWARE

        // PE32+ Optional Header (240 bytes)
        int opt = coff + 20;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(opt + 0, 2), 0x020B);  // PE32+ magic
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(opt + 32, 4), 0x1000); // SectionAlignment
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(opt + 36, 4), 0x0200); // FileAlignment
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(opt + 56, 4), 0x2000); // SizeOfImage
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(opt + 60, 4), 0x0200); // SizeOfHeaders
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(opt + 68, 2), (ushort)subsystem);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(opt + 108, 4), 16);    // NumberOfRvaAndSizes

        // DataDirectory[2] = Resource Table at opt + 112 + 16 = opt + 128
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(opt + 128, 4), 0x1000); // RVA
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(opt + 132, 4), 0x0060); // Size

        // Section Header #0 (.rsrc) at opt + 240
        int sec = opt + 240;
        Encoding.ASCII.GetBytes(".rsrc").CopyTo(span.Slice(sec, 8));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(sec + 8, 4), 0x0200);  // VirtualSize
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(sec + 12, 4), 0x1000); // VirtualAddress
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(sec + 16, 4), 0x0200); // SizeOfRawData
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(sec + 20, 4), 0x0200); // PointerToRawData
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(sec + 36, 4), 0x40000040); // INITIALIZED_DATA | MEM_READ

        // .rsrc directory at raw file offset 0x200
        const int rsrc = 0x200;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(rsrc + 12, 2), 0); // NumberOfNamedEntries
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(rsrc + 14, 2), 1); // NumberOfIdEntries

        uint resourceTypeId = includeGroupIconResource ? 14u /* RT_GROUP_ICON */ : 24u /* RT_MANIFEST */;
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(rsrc + 16, 4), resourceTypeId);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(rsrc + 20, 4), 0x8000_0018); // subdir at rsrc + 0x18

        // Child IMAGE_RESOURCE_DIRECTORY at rsrc + 0x18
        int child = rsrc + 0x18;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(child + 12, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(child + 14, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(child + 16, 4), 1); // icon/manifest ID = 1
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(child + 20, 4), 0x30);

        return buf;
    }

    internal static byte[] CreateSyntheticMultiSizeIcoBytes(byte[] embedded256Png)
    {
        byte[] smallDummy = new byte[64];
        const int headerAndEntries = 6 + (2 * 16);
        int offsetSmall = headerAndEntries;
        int offsetLarge = offsetSmall + smallDummy.Length;

        byte[] ico = new byte[offsetLarge + embedded256Png.Length];
        Span<byte> span = ico;

        // ICONDIR header: reserved=0, type=1 (ICO), count=2
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(0, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4, 2), 2);

        // Entry 0: 16x16 @ 32bpp
        span[6] = 16;
        span[7] = 16;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(12, 2), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(14, 4), (uint)smallDummy.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(18, 4), (uint)offsetSmall);

        // Entry 1: 256x256 (0 means 256) @ 32bpp embedded PNG
        span[22] = 0;
        span[23] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(28, 2), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(30, 4), (uint)embedded256Png.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(34, 4), (uint)offsetLarge);

        smallDummy.CopyTo(span.Slice(offsetSmall));
        embedded256Png.CopyTo(span.Slice(offsetLarge));
        return ico;
    }

    private static byte[] CreateSyntheticClassicBmpDibIcoBytes(int width, int height)
    {
        // Classic Win32 ICO DIB frame: BITMAPINFOHEADER (40 bytes) + XOR 32bpp BGRA pixels + AND 1bpp mask.
        int xorBytes = width * height * 4;
        int andRowStride = ((width + 31) / 32) * 4;
        int andBytes = andRowStride * height;
        int dibSize = 40 + xorBytes + andBytes;
        const int dataOffset = 6 + 16;

        byte[] ico = new byte[dataOffset + dibSize];
        Span<byte> span = ico;

        // ICONDIR
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(0, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4, 2), 1);

        // ICONDIRENTRY
        span[6] = (byte)(width == 256 ? 0 : width);
        span[7] = (byte)(height == 256 ? 0 : height);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(10, 2), 1);  // planes
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(12, 2), 32); // bpp
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(14, 4), (uint)dibSize);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(18, 4), dataOffset);

        // BITMAPINFOHEADER (biHeight = 2 * height for ICO XOR+AND)
        Span<byte> dib = span.Slice(dataOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.Slice(0, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.Slice(4, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(dib.Slice(8, 4), height * 2);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.Slice(12, 2), 1);  // biPlanes
        BinaryPrimitives.WriteUInt16LittleEndian(dib.Slice(14, 2), 32); // biBitCount
        BinaryPrimitives.WriteUInt32LittleEndian(dib.Slice(20, 4), (uint)(xorBytes + andBytes));

        // Solid opaque blue pixels (BGRA = 0xD0, 0x60, 0x20, 0xFF)
        Span<byte> pixels = dib.Slice(40, xorBytes);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 0xD0;
            pixels[i + 1] = 0x60;
            pixels[i + 2] = 0x20;
            pixels[i + 3] = 0xFF;
        }

        return ico;
    }

    private static HttpResponseMessage CreateImageResponse(byte[] bytes, string mediaType)
    {
        var resp = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes),
        };
        resp.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        return resp;
    }

    private static byte[] CreateSolidPngBytes(int width, int height, SKColor color)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(color);
        }

        using var img = SKImage.FromBitmap(bmp);
        using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static byte[] CreateSolidJpegBytes(int width, int height, SKColor color)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(color);
        }

        using var img = SKImage.FromBitmap(bmp);
        using var encoded = img.Encode(SKEncodedImageFormat.Jpeg, 90);
        return encoded.ToArray();
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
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
