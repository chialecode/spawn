using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Win32;
using Spawn.Contracts;

namespace Spawn.Modules.Progress.Catalog;

/// <summary>
/// Read-only Uninstall registry entry discovered for a locally installed official Cheat Engine build.
/// </summary>
public sealed record CheatEngineRegistryInstallEntry(
    string DisplayName,
    string? InstallLocation,
    string? DisplayIcon,
    string? DisplayVersion);

/// <summary>
/// Read-only detector and PE validator for a user-installed local official Cheat Engine executable (Mode C).
/// Strictly zero bundling, zero mirroring, and zero automatic downloading: when absent, returns clear guidance
/// pointing only to <c>https://www.cheatengine.org/</c>.
/// </summary>
public sealed partial class CheatEngineLocator : ICheatEngineLocator
{
    public const string OfficialWebsiteUrl = CheatEngineDetectionResult.OfficialWebsiteUrl;

    private static readonly string[] PreferredExecutableNames =
    [
        "cheatengine-x86_64-SSE4-AVX2.exe",
        "cheatengine-x86_64.exe",
        "Cheat Engine.exe",
        "cheatengine-i386.exe",
    ];

    private static readonly string[] UninstallRegistrySubKeys =
    [
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
    ];

    private readonly IReadOnlyList<string> _programFilesRoots;
    private readonly Func<IReadOnlyList<CheatEngineRegistryInstallEntry>> _uninstallRegistryProbe;

    public CheatEngineLocator()
        : this(programFilesRootsOverride: null, uninstallRegistryProbe: null)
    {
    }

    public CheatEngineLocator(
        IReadOnlyList<string>? programFilesRootsOverride = null,
        Func<IReadOnlyList<CheatEngineRegistryInstallEntry>>? uninstallRegistryProbe = null)
    {
        _programFilesRoots = programFilesRootsOverride ?? ResolveDefaultProgramFilesRoots();
        _uninstallRegistryProbe = uninstallRegistryProbe ?? ProbeWindowsUninstallRegistry;
    }

