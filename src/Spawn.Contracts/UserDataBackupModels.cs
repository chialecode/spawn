using System.Text.Json.Serialization;

namespace Spawn.Contracts;

/// <summary>
/// Canonical archive layout constants and path relocation token for SPAWN user-data backup packages.
/// </summary>
public static class UserDataBackupConstants
{
    public const int CurrentFormatVersion = 1;
    public const string ManifestEntryPath = "manifest.json";
    public const string DatabaseEntryPath = "db/spawn.db";
    public const string CustomToastWavEntryPath = "config/custom_toast.wav";
    public const string ChunksEntryPrefix = "vault/Chunks/";
    public const string PreTrainerSnapshotsEntryPrefix = "vault/Snapshots/PreTrainer/";
    public const string DataRootPlaceholder = "<SPAWN_DATA_ROOT>";
}

/// <summary>
/// Options controlling what optional user-data payloads are bundled into an exported backup package.
/// </summary>
public sealed record UserDataExportOptions
{
    /// <summary>
    /// When <see langword="true"/> (default), includes M3 pre-trainer save snapshots under
    /// <c>vault/Snapshots/PreTrainer/</c> if present.
    /// </summary>
    public bool IncludePreTrainerSnapshots { get; init; } = true;
}

/// <summary>
/// Options controlling how a verified backup package is imported into the active <c>&lt;DataRoot&gt;</c>.
/// </summary>
public sealed record UserDataImportOptions
{
    /// <summary>
    /// When <see langword="true"/> (default), generates a fresh <c>saves.machine_id</c> in the imported database
    /// so cross-PC restores do not collide with the source machine's cloud sync head pointer.
    /// </summary>
    public bool RegenerateMachineId { get; init; } = true;

    /// <summary>
    /// When <see langword="true"/> (default), restores <c>vault/Snapshots/PreTrainer/</c> files included in the package.
    /// </summary>
    public bool ImportPreTrainerSnapshots { get; init; } = true;
}

/// <summary>
/// Single file integrity entry recorded inside <c>manifest.json</c>.
/// </summary>
public sealed record UserDataBackupManifestEntry
{
    [JsonPropertyName("relativePath")]
    public required string RelativePath { get; init; }

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; init; }

    [JsonPropertyName("sha256")]
    public required string Sha256 { get; init; }
}

/// <summary>
/// Root <c>manifest.json</c> descriptor embedded in every SPAWN user-data backup archive.
/// </summary>
public sealed record UserDataBackupManifest
{
    [JsonPropertyName("formatVersion")]
    public int FormatVersion { get; init; } = UserDataBackupConstants.CurrentFormatVersion;

    [JsonPropertyName("appChannel")]
    public string AppChannel { get; init; } = string.Empty;

    [JsonPropertyName("appVersion")]
    public string AppVersion { get; init; } = string.Empty;

    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; init; }

    [JsonPropertyName("createdAtUtc")]
    public DateTimeOffset CreatedAtUtc { get; init; }

    [JsonPropertyName("excludedSecrets")]
    public bool ExcludedSecrets { get; init; } = true;

    [JsonPropertyName("excludedRegenerableCaches")]
    public bool ExcludedRegenerableCaches { get; init; } = true;

    [JsonPropertyName("gameCount")]
    public int GameCount { get; init; }

    [JsonPropertyName("saveSnapshotCount")]
    public int SaveSnapshotCount { get; init; }

    [JsonPropertyName("achievementUnlockCount")]
    public int AchievementUnlockCount { get; init; }

    [JsonPropertyName("files")]
    public IReadOnlyList<UserDataBackupManifestEntry> Files { get; init; } = [];
}

/// <summary>
/// Outcome of exporting an online-consistent SPAWN user-data backup archive.
/// </summary>
public sealed record UserDataExportResult
{
    public bool Succeeded { get; init; }
    public string? ArchivePath { get; init; }
    public long ArchiveSizeBytes { get; init; }
    public int IncludedFileCount { get; init; }
    public int SaveChunkCount { get; init; }
    public int PreTrainerSnapshotFileCount { get; init; }
    public bool IncludedCustomToastWav { get; init; }
    public int StrippedCacheSettingCount { get; init; }
    public int RewrittenDataRootPathCount { get; init; }
    public UserDataBackupManifest? Manifest { get; init; }
    public string Message { get; init; } = string.Empty;
    public string? TechnicalDetails { get; init; }
}

/// <summary>
/// Read-only inspection and integrity verification summary for a candidate user-data backup archive.
/// </summary>
public sealed record UserDataBackupInspectionResult
{
    public bool IsValid { get; init; }
    public bool IsSchemaCompatible { get; init; }
    public string ArchivePath { get; init; } = string.Empty;
    public long ArchiveSizeBytes { get; init; }
    public int FormatVersion { get; init; }
    public int SchemaVersion { get; init; }
    public int SupportedSchemaVersion { get; init; }
    public string AppChannel { get; init; } = string.Empty;
    public string AppVersion { get; init; } = string.Empty;
    public DateTimeOffset? CreatedAtUtc { get; init; }
    public int FileCount { get; init; }
    public long TotalUncompressedBytes { get; init; }
    public int GameCount { get; init; }
    public int SaveSnapshotCount { get; init; }
    public int AchievementUnlockCount { get; init; }
    public int SaveChunkCount { get; init; }
    public bool HasSaveChunks { get; init; }
    public bool HasCustomToastSound { get; init; }
    public bool HasPreTrainerSnapshots { get; init; }
    public int PreTrainerSnapshotFileCount { get; init; }
    public bool ExcludedSecrets { get; init; }
    public bool ExcludedRegenerableCaches { get; init; }
    public UserDataBackupManifest? Manifest { get; init; }
    public string Message { get; init; } = string.Empty;
    public string? TechnicalDetails { get; init; }
}

/// <summary>
/// Outcome of importing a verified SPAWN user-data backup archive into the active data directory.
/// </summary>
public sealed record UserDataImportResult
{
    public bool Succeeded { get; init; }
    public string? SourceArchivePath { get; init; }
    public string? PreImportBackupPath { get; init; }
    public bool RolledBack { get; init; }
    public int RestoredSaveChunkCount { get; init; }
    public int RestoredPreTrainerFileCount { get; init; }
    public bool RestoredCustomToastWav { get; init; }
    public int ExpandedDataRootPathCount { get; init; }
    public string? NewMachineId { get; init; }
    public bool LocalSecretsPreserved { get; init; } = true;
    public bool HasLocalSecrets { get; init; }
    public bool ShouldReenterMissingCredentials { get; init; }
    public bool RestartRecommended { get; init; }
    public string Message { get; init; } = string.Empty;
    public string? TechnicalDetails { get; init; }
}

/// <summary>
/// Runtime activity guard result preventing backup imports while a game, trainer, or save/cleanup task is active.
/// </summary>
public sealed record UserDataBackupBusyState(
    bool IsBusy,
    string? Reason = null,
    string? TechnicalReason = null);

/// <summary>
/// Online-consistent user-data export, read-only archive inspection, and rollback-safe import service.
/// </summary>
public interface IUserDataBackupService
{
    Task<UserDataExportResult> ExportBackupAsync(
        string destinationZipPath,
        UserDataExportOptions? options = null,
        CancellationToken ct = default);

    Task<UserDataBackupInspectionResult> InspectBackupAsync(
        string sourceZipPath,
        CancellationToken ct = default);

    Task<UserDataImportResult> ImportBackupAsync(
        string sourceZipPath,
        UserDataImportOptions? options = null,
        CancellationToken ct = default);
}
