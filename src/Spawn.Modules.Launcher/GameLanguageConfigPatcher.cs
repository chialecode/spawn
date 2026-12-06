using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Spawn.Contracts;

namespace Spawn.Modules.Launcher;

/// <summary>
/// Format-preserving reader, patcher, and atomic backup/restore engine for offline Steam emulator configs
/// and GOG <c>goggame-*.info</c> manifests.
/// Preserves comments, blank lines, unrelated keys (such as <c>account_steamid</c> and <c>AppId</c>),
/// encoding/BOM (enforcing UTF-8 without BOM + TOML quotes for TENOKE), and original CRLF/LF line endings.
/// </summary>
public static partial class GameLanguageConfigPatcher
{
    public const string BackupFileSuffix = ".spawn_lang.bak";

    private static readonly Encoding Utf8NoBomStrict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly Encoding Utf8WithBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
    private static readonly Encoding Utf16LeWithBom = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
    private static readonly Encoding Utf16BeWithBom = new UnicodeEncoding(bigEndian: true, byteOrderMark: true);

    private static readonly JsonSerializerOptions GogJsonWriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [GeneratedRegex(@"^\s*\[([^\]]+)\]\s*(?:[;#].*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex SectionHeaderRegex();

    [GeneratedRegex(@"^(?<indent>\s*)(?<comment>[#;]+\s*)?(?<key>[A-Za-z0-9_.\-]+)(?<eq>\s*=\s*)(?<rest>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex IniKeyValueRegex();

    private sealed record IniProfile(
        string[] PreferredSections,
        string KeyName,
        string DefaultEq,
        bool RequireTomlQuotes = false,
        bool ForceUtf8NoBom = false,
        bool AllowTopLevelFallback = false,
        bool PreserveIetfIfExisting = false);

    private readonly record struct DecodedText(string Text, Encoding Encoding, string DefaultNewLine);

    public static string GetBackupPath(string configFilePath) => configFilePath + BackupFileSuffix;

    /// <summary>
    /// Reads the currently active language raw value and normalized Steam code from a config file.
    /// </summary>
    public static (string? RawValue, string? NormalizedCode) ReadLanguage(string configFilePath, GameLanguageSourceKind sourceKind)
    {
        if (string.IsNullOrWhiteSpace(configFilePath) || !File.Exists(configFilePath))
        {
            return (null, null);
        }

        byte[] rawBytes = File.ReadAllBytes(configFilePath);
        return ReadLanguageFromBytes(rawBytes, Path.GetFileName(configFilePath), sourceKind);
    }

    /// <summary>
    /// Reads the currently active language raw value and normalized Steam code from raw file bytes.
    /// </summary>
    public static (string? RawValue, string? NormalizedCode) ReadLanguageFromBytes(
        byte[] rawBytes,
        string fileName,
        GameLanguageSourceKind sourceKind)
    {
        if (rawBytes.Length == 0)
        {
            return (null, null);
        }

        DecodedText decoded = DecodeBytes(rawBytes);

        if (sourceKind == GameLanguageSourceKind.SteamOfficialAcf)
        {
            var meta = GameDirectoryScanner.TryParseAppManifestText(decoded.Text);
            string? acfLang = meta?.Language;
            return (acfLang, GameLanguageCatalog.NormalizeSteamLanguageCode(acfLang));
        }

        if (sourceKind == GameLanguageSourceKind.GoldbergLegacy)
        {
            foreach (var (content, _) in SplitLinesPreservingEndings(decoded.Text))
            {
                string trimmed = content.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith(';'))
                {
                    continue;
                }

                return (trimmed, GameLanguageCatalog.NormalizeSteamLanguageCode(trimmed));
            }

            return (null, null);
        }

        if (sourceKind == GameLanguageSourceKind.GogOfflineInfo)
        {
            return ReadGogInfoLanguage(decoded.Text);
        }

        IniProfile? profile = GetIniProfile(sourceKind, fileName);
        if (profile is null)
        {
            return (null, null);
        }

        return ReadIniLanguage(decoded.Text, profile);
    }

    /// <summary>
    /// Reads <c>supported_languages.txt</c> beside a <c>steam_settings</c> config when present.
    /// </summary>
    public static IReadOnlyList<string> ReadSupportedLanguagesTxt(string steamSettingsDirectory)
    {
        string path = Path.Combine(steamSettingsDirectory, "supported_languages.txt");
        if (!File.Exists(path))
        {
            return [];
        }

        var codes = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string line in File.ReadLines(path, Encoding.UTF8))
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith(';'))
                {
                    continue;
                }

                string? normalized = GameLanguageCatalog.NormalizeSteamLanguageCode(trimmed);
                if (!string.IsNullOrWhiteSpace(normalized) && seen.Add(normalized))
                {
                    codes.Add(normalized);
                }
            }
        }
        catch
        {
            // Ignore unreadable optional list.
        }