    public CheatEngineDetectionResult Resolve(string? configuredExecutablePath = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredExecutablePath))
        {
            CheatEngineDetectionResult validated = ValidateExecutablePath(configuredExecutablePath);
            if (validated.IsAvailable)
            {
                return validated with { Source = CheatEngineResolutionSource.UserConfigured };
            }

            return validated with { Source = CheatEngineResolutionSource.InvalidConfiguredPath };
        }

        return AutoDetect();
    }

    public CheatEngineDetectionResult ValidateExecutablePath(string? candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return NotFound("尚未配置本机官方 Cheat Engine 路径。");
        }

        string trimmed = candidatePath.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return InvalidPath("Cheat Engine 路径为空。");
        }

        foreach (char ch in trimmed)
        {
            if (ch == '\0' || ch < 0x20 || ch is '*' or '?' or '"' or '<' or '>' or '|')
            {
                return InvalidPath("Cheat Engine 路径包含非法字符。");
            }
        }

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return InvalidPath("拒绝使用网络共享（UNC）或设备路径作为 Cheat Engine 可执行文件，请选择本机磁盘中的正式安装路径。");
        }

        if (!Path.IsPathFullyQualified(trimmed)
            || trimmed.Length < 4
            || !char.IsAsciiLetter(trimmed[0])
            || trimmed[1] != ':'
            || (trimmed[2] != '\\' && trimmed[2] != '/'))
        {
            return InvalidPath("请提供完整的本机磁盘绝对路径（例如 C:\\Program Files\\Cheat Engine 7.5\\cheatengine-x86_64.exe）。");
        }

        // Reject raw relative traversal segments before normalization.
        string[] rawSegments = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Any(static s => s is "." or ".."))
        {
            return InvalidPath("拒绝包含相对路径穿越段（..）的 Cheat Engine 路径。");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return InvalidPath($"无法解析 Cheat Engine 路径：{ex.Message}");
        }

        if (!string.Equals(Path.GetExtension(fullPath), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            return InvalidPath("Cheat Engine 可执行文件必须为 .exe 文件。");
        }

        if (!File.Exists(fullPath))
        {
            return InvalidPath($"指定的 Cheat Engine 文件不存在：{fullPath}");
        }

        try
        {
            FileAttributes fileAttrs = File.GetAttributes(fullPath);
            if ((fileAttrs & FileAttributes.Directory) != 0)
            {
                return InvalidPath("指定路径是文件夹而不是 .exe 可执行文件。");
            }

            if (HasReparsePointToDriveRoot(fullPath))
            {
                return InvalidPath("拒绝使用符号链接或含重解析点祖先目录的路径作为 Cheat Engine 可执行文件。");
            }
        }
        catch (Exception ex)
        {
            return InvalidPath($"无法检查 Cheat Engine 文件属性：{ex.Message}");
        }

        PeInspectionSummary pe;
        try
        {
            pe = PeBinaryInspector.InspectExecutable(fullPath);
        }
        catch (Exception ex)
        {
            return InvalidPath($"读取 Cheat Engine 可执行文件头失败：{ex.Message}");
        }

        if (!pe.IsValidPe)
        {
            return InvalidPath($"指定文件不是有效的 Windows PE 可执行程序（.exe）：{pe.ErrorMessage ?? "PE 头结构无效"}");
        }

        string? detectedVersion = TryReadVersionLabel(fullPath, Path.GetDirectoryName(fullPath));
        string archLabel = string.IsNullOrWhiteSpace(pe.Machine) ? "x64" : pe.Machine!;
        string verSuffix = string.IsNullOrWhiteSpace(detectedVersion) ? string.Empty : $" v{detectedVersion}";

        return new CheatEngineDetectionResult
        {
            IsAvailable = true,
            Source = CheatEngineResolutionSource.UserConfigured,
            ExecutablePath = fullPath,
            PeMachine = archLabel,
            DetectedVersion = detectedVersion,
            RequiresAdminManifest = pe.RequiresAdmin,
            StatusMessage = $"已就绪（{archLabel}{verSuffix}）：{fullPath}",
            OfficialDownloadGuidanceUrl = OfficialWebsiteUrl,
        };
    }

    public CheatEngineDetectionResult AutoDetect()
    {
        var candidates = new List<CandidateMatch>();
        var seenExePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Scan %ProgramFiles%\Cheat Engine* and %ProgramFiles(x86)%\Cheat Engine*
        foreach (string root in _programFilesRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            IEnumerable<string> dirs;
            try
            {
                dirs = Directory.EnumerateDirectories(root, "Cheat Engine*", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                continue;
            }

            foreach (string dir in dirs)
            {
                TryCollectFromInstallDirectory(
                    dir,
                    declaredVersion: null,
                    CheatEngineResolutionSource.AutoDetectedProgramFiles,
                    seenExePaths,
                    candidates);
            }
        }

        // 2. Scan Uninstall registry (HKLM / HKCU, standard + WOW6432Node)
        IReadOnlyList<CheatEngineRegistryInstallEntry> regEntries;
        try
        {
            regEntries = _uninstallRegistryProbe();
        }
        catch
        {
            regEntries = [];
        }

        foreach (CheatEngineRegistryInstallEntry entry in regEntries)
        {
            if (!string.IsNullOrWhiteSpace(entry.InstallLocation) && Directory.Exists(entry.InstallLocation))
            {
                TryCollectFromInstallDirectory(
                    entry.InstallLocation,
                    entry.DisplayVersion,
                    CheatEngineResolutionSource.AutoDetectedUninstallRegistry,
                    seenExePaths,
                    candidates);
            }

            string? iconExe = ExtractExecutableFromDisplayIcon(entry.DisplayIcon);
            if (!string.IsNullOrWhiteSpace(iconExe))
            {
                string? iconDir = Path.GetDirectoryName(iconExe);
                if (!string.IsNullOrWhiteSpace(iconDir) && Directory.Exists(iconDir))
                {
                    TryCollectFromInstallDirectory(
                        iconDir,
                        entry.DisplayVersion,
                        CheatEngineResolutionSource.AutoDetectedUninstallRegistry,
                        seenExePaths,
                        candidates);
                }

                TryCollectSingleExecutable(
                    iconExe,
                    entry.DisplayVersion,
                    CheatEngineResolutionSource.AutoDetectedUninstallRegistry,
                    rankOverride: GetPreferredExecutableRank(Path.GetFileName(iconExe)),
                    seenExePaths,
                    candidates);
            }
        }

        if (candidates.Count == 0)
        {
            return NotFound("未检测到本机安装的官方 Cheat Engine。SPAWN 不内置也不代下载 Cheat Engine，请前往官网自行安装后点击「自动检测」或手动选择。");
        }

        candidates.Sort(static (a, b) =>
        {
            int verCmp = CompareVersionsDescending(a.ParsedVersion, b.ParsedVersion);
            if (verCmp != 0)
            {
                return verCmp;
            }

            int rankCmp = a.ExecutablePriorityRank.CompareTo(b.ExecutablePriorityRank);
            if (rankCmp != 0)
            {
                return rankCmp;
            }

            return string.Compare(a.Result.ExecutablePath, b.Result.ExecutablePath, StringComparison.OrdinalIgnoreCase);
        });

        CandidateMatch best = candidates[0];
        return best.Result with
        {
            Source = best.Source,
            DetectedVersion = best.VersionLabel ?? best.Result.DetectedVersion,
        };
    }

    private void TryCollectFromInstallDirectory(
        string directory,
        string? declaredVersion,
        CheatEngineResolutionSource source,
        HashSet<string> seenExePaths,
        List<CandidateMatch> sink)
    {
        for (int rank = 0; rank < PreferredExecutableNames.Length; rank++)
        {
            string candidatePath = Path.Combine(directory, PreferredExecutableNames[rank]);
            if (File.Exists(candidatePath))
            {
                TryCollectSingleExecutable(candidatePath, declaredVersion, source, rank, seenExePaths, sink);
            }
        }
    }

    private void TryCollectSingleExecutable(
        string candidatePath,
        string? declaredVersion,
        CheatEngineResolutionSource source,
        int rankOverride,
        HashSet<string> seenExePaths,
        List<CandidateMatch> sink)
    {
        string normalized;
        try
        {
            normalized = Path.GetFullPath(candidatePath);
        }
        catch
        {
            return;
        }

        if (!seenExePaths.Add(normalized))
        {
            return;
        }

        CheatEngineDetectionResult validated = ValidateExecutablePath(normalized);
        if (!validated.IsAvailable)
        {
            return;
        }

        string? versionLabel = FirstNonEmpty(
            declaredVersion,
            TryExtractVersionFromDirectoryName(Path.GetDirectoryName(normalized)),
            validated.DetectedVersion);

        Version? parsedVersion = TryParseLooseVersion(versionLabel);
        sink.Add(new CandidateMatch(validated, source, parsedVersion, versionLabel, rankOverride));
    }

    private static List<string> ResolveDefaultProgramFilesRoots()
    {
        var roots = new List<string>(2);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(pf))
        {
            roots.Add(pf);
        }

        if (!string.IsNullOrWhiteSpace(pf86)
            && !roots.Contains(pf86, StringComparer.OrdinalIgnoreCase))
        {
            roots.Add(pf86);
        }

        return roots;
    }

    private static List<CheatEngineRegistryInstallEntry> ProbeWindowsUninstallRegistry()
    {
        var results = new List<CheatEngineRegistryInstallEntry>();
        RegistryKey[] hives = [Registry.LocalMachine, Registry.CurrentUser];

        foreach (RegistryKey hive in hives)
        {
            foreach (string subKeyPath in UninstallRegistrySubKeys)
            {
                try
                {
                    using RegistryKey? uninstallKey = hive.OpenSubKey(subKeyPath, writable: false);
                    if (uninstallKey is null)
                    {
                        continue;
                    }

                    foreach (string subName in uninstallKey.GetSubKeyNames())
                    {
                        try
                        {
                            using RegistryKey? appKey = uninstallKey.OpenSubKey(subName, writable: false);
                            if (appKey is null)
                            {
                                continue;
                            }

                            string? displayName = appKey.GetValue("DisplayName") as string;
                            bool matches = (!string.IsNullOrWhiteSpace(displayName)
                                            && displayName.Contains("Cheat Engine", StringComparison.OrdinalIgnoreCase))
                                           || subName.StartsWith("Cheat Engine", StringComparison.OrdinalIgnoreCase);

                            if (!matches)
                            {
                                continue;
                            }

                            results.Add(new CheatEngineRegistryInstallEntry(
                                DisplayName: displayName ?? subName,
                                InstallLocation: appKey.GetValue("InstallLocation") as string,
                                DisplayIcon: appKey.GetValue("DisplayIcon") as string,
                                DisplayVersion: appKey.GetValue("DisplayVersion") as string));
                        }
                        catch
                        {
                            // Ignore restricted individual registry entries.
                        }
                    }
                }
                catch
                {
                    // Ignore restricted uninstall hives.
                }
            }
        }

        return results;
    }

    private static string? ExtractExecutableFromDisplayIcon(string? displayIcon)
    {
        if (string.IsNullOrWhiteSpace(displayIcon))
        {
            return null;
        }

        string raw = displayIcon.Trim();
        int commaIdx = raw.LastIndexOf(',');
        if (commaIdx > 0 && raw[(commaIdx + 1)..].Trim().All(static c => c == '-' || char.IsAsciiDigit(c)))
        {
            raw = raw[..commaIdx].Trim();
        }

        raw = raw.Trim('"');
        return raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? raw : null;
    }

    private static int GetPreferredExecutableRank(string fileName)
    {
        for (int i = 0; i < PreferredExecutableNames.Length; i++)
        {
            if (string.Equals(fileName, PreferredExecutableNames[i], StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return PreferredExecutableNames.Length + 1;
    }

    private static string? TryReadVersionLabel(string exePath, string? installDir)
    {
        string? fromDir = TryExtractVersionFromDirectoryName(installDir);
        try
        {
            FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(exePath);
            string? fromPe = FirstNonEmpty(fvi.ProductVersion, fvi.FileVersion);
            if (!string.IsNullOrWhiteSpace(fromPe) && TryParseLooseVersion(fromPe) is not null)
            {
                return fromPe.Trim();
            }
        }
        catch
        {
            // Synthetic stubs or stripped PEs may have no VS_VERSIONINFO.
        }

        return fromDir;
    }

    private static string? TryExtractVersionFromDirectoryName(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return null;
        }

        string folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(directoryPath));
        Match m = DirectoryVersionRegex().Match(folderName);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static Version? TryParseLooseVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        Match m = VersionDigitsRegex().Match(raw);
        if (!m.Success)
        {
            return null;
        }

        string candidate = m.Groups[1].Value;
        if (Version.TryParse(candidate, out Version? v))
        {
            return v;
        }

        if (int.TryParse(candidate, NumberStyles.Integer, CultureInfo.InvariantCulture, out int major))
        {
            return new Version(major, 0);
        }

        return null;
    }

    private static int CompareVersionsDescending(Version? a, Version? b)
    {
        if (a is null && b is null)
        {
            return 0;
        }

        if (a is null)
        {
            return 1;
        }

        if (b is null)
        {
            return -1;
        }

        return b.CompareTo(a);
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (string? val in values)
        {
            if (!string.IsNullOrWhiteSpace(val))
            {
                return val.Trim();
            }
        }

        return null;
    }

    private static CheatEngineDetectionResult NotFound(string message) =>
        new()
        {
            IsAvailable = false,
            Source = CheatEngineResolutionSource.NotFound,
            StatusMessage = message,
            OfficialDownloadGuidanceUrl = OfficialWebsiteUrl,
        };

    private static bool HasReparsePointToDriveRoot(string fullTargetPath)
    {
        string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullTargetPath));
        string? rootAnchor = Path.GetPathRoot(normalized);
        string? trimmedRoot = string.IsNullOrWhiteSpace(rootAnchor)
            ? null
            : Path.TrimEndingDirectorySeparator(rootAnchor);

        string? current = normalized;
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (trimmedRoot is not null && string.Equals(current, trimmedRoot, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = Path.TrimEndingDirectorySeparator(parent);
        }

        return false;
    }

    private static CheatEngineDetectionResult InvalidPath(string error) =>
        new()
        {
            IsAvailable = false,
            Source = CheatEngineResolutionSource.InvalidConfiguredPath,
            ValidationError = error,
            StatusMessage = error,
            OfficialDownloadGuidanceUrl = OfficialWebsiteUrl,
        };

    [GeneratedRegex(@"(\d+(?:\.\d+){1,3})", RegexOptions.CultureInvariant)]
    private static partial Regex DirectoryVersionRegex();

    [GeneratedRegex(@"(\d+(?:\.\d+){0,3})", RegexOptions.CultureInvariant)]
    private static partial Regex VersionDigitsRegex();

    private sealed record CandidateMatch(
        CheatEngineDetectionResult Result,
        CheatEngineResolutionSource Source,
        Version? ParsedVersion,
        string? VersionLabel,
        int ExecutablePriorityRank);
}

