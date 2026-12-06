using System.Text;
using System.Text.Json;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Modules.Launcher;
using Xunit;

namespace Spawn.Core.UnitTests;

/// <summary>
/// Offline synthetic-fixture tests for Issue #103:
/// - Universal game language inspection, format-preserving patching, atomic <c>.spawn_lang.bak</c> backup/restore
/// - UE4/5 depth-7 <c>gbe_fork</c> + companion config isolation/sync
/// - All offline Steam emulator formats, GOG <c>goggame-*.info</c> + <c>language_setup.exe</c>, read-only Steam ACF
/// - Hard safety fences (<c>Tier 1~3</c>, <c>steamapps\common</c>, active running game, path traversal)
/// - Engine-aware quick launch-argument presets, deduped token toggle, and <c>LaunchArguments</c> clear semantics
/// </summary>
public sealed class GameLanguageAndLaunchArgsTests
{
    [Fact]
    public async Task GbeFork_UnrealDepth7WithCompanions_PrioritizesPrimaryPreservesSteamIdAndRestoresByteExact()
    {
        await using var sandbox = new TestSandbox();
        string gameDir = sandbox.CreateSubDirectory("games", "SampleUnrealRpg");

        // Unreal project markers + depth-7 primary gbe_fork config
        string exeDir = Directory.CreateDirectory(Path.Combine(gameDir, "SampleRpg", "Binaries", "Win64")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(exeDir, "SampleRpg.exe"), [0x4D, 0x5A]);
        Directory.CreateDirectory(Path.Combine(gameDir, "SampleRpg", "Content", "Paks"));

        string primaryDllDir = Directory.CreateDirectory(
            Path.Combine(gameDir, "Engine", "Binaries", "ThirdParty", "Steamworks", "Steamv151", "Win64")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(primaryDllDir, "steam_api64.dll"), [0x4D, 0x5A]);
        string primarySettingsDir = Directory.CreateDirectory(Path.Combine(primaryDllDir, "steam_settings")).FullName;
        string primaryIniPath = Path.Combine(primarySettingsDir, "configs.user.ini");

        string originalPrimaryText =
            "; user profile header\r\n" +
            "[user::general]\r\n" +
            "account_name=PlayerOne\r\n" +
            "language=english\r\n" +
            "account_steamid=76561198000001234\r\n" +
            "\r\n" +
            "[user::saves]\r\n" +
            "local_save_path=./saves\r\n";
        byte[] originalPrimaryBytes = Encoding.UTF8.GetBytes(originalPrimaryText);
        await File.WriteAllBytesAsync(primaryIniPath, originalPrimaryBytes);

        // Companion depth-8 configs: Artbook + Soundtrack
        string artbookIni = Path.Combine(
            Directory.CreateDirectory(
                Path.Combine(gameDir, "Artbook", "Engine", "Binaries", "ThirdParty", "Steamworks", "Steamv151", "Win64", "steam_settings")).FullName,
            "configs.user.ini");
        string soundtrackIni = Path.Combine(
            Directory.CreateDirectory(
                Path.Combine(gameDir, "Soundtrack", "Engine", "Binaries", "ThirdParty", "Steamworks", "Steamv151", "Win64", "steam_settings")).FullName,
            "configs.user.ini");
        byte[] originalCompanionBytes = Encoding.UTF8.GetBytes(
            "[user::general]\r\naccount_name=PlayerOne\r\nlanguage=english\r\naccount_steamid=76561198000001234\r\n");
        await File.WriteAllBytesAsync(artbookIni, originalCompanionBytes);
        await File.WriteAllBytesAsync(soundtrackIni, originalCompanionBytes);

        var game = new GameRecord
        {
            GameId = "game-ue-depth7",
            Title = "Sample Unreal RPG",
            InstallDir = gameDir,
            ExecutableRelPath = @"SampleRpg\Binaries\Win64\SampleRpg.exe",
            PlatformSource = PlatformSource.Steamrip,
            AntiCheatTier = AntiCheatTier.Tier0,
        };

        var service = new GameLanguageService(new StubGameLibraryService(game), new StubGameLaunchService());

        // 1. Inspect: depth-7 main config prioritized; Artbook & Soundtrack listed as companions.
        GameLanguageInspectionResult inspection = await service.InspectAsync(game.GameId);
        Assert.Equal(GameEngineKind.Unreal, inspection.DetectedEngine);
        Assert.NotNull(inspection.PrimaryConfig);
        Assert.Equal(GameLanguageSourceKind.GbeFork, inspection.PrimaryConfig!.SourceKind);
        Assert.Equal(@"Engine\Binaries\ThirdParty\Steamworks\Steamv151\Win64\steam_settings\configs.user.ini", inspection.PrimaryConfig.RelativePath);
        Assert.Equal("english", inspection.PrimaryConfig.CurrentLanguageCode);
        Assert.Equal("英语", inspection.PrimaryConfig.CurrentLanguageDisplayName);
        Assert.False(inspection.PrimaryConfig.IsCompanion);
        Assert.True(inspection.CanModify);
        Assert.False(inspection.CanRestore);
        Assert.Equal(2, inspection.CompanionConfigs.Count);
        Assert.All(inspection.CompanionConfigs, c => Assert.True(c.IsCompanion));
        Assert.Contains(inspection.CompanionConfigs, c => c.CompanionLabel == "数字画集");
        Assert.Contains(inspection.CompanionConfigs, c => c.CompanionLabel == "原声音乐");

        // 2. Switch primary only (default includeCompanions: false).
        GameLanguageSwitchResult switchPrimary = await service.SwitchLanguageAsync(game.GameId, "schinese", includeCompanions: false);
        Assert.True(switchPrimary.Succeeded);
        Assert.Single(switchPrimary.UpdatedFiles);

        string patchedPrimary = await File.ReadAllTextAsync(primaryIniPath, Encoding.UTF8);
        Assert.Contains("language=schinese\r\n", patchedPrimary, StringComparison.Ordinal);
        Assert.Contains("account_steamid=76561198000001234\r\n", patchedPrimary, StringComparison.Ordinal);
        Assert.Contains("account_name=PlayerOne\r\n", patchedPrimary, StringComparison.Ordinal);
        Assert.Contains("; user profile header\r\n", patchedPrimary, StringComparison.Ordinal);
        Assert.Contains("local_save_path=./saves\r\n", patchedPrimary, StringComparison.Ordinal);

        // Companions untouched; original backup holds original english bytes.
        Assert.Equal(originalCompanionBytes, await File.ReadAllBytesAsync(artbookIni));
        Assert.Equal(originalCompanionBytes, await File.ReadAllBytesAsync(soundtrackIni));
        string primaryBak = GameLanguageConfigPatcher.GetBackupPath(primaryIniPath);
        Assert.True(File.Exists(primaryBak));
        Assert.Equal(originalPrimaryBytes, await File.ReadAllBytesAsync(primaryBak));

        // 3. Second switch (to japanese) WITH companions enabled: must NEVER overwrite existing primary .spawn_lang.bak!
        GameLanguageSwitchResult switchAll = await service.SwitchLanguageAsync(game.GameId, "japanese", includeCompanions: true);
        Assert.True(switchAll.Succeeded);
        Assert.Equal(3, switchAll.UpdatedFiles.Count);
        Assert.Equal(originalPrimaryBytes, await File.ReadAllBytesAsync(primaryBak));
        Assert.Contains("language=japanese", await File.ReadAllTextAsync(primaryIniPath, Encoding.UTF8), StringComparison.Ordinal);
        Assert.Contains("language=japanese", await File.ReadAllTextAsync(artbookIni, Encoding.UTF8), StringComparison.Ordinal);
        Assert.Contains("language=japanese", await File.ReadAllTextAsync(soundtrackIni, Encoding.UTF8), StringComparison.Ordinal);

        // 4. Restore returns primary and companions byte-for-byte to original and cleans all .spawn_lang.bak files.
        GameLanguageRestoreResult restored = await service.RestoreOriginalAsync(game.GameId, includeCompanions: true);
        Assert.True(restored.Succeeded);
        Assert.Equal(3, restored.RestoredFiles.Count);
        Assert.Equal(originalPrimaryBytes, await File.ReadAllBytesAsync(primaryIniPath));
        Assert.Equal(originalCompanionBytes, await File.ReadAllBytesAsync(artbookIni));
        Assert.Equal(originalCompanionBytes, await File.ReadAllBytesAsync(soundtrackIni));
        Assert.False(File.Exists(primaryBak));
        Assert.False(File.Exists(GameLanguageConfigPatcher.GetBackupPath(artbookIni)));
        Assert.False(File.Exists(GameLanguageConfigPatcher.GetBackupPath(soundtrackIni)));
    }

