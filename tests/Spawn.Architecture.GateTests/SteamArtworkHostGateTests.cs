using System.Buffers.Binary;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Win32;
using SkiaSharp;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Host;
using Spawn.Host.Services;
using Spawn.Host.ViewModels;
using Spawn.Host.Views;
using Spawn.Modules.Launcher;
using Xunit;

namespace Spawn.Architecture.GateTests;

/// <summary>
/// Headless STA &amp; Host integration gate tests verifying startup artwork self-healing for already-imported Steam
/// games and clean detail-header rendering distinction between dedicated posters (<see cref="GameListItemViewModel.HasPosterCover"/>)
/// and icon-only fallbacks (<see cref="GameListItemViewModel.HasFallbackIcon"/>).
/// </summary>
[Collection(WpfStaHeadlessCollection.Name)]
public sealed class SteamArtworkHostGateTests
{
    [Fact]
    public async Task MainWindowViewModel_StartupAutoHealsAlreadyImportedSteamGameArtworkInPlace()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-steam-art-heal-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string steamRoot = Directory.CreateDirectory(Path.Combine(tempRoot, "Steam")).FullName;
            await File.WriteAllBytesAsync(Path.Combine(steamRoot, "steam.exe"), [0x4D, 0x5A]);
            string steamApps = Directory.CreateDirectory(Path.Combine(steamRoot, "steamapps")).FullName;
            string common = Directory.CreateDirectory(Path.Combine(steamApps, "common")).FullName;

            const int appId = 4115450;
            const string iconSha1 = "ce420dc458dd3d7af276f48fbaa44a05876760dc";
            string appCache = Directory.CreateDirectory(Path.Combine(steamRoot, "appcache", "librarycache", appId.ToString())).FullName;
            string capsuleHashDir = Directory.CreateDirectory(Path.Combine(appCache, "b42db0199ac5f681ea604e8a2abd62253debae38")).FullName;
            string heroHashDir = Directory.CreateDirectory(Path.Combine(appCache, "1cd52ca84a3d974c4206e9cb90231956324c5999")).FullName;
            string steamGamesDir = Directory.CreateDirectory(Path.Combine(steamRoot, "steam", "games")).FullName;

            byte[] posterBytes = CreateSolidJpegBytes(300, 450, SKColors.DarkBlue);
            byte[] heroBytes = CreateSolidJpegBytes(640, 200, SKColors.DarkSlateGray);
            byte[] hdIcon256Png = CreateSolidPngBytes(256, 256, SKColors.Firebrick);
            await File.WriteAllBytesAsync(Path.Combine(capsuleHashDir, "library_capsule_schinese.jpg"), posterBytes);
            await File.WriteAllBytesAsync(Path.Combine(heroHashDir, "library_hero_schinese.jpg"), heroBytes);
            await File.WriteAllBytesAsync(Path.Combine(appCache, iconSha1 + ".jpg"), CreateSolidJpegBytes(32, 32, SKColors.Orange));
            await File.WriteAllBytesAsync(Path.Combine(steamGamesDir, iconSha1 + ".ico"), CreateSyntheticMultiSizeIcoBytes(hdIcon256Png));

            string pbzDir = Directory.CreateDirectory(Path.Combine(common, "PBZ")).FullName;
            Directory.CreateDirectory(Path.Combine(pbzDir, "Engine"));
            string projBin = Directory.CreateDirectory(Path.Combine(pbzDir, "ProjectPBZ", "Binaries", "Win64")).FullName;
            string platSteam = Directory.CreateDirectory(Path.Combine(pbzDir, "platform", "steam")).FullName;
            await File.WriteAllBytesAsync(
                Path.Combine(projBin, "8za_v2.exe"),
                CreateSyntheticPeBytes(Subsystem.WindowsCui, includeGroupIconResource: false));
            await File.WriteAllBytesAsync(
                Path.Combine(platSteam, "PBZ.exe"),
                CreateSyntheticPeBytes(Subsystem.WindowsGui, includeGroupIconResource: false));

