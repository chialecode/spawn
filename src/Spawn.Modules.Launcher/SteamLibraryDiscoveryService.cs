using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Spawn.Contracts;
using Spawn.Core;

namespace Spawn.Modules.Launcher;

/// <summary>
/// Parsed library entry from Steam's <c>libraryfolders.vdf</c> (modern nested and legacy numeric formats).
/// </summary>
public sealed record ParsedSteamLibraryFolder(
    string LibraryRootPath,
    string? Label,
    bool IsMounted,
    IReadOnlySet<int> DeclaredAppIds);

/// <summary>
/// Manifest-driven, read-only local Steam library discovery engine (<c>libraryfolders.vdf</c> + <c>appmanifest_*.acf</c>).
/// Filters out non-game runtimes/redistributables/Proton/tools/soundtracks, validates installation <c>StateFlags</c>,
/// resolves primary executables, and deduplicates against existing SPAWN library records by both normalized
/// <see cref="GameRecord.InstallDir"/> and real <see cref="GameRecord.SteamAppId"/>.
/// </summary>
public sealed partial class SteamLibraryDiscoveryService
{
    // Steam AppState StateFlags bitmask constants (Valve Steam client).
    public const int StateFlagUninstalled = 1;
    public const int StateFlagUpdateRequired = 2;
    public const int StateFlagFullyInstalled = 4;
    public const int StateFlagUninstalling = 2048;

    private const int SpacewarAppId = 480;

    /// <summary>
    /// Known non-game Steam redistributables, runtimes, VR/controller support layers, and Proton/Linux runtime AppIds.
    /// </summary>
    private static readonly HashSet<int> ExcludedNonGameAppIds =
    [
        SpacewarAppId, // Spacewar (Steamworks test app)
        1007,          // Steamworks SDK Redist
        221410,        // Steam for Linux
        228980,        // Steamworks Common Redistributables
        241100,        // Steam Controller Configs
        250820,        // SteamVR
        858280,        // Proton 3.7
        930400,        // Proton 3.7 Beta
        961940,        // Proton 3.16
        996510,        // Proton 3.16 Beta
        1054830,       // Proton 4.2
        1070560,       // Steam Linux Runtime
        1113280,       // Proton 4.11
        1161040,       // Proton BattlEye Runtime
        1245040,       // Proton 5.0
        1391110,       // Steam Linux Runtime - Soldier
        1420170,       // Proton 5.13
        1493710,       // Proton Experimental
        1580130,       // Proton 6.3
        1628350,       // Steam Linux Runtime 3.0 (sniper)
        1826330,       // Proton EasyAntiCheat Runtime
        1887720,       // Proton 7.0
        2180100,       // Proton Hotfix
        2230260,       // Proton Next
        2348590,       // Proton 8.0
        2805730,       // Proton 9.0
        3658110,       // Proton 10.0
    ];

