using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Spawn.Core;
using Spawn.Host;
using Spawn.Host.Services;
using Spawn.Host.ViewModels;
using Spawn.Host.Views;
using Spawn.Host.Views.Saves;
using Xunit;

namespace Spawn.Architecture.GateTests;

/// <summary>
/// Static XAML architecture guards preventing WPF <c>ContextMenu</c>/<c>Menu</c>
/// <c>ItemContainerStyle</c> type-mismatch crashes against <c>Separator</c> children (#124).
/// </summary>
public sealed partial class ContextMenuStyleStaticGateTests
{
    private static readonly XNamespace PresentationNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    [GeneratedRegex(@"^\{StaticResource\s+(?<key>[^}\s]+)\}$", RegexOptions.CultureInvariant)]
    private static partial Regex StaticResourceRegex();

    [GeneratedRegex(@"^\{x:Type\s+(?:[A-Za-z0-9_]+:)?(?<type>[A-Za-z0-9_]+)\}$", RegexOptions.CultureInvariant)]
    private static partial Regex XTypeRegex();

    [Fact]
    public void AllXamlContextMenuAndMenuStyles_MustNotSetItemContainerStyleToMenuItemTargetType()
    {
        string repoRoot = LocateRepoRoot();
        string srcRoot = Path.Combine(repoRoot, "src");
        string[] xamlFiles = Directory.GetFiles(srcRoot, "*.xaml", SearchOption.AllDirectories);
        Assert.NotEmpty(xamlFiles);

        var styleTargetsByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        var parsedDocs = new List<(string RelPath, XDocument Doc)>(xamlFiles.Length);

        foreach (string path in xamlFiles)
        {
            XDocument doc = XDocument.Load(path, LoadOptions.SetLineInfo);
            string relPath = Path.GetRelativePath(repoRoot, path).Replace('\\', '/');
            parsedDocs.Add((relPath, doc));

            foreach (XElement styleEl in doc.Descendants(PresentationNs + "Style"))
            {
                string? key = styleEl.Attribute(XamlNs + "Key")?.Value;
                string? targetType = NormalizeTargetType(styleEl.Attribute("TargetType")?.Value);
                if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(targetType))
                {
                    styleTargetsByKey[key] = targetType;
                }
            }
        }

        var violations = new List<string>();

