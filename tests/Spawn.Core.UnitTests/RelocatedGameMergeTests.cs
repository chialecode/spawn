using System.Text;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Modules.Launcher;
using Xunit;

namespace Spawn.Core.UnitTests;

/// <summary>
/// #96: after the player moves a game folder the old record points at a folder that no longer exists, and a scan of
/// the new library imports the same game again as a fresh, history-free record. These tests cover recognising that
/// pair and folding the duplicate back into the original record without losing any history.
/// </summary>
public sealed class RelocatedGameMergeTests
{
    [Fact]
    public async Task MergeRelocatedDuplicate_FoldsReimportedCopyIntoMovedRecord_KeepingGameIdAndHistory()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();
        using var guard = new AntiCheatGuardService(residualProcessProbe: static () => []);
        var library = CreateLibrary(sandbox, guard);

        string origDir = sandbox.CreateSubDirectory("old_library", "Celeste");
        await WriteSteamGameAsync(origDir, "Celeste.exe", steamAppId: 504230);
        GameRecord? original = await library.ImportGameAsync(origDir);
        Assert.NotNull(original);
        string gameId = original!.GameId;
        await SeedPlaytimeAsync(sandbox, gameId, activeSec: 2400);
        await SeedTrainerAsync(sandbox, gameId);

        // The player moves the whole library, then scans the new location.
        string newLibrary = sandbox.CreateSubDirectory("new_library");
        string movedDir = Path.Combine(newLibrary, "Celeste");
        Directory.Move(origDir, movedDir);
        GameRecord? copy = await library.ImportGameAsync(movedDir);
        Assert.NotNull(copy);
        Assert.NotEqual(gameId, copy!.GameId);

        IReadOnlyList<GameRecord> all = await library.GetAllGamesAsync();
        GameRecord missing = all.Single(g => g.GameId == gameId);
        Assert.False(Directory.Exists(missing.InstallDir));
        GameRecord? match = RelocatedGameMatcher.FindRelocatedCopy(missing, all.Where(g => Directory.Exists(g.InstallDir)));
        Assert.Equal(copy.GameId, match?.GameId);

