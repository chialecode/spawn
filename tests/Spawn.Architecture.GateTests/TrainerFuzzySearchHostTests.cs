using System.Diagnostics;
using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Host;
using Spawn.Host.ViewModels;
using Xunit;

namespace Spawn.Architecture.GateTests;

/// <summary>
/// Headless Host integration tests for Issue #118 verifying that <see cref="MainWindowViewModel"/>
/// trainer sidebar filtering supports Chinese Pinyin (full/initials/fuzzy), Arabic/Roman/Chinese numerals,
/// English acronyms via cached <c>trainer_title_map</c>, Steam AppId, bound trainer titles,
/// priority-preserving relevance ranking, and 500+ game scalability without GUI/network/audio.
/// </summary>
[Collection(WpfStaHeadlessCollection.Name)]
public sealed class TrainerFuzzySearchHostTests
{
    [Fact]
    public async Task TrainerSidebarSearch_ChinesePinyinAcronymsNumeralsAppIdAndPriority_WorkEndToEnd()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-trainer-search-host-{Guid.NewGuid():N}");
        string dataDir = Path.Combine(tempRoot, "data");
        Directory.CreateDirectory(dataDir);

        try
        {
            var paths = SpawnPaths.CreateIsolated(dataDir, workspaceRootHint: tempRoot);
            paths.EnsureDirectoriesExist();

            var services = new ServiceCollection();
            App.RegisterHostCoreAndModuleServices(services, paths);
            await using ServiceProvider sp = services.BuildServiceProvider();

            var db = sp.GetRequiredService<SpawnDatabase>();
            await db.InitializeAsync();

            static string CreateGameDir(string root, string folder, string exe)
            {
                string dir = Path.Combine(root, "games", folder);
                Directory.CreateDirectory(dir);
                File.WriteAllBytes(Path.Combine(dir, exe), [0x4D, 0x5A]);
                return dir;
            }

            (string Id, string Title, string English, int SteamAppId, string Folder, string Exe)[] seedGames =
            [
                ("g-p3r", "女神异闻录３ Reload", "Persona 3 Reload", 2161700, "P3R", "p3r.exe"),
                ("g-bmw", "黑神话：悟空", "Black Myth: Wukong", 2358720, "BMW", "b1.exe"),
                ("g-er", "艾尔登法环", "Elden Ring", 1245620, "ER", "eldenring.exe"),
                ("g-bg3", "博德之门 3", "Baldur's Gate 3", 1086940, "BG3", "bg3.exe"),
                ("g-vs", "吸血鬼幸存者", "Vampire Survivors", 1794680, "VS", "vs.exe"),
                ("g-w3", "巫师 3：狂猎", "The Witcher 3: Wild Hunt", 292030, "W3", "witcher3.exe"),
                ("g-cp", "赛博朋克 2077", "Cyberpunk 2077", 1091500, "CP2077", "cyberpunk.exe"),
                ("g-hsf", "黑森花", "Black Forest Flower", 999001, "HSF", "hsf.exe"),
            ];

            foreach (var g in seedGames)
            {
                await db.UpsertGameAsync(new GameRecord
                {
                    GameId = g.Id,
                    Title = g.Title,
                    SortTitle = g.Title,
                    InstallDir = CreateGameDir(tempRoot, g.Folder, g.Exe),
                    ExecutableRelPath = g.Exe,
                    PlatformSource = PlatformSource.SteamLocal,
                    SteamAppId = g.SteamAppId,
                    AntiCheatTier = AntiCheatTier.Tier0,
                });

                await db.UpsertTrainerTitleMapAsync(new TrainerTitleMapRecord
                {
                    GameId = g.Id,
                    EnglishTitle = g.English,
                    TitleSource = TrainerTitleSource.SteamAppDetails,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                });
            }

            // Bind a trainer to Elden Ring so we also verify bound-trainer priority & trainer name search.
            await db.UpsertTrainerAsync(new TrainerCatalogRecord
            {
                TrainerId = "trn-er-1",
                GameId = "g-er",
                Provider = TrainerProviderKind.FlingMain,
                DisplayName = "Elden Ring v1.16 Plus 34 Trainer",
                SandboxRelativePath = "g-er\\trn-er-1\\er_trainer.exe",
                FileSha256 = new string('a', 64),
                ParseMode = TrainerParseMode.Structured,
            });

            using var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            await mainVm.InitializeAsync();
            await mainVm.RefreshTrainerHubStateAsync();

            Assert.Equal(seedGames.Length, mainVm.TrainerSidebarGames.Count);

            // 1. Chinese Pinyin full, initials, and mixed numeral queries.
            AssertMatchesContain(mainVm, "nvshen", "g-p3r");
            AssertMatchesContain(mainVm, "nsywl", "g-p3r");
            AssertMatchesContain(mainVm, "nsywl3", "g-p3r");
            AssertMatchesContain(mainVm, "heishenhua", "g-bmw");
            AssertMatchesContain(mainVm, "hsh", "g-bmw");
            AssertMatchesContain(mainVm, "aierdeng", "g-er");
            AssertMatchesContain(mainVm, "aedfh", "g-er");
            AssertMatchesContain(mainVm, "bodezhimen3", "g-bg3");
            AssertMatchesContain(mainVm, "bdzm3", "g-bg3");
            AssertMatchesContain(mainVm, "bdzmIII", "g-bg3");
            AssertMatchesContain(mainVm, "xixuegui", "g-vs");
            AssertMatchesContain(mainVm, "xxgxcz", "g-vs");
            AssertMatchesContain(mainVm, "ws3", "g-w3");

            // 2. Fuzzy Mandarin Pinyin ranks strictly below exact Pinyin within the same priority group!
            mainVm.TrainerSidebarSearchText = "heisenhua";
            Assert.Equal(2, mainVm.TrainerSidebarGames.Count);
            Assert.Equal("g-hsf", mainVm.TrainerSidebarGames[0].GameId); // exact Pinyin "黑森花"
            Assert.Equal("g-bmw", mainVm.TrainerSidebarGames[1].GameId); // fuzzy Pinyin "黑神话：悟空"

            // 3. English acronyms via cached trainer_title_map.
            AssertMatchesSingle(mainVm, "P3R", "g-p3r");
            AssertMatchesSingle(mainVm, "BG3", "g-bg3");
            AssertMatchesSingle(mainVm, "CP2077", "g-cp");
            AssertMatchesContain(mainVm, "ER", "g-er");
            Assert.Equal("g-er", mainVm.TrainerSidebarGames[0].GameId);
            AssertMatchesSingle(mainVm, "TW3", "g-w3");

            // 4. Chinese sequel numerals & cross-field mixed query ("elden 环").
            AssertMatchesSingle(mainVm, "博德之门三", "g-bg3");
            AssertMatchesSingle(mainVm, "巫师三", "g-w3");
            AssertMatchesSingle(mainVm, "elden 环", "g-er");

            // 5. Steam AppId exact lookup, without false matches on single digit "3".
            AssertMatchesSingle(mainVm, "1245620", "g-er");
            AssertMatchesSingle(mainVm, "2358720", "g-bmw");
            mainVm.TrainerSidebarSearchText = "3";
            Assert.DoesNotContain(mainVm.TrainerSidebarGames, g => g.GameId == "g-bmw"); // AppId 2358720 has '3', title does not!
            Assert.Contains(mainVm.TrainerSidebarGames, g => g.GameId == "g-bg3");
            Assert.Contains(mainVm.TrainerSidebarGames, g => g.GameId == "g-p3r");

            // 6. Bound trainer display name search + priority preservation (Bound above Ready).
            AssertMatchesSingle(mainVm, "Plus 34", "g-er");
            mainVm.TrainerSidebarSearchText = "Steam";
            Assert.Equal("g-er", mainVm.TrainerSidebarGames[0].GameId); // HasBoundTrainer priority stays first!

            // 7. Unrelated & punctuation-only queries return empty; clearing restores full list.
            mainVm.TrainerSidebarSearchText = "不存在的xyz999";
            Assert.Empty(mainVm.TrainerSidebarGames);
            Assert.False(mainVm.HasFilteredTrainerSidebarGames);

            mainVm.TrainerSidebarSearchText = "!!!";
            Assert.Empty(mainVm.TrainerSidebarGames);

            mainVm.TrainerSidebarSearchText = "   ";
            Assert.Equal(seedGames.Length, mainVm.TrainerSidebarGames.Count);
            Assert.True(mainVm.HasFilteredTrainerSidebarGames);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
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
    public async Task TrainerSidebarSearch_500GamesScale_FiltersSmoothlyWithoutStalling()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-trainer-search-scale-{Guid.NewGuid():N}");
        string dataDir = Path.Combine(tempRoot, "data");
        Directory.CreateDirectory(dataDir);

        try
        {
            var paths = SpawnPaths.CreateIsolated(dataDir, workspaceRootHint: tempRoot);
            paths.EnsureDirectoriesExist();

            var services = new ServiceCollection();
            App.RegisterHostCoreAndModuleServices(services, paths);
            await using ServiceProvider sp = services.BuildServiceProvider();

            var db = sp.GetRequiredService<SpawnDatabase>();
            await db.InitializeAsync();

            string sharedDir = Path.Combine(tempRoot, "games", "Shared");
            Directory.CreateDirectory(sharedDir);
            File.WriteAllBytes(Path.Combine(sharedDir, "game.exe"), [0x4D, 0x5A]);

            for (int i = 0; i < 500; i++)
            {
                string title = i == 420 ? "女神异闻录３ Reload" : $"单机测试游戏 {i}";
                await db.UpsertGameAsync(new GameRecord
                {
                    GameId = $"scale-g-{i:D4}",
                    Title = title,
                    SortTitle = title,
                    InstallDir = sharedDir,
                    ExecutableRelPath = "game.exe",
                    PlatformSource = PlatformSource.Standalone,
                    AntiCheatTier = AntiCheatTier.Tier0,
                });
            }

            await db.UpsertTrainerTitleMapAsync(new TrainerTitleMapRecord
            {
                GameId = "scale-g-0420",
                EnglishTitle = "Persona 3 Reload",
                TitleSource = TrainerTitleSource.SteamAppDetails,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            });

            using var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            await mainVm.InitializeAsync();
            await mainVm.RefreshTrainerHubStateAsync();
            Assert.Equal(500, mainVm.TrainerSidebarGames.Count);

            // Warm up index cache once, then measure keystroke filtering latency across 500 games.
            mainVm.TrainerSidebarSearchText = "nsywl3";
            Assert.Single(mainVm.TrainerSidebarGames);
            Assert.Equal("scale-g-0420", mainVm.TrainerSidebarGames[0].GameId);

            var sw = Stopwatch.StartNew();
            mainVm.TrainerSidebarSearchText = "P3R";
            sw.Stop();

            Assert.Single(mainVm.TrainerSidebarGames);
            Assert.Equal("scale-g-0420", mainVm.TrainerSidebarGames[0].GameId);
            Assert.True(sw.Elapsed.TotalMilliseconds < 250.0, $"500-game sidebar filter took {sw.Elapsed.TotalMilliseconds:F2}ms.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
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

    private static void AssertMatchesContain(MainWindowViewModel vm, string query, string expectedGameId)
    {
        vm.TrainerSidebarSearchText = query;
        Assert.Contains(vm.TrainerSidebarGames, g => g.GameId == expectedGameId);
    }

    private static void AssertMatchesSingle(MainWindowViewModel vm, string query, string expectedGameId)
    {
        vm.TrainerSidebarSearchText = query;
        TrainerSidebarGameItemViewModel only = Assert.Single(vm.TrainerSidebarGames);
        Assert.Equal(expectedGameId, only.GameId);
    }
}
