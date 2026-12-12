using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Spawn.Contracts;
using Spawn.Core.Storage;

namespace Spawn.Core;

/// <summary>
/// Provides online-consistent user-data export, read-only integrity inspection, and rollback-safe import
/// for SPAWN's <c>&lt;DataRoot&gt;</c> without ever bundling or deleting local DPAPI secrets (<c>secrets/*.sec</c>).
/// </summary>
public sealed partial class UserDataBackupService : IUserDataBackupService
{
    private const int MaxArchiveEntries = 200_000;
    private const long MaxManifestBytes = 32L * 1024 * 1024;
    private const long MaxTotalUncompressedBytes = 8L * 1024 * 1024 * 1024;
    private const long MaxCompressedChunkBytes = CasChunkStore.MaxDecompressedChunkBytes + (1024L * 1024L);
    private const int IoCopyBufferSize = 81_920;

    private static readonly byte[] SqliteFileHeaderMagic = "SQLite format 3\0"u8.ToArray();
    private static readonly string[] AchievementIconColumnNames = ["unlocked_icon_path", "locked_gray_icon_path"];
    private static readonly string[] SqliteSidecarSuffixes = ["-wal", "-shm", "-journal"];

    private static readonly JsonSerializerOptions ManifestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    [GeneratedRegex("^vault/Chunks/([0-9a-f]{2})/([0-9a-f]{2})/([0-9a-f]{64})\\.zst$", RegexOptions.CultureInvariant)]
    private static partial Regex ChunkArchivePathRegex();

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex LowerHex64Regex();

    private readonly SpawnPaths _paths;
    private readonly SpawnDatabase _database;
    private readonly TimeProvider _timeProvider;
    private readonly Func<UserDataBackupBusyState>? _busyStateProvider;
    private readonly ILogger<UserDataBackupService>? _logger;

    public UserDataBackupService(
        SpawnPaths paths,
        SpawnDatabase database,
        TimeProvider? timeProvider = null,
        Func<UserDataBackupBusyState>? busyStateProvider = null,
        ILogger<UserDataBackupService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(database);
        _paths = paths;
        _database = database;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _busyStateProvider = busyStateProvider;
        _logger = logger;
    }

    // -------------------------------------------------------------------------
    // Export (Online-Consistent)
    // -------------------------------------------------------------------------

    public async Task<UserDataExportResult> ExportBackupAsync(
        string destinationZipPath,
        UserDataExportOptions? options = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(destinationZipPath))
        {
            return new UserDataExportResult
            {
                Succeeded = false,
                Message = "请先选择备份包的保存路径。",
                TechnicalDetails = "destinationZipPath is null or whitespace.",
            };
        }

        UserDataExportOptions effectiveOptions = options ?? new UserDataExportOptions();
        string fullDestPath;
        try
        {
            fullDestPath = Path.GetFullPath(destinationZipPath.Trim());
        }
        catch (Exception ex)
        {
            return new UserDataExportResult
            {
                Succeeded = false,
                Message = "所选保存路径无效，请重新选择导出位置。",
                TechnicalDetails = ex.Message,
            };
        }

        string? destDir = Path.GetDirectoryName(fullDestPath);
        if (string.IsNullOrWhiteSpace(destDir))
        {
            return new UserDataExportResult
            {
                Succeeded = false,
                Message = "所选保存路径缺少有效目录，请重新选择。",
                TechnicalDetails = $"No parent directory for '{fullDestPath}'.",
            };
        }

        string stagingRoot = Path.Combine(Path.GetTempPath(), $"spawn-backup-export-{Guid.NewGuid():N}");
        string? tempZipPath = null;

