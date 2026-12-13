using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Spawn.Core.Update;

/// <summary>
/// Single file entry recorded inside <c>backup-manifest.json</c> of a pre-update atomic snapshot.
/// </summary>
public sealed record PreUpdateBackupFileEntry
{
    public required string RelativePath { get; init; }
    public required long SizeBytes { get; init; }
    public required string Sha256 { get; init; }
}

/// <summary>
/// Integrity manifest written atomically into every pre-update snapshot directory.
/// </summary>
public sealed record PreUpdateBackupManifest
{
    public const int CurrentFormatVersion = 1;
    public const string ManifestFileName = "backup-manifest.json";

    public int FormatVersion { get; init; } = CurrentFormatVersion;
    public required string Channel { get; init; }
    public required string FromVersion { get; init; }
    public required string ToVersion { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public bool ExcludedSecrets { get; init; } = true;
    public IReadOnlyList<PreUpdateBackupFileEntry> Files { get; init; } = [];
}

/// <summary>
/// Outcome of creating an automatic pre-update snapshot backup.
/// </summary>
public sealed record PreUpdateBackupResult
{
    public const string ErrorCodeBackupFailed = "UPDATE_BACKUP_FAILED";
    public const string ErrorCodeSymlinkRejected = "UPDATE_BACKUP_SYMLINK_REJECTED";

    public bool Succeeded { get; init; }
    public string? SnapshotDirectory { get; init; }
    public string? ManifestPath { get; init; }
    public int FileCount { get; init; }
    public long TotalBytes { get; init; }
    public bool ExcludedSecrets { get; init; } = true;
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Creates an atomic, SHA-256-verified pre-update snapshot of live user database and configuration
/// before launching an in-app update installer.
/// </summary>
public interface IPreUpdateBackupService
{
    Task<PreUpdateBackupResult> CreatePreUpdateSnapshotAsync(
        string fromVersion,
        string toVersion,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Hardened pre-update atomic snapshot backup service enforcing two security red lines:
/// 1. Explicitly excludes <c>secrets/</c>, <c>credentials/</c>, and credential/key files (<c>*.sec</c>, <c>*.dpapi</c>, <c>*.key</c>, <c>*.pem</c>, etc.);
/// 2. Rejects any symlink or NTFS Directory Junction anywhere along the backed-up path chain (<c>UPDATE_BACKUP_SYMLINK_REJECTED</c>).
/// </summary>
public sealed class PreUpdateBackupService : IPreUpdateBackupService
{
    public const int DefaultMaxRetainedSnapshots = 5;

    private static readonly JsonSerializerOptions ManifestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private static readonly HashSet<string> ExcludedTopLevelDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "secrets",
        "credentials",
        "cache",
        "logs",
        "trash",
        "backups",
        "vault",
        "artwork",
    };

    private static readonly HashSet<string> ForbiddenSecretExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sec",
        ".dpapi",
        ".key",
        ".pem",
        ".pfx",
        ".p12",
        ".snk",
    };

    private readonly SpawnPaths _paths;
    private readonly SpawnDatabase _database;
    private readonly TimeProvider _timeProvider;
    private readonly int _maxRetainedSnapshots;

    public PreUpdateBackupService(
        SpawnPaths paths,
        SpawnDatabase database,
        TimeProvider? timeProvider = null,
        int maxRetainedSnapshots = DefaultMaxRetainedSnapshots)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxRetainedSnapshots = Math.Max(1, maxRetainedSnapshots);
    }

    public async Task<PreUpdateBackupResult> CreatePreUpdateSnapshotAsync(
        string fromVersion,
        string toVersion,
        CancellationToken cancellationToken = default)
    {
        string safeFrom = SanitizeVersionToken(fromVersion);
        string safeTo = SanitizeVersionToken(toVersion);
        string dataRootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_paths.DataRoot));
        string backupsRoot = _paths.PreUpdateBackupsDirectory;
        string timestamp = _timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        string uniqueSuffix = Guid.NewGuid().ToString("N")[..8];
        string stagingDir = Path.Combine(backupsRoot, $".staging-{timestamp}-{uniqueSuffix}");
        string finalDir = Path.Combine(backupsRoot, $"v{safeFrom}-to-v{safeTo}-{timestamp}-{uniqueSuffix}");