            await File.WriteAllTextAsync(
                Path.Combine(steamApps, $"appmanifest_{appId}.acf"),
                """
                "AppState"
                {
                    "appid" "4115450"
                    "name" "Phantom Blade Zero"
                    "StateFlags" "4"
                    "installdir" "PBZ"
                    "buildid" "26936481"
                }
                """,
                Encoding.UTF8);

            var paths = new SpawnPaths(explicitDataDir: Path.Combine(tempRoot, "data"), explicitIdentity: "spawn-dev-test");
            paths.EnsureDirectoriesExist();

            var services = new ServiceCollection();
            App.RegisterHostCoreAndModuleServices(services, paths);
            services.Replace(ServiceDescriptor.Singleton<ISteamEnvironmentProbe>(new FakeSteamProbe(steamRoot)));
            services.Replace(ServiceDescriptor.Singleton(new GameScanOptions { AllowOnlineMetadataLookup = false }));

            await using ServiceProvider sp = services.BuildServiceProvider();
            var db = sp.GetRequiredService<SpawnDatabase>();
            await db.InitializeAsync();

            // Pre-seed an already-imported broken SteamLocal record matching the pre-fix DB state.
            const string gameId = "01HOSTAUTOHEALPBZ000000001";
            string artDir = paths.GetGameArtworkDirectory(gameId);
            string staleGenericIcon = Path.Combine(artDir, "icon.png");
            await File.WriteAllBytesAsync(staleGenericIcon, CreateSolidPngBytes(256, 256, SKColors.Silver));

            await db.UpsertGameAsync(new GameRecord
            {
                GameId = gameId,
                Title = "Phantom Blade Zero",
                SortTitle = "Phantom Blade Zero",
                InstallDir = pbzDir,
                ExecutableRelPath = Path.Combine("ProjectPBZ", "Binaries", "Win64", "8za_v2.exe"),
                PlatformSource = PlatformSource.SteamLocal,
                SteamAppId = appId,
                AchievementCaptureMode = AchievementCaptureMode.SteamLocalCache,
                CoverImagePath = staleGenericIcon,
                IconPath = staleGenericIcon,
                HeroImagePath = staleGenericIcon,
                CreatedUtc = DateTimeOffset.UtcNow,
            });

            var mainVm = sp.GetRequiredService<MainWindowViewModel>();
            await mainVm.InitializeAsync();
            await mainVm.SteamLibraryAutoDetectTask;

            GameListItemViewModel pbzVm = Assert.Single(mainVm.AllGames, g => g.GameId == gameId);
            await pbzVm.PendingArtworkLoadTask;