    [Fact]
    public async Task GbeFork_SupportedLanguagesMismatch_WarnsAndSupportsConfigsMainWithoutUserIni()
    {
        await using var sandbox = new TestSandbox();
        string gameDir = sandbox.CreateSubDirectory("games", "GbeSupportedListGame");
        string settingsDir = Directory.CreateDirectory(Path.Combine(gameDir, "steam_settings")).FullName;
        await File.WriteAllTextAsync(Path.Combine(settingsDir, "configs.main.ini"), "[main::general]\r\n", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(settingsDir, "supported_languages.txt"), "english\njapanese\n", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(gameDir, "ColdClientLoader.ini"), "[SteamClient]\r\nExe=Game.exe\r\n", Encoding.UTF8);

        var game = CreateStandaloneGame("game-gbe-supp", gameDir);
        var service = new GameLanguageService(new StubGameLibraryService(game), new StubGameLaunchService());

        var insp = await service.InspectAsync(game.GameId);
        Assert.NotNull(insp.PrimaryConfig);
        Assert.Equal(GameLanguageSourceKind.GbeFork, insp.PrimaryConfig!.SourceKind);
        Assert.Equal(["english", "japanese"], insp.PrimaryConfig.SupportedLanguageCodes);
        Assert.Null(insp.PrimaryConfig.CurrentLanguageCode);

        var switched = await service.SwitchLanguageAsync(game.GameId, "schinese");
        Assert.True(switched.Succeeded);
        Assert.NotEmpty(switched.Warnings);

        string userIni = Path.Combine(settingsDir, "configs.user.ini");
        Assert.True(File.Exists(userIni));
        Assert.Contains("[user::general]", await File.ReadAllTextAsync(userIni, Encoding.UTF8), StringComparison.Ordinal);
        Assert.Contains("language=schinese", await File.ReadAllTextAsync(userIni, Encoding.UTF8), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("force_language.txt", "english\n", "schinese\n")]
    [InlineData("language.txt", "english\r\n", "schinese\r\n")]
    public async Task GoldbergLegacy_PlainTextLanguageFile_ReadsPatchesAndRestores(
        string fileName,
        string initialText,
        string expectedPatched)
    {
        await using var sandbox = new TestSandbox();
        string gameDir = sandbox.CreateSubDirectory("games", $"Goldberg_{Path.GetFileNameWithoutExtension(fileName)}");
        string settingsDir = Directory.CreateDirectory(Path.Combine(gameDir, "steam_settings")).FullName;
        string filePath = Path.Combine(settingsDir, fileName);
        byte[] origBytes = Encoding.UTF8.GetBytes(initialText);
        await File.WriteAllBytesAsync(filePath, origBytes);

        var game = CreateStandaloneGame("game-goldberg", gameDir);
        var service = new GameLanguageService(new StubGameLibraryService(game), new StubGameLaunchService());

        var insp = await service.InspectAsync(game.GameId);
        Assert.Equal(GameLanguageSourceKind.GoldbergLegacy, insp.PrimaryConfig?.SourceKind);
        Assert.Equal("english", insp.CurrentLanguageCode);

        var res = await service.SwitchLanguageAsync(game.GameId, "schinese");
        Assert.True(res.Succeeded);
        Assert.Equal(expectedPatched, await File.ReadAllTextAsync(filePath, Encoding.UTF8));

        var restore = await service.RestoreOriginalAsync(game.GameId);
        Assert.True(restore.Succeeded);
        Assert.Equal(origBytes, await File.ReadAllBytesAsync(filePath));
    }

    [Theory]
    [InlineData("steam_emu.ini", "#Language=english")]
    [InlineData("codex.ini", ";Language=english")]
    [InlineData("rune.ini", "Language=english")]
    public async Task CodexRunePlaza_HandlesCommentedAndActiveLanguageLinesWithoutTouchingOtherKeys(
        string fileName,
        string languageLine)
    {
        await using var sandbox = new TestSandbox();
        string gameDir = sandbox.CreateSubDirectory("games", $"Codex_{Path.GetFileNameWithoutExtension(fileName)}");
        string filePath = Path.Combine(gameDir, fileName);

        string content =
            "### Emulator Config\r\n" +
            "[Settings]\r\n" +
            "AppId=123456\r\n" +
            "UserName=Player\r\n" +
            languageLine + "\r\n" +
            "Offline=1\r\n" +
            "\r\n" +
            "[DLC]\r\n" +
            "999001=Sample Expansion\r\n";
        byte[] origBytes = Encoding.UTF8.GetBytes(content);
        await File.WriteAllBytesAsync(filePath, origBytes);

        var game = CreateStandaloneGame("game-codex", gameDir);
        var service = new GameLanguageService(new StubGameLibraryService(game), new StubGameLaunchService());

        var insp = await service.InspectAsync(game.GameId);
        Assert.Equal(GameLanguageSourceKind.CodexRune, insp.PrimaryConfig?.SourceKind);

        var switched = await service.SwitchLanguageAsync(game.GameId, "schinese");
        Assert.True(switched.Succeeded);

        string updated = await File.ReadAllTextAsync(filePath, Encoding.UTF8);
        Assert.Contains("\r\nLanguage=schinese\r\n", updated, StringComparison.Ordinal);
        Assert.DoesNotContain("#Language=", updated, StringComparison.Ordinal);
        Assert.DoesNotContain(";Language=", updated, StringComparison.Ordinal);
        Assert.Contains("AppId=123456\r\n", updated, StringComparison.Ordinal);
        Assert.Contains("999001=Sample Expansion\r\n", updated, StringComparison.Ordinal);

        var restored = await service.RestoreOriginalAsync(game.GameId);
        Assert.True(restored.Succeeded);
        Assert.Equal(origBytes, await File.ReadAllBytesAsync(filePath));
    }

    [Theory]
    [InlineData("[TENOKE]", false)]
    [InlineData("[USER]", true)]
    public async Task Tenoke_StrictlyPreservesTomlDoubleQuotesAndEnforcesUtf8NoBom(
        string sectionHeader,
        bool startWithUtf8Bom)
    {
        await using var sandbox = new TestSandbox();
        string gameDir = sandbox.CreateSubDirectory("games", $"Tenoke_{sectionHeader.Trim('[', ']')}");
        string filePath = Path.Combine(gameDir, "tenoke.ini");

        string content =
            $"{sectionHeader}\n" +
            "id = 76561198000000001\n" +
            "name = \"Player\"\n" +
            "language = \"english\" # default text language\n";
        Encoding initialEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: startWithUtf8Bom);
        byte[] origBytes = [.. initialEncoding.GetPreamble(), .. Encoding.UTF8.GetBytes(content)];
        await File.WriteAllBytesAsync(filePath, origBytes);

        var game = CreateStandaloneGame("game-tenoke", gameDir);
        var service = new GameLanguageService(new StubGameLibraryService(game), new StubGameLaunchService());

        var insp = await service.InspectAsync(game.GameId);
        Assert.Equal(GameLanguageSourceKind.Tenoke, insp.PrimaryConfig?.SourceKind);
        Assert.Equal("english", insp.CurrentLanguageCode);

        var switched = await service.SwitchLanguageAsync(game.GameId, "schinese");
        Assert.True(switched.Succeeded);

        byte[] writtenBytes = await File.ReadAllBytesAsync(filePath);
        // Must NEVER have UTF-8 BOM (EF BB BF).
        Assert.False(writtenBytes.Length >= 3 && writtenBytes[0] == 0xEF && writtenBytes[1] == 0xBB && writtenBytes[2] == 0xBF);

        string updated = Encoding.UTF8.GetString(writtenBytes);
        Assert.Contains("language = \"schinese\" # default text language\n", updated, StringComparison.Ordinal);
        Assert.Contains("id = 76561198000000001\n", updated, StringComparison.Ordinal);

        // Restore returns exact original bytes (including BOM if it originally had one).
        var restored = await service.RestoreOriginalAsync(game.GameId);
        Assert.True(restored.Succeeded);
        Assert.Equal(origBytes, await File.ReadAllBytesAsync(filePath));
    }