        foreach ((string relPath, XDocument doc) in parsedDocs)
        {
            foreach (XElement styleEl in doc.Descendants(PresentationNs + "Style"))
            {
                string? hostTargetType = NormalizeTargetType(styleEl.Attribute("TargetType")?.Value);
                if (hostTargetType is not ("ContextMenu" or "Menu"))
                {
                    continue;
                }

                string styleName = styleEl.Attribute(XamlNs + "Key")?.Value ?? "<implicit>";
                foreach (XElement setter in styleEl.Elements(PresentationNs + "Setter"))
                {
                    if (!string.Equals(setter.Attribute("Property")?.Value, "ItemContainerStyle", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string? containerTargetType = ResolveSetterStyleTargetType(setter, styleTargetsByKey);
                    if (containerTargetType is not ("Control" or "FrameworkElement" or "UIElement" or "DependencyObject"))
                    {
                        violations.Add(
                            $"{relPath}: <Style x:Key=\"{styleName}\" TargetType=\"{hostTargetType}\"> sets ItemContainerStyle targeting '{containerTargetType ?? "<unknown>"}'. " +
                            "MenuBase applies ItemContainerStyle to Separator children too, throwing InvalidOperationException at runtime. " +
                            "Use <Style.Resources> with implicit <Style TargetType=\"MenuItem\"> and x:Key=\"{x:Static MenuItem.SeparatorStyleKey}\" instead.");
                    }
                }
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void AllContextMenusContainingSeparator_MustDefineMenuItemSeparatorStyleKeyInStyleResources()
    {
        string repoRoot = LocateRepoRoot();
        string srcRoot = Path.Combine(repoRoot, "src");
        string[] xamlFiles = Directory.GetFiles(srcRoot, "*.xaml", SearchOption.AllDirectories);

        var styleElementsByKey = new Dictionary<string, (string RelPath, XElement Element)>(StringComparer.Ordinal);
        var parsedDocs = new List<(string RelPath, XDocument Doc)>(xamlFiles.Length);

        foreach (string path in xamlFiles)
        {
            XDocument doc = XDocument.Load(path, LoadOptions.SetLineInfo);
            string relPath = Path.GetRelativePath(repoRoot, path).Replace('\\', '/');
            parsedDocs.Add((relPath, doc));

            foreach (XElement styleEl in doc.Descendants(PresentationNs + "Style"))
            {
                string? key = styleEl.Attribute(XamlNs + "Key")?.Value;
                if (!string.IsNullOrWhiteSpace(key))
                {
                    styleElementsByKey[key] = (relPath, styleEl);
                }
            }
        }

        var violations = new List<string>();
        int checkedContextMenus = 0;

        foreach ((string relPath, XDocument doc) in parsedDocs)
        {
            foreach (XElement cmEl in doc.Descendants(PresentationNs + "ContextMenu"))
            {
                if (!cmEl.Elements(PresentationNs + "Separator").Any())
                {
                    continue;
                }

                checkedContextMenus++;
                string? styleAttr = cmEl.Attribute("Style")?.Value;
                Match match = styleAttr is not null ? StaticResourceRegex().Match(styleAttr.Trim()) : Match.Empty;
                if (!match.Success || !styleElementsByKey.TryGetValue(match.Groups["key"].Value, out var styleInfo))
                {
                    violations.Add($"{relPath}: <ContextMenu> containing <Separator> must use a keyed theme Style defining MenuItem.SeparatorStyleKey.");
                    continue;
                }

                bool hasSeparatorStyleKey = styleInfo.Element
                    .Descendants(PresentationNs + "Style")
                    .Any(s => string.Equals(
                        s.Attribute(XamlNs + "Key")?.Value?.Trim(),
                        "{x:Static MenuItem.SeparatorStyleKey}",
                        StringComparison.Ordinal));

                if (!hasSeparatorStyleKey)
                {
                    violations.Add(
                        $"{styleInfo.RelPath}: Style '{match.Groups["key"].Value}' (used by {relPath}) must define " +
                        "x:Key=\"{x:Static MenuItem.SeparatorStyleKey}\" in <Style.Resources> so WPF MenuItem.PrepareMenuItem does not overwrite Separator styling with Aero2.");
                }
            }
        }

        Assert.True(checkedContextMenus >= 2, $"Expected at least 2 ContextMenus with Separator children, found {checkedContextMenus}.");
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    private static string? ResolveSetterStyleTargetType(
        XElement setter,
        Dictionary<string, string> styleTargetsByKey)
    {
        string? attrValue = setter.Attribute("Value")?.Value?.Trim();
        if (!string.IsNullOrEmpty(attrValue))
        {
            Match m = StaticResourceRegex().Match(attrValue);
            if (m.Success && styleTargetsByKey.TryGetValue(m.Groups["key"].Value, out string? target))
            {
                return target;
            }
        }

        XElement? inlineStyle = setter
            .Element(PresentationNs + "Setter.Value")?
            .Element(PresentationNs + "Style");
        return NormalizeTargetType(inlineStyle?.Attribute("TargetType")?.Value);
    }

    private static string? NormalizeTargetType(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string trimmed = raw.Trim();
        Match m = XTypeRegex().Match(trimmed);
        if (m.Success)
        {
            return m.Groups["type"].Value;
        }

        int colonIdx = trimmed.LastIndexOf(':');
        return colonIdx >= 0 ? trimmed[(colonIdx + 1)..] : trimmed;
    }

    private static string LocateRepoRoot()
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

        throw new InvalidOperationException("Could not locate Spawn.sln from test base directory.");
    }
}

/// <summary>
/// Headless, foreground-quiet STA regression tests that exercise WPF <see cref="ContextMenu"/>
/// container preparation and layout measurement (the exact <c>ItemsControl.ApplyItemContainerStyle</c>
/// stack path without setting <c>IsOpen = true</c> or creating any visible HWND).
/// </summary>
[Collection(WpfStaHeadlessCollection.Name)]
public sealed class ContextMenuStyleHeadlessStaTests
{
    [Theory]
    [InlineData("LightTheme.xaml")]
    [InlineData("DarkTheme.xaml")]
    public async Task SidebarGameItemContextMenu_HeadlessStaMeasure_SucceedsAndAppliesThemeSeparatorStyle(string themeFile)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"spawn-ctxmenu-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var paths = SpawnPaths.CreateIsolated(tempDir, workspaceRootHint: tempDir);
            paths.EnsureDirectoriesExist();

            var services = new ServiceCollection();
            App.RegisterHostCoreAndModuleServices(services, paths);
            services.AddSingleton<TrayIconService>();

            await using ServiceProvider sp = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true,
            });

            await sp.GetRequiredService<SpawnDatabase>().InitializeAsync();

            using MainWindowViewModel mainVm = sp.GetRequiredService<MainWindowViewModel>();
            using TrayIconService trayService = sp.GetRequiredService<TrayIconService>();

            RunOnStaThread(() =>
            {
                RuntimeHelpers.RunClassConstructor(typeof(Application).TypeHandle);

                var window = new MainWindow(mainVm, trayService, static () => { });
                try
                {
                    Assert.False(window.IsVisible);

                    var sidebarTemplate = Assert.IsType<DataTemplate>(window.FindResource("SidebarGameItemTemplate"));
                    var rowButton = Assert.IsType<Button>(sidebarTemplate.LoadContent());
                    ContextMenu contextMenu = Assert.IsType<ContextMenu>(rowButton.ContextMenu);
                    Assert.False(contextMenu.IsOpen);

                    ResourceDictionary themeDict = LoadHostDictionary(themeFile);
                    contextMenu.Resources.MergedDictionaries.Add(themeDict);

                    // Exercise the exact MeasureOverride -> StackPanel.GenerateChildren ->
                    // ItemsControl.PrepareItemContainer -> ApplyItemContainerStyle pipeline headlessly.
                    MeasureAndArrangeHeadless(contextMenu);

                    Separator separator = Assert.Single(contextMenu.Items.OfType<Separator>());
                    Assert.NotNull(separator.Style);
                    Assert.Equal(typeof(Separator), separator.Style.TargetType);

                    Border separatorLine = FindDescendant<Border>(separator)
                        ?? throw new InvalidOperationException("Separator template did not produce a themed Border.");
                    Assert.Equal(1.0, separatorLine.Height);
                    AssertThemeBrushMatches(themeDict, "DividerBrush", separatorLine.Background);

                    List<MenuItem> menuItems = contextMenu.Items.OfType<MenuItem>().ToList();
                    Assert.True(menuItems.Count >= 6, $"Expected at least 6 MenuItems in sidebar ContextMenu, found {menuItems.Count}.");
                    foreach (MenuItem item in menuItems)
                    {
                        Assert.NotNull(item.Style);
                        Assert.Equal(typeof(MenuItem), item.Style.TargetType);
                    }
                }
                finally
                {
                    window.PrepareForApplicationExit();
                    window.Close();
                }
            });
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [Theory]
    [InlineData("LightTheme.xaml")]
    [InlineData("DarkTheme.xaml")]
    public void ThemeContextMenuStyle_HeadlessStaMeasure_StylesUnstyledMenuItemSeparatorAndDangerItem(string themeFile)
    {
        RunOnStaThread(() =>
        {
            RuntimeHelpers.RunClassConstructor(typeof(Application).TypeHandle);

            ResourceDictionary themeDict = LoadHostDictionary(themeFile);
            ResourceDictionary controlsDict = LoadHostDictionary("Controls.xaml");

            var contextMenuStyle = Assert.IsType<Style>(controlsDict["ThemeContextMenuStyle"]);
            var dangerMenuItemStyle = Assert.IsType<Style>(controlsDict["DangerThemeMenuItemStyle"]);

            var plainItem = new MenuItem { Header = "普通菜单项" };
            var separator = new Separator();
            var dangerItem = new MenuItem
            {
                Header = "危险操作",
                Style = dangerMenuItemStyle,
            };

            var contextMenu = new ContextMenu
            {
                Style = contextMenuStyle,
            };
            contextMenu.Resources.MergedDictionaries.Add(themeDict);
            contextMenu.Resources.MergedDictionaries.Add(controlsDict);
            contextMenu.Items.Add(plainItem);
            contextMenu.Items.Add(separator);
            contextMenu.Items.Add(dangerItem);

            MeasureAndArrangeHeadless(contextMenu);

            Assert.Equal(32.0, plainItem.Height);
            AssertThemeBrushMatches(themeDict, "PrimaryTextBrush", plainItem.Foreground);

            Assert.NotNull(separator.Style);
            Assert.Equal(typeof(Separator), separator.Style.TargetType);
            Border separatorLine = FindDescendant<Border>(separator)
                ?? throw new InvalidOperationException("ThemeContextMenuStyle Separator did not render themed Border.");
            Assert.Equal(1.0, separatorLine.Height);
            AssertThemeBrushMatches(themeDict, "DividerBrush", separatorLine.Background);

            AssertThemeBrushMatches(themeDict, "DangerTextBrush", dangerItem.Foreground);
        });
    }

    [Theory]
    [InlineData("LightTheme.xaml")]
    [InlineData("DarkTheme.xaml")]
    public void SaveRowContextMenu_HeadlessStaMeasure_SucceedsAndStylesAllSeparatorsWithThemeDivider(string themeFile)
    {
        RunOnStaThread(() =>
        {
            RuntimeHelpers.RunClassConstructor(typeof(Application).TypeHandle);

            ResourceDictionary themeDict = LoadHostDictionary(themeFile);
            ResourceDictionary controlsDict = LoadHostDictionary("Controls.xaml");

            var hostResources = new ResourceDictionary();
            hostResources.MergedDictionaries.Add(themeDict);
            hostResources.MergedDictionaries.Add(controlsDict);

            var hostBorder = new Border
            {
                Width = 960,
                Height = 640,
                Resources = hostResources,
            };

            var workbench = new SaveWorkbenchControl();
            hostBorder.Child = workbench;

            var saveTreeListBox = Assert.IsType<ListBox>(workbench.FindName("SaveTreeListBox"));
            Style rowContainerStyle = Assert.IsType<Style>(saveTreeListBox.ItemContainerStyle);
            Setter contextMenuSetter = rowContainerStyle.Setters
                .OfType<Setter>()
                .Single(s => s.Property == FrameworkElement.ContextMenuProperty);

            ContextMenu contextMenu = Assert.IsType<ContextMenu>(contextMenuSetter.Value);
            Assert.False(contextMenu.IsOpen);
            contextMenu.Resources.MergedDictionaries.Add(themeDict);

            MeasureAndArrangeHeadless(contextMenu);

            List<Separator> separators = contextMenu.Items.OfType<Separator>().ToList();
            Assert.Equal(2, separators.Count);
            foreach (Separator sep in separators)
            {
                Assert.NotNull(sep.Style);
                Assert.Equal(typeof(Separator), sep.Style.TargetType);
                Border line = FindDescendant<Border>(sep)
                    ?? throw new InvalidOperationException("SaveRowContextMenuStyle Separator did not render themed Border.");
                Assert.Equal(1.0, line.Height);
                AssertThemeBrushMatches(themeDict, "DividerBrush", line.Background);
            }
        });
    }

    private static void MeasureAndArrangeHeadless(ContextMenu contextMenu)
    {
        contextMenu.ApplyTemplate();
        contextMenu.Measure(new Size(400, 600));
        contextMenu.Arrange(new Rect(0, 0, 400, 600));
        contextMenu.UpdateLayout();
        Assert.False(contextMenu.IsOpen);
    }

    private static ResourceDictionary LoadHostDictionary(string themeFileName)
    {
        string hostAsm = typeof(MainWindow).Assembly.GetName().Name ?? "Spawn.Host";
        return new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/{hostAsm};component/Themes/{themeFileName}", UriKind.Absolute),
        };
    }

    private static void AssertThemeBrushMatches(ResourceDictionary themeDict, string resourceKey, Brush? actual)
    {
        var expectedBrush = Assert.IsType<SolidColorBrush>(themeDict[resourceKey]);
        var actualBrush = Assert.IsType<SolidColorBrush>(actual);
        Assert.Equal(expectedBrush.Color, actualBrush.Color);
    }

    private static T? FindDescendant<T>(DependencyObject root)
        where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            T? nested = FindDescendant<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private static void RunOnStaThread(Action action)
    {
        Exception? staException = null;
        var staThread = new Thread(() =>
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

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.IsBackground = true;
        staThread.Start();
        Assert.True(staThread.Join(TimeSpan.FromSeconds(60)), "STA headless ContextMenu test timed out.");

        if (staException is not null)
        {
            ExceptionDispatchInfo.Capture(staException).Throw();
        }
    }

    private static void CleanupTempDir(string tempDir)
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
