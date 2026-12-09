using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Core.AntiCheat;

namespace Spawn.Modules.Launcher;

/// <summary>
/// Implements <see cref="IGameLibraryService"/>: single-game folder/exe import, multi-folder library root scanning,
/// non-destructive rescanning with four-layer static anti-cheat classification and <c>VerifiedOfflineBypass</c>
/// lifecycle enforcement, metadata editing, and safe catalog removal (never deleting user game files).
/// </summary>
public sealed class GameLibraryService : IGameLibraryService
{
    private readonly SpawnDatabase _database;
    private readonly SpawnPaths _paths;
    private readonly GameDirectoryScanner _scanner;
    private readonly ISpawnEventBus _eventBus;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<GameLibraryService> _logger;
    private readonly ITrainerSafetyGate? _trainerSafetyGate;
    private readonly GameScanOptions? _scanOptions;
    private readonly ISteamClientLocator _steamClientLocator;
    private readonly SteamLibraryDiscoveryService _steamLibraryDiscovery;

    public GameLibraryService(
        SpawnDatabase database,
        SpawnPaths paths,
        GameDirectoryScanner scanner,
        ISpawnEventBus eventBus,
        TimeProvider? timeProvider = null,
        ILogger<GameLibraryService>? logger = null,
        ITrainerSafetyGate? trainerSafetyGate = null,
        GameScanOptions? scanOptions = null,
        ISteamClientLocator? steamClientLocator = null,
        SteamLibraryDiscoveryService? steamLibraryDiscovery = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(scanner);
        ArgumentNullException.ThrowIfNull(eventBus);

        _database = database;
        _paths = paths;
        _scanner = scanner;
        _eventBus = eventBus;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<GameLibraryService>.Instance;
        _trainerSafetyGate = trainerSafetyGate;
        _scanOptions = scanOptions;
        _steamClientLocator = steamClientLocator ?? SteamClientLocator.Default;
        _steamLibraryDiscovery = steamLibraryDiscovery ?? new SteamLibraryDiscoveryService();
    }

    public async Task<IReadOnlyList<GameRecord>> GetAllGamesAsync(CancellationToken cancellationToken = default)
    {
        var games = await _database.GetAllGamesAsync(cancellationToken).ConfigureAwait(false);
        if (!HasPotentialParentContainerOverlap(games))
        {
            return games;
        }

        int retired = await ReconcileAllStaleParentContainersCoreAsync(games, cancellationToken).ConfigureAwait(false);
        return retired > 0
            ? await _database.GetAllGamesAsync(cancellationToken).ConfigureAwait(false)
            : games;
    }

    public Task<GameRecord?> GetGameByIdAsync(string gameId, CancellationToken cancellationToken = default) =>
        _database.GetGameByIdAsync(gameId, cancellationToken);

    private static string GetUserPinnedExeSettingKey(string gameId) =>
        $"launcher.user_pinned_exe.{gameId}";

    private static string GetUserPinnedTitleSettingKey(string gameId) =>
        $"launcher.user_pinned_title.{gameId}";

    public IReadOnlyList<DiscoveredLibraryDirectory> DiscoverLocalPlatformLibraries()
    {
        string? steamOverride = null;
        try
        {
            steamOverride = _database.GetSteamInstallDirectoryOverrideAsync().ConfigureAwait(false).GetAwaiter().GetResult();
        }
        catch
        {
            // Ignore when database has not yet been initialized or setting is unavailable.
        }

        if (ShouldSkipHostSteamDiscoveryInIsolation(steamOverride))
        {
            return [];
        }

        var steamHints = new List<string>();
        if (!string.IsNullOrWhiteSpace(steamOverride))
        {
            steamHints.Add(steamOverride);
        }
        else if (_steamClientLocator is not SteamClientLocator { UsesDefaultHostProbe: true })
        {
            SteamClientDiscoveryResult customDiscovery = _steamClientLocator.Discover(explicitInstallDirOverride: null);
            if (!string.IsNullOrWhiteSpace(customDiscovery.InstallDirectory))
            {
                steamHints.Add(customDiscovery.InstallDirectory!);
            }
        }

        return GameDirectoryScanner.DiscoverLocalPlatformLibraryDirectories(
            steamInstallDirHints: steamHints.Count > 0 ? steamHints : null,
            gogRootDirHints: null,
            probeSystemDefaults: !_paths.IsIsolatedOverride);
    }

    public async Task<SteamLibraryDiscoveryResult> DiscoverSteamLibraryAsync(
        CancellationToken cancellationToken = default)
    {
        string? steamOverride = await _database.GetSteamInstallDirectoryOverrideAsync(cancellationToken)
            .ConfigureAwait(false);

        if (ShouldSkipHostSteamDiscoveryInIsolation(steamOverride))
        {
            return new SteamLibraryDiscoveryResult
            {
                IsSteamDetected = false,
            };
        }

        IReadOnlyList<GameRecord> existingGames = await _database.GetAllGamesAsync(cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<int> ignoredList = await _database.GetSteamIgnoredAppIdsAsync(cancellationToken)
            .ConfigureAwait(false);
        var ignoredSet = new HashSet<int>(ignoredList);

        return _steamLibraryDiscovery.Discover(
            steamLocator: _steamClientLocator,
            explicitSteamInstallDirOverride: steamOverride,
            existingGames: existingGames,
            ignoredAppIds: ignoredSet,
            probeFixedDriveFallbacks: !_paths.IsIsolatedOverride,
            cancellationToken: cancellationToken);
    }

    public async Task<SteamLibraryImportResult> ImportSteamGamesAsync(
        IReadOnlyCollection<int>? selectedAppIds = null,
        CancellationToken cancellationToken = default)
    {
        SteamLibraryDiscoveryResult discovery = await DiscoverSteamLibraryAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!discovery.IsSteamDetected || discovery.Games.Count == 0)
        {
            return new SteamLibraryImportResult();
        }

        HashSet<int>? requestedFilter = selectedAppIds is null
            ? null
            : new HashSet<int>(selectedAppIds.Where(static id => id > 0));

        var importedGames = new List<GameRecord>();
        var importedAppIds = new List<int>();
        var failedTitles = new List<string>();
        int skippedAlreadyImported = 0;

        // Snapshot existing install paths & real Steam AppIds to enforce strict non-destructive deduplication.
        IReadOnlyList<GameRecord> currentGames = await _database.GetAllGamesAsync(cancellationToken)
            .ConfigureAwait(false);
        var existingDirs = new HashSet<string>(
            currentGames.Select(static g => TryNormalizeDirectoryPath(g.InstallDir)).Where(static p => !string.IsNullOrWhiteSpace(p))!,
            StringComparer.OrdinalIgnoreCase);
        var existingAppIds = new HashSet<int>(
            currentGames.Where(static g => g.SteamAppId is > 0 and not 480).Select(static g => g.SteamAppId!.Value));

        foreach (SteamDiscoveredGame candidate in discovery.Games)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (requestedFilter is null)
            {
                // Default one-click / auto-import: import genuinely new non-ignored games only.
                if (candidate.Status != SteamDiscoveredGameStatus.NewGame)
                {
                    if (candidate.Status is SteamDiscoveredGameStatus.AlreadyImported or SteamDiscoveredGameStatus.AlreadyImportedByAppId)
                    {
                        skippedAlreadyImported++;
                    }

                    continue;
                }
            }
            else
            {
                if (!requestedFilter.Contains(candidate.AppId))
                {
                    continue;
                }

                if (!candidate.IsImportable)
                {
                    skippedAlreadyImported++;
                    continue;
                }
            }

            string? normalizedDir = TryNormalizeDirectoryPath(candidate.InstallDir);
            if (string.IsNullOrWhiteSpace(normalizedDir)
                || existingDirs.Contains(normalizedDir)
                || (candidate.AppId > 0 && candidate.AppId != 480 && existingAppIds.Contains(candidate.AppId)))
            {
                skippedAlreadyImported++;
                continue;
            }

            try
            {
                GameImportBatchResult? outcome = await ImportSingleResolvedTargetDetailedAsync(
                    normalizedDir,
                    explicitExeRelPath: null,
                    shortcutLaunchArguments: null,
                    cancellationToken,
                    allowContainerExpansion: false,
                    steamClientInstallDirHint: discovery.SteamInstallDirectory).ConfigureAwait(false);

                if (outcome is { PrimaryGame: not null })
                {
                    importedGames.Add(outcome.PrimaryGame);
                    importedAppIds.Add(candidate.AppId);
                    existingDirs.Add(normalizedDir);
                    if (candidate.AppId > 0 && candidate.AppId != 480)
                    {
                        existingAppIds.Add(candidate.AppId);
                    }
                }
                else
                {
                    failedTitles.Add(candidate.Title);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failedTitles.Add(candidate.Title);
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning(ex, "Failed importing discovered Steam game {AppId} ({Title}).", candidate.AppId, candidate.Title);
                }
            }
        }

