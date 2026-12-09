using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using SkiaSharp;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Modules.Achievement;
using Xunit;

namespace Spawn.Core.UnitTests;

/// <summary>
/// Isolated, 100% offline regression tests for:
/// - Modern Steam achievement icon CDN canonicalization &amp; multi-CDN fallback (<c>shared.fastly</c> -&gt; <c>shared.akamai</c> -&gt; legacy)
/// - Non-blocking startup &amp; sync self-healing for already-imported games stuck on <c>_fallback</c> placeholder icons (without wiping offline)
/// - Official <c>PlatformSource.SteamLocal</c> channel priority over emulator / native-save rules (e.g. Vampire Survivors 1794680)
/// - Prospective <c>UserGameStats_&lt;uid&gt;_&lt;appId&gt;.bin</c> watcher registration for unlaunched <c>SteamLocal</c> games and strict sandbox isolation.
/// </summary>
public sealed class SteamLocalAchievementIconAndChannelTests
{
    [Fact]
    public void SteamIconUrlResolver_UpgradesLegacyHostsAndPreservesNonSteamUrls()
    {
        const string hash = "b87e7283d3006cba458d80bdf5d3b5b2fe5b402c.jpg";
        const string expectedFastly = $"https://shared.fastly.steamstatic.com/community_assets/images/apps/4115450/{hash}";
        const string expectedAkamai = $"https://shared.akamai.steamstatic.com/community_assets/images/apps/4115450/{hash}";
        const string legacySteamCdnA = $"https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/4115450/{hash}";
        const string legacyCdnAkamai = $"https://cdn.akamai.steamstatic.com/steamcommunity/public/images/apps/4115450/{hash}";
        const string legacyCloudflare = $"https://cdn.cloudflare.steamstatic.com/steamcommunity/public/images/apps/4115450/{hash}";

        Assert.Equal(expectedFastly, AchievementIconProcessor.BuildCanonicalSteamAchievementIconUrl(4115450, hash));
        Assert.Equal(expectedFastly, AchievementIconProcessor.BuildCanonicalSteamAchievementIconUrl(4115450, legacySteamCdnA));
        Assert.Equal(expectedFastly, AchievementIconProcessor.BuildCanonicalSteamAchievementIconUrl(4115450, legacyCdnAkamai));
        Assert.Equal(expectedFastly, AchievementIconProcessor.CanonicalizeSteamAchievementIconUrl(legacyCloudflare));
        Assert.Equal(expectedFastly, AchievementIconProcessor.CanonicalizeSteamAchievementIconUrl(expectedFastly));

        var candidatesFromLegacy = AchievementIconProcessor.EnumerateCandidateDownloadUrls(legacySteamCdnA);
        Assert.Equal(4, candidatesFromLegacy.Count);
        Assert.Equal(expectedFastly, candidatesFromLegacy[0]);
        Assert.Equal(expectedAkamai, candidatesFromLegacy[1]);
        Assert.Equal(legacySteamCdnA, candidatesFromLegacy[2]);
        Assert.Equal(legacyCdnAkamai, candidatesFromLegacy[3]);

        // Non-Steam URLs (GOG / synthetic test hosts) remain strictly untouched.
        const string gogUrl = "https://gameplay.gog.com/assets/ach_01.png";
        Assert.Equal(gogUrl, AchievementIconProcessor.CanonicalizeSteamAchievementIconUrl(gogUrl));
        Assert.Equal([gogUrl], AchievementIconProcessor.EnumerateCandidateDownloadUrls(gogUrl));

        const string testHostUrl = "https://cdn.fake-steam.test/4115450/ach.jpg";
        Assert.Equal(testHostUrl, AchievementIconProcessor.BuildCanonicalSteamAchievementIconUrl(4115450, testHostUrl));
        Assert.Equal([testHostUrl], AchievementIconProcessor.EnumerateCandidateDownloadUrls(testHostUrl));
    }

    [Fact]
    public async Task AchievementIconProcessor_LegacySteamCdn404_ResolvesViaModernFastlyAkamaiAndLegacyFallbacks()
    {
        await using var sandbox = new TestSandbox();
        var processor = new AchievementIconProcessor(sandbox.Paths);

        byte[] colorPng = BuildSolidColorPng(new SKColor(210, 60, 40, 255));
        byte[] grayPng = BuildSolidColorPng(new SKColor(90, 90, 90, 255));
        var requested = new ConcurrentQueue<string>();

        // Scenario 1: legacy steamcdn-a returns 404; shared.fastly returns 200 -> succeeds on first request without touching legacy 404.
        using (var httpFastly = new HttpClient(new DelegateHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            requested.Enqueue(url);
            if (url.StartsWith("https://shared.fastly.steamstatic.com/community_assets/images/apps/4115450/", StringComparison.OrdinalIgnoreCase))
            {
                return BuildBinaryResponse(url.Contains("gray", StringComparison.OrdinalIgnoreCase) ? grayPng : colorPng, "image/png");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        })))
        {
            var defs = await processor.CacheAndProcessIconsAsync(
                "Steam_4115450_Fastly",
                [
                    new AchievementDefinitionDto
                    {
                        ApiName = "ACH_001",
                        DisplayName = "寻心路",
                        IconPath = "https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/4115450/aaa_color.jpg",
                        IconGrayPath = "https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/4115450/bbb_gray.jpg",
                    },
                ],
                httpFastly,
                allowNetworkDownloads: true);

            Assert.False(AchievementIconProcessor.IsFallbackPlaceholderPath(defs[0].IconPath));
            Assert.False(AchievementIconProcessor.IsFallbackPlaceholderPath(defs[0].IconGrayPath));
            Assert.True(File.Exists(defs[0].IconPath!));
            Assert.True(File.Exists(defs[0].IconGrayPath!));
            Assert.All(requested, u => Assert.StartsWith("https://shared.fastly.steamstatic.com/community_assets/", u, StringComparison.OrdinalIgnoreCase));
        }

