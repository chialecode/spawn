using System.Text.Json.Serialization;

namespace Spawn.Contracts;

/// <summary>
/// Recognized game engine family used to surface curated quick launch-argument presets.
/// </summary>
public enum GameEngineKind
{
    Unknown = 0,
    Unreal = 1,
    Unity = 2,
    Source = 3,
}

/// <summary>
/// Source configuration format used to read or patch a game's text language.
/// </summary>
public enum GameLanguageSourceKind
{
    None = 0,
    GbeFork = 1,
    GoldbergLegacy = 2,
    CodexRune = 3,
    Tenoke = 4,
    FairLight = 5,
    SmartSteamEmu = 6,
    OnlineFix = 7,
    Ali213 = 8,
    ThreeDm = 9,
    GenericSteamEmu = 10,
    GogOfflineInfo = 11,
    SteamOfficialAcf = 12,
}

/// <summary>
/// Represents a selectable game language entry (canonical Steam language code + player-facing display label).
/// </summary>
public sealed record GameLanguageOption(
    string Code,
    string DisplayName,
    bool IsCustom = false);

/// <summary>
/// Curated engine-aware quick launch argument preset displayed as a clickable chip in Game Properties.
/// </summary>
public sealed record QuickLaunchArgumentPreset(
    string ArgumentToken,
    string DisplayLabel,
    string Description,
    GameEngineKind EngineKind = GameEngineKind.Unknown);

/// <summary>
/// A discovered language configuration file inside (or mapped read-only to) a game installation.
/// </summary>
public sealed record GameLanguageConfigTarget
{
    public required string ConfigFilePath { get; init; }
    public required string RelativePath { get; init; }
    public required GameLanguageSourceKind SourceKind { get; init; }
    public required string SourceDisplayName { get; init; }
    public required string SourceTechnicalName { get; init; }
    public string? CurrentLanguageCode { get; init; }
    public string? CurrentLanguageRawValue { get; init; }
    public string? CurrentLanguageDisplayName { get; init; }
    public bool IsCompanion { get; init; }
    public string? CompanionLabel { get; init; }
    public bool IsReadOnly { get; init; }
    public bool HasBackup { get; init; }
    public IReadOnlyList<string> SupportedLanguageCodes { get; init; } = [];
}

/// <summary>
/// Full language inspection report for a game, including detected engine, primary/companion targets,
/// GOG <c>language_setup.exe</c> availability, hard safety-fence eligibility, and quick launch presets.
/// </summary>
public sealed record GameLanguageInspectionResult
{
    public required string GameId { get; init; }
    public GameEngineKind DetectedEngine { get; init; } = GameEngineKind.Unknown;
    public GameLanguageConfigTarget? PrimaryConfig { get; init; }
    public IReadOnlyList<GameLanguageConfigTarget> CompanionConfigs { get; init; } = [];
    public string? GogLanguageSetupExePath { get; init; }
    public bool CanModify { get; init; }
    public bool CanRestore { get; init; }
    public bool CanLaunchGogLanguageSetup { get; init; }
    public bool IsReadOnlySteamOfficial { get; init; }
    public string? ModifyBlockedReason { get; init; }
    public string? ModifyBlockedTechnicalReason { get; init; }
    public IReadOnlyList<QuickLaunchArgumentPreset> QuickLaunchPresets { get; init; } = [];

    [JsonIgnore]
    public bool HasLanguageConfig => PrimaryConfig is not null;

    [JsonIgnore]
    public bool HasCompanionConfigs => CompanionConfigs.Count > 0;

    [JsonIgnore]
    public bool HasGogLanguageSetup => !string.IsNullOrWhiteSpace(GogLanguageSetupExePath);

    [JsonIgnore]
    public string? CurrentLanguageCode => PrimaryConfig?.CurrentLanguageCode;

    [JsonIgnore]
    public string? CurrentLanguageDisplayName => PrimaryConfig?.CurrentLanguageDisplayName;
}