        try
        {
            Directory.CreateDirectory(stagingRoot);
            Directory.CreateDirectory(destDir);

            // Ensure schema exists and take an online-consistent snapshot without mutating live spawn.db.
            await _database.InitializeAsync(ct).ConfigureAwait(false);
            string stagedDbPath = Path.Combine(stagingRoot, "spawn.db");
            await _database.BackupOnlineToFileAsync(stagedDbPath, ct).ConfigureAwait(false);

            // Normalize ONLY the exported snapshot copy (strip cache:* and relocate <DataRoot> paths).
            ExportDbNormalizationSummary dbSummary = await NormalizeExportedDatabaseAsync(stagedDbPath, ct)
                .ConfigureAwait(false);

            // Collect strictly allowlisted payload files (NEVER secrets/**, NEVER regenerable caches/runtime state).
            var payloadFiles = new List<(string ArchivePath, string SourceFilePath, CompressionLevel Compression)>();
            payloadFiles.Add((UserDataBackupConstants.DatabaseEntryPath, stagedDbPath, CompressionLevel.Optimal));

            int saveChunkCount = 0;
            if (Directory.Exists(_paths.VaultChunksDirectory))
            {
                string chunksRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_paths.VaultChunksDirectory));
                foreach (string filePath in EnumerateSafeFiles(chunksRoot))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!filePath.EndsWith(".zst", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string relNative = Path.GetRelativePath(chunksRoot, filePath);
                    string archivePath = UserDataBackupConstants.ChunksEntryPrefix + NormalizeArchiveSlashes(relNative);
                    if (!TryValidateChunkArchivePath(archivePath, out _))
                    {
                        continue;
                    }

                    payloadFiles.Add((archivePath, filePath, CompressionLevel.NoCompression));
                    saveChunkCount++;
                }
            }

            bool includedCustomToastWav = false;
            string customToastPath = Path.Combine(_paths.ConfigDirectory, "custom_toast.wav");
            if (File.Exists(customToastPath) && !IsReparsePoint(customToastPath))
            {
                payloadFiles.Add((UserDataBackupConstants.CustomToastWavEntryPath, customToastPath, CompressionLevel.Optimal));
                includedCustomToastWav = true;
            }

            int preTrainerFileCount = 0;
            if (effectiveOptions.IncludePreTrainerSnapshots && Directory.Exists(_paths.PreTrainerSnapshotsDirectory))
            {
                string preTrainerRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_paths.PreTrainerSnapshotsDirectory));
                foreach (string filePath in EnumerateSafeFiles(preTrainerRoot))
                {
                    ct.ThrowIfCancellationRequested();
                    string relNative = Path.GetRelativePath(preTrainerRoot, filePath);
                    string archivePath = UserDataBackupConstants.PreTrainerSnapshotsEntryPrefix + NormalizeArchiveSlashes(relNative);
                    if (!TryValidateSafeArchivePath(archivePath, allowManifest: false, out string? normalizedPath, out _))
                    {
                        continue;
                    }

                    payloadFiles.Add((normalizedPath!, filePath, CompressionLevel.Optimal));
                    preTrainerFileCount++;
                }
            }

            payloadFiles.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.ArchivePath, b.ArchivePath));

            // Defense-in-depth guard: confirm zero forbidden/secrets entries before writing.
            foreach (var (archivePath, _, _) in payloadFiles)
            {
                string? pathErr = null;
                if (IsSecretsPath(archivePath)
                    || !TryValidateSafeArchivePath(archivePath, allowManifest: false, out _, out pathErr))
                {
                    throw new InvalidOperationException($"Refusing to bundle disallowed archive path '{archivePath}': {pathErr ?? "secrets path forbidden"}");
                }
            }

            tempZipPath = Path.Combine(destDir, $".{Path.GetFileName(fullDestPath)}.{Guid.NewGuid():N}.tmp");
            var manifestEntries = new List<UserDataBackupManifestEntry>(payloadFiles.Count);
            UserDataBackupManifest manifest;
            long finalZipSize;

            await using (var zipFs = new FileStream(
                tempZipPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: IoCopyBufferSize,
                FileOptions.Asynchronous))
            {
                using (var archive = new ZipArchive(zipFs, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
                {
                    foreach (var (archivePath, sourcePath, compression) in payloadFiles)
                    {
                        ct.ThrowIfCancellationRequested();
                        (long bytesWritten, string sha256) = await WriteFileToZipAndHashAsync(
                            archive,
                            archivePath,
                            sourcePath,
                            compression,
                            ct).ConfigureAwait(false);

                        manifestEntries.Add(new UserDataBackupManifestEntry
                        {
                            RelativePath = archivePath,
                            SizeBytes = bytesWritten,
                            Sha256 = sha256,
                        });
                    }

                    DateTimeOffset createdUtc = _timeProvider.GetUtcNow();
                    manifest = new UserDataBackupManifest
                    {
                        FormatVersion = UserDataBackupConstants.CurrentFormatVersion,
                        AppChannel = _paths.ChannelName,
                        AppVersion = SpawnBuildInfo.Version,
                        SchemaVersion = dbSummary.SchemaVersion,
                        CreatedAtUtc = createdUtc,
                        ExcludedSecrets = true,
                        ExcludedRegenerableCaches = true,
                        GameCount = dbSummary.GameCount,
                        SaveSnapshotCount = dbSummary.SaveSnapshotCount,
                        AchievementUnlockCount = dbSummary.AchievementUnlockCount,
                        Files = manifestEntries,
                    };

                    string manifestJson = JsonSerializer.Serialize(manifest, ManifestJsonOptions).Replace("\r\n", "\n") + "\n";
                    byte[] manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
                    ZipArchiveEntry manifestEntry = archive.CreateEntry(
                        UserDataBackupConstants.ManifestEntryPath,
                        CompressionLevel.Optimal);
                    await using Stream entryStream = manifestEntry.Open();
                    await entryStream.WriteAsync(manifestBytes, ct).ConfigureAwait(false);
                }

                await zipFs.FlushAsync(ct).ConfigureAwait(false);
                zipFs.Flush(flushToDisk: true);
                finalZipSize = zipFs.Length;
            }

            File.Move(tempZipPath, fullDestPath, overwrite: true);
            tempZipPath = null;

            if (_logger is not null && _logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Exported user data backup archive ({FileCount} files, {SizeBytes} bytes, schema v{SchemaVersion}).",
                    manifestEntries.Count,
                    finalZipSize,
                    manifest.SchemaVersion);
            }

            return new UserDataExportResult
            {
                Succeeded = true,
                ArchivePath = fullDestPath,
                ArchiveSizeBytes = finalZipSize,
                IncludedFileCount = manifestEntries.Count,
                SaveChunkCount = saveChunkCount,
                PreTrainerSnapshotFileCount = preTrainerFileCount,
                IncludedCustomToastWav = includedCustomToastWav,
                StrippedCacheSettingCount = dbSummary.StrippedCacheSettingCount,
                RewrittenDataRootPathCount = dbSummary.RewrittenDataRootPathCount,
                Manifest = manifest,
                Message = "备份包导出成功，已跳过本机密钥与可重新下载的缓存。",
                TechnicalDetails = string.Create(
                    CultureInfo.InvariantCulture,
                    $"format=v{manifest.FormatVersion}, schema=v{manifest.SchemaVersion}, files={manifestEntries.Count}, chunks={saveChunkCount}, preTrainerFiles={preTrainerFileCount}, strippedCacheRows={dbSummary.StrippedCacheSettingCount}, rewrittenPaths={dbSummary.RewrittenDataRootPathCount}, bytes={finalZipSize}"),
            };
        }
        catch (OperationCanceledException)
        {
            TryDeleteFileSilent(tempZipPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFileSilent(tempZipPath);
            _logger?.LogWarning(ex, "Failed to export user data backup package.");
            return new UserDataExportResult
            {
                Succeeded = false,
                ArchivePath = fullDestPath,
                Message = "导出备份包失败，请确认目标位置可写且磁盘空间充足。",
                TechnicalDetails = $"{ex.GetType().Name}: {ex.Message}",
            };
        }
        finally
        {
            TryDeleteDirectorySilent(stagingRoot);
        }
    }

    // -------------------------------------------------------------------------
    // Read-Only Inspection & Integrity Verification
    // -------------------------------------------------------------------------

    public async Task<UserDataBackupInspectionResult> InspectBackupAsync(
        string sourceZipPath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sourceZipPath))
        {
            return InvalidInspection(
                string.Empty,
                0,
                "请先选择要导入的备份包文件。",
                "sourceZipPath is null or whitespace.");
        }

        string fullSourcePath;
        try
        {
            fullSourcePath = Path.GetFullPath(sourceZipPath.Trim());
        }
        catch (Exception ex)
        {
            return InvalidInspection(
                sourceZipPath,
                0,
                "备份包路径无效。",
                ex.Message);
        }

        if (!File.Exists(fullSourcePath))
        {
            return InvalidInspection(
                fullSourcePath,
                0,
                "找不到指定的备份包文件。",
                $"File does not exist: '{fullSourcePath}'.");
        }

        long archiveSizeBytes = new FileInfo(fullSourcePath).Length;

        try
        {
            await using var zipFs = new FileStream(
                fullSourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: IoCopyBufferSize,
                FileOptions.Asynchronous);

            using var archive = new ZipArchive(zipFs, ZipArchiveMode.Read, leaveOpen: false, Encoding.UTF8);
            return await InspectOpenArchiveAsync(archive, fullSourcePath, archiveSizeBytes, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidDataException ex)
        {
            return InvalidInspection(
                fullSourcePath,
                archiveSizeBytes,
                "无法读取备份包，文件可能已损坏或不是有效的压缩包。",
                $"{ex.GetType().Name}: {ex.Message}");
        }
        catch (Exception ex)
        {
            return InvalidInspection(
                fullSourcePath,
                archiveSizeBytes,
                "检查备份包时出错，请确认文件完整且未被其他程序占用。",
                $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    // -------------------------------------------------------------------------
    // Rollback-Safe Import
    // -------------------------------------------------------------------------

    public async Task<UserDataImportResult> ImportBackupAsync(
        string sourceZipPath,
        UserDataImportOptions? options = null,
        CancellationToken ct = default)
    {
        UserDataImportOptions effectiveOptions = options ?? new UserDataImportOptions();

        // 1. Refuse import immediately if a game, trainer, save task, or cleanup operation is active.
        UserDataBackupBusyState? busy = CheckBusyState();
        if (busy is { IsBusy: true })
        {
            return new UserDataImportResult
            {
                Succeeded = false,
                SourceArchivePath = sourceZipPath,
                LocalSecretsPreserved = true,
                HasLocalSecrets = HasAnyLocalSecretFiles(),
                Message = string.IsNullOrWhiteSpace(busy.Reason)
                    ? "当前有游戏、修改器或存档任务正在运行，请先结束后再导入备份包。"
                    : busy.Reason!,
                TechnicalDetails = busy.TechnicalReason ?? "Active session/operation blocked backup import.",
            };
        }

        // 2. Full read-only inspection (zip-slip, secrets rejection, format, schema compatibility, SHA-256).
        UserDataBackupInspectionResult inspection = await InspectBackupAsync(sourceZipPath, ct).ConfigureAwait(false);
        if (!inspection.IsValid || !inspection.IsSchemaCompatible || inspection.Manifest is null)
        {
            return new UserDataImportResult
            {
                Succeeded = false,
                SourceArchivePath = inspection.ArchivePath,
                LocalSecretsPreserved = true,
                HasLocalSecrets = HasAnyLocalSecretFiles(),
                Message = inspection.Message,
                TechnicalDetails = inspection.TechnicalDetails,
            };
        }

        string fullSourcePath = inspection.ArchivePath;
        UserDataBackupManifest manifest = inspection.Manifest;
        string stagingRoot = Path.Combine(Path.GetTempPath(), $"spawn-backup-import-{Guid.NewGuid():N}");
        string payloadStageDir = Path.Combine(stagingRoot, "payload");
        string rollbackStageDir = Path.Combine(stagingRoot, "rollback");

        try
        {
            Directory.CreateDirectory(payloadStageDir);
            Directory.CreateDirectory(rollbackStageDir);

            // 3. Extract verified payload to temp staging while re-verifying SHA-256 (eliminating TOCTOU).
            var stagedChunks = new List<(string ChunkBlake3, string StagedFilePath)>();
            var stagedPreTrainerFiles = new List<(string RelativeNativePath, string StagedFilePath)>();
            string? stagedDbPath = null;
            string? stagedCustomToastPath = null;

            await using (var zipFs = new FileStream(
                fullSourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: IoCopyBufferSize,
                FileOptions.Asynchronous))
            using (var archive = new ZipArchive(zipFs, ZipArchiveMode.Read, leaveOpen: false, Encoding.UTF8))
            {
                // Re-validate archive entries against the manifest under the open handle.
                UserDataBackupInspectionResult recheck = await InspectOpenArchiveAsync(
                    archive,
                    fullSourcePath,
                    zipFs.Length,
                    ct).ConfigureAwait(false);
                if (!recheck.IsValid || !recheck.IsSchemaCompatible || recheck.Manifest is null)
                {
                    return new UserDataImportResult
                    {
                        Succeeded = false,
                        SourceArchivePath = fullSourcePath,
                        LocalSecretsPreserved = true,
                        HasLocalSecrets = HasAnyLocalSecretFiles(),
                        Message = recheck.Message,
                        TechnicalDetails = recheck.TechnicalDetails,
                    };
                }

                manifest = recheck.Manifest;
                var entryLookup = BuildNormalizedEntryLookup(archive);
                string stageRootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(payloadStageDir));

                foreach (UserDataBackupManifestEntry fileEntry in manifest.Files)
                {
                    ct.ThrowIfCancellationRequested();

                    if (!TryValidateSafeArchivePath(fileEntry.RelativePath, allowManifest: false, out string? normPath, out string? pathErr))
                    {
                        throw new InvalidDataException($"Rejected unsafe archive path '{fileEntry.RelativePath}': {pathErr}");
                    }

                    if (!entryLookup.TryGetValue(normPath!, out ZipArchiveEntry? zipEntry))
                    {
                        throw new InvalidDataException($"Archive entry '{normPath}' missing during extraction.");
                    }

                    string stagedTarget = Path.GetFullPath(Path.Combine(
                        stageRootFull,
                        normPath!.Replace('/', Path.DirectorySeparatorChar)));
                    if (!IsStrictlyInsideDirectory(stagedTarget, stageRootFull))
                    {
                        throw new InvalidDataException($"Path traversal blocked for '{normPath}'.");
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(stagedTarget)!);
                    (long writtenBytes, string actualSha256) = await ExtractZipEntryAndVerifySha256Async(
                        zipEntry,
                        stagedTarget,
                        fileEntry.SizeBytes,
                        ct).ConfigureAwait(false);

                    if (writtenBytes != fileEntry.SizeBytes
                        || !string.Equals(actualSha256, fileEntry.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            $"SHA-256 mismatch while extracting '{normPath}': expected {fileEntry.Sha256} ({fileEntry.SizeBytes} B), got {actualSha256} ({writtenBytes} B).");
                    }

                    if (string.Equals(normPath, UserDataBackupConstants.DatabaseEntryPath, StringComparison.Ordinal))
                    {
                        stagedDbPath = stagedTarget;
                    }
                    else if (string.Equals(normPath, UserDataBackupConstants.CustomToastWavEntryPath, StringComparison.Ordinal))
                    {
                        stagedCustomToastPath = stagedTarget;
                    }
                    else if (TryValidateChunkArchivePath(normPath!, out string? chunkHash))
                    {
                        // Enforce compressed chunk ceiling before buffering in memory, then verify Zstd bounds & BLAKE3.
                        long chunkOnDiskBytes = new FileInfo(stagedTarget).Length;
                        if (chunkOnDiskBytes > MaxCompressedChunkBytes)
                        {
                            throw new InvalidDataException(
                                $"Save chunk '{normPath}' compressed size ({chunkOnDiskBytes} bytes) exceeds limit ({MaxCompressedChunkBytes} bytes).");
                        }

                        byte[] compressedBytes = await File.ReadAllBytesAsync(stagedTarget, ct).ConfigureAwait(false);
                        byte[] rawBytes = CasChunkStore.DecompressBounded(
                            compressedBytes,
                            CasChunkStore.MaxDecompressedChunkBytes,
                            chunkHash!);
                        string actualBlake3 = CasChunkStore.ComputeBlake3Hex(rawBytes);
                        if (!string.Equals(actualBlake3, chunkHash, StringComparison.Ordinal))
                        {
                            throw new InvalidDataException(
                                $"Save chunk BLAKE3 verification failed for '{normPath}': expected {chunkHash}, got {actualBlake3}.");
                        }

                        stagedChunks.Add((chunkHash!, stagedTarget));
                    }
                    else if (normPath!.StartsWith(UserDataBackupConstants.PreTrainerSnapshotsEntryPrefix, StringComparison.Ordinal))
                    {
                        if (effectiveOptions.ImportPreTrainerSnapshots)
                        {
                            string relNative = normPath[UserDataBackupConstants.PreTrainerSnapshotsEntryPrefix.Length..]
                                .Replace('/', Path.DirectorySeparatorChar);
                            stagedPreTrainerFiles.Add((relNative, stagedTarget));
                        }
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(stagedDbPath) || !File.Exists(stagedDbPath))
            {
                return new UserDataImportResult
                {
                    Succeeded = false,
                    SourceArchivePath = fullSourcePath,
                    LocalSecretsPreserved = true,
                    HasLocalSecrets = HasAnyLocalSecretFiles(),
                    Message = "备份包缺少核心数据文件，无法导入。",
                    TechnicalDetails = "Missing required db/spawn.db entry.",
                };
            }

            // 4. Validate SQLite integrity, check actual DB schemaVersion, run forward migrations if older,
            //    expand <SPAWN_DATA_ROOT> tokens, and optionally regenerate saves.machine_id — ALL in staging!
            PreparedImportDatabaseSummary preparedDb = await PrepareStagedImportDatabaseAsync(
                stagedDbPath,
                manifest.SchemaVersion,
                effectiveOptions.RegenerateMachineId,
                ct).ConfigureAwait(false);

            // 5. Re-check idle guard and execute atomic swap + full rollback under SpawnDatabase exclusive write lock.
            _paths.EnsureDirectoriesExist();
            string backupTimestamp = _timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            string preImportBackupDir = Path.Combine(_paths.DbDirectory, "backups", $"pre-import-{backupTimestamp}");
            string preImportBackupDbPath = Path.Combine(preImportBackupDir, "spawn.db");

            UserDataImportResult? lockedOutcome = null;
            await _database.ExecuteWithExclusiveDatabaseLockAsync(async lockCt =>
            {
                UserDataBackupBusyState? busyUnderLock = CheckBusyState();
                if (busyUnderLock is { IsBusy: true })
                {
                    lockedOutcome = new UserDataImportResult
                    {
                        Succeeded = false,
                        SourceArchivePath = fullSourcePath,
                        LocalSecretsPreserved = true,
                        HasLocalSecrets = HasAnyLocalSecretFiles(),
                        Message = string.IsNullOrWhiteSpace(busyUnderLock.Reason)
                            ? "当前有游戏、修改器或存档任务正在运行，请先结束后再导入备份包。"
                            : busyUnderLock.Reason!,
                        TechnicalDetails = busyUnderLock.TechnicalReason ?? "Active session/operation blocked backup import under DB lock.",
                    };
                    return;
                }

                bool hadOriginalDb = File.Exists(_paths.DatabaseFilePath);
                string? actualPreImportBackupPath = null;
                if (hadOriginalDb)
                {
                    Directory.CreateDirectory(preImportBackupDir);
                    await _database.BackupOnlineToFileLockedAsync(preImportBackupDbPath, lockCt).ConfigureAwait(false);
                    actualPreImportBackupPath = preImportBackupDbPath;
                }

                // Track rollback state for live files touched during/after DB swap.
                bool dbMutated = false;
                bool customToastTouched = false;
                bool hadOriginalCustomToast = false;
                string liveCustomToastPath = Path.Combine(_paths.ConfigDirectory, "custom_toast.wav");
                string customToastRollbackCopy = Path.Combine(rollbackStageDir, "custom_toast.wav");

                var preTrainerOverwrittenBackups = new List<(string LivePath, string RollbackCopyPath)>();
                var preTrainerNewlyCreatedFiles = new List<string>();
                int restoredChunks = 0;
                int restoredPreTrainerFiles = 0;
                bool restoredCustomToast = false;

                try
                {
                    // Mark DB uninitialized BEFORE clearing pools and mutating live files so concurrent
                    // SpawnDatabase reads serialize on _writeLock instead of reopening WAL sidecars mid-swap.
                    _database.MarkUninitializedForReload();
                    SqliteConnection.ClearAllPools();
                    await ReplaceLiveDatabaseFileWithRetryAsync(
                        stagedDbPath,
                        _paths.DatabaseFilePath,
                        markDbMutated: () => dbMutated = true,
                        lockCt).ConfigureAwait(false);

                    // Verify live swapped database opens cleanly in WAL mode and passes quick_check.
                    await VerifyLiveDatabaseReadableAsync(_paths.DatabaseFilePath, lockCt).ConfigureAwait(false);

                    // Restore/merge CAS save chunks (never deleting unrelated local chunks).
                    foreach (var (chunkHash, stagedChunkPath) in stagedChunks)
                    {
                        lockCt.ThrowIfCancellationRequested();
                        string liveChunkPath = _paths.GetCasChunkPath(chunkHash, createParentDirectory: true);
                        CopyFileAtomically(stagedChunkPath, liveChunkPath);
                        restoredChunks++;
                    }

                    // Restore custom toast WAV when present in backup.
                    if (!string.IsNullOrWhiteSpace(stagedCustomToastPath) && File.Exists(stagedCustomToastPath))
                    {
                        Directory.CreateDirectory(_paths.ConfigDirectory);
                        if (File.Exists(liveCustomToastPath))
                        {
                            hadOriginalCustomToast = true;
                            File.Copy(liveCustomToastPath, customToastRollbackCopy, overwrite: true);
                        }

                        CopyFileAtomically(stagedCustomToastPath, liveCustomToastPath);
                        customToastTouched = true;
                        restoredCustomToast = true;
                    }

                    // Restore M3 pre-trainer snapshots when present and enabled.
                    if (stagedPreTrainerFiles.Count > 0)
                    {
                        string preTrainerLiveRoot = Path.TrimEndingDirectorySeparator(
                            Path.GetFullPath(_paths.PreTrainerSnapshotsDirectory));
                        Directory.CreateDirectory(preTrainerLiveRoot);
                        int rollbackIndex = 0;

                        foreach (var (relNative, stagedFile) in stagedPreTrainerFiles)
                        {
                            lockCt.ThrowIfCancellationRequested();
                            string liveTarget = Path.GetFullPath(Path.Combine(preTrainerLiveRoot, relNative));
                            if (!IsStrictlyInsideDirectory(liveTarget, preTrainerLiveRoot))
                            {
                                throw new InvalidDataException($"PreTrainer snapshot path escaped root: '{relNative}'.");
                            }

                            Directory.CreateDirectory(Path.GetDirectoryName(liveTarget)!);
                            bool existedBefore = File.Exists(liveTarget);
                            string? rbCopy = null;
                            if (existedBefore)
                            {
                                rbCopy = Path.Combine(rollbackStageDir, $"pt-{rollbackIndex++}.bak");
                                File.Copy(liveTarget, rbCopy, overwrite: true);
                            }

                            CopyFileAtomically(stagedFile, liveTarget);
                            if (existedBefore && rbCopy is not null)
                            {
                                preTrainerOverwrittenBackups.Add((liveTarget, rbCopy));
                            }
                            else
                            {
                                preTrainerNewlyCreatedFiles.Add(liveTarget);
                            }

                            restoredPreTrainerFiles++;
                        }
                    }

                    // Post-import local secret inspection (strictly read-only; NEVER touches secrets/*.sec).
                    bool hasLocalSecrets = HasAnyLocalSecretFiles();
                    bool shouldReenterCredentials = preparedDb.HasUnbackedCloudSyncCredentials || !hasLocalSecrets;

                    string userMessage = hasLocalSecrets
                        ? "备份包导入成功，原有数据已自动备份，本机已保存的密钥已保留。请重启 SPAWN 以完整生效。"
                        : "备份包导入成功，原有数据已自动备份。备份包不包含密钥和密码，如需使用相关功能请在设置中重新填写，并重启 SPAWN 以完整生效。";

                    if (_logger is not null && _logger.IsEnabled(LogLevel.Information))
                    {
                        _logger.LogInformation(
                            "Imported user data backup archive ({Chunks} chunks, {PreTrainerFiles} pre-trainer files, expandedPaths={ExpandedPaths}, newMachineId={HasNewMachineId}).",
                            restoredChunks,
                            restoredPreTrainerFiles,
                            preparedDb.ExpandedDataRootPathCount,
                            !string.IsNullOrWhiteSpace(preparedDb.NewMachineId));
                    }

                    lockedOutcome = new UserDataImportResult
                    {
                        Succeeded = true,
                        SourceArchivePath = fullSourcePath,
                        PreImportBackupPath = actualPreImportBackupPath,
                        RolledBack = false,
                        RestoredSaveChunkCount = restoredChunks,
                        RestoredPreTrainerFileCount = restoredPreTrainerFiles,
                        RestoredCustomToastWav = restoredCustomToast,
                        ExpandedDataRootPathCount = preparedDb.ExpandedDataRootPathCount,
                        NewMachineId = preparedDb.NewMachineId,
                        LocalSecretsPreserved = true,
                        HasLocalSecrets = hasLocalSecrets,
                        ShouldReenterMissingCredentials = shouldReenterCredentials,
                        RestartRecommended = true,
                        Message = userMessage,
                        TechnicalDetails = string.Create(
                            CultureInfo.InvariantCulture,
                            $"schema=v{manifest.SchemaVersion}->v{SpawnDatabase.CurrentSchemaVersion}, chunks={restoredChunks}, preTrainerFiles={restoredPreTrainerFiles}, customToastWav={restoredCustomToast}, expandedPaths={preparedDb.ExpandedDataRootPathCount}, newMachineId={preparedDb.NewMachineId ?? "unchanged"}, preImportBackup={actualPreImportBackupPath ?? "none"}"),
                    };
                }
                catch (Exception swapEx)
                {
                    _logger?.LogWarning(swapEx, "Backup import swap failed; executing full rollback.");
                    bool rolledBack = TryRollbackAfterSwapFailure(
                        dbMutated,
                        hadOriginalDb,
                        actualPreImportBackupPath,
                        customToastTouched,
                        hadOriginalCustomToast,
                        liveCustomToastPath,
                        customToastRollbackCopy,
                        preTrainerOverwrittenBackups,
                        preTrainerNewlyCreatedFiles);

                    if (swapEx is OperationCanceledException)
                    {
                        throw;
                    }

                    lockedOutcome = new UserDataImportResult
                    {
                        Succeeded = false,
                        SourceArchivePath = fullSourcePath,
                        PreImportBackupPath = actualPreImportBackupPath,
                        RolledBack = rolledBack,
                        LocalSecretsPreserved = true,
                        HasLocalSecrets = HasAnyLocalSecretFiles(),
                        RestartRecommended = false,
                        Message = rolledBack
                            ? "导入过程中写入文件失败，已自动恢复到导入前的原有数据。"
                            : "导入过程中写入文件失败，部分恢复未完全完成，请在数据目录备份文件夹中查看导入前自动备份。",
                        TechnicalDetails = $"{swapEx.GetType().Name}: {swapEx.Message}",
                    };
                }
            }, ct).ConfigureAwait(false);

            return lockedOutcome!;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidDataException ex)
        {
            return new UserDataImportResult
            {
                Succeeded = false,
                SourceArchivePath = fullSourcePath,
                LocalSecretsPreserved = true,
                HasLocalSecrets = HasAnyLocalSecretFiles(),
                Message = "备份包内容校验未通过，文件可能已损坏或被篡改，未对本机数据做任何修改。",
                TechnicalDetails = $"{ex.GetType().Name}: {ex.Message}",
            };
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "User data backup import failed during staging.");
            return new UserDataImportResult
            {
                Succeeded = false,
                SourceArchivePath = fullSourcePath,
                LocalSecretsPreserved = true,
                HasLocalSecrets = HasAnyLocalSecretFiles(),
                Message = "导入备份包失败，未对本机数据做任何修改。",
                TechnicalDetails = $"{ex.GetType().Name}: {ex.Message}",
            };
        }
        finally
        {
            TryDeleteDirectorySilent(stagingRoot);
        }
    }

    // -------------------------------------------------------------------------
    // Export DB Normalization & Summary
    // -------------------------------------------------------------------------

    private sealed record ExportDbNormalizationSummary(
        int SchemaVersion,
        int GameCount,
        int SaveSnapshotCount,
        int AchievementUnlockCount,
        int StrippedCacheSettingCount,
        int RewrittenDataRootPathCount);

    private async Task<ExportDbNormalizationSummary> NormalizeExportedDatabaseAsync(
        string stagedDbPath,
        CancellationToken ct)
    {
        string connStr = new SqliteConnectionStringBuilder
        {
            DataSource = stagedDbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 5,
        }.ToString();

        string dataRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_paths.DataRoot));
        string vaultRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_paths.VaultDirectory));
        bool vaultIsInsideDataRoot = IsSameOrDescendantDirectory(vaultRoot, dataRoot);

        await using var conn = new SqliteConnection(connStr);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await using (var pragmaCmd = conn.CreateCommand())
        {
            pragmaCmd.CommandText = """
                PRAGMA foreign_keys = ON;
                PRAGMA journal_mode = DELETE;
                """;
            await pragmaCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        int strippedCacheCount;
        int rewrittenPaths = 0;
        int schemaVersion;
        int gameCount;
        int saveSnapshotCount;
        int achievementUnlockCount;

        await using (var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            // 1. Delete transient cache:* settings on the exported copy ONLY.
            await using (var delCmd = conn.CreateCommand())
            {
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM app_settings WHERE lower(setting_key) LIKE 'cache:%';";
                strippedCacheCount = await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // 2. Rewrite <DataRoot>-prefixed paths to portable <SPAWN_DATA_ROOT> token.
            rewrittenPaths += await TransformTableColumnsAsync(
                conn,
                tx,
                "games",
                "game_id",
                ["cover_image_path", "icon_path", "hero_image_path"],
                raw => TryRewriteToDataRootToken(raw, dataRoot, vaultRoot, vaultIsInsideDataRoot, out string? next) ? next : null,
                ct).ConfigureAwait(false);

            rewrittenPaths += await TransformAchievementIconColumnsAsync(
                conn,
                tx,
                raw => TryRewriteToDataRootToken(raw, dataRoot, vaultRoot, vaultIsInsideDataRoot, out string? next) ? next : null,
                ct).ConfigureAwait(false);

            rewrittenPaths += await TransformAppSettingPathValuesAsync(
                conn,
                tx,
                [AppSettingKeys.OverlayCustomSoundPath, AppSettingKeys.TrainerCustomSandboxRoot],
                raw => TryRewriteToDataRootToken(raw, dataRoot, vaultRoot, vaultIsInsideDataRoot, out string? next) ? next : null,
                ct).ConfigureAwait(false);

            rewrittenPaths += await TransformTableColumnsAsync(
                conn,
                tx,
                "pre_trainer_snapshots",
                "snapshot_id",
                ["manifest_relative_path"],
                raw => TryRewriteToDataRootToken(raw, dataRoot, vaultRoot, vaultIsInsideDataRoot, out string? next) ? next : null,
                ct).ConfigureAwait(false);

            schemaVersion = await QueryScalarInt32Async(conn, tx, "SELECT COALESCE(MAX(version), 0) FROM schema_migrations;", ct)
                .ConfigureAwait(false);
            gameCount = await QueryTableCountIfExistsAsync(conn, tx, "games", null, ct).ConfigureAwait(false);
            saveSnapshotCount = await QueryTableCountIfExistsAsync(conn, tx, "save_snapshots", null, ct).ConfigureAwait(false);
            achievementUnlockCount = await QueryTableCountIfExistsAsync(
                conn,
                tx,
                "achievement_unlocks",
                "WHERE is_unlocked != 0",
                ct).ConfigureAwait(false);

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        await AssertSqliteIntegrityOkAsync(conn, ct).ConfigureAwait(false);
        await conn.CloseAsync().ConfigureAwait(false);
        DeleteSqliteSidecarsSilent(stagedDbPath);

        return new ExportDbNormalizationSummary(
            SchemaVersion: schemaVersion,
            GameCount: gameCount,
            SaveSnapshotCount: saveSnapshotCount,
            AchievementUnlockCount: achievementUnlockCount,
            StrippedCacheSettingCount: strippedCacheCount,
            RewrittenDataRootPathCount: rewrittenPaths);
    }

    // -------------------------------------------------------------------------
    // Import DB Validation, Migration & Path Expansion
    // -------------------------------------------------------------------------

    private sealed record PreparedImportDatabaseSummary(
        int ExpandedDataRootPathCount,
        string? NewMachineId,
        bool HasUnbackedCloudSyncCredentials);

    private async Task<PreparedImportDatabaseSummary> PrepareStagedImportDatabaseAsync(
        string stagedDbPath,
        int expectedManifestSchemaVersion,
        bool regenerateMachineId,
        CancellationToken ct)
    {
        // Verify SQLite magic header before opening with SQLite driver.
        byte[] header = new byte[SqliteFileHeaderMagic.Length];
        await using (var fs = new FileStream(stagedDbPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            int read = await fs.ReadAsync(header, ct).ConfigureAwait(false);
            if (read != SqliteFileHeaderMagic.Length || !header.AsSpan().SequenceEqual(SqliteFileHeaderMagic))
            {
                throw new InvalidDataException("Staged db/spawn.db does not have a valid SQLite 3 header.");
            }
        }

        string connStr = new SqliteConnectionStringBuilder
        {
            DataSource = stagedDbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 5,
        }.ToString();

        string dataRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_paths.DataRoot));
        string vaultRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_paths.VaultDirectory));
        bool vaultIsInsideDataRoot = IsSameOrDescendantDirectory(vaultRoot, dataRoot);

        int expandedPaths = 0;
        string? newMachineId = null;
        bool hasUnbackedCloudCreds = false;

        await using var conn = new SqliteConnection(connStr);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await AssertSqliteIntegrityOkAsync(conn, ct).ConfigureAwait(false);

        if (!await TableExistsAsync(conn, tx: null, "schema_migrations", ct).ConfigureAwait(false))
        {
            throw new InvalidDataException("Staged database is missing required schema_migrations table.");
        }

        int actualSchemaVersion = await QueryScalarInt32Async(
            conn,
            tx: null,
            "SELECT COALESCE(MAX(version), 0) FROM schema_migrations;",
            ct).ConfigureAwait(false);

        if (actualSchemaVersion < 1 || actualSchemaVersion > SpawnDatabase.CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"Staged database schema version {actualSchemaVersion} is unsupported (max {SpawnDatabase.CurrentSchemaVersion}).");
        }

        if (actualSchemaVersion != expectedManifestSchemaVersion)
        {
            throw new InvalidDataException(
                $"Database schema version ({actualSchemaVersion}) does not match manifest schemaVersion ({expectedManifestSchemaVersion}).");
        }

        // Apply idempotent forward migrations in staging if importing an older compatible backup (e.g. v4/v5 -> v6).
        await SpawnDatabase.ApplyMigrationsToConnectionAsync(conn, ct).ConfigureAwait(false);

        await using (var pragmaCmd = conn.CreateCommand())
        {
            pragmaCmd.CommandText = """
                PRAGMA foreign_keys = ON;
                PRAGMA journal_mode = DELETE;
                """;
            await pragmaCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            expandedPaths += await TransformTableColumnsAsync(
                conn,
                tx,
                "games",
                "game_id",
                ["cover_image_path", "icon_path", "hero_image_path"],
                raw => TryExpandDataRootToken(raw, dataRoot, vaultRoot, vaultIsInsideDataRoot, out string? next) ? next : null,
                ct).ConfigureAwait(false);

            expandedPaths += await TransformAchievementIconColumnsAsync(
                conn,
                tx,
                raw => TryExpandDataRootToken(raw, dataRoot, vaultRoot, vaultIsInsideDataRoot, out string? next) ? next : null,
                ct).ConfigureAwait(false);

            expandedPaths += await TransformAppSettingPathValuesAsync(
                conn,
                tx,
                [AppSettingKeys.OverlayCustomSoundPath, AppSettingKeys.TrainerCustomSandboxRoot],
                raw => TryExpandDataRootToken(raw, dataRoot, vaultRoot, vaultIsInsideDataRoot, out string? next) ? next : null,
                ct).ConfigureAwait(false);

            expandedPaths += await TransformTableColumnsAsync(
                conn,
                tx,
                "pre_trainer_snapshots",
                "snapshot_id",
                ["manifest_relative_path"],
                raw => TryExpandDataRootToken(raw, dataRoot, vaultRoot, vaultIsInsideDataRoot, out string? next) ? next : null,
                ct).ConfigureAwait(false);

            if (regenerateMachineId)
            {
                Span<byte> rand = stackalloc byte[8];
                RandomNumberGenerator.Fill(rand);
                newMachineId = $"pc-{Convert.ToHexStringLower(rand)}";
                string nowIso = _timeProvider.GetUtcNow().ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

                await using var machineCmd = conn.CreateCommand();
                machineCmd.Transaction = tx;
                machineCmd.CommandText = """
                    INSERT INTO app_settings (setting_key, setting_value, updated_at_utc)
                    VALUES ($key, $val, $now)
                    ON CONFLICT(setting_key) DO UPDATE SET
                        setting_value = excluded.setting_value,
                        updated_at_utc = excluded.updated_at_utc;
                    """;
                machineCmd.Parameters.AddWithValue("$key", AppSettingKeys.SaveMachineId);
                machineCmd.Parameters.AddWithValue("$val", newMachineId);
                machineCmd.Parameters.AddWithValue("$now", nowIso);
                await machineCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (await TableExistsAsync(conn, tx, "cloud_sync_endpoints", ct).ConfigureAwait(false))
            {
                await using var credCmd = conn.CreateCommand();
                credCmd.Transaction = tx;
                credCmd.CommandText = """
                    SELECT secret_credential_id
                    FROM cloud_sync_endpoints
                    WHERE secret_credential_id IS NOT NULL AND trim(secret_credential_id) != '';
                    """;
                await using var reader = await credCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    string credId = reader.GetString(0).Trim();
                    if (!LocalSecretFileExists(credId))
                    {
                        hasUnbackedCloudCreds = true;
                        break;
                    }
                }
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        await AssertSqliteIntegrityOkAsync(conn, ct).ConfigureAwait(false);
        await conn.CloseAsync().ConfigureAwait(false);
        DeleteSqliteSidecarsSilent(stagedDbPath);

        return new PreparedImportDatabaseSummary(
            ExpandedDataRootPathCount: expandedPaths,
            NewMachineId: newMachineId,
            HasUnbackedCloudSyncCredentials: hasUnbackedCloudCreds);
    }

    // -------------------------------------------------------------------------
    // Inspection Core
    // -------------------------------------------------------------------------

    private static async Task<UserDataBackupInspectionResult> InspectOpenArchiveAsync(
        ZipArchive archive,
        string fullSourcePath,
        long archiveSizeBytes,
        CancellationToken ct)
    {
        if (archive.Entries.Count == 0)
        {
            return InvalidInspection(
                fullSourcePath,
                archiveSizeBytes,
                "备份包内容为空，无法导入。",
                "Archive has 0 entries.");
        }

        if (archive.Entries.Count > MaxArchiveEntries)
        {
            return InvalidInspection(
                fullSourcePath,
                archiveSizeBytes,
                "备份包内文件数量超出安全上限，已拒绝读取。",
                $"Archive entry count {archive.Entries.Count} exceeds limit {MaxArchiveEntries}.");
        }

        var normalizedEntries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        ZipArchiveEntry? manifestZipEntry = null;

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();

            string rawName = entry.FullName;
            if (string.IsNullOrWhiteSpace(rawName))
            {
                return InvalidInspection(
                    fullSourcePath,
                    archiveSizeBytes,
                    "备份包包含非法条目名称，已拒绝。",
                    "Encountered empty zip entry name.");
            }

            // Explicit rejection of directory entries with unsafe names, slash-only roots, or secrets paths.
            bool isDirEntry = rawName.EndsWith('/') || rawName.EndsWith('\\');
            if (isDirEntry)
            {
                string trimmedDir = rawName.TrimEnd('/', '\\');
                if (string.IsNullOrEmpty(trimmedDir))
                {
                    return InvalidInspection(
                        fullSourcePath,
                        archiveSizeBytes,
                        "备份包包含不安全的目录路径，已拒绝导入。",
                        $"Unsafe slash-only directory entry '{rawName}'.");
                }

                if (IsUnsafeRawArchivePath(trimmedDir, out string? dirErr) || IsSecretsPath(NormalizeArchiveSlashes(trimmedDir)))
                {
                    return InvalidInspection(
                        fullSourcePath,
                        archiveSizeBytes,
                        "备份包包含不安全的目录路径，已拒绝导入。",
                        $"Unsafe directory entry '{rawName}': {dirErr ?? "secrets path forbidden"}");
                }

                continue;
            }

            if (IsSecretsPath(NormalizeArchiveSlashes(rawName)))
            {
                return InvalidInspection(
                    fullSourcePath,
                    archiveSizeBytes,
                    "备份包包含禁止导入的本机密钥文件，已拒绝导入。",
                    $"Forbidden secrets entry detected: '{rawName}'.");
            }

            if (!TryValidateSafeArchivePath(rawName, allowManifest: true, out string? normPath, out string? err))
            {
                return InvalidInspection(
                    fullSourcePath,
                    archiveSizeBytes,
                    "备份包包含不安全或不被允许的文件路径，已拒绝导入。",
                    $"Rejected entry '{rawName}': {err}");
            }

            if (!normalizedEntries.TryAdd(normPath!, entry))
            {
                return InvalidInspection(
                    fullSourcePath,
                    archiveSizeBytes,
                    "备份包存在重复的文件路径，已拒绝导入。",
                    $"Duplicate entry path '{normPath}'.");
            }

            if (string.Equals(normPath, UserDataBackupConstants.ManifestEntryPath, StringComparison.Ordinal))
            {
                manifestZipEntry = entry;
            }
        }

        if (manifestZipEntry is null)
        {
            return InvalidInspection(
                fullSourcePath,
                archiveSizeBytes,
                "这不是有效的 SPAWN 备份包（缺少清单文件）。",
                "Missing manifest.json at archive root.");
        }

        UserDataBackupManifest? manifest;
        try
        {
            byte[] manifestBytes = await ReadZipEntryBoundedAsync(manifestZipEntry, MaxManifestBytes, ct).ConfigureAwait(false);
            manifest = JsonSerializer.Deserialize<UserDataBackupManifest>(manifestBytes, ManifestJsonOptions);
        }
        catch (Exception ex)
        {
            return InvalidInspection(
                fullSourcePath,
                archiveSizeBytes,
                "备份包清单文件已损坏，无法读取。",
                $"Failed to parse manifest.json: {ex.Message}");
        }

        if (manifest is null)
        {
            return InvalidInspection(
                fullSourcePath,
                archiveSizeBytes,
                "备份包清单文件为空，无法导入。",
                "Deserialized manifest.json was null.");
        }

        if (manifest.FormatVersion != UserDataBackupConstants.CurrentFormatVersion)
        {
            return new UserDataBackupInspectionResult
            {
                IsValid = false,
                IsSchemaCompatible = false,
                ArchivePath = fullSourcePath,
                ArchiveSizeBytes = archiveSizeBytes,
                FormatVersion = manifest.FormatVersion,
                SchemaVersion = manifest.SchemaVersion,
                SupportedSchemaVersion = SpawnDatabase.CurrentSchemaVersion,
                AppChannel = manifest.AppChannel,
                AppVersion = manifest.AppVersion,
                CreatedAtUtc = manifest.CreatedAtUtc,
                Message = "此备份包格式不受当前版本的 SPAWN 支持，请更新 SPAWN 后重试。",
                TechnicalDetails = $"Unsupported backup formatVersion={manifest.FormatVersion}, expected={UserDataBackupConstants.CurrentFormatVersion}.",
            };
        }

        if (manifest.SchemaVersion < 1 || manifest.SchemaVersion > SpawnDatabase.CurrentSchemaVersion)
        {
            bool isFuture = manifest.SchemaVersion > SpawnDatabase.CurrentSchemaVersion;
            return new UserDataBackupInspectionResult
            {
                IsValid = false,
                IsSchemaCompatible = false,
                ArchivePath = fullSourcePath,
                ArchiveSizeBytes = archiveSizeBytes,
                FormatVersion = manifest.FormatVersion,
                SchemaVersion = manifest.SchemaVersion,
                SupportedSchemaVersion = SpawnDatabase.CurrentSchemaVersion,
                AppChannel = manifest.AppChannel,
                AppVersion = manifest.AppVersion,
                CreatedAtUtc = manifest.CreatedAtUtc,
                GameCount = manifest.GameCount,
                SaveSnapshotCount = manifest.SaveSnapshotCount,
                AchievementUnlockCount = manifest.AchievementUnlockCount,
                ExcludedSecrets = manifest.ExcludedSecrets,
                ExcludedRegenerableCaches = manifest.ExcludedRegenerableCaches,
                Manifest = manifest,
                Message = isFuture
                    ? "此备份包由更新版本的 SPAWN 导出，当前版本暂不支持导入，请先更新 SPAWN 后重试。"
                    : "备份包数据结构版本无效，无法导入。",
                TechnicalDetails = $"Incompatible schemaVersion={manifest.SchemaVersion}, supported<=v{SpawnDatabase.CurrentSchemaVersion}.",
            };
        }

        if (manifest.Files is null || manifest.Files.Count == 0)
        {
            return InvalidInspection(
                fullSourcePath,
                archiveSizeBytes,
                "备份包清单中没有任何数据文件，无法导入。",
                "manifest.files is empty.");
        }

        var declaredPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasDatabase = false;
        bool hasCustomToast = false;
        int saveChunkCount = 0;
        int preTrainerFileCount = 0;
        long totalUncompressed = 0;

        foreach (UserDataBackupManifestEntry fileEntry in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();

            if (fileEntry is null || string.IsNullOrWhiteSpace(fileEntry.RelativePath))
            {
                return InvalidInspection(
                    fullSourcePath,
                    archiveSizeBytes,
                    "备份包清单包含空白文件项，已拒绝导入。",
                    "Null or empty relativePath in manifest.files.");
            }

            if (IsSecretsPath(NormalizeArchiveSlashes(fileEntry.RelativePath)))
            {
                return InvalidInspection(
                    fullSourcePath,
                    archiveSizeBytes,
                    "备份包包含禁止导入的本机密钥文件，已拒绝导入。",
                    $"Forbidden secrets path in manifest.files: '{fileEntry.RelativePath}'.");
            }

            if (!TryValidateSafeArchivePath(fileEntry.RelativePath, allowManifest: false, out string? normPath, out string? err))
            {
                return InvalidInspection(
                    fullSourcePath,
                    archiveSizeBytes,
                    "备份包清单包含非法路径，已拒绝导入。",
                    $"Unsafe manifest path '{fileEntry.RelativePath}': {err}");
            }

            if (!string.Equals(normPath, fileEntry.RelativePath, StringComparison.Ordinal))
            {
                return InvalidInspection(
                    fullSourcePath,
                    archiveSizeBytes,
                    "备份包清单路径格式不规范，已拒绝导入。",
                    $"Non-canonical manifest relativePath '{fileEntry.RelativePath}' (expected '{normPath}').");
            }

            if (!declaredPaths.Add(normPath!))
            {
                return InvalidInspection(
                    fullSourcePath,
                    archiveSizeBytes,
                    "备份包清单包含重复文件项，已拒绝导入。",
                    $"Duplicate manifest entry '{normPath}'.");
            }

            if (fileEntry.SizeBytes < 0 || !LowerHex64Regex().IsMatch(fileEntry.Sha256 ?? string.Empty))
            {
                return InvalidInspection(
                    fullSourcePath,
                    archiveSizeBytes,
                    "备份包清单校验信息不合法，已拒绝导入。",
                    $"Invalid sizeBytes or sha256 for '{normPath}'.");
            }

            if (fileEntry.SizeBytes > MaxTotalUncompressedBytes - totalUncompressed)
            {
                return InvalidInspection(
                    fullSourcePath,
                    archiveSizeBytes,
                    "备份包解压后体积超出安全上限，已拒绝导入。",
                    $"Declared uncompressed size for '{normPath}' ({fileEntry.SizeBytes} B, cumulative {totalUncompressed} B) exceeds cap {MaxTotalUncompressedBytes}.");
            }

            totalUncompressed += fileEntry.SizeBytes;

            if (normPath!.StartsWith(UserDataBackupConstants.ChunksEntryPrefix, StringComparison.Ordinal)
                && fileEntry.SizeBytes > MaxCompressedChunkBytes)
            {
                return InvalidInspection(
                    fullSourcePath,
                    archiveSizeBytes,
                    "备份包内单个存档数据块体积超出安全上限，已拒绝导入。",
                    $"Declared compressed CAS chunk size for '{normPath}' ({fileEntry.SizeBytes} B) exceeds cap {MaxCompressedChunkBytes}.");
            }

            if (!normalizedEntries.TryGetValue(normPath!, out ZipArchiveEntry? zipEntry))
            {
                return InvalidInspection(
                    fullSourcePath,
                    archiveSizeBytes,
                    "备份包缺少清单中记录的文件，文件可能不完整。",
                    $"Manifest entry '{normPath}' missing from zip archive.");
            }

            (bool hashOk, long actualSize, string actualSha256) = await VerifyZipEntrySha256Async(
                zipEntry,
                fileEntry.SizeBytes,
                fileEntry.Sha256!,
                ct).ConfigureAwait(false);
            if (!hashOk)
            {
                return InvalidInspection(
                    fullSourcePath,
                    archiveSizeBytes,
                    "备份包文件校验未通过，文件可能已损坏或被篡改。",
                    $"Integrity mismatch for '{normPath}': expected {fileEntry.Sha256} ({fileEntry.SizeBytes} B), got {actualSha256} ({actualSize} B).");
            }

            if (string.Equals(normPath, UserDataBackupConstants.DatabaseEntryPath, StringComparison.Ordinal))
            {
                hasDatabase = true;
            }
            else if (string.Equals(normPath, UserDataBackupConstants.CustomToastWavEntryPath, StringComparison.Ordinal))
            {
                hasCustomToast = true;
            }
            else if (normPath!.StartsWith(UserDataBackupConstants.ChunksEntryPrefix, StringComparison.Ordinal))
            {
                saveChunkCount++;
            }
            else if (normPath.StartsWith(UserDataBackupConstants.PreTrainerSnapshotsEntryPrefix, StringComparison.Ordinal))
            {
                preTrainerFileCount++;
            }
        }

        if (!hasDatabase)
        {
            return InvalidInspection(
                fullSourcePath,
                archiveSizeBytes,
                "备份包缺少核心数据文件，无法导入。",
                "manifest.files does not include required db/spawn.db.");
        }

        // Ensure archive contains NO unverified unlisted payload entries.
        foreach (string archiveKey in normalizedEntries.Keys)
        {
            if (string.Equals(archiveKey, UserDataBackupConstants.ManifestEntryPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!declaredPaths.Contains(archiveKey))
            {
                return InvalidInspection(
                    fullSourcePath,
                    archiveSizeBytes,
                    "备份包包含清单外的未知文件，已拒绝导入。",
                    $"Unlisted payload entry in archive: '{archiveKey}'.");
            }
        }

        return new UserDataBackupInspectionResult
        {
            IsValid = true,
            IsSchemaCompatible = true,
            ArchivePath = fullSourcePath,
            ArchiveSizeBytes = archiveSizeBytes,
            FormatVersion = manifest.FormatVersion,
            SchemaVersion = manifest.SchemaVersion,
            SupportedSchemaVersion = SpawnDatabase.CurrentSchemaVersion,
            AppChannel = manifest.AppChannel,
            AppVersion = manifest.AppVersion,
            CreatedAtUtc = manifest.CreatedAtUtc,
            FileCount = manifest.Files.Count,
            TotalUncompressedBytes = totalUncompressed,
            GameCount = manifest.GameCount,
            SaveSnapshotCount = manifest.SaveSnapshotCount,
            AchievementUnlockCount = manifest.AchievementUnlockCount,
            SaveChunkCount = saveChunkCount,
            HasSaveChunks = saveChunkCount > 0,
            HasCustomToastSound = hasCustomToast,
            HasPreTrainerSnapshots = preTrainerFileCount > 0,
            PreTrainerSnapshotFileCount = preTrainerFileCount,
            ExcludedSecrets = manifest.ExcludedSecrets,
            ExcludedRegenerableCaches = manifest.ExcludedRegenerableCaches,
            Manifest = manifest,
            Message = "备份包校验通过，可以导入。",
            TechnicalDetails = string.Create(
                CultureInfo.InvariantCulture,
                $"format=v{manifest.FormatVersion}, schema=v{manifest.SchemaVersion}, channel={manifest.AppChannel}, files={manifest.Files.Count}, chunks={saveChunkCount}, preTrainerFiles={preTrainerFileCount}, rawBytes={totalUncompressed}"),
        };
    }

    // -------------------------------------------------------------------------
    // Path Token Rewrite & Expansion Helpers
    // -------------------------------------------------------------------------

    internal static bool TryRewriteToDataRootToken(
        string? rawValue,
        string normalizedDataRoot,
        string normalizedVaultRoot,
        bool vaultIsInsideDataRoot,
        out string? rewritten)
    {
        rewritten = null;
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return false;
        }

        string trimmed = rawValue.Trim();
        if (trimmed.StartsWith(UserDataBackupConstants.DataRootPlaceholder, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string canonicalValue = trimmed.Replace('/', '\\');
        string canonicalDataRoot = normalizedDataRoot.Replace('/', '\\').TrimEnd('\\');
        if (TryMatchPrefixWithBoundary(canonicalValue, canonicalDataRoot, out string? suffix))
        {
            rewritten = string.IsNullOrEmpty(suffix)
                ? UserDataBackupConstants.DataRootPlaceholder
                : UserDataBackupConstants.DataRootPlaceholder + "\\" + suffix;
            return true;
        }

        if (!vaultIsInsideDataRoot)
        {
            string canonicalVaultRoot = normalizedVaultRoot.Replace('/', '\\').TrimEnd('\\');
            if (TryMatchPrefixWithBoundary(canonicalValue, canonicalVaultRoot, out string? vaultSuffix))
            {
                rewritten = string.IsNullOrEmpty(vaultSuffix)
                    ? UserDataBackupConstants.DataRootPlaceholder + "\\vault"
                    : UserDataBackupConstants.DataRootPlaceholder + "\\vault\\" + vaultSuffix;
                return true;
            }
        }

        return false;
    }

    internal static bool TryExpandDataRootToken(
        string? rawValue,
        string normalizedDataRoot,
        string normalizedVaultRoot,
        bool vaultIsInsideDataRoot,
        out string? expanded)
    {
        expanded = null;
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return false;
        }

        string trimmed = rawValue.Trim();
        if (!trimmed.StartsWith(UserDataBackupConstants.DataRootPlaceholder, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string tail = trimmed[UserDataBackupConstants.DataRootPlaceholder.Length..];
        if (tail.Length == 0)
        {
            expanded = normalizedDataRoot;
            return true;
        }

        if (tail[0] != '\\' && tail[0] != '/')
        {
            return false;
        }

        string normalizedTail = tail.TrimStart('\\', '/').Replace('/', Path.DirectorySeparatorChar);
        if (normalizedTail.Contains(':') || Path.IsPathRooted(normalizedTail))
        {
            throw new InvalidDataException($"Disallowed rooted or drive-qualified path inside {UserDataBackupConstants.DataRootPlaceholder} token: '{rawValue}'.");
        }

        foreach (string segment in normalizedTail.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "." || segment == "..")
            {
                throw new InvalidDataException($"Disallowed path traversal inside {UserDataBackupConstants.DataRootPlaceholder} token: '{rawValue}'.");
            }
        }

        if (!vaultIsInsideDataRoot)
        {
            if (string.Equals(normalizedTail, "vault", StringComparison.OrdinalIgnoreCase))
            {
                expanded = normalizedVaultRoot;
                return true;
            }

            if (normalizedTail.StartsWith("vault" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                string vaultSubPath = normalizedTail[("vault" + Path.DirectorySeparatorChar).Length..];
                expanded = Path.Combine(normalizedVaultRoot, vaultSubPath);
                return true;
            }
        }

        expanded = string.IsNullOrEmpty(normalizedTail)
            ? normalizedDataRoot
            : Path.Combine(normalizedDataRoot, normalizedTail);
        return true;
    }

    private static bool TryMatchPrefixWithBoundary(string candidate, string prefixNoTrailingSlash, out string? relativeSuffix)
    {
        relativeSuffix = null;
        if (string.IsNullOrEmpty(prefixNoTrailingSlash))
        {
            return false;
        }

        if (string.Equals(candidate, prefixNoTrailingSlash, StringComparison.OrdinalIgnoreCase))
        {
            relativeSuffix = string.Empty;
            return true;
        }

        if (candidate.Length > prefixNoTrailingSlash.Length
            && candidate.StartsWith(prefixNoTrailingSlash, StringComparison.OrdinalIgnoreCase)
            && candidate[prefixNoTrailingSlash.Length] == '\\')
        {
            relativeSuffix = candidate[(prefixNoTrailingSlash.Length + 1)..].TrimStart('\\');
            return true;
        }

        return false;
    }

    // -------------------------------------------------------------------------
    // SQLite Column Rewrite Helpers
    // -------------------------------------------------------------------------

    private static async Task<int> TransformTableColumnsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string tableName,
        string keyColumn,
        string[] valueColumns,
        Func<string?, string?> transform,
        CancellationToken ct)
    {
        if (!await TableExistsAsync(conn, tx, tableName, ct).ConfigureAwait(false))
        {
            return 0;
        }

        var existingCols = await GetTableColumnsAsync(conn, tx, tableName, ct).ConfigureAwait(false);
        if (!existingCols.Contains(keyColumn))
        {
            return 0;
        }

        string[] activeCols = valueColumns.Where(existingCols.Contains).ToArray();
        if (activeCols.Length == 0)
        {
            return 0;
        }

        var updates = new List<(string RowKey, string Column, string NewValue)>();
        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = $"SELECT {keyColumn}, {string.Join(", ", activeCols)} FROM {tableName};";
            await using var reader = await selectCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (reader.IsDBNull(0))
                {
                    continue;
                }

                string key = reader.GetString(0);
                for (int i = 0; i < activeCols.Length; i++)
                {
                    if (reader.IsDBNull(i + 1))
                    {
                        continue;
                    }

                    string raw = reader.GetString(i + 1);
                    string? next = transform(raw);
                    if (next is not null && !string.Equals(next, raw, StringComparison.Ordinal))
                    {
                        updates.Add((key, activeCols[i], next));
                    }
                }
            }
        }

        foreach (var (rowKey, col, newValue) in updates)
        {
            await using var updCmd = conn.CreateCommand();
            updCmd.Transaction = tx;
            updCmd.CommandText = $"UPDATE {tableName} SET {col} = $val WHERE {keyColumn} = $key;";
            updCmd.Parameters.AddWithValue("$val", newValue);
            updCmd.Parameters.AddWithValue("$key", rowKey);
            await updCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return updates.Count;
    }

    private static async Task<int> TransformAchievementIconColumnsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Func<string?, string?> transform,
        CancellationToken ct)
    {
        if (!await TableExistsAsync(conn, tx, "achievement_definitions", ct).ConfigureAwait(false))
        {
            return 0;
        }

        var cols = await GetTableColumnsAsync(conn, tx, "achievement_definitions", ct).ConfigureAwait(false);
        if (!cols.Contains("game_id") || !cols.Contains("api_name"))
        {
            return 0;
        }

        string[] iconCols = AchievementIconColumnNames.Where(cols.Contains).ToArray();
        if (iconCols.Length == 0)
        {
            return 0;
        }

        var updates = new List<(string GameId, string ApiName, string Column, string NewValue)>();
        await using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = $"SELECT game_id, api_name, {string.Join(", ", iconCols)} FROM achievement_definitions;";
            await using var reader = await selectCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                string gameId = reader.GetString(0);
                string apiName = reader.GetString(1);
                for (int i = 0; i < iconCols.Length; i++)
                {
                    if (reader.IsDBNull(i + 2))
                    {
                        continue;
                    }

                    string raw = reader.GetString(i + 2);
                    string? next = transform(raw);
                    if (next is not null && !string.Equals(next, raw, StringComparison.Ordinal))
                    {
                        updates.Add((gameId, apiName, iconCols[i], next));
                    }
                }
            }
        }

        foreach (var (gameId, apiName, col, newValue) in updates)
        {
            await using var updCmd = conn.CreateCommand();
            updCmd.Transaction = tx;
            updCmd.CommandText = $"UPDATE achievement_definitions SET {col} = $val WHERE game_id = $gid AND api_name = $api;";
            updCmd.Parameters.AddWithValue("$val", newValue);
            updCmd.Parameters.AddWithValue("$gid", gameId);
            updCmd.Parameters.AddWithValue("$api", apiName);
            await updCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return updates.Count;
    }

    private static async Task<int> TransformAppSettingPathValuesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string[] settingKeys,
        Func<string?, string?> transform,
        CancellationToken ct)
    {
        if (!await TableExistsAsync(conn, tx, "app_settings", ct).ConfigureAwait(false))
        {
            return 0;
        }

        int count = 0;
        foreach (string key in settingKeys)
        {
            string? raw = null;
            await using (var selCmd = conn.CreateCommand())
            {
                selCmd.Transaction = tx;
                selCmd.CommandText = "SELECT setting_value FROM app_settings WHERE setting_key = $key LIMIT 1;";
                selCmd.Parameters.AddWithValue("$key", key);
                object? scalar = await selCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                raw = scalar is string s ? s : null;
            }

            if (raw is null)
            {
                continue;
            }

            string? next = transform(raw);
            if (next is null || string.Equals(next, raw, StringComparison.Ordinal))
            {
                continue;
            }

            await using var updCmd = conn.CreateCommand();
            updCmd.Transaction = tx;
            updCmd.CommandText = "UPDATE app_settings SET setting_value = $val WHERE setting_key = $key;";
            updCmd.Parameters.AddWithValue("$val", next);
            updCmd.Parameters.AddWithValue("$key", key);
            count += await updCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return count;
    }

    private static async Task<bool> TableExistsAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string tableName,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
        cmd.Parameters.AddWithValue("$name", tableName);
        object? scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return scalar is not null && scalar != DBNull.Value;
    }

    private static async Task<HashSet<string>> GetTableColumnsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string tableName,
        CancellationToken ct)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        int nameOrd = reader.GetOrdinal("name");
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            cols.Add(reader.GetString(nameOrd));
        }

        return cols;
    }

    private static async Task<int> QueryScalarInt32Async(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string sql,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        object? scalar = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return scalar is long l ? (int)l : Convert.ToInt32(scalar ?? 0, CultureInfo.InvariantCulture);
    }

    private static async Task<int> QueryTableCountIfExistsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string tableName,
        string? whereClause,
        CancellationToken ct)
    {
        if (!await TableExistsAsync(conn, tx, tableName, ct).ConfigureAwait(false))
        {
            return 0;
        }

        string sql = string.IsNullOrWhiteSpace(whereClause)
            ? $"SELECT COUNT(*) FROM {tableName};"
            : $"SELECT COUNT(*) FROM {tableName} {whereClause};";
        return await QueryScalarInt32Async(conn, tx, sql, ct).ConfigureAwait(false);
    }

    private static async Task AssertSqliteIntegrityOkAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA integrity_check(1);";
        string? result = (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))?.ToString();
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"SQLite integrity_check failed: '{result ?? "null"}'.");
        }
    }

    private static async Task VerifyLiveDatabaseReadableAsync(string liveDbPath, CancellationToken ct)
    {
        string connStr = new SqliteConnectionStringBuilder
        {
            DataSource = liveDbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 5,
        }.ToString();

        await using var conn = new SqliteConnection(connStr);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using (var journalCmd = conn.CreateCommand())
        {
            journalCmd.CommandText = "PRAGMA journal_mode = WAL;";
            await journalCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var checkCmd = conn.CreateCommand())
        {
            checkCmd.CommandText = "PRAGMA quick_check(1);";
            string? checkResult = (await checkCmd.ExecuteScalarAsync(ct).ConfigureAwait(false))?.ToString();
            if (!string.Equals(checkResult, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Post-swap SQLite quick_check failed: '{checkResult ?? "null"}'.");
            }
        }

        await conn.CloseAsync().ConfigureAwait(false);
    }

    // -------------------------------------------------------------------------
    // Archive Path Validation, Hashing & Atomic File Helpers
    // -------------------------------------------------------------------------

    private static bool TryValidateSafeArchivePath(
        string rawPath,
        bool allowManifest,
        out string? normalizedPath,
        out string? error)
    {
        normalizedPath = null;
        error = null;

        if (IsUnsafeRawArchivePath(rawPath, out error))
        {
            return false;
        }

        string normalized = NormalizeArchiveSlashes(rawPath);
        if (IsSecretsPath(normalized))
        {
            error = "Secrets directory is strictly excluded from backup archives.";
            return false;
        }

        if (allowManifest && string.Equals(normalized, UserDataBackupConstants.ManifestEntryPath, StringComparison.Ordinal))
        {
            normalizedPath = normalized;
            return true;
        }

        if (string.Equals(normalized, UserDataBackupConstants.DatabaseEntryPath, StringComparison.Ordinal)
            || string.Equals(normalized, UserDataBackupConstants.CustomToastWavEntryPath, StringComparison.Ordinal))
        {
            normalizedPath = normalized;
            return true;
        }

        if (normalized.StartsWith(UserDataBackupConstants.ChunksEntryPrefix, StringComparison.Ordinal))
        {
            if (!TryValidateChunkArchivePath(normalized, out _))
            {
                error = $"Invalid CAS chunk entry path '{normalized}'.";
                return false;
            }

            normalizedPath = normalized;
            return true;
        }

        if (normalized.StartsWith(UserDataBackupConstants.PreTrainerSnapshotsEntryPrefix, StringComparison.Ordinal))
        {
            string sub = normalized[UserDataBackupConstants.PreTrainerSnapshotsEntryPrefix.Length..];
            if (string.IsNullOrWhiteSpace(sub))
            {
                error = "Empty pre-trainer snapshot relative path.";
                return false;
            }

            normalizedPath = normalized;
            return true;
        }

        error = $"Path '{normalized}' is outside the allowed backup payload layout.";
        return false;
    }

    private static bool IsUnsafeRawArchivePath(string rawPath, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "Empty path.";
            return true;
        }

        if (rawPath.Contains('\0', StringComparison.Ordinal))
        {
            error = "Path contains NUL character.";
            return true;
        }

        if (rawPath.StartsWith('/') || rawPath.StartsWith('\\') || rawPath.EndsWith('/') || rawPath.EndsWith('\\'))
        {
            error = "Path must be a relative file path without leading or trailing separators.";
            return true;
        }

        if (rawPath.Contains(':') || Path.IsPathRooted(rawPath))
        {
            error = "Rooted paths, drive prefixes, and alternate data streams are forbidden.";
            return true;
        }

        string[] segments = rawPath.Split(['/', '\\']);
        foreach (string seg in segments)
        {
            if (string.IsNullOrEmpty(seg) || seg == "." || seg == "..")
            {
                error = "Path contains empty or traversal segment ('.' / '..').";
                return true;
            }
        }

        // Virtual root canonicalization verification (guards against Windows reserved/device path tricks).
        string virtualRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "spawn-vroot")));
        string resolved = Path.GetFullPath(Path.Combine(virtualRoot, string.Join(Path.DirectorySeparatorChar, segments)));
        if (!IsStrictlyInsideDirectory(resolved, virtualRoot))
        {
            error = "Resolved path escapes virtual archive root.";
            return true;
        }

        return false;
    }

    private static bool TryValidateChunkArchivePath(string normalizedPath, out string? chunkBlake3)
    {
        chunkBlake3 = null;
        Match m = ChunkArchivePathRegex().Match(normalizedPath);
        if (!m.Success)
        {
            return false;
        }

        string shard1 = m.Groups[1].Value;
        string shard2 = m.Groups[2].Value;
        string hash = m.Groups[3].Value;
        if (!string.Equals(hash[..2], shard1, StringComparison.Ordinal)
            || !string.Equals(hash[2..4], shard2, StringComparison.Ordinal))
        {
            return false;
        }

        chunkBlake3 = hash;
        return true;
    }

    private static bool IsSecretsPath(string normalizedForwardSlashPath) =>
        string.Equals(normalizedForwardSlashPath, "secrets", StringComparison.OrdinalIgnoreCase)
        || normalizedForwardSlashPath.StartsWith("secrets/", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeArchiveSlashes(string raw) =>
        raw.Replace('\\', '/');

    private static Dictionary<string, ZipArchiveEntry> BuildNormalizedEntryLookup(ZipArchive archive)
    {
        var map = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                continue;
            }

            string normalized = NormalizeArchiveSlashes(entry.FullName);
            map[normalized] = entry;
        }

        return map;
    }

    private static IEnumerable<string> EnumerateSafeFiles(string rootDirectory)
    {
        var stack = new Stack<string>();
        stack.Push(rootDirectory);

        while (stack.Count > 0)
        {
            string currentDir = stack.Pop();
            if (IsReparsePoint(currentDir))
            {
                continue;
            }

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(currentDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string subDir in subDirs)
            {
                string dirName = Path.GetFileName(subDir);
                if (string.Equals(dirName, ".staging", StringComparison.OrdinalIgnoreCase)
                    || dirName.EndsWith(".staging", StringComparison.OrdinalIgnoreCase)
                    || IsReparsePoint(subDir))
                {
                    continue;
                }

                stack.Push(subDir);
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(currentDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string file in files)
            {
                string fileName = Path.GetFileName(file);
                if (fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                    || IsReparsePoint(file))
                {
                    continue;
                }

                yield return file;
            }
        }
    }

    private static async Task<(long BytesWritten, string Sha256Hex)> WriteFileToZipAndHashAsync(
        ZipArchive archive,
        string archiveEntryPath,
        string sourceFilePath,
        CompressionLevel compressionLevel,
        CancellationToken ct)
    {
        ZipArchiveEntry entry = archive.CreateEntry(archiveEntryPath, compressionLevel);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[IoCopyBufferSize];
        long total = 0;

        await using var sourceStream = new FileStream(
            sourceFilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: IoCopyBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using Stream destStream = entry.Open();

        while (true)
        {
            int read = await sourceStream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            hasher.AppendData(buffer, 0, read);
            await destStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            total += read;
        }

        string sha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
        return (total, sha256);
    }

    private static async Task<byte[]> ReadZipEntryBoundedAsync(
        ZipArchiveEntry entry,
        long maxBytes,
        CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await using Stream stream = entry.Open();
        byte[] buffer = new byte[16 * 1024];
        long total = 0;
        while (true)
        {
            int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException($"Entry '{entry.FullName}' exceeds maximum allowed size ({maxBytes} bytes).");
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    private static async Task<(bool Ok, long ActualSize, string ActualSha256)> VerifyZipEntrySha256Async(
        ZipArchiveEntry entry,
        long expectedSize,
        string expectedSha256,
        CancellationToken ct)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[IoCopyBufferSize];
        long total = 0;

        await using Stream stream = entry.Open();
        while (true)
        {
            int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            total += read;
            if (total > expectedSize)
            {
                return (false, total, "size-exceeded");
            }

            hasher.AppendData(buffer, 0, read);
        }

        string actualSha = Convert.ToHexStringLower(hasher.GetHashAndReset());
        bool ok = total == expectedSize && string.Equals(actualSha, expectedSha256, StringComparison.OrdinalIgnoreCase);
        return (ok, total, actualSha);
    }

    private static async Task<(long WrittenBytes, string Sha256Hex)> ExtractZipEntryAndVerifySha256Async(
        ZipArchiveEntry entry,
        string destinationFilePath,
        long expectedSize,
        CancellationToken ct)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[IoCopyBufferSize];
        long total = 0;

        await using Stream src = entry.Open();
        await using var dst = new FileStream(
            destinationFilePath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: IoCopyBufferSize,
            FileOptions.Asynchronous);

        while (true)
        {
            int read = await src.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            total += read;
            if (total > expectedSize)
            {
                throw new InvalidDataException(
                    $"Extracted stream for '{entry.FullName}' exceeded declared size ({expectedSize} bytes).");
            }

            hasher.AppendData(buffer, 0, read);
            await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }

        await dst.FlushAsync(ct).ConfigureAwait(false);
        string actualSha = Convert.ToHexStringLower(hasher.GetHashAndReset());
        return (total, actualSha);
    }

    private static async Task ReplaceLiveDatabaseFileWithRetryAsync(
        string stagedDbPath,
        string liveDbPath,
        Action markDbMutated,
        CancellationToken ct)
    {
        string parentDir = Path.GetDirectoryName(liveDbPath)
            ?? throw new InvalidOperationException($"Database file has no parent directory: '{liveDbPath}'.");
        Directory.CreateDirectory(parentDir);

        // Stage the incoming DB on the destination volume BEFORE touching any live DB or WAL/SHM sidecar.
        string tempPath = Path.Combine(
            parentDir,
            $".{Path.GetFileName(liveDbPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            File.Copy(stagedDbPath, tempPath, overwrite: true);

            Exception? lastEx = null;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    SqliteConnection.ClearAllPools();
                    markDbMutated();
                    DeleteSqliteSidecarsStrict(liveDbPath);
                    File.Move(tempPath, liveDbPath, overwrite: true);
                    DeleteSqliteSidecarsSilent(liveDbPath);
                    return;
                }
                catch (IOException ex) when (attempt < 5)
                {
                    lastEx = ex;
                    await Task.Delay(50 * (attempt + 1), ct).ConfigureAwait(false);
                }
            }

            throw lastEx ?? new IOException($"Unable to replace database file '{liveDbPath}'.");
        }
        finally
        {
            TryDeleteFileSilent(tempPath);
        }
    }

    private static void RestoreLiveDatabaseFileWithRetry(string backupDbPath, string liveDbPath)
    {
        string parentDir = Path.GetDirectoryName(liveDbPath)
            ?? throw new InvalidOperationException($"Database file has no parent directory: '{liveDbPath}'.");
        Directory.CreateDirectory(parentDir);

        string tempPath = Path.Combine(
            parentDir,
            $".{Path.GetFileName(liveDbPath)}.rollback.{Guid.NewGuid():N}.tmp");

        try
        {
            File.Copy(backupDbPath, tempPath, overwrite: true);

            Exception? lastEx = null;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    SqliteConnection.ClearAllPools();
                    DeleteSqliteSidecarsStrict(liveDbPath);
                    File.Move(tempPath, liveDbPath, overwrite: true);
                    DeleteSqliteSidecarsSilent(liveDbPath);
                    return;
                }
                catch (IOException ex) when (attempt < 5)
                {
                    lastEx = ex;
                    Thread.Sleep(50 * (attempt + 1));
                }
            }

            throw lastEx ?? new IOException($"Unable to restore live database file '{liveDbPath}' during rollback.");
        }
        finally
        {
            TryDeleteFileSilent(tempPath);
        }
    }

    private static void DeleteLiveDatabaseFileWithRetry(string liveDbPath)
    {
        Exception? lastEx = null;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                SqliteConnection.ClearAllPools();
                DeleteSqliteSidecarsStrict(liveDbPath);
                if (File.Exists(liveDbPath))
                {
                    File.Delete(liveDbPath);
                }

                return;
            }
            catch (IOException ex) when (attempt < 5)
            {
                lastEx = ex;
                Thread.Sleep(50 * (attempt + 1));
            }
        }

        throw lastEx ?? new IOException($"Unable to remove new database file '{liveDbPath}' during rollback.");
    }

    private static void CopyFileAtomically(string sourceFilePath, string destinationFilePath)
    {
        string parentDir = Path.GetDirectoryName(destinationFilePath)
            ?? throw new InvalidOperationException($"Destination file has no parent directory: '{destinationFilePath}'.");
        Directory.CreateDirectory(parentDir);

        string tempPath = Path.Combine(
            parentDir,
            $".{Path.GetFileName(destinationFilePath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            File.Copy(sourceFilePath, tempPath, overwrite: true);
            File.Move(tempPath, destinationFilePath, overwrite: true);
        }
        catch
        {
            TryDeleteFileSilent(tempPath);
            throw;
        }
    }

    private bool TryRollbackAfterSwapFailure(
        bool dbMutated,
        bool hadOriginalDb,
        string? preImportBackupDbPath,
        bool customToastTouched,
        bool hadOriginalCustomToast,
        string liveCustomToastPath,
        string customToastRollbackCopy,
        List<(string LivePath, string RollbackCopyPath)> preTrainerOverwrittenBackups,
        List<string> preTrainerNewlyCreatedFiles)
    {
        bool allRestored = true;

        try
        {
            if (dbMutated)
            {
                _database.MarkUninitializedForReload();
                if (hadOriginalDb)
                {
                    if (string.IsNullOrWhiteSpace(preImportBackupDbPath) || !File.Exists(preImportBackupDbPath))
                    {
                        allRestored = false;
                    }
                    else
                    {
                        RestoreLiveDatabaseFileWithRetry(preImportBackupDbPath, _paths.DatabaseFilePath);
                    }
                }
                else
                {
                    DeleteLiveDatabaseFileWithRetry(_paths.DatabaseFilePath);
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to roll back live spawn.db after import failure.");
            allRestored = false;
        }

        if (customToastTouched)
        {
            try
            {
                if (hadOriginalCustomToast && File.Exists(customToastRollbackCopy))
                {
                    CopyFileAtomically(customToastRollbackCopy, liveCustomToastPath);
                }
                else if (!hadOriginalCustomToast && File.Exists(liveCustomToastPath))
                {
                    File.Delete(liveCustomToastPath);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to roll back custom_toast.wav after import failure.");
                allRestored = false;
            }
        }

        foreach (var (livePath, rbCopy) in preTrainerOverwrittenBackups)
        {
            try
            {
                if (File.Exists(rbCopy))
                {
                    CopyFileAtomically(rbCopy, livePath);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to restore overwritten pre-trainer file '{Path}' during rollback.", livePath);
                allRestored = false;
            }
        }

        foreach (string createdPath in preTrainerNewlyCreatedFiles)
        {
            TryDeleteFileSilent(createdPath);
        }

        return allRestored;
    }

    private UserDataBackupBusyState? CheckBusyState()
    {
        try
        {
            return _busyStateProvider?.Invoke();
        }
        catch (Exception ex)
        {
            return new UserDataBackupBusyState(
                IsBusy: true,
                Reason: "暂时无法确认当前是否有游戏或存档任务在运行，请稍后重试。",
                TechnicalReason: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private bool HasAnyLocalSecretFiles()
    {
        try
        {
            return Directory.Exists(_paths.SecretsDirectory)
                && Directory.EnumerateFiles(_paths.SecretsDirectory, "*.sec", SearchOption.TopDirectoryOnly).Any();
        }
        catch
        {
            return false;
        }
    }

    private bool LocalSecretFileExists(string credentialId)
    {
        if (string.IsNullOrWhiteSpace(credentialId))
        {
            return false;
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        string safeId = string.Concat(credentialId.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c));
        string candidate = Path.Combine(_paths.SecretsDirectory, $"{safeId}.sec");
        return File.Exists(candidate);
    }

    private static bool IsSameOrDescendantDirectory(string candidateDir, string ancestorDir)
    {
        string c = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidateDir));
        string a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ancestorDir));
        return string.Equals(c, a, StringComparison.OrdinalIgnoreCase)
            || c.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStrictlyInsideDirectory(string fullPath, string fullRootDir)
    {
        string root = Path.TrimEndingDirectorySeparator(fullRootDir);
        return fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static void DeleteSqliteSidecarsStrict(string dbPath)
    {
        foreach (string suffix in SqliteSidecarSuffixes)
        {
            string sidecar = dbPath + suffix;
            if (File.Exists(sidecar))
            {
                File.Delete(sidecar);
            }
        }
    }

    private static void DeleteSqliteSidecarsSilent(string dbPath)
    {
        foreach (string suffix in SqliteSidecarSuffixes)
        {
            TryDeleteFileSilent(dbPath + suffix);
        }
    }

    private static void TryDeleteFileSilent(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static void TryDeleteDirectorySilent(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static UserDataBackupInspectionResult InvalidInspection(
        string archivePath,
        long archiveSizeBytes,
        string message,
        string technicalDetails) =>
        new()
        {
            IsValid = false,
            IsSchemaCompatible = false,
            ArchivePath = archivePath,
            ArchiveSizeBytes = archiveSizeBytes,
            SupportedSchemaVersion = SpawnDatabase.CurrentSchemaVersion,
            Message = message,
            TechnicalDetails = technicalDetails,
        };
}
