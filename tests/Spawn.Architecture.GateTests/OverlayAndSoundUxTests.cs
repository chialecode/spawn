using System.Buffers.Binary;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using System.Xml.Linq;
using SkiaSharp;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Host.Services;
using Spawn.Host.ViewModels;
using Spawn.OverlayHost.Audio;
using Spawn.OverlayHost.Interop;
using Spawn.OverlayHost.Services;
using Spawn.OverlayHost.Views;
using Xunit;
using Path = System.IO.Path;

namespace Spawn.Architecture.GateTests;

/// <summary>
/// Offline, zero-focus, zero-audio unit tests covering Overlay visual/layout fixes, fullscreen monitor placement,
/// queue congestion governance, preview replacement, OverlayHostProcessManager cold-start diagnostics,
/// and SynthesizedUnlockSoundPlayer rare/platinum enhancement, WAV validation, and Steam re-probe behavior.
/// </summary>
[Collection(WpfStaHeadlessCollection.Name)]
public sealed class OverlayAndSoundUxTests
{
    private static readonly double[] SteamDpiTestScales = [1.0, 1.25, 1.5, 2.0];
    [Fact]
    public void OverlayToastWindow_XboxTheme_NonRareUsesGreenPaletteWithoutPurpleDiamond_AndRareShowsPurpleDiamond()
    {
        RunOnSta(() =>
        {
            using var silentPlayer = new SynthesizedUnlockSoundPlayer(forceSilent: true);
            var window = new OverlayToastWindow(silentPlayer);
            try
            {
                // 1. Standard non-rare Xbox achievement: green palette everywhere, purple diamond pill collapsed.
                window.PrepareForHeadlessRender(new OverlayToastRequest
                {
                    GameTitle = "LIMBO",
                    AchievementApiName = "ACH_COMMON",
                    DisplayName = "方向错误",
                    Description = "这是不对的。",
                    Theme = OverlayThemeKind.XboxRare,
                    IsRare = false,
                    GlobalPercent = 54.2,
                    MuteSound = true,
                    SoundVolume = 0.0,
                });

                var xboxCard = Assert.IsType<Border>(window.FindName("XboxCard"));
                var xboxIconBorder = Assert.IsType<Border>(window.FindName("XboxIconBorder"));
                var xboxFallback = Assert.IsType<System.Windows.Shapes.Path>(window.FindName("XboxFallbackGlyph"));
                var xboxHeader = Assert.IsType<TextBlock>(window.FindName("XboxHeaderText"));
                var xboxDiamond = Assert.IsType<Border>(window.FindName("XboxDiamondBadge"));

                Assert.Equal(Visibility.Visible, xboxCard.Visibility);
                Assert.Equal(Visibility.Collapsed, xboxDiamond.Visibility);

                Color cardBorder = Assert.IsType<SolidColorBrush>(xboxCard.BorderBrush).Color;
                Color iconBorder = Assert.IsType<SolidColorBrush>(xboxIconBorder.BorderBrush).Color;
                Color iconBg = Assert.IsType<SolidColorBrush>(xboxIconBorder.Background).Color;
                Color fallbackFill = Assert.IsType<SolidColorBrush>(xboxFallback.Fill).Color;
                Color headerFg = Assert.IsType<SolidColorBrush>(xboxHeader.Foreground).Color;

                AssertGreenDominant(cardBorder, "Xbox non-rare card border");
                AssertGreenDominant(iconBorder, "Xbox non-rare icon border");
                AssertGreenDominant(iconBg, "Xbox non-rare icon background");
                AssertGreenDominant(fallbackFill, "Xbox non-rare fallback glyph");
                AssertGreenDominant(headerFg, "Xbox non-rare header foreground");

                // 2. Rare (<10%) Xbox achievement: purple border/circle + visible diamond rarity badge.
                window.PrepareForHeadlessRender(new OverlayToastRequest
                {
                    GameTitle = "LIMBO",
                    AchievementApiName = "ACH_RARE",
                    DisplayName = "叮当声！",
                    Description = "收集隐藏彩蛋并通关",
                    Theme = OverlayThemeKind.XboxRare,
                    IsRare = false,
                    GlobalPercent = 3.2,
                    MuteSound = true,
                    SoundVolume = 0.0,
                });

                Assert.Equal(Visibility.Visible, xboxDiamond.Visibility);
                var percentText = Assert.IsType<TextBlock>(window.FindName("XboxPercentText"));
                Assert.Equal("3.2%", percentText.Text);

                Color rareBorder = Assert.IsType<SolidColorBrush>(xboxCard.BorderBrush).Color;
                Color rareIconBorder = Assert.IsType<SolidColorBrush>(xboxIconBorder.BorderBrush).Color;
                AssertPurpleDominant(rareBorder, "Xbox rare card border");
                AssertPurpleDominant(rareIconBorder, "Xbox rare icon border");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void OverlayToastWindow_SteamDesktopStyle_Enforces283x70LayoutSharp44IconRareHaloAndDynamicThreeLineBudget()
    {
        RunOnSta(() =>
        {
            using var silentPlayer = new SynthesizedUnlockSoundPlayer(forceSilent: true);
            var window = new OverlayToastWindow(silentPlayer);
            try
            {
                const int steamW = 283;
                const int steamH = 70;
                string longDesc = "在不死亡超过五次且不触发任何隐藏机关的前提下连续完成全部核心章节并开启最终秘境终点大门";

                // 1. Non-rare Steam toast with 1-line title + long description -> 2-line description budget (MaxHeight=32), rare halo hidden.
                window.PrepareForHeadlessRender(new OverlayToastRequest
                {
                    GameTitle = "LIMBO",
                    AchievementApiName = "ACH_COMMON_STEAM",
                    DisplayName = "方向错误",
                    Description = longDesc,
                    Theme = OverlayThemeKind.Steam,
                    IsRare = false,
                    GlobalPercent = 42.5,
                    MuteSound = true,
                    SoundVolume = 0.0,
                });

                Assert.Equal(OverlayToastWindow.SteamWindowWidthDip, window.Width);
                Assert.Equal(OverlayToastWindow.SteamWindowHeightDip, window.Height);

                FrameworkElement stage = window.VisualStage;
                Assert.Equal(new Thickness(0), stage.Margin);
                Assert.True(stage.ClipToBounds);

                stage.Measure(new Size(steamW, steamH));
                stage.Arrange(new Rect(0, 0, steamW, steamH));
                stage.UpdateLayout();

                // UseLayoutRounding="True" snaps odd DIP widths (e.g., 283 at 150% DPI = 424.5px -> 424px = 282.67 DIP) within <= 1 DIP.
                Assert.InRange(stage.ActualWidth, steamW - 1.0, steamW + 1.0);
                Assert.InRange(stage.ActualHeight, steamH - 1.0, steamH + 1.0);

                // Obsolete non-authentic Steam header row, amber pill badge, and bottom progress bar must be removed.
                Assert.Null(window.FindName("SteamHeaderText"));
                Assert.Null(window.FindName("SteamRareBadge"));
                Assert.Null(window.FindName("SteamProgressScale"));

                var steamCard = Assert.IsType<Border>(window.FindName("SteamCard"));
                var steamWatermark = Assert.IsType<Grid>(window.FindName("SteamWatermarkLayer"));
                var steamIconFrame = Assert.IsType<Border>(window.FindName("SteamIconFrame"));
                var steamRareGlow = Assert.IsType<Grid>(window.FindName("SteamRareGlowLayer"));
                var steamTitle = Assert.IsType<TextBlock>(window.FindName("SteamTitleText"));
                var steamDesc = Assert.IsType<TextBlock>(window.FindName("SteamDescText"));
                var shimmerCanvas = Assert.IsType<Canvas>(window.FindName("ShimmerCanvas"));

                Assert.Equal(Visibility.Visible, steamCard.Visibility);
                Assert.Equal(Visibility.Collapsed, shimmerCanvas.Visibility);
                Assert.Equal(new CornerRadius(0), steamCard.CornerRadius);
                Assert.Equal(new Thickness(0), steamCard.BorderThickness);
                Assert.True(steamCard.ClipToBounds);
                Assert.Equal(0.05, steamWatermark.Opacity, precision: 3);

                var bgBrush = Assert.IsType<RadialGradientBrush>(steamCard.Background);
                Assert.Equal(BrushMappingMode.RelativeToBoundingBox, bgBrush.MappingMode);
                Assert.Equal(new Point(0, 0), bgBrush.Center);
                Assert.Equal(new Point(0, 0), bgBrush.GradientOrigin);
                Assert.Equal(1.5542, bgBrush.RadiusX, precision: 4);
                Assert.Equal(1.0, bgBrush.RadiusY, precision: 3);
                Assert.Equal(Color.FromRgb(0x23, 0x26, 0x2E), bgBrush.GradientStops[0].Color);
                Assert.Equal(Color.FromRgb(0x0E, 0x14, 0x1B), bgBrush.GradientStops[1].Color);

                // 44x44 sharp square icon with zero corner radius and zero border.
                Assert.Equal(44.0, steamIconFrame.Width);
                Assert.Equal(44.0, steamIconFrame.Height);
                Assert.Equal(new CornerRadius(0), steamIconFrame.CornerRadius);
                Assert.Equal(new Thickness(0), steamIconFrame.BorderThickness);

                // Non-rare achievement hides SteamRareGlowLayer completely.
                Assert.Equal(Visibility.Collapsed, steamRareGlow.Visibility);
                int commonGoldenPixels = CountGoldenHaloPixels(stage, steamW, steamH);

                // Typography & 1-line title -> 2-line description (MaxHeight = 32, total <= 48px inside 50px content area).
                Assert.Equal(OverlayToastWindow.SteamDesktopFontStack, TextElement.GetFontFamily(steamCard).Source);
                Assert.Equal(OverlayToastWindow.SteamDesktopFontStack, steamTitle.FontFamily.Source);
                Assert.Equal(OverlayToastWindow.SteamDesktopFontStack, steamDesc.FontFamily.Source);
                Assert.Equal(12.0, steamTitle.FontSize);
                Assert.Equal(FontWeights.Normal, steamTitle.FontWeight);
                Assert.Equal(16.0, steamTitle.LineHeight);
                Assert.Equal(Color.FromRgb(0xFF, 0xFF, 0xFF), Assert.IsType<SolidColorBrush>(steamTitle.Foreground).Color);
                Assert.Equal(TextTrimming.CharacterEllipsis, steamTitle.TextTrimming);
                Assert.Equal(12.0, steamDesc.FontSize);
                Assert.Equal(FontWeights.Light, steamDesc.FontWeight);
                Assert.Equal(16.0, steamDesc.LineHeight);
                Assert.Equal(Color.FromRgb(0x8B, 0x92, 0x9A), Assert.IsType<SolidColorBrush>(steamDesc.Foreground).Color);
                Assert.Equal(TextTrimming.CharacterEllipsis, steamDesc.TextTrimming);
                Assert.Equal(Visibility.Visible, steamDesc.Visibility);
                Assert.True(steamTitle.ActualHeight <= 16.5, $"Expected 1-line title <= 16.5px, got {steamTitle.ActualHeight}");
                Assert.Equal(32.0, steamDesc.MaxHeight);
                Assert.True(steamDesc.ActualHeight > 20.0 && steamDesc.ActualHeight <= 32.5, $"Expected 2-line desc in (20, 32.5], got {steamDesc.ActualHeight}");
                Assert.True(steamTitle.ActualHeight + steamDesc.ActualHeight <= 48.5);

                // 2. Rare (<10%) Steam toast with 2-line title + long description -> dynamically tightens desc to 1 line (MaxHeight=16) and reveals golden halo.
                window.PrepareForHeadlessRender(new OverlayToastRequest
                {
                    GameTitle = "The Elder Scrolls V: Skyrim",
                    AchievementApiName = "ACH_RARE_LONG_TITLE",
                    DisplayName = "超长两行标题成就验证条目名称确保动态收紧描述行高不溢出",
                    Description = longDesc,
                    Theme = OverlayThemeKind.Steam,
                    IsRare = false,
                    GlobalPercent = 1.8,
                    MuteSound = true,
                    SoundVolume = 0.0,
                });

                stage.Measure(new Size(steamW, steamH));
                stage.Arrange(new Rect(0, 0, steamW, steamH));
                stage.UpdateLayout();

                Assert.Equal(Visibility.Visible, steamRareGlow.Visibility);
                int rareGoldenPixels = CountGoldenHaloPixels(stage, steamW, steamH);
                Assert.True(
                    rareGoldenPixels > commonGoldenPixels + 40,
                    $"Expected rare golden halo to render visible amber/gold pixels around icon (rare={rareGoldenPixels}, common={commonGoldenPixels}).");

                Assert.True(steamTitle.ActualHeight > 20.0 && steamTitle.ActualHeight <= 32.5, $"Expected 2-line title in (20, 32.5], got {steamTitle.ActualHeight}");
                Assert.Equal(16.0, steamDesc.MaxHeight);
                Assert.True(steamDesc.ActualHeight <= 16.5, $"Expected desc dynamically clamped to 1 line (<= 16.5px), got {steamDesc.ActualHeight}");
                Assert.True(steamTitle.ActualHeight + steamDesc.ActualHeight <= 48.5, $"Combined Steam text height overflowed 48px budget: {steamTitle.ActualHeight + steamDesc.ActualHeight}");
                Point descBottomLeft = steamDesc.TransformToAncestor(stage).Transform(new Point(0, steamDesc.ActualHeight));
                Assert.True(descBottomLeft.Y <= steamH, $"Steam description overflowed 70px card height ({descBottomLeft.Y} > {steamH}).");

                // 3. Empty description collapses SteamDescText cleanly without fabricating a header fallback.
                window.PrepareForHeadlessRender(new OverlayToastRequest
                {
                    GameTitle = "LIMBO",
                    AchievementApiName = "ACH_NO_DESC",
                    DisplayName = "无描述成就",
                    Description = "   ",
                    Theme = OverlayThemeKind.Steam,
                    IsRare = true,
                    GlobalPercent = null,
                    MuteSound = true,
                    SoundVolume = 0.0,
                });
                Assert.Equal(Visibility.Visible, steamRareGlow.Visibility);
                Assert.Equal(Visibility.Collapsed, steamDesc.Visibility);

                // 4. PS5 & Xbox themes preserve their 424x132 capsule dimensions, 10px stage margin, shimmer canvas, and text wrapping intact.
                window.PrepareForHeadlessRender(new OverlayToastRequest
                {
                    GameTitle = "LIMBO",
                    AchievementApiName = "ACH_PS5_KEEP",
                    DisplayName = "金杯回归保护",
                    Description = longDesc,
                    Theme = OverlayThemeKind.Ps5Trophy,
                    IsRare = true,
                    GlobalPercent = 4.2,
                    MuteSound = true,
                    SoundVolume = 0.0,
                });
                Assert.Equal(OverlayToastWindow.ClassicWindowWidthDip, window.Width);
                Assert.Equal(OverlayToastWindow.ClassicWindowHeightDip, window.Height);
                Assert.Equal(new Thickness(OverlayToastWindow.ClassicStageMarginDip), stage.Margin);
                Assert.False(stage.ClipToBounds);
                Assert.Equal(Visibility.Visible, shimmerCanvas.Visibility);

                var ps5Grade = Assert.IsType<TextBlock>(window.FindName("Ps5GradeLabel"));
                var ps5Desc = Assert.IsType<TextBlock>(window.FindName("Ps5DescText"));
                var xboxHeader = Assert.IsType<TextBlock>(window.FindName("XboxHeaderText"));
                var xboxDesc = Assert.IsType<TextBlock>(window.FindName("XboxDescText"));
                Assert.Equal(TextTrimming.CharacterEllipsis, ps5Grade.TextTrimming);
                Assert.Equal(TextTrimming.CharacterEllipsis, xboxHeader.TextTrimming);
                Assert.Equal(TextWrapping.Wrap, ps5Desc.TextWrapping);
                Assert.Equal(TextWrapping.Wrap, xboxDesc.TextWrapping);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void OverlayToastWindow_SteamDesktopFontStackAndLightDescription_AlignsChineseFallbackPreservesRootAndClampsAcrossDpi()
    {
        const string canonicalUiFontStack =
            "Inter, Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI, Microsoft YaHei";
        const string canonicalMonoFontStack =
            "JetBrains Mono, Cascadia Mono, Consolas, Microsoft YaHei UI, Microsoft YaHei";
        const string expectedSteamFontStack =
            "Motiva Sans, Inter, Segoe UI, Microsoft YaHei";

        Assert.Equal(expectedSteamFontStack, OverlayToastWindow.SteamDesktopFontStack);

        string repoRoot = LocateRepositoryRoot();
        XNamespace xamlNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";

        // 1. Static XAML & source hygiene guards: SteamCard declares Steam font stack, root preserves CanonicalUiFontStack,
        //    SteamDescText uses Light (300), MeasureSteamTitleLineCount never falls back to window root FontFamily,
        //    and zero proprietary Motiva Sans font binaries are bundled in the repository.
        XDocument overlayDoc = XDocument.Load(Path.Combine(repoRoot, "src", "Spawn.OverlayHost", "Views", "OverlayToastWindow.xaml"));
        XElement overlayRoot = overlayDoc.Root!;
        Assert.Equal(canonicalUiFontStack, (string?)overlayRoot.Attribute("FontFamily"));
        Assert.Equal("Tabular", (string?)overlayRoot.Attribute("Typography.NumeralAlignment"));

        XElement steamCardEl = overlayDoc.Descendants(xamlNs + "Border")
            .Single(el => string.Equals((string?)el.Attribute(xNs + "Name"), "SteamCard", StringComparison.Ordinal));
        Assert.Equal(expectedSteamFontStack, (string?)steamCardEl.Attribute("TextElement.FontFamily"));

        XElement steamTitleEl = overlayDoc.Descendants(xamlNs + "TextBlock")
            .Single(el => string.Equals((string?)el.Attribute(xNs + "Name"), "SteamTitleText", StringComparison.Ordinal));
        Assert.Equal("Normal", (string?)steamTitleEl.Attribute("FontWeight"));

        XElement steamDescEl = overlayDoc.Descendants(xamlNs + "TextBlock")
            .Single(el => string.Equals((string?)el.Attribute(xNs + "Name"), "SteamDescText", StringComparison.Ordinal));
        Assert.Equal("Light", (string?)steamDescEl.Attribute("FontWeight"));

        string windowCsSource = File.ReadAllText(
            Path.Combine(repoRoot, "src", "Spawn.OverlayHost", "Views", "OverlayToastWindow.xaml.cs"),
            Encoding.UTF8);
        Assert.DoesNotContain("SteamTitleText.FontFamily ?? FontFamily", windowCsSource, StringComparison.Ordinal);

        foreach (string searchDir in new[] { Path.Combine(repoRoot, "assets"), Path.Combine(repoRoot, "src") })
        {
            if (Directory.Exists(searchDir))
            {
                string[] bundledMotivaFiles = Directory.GetFiles(searchDir, "*motiva*", SearchOption.AllDirectories);
                Assert.Empty(bundledMotivaFiles);
            }
        }

        // 2. Headless STA runtime verification: font inheritance, weights, PS5/Xbox non-regression, and dynamic 3-line clamping across DPIs.
        RunOnSta(() =>
        {
            using var silentPlayer = new SynthesizedUnlockSoundPlayer(forceSilent: true);
            var window = new OverlayToastWindow(silentPlayer);
            try
            {
                var steamCard = Assert.IsType<Border>(window.FindName("SteamCard"));
                var steamTitle = Assert.IsType<TextBlock>(window.FindName("SteamTitleText"));
                var steamDesc = Assert.IsType<TextBlock>(window.FindName("SteamDescText"));
                var ps5Grade = Assert.IsType<TextBlock>(window.FindName("Ps5GradeLabel"));
                var ps5Title = Assert.IsType<TextBlock>(window.FindName("Ps5TitleText"));
                var ps5Desc = Assert.IsType<TextBlock>(window.FindName("Ps5DescText"));
                var xboxHeader = Assert.IsType<TextBlock>(window.FindName("XboxHeaderText"));
                var xboxTitle = Assert.IsType<TextBlock>(window.FindName("XboxTitleText"));
                var xboxDesc = Assert.IsType<TextBlock>(window.FindName("XboxDescText"));
                var xboxPercent = Assert.IsType<TextBlock>(window.FindName("XboxPercentText"));

                // Window root and PS5/Xbox cards preserve CanonicalUiFontStack (+ mono badge), while SteamCard resolves SteamDesktopFontStack.
                Assert.Equal(canonicalUiFontStack, window.FontFamily.Source);
                Assert.Equal(FontNumeralAlignment.Tabular, Typography.GetNumeralAlignment(window));
                Assert.Equal(expectedSteamFontStack, TextElement.GetFontFamily(steamCard).Source);
                Assert.Equal(expectedSteamFontStack, steamTitle.FontFamily.Source);
                Assert.Equal(expectedSteamFontStack, steamDesc.FontFamily.Source);
                Assert.Equal(expectedSteamFontStack, window.ResolveSteamFontFamily().Source);

                Assert.Equal(FontWeights.Normal, steamTitle.FontWeight);
                Assert.Equal(400, steamTitle.FontWeight.ToOpenTypeWeight());
                Assert.Equal(FontWeights.Light, steamDesc.FontWeight);
                Assert.Equal(300, steamDesc.FontWeight.ToOpenTypeWeight());

                Assert.Equal(canonicalUiFontStack, ps5Grade.FontFamily.Source);
                Assert.Equal(canonicalUiFontStack, ps5Title.FontFamily.Source);
                Assert.Equal(canonicalUiFontStack, ps5Desc.FontFamily.Source);
                Assert.Equal(canonicalUiFontStack, xboxHeader.FontFamily.Source);
                Assert.Equal(canonicalUiFontStack, xboxTitle.FontFamily.Source);
                Assert.Equal(canonicalUiFontStack, xboxDesc.FontFamily.Source);
                Assert.Equal(canonicalMonoFontStack, xboxPercent.FontFamily.Source);

                // FormattedText title line measurement stays consistent across 100%, 125%, 150%, and 200% DPI for both CJK and English strings.
                const string shortCjkTitle = "方向错误";
                const string longCjkTitle = "超长两行标题成就验证条目名称确保动态收紧描述行高不溢出";
                const string shortEnTitle = "Wrong Way";
                const string longEnTitle = "Master of Every Hidden Realm and Secret Trial in the Citadel";

                foreach (double pixelsPerDip in SteamDpiTestScales)
                {
                    Assert.Equal(1, window.MeasureSteamTitleLineCount(shortCjkTitle, pixelsPerDip));
                    Assert.Equal(2, window.MeasureSteamTitleLineCount(longCjkTitle, pixelsPerDip));
                    Assert.Equal(1, window.MeasureSteamTitleLineCount(shortEnTitle, pixelsPerDip));
                    Assert.Equal(2, window.MeasureSteamTitleLineCount(longEnTitle, pixelsPerDip));
                }

                // Dynamic 3-line (48px) clamping with zero overflow for both English and CJK payloads under the Steam font stack and Light description.
                const int steamW = 283;
                const int steamH = 70;
                const string longEnDesc = "Complete every hidden gauntlet across the entire campaign without taking damage or activating any checkpoints.";
                const string longCjkDesc = "在不死亡超过五次且不触发任何隐藏机关的前提下连续完成全部核心章节并开启最终秘境终点大门";
                FrameworkElement stage = window.VisualStage;

                var layoutCases = new (string Title, string Desc, bool ExpectTwoLineTitle)[]
                {
                    (shortEnTitle, longEnDesc, false),
                    (longEnTitle, longEnDesc, true),
                    (shortCjkTitle, longCjkDesc, false),
                    (longCjkTitle, longCjkDesc, true),
                };

                foreach (var (title, desc, expectTwoLineTitle) in layoutCases)
                {
                    window.PrepareForHeadlessRender(new OverlayToastRequest
                    {
                        GameTitle = "LIMBO",
                        AchievementApiName = expectTwoLineTitle ? "ACH_TWO_LINE" : "ACH_ONE_LINE",
                        DisplayName = title,
                        Description = desc,
                        Theme = OverlayThemeKind.Steam,
                        IsRare = false,
                        GlobalPercent = 35.0,
                        MuteSound = true,
                        SoundVolume = 0.0,
                    });

                    stage.Measure(new Size(steamW, steamH));
                    stage.Arrange(new Rect(0, 0, steamW, steamH));
                    stage.UpdateLayout();

                    if (expectTwoLineTitle)
                    {
                        Assert.True(steamTitle.ActualHeight > 20.0 && steamTitle.ActualHeight <= 32.5, $"Expected 2-line title for '{title}', got {steamTitle.ActualHeight}");
                        Assert.Equal(16.0, steamDesc.MaxHeight);
                        Assert.Equal(TextWrapping.NoWrap, steamDesc.TextWrapping);
                        Assert.True(steamDesc.ActualHeight <= 16.5, $"Expected 1-line clamped desc for '{title}', got {steamDesc.ActualHeight}");
                    }
                    else
                    {
                        Assert.True(steamTitle.ActualHeight <= 16.5, $"Expected 1-line title for '{title}', got {steamTitle.ActualHeight}");
                        Assert.Equal(32.0, steamDesc.MaxHeight);
                        Assert.Equal(TextWrapping.Wrap, steamDesc.TextWrapping);
                        Assert.True(steamDesc.ActualHeight > 20.0 && steamDesc.ActualHeight <= 32.5, $"Expected 2-line desc for '{title}', got {steamDesc.ActualHeight}");
                    }

                    Assert.True(
                        steamTitle.ActualHeight + steamDesc.ActualHeight <= 48.5,
                        $"Combined Steam text height overflowed 48px budget for '{title}': {steamTitle.ActualHeight + steamDesc.ActualHeight}");

                    Point descBottomLeft = steamDesc.TransformToAncestor(stage).Transform(new Point(0, steamDesc.ActualHeight));
                    Assert.True(
                        descBottomLeft.Y <= steamH,
                        $"Steam description overflowed 70px card height for '{title}': {descBottomLeft.Y} > {steamH}");
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void OverlayToastWindow_SteamFlushCornerPositioningSlideOffsetsAndHoldDuration_PreservePs5AndXboxMetrics()
    {
        // 1. Hold duration: Steam defaults to 5000ms while honoring explicit DisplayDurationMs and custom DurationMs.
        Assert.Equal(5000, OverlayToastWindow.ResolveHoldDurationMs(MakeToast("STEAM_DEF", durationMs: 4500, theme: OverlayThemeKind.Steam)));
        Assert.Equal(2200, OverlayToastWindow.ResolveHoldDurationMs(MakeToast("STEAM_ACCEL", durationMs: 4500, theme: OverlayThemeKind.Steam) with { DisplayDurationMs = 2200 }));
        Assert.Equal(4500, OverlayToastWindow.ResolveHoldDurationMs(MakeToast("STEAM_EXPLICIT_DISP", durationMs: 4500, theme: OverlayThemeKind.Steam) with { DisplayDurationMs = 4500 }));
        Assert.Equal(3200, OverlayToastWindow.ResolveHoldDurationMs(MakeToast("STEAM_CUSTOM", durationMs: 3200, theme: OverlayThemeKind.Steam)));
        Assert.Equal(4500, OverlayToastWindow.ResolveHoldDurationMs(MakeToast("PS5_DEF", durationMs: 4500, theme: OverlayThemeKind.Ps5Trophy)));
        Assert.Equal(4500, OverlayToastWindow.ResolveHoldDurationMs(MakeToast("XBOX_DEF", durationMs: 4500, theme: OverlayThemeKind.XboxRare)));

        // 2. Slide offsets & duration: Steam slides ±70px over 300ms linear; PS5/Xbox stay ±22px.
        Assert.Equal(300, OverlayToastWindow.SteamSlideDurationMs);
        Assert.Equal(70.0, OverlayToastWindow.ComputeSlideOffsetY(OverlayThemeKind.Steam, OverlayPositionKind.BottomRight));
        Assert.Equal(70.0, OverlayToastWindow.ComputeSlideOffsetY(OverlayThemeKind.Steam, OverlayPositionKind.BottomLeft));
        Assert.Equal(70.0, OverlayToastWindow.ComputeSlideOffsetY(OverlayThemeKind.Steam, OverlayPositionKind.BottomCenter));
        Assert.Equal(-70.0, OverlayToastWindow.ComputeSlideOffsetY(OverlayThemeKind.Steam, OverlayPositionKind.TopRight));
        Assert.Equal(-70.0, OverlayToastWindow.ComputeSlideOffsetY(OverlayThemeKind.Steam, OverlayPositionKind.TopLeft));
        Assert.Equal(-70.0, OverlayToastWindow.ComputeSlideOffsetY(OverlayThemeKind.Steam, OverlayPositionKind.TopCenter));
        Assert.Equal(22.0, OverlayToastWindow.ComputeSlideOffsetY(OverlayThemeKind.Ps5Trophy, OverlayPositionKind.BottomRight));
        Assert.Equal(-22.0, OverlayToastWindow.ComputeSlideOffsetY(OverlayThemeKind.XboxRare, OverlayPositionKind.TopLeft));

        // 3. Corner placement: Steam sits 0px flush at 100% and 150% DPI; PS5/Xbox keep 18 DIP screen margin.
        Assert.Equal(0.0, OverlayToastWindow.GetScreenMarginDip(OverlayThemeKind.Steam));
        Assert.Equal(18.0, OverlayToastWindow.GetScreenMarginDip(OverlayThemeKind.Ps5Trophy));
        Assert.Equal(18.0, OverlayToastWindow.GetScreenMarginDip(OverlayThemeKind.XboxRare));

        var work150 = new OverlayMonitorPlacement.MonitorPlacementBounds(0, 0, 2560, 1392, 144, 144, UsesFullscreenMonitorBounds: false);
        int steamW150 = (int)Math.Round(OverlayToastWindow.SteamWindowWidthDip * 1.5);
        int steamH150 = (int)Math.Round(OverlayToastWindow.SteamWindowHeightDip * 1.5);

        Assert.Equal((2560 - steamW150, 1392 - steamH150), OverlayToastWindow.ComputeTargetPhysicalPosition(work150, steamW150, steamH150, OverlayPositionKind.BottomRight, OverlayThemeKind.Steam));
        Assert.Equal((0, 1392 - steamH150), OverlayToastWindow.ComputeTargetPhysicalPosition(work150, steamW150, steamH150, OverlayPositionKind.BottomLeft, OverlayThemeKind.Steam));
        Assert.Equal((2560 - steamW150, 0), OverlayToastWindow.ComputeTargetPhysicalPosition(work150, steamW150, steamH150, OverlayPositionKind.TopRight, OverlayThemeKind.Steam));
        Assert.Equal((0, 0), OverlayToastWindow.ComputeTargetPhysicalPosition(work150, steamW150, steamH150, OverlayPositionKind.TopLeft, OverlayThemeKind.Steam));
        Assert.Equal(((2560 - steamW150) / 2, 0), OverlayToastWindow.ComputeTargetPhysicalPosition(work150, steamW150, steamH150, OverlayPositionKind.TopCenter, OverlayThemeKind.Steam));
        Assert.Equal(((2560 - steamW150) / 2, 1392 - steamH150), OverlayToastWindow.ComputeTargetPhysicalPosition(work150, steamW150, steamH150, OverlayPositionKind.BottomCenter, OverlayThemeKind.Steam));

        int classicW150 = (int)Math.Round(OverlayToastWindow.ClassicWindowWidthDip * 1.5);
        int classicH150 = (int)Math.Round(OverlayToastWindow.ClassicWindowHeightDip * 1.5);
        int margin150 = (int)Math.Round(18.0 * 1.5); // 27px
        Assert.Equal((2560 - classicW150 - margin150, 1392 - classicH150 - margin150), OverlayToastWindow.ComputeTargetPhysicalPosition(work150, classicW150, classicH150, OverlayPositionKind.BottomRight, OverlayThemeKind.Ps5Trophy));
        Assert.Equal((margin150, margin150), OverlayToastWindow.ComputeTargetPhysicalPosition(work150, classicW150, classicH150, OverlayPositionKind.TopLeft, OverlayThemeKind.XboxRare));

        // 4. Entrance pre-show setup keeps Opacity=0, TranslateY=±70, Scale=1.0 for Steam (vs TranslateY=±22, Scale=0.96 for PS5).
        RunOnSta(() =>
        {
            using var silentPlayer = new SynthesizedUnlockSoundPlayer(forceSilent: true);
            var window = new OverlayToastWindow(silentPlayer);
            try
            {
                var translate = Assert.IsType<TranslateTransform>(window.FindName("StageTranslate"));
                var scale = Assert.IsType<ScaleTransform>(window.FindName("StageScale"));

                window.PrepareForEntranceBeforeAnimation(MakeToast("STEAM_ENTER", theme: OverlayThemeKind.Steam) with { Position = OverlayPositionKind.BottomRight });
                Assert.Equal(0.0, window.VisualStage.Opacity, precision: 3);
                Assert.Equal(70.0, translate.Y, precision: 3);
                Assert.Equal(1.0, scale.ScaleX, precision: 3);
                Assert.Equal(1.0, scale.ScaleY, precision: 3);

                window.PrepareForEntranceBeforeAnimation(MakeToast("STEAM_ENTER_TOP", theme: OverlayThemeKind.Steam) with { Position = OverlayPositionKind.TopRight });
                Assert.Equal(0.0, window.VisualStage.Opacity, precision: 3);
                Assert.Equal(-70.0, translate.Y, precision: 3);

                window.PrepareForEntranceBeforeAnimation(MakeToast("PS5_ENTER", theme: OverlayThemeKind.Ps5Trophy) with { Position = OverlayPositionKind.BottomRight });
                Assert.Equal(0.0, window.VisualStage.Opacity, precision: 3);
                Assert.Equal(22.0, translate.Y, precision: 3);
                Assert.Equal(0.96, scale.ScaleX, precision: 3);
                Assert.Equal(0.96, scale.ScaleY, precision: 3);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task OverlayToastWindow_EntranceStartsAtZeroOpacity_AndOffUiThreadDecodeEliminatesSkiaPngReencode()
    {
        // 1. Source guard: OverlayToastWindow.xaml.cs must not re-encode loaded images back to PNG via Skia.
        string repoRoot = LocateRepositoryRoot();
        string csPath = Path.Combine(repoRoot, "src", "Spawn.OverlayHost", "Views", "OverlayToastWindow.xaml.cs");
        string source = await File.ReadAllTextAsync(csPath, Encoding.UTF8);
        Assert.DoesNotContain("SKEncodedImageFormat.Png", source, StringComparison.Ordinal);

        // 2. Decode a temp PNG on a background thread pool thread and verify frozen cross-thread BitmapSource.
        string tempPng = Path.Combine(Path.GetTempPath(), $"spawn-overlay-icon-{Guid.NewGuid():N}.png");
        try
        {
            using (var bmp = new SKBitmap(64, 64, SKColorType.Bgra8888, SKAlphaType.Premul))
            {
                using (var canvas = new SKCanvas(bmp))
                {
                    canvas.Clear(new SKColor(40, 140, 240, 255));
                }

                using var img = SKImage.FromBitmap(bmp);
                await File.WriteAllBytesAsync(tempPng, img.Encode(SKEncodedImageFormat.Png, 95).ToArray());
            }

            BitmapSource? decodedOnBg = await Task.Run(() => OverlayToastWindow.LoadBitmapOffUiThread(tempPng));
            Assert.NotNull(decodedOnBg);
            Assert.True(decodedOnBg!.IsFrozen);
            Assert.Equal(64, decodedOnBg.PixelWidth);
            Assert.Equal(64, decodedOnBg.PixelHeight);

            // 3. Entrance preparation keeps Opacity = 0 before animation, while headless static render keeps Opacity = 1.
            RunOnSta(() =>
            {
                using var silentPlayer = new SynthesizedUnlockSoundPlayer(forceSilent: true);
                var window = new OverlayToastWindow(silentPlayer);
                try
                {
                    var req = new OverlayToastRequest
                    {
                        GameTitle = "LIMBO",
                        AchievementApiName = "ACH_1",
                        DisplayName = "首帧防闪烁测试",
                        IconPath = tempPng,
                        Theme = OverlayThemeKind.Steam,
                        MuteSound = true,
                        SoundVolume = 0.0,
                    };

                    window.PrepareForEntranceBeforeAnimation(req, decodedOnBg);
                    Assert.Equal(0.0, window.VisualStage.Opacity, precision: 3);

                    window.PrepareForHeadlessRender(req);
                    Assert.Equal(1.0, window.VisualStage.Opacity, precision: 3);
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            if (File.Exists(tempPng))
            {
                File.Delete(tempPng);
            }
        }
    }

    [Fact]
    public void OverlayMonitorPlacement_FullscreenForegroundUsesRcMonitor_WindowedAndShellUseRcWork()
    {
        var rcMonitor = new OverlayMonitorPlacement.ScreenRect(0, 0, 2560, 1440);
        var rcWork = new OverlayMonitorPlacement.ScreenRect(0, 0, 2560, 1392); // 48px taskbar at bottom

        // 1. Borderless fullscreen game covering rcMonitor -> selects full rcMonitor (no floating above hidden taskbar).
        var fullscreenGameRect = new OverlayMonitorPlacement.ScreenRect(0, 0, 2560, 1440);
        var fullscreenBounds = OverlayMonitorPlacement.SelectEffectiveBounds(
            rcMonitor, rcWork, fullscreenGameRect, isShellOrDesktopWindow: false, dpiX: 144, dpiY: 144);
        Assert.True(fullscreenBounds.UsesFullscreenMonitorBounds);
        Assert.Equal(1440, fullscreenBounds.HeightPx);
        Assert.Equal(2560, fullscreenBounds.WidthPx);
        Assert.Equal(144u, fullscreenBounds.DpiX);

        // 2. Normal windowed app -> uses taskbar-aware rcWork.
        var windowedRect = new OverlayMonitorPlacement.ScreenRect(120, 80, 1400, 900);
        var windowedBounds = OverlayMonitorPlacement.SelectEffectiveBounds(
            rcMonitor, rcWork, windowedRect, isShellOrDesktopWindow: false, dpiX: 144, dpiY: 144);
        Assert.False(windowedBounds.UsesFullscreenMonitorBounds);
        Assert.Equal(1392, windowedBounds.HeightPx);

        // 3. Desktop shell window (Progman/WorkerW) covering full monitor -> still uses rcWork.
        var shellBounds = OverlayMonitorPlacement.SelectEffectiveBounds(
            rcMonitor, rcWork, fullscreenGameRect, isShellOrDesktopWindow: true, dpiX: 96, dpiY: 96);
        Assert.False(shellBounds.UsesFullscreenMonitorBounds);
        Assert.Equal(1392, shellBounds.HeightPx);
    }

    [Fact]
    public async Task OverlayToastQueueCoordinator_AcceleratesOver3_CollapsesAt8_ReplacesPreviewImmediately_AndClearsQueue()
    {
        // --- Case 1: Backlog > 3 shortens DisplayDurationMs to 2200ms ---
        var gate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var presented1 = new List<OverlayToastRequest>();
        var all5Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using (var coord = new OverlayToastQueueCoordinator(async (toast, ct) =>
        {
            if (toast.AchievementApiName == "A1")
            {
                await gate1.Task.WaitAsync(ct);
            }

            lock (presented1)
            {
                presented1.Add(toast);
                if (presented1.Count == 5)
                {
                    all5Done.TrySetResult();
                }
            }
        }, interToastDelayMs: 0))
        {
            coord.Enqueue(MakeToast("A1", durationMs: 4500));
            // Enqueue 4 more while A1 is presenting -> queued backlog == 4 (> 3, < 8)
            coord.EnqueueBatch([MakeToast("A2", 4500), MakeToast("A3", 4500), MakeToast("A4", 4500), MakeToast("A5", 4500)]);
            gate1.TrySetResult();
            await all5Done.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }

        Assert.Equal(5, presented1.Count);
        Assert.Equal(OverlayToastQueueCoordinator.AcceleratedDisplayDurationMs, presented1[1].DisplayDurationMs);
        Assert.Equal(4500, presented1[4].DurationMs); // backlog dropped back to <= 3

        // --- Case 2: Backlog >= 8 collapses into one summary toast ("已连续解锁 N 项成就") ---
        var collapsedPresented = new List<OverlayToastRequest>();
        var collapsedDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var coord = new OverlayToastQueueCoordinator((toast, _) =>
        {
            lock (collapsedPresented)
            {
                collapsedPresented.Add(toast);
                collapsedDone.TrySetResult();
            }

            return Task.CompletedTask;
        }, interToastDelayMs: 0))
        {
            var burst = Enumerable.Range(1, 10)
                .Select(i => MakeToast($"BURST_{i}", 4500, isRare: i == 5, isPlatinum: i == 10))
                .ToList();
            coord.EnqueueBatch(burst);
            await collapsedDone.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(50);
        }

        Assert.Single(collapsedPresented);
        Assert.Equal(OverlayToastQueueCoordinator.SyntheticBatchSummaryApiName, collapsedPresented[0].AchievementApiName);
        Assert.Equal("已连续解锁 10 项成就", collapsedPresented[0].DisplayName);
        Assert.True(collapsedPresented[0].IsRare);
        Assert.True(collapsedPresented[0].IsPlatinumCompletion);

        // --- Case 3: ReplaceActivePreview immediately aborts active preview and presents latest style ---
        var firstPreviewStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstPreviewCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPreviewDelivered = new TaskCompletionSource<OverlayToastRequest>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using (var coord = new OverlayToastQueueCoordinator(async (toast, ct) =>
        {
            if (toast.AchievementApiName == "PREVIEW_OLD")
            {
                firstPreviewStarted.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }
                catch (OperationCanceledException)
                {
                    firstPreviewCancelled.TrySetResult();
                    throw;
                }
            }
            else if (toast.AchievementApiName == "PREVIEW_NEW")
            {
                secondPreviewDelivered.TrySetResult(toast);
            }
        }, interToastDelayMs: 0))
        {
            coord.Enqueue(MakeToast("PREVIEW_OLD", 8000, replaceActivePreview: true, theme: OverlayThemeKind.Steam));
            await firstPreviewStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            coord.Enqueue(MakeToast("PREVIEW_NEW", 4500, replaceActivePreview: true, theme: OverlayThemeKind.XboxRare));
            await firstPreviewCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
            OverlayToastRequest latest = await secondPreviewDelivered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(OverlayThemeKind.XboxRare, latest.Theme);
        }

        // --- Case 4: ClearQueue immediately aborts active toast and empties remaining queue ---
        var activeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int afterClearCount = 0;

        await using (var coord = new OverlayToastQueueCoordinator(async (toast, ct) =>
        {
            if (toast.AchievementApiName == "HOLD_1")
            {
                activeStarted.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }
                catch (OperationCanceledException)
                {
                    activeCancelled.TrySetResult();
                    throw;
                }
            }
            else
            {
                Interlocked.Increment(ref afterClearCount);
            }
        }, interToastDelayMs: 0))
        {
            coord.Enqueue(MakeToast("HOLD_1", 8000));
            await activeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            coord.Enqueue(MakeToast("QUEUED_2", 4500));
            coord.Enqueue(MakeToast("QUEUED_3", 4500));

            int cleared = coord.ClearQueue();
            Assert.Equal(3, cleared);
            await activeCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(50);
            Assert.Equal(0, coord.PendingToastCount);
            Assert.Equal(0, Volatile.Read(ref afterClearCount));
        }
    }

    [Fact]
    public async Task OverlayHostProcessManager_ColdStartSkipsRedundantSecondPingAndRecordsLastLaunchError()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"spawn-overlay-mgr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var paths = SpawnPaths.CreateIsolated(tempDir, workspaceRootHint: tempDir);
            var fakeClient = new CountingNullOverlayIpcClient(paths.OverlayPipeName);

            await using var manager = OverlayHostProcessManager.CreateForTesting(
                paths,
                fakeClient,
                forceHeadlessOverride: false,
                overlayExeResolver: () => Path.Combine(tempDir, "Missing.OverlayHost.exe"));

            OverlayHeartbeatReply? reply = await manager.EnsureOverlayRunningAsync();
            Assert.Null(reply);
            // Must NOT perform the old double ping (once outside lock + once inside lock) on cold start.
            Assert.Equal(1, fakeClient.PingCount);
            Assert.False(string.IsNullOrWhiteSpace(manager.LastLaunchError));
            Assert.Contains("Spawn.OverlayHost.exe", manager.LastLaunchError!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SynthesizedUnlockSoundPlayer_RarePlatinumEnhancement_WavValidation_AndSteamReprobe()
    {
        // 1. SteamAuthentic rare/platinum enhancement switch (default OFF per D-24; explicit opt-in ON)
        var commonSteam = MakeToast("COMMON", 4500) with
        {
            SoundPreset = OverlaySoundPreset.SteamAuthentic,
            IsRare = false,
            GlobalPercent = 65.0,
            IsPlatinumCompletion = false,
        };
        var rareSteam = commonSteam with { GlobalPercent = 4.5 };
        var platinumSteam = commonSteam with { IsPlatinumCompletion = true };
        var rareSteamOptIn = rareSteam with { EnhanceRareAndPlatinumSound = true };
        var platinumSteamOptIn = platinumSteam with { EnhanceRareAndPlatinumSound = true };

        var commonPlan = SynthesizedUnlockSoundPlayer.ResolvePlaybackPlan(commonSteam, hasExternalClip: true);
        Assert.True(commonPlan.UseExternalClip);
        Assert.False(commonPlan.IsEnhancedRareOrPlatinum);

        var rareDefaultPlan = SynthesizedUnlockSoundPlayer.ResolvePlaybackPlan(rareSteam, hasExternalClip: true);
        Assert.True(rareDefaultPlan.UseExternalClip);
        Assert.False(rareDefaultPlan.IsEnhancedRareOrPlatinum);

        var platDefaultPlan = SynthesizedUnlockSoundPlayer.ResolvePlaybackPlan(platinumSteam, hasExternalClip: true);
        Assert.True(platDefaultPlan.UseExternalClip);
        Assert.False(platDefaultPlan.IsEnhancedRareOrPlatinum);

        var rareOptInPlan = SynthesizedUnlockSoundPlayer.ResolvePlaybackPlan(rareSteamOptIn, hasExternalClip: true);
        Assert.False(rareOptInPlan.UseExternalClip);
        Assert.True(rareOptInPlan.IsEnhancedRareOrPlatinum);
        Assert.Equal(SynthesizedUnlockSoundPlayer.ChimePreset.RareDiamond, rareOptInPlan.SynthesizedPreset);

        var platOptInPlan = SynthesizedUnlockSoundPlayer.ResolvePlaybackPlan(platinumSteamOptIn, hasExternalClip: true);
        Assert.False(platOptInPlan.UseExternalClip);
        Assert.True(platOptInPlan.IsEnhancedRareOrPlatinum);
        Assert.Equal(SynthesizedUnlockSoundPlayer.ChimePreset.PlatinumCelebration, platOptInPlan.SynthesizedPreset);

        // 2. ValidateCustomWavFile: accepts PCM & IEEE Float, rejects ADPCM / non-WAV / missing with clear Chinese reason
        string tempDir = Path.Combine(Path.GetTempPath(), $"spawn-wav-val-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string pcmPath = Path.Combine(tempDir, "valid_pcm.wav");
            await File.WriteAllBytesAsync(pcmPath, SynthesizedUnlockSoundPlayer.SynthesizeWavBytes(
                SynthesizedUnlockSoundPlayer.ChimePreset.SteamCrystal, 0.8f));
            var pcmResult = SynthesizedUnlockSoundPlayer.ValidateCustomWavFile(pcmPath);
            Assert.True(pcmResult.IsValid, pcmResult.Message);
            Assert.Equal(48000, pcmResult.SampleRate);
            Assert.Equal(2, pcmResult.Channels);
            Assert.Equal(16, pcmResult.BitsPerSample);
            Assert.True(pcmResult.DurationSeconds > 0.2);

            string floatPath = Path.Combine(tempDir, "valid_float32.wav");
            await File.WriteAllBytesAsync(floatPath, BuildMinimalIeeeFloat32Wav(48000, 2, 480));
            var floatResult = SynthesizedUnlockSoundPlayer.ValidateCustomWavFile(floatPath);
            Assert.True(floatResult.IsValid, floatResult.Message);
            Assert.Equal(32, floatResult.BitsPerSample);

            string adpcmPath = Path.Combine(tempDir, "unsupported_adpcm.wav");
            await File.WriteAllBytesAsync(adpcmPath, BuildUnsupportedFormatTagWav(formatTag: 0x0002)); // MS ADPCM
            var adpcmResult = SynthesizedUnlockSoundPlayer.ValidateCustomWavFile(adpcmPath);
            Assert.False(adpcmResult.IsValid);
            Assert.Contains("ADPCM", adpcmResult.Message, StringComparison.OrdinalIgnoreCase);

            string fakeMp3Path = Path.Combine(tempDir, "renamed_mp3.wav");
            await File.WriteAllBytesAsync(fakeMp3Path, new byte[64]); // not RIFF WAVE
            var fakeMp3Result = SynthesizedUnlockSoundPlayer.ValidateCustomWavFile(fakeMp3Path);
            Assert.False(fakeMp3Result.IsValid);
            Assert.Contains("RIFF WAVE", fakeMp3Result.Message, StringComparison.OrdinalIgnoreCase);

            var missingResult = SynthesizedUnlockSoundPlayer.ValidateCustomWavFile(Path.Combine(tempDir, "missing.wav"));
            Assert.False(missingResult.IsValid);
            Assert.Contains("找不到", missingResult.Message, StringComparison.Ordinal);

            // 3. Steam probe cache is NOT permanently stuck on absence: re-probes after cooldown or invalidation.
            int probeCalls = 0;
            bool steamInstalledNow = false;
            DateTimeOffset clock = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);

            using var player = new SynthesizedUnlockSoundPlayer(
                forceSilent: true,
                steamProbe: () =>
                {
                    probeCalls++;
                    return steamInstalledNow
                        ? new SteamClientSoundProbeResult(true, tempDir, pcmPath, null, "OK")
                        : new SteamClientSoundProbeResult(false, null, null, null, "Not installed");
                },
                utcNowProvider: () => clock,
                missingSteamReprobeInterval: TimeSpan.FromSeconds(30));

            Assert.Null(player.TryResolveDecodedExternalClip(commonSteam));
            Assert.Equal(1, probeCalls);

            // Within 30s cooldown: throttled
            clock = clock.AddSeconds(10);
            Assert.Null(player.TryResolveDecodedExternalClip(commonSteam));
            Assert.Equal(1, probeCalls);

            // Steam gets installed and cooldown elapses -> re-probes automatically and loads clip!
            steamInstalledNow = true;
            clock = clock.AddSeconds(35);
            var loadedClip = player.TryResolveDecodedExternalClip(commonSteam);
            Assert.NotNull(loadedClip);
            Assert.Equal(2, probeCalls);
            Assert.True(loadedClip!.Value.FrameCount > 100);

            // Explicit invalidation forces immediate re-probe on next call
            player.InvalidateSteamSoundCache();
            Assert.NotNull(player.TryResolveDecodedExternalClip(commonSteam));
            Assert.Equal(3, probeCalls);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static OverlayToastRequest MakeToast(
        string apiName,
        int durationMs = 4500,
        bool isRare = false,
        bool isPlatinum = false,
        bool replaceActivePreview = false,
        OverlayThemeKind theme = OverlayThemeKind.Steam) =>
        new()
        {
            GameId = "game-1",
            GameTitle = "LIMBO",
            AchievementApiName = apiName,
            DisplayName = $"成就 {apiName}",
            Description = "测试描述",
            Theme = theme,
            IsRare = isRare,
            GlobalPercent = isRare ? 3.5 : 42.0,
            IsPlatinumCompletion = isPlatinum,
            ReplaceActivePreview = replaceActivePreview,
            DurationMs = durationMs,
            MuteSound = true,
            SoundVolume = 0.0,
        };

    private static byte[] BuildMinimalIeeeFloat32Wav(int sampleRate, short channels, int frames)
    {
        int dataBytes = frames * channels * sizeof(float);
        byte[] wav = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 36 + dataBytes);
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 3); // IEEE Float
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), channels);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sampleRate * channels * sizeof(float));
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), (short)(channels * sizeof(float)));
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), 32);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), dataBytes);
        return wav;
    }

    private static byte[] BuildUnsupportedFormatTagWav(ushort formatTag)
    {
        byte[] wav = new byte[64];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 56);
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20, 2), formatTag);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), 2);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), 44100);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), 44100);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), 4);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), 4);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), 20);
        return wav;
    }

    private static void AssertGreenDominant(Color color, string label)
    {
        Assert.True(
            color.G > color.R + 20 && color.G > color.B,
            $"Expected Xbox green-dominant color for {label}, got #{color.R:X2}{color.G:X2}{color.B:X2}.");
    }

    private static void AssertPurpleDominant(Color color, string label)
    {
        Assert.True(
            color.B > color.G + 30 && color.R > color.G + 15,
            $"Expected Xbox purple-dominant color for {label}, got #{color.R:X2}{color.G:X2}{color.B:X2}.");
    }

    private static int CountGoldenHaloPixels(FrameworkElement stage, int width, int height)
    {
        var rtb = new RenderTargetBitmap(width, height, 96.0, 96.0, PixelFormats.Pbgra32);
        rtb.Render(stage);
        byte[] pixels = new byte[width * height * 4];
        rtb.CopyPixels(pixels, width * 4, 0);

        int goldenPixels = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte b = pixels[i];
            byte g = pixels[i + 1];
            byte r = pixels[i + 2];
            byte a = pixels[i + 3];
            if (a > 20 && r >= 120 && g >= 80 && r > b + 45 && g > b + 20)
            {
                goldenPixels++;
            }
        }

        return goldenPixels;
    }

    private static void RunOnSta(Action action)
    {
        Exception? staException = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "STA overlay UX test timed out.");

        if (staException is not null)
        {
            ExceptionDispatchInfo.Capture(staException).Throw();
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

    private sealed class CountingNullOverlayIpcClient(string pipeName) : IOverlayIpcClient
    {
        private int _pingCount;
        public int PingCount => Volatile.Read(ref _pingCount);
        public string PipeName { get; } = pipeName;

        public Task<bool> SendToastAsync(OverlayToastRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<int> SendToastBatchAsync(IReadOnlyList<OverlayToastRequest> requests, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<OverlayHeartbeatReply?> PingAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _pingCount);
            return Task.FromResult<OverlayHeartbeatReply?>(null);
        }

        public Task<bool> RequestShutdownAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    #region Issue #99 Steam Authentic Sound Regression Tests

    [Fact]
    public async Task SynthesizedUnlockSoundPlayer_SteamAuthenticDefault_PlaysAuthenticWavForNormalRareAndPlatinum_AndLabelsClipSource()
    {
        // 1. Contract DTOs default EnhanceRareAndPlatinumSound to false (D-24).
        Assert.False(new OverlaySettingsDto().EnhanceRareAndPlatinumSound);
        var defaultRequest = new OverlayToastRequest
        {
            GameTitle = "LIMBO",
            AchievementApiName = "ACH_DEFAULT",
            DisplayName = "默认音效",
        };
        Assert.False(defaultRequest.EnhanceRareAndPlatinumSound);

        string tempDir = Path.Combine(Path.GetTempPath(), $"spawn-sound-99-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            byte[] validWav = SynthesizedUnlockSoundPlayer.SynthesizeWavBytes(
                SynthesizedUnlockSoundPlayer.ChimePreset.SteamCrystal,
                0.7f);
            string desktopWav = Path.Combine(tempDir, "desktop_toast_default.wav");
            string deckWav = Path.Combine(tempDir, "deck_ui_achievement_toast.wav");
            string customWav = Path.Combine(tempDir, "my_custom_chime.wav");
            await File.WriteAllBytesAsync(desktopWav, validWav);
            await File.WriteAllBytesAsync(deckWav, validWav);
            await File.WriteAllBytesAsync(customWav, validWav);

            string activeSteamPath = desktopWav;
            using var player = new SynthesizedUnlockSoundPlayer(
                forceSilent: true,
                steamProbe: () => new SteamClientSoundProbeResult(true, tempDir, activeSteamPath, null, "OK"));

            // 2. Normal, rare (IsRare=true, GlobalPercent=4.2), percent-only rare (8.6), and 100% Platinum
            //    MUST all resolve Steam's desktop_toast_default.wav under default EnhanceRareAndPlatinumSound=false.
            var cases = new[]
            {
                MakeToast("NORMAL", isRare: false, isPlatinum: false) with { SoundPreset = OverlaySoundPreset.SteamAuthentic, GlobalPercent = 42.5 },
                MakeToast("RARE_FLAG", isRare: true, isPlatinum: false) with { SoundPreset = OverlaySoundPreset.SteamAuthentic, GlobalPercent = 4.2 },
                MakeToast("RARE_PCT", isRare: false, isPlatinum: false) with { SoundPreset = OverlaySoundPreset.SteamAuthentic, GlobalPercent = 8.6 },
                MakeToast("PLATINUM", isRare: true, isPlatinum: true) with { SoundPreset = OverlaySoundPreset.SteamAuthentic, GlobalPercent = 1.2 },
            };

            foreach (OverlayToastRequest req in cases)
            {
                Assert.False(req.EnhanceRareAndPlatinumSound);
                Assert.False(SynthesizedUnlockSoundPlayer.ShouldUseEnhancedRareOrPlatinumSound(req));

                SynthesizedUnlockSoundPlayer.DecodedStereoWav? clip = player.TryResolveDecodedExternalClip(req, out string? clipLabel);
                Assert.NotNull(clip);
                Assert.True(clip!.Value.FrameCount > 0);
                Assert.Equal("Steam:desktop_toast_default.wav", clipLabel);
                Assert.Equal(
                    "Steam:desktop_toast_default.wav",
                    SynthesizedUnlockSoundPlayer.FormatResolvedClipLabel(clipLabel, SynthesizedUnlockSoundPlayer.ResolveChimePreset(req)));
            }

            // 3. Secondary Deck fallback WAV reports Steam:deck_ui_achievement_toast.wav (filename only, no directory).
            activeSteamPath = deckWav;
            player.InvalidateSteamSoundCache();
            SynthesizedUnlockSoundPlayer.DecodedStereoWav? deckClip = player.TryResolveDecodedExternalClip(cases[1], out string? deckLabel);
            Assert.NotNull(deckClip);
            Assert.Equal("Steam:deck_ui_achievement_toast.wav", deckLabel);

            // 4. Custom WAV reports Custom:<filename> with zero directory leakage.
            var customReq = cases[0] with
            {
                SoundPreset = OverlaySoundPreset.CustomWav,
                CustomSoundPath = customWav,
            };
            SynthesizedUnlockSoundPlayer.DecodedStereoWav? customClip = player.TryResolveDecodedExternalClip(customReq, out string? customLabel);
            Assert.NotNull(customClip);
            Assert.Equal("Custom:my_custom_chime.wav", customLabel);
            Assert.DoesNotContain(tempDir, customLabel!, StringComparison.OrdinalIgnoreCase);

            // 5. Explicit opt-in (EnhanceRareAndPlatinumSound=true) still routes rare/platinum to synthesized chimes.
            var optInRare = cases[1] with { EnhanceRareAndPlatinumSound = true };
            Assert.True(SynthesizedUnlockSoundPlayer.ShouldUseEnhancedRareOrPlatinumSound(optInRare));
            Assert.Null(player.TryResolveDecodedExternalClip(optInRare, out string? optInRareLabel));
            Assert.Null(optInRareLabel);
            Assert.Equal(
                "Synth:RareDiamond",
                SynthesizedUnlockSoundPlayer.FormatResolvedClipLabel(optInRareLabel, SynthesizedUnlockSoundPlayer.ResolveChimePreset(optInRare)));

            var optInPlat = cases[3] with { EnhanceRareAndPlatinumSound = true };
            Assert.True(SynthesizedUnlockSoundPlayer.ShouldUseEnhancedRareOrPlatinumSound(optInPlat));
            Assert.Null(player.TryResolveDecodedExternalClip(optInPlat, out string? optInPlatLabel));
            Assert.Equal(
                "Synth:PlatinumCelebration",
                SynthesizedUnlockSoundPlayer.FormatResolvedClipLabel(optInPlatLabel, SynthesizedUnlockSoundPlayer.ResolveChimePreset(optInPlat)));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void SynthesizedUnlockSoundPlayer_FormatOverlayAudioDiagnosticLogLine_IncludesResolvedClipSource()
    {
        var ts = new DateTimeOffset(2026, 12, 6, 8, 0, 0, TimeSpan.Zero);

        string steamLine = SynthesizedUnlockSoundPlayer.FormatOverlayAudioDiagnosticLogLine(
            ts,
            OverlaySoundPreset.SteamAuthentic,
            "Steam:desktop_toast_default.wav",
            1.0f,
            OverlayAudioOutputModes.SystemDefault,
            "Speakers",
            "Extensible/48000Hz/2ch/32bit",
            0.199f,
            1045,
            "WASAPI-OK");
        Assert.Contains("| preset=SteamAuthentic | clip=Steam:desktop_toast_default.wav |", steamLine, StringComparison.Ordinal);
        Assert.Contains("| peak=0.199 | ms=1045 | result=WASAPI-OK", steamLine, StringComparison.Ordinal);

        string synthLine = SynthesizedUnlockSoundPlayer.FormatOverlayAudioDiagnosticLogLine(
            ts,
            OverlaySoundPreset.ThemeSynthesized,
            SynthesizedUnlockSoundPlayer.FormatResolvedClipLabel(null, SynthesizedUnlockSoundPlayer.ChimePreset.SteamCrystal),
            0.85f,
            OverlayAudioOutputModes.SystemDefault,
            "Speakers",
            "Extensible/48000Hz/2ch/32bit",
            0.250f,
            950,
            "WASAPI-OK");
        Assert.Contains("| preset=ThemeSynthesized | clip=Synth:SteamCrystal |", synthLine, StringComparison.Ordinal);

        string customLine = SynthesizedUnlockSoundPlayer.FormatOverlayAudioDiagnosticLogLine(
            ts,
            OverlaySoundPreset.CustomWav,
            "Custom:custom_toast.wav",
            1.0f,
            OverlayAudioOutputModes.SystemDefault,
            "Speakers",
            "Extensible/48000Hz/2ch/32bit",
            0.850f,
            880,
            "WASAPI-OK");
        Assert.Contains("| preset=CustomWav | clip=Custom:custom_toast.wav |", customLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SettingsViewModel_TriggerTestToast_UsesNonRareSteamPercentReplaceActivePreviewAndPersistsOptInSwitch()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"spawn-settings-sound-99-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var paths = SpawnPaths.CreateIsolated(tempDir, workspaceRootHint: tempDir);
            await using var db = new SpawnDatabase(paths);
            await db.InitializeAsync();
            var keyProvider = new SteamApiKeyProvider(paths, allowLocalDevFallback: false);
            var recordingIpc = new RecordingOverlayIpcClient(paths.OverlayPipeName);
            using var guard = new AntiCheatGuardService(
                residualProcessProbe: static () => [],
                highRiskEnvironmentProbe: static () => new HighRiskEnvironmentReport([], []));

            using (var vm = new SettingsViewModel(
                       paths,
                       db,
                       keyProvider,
                       recordingIpc,
                       guard,
                       new ThemeManagerService(),
                       detectSystemTheme: static () => SpawnUiThemeKind.Light,
                       applyAutoStart: static _ => { },
                       volumeDebounceMs: 0))
            {
                await vm.InitializeAsync();
                Assert.False(vm.OverlayEnhanceRareAndPlatinumSound);

                // 1. Steam theme test toast: non-rare (>=10%), default 5000ms Steam hold, ReplaceActivePreview=true, EnhanceRareAndPlatinumSound=false.
                vm.SelectedOverlayTheme = OverlayThemeKind.Steam;
                await vm.TriggerTestToastCommand.ExecuteAsync(null);
                OverlayToastRequest steamToast = Assert.Single(recordingIpc.SentToasts);
                Assert.True(steamToast.ReplaceActivePreview);
                Assert.False(steamToast.IsRare);
                Assert.Equal(42.5, steamToast.GlobalPercent);
                Assert.Equal(OverlayToastWindow.SteamDefaultHoldDurationMs, OverlayToastWindow.ResolveHoldDurationMs(steamToast));
                Assert.False(steamToast.EnhanceRareAndPlatinumSound);
                Assert.False(SynthesizedUnlockSoundPlayer.ShouldUseEnhancedRareOrPlatinumSound(steamToast));

                // 2. PS5 theme test toast: non-rare (24.0%), ReplaceActivePreview=true.
                vm.SelectedOverlayTheme = OverlayThemeKind.Ps5Trophy;
                await vm.TriggerTestToastCommand.ExecuteAsync(null);
                OverlayToastRequest ps5Toast = recordingIpc.SentToasts[^1];
                Assert.True(ps5Toast.ReplaceActivePreview);
                Assert.False(ps5Toast.IsRare);
                Assert.Equal(24.0, ps5Toast.GlobalPercent);
                Assert.False(ps5Toast.EnhanceRareAndPlatinumSound);

                // 3. XboxRare theme test toast: keeps rare 3.8% + IsRare=true, ReplaceActivePreview=true.
                vm.SelectedOverlayTheme = OverlayThemeKind.XboxRare;
                await vm.TriggerTestToastCommand.ExecuteAsync(null);
                OverlayToastRequest xboxToast = recordingIpc.SentToasts[^1];
                Assert.True(xboxToast.ReplaceActivePreview);
                Assert.True(xboxToast.IsRare);
                Assert.Equal(3.8, xboxToast.GlobalPercent);
                Assert.False(xboxToast.EnhanceRareAndPlatinumSound);

                // 4. Platinum chain preview respects EnhanceRareAndPlatinumSound=false and keeps ReplaceActivePreview=false for dual-toast chaining.
                await vm.TriggerPlatinumChainTestCommand.ExecuteAsync(null);
                OverlayToastRequest platToast = recordingIpc.SentToasts[^1];
                Assert.False(platToast.ReplaceActivePreview);
                Assert.True(platToast.IsPlatinumCompletion);
                Assert.False(platToast.EnhanceRareAndPlatinumSound);

                // 5. Saving another overlay setting never flips overlay.enhance_rare_platinum_sound back to 'true'.
                vm.SelectedOverlayPosition = OverlayPositionKind.TopRight;
                DateTime deadline1 = DateTime.UtcNow.AddSeconds(5);
                while (await db.GetSettingAsync(AppSettingKeys.OverlayPosition) != nameof(OverlayPositionKind.TopRight))
                {
                    Assert.True(DateTime.UtcNow < deadline1, "OverlayPosition was not persisted");
                    await Task.Delay(20);
                }

                Assert.Equal("false", await db.GetSettingAsync(AppSettingKeys.OverlayEnhanceRareAndPlatinumSound));

                // 6. Explicit opt-in switch persists 'true' and propagates into test toast payloads.
                vm.OverlayEnhanceRareAndPlatinumSound = true;
                DateTime deadline2 = DateTime.UtcNow.AddSeconds(5);
                while (await db.GetSettingAsync(AppSettingKeys.OverlayEnhanceRareAndPlatinumSound) != "true")
                {
                    Assert.True(DateTime.UtcNow < deadline2, "OverlayEnhanceRareAndPlatinumSound=true was not persisted");
                    await Task.Delay(20);
                }

                await vm.TriggerTestToastCommand.ExecuteAsync(null);
                Assert.True(recordingIpc.SentToasts[^1].EnhanceRareAndPlatinumSound);
            }

            // 7. Reloading a fresh SettingsViewModel preserves the user's explicit opt-in and can turn it back off.
            using (var reloaded = new SettingsViewModel(
                       paths,
                       db,
                       keyProvider,
                       recordingIpc,
                       guard,
                       new ThemeManagerService(),
                       detectSystemTheme: static () => SpawnUiThemeKind.Light,
                       applyAutoStart: static _ => { },
                       volumeDebounceMs: 0))
            {
                await reloaded.InitializeAsync();
                Assert.True(reloaded.OverlayEnhanceRareAndPlatinumSound);

                reloaded.OverlayEnhanceRareAndPlatinumSound = false;
                DateTime deadline3 = DateTime.UtcNow.AddSeconds(5);
                while (await db.GetSettingAsync(AppSettingKeys.OverlayEnhanceRareAndPlatinumSound) != "false")
                {
                    Assert.True(DateTime.UtcNow < deadline3, "OverlayEnhanceRareAndPlatinumSound=false was not persisted");
                    await Task.Delay(20);
                }
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public void MainWindowViewModel_BuildSingleAchievementPreviewToastRequest_SetsReplaceActivePreviewAndRespectsOptInEnhancement()
    {
        var rareItem = new GameAchievementItemDto
        {
            Definition = new AchievementDefinitionDto
            {
                ApiName = "ACH_RARE_SINGLE",
                DisplayName = "叮！隐藏彩蛋",
                Description = "在漆黑边境找到隐藏彩蛋",
                GlobalPercent = 3.4,
            },
        };
        var row = new AchievementRowViewModel(
            gameId: "game-1",
            gameTitle: "LIMBO",
            item: rareItem,
            globalRevealSpoilers: false,
            onSetUnlockedAsync: static (_, _) => Task.CompletedTask,
            onPreviewToastAsync: static _ => Task.CompletedTask,
            channelCaptureMode: AchievementCaptureMode.GogNativeSave);

        // Default overlay settings (EnhanceRareAndPlatinumSound=false): ReplaceActivePreview=true, no silent override.
        var defaultSettings = new OverlaySettingsDto();
        OverlayToastRequest defaultReq = MainWindowViewModel.BuildSingleAchievementPreviewToastRequest(row, defaultSettings);
        Assert.True(defaultReq.ReplaceActivePreview);
        Assert.True(defaultReq.IsRare);
        Assert.Equal(3.4, defaultReq.GlobalPercent);
        Assert.False(defaultReq.EnhanceRareAndPlatinumSound);
        Assert.False(SynthesizedUnlockSoundPlayer.ShouldUseEnhancedRareOrPlatinumSound(defaultReq));

        // Explicit opt-in overlay settings propagate EnhanceRareAndPlatinumSound=true cleanly.
        var optInSettings = defaultSettings with { EnhanceRareAndPlatinumSound = true };
        OverlayToastRequest optInReq = MainWindowViewModel.BuildSingleAchievementPreviewToastRequest(row, optInSettings);
        Assert.True(optInReq.ReplaceActivePreview);
        Assert.True(optInReq.EnhanceRareAndPlatinumSound);
        Assert.True(SynthesizedUnlockSoundPlayer.ShouldUseEnhancedRareOrPlatinumSound(optInReq));
    }

    private sealed class RecordingOverlayIpcClient(string pipeName) : IOverlayIpcClient
    {
        public List<OverlayToastRequest> SentToasts { get; } = [];
        public string PipeName { get; } = pipeName;

        public Task<bool> SendToastAsync(OverlayToastRequest request, CancellationToken cancellationToken = default)
        {
            SentToasts.Add(request);
            return Task.FromResult(true);
        }

        public Task<int> SendToastBatchAsync(IReadOnlyList<OverlayToastRequest> requests, CancellationToken cancellationToken = default)
        {
            SentToasts.AddRange(requests);
            return Task.FromResult(requests.Count);
        }

        public Task<OverlayHeartbeatReply?> PingAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<OverlayHeartbeatReply?>(new OverlayHeartbeatReply { ProcessId = 1, WindowHandle = 1 });

        public Task<bool> RequestShutdownAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    #endregion
}
