using Spawn.Contracts;
using Spawn.Core;
using Xunit;

namespace Spawn.Core.UnitTests;

public sealed class SpawnDatabaseSteamSettingsTests
{
    [Fact]
    public async Task GlobalSteamSettings_DefaultsRoundTripClearAndPersistAcrossReopen()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        // Defaults on fresh database
        Assert.Null(await sandbox.Database.GetSteamInstallDirectoryOverrideAsync());
        Assert.Null(await sandbox.Database.GetSteamTargetAccountIdAsync());
        Assert.True(await sandbox.Database.GetSteamSuppressDuplicateAchievementToastAsync());

        // Set global values (verifying whitespace trimming on path)
        await sandbox.Database.SetSteamInstallDirectoryOverrideAsync("  D:\\Portable\\Steam  ");
        await sandbox.Database.SetSteamTargetAccountIdAsync(123456789u);
        await sandbox.Database.SetSteamSuppressDuplicateAchievementToastAsync(false);

        Assert.Equal(@"D:\Portable\Steam", await sandbox.Database.GetSteamInstallDirectoryOverrideAsync());
        Assert.Equal(123456789u, await sandbox.Database.GetSteamTargetAccountIdAsync());
        Assert.False(await sandbox.Database.GetSteamSuppressDuplicateAchievementToastAsync());

        // Verify persistence when reopening a fresh SpawnDatabase instance on the same temp SQLite file
        using (var reopened = new SpawnDatabase(sandbox.Paths))
        {
            await reopened.InitializeAsync();
            Assert.Equal(@"D:\Portable\Steam", await reopened.GetSteamInstallDirectoryOverrideAsync());
            Assert.Equal(123456789u, await reopened.GetSteamTargetAccountIdAsync());
            Assert.False(await reopened.GetSteamSuppressDuplicateAchievementToastAsync());

            // Clear override & account ID, re-enable duplicate toast suppression
            await reopened.SetSteamInstallDirectoryOverrideAsync("   ");
            await reopened.SetSteamTargetAccountIdAsync(0u);
            await reopened.SetSteamSuppressDuplicateAchievementToastAsync(true);
        }

        Assert.Null(await sandbox.Database.GetSteamInstallDirectoryOverrideAsync());
        Assert.Null(await sandbox.Database.GetSteamTargetAccountIdAsync());
        Assert.True(await sandbox.Database.GetSteamSuppressDuplicateAchievementToastAsync());