    [Fact]
    public async Task Flt_Sse_OnlineFix_Ali213_GenericEmus_AllDetectPatchAndRestore()
    {
        var cases = new (string FileName, GameLanguageSourceKind ExpectedKind, string Content, string ExpectedLine)[]
        {
            ("flt.ini", GameLanguageSourceKind.FairLight, "AppId=4200\r\nLanguage=english\r\n", "Language=schinese"),
            ("SmartSteamEmu.ini", GameLanguageSourceKind.SmartSteamEmu, "[SmartSteamEmu]\r\nAppId = 4200\r\nLanguage = english\r\n", "Language = schinese"),
            ("OnlineFix.ini", GameLanguageSourceKind.OnlineFix, "[Main]\r\nRealAppId=1091500\r\nFakeAppId=480\r\n#Language=english\r\n", "Language=schinese"),
            ("ALI213.ini", GameLanguageSourceKind.Ali213, "[Settings]\r\nPlayerName = Player\r\nLanguage = english\r\n", "Language = schinese"),
            ("Valve.ini", GameLanguageSourceKind.Ali213, "[Settings]\r\nLanguage = english\r\n", "Language = schinese"),
            ("steam_api.ini", GameLanguageSourceKind.GenericSteamEmu, "[Settings]\r\nLanguage=english\r\n", "Language=schinese"),
            ("skidrow.ini", GameLanguageSourceKind.GenericSteamEmu, "[Game]\r\nLanguage=english\r\n", "Language=schinese"),
            ("hlm.ini", GameLanguageSourceKind.GenericSteamEmu, "[Settings]\r\nLanguage=english\r\n", "Language=schinese"),
            ("ds.ini", GameLanguageSourceKind.GenericSteamEmu, "[Settings]\r\nLanguage=english\r\n", "Language=schinese"),
            ("cream_api.ini", GameLanguageSourceKind.GenericSteamEmu, "[steam]\r\nappid = 12345\r\n;language = english\r\n", "language = schinese"),
        };

        await using var sandbox = new TestSandbox();
        foreach (var (fileName, expectedKind, content, expectedLine) in cases)
        {
            string dir = sandbox.CreateSubDirectory("games", $"Case_{fileName.Replace('.', '_')}");
            string filePath = Path.Combine(dir, fileName);
            byte[] origBytes = Encoding.UTF8.GetBytes(content);
            await File.WriteAllBytesAsync(filePath, origBytes);

            var game = CreateStandaloneGame($"game-{fileName}", dir);
            var service = new GameLanguageService(new StubGameLibraryService(game), new StubGameLaunchService());

            var insp = await service.InspectAsync(game.GameId);
            Assert.Equal(expectedKind, insp.PrimaryConfig?.SourceKind);

            var switched = await service.SwitchLanguageAsync(game.GameId, "schinese");
            Assert.True(switched.Succeeded, $"Failed switching {fileName}: {switched.Message}");
            string patched = await File.ReadAllTextAsync(filePath, Encoding.UTF8);
            Assert.Contains(expectedLine, patched, StringComparison.Ordinal);

            var restored = await service.RestoreOriginalAsync(game.GameId);
            Assert.True(restored.Succeeded, $"Failed restoring {fileName}: {restored.Message}");
            Assert.Equal(origBytes, await File.ReadAllBytesAsync(filePath));
        }
    }