/// <summary>
/// Result of applying a language change or launching the game's built-in GOG language setup tool.
/// </summary>
public sealed record GameLanguageSwitchResult
{
    public required bool Succeeded { get; init; }
    public required string Message { get; init; }
    public string? TechnicalDetail { get; init; }
    public string? AppliedLanguageCode { get; init; }
    public IReadOnlyList<string> UpdatedFiles { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public static GameLanguageSwitchResult Ok(
        string message,
        string appliedLanguageCode,
        IReadOnlyList<string> updatedFiles,
        IReadOnlyList<string>? warnings = null,
        string? technicalDetail = null) =>
        new()
        {
            Succeeded = true,
            Message = message,
            AppliedLanguageCode = appliedLanguageCode,
            UpdatedFiles = updatedFiles,
            Warnings = warnings ?? [],
            TechnicalDetail = technicalDetail,
        };

    public static GameLanguageSwitchResult Fail(string message, string? technicalDetail = null) =>
        new()
        {
            Succeeded = false,
            Message = message,
            TechnicalDetail = technicalDetail,
        };
}

/// <summary>
/// Result of atomically restoring original language configuration files from <c>.spawn_lang.bak</c> backups.
/// </summary>
public sealed record GameLanguageRestoreResult
{
    public required bool Succeeded { get; init; }
    public required string Message { get; init; }
    public string? TechnicalDetail { get; init; }
    public IReadOnlyList<string> RestoredFiles { get; init; } = [];

    public static GameLanguageRestoreResult Ok(
        string message,
        IReadOnlyList<string> restoredFiles,
        string? technicalDetail = null) =>
        new()
        {
            Succeeded = true,
            Message = message,
            RestoredFiles = restoredFiles,
            TechnicalDetail = technicalDetail,
        };

    public static GameLanguageRestoreResult Fail(string message, string? technicalDetail = null) =>
        new()
        {
            Succeeded = false,
            Message = message,
            TechnicalDetail = technicalDetail,
        };
}

/// <summary>
/// Canonical Steamworks language catalog and bidirectional normalization helpers (Steam / IETF / GOG).
/// </summary>
public static class GameLanguageCatalog
{
    public static IReadOnlyList<GameLanguageOption> StandardLanguages { get; } =
    [
        new("schinese", "简体中文"),
        new("tchinese", "繁體中文"),
        new("english", "英语"),
        new("japanese", "日语"),
        new("koreana", "韩语"),
        new("french", "法语"),
        new("german", "德语"),
        new("spanish", "西班牙语"),
        new("russian", "俄语"),
    ];

    private static readonly Dictionary<string, string> DisplayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["schinese"] = "简体中文",
        ["tchinese"] = "繁體中文",
        ["english"] = "英语",
        ["japanese"] = "日语",
        ["koreana"] = "韩语",
        ["french"] = "法语",
        ["german"] = "德语",
        ["spanish"] = "西班牙语",
        ["russian"] = "俄语",
        ["italian"] = "意大利语",
        ["portuguese"] = "葡萄牙语",
        ["brazilian"] = "葡萄牙语（巴西）",
        ["latam"] = "西班牙语（拉美）",
        ["polish"] = "波兰语",
        ["thai"] = "泰语",
        ["turkish"] = "土耳其语",
        ["ukrainian"] = "乌克兰语",
        ["vietnamese"] = "越南语",
        ["dutch"] = "荷兰语",
        ["czech"] = "捷克语",
        ["swedish"] = "瑞典语",
        ["hungarian"] = "匈牙利语",
        ["danish"] = "丹麦语",
        ["finnish"] = "芬兰语",
        ["norwegian"] = "挪威语",
        ["arabic"] = "阿拉伯语",
    };

