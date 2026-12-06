using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Spawn.Contracts;

namespace Spawn.Modules.Launcher;

/// <summary>
/// Universal offline game language detector, format-preserving switcher, atomic restorer,
/// and engine-aware quick launch-argument preset provider with strict <c>Tier 0</c> / non-Steam / not-running / containment fences.
/// </summary>
public sealed partial class GameLanguageService : IGameLanguageService
{
    private const int StandardMaxScanDepth = 7;
    private const int CompanionMaxScanDepth = 8;

    private static readonly HashSet<string> SkippedHeavyAssetDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".vs",
        ".idea",
        ".local",
        "$RECYCLE.BIN",
        "System Volume Information",
        "DirectX",
        "__Installer",
        "MonoBleedingEdge",
        "SPAWN_Vault",
        "StreamingAssets",
        "usd",
        "locales",
        "ShaderCache",
        "Shaders",
        "DerivedDataCache",
        "Paks",
        "Movies",
        "Videos",
        "CrashReportClient",
        "Il2CppOutputProject",
    };

    private static readonly HashSet<string> CompanionDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "artbook",
        "digitalartbook",
        "soundtrack",
        "minisoundtrack",
        "ost",
        "_ost",
        "bonus",
        "bonuscontent",
        "extras",
        "extra",
        "companion",
        "redist",
        "_commonredist",
        "commonredist",
        "redistributables",
        "tools",
        "tool",
        "sdk",
        "support",
        "crashreporter",
        "crashhandler",
        "launcher",
        "dedicatedserver",
        "server",
    };

    [GeneratedRegex(@"^goggame-(\d+)\.info$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GogInfoFileNameRegex();

    private readonly IGameLibraryService _libraryService;
    private readonly IGameLaunchService _launchService;
    private readonly Func<string, string, bool> _gogSetupLauncher;
    private readonly ILogger<GameLanguageService> _logger;

    public GameLanguageService(
        IGameLibraryService libraryService,
        IGameLaunchService launchService,
        Func<string, string, bool>? gogSetupLauncher = null,
        ILogger<GameLanguageService>? logger = null)
    {
        _libraryService = libraryService ?? throw new ArgumentNullException(nameof(libraryService));
        _launchService = launchService ?? throw new ArgumentNullException(nameof(launchService));
        _gogSetupLauncher = gogSetupLauncher ?? LaunchGogSetupProcess;
        _logger = logger ?? NullLogger<GameLanguageService>.Instance;
    }

    public IReadOnlyList<GameLanguageOption> StandardLanguages => GameLanguageCatalog.StandardLanguages;

    public IReadOnlyList<QuickLaunchArgumentPreset> GetQuickLaunchPresets(GameEngineKind engineKind) =>
        LaunchArgumentHelper.GetQuickLaunchPresets(engineKind);

    public async Task<GameLanguageInspectionResult> InspectAsync(
        string gameId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return new GameLanguageInspectionResult
            {
                GameId = string.Empty,
                QuickLaunchPresets = GetQuickLaunchPresets(GameEngineKind.Unknown),
                ModifyBlockedReason = "未找到指定的游戏记录。",
            };
        }

        GameRecord? game = await _libraryService.GetGameByIdAsync(gameId, cancellationToken).ConfigureAwait(false);
        if (game is null)
        {
            return new GameLanguageInspectionResult
            {
                GameId = gameId,
                QuickLaunchPresets = GetQuickLaunchPresets(GameEngineKind.Unknown),
                ModifyBlockedReason = "未找到指定的游戏记录。",
            };
        }

        return InspectGameRecord(game);
    }

    public async Task<GameLanguageSwitchResult> SwitchLanguageAsync(
        string gameId,
        string targetLanguageCode,
        bool includeCompanions = false,
        CancellationToken cancellationToken = default)
    {
        string? canonicalCode = GameLanguageCatalog.NormalizeSteamLanguageCode(targetLanguageCode);
        if (string.IsNullOrWhiteSpace(canonicalCode))
        {
            return GameLanguageSwitchResult.Fail("请选择或输入有效的目标语言。");
        }

        GameRecord? game = await _libraryService.GetGameByIdAsync(gameId, cancellationToken).ConfigureAwait(false);
        if (game is null)
        {
            return GameLanguageSwitchResult.Fail("未找到指定的游戏记录。");
        }

        var fenceError = EvaluateWriteFence(game);
        if (fenceError is not null)
        {
            return GameLanguageSwitchResult.Fail(fenceError.Value.PlayerMessage, fenceError.Value.TechnicalReason);
        }

        GameLanguageInspectionResult inspection = InspectGameRecord(game);
        if (inspection.PrimaryConfig is null || inspection.PrimaryConfig.IsReadOnly)
        {
            return GameLanguageSwitchResult.Fail(
                inspection.ModifyBlockedReason ?? "当前游戏未找到可修改的语言配置文件。",
                inspection.ModifyBlockedTechnicalReason);
        }

        var targets = new List<GameLanguageConfigTarget> { inspection.PrimaryConfig };
        if (includeCompanions && inspection.CompanionConfigs.Count > 0)
        {
            targets.AddRange(inspection.CompanionConfigs.Where(c => !c.IsReadOnly));
        }

        var updatedFiles = new List<string>(targets.Count);
        var warnings = new List<string>();

        foreach (GameLanguageConfigTarget target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var containment = ValidatePathStrictlyInsideInstallDir(game.InstallDir, target.ConfigFilePath);
            if (!containment.Allowed)
            {
                return GameLanguageSwitchResult.Fail(
                    "为安全起见已阻止修改：配置文件位于游戏安装目录之外或存在符号链接越界。",
                    containment.TechnicalReason);
            }

            var backupContainment = ValidatePathStrictlyInsideInstallDir(
                game.InstallDir,
                GameLanguageConfigPatcher.GetBackupPath(target.ConfigFilePath));
            if (!backupContainment.Allowed)
            {
                return GameLanguageSwitchResult.Fail(
                    "为安全起见已阻止修改：语言配置备份路径存在越界风险。",
                    backupContainment.TechnicalReason);
            }

            if (target.SupportedLanguageCodes.Count > 0
                && !target.SupportedLanguageCodes.Contains(canonicalCode, StringComparer.OrdinalIgnoreCase))
            {
                string display = GameLanguageCatalog.GetDisplayName(canonicalCode);
                string warn = target.IsCompanion && !string.IsNullOrWhiteSpace(target.CompanionLabel)
                    ? $"附属组件「{target.CompanionLabel}」声明的支持列表未包含{display}，修改后可能仍显示默认语言。"
                    : $"该游戏配置声明的支持列表未包含{display}，修改后可能仍显示默认语言。";
                if (!warnings.Contains(warn, StringComparer.Ordinal))
                {
                    warnings.Add(warn);
                }
            }

            try
            {
                GameLanguageConfigPatcher.PatchFileAtomic(target.ConfigFilePath, target.SourceKind, canonicalCode);
                updatedFiles.Add(target.RelativePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
            {
                _logger.LogWarning(ex, "Failed to patch language config {Path} for game {GameId}", target.ConfigFilePath, gameId);
                return GameLanguageSwitchResult.Fail(
                    $"写入语言配置失败：{ex.Message}",
                    $"{target.SourceTechnicalName} ({target.RelativePath}): {ex.GetType().Name}: {ex.Message}");
            }
        }

        string langDisplay = GameLanguageCatalog.GetDisplayName(canonicalCode);
        string msg = updatedFiles.Count > 1
            ? string.Create(CultureInfo.InvariantCulture, $"已将游戏及 {updatedFiles.Count - 1} 处附属组件语言切换为{langDisplay}，重启游戏后生效。")
            : $"已将游戏语言切换为{langDisplay}，重启游戏后生效。";

        return GameLanguageSwitchResult.Ok(
            message: msg,
            appliedLanguageCode: canonicalCode,
            updatedFiles: updatedFiles,
            warnings: warnings,
            technicalDetail: $"{canonicalCode} -> {string.Join(", ", updatedFiles)}");
    }

    public async Task<GameLanguageRestoreResult> RestoreOriginalAsync(
        string gameId,
        bool includeCompanions = true,
        CancellationToken cancellationToken = default)
    {
        GameRecord? game = await _libraryService.GetGameByIdAsync(gameId, cancellationToken).ConfigureAwait(false);
        if (game is null)
        {
            return GameLanguageRestoreResult.Fail("未找到指定的游戏记录。");
        }

        var fenceError = EvaluateWriteFence(game);
        if (fenceError is not null)
        {
            return GameLanguageRestoreResult.Fail(fenceError.Value.PlayerMessage, fenceError.Value.TechnicalReason);
        }

        GameLanguageInspectionResult inspection = InspectGameRecord(game);
        var targets = new List<GameLanguageConfigTarget>();
        if (inspection.PrimaryConfig is not null && !inspection.PrimaryConfig.IsReadOnly)
        {
            targets.Add(inspection.PrimaryConfig);
        }

        if (includeCompanions && inspection.CompanionConfigs.Count > 0)
        {
            targets.AddRange(inspection.CompanionConfigs.Where(c => !c.IsReadOnly));
        }

        var restoredFiles = new List<string>();
        foreach (GameLanguageConfigTarget target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string backupPath = GameLanguageConfigPatcher.GetBackupPath(target.ConfigFilePath);
            if (!File.Exists(backupPath))
            {
                continue;
            }

            var containment = ValidatePathStrictlyInsideInstallDir(game.InstallDir, target.ConfigFilePath);
            if (!containment.Allowed)
            {
                return GameLanguageRestoreResult.Fail(
                    "为安全起见已阻止还原：配置文件位于游戏安装目录之外或存在符号链接越界。",
                    containment.TechnicalReason);
            }

            var backupContainment = ValidatePathStrictlyInsideInstallDir(game.InstallDir, backupPath);
            if (!backupContainment.Allowed)
            {
                return GameLanguageRestoreResult.Fail(
                    "为安全起见已阻止还原：备份文件存在符号链接越界风险。",
                    backupContainment.TechnicalReason);
            }

            try
            {
                if (GameLanguageConfigPatcher.RestoreFileAtomic(target.ConfigFilePath))
                {
                    restoredFiles.Add(target.RelativePath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Failed to restore language config {Path} for game {GameId}", target.ConfigFilePath, gameId);
                return GameLanguageRestoreResult.Fail(
                    $"还原语言配置失败：{ex.Message}",
                    $"{target.SourceTechnicalName} ({target.RelativePath}): {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (restoredFiles.Count == 0)
        {
            return GameLanguageRestoreResult.Fail("未找到可还原的原语言配置备份。");
        }

        string msg = restoredFiles.Count > 1
            ? string.Create(CultureInfo.InvariantCulture, $"已还原游戏及 {restoredFiles.Count - 1} 处附属组件的原始语言配置。")
            : "已还原为修改前的原始语言配置。";

        return GameLanguageRestoreResult.Ok(
            message: msg,
            restoredFiles: restoredFiles,
            technicalDetail: string.Join(", ", restoredFiles));
    }

    public async Task<GameLanguageSwitchResult> LaunchGogLanguageSetupAsync(
        string gameId,
        CancellationToken cancellationToken = default)
    {
        GameRecord? game = await _libraryService.GetGameByIdAsync(gameId, cancellationToken).ConfigureAwait(false);
        if (game is null)
        {
            return GameLanguageSwitchResult.Fail("未找到指定的游戏记录。");
        }

        var fenceError = EvaluateWriteFence(game);
        if (fenceError is not null)
        {
            return GameLanguageSwitchResult.Fail(fenceError.Value.PlayerMessage, fenceError.Value.TechnicalReason);
        }

        string? setupExe = FindGogLanguageSetupExe(game.InstallDir);
        if (string.IsNullOrWhiteSpace(setupExe) || !File.Exists(setupExe))
        {
            return GameLanguageSwitchResult.Fail("当前游戏目录内未找到自带的语言设置工具。");
        }

        var containment = ValidatePathStrictlyInsideInstallDir(game.InstallDir, setupExe);
        if (!containment.Allowed)
        {
            return GameLanguageSwitchResult.Fail(
                "为安全起见已阻止启动：语言设置工具位于游戏目录之外或存在符号链接越界。",
                containment.TechnicalReason);
        }

        try
        {
            bool started = _gogSetupLauncher(setupExe, game.InstallDir);
            if (!started)
            {
                return GameLanguageSwitchResult.Fail("未能启动游戏自带语言工具，请尝试在游戏文件夹中手动打开。");
            }

            return GameLanguageSwitchResult.Ok(
                message: "已打开游戏自带语言工具，请在工具内完成语言切换。",
                appliedLanguageCode: string.Empty,
                updatedFiles: [],
                technicalDetail: Path.GetRelativePath(game.InstallDir, setupExe));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to launch GOG language_setup.exe for game {GameId}", gameId);
            return GameLanguageSwitchResult.Fail(
                $"打开游戏自带语言工具失败：{ex.Message}",
                $"{setupExe}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="path"/> (or its canonical/link-resolved target)
    /// resides inside an official Steam <c>\steamapps\common\</c> library directory.
    /// </summary>
    public static bool IsOfficialSteamAppsPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (MatchesSteamAppsSegment(path))
        {
            return true;
        }

        try
        {
            string full = Path.GetFullPath(path);
            if (MatchesSteamAppsSegment(full))
            {
                return true;
            }

            if (Directory.Exists(full))
            {
                FileSystemInfo? resolved = new DirectoryInfo(full).ResolveLinkTarget(returnFinalTarget: true);
                if (resolved is not null && MatchesSteamAppsSegment(resolved.FullName))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Fall through to raw check already evaluated above.
        }

        return false;
    }

    /// <summary>
    /// Enforces canonical containment inside <paramref name="installDir"/> and rejects any relative traversal
    /// or reparse-point / symlink escape outside the game folder.
    /// </summary>
    public static (bool Allowed, string? TechnicalReason) ValidatePathStrictlyInsideInstallDir(
        string installDir,
        string candidatePath)
    {
        if (string.IsNullOrWhiteSpace(installDir) || string.IsNullOrWhiteSpace(candidatePath))
        {
            return (false, "InstallDir or target path is empty.");
        }

        try
        {
            string rawNormalized = candidatePath.Replace('/', '\\');
            if (rawNormalized.Split('\\', StringSplitOptions.None).Any(static seg => seg is ".." or "."))
            {
                return (false, $"Relative path traversal segment detected in '{candidatePath}'.");
            }

            string canonicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir));
            if (Directory.Exists(canonicalRoot))
            {
                FileSystemInfo? resolvedRoot = new DirectoryInfo(canonicalRoot).ResolveLinkTarget(returnFinalTarget: true);
                if (resolvedRoot is not null)
                {
                    canonicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolvedRoot.FullName));
                }
            }

            string rootPrefix = canonicalRoot + Path.DirectorySeparatorChar;
            string canonicalCandidate = Path.GetFullPath(candidatePath);

            if (!canonicalCandidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"Path '{canonicalCandidate}' escapes install directory '{canonicalRoot}'.");
            }

            // Walk every ancestor from candidate up to canonicalRoot and reject any reparse point escaping root.
            string? cursor = canonicalCandidate;
            while (!string.IsNullOrWhiteSpace(cursor)
                   && cursor.Length > canonicalRoot.Length
                   && cursor.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(cursor))
                {
                    var fi = new FileInfo(cursor);
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        FileSystemInfo? target = fi.ResolveLinkTarget(returnFinalTarget: true);
                        string? resolvedFull = target is not null ? Path.GetFullPath(target.FullName) : null;
                        if (string.IsNullOrWhiteSpace(resolvedFull)
                            || !resolvedFull.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            return (false, $"Symlink file '{cursor}' resolves outside '{canonicalRoot}'.");
                        }
                    }
                }
                else if (Directory.Exists(cursor))
                {
                    var di = new DirectoryInfo(cursor);
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        FileSystemInfo? target = di.ResolveLinkTarget(returnFinalTarget: true);
                        string? resolvedFull = target is not null
                            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.FullName))
                            : null;
                        if (string.IsNullOrWhiteSpace(resolvedFull)
                            || (!string.Equals(resolvedFull, canonicalRoot, StringComparison.OrdinalIgnoreCase)
                                && !resolvedFull.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)))
                        {
                            return (false, $"Symlink/junction directory '{cursor}' resolves outside '{canonicalRoot}'.");
                        }
                    }
                }

                cursor = Path.GetDirectoryName(cursor);
            }

            return (true, null);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return (false, $"Path validation failed: {ex.Message}");
        }
    }

    private GameLanguageInspectionResult InspectGameRecord(GameRecord game)
    {
        GameEngineKind engine = LaunchArgumentHelper.DetectEngineKind(game.InstallDir);
        IReadOnlyList<QuickLaunchArgumentPreset> presets = GetQuickLaunchPresets(engine);

        bool isOfficialSteam = game.PlatformSource == PlatformSource.SteamLocal
            || IsOfficialSteamAppsPath(game.InstallDir);

        if (isOfficialSteam)
        {
            SteamAppManifestMetadata? acfMeta = GameDirectoryScanner.TryFindAppManifestForInstallDir(
                game.InstallDir,
                game.SteamAppId);

            GameLanguageConfigTarget? steamTarget = null;
            if (acfMeta is not null)
            {
                string? normCode = GameLanguageCatalog.NormalizeSteamLanguageCode(acfMeta.Language);
                string manifestPath = acfMeta.ManifestFilePath ?? string.Empty;
                string relDisplay = !string.IsNullOrWhiteSpace(manifestPath)
                    ? Path.GetFileName(manifestPath)
                    : (acfMeta.AppId.HasValue
                        ? string.Create(CultureInfo.InvariantCulture, $"appmanifest_{acfMeta.AppId.Value}.acf")
                        : "appmanifest.acf");

                steamTarget = new GameLanguageConfigTarget
                {
                    ConfigFilePath = manifestPath,
                    RelativePath = relDisplay,
                    SourceKind = GameLanguageSourceKind.SteamOfficialAcf,
                    SourceDisplayName = "Steam 客户端语言设置",
                    SourceTechnicalName = $"Steam ACF ({relDisplay})",
                    CurrentLanguageCode = normCode,
                    CurrentLanguageRawValue = acfMeta.Language,
                    CurrentLanguageDisplayName = !string.IsNullOrWhiteSpace(normCode)
                        ? GameLanguageCatalog.GetDisplayName(normCode)
                        : null,
                    IsCompanion = false,
                    IsReadOnly = true,
                    HasBackup = false,
                };
            }

            return new GameLanguageInspectionResult
            {
                GameId = game.GameId,
                DetectedEngine = engine,
                PrimaryConfig = steamTarget,
                CompanionConfigs = [],
                GogLanguageSetupExePath = null,
                CanModify = false,
                CanRestore = false,
                CanLaunchGogLanguageSetup = false,
                IsReadOnlySteamOfficial = true,
                ModifyBlockedReason = "正版 Steam 游戏请在 Steam 客户端「属性 → 通用 → 语言」中切换，SPAWN 不会修改 Steam 游戏目录文件。",
                ModifyBlockedTechnicalReason = $"PlatformSource={game.PlatformSource}, SteamAppsReadOnly=true",
                QuickLaunchPresets = presets,
            };
        }

        if (string.IsNullOrWhiteSpace(game.InstallDir) || !Directory.Exists(game.InstallDir))
        {
            return new GameLanguageInspectionResult
            {
                GameId = game.GameId,
                DetectedEngine = engine,
                QuickLaunchPresets = presets,
                CanModify = false,
                CanRestore = false,
                CanLaunchGogLanguageSetup = false,
                ModifyBlockedReason = "找不到游戏文件夹，暂时无法读取或修改游戏语言。",
                ModifyBlockedTechnicalReason = "InstallDirMissing",
            };
        }

        string? gogSetupExe = FindGogLanguageSetupExe(game.InstallDir);
        List<GameLanguageConfigTarget> discovered = DiscoverLanguageConfigs(game);

        GameLanguageConfigTarget? primary = discovered.Count > 0 ? discovered[0] : null;
        IReadOnlyList<GameLanguageConfigTarget> companions = discovered.Count > 1
            ? discovered.Skip(1).ToArray()
            : [];

        var fenceError = EvaluateWriteFence(game);
        bool fenceAllowsWrite = fenceError is null;
        bool hasAnyBackup = (primary?.HasBackup ?? false) || companions.Any(c => c.HasBackup);

        return new GameLanguageInspectionResult
        {
            GameId = game.GameId,
            DetectedEngine = engine,
            PrimaryConfig = primary,
            CompanionConfigs = companions,
            GogLanguageSetupExePath = gogSetupExe,
            CanModify = fenceAllowsWrite && primary is not null && !primary.IsReadOnly,
            CanRestore = fenceAllowsWrite && hasAnyBackup,
            CanLaunchGogLanguageSetup = fenceAllowsWrite && !string.IsNullOrWhiteSpace(gogSetupExe),
            IsReadOnlySteamOfficial = false,
            ModifyBlockedReason = fenceError?.PlayerMessage,
            ModifyBlockedTechnicalReason = fenceError?.TechnicalReason,
            QuickLaunchPresets = presets,
        };
    }

    private (string PlayerMessage, string TechnicalReason)? EvaluateWriteFence(GameRecord game)
    {
        if (game.PlatformSource == PlatformSource.SteamLocal || IsOfficialSteamAppsPath(game.InstallDir))
        {
            return (
                "正版 Steam 游戏请在 Steam 客户端「属性 → 通用 → 语言」中切换，SPAWN 不会修改 Steam 游戏目录文件。",
                $"PlatformSource={game.PlatformSource}, OfficialSteamApps=true");
        }

        if (game.AntiCheatTier != AntiCheatTier.Tier0)
        {
            return (
                "该游戏带有反作弊或联网保护，为避免账号风险，无法修改游戏目录内的语言配置。",
                $"AntiCheatTier={game.AntiCheatTier}");
        }

        if (_launchService.GetActiveSession(game.GameId) is not null)
        {
            return (
                "游戏正在运行中，请先关闭游戏后再修改或还原语言设置。",
                "GameSessionActive=true");
        }

        if (string.IsNullOrWhiteSpace(game.InstallDir) || !Directory.Exists(game.InstallDir))
        {
            return (
                "找不到游戏文件夹，暂时无法修改语言配置。",
                "InstallDirMissing");
        }

        return null;
    }

    private static List<GameLanguageConfigTarget> DiscoverLanguageConfigs(GameRecord game)
    {
        string installDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(game.InstallDir));
        var candidates = new List<(GameLanguageConfigTarget Target, int Score, int Depth)>();

        // 1. Scan directory tree (depth 7 standard, depth 8 inside companion folders) without following reparse points.
        var opts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
        };

        var foundFilesByDir = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        void Walk(string currentDir, int depth, int effectiveMaxDepth)
        {
            try
            {
                foreach (string filePath in Directory.EnumerateFiles(currentDir, "*", opts))
                {
                    string fileName = Path.GetFileName(filePath);
                    if (IsRelevantLanguageConfigFile(fileName, currentDir, depth))
                    {
                        if (!foundFilesByDir.TryGetValue(currentDir, out var list))
                        {
                            list = [];
                            foundFilesByDir[currentDir] = list;
                        }

                        list.Add(filePath);
                    }
                }

                if (depth >= effectiveMaxDepth)
                {
                    return;
                }

                foreach (string subDir in Directory.EnumerateDirectories(currentDir, "*", opts))
                {
                    string dirName = Path.GetFileName(subDir);
                    if (SkippedHeavyAssetDirectories.Contains(dirName))
                    {
                        continue;
                    }

                    int nextMax = effectiveMaxDepth;
                    if (depth == 0 && CompanionDirectoryNames.Contains(dirName))
                    {
                        nextMax = Math.Max(effectiveMaxDepth, CompanionMaxScanDepth);
                    }
                    else if (dirName.Equals("Engine", StringComparison.OrdinalIgnoreCase)
                             || dirName.Equals("Steamworks", StringComparison.OrdinalIgnoreCase)
                             || dirName.StartsWith("Steamv", StringComparison.OrdinalIgnoreCase))
                    {
                        nextMax = Math.Min(10, Math.Max(effectiveMaxDepth, depth + 6));
                    }

                    Walk(subDir, depth + 1, nextMax);
                }
            }
            catch
            {
                // Ignore inaccessible directories.
            }
        }

        Walk(installDir, 0, StandardMaxScanDepth);

        string? exeDirRel = ResolveNormalizedExeDirectory(game.ExecutableRelPath);

        foreach (var (dirPath, filePaths) in foundFilesByDir)
        {
            string dirName = Path.GetFileName(dirPath);

            if (dirName.Equals("steam_settings", StringComparison.OrdinalIgnoreCase))
            {
                AddSteamSettingsCandidate(installDir, dirPath, filePaths, exeDirRel, candidates);
                continue;
            }

            foreach (string filePath in filePaths)
            {
                string fileName = Path.GetFileName(filePath);
                GameLanguageSourceKind kind = ClassifyConfigFileName(fileName, inSteamSettings: false);
                if (kind == GameLanguageSourceKind.None)
                {
                    continue;
                }

                if (kind == GameLanguageSourceKind.GogOfflineInfo && !string.Equals(dirPath, installDir, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                AddCandidate(installDir, filePath, kind, supportedLanguages: [], exeDirRel, candidates);
            }
        }

        return candidates
            .OrderBy(c => c.Target.IsCompanion ? 1 : 0)
            .ThenByDescending(c => c.Score)
            .ThenBy(c => c.Depth)
            .ThenBy(c => c.Target.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(c => c.Target)
            .ToList();
    }

    private static void AddSteamSettingsCandidate(
        string installDir,
        string steamSettingsDir,
        List<string> filesInDir,
        string? exeDirRel,
        List<(GameLanguageConfigTarget Target, int Score, int Depth)> candidates)
    {
        IReadOnlyList<string> supportedLangs = GameLanguageConfigPatcher.ReadSupportedLanguagesTxt(steamSettingsDir);

        string? userIni = filesInDir.FirstOrDefault(
            f => Path.GetFileName(f).Equals("configs.user.ini", StringComparison.OrdinalIgnoreCase));
        if (userIni is not null)
        {
            AddCandidate(installDir, userIni, GameLanguageSourceKind.GbeFork, supportedLangs, exeDirRel, candidates);
            return;
        }

        string? forceLang = filesInDir.FirstOrDefault(
            f => Path.GetFileName(f).Equals("force_language.txt", StringComparison.OrdinalIgnoreCase));
        if (forceLang is not null)
        {
            AddCandidate(installDir, forceLang, GameLanguageSourceKind.GoldbergLegacy, supportedLangs, exeDirRel, candidates);
            return;
        }

        string? legacyLang = filesInDir.FirstOrDefault(
            f => Path.GetFileName(f).Equals("language.txt", StringComparison.OrdinalIgnoreCase));
        if (legacyLang is not null)
        {
            AddCandidate(installDir, legacyLang, GameLanguageSourceKind.GoldbergLegacy, supportedLangs, exeDirRel, candidates);
            return;
        }

        // Modern gbe_fork folder may ship configs.main.ini / configs.app.ini without configs.user.ini yet.
        bool hasModernGbeConfig = filesInDir.Any(f =>
        {
            string name = Path.GetFileName(f);
            return name.Equals("configs.main.ini", StringComparison.OrdinalIgnoreCase)
                   || name.Equals("configs.app.ini", StringComparison.OrdinalIgnoreCase)
                   || name.Equals("configs.overlay.ini", StringComparison.OrdinalIgnoreCase);
        });

        if (hasModernGbeConfig)
        {
            string virtualUserIni = Path.Combine(steamSettingsDir, "configs.user.ini");
            AddCandidate(installDir, virtualUserIni, GameLanguageSourceKind.GbeFork, supportedLangs, exeDirRel, candidates);
        }
    }

    private static void AddCandidate(
        string installDir,
        string configFilePath,
        GameLanguageSourceKind kind,
        IReadOnlyList<string> supportedLanguages,
        string? exeDirRel,
        List<(GameLanguageConfigTarget Target, int Score, int Depth)> candidates)
    {
        string relPath = Path.GetRelativePath(installDir, configFilePath).Replace('/', '\\');
        string[] segments = relPath.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        int depth = Math.Max(0, segments.Length - 1);

        (bool isCompanion, string? companionLabel) = ClassifyCompanionFolder(segments);
        (string? rawVal, string? normCode) = GameLanguageConfigPatcher.ReadLanguage(configFilePath, kind);
        bool hasBackup = File.Exists(GameLanguageConfigPatcher.GetBackupPath(configFilePath));

        string fileName = Path.GetFileName(configFilePath);
        string sourceDisplayName = GetFriendlySourceDisplayName(kind);
        string sourceTechnicalName = GetTechnicalSourceName(kind, fileName);

        var target = new GameLanguageConfigTarget
        {
            ConfigFilePath = configFilePath,
            RelativePath = relPath,
            SourceKind = kind,
            SourceDisplayName = sourceDisplayName,
            SourceTechnicalName = sourceTechnicalName,
            CurrentLanguageCode = normCode,
            CurrentLanguageRawValue = rawVal,
            CurrentLanguageDisplayName = !string.IsNullOrWhiteSpace(normCode)
                ? GameLanguageCatalog.GetDisplayName(normCode)
                : null,
            IsCompanion = isCompanion,
            CompanionLabel = companionLabel,
            IsReadOnly = false,
            HasBackup = hasBackup,
            SupportedLanguageCodes = supportedLanguages,
        };

        int score = ComputeCandidatePriorityScore(configFilePath, relPath, kind, isCompanion, exeDirRel);
        candidates.Add((target, score, depth));
    }

    private static int ComputeCandidatePriorityScore(
        string configFilePath,
        string relPath,
        GameLanguageSourceKind kind,
        bool isCompanion,
        string? exeDirRel)
    {
        int score = 0;

        if (!isCompanion)
        {
            score += 10_000;
        }

        // Prefer configs co-located with steam_api64.dll / steam_api.dll.
        string? configDir = Path.GetDirectoryName(configFilePath);
        string? dllProbeDir = configDir is not null
            && string.Equals(Path.GetFileName(configDir), "steam_settings", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(configDir)
            : configDir;

        if (!string.IsNullOrWhiteSpace(dllProbeDir))
        {
            if (File.Exists(Path.Combine(dllProbeDir, "steam_api64.dll")))
            {
                score += 600;
            }
            else if (File.Exists(Path.Combine(dllProbeDir, "steam_api.dll")))
            {
                score += 500;
            }
        }

        // Prefer configs in or adjacent to the game executable's folder.
        string configRelDir = Path.GetDirectoryName(relPath)?.Replace('/', '\\') ?? string.Empty;
        string effectiveRelDir = configRelDir.EndsWith(@"\steam_settings", StringComparison.OrdinalIgnoreCase)
            ? configRelDir[..^@"\steam_settings".Length]
            : (configRelDir.Equals("steam_settings", StringComparison.OrdinalIgnoreCase) ? string.Empty : configRelDir);

        if (exeDirRel is not null)
        {
            if (string.Equals(effectiveRelDir, exeDirRel, StringComparison.OrdinalIgnoreCase))
            {
                score += 1_000;
            }
            else if (!string.IsNullOrEmpty(exeDirRel)
                     && (effectiveRelDir.StartsWith(exeDirRel + "\\", StringComparison.OrdinalIgnoreCase)
                         || exeDirRel.StartsWith(effectiveRelDir + "\\", StringComparison.OrdinalIgnoreCase)))
            {
                score += 350;
            }
        }

        // Source specificity ranking (dedicated emulator configs > generic > GOG JSON fallback).
        score += kind switch
        {
            GameLanguageSourceKind.GbeFork => 300,
            GameLanguageSourceKind.GoldbergLegacy => 260,
            GameLanguageSourceKind.Tenoke => 250,
            GameLanguageSourceKind.CodexRune => 240,
            GameLanguageSourceKind.OnlineFix => 230,
            GameLanguageSourceKind.FairLight => 220,
            GameLanguageSourceKind.SmartSteamEmu => 210,
            GameLanguageSourceKind.Ali213 => 200,
            GameLanguageSourceKind.ThreeDm => 190,
            GameLanguageSourceKind.GenericSteamEmu => 150,
            GameLanguageSourceKind.GogOfflineInfo => 120,
            _ => 0,
        };

        return score;
    }

    private static (bool IsCompanion, string? CompanionLabel) ClassifyCompanionFolder(string[] relativeSegments)
    {
        // Only check directory segments (exclude the filename itself).
        for (int i = 0; i < relativeSegments.Length - 1; i++)
        {
            string seg = relativeSegments[i];
            if (!CompanionDirectoryNames.Contains(seg))
            {
                continue;
            }

            string label = seg.ToLowerInvariant() switch
            {
                "artbook" or "digitalartbook" => "数字画集",
                "soundtrack" or "minisoundtrack" or "ost" or "_ost" => "原声音乐",
                "bonus" or "bonuscontent" or "extras" or "extra" => "特典内容",
                "redist" or "_commonredist" or "commonredist" or "redistributables" => "运行库组件",
                "launcher" => "附加启动器",
                _ => seg,
            };

            return (true, label);
        }

        return (false, null);
    }

    private static bool IsRelevantLanguageConfigFile(string fileName, string currentDir, int depth)
    {
        string dirName = Path.GetFileName(currentDir);
        if (dirName.Equals("steam_settings", StringComparison.OrdinalIgnoreCase))
        {
            return fileName.Equals("configs.user.ini", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("force_language.txt", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("language.txt", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("configs.main.ini", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("configs.app.ini", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("configs.overlay.ini", StringComparison.OrdinalIgnoreCase);
        }

        if (depth == 0 && GogInfoFileNameRegex().IsMatch(fileName))
        {
            return true;
        }

        return ClassifyConfigFileName(fileName, inSteamSettings: false) != GameLanguageSourceKind.None;
    }

    private static GameLanguageSourceKind ClassifyConfigFileName(string fileName, bool inSteamSettings)
    {
        if (inSteamSettings)
        {
            if (fileName.Equals("configs.user.ini", StringComparison.OrdinalIgnoreCase))
            {
                return GameLanguageSourceKind.GbeFork;
            }

            if (fileName.Equals("force_language.txt", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("language.txt", StringComparison.OrdinalIgnoreCase))
            {
                return GameLanguageSourceKind.GoldbergLegacy;
            }

            return GameLanguageSourceKind.None;
        }

        if (GogInfoFileNameRegex().IsMatch(fileName))
        {
            return GameLanguageSourceKind.GogOfflineInfo;
        }

        return fileName.ToLowerInvariant() switch
        {
            "steam_emu.ini" or "codex.ini" or "rune.ini" => GameLanguageSourceKind.CodexRune,
            "tenoke.ini" => GameLanguageSourceKind.Tenoke,
            "flt.ini" => GameLanguageSourceKind.FairLight,
            "smartsteamemu.ini" => GameLanguageSourceKind.SmartSteamEmu,
            "onlinefix.ini" => GameLanguageSourceKind.OnlineFix,
            "ali213.ini" or "valve.ini" => GameLanguageSourceKind.Ali213,
            "3dmgame.ini" => GameLanguageSourceKind.ThreeDm,
            "steam_api.ini" or "skidrow.ini" or "hlm.ini" or "ds.ini" or "cream_api.ini" => GameLanguageSourceKind.GenericSteamEmu,
            _ => GameLanguageSourceKind.None,
        };
    }

    private static string GetFriendlySourceDisplayName(GameLanguageSourceKind kind) =>
        kind switch
        {
            GameLanguageSourceKind.GogOfflineInfo => "GOG 离线版语言配置",
            GameLanguageSourceKind.SteamOfficialAcf => "Steam 客户端语言设置",
            GameLanguageSourceKind.None => "未找到可修改的语言配置",
            _ => "离线单机语言配置",
        };

    private static string GetTechnicalSourceName(GameLanguageSourceKind kind, string fileName) =>
        kind switch
        {
            GameLanguageSourceKind.GbeFork => $"gbe_fork ({fileName})",
            GameLanguageSourceKind.GoldbergLegacy => $"Goldberg Legacy ({fileName})",
            GameLanguageSourceKind.CodexRune => $"CODEX/RUNE ({fileName})",
            GameLanguageSourceKind.Tenoke => $"TENOKE TOML ({fileName})",
            GameLanguageSourceKind.FairLight => $"FLT ({fileName})",
            GameLanguageSourceKind.SmartSteamEmu => $"SmartSteamEmu ({fileName})",
            GameLanguageSourceKind.OnlineFix => $"Online-Fix ({fileName})",
            GameLanguageSourceKind.Ali213 => $"ALI213 ({fileName})",
            GameLanguageSourceKind.ThreeDm => $"3DM ({fileName})",
            GameLanguageSourceKind.GenericSteamEmu => $"Steam Emu ({fileName})",
            GameLanguageSourceKind.GogOfflineInfo => $"GOG Info ({fileName})",
            GameLanguageSourceKind.SteamOfficialAcf => $"Steam ACF ({fileName})",
            _ => fileName,
        };

    private static string? FindGogLanguageSetupExe(string? installDir)
    {
        if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir))
        {
            return null;
        }

        string candidate = Path.Combine(installDir, "language_setup.exe");
        return File.Exists(candidate) ? candidate : null;
    }

    private static string? ResolveNormalizedExeDirectory(string? executableRelPath)
    {
        if (string.IsNullOrWhiteSpace(executableRelPath))
        {
            return null;
        }

        string normalized = executableRelPath.Trim().Replace('/', '\\');
        return Path.GetDirectoryName(normalized) ?? string.Empty;
    }

    private static bool MatchesSteamAppsSegment(string rawPath)
    {
        string normalized = rawPath.Replace('/', '\\');
        return normalized.Contains(@"\steamapps\common\", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(@"\steamapps\common", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LaunchGogSetupProcess(string exePath, string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = true,
        };
        return Process.Start(psi) is not null;
    }
}