/// <summary>
/// Read-only structural inspection summary for a <c>.ct</c> or <c>.cetrainer</c> file.
/// </summary>
public sealed record CheatEngineArtifactInspectionSummary(
    bool IsValid,
    TrainerArtifactKind ArtifactKind,
    long FileSize,
    string? TableVersion = null,
    string? EmbeddedComments = null,
    bool IsDtdOrXxeRejected = false,
    bool IsSizeLimitExceeded = false,
    string? ErrorMessage = null);

/// <summary>
/// Clean-room, XXE-hardened read-only structural validator for <c>.ct</c> (Cheat Table XML)
/// and <c>.cetrainer</c> (XML, compressed <c>CHEAT</c> binary, or PE stub) files.
/// </summary>
public static class CheatEngineArtifactInspector
{
    public const long MaxCheatTableBytes = 16L * 1024 * 1024;          // 16 MiB
    public const long MaxCheatEngineTrainerBytes = 64L * 1024 * 1024;  // 64 MiB
    private const int MaxEmbeddedCommentsChars = 32 * 1024;
    private static readonly byte[] CheatBinaryMagic = "CHEAT"u8.ToArray();

    public static bool IsCheatEngineArtifactExtension(string? filePathOrExtension)
    {
        if (string.IsNullOrWhiteSpace(filePathOrExtension))
        {
            return false;
        }

        string ext = filePathOrExtension.StartsWith('.')
            ? filePathOrExtension
            : Path.GetExtension(filePathOrExtension);
        return string.Equals(ext, ".ct", StringComparison.OrdinalIgnoreCase)
               || string.Equals(ext, ".cetrainer", StringComparison.OrdinalIgnoreCase);
    }