    [Fact]
    public async Task ThreeDm_PreservesIetfLocaleFormatWhenOriginalUsesIetf()
    {
        await using var sandbox = new TestSandbox();
        string gameDir = sandbox.CreateSubDirectory("games", "ThreeDmIetf");
        string iniPath = Path.Combine(gameDir, "3DMGAME.ini");
        byte[] origBytes = Encoding.UTF8.GetBytes("[Settings]\r\nUserName=Player\r\nLanguage=zh-Hans-CN\r\n");
        await File.WriteAllBytesAsync(iniPath, origBytes);

        var game = CreateStandaloneGame("game-3dm-ietf", gameDir);
        var service = new GameLanguageService(new StubGameLibraryService(game), new StubGameLaunchService());

        var insp = await service.InspectAsync(game.GameId);
        Assert.Equal(GameLanguageSourceKind.ThreeDm, insp.PrimaryConfig?.SourceKind);
        Assert.Equal("schinese", insp.CurrentLanguageCode);

        var toTrad = await service.SwitchLanguageAsync(game.GameId, "tchinese");
        Assert.True(toTrad.Succeeded);
        Assert.Contains("Language=zh-Hant-TW\r\n", await File.ReadAllTextAsync(iniPath, Encoding.UTF8), StringComparison.Ordinal);

        var toEn = await service.SwitchLanguageAsync(game.GameId, "english");
        Assert.True(toEn.Succeeded);
        Assert.Contains("Language=en-US\r\n", await File.ReadAllTextAsync(iniPath, Encoding.UTF8), StringComparison.Ordinal);

        var restored = await service.RestoreOriginalAsync(game.GameId);
        Assert.True(restored.Succeeded);
        Assert.Equal(origBytes, await File.ReadAllBytesAsync(iniPath));
    }