        try
        {
            if (IsReparsePointOrLink(dataRootFull))
            {
                throw new PreUpdateSymlinkRejectedException(
                    $"Data root directory itself is a symlink or NTFS junction: '{dataRootFull}'.");
            }

            // Validate every existing ancestor segment BEFORE creating backups/pre-update so a junction
            // at <DataRoot>\backups can never be followed into an outside directory.
            EnsureNoLinkInRelativeChain(dataRootFull, backupsRoot);
            Directory.CreateDirectory(backupsRoot);
            EnsureNoLinkInRelativeChain(dataRootFull, backupsRoot);
            Directory.CreateDirectory(stagingDir);

            var manifestEntries = new List<PreUpdateBackupFileEntry>();
            long totalBytes = 0;

            // 1. Online-consistent snapshot of live SQLite database (rejecting any symlink/junction along db/spawn.db).
            if (Directory.Exists(_paths.DbDirectory))
            {
                EnsureNoLinkInRelativeChain(dataRootFull, _paths.DbDirectory);
            }

            if (File.Exists(_paths.DatabaseFilePath))
            {
                EnsureNoLinkInRelativeChain(dataRootFull, _paths.DatabaseFilePath);
                string stagedDbPath = Path.Combine(stagingDir, "db", "spawn.db");
                Directory.CreateDirectory(Path.GetDirectoryName(stagedDbPath)!);
                await _database.BackupOnlineToFileAsync(stagedDbPath, cancellationToken).ConfigureAwait(false);
                (long dbBytes, string dbSha) = await ComputeFileDigestAsync(stagedDbPath, cancellationToken).ConfigureAwait(false);
                manifestEntries.Add(new PreUpdateBackupFileEntry
                {
                    RelativePath = "db/spawn.db",
                    SizeBytes = dbBytes,
                    Sha256 = dbSha,
                });
                totalBytes += dbBytes;
            }

            // 2. Snapshot config/** strictly rejecting any symlink/junction inside config/ and skipping secret files.
            if (Directory.Exists(_paths.ConfigDirectory))
            {
                EnsureNoLinkInRelativeChain(dataRootFull, _paths.ConfigDirectory);
                List<string> configFiles = EnumerateStrictNonLinkFiles(dataRootFull, _paths.ConfigDirectory, cancellationToken);
                foreach (string srcFile in configFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string relNative = Path.GetRelativePath(dataRootFull, srcFile);
                    string relPosix = NormalizePosixPath(relNative);
                    if (IsForbiddenSecretOrExcludedPath(relPosix))
                    {
                        continue;
                    }

                    string destFile = Path.Combine(stagingDir, relNative);
                    Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
                    (long size, string sha) = await CopyAndHashFileAsync(srcFile, destFile, cancellationToken).ConfigureAwait(false);
                    manifestEntries.Add(new PreUpdateBackupFileEntry
                    {
                        RelativePath = relPosix,
                        SizeBytes = size,
                        Sha256 = sha,
                    });
                    totalBytes += size;
                }
            }

            manifestEntries.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath));

            // Defense-in-depth invariant: NEVER allow any secret or credential path into the snapshot manifest.
            foreach (PreUpdateBackupFileEntry entry in manifestEntries)
            {
                if (IsForbiddenSecretOrExcludedPath(entry.RelativePath))
                {
                    throw new InvalidOperationException(
                        $"Refusing to commit pre-update snapshot containing excluded/secret path '{entry.RelativePath}'.");
                }
            }

            var manifest = new PreUpdateBackupManifest
            {
                FormatVersion = PreUpdateBackupManifest.CurrentFormatVersion,
                Channel = _paths.ChannelName,
                FromVersion = string.IsNullOrWhiteSpace(fromVersion) ? "unknown" : fromVersion.Trim(),
                ToVersion = string.IsNullOrWhiteSpace(toVersion) ? "unknown" : toVersion.Trim(),
                CreatedAtUtc = _timeProvider.GetUtcNow(),
                ExcludedSecrets = true,
                Files = manifestEntries,
            };

            string manifestJson = JsonSerializer.Serialize(manifest, ManifestJsonOptions).Replace("\r\n", "\n") + "\n";
            string stagedManifestPath = Path.Combine(stagingDir, PreUpdateBackupManifest.ManifestFileName);
            await WriteAllBytesAtomicallyAsync(
                stagedManifestPath,
                Encoding.UTF8.GetBytes(manifestJson),
                cancellationToken).ConfigureAwait(false);

            // Atomic directory promotion from staging to final snapshot location.
            Directory.Move(stagingDir, finalDir);
            stagingDir = string.Empty;

            PruneOldSnapshotsBestEffort(backupsRoot, keepDirectory: finalDir);

            return new PreUpdateBackupResult
            {
                Succeeded = true,
                SnapshotDirectory = finalDir,
                ManifestPath = Path.Combine(finalDir, PreUpdateBackupManifest.ManifestFileName),
                FileCount = manifestEntries.Count,
                TotalBytes = totalBytes,
                ExcludedSecrets = true,
            };
        }
        catch (PreUpdateSymlinkRejectedException ex)
        {
            TryDeleteDirectorySilent(stagingDir);
            return new PreUpdateBackupResult
            {
                Succeeded = false,
                ExcludedSecrets = true,
                ErrorCode = PreUpdateBackupResult.ErrorCodeSymlinkRejected,
                ErrorMessage = TerminalOutputSanitizer.SanitizeDiagnosticLine(ex.Message),
            };
        }
        catch (OperationCanceledException)
        {
            TryDeleteDirectorySilent(stagingDir);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteDirectorySilent(stagingDir);
            return new PreUpdateBackupResult
            {
                Succeeded = false,
                ExcludedSecrets = true,
                ErrorCode = PreUpdateBackupResult.ErrorCodeBackupFailed,
                ErrorMessage = TerminalOutputSanitizer.SanitizeDiagnosticLine($"{ex.GetType().Name}: {ex.Message}"),
            };
        }
    }

    /// <summary>
    /// Verifies that an existing pre-update snapshot directory contains no symlinks/junctions, no secret entries,
    /// and that every file listed in <c>backup-manifest.json</c> matches its exact byte size and SHA-256 digest.
    /// </summary>
    public static async Task<(bool IsValid, string Message)> VerifySnapshotIntegrityAsync(
        string snapshotDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(snapshotDirectory) || !Directory.Exists(snapshotDirectory))
        {
            return (false, "Snapshot directory does not exist.");
        }

        string rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(snapshotDirectory));
        if (IsReparsePointOrLink(rootFull))
        {
            return (false, "Snapshot root directory is a symlink or junction.");
        }

        string manifestPath = Path.Combine(rootFull, PreUpdateBackupManifest.ManifestFileName);
        if (!File.Exists(manifestPath) || IsReparsePointOrLink(manifestPath))
        {
            return (false, "backup-manifest.json is missing or is a symlink.");
        }

        PreUpdateBackupManifest? manifest;
        try
        {
            string rawJson = await File.ReadAllTextAsync(manifestPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            manifest = JsonSerializer.Deserialize<PreUpdateBackupManifest>(rawJson, ManifestJsonOptions);
        }
        catch (Exception ex)
        {
            return (false, $"Invalid backup-manifest.json: {TerminalOutputSanitizer.SanitizeDiagnosticLine(ex.Message)}");
        }

        if (manifest is null || manifest.FormatVersion != PreUpdateBackupManifest.CurrentFormatVersion || !manifest.ExcludedSecrets)
        {
            return (false, "Unsupported manifest format or ExcludedSecrets flag not set.");
        }

        foreach (PreUpdateBackupFileEntry entry in manifest.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string norm = NormalizePosixPath(entry.RelativePath);
            if (string.IsNullOrWhiteSpace(norm)
                || norm.StartsWith('/')
                || norm.Contains("..", StringComparison.Ordinal)
                || IsForbiddenSecretOrExcludedPath(norm))
            {
                return (false, $"Disallowed manifest path: {TerminalOutputSanitizer.SanitizeDiagnosticLine(entry.RelativePath)}");
            }

            string targetPath = Path.GetFullPath(Path.Combine(rootFull, norm.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsStrictlyInside(targetPath, rootFull) || !File.Exists(targetPath))
            {
                return (false, $"Missing snapshot payload file: {norm}");
            }

            try
            {
                EnsureNoLinkInRelativeChain(rootFull, targetPath);
            }
            catch (PreUpdateSymlinkRejectedException ex)
            {
                return (false, ex.Message);
            }

            (long actualSize, string actualSha) = await ComputeFileDigestAsync(targetPath, cancellationToken).ConfigureAwait(false);
            if (actualSize != entry.SizeBytes || !string.Equals(actualSha, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"Integrity mismatch for {norm}: expected {entry.Sha256} ({entry.SizeBytes} B), got {actualSha} ({actualSize} B).");
            }
        }

        return (true, $"Verified {manifest.Files.Count} file(s) in pre-update snapshot.");
    }

    internal static bool IsForbiddenSecretOrExcludedPath(string relativePosixPath)
    {
        if (string.IsNullOrWhiteSpace(relativePosixPath))
        {
            return true;
        }

        string norm = NormalizePosixPath(relativePosixPath).TrimStart('/');
        string[] segments = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return true;
        }

        if (ExcludedTopLevelDirs.Contains(segments[0]))
        {
            return true;
        }

        foreach (string seg in segments)
        {
            if (seg.Equals("secrets", StringComparison.OrdinalIgnoreCase)
                || seg.Equals("credentials", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        string fileName = segments[^1];
        if (fileName.StartsWith(".env", StringComparison.OrdinalIgnoreCase)
            && !fileName.Equals(".env.example", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string ext = Path.GetExtension(fileName);
        return !string.IsNullOrEmpty(ext) && ForbiddenSecretExtensions.Contains(ext);
    }

    internal static void EnsureNoLinkInRelativeChain(string rootDirectory, string candidatePath)
    {
        string rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        string targetFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
        if (!string.Equals(rootFull, targetFull, StringComparison.OrdinalIgnoreCase) && !IsStrictlyInside(targetFull, rootFull))
        {
            throw new PreUpdateSymlinkRejectedException($"Path escapes data root: '{candidatePath}'.");
        }

        string rel = Path.GetRelativePath(rootFull, targetFull);
        if (string.IsNullOrWhiteSpace(rel) || rel == ".")
        {
            return;
        }

        string current = rootFull;
        foreach (string segment in rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (IsReparsePointOrLink(current))
            {
                throw new PreUpdateSymlinkRejectedException(
                    $"Symlink or NTFS junction rejected during pre-update backup: '{NormalizePosixPath(Path.GetRelativePath(rootFull, current))}'.");
            }
        }
    }

    private static List<string> EnumerateStrictNonLinkFiles(
        string dataRootFull,
        string startDir,
        CancellationToken cancellationToken)
    {
        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(Path.TrimEndingDirectorySeparator(Path.GetFullPath(startDir)));

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string currentDir = pending.Pop();
            EnsureNoLinkInRelativeChain(dataRootFull, currentDir);

            foreach (string subDir in Directory.EnumerateDirectories(currentDir).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                EnsureNoLinkInRelativeChain(dataRootFull, subDir);
                string relSub = NormalizePosixPath(Path.GetRelativePath(dataRootFull, subDir));
                if (!IsForbiddenSecretOrExcludedPath(relSub))
                {
                    pending.Push(subDir);
                }
            }

            foreach (string file in Directory.EnumerateFiles(currentDir).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                EnsureNoLinkInRelativeChain(dataRootFull, file);
                files.Add(file);
            }
        }

        return files;
    }

    private static bool IsReparsePointOrLink(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return false;
        }

        try
        {
            FileAttributes attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }

            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            return info.LinkTarget is not null;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool IsStrictlyInside(string candidateFull, string rootFull)
    {
        string prefix = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;
        return candidateFull.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(long SizeBytes, string Sha256LowerHex)> CopyAndHashFileAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        await using var src = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 81_920,
            useAsync: true);
        await using var dst = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81_920,
            useAsync: true);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        byte[] buffer = new byte[81_920];
        long total = 0;
        while (true)
        {
            int read = await src.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            hasher.AppendData(buffer, 0, read);
            await dst.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            total += read;
        }

        await dst.FlushAsync(cancellationToken).ConfigureAwait(false);
        return (total, Convert.ToHexStringLower(hasher.GetHashAndReset()));
    }

    private static async Task<(long SizeBytes, string Sha256LowerHex)> ComputeFileDigestAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81_920,
            useAsync: true);
        byte[] digest = await SHA256.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
        return (fs.Length, Convert.ToHexStringLower(digest));
    }

    private static async Task WriteAllBytesAtomicallyAsync(
        string destinationPath,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        string tempPath = destinationPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            await using (var fs = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 16_384,
                useAsync: true))
            {
                await fs.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, destinationPath, overwrite: true);
            tempPath = string.Empty;
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempPath))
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

    private void PruneOldSnapshotsBestEffort(string backupsRoot, string keepDirectory)
    {
        try
        {
            var snapshots = Directory.EnumerateDirectories(backupsRoot)
                .Where(d => !Path.GetFileName(d).StartsWith(".staging-", StringComparison.OrdinalIgnoreCase))
                .Where(d => !IsReparsePointOrLink(d))
                .OrderByDescending(d => Directory.GetCreationTimeUtc(d))
                .ThenByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .ToList();

            int kept = 0;
            foreach (string dir in snapshots)
            {
                if (string.Equals(Path.GetFullPath(dir), Path.GetFullPath(keepDirectory), StringComparison.OrdinalIgnoreCase))
                {
                    kept++;
                    continue;
                }

                if (kept < _maxRetainedSnapshots)
                {
                    kept++;
                    continue;
                }

                TryDeleteDirectorySilent(dir);
            }
        }
        catch
        {
            // Retention pruning is best-effort and must never fail a committed backup.
        }
    }

    private static string NormalizePosixPath(string path) => path.Replace('\\', '/');

    private static string SanitizeVersionToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "unknown";
        }

        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw.Trim())
        {
            if (char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_')
            {
                sb.Append(ch);
            }
        }

        return sb.Length > 0 ? sb.ToString() : "unknown";
    }

    private static void TryDeleteDirectorySilent(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return;
        }

        try
        {
            if (IsReparsePointOrLink(dir))
            {
                Directory.Delete(dir, recursive: false);
            }
            else
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private sealed class PreUpdateSymlinkRejectedException(string message) : IOException(message);
}