    private static readonly Dictionary<string, string> AliasToSteamCode = new(StringComparer.OrdinalIgnoreCase)
    {
        ["schinese"] = "schinese",
        ["simplified chinese"] = "schinese",
        ["chinese (simplified)"] = "schinese",
        ["chinese simplified"] = "schinese",
        ["chinese"] = "schinese",
        ["chs"] = "schinese",
        ["zh-cn"] = "schinese",
        ["zh_cn"] = "schinese",
        ["zh-hans"] = "schinese",
        ["zh_hans"] = "schinese",
        ["zh-hans-cn"] = "schinese",
        ["zh_hans_cn"] = "schinese",
        ["zh-sg"] = "schinese",
        ["zh"] = "schinese",

        ["tchinese"] = "tchinese",
        ["traditional chinese"] = "tchinese",
        ["chinese (traditional)"] = "tchinese",
        ["chinese traditional"] = "tchinese",
        ["cht"] = "tchinese",
        ["zh-tw"] = "tchinese",
        ["zh_tw"] = "tchinese",
        ["zh-hk"] = "tchinese",
        ["zh_hk"] = "tchinese",
        ["zh-hant"] = "tchinese",
        ["zh_hant"] = "tchinese",
        ["zh-hant-tw"] = "tchinese",
        ["zh_hant_tw"] = "tchinese",
        ["zh-hant-hk"] = "tchinese",

        ["english"] = "english",
        ["en"] = "english",
        ["en-us"] = "english",
        ["en_us"] = "english",
        ["en-gb"] = "english",
        ["en_gb"] = "english",
        ["eng"] = "english",

        ["japanese"] = "japanese",
        ["ja"] = "japanese",
        ["ja-jp"] = "japanese",
        ["ja_jp"] = "japanese",
        ["jp"] = "japanese",
        ["jpn"] = "japanese",

        ["koreana"] = "koreana",
        ["korean"] = "koreana",
        ["ko"] = "koreana",
        ["ko-kr"] = "koreana",
        ["ko_kr"] = "koreana",
        ["kor"] = "koreana",

        ["french"] = "french",
        ["fr"] = "french",
        ["fr-fr"] = "french",
        ["fr_fr"] = "french",
        ["fra"] = "french",

        ["german"] = "german",
        ["de"] = "german",
        ["de-de"] = "german",
        ["de_de"] = "german",
        ["deu"] = "german",

        ["spanish"] = "spanish",
        ["es"] = "spanish",
        ["es-es"] = "spanish",
        ["es_es"] = "spanish",
        ["spa"] = "spanish",

        ["latam"] = "latam",
        ["es-419"] = "latam",
        ["es-mx"] = "latam",
        ["spanish (latin america)"] = "latam",

        ["russian"] = "russian",
        ["ru"] = "russian",
        ["ru-ru"] = "russian",
        ["ru_ru"] = "russian",
        ["rus"] = "russian",

        ["italian"] = "italian",
        ["it"] = "italian",
        ["it-it"] = "italian",
        ["it_it"] = "italian",

        ["portuguese"] = "portuguese",
        ["pt"] = "portuguese",
        ["pt-pt"] = "portuguese",
        ["pt_pt"] = "portuguese",

        ["brazilian"] = "brazilian",
        ["portuguese (brazil)"] = "brazilian",
        ["pt-br"] = "brazilian",
        ["pt_br"] = "brazilian",

        ["polish"] = "polish",
        ["pl"] = "polish",
        ["pl-pl"] = "polish",
        ["pl_pl"] = "polish",

        ["thai"] = "thai",
        ["th"] = "thai",
        ["th-th"] = "thai",

        ["turkish"] = "turkish",
        ["tr"] = "turkish",
        ["tr-tr"] = "turkish",

        ["ukrainian"] = "ukrainian",
        ["uk"] = "ukrainian",
        ["uk-ua"] = "ukrainian",

        ["vietnamese"] = "vietnamese",
        ["vi"] = "vietnamese",
        ["vi-vn"] = "vietnamese",
    };