    [GeneratedRegex(@"^appmanifest_(\d+)\.acf$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AppManifestFileNameRegex();

    [GeneratedRegex(
        @"(?:^|[\s\-:–—\(])(?:Original\s+Soundtrack|Official\s+Soundtrack|Soundtrack|OST|Digital\s+Artbook|Artbook|Dedicated\s+Server|Authoring\s+Tools?|Mod(?:ding)?\s+Tools?|Modkit|Creation\s+Kit|SDK)(?:[\s\)]*$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NonGameTitleSuffixRegex();

    private readonly ILogger<SteamLibraryDiscoveryService> _logger;

    public SteamLibraryDiscoveryService(ILogger<SteamLibraryDiscoveryService>? logger = null)
    {
        _logger = logger ?? NullLogger<SteamLibraryDiscoveryService>.Instance;
    }

    /// <summary>
    /// Discovers local Steam library roots and installed playable games from <c>libraryfolders.vdf</c> and
    /// <c>steamapps\appmanifest_*.acf</c>. Strictly read-only: never modifies Steam files or launches Steam.
    /// </summary>
    public SteamLibraryDiscoveryResult Discover(
        ISteamClientLocator steamLocator,
        string? explicitSteamInstallDirOverride,
        IReadOnlyList<GameRecord> existingGames,
        IReadOnlySet<int> ignoredAppIds,
        bool probeFixedDriveFallbacks = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(steamLocator);
        ArgumentNullException.ThrowIfNull(existingGames);
        ArgumentNullException.ThrowIfNull(ignoredAppIds);

        SteamClientDiscoveryResult clientInfo;
        try
        {
            clientInfo = steamLocator.Discover(explicitSteamInstallDirOverride);
        }
        catch (Exception ex)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning(ex, "Steam client discovery failed during Steam library detection.");
            }

            return new SteamLibraryDiscoveryResult
            {
                IsSteamDetected = false,
                WarningMessage = "检测本机 Steam 客户端时出现异常，请稍后重试。",
            };
        }

        // Collect candidate Steam roots (primary discovered root, plus fallback directory if steam.exe is absent).
        var steamRoots = new List<string>();
        var seenSteamRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool steamDetected = clientInfo.IsDetected;
        string? primarySteamRoot = null;
        SteamPathDiscoverySource discoverySource = clientInfo.Source;

        void TryAddSteamRoot(string? raw)
        {
            string? norm = TryNormalizeDirectoryPath(raw);
            if (!string.IsNullOrWhiteSpace(norm) && Directory.Exists(norm) && seenSteamRoots.Add(norm))
            {
                steamRoots.Add(norm);
                primarySteamRoot ??= norm;
            }
        }

        TryAddSteamRoot(clientInfo.InstallDirectory);

        if (steamRoots.Count == 0 && string.IsNullOrWhiteSpace(explicitSteamInstallDirOverride))
        {
            if (steamLocator is SteamClientLocator concreteLocator)
            {
                foreach (var (dir, source) in concreteLocator.EnumerateCandidateInstallDirectories(explicitInstallDirOverride: null))
                {
                    TryAddSteamRoot(dir);
                    if (discoverySource == SteamPathDiscoverySource.NotFound && steamRoots.Count > 0)
                    {
                        discoverySource = source;
                    }
                }
            }
        }

        if (probeFixedDriveFallbacks && string.IsNullOrWhiteSpace(explicitSteamInstallDirOverride))
        {
            foreach (string driveRoot in EnumerateReadyFixedDriveRoots())
            {
                string[] candidates =
                [
                    Path.Combine(driveRoot, "Steam"),
                    Path.Combine(driveRoot, "SteamLibrary"),
                    Path.Combine(driveRoot, "Games", "Steam"),
                ];
                foreach (string candidate in candidates)
                {
                    if (Directory.Exists(Path.Combine(candidate, "steamapps")))
                    {
                        TryAddSteamRoot(candidate);
                    }
                }
            }
        }

        if (steamRoots.Count == 0)
        {
            return new SteamLibraryDiscoveryResult
            {
                IsSteamDetected = false,
                SteamInstallDirectory = clientInfo.InstallDirectory,
                Source = discoverySource,
                WarningMessage = clientInfo.WarningMessage ?? "未检测到本机 Steam 游戏库，可在设置中手动指定 Steam 安装目录。",
            };
        }

        steamDetected = steamDetected || !string.IsNullOrWhiteSpace(primarySteamRoot);

        // Expand libraryfolders.vdf from all discovered Steam roots.
        var libraryEntries = new List<ParsedSteamLibraryFolder>();
        var seenLibraryRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddLibraryEntry(ParsedSteamLibraryFolder entry)
        {
            string? norm = TryNormalizeDirectoryPath(entry.LibraryRootPath);
            if (string.IsNullOrWhiteSpace(norm))
            {
                return;
            }

            if (seenLibraryRoots.Add(norm))
            {
                libraryEntries.Add(entry with { LibraryRootPath = norm });
            }
        }

        foreach (string steamRoot in steamRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool rootListedInVdf = false;

            string[] vdfCandidates =
            [
                Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf"),
                Path.Combine(steamRoot, "config", "libraryfolders.vdf"),
            ];

            foreach (string vdfPath in vdfCandidates)
            {
                string? vdfText = TryReadAllTextShared(vdfPath);
                if (string.IsNullOrWhiteSpace(vdfText))
                {
                    continue;
                }

                foreach (ParsedSteamLibraryFolder parsed in ParseLibraryFoldersVdf(vdfText))
                {
                    if (string.Equals(
                        TryNormalizeDirectoryPath(parsed.LibraryRootPath),
                        steamRoot,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        rootListedInVdf = true;
                    }

                    AddLibraryEntry(parsed);
                }
            }

            if (!rootListedInVdf && Directory.Exists(Path.Combine(steamRoot, "steamapps")))
            {
                AddLibraryEntry(new ParsedSteamLibraryFolder(
                    LibraryRootPath: steamRoot,
                    Label: null,
                    IsMounted: true,
                    DeclaredAppIds: new HashSet<int>()));
            }
        }

        // Index existing SPAWN games for O(1) deduplication by normalized InstallDir and real SteamAppId.
        var existingByDir = new Dictionary<string, GameRecord>(StringComparer.OrdinalIgnoreCase);
        var existingByAppId = new Dictionary<int, GameRecord>();

        foreach (GameRecord g in existingGames)
        {
            string? normDir = TryNormalizeDirectoryPath(g.InstallDir);
            if (!string.IsNullOrWhiteSpace(normDir) && !existingByDir.ContainsKey(normDir))
            {
                existingByDir[normDir] = g;
            }

            if (g.SteamAppId is > 0 and not SpacewarAppId)
            {
                if (!existingByAppId.TryGetValue(g.SteamAppId.Value, out GameRecord? prev)
                    || (prev.PlatformSource != PlatformSource.SteamLocal && g.PlatformSource == PlatformSource.SteamLocal))
                {
                    existingByAppId[g.SteamAppId.Value] = g;
                }
            }
        }

        var folderInfos = new List<SteamLibraryFolderInfo>(libraryEntries.Count);
        var discoveredGames = new List<SteamDiscoveredGame>();
        var seenDiscoveredAppIds = new HashSet<int>();
        var seenDiscoveredDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int skippedNotInstalled = 0;
        int skippedNonGame = 0;
        int skippedNoExe = 0;

        foreach (ParsedSteamLibraryFolder lib in libraryEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string steamAppsDir = Path.Combine(lib.LibraryRootPath, "steamapps");
            string commonDir = Path.Combine(steamAppsDir, "common");

            if (!lib.IsMounted || !IsDirectoryAccessible(steamAppsDir))
            {
                folderInfos.Add(new SteamLibraryFolderInfo
                {
                    LibraryRootPath = lib.LibraryRootPath,
                    SteamAppsPath = steamAppsDir,
                    CommonPath = commonDir,
                    Label = lib.Label,
                    IsMounted = lib.IsMounted,
                    IsAccessible = false,
                });
                continue;
            }

            int folderTotal = 0;
            int folderNew = 0;
            int folderImported = 0;
            int folderSkippedNonGame = 0;

            string[] manifestFiles = [];
            try
            {
                manifestFiles = Directory.GetFiles(steamAppsDir, "appmanifest_*.acf", SearchOption.TopDirectoryOnly);
                Array.Sort(manifestFiles, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning(ex, "Could not enumerate Steam app manifests in {SteamAppsDir}.", steamAppsDir);
                }

                folderInfos.Add(new SteamLibraryFolderInfo
                {
                    LibraryRootPath = lib.LibraryRootPath,
                    SteamAppsPath = steamAppsDir,
                    CommonPath = commonDir,
                    Label = lib.Label,
                    IsMounted = lib.IsMounted,
                    IsAccessible = false,
                });
                continue;
            }

            string normalizedCommonPrefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(commonDir))
                + Path.DirectorySeparatorChar;

            foreach (string manifestPath in manifestFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string? acfText = TryReadAllTextShared(manifestPath);
                if (string.IsNullOrWhiteSpace(acfText))
                {
                    continue;
                }

                SteamAppManifestMetadata? meta = ParseAppManifest(acfText, manifestPath);
                if (meta is null || meta.AppId is null or <= 0)
                {
                    continue;
                }

                int appId = meta.AppId.Value;

                if (!IsFullyInstalledManifest(meta))
                {
                    skippedNotInstalled++;
                    continue;
                }

                if (IsNonGameSteamApp(appId, meta.Name, meta.InstallDir))
                {
                    skippedNonGame++;
                    folderSkippedNonGame++;
                    continue;
                }

                string? gameInstallDir = ResolveSafeCommonGameDirectory(commonDir, normalizedCommonPrefix, meta.InstallDir);
                if (string.IsNullOrWhiteSpace(gameInstallDir) || !IsDirectoryAccessible(gameInstallDir))
                {
                    skippedNotInstalled++;
                    continue;
                }

                string? exeRelPath = GameDirectoryScanner.SelectBestMainExecutable(gameInstallDir);
                if (string.IsNullOrWhiteSpace(exeRelPath))
                {
                    skippedNoExe++;
                    continue;
                }

                if (!seenDiscoveredAppIds.Add(appId) || !seenDiscoveredDirs.Add(gameInstallDir))
                {
                    continue;
                }

                string title = !string.IsNullOrWhiteSpace(meta.Name)
                    ? meta.Name!.Trim()
                    : GameTitleCleaner.CleanTitle(Path.GetFileName(gameInstallDir));

                SteamDiscoveredGameStatus status;
                string? existingGameId = null;
                string? existingGameTitle = null;

                if (existingByDir.TryGetValue(gameInstallDir, out GameRecord? dirMatch))
                {
                    status = SteamDiscoveredGameStatus.AlreadyImported;
                    existingGameId = dirMatch.GameId;
                    existingGameTitle = dirMatch.Title;
                    folderImported++;
                }
                else if (existingByAppId.TryGetValue(appId, out GameRecord? appIdMatch))
                {
                    status = SteamDiscoveredGameStatus.AlreadyImportedByAppId;
                    existingGameId = appIdMatch.GameId;
                    existingGameTitle = appIdMatch.Title;
                    folderImported++;
                }
                else if (ignoredAppIds.Contains(appId))
                {
                    status = SteamDiscoveredGameStatus.PreviouslyRemoved;
                }
                else
                {
                    status = SteamDiscoveredGameStatus.NewGame;
                    folderNew++;
                }

                folderTotal++;
                discoveredGames.Add(new SteamDiscoveredGame
                {
                    AppId = appId,
                    Title = title,
                    InstallDir = gameInstallDir,
                    ExecutableRelPath = exeRelPath,
                    LibraryRootPath = lib.LibraryRootPath,
                    ManifestFilePath = manifestPath,
                    BuildId = meta.BuildId,
                    LastUpdatedUtc = meta.LastUpdatedUtc,
                    SizeOnDiskBytes = meta.SizeOnDiskBytes,
                    Language = meta.Language,
                    StateFlags = meta.StateFlags,
                    Status = status,
                    ExistingGameId = existingGameId,
                    ExistingGameTitle = existingGameTitle,
                });
            }

            folderInfos.Add(new SteamLibraryFolderInfo
            {
                LibraryRootPath = lib.LibraryRootPath,
                SteamAppsPath = steamAppsDir,
                CommonPath = commonDir,
                Label = lib.Label,
                IsMounted = lib.IsMounted,
                IsAccessible = true,
                TotalDiscoveredGames = folderTotal,
                NewGameCount = folderNew,
                AlreadyImportedCount = folderImported,
                SkippedNonGameCount = folderSkippedNonGame,
            });
        }

        // Order: New games first, then previously removed, then already imported; alphabetically within each group.
        discoveredGames.Sort(static (left, right) =>
        {
            int statusOrder = GetStatusDisplayOrder(left.Status).CompareTo(GetStatusDisplayOrder(right.Status));
            if (statusOrder != 0)
            {
                return statusOrder;
            }

            int titleCmp = StringComparer.CurrentCultureIgnoreCase.Compare(left.Title, right.Title);
            return titleCmp != 0 ? titleCmp : left.AppId.CompareTo(right.AppId);
        });

        return new SteamLibraryDiscoveryResult
        {
            IsSteamDetected = steamDetected,
            SteamInstallDirectory = primarySteamRoot ?? clientInfo.InstallDirectory,
            Source = discoverySource,
            LibraryFolders = folderInfos,
            Games = discoveredGames,
            SkippedNotInstalledCount = skippedNotInstalled,
            SkippedNonGameCount = skippedNonGame,
            SkippedNoExecutableCount = skippedNoExe,
            WarningMessage = folderInfos.Count == 0
                ? "检测到 Steam 客户端，但尚未找到任何游戏库目录。"
                : null,
        };
    }

    /// <summary>
    /// Parses Steam <c>libraryfolders.vdf</c> (both modern nested <c>"path"</c> + <c>"apps"</c> blocks and legacy
    /// numeric key entries) using a pure managed KeyValues1 tokenizer.
    /// </summary>
    public static IReadOnlyList<ParsedSteamLibraryFolder> ParseLibraryFoldersVdf(string? vdfText)
    {
        if (string.IsNullOrWhiteSpace(vdfText))
        {
            return [];
        }

        var root = ParseKeyValuesDocument(vdfText);
        if (root.Count == 0)
        {
            return [];
        }

        Dictionary<string, object>? foldersMap = TryGetSubMap(root, "libraryfolders") ?? root;
        var results = new List<ParsedSteamLibraryFolder>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in foldersMap)
        {
            // Modern nested entry: "0" { "path" "C:\\Program Files (x86)\\Steam" "label" "" "mounted" "1" "apps" { ... } }
            if (value is Dictionary<string, object> block)
            {
                string? rawPath = TryGetString(block, "path");
                string? normalizedPath = TryNormalizeVdfWindowsPath(rawPath);
                if (string.IsNullOrWhiteSpace(normalizedPath) || !seenPaths.Add(normalizedPath))
                {
                    continue;
                }

                string? rawLabel = TryGetString(block, "label");
                string? label = string.IsNullOrWhiteSpace(rawLabel) ? null : rawLabel.Trim();

                string? mountedRaw = TryGetString(block, "mounted");
                bool isMounted = string.IsNullOrWhiteSpace(mountedRaw)
                    || (!string.Equals(mountedRaw.Trim(), "0", StringComparison.Ordinal)
                        && !string.Equals(mountedRaw.Trim(), "false", StringComparison.OrdinalIgnoreCase));

                var declaredApps = new HashSet<int>();
                if (TryGetSubMap(block, "apps") is { } appsMap)
                {
                    foreach (string appKey in appsMap.Keys)
                    {
                        if (int.TryParse(appKey.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int appId) && appId > 0)
                        {
                            declaredApps.Add(appId);
                        }
                    }
                }

                results.Add(new ParsedSteamLibraryFolder(
                    LibraryRootPath: normalizedPath,
                    Label: label,
                    IsMounted: isMounted,
                    DeclaredAppIds: declaredApps));
            }
            // Legacy flat numeric entry: "1" "D:\\LegacySteamLib"
            else if (value is string legacyPath && IsAllAsciiDigits(key))
            {
                string? normalizedPath = TryNormalizeVdfWindowsPath(legacyPath);
                if (!string.IsNullOrWhiteSpace(normalizedPath) && seenPaths.Add(normalizedPath))
                {
                    results.Add(new ParsedSteamLibraryFolder(
                        LibraryRootPath: normalizedPath,
                        Label: null,
                        IsMounted: true,
                        DeclaredAppIds: new HashSet<int>()));
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Parses Steam <c>appmanifest_&lt;id&gt;.acf</c> using a pure managed KeyValues1 tokenizer, extracting
    /// <c>appid</c>, <c>name</c>, <c>installdir</c>, <c>StateFlags</c>, <c>SizeOnDisk</c>, <c>buildid</c>,
    /// <c>LastUpdated</c>, and <c>UserConfig.language</c> (falling back to <c>MountedConfig.language</c>).
    /// </summary>
    public static SteamAppManifestMetadata? ParseAppManifest(string? acfText, string? manifestFilePath = null)
    {
        if (string.IsNullOrWhiteSpace(acfText))
        {
            return null;
        }

        var root = ParseKeyValuesDocument(acfText);
        if (root.Count == 0)
        {
            return null;
        }

        Dictionary<string, object> appState = TryGetSubMap(root, "AppState") ?? root;

        int? appId = null;
        string? rawAppId = TryGetString(appState, "appid");
        if (int.TryParse(rawAppId?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int parsedId) && parsedId > 0)
        {
            appId = parsedId;
        }
        else if (!string.IsNullOrWhiteSpace(manifestFilePath))
        {
            Match fnMatch = AppManifestFileNameRegex().Match(Path.GetFileName(manifestFilePath));
            if (fnMatch.Success
                && int.TryParse(fnMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int fnId)
                && fnId > 0)
            {
                appId = fnId;
            }
        }

        string? rawName = TryGetString(appState, "name");
        string? name = string.IsNullOrWhiteSpace(rawName) ? null : rawName.Trim();

        string? rawInstallDir = TryGetString(appState, "installdir");
        string? installDir = string.IsNullOrWhiteSpace(rawInstallDir) ? null : rawInstallDir.Trim();

        string? rawBuildId = TryGetString(appState, "buildid")?.Trim();
        string? buildId = !string.IsNullOrWhiteSpace(rawBuildId) && !string.Equals(rawBuildId, "0", StringComparison.Ordinal)
            ? rawBuildId
            : null;

        int? stateFlags = int.TryParse(
            TryGetString(appState, "StateFlags")?.Trim(),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out int parsedFlags)
            ? parsedFlags
            : null;

        long? sizeOnDisk = long.TryParse(
            TryGetString(appState, "SizeOnDisk")?.Trim(),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out long parsedSize) && parsedSize >= 0
            ? parsedSize
            : null;

        DateTimeOffset? lastUpdatedUtc = null;
        string? rawUpdated = TryGetString(appState, "LastUpdated")?.Trim();
        if (!string.IsNullOrWhiteSpace(rawUpdated))
        {
            if (long.TryParse(rawUpdated, NumberStyles.Integer, CultureInfo.InvariantCulture, out long unixSec) && unixSec > 0)
            {
                try
                {
                    lastUpdatedUtc = DateTimeOffset.FromUnixTimeSeconds(unixSec);
                }
                catch (ArgumentOutOfRangeException)
                {
                    // Ignore out-of-range Unix epoch.
                }
            }
            else if (DateTimeOffset.TryParse(
                rawUpdated,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset parsedDto))
            {
                lastUpdatedUtc = parsedDto;
            }
        }

        string? language = TryGetString(TryGetSubMap(appState, "UserConfig"), "language")
            ?? TryGetString(TryGetSubMap(appState, "MountedConfig"), "language");
        if (string.IsNullOrWhiteSpace(language))
        {
            language = null;
        }
        else
        {
            language = language.Trim();
        }

        if (appId is null && name is null && installDir is null && buildId is null
            && lastUpdatedUtc is null && language is null && stateFlags is null && sizeOnDisk is null)
        {
            return null;
        }

        return new SteamAppManifestMetadata(
            AppId: appId,
            Name: name,
            InstallDir: installDir,
            BuildId: buildId,
            LastUpdatedUtc: lastUpdatedUtc,
            Language: language,
            ManifestFilePath: manifestFilePath,
            StateFlags: stateFlags,
            SizeOnDiskBytes: sizeOnDisk);
    }

    /// <summary>
    /// Evaluates whether a Steam <c>appmanifest</c> represents a fully installed (not queued, downloading-only,
    /// uninstalled, or uninstalling) title.
    /// </summary>
    public static bool IsFullyInstalledManifest(SteamAppManifestMetadata manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!manifest.StateFlags.HasValue)
        {
            return !string.IsNullOrWhiteSpace(manifest.InstallDir);
        }

        int flags = manifest.StateFlags.Value;
        return (flags & StateFlagFullyInstalled) != 0
               && (flags & StateFlagUninstalled) == 0
               && (flags & StateFlagUninstalling) == 0;
    }

    /// <summary>
    /// Identifies known Steam non-game runtimes, redistributables, Proton compatibility tools,
    /// dedicated servers, SDKs, and soundtrack/artbook entries that should not clutter a game library.
    /// </summary>
    public static bool IsNonGameSteamApp(int appId, string? appName, string? installDirName)
    {
        if (ExcludedNonGameAppIds.Contains(appId))
        {
            return true;
        }

        string name = appName?.Trim() ?? string.Empty;
        string dir = installDirName?.Trim() ?? string.Empty;

        if (IsKnownRuntimeOrToolName(name) || IsKnownRuntimeOrToolName(dir))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(name) && NonGameTitleSuffixRegex().IsMatch(name))
        {
            return true;
        }

        return false;
    }

    private static bool IsKnownRuntimeOrToolName(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Equals("Steamworks Shared", StringComparison.OrdinalIgnoreCase)
               || value.Equals("SteamVR", StringComparison.OrdinalIgnoreCase)
               || value.Equals("Proton", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("Proton ", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("Proton-", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("SteamLinuxRuntime", StringComparison.OrdinalIgnoreCase)
               || value.Contains("Steamworks Common Redistributables", StringComparison.OrdinalIgnoreCase)
               || value.Contains("Steam Controller Configs", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolveSafeCommonGameDirectory(
        string commonDir,
        string normalizedCommonPrefix,
        string? rawInstallDir)
    {
        if (string.IsNullOrWhiteSpace(rawInstallDir))
        {
            return null;
        }

        string trimmed = rawInstallDir.Trim().Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(trimmed) || trimmed.Contains(':', StringComparison.Ordinal))
        {
            return null;
        }

        string[] segments = trimmed.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(static s => s is "." or ".."))
        {
            return null;
        }

        try
        {
            string combined = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(commonDir, trimmed)));
            if (!combined.StartsWith(normalizedCommonPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return combined;
        }
        catch
        {
            return null;
        }
    }

    private static int GetStatusDisplayOrder(SteamDiscoveredGameStatus status) => status switch
    {
        SteamDiscoveredGameStatus.NewGame => 0,
        SteamDiscoveredGameStatus.PreviouslyRemoved => 1,
        SteamDiscoveredGameStatus.AlreadyImported => 2,
        SteamDiscoveredGameStatus.AlreadyImportedByAppId => 3,
        _ => 4,
    };

    // -------------------------------------------------------------------------
    // Pure Managed KeyValues1 (VDF / ACF) Text Tokenizer & Recursive Parser
    // -------------------------------------------------------------------------

    private enum TokenKind
    {
        String,
        OpenBrace,
        CloseBrace,
    }

    private readonly record struct KvToken(TokenKind Kind, string Value);

    internal static Dictionary<string, object> ParseKeyValuesDocument(string text)
    {
        var tokens = TokenizeKeyValues(text);
        if (tokens.Count == 0)
        {
            return new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        }

        int pos = 0;
        return ParseKeyValuesBlock(tokens, ref pos, expectClosingBrace: false, depth: 0);
    }

    private static List<KvToken> TokenizeKeyValues(string text)
    {
        var tokens = new List<KvToken>(64);
        int i = 0;
        int len = text.Length;

        if (len > 0 && text[0] == '\uFEFF')
        {
            i = 1;
        }

        var sb = new StringBuilder();
        while (i < len)
        {
            char c = text[i];

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '/' && i + 1 < len && text[i + 1] == '/')
            {
                i += 2;
                while (i < len && text[i] != '\n' && text[i] != '\r')
                {
                    i++;
                }

                continue;
            }

            if (c == '{')
            {
                tokens.Add(new KvToken(TokenKind.OpenBrace, "{"));
                i++;
                continue;
            }

            if (c == '}')
            {
                tokens.Add(new KvToken(TokenKind.CloseBrace, "}"));
                i++;
                continue;
            }

            if (c == '"')
            {
                i++;
                sb.Clear();
                while (i < len)
                {
                    char ch = text[i++];
                    if (ch == '\\' && i < len)
                    {
                        char next = text[i++];
                        switch (next)
                        {
                            case '\\':
                                sb.Append('\\');
                                break;
                            case '"':
                                sb.Append('"');
                                break;
                            case 'n':
                                sb.Append('\n');
                                break;
                            case 'r':
                                sb.Append('\r');
                                break;
                            case 't':
                                sb.Append('\t');
                                break;
                            default:
                                // Preserve unescaped Windows path separators such as D:\Games in hand-edited VDFs.
                                sb.Append('\\');
                                sb.Append(next);
                                break;
                        }

                        continue;
                    }

                    if (ch == '"')
                    {
                        break;
                    }

                    sb.Append(ch);
                }

                tokens.Add(new KvToken(TokenKind.String, sb.ToString()));
                continue;
            }

            int start = i;
            while (i < len && !char.IsWhiteSpace(text[i]) && text[i] != '{' && text[i] != '}' && text[i] != '"')
            {
                if (text[i] == '/' && i + 1 < len && text[i + 1] == '/')
                {
                    break;
                }

                i++;
            }

            if (i > start)
            {
                tokens.Add(new KvToken(TokenKind.String, text[start..i]));
            }
        }

        return tokens;
    }

    private static Dictionary<string, object> ParseKeyValuesBlock(
        List<KvToken> tokens,
        ref int pos,
        bool expectClosingBrace,
        int depth)
    {
        var map = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        if (depth > 32)
        {
            return map;
        }

        while (pos < tokens.Count)
        {
            KvToken current = tokens[pos];
            if (current.Kind == TokenKind.CloseBrace)
            {
                pos++;
                if (expectClosingBrace)
                {
                    return map;
                }

                continue;
            }

            if (current.Kind == TokenKind.OpenBrace)
            {
                pos++;
                _ = ParseKeyValuesBlock(tokens, ref pos, expectClosingBrace: true, depth + 1);
                continue;
            }

            string key = current.Value;
            pos++;
            if (pos >= tokens.Count)
            {
                break;
            }

            KvToken next = tokens[pos];
            if (next.Kind == TokenKind.OpenBrace)
            {
                pos++;
                map[key] = ParseKeyValuesBlock(tokens, ref pos, expectClosingBrace: true, depth + 1);
            }
            else if (next.Kind == TokenKind.String)
            {
                pos++;
                map[key] = next.Value;
            }
            else if (next.Kind == TokenKind.CloseBrace)
            {
                pos++;
                if (expectClosingBrace)
                {
                    return map;
                }
            }
        }

        return map;
    }

    private static string? TryGetString(Dictionary<string, object>? map, string key) =>
        map is not null && map.TryGetValue(key, out object? val) && val is string s ? s : null;

    private static Dictionary<string, object>? TryGetSubMap(Dictionary<string, object>? map, string key) =>
        map is not null && map.TryGetValue(key, out object? val) && val is Dictionary<string, object> sub ? sub : null;

    private static string? TryReadAllTextShared(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return null;
            }

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch
        {
            return null;
        }
    }

    private static bool IsDirectoryAccessible(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                return false;
            }

            using var enumerator = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
            _ = enumerator.MoveNext();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? TryNormalizeVdfWindowsPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string trimmed = raw.Trim().Trim('"').Replace('/', '\\');
        string cleaned;
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            // Preserve the leading "\\" UNC prefix while collapsing extra escaped backslashes.
            string remainder = trimmed.TrimStart('\\');
            while (remainder.Contains(@"\\", StringComparison.Ordinal))
            {
                remainder = remainder.Replace(@"\\", @"\", StringComparison.Ordinal);
            }

            cleaned = string.IsNullOrEmpty(remainder) ? string.Empty : @"\\" + remainder;
        }
        else
        {
            cleaned = trimmed;
            while (cleaned.Contains(@"\\", StringComparison.Ordinal))
            {
                cleaned = cleaned.Replace(@"\\", @"\", StringComparison.Ordinal);
            }
        }

        if (!LooksLikeWindowsDirectoryPath(cleaned))
        {
            return null;
        }

        return TryNormalizeDirectoryPath(cleaned);
    }

    private static string? TryNormalizeDirectoryPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            string trimmed = raw.Trim().Trim('"').Replace('/', Path.DirectorySeparatorChar);
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                return null;
            }

            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch
        {
            return null;
        }
    }

    private static bool IsAllAsciiDigits(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (char ch in text)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static bool LooksLikeWindowsDirectoryPath(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string trimmed = text.Trim().Replace('/', '\\');
        if (trimmed.Length >= 3
            && char.IsAsciiLetter(trimmed[0])
            && trimmed[1] == ':'
            && trimmed[2] == '\\')
        {
            return true;
        }

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            int shareSep = trimmed.IndexOf('\\', 2);
            return shareSep > 2 && shareSep + 1 < trimmed.Length && trimmed[shareSep + 1] != '\\';
        }

        return false;
    }

    private static IEnumerable<string> EnumerateReadyFixedDriveRoots()
    {
        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch
        {
            yield break;
        }

        foreach (DriveInfo drive in drives)
        {
            string? root = null;
            try
            {
                if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                {
                    root = drive.RootDirectory.FullName;
                }
            }
            catch
            {
                // Ignore transient drive status errors.
            }

            if (!string.IsNullOrWhiteSpace(root))
            {
                yield return root;
            }
        }
    }
}
