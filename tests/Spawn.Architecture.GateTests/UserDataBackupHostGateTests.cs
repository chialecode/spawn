using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Core.Update;
using Spawn.Host;
using Spawn.Host.ViewModels;
using Xunit;

namespace Spawn.Architecture.GateTests;

/// <summary>
/// Host DI composition, SettingsViewModel export/import wiring, runtime busy guard,
/// and D-37 player-language / TypeScale compliance gates for Issue #108.
/// </summary>
public sealed class UserDataBackupHostGateTests
{
    private static readonly string[] BannedPlayerJargon =
    [
        "SQLite", "WAL", "DPAPI", "BLAKE3", "SHA-256", "JSON",
        "spawn.db", "快照", "回滚", "沙箱", "哈希",
    ];

    [Fact]
    public async Task HostDiComposition_RegistersUserDataBackupService_AndWiresSettingsCommandsHeadless()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-backup-host-{Guid.NewGuid():N}");
        string dataDir = Path.Combine(tempRoot, "data");
        string archivePath = Path.Combine(tempRoot, "exports", "host-backup.zip");
        Directory.CreateDirectory(dataDir);

        try
        {
            var paths = SpawnPaths.CreateIsolated(dataDir, workspaceRootHint: tempRoot);
            paths.EnsureDirectoriesExist();

            var services = new ServiceCollection();
            App.RegisterHostCoreAndModuleServices(services, paths);
            await using ServiceProvider sp = services.BuildServiceProvider();

            var db = sp.GetRequiredService<SpawnDatabase>();
            await db.InitializeAsync();

            var backupService = sp.GetRequiredService<IUserDataBackupService>();
            var settingsVm = sp.GetRequiredService<SettingsViewModel>();
            Assert.Same(backupService, settingsVm.UserDataBackupService);

            await db.UpsertGameAsync(new GameRecord
            {
                GameId = "host-backup-game-1",
                Title = "Backup Roundtrip Title",
                SortTitle = "Backup Roundtrip Title",
                InstallDir = Path.Combine(tempRoot, "Games", "BackupRoundtrip"),
                ExecutableRelPath = "game.exe",
            });
            await db.SetSettingAsync(AppSettingKeys.UiTheme, "Dark");

            // Wire headless dialog callbacks (zero GUI popups).
            string? capturedSuggestedFileName = null;
            settingsVm.SaveBackupArchiveFilePickerHandler = suggested =>
            {
                capturedSuggestedFileName = suggested;
                return archivePath;
            };

            await settingsVm.ExportUserDataBackupCommand.ExecuteAsync(null);

            Assert.NotNull(capturedSuggestedFileName);
            Assert.Matches(@"^spawn-backup-\d{8}-\d{4}\.zip$", capturedSuggestedFileName!);
            Assert.True(File.Exists(archivePath));
            Assert.False(settingsVm.UserDataBackupStatusIsError);
            Assert.Contains("已跳过本机密钥与可重新下载的缓存", settingsVm.UserDataBackupStatusText, StringComparison.Ordinal);
            AssertPlayerFriendlyCopy(settingsVm.UserDataBackupStatusText);

            // Mutate live DB to verify import restores exported state.
            await db.DeleteGameAsync("host-backup-game-1");
            Assert.Null(await db.GetGameByIdAsync("host-backup-game-1"));

            ShellConfirmPrompt? capturedConfirmPrompt = null;
            UserDataImportResult? capturedCompletedResult = null;
            settingsVm.OpenBackupArchiveFilePickerHandler = () => archivePath;
            settingsVm.ConfirmPromptHandler = prompt =>
            {
                capturedConfirmPrompt = prompt;
                return true;
            };
            settingsVm.ImportCompletedNoticeHandler = res => capturedCompletedResult = res;

            await settingsVm.ImportUserDataBackupCommand.ExecuteAsync(null);

            Assert.NotNull(capturedConfirmPrompt);
            AssertPlayerFriendlyCopy(capturedConfirmPrompt!.Title);
            AssertPlayerFriendlyCopy(capturedConfirmPrompt.Message);
            Assert.Contains("API 密钥", capturedConfirmPrompt.Message, StringComparison.Ordinal);

            Assert.NotNull(capturedCompletedResult);
            Assert.True(capturedCompletedResult!.Succeeded, capturedCompletedResult.TechnicalDetails);
            Assert.True(capturedCompletedResult.RestartRecommended);
            AssertPlayerFriendlyCopy(settingsVm.UserDataBackupStatusText);

            GameRecord? restoredGame = await db.GetGameByIdAsync("host-backup-game-1");
            Assert.NotNull(restoredGame);
            Assert.Equal("Backup Roundtrip Title", restoredGame!.Title);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Fact]
    public async Task HostDiBusyGuard_BlocksBackupImport_WhileSaveActivityIsRunning()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-backup-busy-{Guid.NewGuid():N}");
        string dataDir = Path.Combine(tempRoot, "data");
        string archivePath = Path.Combine(tempRoot, "busy-test.zip");
        Directory.CreateDirectory(dataDir);