    private static readonly Dictionary<string, (string GogName, string ShortIetf, string FullIetf, string GogTag)> LanguageMappings =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["schinese"] = ("Chinese", "zh-CN", "zh-Hans-CN", "zh-Hans"),
            ["tchinese"] = ("Chinese (Traditional)", "zh-TW", "zh-Hant-TW", "zh-Hant"),
            ["english"] = ("English", "en-US", "en-US", "en-US"),
            ["japanese"] = ("Japanese", "ja-JP", "ja-JP", "ja-JP"),
            ["koreana"] = ("Korean", "ko-KR", "ko-KR", "ko-KR"),
            ["french"] = ("French", "fr-FR", "fr-FR", "fr-FR"),
            ["german"] = ("German", "de-DE", "de-DE", "de-DE"),
            ["spanish"] = ("Spanish", "es-ES", "es-ES", "es-ES"),
            ["russian"] = ("Russian", "ru-RU", "ru-RU", "ru-RU"),
            ["italian"] = ("Italian", "it-IT", "it-IT", "it-IT"),
            ["portuguese"] = ("Portuguese", "pt-PT", "pt-PT", "pt-PT"),
            ["brazilian"] = ("Brazilian Portuguese", "pt-BR", "pt-BR", "pt-BR"),
            ["latam"] = ("Spanish (Latin America)", "es-419", "es-419", "es-419"),
            ["polish"] = ("Polish", "pl-PL", "pl-PL", "pl-PL"),
            ["thai"] = ("Thai", "th-TH", "th-TH", "th-TH"),
            ["turkish"] = ("Turkish", "tr-TR", "tr-TR", "tr-TR"),
            ["ukrainian"] = ("Ukrainian", "uk-UA", "uk-UA", "uk-UA"),
            ["vietnamese"] = ("Vietnamese", "vi-VN", "vi-VN", "vi-VN"),
        };

    /// <summary>
    /// Normalizes a raw language value (Steam code, GOG language name, or IETF culture tag) to its canonical
    /// Steamworks code when known, or returns the trimmed custom value for passthrough.
    /// </summary>
    public static string? NormalizeSteamLanguageCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string trimmed = raw.Trim().Trim('"', '\'');
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (AliasToSteamCode.TryGetValue(trimmed, out string? mapped))
        {
            return mapped;
        }

        return trimmed;
    }

    /// <summary>
    /// Returns the player-friendly Chinese label for a language code or falls back to the raw value.
    /// </summary>
    public static string GetDisplayName(string? languageCode)
    {
        string? normalized = NormalizeSteamLanguageCode(languageCode);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return "未知";
        }

        return DisplayNames.TryGetValue(normalized, out string? label)
            ? label
            : normalized;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="rawValue"/> looks like an IETF locale tag
    /// (such as <c>zh-Hans-CN</c>, <c>zh-CN</c>, <c>en-US</c>, or <c>ja_JP</c>).
    /// </summary>
    public static bool LooksLikeIetfTag(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return false;
        }

        string trimmed = rawValue.Trim().Trim('"', '\'');
        string[] parts = trimmed.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 2 or > 3)
        {
            return false;
        }

        if (parts[0].Length is < 2 or > 3 || !parts[0].All(char.IsAsciiLetter))
        {
            return false;
        }

        if (parts.Length == 2)
        {
            return parts[1].Length is 2 or 3 or 4 && parts[1].All(char.IsAsciiLetterOrDigit);
        }

        return parts[1].Length == 4
            && parts[1].All(char.IsAsciiLetter)
            && parts[2].Length is 2 or 3
            && parts[2].All(char.IsAsciiLetterOrDigit);
    }

    /// <summary>
    /// Converts a canonical Steam language code to an IETF locale tag matching the style of <paramref name="existingRawValue"/>
    /// (3-part <c>zh-Hans-CN</c> vs 2-part <c>zh-CN</c>, preserving separator <c>-</c> or <c>_</c>).
    /// </summary>
    public static string ToIetfTag(string steamCode, string? existingRawValue = null)
    {
        string canonical = NormalizeSteamLanguageCode(steamCode) ?? steamCode.Trim();
        bool preferThreePart = !string.IsNullOrWhiteSpace(existingRawValue)
            && existingRawValue.Trim().Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries).Length >= 3;
        bool useUnderscore = !string.IsNullOrWhiteSpace(existingRawValue)
            && existingRawValue.Contains('_', StringComparison.Ordinal)
            && !existingRawValue.Contains('-', StringComparison.Ordinal);

        string tag = LanguageMappings.TryGetValue(canonical, out var info)
            ? (preferThreePart ? info.FullIetf : info.ShortIetf)
            : canonical;

        return useUnderscore ? tag.Replace('-', '_') : tag;
    }

    /// <summary>
    /// Converts a canonical Steam language code to GOG <c>goggame-*.info</c> <c>language</c> and <c>languages[]</c> values.
    /// </summary>
    public static (string GogLanguageName, string GogLanguageTag) ToGogLanguageInfo(
        string steamCode,
        string? existingTagHint = null)
    {
        string canonical = NormalizeSteamLanguageCode(steamCode) ?? steamCode.Trim();
        if (!LanguageMappings.TryGetValue(canonical, out var info))
        {
            return (canonical, canonical);
        }

        string tag = info.GogTag;
        if (!string.IsNullOrWhiteSpace(existingTagHint))
        {
            string trimmedHint = existingTagHint.Trim();
            if (trimmedHint.Equals("zh-CN", StringComparison.OrdinalIgnoreCase)
                || trimmedHint.Equals("zh-TW", StringComparison.OrdinalIgnoreCase))
            {
                tag = info.ShortIetf;
            }
        }

        return (info.GogName, tag);
    }
}
