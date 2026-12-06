using System.Globalization;
using System.IO;
using System.Text;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Spawn.Contracts;
using Spawn.Core;
using Spawn.Host.Helpers;
using Spawn.Host.Services;
using Spawn.Host.ViewModels;
using Xunit;

namespace Spawn.Architecture.GateTests;

/// <summary>
/// Readability gates for the desktop shell (issue #82, decision D-37): a fixed type scale
/// and readable text contrast in both themes (pure static checks run in parallel outside
/// <see cref="WpfStaHeadlessCollection"/>).
/// </summary>
public sealed class TypeScaleAndReadabilityGateTests
{
    private static readonly string RepoRoot = LocateRepositoryRoot();
    private static readonly string HostRoot = Path.Combine(RepoRoot, "src", "Spawn.Host");

    [Fact]
    public void HostXaml_UsesTypeScaleResourcesInsteadOfLiteralFontSizes()
    {
        var offenders = new List<string>();
        foreach (string file in EnumerateHostFiles("*.xaml"))
        {
            string text = File.ReadAllText(file, Encoding.UTF8);
            foreach (Match m in Regex.Matches(text, "FontSize=\"[0-9]|Property=\"FontSize\"\\s+Value=\"[0-9]"))
            {
                offenders.Add($"{Path.GetRelativePath(RepoRoot, file)}:{LineOf(text, m.Index)}");
            }

            foreach (Match m in Regex.Matches(text, "FontSize=\"\\{StaticResource (\\w+)\\}\""))
            {
                Assert.True(
                    TypeScaleResourceKeys.Contains(m.Groups[1].Value),
                    $"{Path.GetRelativePath(RepoRoot, file)}:{LineOf(text, m.Index)} uses unknown font size resource {m.Groups[1].Value}");
            }
        }

        Assert.True(offenders.Count == 0, "Literal font sizes found (use {StaticResource FontSize*}):\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void HostCSharp_UsesTypeScaleConstantsInsteadOfLiteralFontSizes()
    {
        var offenders = new List<string>();
        foreach (string file in EnumerateHostFiles("*.cs"))
        {
            if (file.EndsWith("TypeScale.cs", StringComparison.Ordinal))
            {
                continue;
            }

            string text = File.ReadAllText(file, Encoding.UTF8);
            foreach (Match m in Regex.Matches(text, @"FontSize\s*=\s*[0-9]"))
            {
                offenders.Add($"{Path.GetRelativePath(RepoRoot, file)}:{LineOf(text, m.Index)}");
            }
        }

        Assert.True(offenders.Count == 0, "Literal font sizes found (use TypeScale.*):\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void ControlsXamlTypeScaleResources_MatchTypeScaleConstantsExactly()
    {
        string controls = File.ReadAllText(Path.Combine(HostRoot, "Themes", "Controls.xaml"), Encoding.UTF8);
        var declared = Regex.Matches(controls, "<sys:Double x:Key=\"(FontSize\\w+)\">([0-9.]+)</sys:Double>")
            .ToDictionary(m => m.Groups[1].Value, m => double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));

        var expected = new Dictionary<string, double>
        {
            ["FontSizeDisplay"] = TypeScale.Display,
            ["FontSizeTitle"] = TypeScale.Title,
            ["FontSizeSection"] = TypeScale.Section,
            ["FontSizeBody"] = TypeScale.Body,
            ["FontSizeCaption"] = TypeScale.Caption,
            ["FontSizeMeta"] = TypeScale.Meta,
        };

        Assert.Equal(expected.OrderBy(p => p.Key), declared.OrderBy(p => p.Key));
        Assert.Equal(expected.Values.OrderByDescending(v => v), TypeScale.All);
        Assert.True(TypeScale.Caption >= 13, "Chinese text must never be smaller than 13 DIPs.");
    }

    [Theory]
    [InlineData("LightTheme.xaml")]
    [InlineData("DarkTheme.xaml")]
    public void ThemeTextColors_MeetReadableContrastOnEverySurface(string themeFile)
    {
        string theme = File.ReadAllText(Path.Combine(HostRoot, "Themes", themeFile), Encoding.UTF8);
        var colors = Regex.Matches(theme, "<Color x:Key=\"(\\w+)\">#([0-9A-Fa-f]{6})</Color>")
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);

        // Includes hovered and selected list rows, where sidebar subtitles sit on a tinted background.
        string[] surfaces =
        [
            "PageBackgroundColor", "SidebarBackgroundColor", "RailBackgroundColor", "SubtleSurfaceColor",
            "ItemHoverColor", "SelectedPillColor",
        ];
        string[] texts = ["PrimaryTextColor", "SecondaryTextColor", "MutedTextColor"];
        foreach (string text in texts)
        {
            foreach (string surface in surfaces)
            {
                double ratio = ContrastRatio(colors[text], colors[surface]);
                Assert.True(ratio >= 4.5, $"{themeFile}: {text} on {surface} has contrast {ratio:F2}:1 (< 4.5:1)");
            }
        }

        // Keep a visible hierarchy: secondary text stays stronger than muted hints.
        Assert.True(
            ContrastRatio(colors["SecondaryTextColor"], colors["PageBackgroundColor"])
                > ContrastRatio(colors["MutedTextColor"], colors["PageBackgroundColor"]),
            $"{themeFile}: secondary text should read stronger than muted text");
    }

    [Fact]
    public void HostXaml_MetaSizeIsOnlyUsedForShortLiteralBadges()
    {
        // 12 DIPs is reserved for digits, hashes and short badges; Chinese sentences start at 13.
        var offenders = new List<string>();
        foreach (string file in EnumerateHostFiles("*.xaml"))
        {
            string text = File.ReadAllText(file, Encoding.UTF8);
            foreach (Match tag in Regex.Matches(text, "<[A-Za-z][^<>]*FontSizeMeta[^<>]*>"))
            {
                Match literal = Regex.Match(tag.Value, @"\b(?:Text|Content)=""([^""{][^""]*)""");
                if (literal.Success && Regex.Count(literal.Groups[1].Value, @"\p{IsCJKUnifiedIdeographs}") > 6)
                {
                    offenders.Add($"{Path.GetRelativePath(RepoRoot, file)}:{LineOf(text, tag.Index)} \"{literal.Groups[1].Value}\"");
                }
            }
        }

        Assert.True(offenders.Count == 0, "Chinese text longer than a short badge must use FontSizeCaption (13) or larger:\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void AppearanceSettings_ExposeTechnicalDetailsSwitchBoundToSettings()
    {
        string mainWindow = File.ReadAllText(Path.Combine(HostRoot, "Views", "MainWindow.xaml"), Encoding.UTF8);
        Assert.Contains("IsChecked=\"{Binding ShowTechnicalDetails, Mode=TwoWay}\"", mainWindow, StringComparison.Ordinal);
        Assert.Contains("Text=\"显示技术细节\"", mainWindow, StringComparison.Ordinal);
    }

    private static readonly HashSet<string> TypeScaleResourceKeys =
    [
        "FontSizeDisplay", "FontSizeTitle", "FontSizeSection", "FontSizeBody", "FontSizeCaption", "FontSizeMeta",
    ];

    private static IEnumerable<string> EnumerateHostFiles(string pattern) =>
        Directory.EnumerateFiles(HostRoot, pattern, SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    private static int LineOf(string text, int index) => text.AsSpan(0, index).Count('\n') + 1;

    private static double ContrastRatio(string hexA, string hexB)
    {
        double la = RelativeLuminance(hexA);
        double lb = RelativeLuminance(hexB);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double RelativeLuminance(string hex)
    {
        static double Channel(int value)
        {
            double c = value / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        int r = Convert.ToInt32(hex[..2], 16);
        int g = Convert.ToInt32(hex[2..4], 16);
        int b = Convert.ToInt32(hex[4..6], 16);
        return (0.2126 * Channel(r)) + (0.7152 * Channel(g)) + (0.0722 * Channel(b));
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
}

/// <summary>
/// Stateful <see cref="UiPreferences.Instance"/> and WPF STA tests for the "显示技术细节" switch,
/// kept inside <see cref="WpfStaHeadlessCollection"/> so shared singleton state never races sibling UI tests.
/// </summary>
[Collection(WpfStaHeadlessCollection.Name)]
public sealed class TypeScaleUiPreferencesGateTests
{
    [Fact]
    public async Task ShowTechnicalDetails_DefaultsOff_PersistsAndMirrorsToUiPreferences()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"spawn-tech-details-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var paths = SpawnPaths.CreateIsolated(tempDir, workspaceRootHint: tempDir);
            await using var db = new SpawnDatabase(paths);
            var keyProvider = new SteamApiKeyProvider(paths, allowLocalDevFallback: false);
            await using var ipcClient = new OverlayIpcClient(paths);
            using var guard = new AntiCheatGuardService(
                residualProcessProbe: static () => [],
                highRiskEnvironmentProbe: static () => new HighRiskEnvironmentReport([], []));

            using (var settings = new SettingsViewModel(paths, db, keyProvider, ipcClient, guard, new ThemeManagerService()))
            {
                await settings.InitializeAsync();
                Assert.False(settings.ShowTechnicalDetails);
                Assert.False(UiPreferences.Instance.ShowTechnicalDetails);
                Assert.True(UiPreferences.Instance.HideTechnicalDetails);

                settings.ShowTechnicalDetails = true;
                Assert.True(UiPreferences.Instance.ShowTechnicalDetails);
                Assert.False(UiPreferences.Instance.HideTechnicalDetails);

                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (await db.GetSettingAsync(SettingsViewModel.SettingKeyShowTechnicalDetails) != "true")
                {
                    Assert.True(DateTime.UtcNow < deadline, "ShowTechnicalDetails was not persisted");
                    await Task.Delay(20);
                }
            }

            UiPreferences.Instance.ShowTechnicalDetails = false;
            using (var reloaded = new SettingsViewModel(paths, db, keyProvider, ipcClient, guard, new ThemeManagerService()))
            {
                await reloaded.InitializeAsync();
                Assert.True(reloaded.ShowTechnicalDetails);
                Assert.True(UiPreferences.Instance.ShowTechnicalDetails);

                // Wait for the fire-and-forget write so it never races the database disposal.
                reloaded.ShowTechnicalDetails = false;
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (await db.GetSettingAsync(SettingsViewModel.SettingKeyShowTechnicalDetails) != "false")
                {
                    Assert.True(DateTime.UtcNow < deadline, "Turning ShowTechnicalDetails off was not persisted");
                    await Task.Delay(20);
                }
            }
        }
        finally
        {
            UiPreferences.Instance.ShowTechnicalDetails = false;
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
    public void TechnicalDetailMarkers_FollowTheSwitchInBothDirections()
    {
        Exception? staException = null;
        var staThread = new Thread(() =>
        {
            try
            {
                UiPreferences.Instance.ShowTechnicalDetails = false;
                var technicalOnly = new TextBlock();
                var playerOnly = new TextBlock();
                TechnicalDetail.SetOnly(technicalOnly, true);
                TechnicalDetail.SetPlayerOnly(playerOnly, true);

                Assert.Equal(Visibility.Collapsed, technicalOnly.Visibility);
                Assert.Equal(Visibility.Visible, playerOnly.Visibility);

                UiPreferences.Instance.ShowTechnicalDetails = true;
                Assert.Equal(Visibility.Visible, technicalOnly.Visibility);
                Assert.Equal(Visibility.Collapsed, playerOnly.Visibility);

                UiPreferences.Instance.ShowTechnicalDetails = false;
                Assert.Equal(Visibility.Collapsed, technicalOnly.Visibility);
                Assert.Equal(Visibility.Visible, playerOnly.Visibility);
            }
            catch (Exception ex)
            {
                staException = ex;
            }
            finally
            {
                UiPreferences.Instance.ShowTechnicalDetails = false;
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.IsBackground = true;
        staThread.Start();
        Assert.True(staThread.Join(TimeSpan.FromSeconds(30)), "STA technical-detail marker verification timed out.");
        if (staException is not null)
        {
            ExceptionDispatchInfo.Capture(staException).Throw();
        }
    }
}