    public static CheatEngineArtifactInspectionSummary Inspect(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        string ext = Path.GetExtension(filePath);
        TrainerArtifactKind kind = ext.Equals(".ct", StringComparison.OrdinalIgnoreCase)
            ? TrainerArtifactKind.CheatTable
            : ext.Equals(".cetrainer", StringComparison.OrdinalIgnoreCase)
                ? TrainerArtifactKind.CheatEngineTrainer
                : TrainerArtifactKind.Executable;

        if (kind == TrainerArtifactKind.Executable)
        {
            return new CheatEngineArtifactInspectionSummary(false, kind, 0, ErrorMessage: "文件扩展名不是 .ct 或 .cetrainer。");
        }

        if (!File.Exists(filePath))
        {
            return new CheatEngineArtifactInspectionSummary(false, kind, 0, ErrorMessage: "修改表文件不存在。");
        }

        if ((File.GetAttributes(filePath) & FileAttributes.ReparsePoint) != 0)
        {
            return new CheatEngineArtifactInspectionSummary(false, kind, 0, ErrorMessage: "拒绝导入符号链接或重解析点修改表文件。");
        }

        long fileSize = new FileInfo(filePath).Length;
        if (fileSize <= 0)
        {
            return new CheatEngineArtifactInspectionSummary(false, kind, 0, ErrorMessage: "修改表文件为空。");
        }

        long maxAllowed = kind == TrainerArtifactKind.CheatTable
            ? MaxCheatTableBytes
            : MaxCheatEngineTrainerBytes;

        if (fileSize > maxAllowed)
        {
            return new CheatEngineArtifactInspectionSummary(
                false,
                kind,
                fileSize,
                IsSizeLimitExceeded: true,
                ErrorMessage: $"修改表文件体积 ({fileSize} 字节) 超过安全上限 ({maxAllowed} 字节)。");
        }

        if (kind == TrainerArtifactKind.CheatTable)
        {
            return InspectCheatTableXml(filePath, kind, fileSize);
        }

        // .cetrainer can be: (1) XML <CheatTable>, (2) compressed/encoded CHEAT binary header, or (3) valid PE executable.
        Span<byte> header = stackalloc byte[8];
        int read;
        using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            read = fs.Read(header);
        }

