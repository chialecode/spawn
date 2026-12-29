using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Spawn.Contracts;
using Spawn.Core.Update;
using Xunit;

namespace Spawn.Core.UnitTests;

public sealed class PreUpdateBackupServiceTests
{
    [Fact]
    public async Task CreatePreUpdateSnapshot_BacksUpDbAndConfig_ExcludesSecretsAndCredentials_AndVerifiesIntegrity()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();
        await sandbox.Database.SetSettingAsync("ui.theme", "dark");

        // Plant benign config file + sensitive secrets & credentials that MUST be excluded.
        Directory.CreateDirectory(sandbox.Paths.ConfigDirectory);
        await File.WriteAllTextAsync(Path.Combine(sandbox.Paths.ConfigDirectory, "prefs.json"), "{\"lang\":\"zh-CN\"}\n");
        await File.WriteAllTextAsync(Path.Combine(sandbox.Paths.ConfigDirectory, "leaked.sec"), "must-not-copy");

        Directory.CreateDirectory(sandbox.Paths.SecretsDirectory);
        await File.WriteAllTextAsync(Path.Combine(sandbox.Paths.SecretsDirectory, "steam-api.sec"), "dpapi-blob");

        string credsDir = Path.Combine(sandbox.Paths.DataRoot, "credentials");
        Directory.CreateDirectory(credsDir);
        await File.WriteAllTextAsync(Path.Combine(credsDir, "sync.dpapi"), "dpapi-sync-blob");

        var backupSvc = new PreUpdateBackupService(sandbox.Paths, sandbox.Database);
        PreUpdateBackupResult result = await backupSvc.CreatePreUpdateSnapshotAsync("0.1.1", "0.1.2");

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.True(result.ExcludedSecrets);
        Assert.NotNull(result.SnapshotDirectory);
        Assert.NotNull(result.ManifestPath);
        Assert.True(Directory.Exists(result.SnapshotDirectory!));
        Assert.True(File.Exists(result.ManifestPath!));
        Assert.Equal(2, result.FileCount);