        // Malformed raw app_settings rows fail safe
        await sandbox.Database.SetSettingAsync(AppSettingKeys.SteamTargetAccountId, "not-a-uint");
        await sandbox.Database.SetSettingAsync(AppSettingKeys.SteamSuppressDuplicateAchievementToast, "not-a-bool");
        Assert.Null(await sandbox.Database.GetSteamTargetAccountIdAsync());
        Assert.True(await sandbox.Database.GetSteamSuppressDuplicateAchievementToastAsync());
    }

    [Fact]
    public async Task PerGameSteamLaunchSettings_RoundTripsIsolatesGamesAndUpdatesRegisteredShortcutAppId()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        string gameA = SpawnId.NewUlid();
        string gameB = SpawnId.NewUlid();

        // Defaults for unconfigured game
        GameSteamLaunchSettings defaultA = await sandbox.Database.GetGameSteamLaunchSettingsAsync(gameA);
        Assert.Equal(GameLaunchMode.Direct, defaultA.LaunchMode);
        Assert.False(defaultA.UseSteamAppIdAsShortcutName);
        Assert.Null(defaultA.RegisteredShortcutAppId);

        // Save Steam launch settings including signed negative int32 shortcut AppID (high bit 0x80000000 set)
        int signedShortcutAppId = unchecked((int)0x81234567u);
        var savedA = new GameSteamLaunchSettings
        {
            LaunchMode = GameLaunchMode.Steam,
            UseSteamAppIdAsShortcutName = true,
            RegisteredShortcutAppId = signedShortcutAppId,
        };
        await sandbox.Database.SaveGameSteamLaunchSettingsAsync(gameA, savedA);

        GameSteamLaunchSettings loadedA = await sandbox.Database.GetGameSteamLaunchSettingsAsync(gameA);
        Assert.Equal(GameLaunchMode.Steam, loadedA.LaunchMode);
        Assert.True(loadedA.UseSteamAppIdAsShortcutName);
        Assert.Equal(signedShortcutAppId, loadedA.RegisteredShortcutAppId);

        // Game B remains unaffected
        GameSteamLaunchSettings loadedB = await sandbox.Database.GetGameSteamLaunchSettingsAsync(gameB);
        Assert.Equal(GameLaunchMode.Direct, loadedB.LaunchMode);
        Assert.False(loadedB.UseSteamAppIdAsShortcutName);
        Assert.Null(loadedB.RegisteredShortcutAppId);

        // UpdateGameRegisteredShortcutAppIdAsync updates ONLY the shortcut AppID without clobbering other fields
        int updatedAppId = unchecked((int)0x89ABCDEFu);
        await sandbox.Database.UpdateGameRegisteredShortcutAppIdAsync(gameA, updatedAppId);
        GameSteamLaunchSettings afterUpdate = await sandbox.Database.GetGameSteamLaunchSettingsAsync(gameA);
        Assert.Equal(GameLaunchMode.Steam, afterUpdate.LaunchMode);
        Assert.True(afterUpdate.UseSteamAppIdAsShortcutName);
        Assert.Equal(updatedAppId, afterUpdate.RegisteredShortcutAppId);

        // Passing 0 or null clears RegisteredShortcutAppId cleanly
        await sandbox.Database.UpdateGameRegisteredShortcutAppIdAsync(gameA, 0);
        Assert.Null((await sandbox.Database.GetGameSteamLaunchSettingsAsync(gameA)).RegisteredShortcutAppId);

        // Resetting back to Direct defaults cleans underlying app_settings entries
        await sandbox.Database.SaveGameSteamLaunchSettingsAsync(gameA, new GameSteamLaunchSettings());
        GameSteamLaunchSettings resetA = await sandbox.Database.GetGameSteamLaunchSettingsAsync(gameA);
        Assert.Equal(GameLaunchMode.Direct, resetA.LaunchMode);
        Assert.False(resetA.UseSteamAppIdAsShortcutName);
        Assert.Null(resetA.RegisteredShortcutAppId);
        Assert.Null(await sandbox.Database.GetSettingAsync(AppSettingKeys.GetGameLaunchModeKey(gameA)));
        Assert.Null(await sandbox.Database.GetSettingAsync(AppSettingKeys.GetGameSteamUseAppIdNameKey(gameA)));
        Assert.Null(await sandbox.Database.GetSettingAsync(AppSettingKeys.GetGameSteamShortcutAppIdKey(gameA)));
    }

    [Fact]
    public async Task OfficialSteamLocalGames_DefaultToSteamLaunch_SupportPersistedDirectOverride_AndFallbackWhenAppIdMissing()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        var officialSteamGame = new GameRecord
        {
            GameId = SpawnId.NewUlid(),
            Title = "Official Steam Title",
            InstallDir = sandbox.CreateSubDirectory("games", "OfficialSteamTitle"),
            ExecutableRelPath = "game.exe",
            PlatformSource = PlatformSource.SteamLocal,
            SteamAppId = 4115450,
            AntiCheatTier = AntiCheatTier.Tier0,
        };
        var steamLocalMissingAppId = new GameRecord
        {
            GameId = SpawnId.NewUlid(),
            Title = "Steam Local Without AppId",
            InstallDir = sandbox.CreateSubDirectory("games", "SteamLocalNoAppId"),
            ExecutableRelPath = "game.exe",
            PlatformSource = PlatformSource.SteamLocal,
            SteamAppId = null,
            AntiCheatTier = AntiCheatTier.Tier0,
        };
        var steamripWithAppId = new GameRecord
        {
            GameId = SpawnId.NewUlid(),
            Title = "Steamrip Offline Game",
            InstallDir = sandbox.CreateSubDirectory("games", "SteamripOffline"),
            ExecutableRelPath = "game.exe",
            PlatformSource = PlatformSource.Steamrip,
            SteamAppId = 1546970,
            AntiCheatTier = AntiCheatTier.Tier0,
        };

        await sandbox.Database.UpsertGameAsync(officialSteamGame);
        await sandbox.Database.UpsertGameAsync(steamLocalMissingAppId);
        await sandbox.Database.UpsertGameAsync(steamripWithAppId);

        // 1. Existing official SteamLocal row with zero app_settings entries defaults to GameLaunchMode.Steam.
        Assert.Null(await sandbox.Database.GetSettingAsync(AppSettingKeys.GetGameLaunchModeKey(officialSteamGame.GameId)));
        Assert.Equal(GameLaunchMode.Steam, (await sandbox.Database.GetGameSteamLaunchSettingsAsync(officialSteamGame.GameId)).LaunchMode);
        Assert.Equal(GameLaunchMode.Steam, (await sandbox.Database.GetGameSteamLaunchSettingsAsync(officialSteamGame)).LaunchMode);

        // 2. SteamLocal without valid SteamAppId and non-Steam games still default to Direct.
        Assert.Equal(GameLaunchMode.Direct, (await sandbox.Database.GetGameSteamLaunchSettingsAsync(steamLocalMissingAppId.GameId)).LaunchMode);
        Assert.Equal(GameLaunchMode.Direct, (await sandbox.Database.GetGameSteamLaunchSettingsAsync(steamLocalMissingAppId)).LaunchMode);
        Assert.Equal(GameLaunchMode.Direct, (await sandbox.Database.GetGameSteamLaunchSettingsAsync(steamripWithAppId.GameId)).LaunchMode);
        Assert.Equal(GameLaunchMode.Direct, (await sandbox.Database.GetGameSteamLaunchSettingsAsync(steamripWithAppId)).LaunchMode);

        // 3. Explicit per-game Direct override on official SteamLocal persists "Direct" across DB reopen.
        await sandbox.Database.SaveGameSteamLaunchSettingsAsync(
            officialSteamGame.GameId,
            new GameSteamLaunchSettings { LaunchMode = GameLaunchMode.Direct });
        Assert.Equal("Direct", await sandbox.Database.GetSettingAsync(AppSettingKeys.GetGameLaunchModeKey(officialSteamGame.GameId)));

        using (var reopened = new SpawnDatabase(sandbox.Paths))
        {
            await reopened.InitializeAsync();
            Assert.Equal(GameLaunchMode.Direct, (await reopened.GetGameSteamLaunchSettingsAsync(officialSteamGame.GameId)).LaunchMode);
            Assert.Equal(GameLaunchMode.Direct, (await reopened.GetGameSteamLaunchSettingsAsync(officialSteamGame)).LaunchMode);

            // 4. Switching back to Steam clears the redundant override key and still resolves to Steam.
            await reopened.SaveGameSteamLaunchSettingsAsync(
                officialSteamGame,
                new GameSteamLaunchSettings { LaunchMode = GameLaunchMode.Steam });
            Assert.Null(await reopened.GetSettingAsync(AppSettingKeys.GetGameLaunchModeKey(officialSteamGame.GameId)));
            Assert.Equal(GameLaunchMode.Steam, (await reopened.GetGameSteamLaunchSettingsAsync(officialSteamGame.GameId)).LaunchMode);
        }

        // 5. Malformed or out-of-range raw launch_mode values fall back safely to the game's default mode.
        await sandbox.Database.SetSettingAsync(AppSettingKeys.GetGameLaunchModeKey(officialSteamGame.GameId), "99");
        await sandbox.Database.SetSettingAsync(AppSettingKeys.GetGameLaunchModeKey(steamripWithAppId.GameId), "99");
        Assert.Equal(GameLaunchMode.Steam, (await sandbox.Database.GetGameSteamLaunchSettingsAsync(officialSteamGame.GameId)).LaunchMode);
        Assert.Equal(GameLaunchMode.Direct, (await sandbox.Database.GetGameSteamLaunchSettingsAsync(steamripWithAppId.GameId)).LaunchMode);
    }
}