        if (read >= 2 && header[0] == 0x4D && header[1] == 0x5A)
        {
            PeInspectionSummary pe = PeBinaryInspector.InspectExecutable(filePath);
            if (!pe.IsValidPe)
            {
                return new CheatEngineArtifactInspectionSummary(
                    false,
                    kind,
                    fileSize,
                    ErrorMessage: $".cetrainer PE 结构无效：{pe.ErrorMessage ?? "头部损坏"}");
            }

            return new CheatEngineArtifactInspectionSummary(
                IsValid: true,
                ArtifactKind: kind,
                FileSize: fileSize,
                TableVersion: pe.Machine);
        }

        if (read >= CheatBinaryMagic.Length && header[..CheatBinaryMagic.Length].SequenceEqual(CheatBinaryMagic))
        {
            if (fileSize < 16)
            {
                return new CheatEngineArtifactInspectionSummary(
                    false,
                    kind,
                    fileSize,
                    ErrorMessage: ".cetrainer 二进制负载过短或已截断。");
            }

            return new CheatEngineArtifactInspectionSummary(
                IsValid: true,
                ArtifactKind: kind,
                FileSize: fileSize);
        }

        // Otherwise validate strictly as XXE-hardened Cheat Engine XML (<CheatTable>).
        return InspectCheatTableXml(filePath, kind, fileSize);
    }

    private static CheatEngineArtifactInspectionSummary InspectCheatTableXml(
        string filePath,
        TrainerArtifactKind kind,
        long fileSize)
    {
        var xmlSettings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = MaxCheatTableBytes,
            CheckCharacters = true,
        };

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = XmlReader.Create(fs, xmlSettings);

            string? rootName = null;
            string? tableVersion = null;
            string? comments = null;

            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.DocumentType || reader.NodeType == XmlNodeType.EntityReference)
                {
                    return new CheatEngineArtifactInspectionSummary(
                        false,
                        kind,
                        fileSize,
                        IsDtdOrXxeRejected: true,
                        ErrorMessage: "检测到被禁止的 XML DTD / 外部实体（XXE）声明，已拒绝导入。");
                }

                if (reader.NodeType == XmlNodeType.Element)
                {
                    if (rootName is null)
                    {
                        rootName = reader.LocalName;
                        if (!string.Equals(rootName, "CheatTable", StringComparison.OrdinalIgnoreCase))
                        {
                            return new CheatEngineArtifactInspectionSummary(
                                false,
                                kind,
                                fileSize,
                                ErrorMessage: $"无效的 Cheat Engine 修改表根元素 <{rootName}>（预期为 <CheatTable>）。");
                        }

                        tableVersion = reader.GetAttribute("CheatEngineTableVersion")?.Trim();
                    }
                    else if (comments is null
                             && reader.Depth == 1
                             && string.Equals(reader.LocalName, "Comments", StringComparison.OrdinalIgnoreCase))
                    {
                        string rawComment = reader.ReadElementContentAsString();
                        string cleaned = TrainerCompanionReadmeReader.SanitizePlainText(rawComment, MaxEmbeddedCommentsChars, out _);
                        if (!string.IsNullOrWhiteSpace(cleaned))
                        {
                            comments = cleaned;
                        }
                    }
                }
            }

            if (rootName is null)
            {
                return new CheatEngineArtifactInspectionSummary(
                    false,
                    kind,
                    fileSize,
                    ErrorMessage: "修改表 XML 为空或缺少 <CheatTable> 根节点。");
            }

            return new CheatEngineArtifactInspectionSummary(
                IsValid: true,
                ArtifactKind: kind,
                FileSize: fileSize,
                TableVersion: string.IsNullOrWhiteSpace(tableVersion) ? null : tableVersion,
                EmbeddedComments: comments);
        }
        catch (XmlException ex)
        {
            bool isDtd = ex.Message.Contains("DTD", StringComparison.OrdinalIgnoreCase)
                         || ex.Message.Contains("ENTITY", StringComparison.OrdinalIgnoreCase);
            return new CheatEngineArtifactInspectionSummary(
                false,
                kind,
                fileSize,
                IsDtdOrXxeRejected: isDtd,
                ErrorMessage: isDtd
                    ? "检测到被禁止的 XML DTD / 外部实体（XXE）声明，已拒绝导入。"
                    : $"修改表 XML 格式损坏或无法解析：{ex.Message}");
        }
    }
}

