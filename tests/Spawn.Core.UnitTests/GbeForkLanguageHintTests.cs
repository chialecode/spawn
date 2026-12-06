using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Modules.Achievement;
using Xunit;

namespace Spawn.Core.UnitTests;

/// <summary>
/// Offline synthetic-fixture tests for Issue #104:
/// non-destructive preservation of pre-existing <c>configs.user.ini</c> during offline achievement patch activation,
/// read-only language detection via <see cref="GameLanguageCatalog"/>, and D-37 player-friendly switch-language hints.
/// </summary>
public sealed class GbeForkLanguageHintTests
{
    // Mirrors Spawn.Architecture.GateTests.PlayerLanguageGateTests.BannedTerms plus INI/config file jargon.
    private static readonly string[] PlayerLanguageBannedTerms =
    [
        "快照", "安全点", "分支", "分叉", "回滚", "回溯", "载入到游戏", "主线", "实占", "去重", "增量块", "缺失块",
        "余温", "冷却窗口", "守卫", "围栏", "托管", "会话", "沙箱", "热键代理", "探测", "钉扎", "魔数", "哈希",
        "热备", "防撕裂", "血缘", "祖先", "无损还原", "有效游玩", "双通道",
        "SHA-256", "BLAKE3", "Tier", "gbe_fork", "Goldberg", "GSE", "DLL", "RUNE", "SPPK", "CAS ", "FastCDC", "DPAPI",
        "Ludusavi", "TrainerWorker", "OverlayHost", "spawn.db", "KILL_ON_JOB_CLOSE", "TOCTOU",
        "INI", "configs.user.ini", "steam_api",
    ];

    [Fact]
    public async Task ActivateAsync_NewlyCreatedConfigsUserIni_DefaultsToSchinese_AndDoesNotTriggerNonChineseHint()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        var (game, _, steamSettingsDir) = await CreateSyntheticTier0GameAsync(sandbox, "FreshNoConfigGame");
        using var guard = CreatePermissiveGuard();
        using var activator = CreateActivator(sandbox, guard);

        GbeForkActivationResult result = await activator.ActivateAsync(game, 48000, CreateSampleDefinitions());

        Assert.True(result.Succeeded, result.Message);
        Assert.Null(result.PreservedConfigLanguageCode);
        Assert.Null(result.PreservedConfigLanguageDisplayName);
        Assert.False(result.HasPreservedNonChineseConfig);

        string userIniPath = Path.Combine(steamSettingsDir, "configs.user.ini");
        Assert.True(File.Exists(userIniPath));
        string generated = await File.ReadAllTextAsync(userIniPath, Encoding.UTF8);
        Assert.Contains("language=schinese", generated, StringComparison.Ordinal);