            Assert.Equal(Path.Combine("platform", "steam", "PBZ.exe"), pbzVm.Record.ExecutableRelPath, ignoreCase: true);
            Assert.NotNull(pbzVm.Record.CoverImagePath);
            Assert.StartsWith("poster_600x900", Path.GetFileName(pbzVm.Record.CoverImagePath), StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(pbzVm.Record.IconPath);
            Assert.Equal("steam_icon.png", Path.GetFileName(pbzVm.Record.IconPath), ignoreCase: true);

            Assert.True(pbzVm.HasPosterCover);
            Assert.False(pbzVm.HasFallbackIcon);
            Assert.NotNull(pbzVm.CoverImage);
            Assert.NotNull(pbzVm.SmallIcon);
        }
        finally
        {
            TryDeleteTempDirectory(tempRoot);
        }
    }

    [Fact]
    public void MainWindow_HeadlessSta_DetailHeaderCover_DistinguishesPosterAndFallbackIconRendering()
    {
        Exception? staException = null;
        var staThread = new Thread(() =>
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-header-art-sta-{Guid.NewGuid():N}");
            string dataDir = Path.Combine(tempRoot, "data");
            Directory.CreateDirectory(dataDir);
            try
            {
                var paths = SpawnPaths.CreateIsolated(dataDir, workspaceRootHint: tempRoot);
                paths.EnsureDirectoriesExist();

                string artDir = Directory.CreateDirectory(Path.Combine(tempRoot, "sample-art")).FullName;
                string posterPath = Path.Combine(artDir, "poster_600x900.jpg");
                string iconPath = Path.Combine(artDir, "icon.png");
                File.WriteAllBytes(posterPath, CreateSolidJpegBytes(300, 450, SKColors.RoyalBlue));
                File.WriteAllBytes(iconPath, CreateSolidPngBytes(64, 64, SKColors.Orange));

                var services = new ServiceCollection();
                App.RegisterHostCoreAndModuleServices(services, paths);
                ServiceProvider sp = services.BuildServiceProvider();
                try
                {
                    var db = sp.GetRequiredService<SpawnDatabase>();
                    db.InitializeAsync().GetAwaiter().GetResult();

                    var mainVm = sp.GetRequiredService<MainWindowViewModel>();
                    using var tray = new TrayIconService();
                    var window = new MainWindow(mainVm, tray, static () => { });
                    try
                    {
                        window.Measure(new Size(1280, 800));
                        window.Arrange(new Rect(0, 0, 1280, 800));
                        window.UpdateLayout();

                        var posterImage = Assert.IsType<Image>(window.FindName("DetailHeaderPosterImage"));
                        var fallbackIconImage = Assert.IsType<Image>(window.FindName("DetailHeaderFallbackIconImage"));

                        static void FlushBindings() =>
                            Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.Background);

                        // 1. Dedicated poster cover => UniformToFill poster visible, centered fallback icon collapsed.
                        var posterGame = new GameListItemViewModel(new GameRecord
                        {
                            GameId = "01STAPOSTER000000000000001",
                            Title = "Poster Game",
                            SortTitle = "Poster Game",
                            InstallDir = tempRoot,
                            ExecutableRelPath = "Game.exe",
                            PlatformSource = PlatformSource.SteamLocal,
                            CoverImagePath = posterPath,
                            IconPath = iconPath,
                            CreatedUtc = DateTimeOffset.UtcNow,
                        });
                        posterGame.PendingArtworkLoadTask.GetAwaiter().GetResult();
                        mainVm.SelectedGame = posterGame;
                        FlushBindings();
                        window.UpdateLayout();

                        Assert.True(posterGame.HasPosterCover);
                        Assert.False(posterGame.HasFallbackIcon);
                        Assert.Equal(Visibility.Visible, posterImage.Visibility);
                        Assert.Equal(Visibility.Collapsed, fallbackIconImage.Visibility);

                        // 2. Icon-only fallback cover => UniformToFill poster collapsed, centered 52x52 fallback icon visible.
                        var iconOnlyGame = new GameListItemViewModel(new GameRecord
                        {
                            GameId = "01STAICONONLY0000000000002",
                            Title = "Icon Only Game",
                            SortTitle = "Icon Only Game",
                            InstallDir = tempRoot,
                            ExecutableRelPath = "Game.exe",
                            PlatformSource = PlatformSource.Standalone,
                            CoverImagePath = iconPath,
                            IconPath = iconPath,
                            CreatedUtc = DateTimeOffset.UtcNow,
                        });
                        iconOnlyGame.PendingArtworkLoadTask.GetAwaiter().GetResult();
                        mainVm.SelectedGame = iconOnlyGame;
                        FlushBindings();
                        window.UpdateLayout();

                        Assert.False(iconOnlyGame.HasPosterCover);
                        Assert.True(iconOnlyGame.HasFallbackIcon);
                        Assert.Equal(Visibility.Collapsed, posterImage.Visibility);
                        Assert.Equal(Visibility.Visible, fallbackIconImage.Visibility);
                    }
                    finally
                    {
                        window.PrepareForApplicationExit();
                        window.Close();
                    }
                }
                finally
                {
                    sp.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            }
            catch (Exception ex)
            {
                staException = ex;
            }
            finally
            {
                TryDeleteTempDirectory(tempRoot);
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        Assert.True(staThread.Join(TimeSpan.FromSeconds(60)), "Headless STA detail header cover test timed out.");

        if (staException is not null)
        {
            ExceptionDispatchInfo.Capture(staException).Throw();
        }
    }

    private static byte[] CreateSyntheticPeBytes(Subsystem subsystem, bool includeGroupIconResource)
    {
        byte[] buf = new byte[2048];
        Span<byte> span = buf;
        span[0] = (byte)'M';
        span[1] = (byte)'Z';
        const int peOffset = 0x80;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(0x3C, 4), peOffset);
        span[peOffset] = (byte)'P';
        span[peOffset + 1] = (byte)'E';
        int coff = peOffset + 4;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(coff, 2), 0x8664);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(coff + 2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(coff + 16, 2), 240);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(coff + 18, 2), 0x0022);
        int opt = coff + 20;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(opt, 2), 0x020B);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(opt + 32, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(opt + 36, 4), 0x0200);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(opt + 56, 4), 0x2000);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(opt + 60, 4), 0x0200);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(opt + 68, 2), (ushort)subsystem);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(opt + 108, 4), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(opt + 128, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(opt + 132, 4), 0x0060);
        int sec = opt + 240;
        Encoding.ASCII.GetBytes(".rsrc").CopyTo(span.Slice(sec, 8));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(sec + 8, 4), 0x0200);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(sec + 12, 4), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(sec + 16, 4), 0x0200);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(sec + 20, 4), 0x0200);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(sec + 36, 4), 0x40000040);
        const int rsrc = 0x200;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(rsrc + 14, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(rsrc + 16, 4), includeGroupIconResource ? 14u : 24u);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(rsrc + 20, 4), 0x8000_0018);
        int child = rsrc + 0x18;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(child + 14, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(child + 16, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(child + 20, 4), 0x30);
        return buf;
    }

    private static byte[] CreateSyntheticMultiSizeIcoBytes(byte[] embedded256Png)
    {
        byte[] smallDummy = new byte[64];
        const int offsetSmall = 6 + (2 * 16);
        int offsetLarge = offsetSmall + smallDummy.Length;
        byte[] ico = new byte[offsetLarge + embedded256Png.Length];
        Span<byte> span = ico;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4, 2), 2);
        span[6] = 16;
        span[7] = 16;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(12, 2), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(14, 4), (uint)smallDummy.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(18, 4), (uint)offsetSmall);
        span[22] = 0;
        span[23] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(28, 2), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(30, 4), (uint)embedded256Png.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(34, 4), (uint)offsetLarge);
        smallDummy.CopyTo(span.Slice(offsetSmall));
        embedded256Png.CopyTo(span.Slice(offsetLarge));
        return ico;
    }

    private static byte[] CreateSolidPngBytes(int width, int height, SKColor color)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(color);
        }

        using var img = SKImage.FromBitmap(bmp);
        using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static byte[] CreateSolidJpegBytes(int width, int height, SKColor color)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(color);
        }

        using var img = SKImage.FromBitmap(bmp);
        using var encoded = img.Encode(SKEncodedImageFormat.Jpeg, 90);
        return encoded.ToArray();
    }

    private static void TryDeleteTempDirectory(string dir)
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private sealed class FakeSteamProbe(string steamRoot) : ISteamEnvironmentProbe
    {
        public string? ReadRegistryString(RegistryHive hive, RegistryView view, string subKeyPath, string valueName)
        {
            if (hive == RegistryHive.CurrentUser
                && string.Equals(subKeyPath, @"Software\Valve\Steam", StringComparison.OrdinalIgnoreCase)
                && string.Equals(valueName, "SteamPath", StringComparison.OrdinalIgnoreCase))
            {
                return steamRoot;
            }

            return null;
        }

        public int? ReadRegistryDword(RegistryHive hive, RegistryView view, string subKeyPath, string valueName) => null;
        public bool DirectoryExists(string path) => !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);
        public bool FileExists(string path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        public IEnumerable<string> EnumerateDirectories(string path) => Directory.Exists(path) ? Directory.EnumerateDirectories(path) : [];
        public string? TryReadAllText(string path) => File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
        public DateTimeOffset? TryGetLastWriteTimeUtc(string path) => null;
        public string GetFolderPath(Environment.SpecialFolder folder) => string.Empty;
        public bool IsSteamProcessRunning(int? candidatePid, string? expectedSteamExePath, out int? resolvedPid)
        {
            resolvedPid = null;
            return false;
        }
    }
}
