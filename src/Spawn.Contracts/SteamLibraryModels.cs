using System.Text.Json.Serialization;

namespace Spawn.Contracts;

/// <summary>
/// Import and deduplication status for a Steam game discovered from local <c>appmanifest_*.acf</c> files.
/// </summary>
public enum SteamDiscoveredGameStatus
{
    /// <summary>Installed in Steam and not yet present in SPAWN (ready for import).</summary>
    NewGame = 0,

    /// <summary>Already present in SPAWN at the same normalized installation folder.</summary>
    AlreadyImported = 1,

    /// <summary>Another SPAWN library record already owns this real Steam AppId (e.g., Steamrip or another folder).</summary>
    AlreadyImportedByAppId = 2,

    /// <summary>Previously removed from SPAWN by the user; hidden from auto-prompts/auto-import but manually re-importable.</summary>
    PreviouslyRemoved = 3,
}

/// <summary>
/// Read-only summary of a discovered local Steam library root (from <c>libraryfolders.vdf</c> or Steam root).
/// </summary>
public sealed record SteamLibraryFolderInfo
{
    public required string LibraryRootPath { get; init; }
    public required string SteamAppsPath { get; init; }
    public required string CommonPath { get; init; }
    public string? Label { get; init; }
    public bool IsMounted { get; init; } = true;
    public bool IsAccessible { get; init; } = true;
    public int TotalDiscoveredGames { get; init; }
    public int NewGameCount { get; init; }
    public int AlreadyImportedCount { get; init; }
    public int SkippedNonGameCount { get; init; }
}

/// <summary>
/// Read-only descriptor of an installed Steam game discovered from <c>steamapps\appmanifest_&lt;appid&gt;.acf</c>.
/// </summary>
public sealed record SteamDiscoveredGame
{
    public required int AppId { get; init; }
    public required string Title { get; init; }
    public required string InstallDir { get; init; }
    public required string ExecutableRelPath { get; init; }
    public required string LibraryRootPath { get; init; }
    public string? ManifestFilePath { get; init; }
    public string? BuildId { get; init; }
    public DateTimeOffset? LastUpdatedUtc { get; init; }
    public long? SizeOnDiskBytes { get; init; }
    public string? Language { get; init; }
    public int? StateFlags { get; init; }
    public SteamDiscoveredGameStatus Status { get; init; } = SteamDiscoveredGameStatus.NewGame;
    public string? ExistingGameId { get; init; }
    public string? ExistingGameTitle { get; init; }

    [JsonIgnore]
    public bool IsImportable => Status is SteamDiscoveredGameStatus.NewGame or SteamDiscoveredGameStatus.PreviouslyRemoved;
}

/// <summary>
/// Consolidated read-only snapshot of locally auto-detected Steam library folders and installed playable games.
/// </summary>
public sealed record SteamLibraryDiscoveryResult
{
    public bool IsSteamDetected { get; init; }
    public string? SteamInstallDirectory { get; init; }
    public SteamPathDiscoverySource Source { get; init; } = SteamPathDiscoverySource.NotFound;
    public IReadOnlyList<SteamLibraryFolderInfo> LibraryFolders { get; init; } = [];
    public IReadOnlyList<SteamDiscoveredGame> Games { get; init; } = [];
    public int SkippedNotInstalledCount { get; init; }
    public int SkippedNonGameCount { get; init; }
    public int SkippedNoExecutableCount { get; init; }
    public string? WarningMessage { get; init; }

    [JsonIgnore]
    public int NewGameCount => Games.Count(static g => g.Status == SteamDiscoveredGameStatus.NewGame);

    [JsonIgnore]
    public int AlreadyImportedCount => Games.Count(static g =>
        g.Status is SteamDiscoveredGameStatus.AlreadyImported or SteamDiscoveredGameStatus.AlreadyImportedByAppId);

    [JsonIgnore]
    public int PreviouslyRemovedCount => Games.Count(static g => g.Status == SteamDiscoveredGameStatus.PreviouslyRemoved);

    [JsonIgnore]
    public int AccessibleLibraryCount => LibraryFolders.Count(static f => f.IsAccessible);

    [JsonIgnore]
    public int OfflineLibraryCount => LibraryFolders.Count(static f => !f.IsAccessible);
}

/// <summary>
/// Incremental import report produced by <see cref="IGameLibraryService.ImportSteamGamesAsync"/>.
/// </summary>
public sealed record SteamLibraryImportResult
{
    public IReadOnlyList<GameRecord> ImportedGames { get; init; } = [];
    public int AddedCount { get; init; }
    public int SkippedAlreadyImportedCount { get; init; }
    public int FailedCount { get; init; }
    public IReadOnlyList<string> FailedTitles { get; init; } = [];

    [JsonIgnore]
    public bool Succeeded => AddedCount > 0;
}