/// <summary>
/// Safe, size-bounded, read-only scanner for companion instruction/readme files (<c>.txt</c>, <c>.md</c>, <c>.nfo</c>)
/// preserved inside a managed trainer's sandbox directory, plus optional <c>&lt;Comments&gt;</c> embedded in a <c>.ct</c> table.
/// Never executes any file and strictly refuses ReparsePoints.
/// </summary>
public static class TrainerCompanionReadmeReader
{
    public const int MaxBytesPerFile = 64 * 1024;
    public const int MaxFileCount = 8;
    public const int MaxCharsPerPreview = MaxBytesPerFile;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt",
        ".md",
        ".nfo",
    };

    public static bool IsCompanionReadmeExtension(string? pathOrExtension)
    {
        if (string.IsNullOrWhiteSpace(pathOrExtension))
        {
            return false;
        }

        string ext = pathOrExtension.StartsWith('.')
            ? pathOrExtension
            : Path.GetExtension(pathOrExtension);
        return SupportedExtensions.Contains(ext);
    }

    public static IReadOnlyList<TrainerCompanionReadmeDto> ReadFromDirectory(
        string trainerDirectory,
        string? primaryArtifactFullPath = null)
    {
        if (string.IsNullOrWhiteSpace(trainerDirectory) || !Directory.Exists(trainerDirectory))
        {
            return [];
        }

        string normalizedDir;
        try
        {
            normalizedDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trainerDirectory));
            if ((File.GetAttributes(normalizedDir) & FileAttributes.ReparsePoint) != 0)
            {
                return [];
            }
        }
        catch
        {
            return [];
        }

        string dirPrefix = normalizedDir + Path.DirectorySeparatorChar;
        var candidates = new List<(string RelPath, string FullPath, int Priority)>();

        try
        {
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };

            foreach (string file in Directory.EnumerateFiles(normalizedDir, "*", opts))
            {
                if (!IsCompanionReadmeExtension(file))
                {
                    continue;
                }

                string full = Path.GetFullPath(file);
                if (!full.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (HasReparsePointOnPath(normalizedDir, full))
                {
                    continue;
                }

                string rel = Path.GetRelativePath(normalizedDir, full).Replace('\\', '/');
                candidates.Add((rel, full, ComputeReadmePriority(rel)));
            }
        }
        catch
        {
            // Best-effort enumeration; never fail trainer load due to readme listing.
        }

        candidates.Sort(static (a, b) =>
        {
            int pCmp = a.Priority.CompareTo(b.Priority);
            return pCmp != 0 ? pCmp : string.Compare(a.RelPath, b.RelPath, StringComparison.OrdinalIgnoreCase);
        });

        var readmes = new List<TrainerCompanionReadmeDto>();
        foreach (var (relPath, fullPath, _) in candidates.Take(MaxFileCount))
        {
            TrainerCompanionReadmeDto? dto = TryReadBoundedTextFile(relPath, fullPath);
            if (dto is not null)
            {
                readmes.Add(dto);
            }
        }

        // Also include plain-text <Comments> embedded inside a .ct/.cetrainer XML when non-empty.
        if (readmes.Count < MaxFileCount
            && !string.IsNullOrWhiteSpace(primaryArtifactFullPath)
            && File.Exists(primaryArtifactFullPath)
            && CheatEngineArtifactInspector.IsCheatEngineArtifactExtension(primaryArtifactFullPath))
        {
            try
            {
                CheatEngineArtifactInspectionSummary summary = CheatEngineArtifactInspector.Inspect(primaryArtifactFullPath);
                if (summary.IsValid && !string.IsNullOrWhiteSpace(summary.EmbeddedComments))
                {
                    readmes.Add(new TrainerCompanionReadmeDto
                    {
                        RelativePath = "修改表内置说明",
                        Content = summary.EmbeddedComments!,
                        OriginalByteSize = Encoding.UTF8.GetByteCount(summary.EmbeddedComments!),
                        IsTruncated = false,
                    });
                }
            }
            catch
            {
                // Ignore read-only comment probe errors.
            }
        }

        return readmes;
    }

    internal static string SanitizePlainText(string rawText, int maxChars, out bool wasTruncated)
    {
        wasTruncated = false;
        if (string.IsNullOrEmpty(rawText))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(rawText.Length, maxChars));
        for (int i = 0; i < rawText.Length; i++)
        {
            char ch = rawText[i];
            if (ch == '\r')
            {
                if (i + 1 < rawText.Length && rawText[i + 1] == '\n')
                {
                    i++;
                }

                ch = '\n';
            }

            if (ch == '\0' || (ch < 0x20 && ch != '\n' && ch != '\t'))
            {
                continue;
            }

            if (sb.Length >= maxChars)
            {
                wasTruncated = true;
                break;
            }

            sb.Append(ch);
        }

        return sb.ToString().Trim();
    }

    private static TrainerCompanionReadmeDto? TryReadBoundedTextFile(string relativePath, string fullPath)
    {
        try
        {
            var fi = new FileInfo(fullPath);
            long originalSize = fi.Length;
            if (originalSize <= 0)
            {
                return null;
            }

            int bytesToRead = (int)Math.Min(originalSize, MaxBytesPerFile);
            byte[] buffer = new byte[bytesToRead];
            int totalRead = 0;
            using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                while (totalRead < bytesToRead)
                {
                    int n = fs.Read(buffer, totalRead, bytesToRead - totalRead);
                    if (n <= 0)
                    {
                        break;
                    }

                    totalRead += n;
                }
            }

            string decoded = DecodeTextSafely(buffer.AsSpan(0, totalRead));
            string sanitized = SanitizePlainText(decoded, MaxCharsPerPreview, out bool charTruncated);
            if (string.IsNullOrWhiteSpace(sanitized))
            {
                return null;
            }

            return new TrainerCompanionReadmeDto
            {
                RelativePath = relativePath,
                Content = sanitized,
                OriginalByteSize = originalSize,
                IsTruncated = originalSize > MaxBytesPerFile || charTruncated,
            };
        }
        catch
        {
            return null;
        }
    }

    private static string DecodeTextSafely(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes[3..]);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes[2..]);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes[2..]);
        }

        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.UTF8.GetString(bytes);
        }
    }

    private static int ComputeReadmePriority(string relPath)
    {
        string fileName = Path.GetFileNameWithoutExtension(relPath);
        if (fileName.StartsWith("readme", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (fileName.Contains("readme", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("instruction", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("说明", StringComparison.Ordinal)
            || fileName.Contains("使用", StringComparison.Ordinal))
        {
            return 1;
        }

        if (fileName.Contains("note", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("bypass", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("changelog", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        return 3;
    }

    private static bool HasReparsePointOnPath(string rootDir, string fullFilePath)
    {
        try
        {
            string rel = Path.GetRelativePath(rootDir, fullFilePath);
            string current = rootDir;
            foreach (string seg in rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, seg);
                if ((File.Exists(current) || Directory.Exists(current))
                    && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
            }
        }
        catch
        {
            return true;
        }

        return false;
    }
}
