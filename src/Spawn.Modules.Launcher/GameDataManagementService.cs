using System.Globalization;
using System.IO.Hashing;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using Spawn.Contracts;
using Spawn.Core;

namespace Spawn.Modules.Launcher;

/// <summary>
/// Discovers, safely backs up, cleans, and restores per-game saves, offline emulator achievement files,
/// configuration/logs, and <c>HKCU</c> registry keys (<see cref="IGameDataManagementService"/>).
/// </summary>
public sealed class GameDataManagementService : IGameDataManagementService
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly SpawnDatabase _database;
    private readonly SpawnPaths _paths;
    private readonly IGameLaunchService _launchService;
    private readonly IServiceProvider? _serviceProvider;
    private readonly HttpClient _httpClient;
    private readonly GameDataManagementOptions _options;
    private readonly ISteamClientLocator? _steamClientLocator;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<GameDataManagementService> _logger;

    public GameDataManagementService(
        SpawnDatabase database,
        SpawnPaths paths,
        IGameLaunchService launchService,
        IServiceProvider? serviceProvider = null,
        HttpClient? httpClient = null,
        GameDataManagementOptions? options = null,
        TimeProvider? timeProvider = null,
        ILogger<GameDataManagementService>? logger = null,
        ISteamClientLocator? steamClientLocator = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(launchService);

        _database = database;
        _paths = paths;
        _launchService = launchService;
        _serviceProvider = serviceProvider;
        _options = options ?? new GameDataManagementOptions();
        _steamClientLocator = steamClientLocator;
        _httpClient = _options.HttpMessageHandlerOverride is not null
            ? PcGamingWikiRuleParser.CreateHttpClient(_options.HttpMessageHandlerOverride, disposeHandler: false)
            : (httpClient ?? GameArtworkExtractor.CreateDefaultHttpClient());
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<GameDataManagementService>.Instance;
    }

    private async Task<GameDataManagementOptions> ResolveEffectiveOptionsAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_options.SteamInstallDirOverride))
        {
            return _options;
        }

        string? dbSteamOverride = null;
        try
        {
            dbSteamOverride = await _database.GetSteamInstallDirectoryOverrideAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Ignore best-effort settings lookup failure.
        }

        if (string.IsNullOrWhiteSpace(dbSteamOverride) && _steamClientLocator is null)
        {
            return _options;
        }

        return _options.WithEffectiveSteamConfiguration(dbSteamOverride, _steamClientLocator);
    }

    public async Task<IReadOnlyList<GameDataEntryDto>> InspectGameDataAsync(
        string gameId,
        bool refreshOnlineRules = false,
        CancellationToken cancellationToken = default)
    {
        var (entries, _, _) = await InspectGameDataInternalAsync(gameId, refreshOnlineRules, cancellationToken)
            .ConfigureAwait(false);
        return entries;
    }

    private async Task<(IReadOnlyList<GameDataEntryDto> Entries, HashSet<string> TrustedRuleEntryIds, HashSet<string> UserCustomEntryIds)>
        InspectGameDataInternalAsync(
            string gameId,
            bool refreshOnlineRules,
            CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return ([], new HashSet<string>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        var game = await _database.GetGameByIdAsync(gameId, cancellationToken).ConfigureAwait(false);
        if (game is null)
        {
            return ([], new HashSet<string>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        var effectiveOptions = await ResolveEffectiveOptionsAsync(cancellationToken).ConfigureAwait(false);
        var identity = await BuildTargetIdentityAsync(game, cancellationToken).ConfigureAwait(false);
        var builder = new CandidateListBuilder(game.GameId, game.InstallDir, identity, _paths, effectiveOptions);

        // 1. PCGamingWiki online + SQLite cached rules.
        var pcgwRules = await ResolvePcGamingWikiRulesAsync(game, identity, refreshOnlineRules, cancellationToken)
            .ConfigureAwait(false);
        foreach (var rawRule in pcgwRules)
        {
            foreach (var (effCategory, resolvedPath) in PcGamingWikiRuleParser.ExpandTemplateRule(rawRule, game.InstallDir, effectiveOptions, identity))
            {
                builder.TryAdd(
                    category: effCategory,
                    sourceRule: GameDataSourceRule.PCGamingWiki,
                    sourceLabel: "PCGamingWiki",
                    pathOrRegistryKey: resolvedPath,
                    description: effCategory == GameDataCategory.ConfigAndLogs ? "PCGamingWiki 配置与日志位置" : "PCGamingWiki 已知存档数据位置",
                    defaultSelected: effCategory != GameDataCategory.ConfigAndLogs);
            }
        }

        // 1b. SQLite Ludusavi rules (ludusavi_rules) & user-configured custom locations (save_custom_locations).
        await AddLudusaviAndCustomLocationsAsync(game, identity, effectiveOptions, builder, cancellationToken)
            .ConfigureAwait(false);

        // 2. Zero-config Unity & Unreal Engine inference.
        AddUnityEngineLocations(game, effectiveOptions, builder);
        AddUnrealEngineLocations(game, identity, effectiveOptions, builder);

        // 3. Publisher-customized Documents / LocalAppData & Social Club locations (e.g., Rockstar Games, My Games).
        AddPublisherAndSocialClubLocations(game, identity, effectiveOptions, builder);

        // 4. Steam local userdata\<uid>\<AppId>\{remote, local, remotecache.vdf} offline save discovery.
        AddSteamUserdataLocations(game, identity, builder, effectiveOptions);

        // 5. Offline Steam Emulators (CODEX, RUNE, PLAZA, Goldberg, gbe_fork, TENOKE, Online-Fix, ALI213, 3DM, SSE, EMPRESS, RLD!, FLT, SKIDROW, Hoodlum, Razor1911, CreamAPI, GreenLuma + dynamic Steam\<Group>\<AppId> + INI custom paths + sibling residuals).
        AddSteamEmulatorLocations(game, identity, effectiveOptions, builder);

        // 6. Native / DRM-free game save & config rules (e.g., LIMBO GOG 1724299977 + in-game portable folders).
        AddNativeAndPortableLocations(game, effectiveOptions, builder);

        // 7. Existing-only known Windows data roots & HKCU registry fallback (strictly gated by GameDataSafetyFence,
        //    so saves under LocalLow / Saved Games / AppData / Documents are still found offline or after InstallDir removal).
        AddKnownRootAndRegistryFallbackLocations(game, identity, effectiveOptions, builder, _paths);

        return (builder.BuildSorted(), builder.TrustedRuleEntryIds, builder.UserCustomEntryIds);
    }

    public async Task<IReadOnlyList<GameDataEntryDto>> EnumerateSaveLocationsAsync(
        string gameId,
        bool refreshOnlineRules = false,
        CancellationToken cancellationToken = default)
    {
        var all = await InspectGameDataAsync(gameId, refreshOnlineRules, cancellationToken).ConfigureAwait(false);
        var safeExisting = all
            .Where(e => e.Exists
                        && e.IsSafeToClean
                        && (e.Category == GameDataCategory.SaveData || e.Category == GameDataCategory.RegistryData))
            .ToList();

        return DeduplicateNestedFilesystemTargets(safeExisting);
    }

    public async Task<GameDataSafetyCheckResult> ValidateSaveRestoreTargetAsync(
        string gameId,
        string pathOrRegistryKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameId) || string.IsNullOrWhiteSpace(pathOrRegistryKey))
        {
            return new GameDataSafetyCheckResult(false, "游戏标识或恢复目标路径为空。");
        }

        var game = await _database.GetGameByIdAsync(gameId, cancellationToken).ConfigureAwait(false);
        if (game is null)
        {
            return new GameDataSafetyCheckResult(false, "未在游戏库中找到该游戏记录。");
        }

        string trimmed = pathOrRegistryKey.Trim();
        if (trimmed.Contains('\0', StringComparison.Ordinal)
            || trimmed.Contains('*', StringComparison.Ordinal)
            || trimmed.Contains('?', StringComparison.Ordinal))
        {
            return new GameDataSafetyCheckResult(false, $"安全围栏拦截：恢复目标包含非法字符或通配符：{pathOrRegistryKey}");
        }

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return new GameDataSafetyCheckResult(false, $"安全围栏拦截：禁止向设备路径或 UNC 共享路径恢复存档：{pathOrRegistryKey}");
        }

        string[] rawSegments = trimmed.Split(['\\', '/'], StringSplitOptions.None);
        if (rawSegments.Any(static s => s is ".." or "."))
        {
            return new GameDataSafetyCheckResult(false, $"安全围栏已拦截含相对跳转段的目标路径：{pathOrRegistryKey}");
        }

        var identity = await BuildTargetIdentityAsync(game, cancellationToken).ConfigureAwait(false);

        if (LooksLikeRegistryKeyPath(trimmed))
        {
            var (safe, subKey, reason) = GameDataSafetyFence.ValidateRegistryTarget(trimmed, _options);
            if (!safe || string.IsNullOrWhiteSpace(subKey))
            {
                return new GameDataSafetyCheckResult(false, reason ?? $"安全围栏拦截了不安全的注册表恢复目标：{pathOrRegistryKey}");
            }

            string canonicalReg = @"HKCU\" + subKey;
            string prefix = (string.IsNullOrWhiteSpace(_options.HkcuSoftwarePrefix)
                ? "Software"
                : _options.HkcuSoftwarePrefix.Trim('\\')) + @"\";
            string remainder = subKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? subKey[prefix.Length..]
                : subKey;

            string[] regSegments = remainder.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (regSegments.Any(seg => GameDataSafetyFence.IsGameSpecificSegment(seg, identity)))
            {
                return new GameDataSafetyCheckResult(true);
            }

            var discovered = await InspectGameDataAsync(gameId, refreshOnlineRules: false, cancellationToken).ConfigureAwait(false);
            foreach (var loc in discovered)
            {
                if (!loc.IsSafeToClean || !loc.IsRegistryEntry || string.IsNullOrWhiteSpace(loc.PathOrRegistryKey))
                {
                    continue;
                }

                var (locSafe, locSubKey, _) = GameDataSafetyFence.ValidateRegistryTarget(loc.PathOrRegistryKey, _options);
                if (!locSafe || string.IsNullOrWhiteSpace(locSubKey))
                {
                    continue;
                }

                string canonicalLoc = @"HKCU\" + locSubKey;
                if (string.Equals(canonicalReg, canonicalLoc, StringComparison.OrdinalIgnoreCase)
                    || canonicalReg.StartsWith(canonicalLoc + @"\", StringComparison.OrdinalIgnoreCase))
                {
                    return new GameDataSafetyCheckResult(true);
                }
            }

            return new GameDataSafetyCheckResult(false, $"安全围栏拦截：注册表恢复目标不在当前游戏存档范围内：{pathOrRegistryKey}");
        }

        if (!Path.IsPathFullyQualified(trimmed))
        {
            return new GameDataSafetyCheckResult(false, $"恢复目标必须为绝对路径：{pathOrRegistryKey}");
        }

        string normalizedTarget;
        try
        {
            normalizedTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new GameDataSafetyCheckResult(false, $"非法的恢复目标路径：{pathOrRegistryKey}");
        }

        var effectiveOptions = await ResolveEffectiveOptionsAsync(cancellationToken).ConfigureAwait(false);
        var (fsSafe, fsReason) = GameDataSafetyFence.ValidateFilesystemTarget(
            normalizedTarget,
            game.InstallDir,
            identity,
            _paths,
            effectiveOptions);
        if (!fsSafe)
        {
            return new GameDataSafetyCheckResult(false, fsReason ?? $"安全围栏拦截了不安全的文件恢复目标：{pathOrRegistryKey}");
        }

        if (ContainsDisallowedReparsePointOrSubtree(normalizedTarget, game.InstallDir, identity, effectiveOptions))
        {
            return new GameDataSafetyCheckResult(false, $"安全围栏拦截：禁止向符号链接或目录联接点恢复存档：{pathOrRegistryKey}");
        }

        return new GameDataSafetyCheckResult(true);
    }

    public async Task<GameDataCleanResult> CleanGameDataAsync(
        GameDataCleanRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.GameId))
        {
            return GameDataCleanResult.Fail("游戏标识不能为空。");
        }

        var game = await _database.GetGameByIdAsync(request.GameId, cancellationToken).ConfigureAwait(false);
        if (game is null)
        {
            return GameDataCleanResult.Fail("未在游戏库中找到该游戏记录。");
        }

        // Safety Check 1: Refuse cleaning while the game is actively running!
        if (IsGameCurrentlyRunning(game))
        {
            return GameDataCleanResult.Fail($"《{game.Title}》当前正在运行中，请先关闭游戏后再执行数据清理。");
        }

        var effectiveOptions = await ResolveEffectiveOptionsAsync(cancellationToken).ConfigureAwait(false);
        var identity = await BuildTargetIdentityAsync(game, cancellationToken).ConfigureAwait(false);
        var (discovered, trustedRuleEntryIds, userCustomEntryIds) = await InspectGameDataInternalAsync(
            game.GameId,
            refreshOnlineRules: false,
            cancellationToken).ConfigureAwait(false);
        var entryById = discovered.ToDictionary(e => e.EntryId, StringComparer.OrdinalIgnoreCase);

        var requestedIds = request.EntryIds ?? [];
        var selectedEntries = new List<GameDataEntryDto>();
        var warnings = new List<string>();

        foreach (string id in requestedIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (entryById.TryGetValue(id, out var entry))
            {
                selectedEntries.Add(entry);
            }
            else if (id.Contains(Path.DirectorySeparatorChar) || id.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase) || id.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase))
            {
                // Defense-in-depth if a caller passed a raw path directly as an EntryId: run full safety fence!
                bool isReg = id.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase) || id.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase);
                var (safe, reason) = isReg
                    ? MapRegValidation(GameDataSafetyFence.ValidateRegistryTarget(id, effectiveOptions))
                    : GameDataSafetyFence.ValidateFilesystemTarget(id, game.InstallDir, identity, _paths, effectiveOptions);

                if (!safe)
                {
                    return GameDataCleanResult.Fail(reason ?? $"安全围栏已拦截不安全路径：{id}");
                }

                if (!isReg && ContainsDisallowedReparsePointOrSubtree(id, game.InstallDir, identity, effectiveOptions))
                {
                    return GameDataCleanResult.Fail($"安全围栏拦截：目标包含符号链接或 NTFS 目录联接点 (ReparsePoint)，禁止清理：{id}");
                }
            }
        }

        // Re-validate every selected entry through the safety fence before touching disk or registry!
        var validatedEntries = new List<GameDataEntryDto>();
        foreach (var entry in selectedEntries)
        {
            if (!entry.IsSafeToClean)
            {
                warnings.Add(entry.SafetyNote ?? $"已跳过受保护路径：{entry.PathOrRegistryKey}");
                continue;
            }

            if (entry.IsRegistryEntry)
            {
                var (safe, _, reason) = GameDataSafetyFence.ValidateRegistryTarget(entry.PathOrRegistryKey, effectiveOptions);
                if (!safe)
                {
                    warnings.Add(reason ?? $"注册表安全围栏拦截：{entry.PathOrRegistryKey}");
                    continue;
                }
            }
            else
            {
                bool isTrustedRule = trustedRuleEntryIds.Contains(entry.EntryId);
                bool isUserCustom = userCustomEntryIds.Contains(entry.EntryId);
                var (safe, reason) = isTrustedRule
                    ? GameDataSafetyFence.ValidateTrustedSaveTarget(
                        entry.PathOrRegistryKey,
                        game.InstallDir,
                        _paths,
                        effectiveOptions,
                        isUserCustomPath: isUserCustom)
                    : GameDataSafetyFence.ValidateFilesystemTarget(
                        entry.PathOrRegistryKey,
                        game.InstallDir,
                        identity,
                        _paths,
                        effectiveOptions);
                if (!safe)
                {
                    warnings.Add(reason ?? $"文件系统安全围栏拦截：{entry.PathOrRegistryKey}");
                    continue;
                }

                if (ContainsDisallowedReparsePointOrSubtree(entry.PathOrRegistryKey, game.InstallDir, identity, effectiveOptions))
                {
                    warnings.Add($"安全围栏拦截：目标路径或其子目录包含符号链接/NTFS 目录联接点 (ReparsePoint)，已拒绝递归删除：{entry.PathOrRegistryKey}");
                    continue;
                }
            }

            validatedEntries.Add(entry);
        }

        if (selectedEntries.Count > 0 && validatedEntries.Count == 0 && !request.ResetSpawnAchievementsAndPlaytime)
        {
            return GameDataCleanResult.Fail(
                warnings.Count > 0 ? warnings[0] : "所选条目均被安全围栏保护，未执行删除。",
                warnings);
        }

        // Deduplicate nested filesystem entries so parent directories aren't processed twice with children.
        var deduplicatedEntries = DeduplicateNestedFilesystemTargets(validatedEntries);
        var existingToClean = deduplicatedEntries.Where(e => DoesTargetCurrentlyExist(e)).ToList();

        DateTimeOffset now = _timeProvider.GetUtcNow();
        string snapshotId = $"{now:yyyyMMddHHmmssfff}-{SpawnId.NewUlid(now)[..8]}";
        string gameTrashRoot = _paths.GetGameTrashDirectory(game.GameId);
        string snapshotDir = Path.Combine(gameTrashRoot, snapshotId);

        UndoManifestModel? manifest = null;
        var backedUpItems = new List<UndoManifestItem>();
        long totalBytesProcessed = 0;

        bool shouldWriteBackup = request.CreateUndoBackup
                                 && (existingToClean.Count > 0 || request.ResetSpawnAchievementsAndPlaytime);

        SpawnLedgerBackupModel? ledgerBackup = null;
        if (request.ResetSpawnAchievementsAndPlaytime && shouldWriteBackup)
        {
            var prevSessions = await _database.GetPlaySessionsByGameAsync(game.GameId, limit: 1000, cancellationToken)
                .ConfigureAwait(false);
            var prevUnlocks = await _database.GetAchievementUnlocksAsync(game.GameId, cancellationToken)
                .ConfigureAwait(false);

            ledgerBackup = new SpawnLedgerBackupModel
            {
                TotalActiveSec = game.TotalActiveSec,
                TotalBackgroundSec = game.TotalBackgroundSec,
                TotalAfkSec = game.TotalAfkSec,
                LastPlayedUtc = game.LastPlayedUtc,
                PlaySessions = [.. prevSessions],
                AchievementUnlocks = [.. prevUnlocks],
            };
        }

        // Crash-safe journal: the undo manifest is written as "pending" BEFORE anything is touched and rewritten after
        // every backed-up / removed item, so a power loss or crash mid-cleanup always leaves a restorable snapshot.
        string manifestPath = Path.Combine(snapshotDir, "manifest.json");
        if (shouldWriteBackup)
        {
            Directory.CreateDirectory(snapshotDir);
            manifest = new UndoManifestModel
            {
                SnapshotId = snapshotId,
                GameId = game.GameId,
                CreatedUtc = now,
                Status = UndoManifestStatus.Pending,
                IncludedSpawnStateReset = request.ResetSpawnAchievementsAndPlaytime,
                Items = backedUpItems,
                SpawnLedgerBackup = ledgerBackup,
            };

            try
            {
                await WriteManifestAtomicAsync(manifestPath, manifest, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDeleteDirectoryIfCompletelyEmpty(snapshotDir);
                return GameDataCleanResult.Fail($"无法写入可撤销回收清单，已中止清理且未删除任何数据：{ex.Message}");
            }
        }

        int affectedCount = 0;
        var emptyEmulatorParentDirsToPrune = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < existingToClean.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = existingToClean[i];
            UndoManifestItem? journalItem = null;

            try
            {
                if (entry.IsRegistryEntry)
                {
                    var (safe, subKey, _) = GameDataSafetyFence.ValidateRegistryTarget(entry.PathOrRegistryKey, effectiveOptions);
                    if (!safe || string.IsNullOrWhiteSpace(subKey))
                    {
                        continue;
                    }

                    using var opened = Registry.CurrentUser.OpenSubKey(subKey, writable: false);
                    if (opened is null)
                    {
                        continue;
                    }

                    var exportedTree = ExportRegistryTree(opened);
                    string regJson = JsonSerializer.Serialize(exportedTree, ManifestJsonOptions);
                    long regBytes = Encoding.UTF8.GetByteCount(regJson);

                    if (shouldWriteBackup)
                    {
                        string regRel = Path.Combine("registry", $"reg_{i:D3}.json");
                        string regDest = Path.Combine(snapshotDir, regRel);
                        Directory.CreateDirectory(Path.GetDirectoryName(regDest)!);
                        await File.WriteAllTextAsync(regDest, regJson, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

                        journalItem = new UndoManifestItem
                        {
                            EntryId = entry.EntryId,
                            Category = entry.Category,
                            TargetKind = "RegistryKey",
                            OriginalPathOrKey = @"HKCU\" + subKey,
                            RegistrySubKey = subKey,
                            BackupRelPath = regRel,
                            SizeBytes = regBytes,
                        };
                        await AppendJournalItemAsync(manifestPath, manifest!, journalItem, totalBytesProcessed, cancellationToken).ConfigureAwait(false);
                    }

                    opened.Close();
                    Registry.CurrentUser.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false);
                    affectedCount++;
                    totalBytesProcessed += regBytes;
                    await MarkJournalItemRemovedAsync(manifestPath, manifest, journalItem, totalBytesProcessed).ConfigureAwait(false);
                }
                else if (Directory.Exists(entry.PathOrRegistryKey))
                {
                    if (ContainsDisallowedReparsePointOrSubtree(entry.PathOrRegistryKey, game.InstallDir, identity, effectiveOptions))
                    {
                        warnings.Add($"安全围栏拦截：清理执行前检测到目标或其子目录含符号链接/NTFS 目录联接点 (ReparsePoint)，已跳过：{entry.PathOrRegistryKey}");
                        continue;
                    }

                    var (_, dirBytes, _) = InspectFilesystemStats(entry.PathOrRegistryKey);
                    bool isTrustedDir = trustedRuleEntryIds.Contains(entry.EntryId);
                    bool isCustomDir = userCustomEntryIds.Contains(entry.EntryId);
                    if (shouldWriteBackup)
                    {
                        string dirRel = Path.Combine("files", $"dir_{i:D3}");
                        string dirDest = Path.Combine(snapshotDir, dirRel);
                        CopyDirectoryRecursive(entry.PathOrRegistryKey, dirDest);

                        journalItem = new UndoManifestItem
                        {
                            EntryId = entry.EntryId,
                            Category = entry.Category,
                            TargetKind = "Directory",
                            OriginalPathOrKey = entry.PathOrRegistryKey,
                            BackupRelPath = dirRel,
                            SizeBytes = dirBytes,
                            IsTrustedRule = isTrustedDir,
                            IsUserCustomPath = isCustomDir,
                        };
                        await AppendJournalItemAsync(manifestPath, manifest!, journalItem, totalBytesProcessed, cancellationToken).ConfigureAwait(false);
                    }

                    // Re-check immediately prior to deletion in case a junction was mounted concurrently.
                    if (ContainsDisallowedReparsePointOrSubtree(entry.PathOrRegistryKey, game.InstallDir, identity, effectiveOptions))
                    {
                        warnings.Add($"安全围栏拦截：删除前检测到目录包含 NTFS 目录联接点 (ReparsePoint)，已拒绝递归删除：{entry.PathOrRegistryKey}");
                        continue;
                    }

                    DeleteDirectorySafely(entry.PathOrRegistryKey);
                    TrackPotentialEmptyCleanupParent(entry, game, identity, emptyEmulatorParentDirsToPrune, effectiveOptions);
                    affectedCount++;
                    totalBytesProcessed += dirBytes;
                    await MarkJournalItemRemovedAsync(manifestPath, manifest, journalItem, totalBytesProcessed).ConfigureAwait(false);
                }
                else if (File.Exists(entry.PathOrRegistryKey))
                {
                    if (ContainsDisallowedReparsePointOrSubtree(entry.PathOrRegistryKey, game.InstallDir, identity, effectiveOptions))
                    {
                        warnings.Add($"安全围栏拦截：目标文件或祖先路径含符号链接/联接点 (ReparsePoint)，已跳过：{entry.PathOrRegistryKey}");
                        continue;
                    }

                    long fileBytes = new FileInfo(entry.PathOrRegistryKey).Length;
                    bool isTrustedFile = trustedRuleEntryIds.Contains(entry.EntryId);
                    bool isCustomFile = userCustomEntryIds.Contains(entry.EntryId);
                    if (shouldWriteBackup)
                    {
                        string fileRel = Path.Combine("files", $"file_{i:D3}_{Path.GetFileName(entry.PathOrRegistryKey)}");
                        string fileDest = Path.Combine(snapshotDir, fileRel);
                        Directory.CreateDirectory(Path.GetDirectoryName(fileDest)!);
                        ClearReadOnlyIfRegularFile(fileDest);
                        File.Copy(entry.PathOrRegistryKey, fileDest, overwrite: true);
                        ClearReadOnlyIfRegularFile(fileDest);

                        journalItem = new UndoManifestItem
                        {
                            EntryId = entry.EntryId,
                            Category = entry.Category,
                            TargetKind = "File",
                            OriginalPathOrKey = entry.PathOrRegistryKey,
                            BackupRelPath = fileRel,
                            SizeBytes = fileBytes,
                            IsTrustedRule = isTrustedFile,
                            IsUserCustomPath = isCustomFile,
                        };
                        await AppendJournalItemAsync(manifestPath, manifest!, journalItem, totalBytesProcessed, cancellationToken).ConfigureAwait(false);
                    }

                    DeleteFileSafely(entry.PathOrRegistryKey);
                    TrackPotentialEmptyCleanupParent(entry, game, identity, emptyEmulatorParentDirsToPrune, effectiveOptions);
                    affectedCount++;
                    totalBytesProcessed += fileBytes;
                    await MarkJournalItemRemovedAsync(manifestPath, manifest, journalItem, totalBytesProcessed).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning(ex, "Failed cleaning entry {Target}.", entry.PathOrRegistryKey);
                }

                warnings.Add($"清理失败 ({entry.PathOrRegistryKey})：{ex.Message}");
            }
        }

        // Clean up empty per-game container directories (deepest first, e.g. ...\Profiles -> ...\GTA III Definitive Edition, or ...\Steam\CODEX\1703340).
        foreach (string parentDir in emptyEmulatorParentDirsToPrune.OrderByDescending(static p => p.Length))
        {
            TryDeleteDirectoryIfCompletelyEmpty(parentDir);
        }

        bool spawnStateReset = false;
        if (request.ResetSpawnAchievementsAndPlaytime)
        {
            await _database.ResetGameAchievementsAndPlaytimeAsync(game.GameId, cancellationToken)
                .ConfigureAwait(false);

            var achService = _serviceProvider?.GetService<IAchievementService>();
            if (achService is not null)
            {
                await achService.ResetGameAchievementStateAsync(game.GameId, cancellationToken)
                    .ConfigureAwait(false);
            }

            spawnStateReset = true;
        }

        GameDataUndoSnapshotDto? undoDto = null;
        if (manifest is not null && (backedUpItems.Count > 0 || ledgerBackup is not null))
        {
            manifest.TotalBytes = totalBytesProcessed;
            manifest.IncludedSpawnStateReset = spawnStateReset;
            manifest.Status = UndoManifestStatus.Completed;
            await WriteManifestAtomicAsync(manifestPath, manifest, CancellationToken.None).ConfigureAwait(false);
            undoDto = ToUndoDto(manifest, snapshotDir);
        }
        else if (Directory.Exists(snapshotDir))
        {
            try
            {
                if (File.Exists(manifestPath))
                {
                    File.Delete(manifestPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Leave the empty pending manifest; it restores nothing.
            }

            TryDeleteDirectoryIfCompletelyEmpty(snapshotDir);
        }

        string summaryMsg = affectedCount > 0 || spawnStateReset
            ? $"已清理 {affectedCount} 项本地数据" + (spawnStateReset ? "，并已重置 SPAWN 成就与游玩时长。" : "。")
            : "所选本地路径当前尚未生成数据，无需删除文件。";

        return GameDataCleanResult.Ok(
            message: summaryMsg,
            affectedEntryCount: affectedCount,
            totalBytesProcessed: totalBytesProcessed,
            spawnStateReset: spawnStateReset,
            undoSnapshot: undoDto,
            warnings: warnings);
    }

    public async Task<GameDataUndoSnapshotDto?> GetLatestUndoSnapshotAsync(
        string gameId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return null;
        }

        var latest = await LoadLatestUndoManifestAsync(gameId, cancellationToken).ConfigureAwait(false);
        return latest is null ? null : ToUndoDto(latest.Value.Manifest, latest.Value.SnapshotDirectory);
    }

    public async Task<IReadOnlyList<GameDataUndoSnapshotDto>> ListUndoSnapshotsAsync(
        string gameId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return [];
        }

        var all = await LoadAllUndoManifestsAsync(gameId, cancellationToken).ConfigureAwait(false);
        if (all.Count == 0)
        {
            return [];
        }

        var dtos = new List<GameDataUndoSnapshotDto>(all.Count);
        foreach (var (manifest, snapshotDir) in all)
        {
            dtos.Add(ToUndoDto(manifest, snapshotDir));
        }

        return dtos;
    }

    public async Task<GameDataCleanResult> RestoreLastCleanupAsync(
        string gameId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return GameDataCleanResult.Fail("游戏标识不能为空。");
        }

        var game = await _database.GetGameByIdAsync(gameId, cancellationToken).ConfigureAwait(false);
        if (game is null)
        {
            return GameDataCleanResult.Fail("未在游戏库中找到该游戏记录。");
        }

        if (IsGameCurrentlyRunning(game))
        {
            return GameDataCleanResult.Fail($"《{game.Title}》当前正在运行中，请先关闭游戏后再恢复备份。");
        }

        var latest = await LoadLatestUndoManifestAsync(gameId, cancellationToken).ConfigureAwait(false);
        if (latest is null)
        {
            return GameDataCleanResult.Fail("未找到可供恢复的清理回收站快照。");
        }

        return await RestoreSnapshotCoreAsync(
            game,
            latest.Value.Manifest,
            latest.Value.SnapshotDirectory,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<GameDataCleanResult> RestoreUndoSnapshotAsync(
        string gameId,
        string snapshotId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return GameDataCleanResult.Fail("游戏标识不能为空。");
        }

        if (string.IsNullOrWhiteSpace(snapshotId) || !IsSafeSnapshotIdentifier(snapshotId))
        {
            return GameDataCleanResult.Fail("回收站快照标识无效。");
        }

        var game = await _database.GetGameByIdAsync(gameId, cancellationToken).ConfigureAwait(false);
        if (game is null)
        {
            return GameDataCleanResult.Fail("未在游戏库中找到该游戏记录。");
        }

        if (IsGameCurrentlyRunning(game))
        {
            return GameDataCleanResult.Fail($"《{game.Title}》当前正在运行中，请先关闭游戏后再恢复备份。");
        }

        var all = await LoadAllUndoManifestsAsync(gameId, cancellationToken).ConfigureAwait(false);
        var match = all.FirstOrDefault(x => string.Equals(x.Manifest.SnapshotId, snapshotId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match.Manifest is null || string.IsNullOrWhiteSpace(match.SnapshotDirectory))
        {
            return GameDataCleanResult.Fail($"未找到指定的清理回收站快照（{snapshotId}）。");
        }

        return await RestoreSnapshotCoreAsync(
            game,
            match.Manifest,
            match.SnapshotDirectory,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<GameDataTrashPurgeResult> PurgeTrashSnapshotsAsync(
        string gameId,
        string? snapshotId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return GameDataTrashPurgeResult.Fail("游戏标识不能为空。");
        }

        bool purgeSingle = !string.IsNullOrWhiteSpace(snapshotId);
        if (purgeSingle && !IsSafeSnapshotIdentifier(snapshotId!))
        {
            return GameDataTrashPurgeResult.Fail("回收站快照标识无效。");
        }

        string gameTrashRoot = _paths.GetGameTrashDirectory(gameId);
        if (!Directory.Exists(gameTrashRoot))
        {
            return GameDataTrashPurgeResult.Ok("该游戏当前没有可清理的回收站快照。", deletedSnapshotCount: 0, freedBytes: 0);
        }

        string trashRootPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_paths.TrashDir)) + Path.DirectorySeparatorChar;
        string normalizedGameTrashRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameTrashRoot));
        if (!normalizedGameTrashRoot.StartsWith(trashRootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return GameDataTrashPurgeResult.Fail("安全围栏拦截：回收站目录越界。");
        }

        if ((new DirectoryInfo(normalizedGameTrashRoot).Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return GameDataTrashPurgeResult.Fail("安全围栏拦截：禁止操作重解析点回收站目录。");
        }

        string gameTrashRootPrefix = normalizedGameTrashRoot + Path.DirectorySeparatorChar;
        var targetsToDelete = new List<string>();

        if (purgeSingle)
        {
            var all = await LoadAllUndoManifestsAsync(gameId, cancellationToken).ConfigureAwait(false);
            var match = all.FirstOrDefault(x => string.Equals(x.Manifest.SnapshotId, snapshotId!.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match.Manifest is not null && !string.IsNullOrWhiteSpace(match.SnapshotDirectory))
            {
                targetsToDelete.Add(match.SnapshotDirectory);
            }
            else
            {
                string directDir = Path.Combine(gameTrashRoot, snapshotId!.Trim());
                if (Directory.Exists(directDir))
                {
                    targetsToDelete.Add(directDir);
                }
            }

            if (targetsToDelete.Count == 0)
            {
                return GameDataTrashPurgeResult.Fail($"未找到指定的清理回收站快照（{snapshotId}）。");
            }
        }
        else
        {
            foreach (string subDir in Directory.EnumerateDirectories(gameTrashRoot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                targetsToDelete.Add(subDir);
            }

            if (targetsToDelete.Count == 0)
            {
                TryDeleteDirectoryIfCompletelyEmpty(gameTrashRoot);
                return GameDataTrashPurgeResult.Ok("该游戏当前没有可清理的回收站快照。", deletedSnapshotCount: 0, freedBytes: 0);
            }
        }

        int deletedCount = 0;
        long freedBytes = 0;
        var warnings = new List<string>();

        foreach (string candidateDir in targetsToDelete)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullCandidate;
            try
            {
                fullCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidateDir));
            }
            catch
            {
                continue;
            }

            if (!fullCandidate.StartsWith(gameTrashRootPrefix, StringComparison.OrdinalIgnoreCase)
                || !Directory.Exists(fullCandidate))
            {
                continue;
            }

            var dirInfo = new DirectoryInfo(fullCandidate);
            if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                warnings.Add($"跳过重解析点目录：{fullCandidate}");
                continue;
            }

            var (_, bytes, _) = InspectFilesystemStats(fullCandidate);
            try
            {
                DeleteDirectorySafely(fullCandidate);
                deletedCount++;
                freedBytes += bytes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                warnings.Add($"删除快照目录失败 ({Path.GetFileName(fullCandidate)})：{ex.Message}");
            }
        }

        TryDeleteDirectoryIfCompletelyEmpty(gameTrashRoot);

        if (deletedCount == 0 && warnings.Count > 0)
        {
            return GameDataTrashPurgeResult.Fail(warnings[0], warnings);
        }

        string msg = purgeSingle
            ? $"已从回收站永久删除 1 份快照，释放 {freedBytes} 字节。"
            : $"已清空该游戏 {deletedCount} 份回收站备份快照，释放 {freedBytes} 字节。";

        return GameDataTrashPurgeResult.Ok(msg, deletedCount, freedBytes, warnings);
    }

    private async Task<GameDataCleanResult> RestoreSnapshotCoreAsync(
        GameRecord game,
        UndoManifestModel manifest,
        string snapshotDir,
        CancellationToken cancellationToken)
    {
        var effectiveOptions = await ResolveEffectiveOptionsAsync(cancellationToken).ConfigureAwait(false);
        var restoreIdentity = await BuildTargetIdentityAsync(game, cancellationToken).ConfigureAwait(false);
        int restoredCount = 0;
        long restoredBytes = 0;
        var warnings = new List<string>();

        foreach (var item in manifest.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string payloadPath = Path.Combine(snapshotDir, item.BackupRelPath);

            try
            {
                switch (item.TargetKind)
                {
                    case "Directory":
                        if (Directory.Exists(payloadPath))
                        {
                            var (safe, reason) = item.IsTrustedRule
                                ? GameDataSafetyFence.ValidateTrustedSaveTarget(
                                    item.OriginalPathOrKey,
                                    game.InstallDir,
                                    _paths,
                                    effectiveOptions,
                                    isUserCustomPath: item.IsUserCustomPath)
                                : GameDataSafetyFence.ValidateFilesystemTarget(
                                    item.OriginalPathOrKey,
                                    game.InstallDir,
                                    restoreIdentity,
                                    _paths,
                                    effectiveOptions);
                            if (!safe)
                            {
                                warnings.Add(reason ?? $"跳过恢复受保护目录：{item.OriginalPathOrKey}");
                                continue;
                            }

                            if (ContainsDisallowedReparsePointOrSubtree(item.OriginalPathOrKey, game.InstallDir, restoreIdentity, effectiveOptions))
                            {
                                warnings.Add($"安全围栏拦截：恢复目标或其子目录含符号链接/NTFS 目录联接点 (ReparsePoint)，已跳过：{item.OriginalPathOrKey}");
                                continue;
                            }

                            CopyDirectoryRecursive(payloadPath, item.OriginalPathOrKey);
                            restoredCount++;
                            restoredBytes += item.SizeBytes;
                        }

                        break;

                    case "File":
                        if (File.Exists(payloadPath))
                        {
                            var (safe, reason) = item.IsTrustedRule
                                ? GameDataSafetyFence.ValidateTrustedSaveTarget(
                                    item.OriginalPathOrKey,
                                    game.InstallDir,
                                    _paths,
                                    effectiveOptions,
                                    isUserCustomPath: item.IsUserCustomPath)
                                : GameDataSafetyFence.ValidateFilesystemTarget(
                                    item.OriginalPathOrKey,
                                    game.InstallDir,
                                    restoreIdentity,
                                    _paths,
                                    effectiveOptions);
                            if (!safe)
                            {
                                warnings.Add(reason ?? $"跳过恢复受保护文件：{item.OriginalPathOrKey}");
                                continue;
                            }

                            if (ContainsDisallowedReparsePointOrSubtree(item.OriginalPathOrKey, game.InstallDir, restoreIdentity, effectiveOptions))
                            {
                                warnings.Add($"安全围栏拦截：恢复目标文件或祖先目录含符号链接/联接点 (ReparsePoint)，已跳过：{item.OriginalPathOrKey}");
                                continue;
                            }

                            string? parentDir = Path.GetDirectoryName(item.OriginalPathOrKey);
                            if (!string.IsNullOrWhiteSpace(parentDir))
                            {
                                Directory.CreateDirectory(parentDir);
                            }

                            ClearReadOnlyIfRegularFile(item.OriginalPathOrKey);
                            File.Copy(payloadPath, item.OriginalPathOrKey, overwrite: true);
                            restoredCount++;
                            restoredBytes += item.SizeBytes;
                        }

                        break;

                    case "RegistryKey":
                        if (File.Exists(payloadPath) && !string.IsNullOrWhiteSpace(item.RegistrySubKey))
                        {
                            var (safe, validatedSubKey, reason) = GameDataSafetyFence.ValidateRegistryTarget(
                                @"HKCU\" + item.RegistrySubKey,
                                effectiveOptions);
                            if (!safe || string.IsNullOrWhiteSpace(validatedSubKey))
                            {
                                warnings.Add(reason ?? $"跳过恢复不安全注册表项：{item.OriginalPathOrKey}");
                                continue;
                            }

                            string rawJson = await File.ReadAllTextAsync(payloadPath, Encoding.UTF8, cancellationToken)
                                .ConfigureAwait(false);
                            var tree = JsonSerializer.Deserialize<RegistryNodeModel>(rawJson, ManifestJsonOptions);
                            if (tree is not null)
                            {
                                using var key = Registry.CurrentUser.CreateSubKey(validatedSubKey, writable: true);
                                if (key is not null)
                                {
                                    ImportRegistryTree(key, tree);
                                    restoredCount++;
                                    restoredBytes += item.SizeBytes;
                                }
                            }
                        }

                        break;
                }
            }
            catch (Exception ex)
            {
                warnings.Add($"恢复失败 ({item.OriginalPathOrKey})：{ex.Message}");
            }
        }

        bool restoredSpawnLedger = false;
        if (manifest.IncludedSpawnStateReset && manifest.SpawnLedgerBackup is not null)
        {
            var lb = manifest.SpawnLedgerBackup;
            await _database.RestoreGamePlaytimeAndUnlocksSnapshotAsync(
                game.GameId,
                lb.TotalActiveSec,
                lb.TotalBackgroundSec,
                lb.TotalAfkSec,
                lb.LastPlayedUtc,
                lb.PlaySessions,
                lb.AchievementUnlocks,
                cancellationToken).ConfigureAwait(false);

            var achService = _serviceProvider?.GetService<IAchievementService>();
            if (achService is not null)
            {
                _ = await achService.ScanLocalUnlocksAsync(game.GameId, silentSeed: true, cancellationToken)
                    .ConfigureAwait(false);
            }

            restoredSpawnLedger = true;
        }

        // Remove the consumed trash snapshot directory (clearing any ReadOnly attributes safely).
        try
        {
            string trashRootPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_paths.TrashDir)) + Path.DirectorySeparatorChar;
            string fullSnapDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(snapshotDir));
            if (fullSnapDir.StartsWith(trashRootPrefix, StringComparison.OrdinalIgnoreCase) && Directory.Exists(fullSnapDir))
            {
                DeleteDirectorySafely(fullSnapDir);

                string? gameTrashDir = Path.GetDirectoryName(fullSnapDir);
                if (!string.IsNullOrWhiteSpace(gameTrashDir)
                    && gameTrashDir.StartsWith(trashRootPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteDirectoryIfCompletelyEmpty(gameTrashDir);
                }
            }
        }
        catch
        {
            // Non-fatal if OS still holds a transient handle in trash folder.
        }

        return GameDataCleanResult.Ok(
            message: $"已从回收快照完整恢复 {restoredCount} 项数据" + (restoredSpawnLedger ? "及 SPAWN 成就/时长记录。" : "。"),
            affectedEntryCount: restoredCount,
            totalBytesProcessed: restoredBytes,
            spawnStateReset: restoredSpawnLedger,
            warnings: warnings);
    }

    // -------------------------------------------------------------------------
    // Rule Discovery Providers (PCGamingWiki + Unity/UE + Emulators + Native)
    // -------------------------------------------------------------------------

    private async Task<IReadOnlyList<PcGamingWikiRawRule>> ResolvePcGamingWikiRulesAsync(
        GameRecord game,
        GameDataTargetIdentity identity,
        bool refreshOnlineRules,
        CancellationToken cancellationToken)
    {
        var cachedRecord = await _database.GetGameDataRuleCacheByGameAsync(
            game.GameId,
            game.SteamAppId,
            game.GogGameId,
            cancellationToken).ConfigureAwait(false);

        if (!refreshOnlineRules && cachedRecord is not null)
        {
            return DeserializeCachedRules(cachedRecord.RulesJson);
        }

        if (_options.AllowOnlinePcGamingWikiLookup)
        {
            var titleMap = await _database.GetTrainerTitleMapAsync(game.GameId, cancellationToken).ConfigureAwait(false);
            var lookupTitles = new List<string>(3);
            var seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddLookupTitle(string? candidate)
            {
                if (!string.IsNullOrWhiteSpace(candidate) && seenTitles.Add(candidate.Trim()))
                {
                    lookupTitles.Add(candidate.Trim());
                }
            }

            AddLookupTitle(titleMap?.EnglishTitle);
            AddLookupTitle(identity.EnglishTitle);
            AddLookupTitle(GameTitleCleaner.CleanEnglishTitle(game.Title));
            AddLookupTitle(game.Title);

            IReadOnlyList<PcGamingWikiRawRule>? fetched = null;
            foreach (string lookupTitle in lookupTitles)
            {
                fetched = await PcGamingWikiRuleParser.FetchOnlineRulesAsync(
                    _httpClient,
                    game.SteamAppId,
                    game.GogGameId,
                    lookupTitle,
                    _options.OnlineLookupTimeout,
                    cancellationToken).ConfigureAwait(false);

                if (fetched is not null)
                {
                    break;
                }
            }

            if (fetched is not null)
            {
                string cacheKey = game.SteamAppId is > 0
                    ? $"pcgw:steam:{game.SteamAppId.Value}"
                    : (!string.IsNullOrWhiteSpace(game.GogGameId)
                        ? $"pcgw:gog:{game.GogGameId}"
                        : $"pcgw:game:{game.GameId}");

                string rulesJson = JsonSerializer.Serialize(fetched, ManifestJsonOptions);
                await _database.UpsertGameDataRuleCacheAsync(
                    new GameDataRuleCacheRecord
                    {
                        CacheKey = cacheKey,
                        GameId = game.GameId,
                        SteamAppId = game.SteamAppId,
                        GogGameId = game.GogGameId,
                        Provider = "PCGamingWiki",
                        RulesJson = rulesJson,
                        FetchedUtc = _timeProvider.GetUtcNow(),
                    },
                    cancellationToken).ConfigureAwait(false);

                return fetched;
            }
        }

        return cachedRecord is not null ? DeserializeCachedRules(cachedRecord.RulesJson) : [];
    }

    private async Task AddLudusaviAndCustomLocationsAsync(
        GameRecord game,
        GameDataTargetIdentity identity,
        GameDataManagementOptions effectiveOptions,
        CandidateListBuilder builder,
        CancellationToken cancellationToken)
    {
        // 1. User-configured custom save/config/registry locations (save_custom_locations).
        IReadOnlyList<SaveCustomLocationRecord> customLocations = [];
        try
        {
            customLocations = await _database.GetSaveCustomLocationsByGameAsync(game.GameId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Ignore best-effort lookup failure.
        }

        foreach (SaveCustomLocationRecord custom in customLocations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(custom.PathOrRegistryKey))
            {
                continue;
            }

            string customLabel = string.IsNullOrWhiteSpace(custom.Label) ? "自定义路径" : $"自定义 · {custom.Label}";
            if (custom.LocationKind == SaveCustomLocationKind.RegistryKey)
            {
                string effectiveKey = PcGamingWikiRuleParser.RewriteHkcuSoftwarePrefix(
                    custom.PathOrRegistryKey.Trim(),
                    effectiveOptions.HkcuSoftwarePrefix);
                builder.TryAdd(
                    GameDataCategory.RegistryData,
                    GameDataSourceRule.NativeRule,
                    customLabel,
                    effectiveKey,
                    "用户自定义注册表存档项",
                    defaultSelected: true);
                continue;
            }

            GameDataCategory cat = custom.Category == SaveFileCategory.Config
                ? GameDataCategory.ConfigAndLogs
                : GameDataCategory.SaveData;
            foreach (string expanded in ExpandLudusaviPathTemplate(custom.PathOrRegistryKey, game, effectiveOptions))
            {
                builder.TryAddTrusted(
                    cat,
                    GameDataSourceRule.NativeRule,
                    customLabel,
                    expanded,
                    cat == GameDataCategory.ConfigAndLogs ? "用户自定义配置文件位置" : "用户自定义存档位置",
                    defaultSelected: cat != GameDataCategory.ConfigAndLogs,
                    isUserCustomPath: true);
            }
        }

        // 2. Indexed Ludusavi rules (ludusavi_rules table — seeded built-in rules & user-imported manifests).
        LudusaviRuleRecord? rule = null;
        try
        {
            if (identity.SteamAppId is > 0)
            {
                rule = await _database.FindLudusaviRuleAsync(steamAppId: identity.SteamAppId, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }

            if (rule is null && !string.IsNullOrWhiteSpace(game.GogGameId))
            {
                rule = await _database.FindLudusaviRuleAsync(gogId: game.GogGameId, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }

            if (rule is null)
            {
                foreach (string titleCandidate in BuildLudusaviTitleCandidates(game, identity))
                {
                    rule = await _database.FindLudusaviRuleAsync(title: titleCandidate, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                    if (rule is not null)
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Ignore best-effort Ludusavi table lookup failure.
        }

        if (rule is null)
        {
            return;
        }

        bool hasWindowsNativeSave = rule.SavePaths.Any(static p => !UsesLinuxXdgPlaceholder(p));
        foreach (string template in rule.SavePaths)
        {
            if (UsesLinuxXdgPlaceholder(template) && hasWindowsNativeSave)
            {
                continue;
            }

            foreach (string expanded in ExpandLudusaviPathTemplate(template, game, effectiveOptions))
            {
                builder.TryAddTrusted(
                    GameDataCategory.SaveData,
                    GameDataSourceRule.Ludusavi,
                    "Ludusavi",
                    expanded,
                    "Ludusavi 规则存档位置",
                    defaultSelected: true,
                    isUserCustomPath: false);
            }
        }

        bool hasWindowsNativeConfig = rule.ConfigPaths.Any(static p => !UsesLinuxXdgPlaceholder(p));
        foreach (string template in rule.ConfigPaths)
        {
            if (UsesLinuxXdgPlaceholder(template) && hasWindowsNativeConfig)
            {
                continue;
            }

            foreach (string expanded in ExpandLudusaviPathTemplate(template, game, effectiveOptions))
            {
                builder.TryAddTrusted(
                    GameDataCategory.ConfigAndLogs,
                    GameDataSourceRule.Ludusavi,
                    "Ludusavi",
                    expanded,
                    "Ludusavi 规则配置文件位置",
                    defaultSelected: false,
                    isUserCustomPath: false);
            }
        }

        foreach (string rawRegKey in rule.RegistryRules)
        {
            if (string.IsNullOrWhiteSpace(rawRegKey))
            {
                continue;
            }

            string effectiveReg = PcGamingWikiRuleParser.RewriteHkcuSoftwarePrefix(rawRegKey.Trim(), effectiveOptions.HkcuSoftwarePrefix);
            builder.TryAdd(
                GameDataCategory.RegistryData,
                GameDataSourceRule.Ludusavi,
                "Ludusavi",
                effectiveReg,
                "Ludusavi 规则注册表项",
                defaultSelected: true);
        }
    }

    private static List<string> BuildLudusaviTitleCandidates(GameRecord game, GameDataTargetIdentity identity)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryYield(List<string> list, string? candidate)
        {
            if (!string.IsNullOrWhiteSpace(candidate)
                && !string.Equals(candidate.Trim(), "Unknown Game", StringComparison.OrdinalIgnoreCase)
                && seen.Add(candidate.Trim()))
            {
                list.Add(candidate.Trim());
            }
        }

        var list = new List<string>(6);
        TryYield(list, identity.EnglishTitle);
        TryYield(list, game.Title);
        TryYield(list, GameTitleCleaner.CleanEnglishTitle(game.Title));
        TryYield(list, GameTitleCleaner.CleanTitle(game.Title, preserveRemasterEdition: true));
        foreach (string prod in identity.ProductNames)
        {
            TryYield(list, prod);
        }

        return list;
    }

    private static bool UsesLinuxXdgPlaceholder(string? template) =>
        !string.IsNullOrWhiteSpace(template)
        && (template.Contains("<xdgData>", StringComparison.OrdinalIgnoreCase)
            || template.Contains("<xdgConfig>", StringComparison.OrdinalIgnoreCase));

    private static readonly HashSet<string> WildcardIgnoredSubdirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Engine",
        "Binaries",
        "Content",
        "MonoBleedingEdge",
        "steam_settings",
        "0",
        "anonymous",
    };

    private static List<string> ExpandLudusaviPathTemplate(
        string rawTemplate,
        GameRecord game,
        GameDataManagementOptions options)
    {
        if (string.IsNullOrWhiteSpace(rawTemplate)
            || GameDataSafetyFence.ContainsUnsafeRawPathSyntax(rawTemplate, out _))
        {
            return [];
        }

        string template = rawTemplate.Trim().Replace('/', '\\');
        string installDir = string.IsNullOrWhiteSpace(game.InstallDir)
            ? string.Empty
            : Path.TrimEndingDirectorySeparator(game.InstallDir.Trim());
        string gameFolderName = string.IsNullOrWhiteSpace(installDir) ? string.Empty : Path.GetFileName(installDir);
        string? steamRoot = options.ResolveSteamInstallDir();

        // Compound store-root prefixes resolve directly to installDir.
        if (!string.IsNullOrWhiteSpace(installDir))
        {
            if (template.StartsWith(@"<root>\steamapps\common\<game>", StringComparison.OrdinalIgnoreCase))
            {
                template = installDir + template[@"<root>\steamapps\common\<game>".Length..];
            }
            else if (template.StartsWith(@"<root>\<game>", StringComparison.OrdinalIgnoreCase))
            {
                template = installDir + template[@"<root>\<game>".Length..];
            }
        }

        // Resolve <root>: Steam install root for <root>\userdata\..., else parent of installDir.
        if (template.Contains("<root>", StringComparison.OrdinalIgnoreCase))
        {
            string? rootVal = template.StartsWith(@"<root>\userdata", StringComparison.OrdinalIgnoreCase)
                ? steamRoot
                : (string.IsNullOrWhiteSpace(installDir) ? null : Directory.GetParent(installDir)?.FullName);
            if (string.IsNullOrWhiteSpace(rootVal))
            {
                return [];
            }

            template = template.Replace("<root>", Path.TrimEndingDirectorySeparator(rootVal), StringComparison.OrdinalIgnoreCase);
        }

        static bool TryReplace(ref string s, string token, string? replacement)
        {
            if (!s.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(replacement))
            {
                return false;
            }

            s = s.Replace(token, Path.TrimEndingDirectorySeparator(replacement), StringComparison.OrdinalIgnoreCase);
            return true;
        }

        if (!TryReplace(ref template, "<base>", installDir)
            || !TryReplace(ref template, "<game>", gameFolderName)
            || !TryReplace(ref template, "<home>", options.ResolveUserProfile())
            || !TryReplace(ref template, "<winAppData>", options.ResolveAppDataRoaming())
            || !TryReplace(ref template, "<winLocalAppData>", options.ResolveLocalAppData())
            || !TryReplace(ref template, "<winLocalAppDataLow>", options.ResolveLocalLow())
            || !TryReplace(ref template, "<winDocuments>", options.ResolveUserDocuments())
            || !TryReplace(ref template, "<winPublic>", options.ResolvePublicRoot())
            || !TryReplace(ref template, "<winProgramData>", options.ResolveProgramData())
            || !TryReplace(ref template, "<winDir>", Environment.GetFolderPath(Environment.SpecialFolder.Windows))
            || !TryReplace(ref template, "<osUserName>", Environment.UserName)
            || !TryReplace(ref template, "<xdgData>", options.ResolveLocalAppData())
            || !TryReplace(ref template, "<xdgConfig>", options.ResolveLocalAppData()))
        {
            return [];
        }

        // Replace <storeUserId> with wildcard segment '*' so existing disk subdirectories under the prefix are expanded cleanly.
        template = template.Replace("<storeUserId>", "*", StringComparison.OrdinalIgnoreCase);
        if (template.Contains('<') || template.Contains('>')
            || GameDataSafetyFence.ContainsUnsafeRawPathSyntax(template, out _))
        {
            return [];
        }

        // Collapse trailing \** to the directory itself (whole-folder target, still subject to ValidateTrustedSaveTarget).
        if (template.EndsWith(@"\**", StringComparison.Ordinal))
        {
            template = template[..^3];
        }

        return ExpandLudusaviWildcards(template);
    }

    private static List<string> ExpandLudusaviWildcards(string pattern)
    {
        const int MaxWalkDepth = 6;
        const int MaxMatches = 256;

        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (GameDataSafetyFence.ContainsUnsafeRawPathSyntax(pattern, out _))
        {
            return results;
        }

        void AddNormalized(string path)
        {
            if (results.Count >= MaxMatches)
            {
                return;
            }

            try
            {
                string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (seen.Add(full))
                {
                    results.Add(full);
                }
            }
            catch
            {
                // Ignore invalid path.
            }
        }

        if (!pattern.Contains('*') && !pattern.Contains('?'))
        {
            AddNormalized(pattern);
            return results;
        }

        string? root = Path.GetPathRoot(pattern);
        if (string.IsNullOrWhiteSpace(root))
        {
            return results;
        }

        string[] segments = pattern[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return results;
        }

        // Walk literal prefix segments before the first wildcard without touching walkDepth.
        string startDir = root;
        int firstWildcardIndex = 0;
        while (firstWildcardIndex < segments.Length
               && !segments[firstWildcardIndex].Contains('*')
               && !segments[firstWildcardIndex].Contains('?'))
        {
            string next = Path.Combine(startDir, segments[firstWildcardIndex]);
            if (IsDirectoryReparsePoint(next))
            {
                return results;
            }

            startDir = next;
            firstWildcardIndex++;
        }

        if (firstWildcardIndex >= segments.Length)
        {
            AddNormalized(startDir);
            return results;
        }

        if (!Directory.Exists(startDir)
            || IsDirectoryReparsePoint(startDir)
            || GameDataSafetyFence.HasDisallowedReparsePointOnPath(startDir, out _))
        {
            return results;
        }

        // Bounded iterative stack traversal for *, ?, and mid-path ** (zero recursion, zero parent-dir widening, zero ReparsePoint following).
        var stack = new Stack<(string CurrentDir, int SegmentIndex, int WalkDepth)>();
        stack.Push((startDir, firstWildcardIndex, 0));

        while (stack.Count > 0 && results.Count < MaxMatches)
        {
            var (currentDir, segIdx, walkDepth) = stack.Pop();
            if (walkDepth > MaxWalkDepth || segIdx >= segments.Length)
            {
                continue;
            }

            if (!Directory.Exists(currentDir) || IsDirectoryReparsePoint(currentDir))
            {
                continue;
            }

            string seg = segments[segIdx];
            bool isLast = segIdx == segments.Length - 1;

            if (seg == "**")
            {
                if (isLast)
                {
                    AddNormalized(currentDir);
                    continue;
                }

                // Zero-depth match: try matching remaining segments right inside currentDir.
                stack.Push((currentDir, segIdx + 1, walkDepth));

                // Bounded recursive descent into non-reparse, non-core-engine child directories.
                if (walkDepth < MaxWalkDepth)
                {
                    try
                    {
                        foreach (string childDir in Directory.EnumerateDirectories(currentDir))
                        {
                            if (IsDirectoryReparsePoint(childDir))
                            {
                                continue;
                            }

                            string leaf = Path.GetFileName(childDir);
                            if (string.IsNullOrWhiteSpace(leaf)
                                || WildcardIgnoredSubdirNames.Contains(leaf)
                                || leaf.EndsWith("_Data", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            stack.Push((childDir, segIdx, walkDepth + 1));
                        }
                    }
                    catch
                    {
                        // Ignore inaccessible directory.
                    }
                }

                continue;
            }

            bool hasWildcard = seg.Contains('*') || seg.Contains('?');
            if (!hasWildcard)
            {
                string next = Path.Combine(currentDir, seg);
                if (IsFileSystemEntryReparsePoint(next))
                {
                    continue;
                }

                if (isLast)
                {
                    if (File.Exists(next) || Directory.Exists(next))
                    {
                        AddNormalized(next);
                    }
                }
                else if (Directory.Exists(next))
                {
                    stack.Push((next, segIdx + 1, walkDepth + 1));
                }

                continue;
            }

            if (isLast)
            {
                // Match concrete existing files/subfolders matching the leaf wildcard (e.g. *.sav, *.sl2, file*).
                try
                {
                    foreach (string match in Directory.EnumerateFileSystemEntries(currentDir, seg))
                    {
                        if (results.Count >= MaxMatches)
                        {
                            break;
                        }

                        if (IsFileSystemEntryReparsePoint(match))
                        {
                            continue;
                        }

                        AddNormalized(match);
                    }
                }
                catch
                {
                    // Ignore inaccessible directory.
                }

                continue;
            }

            if (walkDepth >= MaxWalkDepth)
            {
                continue;
            }

            try
            {
                foreach (string childDir in Directory.EnumerateDirectories(currentDir, seg))
                {
                    if (IsDirectoryReparsePoint(childDir))
                    {
                        continue;
                    }

                    string leaf = Path.GetFileName(childDir);
                    if (string.IsNullOrWhiteSpace(leaf)
                        || WildcardIgnoredSubdirNames.Contains(leaf)
                        || leaf.EndsWith("_Data", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    stack.Push((childDir, segIdx + 1, walkDepth + 1));
                }
            }
            catch
            {
                // Ignore inaccessible directory.
            }
        }

        return results;
    }

    private async Task<GameDataTargetIdentity> BuildTargetIdentityAsync(
        GameRecord game,
        CancellationToken cancellationToken)
    {
        var extras = new List<string?>();
        var titleMap = await _database.GetTrainerTitleMapAsync(game.GameId, cancellationToken).ConfigureAwait(false);
        string? mappedEnglishTitle = !string.IsNullOrWhiteSpace(titleMap?.EnglishTitle)
            ? titleMap.EnglishTitle.Trim()
            : null;

        var unity = GameEngineInspector.TryReadUnityAppInfo(game.InstallDir);
        if (unity is not null && GameEngineInspector.IsUsefulUnityProductName(unity.ProductName))
        {
            extras.Add(unity.ProductName);
        }

        string? ueProject = GameEngineInspector.TryDetectUnrealProjectName(game.InstallDir);
        if (GameEngineInspector.IsUsefulUnrealProjectName(ueProject))
        {
            extras.Add(ueProject);
        }

        if (!string.IsNullOrWhiteSpace(game.ExecutableRelPath) && !string.IsNullOrWhiteSpace(game.InstallDir))
        {
            string exeFullPath = Path.Combine(game.InstallDir, game.ExecutableRelPath);
            string? peTitle = GameTitleCleaner.TryGetCleanPeProductName(exeFullPath);
            if (!string.IsNullOrWhiteSpace(peTitle))
            {
                extras.Add(peTitle);
            }
        }

        if (!string.IsNullOrWhiteSpace(game.Title))
        {
            string cleanedPreserved = GameTitleCleaner.CleanTitle(game.Title, preserveRemasterEdition: true);
            if (!string.Equals(cleanedPreserved, game.Title, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(cleanedPreserved, "Unknown Game", StringComparison.OrdinalIgnoreCase))
            {
                extras.Add(cleanedPreserved);
            }
        }

        var identity = GameDataTargetIdentity.FromGame(game, extras, englishTitle: mappedEnglishTitle);
        if (identity.SteamAppId is not > 0)
        {
            var (_, inspectedAppId, _, _) = GameEngineInspector.InspectSteamFiles(game.InstallDir);
            if (inspectedAppId is > 0)
            {
                identity = identity with { SteamAppId = inspectedAppId };
            }
        }

        return identity;
    }

    private static bool LooksLikeRegistryKeyPath(string candidate) =>
        candidate.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase)
        || candidate.StartsWith("HKCU/", StringComparison.OrdinalIgnoreCase)
        || candidate.Equals("HKCU", StringComparison.OrdinalIgnoreCase)
        || candidate.StartsWith("HKEY_", StringComparison.OrdinalIgnoreCase)
        || candidate.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase)
        || candidate.StartsWith("HKLM/", StringComparison.OrdinalIgnoreCase)
        || candidate.Equals("HKLM", StringComparison.OrdinalIgnoreCase)
        || candidate.StartsWith(@"HKCR\", StringComparison.OrdinalIgnoreCase)
        || candidate.StartsWith("HKCR/", StringComparison.OrdinalIgnoreCase)
        || candidate.Equals("HKCR", StringComparison.OrdinalIgnoreCase)
        || candidate.StartsWith(@"HKU\", StringComparison.OrdinalIgnoreCase)
        || candidate.StartsWith("HKU/", StringComparison.OrdinalIgnoreCase)
        || candidate.Equals("HKU", StringComparison.OrdinalIgnoreCase)
        || candidate.StartsWith(@"HKCC\", StringComparison.OrdinalIgnoreCase)
        || candidate.StartsWith("HKCC/", StringComparison.OrdinalIgnoreCase)
        || candidate.Equals("HKCC", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsDisallowedReparsePoint(
        string normalizedTarget,
        string gameInstallDir,
        GameDataTargetIdentity identity,
        GameDataManagementOptions options)
    {
        try
        {
            if ((File.Exists(normalizedTarget) || Directory.Exists(normalizedTarget))
                && (File.GetAttributes(normalizedTarget) & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }

            // Check EVERY existing ancestor up to volume root for real NTFS Junctions / Symbolic Links
            // (LinkTarget != null preserves OneDrive Cloud Files compatibility while catching intermediate junctions
            // such as Public\Documents\Steam\RUNE or AppData\LocalLow\<Vendor>).
            if (GameDataSafetyFence.HasDisallowedReparsePointOnPath(normalizedTarget, out _))
            {
                return true;
            }

            string fullInstallDir = string.IsNullOrWhiteSpace(gameInstallDir)
                ? string.Empty
                : Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameInstallDir));
            if (!string.IsNullOrEmpty(fullInstallDir)
                && normalizedTarget.StartsWith(fullInstallDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                string? current = Path.GetDirectoryName(normalizedTarget);
                while (!string.IsNullOrWhiteSpace(current)
                       && current.Length > fullInstallDir.Length
                       && current.StartsWith(fullInstallDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    if (Directory.Exists(current)
                        && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    {
                        return true;
                    }

                    current = Path.GetDirectoryName(current);
                }
            }
            else
            {
                string? current = Path.GetDirectoryName(normalizedTarget);
                while (!string.IsNullOrWhiteSpace(current)
                       && GameDataSafetyFence.IsGameSpecificPathOutsideInstall(current, identity, options))
                {
                    if (Directory.Exists(current)
                        && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    {
                        return true;
                    }

                    current = Path.GetDirectoryName(current);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }

        return false;
    }

    private static bool ContainsDisallowedReparsePointOrSubtree(
        string candidateTarget,
        string gameInstallDir,
        GameDataTargetIdentity identity,
        GameDataManagementOptions options)
    {
        string normalizedTarget;
        try
        {
            normalizedTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidateTarget));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }

        if (ContainsDisallowedReparsePoint(normalizedTarget, gameInstallDir, identity, options))
        {
            return true;
        }

        if (!Directory.Exists(normalizedTarget))
        {
            return false;
        }

        var enumOpts = new EnumerationOptions
        {
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
            AttributesToSkip = 0,
        };

        bool WalkSubtreeForReparsePoint(DirectoryInfo dir, int depth)
        {
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }

            if (depth > 24)
            {
                return true;
            }

            foreach (FileSystemInfo child in dir.EnumerateFileSystemInfos("*", enumOpts))
            {
                if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }

                if (child is DirectoryInfo childDir && WalkSubtreeForReparsePoint(childDir, depth + 1))
                {
                    return true;
                }
            }

            return false;
        }

        try
        {
            return WalkSubtreeForReparsePoint(new DirectoryInfo(normalizedTarget), depth: 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    private static void AddUnityEngineLocations(GameRecord game, GameDataManagementOptions effectiveOptions, CandidateListBuilder builder)
    {
        var unityInfo = GameEngineInspector.TryReadUnityAppInfo(game.InstallDir);
        bool hasUnityDll = !string.IsNullOrWhiteSpace(game.InstallDir)
                           && File.Exists(Path.Combine(game.InstallDir, "UnityPlayer.dll"));
        if (unityInfo is null && !hasUnityDll)
        {
            return;
        }

        string company = unityInfo?.CompanyName ?? string.Empty;
        string product = unityInfo?.ProductName ?? game.Title;

        string localLow = effectiveOptions.ResolveLocalLow();
        if (!string.IsNullOrWhiteSpace(localLow) && !string.IsNullOrWhiteSpace(company) && !string.IsNullOrWhiteSpace(product))
        {
            string safeCompany = GameEngineInspector.SanitizeUnityPathSegment(company);
            string safeProduct = GameEngineInspector.SanitizeUnityPathSegment(product);

            // Primary Unity persistentDataPath (converts ':' -> '_', e.g. 'The Stanley Parable_ Ultra Deluxe').
            string primaryLocalLow = Path.Combine(localLow, safeCompany, safeProduct);
            builder.TryAdd(
                GameDataCategory.SaveData,
                GameDataSourceRule.UnityEngine,
                "Unity 引擎",
                primaryLocalLow,
                "Unity LocalLow 持久存档与运行数据目录",
                defaultSelected: true);

            // Secondary colon-stripped variant if present on disk (e.g. 'The Stanley Parable Ultra Deluxe').
            string strippedProduct = GameEngineInspector.SanitizeUnityPathSegment(product.Replace(":", string.Empty, StringComparison.Ordinal));
            if (!string.Equals(strippedProduct, safeProduct, StringComparison.OrdinalIgnoreCase))
            {
                string altLocalLow = Path.Combine(localLow, safeCompany, strippedProduct);
                if (Directory.Exists(altLocalLow))
                {
                    builder.TryAdd(
                        GameDataCategory.SaveData,
                        GameDataSourceRule.UnityEngine,
                        "Unity 引擎",
                        altLocalLow,
                        "Unity LocalLow 兼容存档目录",
                        defaultSelected: true);
                }
            }

            // Unity HKCU\Software\<Company>\<Product> PlayerPrefs registry key.
            string rawRegKey = $@"HKCU\Software\{company}\{product}";
            string effectiveRegKey = PcGamingWikiRuleParser.RewriteHkcuSoftwarePrefix(rawRegKey, effectiveOptions.HkcuSoftwarePrefix);
            builder.TryAdd(
                GameDataCategory.RegistryData,
                GameDataSourceRule.UnityEngine,
                "Unity 引擎",
                effectiveRegKey,
                "Unity PlayerPrefs 注册表配置与进度键值",
                defaultSelected: true);

            if (!string.Equals(safeProduct, product, StringComparison.OrdinalIgnoreCase))
            {
                string altRegKey = PcGamingWikiRuleParser.RewriteHkcuSoftwarePrefix($@"HKCU\Software\{company}\{safeProduct}", effectiveOptions.HkcuSoftwarePrefix);
                if (DoesRegistrySubKeyExist(altRegKey))
                {
                    builder.TryAdd(
                        GameDataCategory.RegistryData,
                        GameDataSourceRule.UnityEngine,
                        "Unity 引擎",
                        altRegKey,
                        "Unity PlayerPrefs 注册表兼容键值",
                        defaultSelected: true);
                }
            }
        }

        // Roaming %APPDATA%\<Product_Underscore> pattern (used by titles like Vampire_Survivors).
        string roaming = effectiveOptions.ResolveAppDataRoaming();
        if (!string.IsNullOrWhiteSpace(roaming) && !string.IsNullOrWhiteSpace(product))
        {
            string underscoreProduct = GameEngineInspector.SanitizeUnityPathSegment(product.Replace(' ', '_'));
            string roamingCandidate = Path.Combine(roaming, underscoreProduct);
            if (Directory.Exists(roamingCandidate) || game.SteamAppId == 1794680)
            {
                builder.TryAdd(
                    GameDataCategory.SaveData,
                    GameDataSourceRule.UnityEngine,
                    "Unity / AppData",
                    roamingCandidate,
                    "AppData Roaming 游戏存档目录",
                    defaultSelected: true);
            }
        }
    }

    private static void AddUnrealEngineLocations(
        GameRecord game,
        GameDataTargetIdentity identity,
        GameDataManagementOptions effectiveOptions,
        CandidateListBuilder builder)
    {
        string? ueProject = GameEngineInspector.TryDetectUnrealProjectName(game.InstallDir);
        if (string.IsNullOrWhiteSpace(ueProject))
        {
            return;
        }

        // Also probe portable in-game <InstallDir>\<Project>\Saved when present (e.g. b1\Saved\SaveGames).
        string inGameSavedRoot = Path.Combine(game.InstallDir, ueProject, "Saved");
        if (Directory.Exists(inGameSavedRoot) && !IsDirectoryReparsePoint(inGameSavedRoot))
        {
            AddUnrealSavedSubtree(inGameSavedRoot, "Unreal 便携存档", requireSaveGamesExists: true, builder);
        }

        string localAppData = effectiveOptions.ResolveLocalAppData();
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            return;
        }

        // Generic internal UE codenames (e.g., Gameface, UE4Game, UE5Game) are shared across unrelated titles and often
        // redirected to publisher folders (such as %LOCALAPPDATA%\Rockstar Games\<Game>\Saved). Never emit phantom
        // %LOCALAPPDATA%\Gameface\Saved entries; instead probe existing game-specific %LOCALAPPDATA%\<Variant>\Saved roots.
        if (GameEngineInspector.IsGenericUnrealProjectName(ueProject))
        {
            foreach (string gameDir in FindMatchingChildDirectories(localAppData, identity, BuildDeterministicFolderVariants(game, identity)))
            {
                string customSavedRoot = Path.Combine(gameDir, "Saved");
                if (Directory.Exists(customSavedRoot) && !IsDirectoryReparsePoint(customSavedRoot))
                {
                    AddUnrealSavedSubtree(customSavedRoot, "Unreal 引擎", requireSaveGamesExists: true, builder);
                }
            }

            return;
        }

        string savedRoot = Path.Combine(localAppData, ueProject, "Saved");
        if (Directory.Exists(savedRoot) && IsDirectoryReparsePoint(savedRoot))
        {
            return;
        }

        AddUnrealSavedSubtree(savedRoot, "Unreal 引擎", requireSaveGamesExists: false, builder);
    }

    private static void AddUnrealSavedSubtree(
        string savedRoot,
        string sourceLabel,
        bool requireSaveGamesExists,
        CandidateListBuilder builder)
    {
        string saveGamesDir = Path.Combine(savedRoot, "SaveGames");
        bool saveGamesExists = Directory.Exists(saveGamesDir);
        bool saveGamesIsReparse = saveGamesExists && IsDirectoryReparsePoint(saveGamesDir);
        if (!saveGamesIsReparse && (!requireSaveGamesExists || saveGamesExists))
        {
            builder.TryAdd(
                GameDataCategory.SaveData,
                GameDataSourceRule.UnrealEngine,
                sourceLabel,
                saveGamesDir,
                "Unreal Engine 本地存档目录 (SaveGames)",
                defaultSelected: true);
        }

        string configDir = Path.Combine(savedRoot, "Config");
        if (!(Directory.Exists(configDir) && IsDirectoryReparsePoint(configDir)))
        {
            builder.TryAdd(
                GameDataCategory.ConfigAndLogs,
                GameDataSourceRule.UnrealEngine,
                sourceLabel,
                configDir,
                "Unreal Engine 画质与键位配置 (Saved\\Config)",
                defaultSelected: false);
        }

        string logsDir = Path.Combine(savedRoot, "Logs");
        if (Directory.Exists(logsDir) && !IsDirectoryReparsePoint(logsDir))
        {
            builder.TryAdd(
                GameDataCategory.ConfigAndLogs,
                GameDataSourceRule.UnrealEngine,
                sourceLabel,
                logsDir,
                "Unreal Engine 运行日志",
                defaultSelected: false);
        }
    }

    private static void AddPublisherAndSocialClubLocations(
        GameRecord game,
        GameDataTargetIdentity identity,
        GameDataManagementOptions effectiveOptions,
        CandidateListBuilder builder)
    {
        string userDocs = effectiveOptions.ResolveUserDocuments();
        string localAppData = effectiveOptions.ResolveLocalAppData();
        string roaming = effectiveOptions.ResolveAppDataRoaming();
        string? ueProject = GameEngineInspector.TryDetectUnrealProjectName(game.InstallDir);
        bool hasUnreal = !string.IsNullOrWhiteSpace(ueProject);

        var deterministicVariants = BuildDeterministicFolderVariants(game, identity);
        bool hasRockstarFiles = GameEngineInspector.HasRockstarOrSocialClubFiles(game.InstallDir);
        bool isKnownRockstarFranchise = IsKnownRockstarFranchise(identity);
        bool isRockstarGame = hasRockstarFiles || isKnownRockstarFranchise;
        string? preferredRockstarVariant = isRockstarGame ? SelectPreferredRockstarVariant(deterministicVariants) : null;

        // 1. %USERPROFILE%\Documents\Rockstar Games\<Variant> (resolved via Environment.GetFolderPath / options override)
        if (!string.IsNullOrWhiteSpace(userDocs))
        {
            string rockstarDocsRoot = Path.Combine(userDocs, "Rockstar Games");
            var matchedDocDirs = FindMatchingChildDirectories(rockstarDocsRoot, identity, deterministicVariants);
            if (matchedDocDirs.Count == 0 && !string.IsNullOrWhiteSpace(preferredRockstarVariant))
            {
                matchedDocDirs.Add(Path.Combine(rockstarDocsRoot, preferredRockstarVariant));
            }

            foreach (string docGameDir in matchedDocDirs)
            {
                AddRockstarDocumentsVariantLocations(docGameDir, hasUnreal, builder);
            }

            // Also probe Documents\My Games\<Variant> when present on disk (common UE/PC publisher save container).
            string myGamesRoot = Path.Combine(userDocs, "My Games");
            foreach (string myGameDir in FindMatchingChildDirectories(myGamesRoot, identity, deterministicVariants))
            {
                AddMyGamesVariantLocations(myGameDir, builder);
            }
        }

        // 2. %LOCALAPPDATA%\Rockstar Games\<Variant>\Saved (and non-UE %LOCALAPPDATA%\Rockstar Games\<Variant>\savegames)
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            string rockstarLocalRoot = Path.Combine(localAppData, "Rockstar Games");
            var matchedLocalDirs = FindMatchingChildDirectories(rockstarLocalRoot, identity, deterministicVariants);
            if (matchedLocalDirs.Count == 0 && hasUnreal && !string.IsNullOrWhiteSpace(preferredRockstarVariant))
            {
                matchedLocalDirs.Add(Path.Combine(rockstarLocalRoot, preferredRockstarVariant));
            }

            foreach (string localGameDir in matchedLocalDirs)
            {
                if (Directory.Exists(localGameDir) && IsDirectoryReparsePoint(localGameDir))
                {
                    continue;
                }

                string savedDir = Path.Combine(localGameDir, "Saved");
                bool savedExists = Directory.Exists(savedDir);
                bool savedIsReparse = savedExists && IsDirectoryReparsePoint(savedDir);
                if (!savedIsReparse && (savedExists || hasUnreal))
                {
                    AddUnrealSavedSubtree(savedDir, "Rockstar / Unreal", requireSaveGamesExists: true, builder);
                }

                foreach (string directSaveSub in new[] { "savegames", "SaveGames", "Profiles" })
                {
                    string candidateSaveDir = Path.Combine(localGameDir, directSaveSub);
                    if (Directory.Exists(candidateSaveDir) && !IsDirectoryReparsePoint(candidateSaveDir))
                    {
                        builder.TryAdd(
                            GameDataCategory.SaveData,
                            GameDataSourceRule.NativeRule,
                            "Rockstar 本地存档",
                            candidateSaveDir,
                            $"Rockstar 本地存档目录 ({directSaveSub})",
                            defaultSelected: true);
                    }
                }
            }
        }

        // 3. %APPDATA%\Goldberg SocialClub Emu Saves\<AppFolder>
        //    Game-specific folders pass the safety fence; shared multi-game trilogy folder GTA_DEF stays IsSafeToClean = false!
        if (!string.IsNullOrWhiteSpace(roaming))
        {
            string socialClubEmuRoot = Path.Combine(roaming, "Goldberg SocialClub Emu Saves");
            if (Directory.Exists(socialClubEmuRoot) && !IsDirectoryReparsePoint(socialClubEmuRoot))
            {
                try
                {
                    foreach (string childDir in Directory.EnumerateDirectories(socialClubEmuRoot))
                    {
                        if (IsDirectoryReparsePoint(childDir))
                        {
                            continue;
                        }

                        string childName = Path.GetFileName(childDir);
                        if (GameDataSafetyFence.IsGameSpecificSegment(childName, identity))
                        {
                            builder.TryAdd(
                                GameDataCategory.SaveData,
                                GameDataSourceRule.SteamEmulator,
                                "Social Club Emu",
                                childDir,
                                "Goldberg Social Club 离线存档与成就目录",
                                defaultSelected: true);
                        }
                        else if (childName.Equals("GTA_DEF", StringComparison.OrdinalIgnoreCase)
                                 && IsGtaDefinitiveEditionIdentity(identity))
                        {
                            builder.TryAdd(
                                GameDataCategory.SaveData,
                                GameDataSourceRule.SteamEmulator,
                                "Social Club Emu",
                                childDir,
                                "Goldberg Social Club 三部曲共享目录 (GTA_DEF，跨游戏共享受保护)",
                                defaultSelected: false);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Ignore inaccessible emulator directory.
                }
            }
        }
    }

    private static void AddRockstarDocumentsVariantLocations(
        string docGameDir,
        bool hasUnreal,
        CandidateListBuilder builder)
    {
        bool docDirRawExists = Directory.Exists(docGameDir);
        if (docDirRawExists && IsDirectoryReparsePoint(docGameDir))
        {
            return;
        }

        bool docDirExists = docDirRawExists;
        string profilesDir = Path.Combine(docGameDir, "Profiles");
        bool profilesExists = docDirExists && Directory.Exists(profilesDir);
        bool profilesIsReparse = profilesExists && IsDirectoryReparsePoint(profilesDir);
        bool addedProfileChildren = false;

        if (profilesExists && !profilesIsReparse)
        {
            try
            {
                bool hasDirectFiles = Directory.EnumerateFiles(profilesDir).Any();
                if (!hasDirectFiles)
                {
                    foreach (string uidDir in Directory.EnumerateDirectories(profilesDir))
                    {
                        if (IsDirectoryReparsePoint(uidDir))
                        {
                            continue;
                        }

                        addedProfileChildren = true;
                        string uidName = Path.GetFileName(uidDir);
                        builder.TryAdd(
                            GameDataCategory.SaveData,
                            GameDataSourceRule.NativeRule,
                            "Rockstar 文档存档",
                            uidDir,
                            $"Rockstar 用户档案存档目录 (Profiles\\{uidName})",
                            defaultSelected: true);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Fall back to Profiles directory itself below.
            }
        }

        if (!addedProfileChildren && !profilesIsReparse)
        {
            builder.TryAdd(
                GameDataCategory.SaveData,
                GameDataSourceRule.NativeRule,
                "Rockstar 文档存档",
                profilesDir,
                "Rockstar 用户档案存档目录 (Profiles)",
                defaultSelected: true);
        }

        if (docDirExists)
        {
            foreach (string altSaveSub in new[] { "SaveGames", "savegames", "User Files" })
            {
                string altSaveDir = Path.Combine(docGameDir, altSaveSub);
                if (Directory.Exists(altSaveDir) && !IsDirectoryReparsePoint(altSaveDir))
                {
                    builder.TryAdd(
                        GameDataCategory.SaveData,
                        GameDataSourceRule.NativeRule,
                        "Rockstar 文档存档",
                        altSaveDir,
                        $"Rockstar 文档存档目录 ({altSaveSub})",
                        defaultSelected: true);
                }
            }
        }

        string configDir = Path.Combine(docGameDir, "Config");
        bool configExists = docDirExists && Directory.Exists(configDir);
        bool configIsReparse = configExists && IsDirectoryReparsePoint(configDir);
        string winNoEditorConfigDir = Path.Combine(configDir, "WindowsNoEditor");
        bool winNoEditorExists = configExists && !configIsReparse && Directory.Exists(winNoEditorConfigDir);
        bool winNoEditorIsReparse = winNoEditorExists && IsDirectoryReparsePoint(winNoEditorConfigDir);

        if (winNoEditorExists && !winNoEditorIsReparse)
        {
            bool hasDirectConfigFiles = false;
            try
            {
                hasDirectConfigFiles = Directory.EnumerateFiles(configDir).Any();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ignore enumeration error.
            }

            builder.TryAdd(
                GameDataCategory.ConfigAndLogs,
                hasUnreal ? GameDataSourceRule.UnrealEngine : GameDataSourceRule.NativeRule,
                hasUnreal ? "Rockstar / Unreal" : "Rockstar 配置",
                hasDirectConfigFiles ? configDir : winNoEditorConfigDir,
                "Rockstar 画质与键位配置目录 (Config\\WindowsNoEditor)",
                defaultSelected: false);
        }
        else if (configExists && !configIsReparse && !winNoEditorIsReparse)
        {
            builder.TryAdd(
                GameDataCategory.ConfigAndLogs,
                hasUnreal ? GameDataSourceRule.UnrealEngine : GameDataSourceRule.NativeRule,
                hasUnreal ? "Rockstar / Unreal" : "Rockstar 配置",
                configDir,
                "Rockstar 画质与键位配置目录 (Config)",
                defaultSelected: false);
        }
        else if (!docDirExists && hasUnreal)
        {
            builder.TryAdd(
                GameDataCategory.ConfigAndLogs,
                GameDataSourceRule.UnrealEngine,
                "Rockstar / Unreal",
                winNoEditorConfigDir,
                "Rockstar 画质与键位配置目录 (Config\\WindowsNoEditor)",
                defaultSelected: false);
        }

        if (docDirExists)
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(docGameDir))
                {
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    string ext = Path.GetExtension(file);
                    if (ext.Equals(".cfg", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".ini", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".xml", StringComparison.OrdinalIgnoreCase))
                    {
                        string fileName = Path.GetFileName(file);
                        builder.TryAdd(
                            GameDataCategory.ConfigAndLogs,
                            GameDataSourceRule.NativeRule,
                            "Rockstar 配置",
                            file,
                            $"Rockstar 图形与显示配置文件 ({fileName})",
                            defaultSelected: false);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ignore unreadable root files.
            }

            string logsDir = Path.Combine(docGameDir, "Logs");
            if (Directory.Exists(logsDir) && !IsDirectoryReparsePoint(logsDir))
            {
                builder.TryAdd(
                    GameDataCategory.ConfigAndLogs,
                    GameDataSourceRule.NativeRule,
                    "Rockstar 日志",
                    logsDir,
                    "Rockstar 游戏与 NGX 运行日志 (Logs)",
                    defaultSelected: false);
            }
        }
    }

    private static void AddMyGamesVariantLocations(string myGameDir, CandidateListBuilder builder)
    {
        string ueSavedDir = Path.Combine(myGameDir, "Saved");
        if (Directory.Exists(ueSavedDir) && !IsDirectoryReparsePoint(ueSavedDir))
        {
            AddUnrealSavedSubtree(ueSavedDir, "My Games / Unreal", requireSaveGamesExists: true, builder);
            return;
        }

        bool addedSubSave = false;
        foreach (string sub in new[] { "Saves", "SaveGames", "savegames", "Profiles" })
        {
            string candidate = Path.Combine(myGameDir, sub);
            if (Directory.Exists(candidate) && !IsDirectoryReparsePoint(candidate))
            {
                addedSubSave = true;
                builder.TryAdd(
                    GameDataCategory.SaveData,
                    GameDataSourceRule.NativeRule,
                    "My Games 存档",
                    candidate,
                    $"文档 My Games 存档目录 ({sub})",
                    defaultSelected: true);
            }
        }

        if (!addedSubSave)
        {
            builder.TryAdd(
                GameDataCategory.SaveData,
                GameDataSourceRule.NativeRule,
                "My Games 存档",
                myGameDir,
                "文档 My Games 游戏存档目录",
                defaultSelected: true);
        }
    }

    private static List<string> FindMatchingChildDirectories(
        string containerRoot,
        GameDataTargetIdentity identity,
        List<string> deterministicVariants)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(containerRoot) || !Directory.Exists(containerRoot) || IsDirectoryReparsePoint(containerRoot))
        {
            return results;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // First probe deterministic variants in priority order.
        foreach (string variant in deterministicVariants)
        {
            string candidate = Path.Combine(containerRoot, variant);
            if (Directory.Exists(candidate)
                && !IsDirectoryReparsePoint(candidate)
                && GameDataSafetyFence.IsGameSpecificSegment(variant, identity)
                && seen.Add(candidate))
            {
                results.Add(candidate);
            }
        }

        // Next enumerate immediate subdirectories to catch any punctuation/casing variation verified by the safety fence.
        try
        {
            foreach (string childDir in Directory.EnumerateDirectories(containerRoot))
            {
                if (IsDirectoryReparsePoint(childDir))
                {
                    continue;
                }

                string leaf = Path.GetFileName(childDir);
                if (GameDataSafetyFence.IsGameSpecificSegment(leaf, identity) && seen.Add(childDir))
                {
                    results.Add(childDir);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore inaccessible container directories.
        }

        return results;
    }

    private static List<string> BuildDeterministicFolderVariants(GameRecord game, GameDataTargetIdentity identity)
    {
        var variants = new List<string>(8);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfValid(string? rawCandidate)
        {
            if (string.IsNullOrWhiteSpace(rawCandidate))
            {
                return;
            }

            string sanitized = SanitizeFolderVariantSegment(rawCandidate);
            if (sanitized.Length >= 3
                && GameDataSafetyFence.IsGameSpecificSegment(sanitized, identity)
                && seen.Add(sanitized))
            {
                variants.Add(sanitized);
            }
        }

        var seeds = new List<string>(6);
        if (!string.IsNullOrWhiteSpace(game.Title))
        {
            seeds.Add(GameTitleCleaner.CleanTitle(game.Title, preserveRemasterEdition: true));
        }

        string installLeaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(game.InstallDir ?? string.Empty));
        if (!string.IsNullOrWhiteSpace(installLeaf))
        {
            string cleanedInstallLeaf = GameTitleCleaner.CleanTitle(installLeaf, preserveRemasterEdition: true);
            if (GameDataSafetyFence.CanAcceptInstallFolderForIdentity(installLeaf, cleanedInstallLeaf, game.Title))
            {
                seeds.Add(cleanedInstallLeaf);
            }
        }

        foreach (string prod in identity.ProductNames)
        {
            seeds.Add(GameTitleCleaner.CleanTitle(prod, preserveRemasterEdition: true));
        }

        foreach (string seed in seeds)
        {
            if (string.IsNullOrWhiteSpace(seed) || string.Equals(seed, "Unknown Game", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (string franchiseForm in ExpandAndAbbreviateFranchiseForms(seed))
            {
                string compactNoColon = CollapseWhitespace(
                    franchiseForm
                        .Replace(":", string.Empty, StringComparison.Ordinal)
                        .Replace("–", " ", StringComparison.Ordinal)
                        .Replace("—", " ", StringComparison.Ordinal)
                        .Replace(" - ", " ", StringComparison.Ordinal));

                string compactWithoutThe = CollapseWhitespace(
                    compactNoColon
                        .Replace(" The Definitive Edition", " Definitive Edition", StringComparison.OrdinalIgnoreCase)
                        .Replace(" The Anniversary Edition", " Anniversary Edition", StringComparison.OrdinalIgnoreCase));

                AddIfValid(compactWithoutThe);
                AddIfValid(compactNoColon);

                string dashed = CollapseWhitespace(
                    franchiseForm
                        .Replace(":", string.Empty, StringComparison.Ordinal)
                        .Replace("–", "-", StringComparison.Ordinal)
                        .Replace("—", "-", StringComparison.Ordinal));
                AddIfValid(dashed);
            }
        }

        return variants;
    }

    private static IEnumerable<string> ExpandAndAbbreviateFranchiseForms(string title)
    {
        string trimmed = title.Trim();
        string expanded = GameTitleCleaner.ExpandSeriesAbbreviations(trimmed);
        string abbreviated = AbbreviateKnownFranchisePrefix(expanded);

        // Emit abbreviated Rockstar-style form ("GTA ...") alongside full form ("Grand Theft Auto ...").
        if (!string.Equals(abbreviated, expanded, StringComparison.OrdinalIgnoreCase))
        {
            yield return abbreviated;
        }

        yield return expanded;

        if (!string.Equals(trimmed, expanded, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(trimmed, abbreviated, StringComparison.OrdinalIgnoreCase))
        {
            yield return trimmed;
        }
    }

    private static string AbbreviateKnownFranchisePrefix(string title)
    {
        const string GtaFullPrefix = "Grand Theft Auto";
        if (title.StartsWith(GtaFullPrefix, StringComparison.OrdinalIgnoreCase)
            && title.Length > GtaFullPrefix.Length
            && !char.IsLetterOrDigit(title[GtaFullPrefix.Length]))
        {
            return "GTA" + title[GtaFullPrefix.Length..];
        }

        const string RdrFullPrefix = "Red Dead Redemption";
        if (title.StartsWith(RdrFullPrefix, StringComparison.OrdinalIgnoreCase)
            && title.Length > RdrFullPrefix.Length
            && !char.IsLetterOrDigit(title[RdrFullPrefix.Length]))
        {
            return "RDR" + title[RdrFullPrefix.Length..];
        }

        return title;
    }

    private static string? SelectPreferredRockstarVariant(List<string> variants)
    {
        if (variants.Count == 0)
        {
            return null;
        }

        // Rockstar's Documents\Rockstar Games folders prefer abbreviated "GTA <Installment/Subtitle> Definitive Edition" / "GTA V",
        // whereas Red Dead Redemption uses the full "Red Dead Redemption <Installment>" folder name.
        foreach (string v in variants)
        {
            if (v.StartsWith("GTA ", StringComparison.OrdinalIgnoreCase) && !v.Contains(" - ", StringComparison.Ordinal))
            {
                return v;
            }

            if (v.StartsWith("Red Dead Redemption", StringComparison.OrdinalIgnoreCase) && !v.Contains(" - ", StringComparison.Ordinal))
            {
                return v;
            }
        }

        return variants[0];
    }

    private static bool IsKnownRockstarFranchise(GameDataTargetIdentity identity)
    {
        foreach (string prod in identity.ProductNames)
        {
            string expanded = GameTitleCleaner.ExpandSeriesAbbreviations(prod);
            if (expanded.StartsWith("Grand Theft Auto", StringComparison.OrdinalIgnoreCase)
                || expanded.StartsWith("Red Dead Redemption", StringComparison.OrdinalIgnoreCase)
                || expanded.StartsWith("Max Payne 3", StringComparison.OrdinalIgnoreCase)
                || expanded.StartsWith("L.A. Noire", StringComparison.OrdinalIgnoreCase)
                || expanded.StartsWith("LA Noire", StringComparison.OrdinalIgnoreCase)
                || expanded.Equals("Bully: Scholarship Edition", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsGtaDefinitiveEditionIdentity(GameDataTargetIdentity identity)
    {
        foreach (string prod in identity.ProductNames)
        {
            string expanded = GameTitleCleaner.ExpandSeriesAbbreviations(
                GameTitleCleaner.CleanTitle(prod, preserveRemasterEdition: true));
            if (expanded.StartsWith("Grand Theft Auto", StringComparison.OrdinalIgnoreCase)
                && expanded.Contains("Definitive", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string SanitizeFolderVariantSegment(string raw)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw.Trim())
        {
            if (Array.IndexOf(invalid, ch) < 0)
            {
                sb.Append(ch);
            }
        }

        return CollapseWhitespace(sb.ToString()).TrimEnd('.', ' ');
    }

    private static string CollapseWhitespace(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool prevSpace = false;
        foreach (char ch in text.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }

        return sb.ToString();
    }

    private static string SafeFullPathTrimmed(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool IsSameOrParentPath(string potentialParent, string childPath) =>
        string.Equals(potentialParent, childPath, StringComparison.OrdinalIgnoreCase)
        || childPath.StartsWith(potentialParent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static bool IsDirectoryReparsePoint(string dirPath)
    {
        try
        {
            return (File.GetAttributes(dirPath) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }

    private void AddSteamUserdataLocations(
        GameRecord game,
        GameDataTargetIdentity identity,
        CandidateListBuilder builder,
        GameDataManagementOptions effectiveOptions)
    {
        int? appId = identity.SteamAppId;
        if (appId is not > 0 || appId == 760)
        {
            return;
        }

        string? steamRoot = effectiveOptions.ResolveSteamInstallDir();
        if (string.IsNullOrWhiteSpace(steamRoot))
        {
            return;
        }

        string userdataRoot = Path.Combine(steamRoot, "userdata");
        if (!Directory.Exists(userdataRoot))
        {
            return;
        }

        try
        {
            if ((File.GetAttributes(userdataRoot) & FileAttributes.ReparsePoint) != 0
                || GameDataSafetyFence.HasDisallowedReparsePointOnPath(userdataRoot, out _))
            {
                return;
            }

            string appIdStr = appId.Value.ToString(CultureInfo.InvariantCulture);
            foreach (string uidDir in Directory.EnumerateDirectories(userdataRoot))
            {
                var uidInfo = new DirectoryInfo(uidDir);
                if ((uidInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                string uidName = uidInfo.Name;
                if (string.IsNullOrWhiteSpace(uidName)
                    || uidName.StartsWith('.')
                    || uidName.Equals("anonymous", StringComparison.OrdinalIgnoreCase)
                    || uidName.Equals("0", StringComparison.Ordinal))
                {
                    continue;
                }

                string appDir = Path.Combine(uidDir, appIdStr);
                if (!Directory.Exists(appDir))
                {
                    continue;
                }

                if ((File.GetAttributes(appDir) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                bool addedConcrete = false;
                string remoteDir = Path.Combine(appDir, "remote");
                if (!(Directory.Exists(remoteDir) && (File.GetAttributes(remoteDir) & FileAttributes.ReparsePoint) != 0))
                {
                    if (Directory.Exists(remoteDir))
                    {
                        addedConcrete = true;
                    }

                    builder.TryAdd(
                        category: GameDataCategory.SaveData,
                        sourceRule: GameDataSourceRule.NativeRule,
                        sourceLabel: "Steam 本地存档",
                        pathOrRegistryKey: remoteDir,
                        description: $"Steam userdata ({uidName}) 本地存档目录 (remote)",
                        defaultSelected: true);
                }

                string localDir = Path.Combine(appDir, "local");
                if (Directory.Exists(localDir) && (File.GetAttributes(localDir) & FileAttributes.ReparsePoint) == 0)
                {
                    addedConcrete = true;
                    builder.TryAdd(
                        category: GameDataCategory.SaveData,
                        sourceRule: GameDataSourceRule.NativeRule,
                        sourceLabel: "Steam 本地数据",
                        pathOrRegistryKey: localDir,
                        description: $"Steam userdata ({uidName}) 本地数据目录 (local)",
                        defaultSelected: true);
                }

                string remoteCacheVdf = Path.Combine(appDir, "remotecache.vdf");
                if (File.Exists(remoteCacheVdf) && (File.GetAttributes(remoteCacheVdf) & FileAttributes.ReparsePoint) == 0)
                {
                    addedConcrete = true;
                    builder.TryAdd(
                        category: GameDataCategory.ConfigAndLogs,
                        sourceRule: GameDataSourceRule.NativeRule,
                        sourceLabel: "Steam 云索引",
                        pathOrRegistryKey: remoteCacheVdf,
                        description: $"Steam userdata ({uidName}) 云同步缓存索引 (remotecache.vdf)",
                        defaultSelected: false);
                }

                if (!addedConcrete && !Directory.EnumerateFileSystemEntries(appDir).Any())
                {
                    builder.TryAdd(
                        category: GameDataCategory.ConfigAndLogs,
                        sourceRule: GameDataSourceRule.NativeRule,
                        sourceLabel: "Steam 残留目录",
                        pathOrRegistryKey: appDir,
                        description: $"Steam userdata ({uidName}) 空残留目录",
                        defaultSelected: true);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Skipped inaccessible Steam userdata directory under {SteamRoot}.", steamRoot);
            }
        }
    }

    private static readonly HashSet<string> KnownPublicSteamSceneGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        "CODEX",
        "RUNE",
        "PLAZA",
        "EMPRESS",
        "TENOKE",
    };

    private static readonly HashSet<string> KnownAppDataSteamSceneGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        "CODEX",
        "RUNE",
        "PLAZA",
    };

    private static void AddSteamEmulatorLocations(
        GameRecord game,
        GameDataTargetIdentity identity,
        GameDataManagementOptions effectiveOptions,
        CandidateListBuilder builder)
    {
        var (emuInfo, inspectedAppId, _, _) = GameEngineInspector.InspectSteamFiles(game.InstallDir);
        int? appId = game.SteamAppId ?? inspectedAppId ?? identity.SteamAppId;
        string? activeFlavor = emuInfo?.EmulatorFlavor;

        string pubDocs = effectiveOptions.ResolvePublicDocuments();
        string roaming = effectiveOptions.ResolveAppDataRoaming();
        string localAppData = effectiveOptions.ResolveLocalAppData();
        string userDocs = effectiveOptions.ResolveUserDocuments();
        string programData = effectiveOptions.ResolveProgramData();

        if (appId is > 0)
        {
            string idStr = appId.Value.ToString(CultureInfo.InvariantCulture);

            // 1. CODEX (%PUBLIC%\Documents\Steam\CODEX\<AppId> & %APPDATA%\Steam\CODEX\<AppId>)
            AddSceneEmulatorPair(
                builder,
                flavor: "CODEX",
                isActiveFlavor: string.Equals(activeFlavor, "CODEX", StringComparison.OrdinalIgnoreCase),
                primaryRoot: Path.Combine(pubDocs, "Steam", "CODEX", idStr),
                secondaryRoot: Path.Combine(roaming, "Steam", "CODEX", idStr),
                saveSubPath: "remote",
                achSubPath: "achievements.ini");

            // 2. RUNE (%PUBLIC%\Documents\Steam\RUNE\<AppId> & %APPDATA%\Steam\RUNE\<AppId>)
            AddSceneEmulatorPair(
                builder,
                flavor: "RUNE",
                isActiveFlavor: string.Equals(activeFlavor, "RUNE", StringComparison.OrdinalIgnoreCase),
                primaryRoot: Path.Combine(pubDocs, "Steam", "RUNE", idStr),
                secondaryRoot: Path.Combine(roaming, "Steam", "RUNE", idStr),
                saveSubPath: "remote",
                achSubPath: "achievements.ini");

            // 2b. PLAZA (%PUBLIC%\Documents\Steam\PLAZA\<AppId> & %APPDATA%\Steam\PLAZA\<AppId>)
            AddSceneEmulatorPair(
                builder,
                flavor: "PLAZA",
                isActiveFlavor: string.Equals(activeFlavor, "PLAZA", StringComparison.OrdinalIgnoreCase),
                primaryRoot: Path.Combine(pubDocs, "Steam", "PLAZA", idStr),
                secondaryRoot: Path.Combine(roaming, "Steam", "PLAZA", idStr),
                saveSubPath: "remote",
                achSubPath: "achievements.ini");

            // 2c. Dynamic discovery of ANY other scene group folder under %PUBLIC%\Documents\Steam\<Group>\<AppId> & %APPDATA%\Steam\<Group>\<AppId>
            AddDynamicSteamSceneGroups(builder, Path.Combine(pubDocs, "Steam"), idStr, suffixLabel: string.Empty, KnownPublicSteamSceneGroups);
            AddDynamicSteamSceneGroups(builder, Path.Combine(roaming, "Steam"), idStr, suffixLabel: " (AppData)", KnownAppDataSteamSceneGroups);

            // 3. gbe_fork (GSE Saves + optional custom saves_folder_name from configs.user.ini)
            string gseRoot = Path.Combine(roaming, "GSE Saves", idStr);
            if (string.Equals(activeFlavor, "gbe_fork", StringComparison.OrdinalIgnoreCase)
                || game.AchievementCaptureMode == AchievementCaptureMode.GbeForkActivated
                || Directory.Exists(gseRoot))
            {
                builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "Goldberg GSE", Path.Combine(gseRoot, "remote"), "Goldberg GSE 离线存档 (remote)", defaultSelected: true);
                builder.TryAdd(GameDataCategory.AchievementData, GameDataSourceRule.SteamEmulator, "Goldberg GSE", Path.Combine(gseRoot, "achievements.json"), "Goldberg GSE 离线成就记录 (achievements.json)", defaultSelected: true);
                AddEmulatorAppIdDirectoryResiduals(builder, "Goldberg GSE", gseRoot, ["remote", "achievements.json"]);
            }

            if (!string.IsNullOrWhiteSpace(emuInfo?.CustomSavesFolderName)
                && !string.Equals(emuInfo.CustomSavesFolderName, "GSE Saves", StringComparison.OrdinalIgnoreCase))
            {
                string customGseRoot = Path.Combine(roaming, emuInfo.CustomSavesFolderName, idStr);
                if (Directory.Exists(customGseRoot) || string.Equals(activeFlavor, "gbe_fork", StringComparison.OrdinalIgnoreCase))
                {
                    builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "Goldberg GSE (自定义)", Path.Combine(customGseRoot, "remote"), "Goldberg GSE 自定义离线存档 (remote)", defaultSelected: true);
                    builder.TryAdd(GameDataCategory.AchievementData, GameDataSourceRule.SteamEmulator, "Goldberg GSE (自定义)", Path.Combine(customGseRoot, "achievements.json"), "Goldberg GSE 自定义离线成就记录 (achievements.json)", defaultSelected: true);
                    AddEmulatorAppIdDirectoryResiduals(builder, "Goldberg GSE (自定义)", customGseRoot, ["remote", "achievements.json"]);
                }
            }

            // 4. Original Goldberg (%APPDATA%\Goldberg SteamEmu Saves\<AppId>)
            string goldbergRoot = Path.Combine(roaming, "Goldberg SteamEmu Saves", idStr);
            if (string.Equals(activeFlavor, "Goldberg", StringComparison.OrdinalIgnoreCase) || Directory.Exists(goldbergRoot))
            {
                builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "Goldberg", Path.Combine(goldbergRoot, "remote"), "Goldberg 离线存档 (remote)", defaultSelected: true);
                builder.TryAdd(GameDataCategory.AchievementData, GameDataSourceRule.SteamEmulator, "Goldberg", Path.Combine(goldbergRoot, "achievements.json"), "Goldberg 离线成就记录 (achievements.json)", defaultSelected: true);
                AddEmulatorAppIdDirectoryResiduals(builder, "Goldberg", goldbergRoot, ["remote", "achievements.json"]);
            }

            // 5. Online-Fix (%PUBLIC%\Documents\OnlineFix\<AppId>)
            string onlineFixRoot = Path.Combine(pubDocs, "OnlineFix", idStr);
            if (string.Equals(activeFlavor, "OnlineFix", StringComparison.OrdinalIgnoreCase) || Directory.Exists(onlineFixRoot))
            {
                builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "Online-Fix", Path.Combine(onlineFixRoot, "Saves"), "Online-Fix 存档目录", defaultSelected: true);
                builder.TryAdd(GameDataCategory.AchievementData, GameDataSourceRule.SteamEmulator, "Online-Fix", Path.Combine(onlineFixRoot, "Stats", "Achievements.ini"), "Online-Fix 成就解锁文件", defaultSelected: true);
                AddEmulatorAppIdDirectoryResiduals(builder, "Online-Fix", onlineFixRoot, ["Saves", "Stats"]);
                AddEmulatorStatsSubdirResiduals(builder, "Online-Fix", Path.Combine(onlineFixRoot, "Stats"), ["Achievements.ini"]);
            }

            // 6. SmartSteamEmu (%APPDATA%\SmartSteamEmu\<AppId>)
            string sseRoot = Path.Combine(roaming, "SmartSteamEmu", idStr);
            if (string.Equals(activeFlavor, "SSE", StringComparison.OrdinalIgnoreCase) || Directory.Exists(sseRoot))
            {
                builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "SmartSteamEmu", Path.Combine(sseRoot, "remote"), "SmartSteamEmu 存档目录", defaultSelected: true);
                builder.TryAdd(GameDataCategory.AchievementData, GameDataSourceRule.SteamEmulator, "SmartSteamEmu", Path.Combine(sseRoot, "stats.bin"), "SmartSteamEmu 二进制成就统计 (stats.bin)", defaultSelected: true);
                AddEmulatorAppIdDirectoryResiduals(builder, "SmartSteamEmu", sseRoot, ["remote", "stats.bin"]);
            }

            // 7. EMPRESS (%PUBLIC%\Documents\Steam\EMPRESS\<AppId>, %PUBLIC%\Documents\EMPRESS\<AppId>, %APPDATA%\EMPRESS\<AppId>)
            foreach (string empressRoot in new[]
            {
                Path.Combine(pubDocs, "Steam", "EMPRESS", idStr),
                Path.Combine(pubDocs, "EMPRESS", idStr),
                Path.Combine(roaming, "EMPRESS", idStr),
            })
            {
                if (Directory.Exists(empressRoot))
                {
                    builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "EMPRESS", empressRoot, "EMPRESS 离线存档与成就目录", defaultSelected: true);
                }
            }

            // 7b. TENOKE repack in Public Documents (%PUBLIC%\Documents\Steam\TENOKE\<AppId>)
            string tenokePubRoot = Path.Combine(pubDocs, "Steam", "TENOKE", idStr);
            if (Directory.Exists(tenokePubRoot))
            {
                builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "TENOKE", Path.Combine(tenokePubRoot, "remote"), "TENOKE 公用文档存档目录 (remote)", defaultSelected: true);
                builder.TryAdd(GameDataCategory.AchievementData, GameDataSourceRule.SteamEmulator, "TENOKE", Path.Combine(tenokePubRoot, "user_stats.ini"), "TENOKE 离线成就记录 (user_stats.ini)", defaultSelected: true);
                AddEmulatorAppIdDirectoryResiduals(builder, "TENOKE", tenokePubRoot, ["remote", "user_stats.ini"]);
            }

            // 8. SKIDROW / Hoodlum / FLT / Razor1911 / CreamAPI
            foreach (string skidrowRoot in new[]
            {
                Path.Combine(localAppData, "SKIDROW", idStr),
                string.IsNullOrWhiteSpace(userDocs) ? string.Empty : Path.Combine(userDocs, "SKIDROW", idStr),
            })
            {
                if (!string.IsNullOrWhiteSpace(skidrowRoot) && Directory.Exists(skidrowRoot))
                {
                    builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "SKIDROW", skidrowRoot, "SKIDROW 离线存档与成就目录", defaultSelected: true);
                }
            }

            foreach (string hoodlumRoot in new[]
            {
                Path.Combine(roaming, "Hoodlum", idStr),
                Path.Combine(localAppData, "Hoodlum", idStr),
                string.IsNullOrWhiteSpace(userDocs) ? string.Empty : Path.Combine(userDocs, "Hoodlum", idStr),
            })
            {
                if (!string.IsNullOrWhiteSpace(hoodlumRoot) && Directory.Exists(hoodlumRoot))
                {
                    builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "Hoodlum", hoodlumRoot, "Hoodlum 离线存档与成就目录", defaultSelected: true);
                }
            }

            string fltRoot = Path.Combine(roaming, "FLT", idStr);
            if (Directory.Exists(fltRoot))
            {
                builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "FLT", fltRoot, "FLT (FairLight) 离线存档目录", defaultSelected: true);
            }

            string razorRoot = Path.Combine(roaming, ".1911", idStr);
            if (Directory.Exists(razorRoot))
            {
                builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "Razor1911", razorRoot, "Razor1911 离线存档目录", defaultSelected: true);
            }

            string creamApiRoot = Path.Combine(roaming, "CreamAPI", idStr);
            if (Directory.Exists(creamApiRoot))
            {
                builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "CreamAPI", creamApiRoot, "CreamAPI 离线成就与统计目录", defaultSelected: true);
            }

            // 8b. Reloaded (RLD!) & 3DM in %PROGRAMDATA%\Steam\<Player>\<AppId>
            if (!string.IsNullOrWhiteSpace(programData))
            {
                string pdSteam = Path.Combine(programData, "Steam");
                if (Directory.Exists(pdSteam) && !IsDirectoryReparsePoint(pdSteam))
                {
                    try
                    {
                        foreach (string playerDir in Directory.EnumerateDirectories(pdSteam))
                        {
                            if (IsDirectoryReparsePoint(playerDir))
                            {
                                continue;
                            }

                            string rldAppDir = Path.Combine(playerDir, idStr);
                            if (Directory.Exists(rldAppDir))
                            {
                                string playerName = Path.GetFileName(playerDir);
                                builder.TryAdd(
                                    GameDataCategory.SaveData,
                                    GameDataSourceRule.SteamEmulator,
                                    "RLD! / 3DM",
                                    rldAppDir,
                                    $"ProgramData Steam ({playerName}) 离线存档与成就目录",
                                    defaultSelected: true);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Ignore inaccessible ProgramData\Steam folder.
                    }
                }
            }

            // 9. ALI213 Documents variant: Documents\VALVE\<AppId>\<User> (supports ALI213, VALVE, and custom usernames)
            if (!string.IsNullOrWhiteSpace(userDocs))
            {
                string valveAppDir = Path.Combine(userDocs, "VALVE", idStr);
                if (Directory.Exists(valveAppDir) && !IsDirectoryReparsePoint(valveAppDir))
                {
                    try
                    {
                        bool anyUserSubDir = false;
                        foreach (string userSubDir in Directory.EnumerateDirectories(valveAppDir))
                        {
                            if (IsDirectoryReparsePoint(userSubDir))
                            {
                                continue;
                            }

                            anyUserSubDir = true;
                            string userLabel = Path.GetFileName(userSubDir);
                            builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "ALI213", Path.Combine(userSubDir, "Saves"), $"游侠 ALI213 文档存档目录 ({userLabel})", defaultSelected: true);
                            builder.TryAdd(GameDataCategory.AchievementData, GameDataSourceRule.SteamEmulator, "ALI213", Path.Combine(userSubDir, "Stats", "Achievements.Bin"), $"游侠 ALI213 成就记录 ({userLabel}\\Achievements.Bin)", defaultSelected: true);
                            AddEmulatorAppIdDirectoryResiduals(builder, $"ALI213 ({userLabel})", userSubDir, ["Saves", "Stats"]);
                            AddEmulatorStatsSubdirResiduals(builder, $"ALI213 ({userLabel})", Path.Combine(userSubDir, "Stats"), ["Achievements.Bin"]);
                        }

                        if (!anyUserSubDir && !Directory.EnumerateFileSystemEntries(valveAppDir).Any())
                        {
                            builder.TryAdd(GameDataCategory.ConfigAndLogs, GameDataSourceRule.SteamEmulator, "ALI213", valveAppDir, "游侠 ALI213 空残留目录", defaultSelected: true);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Ignore unreadable VALVE folder.
                    }
                }
            }

            // 10. GreenLuma HKCU Registry (HKCU\Software\GLR\AppID\<AppId> & GL2020)
            foreach (string rawGlKey in new[]
            {
                $@"HKCU\Software\GLR\AppID\{idStr}",
                $@"HKCU\Software\GL2020\AppID\{idStr}",
            })
            {
                string effectiveGlKey = PcGamingWikiRuleParser.RewriteHkcuSoftwarePrefix(rawGlKey, effectiveOptions.HkcuSoftwarePrefix);
                if (DoesRegistrySubKeyExist(effectiveGlKey))
                {
                    builder.TryAdd(
                        GameDataCategory.RegistryData,
                        GameDataSourceRule.SteamEmulator,
                        "GreenLuma",
                        effectiveGlKey,
                        "GreenLuma 离线成就与统计注册表项",
                        defaultSelected: true);
                }
            }

            // 11. Custom INI storage locations (steam_emu.ini LocalStorage=, gbe_fork/Goldberg local_save_path, scene LocalSave=1)
            AddCustomIniEmulatorLocations(game, emuInfo, idStr, builder);
        }

        // In-game portable emulator folders (TENOKE SteamData, ALI213 Profile, 3DMGAME, SKIDROW SteamEmu)
        if (!string.IsNullOrWhiteSpace(game.InstallDir) && Directory.Exists(game.InstallDir))
        {
            string tenokeDir = Path.Combine(game.InstallDir, "SteamData");
            if (string.Equals(activeFlavor, "TENOKE", StringComparison.OrdinalIgnoreCase) || Directory.Exists(tenokeDir))
            {
                builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "TENOKE", Path.Combine(tenokeDir, "remote"), "TENOKE 便携存档目录 (SteamData\\remote)", defaultSelected: true);
                builder.TryAdd(GameDataCategory.AchievementData, GameDataSourceRule.SteamEmulator, "TENOKE", Path.Combine(tenokeDir, "user_stats.ini"), "TENOKE 离线成就记录 (user_stats.ini)", defaultSelected: true);
                AddEmulatorAppIdDirectoryResiduals(builder, "TENOKE", tenokeDir, ["remote", "user_stats.ini"]);
            }

            string profileRoot = Path.Combine(game.InstallDir, "Profile");
            string aliInGame = Path.Combine(profileRoot, "ALI213");
            if (Directory.Exists(profileRoot) && !IsDirectoryReparsePoint(profileRoot))
            {
                try
                {
                    foreach (string userDir in Directory.EnumerateDirectories(profileRoot))
                    {
                        if (IsDirectoryReparsePoint(userDir))
                        {
                            continue;
                        }

                        string userName = Path.GetFileName(userDir);
                        builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "ALI213", Path.Combine(userDir, "Saves"), $"游侠 ALI213 游戏内便携存档 ({userName})", defaultSelected: true);
                        builder.TryAdd(GameDataCategory.AchievementData, GameDataSourceRule.SteamEmulator, "ALI213", Path.Combine(userDir, "Stats", "Achievements.Bin"), $"游侠 ALI213 成就记录 ({userName}\\Achievements.Bin)", defaultSelected: true);
                        AddEmulatorAppIdDirectoryResiduals(builder, $"ALI213 ({userName})", userDir, ["Saves", "Stats"]);
                        AddEmulatorStatsSubdirResiduals(builder, $"ALI213 ({userName})", Path.Combine(userDir, "Stats"), ["Achievements.Bin"]);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Ignore unreadable Profile directory.
                }
            }
            else if (string.Equals(activeFlavor, "ALI213", StringComparison.OrdinalIgnoreCase))
            {
                builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "ALI213", Path.Combine(aliInGame, "Saves"), "游侠 ALI213 游戏内便携存档", defaultSelected: true);
                builder.TryAdd(GameDataCategory.AchievementData, GameDataSourceRule.SteamEmulator, "ALI213", Path.Combine(aliInGame, "Stats", "Achievements.Bin"), "游侠 ALI213 成就记录 (Achievements.Bin)", defaultSelected: true);
            }

            string dm3InGame = Path.Combine(game.InstallDir, "3DMGAME");
            if (string.Equals(activeFlavor, "3DM", StringComparison.OrdinalIgnoreCase) || Directory.Exists(dm3InGame))
            {
                builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "3DM", dm3InGame, "3DM 游戏内便携存档与成就目录", defaultSelected: true);
            }

            string skidrowInGame = Path.Combine(game.InstallDir, "SteamEmu");
            if (Directory.Exists(skidrowInGame))
            {
                builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "SKIDROW", skidrowInGame, "SKIDROW 游戏内便携存档与成就目录 (SteamEmu)", defaultSelected: true);
            }
        }
    }

    private static void AddDynamicSteamSceneGroups(
        CandidateListBuilder builder,
        string steamContainerRoot,
        string appIdStr,
        string suffixLabel,
        HashSet<string> knownGroupsToSkip)
    {
        if (string.IsNullOrWhiteSpace(steamContainerRoot)
            || !Directory.Exists(steamContainerRoot)
            || IsDirectoryReparsePoint(steamContainerRoot)
            || GameDataSafetyFence.HasDisallowedReparsePointOnPath(steamContainerRoot, out _))
        {
            return;
        }

        try
        {
            foreach (string groupDir in Directory.EnumerateDirectories(steamContainerRoot))
            {
                if (IsDirectoryReparsePoint(groupDir))
                {
                    continue;
                }

                string groupName = Path.GetFileName(groupDir);
                if (string.IsNullOrWhiteSpace(groupName) || knownGroupsToSkip.Contains(groupName))
                {
                    continue;
                }

                string appDir = Path.Combine(groupDir, appIdStr);
                if (!Directory.Exists(appDir))
                {
                    continue;
                }

                string label = string.IsNullOrEmpty(suffixLabel) ? groupName : $"{groupName}{suffixLabel}";
                if (IsDirectoryReparsePoint(appDir) || GameDataSafetyFence.HasDisallowedReparsePointOnPath(appDir, out _))
                {
                    builder.TryAdd(
                        GameDataCategory.ConfigAndLogs,
                        GameDataSourceRule.SteamEmulator,
                        label,
                        appDir,
                        $"{label} 离线模拟器目录（重解析点受保护）",
                        defaultSelected: false);
                    continue;
                }
                string remoteDir = Path.Combine(appDir, "remote");
                string achIni = Path.Combine(appDir, "achievements.ini");
                string achJson = Path.Combine(appDir, "achievements.json");

                var covered = new List<string>(3);
                if (Directory.Exists(remoteDir))
                {
                    covered.Add("remote");
                    builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, label, remoteDir, $"{label} 离线存档目录 (remote)", defaultSelected: true);
                }

                if (File.Exists(achIni))
                {
                    covered.Add("achievements.ini");
                    builder.TryAdd(GameDataCategory.AchievementData, GameDataSourceRule.SteamEmulator, label, achIni, $"{label} 离线成就解锁记录 (achievements.ini)", defaultSelected: true);
                }

                if (File.Exists(achJson))
                {
                    covered.Add("achievements.json");
                    builder.TryAdd(GameDataCategory.AchievementData, GameDataSourceRule.SteamEmulator, label, achJson, $"{label} 离线成就解锁记录 (achievements.json)", defaultSelected: true);
                }

                AddEmulatorAppIdDirectoryResiduals(builder, label, appDir, covered);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore inaccessible Steam emulator container root.
        }
    }

    private static void AddCustomIniEmulatorLocations(
        GameRecord game,
        DetectedSteamEmulatorInfo? emuInfo,
        string appIdStr,
        CandidateListBuilder builder)
    {
        if (emuInfo is null)
        {
            return;
        }

        // 1. steam_emu.ini LocalStorage=<path>
        if (!string.IsNullOrWhiteSpace(emuInfo.LocalStorageCustomPath))
        {
            string baseDir = emuInfo.EmulatorDirectoryPath ?? game.InstallDir;
            string? resolved = TryResolveCustomEmulatorRoot(emuInfo.LocalStorageCustomPath, baseDir);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                string withAppId = Path.Combine(resolved, appIdStr);
                string target = Directory.Exists(withAppId) ? withAppId : resolved;
                if (Directory.Exists(target))
                {
                    builder.TryAdd(
                        GameDataCategory.SaveData,
                        GameDataSourceRule.SteamEmulator,
                        emuInfo.EmulatorFlavor,
                        target,
                        $"{emuInfo.EmulatorFlavor} 自定义存档目录 (LocalStorage)",
                        defaultSelected: true);
                }
            }
        }

        // 2. gbe_fork configs.user.ini local_save_path / Goldberg local_save.txt
        if (!string.IsNullOrWhiteSpace(emuInfo.CustomLocalSavePath))
        {
            string? resolved = TryResolveCustomEmulatorRoot(emuInfo.CustomLocalSavePath, emuInfo.EmulatorDirectoryPath ?? game.InstallDir);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                string appDir = Path.Combine(resolved, appIdStr);
                if (Directory.Exists(appDir))
                {
                    builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, "Goldberg (便携)", Path.Combine(appDir, "remote"), "Goldberg 便携离线存档 (remote)", defaultSelected: true);
                    builder.TryAdd(GameDataCategory.AchievementData, GameDataSourceRule.SteamEmulator, "Goldberg (便携)", Path.Combine(appDir, "achievements.json"), "Goldberg 便携离线成就记录 (achievements.json)", defaultSelected: true);
                    AddEmulatorAppIdDirectoryResiduals(builder, "Goldberg (便携)", appDir, ["remote", "achievements.json"]);
                }
            }
        }

        // 3. Scene LocalSave=1 (<InstallDir>\Steam\<CODEX|RUNE|PLAZA>\<AppId>)
        if (emuInfo.SceneLocalSaveEnabled && !string.IsNullOrWhiteSpace(game.InstallDir))
        {
            string group = emuInfo.EmulatorFlavor is "CODEX" or "PLAZA" ? emuInfo.EmulatorFlavor : "RUNE";
            string localSceneRoot = Path.Combine(game.InstallDir, "Steam", group, appIdStr);
            if (Directory.Exists(localSceneRoot))
            {
                builder.TryAdd(GameDataCategory.SaveData, GameDataSourceRule.SteamEmulator, $"{group} (本地)", Path.Combine(localSceneRoot, "remote"), $"{group} 本地离线存档目录 (remote)", defaultSelected: true);
                builder.TryAdd(GameDataCategory.AchievementData, GameDataSourceRule.SteamEmulator, $"{group} (本地)", Path.Combine(localSceneRoot, "achievements.ini"), $"{group} 本地离线成就记录 (achievements.ini)", defaultSelected: true);
                AddEmulatorAppIdDirectoryResiduals(builder, $"{group} (本地)", localSceneRoot, ["remote", "achievements.ini"]);
            }
        }
    }

    private static string? TryResolveCustomEmulatorRoot(string rawPath, string? baseDir)
    {
        try
        {
            string expanded = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"', '\''));
            if (string.IsNullOrWhiteSpace(expanded))
            {
                return null;
            }

            if (Path.IsPathRooted(expanded))
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
            }

            if (string.IsNullOrWhiteSpace(baseDir))
            {
                return null;
            }

            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(baseDir, expanded)));
        }
        catch
        {
            return null;
        }
    }

    private static void AddSceneEmulatorPair(
        CandidateListBuilder builder,
        string flavor,
        bool isActiveFlavor,
        string primaryRoot,
        string secondaryRoot,
        string saveSubPath,
        string achSubPath)
    {
        if (isActiveFlavor || Directory.Exists(primaryRoot))
        {
            builder.TryAdd(
                GameDataCategory.SaveData,
                GameDataSourceRule.SteamEmulator,
                flavor,
                Path.Combine(primaryRoot, saveSubPath),
                $"{flavor} 离线存档目录 ({saveSubPath})",
                defaultSelected: true);

            builder.TryAdd(
                GameDataCategory.AchievementData,
                GameDataSourceRule.SteamEmulator,
                flavor,
                Path.Combine(primaryRoot, achSubPath),
                $"{flavor} 离线成就解锁记录 ({achSubPath})",
                defaultSelected: true);

            AddEmulatorAppIdDirectoryResiduals(builder, flavor, primaryRoot, [saveSubPath, achSubPath]);
        }

        if (Directory.Exists(secondaryRoot))
        {
            string appDataLabel = $"{flavor} (AppData)";
            builder.TryAdd(
                GameDataCategory.SaveData,
                GameDataSourceRule.SteamEmulator,
                appDataLabel,
                Path.Combine(secondaryRoot, saveSubPath),
                $"{flavor} AppData 离线存档目录",
                defaultSelected: true);

            builder.TryAdd(
                GameDataCategory.AchievementData,
                GameDataSourceRule.SteamEmulator,
                appDataLabel,
                Path.Combine(secondaryRoot, achSubPath),
                $"{flavor} AppData 离线成就记录",
                defaultSelected: true);

            AddEmulatorAppIdDirectoryResiduals(builder, appDataLabel, secondaryRoot, [saveSubPath, achSubPath]);
        }
    }

    /// <summary>
    /// Enumerates sibling files and subdirectories inside an AppId-scoped emulator folder (such as
    /// <c>local\</c>, <c>filemappings.ini</c>, <c>leaderboards.ini</c>, <c>stats.ini</c>, <c>steam_autocloud.vdf</c>)
    /// that are not already covered by explicit <c>remote</c>/<c>achievements.*</c> entries, as well as empty leftover
    /// <c>&lt;AppId&gt;</c> directories so cleanup leaves zero orphaned emulator folders behind.
    /// </summary>
    private static void AddEmulatorAppIdDirectoryResiduals(
        CandidateListBuilder builder,
        string sourceLabel,
        string appRootDir,
        IReadOnlyCollection<string> explicitlyCoveredLeafNames)
    {
        if (string.IsNullOrWhiteSpace(appRootDir) || !Directory.Exists(appRootDir))
        {
            return;
        }

        if (IsDirectoryReparsePoint(appRootDir)
            || GameDataSafetyFence.HasDisallowedReparsePointOnPath(appRootDir, out _))
        {
            builder.TryAdd(
                GameDataCategory.ConfigAndLogs,
                GameDataSourceRule.SteamEmulator,
                sourceLabel,
                appRootDir,
                $"{sourceLabel} 离线模拟器目录（重解析点受保护）",
                defaultSelected: false);
            return;
        }

        var covered = new HashSet<string>(explicitlyCoveredLeafNames, StringComparer.OrdinalIgnoreCase);
        bool anyChild = false;
        try
        {
            foreach (string entryPath in Directory.EnumerateFileSystemEntries(appRootDir))
            {
                anyChild = true;
                string leaf = Path.GetFileName(entryPath);
                if (string.IsNullOrWhiteSpace(leaf) || covered.Contains(leaf))
                {
                    continue;
                }

                if (IsFileSystemEntryReparsePoint(entryPath))
                {
                    builder.TryAdd(
                        category: GameDataCategory.ConfigAndLogs,
                        sourceRule: GameDataSourceRule.SteamEmulator,
                        sourceLabel: sourceLabel,
                        pathOrRegistryKey: entryPath,
                        description: $"{sourceLabel} 重解析点条目（已保护，{leaf}）",
                        defaultSelected: false);
                    continue;
                }

                bool isDir = Directory.Exists(entryPath);
                bool isLocalSaveSubdir = isDir && (
                    leaf.Equals("local", StringComparison.OrdinalIgnoreCase)
                    || leaf.Equals("storage", StringComparison.OrdinalIgnoreCase)
                    || leaf.Equals("save", StringComparison.OrdinalIgnoreCase)
                    || leaf.Equals("saves", StringComparison.OrdinalIgnoreCase));

                if (isLocalSaveSubdir)
                {
                    bool hasFiles = Directory.EnumerateFiles(entryPath, "*", new EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        RecurseSubdirectories = true,
                        MaxRecursionDepth = 4,
                        AttributesToSkip = FileAttributes.ReparsePoint,
                    }).Any();

                    builder.TryAdd(
                        category: hasFiles ? GameDataCategory.SaveData : GameDataCategory.ConfigAndLogs,
                        sourceRule: GameDataSourceRule.SteamEmulator,
                        sourceLabel: sourceLabel,
                        pathOrRegistryKey: entryPath,
                        description: hasFiles
                            ? $"{sourceLabel} 本地存档数据目录 ({leaf})"
                            : $"{sourceLabel} 本地存储目录 ({leaf})",
                        defaultSelected: true);
                }
                else
                {
                    builder.TryAdd(
                        category: GameDataCategory.ConfigAndLogs,
                        sourceRule: GameDataSourceRule.SteamEmulator,
                        sourceLabel: sourceLabel,
                        pathOrRegistryKey: entryPath,
                        description: isDir
                            ? $"{sourceLabel} 离线数据子目录 ({leaf})"
                            : $"{sourceLabel} 离线元数据/状态文件 ({leaf})",
                        defaultSelected: true);
                }
            }

            // If the AppId directory itself exists on disk with zero children (e.g. empty leftover after manual/partial delete),
            // surface the empty folder so one-click cleanup can remove it cleanly too.
            if (!anyChild)
            {
                builder.TryAdd(
                    category: GameDataCategory.ConfigAndLogs,
                    sourceRule: GameDataSourceRule.SteamEmulator,
                    sourceLabel: sourceLabel,
                    pathOrRegistryKey: appRootDir,
                    description: $"{sourceLabel} 空残留目录",
                    defaultSelected: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore inaccessible emulator directory.
        }
    }

    private static void AddEmulatorStatsSubdirResiduals(
        CandidateListBuilder builder,
        string sourceLabel,
        string statsDir,
        IReadOnlyCollection<string> coveredLeafNames)
    {
        if (string.IsNullOrWhiteSpace(statsDir)
            || !Directory.Exists(statsDir)
            || IsDirectoryReparsePoint(statsDir)
            || GameDataSafetyFence.HasDisallowedReparsePointOnPath(statsDir, out _))
        {
            return;
        }

        var covered = new HashSet<string>(coveredLeafNames, StringComparer.OrdinalIgnoreCase);
        try
        {
            bool anyChild = false;
            foreach (string entryPath in Directory.EnumerateFileSystemEntries(statsDir))
            {
                anyChild = true;
                string leaf = Path.GetFileName(entryPath);
                if (string.IsNullOrWhiteSpace(leaf) || covered.Contains(leaf))
                {
                    continue;
                }

                builder.TryAdd(
                    category: GameDataCategory.ConfigAndLogs,
                    sourceRule: GameDataSourceRule.SteamEmulator,
                    sourceLabel: sourceLabel,
                    pathOrRegistryKey: entryPath,
                    description: $"{sourceLabel} 统计状态数据 (Stats\\{leaf})",
                    defaultSelected: true);
            }

            if (!anyChild)
            {
                builder.TryAdd(
                    category: GameDataCategory.ConfigAndLogs,
                    sourceRule: GameDataSourceRule.SteamEmulator,
                    sourceLabel: sourceLabel,
                    pathOrRegistryKey: statsDir,
                    description: $"{sourceLabel} 空残留统计目录 (Stats)",
                    defaultSelected: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore unreadable Stats directory.
        }
    }

    private static void AddNativeAndPortableLocations(GameRecord game, GameDataManagementOptions effectiveOptions, CandidateListBuilder builder)
    {
        bool isLimbo = string.Equals(game.GogGameId, "1724299977", StringComparison.OrdinalIgnoreCase)
                       || game.SteamAppId == 48000;

        if (isLimbo)
        {
            string saveGameDir = Path.Combine(game.InstallDir, "save_game");
            builder.TryAdd(
                GameDataCategory.SaveData,
                GameDataSourceRule.NativeRule,
                "GOG 原生存档",
                saveGameDir,
                "LIMBO 原生加密存档与内置 13 项成就记录 (save_game\\savegame.txt)",
                defaultSelected: true);

            string rootSaveTxt = Path.Combine(game.InstallDir, "savegame.txt");
            if (File.Exists(rootSaveTxt))
            {
                builder.TryAdd(
                    GameDataCategory.SaveData,
                    GameDataSourceRule.NativeRule,
                    "GOG 原生存档",
                    rootSaveTxt,
                    "LIMBO 根目录原生存档 (savegame.txt)",
                    defaultSelected: true);
            }

            string roaming = effectiveOptions.ResolveAppDataRoaming();
            if (!string.IsNullOrWhiteSpace(roaming))
            {
                string playdeadDir = Path.Combine(roaming, "Playdead", "Limbo");
                if (Directory.Exists(playdeadDir))
                {
                    builder.TryAdd(
                        GameDataCategory.SaveData,
                        GameDataSourceRule.NativeRule,
                        "原生存档",
                        playdeadDir,
                        "Playdead Limbo AppData 存档目录",
                        defaultSelected: true);
                }
            }

            string settingsTxt = Path.Combine(game.InstallDir, "settings.txt");
            if (File.Exists(settingsTxt))
            {
                builder.TryAdd(
                    GameDataCategory.ConfigAndLogs,
                    GameDataSourceRule.NativeRule,
                    "游戏配置",
                    settingsTxt,
                    "LIMBO 显示与语言配置文件 (settings.txt)",
                    defaultSelected: false);
            }
        }
        else if (!string.IsNullOrWhiteSpace(game.InstallDir) && Directory.Exists(game.InstallDir))
        {
            // Generic portable save subfolder probe inside <GameDir> if present.
            foreach (string subName in new[] { "save_game", "saves", "save", "savedata", "userdata", "user_data" })
            {
                string candidate = Path.Combine(game.InstallDir, subName);
                if (Directory.Exists(candidate))
                {
                    builder.TryAdd(
                        GameDataCategory.SaveData,
                        GameDataSourceRule.NativeRule,
                        "便携存档",
                        candidate,
                        $"游戏内便携存档目录 ({subName})",
                        defaultSelected: true);
                }
            }
        }
    }

    private static readonly HashSet<string> SkippedGenericVendorDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft",
        "Windows",
        "Packages",
        "Temp",
        "Programs",
        "Google",
        "Mozilla",
        "NVIDIA",
        "NVIDIA Corporation",
        "AMD",
        "Intel",
        "Adobe",
        "JetBrains",
        "Apple",
        "Apple Computer",
        "Discord",
        "Spotify",
        "Slack",
        "Zoom",
        "Docker",
        "GitHub",
        "OneDrive",
        "D3DSCache",
        "CrashDumps",
        "ElevatedDiagnostics",
        "ConnectedDevicesPlatform",
        "Comms",
        "PeerDistRepub",
        "VirtualStore",
        "Publishers",
        "spawn",
        "spawn-dev",
        "Steam",
        "Valve",
        "CODEX",
        "RUNE",
        "PLAZA",
        "TENOKE",
        "EMPRESS",
        "SKIDROW",
        "Hoodlum",
        "OnlineFix",
        "SmartSteamEmu",
        "GSE Saves",
        "Goldberg SteamEmu Saves",
        "Goldberg SocialClub Emu Saves",
        "CreamAPI",
        "FLT",
        ".1911",
        "Rockstar Games",
        "My Games",
        "VALVE",
        "npm",
        "npm-cache",
        "pip",
        "NuGet",
        "dotnet",
        "Code",
        "Git",
        "Python",
    };

    private static readonly HashSet<string> SkippedGenericRegistryVendors = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft",
        "Windows",
        "Classes",
        "Policies",
        "RegisteredApplications",
        "Wow6432Node",
        "Google",
        "Mozilla",
        "NVIDIA Corporation",
        "AMD",
        "Intel",
        "Adobe",
        "Valve",
        "GLR",
        "GL2020",
        "Clients",
        "ODBC",
        "Python",
        "JetBrains",
        "GitForWindows",
        "7-Zip",
        "WinRAR",
    };

    /// <summary>
    /// Existing-only fallback scan across standard Windows game data roots (<c>Saved Games</c>, <c>LocalLow</c>,
    /// <c>AppData\Roaming</c>, <c>AppData\Local</c>, <c>Documents</c>, engine containers <c>Godot\app_userdata</c> /
    /// <c>RenPy</c> / <c>LOVE</c>, and <c>HKCU\&lt;SoftwarePrefix&gt;\&lt;Vendor&gt;\&lt;Game&gt;</c>).
    /// Strictly gated by <see cref="GameDataSafetyFence.IsGameSpecificSegment"/> and never emits phantom non-existent paths,
    /// ensuring game data is still found offline or after <see cref="GameRecord.InstallDir"/> has been deleted.
    /// </summary>
    private static void AddKnownRootAndRegistryFallbackLocations(
        GameRecord game,
        GameDataTargetIdentity identity,
        GameDataManagementOptions effectiveOptions,
        CandidateListBuilder builder,
        SpawnPaths spawnPaths)
    {
        var variants = BuildDeterministicFolderVariants(game, identity);
        string fullInstallDir = string.IsNullOrWhiteSpace(game.InstallDir)
            ? string.Empty
            : SafeFullPathTrimmed(game.InstallDir);
        string fullSpawnDataRoot = SafeFullPathTrimmed(spawnPaths.DataRoot);

        void TryAddDiscoveredFolder(string candidateDir, string sourceLabel, string description)
        {
            if (string.IsNullOrWhiteSpace(candidateDir)
                || !Directory.Exists(candidateDir)
                || IsDirectoryReparsePoint(candidateDir)
                || builder.HasEntryEqualOrUnder(candidateDir))
            {
                return;
            }

            string normCandidate = SafeFullPathTrimmed(candidateDir);
            if (string.IsNullOrEmpty(normCandidate))
            {
                return;
            }

            // Never emit the game's own install directory, any parent/child of it, or SPAWN's own data root.
            if (!string.IsNullOrEmpty(fullInstallDir)
                && (IsSameOrParentPath(normCandidate, fullInstallDir) || IsSameOrParentPath(fullInstallDir, normCandidate)))
            {
                return;
            }

            if (!string.IsNullOrEmpty(fullSpawnDataRoot)
                && (IsSameOrParentPath(normCandidate, fullSpawnDataRoot) || IsSameOrParentPath(fullSpawnDataRoot, normCandidate)))
            {
                return;
            }

            string ueSaved = Path.Combine(normCandidate, "Saved");
            if (Directory.Exists(ueSaved) && !IsDirectoryReparsePoint(ueSaved)
                && (Directory.Exists(Path.Combine(ueSaved, "SaveGames")) || Directory.Exists(Path.Combine(ueSaved, "Config"))))
            {
                AddUnrealSavedSubtree(ueSaved, sourceLabel, requireSaveGamesExists: true, builder);
                return;
            }

            builder.TryAdd(
                GameDataCategory.SaveData,
                GameDataSourceRule.NativeRule,
                sourceLabel,
                normCandidate,
                description,
                defaultSelected: true);
        }

        void ProbeRootDepth1And2(string? rootDir, string sourceLabel, string description, bool probeDepth1, bool probeDepth2)
        {
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir) || IsDirectoryReparsePoint(rootDir))
            {
                return;
            }

            if (probeDepth1)
            {
                foreach (string matched in FindMatchingChildDirectories(rootDir, identity, variants))
                {
                    TryAddDiscoveredFolder(matched, sourceLabel, description);
                }
            }

            if (!probeDepth2)
            {
                return;
            }

            try
            {
                foreach (string vendorDir in Directory.EnumerateDirectories(rootDir))
                {
                    if (IsDirectoryReparsePoint(vendorDir))
                    {
                        continue;
                    }

                    string vendorLeaf = Path.GetFileName(vendorDir);
                    if (string.IsNullOrWhiteSpace(vendorLeaf)
                        || vendorLeaf.StartsWith('.')
                        || SkippedGenericVendorDirectories.Contains(vendorLeaf))
                    {
                        continue;
                    }

                    foreach (string matchedGameDir in FindMatchingChildDirectories(vendorDir, identity, variants))
                    {
                        TryAddDiscoveredFolder(matchedGameDir, sourceLabel, $"{description} ({vendorLeaf})");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ignore inaccessible root directory.
            }
        }

        string savedGames = effectiveOptions.ResolveSavedGames();
        string localLow = effectiveOptions.ResolveLocalLow();
        string roaming = effectiveOptions.ResolveAppDataRoaming();
        string localAppData = effectiveOptions.ResolveLocalAppData();
        string userDocs = effectiveOptions.ResolveUserDocuments();

        ProbeRootDepth1And2(savedGames, "Saved Games", "Windows Saved Games 游戏存档目录", probeDepth1: true, probeDepth2: true);
        ProbeRootDepth1And2(localLow, "LocalLow 存档", "AppData LocalLow 游戏存档与数据目录", probeDepth1: false, probeDepth2: true);
        ProbeRootDepth1And2(roaming, "AppData Roaming", "AppData Roaming 游戏存档目录", probeDepth1: true, probeDepth2: true);
        ProbeRootDepth1And2(localAppData, "AppData Local", "AppData Local 游戏数据目录", probeDepth1: true, probeDepth2: true);
        ProbeRootDepth1And2(userDocs, "文档存档", "用户文档游戏存档目录", probeDepth1: true, probeDepth2: true);

        // Engine-specific shared containers under %APPDATA% (Godot\app_userdata\<Game>, RenPy\<Game>, LOVE\<Game>)
        if (!string.IsNullOrWhiteSpace(roaming))
        {
            foreach (var (subPath, label, desc) in new[]
            {
                (Path.Combine(roaming, "Godot", "app_userdata"), "Godot 引擎", "Godot 游戏存档与用户数据目录"),
                (Path.Combine(roaming, "RenPy"), "Ren'Py 引擎", "Ren'Py 游戏存档目录"),
                (Path.Combine(roaming, "LOVE"), "LÖVE 引擎", "LÖVE 游戏存档目录"),
            })
            {
                foreach (string matched in FindMatchingChildDirectories(subPath, identity, variants))
                {
                    TryAddDiscoveredFolder(matched, label, desc);
                }
            }
        }

        // Existing HKCU\<HkcuSoftwarePrefix>\<Vendor>\<Game> registry key fallback (strictly under configured prefix for test isolation).
        string softwarePrefix = string.IsNullOrWhiteSpace(effectiveOptions.HkcuSoftwarePrefix)
            ? "Software"
            : effectiveOptions.HkcuSoftwarePrefix.Trim('\\');
        try
        {
            using var softwareKey = Registry.CurrentUser.OpenSubKey(softwarePrefix, writable: false);
            if (softwareKey is not null)
            {
                foreach (string vendorName in softwareKey.GetSubKeyNames())
                {
                    if (string.IsNullOrWhiteSpace(vendorName) || SkippedGenericRegistryVendors.Contains(vendorName))
                    {
                        continue;
                    }

                    try
                    {
                        using var vendorKey = softwareKey.OpenSubKey(vendorName, writable: false);
                        if (vendorKey is null)
                        {
                            continue;
                        }

                        foreach (string gameKeyName in vendorKey.GetSubKeyNames())
                        {
                            if (!GameDataSafetyFence.IsGameSpecificSegment(gameKeyName, identity))
                            {
                                continue;
                            }

                            string fullRegKey = $@"HKCU\{softwarePrefix}\{vendorName}\{gameKeyName}";
                            builder.TryAdd(
                                GameDataCategory.RegistryData,
                                GameDataSourceRule.NativeRule,
                                "注册表数据",
                                fullRegKey,
                                $"游戏注册表配置与存档键值 ({vendorName}\\{gameKeyName})",
                                defaultSelected: true);
                        }
                    }
                    catch
                    {
                        // Ignore unreadable vendor registry subkey.
                    }
                }
            }
        }
        catch
        {
            // Ignore unreadable HKCU software root.
        }
    }

    // -------------------------------------------------------------------------
    // Candidate Aggregation, Inspection & Registry / Backup Helpers
    // -------------------------------------------------------------------------

    public static string ComputeDeterministicEntryId(string gameId, GameDataCategory category, string normalizedTarget)
    {
        string raw = $"{gameId}|{category}|{normalizedTarget.ToUpperInvariant()}";
        ulong hash = XxHash64.HashToUInt64(Encoding.UTF8.GetBytes(raw));
        return $"gd-{hash:x16}";
    }

    private sealed class CandidateListBuilder(
        string gameId,
        string installDir,
        GameDataTargetIdentity identity,
        SpawnPaths spawnPaths,
        GameDataManagementOptions options)
    {
        private readonly Dictionary<string, GameDataEntryDto> _entries = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> TrustedRuleEntryIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UserCustomEntryIds { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool HasEntryEqualOrUnder(string directoryPath)
        {
            string normalizedDir;
            try
            {
                normalizedDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
            }
            catch
            {
                return false;
            }

            string prefix = normalizedDir + Path.DirectorySeparatorChar;
            foreach (string key in _entries.Keys)
            {
                if (string.Equals(key, normalizedDir, StringComparison.OrdinalIgnoreCase)
                    || key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public void TryAddTrusted(
            GameDataCategory category,
            GameDataSourceRule sourceRule,
            string sourceLabel,
            string pathOrRegistryKey,
            string description,
            bool defaultSelected,
            bool isUserCustomPath) =>
            TryAddCore(
                category,
                sourceRule,
                sourceLabel,
                pathOrRegistryKey,
                description,
                defaultSelected,
                useTrustedFence: true,
                isUserCustomPath: isUserCustomPath);

        public void TryAdd(
            GameDataCategory category,
            GameDataSourceRule sourceRule,
            string sourceLabel,
            string pathOrRegistryKey,
            string description,
            bool defaultSelected) =>
            TryAddCore(
                category,
                sourceRule,
                sourceLabel,
                pathOrRegistryKey,
                description,
                defaultSelected,
                useTrustedFence: false,
                isUserCustomPath: false);

        private void TryAddCore(
            GameDataCategory category,
            GameDataSourceRule sourceRule,
            string sourceLabel,
            string pathOrRegistryKey,
            string description,
            bool defaultSelected,
            bool useTrustedFence,
            bool isUserCustomPath)
        {
            if (string.IsNullOrWhiteSpace(pathOrRegistryKey))
            {
                return;
            }

            bool isRegistry = category == GameDataCategory.RegistryData
                              || pathOrRegistryKey.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase)
                              || pathOrRegistryKey.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase)
                              || pathOrRegistryKey.StartsWith(@"HKEY_", StringComparison.OrdinalIgnoreCase);

            string normalizedKey;
            bool isSafe;
            string? safetyNote;
            bool exists = false;
            int fileCount = 0;
            long totalBytes = 0;
            DateTimeOffset? lastModifiedUtc = null;

            if (isRegistry)
            {
                category = GameDataCategory.RegistryData;
                normalizedKey = pathOrRegistryKey.Trim().Replace('/', '\\').TrimEnd('\\');
                var (safe, subKey, reason) = GameDataSafetyFence.ValidateRegistryTarget(normalizedKey, options);
                isSafe = safe;
                safetyNote = reason;

                if (!string.IsNullOrWhiteSpace(subKey))
                {
                    var (regExists, valCount, approxBytes) = InspectRegistryStats(subKey);
                    exists = regExists;
                    fileCount = valCount;
                    totalBytes = approxBytes;
                }
            }
            else
            {
                if (GameDataSafetyFence.ContainsUnsafeRawPathSyntax(pathOrRegistryKey, out _))
                {
                    return;
                }

                try
                {
                    normalizedKey = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pathOrRegistryKey));
                }
                catch
                {
                    return;
                }

                bool hasDirectOrAncestorReparse = IsFileSystemEntryReparsePoint(normalizedKey)
                    || GameDataSafetyFence.HasDisallowedReparsePointOnPath(normalizedKey, out _);

                var (safe, reason) = useTrustedFence
                    ? GameDataSafetyFence.ValidateTrustedSaveTarget(normalizedKey, installDir, spawnPaths, options, isUserCustomPath)
                    : GameDataSafetyFence.ValidateFilesystemTarget(normalizedKey, installDir, identity, spawnPaths, options);
                if (safe && (hasDirectOrAncestorReparse || ContainsDisallowedReparsePointOrSubtree(normalizedKey, installDir, identity, options)))
                {
                    safe = false;
                    hasDirectOrAncestorReparse = true;
                    reason = $"安全围栏拦截：目标路径或其子目录包含符号链接/NTFS 目录联接点 (ReparsePoint)，严禁递归清理：{normalizedKey}";
                }

                isSafe = safe;
                safetyNote = reason;

                if (Directory.Exists(normalizedKey) || File.Exists(normalizedKey))
                {
                    exists = true;
                    if (!hasDirectOrAncestorReparse)
                    {
                        (fileCount, totalBytes, lastModifiedUtc) = InspectFilesystemStats(normalizedKey);
                    }
                }
            }

            if (_entries.TryGetValue(normalizedKey, out var existing))
            {
                bool shouldUpgradeLabel = existing.SourceRule == GameDataSourceRule.PCGamingWiki && sourceRule != GameDataSourceRule.PCGamingWiki;
                bool shouldUpgradeSafety = !existing.IsSafeToClean && useTrustedFence && isSafe;
                if (shouldUpgradeLabel || shouldUpgradeSafety)
                {
                    var updated = existing with
                    {
                        SourceRule = shouldUpgradeLabel || existing.SourceRule == GameDataSourceRule.PCGamingWiki ? sourceRule : existing.SourceRule,
                        SourceLabel = sourceLabel,
                        Description = description,
                    };

                    if (shouldUpgradeSafety)
                    {
                        updated = updated with
                        {
                            IsSafeToClean = true,
                            SafetyNote = null,
                            DefaultSelected = defaultSelected,
                            Exists = exists,
                            FileCount = fileCount,
                            TotalBytes = totalBytes,
                            LastModifiedUtc = lastModifiedUtc,
                        };
                    }

                    _entries[normalizedKey] = updated;
                }

                if (useTrustedFence && isSafe)
                {
                    TrustedRuleEntryIds.Add(existing.EntryId);
                    if (isUserCustomPath)
                    {
                        UserCustomEntryIds.Add(existing.EntryId);
                    }
                }

                return;
            }

            string entryId = ComputeDeterministicEntryId(gameId, category, normalizedKey);
            if (useTrustedFence && isSafe)
            {
                TrustedRuleEntryIds.Add(entryId);
                if (isUserCustomPath)
                {
                    UserCustomEntryIds.Add(entryId);
                }
            }

            _entries[normalizedKey] = new GameDataEntryDto
            {
                EntryId = entryId,
                GameId = gameId,
                Category = category,
                SourceRule = sourceRule,
                SourceLabel = sourceLabel,
                PathOrRegistryKey = normalizedKey,
                Description = description,
                Exists = exists,
                FileCount = fileCount,
                TotalBytes = totalBytes,
                IsSafeToClean = isSafe,
                SafetyNote = safetyNote,
                DefaultSelected = isSafe && defaultSelected,
                LastModifiedUtc = lastModifiedUtc,
            };
        }

        public List<GameDataEntryDto> BuildSorted() =>
            _entries.Values
                .OrderBy(e => e.Category)
                .ThenByDescending(e => e.Exists)
                .ThenBy(e => e.PathOrRegistryKey, StringComparer.OrdinalIgnoreCase)
                .ToList();
    }

    private bool IsGameCurrentlyRunning(GameRecord game) =>
        _launchService.GetActiveSession(game.GameId) is not null;

    private static bool DoesTargetCurrentlyExist(GameDataEntryDto entry)
    {
        if (entry.IsRegistryEntry)
        {
            return DoesRegistrySubKeyExist(entry.PathOrRegistryKey);
        }

        return Directory.Exists(entry.PathOrRegistryKey) || File.Exists(entry.PathOrRegistryKey);
    }

    private static bool DoesRegistrySubKeyExist(string regPath)
    {
        const string HkcuPrefix = @"HKCU\";
        if (!regPath.StartsWith(HkcuPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(regPath[HkcuPrefix.Length..], writable: false);
            return key is not null;
        }
        catch
        {
            return false;
        }
    }

    private static (bool Exists, int ValueCount, long ApproxBytes) InspectRegistryStats(string subKeyUnderCurrentUser)
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(subKeyUnderCurrentUser, writable: false);
            if (root is null)
            {
                return (false, 0, 0);
            }

            int count = 0;
            long bytes = 0;

            void WalkKey(RegistryKey key, int depth)
            {
                if (depth > 8)
                {
                    return;
                }

                foreach (string valName in key.GetValueNames())
                {
                    count++;
                    object? val = key.GetValue(valName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    bytes += EstimateRegistryValueSize(val);
                }

                foreach (string childName in key.GetSubKeyNames())
                {
                    using var child = key.OpenSubKey(childName, writable: false);
                    if (child is not null)
                    {
                        WalkKey(child, depth + 1);
                    }
                }
            }

            WalkKey(root, 0);
            return (true, Math.Max(1, count), bytes);
        }
        catch
        {
            return (false, 0, 0);
        }
    }

    private static long EstimateRegistryValueSize(object? val) => val switch
    {
        byte[] b => b.Length,
        string s => Encoding.UTF8.GetByteCount(s),
        string[] arr => arr.Sum(x => Encoding.UTF8.GetByteCount(x ?? string.Empty)),
        int => 4,
        long => 8,
        _ => 8,
    };

    private static (int FileCount, long TotalBytes, DateTimeOffset? LastModifiedUtc) InspectFilesystemStats(string targetPath)
    {
        try
        {
            if (IsFileSystemEntryReparsePoint(targetPath)
                || GameDataSafetyFence.HasDisallowedReparsePointOnPath(targetPath, out _))
            {
                return (0, 0, null);
            }

            if (File.Exists(targetPath))
            {
                var fi = new FileInfo(targetPath);
                return (1, fi.Length, new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero));
            }

            if (!Directory.Exists(targetPath))
            {
                return (0, 0, null);
            }

            int count = 0;
            long bytes = 0;
            DateTime latestUtc = DateTime.MinValue;

            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                MaxRecursionDepth = 8,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };

            foreach (string file in Directory.EnumerateFiles(targetPath, "*", opts))
            {
                var fi = new FileInfo(file);
                count++;
                bytes += fi.Length;
                if (fi.LastWriteTimeUtc > latestUtc)
                {
                    latestUtc = fi.LastWriteTimeUtc;
                }
            }

            DateTimeOffset? mod = latestUtc > DateTime.MinValue
                ? new DateTimeOffset(latestUtc, TimeSpan.Zero)
                : new DateTimeOffset(Directory.GetLastWriteTimeUtc(targetPath), TimeSpan.Zero);

            return (count, bytes, mod);
        }
        catch
        {
            return (0, 0, null);
        }
    }

    private static List<GameDataEntryDto> DeduplicateNestedFilesystemTargets(List<GameDataEntryDto> entries)
    {
        var dirs = entries
            .Where(e => !e.IsRegistryEntry && Directory.Exists(e.PathOrRegistryKey))
            .Select(e => Path.TrimEndingDirectorySeparator(Path.GetFullPath(e.PathOrRegistryKey)))
            .OrderBy(p => p.Length)
            .ToList();

        var result = new List<GameDataEntryDto>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry.IsRegistryEntry)
            {
                result.Add(entry);
                continue;
            }

            string norm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry.PathOrRegistryKey));
            bool coveredByParent = dirs.Any(d =>
                !string.Equals(d, norm, StringComparison.OrdinalIgnoreCase)
                && norm.StartsWith(d + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

            if (!coveredByParent)
            {
                result.Add(entry);
            }
        }

        return result;
    }

    private static void TrackPotentialEmptyCleanupParent(
        GameDataEntryDto entry,
        GameRecord game,
        GameDataTargetIdentity identity,
        HashSet<string> candidateParents,
        GameDataManagementOptions effectiveOptions)
    {
        string fullInstallDir = string.IsNullOrWhiteSpace(game.InstallDir)
            ? string.Empty
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(game.InstallDir));

        int? effectiveAppId = identity.SteamAppId ?? game.SteamAppId;
        if (entry.SourceRule == GameDataSourceRule.SteamEmulator && effectiveAppId is > 0)
        {
            string idStr = effectiveAppId.Value.ToString(CultureInfo.InvariantCulture);
            var intermediates = new List<string>(4);
            var parent = Directory.GetParent(entry.PathOrRegistryKey);
            while (parent is not null)
            {
                string fullParent = Path.TrimEndingDirectorySeparator(parent.FullName);
                if (!string.IsNullOrEmpty(fullInstallDir)
                    && (string.Equals(fullParent, fullInstallDir, StringComparison.OrdinalIgnoreCase)
                        || GameDataSafetyFence.IsSameOrParentDirectory(fullParent, fullInstallDir)))
                {
                    break;
                }

                intermediates.Add(fullParent);
                if (string.Equals(parent.Name, idStr, StringComparison.OrdinalIgnoreCase))
                {
                    foreach (string dir in intermediates)
                    {
                        candidateParents.Add(dir);
                    }

                    break;
                }

                parent = parent.Parent;
            }

            return;
        }

        // Also prune completely empty game-specific leaf containers (e.g. ...\Rockstar Games\GTA III Definitive Edition\Profiles
        // and ...\Rockstar Games\GTA III Definitive Edition, or Steam\userdata\<uid>\<AppId>), stopping strictly BEFORE any shared publisher/root parent!
        var current = Directory.GetParent(entry.PathOrRegistryKey);
        while (current is not null)
        {
            string fullCurrent = Path.TrimEndingDirectorySeparator(current.FullName);
            if (!string.IsNullOrEmpty(fullInstallDir)
                && (string.Equals(fullCurrent, fullInstallDir, StringComparison.OrdinalIgnoreCase)
                    || fullCurrent.StartsWith(fullInstallDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            {
                break;
            }

            if (!GameDataSafetyFence.IsGameSpecificPathOutsideInstall(fullCurrent, identity, effectiveOptions))
            {
                break;
            }

            candidateParents.Add(fullCurrent);
            current = current.Parent;
        }
    }

    private static void TryDeleteDirectoryIfCompletelyEmpty(string dirPath)
    {
        try
        {
            if (Directory.Exists(dirPath)
                && (File.GetAttributes(dirPath) & FileAttributes.ReparsePoint) == 0
                && !Directory.EnumerateFileSystemEntries(dirPath).Any())
            {
                Directory.Delete(dirPath, recursive: false);
            }
        }
        catch
        {
            // Ignore non-empty, reparse-point, or locked folder.
        }
    }

    private static void DeleteFileSafely(string filePath)
    {
        ClearReadOnlyIfRegularFile(filePath);
        File.Delete(filePath);
    }

    private static void DeleteDirectorySafely(string targetDir)
    {
        ClearReadOnlyAttributesInVerifiedSubtree(targetDir);
        Directory.Delete(targetDir, recursive: true);
    }

    private static void ClearReadOnlyIfRegularFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return;
            }

            FileAttributes attrs = File.GetAttributes(filePath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                return;
            }

            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
            }
        }
        catch
        {
            // Let the subsequent delete/copy report any access failure cleanly.
        }
    }

    private static bool IsFileSystemEntryReparsePoint(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                return false;
            }

            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }

    private static void ClearReadOnlyAttributesInVerifiedSubtree(string rootDir)
    {
        var enumOpts = new EnumerationOptions
        {
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
            AttributesToSkip = 0,
        };

        void Walk(DirectoryInfo dir, int depth)
        {
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException($"安全围栏拦截：删除过程中检测到重解析点 ({dir.FullName})。");
            }

            if (depth > 24)
            {
                throw new InvalidOperationException($"安全围栏拦截：目录层级超过安全上限（>24 层），已中止递归清理 ({dir.FullName})。");
            }

            if ((dir.Attributes & FileAttributes.ReadOnly) != 0)
            {
                dir.Attributes &= ~FileAttributes.ReadOnly;
            }

            foreach (FileSystemInfo child in dir.EnumerateFileSystemInfos("*", enumOpts))
            {
                if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidOperationException($"安全围栏拦截：删除过程中检测到重解析点 ({child.FullName})。");
                }

                if (child is DirectoryInfo childDir)
                {
                    Walk(childDir, depth + 1);
                }
                else if ((child.Attributes & FileAttributes.ReadOnly) != 0)
                {
                    child.Attributes &= ~FileAttributes.ReadOnly;
                }
            }
        }

        if (Directory.Exists(rootDir))
        {
            Walk(new DirectoryInfo(rootDir), 0);
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);

        foreach (string file in Directory.EnumerateFiles(sourceDir))
        {
            string destFile = Path.Combine(destinationDir, Path.GetFileName(file));
            ClearReadOnlyIfRegularFile(destFile);
            File.Copy(file, destFile, overwrite: true);
            ClearReadOnlyIfRegularFile(destFile);
        }

        foreach (string subDir in Directory.EnumerateDirectories(sourceDir))
        {
            var info = new DirectoryInfo(subDir);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            CopyDirectoryRecursive(subDir, Path.Combine(destinationDir, info.Name));
        }
    }

    private static RegistryNodeModel ExportRegistryTree(RegistryKey key)
    {
        var values = new List<RegistryValueEntryModel>();
        foreach (string name in key.GetValueNames())
        {
            RegistryValueKind kind = key.GetValueKind(name);
            object? rawVal = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (rawVal is null)
            {
                continue;
            }

            string encoded = kind switch
            {
                RegistryValueKind.Binary when rawVal is byte[] bytes => Convert.ToBase64String(bytes),
                RegistryValueKind.MultiString when rawVal is string[] arr => JsonSerializer.Serialize(arr),
                RegistryValueKind.DWord => Convert.ToInt32(rawVal, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
                RegistryValueKind.QWord => Convert.ToInt64(rawVal, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
                _ => rawVal.ToString() ?? string.Empty,
            };

            values.Add(new RegistryValueEntryModel
            {
                Name = name,
                Kind = kind.ToString(),
                EncodedValue = encoded,
            });
        }

        var subKeys = new Dictionary<string, RegistryNodeModel>(StringComparer.OrdinalIgnoreCase);
        foreach (string childName in key.GetSubKeyNames())
        {
            using var child = key.OpenSubKey(childName, writable: false);
            if (child is not null)
            {
                subKeys[childName] = ExportRegistryTree(child);
            }
        }

        return new RegistryNodeModel
        {
            Values = values,
            SubKeys = subKeys,
        };
    }

    private static void ImportRegistryTree(RegistryKey targetKey, RegistryNodeModel node)
    {
        foreach (var val in node.Values)
        {
            if (!Enum.TryParse<RegistryValueKind>(val.Kind, ignoreCase: true, out var kind))
            {
                kind = RegistryValueKind.String;
            }

            object valueToWrite = kind switch
            {
                RegistryValueKind.Binary => Convert.FromBase64String(val.EncodedValue),
                RegistryValueKind.MultiString => JsonSerializer.Deserialize<string[]>(val.EncodedValue) ?? [],
                RegistryValueKind.DWord => int.TryParse(val.EncodedValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int dw) ? dw : 0,
                RegistryValueKind.QWord => long.TryParse(val.EncodedValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out long qw) ? qw : 0L,
                _ => val.EncodedValue,
            };

            targetKey.SetValue(val.Name, valueToWrite, kind);
        }

        foreach (var kvp in node.SubKeys)
        {
            using var child = targetKey.CreateSubKey(kvp.Key, writable: true);
            if (child is not null)
            {
                ImportRegistryTree(child, kvp.Value);
            }
        }
    }

    private static async Task WriteManifestAtomicAsync(string manifestPath, UndoManifestModel manifest, CancellationToken cancellationToken)
    {
        string tmp = manifestPath + ".tmp";
        string json = JsonSerializer.Serialize(manifest, ManifestJsonOptions);
        await File.WriteAllTextAsync(tmp, json, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        File.Move(tmp, manifestPath, overwrite: true);
    }

    /// <summary>
    /// Records a freshly backed-up item in the pending journal. Must succeed before the original is removed, otherwise
    /// the exception aborts this item and the original stays untouched.
    /// </summary>
    private static async Task AppendJournalItemAsync(
        string manifestPath,
        UndoManifestModel manifest,
        UndoManifestItem item,
        long totalBytesSoFar,
        CancellationToken cancellationToken)
    {
        item.State = UndoManifestItemState.BackedUp;
        manifest.Items.Add(item);
        manifest.TotalBytes = totalBytesSoFar + item.SizeBytes;
        try
        {
            await WriteManifestAtomicAsync(manifestPath, manifest, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            manifest.Items.Remove(item);
            throw;
        }
    }

    private async Task MarkJournalItemRemovedAsync(string manifestPath, UndoManifestModel? manifest, UndoManifestItem? item, long totalBytes)
    {
        if (manifest is null || item is null)
        {
            return;
        }

        item.State = UndoManifestItemState.Removed;
        manifest.TotalBytes = totalBytes;
        try
        {
            // Original already removed: never cancel this write half-way.
            await WriteManifestAtomicAsync(manifestPath, manifest, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The item is already journaled as BackedUp, which is still fully restorable.
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning(ex, "Failed to mark undo journal item as removed: {Target}.", item.OriginalPathOrKey);
            }
        }
    }

    private static bool IsSafeSnapshotIdentifier(string snapshotId)
    {
        string trimmed = snapshotId.Trim();
        if (trimmed.Length == 0 || trimmed is "." or "..")
        {
            return false;
        }

        return !trimmed.Contains('\\', StringComparison.Ordinal)
               && !trimmed.Contains('/', StringComparison.Ordinal)
               && !trimmed.Contains("..", StringComparison.Ordinal)
               && !trimmed.Contains(':', StringComparison.Ordinal);
    }

    private async Task<List<(UndoManifestModel Manifest, string SnapshotDirectory)>> LoadAllUndoManifestsAsync(
        string gameId,
        CancellationToken cancellationToken)
    {
        string gameTrashRoot = _paths.GetGameTrashDirectory(gameId);
        if (!Directory.Exists(gameTrashRoot))
        {
            return [];
        }

        var manifests = new List<(UndoManifestModel Manifest, string SnapshotDirectory)>();
        foreach (string subDir in Directory.EnumerateDirectories(gameTrashRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string manifestPath = Path.Combine(subDir, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                continue;
            }

            try
            {
                string json = await File.ReadAllTextAsync(manifestPath, Encoding.UTF8, cancellationToken)
                    .ConfigureAwait(false);
                var parsed = JsonSerializer.Deserialize<UndoManifestModel>(json, ManifestJsonOptions);
                if (parsed is not null)
                {
                    manifests.Add((parsed, subDir));
                }
            }
            catch
            {
                // Skip corrupted trash manifest.
            }
        }

        manifests.Sort(static (left, right) =>
        {
            int cmp = right.Manifest.CreatedUtc.CompareTo(left.Manifest.CreatedUtc);
            return cmp != 0
                ? cmp
                : string.Compare(right.Manifest.SnapshotId, left.Manifest.SnapshotId, StringComparison.Ordinal);
        });

        return manifests;
    }

    private async Task<(UndoManifestModel Manifest, string SnapshotDirectory)?> LoadLatestUndoManifestAsync(
        string gameId,
        CancellationToken cancellationToken)
    {
        var all = await LoadAllUndoManifestsAsync(gameId, cancellationToken).ConfigureAwait(false);
        return all.Count > 0 ? all[0] : null;
    }

    private static List<PcGamingWikiRawRule> DeserializeCachedRules(string? rulesJson)
    {
        if (string.IsNullOrWhiteSpace(rulesJson))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<PcGamingWikiRawRule>>(rulesJson, ManifestJsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static GameDataUndoSnapshotDto ToUndoDto(UndoManifestModel manifest, string snapshotDir)
    {
        int payloadFileCount = 0;
        long payloadBytes = 0;
        try
        {
            string filesDir = Path.Combine(snapshotDir, "files");
            if (Directory.Exists(filesDir))
            {
                var (fc, fb, _) = InspectFilesystemStats(filesDir);
                payloadFileCount += fc;
                payloadBytes += fb;
            }

            string regDir = Path.Combine(snapshotDir, "registry");
            if (Directory.Exists(regDir))
            {
                var (rc, rb, _) = InspectFilesystemStats(regDir);
                payloadFileCount += rc;
                payloadBytes += rb;
            }
        }
        catch
        {
            // Fall back to manifest-recorded metadata.
        }

        return new GameDataUndoSnapshotDto
        {
            SnapshotId = manifest.SnapshotId,
            GameId = manifest.GameId,
            BackupDirectory = snapshotDir,
            CreatedUtc = manifest.CreatedUtc,
            BackedUpEntryCount = manifest.Items.Count,
            BackedUpFileCount = payloadFileCount > 0 ? payloadFileCount : manifest.Items.Count,
            TotalBytes = Math.Max(manifest.TotalBytes, payloadBytes),
            IncludedSpawnStateReset = manifest.IncludedSpawnStateReset,
            Status = string.IsNullOrWhiteSpace(manifest.Status) ? UndoManifestStatus.Completed : manifest.Status,
            BackedUpTargets = manifest.Items.Select(static i => i.OriginalPathOrKey).ToArray(),
        };
    }

    private static (bool IsSafe, string? Reason) MapRegValidation((bool IsSafe, string? SubKey, string? Reason) reg) =>
        (reg.IsSafe, reg.Reason);

    // -------------------------------------------------------------------------
    // Undo Snapshot Serialization Models
    // -------------------------------------------------------------------------

    private static class UndoManifestStatus
    {
        public const string Pending = "pending";
        public const string Completed = "completed";
    }

    private static class UndoManifestItemState
    {
        public const string BackedUp = "backed-up";
        public const string Removed = "removed";
    }

    private sealed class UndoManifestModel
    {
        public required string SnapshotId { get; init; }
        public required string GameId { get; init; }
        public DateTimeOffset CreatedUtc { get; init; }

        /// <summary><c>pending</c> while cleanup is in progress (or was interrupted); <c>completed</c> afterwards.</summary>
        public string Status { get; set; } = UndoManifestStatus.Completed;
        public long TotalBytes { get; set; }
        public bool IncludedSpawnStateReset { get; set; }
        public List<UndoManifestItem> Items { get; init; } = [];
        public SpawnLedgerBackupModel? SpawnLedgerBackup { get; init; }
    }

    private sealed class UndoManifestItem
    {
        public required string EntryId { get; init; }
        public GameDataCategory Category { get; init; }
        public required string TargetKind { get; init; }
        public required string OriginalPathOrKey { get; init; }
        public string? RegistrySubKey { get; init; }
        public required string BackupRelPath { get; init; }
        public long SizeBytes { get; init; }
        public bool IsTrustedRule { get; init; }
        public bool IsUserCustomPath { get; init; }

        /// <summary><c>backed-up</c> once the backup copy is durable; <c>removed</c> after the original was deleted.</summary>
        public string State { get; set; } = UndoManifestItemState.Removed;
    }

    private sealed class SpawnLedgerBackupModel
    {
        public long TotalActiveSec { get; init; }
        public long TotalBackgroundSec { get; init; }
        public long TotalAfkSec { get; init; }
        public DateTimeOffset? LastPlayedUtc { get; init; }
        public List<PlaySessionRecord> PlaySessions { get; init; } = [];
        public List<AchievementUnlockDto> AchievementUnlocks { get; init; } = [];
    }

    private sealed class RegistryNodeModel
    {
        public List<RegistryValueEntryModel> Values { get; init; } = [];
        public Dictionary<string, RegistryNodeModel> SubKeys { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class RegistryValueEntryModel
    {
        public string Name { get; init; } = string.Empty;
        public string Kind { get; init; } = "String";
        public string EncodedValue { get; init; } = string.Empty;
    }
}