        try
        {
            var paths = SpawnPaths.CreateIsolated(dataDir, workspaceRootHint: tempRoot);
            paths.EnsureDirectoriesExist();

            var services = new ServiceCollection();
            App.RegisterHostCoreAndModuleServices(services, paths);
            await using ServiceProvider sp = services.BuildServiceProvider();

            var db = sp.GetRequiredService<SpawnDatabase>();
            await db.InitializeAsync();

            var backupService = sp.GetRequiredService<IUserDataBackupService>();
            var activityTracker = sp.GetRequiredService<UpdateActivityTracker>();

            UserDataExportResult exp = await backupService.ExportBackupAsync(archivePath);
            Assert.True(exp.Succeeded);

            using (activityTracker.BeginSaveSnapshotOrRollback())
            {
                UserDataImportResult blocked = await backupService.ImportBackupAsync(archivePath);
                Assert.False(blocked.Succeeded);
                AssertPlayerFriendlyCopy(blocked.Message);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Theory]
    [InlineData(UpdateServiceState.Checking)]
    [InlineData(UpdateServiceState.Downloading)]
    [InlineData(UpdateServiceState.Installing)]
    public async Task HostDiBusyGuard_BlocksBackupImport_WhileUpdateIsActive(UpdateServiceState activeState)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-backup-upd-busy-{Guid.NewGuid():N}");
        string dataDir = Path.Combine(tempRoot, "data");
        string archivePath = Path.Combine(tempRoot, "upd-busy-test.zip");
        Directory.CreateDirectory(dataDir);

        try
        {
            var paths = SpawnPaths.CreateIsolated(dataDir, workspaceRootHint: tempRoot);
            paths.EnsureDirectoriesExist();

            var stubUpdater = new StubUpdateService(activeState);
            var services = new ServiceCollection();
            App.RegisterHostCoreAndModuleServices(services, paths);
            services.Replace(ServiceDescriptor.Singleton<IUpdateService>(stubUpdater));
            await using ServiceProvider sp = services.BuildServiceProvider();

            var db = sp.GetRequiredService<SpawnDatabase>();
            await db.InitializeAsync();

            var backupService = sp.GetRequiredService<IUserDataBackupService>();
            UserDataExportResult exp = await backupService.ExportBackupAsync(archivePath);
            Assert.True(exp.Succeeded);

            UserDataImportResult blocked = await backupService.ImportBackupAsync(archivePath);
            Assert.False(blocked.Succeeded);
            Assert.Contains("更新", blocked.Message, StringComparison.Ordinal);
            AssertPlayerFriendlyCopy(blocked.Message);

            // Once updater returns to Idle, import is allowed again.
            stubUpdater.SetState(UpdateServiceState.Idle);
            UserDataImportResult allowed = await backupService.ImportBackupAsync(archivePath);
            Assert.True(allowed.Succeeded, allowed.TechnicalDetails);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Fact]
    public async Task SettingsViewModelImport_FailsClosed_WhenConfirmPromptHandlerIsUnset()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-backup-failclosed-{Guid.NewGuid():N}");
        string dataDir = Path.Combine(tempRoot, "data");
        string archivePath = Path.Combine(tempRoot, "failclosed.zip");
        Directory.CreateDirectory(dataDir);

        try
        {
            var paths = SpawnPaths.CreateIsolated(dataDir, workspaceRootHint: tempRoot);
            paths.EnsureDirectoriesExist();

            var services = new ServiceCollection();
            App.RegisterHostCoreAndModuleServices(services, paths);
            await using ServiceProvider sp = services.BuildServiceProvider();

            var db = sp.GetRequiredService<SpawnDatabase>();
            await db.InitializeAsync();
            await db.UpsertGameAsync(new GameRecord
            {
                GameId = "before-export",
                Title = "Before Export",
                SortTitle = "Before Export",
                InstallDir = Path.Combine(tempRoot, "Games", "Before"),
                ExecutableRelPath = "before.exe",
            });

            var settingsVm = sp.GetRequiredService<SettingsViewModel>();
            UserDataExportResult exp = await settingsVm.ExportUserDataBackupToPathAsync(archivePath);
            Assert.True(exp.Succeeded);

            await db.DeleteGameAsync("before-export");
            settingsVm.OpenBackupArchiveFilePickerHandler = () => archivePath;
            settingsVm.ConfirmPromptHandler = null;

            await settingsVm.ImportUserDataBackupCommand.ExecuteAsync(null);

            // Fail-closed: no confirmation handler means import must NOT proceed.
            Assert.Null(await db.GetGameByIdAsync("before-export"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Fact]
    public void SettingsBackupCardXaml_BindsCommandsUsesTypeScaleAndPlayerCopy()
    {
        string repoRoot = LocateRepositoryRoot();
        string mainWindowXamlPath = Path.Combine(repoRoot, "src", "Spawn.Host", "Views", "MainWindow.xaml");
        string xaml = File.ReadAllText(mainWindowXamlPath, Encoding.UTF8);

        Assert.Contains("Text=\"数据备份与迁移\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"导出备份包…\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"导入备份包…\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding ExportUserDataBackupCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding ImportUserDataBackupCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding UserDataBackupTechnicalDetailsText}\"", xaml, StringComparison.Ordinal);

        // Verify the backup card slice contains zero literal FontSize numbers.
        int startIdx = xaml.IndexOf("<!-- User Data Backup & Migration (#108) -->", StringComparison.Ordinal);
        Assert.True(startIdx > 0, "Expected User Data Backup & Migration XAML block in MainWindow.xaml.");
        int endIdx = xaml.IndexOf("<!-- Advanced options (#84)", startIdx, StringComparison.Ordinal);
        Assert.True(endIdx > startIdx, "Expected Advanced options expander following User Data Backup card.");

        string cardSlice = xaml[startIdx..endIdx];
        Assert.DoesNotMatch(new Regex("FontSize=\"[0-9]"), cardSlice);
        Assert.Contains("helpers:TechnicalDetail.Only=\"True\"", cardSlice, StringComparison.Ordinal);
    }

    private static void AssertPlayerFriendlyCopy(string text)
    {
        Assert.False(string.IsNullOrWhiteSpace(text));
        foreach (string banned in BannedPlayerJargon)
        {
            Assert.DoesNotContain(banned, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string LocateRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Spawn.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing Spawn.sln.");
    }

    private sealed class StubUpdateService : IUpdateService
    {
        private UpdateStateSnapshot _snapshot;

        public StubUpdateService(UpdateServiceState initialState)
        {
            _snapshot = new UpdateStateSnapshot { State = initialState };
        }

        public UpdateStateSnapshot CurrentSnapshot => _snapshot;

#pragma warning disable CS0067
        public event EventHandler<UpdateStateSnapshot>? StateChanged;
        public event EventHandler<UpdateUserNotificationEvent>? UserNotificationRequested;
#pragma warning restore CS0067

        public void SetState(UpdateServiceState state) =>
            _snapshot = _snapshot with { State = state };

        public Task InitializeAsync(
            bool launchedAfterUpdate = false,
            bool consumedValidUpdateMarker = false,
            string? previousVersionFromMarker = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void StartBackgroundScheduler() { }
        public Task StopBackgroundSchedulerAsync() => Task.CompletedTask;
        public Task<UpdateSettingsDto> GetSettingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new UpdateSettingsDto());
        public Task SaveSettingsAsync(UpdateSettingsDto settings, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task<UpdateCheckResult> CheckForUpdatesAsync(UpdateTriggerKind trigger, CancellationToken cancellationToken = default) =>
            Task.FromResult(new UpdateCheckResult());
        public Task<UpdateInstallResult> TryAutoInstallIfEligibleAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new UpdateInstallResult());
        public Task<UpdateInstallResult> InstallReadyUpdateAsync(UpdateTriggerKind trigger = UpdateTriggerKind.Manual, CancellationToken cancellationToken = default) =>
            Task.FromResult(new UpdateInstallResult());
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