        return codes;
    }

    /// <summary>
    /// Produces format-preserving patched bytes for the specified language config without modifying disk state.
    /// </summary>
    public static byte[] PatchBytes(
        byte[] originalBytes,
        string fileName,
        GameLanguageSourceKind sourceKind,
        string targetLanguageCode)
    {
        if (sourceKind is GameLanguageSourceKind.None or GameLanguageSourceKind.SteamOfficialAcf)
        {
            throw new InvalidOperationException($"Language source kind '{sourceKind}' is read-only and cannot be patched.");
        }

        string canonicalCode = GameLanguageCatalog.NormalizeSteamLanguageCode(targetLanguageCode)
            ?? throw new ArgumentException("Target language code cannot be empty.", nameof(targetLanguageCode));

        DecodedText decoded = originalBytes.Length > 0
            ? DecodeBytes(originalBytes)
            : new DecodedText(string.Empty, Utf8NoBom, Environment.NewLine);

        if (sourceKind == GameLanguageSourceKind.GoldbergLegacy)
        {
            string patchedTxt = PatchPlainTextLanguage(decoded.Text, canonicalCode, decoded.DefaultNewLine);
            return EncodeText(patchedTxt, decoded.Encoding);
        }

        if (sourceKind == GameLanguageSourceKind.GogOfflineInfo)
        {
            string patchedJson = PatchGogInfoJson(decoded.Text, canonicalCode, decoded.DefaultNewLine);
            return EncodeText(patchedJson, decoded.Encoding);
        }

        IniProfile profile = GetIniProfile(sourceKind, fileName)
            ?? throw new NotSupportedException($"Unsupported language config format: {sourceKind} ({fileName}).");

        string patchedIni = PatchIniContent(decoded.Text, profile, canonicalCode, decoded.DefaultNewLine);
        Encoding outputEncoding = profile.ForceUtf8NoBom ? Utf8NoBom : decoded.Encoding;
        return EncodeText(patchedIni, outputEncoding);
    }

    /// <summary>
    /// Atomically patches <paramref name="configFilePath"/> in place while creating a one-time
    /// <c>.spawn_lang.bak</c> backup on the first write (never overwriting an existing backup).
    /// </summary>
    public static void PatchFileAtomic(
        string configFilePath,
        GameLanguageSourceKind sourceKind,
        string targetLanguageCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configFilePath);

        string backupPath = GetBackupPath(configFilePath);
        bool originalExisted = File.Exists(configFilePath);
        byte[] originalBytes = originalExisted ? File.ReadAllBytes(configFilePath) : [];

        byte[] patchedBytes = PatchBytes(
            originalBytes,
            Path.GetFileName(configFilePath),
            sourceKind,
            targetLanguageCode);

        string? parentDir = Path.GetDirectoryName(configFilePath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        // Preserve original bytes once; NEVER overwrite an existing .spawn_lang.bak on subsequent switches.
        if (!File.Exists(backupPath))
        {
            WriteFileAtomic(backupPath, originalBytes, overwrite: false);
        }

        WriteFileAtomic(configFilePath, patchedBytes, overwrite: true);
    }

    /// <summary>
    /// Atomically restores <paramref name="configFilePath"/> from its <c>.spawn_lang.bak</c> backup
    /// and removes the backup file after successful replacement.
    /// </summary>
    public static bool RestoreFileAtomic(string configFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configFilePath);

        string backupPath = GetBackupPath(configFilePath);
        if (!File.Exists(backupPath))
        {
            return false;
        }

        byte[] backupBytes = File.ReadAllBytes(backupPath);
        WriteFileAtomic(configFilePath, backupBytes, overwrite: true);
        File.Delete(backupPath);
        return true;
    }

    private static void WriteFileAtomic(string destinationPath, byte[] bytes, bool overwrite)
    {
        string tempPath = $"{destinationPath}.{Guid.NewGuid():N}.spawn_tmp";
        try
        {
            using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.WriteThrough))
            {
                if (bytes.Length > 0)
                {
                    fs.Write(bytes, 0, bytes.Length);
                }

                fs.Flush(flushToDisk: true);
            }

            if (overwrite)
            {
                File.Move(tempPath, destinationPath, overwrite: true);
            }
            else
            {
                try
                {
                    File.Move(tempPath, destinationPath, overwrite: false);
                }
                catch (IOException) when (File.Exists(destinationPath))
                {
                    // Another writer created the original backup concurrently; keep the first backup intact.
                }
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort temp cleanup.
                }
            }
        }
    }

    private static IniProfile? GetIniProfile(GameLanguageSourceKind sourceKind, string fileName) =>
        sourceKind switch
        {
            GameLanguageSourceKind.GbeFork => new IniProfile(
                PreferredSections: ["user::general"],
                KeyName: "language",
                DefaultEq: "="),
            GameLanguageSourceKind.CodexRune => new IniProfile(
                PreferredSections: ["Settings"],
                KeyName: "Language",
                DefaultEq: "=",
                AllowTopLevelFallback: true),
            GameLanguageSourceKind.Tenoke => new IniProfile(
                PreferredSections: ["TENOKE", "USER"],
                KeyName: "language",
                DefaultEq: " = ",
                RequireTomlQuotes: true,
                ForceUtf8NoBom: true),
            GameLanguageSourceKind.FairLight => new IniProfile(
                PreferredSections: ["Settings"],
                KeyName: "Language",
                DefaultEq: "=",
                AllowTopLevelFallback: true),
            GameLanguageSourceKind.SmartSteamEmu => new IniProfile(
                PreferredSections: ["SmartSteamEmu"],
                KeyName: "Language",
                DefaultEq: " = "),
            GameLanguageSourceKind.OnlineFix => new IniProfile(
                PreferredSections: ["Main"],
                KeyName: "Language",
                DefaultEq: "="),
            GameLanguageSourceKind.Ali213 => new IniProfile(
                PreferredSections: ["Settings"],
                KeyName: "Language",
                DefaultEq: " = "),
            GameLanguageSourceKind.ThreeDm => new IniProfile(
                PreferredSections: ["Settings", "Language"],
                KeyName: "Language",
                DefaultEq: "=",
                AllowTopLevelFallback: true,
                PreserveIetfIfExisting: true),
            GameLanguageSourceKind.GenericSteamEmu => fileName.Equals("cream_api.ini", StringComparison.OrdinalIgnoreCase)
                ? new IniProfile(
                    PreferredSections: ["steam"],
                    KeyName: "language",
                    DefaultEq: " = ")
                : new IniProfile(
                    PreferredSections: ["Settings", "Steam", "Game"],
                    KeyName: "Language",
                    DefaultEq: "=",
                    AllowTopLevelFallback: true),
            _ => null,
        };

    private static (string? RawValue, string? NormalizedCode) ReadIniLanguage(string text, IniProfile profile)
    {
        var lines = SplitLinesPreservingEndings(text);
        string? currentSection = null;
        string? preferredMatch = null;
        string? fallbackMatch = null;

        foreach (var (content, _) in lines)
        {
            var secMatch = SectionHeaderRegex().Match(content);
            if (secMatch.Success)
            {
                currentSection = secMatch.Groups[1].Value.Trim();
                continue;
            }

            var kvMatch = IniKeyValueRegex().Match(content);
            if (!kvMatch.Success
                || kvMatch.Groups["comment"].Success
                || !string.Equals(kvMatch.Groups["key"].Value, profile.KeyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            (string rawVal, _) = ExtractValueAndTrailingComment(kvMatch.Groups["rest"].Value, profile.RequireTomlQuotes);
            if (string.IsNullOrWhiteSpace(rawVal))
            {
                continue;
            }

            bool inPreferred = currentSection is not null
                && profile.PreferredSections.Any(s => string.Equals(s, currentSection, StringComparison.OrdinalIgnoreCase));

            if (inPreferred)
            {
                preferredMatch = rawVal;
                break;
            }

            if (profile.AllowTopLevelFallback && currentSection is null)
            {
                fallbackMatch ??= rawVal;
            }
            else if (fallbackMatch is null)
            {
                fallbackMatch = rawVal;
            }
        }

        string? chosen = preferredMatch ?? fallbackMatch;
        return (chosen, GameLanguageCatalog.NormalizeSteamLanguageCode(chosen));
    }

    private static string PatchIniContent(
        string text,
        IniProfile profile,
        string canonicalCode,
        string defaultNewLine)
    {
        var lines = SplitLinesPreservingEndings(text);

        // Scan sections and locate active or commented candidate lines.
        int activePreferredIdx = -1;
        int commentedPreferredIdx = -1;
        int activeFallbackIdx = -1;
        int commentedFallbackIdx = -1;
        int activeAnySectionIdx = -1;
        int commentedAnySectionIdx = -1;
        int firstPreferredSectionHeaderIdx = -1;
        int firstPreferredSectionLastContentIdx = -1;
        bool hasAnySectionHeader = false;

        string? currentSection = null;
        bool insideTrackedPreferredSection = false;

        for (int i = 0; i < lines.Count; i++)
        {
            string content = lines[i].Content;
            var secMatch = SectionHeaderRegex().Match(content);
            if (secMatch.Success)
            {
                hasAnySectionHeader = true;
                currentSection = secMatch.Groups[1].Value.Trim();

                if (firstPreferredSectionHeaderIdx < 0
                    && profile.PreferredSections.Any(s => string.Equals(s, currentSection, StringComparison.OrdinalIgnoreCase)))
                {
                    firstPreferredSectionHeaderIdx = i;
                    firstPreferredSectionLastContentIdx = i;
                    insideTrackedPreferredSection = true;
                }
                else
                {
                    insideTrackedPreferredSection = false;
                }

                continue;
            }

            if (insideTrackedPreferredSection && !string.IsNullOrWhiteSpace(content))
            {
                firstPreferredSectionLastContentIdx = i;
            }

            var kvMatch = IniKeyValueRegex().Match(content);
            if (!kvMatch.Success
                || !string.Equals(kvMatch.Groups["key"].Value, profile.KeyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool isCommented = kvMatch.Groups["comment"].Success;
            bool inPreferred = currentSection is not null
                && profile.PreferredSections.Any(s => string.Equals(s, currentSection, StringComparison.OrdinalIgnoreCase));

            if (inPreferred)
            {
                if (!isCommented && activePreferredIdx < 0)
                {
                    activePreferredIdx = i;
                }
                else if (isCommented && commentedPreferredIdx < 0)
                {
                    commentedPreferredIdx = i;
                }
            }
            else if (profile.AllowTopLevelFallback && currentSection is null)
            {
                if (!isCommented && activeFallbackIdx < 0)
                {
                    activeFallbackIdx = i;
                }
                else if (isCommented && commentedFallbackIdx < 0)
                {
                    commentedFallbackIdx = i;
                }
            }
            else if (currentSection is not null)
            {
                if (!isCommented && activeAnySectionIdx < 0)
                {
                    activeAnySectionIdx = i;
                }
                else if (isCommented && commentedAnySectionIdx < 0)
                {
                    commentedAnySectionIdx = i;
                }
            }
        }

        int targetLineIdx = activePreferredIdx >= 0
            ? activePreferredIdx
            : commentedPreferredIdx >= 0
                ? commentedPreferredIdx
                : activeFallbackIdx >= 0
                    ? activeFallbackIdx
                    : commentedFallbackIdx >= 0
                        ? commentedFallbackIdx
                        : activeAnySectionIdx >= 0
                            ? activeAnySectionIdx
                            : commentedAnySectionIdx;

        if (targetLineIdx >= 0)
        {
            var (origContent, origEnding) = lines[targetLineIdx];
            var kvMatch = IniKeyValueRegex().Match(origContent);
            string indent = kvMatch.Groups["indent"].Value;
            string key = kvMatch.Groups["key"].Value;
            string eq = kvMatch.Groups["eq"].Value;
            (string existingRawVal, string trailingComment) = ExtractValueAndTrailingComment(
                kvMatch.Groups["rest"].Value,
                profile.RequireTomlQuotes);

            string valueToWrite = FormatIniValue(canonicalCode, existingRawVal, profile);
            lines[targetLineIdx] = ($"{indent}{key}{eq}{valueToWrite}{trailingComment}", origEnding);
            return JoinLines(lines);
        }

        // Key did not exist (active or commented): insert cleanly into existing preferred section,
        // top-level (for sectionless FLT/3DM/CODEX files), or append a new preferred section.
        string newValue = FormatIniValue(canonicalCode, existingRawValue: null, profile);
        string newLineContent = $"{profile.KeyName}{profile.DefaultEq}{newValue}";

        if (firstPreferredSectionHeaderIdx >= 0)
        {
            int insertAfter = firstPreferredSectionLastContentIdx;
            EnsureLineHasEnding(lines, insertAfter, defaultNewLine);
            string insertedEnding = insertAfter == lines.Count - 1 && string.IsNullOrEmpty(lines[insertAfter].Ending)
                ? string.Empty
                : defaultNewLine;
            lines.Insert(insertAfter + 1, (newLineContent, insertedEnding));
            return JoinLines(lines);
        }

        if (profile.AllowTopLevelFallback && !hasAnySectionHeader && lines.Count > 0)
        {
            int lastNonBlank = lines.Count - 1;
            while (lastNonBlank >= 0 && string.IsNullOrWhiteSpace(lines[lastNonBlank].Content))
            {
                lastNonBlank--;
            }

            if (lastNonBlank >= 0)
            {
                EnsureLineHasEnding(lines, lastNonBlank, defaultNewLine);
                lines.Insert(lastNonBlank + 1, (newLineContent, defaultNewLine));
                return JoinLines(lines);
            }
        }

        // Append a new preferred section cleanly.
        if (lines.Count > 0)
        {
            int lastIdx = lines.Count - 1;
            if (lines[lastIdx].Content.Length == 0 && lines[lastIdx].Ending.Length == 0)
            {
                lines.RemoveAt(lastIdx);
            }

            if (lines.Count > 0)
            {
                EnsureLineHasEnding(lines, lines.Count - 1, defaultNewLine);
                if (!string.IsNullOrWhiteSpace(lines[^1].Content))
                {
                    lines.Add((string.Empty, defaultNewLine));
                }
            }
        }

        lines.Add(($"[{profile.PreferredSections[0]}]", defaultNewLine));
        lines.Add((newLineContent, defaultNewLine));
        return JoinLines(lines);
    }

    private static string FormatIniValue(string canonicalCode, string? existingRawValue, IniProfile profile)
    {
        string value = profile.PreserveIetfIfExisting && GameLanguageCatalog.LooksLikeIetfTag(existingRawValue)
            ? GameLanguageCatalog.ToIetfTag(canonicalCode, existingRawValue)
            : canonicalCode;

        if (!profile.RequireTomlQuotes)
        {
            return value;
        }

        string escaped = value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    private static (string Value, string TrailingComment) ExtractValueAndTrailingComment(
        string rest,
        bool isToml)
    {
        if (string.IsNullOrEmpty(rest))
        {
            return (string.Empty, string.Empty);
        }

        string trimmedStart = rest.TrimStart();
        if (trimmedStart.Length > 0 && (trimmedStart[0] == '"' || trimmedStart[0] == '\''))
        {
            char quote = trimmedStart[0];
            int closeIdx = -1;
            for (int i = 1; i < trimmedStart.Length; i++)
            {
                if (trimmedStart[i] == quote && trimmedStart[i - 1] != '\\')
                {
                    closeIdx = i;
                    break;
                }
            }

            if (closeIdx > 0)
            {
                string inner = trimmedStart[1..closeIdx].Trim();
                string afterQuote = trimmedStart[(closeIdx + 1)..];
                int commentStart = FindInlineCommentIndex(afterQuote, isToml);
                string trailing = commentStart >= 0 ? afterQuote[commentStart..] : string.Empty;
                return (inner, trailing);
            }
        }

        int inlineIdx = FindInlineCommentIndex(rest, isToml);
        if (inlineIdx >= 0)
        {
            string val = rest[..inlineIdx].Trim().Trim('"', '\'');
            string comment = rest[inlineIdx..];
            return (val, comment);
        }

        return (rest.Trim().Trim('"', '\''), string.Empty);
    }

    private static int FindInlineCommentIndex(string text, bool isToml)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            bool isMarker = isToml ? ch == '#' : (ch == '#' || ch == ';');
            if (!isMarker)
            {
                continue;
            }

            // Include preceding whitespace before inline comment so formatting stays intact.
            int wsStart = i;
            while (wsStart > 0 && (text[wsStart - 1] == ' ' || text[wsStart - 1] == '\t'))
            {
                wsStart--;
            }

            // Require whitespace before inline comment unless it starts at index 0.
            if (wsStart < i || i == 0)
            {
                return wsStart;
            }
        }

        return -1;
    }

    private static string PatchPlainTextLanguage(string text, string canonicalCode, string defaultNewLine)
    {
        var lines = SplitLinesPreservingEndings(text);
        if (lines.Count == 0)
        {
            return canonicalCode + defaultNewLine;
        }

        for (int i = 0; i < lines.Count; i++)
        {
            string trimmed = lines[i].Content.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith(';'))
            {
                continue;
            }

            lines[i] = (canonicalCode, lines[i].Ending);
            return JoinLines(lines);
        }

        // File only had empty/comment lines.
        return canonicalCode + defaultNewLine;
    }

    private static (string? RawValue, string? NormalizedCode) ReadGogInfoLanguage(string jsonText)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonText);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            if (doc.RootElement.TryGetProperty("language", out var langProp)
                && langProp.ValueKind == JsonValueKind.String)
            {
                string? raw = langProp.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    return (raw, GameLanguageCatalog.NormalizeSteamLanguageCode(raw));
                }
            }

            if (doc.RootElement.TryGetProperty("languages", out var langsProp)
                && langsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in langsProp.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string? raw = item.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(raw))
                        {
                            return (raw, GameLanguageCatalog.NormalizeSteamLanguageCode(raw));
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed GOG JSON.
        }

        return (null, null);
    }

    private static string PatchGogInfoJson(string jsonText, string canonicalCode, string defaultNewLine)
    {
        JsonNode? rootNode = JsonNode.Parse(jsonText);
        if (rootNode is not JsonObject obj)
        {
            throw new InvalidDataException("GOG info manifest root must be a JSON object.");
        }

        string? existingTagHint = null;
        if (obj["languages"] is JsonArray existingArr && existingArr.Count > 0)
        {
            existingTagHint = existingArr[0]?.GetValue<string>();
        }

        var (gogName, gogTag) = GameLanguageCatalog.ToGogLanguageInfo(canonicalCode, existingTagHint);
        obj["language"] = gogName;
        obj["languages"] = new JsonArray(gogTag);

        string serialized = obj.ToJsonString(GogJsonWriteOptions);
        if (defaultNewLine == "\n")
        {
            serialized = serialized.Replace("\r\n", "\n", StringComparison.Ordinal);
        }
        else if (defaultNewLine == "\r\n")
        {
            serialized = serialized.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace("\n", "\r\n", StringComparison.Ordinal);
        }

        bool hadTrailingNewLine = jsonText.EndsWith('\n');
        if (hadTrailingNewLine && !serialized.EndsWith('\n'))
        {
            serialized += defaultNewLine;
        }

        return serialized;
    }

    private static DecodedText DecodeBytes(byte[] rawBytes)
    {
        Encoding encoding;
        string text;

        if (rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF)
        {
            encoding = Utf8WithBom;
            text = Utf8NoBom.GetString(rawBytes, 3, rawBytes.Length - 3);
        }
        else if (rawBytes.Length >= 2 && rawBytes[0] == 0xFF && rawBytes[1] == 0xFE)
        {
            encoding = Utf16LeWithBom;
            text = Encoding.Unicode.GetString(rawBytes, 2, rawBytes.Length - 2);
        }
        else if (rawBytes.Length >= 2 && rawBytes[0] == 0xFE && rawBytes[1] == 0xFF)
        {
            encoding = Utf16BeWithBom;
            text = Encoding.BigEndianUnicode.GetString(rawBytes, 2, rawBytes.Length - 2);
        }
        else
        {
            try
            {
                text = Utf8NoBomStrict.GetString(rawBytes);
                encoding = Utf8NoBom;
            }
            catch (DecoderFallbackException)
            {
                // Preserve arbitrary legacy single-byte encodings losslessly for non-ASCII comments.
                text = Encoding.Latin1.GetString(rawBytes);
                encoding = Encoding.Latin1;
            }
        }

        string defaultNewLine = text.Contains("\r\n", StringComparison.Ordinal)
            ? "\r\n"
            : (text.Contains('\n') ? "\n" : "\r\n");

        return new DecodedText(text, encoding, defaultNewLine);
    }

    private static byte[] EncodeText(string text, Encoding encoding)
    {
        byte[] preamble = encoding.GetPreamble();
        byte[] body = encoding.GetBytes(text);
        if (preamble.Length == 0)
        {
            return body;
        }

        byte[] result = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, result, preamble.Length, body.Length);
        return result;
    }

    private static List<(string Content, string Ending)> SplitLinesPreservingEndings(string text)
    {
        var lines = new List<(string Content, string Ending)>();
        if (text.Length == 0)
        {
            return lines;
        }

        int lineStart = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    lines.Add((text[lineStart..i], "\r\n"));
                    i++;
                    lineStart = i + 1;
                }
                else
                {
                    lines.Add((text[lineStart..i], "\r"));
                    lineStart = i + 1;
                }
            }
            else if (ch == '\n')
            {
                lines.Add((text[lineStart..i], "\n"));
                lineStart = i + 1;
            }
        }

        if (lineStart < text.Length)
        {
            lines.Add((text[lineStart..], string.Empty));
        }

        return lines;
    }

    private static void EnsureLineHasEnding(List<(string Content, string Ending)> lines, int index, string defaultNewLine)
    {
        if (index >= 0 && index < lines.Count && string.IsNullOrEmpty(lines[index].Ending))
        {
            lines[index] = (lines[index].Content, defaultNewLine);
        }
    }

    private static string JoinLines(List<(string Content, string Ending)> lines)
    {
        var sb = new StringBuilder();
        foreach (var (content, ending) in lines)
        {
            sb.Append(content);
            sb.Append(ending);
        }

        return sb.ToString();
    }
}
