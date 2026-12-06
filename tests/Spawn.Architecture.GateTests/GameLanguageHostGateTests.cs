using System.IO;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Host;
using Spawn.Host.ViewModels;
using Spawn.Modules.Launcher;
using Xunit;

namespace Spawn.Architecture.GateTests;

/// <summary>
/// Host DI composition and Game Properties ViewModel wiring verification for Issue #103
/// (universal game language inspection/switch/restore + engine quick launch presets + LaunchArguments clear semantics).
/// </summary>
public sealed class GameLanguageHostGateTests
{
    [Fact]
    public async Task HostDiComposition_RegistersGameLanguageService_AndWiresGamePropertiesCallbacks()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-lang-host-{Guid.NewGuid():N}");
        string dataDir = Path.Combine(tempRoot, "data");
        string gameDir = Path.Combine(tempRoot, "games", "SampleUeTitle");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(gameDir);

        try
        {
            string exeDir = Directory.CreateDirectory(Path.Combine(gameDir, "HeroProj", "Binaries", "Win64")).FullName;
            await File.WriteAllBytesAsync(Path.Combine(exeDir, "HeroProj.exe"), [0x4D, 0x5A]);
            Directory.CreateDirectory(Path.Combine(gameDir, "HeroProj", "Content"));

            string settingsDir = Directory.CreateDirectory(
                Path.Combine(gameDir, "Engine", "Binaries", "ThirdParty", "Steamworks", "Steamv151", "Win64", "steam_settings")).FullName;
            string userIniPath = Path.Combine(settingsDir, "configs.user.ini");
            byte[] originalBytes = Encoding.UTF8.GetBytes(
                "[user::general]\r\naccount_name=Player\r\nlanguage=english\r\naccount_steamid=76561198000009999\r\n");
            await File.WriteAllBytesAsync(userIniPath, originalBytes);

            var paths = SpawnPaths.CreateIsolated(dataDir, workspaceRootHint: tempRoot);
            paths.EnsureDirectoriesExist();

            var services = new ServiceCollection();
            App.RegisterHostCoreAndModuleServices(services, paths);
            await using ServiceProvider sp = services.BuildServiceProvider();

            var db = sp.GetRequiredService<SpawnDatabase>();
            await db.InitializeAsync();

            var langService = sp.GetRequiredService<IGameLanguageService>();
            var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            Assert.Same(langService, mainVm.GameLanguageService);

            var game = new GameRecord
            {
                GameId = "game-host-lang-1",
                Title = "Sample UE Title",
                SortTitle = "Sample UE Title",
                InstallDir = gameDir,
                ExecutableRelPath = @"HeroProj\Binaries\Win64\HeroProj.exe",
                PlatformSource = PlatformSource.Steamrip,
                AntiCheatTier = AntiCheatTier.Tier0,
                LaunchArguments = "-dx11 -windowed",
            };
            await db.UpsertGameAsync(game);
            await mainVm.InitializeAsync();
            mainVm.SelectLibraryGameCommand.Execute(mainVm.AllGames.Single());

            GamePropertiesEditRequest? capturedRequest = null;
            mainVm.EditGamePropertiesHandler = req =>
            {
                capturedRequest = req;
                // Simulate user clearing LaunchArguments via Game Properties dialog.
                return new GamePropertiesEditResult(
                    Title: req.Title,
                    ExecutableRelPath: req.ExecutableRelPath,
                    LaunchArguments: string.Empty,
                    SteamAppId: req.SteamAppId,
                    GogGameId: req.GogGameId,
                    CoverImagePath: req.CoverImagePath,
                    IconPath: req.IconPath);
            };

            await mainVm.EditGamePropertiesCommand.ExecuteAsync(null);

            Assert.NotNull(capturedRequest);
            Assert.NotNull(capturedRequest!.InspectGameLanguageAsync);
            Assert.NotNull(capturedRequest.SwitchGameLanguageAsync);
            Assert.NotNull(capturedRequest.RestoreGameLanguageAsync);
            Assert.NotNull(capturedRequest.LaunchGogLanguageSetupAsync);

            // Invoke the wired callbacks directly (headless, zero UI popup).
            GameLanguageInspectionResult inspected = await capturedRequest.InspectGameLanguageAsync!(CancellationToken.None);
            Assert.Equal(GameEngineKind.Unreal, inspected.DetectedEngine);
            Assert.Equal(GameLanguageSourceKind.GbeFork, inspected.PrimaryConfig?.SourceKind);
            Assert.Equal("english", inspected.CurrentLanguageCode);

            GameLanguageSwitchResult switched = await capturedRequest.SwitchGameLanguageAsync!("schinese", false, CancellationToken.None);
            Assert.True(switched.Succeeded);
            Assert.Contains("language=schinese", await File.ReadAllTextAsync(userIniPath, Encoding.UTF8), StringComparison.Ordinal);

            GameLanguageRestoreResult restored = await capturedRequest.RestoreGameLanguageAsync!(true, CancellationToken.None);
            Assert.True(restored.Succeeded);
            Assert.Equal(originalBytes, await File.ReadAllBytesAsync(userIniPath));

            // LaunchArguments cleared cleanly to null in SQLite.
            GameRecord? persisted = await db.GetGameByIdAsync(game.GameId);
            Assert.NotNull(persisted);
            Assert.Null(persisted!.LaunchArguments);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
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
}
