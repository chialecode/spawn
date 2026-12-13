using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Host.Controls;
using Spawn.Host.Helpers;
using Spawn.Host.Services;
using Spawn.Host.ViewModels;
using Spawn.Host.ViewModels.Saves;
using Spawn.Host.Views;
using Spawn.Host.Views.Saves;
using Spawn.Modules.Progress.Security;
using Spawn.OverlayHost.Audio;
using Spawn.OverlayHost.Views;
using Xunit;

namespace Spawn.Architecture.GateTests;

/// <summary>
/// Deterministic STA offscreen WPF <see cref="RenderTargetBitmap"/> + <see cref="PngBitmapEncoder"/>
/// visual regression &amp; layout geometry gate across <c>Spawn.Host</c> (Library, Save Time Machine
/// Git-style branch graph, and narrow responsive shell) and <c>Spawn.OverlayHost</c> (Steam / PS5 / Xbox
/// three-theme showcase).
/// <para>
/// Uses 100% synthetic temp-directory &amp; in-memory fixtures (never touches real user Steam/GOG libraries
/// and never displays a desktop window). Set <c>SPAWN_EXPORT_DOCS_SHOTS=1</c> (with optional
/// <c>SPAWN_DOCS_SHOTS_DIR</c>) to export curated PNGs into <c>docs/assets/</c>.
/// </para>
/// </summary>
[Collection(WpfStaHeadlessCollection.Name)]
public sealed class UiShotsGateTests
{
    public const string ExportEnvVar = "SPAWN_EXPORT_DOCS_SHOTS";
    public const string ExportDirEnvVar = "SPAWN_DOCS_SHOTS_DIR";

    private static readonly byte[] PngMagicSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [Fact]
    public void MainWindowLibraryView_LightAndDarkThemes_PassGeometryAndPixelVarianceAndOptionalExport()
    {
        RunOnStaThread(() =>
        {
            using var harness = SyntheticUiShotsHarness.Create();
            harness.SeedLibraryAndAchievements();
            harness.InitializeAndSelectPrimaryGame();

            double lightLuma = RenderAndAssertMainWindowScenario(
                harness,
                themeFile: "LightTheme.xaml",
                width: 1280,
                height: 860,
                scenarioLabel: "hero-library-light",
                exportFileName: "hero-library-light.png",
                scenarioAssertions: (window, outer, rail, sidebar, mainPanel) =>
                {
                    AssertLibraryShellGeometry(window, outer, rail, sidebar, mainPanel, "hero-library-light");
                });

            double darkLuma = RenderAndAssertMainWindowScenario(
                harness,
                themeFile: "DarkTheme.xaml",
                width: 1280,
                height: 860,
                scenarioLabel: "hero-library-dark",
                exportFileName: "hero-library-dark.png",
                scenarioAssertions: (window, outer, rail, sidebar, mainPanel) =>
                {
                    AssertLibraryShellGeometry(window, outer, rail, sidebar, mainPanel, "hero-library-dark");
                });

            AssertLightDarkLuminanceDistinction(lightLuma, darkLuma, "MainWindow Library View");
        });
    }

    [Fact]
    public void SaveBranchGraphView_LightAndDarkThemes_PassGeometryAndPixelVarianceAndOptionalExport()
    {
        RunOnStaThread(() =>
        {
            using var harness = SyntheticUiShotsHarness.Create();
            harness.SeedLibraryAndAchievements();
            harness.InitializeAndSelectSaveGraph();

            double lightLuma = RenderAndAssertMainWindowScenario(
                harness,
                themeFile: "LightTheme.xaml",
                width: 1320,
                height: 800,
                scenarioLabel: "save-branch-graph-light",
                exportFileName: "save-branch-graph-light.png",
                scenarioAssertions: (window, outer, rail, sidebar, mainPanel) =>
                {
                    AssertSaveWorkbenchShellGeometry(window, outer, rail, sidebar, mainPanel, "save-branch-graph-light");
                },
                minChromaticPixels: 1400);

            double darkLuma = RenderAndAssertMainWindowScenario(
                harness,
                themeFile: "DarkTheme.xaml",
                width: 1320,
                height: 800,
                scenarioLabel: "save-branch-graph-dark",
                exportFileName: "save-branch-graph-dark.png",
                scenarioAssertions: (window, outer, rail, sidebar, mainPanel) =>
                {
                    AssertSaveWorkbenchShellGeometry(window, outer, rail, sidebar, mainPanel, "save-branch-graph-dark");
                },
                minChromaticPixels: 1400);

            AssertLightDarkLuminanceDistinction(lightLuma, darkLuma, "Save Time Machine Branch Graph View");
        });
    }

    [Fact]
    public void OverlayThemesShowcase_AllThreeThemes_PassGeometryNonOverlapAndOptionalExport()
    {
        RunOnStaThread(() =>
        {
            RuntimeHelpers.RunClassConstructor(typeof(Application).TypeHandle);

            string tempIconsDir = Path.Combine(Path.GetTempPath(), $"spawn-uishots-overlay-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempIconsDir);

            try
            {
                string steamIcon = WriteSyntheticBadgeIconPng(tempIconsDir, "steam-std.png", "#1E3A5F", "#38BDF8", "I");
                string steamRareIcon = WriteSyntheticBadgeIconPng(tempIconsDir, "steam-rare.png", "#4A2C0A", "#FBBF24", "S");
                string ps5GoldIcon = WriteSyntheticBadgeIconPng(tempIconsDir, "ps5-gold.png", "#3B2806", "#F59E0B", "G");
                string xboxStdIcon = WriteSyntheticBadgeIconPng(tempIconsDir, "xbox-std.png", "#064E3B", "#34D399", "X");
                string xboxRareIcon = WriteSyntheticBadgeIconPng(tempIconsDir, "xbox-rare.png", "#3B0764", "#C084FC", "R");

                using var silentPlayer = new SynthesizedUnlockSoundPlayer(forceSilent: true);
                var overlayWindow = new OverlayToastWindow(silentPlayer);
                try
                {
                    Assert.False(overlayWindow.IsVisible);

                    (string ColumnTitle, string Subtitle, OverlayToastRequest Request, int RenderW, int RenderH)[] cards =
                    [
                        (
                            "Steam 原版主题",
                            "标准解锁 · 283×70 DIP 零夺焦滑入",
                            new OverlayToastRequest
                            {
                                GameId = "synth-ash",
                                GameTitle = "星陨遗迹：灰烬纪元",
                                AchievementApiName = "ACH_FIRST_FLAME",
                                DisplayName = "初火重燃",
                                Description = "在王城北门点燃第一座守望篝火",
                                Theme = OverlayThemeKind.Steam,
                                Position = OverlayPositionKind.BottomRight,
                                IconPath = steamIcon,
                                IsRare = false,
                                GlobalPercent = 54.2,
                                MuteSound = true,
                                SoundVolume = 0.0,
                            },
                            283,
                            70
                        ),
                        (
                            "Steam 稀有金光",
                            "全球 <10% 解锁 · 金色流光光环",
                            new OverlayToastRequest
                            {
                                GameId = "synth-ash",
                                GameTitle = "星陨遗迹：灰烬纪元",
                                AchievementApiName = "ACH_NO_HIT_VALKYRIE",
                                DisplayName = "无伤试炼大师",
                                Description = "不携带护符击败圣树深层守卫",
                                Theme = OverlayThemeKind.Steam,
                                Position = OverlayPositionKind.BottomRight,
                                IconPath = steamRareIcon,
                                IsRare = true,
                                GlobalPercent = 2.4,
                                MuteSound = true,
                                SoundVolume = 0.0,
                            },
                            283,
                            70
                        ),
                        (
                            "PS5 奖杯主题 · 金杯",
                            "按全球稀有度自动匹配铜/银/金等级",
                            new OverlayToastRequest
                            {
                                GameId = "synth-abyss",
                                GameTitle = "深渊回响：零界",
                                AchievementApiName = "ACH_ABYSS_GOLD",
                                DisplayName = "寂静星海的见证者",
                                Description = "收集全部 12 块古历残碑并解锁真结局",
                                Theme = OverlayThemeKind.Ps5Trophy,
                                Position = OverlayPositionKind.TopRight,
                                IconPath = ps5GoldIcon,
                                IsRare = true,
                                GlobalPercent = 4.8,
                                MuteSound = true,
                                SoundVolume = 0.0,
                            },
                            424,
                            132
                        ),
                        (
                            "PS5 奖杯主题 · 白金连发",
                            "100% 全收集达成自动追加白金庆祝卡",
                            new OverlayToastRequest
                            {
                                GameId = "synth-abyss",
                                GameTitle = "深渊回响：零界",
                                AchievementApiName = "SPAWN_PLATINUM",
                                DisplayName = "零界全成就白金达成",
                                Description = "《深渊回响：零界》全部 24 项奖杯已收集完毕",
                                Theme = OverlayThemeKind.Ps5Trophy,
                                Position = OverlayPositionKind.TopRight,
                                IsPlatinumCompletion = true,
                                IsRare = true,
                                GlobalPercent = 1.2,
                                MuteSound = true,
                                SoundVolume = 0.0,
                            },
                            424,
                            132
                        ),
                        (
                            "Xbox 主题 · 标准绿",
                            "常规成就采用清新翡翠绿卡片配色",
                            new OverlayToastRequest
                            {
                                GameId = "synth-dome",
                                GameTitle = "铁穹协定：断章",
                                AchievementApiName = "ACH_DOME_BREACH",
                                DisplayName = "突破外环防线",
                                Description = "首次完成轨道电梯防卫战",
                                Theme = OverlayThemeKind.XboxRare,
                                Position = OverlayPositionKind.BottomCenter,
                                IconPath = xboxStdIcon,
                                IsRare = false,
                                GlobalPercent = 38.6,
                                MuteSound = true,
                                SoundVolume = 0.0,
                            },
                            424,
                            132
                        ),
                        (
                            "Xbox 主题 · 紫钻稀有",
                            "全球 <10% 稀有成就高亮紫钻徽标",
                            new OverlayToastRequest
                            {
                                GameId = "synth-dome",
                                GameTitle = "铁穹协定：断章",
                                AchievementApiName = "ACH_DOME_RARE",
                                DisplayName = "铁穹终极协议",
                                Description = "在最高难度下以零失误通关终章",
                                Theme = OverlayThemeKind.XboxRare,
                                Position = OverlayPositionKind.BottomCenter,
                                IconPath = xboxRareIcon,
                                IsRare = true,
                                GlobalPercent = 3.1,
                                MuteSound = true,
                                SoundVolume = 0.0,
                            },
                            424,
                            132
                        ),
                    ];

                    var renderedBitmaps = new List<BitmapSource>(cards.Length);
                    foreach (var card in cards)
                    {
                        overlayWindow.PrepareForHeadlessRender(card.Request);
                        FrameworkElement stage = overlayWindow.VisualStage;
                        stage.Measure(new Size(card.RenderW, card.RenderH));
                        stage.Arrange(new Rect(0, 0, card.RenderW, card.RenderH));
                        stage.UpdateLayout();

                        AssertPositiveFiniteBounds(stage, $"OverlayStage[{card.ColumnTitle}]");
                        Assert.True(
                            stage.ActualWidth >= 280 && stage.ActualHeight >= 68,
                            $"Overlay stage [{card.ColumnTitle}] unexpected size {stage.ActualWidth}x{stage.ActualHeight}");

                        var cardRtb = new RenderTargetBitmap(card.RenderW, card.RenderH, 96.0, 96.0, PixelFormats.Pbgra32);
                        cardRtb.Render(stage);
                        AssertOverlayCardPixels(cardRtb, card.ColumnTitle);
                        cardRtb.Freeze();
                        renderedBitmaps.Add(cardRtb);
                    }

                    // Compose a crisp 2-row x 3-column showcase board (Steam | PS5 | Xbox)
                    const int boardW = 1240;
                    const int boardH = 472;

                    var board = new Border
                    {
                        Width = boardW,
                        Height = boardH,
                        Background = new LinearGradientBrush(
                            Color.FromRgb(0x11, 0x14, 0x1B),
                            Color.FromRgb(0x19, 0x1E, 0x28),
                            new Point(0, 0),
                            new Point(1, 1)),
                        BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x31, 0x40)),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(14),
                        Padding = new Thickness(28, 22, 28, 22),
                    };

                    var rootGrid = new Grid();
                    rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(18) });
                    rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

                    var headerPanel = new DockPanel { LastChildFill = false };
                    var titleStack = new StackPanel();
                    titleStack.Children.Add(new TextBlock
                    {
                        Text = "SPAWN · 独立零夺焦成就弹窗三主题预览",
                        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"),
                        FontSize = 20,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(Color.FromRgb(0xF3, 0xF4, 0xF6)),
                    });
                    titleStack.Children.Add(new TextBlock
                    {
                        Text = "Spawn.OverlayHost.exe（asInvoker · WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOPMOST）· 100% 原生 WPF 渲染",
                        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"),
                        FontSize = 12,
                        Foreground = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF)),
                        Margin = new Thickness(0, 4, 0, 0),
                    });
                    DockPanel.SetDock(titleStack, Dock.Left);
                    headerPanel.Children.Add(titleStack);