        string playerBanner = result.FormatActivationStatusMessage(showTechnicalDetails: false);
        Assert.DoesNotContain("切换语言", playerBanner, StringComparison.Ordinal);
        AssertObeysPlayerLanguage(playerBanner);
    }

    [Theory]
    [InlineData("schinese", "schinese")]
    [InlineData("tchinese", "tchinese")]
    [InlineData("zh-CN", "schinese")]
    [InlineData("zh-TW", "tchinese")]
    [InlineData("Chinese (Traditional)", "tchinese")]
    public async Task ActivateAsync_ExistingChineseConfigsUserIni_PreservesBytesAndHasPreservedNonChineseConfigFalse(
        string rawLanguageValue,
        string expectedCanonicalCode)
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        var (game, dllPath, steamSettingsDir) = await CreateSyntheticTier0GameAsync(sandbox, $"ChineseConfig_{expectedCanonicalCode}");
        Directory.CreateDirectory(steamSettingsDir);
        string userIniPath = Path.Combine(steamSettingsDir, "configs.user.ini");

        string iniContent =
            "# Player custom config\r\n"
            + "[user::general]\r\n"
            + "account_name=ExistingPlayer\r\n"
            + "account_steamid=76561198000012345\r\n"
            + $"language={rawLanguageValue}\r\n";
        byte[] originalBytes = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(iniContent)];
        await File.WriteAllBytesAsync(userIniPath, originalBytes);

        byte[] originalDllBytes = await File.ReadAllBytesAsync(dllPath);
        string originalDllSha = Convert.ToHexStringLower(SHA256.HashData(originalDllBytes));

        using var guard = CreatePermissiveGuard();
        using var activator = CreateActivator(sandbox, guard);

        GbeForkActivationResult result = await activator.ActivateAsync(game, 48000, CreateSampleDefinitions());

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(expectedCanonicalCode, result.PreservedConfigLanguageCode);
        Assert.False(result.HasPreservedNonChineseConfig);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(userIniPath));

        // Restoring original DLL must also leave the user's pre-existing configs.user.ini completely untouched.
        GbeForkActivationResult restored = await activator.RestoreOriginalDllAsync(game);
        Assert.True(restored.Succeeded, restored.Message);
        Assert.Equal(originalDllSha, Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(dllPath))));
        Assert.True(File.Exists(userIniPath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(userIniPath));
    }

    [Theory]
    [InlineData("english", "english", "英语")]
    [InlineData("japanese", "japanese", "日语")]
    [InlineData("en-US", "english", "英语")]
    [InlineData("French", "french", "法语")]
    public async Task ActivateAsync_ExistingNonChineseConfigsUserIni_PreservesBytesExactlyAndReportsHint(
        string rawLanguageValue,
        string expectedCanonicalCode,
        string expectedDisplayName)
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        var (game, dllPath, steamSettingsDir) = await CreateSyntheticTier0GameAsync(sandbox, $"NonChinese_{expectedCanonicalCode}");
        Directory.CreateDirectory(steamSettingsDir);
        string userIniPath = Path.Combine(steamSettingsDir, "configs.user.ini");

        string iniContent =
            "; Original release config (must stay byte-for-byte untouched)\r\n"
            + "[user::general]\r\n"
            + "account_name=CODEX_User\r\n"
            + "account_steamid=76561198000099999\r\n"
            + $"language = {rawLanguageValue} # release default\r\n"
            + "\r\n"
            + "[user::saves]\r\n"
            + "saves_folder_name=Custom Saves\r\n";
        byte[] originalBytes = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(iniContent)];
        await File.WriteAllBytesAsync(userIniPath, originalBytes);

        byte[] originalDllBytes = await File.ReadAllBytesAsync(dllPath);
        string originalDllSha = Convert.ToHexStringLower(SHA256.HashData(originalDllBytes));

        using var guard = CreatePermissiveGuard();
        using var activator = CreateActivator(sandbox, guard);

        GbeForkActivationResult result = await activator.ActivateAsync(game, 48000, CreateSampleDefinitions());

        Assert.True(result.Succeeded, result.Message);
        Assert.True(result.HasPreservedNonChineseConfig);
        Assert.Equal(expectedCanonicalCode, result.PreservedConfigLanguageCode);
        Assert.Equal(expectedDisplayName, result.PreservedConfigLanguageDisplayName);

        // Hard guarantee: original configs.user.ini bytes are 100% untouched.
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(userIniPath));

        string playerBanner = result.FormatActivationStatusMessage(showTechnicalDetails: false);
        Assert.Contains(expectedDisplayName, playerBanner, StringComparison.Ordinal);
        Assert.Contains("切换语言", playerBanner, StringComparison.Ordinal);
        Assert.Contains("简体中文", playerBanner, StringComparison.Ordinal);
        Assert.Contains("一键切换", playerBanner, StringComparison.Ordinal);
        AssertObeysPlayerLanguage(playerBanner);

        // Restoring original DLL restores the DLL byte-exact AND never deletes/modifies the user's pre-existing configs.user.ini.
        GbeForkActivationResult restored = await activator.RestoreOriginalDllAsync(game);
        Assert.True(restored.Succeeded, restored.Message);
        Assert.Equal(originalDllSha, Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(dllPath))));
        Assert.True(File.Exists(userIniPath));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(userIniPath));
    }

    [Fact]
    public async Task ActivateAsync_AlreadyGbeDllWithExistingEnglishConfig_StillSurfacesPreservedNonChineseHint()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        var (game, dllPath, steamSettingsDir) = await CreateSyntheticTier0GameAsync(
            sandbox,
            "AlreadyGbeEnglishGame",
            seedAsAlreadyGbeDll: true);
        Directory.CreateDirectory(steamSettingsDir);
        string userIniPath = Path.Combine(steamSettingsDir, "configs.user.ini");
        byte[] originalBytes = Encoding.UTF8.GetBytes("[user::general]\naccount_name=Player\nlanguage=english\n");
        await File.WriteAllBytesAsync(userIniPath, originalBytes);

        using var guard = CreatePermissiveGuard();
        using var activator = CreateActivator(sandbox, guard);

        GbeForkActivationResult result = await activator.ActivateAsync(game, 48000, CreateSampleDefinitions());

        Assert.True(result.Succeeded, result.Message);
        Assert.Null(result.BackupDllPath);
        Assert.True(result.HasPreservedNonChineseConfig);
        Assert.Equal("english", result.PreservedConfigLanguageCode);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(userIniPath));
        Assert.True(File.Exists(dllPath));
    }

    [Fact]
    public async Task ActivateAsync_ExistingConfigsUserIniWithOnlyCommentedLanguage_PreservesBytesAndHasNoHint()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        var (game, _, steamSettingsDir) = await CreateSyntheticTier0GameAsync(sandbox, "CommentedLangOnlyGame");
        Directory.CreateDirectory(steamSettingsDir);
        string userIniPath = Path.Combine(steamSettingsDir, "configs.user.ini");
        byte[] originalBytes = Encoding.UTF8.GetBytes(
            "[user::general]\r\naccount_name=Player\r\n# language=english\r\n; language=japanese\r\n");
        await File.WriteAllBytesAsync(userIniPath, originalBytes);

        using var guard = CreatePermissiveGuard();
        using var activator = CreateActivator(sandbox, guard);

        GbeForkActivationResult result = await activator.ActivateAsync(game, 48000, CreateSampleDefinitions());

        Assert.True(result.Succeeded, result.Message);
        Assert.Null(result.PreservedConfigLanguageCode);
        Assert.False(result.HasPreservedNonChineseConfig);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(userIniPath));
    }

    [Fact]
    public async Task ParseAndReadPreservedUserConfigLanguageCode_HandlesSectionsCommentsQuotesAndEncodings()
    {
        // [user::general] wins over unrelated sections
        const string generalWinsOverOther = """
            [other]
            language=french

            [user::general] # comment
            language = "english" ; inline comment
            """;
        Assert.Equal("english", GbeForkActivatorService.ParseUserConfigLanguageCode(generalWinsOverOther));

        // [user::general] Chinese overrides unrelated non-Chinese section
        const string generalChineseWins = """
            [other]
            language=english

            [user::general]
            language=schinese
            """;
        Assert.Equal("schinese", GbeForkActivatorService.ParseUserConfigLanguageCode(generalChineseWins));

        // Commented-out or empty language keys are ignored -> null (no false-positive hint)
        const string commentedOnly = """
            [user::general]
            # language=english
            ; language=japanese
            language=
            """;
        Assert.Null(GbeForkActivatorService.ParseUserConfigLanguageCode(commentedOnly));

        // Leading UTF-8 BOM character (\uFEFF) in direct string input must not break first-line [user::general] header
        Assert.Equal(
            "english",
            GbeForkActivatorService.ParseUserConfigLanguageCode("\uFEFF[user::general]\nlanguage=english\n"));

        // Top-level fallback when no section header is present
        Assert.Equal("japanese", GbeForkActivatorService.ParseUserConfigLanguageCode("language='ja-JP' # fallback\n"));

        // UTF-16 LE BOM file read via TryReadPreservedUserConfigLanguageCode
        await using var sandbox = new TestSandbox();
        string utf16Path = Path.Combine(sandbox.RootDirectory, "configs.user.ini");
        byte[] utf16Payload =
        [
            .. Encoding.Unicode.GetPreamble(),
            .. Encoding.Unicode.GetBytes("[user::general]\r\nlanguage=japanese\r\n"),
        ];
        await File.WriteAllBytesAsync(utf16Path, utf16Payload);

        Assert.Equal("japanese", GbeForkActivatorService.TryReadPreservedUserConfigLanguageCode(utf16Path));
        Assert.Null(GbeForkActivatorService.TryReadPreservedUserConfigLanguageCode(Path.Combine(sandbox.RootDirectory, "missing.ini")));
    }

    [Fact]
    public void GbeForkActivationResult_BackwardCompatibilityAndStatusMessageFormatting_ObeyPlayerLanguageRules()
    {
        // Legacy callers using Ok/Fail/object initializer without new optional parameters stay 100% compatible.
        GbeForkActivationResult legacyOk = GbeForkActivationResult.Ok("已成功备份原始 DLL 并无损激活 gbe_fork 离线成就引擎。");
        Assert.True(legacyOk.Succeeded);
        Assert.Null(legacyOk.PreservedConfigLanguageCode);
        Assert.False(legacyOk.HasPreservedNonChineseConfig);

        GbeForkActivationResult legacyInit = new() { Succeeded = true, Message = "ok" };
        Assert.Null(legacyInit.PreservedConfigLanguageCode);
        Assert.False(legacyInit.HasPreservedNonChineseConfig);

        GbeForkActivationResult failResult = GbeForkActivationResult.Fail("未能确定该游戏的 Steam AppID。");
        Assert.False(failResult.Succeeded);
        Assert.False(failResult.HasPreservedNonChineseConfig);
        Assert.Equal("未能确定该游戏的 Steam AppID。", failResult.FormatActivationStatusMessage(showTechnicalDetails: false));

        // Default player message (no preserved non-Chinese config) must NOT leak technical jargon from service Message.
        string normalPlayerMessage = legacyOk.FormatActivationStatusMessage(showTechnicalDetails: false);
        Assert.Contains("离线成就补丁", normalPlayerMessage, StringComparison.Ordinal);
        AssertObeysPlayerLanguage(normalPlayerMessage);

        // Technical details mode keeps service technical message cleanly.
        string normalTechnicalMessage = legacyOk.FormatActivationStatusMessage(showTechnicalDetails: true);
        Assert.Contains("gbe_fork", normalTechnicalMessage, StringComparison.Ordinal);

        // Preserved non-Chinese config in player mode vs technical mode.
        GbeForkActivationResult englishPreserved = GbeForkActivationResult.Ok(
            "已成功备份原始 DLL 并无损激活 gbe_fork 离线成就引擎。",
            backupDllPath: "steam_api64.dll.spawn_vanilla_bak",
            originalSha256: "deadbeef",
            preservedConfigLanguageCode: "english");
        Assert.True(englishPreserved.HasPreservedNonChineseConfig);
        Assert.Equal("english", englishPreserved.PreservedConfigLanguageCode);
        Assert.Equal("英语", englishPreserved.PreservedConfigLanguageDisplayName);

        string hintPlayerMessage = englishPreserved.FormatActivationStatusMessage(showTechnicalDetails: false);
        Assert.Contains("离线成就补丁", hintPlayerMessage, StringComparison.Ordinal);
        Assert.Contains("英语", hintPlayerMessage, StringComparison.Ordinal);
        Assert.Contains("切换语言", hintPlayerMessage, StringComparison.Ordinal);
        Assert.Contains("简体中文", hintPlayerMessage, StringComparison.Ordinal);
        AssertObeysPlayerLanguage(hintPlayerMessage);

        string hintTechnicalMessage = englishPreserved.FormatActivationStatusMessage(showTechnicalDetails: true);
        Assert.Contains("configs.user.ini", hintTechnicalMessage, StringComparison.Ordinal);
        Assert.Contains("english", hintTechnicalMessage, StringComparison.Ordinal);
        Assert.Contains("切换语言", hintTechnicalMessage, StringComparison.Ordinal);
        Assert.Contains("游戏属性与启动设置…", hintTechnicalMessage, StringComparison.Ordinal);

        // Direct object initializer with unnormalized alias still computes HasPreservedNonChineseConfig accurately.
        GbeForkActivationResult directInitEnglish = new()
        {
            Succeeded = true,
            Message = "ok",
            PreservedConfigLanguageCode = "ja-JP",
        };
        Assert.True(directInitEnglish.HasPreservedNonChineseConfig);
        Assert.Equal("日语", directInitEnglish.PreservedConfigLanguageDisplayName);
        AssertObeysPlayerLanguage(directInitEnglish.FormatActivationStatusMessage(showTechnicalDetails: false));

        GbeForkActivationResult directInitChinese = new()
        {
            Succeeded = true,
            Message = "ok",
            PreservedConfigLanguageCode = "zh-CN",
        };
        Assert.False(directInitChinese.HasPreservedNonChineseConfig);

        // Quote-only raw value normalizes to null consistently for both HasPreservedNonChineseConfig and DisplayName.
        GbeForkActivationResult directInitQuotesOnly = new()
        {
            Succeeded = true,
            Message = "ok",
            PreservedConfigLanguageCode = "\"\"",
        };
        Assert.False(directInitQuotesOnly.HasPreservedNonChineseConfig);
        Assert.Null(directInitQuotesOnly.PreservedConfigLanguageDisplayName);
    }

    private static void AssertObeysPlayerLanguage(string message)
    {
        Assert.False(string.IsNullOrWhiteSpace(message));
        foreach (string banned in PlayerLanguageBannedTerms)
        {
            Assert.DoesNotContain(banned, message, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static async Task<(GameRecord Game, string DllPath, string SteamSettingsDir)> CreateSyntheticTier0GameAsync(
        TestSandbox sandbox,
        string folderName,
        bool seedAsAlreadyGbeDll = false)
    {
        string gameDir = sandbox.CreateSubDirectory("games", folderName);
        string dllPath = Path.Combine(gameDir, "steam_api64.dll");
        byte[] dllBytes = seedAsAlreadyGbeDll ? BuildSyntheticGbePe64DllBytes() : BuildSyntheticVendorPe64DllBytes();
        await File.WriteAllBytesAsync(dllPath, dllBytes);
        await File.WriteAllBytesAsync(Path.Combine(gameDir, "game.exe"), new byte[1024]);
        await File.WriteAllTextAsync(Path.Combine(gameDir, "steam_appid.txt"), "48000", Encoding.UTF8);

        var game = new GameRecord
        {
            GameId = SpawnId.NewUlid(),
            Title = folderName,
            InstallDir = gameDir,
            ExecutableRelPath = "game.exe",
            PlatformSource = PlatformSource.Steamrip,
            AntiCheatTier = AntiCheatTier.Tier0,
            SteamAppId = 48000,
            AchievementCaptureMode = AchievementCaptureMode.PendingGbeForkActivation,
        };
        await sandbox.Database.UpsertGameAsync(game);
        return (game, dllPath, Path.Combine(gameDir, "steam_settings"));
    }

    private static AntiCheatGuardService CreatePermissiveGuard() =>
        new(
            residualProcessProbe: static () => [],
            highRiskEnvironmentProbe: static () => new HighRiskEnvironmentReport([], []));

    private static GbeForkActivatorService CreateActivator(TestSandbox sandbox, IAntiCheatGuardService guard) =>
        new(
            sandbox.Paths,
            sandbox.Database,
            guard,
            new AchievementModuleOptions { AllowNetworkDownloads = false },
            binarySource: new SyntheticGbeForkBinarySource());

    private static IReadOnlyList<AchievementDefinitionDto> CreateSampleDefinitions() =>
    [
        new AchievementDefinitionDto
        {
            ApiName = "ACH_FIRST_STEP",
            DisplayName = "初出茅庐",
            Description = "完成第一章",
            SortOrder = 0,
        },
    ];

    private static byte[] BuildSyntheticVendorPe64DllBytes()
    {
        byte[] bytes = new byte[512];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x3C, 4), 0x80);
        bytes[0x80] = (byte)'P';
        bytes[0x81] = (byte)'E';
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0x84, 2), 0x8664);
        byte[] sig = "ORIGINAL_VENDOR_STEAM_API64_STUB_V1"u8.ToArray();
        Buffer.BlockCopy(sig, 0, bytes, 0x120, sig.Length);
        return bytes;
    }

    private static byte[] BuildSyntheticGbePe64DllBytes()
    {
        byte[] bytes = BuildSyntheticVendorPe64DllBytes();
        byte[] marker = "GSE Saves\0steam_settings\0SPAWN_SYNTHETIC_GBE\0"u8.ToArray();
        Buffer.BlockCopy(marker, 0, bytes, 0x100, marker.Length);
        return bytes;
    }

    private sealed class SyntheticGbeForkBinarySource : IGbeForkBinarySource
    {
        public Task<byte[]?> GetSteamApiDllAsync(bool is64Bit, CancellationToken cancellationToken = default) =>
            Task.FromResult<byte[]?>(BuildSyntheticGbePe64DllBytes());
    }
}