        // Scenario 2: shared.fastly returns captive-portal HTML (HTTP 200 but non-image); shared.akamai returns real PNG -> fails over cleanly!
        requested.Clear();
        using (var httpAkamai = new HttpClient(new DelegateHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            requested.Enqueue(url);
            if (url.StartsWith("https://shared.fastly.steamstatic.com/", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html><body>Blocked</body></html>", Encoding.UTF8, "text/html"),
                };
            }

            if (url.StartsWith("https://shared.akamai.steamstatic.com/community_assets/images/apps/4115450/", StringComparison.OrdinalIgnoreCase))
            {
                return BuildBinaryResponse(colorPng, "image/png");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        })))
        {
            var defs = await processor.CacheAndProcessIconsAsync(
                "Steam_4115450_Akamai",
                [
                    new AchievementDefinitionDto
                    {
                        ApiName = "ACH_002",
                        DisplayName = "逆行不逆心",
                        IconPath = "https://cdn.akamai.steamstatic.com/steamcommunity/public/images/apps/4115450/ccc_color.jpg",
                    },
                ],
                httpAkamai,
                allowNetworkDownloads: true);

            Assert.False(AchievementIconProcessor.IsFallbackPlaceholderPath(defs[0].IconPath));
            Assert.True(File.Exists(defs[0].IconPath!));
            Assert.Contains(requested, u => u.StartsWith("https://shared.fastly.steamstatic.com/", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(requested, u => u.StartsWith("https://shared.akamai.steamstatic.com/", StringComparison.OrdinalIgnoreCase));
        }

        // Scenario 3: Both modern hosts return 404; original legacy host returns 200 -> falls back to original URL.
        requested.Clear();
        using (var httpLegacy = new HttpClient(new DelegateHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            requested.Enqueue(url);
            if (url.StartsWith("https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/48000/", StringComparison.OrdinalIgnoreCase))
            {
                return BuildBinaryResponse(colorPng, "image/png");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        })))
        {
            var defs = await processor.CacheAndProcessIconsAsync(
                "Steam_48000_LegacyFallback",
                [
                    new AchievementDefinitionDto
                    {
                        ApiName = "ACH_LEGACY",
                        DisplayName = "旧游戏图标",
                        IconPath = "https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/48000/old_icon.jpg",
                    },
                ],
                httpLegacy,
                allowNetworkDownloads: true);

            Assert.False(AchievementIconProcessor.IsFallbackPlaceholderPath(defs[0].IconPath));
            Assert.True(File.Exists(defs[0].IconPath!));
            Assert.Contains(requested, u => u.StartsWith("https://steamcdn-a.akamaihd.net/", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void SteamBinaryVdfParser_ParseSchemaBin_EmitsCanonicalModernCommunityAssetsUrls()
    {
        byte[] schemaBin = BuildSchemaBinaryVdf(
            appId: 4115450,
            statBlockId: 1,
            achievements:
            [
                (0, "ACH_001", "寻心路", "摆脱官道追兵", false, "b87e7283d3006cba458d80bdf5d3b5b2fe5b402c.jpg", "398f1c2ee03b7bf8fedcd32c4ff339939139d791.jpg"),
                (2, "ACH_002", "逆行不逆心", "借道驿站", true, "1dbb0e112a7bd93e1bb156336cf4d09f4c89a2e4.jpg", "471cae54b06be450e07393fc0678cfa6c0d7559b.jpg"),
            ]);

        var mappings = SteamBinaryVdfParser.ParseSchemaBin(schemaBin, appId: 4115450, preferredLanguage: "schinese");
        Assert.Equal(2, mappings.Count);
        Assert.Equal(
            "https://shared.fastly.steamstatic.com/community_assets/images/apps/4115450/b87e7283d3006cba458d80bdf5d3b5b2fe5b402c.jpg",
            mappings[0].Definition.IconPath);
        Assert.Equal(
            "https://shared.fastly.steamstatic.com/community_assets/images/apps/4115450/398f1c2ee03b7bf8fedcd32c4ff339939139d791.jpg",
            mappings[0].Definition.IconGrayPath);
        Assert.Equal(
            "https://shared.fastly.steamstatic.com/community_assets/images/apps/4115450/1dbb0e112a7bd93e1bb156336cf4d09f4c89a2e4.jpg",
            mappings[1].Definition.IconPath);
        Assert.True(mappings[1].Definition.IsHidden);
        Assert.Equal("借道驿站", mappings[1].Definition.HiddenSpoilerDescription);
    }

    [Fact]
    public async Task AchievementSchemaService_LegacySteamWebApiUrls_CanonicalizesAndDownloadsRealIcons()
    {
        await using var sandbox = new TestSandbox();
        string gameDir = sandbox.CreateSubDirectory("steam", "steamapps", "common", "PBZ");
        byte[] colorPng = BuildSolidColorPng(new SKColor(40, 180, 120, 255));
        byte[] grayPng = BuildSolidColorPng(new SKColor(80, 80, 80, 255));

        using var http = new HttpClient(new DelegateHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("GetSchemaForGame", StringComparison.OrdinalIgnoreCase))
            {
                string payload = """
                    {
                      "game": {
                        "gameName": "Phantom Blade Zero",
                        "availableGameStats": {
                          "achievements": [
                            {
                              "name": "ACH_001",
                              "displayName": "寻心路",
                              "description": "摆脱官道追兵",
                              "hidden": 0,
                              "icon": "https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/4115450/icon_001.jpg",
                              "icongray": "https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/4115450/icon_001_gray.jpg"
                            }
                          ]
                        }
                      }
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json"),
                };
            }

            if (url.StartsWith("https://shared.fastly.steamstatic.com/community_assets/images/apps/4115450/", StringComparison.OrdinalIgnoreCase))
            {
                return BuildBinaryResponse(url.Contains("_gray", StringComparison.OrdinalIgnoreCase) ? grayPng : colorPng, "image/png");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        using var schemaService = new AchievementSchemaService(
            new FixedSteamApiKeyProvider("SYNTHETIC-TEST-KEY"),
            new NativeSaveAchievementProvider(),
            new AchievementIconProcessor(sandbox.Paths),
            new AchievementModuleOptions
            {
                AllowNetworkDownloads = true,
                EnableCommunitySpoilerRequests = false,
            },
            http);

        var resolved = await schemaService.FetchAndBuildSchemaAsync(new GameRecord
        {
            GameId = "pbz-schema-test",
            Title = "Phantom Blade Zero",
            InstallDir = gameDir,
            ExecutableRelPath = "PBZ.exe",
            PlatformSource = PlatformSource.SteamLocal,
            SteamAppId = 4115450,
        });

        Assert.Equal(AchievementSchemaSource.SteamWebApi, resolved.Source);
        var def = Assert.Single(resolved.Definitions);
        Assert.False(AchievementIconProcessor.IsFallbackPlaceholderPath(def.IconPath));
        Assert.False(AchievementIconProcessor.IsFallbackPlaceholderPath(def.IconGrayPath));
        Assert.EndsWith("ACH_001_color.png", def.IconPath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("ACH_001_gray.png", def.IconGrayPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(def.IconPath!));
        Assert.True(File.Exists(def.IconGrayPath!));
    }

    [Fact]
    public async Task AchievementService_AlreadyImportedFallbackIcons_SelfHealNonBlockingOnStartup_AndOfflineNeverWipesDefinitions()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        string steamRoot = sandbox.CreateSubDirectory("steam");
        string gameDir = sandbox.CreateSubDirectory("steam", "steamapps", "common", "PBZ");
        await File.WriteAllBytesAsync(Path.Combine(gameDir, "PBZ.exe"), new byte[1024]);

        var game = new GameRecord
        {
            GameId = SpawnId.NewUlid(),
            Title = "Phantom Blade Zero",
            InstallDir = gameDir,
            ExecutableRelPath = "PBZ.exe",
            PlatformSource = PlatformSource.SteamLocal,
            AntiCheatTier = AntiCheatTier.Tier0,
            SteamAppId = 4115450,
            AchievementCaptureMode = AchievementCaptureMode.SteamLocalCache,
            AchievementChannelLabel = SteamLocalCacheAchievementProvider.ReadyChannelLabel,
        };
        await sandbox.Database.UpsertGameAsync(game);

        // Seed pre-existing DB state matching a previously imported game stuck on procedural _fallback icons.
        string iconDir = sandbox.Paths.GetAchievementIconDirectory("Steam_4115450");
        string fallbackDir = Directory.CreateDirectory(Path.Combine(iconDir, "_fallback")).FullName;
        string fbColor = Path.Combine(fallbackDir, "default_color.png");
        string fbGray = Path.Combine(fallbackDir, "default_gray.png");
        await File.WriteAllBytesAsync(fbColor, AchievementIconProcessor.GenerateProceduralFallbackBadgePng(grayscale: false));
        await File.WriteAllBytesAsync(fbGray, AchievementIconProcessor.GenerateProceduralFallbackBadgePng(grayscale: true));

        await sandbox.Database.UpsertAchievementSchemaAsync(
            game.GameId,
            "Steam_4115450",
            AchievementSchemaSource.SteamWebApi,
            "schinese",
            [
                new AchievementDefinitionDto
                {
                    ApiName = "ACH_001",
                    DisplayName = "寻心路",
                    Description = "摆脱官道追兵",
                    IconPath = fbColor,
                    IconGrayPath = fbGray,
                    GlobalPercent = 95.5,
                    SortOrder = 0,
                },
                new AchievementDefinitionDto
                {
                    ApiName = "ACH_002",
                    DisplayName = "逆行不逆心",
                    Description = "借道驿站",
                    HiddenSpoilerDescription = "借道驿站",
                    IsHidden = true,
                    IconPath = fbColor,
                    IconGrayPath = fbGray,
                    GlobalPercent = 86.1,
                    SortOrder = 1,
                },
            ]);

        var envOverrides = CreateIsolatedOverrides(sandbox, steamRoot);
        var eventBus = new InMemorySpawnEventBus();
        bool simulateOffline = true;
        int httpCalls = 0;
        var blockGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool gateHttp = false;
        byte[] realColorPng = BuildSolidColorPng(new SKColor(230, 80, 30, 255));
        byte[] realGrayPng = BuildSolidColorPng(new SKColor(95, 95, 95, 255));

        using var http = new HttpClient(new AsyncDelegateHttpHandler(async (req, ct) =>
        {
            Interlocked.Increment(ref httpCalls);
            if (gateHttp)
            {
                await blockGate.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            if (simulateOffline)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            string url = req.RequestUri!.ToString();
            if (url.Contains("GetSchemaForGame", StringComparison.OrdinalIgnoreCase))
            {
                const string json = """
                    {
                      "game": {
                        "gameName": "Phantom Blade Zero",
                        "availableGameStats": {
                          "achievements": [
                            {
                              "name": "ACH_001",
                              "displayName": "寻心路",
                              "description": "摆脱官道追兵",
                              "hidden": 0,
                              "icon": "https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/4115450/h1.jpg",
                              "icongray": "https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/4115450/h1g.jpg"
                            },
                            {
                              "name": "ACH_002",
                              "displayName": "逆行不逆心",
                              "description": "借道驿站",
                              "hidden": 1,
                              "icon": "https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/4115450/h2.jpg",
                              "icongray": "https://steamcdn-a.akamaihd.net/steamcommunity/public/images/apps/4115450/h2g.jpg"
                            }
                          ]
                        }
                      }
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }

            if (url.StartsWith("https://shared.fastly.steamstatic.com/community_assets/images/apps/4115450/", StringComparison.OrdinalIgnoreCase))
            {
                return BuildBinaryResponse(url.EndsWith("g.jpg", StringComparison.OrdinalIgnoreCase) ? realGrayPng : realColorPng, "image/png");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        await using var service = BuildAchievementService(
            sandbox,
            eventBus,
            http,
            envOverrides,
            allowNetworkDownloads: true,
            apiKey: "SYNTHETIC-TEST-KEY");

        // 1. Offline SyncGameSchemaAsync(forceRefresh: false) MUST NEVER wipe existing 2 definitions!
        var offlineSummary = await service.SyncGameSchemaAsync(game.GameId, forceRefresh: false);
        Assert.Equal(2, offlineSummary.TotalCount);
        Assert.Equal(2, offlineSummary.Items.Count);
        Assert.Equal(95.5, offlineSummary.Items[0].Definition.GlobalPercent);

        // 2. Online StartMonitoringAsync() MUST return immediately while HTTP is blocked (strictly non-blocking startup),
        //    then self-heal all _fallback icons in background and publish AchievementSchemaUpdatedEvent!
        var updatedEvents = new ConcurrentQueue<AchievementSchemaUpdatedEvent>();
        using var sub = eventBus.Subscribe<AchievementSchemaUpdatedEvent>((ev, _) =>
        {
            updatedEvents.Enqueue(ev);
            return Task.CompletedTask;
        });

        simulateOffline = false;
        gateHttp = true;

        var startTask = service.StartMonitoringAsync();
        await startTask.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            Assert.False(service.StartupRepairTask.IsCompleted);

            blockGate.TrySetResult();
            await service.StartupRepairTask.WaitAsync(TimeSpan.FromSeconds(5));

            var repairedSummary = await service.GetGameAchievementsAsync(game.GameId);
            Assert.Equal(2, repairedSummary.TotalCount);
            Assert.All(repairedSummary.Items, item =>
            {
                Assert.False(AchievementIconProcessor.IsFallbackPlaceholderPath(item.Definition.IconPath));
                Assert.False(AchievementIconProcessor.IsFallbackPlaceholderPath(item.Definition.IconGrayPath));
                Assert.True(File.Exists(item.Definition.IconPath!));
                Assert.True(File.Exists(item.Definition.IconGrayPath!));
            });
            Assert.Contains(updatedEvents, e => e.GameId == game.GameId && e.TotalCount == 2);

            // 3. Once healed, a subsequent non-forced SyncGameSchemaAsync makes ZERO HTTP calls.
            int callsAfterRepair = Volatile.Read(ref httpCalls);
            _ = await service.SyncGameSchemaAsync(game.GameId, forceRefresh: false);
            Assert.Equal(callsAfterRepair, Volatile.Read(ref httpCalls));
        }
        finally
        {
            await service.StopMonitoringAsync();
        }
    }

    [Fact]
    public async Task AchievementService_OfficialSteamLocalVampireSurvivors_SelfHealsChannelAndIgnoresStaleEmulatorSaves_WhileSteamripKeepsDualChannel()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        string steamRoot = sandbox.CreateSubDirectory("steam");
        string statsDir = Directory.CreateDirectory(Path.Combine(steamRoot, "appcache", "stats")).FullName;
        string steamVsDir = sandbox.CreateSubDirectory("steam", "steamapps", "common", "Vampire Survivors");
        await File.WriteAllBytesAsync(Path.Combine(steamVsDir, "VampireSurvivors.exe"), new byte[1024]);

        // Seed official Steam Local Binary VDF schema + stats with ONLY ReachLV5 unlocked.
        byte[] schemaBin = BuildSchemaBinaryVdf(
            appId: 1794680,
            statBlockId: 1,
            achievements:
            [
                (0, "ReachLV5", "翅膀", "达到 5 级", false, "vs_0.jpg", "vs_0_g.jpg"),
                (1, "ReachLV10", "王冠", "达到 10 级", false, "vs_1.jpg", "vs_1_g.jpg"),
            ]);
        await File.WriteAllBytesAsync(Path.Combine(statsDir, "UserGameStatsSchema_1794680.bin"), schemaBin);
        await File.WriteAllBytesAsync(
            Path.Combine(statsDir, "UserGameStats_1254803903_1794680.bin"),
            BuildUserStatsBinaryVdf(statBlockId: 1, dataMask: 0b01u, unlockTimesByBit: new Dictionary<int, int> { [0] = 1720000000 }));

        // Also place stale RUNE emulator files on disk (simulating a previously played Steamrip copy) with ReachLV10 unlocked!
        var envOverrides = CreateIsolatedOverrides(sandbox, steamRoot);
        string runeDir = Directory.CreateDirectory(Path.Combine(envOverrides.PublicDocuments!, "Steam", "RUNE", "1794680")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(runeDir, "achievements.ini"),
            "[ReachLV10]\nAchieved=1\nUnlockTime=1710000000\n",
            Encoding.UTF8);
        string runeRemoteDir = Directory.CreateDirectory(Path.Combine(runeDir, "remote")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(runeRemoteDir, "savedata"),
            """{"Achievements": ["ReachLV10"]}""",
            Encoding.UTF8);

        // Pre-seed official SteamLocal Vampire Survivors in DB with the buggy misclassified SteamEmulator mode.
        var officialSteamVs = new GameRecord
        {
            GameId = SpawnId.NewUlid(),
            Title = "Vampire Survivors",
            InstallDir = steamVsDir,
            ExecutableRelPath = "VampireSurvivors.exe",
            PlatformSource = PlatformSource.SteamLocal,
            AntiCheatTier = AntiCheatTier.Tier0,
            SteamAppId = 1794680,
            AchievementCaptureMode = AchievementCaptureMode.SteamEmulator,
            AchievementChannelLabel = "游戏存档成就同步 · 就绪",
        };
        await sandbox.Database.UpsertGameAsync(officialSteamVs);

        // Also create a separate Steamrip RUNE copy to verify non-Steam dual-channel behavior remains intact.
        string ripVsDir = sandbox.CreateSubDirectory("games", "Vampire Survivors Steamrip");
        await File.WriteAllBytesAsync(Path.Combine(ripVsDir, "VampireSurvivors.exe"), new byte[1024]);
        string pluginsDir = Directory.CreateDirectory(Path.Combine(ripVsDir, "VampireSurvivors_Data", "Plugins", "x86_64")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(pluginsDir, "steam_api64.rne"), [0x01]);
        await File.WriteAllTextAsync(Path.Combine(pluginsDir, "steam_emu.ini"), "[Settings]\nAppId=1794680\nUserName=RUNE\n", Encoding.UTF8);

        var ripVs = new GameRecord
        {
            GameId = SpawnId.NewUlid(),
            Title = "Vampire Survivors (Steamrip)",
            InstallDir = ripVsDir,
            ExecutableRelPath = "VampireSurvivors.exe",
            PlatformSource = PlatformSource.Steamrip,
            AntiCheatTier = AntiCheatTier.Tier0,
            SteamAppId = 1794680,
        };
        await sandbox.Database.UpsertGameAsync(ripVs);

        using var http = new HttpClient(new DelegateHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        await using var service = BuildAchievementService(
            sandbox,
            new InMemorySpawnEventBus(),
            http,
            envOverrides,
            allowNetworkDownloads: false);

        // StartMonitoringAsync immediately self-heals the misclassified SteamLocal Vampire Survivors channel!
        await service.StartMonitoringAsync();
        try
        {
            var healedOfficial = await sandbox.Database.GetGameByIdAsync(officialSteamVs.GameId);
            Assert.NotNull(healedOfficial);
            Assert.Equal(AchievementCaptureMode.SteamLocalCache, healedOfficial!.AchievementCaptureMode);
            Assert.Equal(SteamLocalCacheAchievementProvider.ReadyChannelLabel, healedOfficial.AchievementChannelLabel);

            // Official SteamLocal unlocks come ONLY from SteamLocalBin (ReachLV5), NOT contaminated by stale RUNE ReachLV10!
            var officialUnlocks = await sandbox.Database.GetAchievementUnlocksAsync(officialSteamVs.GameId);
            var unlockedOfficial = officialUnlocks.Where(u => u.IsUnlocked).ToList();
            var singleOfficial = Assert.Single(unlockedOfficial);
            Assert.Equal("ReachLV5", singleOfficial.ApiName);
            Assert.Equal(nameof(EmulatorFlavor.SteamLocalBin), singleOfficial.SourceProvider);

            // Steamrip Vampire Survivors keeps RUNE + NativeSave dual-channel intact!
            _ = await service.SyncGameSchemaAsync(ripVs.GameId, forceRefresh: false);
            var updatedRip = await sandbox.Database.GetGameByIdAsync(ripVs.GameId);
            Assert.NotNull(updatedRip);
            Assert.Equal(AchievementCaptureMode.SteamEmulator, updatedRip!.AchievementCaptureMode);
            Assert.Contains("双通道", updatedRip.AchievementChannelLabel, StringComparison.Ordinal);

            var ripUnlocks = await sandbox.Database.GetAchievementUnlocksAsync(ripVs.GameId);
            Assert.Contains(ripUnlocks, u => u.ApiName == "ReachLV10" && u.IsUnlocked);
        }
        finally
        {
            await service.StopMonitoringAsync();
        }
    }

    [Fact]
    public async Task SteamLocalCacheAchievementProvider_UnlaunchedSteamLocalGame_PreservesChannelRespectsIsolationAndDetectsFirstUnlock()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        // 1. Isolation check: allowHostSteamProbe=false with no overrides and default locator NEVER probes host Steam!
        Assert.Null(SteamLocalCacheAchievementProvider.ResolveSteamInstallPath(
            overrides: null,
            globalSteamInstallDirOverride: null,
            steamLocator: SteamClientLocator.Default,
            allowHostSteamProbe: false));

        // 2. Unlaunched SteamLocal game: Steam root has userdata/<uid> & schema bin, but NO UserGameStats_<uid>_<appId>.bin yet!
        string steamRoot = sandbox.CreateSubDirectory("steam");
        string statsDir = Directory.CreateDirectory(Path.Combine(steamRoot, "appcache", "stats")).FullName;
        Directory.CreateDirectory(Path.Combine(steamRoot, "userdata", "987654321"));
        string gameDir = sandbox.CreateSubDirectory("steam", "steamapps", "common", "FreshSteamGame");
        await File.WriteAllBytesAsync(Path.Combine(gameDir, "Fresh.exe"), new byte[1024]);

        byte[] schemaBin = BuildSchemaBinaryVdf(
            appId: 4115450,
            statBlockId: 1,
            achievements:
            [
                (0, "ACH_FIRST_LAUNCH", "初入江湖", "首次解锁测试", false, "first.jpg", "first_g.jpg"),
            ]);
        await File.WriteAllBytesAsync(Path.Combine(statsDir, "UserGameStatsSchema_4115450.bin"), schemaBin);

        var game = new GameRecord
        {
            GameId = SpawnId.NewUlid(),
            Title = "Fresh Steam Game",
            InstallDir = gameDir,
            ExecutableRelPath = "Fresh.exe",
            PlatformSource = PlatformSource.SteamLocal,
            AntiCheatTier = AntiCheatTier.Tier0,
            SteamAppId = 4115450,
            AchievementCaptureMode = AchievementCaptureMode.SteamLocalCache,
            AchievementChannelLabel = SteamLocalCacheAchievementProvider.ReadyChannelLabel,
        };
        await sandbox.Database.UpsertGameAsync(game);

        var envOverrides = CreateIsolatedOverrides(sandbox, steamRoot);
        var eventBus = new InMemorySpawnEventBus();
        var unlockDetected = new TaskCompletionSource<AchievementUnlockedNotification>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = eventBus.Subscribe<AchievementUnlockedNotification>((n, _) =>
        {
            if (n.GameId == game.GameId && n.Definition.ApiName == "ACH_FIRST_LAUNCH")
            {
                unlockDetected.TrySetResult(n);
            }

            return Task.CompletedTask;
        });

        using var http = new HttpClient(new DelegateHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        await using var service = BuildAchievementService(
            sandbox,
            eventBus,
            http,
            envOverrides,
            allowNetworkDownloads: false);

        // SyncGameSchemaAsync must preserve SteamLocalCache (NOT reset to None!) even when UserGameStats file does not exist yet.
        _ = await service.SyncGameSchemaAsync(game.GameId, forceRefresh: false);
        var syncedGame = await sandbox.Database.GetGameByIdAsync(game.GameId);
        Assert.NotNull(syncedGame);
        Assert.Equal(AchievementCaptureMode.SteamLocalCache, syncedGame!.AchievementCaptureMode);
        Assert.Equal(SteamLocalCacheAchievementProvider.ReadyChannelLabel, syncedGame.AchievementChannelLabel);

        // StartMonitoringAsync attaches a prospective watcher for UserGameStats_987654321_4115450.bin;
        // creating that file later immediately detects the first unlock without restarting SPAWN!
        await service.StartMonitoringAsync();
        try
        {
            string prospectiveFile = Path.Combine(statsDir, "UserGameStats_987654321_4115450.bin");
            await File.WriteAllBytesAsync(
                prospectiveFile,
                BuildUserStatsBinaryVdf(statBlockId: 1, dataMask: 0b01u, unlockTimesByBit: new Dictionary<int, int> { [0] = 1793358991 }));

            var notification = await unlockDetected.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(notification.Unlock.IsUnlocked);
            Assert.Equal(1793358991L, notification.Unlock.UnlockedUtc!.Value.ToUnixTimeSeconds());

            var finalSummary = await service.GetGameAchievementsAsync(game.GameId);
            Assert.Equal(1, finalSummary.UnlockedCount);
            Assert.Equal(1, finalSummary.TotalCount);
        }
        finally
        {
            await service.StopMonitoringAsync();
        }
    }

    [Fact]
    public async Task AchievementService_NonForcedIconSelfHeal_NeverOverwritesWithSmallerDegradedFallbackSchema()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        string steamRoot = sandbox.CreateSubDirectory("steam");
        string statsDir = Directory.CreateDirectory(Path.Combine(steamRoot, "appcache", "stats")).FullName;
        string gameDir = sandbox.CreateSubDirectory("steam", "steamapps", "common", "DegradedSchemaTest");
        await File.WriteAllBytesAsync(Path.Combine(gameDir, "Game.exe"), new byte[1024]);

        // Local bin has only 1 degraded entry (2 broken icon slots offline), while DB already holds 3 entries from SteamWebApi (6 broken slots).
        await File.WriteAllBytesAsync(
            Path.Combine(statsDir, "UserGameStatsSchema_4115450.bin"),
            BuildSchemaBinaryVdf(
                appId: 4115450,
                statBlockId: 1,
                achievements:
                [
                    (0, "ACH_001", "降级条目", "本地不完整描述", false, "degraded.jpg", "degraded_g.jpg"),
                ]));

        var game = new GameRecord
        {
            GameId = SpawnId.NewUlid(),
            Title = "Degraded Schema Test",
            InstallDir = gameDir,
            ExecutableRelPath = "Game.exe",
            PlatformSource = PlatformSource.SteamLocal,
            AntiCheatTier = AntiCheatTier.Tier0,
            SteamAppId = 4115450,
            AchievementCaptureMode = AchievementCaptureMode.SteamLocalCache,
            AchievementChannelLabel = SteamLocalCacheAchievementProvider.ReadyChannelLabel,
        };
        await sandbox.Database.UpsertGameAsync(game);

        string iconDir = sandbox.Paths.GetAchievementIconDirectory("Steam_4115450");
        string fallbackDir = Directory.CreateDirectory(Path.Combine(iconDir, "_fallback")).FullName;
        string fbColor = Path.Combine(fallbackDir, "default_color.png");
        string fbGray = Path.Combine(fallbackDir, "default_gray.png");
        await File.WriteAllBytesAsync(fbColor, AchievementIconProcessor.GenerateProceduralFallbackBadgePng(grayscale: false));
        await File.WriteAllBytesAsync(fbGray, AchievementIconProcessor.GenerateProceduralFallbackBadgePng(grayscale: true));

        await sandbox.Database.UpsertAchievementSchemaAsync(
            game.GameId,
            "Steam_4115450",
            AchievementSchemaSource.SteamWebApi,
            "schinese",
            [
                new AchievementDefinitionDto { ApiName = "ACH_001", DisplayName = "成就一", IconPath = fbColor, IconGrayPath = fbGray, SortOrder = 0 },
                new AchievementDefinitionDto { ApiName = "ACH_002", DisplayName = "成就二", IconPath = fbColor, IconGrayPath = fbGray, SortOrder = 1 },
                new AchievementDefinitionDto { ApiName = "ACH_003", DisplayName = "成就三", IconPath = fbColor, IconGrayPath = fbGray, SortOrder = 2 },
            ]);

        using var http = new HttpClient(new DelegateHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        await using var service = BuildAchievementService(
            sandbox,
            new InMemorySpawnEventBus(),
            http,
            CreateIsolatedOverrides(sandbox, steamRoot),
            allowNetworkDownloads: true,
            apiKey: "SYNTHETIC-TEST-KEY");

        var summary = await service.SyncGameSchemaAsync(game.GameId, forceRefresh: false);
        Assert.Equal(3, summary.TotalCount);
        Assert.Equal(AchievementSchemaSource.SteamWebApi, summary.SchemaSource);
        Assert.Equal("成就一", summary.Items[0].Definition.DisplayName);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static AchievementEnvironmentOverrides CreateIsolatedOverrides(TestSandbox sandbox, string steamRoot) =>
        new()
        {
            AppDataRoaming = sandbox.CreateSubDirectory("env", "AppDataRoaming"),
            LocalAppData = sandbox.CreateSubDirectory("env", "LocalAppData"),
            LocalLow = sandbox.CreateSubDirectory("env", "LocalLow"),
            PublicDocuments = sandbox.CreateSubDirectory("env", "PublicDocs"),
            UserDocuments = sandbox.CreateSubDirectory("env", "UserDocs"),
            ProgramData = sandbox.CreateSubDirectory("env", "ProgramData"),
            SteamInstallPath = steamRoot,
            RegistryRootKeyOverride = $@"Software\SpawnTestsIsolated_{Guid.NewGuid():N}",
        };

    private static AchievementService BuildAchievementService(
        TestSandbox sandbox,
        ISpawnEventBus eventBus,
        HttpClient httpClient,
        AchievementEnvironmentOverrides envOverrides,
        bool allowNetworkDownloads,
        string? apiKey = null)
    {
        var options = new AchievementModuleOptions
        {
            AllowNetworkDownloads = allowNetworkDownloads,
            EnableCommunitySpoilerRequests = false,
            EnableGogCometAutoStart = false,
            DebounceWindow = TimeSpan.FromMilliseconds(50),
            ActiveGamePollInterval = TimeSpan.FromMilliseconds(120),
            EnvironmentOverrides = envOverrides,
        };

        var cometDaemon = new GogCometLocalDaemon(sandbox.Paths);
        var nativeProvider = new NativeSaveAchievementProvider();
        var steamEmuProvider = new SteamEmulatorAchievementProvider();
        var gogProvider = new GogAchievementProvider(cometDaemon);
        var steamLocalProvider = new SteamLocalCacheAchievementProvider();
        var iconProcessor = new AchievementIconProcessor(sandbox.Paths);
        var schemaService = new AchievementSchemaService(
            new FixedSteamApiKeyProvider(apiKey),
            nativeProvider,
            iconProcessor,
            options,
            httpClient,
            database: sandbox.Database);
        var antiCheatGuard = new AntiCheatGuardService();
        var gbeActivator = new GbeForkActivatorService(sandbox.Paths, sandbox.Database, antiCheatGuard, options);

        return new AchievementService(
            sandbox.Paths,
            sandbox.Database,
            eventBus,
            new NoOpOverlayIpcClient(),
            [steamEmuProvider, nativeProvider, gogProvider, steamLocalProvider],
            nativeProvider,
            cometDaemon,
            schemaService,
            gbeActivator,
            options);
    }

    private static byte[] BuildSolidColorPng(SKColor color)
    {
        using var bmp = new SKBitmap(new SKImageInfo(32, 32, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(color);
        }

        using var img = SKImage.FromBitmap(bmp);
        using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static HttpResponseMessage BuildBinaryResponse(byte[] bytes, string mediaType)
    {
        var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        resp.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        return resp;
    }

    private static byte[] BuildSchemaBinaryVdf(
        int appId,
        int statBlockId,
        IReadOnlyList<(int Bit, string ApiName, string DisplayNameZh, string DescZh, bool IsHidden, string Icon, string IconGray)> achievements)
    {
        using var ms = new MemoryStream();
        void WriteCString(string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s);
            ms.Write(b);
            ms.WriteByte(0);
        }

        void BeginObj(string key) { ms.WriteByte(0x00); WriteCString(key); }
        void EndObj() => ms.WriteByte(0x08);
        void WriteStr(string key, string val) { ms.WriteByte(0x01); WriteCString(key); WriteCString(val); }
        void WriteInt(string key, int val)
        {
            ms.WriteByte(0x02);
            WriteCString(key);
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(buf, val);
            ms.Write(buf);
        }

        BeginObj(appId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        BeginObj("stats");
        BeginObj(statBlockId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        WriteInt("id", statBlockId);
        WriteStr("type", "ACHIEVEMENTS");
        BeginObj("bits");
        foreach (var ach in achievements)
        {
            BeginObj(ach.Bit.ToString(System.Globalization.CultureInfo.InvariantCulture));
            WriteInt("bit", ach.Bit);
            WriteStr("name", ach.ApiName);
            BeginObj("display");
            BeginObj("name"); WriteStr("schinese", ach.DisplayNameZh); EndObj();
            BeginObj("desc"); WriteStr("schinese", ach.DescZh); EndObj();
            WriteInt("hidden", ach.IsHidden ? 1 : 0);
            WriteStr("icon", ach.Icon);
            WriteStr("icon_gray", ach.IconGray);
            EndObj(); // display
            EndObj(); // bit
        }

        EndObj(); // bits
        EndObj(); // statBlock
        EndObj(); // stats
        EndObj(); // appId
        EndObj(); // root
        return ms.ToArray();
    }

    private static byte[] BuildUserStatsBinaryVdf(int statBlockId, uint dataMask, IReadOnlyDictionary<int, int> unlockTimesByBit)
    {
        using var ms = new MemoryStream();
        void WriteCString(string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s);
            ms.Write(b);
            ms.WriteByte(0);
        }

        void BeginObj(string key) { ms.WriteByte(0x00); WriteCString(key); }
        void EndObj() => ms.WriteByte(0x08);
        void WriteInt(string key, int val)
        {
            ms.WriteByte(0x02);
            WriteCString(key);
            Span<byte> buf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(buf, val);
            ms.Write(buf);
        }

        BeginObj("cache");
        BeginObj(statBlockId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        WriteInt("data", unchecked((int)dataMask));
        BeginObj("AchievementTimes");
        foreach (var (bit, ts) in unlockTimesByBit)
        {
            WriteInt(bit.ToString(System.Globalization.CultureInfo.InvariantCulture), ts);
        }

        EndObj(); // AchievementTimes
        EndObj(); // statBlock
        EndObj(); // cache
        EndObj(); // root
        return ms.ToArray();
    }

    private sealed class FixedSteamApiKeyProvider(string? key) : ISteamApiKeyProvider
    {
        public ValueTask<string?> GetApiKeyAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(key);

        public ValueTask<SteamApiKeyStatusDto> GetStatusAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new SteamApiKeyStatusDto(!string.IsNullOrWhiteSpace(key), "test", null));

        public ValueTask SaveCustomApiKeyAsync(string? apiKey, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class NoOpOverlayIpcClient : IOverlayIpcClient
    {
        public string PipeName => "spawn-test-noop-pipe";

        public Task<bool> SendToastAsync(OverlayToastRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<int> SendToastBatchAsync(IReadOnlyList<OverlayToastRequest> requests, CancellationToken cancellationToken = default) =>
            Task.FromResult(requests.Count);

        public Task<OverlayHeartbeatReply?> PingAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<OverlayHeartbeatReply?>(null);

        public Task<bool> RequestShutdownAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class AsyncDelegateHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