                    var badgeBorder = new Border
                    {
                        Background = new SolidColorBrush(Color.FromRgb(0x17, 0x2B, 0x4D)),
                        BorderBrush = new SolidColorBrush(Color.FromRgb(0x26, 0x43, 0x6E)),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(10, 5, 10, 5),
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = "Steam / PS5 / Xbox · 零夺焦顶置",
                            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"),
                            FontSize = 12,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA)),
                        },
                    };
                    DockPanel.SetDock(badgeBorder, Dock.Right);
                    headerPanel.Children.Add(badgeBorder);
                    Grid.SetRow(headerPanel, 0);
                    rootGrid.Children.Add(headerPanel);

                    var cardsGrid = new Grid();
                    cardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(330) });
                    cardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
                    cardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    cardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
                    cardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                    cardsGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                    cardsGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(14) });
                    cardsGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

                    var cellBorders = new List<Border>(6);
                    int[] colMap = [0, 0, 2, 2, 4, 4];
                    int[] rowMap = [0, 2, 0, 2, 0, 2];

                    for (int i = 0; i < cards.Length; i++)
                    {
                        var cell = new Border
                        {
                            Background = new SolidColorBrush(Color.FromArgb(0x88, 0x1E, 0x24, 0x30)),
                            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0x36, 0x46)),
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(10),
                            Padding = new Thickness(14, 10, 14, 10),
                        };

                        var cellStack = new DockPanel { LastChildFill = true };
                        var captionStack = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
                        captionStack.Children.Add(new TextBlock
                        {
                            Text = cards[i].ColumnTitle,
                            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"),
                            FontSize = 13,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB)),
                        });
                        captionStack.Children.Add(new TextBlock
                        {
                            Text = cards[i].Subtitle,
                            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"),
                            FontSize = 11,
                            Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8)),
                            Margin = new Thickness(0, 2, 0, 0),
                        });
                        DockPanel.SetDock(captionStack, Dock.Top);
                        cellStack.Children.Add(captionStack);

                        var previewImg = new Image
                        {
                            Source = renderedBitmaps[i],
                            Stretch = Stretch.Uniform,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                        };
                        RenderOptions.SetBitmapScalingMode(previewImg, BitmapScalingMode.HighQuality);
                        cellStack.Children.Add(previewImg);

                        cell.Child = cellStack;
                        Grid.SetColumn(cell, colMap[i]);
                        Grid.SetRow(cell, rowMap[i]);
                        cardsGrid.Children.Add(cell);
                        cellBorders.Add(cell);
                    }

                    Grid.SetRow(cardsGrid, 2);
                    rootGrid.Children.Add(cardsGrid);
                    board.Child = rootGrid;

                    board.Measure(new Size(boardW, boardH));
                    board.Arrange(new Rect(0, 0, boardW, boardH));
                    board.UpdateLayout();

                    AssertPositiveFiniteBounds(board, "OverlayShowcaseBoard");
                    AssertPositiveFiniteBounds(headerPanel, "OverlayShowcaseHeader");
                    AssertContainedWithin(headerPanel, board, "OverlayShowcaseHeader");
                    AssertContainedWithin(cardsGrid, board, "OverlayShowcaseCardsGrid");
                    AssertNonOverlapping(headerPanel, cardsGrid, board, "OverlayHeader vs CardsGrid");

                    for (int i = 0; i < cellBorders.Count; i++)
                    {
                        AssertPositiveFiniteBounds(cellBorders[i], $"OverlayCell[{i}]");
                        AssertContainedWithin(cellBorders[i], board, $"OverlayCell[{i}]");
                        for (int j = i + 1; j < cellBorders.Count; j++)
                        {
                            AssertNonOverlapping(cellBorders[i], cellBorders[j], board, $"OverlayCell[{i}] vs OverlayCell[{j}]");
                        }
                    }

                    AssertVisualTreeHealthy(board, minVisibleTextBlocks: 14, "OverlayThemesShowcase");

                    var boardRtb = new RenderTargetBitmap(boardW, boardH, 96.0, 96.0, PixelFormats.Pbgra32);
                    boardRtb.Render(board);
                    PixelStats stats = AssertNonBlankPixelVariance(boardRtb, "overlay-themes", minChromaticPixels: 2500);
                    Assert.True(stats.MeanLuma < 85.0, $"Expected dark showcase canvas mean luma < 85, got {stats.MeanLuma:0.0}");

                    byte[] pngBytes = EncodeAndValidatePng(boardRtb, "overlay-themes");
                    MaybeWriteExportPng("overlay-themes.png", pngBytes);
                }
                finally
                {
                    overlayWindow.Close();
                }
            }
            finally
            {
                TryDeleteDirectory(tempIconsDir);
            }
        });
    }

    [Fact]
    public void MainWindowNarrowViewport_ResponsiveLayout_CollapsesSidebarWithoutOverlapOrClipping()
    {
        RunOnStaThread(() =>
        {
            using var harness = SyntheticUiShotsHarness.Create();
            harness.SeedLibraryAndAchievements();
            harness.InitializeAndSelectPrimaryGame();

            _ = RenderAndAssertMainWindowScenario(
                harness,
                themeFile: "LightTheme.xaml",
                width: 840,
                height: 640,
                scenarioLabel: "narrow-responsive-840x640",
                exportFileName: null,
                scenarioAssertions: (window, outer, rail, sidebar, mainPanel) =>
                {
                    Assert.True(harness.MainVm.IsNarrowWindow, "Expected IsNarrowWindow == true at 840 DIP width.");
                    Assert.False(harness.MainVm.IsDrawerSidebarOpen, "Expected drawer sidebar closed by default.");
                    Assert.True(
                        sidebar.Visibility != Visibility.Visible || sidebar.ActualWidth <= 1.0,
                        $"Expected ContextSidebarBorder collapsed on narrow 840 DIP viewport, got Visibility={sidebar.Visibility}, ActualWidth={sidebar.ActualWidth}.");
                    Assert.True(
                        rail.ActualWidth is >= 50.0 and <= 54.0,
                        $"Expected narrow icon rail width ~52 DIP, got {rail.ActualWidth}.");
                    Assert.True(
                        mainPanel.ActualWidth >= 770.0,
                        $"Expected main panel to reclaim sidebar width (>= 770 DIP), got {mainPanel.ActualWidth}.");
                    AssertNonOverlapping(rail, mainPanel, outer, "Narrow Rail vs MainPanel");
                    AssertContainedWithin(rail, outer, "Narrow Rail");
                    AssertContainedWithin(mainPanel, outer, "Narrow MainPanel");
                });
        });
    }

    // -------------------------------------------------------------------------
    // MainWindow Offscreen Render + Geometry Verification Engine
    // -------------------------------------------------------------------------

    private static double RenderAndAssertMainWindowScenario(
        SyntheticUiShotsHarness harness,
        string themeFile,
        int width,
        int height,
        string scenarioLabel,
        string? exportFileName,
        Action<MainWindow, Border, FrameworkElement, Border, FrameworkElement> scenarioAssertions,
        int minChromaticPixels = 900)
    {
        RuntimeHelpers.RunClassConstructor(typeof(Application).TypeHandle);

        var window = new MainWindow(harness.MainVm, harness.TrayService, static () => { });
        try
        {
            Assert.False(window.IsVisible);

            // Inject requested palette dictionary (LightTheme.xaml / DarkTheme.xaml) at index 0 of Window.Resources
            // so every {DynamicResource ...} brush resolves deterministically with zero Application singleton needed.
            string hostAsm = typeof(MainWindow).Assembly.GetName().Name ?? "Spawn.Host";
            var paletteDict = new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/{hostAsm};component/Themes/{themeFile}", UriKind.Absolute),
            };
            window.Resources.MergedDictionaries.Insert(0, paletteDict);

            // Expand Window's ControlTemplate so WindowOuterBorder sits inside Window's visual tree and
            // RelativeSource AncestorType=Window bindings (e.g. PrimaryLaunchButtonText) resolve natively!
            window.Width = width;
            window.Height = height;
            harness.MainVm.UpdateViewportWidth(width);
            harness.MainVm.Saves.UpdateViewportWidth(Math.Max(600, width - 52 - 264 - 56));

            window.ApplyTemplate();
            var templateRoot = VisualTreeHelper.GetChild(window, 0) as FrameworkElement;
            Assert.NotNull(templateRoot);

            templateRoot!.Width = width;
            templateRoot.Height = height;
            templateRoot.Measure(new Size(width, height));
            templateRoot.Arrange(new Rect(0, 0, width, height));
            templateRoot.UpdateLayout();

            // Pump dispatcher once so DataTemplates, ItemsControls, and deferred bindings materialize cleanly,
            // then run a final layout pass.
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Render);
            templateRoot.Measure(new Size(width, height));
            templateRoot.Arrange(new Rect(0, 0, width, height));
            templateRoot.UpdateLayout();

            Assert.False(window.IsVisible, $"[{scenarioLabel}] Headless render must NEVER show a desktop window.");

            var outer = Assert.IsType<Border>(window.FindName("WindowOuterBorder"));
            var rootGrid = Assert.IsType<Grid>(outer.Child);
            Assert.True(rootGrid.Children.Count >= 3, $"[{scenarioLabel}] Expected 3-column root Grid.");

            var rail = Assert.IsAssignableFrom<FrameworkElement>(
                rootGrid.Children.OfType<FrameworkElement>().First(e => Grid.GetColumn(e) == 0));
            var sidebar = Assert.IsType<Border>(window.FindName("ContextSidebarBorder"));
            var mainPanel = Assert.IsAssignableFrom<FrameworkElement>(
                rootGrid.Children.OfType<Grid>().First(g => Grid.GetColumn(g) == 2));

            // Shared shell geometry assertions
            AssertPositiveFiniteBounds(outer, $"{scenarioLabel}.WindowOuterBorder");
            AssertPositiveFiniteBounds(rail, $"{scenarioLabel}.IconRail");
            AssertPositiveFiniteBounds(mainPanel, $"{scenarioLabel}.MainPanel");
            Assert.True(Math.Abs(outer.ActualWidth - width) <= 2.0, $"[{scenarioLabel}] Outer width {outer.ActualWidth} != {width}");
            Assert.True(Math.Abs(outer.ActualHeight - height) <= 2.0, $"[{scenarioLabel}] Outer height {outer.ActualHeight} != {height}");

            var guardToggle = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("GuardRailToggle"));
            var maxButton = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("MaximizeRestoreButton"));
            AssertPositiveFiniteBounds(guardToggle, $"{scenarioLabel}.GuardRailToggle");
            AssertPositiveFiniteBounds(maxButton, $"{scenarioLabel}.MaximizeRestoreButton");
            AssertContainedWithin(guardToggle, rail, $"{scenarioLabel}.GuardRailToggle");
            AssertContainedWithin(maxButton, mainPanel, $"{scenarioLabel}.MaximizeRestoreButton");
            AssertContainedWithin(maxButton, outer, $"{scenarioLabel}.MaximizeRestoreButton");

            // Main panel Top Bar (Row 0) vs Content Viewport (Row 2) non-overlap
            if (mainPanel is Grid mainGrid && mainGrid.Children.Count >= 2)
            {
                var topBar = Assert.IsAssignableFrom<FrameworkElement>(mainGrid.Children[0]);
                AssertPositiveFiniteBounds(topBar, $"{scenarioLabel}.TopBar");
                AssertContainedWithin(topBar, mainPanel, $"{scenarioLabel}.TopBar");
                Assert.True(topBar.ActualHeight is >= 48.0 and <= 56.0, $"[{scenarioLabel}] TopBar height {topBar.ActualHeight} out of range.");
            }

            // Scenario-specific geometry & containment assertions
            scenarioAssertions(window, outer, rail, sidebar, mainPanel);

            // Global visual tree health (no NaN/negative sizes, rich visible TextBlocks rendered)
            AssertVisualTreeHealthy(outer, minVisibleTextBlocks: 18, scenarioLabel);

            // Render to bitmap and assert pixel variance + PNG integrity
            var rtb = new RenderTargetBitmap(width, height, 96.0, 96.0, PixelFormats.Pbgra32);
            rtb.Render(outer);
            PixelStats stats = AssertNonBlankPixelVariance(rtb, scenarioLabel, minChromaticPixels);
            byte[] pngBytes = EncodeAndValidatePng(rtb, scenarioLabel);

            if (!string.IsNullOrWhiteSpace(exportFileName))
            {
                MaybeWriteExportPng(exportFileName, pngBytes);
            }

            return stats.MeanLuma;
        }
        finally
        {
            window.Close();
        }
    }

    private static void AssertLibraryShellGeometry(
        MainWindow window,
        Border outer,
        FrameworkElement rail,
        Border sidebar,
        FrameworkElement mainPanel,
        string label)
    {
        AssertPositiveFiniteBounds(sidebar, $"{label}.ContextSidebarBorder");
        Assert.True(rail.ActualWidth is >= 50.0 and <= 54.0, $"[{label}] Icon rail width expected ~52, got {rail.ActualWidth}.");
        Assert.True(sidebar.ActualWidth is >= 250.0 and <= 275.0, $"[{label}] Sidebar width expected ~264, got {sidebar.ActualWidth}.");
        Assert.True(mainPanel.ActualWidth >= 900.0, $"[{label}] MainPanel width expected >= 900, got {mainPanel.ActualWidth}.");

        AssertContainedWithin(rail, outer, $"{label}.IconRail");
        AssertContainedWithin(sidebar, outer, $"{label}.ContextSidebarBorder");
        AssertContainedWithin(mainPanel, outer, $"{label}.MainPanel");
        AssertNonOverlapping(rail, sidebar, outer, $"{label}.IconRail vs Sidebar");
        AssertNonOverlapping(sidebar, mainPanel, outer, $"{label}.Sidebar vs MainPanel");
        AssertNonOverlapping(rail, mainPanel, outer, $"{label}.IconRail vs MainPanel");

        var searchBox = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("LibrarySidebarSearchTextBox"));
        var posterImg = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("DetailHeaderPosterImage"));
        var headerMore = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("GameHeaderMoreToggle"));

        AssertPositiveFiniteBounds(searchBox, $"{label}.LibrarySidebarSearchTextBox");
        AssertPositiveFiniteBounds(posterImg, $"{label}.DetailHeaderPosterImage");
        AssertPositiveFiniteBounds(headerMore, $"{label}.GameHeaderMoreToggle");

        AssertContainedWithin(searchBox, sidebar, $"{label}.LibrarySidebarSearchTextBox");
        AssertContainedWithin(posterImg, mainPanel, $"{label}.DetailHeaderPosterImage");
        AssertContainedWithin(headerMore, mainPanel, $"{label}.GameHeaderMoreToggle");
        AssertNonOverlapping(posterImg, headerMore, mainPanel, $"{label}.DetailPoster vs HeaderMoreToggle");

        // Verify RelativeSource AncestorType=Window binding populated the primary launch CTA text!
        bool hasLaunchText = EnumerateVisualDescendants(mainPanel)
            .OfType<TextBlock>()
            .Any(tb => tb.Visibility == Visibility.Visible
                       && tb.ActualWidth > 0
                       && !string.IsNullOrWhiteSpace(tb.Text)
                       && tb.Text.Contains("启动", StringComparison.Ordinal));
        Assert.True(hasLaunchText, $"[{label}] Expected visible primary launch button text ('启动...') to render via AncestorType=Window binding.");
    }

    private static void AssertSaveWorkbenchShellGeometry(
        MainWindow window,
        Border outer,
        FrameworkElement rail,
        Border sidebar,
        FrameworkElement mainPanel,
        string label)
    {
        AssertPositiveFiniteBounds(sidebar, $"{label}.ContextSidebarBorder");
        AssertContainedWithin(rail, outer, $"{label}.IconRail");
        AssertContainedWithin(sidebar, outer, $"{label}.ContextSidebarBorder");
        AssertContainedWithin(mainPanel, outer, $"{label}.MainPanel");
        AssertNonOverlapping(rail, sidebar, outer, $"{label}.IconRail vs Sidebar");
        AssertNonOverlapping(sidebar, mainPanel, outer, $"{label}.Sidebar vs MainPanel");

        var saveSearchBox = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("SaveSidebarSearchTextBox"));
        AssertPositiveFiniteBounds(saveSearchBox, $"{label}.SaveSidebarSearchTextBox");
        AssertContainedWithin(saveSearchBox, sidebar, $"{label}.SaveSidebarSearchTextBox");

        SaveWorkbenchControl? activeWorkbench = EnumerateVisualDescendants(mainPanel)
            .OfType<SaveWorkbenchControl>()
            .FirstOrDefault(w => w.Visibility == Visibility.Visible
                                 && IsEffectivelyVisible(w, mainPanel)
                                 && w.ActualWidth > 0
                                 && w.ActualHeight > 0);
        Assert.NotNull(activeWorkbench);
        AssertPositiveFiniteBounds(activeWorkbench!, $"{label}.SaveWorkbenchControl");
        AssertContainedWithin(activeWorkbench!, mainPanel, $"{label}.SaveWorkbenchControl");

        var treeListBox = Assert.IsAssignableFrom<ListBox>(activeWorkbench!.FindName("SaveTreeListBox"));
        var treeSearchBox = Assert.IsAssignableFrom<FrameworkElement>(activeWorkbench.FindName("TreeSearchTextBox"));
        AssertPositiveFiniteBounds(treeListBox, $"{label}.SaveTreeListBox");
        AssertPositiveFiniteBounds(treeSearchBox, $"{label}.TreeSearchTextBox");
        AssertContainedWithin(treeListBox, activeWorkbench, $"{label}.SaveTreeListBox");
        AssertContainedWithin(treeSearchBox, activeWorkbench, $"{label}.TreeSearchTextBox");
        AssertNonOverlapping(treeSearchBox, treeListBox, activeWorkbench, $"{label}.TreeSearch vs TreeList");

        // Verify Git-style SaveGraphCellControl cells actually materialized with positive bounds
        List<SaveGraphCellControl> graphCells = EnumerateVisualDescendants(treeListBox)
            .OfType<SaveGraphCellControl>()
            .Where(c => c.ActualWidth > 0 && c.ActualHeight > 0)
            .ToList();
        Assert.True(graphCells.Count >= 5, $"[{label}] Expected >= 5 rendered SaveGraphCellControl rows, got {graphCells.Count}.");
        foreach (SaveGraphCellControl cell in graphCells)
        {
            AssertPositiveFiniteBounds(cell, $"{label}.SaveGraphCell");
            AssertContainedWithin(cell, treeListBox, $"{label}.SaveGraphCell", tolerance: 2.0);
        }
    }

    // -------------------------------------------------------------------------
    // Geometry, Visual Tree, Pixel Variance & Export Helpers
    // -------------------------------------------------------------------------

    private static void AssertPositiveFiniteBounds(FrameworkElement element, string label)
    {
        Assert.True(
            double.IsFinite(element.ActualWidth) && element.ActualWidth > 0.0,
            $"[{label}] Expected positive finite ActualWidth, got {element.ActualWidth}.");
        Assert.True(
            double.IsFinite(element.ActualHeight) && element.ActualHeight > 0.0,
            $"[{label}] Expected positive finite ActualHeight, got {element.ActualHeight}.");
        Assert.True(
            double.IsFinite(element.RenderSize.Width) && element.RenderSize.Width > 0.0,
            $"[{label}] Expected positive finite RenderSize.Width, got {element.RenderSize.Width}.");
        Assert.True(
            double.IsFinite(element.RenderSize.Height) && element.RenderSize.Height > 0.0,
            $"[{label}] Expected positive finite RenderSize.Height, got {element.RenderSize.Height}.");
    }

    private static Rect GetTransformedRect(FrameworkElement element, Visual ancestor)
    {
        GeneralTransform transform = element.TransformToVisual(ancestor);
        return transform.TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    }

    private static void AssertContainedWithin(
        FrameworkElement child,
        FrameworkElement container,
        string label,
        double tolerance = 1.5)
    {
        Rect rect = GetTransformedRect(child, container);
        Assert.True(
            double.IsFinite(rect.Left) && double.IsFinite(rect.Top) && double.IsFinite(rect.Right) && double.IsFinite(rect.Bottom),
            $"[{label}] Non-finite bounds {rect}.");
        Assert.True(
            rect.Left >= -tolerance && rect.Top >= -tolerance
            && rect.Right <= container.ActualWidth + tolerance
            && rect.Bottom <= container.ActualHeight + tolerance,
            $"[{label}] Element bounds ({rect.Left:0.0},{rect.Top:0.0}..{rect.Right:0.0},{rect.Bottom:0.0}) clipped outside container ({container.ActualWidth:0.0}x{container.ActualHeight:0.0}).");
    }

    private static void AssertNonOverlapping(
        FrameworkElement a,
        FrameworkElement b,
        Visual root,
        string label,
        double tolerance = 1.0)
    {
        Rect ra = GetTransformedRect(a, root);
        Rect rb = GetTransformedRect(b, root);
        Rect intersection = Rect.Intersect(ra, rb);
        bool overlaps = !intersection.IsEmpty
                        && intersection.Width > tolerance
                        && intersection.Height > tolerance;
        Assert.False(
            overlaps,
            $"[{label}] Overlapping layout regions detected: A={ra} vs B={rb}, overlap={intersection}.");
    }

    private static void AssertVisualTreeHealthy(FrameworkElement root, int minVisibleTextBlocks, string label)
    {
        int visibleTextBlocks = 0;
        foreach (DependencyObject node in EnumerateVisualDescendants(root))
        {
            if (node is FrameworkElement fe)
            {
                Assert.True(
                    double.IsFinite(fe.ActualWidth) && fe.ActualWidth >= 0.0,
                    $"[{label}] Invalid ActualWidth={fe.ActualWidth} on {fe.GetType().Name} ({fe.Name}).");
                Assert.True(
                    double.IsFinite(fe.ActualHeight) && fe.ActualHeight >= 0.0,
                    $"[{label}] Invalid ActualHeight={fe.ActualHeight} on {fe.GetType().Name} ({fe.Name}).");
            }

            if (node is TextBlock tb
                && tb.Visibility == Visibility.Visible
                && !string.IsNullOrWhiteSpace(tb.Text)
                && IsEffectivelyVisible(tb, root))
            {
                AssertPositiveFiniteBounds(tb, $"{label}.TextBlock('{tb.Text[..Math.Min(16, tb.Text.Length)]}')");
                visibleTextBlocks++;
            }
        }

        Assert.True(
            visibleTextBlocks >= minVisibleTextBlocks,
            $"[{label}] Expected at least {minVisibleTextBlocks} visible rendered TextBlocks, found {visibleTextBlocks}.");
    }

    private static bool IsEffectivelyVisible(DependencyObject element, DependencyObject stopAt)
    {
        DependencyObject? cur = element;
        while (cur is not null)
        {
            if (cur is UIElement ui && ui.Visibility != Visibility.Visible)
            {
                return false;
            }

            if (ReferenceEquals(cur, stopAt))
            {
                return true;
            }

            cur = VisualTreeHelper.GetParent(cur);
        }

        return true;
    }

    private static IEnumerable<DependencyObject> EnumerateVisualDescendants(DependencyObject root)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            DependencyObject current = stack.Pop();
            yield return current;

            int count = VisualTreeHelper.GetChildrenCount(current);
            for (int i = count - 1; i >= 0; i--)
            {
                stack.Push(VisualTreeHelper.GetChild(current, i));
            }
        }
    }

    private readonly record struct PixelStats(
        double AlphaCoverage,
        double MeanLuma,
        double LumaStdDev,
        int ChromaticPixels,
        int QuantizedUniqueColors);

    private static PixelStats AssertNonBlankPixelVariance(
        RenderTargetBitmap rtb,
        string label,
        int minChromaticPixels = 900)
    {
        int w = rtb.PixelWidth;
        int h = rtb.PixelHeight;
        int total = w * h;
        byte[] pixels = new byte[total * 4];
        rtb.CopyPixels(pixels, w * 4, 0);

        int opaque = 0;
        int chromatic = 0;
        double lumaSum = 0.0;
        double lumaSqSum = 0.0;
        var quantizedColors = new HashSet<int>();

        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte b = pixels[i];
            byte g = pixels[i + 1];
            byte r = pixels[i + 2];
            byte a = pixels[i + 3];

            if (a > 20)
            {
                opaque++;
            }

            double luma = (0.299 * r) + (0.587 * g) + (0.114 * b);
            lumaSum += luma;
            lumaSqSum += luma * luma;

            int chroma = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
            if (a > 20 && chroma > 35)
            {
                chromatic++;
            }

            // Sample every 4th pixel for quantized palette diversity (4-bit per channel)
            if ((i & 15) == 0)
            {
                quantizedColors.Add(((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4));
            }
        }

        double alphaCoverage = (double)opaque / total;
        double meanLuma = lumaSum / total;
        double variance = Math.Max(0.0, (lumaSqSum / total) - (meanLuma * meanLuma));
        double stdDev = Math.Sqrt(variance);

        Assert.True(alphaCoverage > 0.85, $"[{label}] Expected >85% non-transparent pixel coverage, got {alphaCoverage:P1}.");
        Assert.True(stdDev > 8.0, $"[{label}] Rendered bitmap appears blank/flat (luma stdDev={stdDev:0.00} <= 8.0).");
        Assert.True(quantizedColors.Count >= 12, $"[{label}] Expected >= 12 quantized palette buckets, got {quantizedColors.Count}.");
        Assert.True(chromatic >= minChromaticPixels, $"[{label}] Expected >= {minChromaticPixels} chromatic accent pixels, got {chromatic}.");

        return new PixelStats(alphaCoverage, meanLuma, stdDev, chromatic, quantizedColors.Count);
    }

    private static void AssertOverlayCardPixels(RenderTargetBitmap rtb, string label)
    {
        int w = rtb.PixelWidth;
        int h = rtb.PixelHeight;
        byte[] pixels = new byte[w * h * 4];
        rtb.CopyPixels(pixels, w * 4, 0);

        int nonTransparent = 0;
        double sum = 0.0;
        double sqSum = 0.0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i + 3] > 20)
            {
                nonTransparent++;
                double luma = (0.299 * pixels[i + 2]) + (0.587 * pixels[i + 1]) + (0.114 * pixels[i]);
                sum += luma;
                sqSum += luma * luma;
            }
        }

        Assert.True(nonTransparent > 2500, $"[{label}] Expected >2500 opaque pixels in overlay card, got {nonTransparent}.");
        double mean = sum / nonTransparent;
        double stdDev = Math.Sqrt(Math.Max(0.0, (sqSum / nonTransparent) - (mean * mean)));
        Assert.True(stdDev > 8.0, $"[{label}] Overlay card appears flat (luma stdDev={stdDev:0.00}).");
    }

    private static void AssertLightDarkLuminanceDistinction(double lightLuma, double darkLuma, string label)
    {
        Assert.True(lightLuma > 180.0, $"[{label}] Expected Light theme mean luma > 180, got {lightLuma:0.0}.");
        Assert.True(darkLuma < 75.0, $"[{label}] Expected Dark theme mean luma < 75, got {darkLuma:0.0}.");
        Assert.True(
            lightLuma - darkLuma > 120.0,
            $"[{label}] Expected Light vs Dark luminance delta > 120, got {lightLuma - darkLuma:0.0} (Light={lightLuma:0.0}, Dark={darkLuma:0.0}).");
    }

    private static byte[] EncodeAndValidatePng(RenderTargetBitmap rtb, string label)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        byte[] bytes = ms.ToArray();

        Assert.True(bytes.Length > 8192, $"[{label}] Encoded PNG unexpectedly tiny ({bytes.Length} bytes).");
        Assert.True(bytes.AsSpan(0, PngMagicSignature.Length).SequenceEqual(PngMagicSignature), $"[{label}] Invalid PNG header signature.");
        return bytes;
    }

    private static void MaybeWriteExportPng(string fileName, byte[] pngBytes)
    {
        string? flag = Environment.GetEnvironmentVariable(ExportEnvVar)?.Trim();
        if (!string.Equals(flag, "1", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string? customDir = Environment.GetEnvironmentVariable(ExportDirEnvVar)?.Trim();
        string targetDir = !string.IsNullOrWhiteSpace(customDir)
            ? Path.GetFullPath(customDir)
            : Path.Combine(LocateRepositoryRoot(), "docs", "assets");

        Directory.CreateDirectory(targetDir);
        string targetPath = Path.Combine(targetDir, fileName);
        File.WriteAllBytes(targetPath, pngBytes);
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

        throw new DirectoryNotFoundException("Could not locate Spawn.sln above test output directory.");
    }

    private static void RunOnStaThread(Action body)
    {
        Exception? staException = null;
        var thread = new Thread(() =>
        {
            try
            {
                body();
            }
            catch (Exception ex)
            {
                staException = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "STA UI shots gate test timed out.");

        if (staException is not null)
        {
            ExceptionDispatchInfo.Capture(staException).Throw();
        }
    }

    // -------------------------------------------------------------------------
    // Procedural Synthetic Artwork Generators (Zero Copyrighted / Real Assets)
    // -------------------------------------------------------------------------

    private static string WriteSyntheticPosterPng(
        string directory,
        string fileName,
        string topHex,
        string bottomHex,
        string accentHex,
        string emblemLetter,
        string subtitle)
    {
        const int w = 220;
        const int h = 290;
        var dv = new DrawingVisual();
        using (DrawingContext dc = dv.RenderOpen())
        {
            var bg = new LinearGradientBrush(
                (Color)ColorConverter.ConvertFromString(topHex),
                (Color)ColorConverter.ConvertFromString(bottomHex),
                new Point(0, 0),
                new Point(1, 1));
            dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));

            var accentColor = (Color)ColorConverter.ConvertFromString(accentHex);
            var glowBrush = new RadialGradientBrush(
                Color.FromArgb(0x88, accentColor.R, accentColor.G, accentColor.B),
                Color.FromArgb(0x00, accentColor.R, accentColor.G, accentColor.B));
            dc.DrawEllipse(glowBrush, null, new Point(w * 0.5, h * 0.40), 92, 92);

            var ringPen = new Pen(new SolidColorBrush(Color.FromArgb(0xCC, accentColor.R, accentColor.G, accentColor.B)), 3.0);
            dc.DrawEllipse(null, ringPen, new Point(w * 0.5, h * 0.40), 54, 54);
            dc.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)), 1.2), new Point(w * 0.5, h * 0.40), 66, 66);

            var emblem = new FormattedText(
                emblemLetter,
                System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                52,
                Brushes.White,
                1.0);
            dc.DrawText(emblem, new Point((w - emblem.Width) / 2.0, (h * 0.40) - (emblem.Height / 2.0)));

            var sub = new FormattedText(
                subtitle,
                System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                15,
                new SolidColorBrush(Color.FromArgb(0xE8, 0xFF, 0xFF, 0xFF)),
                1.0);
            dc.DrawText(sub, new Point((w - sub.Width) / 2.0, h - 56));
        }

        var rtb = new RenderTargetBitmap(w, h, 96.0, 96.0, PixelFormats.Pbgra32);
        rtb.Render(dv);
        return SaveBitmapToPng(Path.Combine(directory, fileName), rtb);
    }

    private static string WriteSyntheticBadgeIconPng(
        string directory,
        string fileName,
        string bgHex,
        string accentHex,
        string symbol,
        bool grayscale = false)
    {
        const int s = 64;
        var dv = new DrawingVisual();
        using (DrawingContext dc = dv.RenderOpen())
        {
            Color bg = grayscale ? Color.FromRgb(0x36, 0x3A, 0x42) : (Color)ColorConverter.ConvertFromString(bgHex);
            Color acc = grayscale ? Color.FromRgb(0x88, 0x90, 0x9E) : (Color)ColorConverter.ConvertFromString(accentHex);

            dc.DrawRoundedRectangle(
                new SolidColorBrush(bg),
                new Pen(new SolidColorBrush(acc), 2.5),
                new Rect(2, 2, s - 4, s - 4),
                12,
                12);

            dc.DrawEllipse(
                new SolidColorBrush(Color.FromArgb(0x33, acc.R, acc.G, acc.B)),
                null,
                new Point(s / 2.0, s / 2.0),
                19,
                19);

            var ft = new FormattedText(
                symbol,
                System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                26,
                new SolidColorBrush(grayscale ? Color.FromRgb(0xB8, 0xC0, 0xCC) : Colors.White),
                1.0);
            dc.DrawText(ft, new Point((s - ft.Width) / 2.0, (s - ft.Height) / 2.0));
        }

        var rtb = new RenderTargetBitmap(s, s, 96.0, 96.0, PixelFormats.Pbgra32);
        rtb.Render(dv);
        return SaveBitmapToPng(Path.Combine(directory, fileName), rtb);
    }

    private static string SaveBitmapToPng(string path, BitmapSource bmp)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(fs);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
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

    // -------------------------------------------------------------------------
    // Isolated Synthetic Harness (100% Temp Dir + In-Memory Services)
    // -------------------------------------------------------------------------

    private sealed class SyntheticUiShotsHarness : IDisposable
    {
        public string TempRoot { get; }
        public string ArtworkDir { get; }
        public SpawnPaths Paths { get; }
        public SpawnDatabase Db { get; }
        public TrayIconService TrayService { get; }
        public InMemorySpawnEventBus EventBus { get; } = new();
        public ThemeManagerService ThemeManager { get; } = new();
        public SyntheticAchievementService Achievements { get; } = new();
        public SyntheticSaveTimeMachineService SaveService { get; }
        public SyntheticCloudSaveSyncService CloudSync { get; }
        public SyntheticSaveWatcherService SaveWatcher { get; } = new();
        public SyntheticLudusaviRuleResolver RuleResolver { get; } = new();
        public SettingsViewModel SettingsVm { get; }
        public TrainerWorkbenchViewModel TrainerVm { get; }
        public SaveWorkbenchViewModel SaveWorkbenchVm { get; }
        public MainWindowViewModel MainVm { get; }

        private SyntheticUiShotsHarness(string tempRoot, SpawnPaths paths, SpawnDatabase db)
        {
            TempRoot = tempRoot;
            ArtworkDir = Path.Combine(tempRoot, "synthetic-artwork");
            Directory.CreateDirectory(ArtworkDir);
            Paths = paths;
            Db = db;
            TrayService = new TrayIconService();

            var launch = new StubGameLaunchService();
            var library = new StubGameLibraryService(db);
            var guard = new StubAntiCheatGuardService();
            var overlayIpc = new StubOverlayIpcClient();
            var gameData = new StubGameDataService();
            var trainerCatalog = new StubTrainerCatalogService();
            var trainerRuntime = new StubTrainerRuntimeService();
            var trainerSafety = new StubTrainerSafetyGate();

            SaveService = SyntheticSaveTimeMachineService.CreateRichBranchingTree("synth-ash");
            CloudSync = new SyntheticCloudSaveSyncService(SaveService);

            SettingsVm = new SettingsViewModel(
                paths,
                db,
                new StubSteamApiKeyProvider(),
                overlayIpc,
                guard,
                ThemeManager,
                defenderAssistant: new StubDefenderAssistant(),
                trainerAudioController: new StubTrainerAudioController(),
                openExternalUrl: _ => { },
                trainerRuntime: trainerRuntime,
                saveService: SaveService,
                cloudSyncService: CloudSync,
                detectSystemTheme: () => SpawnUiThemeKind.Light,
                applyAutoStart: _ => { },
                volumeDebounceMs: 0);

            TrainerVm = new TrainerWorkbenchViewModel(
                paths,
                db,
                trainerCatalog,
                trainerRuntime,
                new StubPreTrainerSnapshotService(),
                trainerSafety,
                guard,
                library,
                launch,
                openExternalUrl: _ => { },
                copyToClipboard: _ => { });

            SaveWorkbenchVm = new SaveWorkbenchViewModel(
                launch,
                SaveService,
                CloudSync,
                SaveWatcher,
                RuleResolver,
                openFolder: _ => { },
                pickExportFolder: () => null);

            MainVm = new MainWindowViewModel(
                paths,
                db,
                library,
                launch,
                Achievements,
                gameData,
                guard,
                overlayIpc,
                EventBus,
                trainerCatalog,
                trainerRuntime,
                trainerSafety,
                SettingsVm,
                TrainerVm,
                openExternalUrl: _ => { },
                uiDispatcher: Dispatcher.CurrentDispatcher,
                saveWorkbench: SaveWorkbenchVm,
                saveTimeMachineService: SaveService,
                cloudSaveSyncService: CloudSync,
                saveWatcherService: SaveWatcher,
                copyToClipboard: _ => { },
                achievementSearchDebounceMs: 0);
        }

        public static SyntheticUiShotsHarness Create()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), $"spawn-uishots-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);
            var paths = new SpawnPaths(explicitDataDir: Path.Combine(tempRoot, "data"), explicitIdentity: "spawn-dev-test");
            paths.EnsureDirectoriesExist();
            var db = new SpawnDatabase(paths);
            db.InitializeAsync().GetAwaiter().GetResult();
            return new SyntheticUiShotsHarness(tempRoot, paths, db);
        }

        public void SeedLibraryAndAchievements()
        {
            DateTimeOffset anchor = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

            string ashDir = CreateGameStub("StarfallRelics", "StarfallRelics.exe");
            string abyssDir = CreateGameStub("AbyssEcho", "AbyssEcho.exe");
            string domeDir = CreateGameStub("IronDome", "IronDome.exe");
            string dawnDir = CreateGameStub("DawnBastion", "DawnBastion.exe");
            string auroraDir = CreateGameStub("AuroraFrontOnline", "AuroraFront.exe");

            string ashPoster = WriteSyntheticPosterPng(ArtworkDir, "poster-ash.png", "#1E293B", "#0F172A", "#F59E0B", "S", "灰烬纪元");
            string ashIcon = WriteSyntheticBadgeIconPng(ArtworkDir, "badge-ash.png", "#1E293B", "#F59E0B", "S");
            string abyssIcon = WriteSyntheticBadgeIconPng(ArtworkDir, "badge-abyss.png", "#172554", "#38BDF8", "A");
            string domeIcon = WriteSyntheticBadgeIconPng(ArtworkDir, "badge-dome.png", "#064E3B", "#10B981", "I");
            string dawnIcon = WriteSyntheticBadgeIconPng(ArtworkDir, "badge-dawn.png", "#4C1D95", "#A78BFA", "D");
            string auroraIcon = WriteSyntheticBadgeIconPng(ArtworkDir, "badge-aurora.png", "#7F1D1D", "#F87171", "O");

            GameRecord[] games =
            [
                new GameRecord
                {
                    GameId = "synth-ash",
                    Title = "星陨遗迹：灰烬纪元",
                    SortTitle = "Starfall Relics",
                    InstallDir = ashDir,
                    ExecutableRelPath = "StarfallRelics.exe",
                    PlatformSource = PlatformSource.SteamLocal,
                    AntiCheatTier = AntiCheatTier.Tier0,
                    SteamAppId = 900101,
                    AchievementCaptureMode = AchievementCaptureMode.SteamLocalCache,
                    AchievementChannelLabel = "Steam 本地成就监听 · 就绪",
                    CoverImagePath = ashPoster,
                    IconPath = ashIcon,
                    TotalActiveSec = 462_240, // 128.4h
                    TotalBackgroundSec = 7_200,
                    LastPlayedUtc = anchor.AddHours(-2),
                },
                new GameRecord
                {
                    GameId = "synth-abyss",
                    Title = "深渊回响：零界",
                    SortTitle = "Abyss Echo",
                    InstallDir = abyssDir,
                    ExecutableRelPath = "AbyssEcho.exe",
                    PlatformSource = PlatformSource.GogOffline,
                    AntiCheatTier = AntiCheatTier.Tier0,
                    GogGameId = "1900202",
                    AchievementCaptureMode = AchievementCaptureMode.GogCometLocal,
                    AchievementChannelLabel = "GOG Comet 9977 · 就绪",
                    IconPath = abyssIcon,
                    TotalActiveSec = 153_000, // 42.5h
                    LastPlayedUtc = anchor.AddDays(-1),
                },
                new GameRecord
                {
                    GameId = "synth-dome",
                    Title = "铁穹协定：断章",
                    SortTitle = "Iron Dome",
                    InstallDir = domeDir,
                    ExecutableRelPath = "IronDome.exe",
                    PlatformSource = PlatformSource.Steamrip,
                    AntiCheatTier = AntiCheatTier.Tier0,
                    SteamAppId = 900303,
                    AchievementCaptureMode = AchievementCaptureMode.GbeForkActivated,
                    AchievementChannelLabel = "gbe_fork 离线成就 · 就绪",
                    IconPath = domeIcon,
                    TotalActiveSec = 69_120, // 19.2h
                    LastPlayedUtc = anchor.AddDays(-3),
                },
                new GameRecord
                {
                    GameId = "synth-dawn",
                    Title = "白昼城防线",
                    SortTitle = "Dawn Bastion",
                    InstallDir = dawnDir,
                    ExecutableRelPath = "DawnBastion.exe",
                    PlatformSource = PlatformSource.Standalone,
                    AntiCheatTier = AntiCheatTier.Tier0,
                    AchievementCaptureMode = AchievementCaptureMode.GogNativeSave,
                    AchievementChannelLabel = "原生存档规则 · 就绪",
                    IconPath = dawnIcon,
                    TotalActiveSec = 30_960, // 8.6h
                    LastPlayedUtc = anchor.AddDays(-5),
                },
                new GameRecord
                {
                    GameId = "synth-aurora",
                    Title = "极光战线 Online",
                    SortTitle = "Aurora Front Online",
                    InstallDir = auroraDir,
                    ExecutableRelPath = "AuroraFront.exe",
                    PlatformSource = PlatformSource.SteamLocal,
                    AntiCheatTier = AntiCheatTier.Tier2,
                    AntiCheatSignature = "EasyAntiCheat",
                    SteamAppId = 900505,
                    AchievementCaptureMode = AchievementCaptureMode.SteamLocalCache,
                    IconPath = auroraIcon,
                    TotalActiveSec = 91_800, // 25.5h
                    LastPlayedUtc = anchor.AddDays(-2),
                },
            ];

            foreach (GameRecord g in games)
            {
                Db.UpsertGameAsync(g).GetAwaiter().GetResult();
            }

            string ic1 = WriteSyntheticBadgeIconPng(ArtworkDir, "ach-1.png", "#1E3A5F", "#38BDF8", "I");
            string ic2 = WriteSyntheticBadgeIconPng(ArtworkDir, "ach-2.png", "#3B2806", "#FBBF24", "II");
            string ic3 = WriteSyntheticBadgeIconPng(ArtworkDir, "ach-3.png", "#064E3B", "#10B981", "III");
            string ic4 = WriteSyntheticBadgeIconPng(ArtworkDir, "ach-4.png", "#3B0764", "#C084FC", "IV");
            string ic5Gray = WriteSyntheticBadgeIconPng(ArtworkDir, "ach-5-gray.png", "#27272A", "#71717A", "V", grayscale: true);
            string ic6Gray = WriteSyntheticBadgeIconPng(ArtworkDir, "ach-6-gray.png", "#27272A", "#71717A", "?", grayscale: true);

            GameAchievementItemDto[] ashAchievements =
            [
                MakeAchievement("synth-ash", "ACH_01", "初火重燃", "在王城北门点燃第一座守望篝火", ic1, ic5Gray, 78.4, unlocked: true, anchor.AddDays(-14)),
                MakeAchievement("synth-ash", "ACH_02", "无伤试炼大师", "不携带护符独自击败圣树深层守卫", ic2, ic5Gray, 2.4, unlocked: true, anchor.AddDays(-6)),
                MakeAchievement("synth-ash", "ACH_03", "灰烬王冠的继承者", "完成全部四条主线分支并收集核心遗物", ic3, ic5Gray, 6.8, unlocked: true, anchor.AddDays(-3)),
                MakeAchievement("synth-ash", "ACH_04", "星陨观象台", "在午夜时分解开古星盘机关并唤醒守望者", ic4, ic5Gray, 14.5, unlocked: true, anchor.AddHours(-5)),
                MakeAchievement("synth-ash", "ACH_05", "终极铁人模式", "单周目零阵亡完成终章王座之战", ic1, ic5Gray, 1.8, unlocked: false, null),
                MakeAchievement("synth-ash", "ACH_06", "沉睡的第六纪元", string.Empty, ic2, ic6Gray, 3.1, unlocked: false, null, isHidden: true, spoilerDesc: "在隐藏结局线中选择熄灭所有星火"),
            ];

            Achievements.SetSummary(new GameAchievementSummaryDto
            {
                GameId = "synth-ash",
                SchemaKey = "steam-900101",
                SchemaSource = AchievementSchemaSource.SteamWebApi,
                CaptureMode = AchievementCaptureMode.SteamLocalCache,
                ChannelStatusText = "Steam 本地成就 · 实时监听中",
                UnlockedCount = 4,
                TotalCount = 6,
                LastSyncedUtc = anchor,
                Items = ashAchievements,
            });
        }

        public void InitializeAndSelectPrimaryGame()
        {
            MainVm.InitializeAsync().GetAwaiter().GetResult();
            MainVm.ActiveSection = PrimaryNavSection.Library;
            GameListItemViewModel ash = MainVm.AllGames.First(g => g.GameId == "synth-ash");
            MainVm.SelectLibraryGameCommand.Execute(ash);
            MainVm.SelectedGameSubTab = GameDetailSubTab.Achievements;

            // Wait synchronously for artwork, achievement summary, and lazy achievement row icons to settle on STA dispatcher.
            ash.PendingArtworkLoadTask.GetAwaiter().GetResult();
            SpinWaitDispatcher(() =>
                string.Equals(MainVm.CurrentAchievementSummary?.GameId, "synth-ash", StringComparison.OrdinalIgnoreCase)
                && ash.CoverImage is not null
                && MainVm.FilteredAchievements.Count >= 6);

            // Trigger lazy IconImage decode on every visible achievement row and wait for frozen bitmaps before rendering Light theme.
            foreach (AchievementRowViewModel row in MainVm.FilteredAchievements)
            {
                _ = row.IconImage;
            }

            SpinWaitDispatcher(() => MainVm.FilteredAchievements.All(r => r.IconImage is not null));
        }

        public void InitializeAndSelectSaveGraph()
        {
            MainVm.InitializeAsync().GetAwaiter().GetResult();
            MainVm.ActiveSection = PrimaryNavSection.Saves;
            GameListItemViewModel ash = MainVm.AllGames.First(g => g.GameId == "synth-ash");
            MainVm.SelectSaveGameItemCommand.Execute(ash);
            SpinWaitDispatcher(() => MainVm.Saves.GraphRows.Count >= 7 && MainVm.Saves.SelectedNode is not null);
            MainVm.Saves.UpdateViewportWidth(960);
        }

        private static void SpinWaitDispatcher(Func<bool> predicate, int timeoutMs = 4000)
        {
            long deadline = Environment.TickCount64 + timeoutMs;
            while (!predicate() && Environment.TickCount64 < deadline)
            {
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Thread.Sleep(15);
            }
        }

        private string CreateGameStub(string folderName, string exeName)
        {
            string dir = Path.Combine(TempRoot, "games", folderName);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, exeName), [0x4D, 0x5A]);
            return dir;
        }

        private static GameAchievementItemDto MakeAchievement(
            string gameId,
            string apiName,
            string displayName,
            string description,
            string iconPath,
            string grayIconPath,
            double globalPercent,
            bool unlocked,
            DateTimeOffset? unlockedUtc,
            bool isHidden = false,
            string? spoilerDesc = null) =>
            new()
            {
                Definition = new AchievementDefinitionDto
                {
                    ApiName = apiName,
                    DisplayName = displayName,
                    Description = description,
                    HiddenSpoilerDescription = spoilerDesc,
                    IsHidden = isHidden,
                    IconPath = iconPath,
                    IconGrayPath = grayIconPath,
                    GlobalPercent = globalPercent,
                },
                Unlock = unlocked
                    ? new AchievementUnlockDto
                    {
                        GameId = gameId,
                        ApiName = apiName,
                        IsUnlocked = true,
                        UnlockedUtc = unlockedUtc,
                        SourceProvider = "SteamLocalCache",
                    }
                    : null,
            };

        public void Dispose()
        {
            TrayService.Dispose();
            MainVm.Dispose();
            Db.Dispose();
            TryDeleteDirectory(TempRoot);
        }
    }

    // -------------------------------------------------------------------------
    // Minimal Synthetic In-Memory Service Stubs
    // -------------------------------------------------------------------------

    private sealed class StubSteamApiKeyProvider : ISteamApiKeyProvider
    {
        public ValueTask<string?> GetApiKeyAsync(CancellationToken ct = default) => ValueTask.FromResult<string?>(null);
        public ValueTask<SteamApiKeyStatusDto> GetStatusAsync(CancellationToken ct = default) =>
            ValueTask.FromResult(new SteamApiKeyStatusDto(false, "未配置", null));
        public ValueTask SaveCustomApiKeyAsync(string? apiKey, CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    private sealed class StubOverlayIpcClient : IOverlayIpcClient
    {
        public string PipeName => "spawn-uishots-overlay";
        public Task<bool> SendToastAsync(OverlayToastRequest req, CancellationToken ct = default) => Task.FromResult(true);
        public Task<int> SendToastBatchAsync(IReadOnlyList<OverlayToastRequest> reqs, CancellationToken ct = default) => Task.FromResult(reqs.Count);
        public Task<OverlayHeartbeatReply?> PingAsync(CancellationToken ct = default) => Task.FromResult<OverlayHeartbeatReply?>(null);
        public Task<bool> RequestShutdownAsync(CancellationToken ct = default) => Task.FromResult(true);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubAntiCheatGuardService : IAntiCheatGuardService
    {
        public AntiCheatGuardSnapshot CurrentSnapshot { get; } = new(AntiCheatGuardPhase.IdleSafe, false, 0, null, []);
        public event EventHandler<AntiCheatGuardSnapshot>? StateChanged { add { } remove { } }
        public AntiCheatInspectionResult InspectGameDirectory(string installDir) => new(AntiCheatTier.Tier0, null, []);
        public HighRiskEnvironmentReport InspectHighRiskEnvironment() => HighRiskEnvironmentReport.Clean;
        public void EnsureHighRiskOperationPermitted(AntiCheatTier targetGameTier, string operationName) { }
        public void NotifyProtectedGameStarted(string gameId, AntiCheatTier tier) { }
        public Task NotifyProtectedGameExitedAsync(string gameId, AntiCheatTier tier, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubGameLibraryService(SpawnDatabase db) : IGameLibraryService
    {
        public Task<IReadOnlyList<GameRecord>> GetAllGamesAsync(CancellationToken ct = default) => db.GetAllGamesAsync(ct);
        public Task<GameRecord?> GetGameByIdAsync(string gameId, CancellationToken ct = default) => db.GetGameByIdAsync(gameId, ct);
        public Task<GameRecord?> ImportGameAsync(string path, CancellationToken ct = default) => Task.FromResult<GameRecord?>(null);
        public Task<IReadOnlyList<GameRecord>> ScanLibraryDirectoryAsync(string rootDir, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<GameRecord>>([]);
        public Task<GameRecord?> RescanGameAsync(string gameId, CancellationToken ct = default) => db.GetGameByIdAsync(gameId, ct);
        public Task<GameRecord?> UpdateGameMetadataAsync(string gameId, GameMetadataUpdate update, CancellationToken ct = default) => db.GetGameByIdAsync(gameId, ct);
        public Task<bool> RemoveGameAsync(string gameId, CancellationToken ct = default) => db.DeleteGameAsync(gameId, ct);
        public Task<GameRecord?> RelocateGameDirectoryAsync(string gameId, string newDir, CancellationToken ct = default) => db.GetGameByIdAsync(gameId, ct);
        public Task<GameRelocationMergeResult> MergeRelocatedDuplicateAsync(string missingId, string copyId, CancellationToken ct = default) =>
            Task.FromResult(GameRelocationMergeResult.Fail("stub"));
    }

    private sealed class StubGameLaunchService : IGameLaunchService
    {
        public IReadOnlyDictionary<string, ActiveGameSession> ActiveSessions { get; } = new Dictionary<string, ActiveGameSession>();
        public event EventHandler<ActiveGameSessionChangedEvent>? SessionChanged { add { } remove { } }
        public ActiveGameSession? GetActiveSession(string gameId) => null;
        public Task<GameLaunchResult> LaunchGameAsync(string gameId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> StopGameAsync(string gameId, CancellationToken ct = default) => Task.FromResult(false);
        public void RegisterTrustedOverlayWindow(nint windowHandle, int processId) { }
        public void UnregisterTrustedOverlayWindow(nint windowHandle) { }
    }

    private sealed class SyntheticAchievementService : IAchievementService
    {
        private readonly Dictionary<string, GameAchievementSummaryDto> _summaries = new(StringComparer.OrdinalIgnoreCase);
        public event EventHandler<AchievementUnlockedNotification>? AchievementUnlocked { add { } remove { } }
        public void SetSummary(GameAchievementSummaryDto summary) => _summaries[summary.GameId] = summary;

        public Task<GameAchievementSummaryDto> GetGameAchievementsAsync(string gameId, CancellationToken ct = default) =>
            Task.FromResult(_summaries.TryGetValue(gameId, out var s)
                ? s
                : new GameAchievementSummaryDto { GameId = gameId, ChannelStatusText = "就绪" });

        public Task<IReadOnlyList<AchievementUnlockDto>> GetRecentUnlocksAsync(int limit = 20, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AchievementUnlockDto>>([]);
        public Task<GameAchievementSummaryDto> SyncGameSchemaAsync(string gameId, bool forceRefresh = false, CancellationToken ct = default) =>
            GetGameAchievementsAsync(gameId, ct);
        public Task<int> ScanLocalUnlocksAsync(string gameId, bool silentSeed = false, CancellationToken ct = default) => Task.FromResult(0);
        public Task<bool> SetAchievementUnlockedAsync(string gameId, string apiName, bool unlocked, CancellationToken ct = default) => Task.FromResult(true);
        public Task<GbeForkActivationResult> ActivateGbeForkAsync(string gameId, CancellationToken ct = default) =>
            Task.FromResult(new GbeForkActivationResult { Succeeded = true, Message = "ok" });
        public Task<GbeForkActivationResult> RestoreOriginalDllAsync(string gameId, CancellationToken ct = default) =>
            Task.FromResult(new GbeForkActivationResult { Succeeded = true, Message = "ok" });
        public Task SendTestToastAsync(string? gameId = null, OverlayThemeKind? themeOverride = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResetGameAchievementStateAsync(string gameId, CancellationToken ct = default) => Task.CompletedTask;
        public Task StartMonitoringAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopMonitoringAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubGameDataService : IGameDataManagementService
    {
        public Task<IReadOnlyList<GameDataEntryDto>> InspectGameDataAsync(string gameId, bool refreshOnline = false, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GameDataEntryDto>>([]);
        public Task<GameDataCleanResult> CleanGameDataAsync(GameDataCleanRequest request, CancellationToken ct = default) =>
            Task.FromResult(new GameDataCleanResult { Succeeded = true, Message = "ok" });
        public Task<GameDataUndoSnapshotDto?> GetLatestUndoSnapshotAsync(string gameId, CancellationToken ct = default) =>
            Task.FromResult<GameDataUndoSnapshotDto?>(null);
        public Task<GameDataCleanResult> RestoreLastCleanupAsync(string gameId, CancellationToken ct = default) =>
            Task.FromResult(new GameDataCleanResult { Succeeded = true, Message = "ok" });
    }

    private sealed class StubTrainerCatalogService : ITrainerCatalogService
    {
        public Task<TrainerMatchResult> MatchAsync(string gameId, string? userSearchOverride = null, CancellationToken ct = default) =>
            Task.FromResult(new TrainerMatchResult { Succeeded = true, GameId = gameId, EffectiveQuery = gameId });
        public Task<TrainerImportResult> DownloadAsync(string gameId, TrainerCandidate candidate, IProgress<TrainerDownloadProgress>? progress = null, CancellationToken ct = default) =>
            Task.FromResult(new TrainerImportResult { Succeeded = false, Message = "stub" });
        public Task<TrainerImportResult> ImportLocalAsync(string gameId, string path, CancellationToken ct = default) =>
            Task.FromResult(new TrainerImportResult { Succeeded = false, Message = "stub" });
        public Task<TrainerIntegrityReport> VerifyAsync(string trainerId, CancellationToken ct = default) =>
            Task.FromResult(new TrainerIntegrityReport { TrainerId = trainerId, IsValid = true });
        public Task RemoveAsync(string trainerId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<TrainerCatalogRecord>> ListForGameAsync(string gameId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TrainerCatalogRecord>>([]);
    }

    private sealed class StubTrainerRuntimeService : ITrainerRuntimeService
    {
        public TrainerRuntimeState State => TrainerRuntimeState.Unbound;
        public TrainerSessionHandle? ActiveSession => null;
        public event EventHandler<TrainerRuntimeStateChanged>? StateChanged { add { } remove { } }
        public Task<TrainerLaunchOutcome> LaunchAsync(string trainerId, TrainerLaunchOptions options, CancellationToken ct = default) =>
            Task.FromResult(new TrainerLaunchOutcome { Succeeded = false, Message = "stub" });
        public Task TriggerHotkeyAsync(string sessionId, string entryId, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOriginalWindowVisibleAsync(string sessionId, bool visible, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(string sessionId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubTrainerSafetyGate : ITrainerSafetyGate
    {
        public bool IsWatchdogActive => false;
        public event EventHandler<TrainerEmergencyStopEvent>? EmergencyStopTriggered { add { } remove { } }
        public Task<FourLayerAntiCheatReport> InspectGameFourLayerAsync(GameRecord game, bool allowOnlineLookup = true, CancellationToken ct = default) =>
            Task.FromResult(new FourLayerAntiCheatReport { EffectiveTier = game.AntiCheatTier });
        public Task<LiveAntiCheatProbeReport> ProbeLiveAntiCheatAsync(CancellationToken ct = default) =>
            Task.FromResult(new LiveAntiCheatProbeReport());
        public Task<VerifiedOfflineBypass> EvaluateOfflineBypassAsync(GameRecord game, CancellationToken ct = default) =>
            Task.FromResult(new VerifiedOfflineBypass { GameId = game.GameId });
        public Task<TrainerAllowanceDecision> EvaluateTrainerAllowanceAsync(GameRecord game, bool strictVanguardMode = false, CancellationToken ct = default) =>
            Task.FromResult(new TrainerAllowanceDecision { IsAllowed = true, Outcome = TrainerAllowanceOutcome.Allowed, Message = "allowed" });
        public void NotifyTrainerSessionStarted(string sessionId, string gameId) { }
        public void NotifyTrainerSessionEnded(string sessionId) { }
    }

    private sealed class StubPreTrainerSnapshotService : IPreTrainerSaveSnapshotService
    {
        public Task<PreTrainerSnapshotResult> CreateAsync(string gameId, string? trainerId, CancellationToken ct = default) =>
            Task.FromResult(new PreTrainerSnapshotResult { Succeeded = true, Status = PreTrainerSnapshotStatus.Skipped });
        public Task<IReadOnlyList<PreTrainerSnapshotRecord>> ListAsync(string gameId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PreTrainerSnapshotRecord>>([]);
        public Task<PreTrainerRestoreResult> RestoreAsync(string snapshotId, CancellationToken ct = default) =>
            Task.FromResult(new PreTrainerRestoreResult { Succeeded = true });
    }

    private sealed class StubDefenderAssistant : IDefenderExclusionAssistant
    {
        public Task<DefenderExclusionStatusReport> InspectStatusAsync(string sandboxPath, CancellationToken ct = default) =>
            Task.FromResult(new DefenderExclusionStatusReport { Status = DefenderExclusionStatus.Unknown, SandboxPath = sandboxPath, IsExcluded = false, Message = "ok" });
        public Task<DefenderExclusionStatusReport> RequestExclusionAsync(string sandboxPath, CancellationToken ct = default) =>
            Task.FromResult(new DefenderExclusionStatusReport { Status = DefenderExclusionStatus.AddedAndVerified, SandboxPath = sandboxPath, IsExcluded = true, Message = "ok" });
    }

    private sealed class StubTrainerAudioController : ITrainerAudioController
    {
        public event Func<IReadOnlyList<int>, bool, double, CancellationToken, Task>? FallbackRequired { add { } remove { } }
        public Task PrepareAsync(TrainerAudioPolicy policy, string sandboxRoot, CancellationToken ct = default) => Task.CompletedTask;
        public void TrackProcess(int pid) { }
        public Task ApplyPolicyAsync(TrainerAudioPolicy policy, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SyntheticSaveWatcherService : ISaveWatcherService
    {
        public event EventHandler<SaveWatcherStatusDto>? WatcherStatusChanged { add { } remove { } }
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StartWatchingGameAsync(string gameId, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopWatchingGameAsync(string gameId, CancellationToken ct = default) => Task.CompletedTask;
        public SaveWatcherStatusDto GetStatus(string gameId) => new() { GameId = gameId, Status = SaveWatcherStatusKind.Watching };
        public IReadOnlyList<SaveWatcherStatusDto> GetAllStatuses() => [GetStatus("synth-ash")];
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SyntheticLudusaviRuleResolver : ILudusaviRuleResolver
    {
        public Task<ResolvedSaveLayout> ResolveGameSaveLayoutAsync(string gameId, bool refreshOnlineRules = false, CancellationToken ct = default) =>
            Task.FromResult(new ResolvedSaveLayout
            {
                GameId = gameId,
                MatchedRuleName = "Starfall Relics",
                SaveLocations =
                [
                    new ResolvedSaveLocation
                    {
                        LogicalTemplatePath = "<winAppData>/StarfallRelics/<storeUserId>/SR0000.sl2",
                        ResolvedFullPath = @"%APPDATA%\StarfallRelics\76561198000000000\SR0000.sl2",
                        Category = SaveFileCategory.Save,
                        Exists = true,
                        FileCount = 2,
                        TotalBytes = 24 * 1024 * 1024,
                    },
                ],
                ConfigLocations =
                [
                    new ResolvedSaveLocation
                    {
                        LogicalTemplatePath = "<winAppData>/StarfallRelics/GraphicsConfig.xml",
                        ResolvedFullPath = @"%APPDATA%\StarfallRelics\GraphicsConfig.xml",
                        Category = SaveFileCategory.Config,
                        Exists = true,
                        FileCount = 1,
                        TotalBytes = 4096,
                    },
                ],
                RegistryKeys =
                [
                    new ResolvedSaveLocation
                    {
                        LogicalTemplatePath = "registry://HKCU/Software/StarfallStudio/Relics",
                        ResolvedFullPath = @"HKCU\Software\StarfallStudio\Relics",
                        Category = SaveFileCategory.RegistryExport,
                        Exists = true,
                        FileCount = 1,
                        TotalBytes = 512,
                    },
                ],
            });

        public string CanonicalizeToLogicalPath(string fullPathOrRegistryKey, GameRecord game) => fullPathOrRegistryKey;
        public string ExpandLogicalPath(string logicalPath, GameRecord game) => logicalPath;
        public Task<int> EnsureBuiltInRulesSeededAsync(CancellationToken ct = default) => Task.FromResult(120);
        public Task<int> ImportRulesJsonAsync(string rulesJson, CancellationToken ct = default) => Task.FromResult(120);
        public Task<int> GetRuleCountAsync(CancellationToken ct = default) => Task.FromResult(120);
    }

    private sealed class SyntheticSaveTimeMachineService : ISaveTimeMachineService
    {
        private readonly string _gameId;
        private readonly List<SaveBranchRecord> _branches = [];
        private readonly List<SaveSnapshotRecord> _snapshots = [];
        private SaveGameStateRecord _state;

        public event EventHandler<SaveTreeChangedEvent>? SaveTreeChanged { add { } remove { } }

        private SyntheticSaveTimeMachineService(string gameId)
        {
            _gameId = gameId;
            _state = new SaveGameStateRecord
            {
                GameId = gameId,
                ActiveBranchId = "b-main",
                CurrentHeadSnapshotId = "snap-00000007",
                AutoWatchEnabled = true,
                PostExitSnapshotEnabled = true,
                LastSyncedAtUtc = new DateTimeOffset(2026, 12, 12, 11, 30, 0, TimeSpan.Zero),
            };
        }

        public static SyntheticSaveTimeMachineService CreateRichBranchingTree(string gameId)
        {
            var svc = new SyntheticSaveTimeMachineService(gameId);
            DateTimeOffset t0 = new(2026, 12, 10, 14, 0, 0, TimeSpan.Zero);

            svc._branches.AddRange(
            [
                new SaveBranchRecord { BranchId = "b-main", GameId = gameId, Name = "main", ColorHex = SaveBranchColors.Palette[0], HeadSnapshotId = "snap-00000007", IsDefault = true, SnapshotCount = 3 },
                new SaveBranchRecord { BranchId = "b-boss", GameId = gameId, Name = "boss-rush", ColorHex = SaveBranchColors.Palette[1], HeadSnapshotId = "snap-00000004", BaseSnapshotId = "snap-00000002", SnapshotCount = 2 },
                new SaveBranchRecord { BranchId = "b-hidden", GameId = gameId, Name = "hidden-ending", ColorHex = SaveBranchColors.Palette[2], HeadSnapshotId = "snap-00000006", BaseSnapshotId = "snap-00000003", SnapshotCount = 1 },
                new SaveBranchRecord { BranchId = "b-deck", GameId = gameId, Name = "deck-backup", ColorHex = SaveBranchColors.Palette[3], HeadSnapshotId = "snap-00000005", BaseSnapshotId = "snap-00000002", SnapshotCount = 1 },
            ]);

            svc._snapshots.AddRange(
            [
                MakeSnap("snap-00000001", gameId, "b-main", null, SaveSnapshotTriggerKind.ManualPin, "王城北门 · 初始赐福点", t0, 3_600, 14_200_000, 3_800_000, pinned: true),
                MakeSnap("snap-00000002", gameId, "b-main", "snap-00000001", SaveSnapshotTriggerKind.PostExit, "圣树大门前（多结局分叉点）", t0.AddHours(8), 28_800, 22_500_000, 4_900_000, pinned: true),
                MakeSnap("snap-00000003", gameId, "b-boss", "snap-00000002", SaveSnapshotTriggerKind.BranchFork, "圣树深层 · 无伤试炼雾门前", t0.AddHours(12), 36_000, 24_100_000, 1_850_000, pinned: false),
                MakeSnap("snap-00000004", gameId, "b-boss", "snap-00000003", SaveSnapshotTriggerKind.AutoQuiescent, "无伤试炼 · 二阶段开局存档", t0.AddHours(14), 39_600, 24_300_000, 1_120_000, pinned: false),
                MakeSnap("snap-00000005", gameId, "b-deck", "snap-00000002", SaveSnapshotTriggerKind.CloudDivergenceBackup, "掌机离线推进 · 观象台支线", t0.AddHours(16), 34_200, 23_800_000, 1_650_000, pinned: true),
                MakeSnap("snap-00000006", gameId, "b-hidden", "snap-00000003", SaveSnapshotTriggerKind.Manual, "熄明星火前 · 隐藏结局路线", t0.AddHours(20), 43_200, 25_000_000, 1_380_000, pinned: false),
                MakeSnap("snap-00000007", gameId, "b-main", "snap-00000002", SaveSnapshotTriggerKind.PostExit, "灰烬王座 · 终战整备完成", t0.AddHours(26), 54_000, 26_800_000, 2_100_000, pinned: true),
            ]);

            return svc;
        }

        private static SaveSnapshotRecord MakeSnap(
            string id,
            string gameId,
            string branchId,
            string? parentId,
            SaveSnapshotTriggerKind trigger,
            string note,
            DateTimeOffset createdUtc,
            long playtimeSec,
            long rawBytes,
            long storedBytes,
            bool pinned) =>
            new()
            {
                SnapshotId = id,
                GameId = gameId,
                BranchId = branchId,
                ParentSnapshotId = parentId,
                TriggerKind = trigger,
                Note = note,
                FileCount = 4,
                RegistryKeyCount = 1,
                TotalRawBytes = rawBytes,
                TotalStoredBytes = storedBytes,
                CreatedMachineId = "DESKTOP-MAIN",
                PlaytimeActiveSeconds = playtimeSec,
                CreatedAtUtc = createdUtc,
                IsPinned = pinned,
            };

        public Task<SaveGameStateRecord> GetGameStateAsync(string gameId, CancellationToken ct = default) => Task.FromResult(_state);
        public Task<SaveGameStateRecord> UpdateGameStateAsync(SaveGameStateRecord state, CancellationToken ct = default)
        {
            _state = state;
            return Task.FromResult(_state);
        }
        public Task<SaveSettingsDto> GetSettingsAsync(CancellationToken ct = default) => Task.FromResult(new SaveSettingsDto());
        public Task SaveSettingsAsync(SaveSettingsDto settings, CancellationToken ct = default) => Task.CompletedTask;

        public Task<SaveTreeGraphDto> GetSaveTreeGraphAsync(string gameId, CancellationToken ct = default)
        {
            if (!string.Equals(gameId, _gameId, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new SaveTreeGraphDto { GameId = gameId });
            }

            var branchById = _branches.ToDictionary(b => b.BranchId, StringComparer.OrdinalIgnoreCase);
            var tipsBySnap = _branches
                .Where(b => !string.IsNullOrWhiteSpace(b.HeadSnapshotId))
                .GroupBy(b => b.HeadSnapshotId!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(b => b.Name).ToList(), StringComparer.OrdinalIgnoreCase);

            var nodes = _snapshots.Select(s =>
            {
                SaveBranchRecord b = branchById[s.BranchId];
                tipsBySnap.TryGetValue(s.SnapshotId, out var tipNames);
                return new SaveTreeNodeDto
                {
                    Snapshot = s,
                    BranchName = b.Name,
                    BranchColorHex = b.ColorHex,
                    ParentSnapshotId = s.ParentSnapshotId,
                    IsCurrentHead = string.Equals(s.SnapshotId, _state.CurrentHeadSnapshotId, StringComparison.OrdinalIgnoreCase),
                    IsBranchTip = tipNames is { Count: > 0 },
                    BranchTipNames = tipNames ?? [],
                    IsCloudSynced = s.SnapshotId is "snap-00000001" or "snap-00000002" or "snap-00000007",
                };
            }).ToList();

            return Task.FromResult(new SaveTreeGraphDto
            {
                GameId = gameId,
                ActiveBranchId = _state.ActiveBranchId,
                ActiveBranchName = "main",
                CurrentHeadSnapshotId = _state.CurrentHeadSnapshotId,
                Branches = _branches,
                Nodes = nodes,
                TotalRawBytes = _snapshots.Sum(s => s.TotalRawBytes),
                TotalDeduplicatedBytes = _snapshots.Sum(s => s.TotalStoredBytes),
                LastSyncedAtUtc = _state.LastSyncedAtUtc,
            });
        }

        public Task<IReadOnlyList<SaveLibraryGameOverviewDto>> GetLibraryOverviewAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SaveLibraryGameOverviewDto>>(
            [
                new SaveLibraryGameOverviewDto
                {
                    GameId = _gameId,
                    GameTitle = "星陨遗迹：灰烬纪元",
                    ActiveBranchId = _state.ActiveBranchId,
                    ActiveBranchName = "main",
                    BranchCount = _branches.Count,
                    SnapshotCount = _snapshots.Count,
                    PinnedCount = _snapshots.Count(s => s.IsPinned),
                    TotalRawBytes = _snapshots.Sum(s => s.TotalRawBytes),
                    TotalStoredBytes = _snapshots.Sum(s => s.TotalStoredBytes),
                    LastSnapshotAtUtc = _snapshots.Max(s => s.CreatedAtUtc),
                },
            ]);

        public Task<IReadOnlyList<SaveSnapshotFileRecord>> GetSnapshotFilesAsync(string snapshotId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SaveSnapshotFileRecord>>(
            [
                new SaveSnapshotFileRecord
                {
                    SnapshotId = snapshotId,
                    LogicalPath = "<winAppData>/StarfallRelics/76561198000000000/SR0000.sl2",
                    OriginalPath = @"%APPDATA%\StarfallRelics\76561198000000000\SR0000.sl2",
                    Category = SaveFileCategory.Save,
                    FileSize = 26_410_240,
                    LastWriteTimeUtc = new DateTimeOffset(2026, 12, 12, 11, 20, 0, TimeSpan.Zero),
                    FileBlake3 = "a3f8c1d490be12789012abcdef0123456789abcdef0123456789abcdef012345",
                },
                new SaveSnapshotFileRecord
                {
                    SnapshotId = snapshotId,
                    LogicalPath = "<winAppData>/StarfallRelics/76561198000000000/SR0000.sl2.bak",
                    OriginalPath = @"%APPDATA%\StarfallRelics\76561198000000000\SR0000.sl2.bak",
                    Category = SaveFileCategory.Save,
                    FileSize = 380_928,
                    LastWriteTimeUtc = new DateTimeOffset(2026, 12, 12, 11, 15, 0, TimeSpan.Zero),
                    FileBlake3 = "9b21e44a771c54901234567890abcdef0123456789abcdef0123456789abcdef",
                },
                new SaveSnapshotFileRecord
                {
                    SnapshotId = snapshotId,
                    LogicalPath = "<winAppData>/StarfallRelics/GraphicsConfig.xml",
                    OriginalPath = @"%APPDATA%\StarfallRelics\GraphicsConfig.xml",
                    Category = SaveFileCategory.Config,
                    FileSize = 4_096,
                    LastWriteTimeUtc = new DateTimeOffset(2026, 12, 10, 14, 0, 0, TimeSpan.Zero),
                    FileBlake3 = "51c98a112f09a411223344556677889900aabbccddeeff112233445566778899",
                },
                new SaveSnapshotFileRecord
                {
                    SnapshotId = snapshotId,
                    LogicalPath = "registry://HKCU/Software/StarfallStudio/Relics",
                    OriginalPath = @"HKCU\Software\StarfallStudio\Relics",
                    Category = SaveFileCategory.RegistryExport,
                    FileSize = 512,
                    LastWriteTimeUtc = new DateTimeOffset(2026, 12, 12, 11, 20, 0, TimeSpan.Zero),
                    FileBlake3 = "77df100c9921bc4511223344556677889900aabbccddeeff1122334455667788",
                },
            ]);

        public Task<CasVaultStatsDto> GetVaultStatsAsync(CancellationToken ct = default) =>
            Task.FromResult(new CasVaultStatsDto
            {
                TotalChunkCount = 46,
                ReferencedChunkCount = 46,
                TotalRawBytes = _snapshots.Sum(s => s.TotalRawBytes),
                TotalCompressedBytes = _snapshots.Sum(s => s.TotalStoredBytes),
                TotalSnapshotRawBytes = _snapshots.Sum(s => s.TotalRawBytes),
            });

        public Task<SaveSnapshotDiffDto> DiffSnapshotsAsync(string leftId, string rightId, CancellationToken ct = default) =>
            Task.FromResult(new SaveSnapshotDiffDto { BaseLabel = leftId, TargetLabel = rightId });
        public Task<SaveSnapshotDiffDto> DiffSnapshotWithDiskAsync(string snapshotId, CancellationToken ct = default) =>
            Task.FromResult(new SaveSnapshotDiffDto { BaseLabel = snapshotId, TargetLabel = "当前磁盘现场" });
        public Task<CreateSaveSnapshotResult> CreateSnapshotAsync(CreateSaveSnapshotRequest request, CancellationToken ct = default) =>
            Task.FromResult(new CreateSaveSnapshotResult { Succeeded = true, Skipped = true, Message = "ok" });
        public Task<SaveRestoreOutcome> RollbackToSnapshotAsync(RollbackSaveRequest request, CancellationToken ct = default) =>
            Task.FromResult(new SaveRestoreOutcome { Succeeded = true, Message = "ok" });
        public Task<ForkBranchResult> CreateBranchAsync(ForkBranchRequest request, CancellationToken ct = default) =>
            Task.FromResult(new ForkBranchResult { Succeeded = true, Message = "ok" });
        public Task<SaveRestoreOutcome> SwitchBranchAsync(SwitchBranchRequest request, CancellationToken ct = default) =>
            Task.FromResult(new SaveRestoreOutcome { Succeeded = true, Message = "ok" });
        public Task<SaveBranchRecord?> RenameBranchAsync(string branchId, string newName, string? desc = null, string? colorHex = null, CancellationToken ct = default) =>
            Task.FromResult<SaveBranchRecord?>(null);
        public Task<DeleteBranchResult> DeleteBranchAsync(string branchId, bool deleteSnapshots = false, CancellationToken ct = default) =>
            Task.FromResult(new DeleteBranchResult(true, "ok"));
        public Task<bool> SetSnapshotPinnedAsync(string snapshotId, bool isPinned, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> UpdateSnapshotNoteAsync(string snapshotId, string? note, CancellationToken ct = default) => Task.FromResult(true);
        public Task<DeleteSnapshotResult> DeleteSnapshotAsync(string snapshotId, CancellationToken ct = default) =>
            Task.FromResult(new DeleteSnapshotResult(true, "ok"));
        public Task<ExportSnapshotResult> ExportSnapshotToFolderAsync(string snapshotId, string targetDir, CancellationToken ct = default) =>
            Task.FromResult(new ExportSnapshotResult(true, "ok", targetDir, 4, 1));
        public Task<LegacyPreTrainerImportReport> ImportLegacyPreTrainerSnapshotsAsync(string gameId, CancellationToken ct = default) =>
            Task.FromResult(new LegacyPreTrainerImportReport(0, 0, 0, [], []));
        public Task<SaveGcReport> RunCasGarbageCollectionAsync(TimeSpan? grace = null, CancellationToken ct = default) =>
            Task.FromResult(new SaveGcReport(0, 0, 46, 16_800_000));
    }

    private sealed class SyntheticCloudSaveSyncService(SyntheticSaveTimeMachineService saves) : ICloudSaveSyncService
    {
        private readonly List<CloudSyncEndpointRecord> _endpoints =
        [
            new CloudSyncEndpointRecord
            {
                EndpointId = "ep-r2",
                DisplayName = "Cloudflare R2 (SPPK 32MB)",
                ProviderType = CloudSyncProviderType.S3,
                EndpointUrl = "https://s3.example.invalid/spawn-saves",
                IsDefault = true,
            },
        ];

        public Task<IReadOnlyList<CloudSyncEndpointRecord>> ListEndpointsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CloudSyncEndpointRecord>>(_endpoints);
        public Task<CloudSyncEndpointRecord> SaveEndpointAsync(CloudSyncEndpointRecord ep, CloudSyncEndpointSecrets? secrets = null, CancellationToken ct = default) =>
            Task.FromResult(ep);
        public Task<bool> DeleteEndpointAsync(string id, CancellationToken ct = default) => Task.FromResult(true);
        public Task<CloudSyncEndpointTestResult> TestEndpointConnectionAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(new CloudSyncEndpointTestResult(true, "连接正常", 18));
        public async Task<CloudSyncPlanPreview> PlanSyncAsync(string gameId, string? epId = null, CancellationToken ct = default)
        {
            SaveTreeGraphDto g = await saves.GetSaveTreeGraphAsync(gameId, ct);
            return new CloudSyncPlanPreview
            {
                GameId = gameId,
                EndpointId = epId ?? "ep-r2",
                Relation = CloudSyncRelation.UpToDate,
                Message = "已与云端保持最新",
                LocalHeadSnapshot = g.Nodes.FirstOrDefault(n => n.IsCurrentHead)?.Snapshot,
            };
        }
        public Task<CloudSyncExecutionReport> ExecuteSyncAsync(string gameId, string? epId = null, CloudDivergenceResolution? res = null, IProgress<CloudSyncProgressTick>? p = null, CancellationToken ct = default) =>
            Task.FromResult(new CloudSyncExecutionReport { Succeeded = true, Relation = CloudSyncRelation.UpToDate, Message = "ok" });
        public Task<IReadOnlyList<CloudSyncExecutionReport>> SyncAllConfiguredGamesAsync(IProgress<CloudSyncProgressTick>? p = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CloudSyncExecutionReport>>([]);
    }
}
