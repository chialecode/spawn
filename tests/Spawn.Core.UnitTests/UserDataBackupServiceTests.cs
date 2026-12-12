using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Core.Storage;
using Xunit;
using ZstdSharp;

namespace Spawn.Core.UnitTests;

public sealed class UserDataBackupServiceTests
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    [Fact]
    public async Task ExportInspectImport_FullRoundTrip_RelocatesPathsStripsCachesExcludesAndPreservesSecrets()
    {
        using var sandbox = new TempSandbox("roundtrip");
        string sourceRoot = sandbox.SubDir("source-data");
        string targetRoot = sandbox.SubDir("target-data");
        string archivePath = Path.Combine(sandbox.Root, "exports", "spawn-backup-full.zip");

        var sourcePaths = SpawnPaths.CreateIsolated(sourceRoot, workspaceRootHint: sandbox.Root);
        sourcePaths.EnsureDirectoriesExist();
        await using var sourceDb = new SpawnDatabase(sourcePaths);
        await sourceDb.InitializeAsync();

        // Seed game with <DataRoot>-prefixed artwork paths.
        string sourceCoverPath = Path.Combine(sourcePaths.ArtworkDirectory, "game-01", "cover.jpg");
        string sourceIconPath = Path.Combine(sourcePaths.ArtworkDirectory, "game-01", "icon.png");
        string sourceHeroPath = Path.Combine(sourcePaths.ArtworkDirectory, "game-01", "hero.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(sourceCoverPath)!);
        await File.WriteAllBytesAsync(sourceCoverPath, [0xFF, 0xD8, 0xFF, 0xE0]);
        await File.WriteAllBytesAsync(sourceIconPath, [0x89, 0x50, 0x4E, 0x47]);
        await File.WriteAllBytesAsync(sourceHeroPath, [0xFF, 0xD8, 0xFF, 0xE1]);

        var game = new GameRecord
        {
            GameId = "game-01",
            Title = "Elden Demo",
            SortTitle = "Elden Demo",
            InstallDir = Path.Combine(sandbox.Root, "ExternalGames", "EldenDemo"),
            ExecutableRelPath = "game.exe",
            PlatformSource = PlatformSource.Steamrip,
            AntiCheatTier = AntiCheatTier.Tier0,
            SteamAppId = 1245620,
            CoverImagePath = sourceCoverPath,
            IconPath = sourceIconPath,
            HeroImagePath = sourceHeroPath,
            TotalActiveSec = 3600,
            TotalBackgroundSec = 120,
            TotalAfkSec = 60,
            LastPlayedUtc = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero),
            CreatedUtc = new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.Zero),
        };
        await sourceDb.UpsertGameAsync(game);

        // Seed achievements with <DataRoot>-prefixed icon cache paths.
        string achIconUnlocked = Path.Combine(sourcePaths.GetAchievementIconDirectory("Steam_1245620"), "ACH_01.png");
        string achIconGray = Path.Combine(sourcePaths.GetAchievementIconDirectory("Steam_1245620"), "ACH_01_gray.png");
        await File.WriteAllBytesAsync(achIconUnlocked, [1, 2, 3, 4]);
        await File.WriteAllBytesAsync(achIconGray, [5, 6, 7, 8]);

        await sourceDb.UpsertAchievementSchemaAsync(
            game.GameId,
            "Steam:1245620",
            AchievementSchemaSource.LocalEmulatorSchema,
            "schinese",
            [
                new AchievementDefinitionDto
                {
                    ApiName = "ACH_01",
                    DisplayName = "初见之旅",
                    Description = "开启冒险",
                    IconPath = achIconUnlocked,
                    IconGrayPath = achIconGray,
                },
            ]);
        await sourceDb.UpsertAchievementUnlocksBatchAsync(
            game.GameId,
            [
                new AchievementUnlockDto
                {
                    GameId = game.GameId,
                    ApiName = "ACH_01",
                    IsUnlocked = true,
                    UnlockedUtc = new DateTimeOffset(2026, 12, 1, 10, 30, 0, TimeSpan.Zero),
                    SourceProvider = "Goldberg",
                },
            ]);

        // Seed app_settings: normal settings, <DataRoot> paths, machine_id, and transient cache:* keys.
        string sourceCustomWav = Path.Combine(sourcePaths.ConfigDirectory, "custom_toast.wav");
        byte[] wavPayload = Encoding.ASCII.GetBytes("RIFF----WAVEfmt custom-toast-audio-fixture");
        await File.WriteAllBytesAsync(sourceCustomWav, wavPayload);

        string sourceCustomSandbox = Path.Combine(sourcePaths.VaultDirectory, "Sandbox", "CustomAscii");
        await sourceDb.SetSettingAsync(AppSettingKeys.UiTheme, "Dark");
        await sourceDb.SetSettingAsync(AppSettingKeys.OverlayCustomSoundPath, sourceCustomWav);
        await sourceDb.SetSettingAsync(AppSettingKeys.TrainerCustomSandboxRoot, sourceCustomSandbox);
        await sourceDb.SetSettingAsync(AppSettingKeys.SaveMachineId, "pc-aaaaaaaaaaaaaaaa");
        await sourceDb.SetSettingAsync("cache:steam_app_details:1245620", "{\"cached\":true}");
        await sourceDb.SetSettingAsync("CACHE:fling_index_etag", "etag-999");

        // Seed CAS chunk + Save Time Machine snapshot.
        var sourceChunkStore = new CasChunkStore(sourcePaths, sourceDb);
        byte[] saveFileRaw = Encoding.UTF8.GetBytes("SAVE-SLOT-BINARY-CONTENT-1234567890-SPAWN-BACKUP-TEST");
        CasFileIngestResult ingest = await sourceChunkStore.StoreBytesAsync(saveFileRaw);
        Assert.Single(ingest.ChunkHashes);

        SaveBranchRecord mainBranch = await sourceDb.EnsureDefaultSaveBranchAsync(game.GameId);
        var saveSnap = new SaveSnapshotRecord
        {
            SnapshotId = SpawnId.NewUlid(),
            GameId = game.GameId,
            BranchId = mainBranch.BranchId,
            TriggerKind = SaveSnapshotTriggerKind.Manual,
            Note = "Boss 前手动备份",
            FileCount = 1,
            TotalRawBytes = saveFileRaw.Length,
            TotalStoredBytes = ingest.StoredCompressedBytes,
            CreatedMachineId = "pc-aaaaaaaaaaaaaaaa",
            CreatedAtUtc = new DateTimeOffset(2026, 12, 1, 11, 0, 0, TimeSpan.Zero),
        };
        var snapFiles = new List<SaveSnapshotFileRecord>
        {
            new()
            {
                SnapshotId = saveSnap.SnapshotId,
                LogicalPath = "<winAppData>/EldenDemo/ER0000.sl2",
                OriginalPath = @"C:\Dummy\ER0000.sl2",
                Category = SaveFileCategory.Save,
                FileSize = saveFileRaw.Length,
                LastWriteTimeUtc = saveSnap.CreatedAtUtc,
                FileBlake3 = ingest.FileBlake3,
                ChunkHashes = ingest.ChunkHashes,
            },
        };
        await sourceDb.CreateSaveSnapshotWithFilesAsync(saveSnap, snapFiles);

        // Seed M3 PreTrainer snapshot files + DB record (with absolute path inside DataRoot to test relocation too).
        string preTrainerDir = sourcePaths.GetPreTrainerSnapshotDirectory(game.GameId, "pt-snap-1", createDirectory: true);
        string preTrainerManifest = Path.Combine(preTrainerDir, "manifest.json");
        string preTrainerDataFile = Path.Combine(preTrainerDir, "files", "slot0.sav");
        Directory.CreateDirectory(Path.GetDirectoryName(preTrainerDataFile)!);
        await File.WriteAllTextAsync(preTrainerManifest, "{\"snapshotId\":\"pt-snap-1\"}\n", Encoding.UTF8);
        await File.WriteAllBytesAsync(preTrainerDataFile, [0x10, 0x20, 0x30, 0x40]);
        await sourceDb.UpsertPreTrainerSnapshotAsync(new PreTrainerSnapshotRecord
        {
            SnapshotId = "pt-snap-1",
            GameId = game.GameId,
            TriggerKind = PreTrainerSnapshotTriggerKind.PreTrainer,
            Status = PreTrainerSnapshotStatus.Completed,
            FileCount = 1,
            TotalBytes = 4,
            ManifestRelativePath = preTrainerManifest,
            CreatedAtUtc = new DateTimeOffset(2026, 12, 1, 11, 5, 0, TimeSpan.Zero),
        });

        // Seed strictly forbidden secrets and regenerable cache/runtime files.
        var sourceSecrets = new DpapiSecretStore(sourcePaths);
        sourceSecrets.SaveSecret(AppSettingKeys.SteamWebApiCredentialId, "SOURCE-SECRET-API-KEY-DO-NOT-EXPORT");
        sourceSecrets.SaveSecret("cloud-sync-ep1", "SOURCE-CLOUD-PASSWORD");
        await File.WriteAllTextAsync(Path.Combine(sourcePaths.TrainerCacheDirectory, "fling-all.html"), "<html>cache</html>");
        await File.WriteAllTextAsync(Path.Combine(sourcePaths.LogsDirectory, "overlay-audio.log"), "log line");
        await File.WriteAllTextAsync(sourcePaths.DevWorkspaceConfigPath, "{\"workspaceRoot\":\"dummy\"}");
        await File.WriteAllTextAsync(sourcePaths.AntiCheatGuardStateFilePath, "{\"phase\":\"IdleSafe\"}");
        await File.WriteAllTextAsync(sourcePaths.UpdateRestartStateFilePath, "{\"reason\":\"dev-install\"}");

        // Keep an active WAL reader connection open while performing online export!
        await using var activeWalReader = new SqliteConnection($"Data Source={sourcePaths.DatabaseFilePath};Mode=ReadOnly;Pooling=false;");
        await activeWalReader.OpenAsync();
        await using (var readCmd = activeWalReader.CreateCommand())
        {
            readCmd.CommandText = "SELECT COUNT(*) FROM games;";
            Assert.Equal(1L, Convert.ToInt64(await readCmd.ExecuteScalarAsync()));
        }

        // 1. EXPORT
        var sourceBackupService = new UserDataBackupService(sourcePaths, sourceDb);
        UserDataExportResult export = await sourceBackupService.ExportBackupAsync(archivePath);

        Assert.True(export.Succeeded, export.TechnicalDetails);
        Assert.True(File.Exists(archivePath));
        Assert.Equal(1, export.SaveChunkCount);
        Assert.Equal(2, export.PreTrainerSnapshotFileCount);
        Assert.True(export.IncludedCustomToastWav);
        Assert.Equal(2, export.StrippedCacheSettingCount);
        Assert.True(export.RewrittenDataRootPathCount >= 8, $"Expected >= 8 rewritten paths, got {export.RewrittenDataRootPathCount}");

        // Verify live source DB was NEVER mutated by export normalization!
        Assert.Equal("{\"cached\":true}", await sourceDb.GetSettingAsync("cache:steam_app_details:1245620"));
        Assert.Equal(sourceCustomWav, await sourceDb.GetSettingAsync(AppSettingKeys.OverlayCustomSoundPath));
        Assert.Equal(sourceCoverPath, (await sourceDb.GetGameByIdAsync(game.GameId))!.CoverImagePath);

        // Verify zip contents strictly obey allowlist & zero secrets/caches leaked.
        using (var zip = ZipFile.OpenRead(archivePath))
        {
            string[] entryNames = zip.Entries.Select(e => e.FullName).ToArray();
            Assert.Contains(UserDataBackupConstants.ManifestEntryPath, entryNames);
            Assert.Contains(UserDataBackupConstants.DatabaseEntryPath, entryNames);
            Assert.Contains(UserDataBackupConstants.CustomToastWavEntryPath, entryNames);
            Assert.Contains(entryNames, n => n.StartsWith(UserDataBackupConstants.ChunksEntryPrefix, StringComparison.Ordinal) && n.EndsWith(".zst", StringComparison.Ordinal));
            Assert.Contains(entryNames, n => n.StartsWith(UserDataBackupConstants.PreTrainerSnapshotsEntryPrefix, StringComparison.Ordinal));

            Assert.DoesNotContain(entryNames, n => n.Contains("secrets", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".sec", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entryNames, n => n.Contains("Schemas/Icons", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entryNames, n => n.StartsWith("artwork/", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entryNames, n => n.StartsWith("cache/", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entryNames, n => n.StartsWith("logs/", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entryNames, n => n.Contains("dev-workspace.json", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entryNames, n => n.Contains("anticheat-guard-state.json", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entryNames, n => n.Contains("update-restart-state.json", StringComparison.OrdinalIgnoreCase));

            // Verify exported DB inside zip has <SPAWN_DATA_ROOT> placeholders and zero cache:* rows.
            string inspectDbFile = Path.Combine(sandbox.Root, "exported-copy.db");
            zip.GetEntry(UserDataBackupConstants.DatabaseEntryPath)!.ExtractToFile(inspectDbFile, overwrite: true);
            await using var expConn = new SqliteConnection($"Data Source={inspectDbFile};Mode=ReadOnly;Pooling=false;");
            await expConn.OpenAsync();
            await using (var cmd = expConn.CreateCommand())
            {
                cmd.CommandText = "SELECT cover_image_path FROM games WHERE game_id = 'game-01';";
                string? exportedCover = (await cmd.ExecuteScalarAsync())?.ToString();
                Assert.Equal($@"{UserDataBackupConstants.DataRootPlaceholder}\artwork\game-01\cover.jpg", exportedCover);
            }

            await using (var cmd = expConn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM app_settings WHERE lower(setting_key) LIKE 'cache:%';";
                Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
            }
        }

        // 2. PREPARE TARGET <DataRoot> WITH PRE-EXISTING DATA & LOCAL DPAPI SECRET
        var targetPaths = SpawnPaths.CreateIsolated(targetRoot, workspaceRootHint: sandbox.Root);
        targetPaths.EnsureDirectoriesExist();
        await using var targetDb = new SpawnDatabase(targetPaths);
        await targetDb.InitializeAsync();
        await targetDb.UpsertGameAsync(new GameRecord
        {
            GameId = "pre-existing-target-game",
            Title = "Existing Local Game",
            SortTitle = "Existing Local Game",
            InstallDir = Path.Combine(sandbox.Root, "TargetExisting"),
            ExecutableRelPath = "old.exe",
        });

        var targetSecrets = new DpapiSecretStore(targetPaths);
        targetSecrets.SaveSecret(AppSettingKeys.SteamWebApiCredentialId, "TARGET-LOCAL-SECRET-MUST-SURVIVE");

        var targetBackupService = new UserDataBackupService(targetPaths, targetDb);

        // 3. INSPECT (read-only)
        UserDataBackupInspectionResult inspection = await targetBackupService.InspectBackupAsync(archivePath);
        Assert.True(inspection.IsValid, inspection.TechnicalDetails);
        Assert.True(inspection.IsSchemaCompatible);
        Assert.Equal(UserDataBackupConstants.CurrentFormatVersion, inspection.FormatVersion);
        Assert.Equal(SpawnDatabase.CurrentSchemaVersion, inspection.SchemaVersion);
        Assert.Equal(1, inspection.GameCount);
        Assert.Equal(1, inspection.SaveSnapshotCount);
        Assert.Equal(1, inspection.AchievementUnlockCount);
        Assert.Equal(1, inspection.SaveChunkCount);
        Assert.True(inspection.HasSaveChunks);
        Assert.True(inspection.HasCustomToastSound);
        Assert.True(inspection.HasPreTrainerSnapshots);
        Assert.True(inspection.ExcludedSecrets);
        Assert.True(inspection.ExcludedRegenerableCaches);

        // Inspect must not have modified target DB.
        Assert.NotNull(await targetDb.GetGameByIdAsync("pre-existing-target-game"));
        Assert.Null(await targetDb.GetGameByIdAsync("game-01"));

        // 4. IMPORT INTO TARGET <DataRoot>
        UserDataImportResult import = await targetBackupService.ImportBackupAsync(
            archivePath,
            new UserDataImportOptions { RegenerateMachineId = true, ImportPreTrainerSnapshots = true });

        Assert.True(import.Succeeded, import.TechnicalDetails);
        Assert.False(import.RolledBack);
        Assert.True(import.LocalSecretsPreserved);
        Assert.True(import.HasLocalSecrets);
        Assert.True(import.RestartRecommended);
        Assert.Equal(1, import.RestoredSaveChunkCount);
        Assert.Equal(2, import.RestoredPreTrainerFileCount);
        Assert.True(import.RestoredCustomToastWav);
        Assert.True(import.ExpandedDataRootPathCount >= 8);
        Assert.NotNull(import.NewMachineId);
        Assert.NotEqual("pc-aaaaaaaaaaaaaaaa", import.NewMachineId);
        Assert.StartsWith("pc-", import.NewMachineId!, StringComparison.Ordinal);

        // Verify pre-import backup exists and holds the target's previous database!
        Assert.False(string.IsNullOrWhiteSpace(import.PreImportBackupPath));
        Assert.True(File.Exists(import.PreImportBackupPath!));
        await using (var preConn = new SqliteConnection($"Data Source={import.PreImportBackupPath};Mode=ReadOnly;Pooling=false;"))
        {
            await preConn.OpenAsync();
            await using var cmd = preConn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM games WHERE game_id = 'pre-existing-target-game';";
            Assert.Equal(1L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        }

        // Verify imported DB rows, relocated paths, stripped caches, and regenerated machine_id.
        GameRecord? importedGame = await targetDb.GetGameByIdAsync("game-01");
        Assert.NotNull(importedGame);
        Assert.Equal(3600, importedGame!.TotalActiveSec);
        Assert.Equal(Path.Combine(targetPaths.ArtworkDirectory, "game-01", "cover.jpg"), importedGame.CoverImagePath);
        Assert.Equal(Path.Combine(targetPaths.ArtworkDirectory, "game-01", "icon.png"), importedGame.IconPath);
        Assert.Equal(Path.Combine(targetPaths.ArtworkDirectory, "game-01", "hero.jpg"), importedGame.HeroImagePath);

        IReadOnlyList<AchievementDefinitionDto> importedDefs = await targetDb.GetAchievementDefinitionsAsync("game-01");
        Assert.Single(importedDefs);
        Assert.Equal(
            Path.Combine(targetPaths.GetAchievementIconDirectory("Steam_1245620"), "ACH_01.png"),
            importedDefs[0].IconPath);
        Assert.Equal(
            Path.Combine(targetPaths.GetAchievementIconDirectory("Steam_1245620"), "ACH_01_gray.png"),
            importedDefs[0].IconGrayPath);

        Assert.Equal("Dark", await targetDb.GetSettingAsync(AppSettingKeys.UiTheme));
        Assert.Equal(
            Path.Combine(targetPaths.ConfigDirectory, "custom_toast.wav"),
            await targetDb.GetSettingAsync(AppSettingKeys.OverlayCustomSoundPath));
        Assert.Equal(
            Path.Combine(targetPaths.VaultDirectory, "Sandbox", "CustomAscii"),
            await targetDb.GetSettingAsync(AppSettingKeys.TrainerCustomSandboxRoot));
        Assert.Equal(import.NewMachineId, await targetDb.GetSettingAsync(AppSettingKeys.SaveMachineId));
        Assert.Null(await targetDb.GetSettingAsync("cache:steam_app_details:1245620"));

        // Verify CAS chunk decompresses & matches exact raw save bytes on target.
        var targetChunkStore = new CasChunkStore(targetPaths, targetDb);
        byte[] restoredRaw = await targetChunkStore.ReadChunkRawAsync(ingest.ChunkHashes[0], verifyHash: true);
        Assert.Equal(saveFileRaw, restoredRaw);

        // Verify custom_toast.wav and PreTrainer snapshot restored byte-for-byte.
        Assert.Equal(wavPayload, await File.ReadAllBytesAsync(Path.Combine(targetPaths.ConfigDirectory, "custom_toast.wav")));
        string restoredPreTrainerFile = Path.Combine(
            targetPaths.GetPreTrainerSnapshotDirectory("game-01", "pt-snap-1"),
            "files",
            "slot0.sav");
        Assert.Equal(new byte[] { 0x10, 0x20, 0x30, 0x40 }, await File.ReadAllBytesAsync(restoredPreTrainerFile));

        // Verify local DPAPI secret on target was NEVER deleted or overwritten!
        Assert.Equal("TARGET-LOCAL-SECRET-MUST-SURVIVE", targetSecrets.TryReadSecret(AppSettingKeys.SteamWebApiCredentialId));
        Assert.Null(targetSecrets.TryReadSecret("cloud-sync-ep1"));
    }

    [Fact]
    public async Task ExportWithoutPreTrainer_AndImportPreservingMachineId_RespectOptions()
    {
        using var sandbox = new TempSandbox("options");
        var sourcePaths = SpawnPaths.CreateIsolated(sandbox.SubDir("src"), workspaceRootHint: sandbox.Root);
        var targetPaths = SpawnPaths.CreateIsolated(sandbox.SubDir("dst"), workspaceRootHint: sandbox.Root);
        sourcePaths.EnsureDirectoriesExist();
        targetPaths.EnsureDirectoriesExist();

        await using var sourceDb = new SpawnDatabase(sourcePaths);
        await sourceDb.InitializeAsync();
        await sourceDb.SetSettingAsync(AppSettingKeys.SaveMachineId, "pc-1122334455667788");

        string ptDir = sourcePaths.GetPreTrainerSnapshotDirectory("g1", "s1", createDirectory: true);
        await File.WriteAllTextAsync(Path.Combine(ptDir, "manifest.json"), "{}");

        string archivePath = Path.Combine(sandbox.Root, "no-pretrainer.zip");
        var srcSvc = new UserDataBackupService(sourcePaths, sourceDb);
        UserDataExportResult exp = await srcSvc.ExportBackupAsync(
            archivePath,
            new UserDataExportOptions { IncludePreTrainerSnapshots = false });
        Assert.True(exp.Succeeded);
        Assert.Equal(0, exp.PreTrainerSnapshotFileCount);

        await using var targetDb = new SpawnDatabase(targetPaths);
        await targetDb.InitializeAsync();
        var dstSvc = new UserDataBackupService(targetPaths, targetDb);
        UserDataBackupInspectionResult insp = await dstSvc.InspectBackupAsync(archivePath);
        Assert.True(insp.IsValid);
        Assert.False(insp.HasPreTrainerSnapshots);

        UserDataImportResult imp = await dstSvc.ImportBackupAsync(
            archivePath,
            new UserDataImportOptions { RegenerateMachineId = false });
        Assert.True(imp.Succeeded);
        Assert.Null(imp.NewMachineId);
        Assert.Equal("pc-1122334455667788", await targetDb.GetSettingAsync(AppSettingKeys.SaveMachineId));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData(@"..\..\escape.txt")]
    [InlineData(@"C:\Windows\evil.txt")]
    [InlineData("/absolute/evil.txt")]
    [InlineData("vault/Snapshots/PreTrainer/../../escape.txt")]
    public async Task InspectAndImport_RejectsZipSlipPathTraversal(string maliciousEntryName)
    {
        using var sandbox = new TempSandbox("zipslip");
        var paths = SpawnPaths.CreateIsolated(sandbox.SubDir("data"), workspaceRootHint: sandbox.Root);
        paths.EnsureDirectoriesExist();
        await using var db = new SpawnDatabase(paths);
        await db.InitializeAsync();

        string badZip = Path.Combine(sandbox.Root, "zipslip.zip");
        using (var archive = ZipFile.Open(badZip, ZipArchiveMode.Create))
        {
            ZipArchiveEntry evil = archive.CreateEntry(maliciousEntryName);
            await using var w = new StreamWriter(evil.Open(), Encoding.UTF8);
            await w.WriteAsync("pwned");
        }

        var svc = new UserDataBackupService(paths, db);
        UserDataBackupInspectionResult insp = await svc.InspectBackupAsync(badZip);
        Assert.False(insp.IsValid);

        UserDataImportResult imp = await svc.ImportBackupAsync(badZip);
        Assert.False(imp.Succeeded);
        Assert.False(File.Exists(Path.Combine(sandbox.Root, "escape.txt")));
    }

    [Fact]
    public async Task InspectAndImport_RejectsArchiveContainingSecretsEntry()
    {
        using var sandbox = new TempSandbox("secrets-entry");
        var paths = SpawnPaths.CreateIsolated(sandbox.SubDir("data"), workspaceRootHint: sandbox.Root);
        paths.EnsureDirectoriesExist();
        await using var db = new SpawnDatabase(paths);
        await db.InitializeAsync();

        string zipPath = Path.Combine(sandbox.Root, "with-secrets.zip");
        var svc = new UserDataBackupService(paths, db);
        Assert.True((await svc.ExportBackupAsync(zipPath)).Succeeded);

        // Inject a secrets/*.sec entry into the archive.
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Update))
        {
            ZipArchiveEntry secretEntry = archive.CreateEntry("secrets/steam-web-api.sec");
            await using Stream s = secretEntry.Open();
            await s.WriteAsync(new byte[] { 1, 2, 3, 4 });
        }

        UserDataBackupInspectionResult insp = await svc.InspectBackupAsync(zipPath);
        Assert.False(insp.IsValid);
        Assert.Contains("secrets", insp.TechnicalDetails ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        UserDataImportResult imp = await svc.ImportBackupAsync(zipPath);
        Assert.False(imp.Succeeded);
    }

    [Fact]
    public async Task InspectAndImport_RejectsMissingManifestAndTamperedSha256()
    {
        using var sandbox = new TempSandbox("tampered");
        var paths = SpawnPaths.CreateIsolated(sandbox.SubDir("data"), workspaceRootHint: sandbox.Root);
        paths.EnsureDirectoriesExist();
        await using var db = new SpawnDatabase(paths);
        await db.InitializeAsync();
        await File.WriteAllBytesAsync(Path.Combine(paths.ConfigDirectory, "custom_toast.wav"), [1, 2, 3, 4, 5, 6, 7, 8]);

        var svc = new UserDataBackupService(paths, db);

        // 1. Missing manifest.json
        string noManifestZip = Path.Combine(sandbox.Root, "no-manifest.zip");
        using (var archive = ZipFile.Open(noManifestZip, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = archive.CreateEntry(UserDataBackupConstants.CustomToastWavEntryPath);
            await using Stream s = entry.Open();
            await s.WriteAsync(new byte[] { 1, 2, 3, 4 });
        }

        Assert.False((await svc.InspectBackupAsync(noManifestZip)).IsValid);
        Assert.False((await svc.ImportBackupAsync(noManifestZip)).Succeeded);

        // 2. Tampered file payload with unchanged manifest SHA-256
        string tamperedZip = Path.Combine(sandbox.Root, "tampered.zip");
        Assert.True((await svc.ExportBackupAsync(tamperedZip)).Succeeded);

        using (var archive = ZipFile.Open(tamperedZip, ZipArchiveMode.Update))
        {
            archive.GetEntry(UserDataBackupConstants.CustomToastWavEntryPath)!.Delete();
            ZipArchiveEntry replaced = archive.CreateEntry(UserDataBackupConstants.CustomToastWavEntryPath);
            await using Stream s = replaced.Open();
            await s.WriteAsync(new byte[] { 9, 9, 9, 9, 9, 9, 9, 9 });
        }

        UserDataBackupInspectionResult insp = await svc.InspectBackupAsync(tamperedZip);
        Assert.False(insp.IsValid);
        Assert.Contains("Integrity mismatch", insp.TechnicalDetails ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        UserDataImportResult imp = await svc.ImportBackupAsync(tamperedZip);
        Assert.False(imp.Succeeded);
    }

    [Fact]
    public async Task Import_RejectsCorruptedCasChunkBlake3_BeforeTouchingLiveDatabase()
    {
        using var sandbox = new TempSandbox("bad-chunk-blake3");
        var srcPaths = SpawnPaths.CreateIsolated(sandbox.SubDir("src"), workspaceRootHint: sandbox.Root);
        var dstPaths = SpawnPaths.CreateIsolated(sandbox.SubDir("dst"), workspaceRootHint: sandbox.Root);
        srcPaths.EnsureDirectoriesExist();
        dstPaths.EnsureDirectoriesExist();

        await using var srcDb = new SpawnDatabase(srcPaths);
        await srcDb.InitializeAsync();
        await srcDb.UpsertGameAsync(new GameRecord
        {
            GameId = "incoming-bad-chunk",
            Title = "Incoming",
            SortTitle = "Incoming",
            InstallDir = Path.Combine(sandbox.Root, "Inc"),
            ExecutableRelPath = "inc.exe",
        });

        // Create a valid archive first.
        string zipPath = Path.Combine(sandbox.Root, "bad-chunk.zip");
        var srcSvc = new UserDataBackupService(srcPaths, srcDb);
        Assert.True((await srcSvc.ExportBackupAsync(zipPath)).Succeeded);

        // Craft a valid Zstd compressed payload whose raw BLAKE3 does NOT match its chunk filename hash,
        // and update manifest.json so SHA-256 passes while BLAKE3 verification MUST fail!
        string fakeHash = new('a', 64);
        string chunkArchivePath = $"vault/Chunks/aa/aa/{fakeHash}.zst";
        byte[] compressedWrongPayload;
        using (var compressor = new Compressor(3))
        {
            compressedWrongPayload = compressor.Wrap("this-does-not-hash-to-all-a"u8).ToArray();
        }

        string chunkSha256 = Convert.ToHexStringLower(SHA256.HashData(compressedWrongPayload));
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Update))
        {
            ZipArchiveEntry manifestEntry = archive.GetEntry(UserDataBackupConstants.ManifestEntryPath)!;
            UserDataBackupManifest manifest;
            await using (Stream ms = manifestEntry.Open())
            {
                manifest = (await JsonSerializer.DeserializeAsync<UserDataBackupManifest>(ms, ManifestJsonOptions))!;
            }

            ZipArchiveEntry chunkEntry = archive.CreateEntry(chunkArchivePath, CompressionLevel.NoCompression);
            await using (Stream cs = chunkEntry.Open())
            {
                await cs.WriteAsync(compressedWrongPayload);
            }

            var updatedFiles = manifest.Files.ToList();
            updatedFiles.Add(new UserDataBackupManifestEntry
            {
                RelativePath = chunkArchivePath,
                SizeBytes = compressedWrongPayload.Length,
                Sha256 = chunkSha256,
            });

            UserDataBackupManifest updatedManifest = manifest with { Files = updatedFiles };
            manifestEntry.Delete();
            ZipArchiveEntry newManifest = archive.CreateEntry(UserDataBackupConstants.ManifestEntryPath);
            await using Stream nms = newManifest.Open();
            await nms.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(updatedManifest, ManifestJsonOptions)));
        }

        await using var dstDb = new SpawnDatabase(dstPaths);
        await dstDb.InitializeAsync();
        await dstDb.UpsertGameAsync(new GameRecord
        {
            GameId = "keep-original",
            Title = "Original",
            SortTitle = "Original",
            InstallDir = Path.Combine(sandbox.Root, "Orig"),
            ExecutableRelPath = "orig.exe",
        });

        var dstSvc = new UserDataBackupService(dstPaths, dstDb);
        UserDataImportResult imp = await dstSvc.ImportBackupAsync(zipPath);
        Assert.False(imp.Succeeded);
        Assert.Contains("BLAKE3", imp.TechnicalDetails ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Live target DB must remain untouched.
        Assert.NotNull(await dstDb.GetGameByIdAsync("keep-original"));
        Assert.Null(await dstDb.GetGameByIdAsync("incoming-bad-chunk"));
    }

    [Fact]
    public async Task InspectAndImport_RejectsFutureSchemaVersion()
    {
        using var sandbox = new TempSandbox("future-schema");
        var paths = SpawnPaths.CreateIsolated(sandbox.SubDir("data"), workspaceRootHint: sandbox.Root);
        paths.EnsureDirectoriesExist();
        await using var db = new SpawnDatabase(paths);
        await db.InitializeAsync();

        string zipPath = Path.Combine(sandbox.Root, "future-schema.zip");
        var svc = new UserDataBackupService(paths, db);
        Assert.True((await svc.ExportBackupAsync(zipPath)).Succeeded);

        // Rewrite manifest.json with schemaVersion = CurrentSchemaVersion + 1.
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Update))
        {
            ZipArchiveEntry manifestEntry = archive.GetEntry(UserDataBackupConstants.ManifestEntryPath)!;
            UserDataBackupManifest manifest;
            await using (Stream ms = manifestEntry.Open())
            {
                manifest = (await JsonSerializer.DeserializeAsync<UserDataBackupManifest>(ms, ManifestJsonOptions))!;
            }

            UserDataBackupManifest futureManifest = manifest with { SchemaVersion = SpawnDatabase.CurrentSchemaVersion + 1 };
            manifestEntry.Delete();
            ZipArchiveEntry replaced = archive.CreateEntry(UserDataBackupConstants.ManifestEntryPath);
            await using Stream os = replaced.Open();
            await os.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(futureManifest, ManifestJsonOptions)));
        }

        UserDataBackupInspectionResult insp = await svc.InspectBackupAsync(zipPath);
        Assert.False(insp.IsValid);
        Assert.False(insp.IsSchemaCompatible);
        Assert.Equal(SpawnDatabase.CurrentSchemaVersion + 1, insp.SchemaVersion);

        UserDataImportResult imp = await svc.ImportBackupAsync(zipPath);
        Assert.False(imp.Succeeded);
    }

    [Fact]
    public async Task Import_RejectsWhenBusyGuardReportsActiveSession()
    {
        using var sandbox = new TempSandbox("busy-guard");
        var paths = SpawnPaths.CreateIsolated(sandbox.SubDir("data"), workspaceRootHint: sandbox.Root);
        paths.EnsureDirectoriesExist();
        await using var db = new SpawnDatabase(paths);
        await db.InitializeAsync();

        string zipPath = Path.Combine(sandbox.Root, "valid.zip");
        var exportSvc = new UserDataBackupService(paths, db);
        Assert.True((await exportSvc.ExportBackupAsync(zipPath)).Succeeded);

        var busySvc = new UserDataBackupService(
            paths,
            db,
            busyStateProvider: () => new UserDataBackupBusyState(
                IsBusy: true,
                Reason: "当前有游戏正在运行，请先关闭游戏后再导入备份包。",
                TechnicalReason: "Simulated active game session"));

        UserDataImportResult imp = await busySvc.ImportBackupAsync(zipPath);
        Assert.False(imp.Succeeded);
        Assert.Contains("游戏正在运行", imp.Message, StringComparison.Ordinal);
        Assert.Null(imp.PreImportBackupPath);
    }

    [Fact]
    public async Task Import_RollsBackDatabaseCleanly_WhenMidSwapFileWriteFails()
    {
        using var sandbox = new TempSandbox("rollback");
        var srcPaths = SpawnPaths.CreateIsolated(sandbox.SubDir("src"), workspaceRootHint: sandbox.Root);
        var dstPaths = SpawnPaths.CreateIsolated(sandbox.SubDir("dst"), workspaceRootHint: sandbox.Root);
        srcPaths.EnsureDirectoriesExist();
        dstPaths.EnsureDirectoriesExist();

        await using var srcDb = new SpawnDatabase(srcPaths);
        await srcDb.InitializeAsync();
        await srcDb.UpsertGameAsync(new GameRecord
        {
            GameId = "incoming-game",
            Title = "Incoming From Backup",
            SortTitle = "Incoming From Backup",
            InstallDir = Path.Combine(sandbox.Root, "Incoming"),
            ExecutableRelPath = "in.exe",
        });
        await File.WriteAllBytesAsync(
            Path.Combine(srcPaths.ConfigDirectory, "custom_toast.wav"),
            Encoding.ASCII.GetBytes("NEW-WAV-PAYLOAD"));

        string zipPath = Path.Combine(sandbox.Root, "rollback-source.zip");
        var srcSvc = new UserDataBackupService(srcPaths, srcDb);
        Assert.True((await srcSvc.ExportBackupAsync(zipPath)).Succeeded);

        // Prepare target with existing game + locked custom_toast.wav so swap fails AFTER db/spawn.db replacement!
        await using var dstDb = new SpawnDatabase(dstPaths);
        await dstDb.InitializeAsync();
        await dstDb.UpsertGameAsync(new GameRecord
        {
            GameId = "original-game",
            Title = "Original Target Game",
            SortTitle = "Original Target Game",
            InstallDir = Path.Combine(sandbox.Root, "Original"),
            ExecutableRelPath = "orig.exe",
        });

        string targetWavPath = Path.Combine(dstPaths.ConfigDirectory, "custom_toast.wav");
        byte[] originalWavBytes = Encoding.ASCII.GetBytes("ORIGINAL-WAV-PAYLOAD");
        await File.WriteAllBytesAsync(targetWavPath, originalWavBytes);

        var dstSvc = new UserDataBackupService(dstPaths, dstDb);
        UserDataImportResult imp;
        using (new FileStream(targetWavPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            imp = await dstSvc.ImportBackupAsync(zipPath);
        }

        Assert.False(imp.Succeeded);
        Assert.True(imp.RolledBack, imp.TechnicalDetails);
        Assert.False(string.IsNullOrWhiteSpace(imp.PreImportBackupPath));
        Assert.True(File.Exists(imp.PreImportBackupPath!));

        // Verify original DB row is fully restored and incoming row is absent.
        Assert.NotNull(await dstDb.GetGameByIdAsync("original-game"));
        Assert.Null(await dstDb.GetGameByIdAsync("incoming-game"));
        Assert.Equal(originalWavBytes, await File.ReadAllBytesAsync(targetWavPath));
    }

    [Fact]
    public async Task InspectAndImport_RejectsManifestIntegerOverflowTotalSize()
    {
        using var sandbox = new TempSandbox("int-overflow");
        var paths = SpawnPaths.CreateIsolated(sandbox.SubDir("data"), workspaceRootHint: sandbox.Root);
        paths.EnsureDirectoriesExist();
        await using var db = new SpawnDatabase(paths);
        await db.InitializeAsync();
        await File.WriteAllBytesAsync(Path.Combine(paths.ConfigDirectory, "custom_toast.wav"), [1, 2, 3, 4]);

        string zipPath = Path.Combine(sandbox.Root, "overflow.zip");
        var svc = new UserDataBackupService(paths, db);
        Assert.True((await svc.ExportBackupAsync(zipPath)).Succeeded);

        // Craft manifest whose entries sum past long.MaxValue (1000 + long.MaxValue wraps negative if unchecked).
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Update))
        {
            ZipArchiveEntry manifestEntry = archive.GetEntry(UserDataBackupConstants.ManifestEntryPath)!;
            UserDataBackupManifest manifest;
            await using (Stream ms = manifestEntry.Open())
            {
                manifest = (await JsonSerializer.DeserializeAsync<UserDataBackupManifest>(ms, ManifestJsonOptions))!;
            }

            List<UserDataBackupManifestEntry> poisoned = manifest.Files.Select(f =>
                string.Equals(f.RelativePath, UserDataBackupConstants.CustomToastWavEntryPath, StringComparison.Ordinal)
                    ? f with { SizeBytes = long.MaxValue }
                    : f with { SizeBytes = 1000 }).ToList();

            UserDataBackupManifest updated = manifest with { Files = poisoned };
            manifestEntry.Delete();
            ZipArchiveEntry replaced = archive.CreateEntry(UserDataBackupConstants.ManifestEntryPath);
            await using Stream os = replaced.Open();
            await os.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(updated, ManifestJsonOptions)));
        }

        UserDataBackupInspectionResult insp = await svc.InspectBackupAsync(zipPath);
        Assert.False(insp.IsValid);
        Assert.Contains("exceeds cap", insp.TechnicalDetails ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        UserDataImportResult imp = await svc.ImportBackupAsync(zipPath);
        Assert.False(imp.Succeeded);
    }

    [Fact]
    public async Task InspectAndImport_RejectsOversizedSingleCasChunkEntry()
    {
        using var sandbox = new TempSandbox("oversized-chunk");
        var paths = SpawnPaths.CreateIsolated(sandbox.SubDir("data"), workspaceRootHint: sandbox.Root);
        paths.EnsureDirectoriesExist();
        await using var db = new SpawnDatabase(paths);
        await db.InitializeAsync();

        string zipPath = Path.Combine(sandbox.Root, "oversized-chunk.zip");
        var svc = new UserDataBackupService(paths, db);
        Assert.True((await svc.ExportBackupAsync(zipPath)).Succeeded);

        string fakeHash = new('b', 64);
        string chunkArchivePath = $"vault/Chunks/bb/bb/{fakeHash}.zst";
        long oversizedDeclaredBytes = CasChunkStore.MaxDecompressedChunkBytes + (2L * 1024L * 1024L);

        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Update))
        {
            ZipArchiveEntry manifestEntry = archive.GetEntry(UserDataBackupConstants.ManifestEntryPath)!;
            UserDataBackupManifest manifest;
            await using (Stream ms = manifestEntry.Open())
            {
                manifest = (await JsonSerializer.DeserializeAsync<UserDataBackupManifest>(ms, ManifestJsonOptions))!;
            }

            ZipArchiveEntry chunkEntry = archive.CreateEntry(chunkArchivePath, CompressionLevel.NoCompression);
            await using (Stream cs = chunkEntry.Open())
            {
                await cs.WriteAsync(new byte[] { 0x28, 0xB5, 0x2F, 0xFD });
            }

            var files = manifest.Files.ToList();
            files.Add(new UserDataBackupManifestEntry
            {
                RelativePath = chunkArchivePath,
                SizeBytes = oversizedDeclaredBytes,
                Sha256 = new string('0', 64),
            });

            UserDataBackupManifest updated = manifest with { Files = files };
            manifestEntry.Delete();
            ZipArchiveEntry replaced = archive.CreateEntry(UserDataBackupConstants.ManifestEntryPath);
            await using Stream os = replaced.Open();
            await os.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(updated, ManifestJsonOptions)));
        }

        UserDataBackupInspectionResult insp = await svc.InspectBackupAsync(zipPath);
        Assert.False(insp.IsValid);
        Assert.Contains("CAS chunk size", insp.TechnicalDetails ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        UserDataImportResult imp = await svc.ImportBackupAsync(zipPath);
        Assert.False(imp.Succeeded);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("\\")]
    [InlineData("///")]
    public async Task InspectAndImport_RejectsSlashOnlyDirectoryEntry(string slashDir)
    {
        using var sandbox = new TempSandbox("slash-dir");
        var paths = SpawnPaths.CreateIsolated(sandbox.SubDir("data"), workspaceRootHint: sandbox.Root);
        paths.EnsureDirectoriesExist();
        await using var db = new SpawnDatabase(paths);
        await db.InitializeAsync();

        string zipPath = Path.Combine(sandbox.Root, "slash-dir.zip");
        var svc = new UserDataBackupService(paths, db);
        Assert.True((await svc.ExportBackupAsync(zipPath)).Succeeded);

        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Update))
        {
            _ = archive.CreateEntry(slashDir);
        }

        UserDataBackupInspectionResult insp = await svc.InspectBackupAsync(zipPath);
        Assert.False(insp.IsValid);
        Assert.Contains("slash-only", insp.TechnicalDetails ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        UserDataImportResult imp = await svc.ImportBackupAsync(zipPath);
        Assert.False(imp.Succeeded);
    }

    [Fact]
    public async Task Import_RejectsDriveQualifiedDataRootPlaceholder_BeforeTouchingLiveDatabase()
    {
        using var sandbox = new TempSandbox("rooted-token");
        var srcPaths = SpawnPaths.CreateIsolated(sandbox.SubDir("src"), workspaceRootHint: sandbox.Root);
        var dstPaths = SpawnPaths.CreateIsolated(sandbox.SubDir("dst"), workspaceRootHint: sandbox.Root);
        srcPaths.EnsureDirectoriesExist();
        dstPaths.EnsureDirectoriesExist();

        await using var srcDb = new SpawnDatabase(srcPaths);
        await srcDb.InitializeAsync();
        await srcDb.SetSettingAsync(
            AppSettingKeys.OverlayCustomSoundPath,
            $@"{UserDataBackupConstants.DataRootPlaceholder}\C:\Windows\evil.wav");

        string zipPath = Path.Combine(sandbox.Root, "rooted-token.zip");
        var srcSvc = new UserDataBackupService(srcPaths, srcDb);
        Assert.True((await srcSvc.ExportBackupAsync(zipPath)).Succeeded);

        await using var dstDb = new SpawnDatabase(dstPaths);
        await dstDb.InitializeAsync();
        await dstDb.UpsertGameAsync(new GameRecord
        {
            GameId = "stay-safe",
            Title = "Stay Safe",
            SortTitle = "Stay Safe",
            InstallDir = Path.Combine(sandbox.Root, "StaySafe"),
            ExecutableRelPath = "safe.exe",
        });

        var dstSvc = new UserDataBackupService(dstPaths, dstDb);
        UserDataImportResult imp = await dstSvc.ImportBackupAsync(zipPath);
        Assert.False(imp.Succeeded);
        Assert.Contains("drive-qualified", imp.TechnicalDetails ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(await dstDb.GetGameByIdAsync("stay-safe"));
    }

    private sealed class TempSandbox : IDisposable
    {
        public string Root { get; }

        public TempSandbox(string tag)
        {
            Root = Path.Combine(Path.GetTempPath(), $"spawn-backup-ut-{tag}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public string SubDir(string name)
        {
            string dir = Path.Combine(Root, name);
            Directory.CreateDirectory(dir);
            return dir;
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }
}