    [Fact]
    public async Task GogOffline_PatchesInfoJsonPreservingPlayTasks_AndLaunchesLanguageSetupViaSafeDelegate()
    {
        await using var sandbox = new TestSandbox();
        string gameDir = sandbox.CreateSubDirectory("games", "GogSampleGame");
        string infoPath = Path.Combine(gameDir, "goggame-1724299977.info");
        string setupExePath = Path.Combine(gameDir, "language_setup.exe");

        string origJson = """
            {
              "buildId": "111222",
              "clientId": "999888",
              "gameId": "1724299977",
              "language": "English",
              "languages": [
                "en-US"
              ],
              "name": "Sample GOG Title",
              "playTasks": [
                {
                  "category": "game",
                  "isPrimary": true,
                  "path": "Game.exe",
                  "type": "FileTask"
                }
              ],
              "version": 1
            }
            """;
        byte[] origBytes = Encoding.UTF8.GetBytes(origJson);
        await File.WriteAllBytesAsync(infoPath, origBytes);
        await File.WriteAllBytesAsync(setupExePath, [0x4D, 0x5A]);

        string? launchedSetupPath = null;
        string? launchedWorkDir = null;
        var game = new GameRecord
        {
            GameId = "game-gog-1",
            Title = "Sample GOG Title",
            InstallDir = gameDir,
            ExecutableRelPath = "Game.exe",
            PlatformSource = PlatformSource.GogOffline,
            AntiCheatTier = AntiCheatTier.Tier0,
            GogGameId = "1724299977",
        };
        var service = new GameLanguageService(
            new StubGameLibraryService(game),
            new StubGameLaunchService(),
            gogSetupLauncher: (exe, cwd) =>
            {
                launchedSetupPath = exe;
                launchedWorkDir = cwd;
                return true;
            });

        var insp = await service.InspectAsync(game.GameId);
        Assert.Equal(GameLanguageSourceKind.GogOfflineInfo, insp.PrimaryConfig?.SourceKind);
        Assert.Equal("english", insp.CurrentLanguageCode);
        Assert.True(insp.HasGogLanguageSetup);
        Assert.True(insp.CanLaunchGogLanguageSetup);

        var switched = await service.SwitchLanguageAsync(game.GameId, "schinese");
        Assert.True(switched.Succeeded);

        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(infoPath, Encoding.UTF8)))
        {
            Assert.Equal("Chinese", doc.RootElement.GetProperty("language").GetString());
            Assert.Equal("zh-Hans", doc.RootElement.GetProperty("languages")[0].GetString());
            Assert.Equal("1724299977", doc.RootElement.GetProperty("gameId").GetString());
            Assert.Equal("Game.exe", doc.RootElement.GetProperty("playTasks")[0].GetProperty("path").GetString());
        }

        var launchSetup = await service.LaunchGogLanguageSetupAsync(game.GameId);
        Assert.True(launchSetup.Succeeded);
        Assert.Equal(setupExePath, launchedSetupPath);
        Assert.Equal(gameDir, launchedWorkDir);

        var restored = await service.RestoreOriginalAsync(game.GameId);
        Assert.True(restored.Succeeded);
        Assert.Equal(origBytes, await File.ReadAllBytesAsync(infoPath));
    }

    [Fact]
    public async Task SteamOfficialAcf_ParsesUserConfigLanguageReadOnly_AndRefusesWrite()
    {
        await using var sandbox = new TestSandbox();
        string steamAppsDir = sandbox.CreateSubDirectory("SteamLib", "steamapps");
        string gameDir = sandbox.CreateSubDirectory("SteamLib", "steamapps", "common", "OfficialGame");
        await File.WriteAllBytesAsync(Path.Combine(gameDir, "Game.exe"), [0x4D, 0x5A]);

        string acfPath = Path.Combine(steamAppsDir, "appmanifest_2161700.acf");
        string acfText = """
            "AppState"
            {
                "appid"         "2161700"
                "name"          "Official Sample Game"
                "installdir"    "OfficialGame"
                "buildid"       "99887766"
                "UserConfig"
                {
                    "language"  "schinese"
                }
            }
            """;
        byte[] origAcfBytes = Encoding.UTF8.GetBytes(acfText);
        await File.WriteAllBytesAsync(acfPath, origAcfBytes);

        // Direct parser check
        SteamAppManifestMetadata? parsed = GameDirectoryScanner.TryParseAppManifestText(acfText);
        Assert.NotNull(parsed);
        Assert.Equal("schinese", parsed!.Language);

        var game = new GameRecord
        {
            GameId = "game-steam-official",
            Title = "Official Sample Game",
            InstallDir = gameDir,
            ExecutableRelPath = "Game.exe",
            PlatformSource = PlatformSource.SteamLocal,
            AntiCheatTier = AntiCheatTier.Tier0,
            SteamAppId = 2161700,
        };
        var service = new GameLanguageService(new StubGameLibraryService(game), new StubGameLaunchService());

        var insp = await service.InspectAsync(game.GameId);
        Assert.True(insp.IsReadOnlySteamOfficial);
        Assert.False(insp.CanModify);
        Assert.False(insp.CanRestore);
        Assert.Equal(GameLanguageSourceKind.SteamOfficialAcf, insp.PrimaryConfig?.SourceKind);
        Assert.True(insp.PrimaryConfig?.IsReadOnly);
        Assert.Equal("schinese", insp.CurrentLanguageCode);
        Assert.Equal("简体中文", insp.CurrentLanguageDisplayName);

        var attemptSwitch = await service.SwitchLanguageAsync(game.GameId, "english");
        Assert.False(attemptSwitch.Succeeded);
        Assert.Equal(origAcfBytes, await File.ReadAllBytesAsync(acfPath));
    }

    [Theory]
    [InlineData(AntiCheatTier.Tier1)]
    [InlineData(AntiCheatTier.Tier2)]
    [InlineData(AntiCheatTier.Tier3)]
    public async Task SafetyFence_RefusesNonTier0GamesOnSwitchAndRestore(AntiCheatTier tier)
    {
        await using var sandbox = new TestSandbox();
        string gameDir = sandbox.CreateSubDirectory("games", $"Protected_{tier}");
        string iniPath = Path.Combine(gameDir, "steam_emu.ini");
        byte[] origBytes = Encoding.UTF8.GetBytes("[Settings]\r\nLanguage=english\r\n");
        await File.WriteAllBytesAsync(iniPath, origBytes);
        await File.WriteAllBytesAsync(GameLanguageConfigPatcher.GetBackupPath(iniPath), origBytes);

        var game = CreateStandaloneGame($"game-{tier}", gameDir) with { AntiCheatTier = tier };
        var service = new GameLanguageService(new StubGameLibraryService(game), new StubGameLaunchService());

        var insp = await service.InspectAsync(game.GameId);
        Assert.False(insp.CanModify);
        Assert.False(insp.CanRestore);
        Assert.False(string.IsNullOrWhiteSpace(insp.ModifyBlockedReason));

        Assert.False((await service.SwitchLanguageAsync(game.GameId, "schinese")).Succeeded);
        Assert.False((await service.RestoreOriginalAsync(game.GameId)).Succeeded);
        Assert.Equal(origBytes, await File.ReadAllBytesAsync(iniPath));
    }

    [Fact]
    public async Task SafetyFence_RefusesSteamAppsCommon_RunningGame_AndPathTraversal()
    {
        await using var sandbox = new TestSandbox();

        // 1. Standalone record pointing inside \steamapps\common\ must still be blocked.
        string steamCommonGameDir = sandbox.CreateSubDirectory("Steam", "steamapps", "common", "SneakyStandalone");
        string steamIni = Path.Combine(steamCommonGameDir, "steam_emu.ini");
        byte[] origBytes = Encoding.UTF8.GetBytes("[Settings]\r\nLanguage=english\r\n");
        await File.WriteAllBytesAsync(steamIni, origBytes);

        var sneakyGame = CreateStandaloneGame("game-sneaky-steam", steamCommonGameDir);
        var service1 = new GameLanguageService(new StubGameLibraryService(sneakyGame), new StubGameLaunchService());
        Assert.False((await service1.SwitchLanguageAsync(sneakyGame.GameId, "schinese")).Succeeded);
        Assert.Equal(origBytes, await File.ReadAllBytesAsync(steamIni));

        // 2. Running game must refuse switch, restore, and GOG setup launch.
        string runningDir = sandbox.CreateSubDirectory("games", "RunningGame");
        string runIni = Path.Combine(runningDir, "steam_emu.ini");
        await File.WriteAllBytesAsync(runIni, origBytes);
        await File.WriteAllBytesAsync(GameLanguageConfigPatcher.GetBackupPath(runIni), origBytes);
        await File.WriteAllBytesAsync(Path.Combine(runningDir, "language_setup.exe"), [0x4D, 0x5A]);

        var runningGame = CreateStandaloneGame("game-running", runningDir);
        var activeLaunch = new StubGameLaunchService(runningGame.GameId);
        var service2 = new GameLanguageService(new StubGameLibraryService(runningGame), activeLaunch);

        var insp = await service2.InspectAsync(runningGame.GameId);
        Assert.False(insp.CanModify);
        Assert.False(insp.CanRestore);
        Assert.False(insp.CanLaunchGogLanguageSetup);
        Assert.False((await service2.SwitchLanguageAsync(runningGame.GameId, "schinese")).Succeeded);
        Assert.False((await service2.RestoreOriginalAsync(runningGame.GameId)).Succeeded);
        Assert.False((await service2.LaunchGogLanguageSetupAsync(runningGame.GameId)).Succeeded);
        Assert.Equal(origBytes, await File.ReadAllBytesAsync(runIni));

        // 3. Path containment / traversal guard
        string siblingEvil = sandbox.CreateSubDirectory("games", "RunningGame_evil");
        Assert.False(GameLanguageService.ValidatePathStrictlyInsideInstallDir(runningDir, Path.Combine(runningDir, "..", "escape.ini")).Allowed);
        Assert.False(GameLanguageService.ValidatePathStrictlyInsideInstallDir(runningDir, Path.Combine(siblingEvil, "configs.user.ini")).Allowed);
        Assert.True(GameLanguageService.ValidatePathStrictlyInsideInstallDir(runningDir, runIni).Allowed);
    }

    [Fact]
    public async Task EnginePresets_ToggleLaunchArgumentToken_AndLibraryClearSemantics_WorkCleanly()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        // Engine detection: UE, Unity, Source, Unknown
        string ueDir = sandbox.CreateSubDirectory("eng", "UeGame");
        Directory.CreateDirectory(Path.Combine(ueDir, "Engine", "Binaries"));
        Directory.CreateDirectory(Path.Combine(ueDir, "MyProj", "Content"));
        Assert.Equal(GameEngineKind.Unreal, LaunchArgumentHelper.DetectEngineKind(ueDir));
        Assert.Contains(LaunchArgumentHelper.GetQuickLaunchPresets(GameEngineKind.Unreal), p => p.ArgumentToken == "-culture=zh-Hans");

        string unityDir = sandbox.CreateSubDirectory("eng", "UnityGame");
        string unityData = Directory.CreateDirectory(Path.Combine(unityDir, "Hero_Data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(unityData, "app.info"), "Studio\nHero\n", Encoding.UTF8);
        Assert.Equal(GameEngineKind.Unity, LaunchArgumentHelper.DetectEngineKind(unityDir));
        Assert.Contains(LaunchArgumentHelper.GetQuickLaunchPresets(GameEngineKind.Unity), p => p.ArgumentToken == "-screen-fullscreen 0");

        string sourceDir = sandbox.CreateSubDirectory("eng", "SourceGame");
        Directory.CreateDirectory(Path.Combine(sourceDir, "bin"));
        await File.WriteAllBytesAsync(Path.Combine(sourceDir, "bin", "tier0.dll"), [0x4D, 0x5A]);
        Assert.Equal(GameEngineKind.Source, LaunchArgumentHelper.DetectEngineKind(sourceDir));
        Assert.Contains(LaunchArgumentHelper.GetQuickLaunchPresets(GameEngineKind.Source), p => p.ArgumentToken == "-language schinese");

        string genericDir = sandbox.CreateSubDirectory("eng", "GenericGame");
        Assert.Equal(GameEngineKind.Unknown, LaunchArgumentHelper.DetectEngineKind(genericDir));

        // Pure deduped ToggleLaunchArgumentToken (single-word, multi-word, quoted user args, duplicates)
        string args = LaunchArgumentHelper.ToggleLaunchArgumentToken(string.Empty, "-dx11");
        Assert.Equal("-dx11", args);
        args = LaunchArgumentHelper.ToggleLaunchArgumentToken(args, "-screen-fullscreen 0");
        Assert.Equal("-dx11 -screen-fullscreen 0", args);
        Assert.True(LaunchArgumentHelper.ContainsLaunchArgumentToken(args, "-screen-fullscreen 0"));
        args = LaunchArgumentHelper.ToggleLaunchArgumentToken("-userdir=\"Custom Saves\" -DX11 -windowed -dx11", "-dx11");
        Assert.Equal("-userdir=\"Custom Saves\" -windowed", args);
        args = LaunchArgumentHelper.ToggleLaunchArgumentToken(args, "-windowed");
        Assert.Equal("-userdir=\"Custom Saves\"", args);

        // Unified LaunchArguments clear semantics in GameLibraryService
        using var guard = new AntiCheatGuardService();
        var extractor = new GameArtworkExtractor(sandbox.Paths);
        var scanner = new GameDirectoryScanner(guard, extractor, options: new GameScanOptions { AllowOnlineMetadataLookup = false });
        var bus = new InMemorySpawnEventBus();
        var library = new GameLibraryService(sandbox.Database, sandbox.Paths, scanner, bus);

        string gameDir = sandbox.CreateSubDirectory("games", "LaunchArgsClearGame");
        await File.WriteAllBytesAsync(Path.Combine(gameDir, "Game.exe"), new byte[4096]);
        GameRecord? imported = await library.ImportGameAsync(gameDir);
        Assert.NotNull(imported);

        // Set args
        GameRecord? withArgs = await library.UpdateGameMetadataAsync(
            imported!.GameId,
            new GameMetadataUpdate { LaunchArguments = "  -dx11 -windowed  " });
        Assert.Equal("-dx11 -windowed", withArgs?.LaunchArguments);

        // Partial update omitting LaunchArguments preserves existing value
        GameRecord? renamed = await library.UpdateGameMetadataAsync(
            imported.GameId,
            new GameMetadataUpdate { Title = "Renamed Game" });
        Assert.Equal("-dx11 -windowed", renamed?.LaunchArguments);

        // Passing empty/whitespace clears cleanly to null
        GameRecord? clearedByWhitespace = await library.UpdateGameMetadataAsync(
            imported.GameId,
            new GameMetadataUpdate { LaunchArguments = "   " });
        Assert.Null(clearedByWhitespace?.LaunchArguments);
        Assert.Null((await sandbox.Database.GetGameByIdAsync(imported.GameId))?.LaunchArguments);

        // Set again then clear via explicit ClearLaunchArguments = true
        _ = await library.UpdateGameMetadataAsync(
            imported.GameId,
            new GameMetadataUpdate { LaunchArguments = "-noborder" });
        GameRecord? clearedExplicit = await library.UpdateGameMetadataAsync(
            imported.GameId,
            new GameMetadataUpdate { ClearLaunchArguments = true });
        Assert.Null(clearedExplicit?.LaunchArguments);
        Assert.Null((await sandbox.Database.GetGameByIdAsync(imported.GameId))?.LaunchArguments);
    }

    [Fact]
    public async Task PlayerFacingCopy_ContainsZeroBannedD37Jargon()
    {
        await using var sandbox = new TestSandbox();
        string gameDir = sandbox.CreateSubDirectory("games", "JargonCheck");
        string settingsDir = Directory.CreateDirectory(Path.Combine(gameDir, "steam_settings")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(settingsDir, "configs.user.ini"),
            "[user::general]\r\nlanguage=english\r\n",
            Encoding.UTF8);

        var game = CreateStandaloneGame("game-jargon", gameDir);
        var service = new GameLanguageService(new StubGameLibraryService(game), new StubGameLaunchService());

        var insp = await service.InspectAsync(game.GameId);
        var switched = await service.SwitchLanguageAsync(game.GameId, "schinese");
        var restored = await service.RestoreOriginalAsync(game.GameId);

        var tier2Game = game with { GameId = "game-jargon-t2", AntiCheatTier = AntiCheatTier.Tier2 };
        var serviceT2 = new GameLanguageService(new StubGameLibraryService(tier2Game), new StubGameLaunchService());
        var inspT2 = await serviceT2.InspectAsync(tier2Game.GameId);

        var steamGame = game with { GameId = "game-jargon-steam", PlatformSource = PlatformSource.SteamLocal };
        var serviceSteam = new GameLanguageService(new StubGameLibraryService(steamGame), new StubGameLaunchService());
        var inspSteam = await serviceSteam.InspectAsync(steamGame.GameId);

        string[] bannedTerms =
        [
            "OverlayHost", "gbe_fork", "Goldberg", "RUNE", "INI", "TOML", "ACF", "JSON", "DLL",
            "Tier", "探测", "围栏", "回滚", "无损还原",
        ];

        var playerStrings = new List<string?>
        {
            insp.PrimaryConfig?.SourceDisplayName,
            insp.ModifyBlockedReason,
            switched.Message,
            restored.Message,
            inspT2.ModifyBlockedReason,
            inspSteam.ModifyBlockedReason,
        };
        foreach (GameEngineKind kind in Enum.GetValues<GameEngineKind>())
        {
            foreach (var preset in service.GetQuickLaunchPresets(kind))
            {
                playerStrings.Add(preset.DisplayLabel);
                playerStrings.Add(preset.Description);
            }
        }

        foreach (string? text in playerStrings)
        {
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            foreach (string term in bannedTerms)
            {
                Assert.DoesNotContain(term, text, StringComparison.Ordinal);
            }
        }
    }

    private static GameRecord CreateStandaloneGame(string gameId, string installDir) =>
        new()
        {
            GameId = gameId,
            Title = gameId,
            InstallDir = installDir,
            ExecutableRelPath = "Game.exe",
            PlatformSource = PlatformSource.Standalone,
            AntiCheatTier = AntiCheatTier.Tier0,
        };

    private sealed class StubGameLibraryService(params GameRecord[] games) : IGameLibraryService
    {
        private readonly Dictionary<string, GameRecord> _games = games.ToDictionary(g => g.GameId, StringComparer.OrdinalIgnoreCase);

        public Task<IReadOnlyList<GameRecord>> GetAllGamesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<GameRecord>>(_games.Values.ToArray());

        public Task<GameRecord?> GetGameByIdAsync(string gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_games.TryGetValue(gameId, out var g) ? g : null);

        public Task<GameRecord?> ImportGameAsync(string directoryOrExePath, CancellationToken cancellationToken = default) =>
            Task.FromResult<GameRecord?>(null);

        public Task<IReadOnlyList<GameRecord>> ScanLibraryDirectoryAsync(string rootDirectory, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<GameRecord>>([]);

        public Task<GameRecord?> RescanGameAsync(string gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult<GameRecord?>(null);

        public Task<GameRecord?> UpdateGameMetadataAsync(string gameId, GameMetadataUpdate update, CancellationToken cancellationToken = default) =>
            Task.FromResult<GameRecord?>(null);

        public Task<bool> RemoveGameAsync(string gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);
    }

    private sealed class StubGameLaunchService(string? runningGameId = null) : IGameLaunchService
    {
        private readonly Dictionary<string, ActiveGameSession> _sessions = string.IsNullOrWhiteSpace(runningGameId)
            ? new(StringComparer.OrdinalIgnoreCase)
            : new(StringComparer.OrdinalIgnoreCase)
            {
                [runningGameId] = new ActiveGameSession
                {
                    SessionId = "session-1",
                    GameId = runningGameId,
                    GameTitle = runningGameId,
                    InstallDir = ".",
                    AntiCheatTier = AntiCheatTier.Tier0,
                    State = PlaySessionActivityState.Active,
                    RootProcessId = 12345,
                    StartedUtc = DateTimeOffset.UtcNow,
                },
            };

        public IReadOnlyDictionary<string, ActiveGameSession> ActiveSessions => _sessions;
#pragma warning disable CS0067
        public event EventHandler<ActiveGameSessionChangedEvent>? SessionChanged;
#pragma warning restore CS0067

        public ActiveGameSession? GetActiveSession(string gameId) =>
            _sessions.TryGetValue(gameId, out var session) ? session : null;

        public Task<GameLaunchResult> LaunchGameAsync(string gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult(GameLaunchResult.Failure("STUB", "Stub"));

        public Task<bool> StopGameAsync(string gameId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public void RegisterTrustedOverlayWindow(nint windowHandle, int processId) { }
        public void UnregisterTrustedOverlayWindow(nint windowHandle) { }
    }
}