        string manifestJson = await File.ReadAllTextAsync(result.ManifestPath!, Encoding.UTF8);
        Assert.Contains("db/spawn.db", manifestJson, StringComparison.Ordinal);
        Assert.Contains("config/prefs.json", manifestJson, StringComparison.Ordinal);
        Assert.DoesNotContain("secrets/", manifestJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("steam-api.sec", manifestJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("credentials/", manifestJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sync.dpapi", manifestJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("leaked.sec", manifestJson, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(result.SnapshotDirectory!, "secrets")));
        Assert.False(Directory.Exists(Path.Combine(result.SnapshotDirectory!, "credentials")));
        Assert.False(File.Exists(Path.Combine(result.SnapshotDirectory!, "config", "leaked.sec")));

        (bool valid, string msg) = await PreUpdateBackupService.VerifySnapshotIntegrityAsync(result.SnapshotDirectory!);
        Assert.True(valid, msg);

        // Tampering 1 byte of a snapshot file must fail integrity verification.
        string copiedPrefs = Path.Combine(result.SnapshotDirectory!, "config", "prefs.json");
        await File.AppendAllTextAsync(copiedPrefs, " ");
        (bool tamperedValid, string tamperedMsg) = await PreUpdateBackupService.VerifySnapshotIntegrityAsync(result.SnapshotDirectory!);
        Assert.False(tamperedValid);
        Assert.Contains("Integrity mismatch", tamperedMsg);
    }

    [Fact]
    public async Task CreatePreUpdateSnapshot_RejectsNtfsJunctionEscapeInsideConfig_WithZeroPartialOutput()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();
        Directory.CreateDirectory(sandbox.Paths.ConfigDirectory);

        string outsideDir = Path.Combine(Path.GetTempPath(), $"spawn-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outsideDir);
        await File.WriteAllTextAsync(Path.Combine(outsideDir, "outside.txt"), "sensitive-outside");

        string junctionPath = Path.Combine(sandbox.Paths.ConfigDirectory, "escape-junction");
        try
        {
            CreateDirectoryJunction(junctionPath, outsideDir);

            var backupSvc = new PreUpdateBackupService(sandbox.Paths, sandbox.Database);
            PreUpdateBackupResult result = await backupSvc.CreatePreUpdateSnapshotAsync("0.1.1", "0.1.2");

            Assert.False(result.Succeeded);
            Assert.Equal(PreUpdateBackupResult.ErrorCodeSymlinkRejected, result.ErrorCode);
            Assert.Contains("escape-junction", result.ErrorMessage ?? string.Empty);

            // Zero committed snapshots and zero leftover staging directories.
            if (Directory.Exists(sandbox.Paths.PreUpdateBackupsDirectory))
            {
                Assert.Empty(Directory.GetDirectories(sandbox.Paths.PreUpdateBackupsDirectory));
            }
        }
        finally
        {
            if (Directory.Exists(junctionPath))
            {
                Directory.Delete(junctionPath, recursive: false);
            }

            if (Directory.Exists(outsideDir))
            {
                Directory.Delete(outsideDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CreatePreUpdateSnapshot_RejectsNtfsJunctionAtBackupsDir_WithoutCreatingSubdirOutsideDataRoot()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        string outsideDir = Path.Combine(Path.GetTempPath(), $"spawn-outside-backups-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outsideDir);

        string backupsJunction = sandbox.Paths.BackupsDirectory;
        if (Directory.Exists(backupsJunction))
        {
            Directory.Delete(backupsJunction, recursive: true);
        }

        try
        {
            CreateDirectoryJunction(backupsJunction, outsideDir);

            var backupSvc = new PreUpdateBackupService(sandbox.Paths, sandbox.Database);
            PreUpdateBackupResult result = await backupSvc.CreatePreUpdateSnapshotAsync("0.1.1", "0.1.2");

            Assert.False(result.Succeeded);
            Assert.Equal(PreUpdateBackupResult.ErrorCodeSymlinkRejected, result.ErrorCode);
            Assert.Contains("backups", result.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.False(
                Directory.Exists(Path.Combine(outsideDir, "pre-update")),
                "Pre-update backup must reject a junction at <DataRoot>\\backups BEFORE creating pre-update inside the outside target.");
            Assert.Empty(Directory.GetFileSystemEntries(outsideDir));
        }
        finally
        {
            if (Directory.Exists(backupsJunction))
            {
                Directory.Delete(backupsJunction, recursive: false);
            }

            if (Directory.Exists(outsideDir))
            {
                Directory.Delete(outsideDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task UpdateService_InstallReadyUpdate_BlocksInstallerLaunchWhenPreUpdateBackupFails()
    {
        await using var sandbox = new TestSandbox();
        await sandbox.Database.InitializeAsync();

        // Prepare a verified cached installer and pending update metadata.
        string versionDir = Path.Combine(sandbox.Paths.UpdatesCacheDirectory, "0.1.2");
        Directory.CreateDirectory(versionDir);
        string installerPath = Path.Combine(versionDir, "spawn-setup-0.1.2-x64.exe");
        byte[] installerBytes = Encoding.UTF8.GetBytes("synthetic-nsis-payload-0.1.2");
        await File.WriteAllBytesAsync(installerPath, installerBytes);
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(installerBytes));

        var staged = new PreparedUpdateDto
        {
            Version = "0.1.2",
            InstallerName = "spawn-setup-0.1.2-x64.exe",
            InstallerPath = installerPath,
            InstallerSize = installerBytes.Length,
            ExpectedSha256 = sha256,
            PublishedUtc = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
            PreparedAtUtc = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
        };
        await sandbox.Database.SetSettingJsonAsync(UpdateSettingKeys.PendingUpdateJson, staged);

        var failingBackup = new FailingPreUpdateBackupService(
            PreUpdateBackupResult.ErrorCodeSymlinkRejected,
            "Symlink rejected\x1b[31m");
        var quitCalled = false;
        var launcherCalled = false;

        await using var service = new UpdateService(
            sandbox.Paths,
            sandbox.Database,
            new AlwaysIdleEvaluator(),
            new DelegateQuitCoordinator(() => quitCalled = true),
            new DelegateInstallerLauncher(() => launcherCalled = true),
            TimeProvider.System,
            new UpdateServiceOptions
            {
                ChannelOverride = "release",
                ManifestUri = new Uri("https://updates.example.invalid/latest.json"),
                CurrentVersionOverride = "0.1.1",
            },
            preUpdateBackupService: failingBackup);

        await service.InitializeAsync();
        Assert.Equal(UpdateServiceState.ReadyToInstall, service.CurrentSnapshot.State);

        UpdateInstallResult installResult = await service.InstallReadyUpdateAsync(UpdateTriggerKind.Manual);

        Assert.False(installResult.Succeeded);
        Assert.Contains(PreUpdateBackupResult.ErrorCodeSymlinkRejected, installResult.Message, StringComparison.Ordinal);
        Assert.DoesNotContain('\x1b', installResult.Message);
        Assert.Contains("\\u001b", installResult.Message, StringComparison.Ordinal);
        Assert.False(quitCalled, "Quit coordinator must not be called when pre-update backup fails.");
        Assert.False(launcherCalled, "Silent installer must not be launched when pre-update backup fails.");
    }

    private static void CreateDirectoryJunction(string junctionPath, string targetDir)
    {
        string comSpec = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = comSpec,
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetDir}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        Assert.NotNull(proc);
        proc!.WaitForExit(10_000);
        Assert.Equal(0, proc.ExitCode);
    }

    private sealed class FailingPreUpdateBackupService(string errorCode, string errorMessage) : IPreUpdateBackupService
    {
        public Task<PreUpdateBackupResult> CreatePreUpdateSnapshotAsync(
            string fromVersion,
            string toVersion,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new PreUpdateBackupResult
            {
                Succeeded = false,
                ExcludedSecrets = true,
                ErrorCode = errorCode,
                ErrorMessage = errorMessage,
            });
    }

    private sealed class AlwaysIdleEvaluator : IUpdateIdleEvaluator
    {
        public UpdateIdleSnapshot Evaluate() => new() { IsMainWindowOpen = false };
    }

    private sealed class DelegateQuitCoordinator(Action onQuit) : IUpdateQuitCoordinator
    {
        public Task RequestQuitForUpdateAsync(string restartReason, CancellationToken cancellationToken = default)
        {
            onQuit();
            return Task.CompletedTask;
        }

        public Task AbortDeferredShutdownAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void CompleteDeferredShutdown() { }
    }

    private sealed class DelegateInstallerLauncher(Action onLaunch) : IUpdateInstallerLauncher
    {
        public bool LaunchSilentInstaller(string installerPath, string arguments, out string? errorMessage)
        {
            onLaunch();
            errorMessage = null;
            return true;
        }
    }
}