        GameRelocationMergeResult result = await library.MergeRelocatedDuplicateAsync(gameId, copy.GameId);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal(gameId, result.Game!.GameId);
        Assert.Equal(Path.TrimEndingDirectorySeparator(movedDir), result.Game.InstallDir, ignoreCase: true);
        Assert.Equal(2400, result.Game.TotalActiveSec);
        Assert.Null(await library.GetGameByIdAsync(copy.GameId));
        Assert.Single(await library.GetAllGamesAsync());
        Assert.Single(await sandbox.Database.GetPlaySessionsByGameAsync(gameId));
        Assert.Single(await sandbox.Database.GetTrainersByGameIdAsync(gameId));
        Assert.True(File.Exists(Path.Combine(movedDir, "Celeste.exe")), "Merging must never touch the game files.");
    }

    [Fact]
    public async Task MergeRelocatedDuplicate_RefusesUnsafePairs_AndLeavesBothRecordsUntouched()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();
        using var guard = new AntiCheatGuardService(residualProcessProbe: static () => []);
        var library = CreateLibrary(sandbox, guard);

        string goneDir = Path.Combine(sandbox.RootDirectory, "old_library", "Gone");
        var missing = new GameRecord
        {
            GameId = SpawnId.NewUlid(),
            Title = "Hollow Trail",
            InstallDir = goneDir,
            ExecutableRelPath = "HollowTrail.exe",
            SteamAppId = 111,
        };
        await sandbox.Database.UpsertGameAsync(missing);
        await SeedPlaytimeAsync(sandbox, missing.GameId, activeSec: 600);

        // 1. Same id on both sides.
        Assert.False((await library.MergeRelocatedDuplicateAsync(missing.GameId, missing.GameId)).Succeeded);

        // 2. A different game (store ids disagree) is never merged, even though its folder exists.
        string otherDir = sandbox.CreateSubDirectory("new_library", "Other");
        await File.WriteAllBytesAsync(Path.Combine(otherDir, "HollowTrail.exe"), new byte[4096]);
        GameRecord different = await SeedRecordAsync(sandbox, "Hollow Trail", otherDir, "HollowTrail.exe", steamAppId: 222);
        GameRelocationMergeResult differentResult = await library.MergeRelocatedDuplicateAsync(missing.GameId, different.GameId);
        Assert.False(differentResult.Succeeded);
        Assert.Contains("不是同一款游戏", differentResult.FailureReason, StringComparison.Ordinal);

        // 3. A copy that already has its own history is not silently dropped: finished play time, a session that never
        //    completed (still running or crashed, so no totals yet), or trainers.
        string playedDir = sandbox.CreateSubDirectory("new_library", "Played");
        await File.WriteAllBytesAsync(Path.Combine(playedDir, "HollowTrail.exe"), new byte[4096]);
        GameRecord played = await SeedRecordAsync(sandbox, "Hollow Trail", playedDir, "HollowTrail.exe", steamAppId: 111);
        await SeedPlaytimeAsync(sandbox, played.GameId, activeSec: 60);
        GameRelocationMergeResult playedResult = await library.MergeRelocatedDuplicateAsync(missing.GameId, played.GameId);
        Assert.False(playedResult.Succeeded);
        Assert.Contains("新位置那条", playedResult.FailureReason, StringComparison.Ordinal);
        Assert.Contains("游玩记录", playedResult.FailureReason, StringComparison.Ordinal);
        await sandbox.Database.DeleteGameAsync(played.GameId);

        GameRecord openSession = await SeedRecordAsync(sandbox, "Hollow Trail", playedDir, "HollowTrail.exe", steamAppId: 111);
        await sandbox.Database.InsertPlaySessionAsync(new PlaySessionRecord
        {
            SessionId = SpawnId.NewUlid(),
            GameId = openSession.GameId,
            StartedUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
        });
        GameRelocationMergeResult openSessionResult = await library.MergeRelocatedDuplicateAsync(missing.GameId, openSession.GameId);
        Assert.False(openSessionResult.Succeeded);
        Assert.Contains("游玩记录", openSessionResult.FailureReason, StringComparison.Ordinal);
        await sandbox.Database.DeleteGameAsync(openSession.GameId);

        GameRecord withTrainer = await SeedRecordAsync(sandbox, "Hollow Trail", playedDir, "HollowTrail.exe", steamAppId: 111);
        await SeedTrainerAsync(sandbox, withTrainer.GameId);
        GameRelocationMergeResult trainerResult = await library.MergeRelocatedDuplicateAsync(missing.GameId, withTrainer.GameId);
        Assert.False(trainerResult.Succeeded);
        Assert.Contains("修改器", trainerResult.FailureReason, StringComparison.Ordinal);
        await sandbox.Database.DeleteGameAsync(withTrainer.GameId);

        // 4. The new folder must still hold the game's executable.
        string emptyDir = sandbox.CreateSubDirectory("new_library", "Empty");
        GameRecord hollow = await SeedRecordAsync(sandbox, "Hollow Trail", emptyDir, "HollowTrail.exe", steamAppId: 111);
        GameRelocationMergeResult emptyResult = await library.MergeRelocatedDuplicateAsync(missing.GameId, hollow.GameId);
        Assert.False(emptyResult.Succeeded);
        Assert.Contains("主程序", emptyResult.FailureReason, StringComparison.Ordinal);

        // 5. Nothing to merge while the original folder is still there.
        string stillThereDir = sandbox.CreateSubDirectory("old_library", "StillThere");
        await File.WriteAllBytesAsync(Path.Combine(stillThereDir, "HollowTrail.exe"), new byte[4096]);
        GameRecord stillThere = await SeedRecordAsync(sandbox, "Hollow Trail", stillThereDir, "HollowTrail.exe", steamAppId: 111);
        string copyDir = sandbox.CreateSubDirectory("new_library", "Copy");
        await File.WriteAllBytesAsync(Path.Combine(copyDir, "HollowTrail.exe"), new byte[4096]);
        GameRecord copy = await SeedRecordAsync(sandbox, "Hollow Trail", copyDir, "HollowTrail.exe", steamAppId: 111);
        GameRelocationMergeResult stillThereResult = await library.MergeRelocatedDuplicateAsync(stillThere.GameId, copy.GameId);
        Assert.False(stillThereResult.Succeeded);
        Assert.Contains("还在", stillThereResult.FailureReason, StringComparison.Ordinal);

        // Every refused pair left all records (and the original's history) exactly as they were.
        GameRecord? reloaded = await library.GetGameByIdAsync(missing.GameId);
        Assert.NotNull(reloaded);
        Assert.Equal(goneDir, reloaded!.InstallDir);
        Assert.Equal(600, reloaded.TotalActiveSec);
        Assert.NotNull(await library.GetGameByIdAsync(different.GameId));
        Assert.NotNull(await library.GetGameByIdAsync(hollow.GameId));
        Assert.NotNull(await library.GetGameByIdAsync(stillThere.GameId));
        Assert.NotNull(await library.GetGameByIdAsync(copy.GameId));
    }

    [Fact]
    public async Task MergeRelocatedDuplicate_MovedPatchedGame_MergesAndKeepsPatchBackupWithOriginal()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();
        using var guard = new AntiCheatGuardService(residualProcessProbe: static () => []);
        var library = CreateLibrary(sandbox, guard);

        // The original had the offline achievement patch installed by SPAWN (backup row is keyed to its GameId).
        var original = new GameRecord
        {
            GameId = SpawnId.NewUlid(),
            Title = "Copper Valley",
            InstallDir = Path.Combine(sandbox.RootDirectory, "old_library", "Copper Valley"),
            ExecutableRelPath = "CopperValley.exe",
            SteamAppId = 2024,
            AchievementCaptureMode = AchievementCaptureMode.GbeForkActivated,
        };
        await sandbox.Database.UpsertGameAsync(original);
        await SeedPlaytimeAsync(sandbox, original.GameId, activeSec: 900);
        await sandbox.Database.SetEnablerStateAsync(original.GameId, hasEnablerDeployed: true, originalApiDllSha256: new string('d', 64), backupDllPath: "steam_api64.dll.spawn_vanilla_bak");

        // The patch files moved with the folder, so the re-imported copy also looks patched, but owns no backup row.
        string movedDir = sandbox.CreateSubDirectory("new_library", "Copper Valley");
        await WriteSteamGameAsync(movedDir, "CopperValley.exe", steamAppId: 2024);
        GameRecord copy = await SeedRecordAsync(sandbox, "Copper Valley", movedDir, "CopperValley.exe", steamAppId: 2024);
        await sandbox.Database.UpsertGameAsync(copy with { AchievementCaptureMode = AchievementCaptureMode.GbeForkActivated });

        GameRelocationMergeResult result = await library.MergeRelocatedDuplicateAsync(original.GameId, copy.GameId);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal(original.GameId, result.Game!.GameId);
        Assert.Equal(Path.TrimEndingDirectorySeparator(movedDir), result.Game.InstallDir, ignoreCase: true);
        Assert.Equal(900, result.Game.TotalActiveSec);
        Assert.NotNull(await sandbox.Database.GetEnablerBackupAsync(original.GameId));
        Assert.Null(await library.GetGameByIdAsync(copy.GameId));
    }

    [Fact]
    public void RelocatedGameMatcher_PrefersStoreIds_FallsBackToTitleAndExe_AndRejectsAmbiguousCopies()
    {
        GameRecord missing = Record("missing", "Night Harbor", @"D:\Old\NightHarbor", @"bin\NightHarbor.exe", steamAppId: 42);

        // Matching Steam AppIDs pair the records when the title or the executable also agrees (titles get re-cleaned
        // between scans, the executable rarely moves) ...
        Assert.True(RelocatedGameMatcher.IsSameGame(missing, Record("a", "Night Harbor GOTY", @"E:\New\NH", @"bin\NightHarbor.exe", steamAppId: 42)));
        Assert.True(RelocatedGameMatcher.IsSameGame(missing, Record("a2", "night harbor", @"E:\New\NH", "Launcher.exe", steamAppId: 42)));
        // ... but an id alone never does, and different ids never pair.
        Assert.False(RelocatedGameMatcher.IsSameGame(missing, Record("a3", "Harbor Lights", @"E:\New\HL", "Launcher.exe", steamAppId: 42)));
        Assert.False(RelocatedGameMatcher.IsSameGame(missing, Record("b", "Night Harbor", @"E:\New\NightHarbor", @"bin\NightHarbor.exe", steamAppId: 43)));

        // Spacewar's placeholder AppID 480 identifies nothing: two different games sharing it never pair, and the
        // same game still pairs through title + executable.
        GameRecord alpha = Record("alpha", "Alpha Quest", @"D:\Old\Collection\Alpha", "Alpha.exe", steamAppId: 480);
        Assert.False(RelocatedGameMatcher.IsSameGame(alpha, Record("beta", "Beta Racer", @"D:\Old\Collection\Beta", "Beta.exe", steamAppId: 480)));
        Assert.True(RelocatedGameMatcher.IsSameGame(alpha, Record("alpha-2", "Alpha Quest", @"E:\Alpha", "Alpha.exe", steamAppId: 480)));
        Assert.True(RelocatedGameMatcher.IsSameGame(alpha, Record("alpha-3", "Alpha Quest", @"E:\Alpha", "Alpha.exe", steamAppId: 7000)));

        // GOG id next, with the same title-or-executable cross-check.
        GameRecord gogMissing = Record("gog-missing", "Lantern", @"D:\Old\Lantern", "Lantern.exe", gogGameId: "1207");
        Assert.True(RelocatedGameMatcher.IsSameGame(gogMissing, Record("c", "Lantern (Deluxe)", @"E:\Lantern", "Lantern.exe", gogGameId: "1207")));
        Assert.False(RelocatedGameMatcher.IsSameGame(gogMissing, Record("c2", "Ember Tide", @"E:\Ember", "Ember.exe", gogGameId: "1207")));
        Assert.False(RelocatedGameMatcher.IsSameGame(gogMissing, Record("d", "Lantern", @"E:\Lantern", "Lantern.exe", gogGameId: "9999")));

        // Without shared store ids, title and the executable inside the folder must both match.
        GameRecord plain = Record("plain", "Quiet Fields", @"D:\Old\Quiet Fields", @".\Game\QuietFields.exe");
        Assert.True(RelocatedGameMatcher.IsSameGame(plain, Record("e", " quiet fields ", @"E:\Games\Quiet Fields", "game/QuietFields.exe")));
        Assert.False(RelocatedGameMatcher.IsSameGame(plain, Record("f", "Quiet Fields", @"E:\Games\Quiet Fields", "QuietFields.exe")));
        Assert.False(RelocatedGameMatcher.IsSameGame(plain, Record("g", "Quiet Fields 2", @"E:\Games\Quiet Fields 2", @"Game\QuietFields.exe")));

        // Exactly one copy is required; the record itself never counts as its own copy.
        GameRecord copy = Record("copy", "Night Harbor", @"E:\New\NightHarbor", @"bin\NightHarbor.exe", steamAppId: 42);
        Assert.Equal("copy", RelocatedGameMatcher.FindRelocatedCopy(missing, [missing, copy, plain])?.GameId);
        Assert.Null(RelocatedGameMatcher.FindRelocatedCopy(missing, [missing, plain]));
        Assert.Null(RelocatedGameMatcher.FindRelocatedCopy(
            missing,
            [copy, Record("copy-2", "Night Harbor", @"F:\Another\NightHarbor", @"bin\NightHarbor.exe", steamAppId: 42)]));
    }

    private static GameLibraryService CreateLibrary(TestSandbox sandbox, AntiCheatGuardService guard)
    {
        var scanner = new GameDirectoryScanner(
            guard,
            new GameArtworkExtractor(sandbox.Paths),
            options: new GameScanOptions { AllowOnlineMetadataLookup = false });
        return new GameLibraryService(sandbox.Database, sandbox.Paths, scanner, new InMemorySpawnEventBus());
    }

    private static async Task WriteSteamGameAsync(string dir, string exeName, int steamAppId)
    {
        await File.WriteAllBytesAsync(Path.Combine(dir, exeName), new byte[12288]);
        await File.WriteAllTextAsync(Path.Combine(dir, "steam_appid.txt"), $"{steamAppId}\n", Encoding.UTF8);
    }

    private static async Task<GameRecord> SeedRecordAsync(
        TestSandbox sandbox,
        string title,
        string installDir,
        string exeRelPath,
        int? steamAppId = null)
    {
        var record = Record(SpawnId.NewUlid(), title, installDir, exeRelPath, steamAppId);
        await sandbox.Database.UpsertGameAsync(record);
        return record;
    }

    private static GameRecord Record(
        string gameId,
        string title,
        string installDir,
        string exeRelPath,
        int? steamAppId = null,
        string? gogGameId = null) =>
        new()
        {
            GameId = gameId,
            Title = title,
            InstallDir = installDir,
            ExecutableRelPath = exeRelPath,
            SteamAppId = steamAppId,
            GogGameId = gogGameId,
        };

    private static Task SeedPlaytimeAsync(TestSandbox sandbox, string gameId, long activeSec)
    {
        var started = DateTimeOffset.UtcNow.AddHours(-1);
        return sandbox.Database.CompletePlaySessionAndAccumulateAsync(new PlaySessionRecord
        {
            SessionId = SpawnId.NewUlid(),
            GameId = gameId,
            StartedUtc = started,
            EndedUtc = started.AddSeconds(activeSec),
            ActiveSec = activeSec,
            ExitCode = 0,
        });
    }

    private static Task SeedTrainerAsync(TestSandbox sandbox, string gameId) =>
        sandbox.Database.UpsertTrainerAsync(new TrainerCatalogRecord
        {
            TrainerId = SpawnId.NewUlid(),
            GameId = gameId,
            Provider = TrainerProviderKind.LocalImport,
            DisplayName = "Synthetic Trainer",
            SandboxRelativePath = "synthetic/trainer.exe",
            FileSha256 = new string('c', 64),
            FileSize = 4096,
            ImportedAtUtc = DateTimeOffset.UtcNow,
        });
}