        if (importedAppIds.Count > 0)
        {
            await _database.RemoveSteamIgnoredAppIdsAsync(importedAppIds, cancellationToken).ConfigureAwait(false);
        }

        return new SteamLibraryImportResult
        {
            ImportedGames = importedGames,
            AddedCount = importedGames.Count,
            SkippedAlreadyImportedCount = skippedAlreadyImported,
            FailedCount = failedTitles.Count,
            FailedTitles = failedTitles,
        };
    }

    private bool ShouldSkipHostSteamDiscoveryInIsolation(string? steamOverride) =>
        _paths.IsIsolatedOverride
        && string.IsNullOrWhiteSpace(steamOverride)
        && _steamClientLocator is SteamClientLocator { UsesDefaultHostProbe: true };

    private async Task<string?> TryResolveSteamClientInstallDirAsync(CancellationToken cancellationToken)
    {
        string? steamOverride = await _database.GetSteamInstallDirectoryOverrideAsync(cancellationToken)
            .ConfigureAwait(false);
        if (ShouldSkipHostSteamDiscoveryInIsolation(steamOverride))
        {
            return null;
        }

        try
        {
            SteamClientDiscoveryResult client = _steamClientLocator.Discover(steamOverride);
            if (!string.IsNullOrWhiteSpace(client.InstallDirectory) && Directory.Exists(client.InstallDirectory))
            {
                return client.InstallDirectory;
            }
        }
        catch
        {
            // Ignore transient Steam discovery errors; callers fall back to common-dir parent when applicable.
        }

        return null;
    }

    public async Task<IReadOnlyList<GameRecord>> RepairIncompleteArtworkAsync(
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<GameRecord> allGames = await _database.GetAllGamesAsync(cancellationToken).ConfigureAwait(false);
        if (allGames.Count == 0)
        {
            return [];
        }

        string? steamClientDir = await TryResolveSteamClientInstallDirAsync(cancellationToken).ConfigureAwait(false);
        var repairedGames = new List<GameRecord>();

        foreach (GameRecord game in allGames)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(game.InstallDir) || !Directory.Exists(game.InstallDir))
            {
                continue;
            }

            if (game.PlatformSource is not (PlatformSource.SteamLocal or PlatformSource.Steamrip))
            {
                continue;
            }

            if (game.SteamAppId is not (> 0 and not 480) && game.PlatformSource != PlatformSource.SteamLocal)
            {
                continue;
            }

            try
            {
                GameRecord? repaired = await TryRepairSingleGameArtworkAsync(game, steamClientDir, cancellationToken)
                    .ConfigureAwait(false);
                if (repaired is not null)
                {
                    repairedGames.Add(repaired);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(ex, "Skipping artwork self-heal for game {GameId} ({Title}).", game.GameId, game.Title);
                }
            }
        }

        return repairedGames;
    }

    private async Task<GameRecord?> TryRepairSingleGameArtworkAsync(
        GameRecord game,
        string? steamClientDir,
        CancellationToken cancellationToken)
    {
        string artworkDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_paths.GetGameArtworkDirectory(game.GameId)));
        bool canRepairCover = IsOwnedByGameArtworkCache(game.CoverImagePath, artworkDir);
        bool canRepairIcon = IsOwnedByGameArtworkCache(game.IconPath, artworkDir);
        bool canRepairHero = IsOwnedByGameArtworkCache(game.HeroImagePath, artworkDir);

        bool isUserPinnedExe = await IsExecutableUserPinnedAsync(game.GameId, cancellationToken).ConfigureAwait(false);
        string effectiveExeRelPath = game.ExecutableRelPath;
        string effectiveExeFullPath = game.ExecutableFullPath;
        bool exeWasHealed = false;

        if (!isUserPinnedExe
            && game.PlatformSource == PlatformSource.SteamLocal
            && (!File.Exists(effectiveExeFullPath) || GameDirectoryScanner.IsLikelyAuxiliaryOrConsoleExecutable(effectiveExeFullPath)))
        {
            string? betterExeRel = GameDirectoryScanner.SelectBestMainExecutable(game.InstallDir);
            if (!string.IsNullOrWhiteSpace(betterExeRel))
            {
                string betterExeFull = Path.GetFullPath(Path.Combine(game.InstallDir, betterExeRel));
                if (File.Exists(betterExeFull)
                    && !GameDirectoryScanner.IsLikelyAuxiliaryOrConsoleExecutable(betterExeFull)
                    && !string.Equals(betterExeRel, effectiveExeRelPath, StringComparison.OrdinalIgnoreCase))
                {
                    effectiveExeRelPath = betterExeRel;
                    effectiveExeFullPath = betterExeFull;
                    exeWasHealed = true;
                }
            }
        }

        bool currentExeHasIcon = File.Exists(effectiveExeFullPath) && PeBinaryInspector.HasEmbeddedIconResource(effectiveExeFullPath);
        bool iconFileExists = !string.IsNullOrWhiteSpace(game.IconPath) && File.Exists(game.IconPath);
        bool existingIconIsLikelyStaleGenericExeIcon = canRepairIcon
            && iconFileExists
            && !currentExeHasIcon
            && string.Equals(Path.GetFileName(game.IconPath), "icon.png", StringComparison.OrdinalIgnoreCase);

        bool needsIconRepair = canRepairIcon && (!iconFileExists || exeWasHealed || existingIconIsLikelyStaleGenericExeIcon);
        bool hasDedicatedPoster = GameArtworkExtractor.HasDedicatedPosterArtwork(game.CoverImagePath);
        bool coverIsMissingOrIconFallback = GameArtworkExtractor.IsMissingOrIconFallbackArtwork(game.CoverImagePath, game.IconPath);
        bool heroIsMissingOrIconFallback = GameArtworkExtractor.IsMissingOrIconFallbackArtwork(game.HeroImagePath, game.IconPath);

        string? localSteamCacheRoot = !string.IsNullOrWhiteSpace(steamClientDir)
            ? steamClientDir
            : (game.PlatformSource == PlatformSource.SteamLocal
                ? GameDirectoryScanner.TryResolveSteamRootFromCommonGameDir(game.InstallDir)
                : null);

        // Check local Steam cache whenever poster is not yet dedicated (cheap local stat) or cover/hero/icon is broken.
        bool canTryLocalSteamCache = game.SteamAppId is > 0 and not 480 && !string.IsNullOrWhiteSpace(localSteamCacheRoot);
        bool needsCoverRepair = canRepairCover && (coverIsMissingOrIconFallback || (!hasDedicatedPoster && canTryLocalSteamCache));
        bool needsHeroRepair = canRepairHero && heroIsMissingOrIconFallback;

        if (!exeWasHealed && !needsIconRepair && !needsCoverRepair && !needsHeroRepair)
        {
            return null;
        }

        string? reExtractedExeIcon = null;
        bool iconRewrittenInPlace = false;
        if (needsIconRepair && currentExeHasIcon)
        {
            reExtractedExeIcon = GameArtworkExtractor.TryExtractExeIconToPng(effectiveExeFullPath, artworkDir);
            iconRewrittenInPlace = !string.IsNullOrWhiteSpace(reExtractedExeIcon)
                && string.Equals(reExtractedExeIcon, game.IconPath, StringComparison.OrdinalIgnoreCase);
        }

        string? seedCover = !canRepairCover || !coverIsMissingOrIconFallback ? game.CoverImagePath : null;
        string? seedHero = !canRepairHero || !heroIsMissingOrIconFallback ? game.HeroImagePath : null;
        string? seedIcon = needsIconRepair ? reExtractedExeIcon : game.IconPath;

        var artwork = new ExtractedGameArtwork(
            CoverImagePath: seedCover,
            IconPath: seedIcon,
            HeroImagePath: seedHero);

        if (canTryLocalSteamCache)
        {
            artwork = _scanner.ArtworkExtractor.EnrichFromSteamLocalLibraryCache(
                localSteamCacheRoot,
                game.SteamAppId!.Value,
                game.GameId,
                artwork);
        }

        // Only hit online CDN fallback when cover or hero is still completely missing / icon-only
        // (avoids repeated startup network calls for games that already have a header/poster).
        bool stillNeedsOnlineCover = canRepairCover && GameArtworkExtractor.IsMissingOrIconFallbackArtwork(artwork.CoverImagePath, artwork.IconPath);
        bool stillNeedsOnlineHero = canRepairHero && GameArtworkExtractor.IsMissingOrIconFallbackArtwork(artwork.HeroImagePath, artwork.IconPath);
        if (_scanner.AllowOnlineMetadataLookup
            && game.SteamAppId is > 0 and not 480
            && (stillNeedsOnlineCover || stillNeedsOnlineHero))
        {
            artwork = await _scanner.ArtworkExtractor.EnrichOnlineArtworkAsync(
                    game.GameId,
                    game.SteamAppId,
                    game.GogGameId,
                    artwork,
                    _scanner.OnlineLookupTimeout,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        string? finalIcon = canRepairIcon
            ? (needsIconRepair ? artwork.IconPath : game.IconPath)
            : game.IconPath;

        string? finalCover = canRepairCover
            ? (artwork.CoverImagePath ?? finalIcon)
            : game.CoverImagePath;

        string? finalHero = canRepairHero
            ? artwork.HeroImagePath
            : game.HeroImagePath;

        bool metadataChanged = exeWasHealed
            || iconRewrittenInPlace
            || !string.Equals(finalCover, game.CoverImagePath, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(finalIcon, game.IconPath, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(finalHero, game.HeroImagePath, StringComparison.OrdinalIgnoreCase);

        if (!metadataChanged)
        {
            return null;
        }

        // Clean up stale generic icon.png inside SPAWN's isolated artwork folder when cleared or replaced by steam_icon.*.
        if (existingIconIsLikelyStaleGenericExeIcon
            && !string.IsNullOrWhiteSpace(game.IconPath)
            && !string.Equals(finalIcon, game.IconPath, StringComparison.OrdinalIgnoreCase))
        {
            TryDeleteFileWithinArtworkDir(game.IconPath, artworkDir);
        }

        GameRecord updated = game with
        {
            ExecutableRelPath = effectiveExeRelPath,
            CoverImagePath = finalCover,
            IconPath = finalIcon,
            HeroImagePath = finalHero,
        };

        await _database.UpsertGameAsync(updated, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    private static bool IsOwnedByGameArtworkCache(string? candidatePath, string normalizedArtworkDir)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return true;
        }

        try
        {
            string full = Path.GetFullPath(candidatePath);
            return full.StartsWith(normalizedArtworkDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteFileWithinArtworkDir(string filePath, string normalizedArtworkDir)
    {
        try
        {
            string full = Path.GetFullPath(filePath);
            if (full.StartsWith(normalizedArtworkDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && File.Exists(full))
            {
                File.Delete(full);
            }
        }
        catch
        {
            // Ignore transient cleanup failure.
        }
    }

    public async Task<GameRecord?> ImportGameAsync(
        string directoryOrExePath,
        CancellationToken cancellationToken = default)
    {
        GameImportBatchResult batch = await ImportGameDetailedAsync(directoryOrExePath, cancellationToken)
            .ConfigureAwait(false);
        return batch.PrimaryGame;
    }

    public async Task<GameImportBatchResult> ImportGameDetailedAsync(
        string directoryOrExePath,
        CancellationToken cancellationToken = default)
    {
        ResolvedImportTarget? resolved = GameDirectoryScanner.ResolveImportTargetDetailed(directoryOrExePath);
        if (resolved is null)
        {
            return new GameImportBatchResult { FailureReason = "路径不存在或未指向有效的游戏目录 / .exe / .lnk 快捷方式。" };
        }

        string installDir = resolved.InstallDir;
        string? explicitExeRelPath = resolved.ExplicitExeRelPath;

        // When importing a directory (not an explicit .exe/.lnk file), expand multi-game anthology/pack containers
        // into their standalone child game entries and retire any stale unpinned merged parent row.
        if (explicitExeRelPath is null)
        {
            var expandedDirs = GameDirectoryScanner.TryExpandMultiGameContainer(installDir);
            if (expandedDirs.Count >= 2)
            {
                var (importedChildren, addedCount, updatedCount) = await ImportExpandedChildDirectoriesWithStatsAsync(
                    expandedDirs,
                    cancellationToken).ConfigureAwait(false);
                if (importedChildren.Count >= 2)
                {
                    await ReconcileStaleParentContainerAsync(installDir, cancellationToken).ConfigureAwait(false);
                }

                return new GameImportBatchResult
                {
                    ImportedGames = importedChildren,
                    AddedCount = addedCount,
                    UpdatedCount = updatedCount,
                    ExpandedAnthology = true,
                    ResolvedFromShortcut = resolved.ResolvedFromShortcut,
                    FailureReason = importedChildren.Count == 0 ? "合集目录展开后未识别到可导入的游戏主程序。" : null,
                };
            }
        }

        var singleResult = await ImportSingleResolvedTargetDetailedAsync(
            installDir,
            explicitExeRelPath,
            resolved.LaunchArguments,
            cancellationToken).ConfigureAwait(false);

        if (singleResult is null)
        {
            return new GameImportBatchResult
            {
                ResolvedFromShortcut = resolved.ResolvedFromShortcut,
                FailureReason = "未在该路径中识别到有效的游戏可执行文件。",
            };
        }

        return singleResult with { ResolvedFromShortcut = resolved.ResolvedFromShortcut };
    }

    private async Task<GameImportBatchResult?> ImportSingleResolvedTargetDetailedAsync(
        string installDir,
        string? explicitExeRelPath,
        string? shortcutLaunchArguments,
        CancellationToken cancellationToken,
        bool allowContainerExpansion = true,
        string? steamClientInstallDirHint = null)
    {
        var existing = await _database.GetGameByInstallDirAsync(installDir, cancellationToken).ConfigureAwait(false);
        DateTimeOffset now = _timeProvider.GetUtcNow();

        string gameId = existing?.GameId ?? SpawnId.NewUlid(now);
        bool isNewImport = existing is null;
        bool hasExplicitExe = explicitExeRelPath is not null;
        bool isUserPinnedExe = !hasExplicitExe
            && existing is not null
            && await IsExecutableUserPinnedAsync(existing.GameId, cancellationToken).ConfigureAwait(false);
        bool isUserPinnedTitle = existing is not null
            && await IsTitleUserPinnedAsync(existing.GameId, cancellationToken).ConfigureAwait(false);

        // Defense-in-depth: never persist an unpinned multi-game anthology container as a single game record.
        if (allowContainerExpansion && !hasExplicitExe && !isUserPinnedExe)
        {
            var expandedDirs = GameDirectoryScanner.TryExpandMultiGameContainer(installDir);
            if (expandedDirs.Count >= 2)
            {
                var (importedChildren, addedCount, updatedCount) = await ImportExpandedChildDirectoriesWithStatsAsync(
                    expandedDirs,
                    cancellationToken).ConfigureAwait(false);
                if (importedChildren.Count >= 2)
                {
                    await ReconcileStaleParentContainerAsync(installDir, cancellationToken).ConfigureAwait(false);
                }

                return new GameImportBatchResult
                {
                    ImportedGames = importedChildren,
                    AddedCount = addedCount,
                    UpdatedCount = updatedCount,
                    ExpandedAnthology = true,
                };
            }
        }

        string? preferredExeRelPath = hasExplicitExe
            ? explicitExeRelPath
            : (isUserPinnedExe ? existing?.ExecutableRelPath : null);

        string? resolvedSteamHint = steamClientInstallDirHint
            ?? await TryResolveSteamClientInstallDirAsync(cancellationToken).ConfigureAwait(false);

        var scanned = await _scanner.ScanGameDirectoryAsync(
            installDir,
            gameId,
            preferredExeRelPath,
            resolvedSteamHint,
            cancellationToken).ConfigureAwait(false);

        if (scanned is null)
        {
            return null;
        }

        var merged = MergeScannedIntoRecord(
            gameId,
            scanned,
            existing,
            preserveExistingExe: isUserPinnedExe && !hasExplicitExe,
            preserveExistingTitle: isUserPinnedTitle,
            now);

        if (!string.IsNullOrWhiteSpace(shortcutLaunchArguments)
            && (existing is null || string.IsNullOrWhiteSpace(existing.LaunchArguments)))
        {
            merged = merged with { LaunchArguments = shortcutLaunchArguments.Trim() };
        }

        var (record, shouldInvalidateBypassInDb) = await ApplyFourLayerStaticClassificationAndBypassPolicyAsync(
            merged,
            existing,
            cancellationToken).ConfigureAwait(false);

        await _database.UpsertGameAsync(record, cancellationToken).ConfigureAwait(false);
        if (record.PlatformSource == PlatformSource.SteamLocal && record.SteamAppId is > 0 and not 480)
        {
            await _database.RemoveSteamIgnoredAppIdsAsync([record.SteamAppId.Value], cancellationToken)
                .ConfigureAwait(false);
        }

        if (hasExplicitExe)
        {
            await _database.SetSettingAsync(GetUserPinnedExeSettingKey(record.GameId), "1", cancellationToken)
                .ConfigureAwait(false);
        }

        if (shouldInvalidateBypassInDb)
        {
            await _database.SetGameVerifiedOfflineBypassAsync(
                record.GameId,
                enabled: false,
                confirmedAtUtc: null,
                cancellationToken).ConfigureAwait(false);
        }

        await _eventBus.PublishAsync(
            new GameImportedOrRescannedEvent(record, isNewImport, now),
            cancellationToken).ConfigureAwait(false);

        // Re-read from DB in case synchronous event subscribers (e.g. Achievement module) enriched capture mode/label.
        GameRecord persisted = await _database.GetGameByIdAsync(gameId, cancellationToken).ConfigureAwait(false) ?? record;
        return new GameImportBatchResult
        {
            ImportedGames = [persisted],
            AddedCount = isNewImport ? 1 : 0,
            UpdatedCount = isNewImport ? 0 : 1,
            ExpandedAnthology = false,
        };
    }

    public async Task<IReadOnlyList<GameRecord>> ScanLibraryDirectoryAsync(
        string rootDirectory,
        CancellationToken cancellationToken = default)
    {
        LibraryScanReport report = await ScanLibraryDirectoryDetailedAsync(rootDirectory, cancellationToken)
            .ConfigureAwait(false);
        return report.AllGames;
    }

    public async Task<LibraryScanReport> ScanLibraryDirectoryDetailedAsync(
        string rootDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            return new LibraryScanReport
            {
                RootDirectory = string.Empty,
                RootAccessible = false,
            };
        }

        string normalizedRoot;
        try
        {
            normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        }
        catch
        {
            return new LibraryScanReport
            {
                RootDirectory = rootDirectory,
                RootAccessible = false,
                InaccessibleDirectories = [rootDirectory],
            };
        }

        if (!Directory.Exists(normalizedRoot))
        {
            return new LibraryScanReport
            {
                RootDirectory = normalizedRoot,
                RootAccessible = false,
                InaccessibleDirectories = [normalizedRoot],
            };
        }

        var candidateDirs = _scanner.DiscoverCandidateGameDirectories(normalizedRoot, out var discoveredInaccessible);
        var inaccessibleDirs = new List<string>(discoveredInaccessible);
        bool rootAccessible = !inaccessibleDirs.Contains(normalizedRoot, StringComparer.OrdinalIgnoreCase);

        if (candidateDirs.Count == 0)
        {
            return new LibraryScanReport
            {
                RootDirectory = normalizedRoot,
                RootAccessible = rootAccessible,
                InaccessibleDirectories = inaccessibleDirs,
            };
        }

        var addedGames = new List<GameRecord>();
        var updatedGames = new List<GameRecord>();
        var failedDirs = new List<string>();
        var candidateParentContainers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            normalizedRoot,
        };

        foreach (string dir in candidateDirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                string normalizedCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
                string? parentPath = Directory.GetParent(normalizedCandidate)?.FullName;
                if (!string.IsNullOrWhiteSpace(parentPath))
                {
                    candidateParentContainers.Add(Path.TrimEndingDirectorySeparator(parentPath));
                }

                var expandedNested = GameDirectoryScanner.TryExpandMultiGameContainer(normalizedCandidate);
                if (expandedNested.Count >= 2)
                {
                    candidateParentContainers.Add(normalizedCandidate);
                    foreach (string childDir in expandedNested)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var childOutcome = await ImportSingleResolvedTargetDetailedAsync(
                            childDir,
                            explicitExeRelPath: null,
                            shortcutLaunchArguments: null,
                            cancellationToken,
                            allowContainerExpansion: false).ConfigureAwait(false);
                        if (childOutcome is { PrimaryGame: not null })
                        {
                            if (childOutcome.AddedCount > 0)
                            {
                                addedGames.Add(childOutcome.PrimaryGame);
                            }
                            else
                            {
                                updatedGames.Add(childOutcome.PrimaryGame);
                            }
                        }
                    }

                    continue;
                }

                var outcome = await ImportSingleResolvedTargetDetailedAsync(
                    normalizedCandidate,
                    explicitExeRelPath: null,
                    shortcutLaunchArguments: null,
                    cancellationToken,
                    allowContainerExpansion: false).ConfigureAwait(false);
                if (outcome is { PrimaryGame: not null })
                {
                    if (outcome.AddedCount > 0)
                    {
                        addedGames.Add(outcome.PrimaryGame);
                    }
                    else
                    {
                        updatedGames.Add(outcome.PrimaryGame);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException)
            {
                inaccessibleDirs.Add(dir);
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning(ex, "Skipped inaccessible game candidate folder {Directory}.", dir);
                }
            }
            catch (Exception ex)
            {
                failedDirs.Add(dir);
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning(ex, "Skipped game candidate folder {Directory} due to scan error.", dir);
                }
            }
        }

        foreach (string parentContainer in candidateParentContainers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ReconcileStaleParentContainerAsync(parentContainer, cancellationToken).ConfigureAwait(false);
        }

        await ReconcileAllStaleParentContainersAsync(cancellationToken).ConfigureAwait(false);

        return new LibraryScanReport
        {
            RootDirectory = normalizedRoot,
            RootAccessible = rootAccessible,
            AddedGames = addedGames,
            UpdatedGames = updatedGames,
            InaccessibleDirectories = inaccessibleDirs.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            FailedDirectories = failedDirs.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }

    public async Task<GameRecord?> RescanGameAsync(
        string gameId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return null;
        }

        var existing = await _database.GetGameByIdAsync(gameId, cancellationToken).ConfigureAwait(false);
        if (existing is null || !Directory.Exists(existing.InstallDir))
        {
            return null;
        }

        bool isUserPinnedExe = await IsExecutableUserPinnedAsync(existing.GameId, cancellationToken)
            .ConfigureAwait(false);
        bool isUserPinnedTitle = await IsTitleUserPinnedAsync(existing.GameId, cancellationToken)
            .ConfigureAwait(false);

        // If an unpinned existing record points to a multi-game anthology container, expand into standalone child games
        // and retire the stale merged parent row when safe.
        if (!isUserPinnedExe)
        {
            var expandedDirs = GameDirectoryScanner.TryExpandMultiGameContainer(existing.InstallDir);
            if (expandedDirs.Count >= 2)
            {
                var (importedChildren, _, _) = await ImportExpandedChildDirectoriesWithStatsAsync(
                    expandedDirs,
                    cancellationToken).ConfigureAwait(false);
                if (importedChildren.Count >= 2)
                {
                    await ReconcileStaleParentContainerAsync(existing.InstallDir, cancellationToken).ConfigureAwait(false);
                    return importedChildren[0];
                }
            }
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        string? resolvedSteamHint = await TryResolveSteamClientInstallDirAsync(cancellationToken).ConfigureAwait(false);
        var scanned = await _scanner.ScanGameDirectoryAsync(
            existing.InstallDir,
            existing.GameId,
            explicitExeRelPath: isUserPinnedExe ? existing.ExecutableRelPath : null,
            steamClientInstallDirHint: resolvedSteamHint,
            cancellationToken).ConfigureAwait(false);

        if (scanned is null)
        {
            return null;
        }

        var merged = MergeScannedIntoRecord(
            existing.GameId,
            scanned,
            existing,
            preserveExistingExe: isUserPinnedExe,
            preserveExistingTitle: isUserPinnedTitle,
            now);
        var (updated, shouldInvalidateBypassInDb) = await ApplyFourLayerStaticClassificationAndBypassPolicyAsync(
            merged,
            existing,
            cancellationToken).ConfigureAwait(false);

        await _database.UpsertGameAsync(updated, cancellationToken).ConfigureAwait(false);
        if (shouldInvalidateBypassInDb)
        {
            await _database.SetGameVerifiedOfflineBypassAsync(
                updated.GameId,
                enabled: false,
                confirmedAtUtc: null,
                cancellationToken).ConfigureAwait(false);
        }

        await _eventBus.PublishAsync(
            new GameImportedOrRescannedEvent(updated, IsNewImport: false, OccurredUtc: now),
            cancellationToken).ConfigureAwait(false);

        return await _database.GetGameByIdAsync(existing.GameId, cancellationToken).ConfigureAwait(false) ?? updated;
    }

    public async Task<GameRecord?> RelocateGameDirectoryAsync(
        string gameId,
        string newInstallDir,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameId) || string.IsNullOrWhiteSpace(newInstallDir))
        {
            return null;
        }

        var existing = await _database.GetGameByIdAsync(gameId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return null;
        }

        ResolvedImportTarget? resolved = GameDirectoryScanner.ResolveImportTargetDetailed(newInstallDir);
        if (resolved is null || !Directory.Exists(resolved.InstallDir))
        {
            return null;
        }

        string targetInstallDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved.InstallDir));
        var conflictingGame = await _database.GetGameByInstallDirAsync(targetInstallDir, cancellationToken)
            .ConfigureAwait(false);
        if (conflictingGame is not null
            && !string.Equals(conflictingGame.GameId, existing.GameId, StringComparison.Ordinal))
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning(
                    "Refused relocating game {GameId} to {TargetDir}: directory is already owned by game {ConflictId}.",
                    existing.GameId,
                    targetInstallDir,
                    conflictingGame.GameId);
            }

            return null;
        }

        bool hasExplicitExe = !string.IsNullOrWhiteSpace(resolved.ExplicitExeRelPath);
        bool isUserPinnedExe = await IsExecutableUserPinnedAsync(existing.GameId, cancellationToken)
            .ConfigureAwait(false);
        bool isUserPinnedTitle = await IsTitleUserPinnedAsync(existing.GameId, cancellationToken)
            .ConfigureAwait(false);

        string? existingRelExeInNewDir = File.Exists(Path.Combine(targetInstallDir, existing.ExecutableRelPath))
            ? existing.ExecutableRelPath
            : null;
        string? preferredExeRelPath = hasExplicitExe
            ? resolved.ExplicitExeRelPath
            : existingRelExeInNewDir;

        DateTimeOffset now = _timeProvider.GetUtcNow();
        string? resolvedSteamHint = await TryResolveSteamClientInstallDirAsync(cancellationToken).ConfigureAwait(false);
        var scanned = await _scanner.ScanGameDirectoryAsync(
            targetInstallDir,
            existing.GameId,
            explicitExeRelPath: preferredExeRelPath,
            steamClientInstallDirHint: resolvedSteamHint,
            cancellationToken).ConfigureAwait(false);

        if (scanned is null)
        {
            return null;
        }

        // Preserve GameId, all playtime/achievement/save/trainer history, launch arguments, and user-pinned title/exe!
        var merged = MergeScannedIntoRecord(
            existing.GameId,
            scanned,
            existing with { InstallDir = targetInstallDir },
            preserveExistingExe: (isUserPinnedExe || !hasExplicitExe) && existingRelExeInNewDir is not null,
            preserveExistingTitle: isUserPinnedTitle,
            now);

        if (hasExplicitExe && !string.IsNullOrWhiteSpace(resolved.ExplicitExeRelPath))
        {
            merged = merged with { ExecutableRelPath = resolved.ExplicitExeRelPath };
        }

        if (!string.IsNullOrWhiteSpace(resolved.LaunchArguments) && string.IsNullOrWhiteSpace(existing.LaunchArguments))
        {
            merged = merged with { LaunchArguments = resolved.LaunchArguments.Trim() };
        }

        var (relocated, shouldInvalidateBypassInDb) = await ApplyFourLayerStaticClassificationAndBypassPolicyAsync(
            merged,
            existing,
            cancellationToken).ConfigureAwait(false);

        await _database.UpsertGameAsync(relocated, cancellationToken).ConfigureAwait(false);
        if (hasExplicitExe)
        {
            await _database.SetSettingAsync(GetUserPinnedExeSettingKey(existing.GameId), "1", cancellationToken)
                .ConfigureAwait(false);
        }

        if (shouldInvalidateBypassInDb)
        {
            await _database.SetGameVerifiedOfflineBypassAsync(
                relocated.GameId,
                enabled: false,
                confirmedAtUtc: null,
                cancellationToken).ConfigureAwait(false);
        }

        await _eventBus.PublishAsync(
            new GameImportedOrRescannedEvent(relocated, IsNewImport: false, OccurredUtc: now),
            cancellationToken).ConfigureAwait(false);

        return await _database.GetGameByIdAsync(existing.GameId, cancellationToken).ConfigureAwait(false) ?? relocated;
    }

    public async Task<GameRelocationMergeResult> MergeRelocatedDuplicateAsync(
        string missingGameId,
        string relocatedGameId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(missingGameId)
            || string.IsNullOrWhiteSpace(relocatedGameId)
            || string.Equals(missingGameId, relocatedGameId, StringComparison.Ordinal))
        {
            return GameRelocationMergeResult.Fail("找不到要合并的两条游戏记录。");
        }

        var missing = await _database.GetGameByIdAsync(missingGameId, cancellationToken).ConfigureAwait(false);
        var copy = await _database.GetGameByIdAsync(relocatedGameId, cancellationToken).ConfigureAwait(false);
        if (missing is null || copy is null)
        {
            return GameRelocationMergeResult.Fail("找不到要合并的两条游戏记录。");
        }

        if (Directory.Exists(missing.InstallDir))
        {
            return GameRelocationMergeResult.Fail($"《{missing.Title}》原来的文件夹还在，不需要合并。");
        }

        if (!Directory.Exists(copy.InstallDir))
        {
            return GameRelocationMergeResult.Fail($"新位置的《{copy.Title}》也找不到了，请重新扫描游戏库。");
        }

        if (!RelocatedGameMatcher.IsSameGame(missing, copy))
        {
            return GameRelocationMergeResult.Fail($"《{missing.Title}》和《{copy.Title}》看起来不是同一款游戏，没有合并。");
        }

        string? copyHistory = await DescribeOwnHistoryAsync(copy, cancellationToken).ConfigureAwait(false);
        if (copyHistory is not null)
        {
            return GameRelocationMergeResult.Fail(
                $"新位置那条《{copy.Title}》已经有自己的{copyHistory}，为免丢失没有自动合并。");
        }

        string targetInstallDir = copy.InstallDir;
        if (!File.Exists(Path.Combine(targetInstallDir, copy.ExecutableRelPath)))
        {
            return GameRelocationMergeResult.Fail($"新位置里没有找到《{copy.Title}》的主程序，没有合并。");
        }

        // The install folder belongs to the duplicate until it is gone; RelocateGameDirectoryAsync refuses a folder
        // another record owns, so the history-free duplicate is removed first.
        if (!await RemoveGameAsync(copy.GameId, cancellationToken).ConfigureAwait(false))
        {
            return GameRelocationMergeResult.Fail($"去掉重复的《{copy.Title}》失败，没有合并。");
        }

        GameRecord? relocated;
        try
        {
            relocated = await RelocateGameDirectoryAsync(missing.GameId, targetInstallDir, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning(ex, "Relocating {GameId} to {TargetDir} failed while merging a moved duplicate.", missing.GameId, targetInstallDir);
            }

            // The record may already have been saved before the failure (e.g. while publishing the rescan event).
            GameRecord? current = await _database.GetGameByIdAsync(missing.GameId, CancellationToken.None).ConfigureAwait(false);
            relocated = current is not null
                        && string.Equals(
                            Path.TrimEndingDirectorySeparator(current.InstallDir),
                            Path.TrimEndingDirectorySeparator(targetInstallDir),
                            StringComparison.OrdinalIgnoreCase)
                ? current
                : null;
        }

        if (relocated is null)
        {
            // Keep the game playable from its new folder: bring the duplicate back as a fresh import.
            GameRecord? restored = null;
            try
            {
                restored = await ImportGameAsync(targetInstallDir, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning(ex, "Re-importing {TargetDir} after a failed merge also failed.", targetInstallDir);
                }
            }

            return GameRelocationMergeResult.Fail(restored is not null
                ? $"没能把《{missing.Title}》改到新位置，已恢复新位置的那条记录。"
                : $"没能把《{missing.Title}》改到新位置，请在设置里重新扫描新位置所在的游戏文件夹。");
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Merged relocated duplicate {CopyId} into {GameId} ({Title}); install folder moved.",
                copy.GameId,
                relocated.GameId,
                relocated.Title);
        }

        return new GameRelocationMergeResult { Game = relocated };
    }

    /// <summary>
    /// Names the player-visible history a game record owns (play sessions, save backups, trainers, an offline
    /// achievement patch SPAWN installed for this record), or <see langword="null"/> when it has none and can be removed
    /// without losing anything.
    /// </summary>
    /// <remarks>
    /// The patch counts only through this record's own backup row: a patched game that was moved carries its patch
    /// files (and so a patched capture mode) to the new folder, but the backup row still belongs to the original record.
    /// </remarks>
    private async Task<string?> DescribeOwnHistoryAsync(GameRecord game, CancellationToken cancellationToken)
    {
        var kinds = new List<string>(4);
        if (game.TotalPlaytimeSec > 0
            || game.LastPlayedUtc.HasValue
            || (await _database.GetPlaySessionsByGameAsync(game.GameId, limit: 1, cancellationToken: cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            kinds.Add("游玩记录");
        }

        var saveSnapshots = await _database.GetSaveSnapshotsByGameAsync(game.GameId, limit: 1, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var preTrainerSnapshots = await _database.GetPreTrainerSnapshotsByGameAsync(game.GameId, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (saveSnapshots.Count > 0 || preTrainerSnapshots.Count > 0)
        {
            kinds.Add("存档备份");
        }

        var trainers = await _database.GetTrainersByGameIdAsync(game.GameId, cancellationToken).ConfigureAwait(false);
        if (trainers.Count > 0)
        {
            kinds.Add("修改器");
        }

        if (await _database.GetEnablerBackupAsync(game.GameId, cancellationToken).ConfigureAwait(false) is not null)
        {
            kinds.Add("离线成就补丁");
        }

        return kinds.Count == 0 ? null : string.Join("、", kinds);
    }

    public async Task<GameRecord?> UpdateGameMetadataAsync(
        string gameId,
        GameMetadataUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return null;
        }

        var existing = await _database.GetGameByIdAsync(gameId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return null;
        }

        string newTitle = !string.IsNullOrWhiteSpace(update.Title) ? update.Title.Trim() : existing.Title;
        string newSortTitle = update.SortTitle is not null
            ? (string.IsNullOrWhiteSpace(update.SortTitle) ? GameTitleCleaner.BuildSortTitle(newTitle) : update.SortTitle.Trim())
            : (!string.Equals(newTitle, existing.Title, StringComparison.Ordinal)
                ? GameTitleCleaner.BuildSortTitle(newTitle)
                : existing.SortTitle);

        // Static anti_cheat_tier is NEVER altered by VerifiedOfflineBypass.
        var updatedStaticTier = update.AntiCheatTier ?? existing.AntiCheatTier;

        // Unified LaunchArguments clear semantics:
        // - ClearLaunchArguments == true -> null
        // - LaunchArguments == null -> preserve existing (partial metadata update)
        // - LaunchArguments is empty/whitespace -> normalize to null
        // - LaunchArguments is non-empty -> trimmed string
        string? newLaunchArguments = update.ClearLaunchArguments
            ? null
            : update.LaunchArguments is null
                ? existing.LaunchArguments
                : string.IsNullOrWhiteSpace(update.LaunchArguments)
                    ? null
                    : update.LaunchArguments.Trim();

        var updated = existing with
        {
            Title = newTitle,
            SortTitle = newSortTitle,
            ExecutableRelPath = !string.IsNullOrWhiteSpace(update.ExecutableRelPath)
                ? update.ExecutableRelPath.Trim()
                : existing.ExecutableRelPath,
            LaunchArguments = newLaunchArguments,
            PlatformSource = update.PlatformSource ?? existing.PlatformSource,
            AntiCheatTier = updatedStaticTier,
            AntiCheatSignature = update.AntiCheatSignature ?? existing.AntiCheatSignature,
            SteamAppId = update.SteamAppId ?? existing.SteamAppId,
            GogGameId = update.GogGameId ?? existing.GogGameId,
            GogClientId = update.GogClientId ?? existing.GogClientId,
            AchievementCaptureMode = update.AchievementCaptureMode ?? existing.AchievementCaptureMode,
            AchievementChannelLabel = update.AchievementChannelLabel ?? existing.AchievementChannelLabel,
            CoverImagePath = update.CoverImagePath ?? existing.CoverImagePath,
            IconPath = update.IconPath ?? existing.IconPath,
            HeroImagePath = update.HeroImagePath ?? existing.HeroImagePath,
            SteamBuildId = update.SteamBuildId ?? existing.SteamBuildId,
            SteamLastUpdatedUtc = update.SteamLastUpdatedUtc ?? existing.SteamLastUpdatedUtc,
        };

        await _database.UpsertGameAsync(updated, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(update.ExecutableRelPath))
        {
            await _database.SetSettingAsync(GetUserPinnedExeSettingKey(gameId), "1", cancellationToken)
                .ConfigureAwait(false);
        }

        if (update.PinTitle.HasValue)
        {
            await _database.SetSettingAsync(
                GetUserPinnedTitleSettingKey(gameId),
                update.PinTitle.Value ? "1" : null,
                cancellationToken).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(update.Title)
                 && !string.Equals(newTitle, existing.Title, StringComparison.Ordinal))
        {
            await _database.SetSettingAsync(GetUserPinnedTitleSettingKey(gameId), "1", cancellationToken)
                .ConfigureAwait(false);
        }

        if (update.VerifiedOfflineBypass.HasValue)
        {
            if (update.VerifiedOfflineBypass.Value)
            {
                bool canEnable = await IsEligibleForVerifiedOfflineBypassAsync(updated, cancellationToken)
                    .ConfigureAwait(false);
                if (canEnable)
                {
                    DateTimeOffset confirmedAt = update.VerifiedOfflineBypassAtUtc ?? _timeProvider.GetUtcNow();
                    await _database.SetGameVerifiedOfflineBypassAsync(gameId, enabled: true, confirmedAt, cancellationToken)
                        .ConfigureAwait(false);
                }
                else if (existing.VerifiedOfflineBypass)
                {
                    await _database.SetGameVerifiedOfflineBypassAsync(gameId, enabled: false, confirmedAtUtc: null, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                await _database.SetGameVerifiedOfflineBypassAsync(gameId, enabled: false, confirmedAtUtc: null, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        else if (existing.VerifiedOfflineBypass && updatedStaticTier != AntiCheatTier.Tier2)
        {
            await _database.SetGameVerifiedOfflineBypassAsync(gameId, enabled: false, confirmedAtUtc: null, cancellationToken)
                .ConfigureAwait(false);
        }

        bool identityChanged = update.SteamAppId.HasValue
            || update.GogGameId is not null
            || update.PlatformSource.HasValue;

        var persisted = await _database.GetGameByIdAsync(gameId, cancellationToken).ConfigureAwait(false) ?? updated;

        if (identityChanged)
        {
            await _eventBus.PublishAsync(
                new GameImportedOrRescannedEvent(persisted, IsNewImport: false, OccurredUtc: _timeProvider.GetUtcNow()),
                cancellationToken).ConfigureAwait(false);
        }

        return await _database.GetGameByIdAsync(gameId, cancellationToken).ConfigureAwait(false) ?? persisted;
    }

    public async Task<bool> RemoveGameAsync(
        string gameId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return false;
        }

        var existing = await _database.GetGameByIdAsync(gameId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return false;
        }

        bool deleted = await _database.DeleteGameAsync(gameId, cancellationToken).ConfigureAwait(false);
        if (!deleted)
        {
            return false;
        }

        await _database.SetSettingAsync(GetUserPinnedExeSettingKey(gameId), null, cancellationToken)
            .ConfigureAwait(false);
        await _database.SetSettingAsync(GetUserPinnedTitleSettingKey(gameId), null, cancellationToken)
            .ConfigureAwait(false);
        if (existing.PlatformSource == PlatformSource.SteamLocal && existing.SteamAppId is > 0 and not 480)
        {
            await _database.AddSteamIgnoredAppIdAsync(existing.SteamAppId.Value, cancellationToken)
                .ConfigureAwait(false);
        }

        // Delete ONLY SPAWN's isolated artwork cache folder under %LOCALAPPDATA%\spawn[-dev]\artwork\<gameId>.
        // NEVER touch existing.InstallDir or any user game files!
        TryDeleteCachedArtworkDirectoryOnly(gameId);

        await _eventBus.PublishAsync(
            new GameRemovedEvent(gameId, existing.Title, _timeProvider.GetUtcNow()),
            cancellationToken).ConfigureAwait(false);

        return true;
    }

    private async Task<bool> IsExecutableUserPinnedAsync(string gameId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return false;
        }

        string? val = await _database.GetSettingAsync(GetUserPinnedExeSettingKey(gameId), cancellationToken)
            .ConfigureAwait(false);
        return string.Equals(val, "1", StringComparison.Ordinal);
    }

    private async Task<bool> IsTitleUserPinnedAsync(string gameId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(gameId))
        {
            return false;
        }

        string? val = await _database.GetSettingAsync(GetUserPinnedTitleSettingKey(gameId), cancellationToken)
            .ConfigureAwait(false);
        return string.Equals(val, "1", StringComparison.Ordinal);
    }

    private async Task<(List<GameRecord> ImportedChildren, int AddedCount, int UpdatedCount)> ImportExpandedChildDirectoriesWithStatsAsync(
        IReadOnlyList<string> expandedDirs,
        CancellationToken cancellationToken)
    {
        var importedChildren = new List<GameRecord>(expandedDirs.Count);
        int addedCount = 0;
        int updatedCount = 0;

        foreach (string childDir in expandedDirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var outcome = await ImportSingleResolvedTargetDetailedAsync(
                    childDir,
                    explicitExeRelPath: null,
                    shortcutLaunchArguments: null,
                    cancellationToken,
                    allowContainerExpansion: false).ConfigureAwait(false);
                if (outcome is { PrimaryGame: not null })
                {
                    importedChildren.Add(outcome.PrimaryGame);
                    addedCount += outcome.AddedCount;
                    updatedCount += outcome.UpdatedCount;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning(ex, "Skipped expanded child game directory {Directory} due to scan error.", childDir);
                }
            }
        }

        return (importedChildren, addedCount, updatedCount);
    }

    /// <summary>
    /// Scans all persisted catalog entries for unpinned, zero-progress multi-game anthology parent containers
    /// whose <c>&gt;= 2</c> standalone child games are already registered, retiring stale duplicate parent rows
    /// without touching user game files.
    /// </summary>
    public async Task<int> ReconcileAllStaleParentContainersAsync(CancellationToken cancellationToken = default)
    {
        var games = await _database.GetAllGamesAsync(cancellationToken).ConfigureAwait(false);
        if (!HasPotentialParentContainerOverlap(games))
        {
            return 0;
        }

        return await ReconcileAllStaleParentContainersCoreAsync(games, cancellationToken).ConfigureAwait(false);
    }

    private static bool HasPotentialParentContainerOverlap(IReadOnlyList<GameRecord> games)
    {
        if (games.Count < 3)
        {
            return false;
        }

        var normalizedDirs = new string?[games.Count];
        for (int i = 0; i < games.Count; i++)
        {
            normalizedDirs[i] = TryNormalizeDirectoryPath(games[i].InstallDir);
        }

        for (int i = 0; i < games.Count; i++)
        {
            string? candidateParent = normalizedDirs[i];
            if (string.IsNullOrWhiteSpace(candidateParent))
            {
                continue;
            }

            string childPrefix = candidateParent + Path.DirectorySeparatorChar;
            int childCount = 0;
            for (int j = 0; j < games.Count; j++)
            {
                if (i == j)
                {
                    continue;
                }

                string? other = normalizedDirs[j];
                if (other is not null && other.StartsWith(childPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    childCount++;
                    if (childCount >= 2)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private async Task<int> ReconcileAllStaleParentContainersCoreAsync(
        IReadOnlyList<GameRecord> snapshot,
        CancellationToken cancellationToken)
    {
        var normalizedDirs = new string?[snapshot.Count];
        for (int i = 0; i < snapshot.Count; i++)
        {
            normalizedDirs[i] = TryNormalizeDirectoryPath(snapshot[i].InstallDir);
        }

        var candidateParentDirs = new List<string>();
        var seenParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < snapshot.Count; i++)
        {
            string? candidateParent = normalizedDirs[i];
            if (string.IsNullOrWhiteSpace(candidateParent) || !seenParents.Add(candidateParent))
            {
                continue;
            }

            string childPrefix = candidateParent + Path.DirectorySeparatorChar;
            int childCount = 0;
            for (int j = 0; j < snapshot.Count; j++)
            {
                if (i == j)
                {
                    continue;
                }

                string? other = normalizedDirs[j];
                if (other is not null && other.StartsWith(childPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    childCount++;
                    if (childCount >= 2)
                    {
                        candidateParentDirs.Add(candidateParent);
                        break;
                    }
                }
            }
        }

        int retiredCount = 0;
        foreach (string parentDir in candidateParentDirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await ReconcileStaleParentContainerAsync(parentDir, cancellationToken).ConfigureAwait(false))
            {
                retiredCount++;
            }
        }

        return retiredCount;
    }

    private static string? TryNormalizeDirectoryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch
        {
            return null;
        }
    }

    private async Task<bool> ReconcileStaleParentContainerAsync(
        string parentDir,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir))
        {
            return false;
        }

        string normalizedParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parentDir));
        var staleParent = await _database.GetGameByInstallDirAsync(normalizedParent, cancellationToken)
            .ConfigureAwait(false);
        if (staleParent is null)
        {
            return false;
        }

        if (await IsExecutableUserPinnedAsync(staleParent.GameId, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        if (staleParent.AchievementCaptureMode == AchievementCaptureMode.GbeForkActivated
            || await _database.GetEnablerBackupAsync(staleParent.GameId, cancellationToken).ConfigureAwait(false) is not null)
        {
            return false;
        }

        var unlocks = await _database.GetAchievementUnlocksAsync(staleParent.GameId, cancellationToken)
            .ConfigureAwait(false);
        if (unlocks.Any(u => u.IsUnlocked))
        {
            return false;
        }

        var boundTrainers = await _database.GetTrainersByGameIdAsync(staleParent.GameId, cancellationToken)
            .ConfigureAwait(false);
        if (boundTrainers.Count > 0)
        {
            return false;
        }

        var saveSnapshots = await _database.GetSaveSnapshotsByGameAsync(staleParent.GameId, limit: 1, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (saveSnapshots.Count > 0)
        {
            return false;
        }

        var preTrainerSnapshots = await _database.GetPreTrainerSnapshotsByGameAsync(
                staleParent.GameId,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (preTrainerSnapshots.Count > 0)
        {
            return false;
        }

        string childPrefix = normalizedParent + Path.DirectorySeparatorChar;
        var allGames = await _database.GetAllGamesAsync(cancellationToken).ConfigureAwait(false);
        int registeredStandaloneChildren = allGames.Count(g =>
        {
            if (string.Equals(g.GameId, staleParent.GameId, StringComparison.Ordinal))
            {
                return false;
            }

            string? normChild = TryNormalizeDirectoryPath(g.InstallDir);
            return normChild is not null && normChild.StartsWith(childPrefix, StringComparison.OrdinalIgnoreCase);
        });

        if (registeredStandaloneChildren < 2)
        {
            return false;
        }

        if (GameDirectoryScanner.TryExpandMultiGameContainer(normalizedParent).Count < 2)
        {
            return false;
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Retiring stale merged anthology container record {GameId} ({Title}) after registering {ChildCount} standalone child games.",
                staleParent.GameId,
                staleParent.Title,
                registeredStandaloneChildren);
        }

        return await RemoveGameAsync(staleParent.GameId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(GameRecord Record, bool ShouldInvalidateBypassInDb)> ApplyFourLayerStaticClassificationAndBypassPolicyAsync(
        GameRecord candidate,
        GameRecord? existing,
        CancellationToken cancellationToken)
    {
        AntiCheatTier staticTier = candidate.AntiCheatTier;
        string? primarySignature = candidate.AntiCheatSignature;
        bool? hasSinglePlayer = null;
        bool isMultiplayerOnly = false;

        if (_trainerSafetyGate is not null)
        {
            bool allowOnline = _scanOptions?.AllowOnlineMetadataLookup ?? true;
            var fourLayer = await _trainerSafetyGate.InspectGameFourLayerAsync(
                candidate,
                allowOnlineLookup: allowOnline,
                ct: cancellationToken).ConfigureAwait(false);

            staticTier = fourLayer.EffectiveTier;
            if (fourLayer.OfflineConservativeFallbackApplied
                && existing is not null
                && existing.AntiCheatTier > staticTier)
            {
                staticTier = existing.AntiCheatTier;
            }

            primarySignature = fourLayer.PrimarySignature ?? candidate.AntiCheatSignature;
            hasSinglePlayer = fourLayer.HasSinglePlayerCategory;
            isMultiplayerOnly = fourLayer.IsMultiplayerOnly;
        }
        else
        {
            var awacy = AreWeAntiCheatYetIndex.Default.Inspect(candidate);
            if (awacy is not null)
            {
                if (awacy.Tier > staticTier)
                {
                    staticTier = awacy.Tier;
                    primarySignature = awacy.PrimarySignature;
                }
                else
                {
                    primarySignature ??= awacy.PrimarySignature;
                }

                hasSinglePlayer = awacy.HasSinglePlayerHint;
                isMultiplayerOnly = awacy.HasSinglePlayerHint == false;
            }
        }

        bool bypassEnabled = existing?.VerifiedOfflineBypass ?? candidate.VerifiedOfflineBypass;
        DateTimeOffset? bypassConfirmedAt = existing?.VerifiedOfflineBypassAtUtc ?? candidate.VerifiedOfflineBypassAtUtc;
        bool shouldInvalidateBypassInDb = false;

        if (bypassEnabled)
        {
            // Rescan must NOT clear user's VerifiedOfflineBypass confirmation when conditions still hold;
            // auto-invalidate ONLY when static Tier becomes non-Tier2 (e.g. Tier 1/3) or single-player mode is lost.
            bool tierBecameIneligible = staticTier != AntiCheatTier.Tier2;
            bool lostSinglePlayerMode = hasSinglePlayer == false || isMultiplayerOnly;

            if (tierBecameIneligible || lostSinglePlayerMode)
            {
                bypassEnabled = false;
                bypassConfirmedAt = null;
                shouldInvalidateBypassInDb = existing is not null;

                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation(
                        "Auto-invalidated VerifiedOfflineBypass for game {GameId} ({Title}) during rescan: staticTier={StaticTier}, hasSinglePlayer={HasSinglePlayer}.",
                        candidate.GameId,
                        candidate.Title,
                        staticTier,
                        hasSinglePlayer);
                }
            }
        }

        var updated = candidate with
        {
            AntiCheatTier = staticTier,
            AntiCheatSignature = primarySignature,
            VerifiedOfflineBypass = bypassEnabled,
            VerifiedOfflineBypassAtUtc = bypassConfirmedAt,
        };

        return (updated, shouldInvalidateBypassInDb);
    }

    private async Task<bool> IsEligibleForVerifiedOfflineBypassAsync(
        GameRecord game,
        CancellationToken cancellationToken)
    {
        if (game.AntiCheatTier != AntiCheatTier.Tier2)
        {
            return false;
        }

        if (_trainerSafetyGate is not null)
        {
            bool allowOnline = _scanOptions?.AllowOnlineMetadataLookup ?? true;
            var fourLayer = await _trainerSafetyGate.InspectGameFourLayerAsync(
                game,
                allowOnlineLookup: allowOnline,
                ct: cancellationToken).ConfigureAwait(false);
            var effectiveStaticTier = fourLayer.EffectiveTier > game.AntiCheatTier ? fourLayer.EffectiveTier : game.AntiCheatTier;
            return effectiveStaticTier == AntiCheatTier.Tier2 && fourLayer.HasSinglePlayerCategory == true;
        }

        var awacy = AreWeAntiCheatYetIndex.Default.Inspect(game);
        if (awacy is not null)
        {
            var effectiveStaticTier = awacy.Tier > game.AntiCheatTier ? awacy.Tier : game.AntiCheatTier;
            return effectiveStaticTier == AntiCheatTier.Tier2 && awacy.HasSinglePlayerHint == true;
        }

        return false;
    }

    private void TryDeleteCachedArtworkDirectoryOnly(string gameId)
    {
        try
        {
            string artworkRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_paths.ArtworkDirectory))
                                 + Path.DirectorySeparatorChar;
            string gameArtworkDir = Path.GetFullPath(_paths.GetGameArtworkDirectory(gameId));

            if (gameArtworkDir.StartsWith(artworkRoot, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(gameArtworkDir))
            {
                Directory.Delete(gameArtworkDir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Could not clean cached artwork folder for removed game {GameId}.", gameId);
            }
        }
    }

    private static GameRecord MergeScannedIntoRecord(
        string gameId,
        ScannedGameDescriptor scanned,
        GameRecord? existing,
        bool preserveExistingExe,
        bool preserveExistingTitle,
        DateTimeOffset now)
    {
        if (existing is null)
        {
            return new GameRecord
            {
                GameId = gameId,
                Title = scanned.Title,
                SortTitle = scanned.SortTitle,
                InstallDir = scanned.InstallDir,
                ExecutableRelPath = scanned.ExecutableRelPath,
                PlatformSource = scanned.PlatformSource,
                AntiCheatTier = scanned.AntiCheatTier,
                AntiCheatSignature = scanned.AntiCheatSignature,
                SteamAppId = scanned.SteamAppId,
                GogGameId = scanned.GogGameId,
                GogClientId = scanned.GogClientId,
                AchievementCaptureMode = scanned.AchievementCaptureMode,
                AchievementChannelLabel = scanned.AchievementChannelLabel,
                CoverImagePath = scanned.CoverImagePath,
                IconPath = scanned.IconPath,
                HeroImagePath = scanned.HeroImagePath,
                SteamBuildId = scanned.SteamBuildId,
                SteamLastUpdatedUtc = scanned.SteamLastUpdatedUtc,
                CreatedUtc = now,
            };
        }

        // Preserve user-pinned executable when still present on disk; otherwise refresh scanner-selected executable.
        string exeRelPath = preserveExistingExe && File.Exists(existing.ExecutableFullPath)
            ? existing.ExecutableRelPath
            : scanned.ExecutableRelPath;

        // Preserve user-pinned custom title & sort title across rescans and directory relocations.
        string mergedTitle = preserveExistingTitle && !string.IsNullOrWhiteSpace(existing.Title)
            ? existing.Title
            : scanned.Title;
        string mergedSortTitle = preserveExistingTitle && !string.IsNullOrWhiteSpace(existing.Title)
            ? existing.EffectiveSortTitle
            : scanned.SortTitle;

        // Preserve gbe_fork activated state if already enabled.
        var captureMode = existing.AchievementCaptureMode == AchievementCaptureMode.GbeForkActivated
            ? AchievementCaptureMode.GbeForkActivated
            : scanned.AchievementCaptureMode;

        string? channelLabel = existing.AchievementCaptureMode == AchievementCaptureMode.GbeForkActivated
            ? (existing.AchievementChannelLabel ?? "Goldberg GSE (已无损激活) · 就绪")
            : scanned.AchievementChannelLabel;

        return existing with
        {
            Title = mergedTitle,
            SortTitle = mergedSortTitle,
            InstallDir = scanned.InstallDir,
            ExecutableRelPath = exeRelPath,
            PlatformSource = scanned.PlatformSource,
            AntiCheatTier = scanned.AntiCheatTier,
            AntiCheatSignature = scanned.AntiCheatSignature,
            SteamAppId = scanned.SteamAppId ?? existing.SteamAppId,
            GogGameId = scanned.GogGameId ?? existing.GogGameId,
            GogClientId = scanned.GogClientId ?? existing.GogClientId,
            AchievementCaptureMode = captureMode,
            AchievementChannelLabel = channelLabel,
            CoverImagePath = scanned.CoverImagePath ?? existing.CoverImagePath,
            IconPath = scanned.IconPath ?? existing.IconPath,
            HeroImagePath = scanned.HeroImagePath ?? existing.HeroImagePath,
            SteamBuildId = scanned.SteamBuildId ?? existing.SteamBuildId,
            SteamLastUpdatedUtc = scanned.SteamLastUpdatedUtc ?? existing.SteamLastUpdatedUtc,
            VerifiedOfflineBypass = existing.VerifiedOfflineBypass,
            VerifiedOfflineBypassAtUtc = existing.VerifiedOfflineBypassAtUtc,
        };
    }
}
