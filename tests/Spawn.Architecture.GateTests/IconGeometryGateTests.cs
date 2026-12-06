using System.IO;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Xunit;

namespace Spawn.Architecture.GateTests;

/// <summary>
/// Icon drawing gate (issue #89): line icons are hand-written path markup, so a wrong coordinate shows up as a
/// visibly crooked glyph rather than a build error. Every path-markup <c>Data</c>/<c>Value</c> in <c>src/**/*.xaml</c>
/// and every path-markup string literal in <c>src/**/*.cs</c> must satisfy two rules:
/// <list type="number">
/// <item>A stroke that reaches outside a hollow circle drawn in the same icon (a "node", as in the route icon) stops on
/// the circle's edge instead of running into it. Glyphs drawn wholly inside a circle (a check mark in a ring) are fine.</item>
/// <item>A circular hole enclosed by a closed outline (the settings gear) sits at the outline's centre.</item>
/// </list>
/// </summary>
public sealed partial class IconGeometryGateTests(IconGeometryGateTests.SharedStaDispatcherFixture sta)
    : IClassFixture<IconGeometryGateTests.SharedStaDispatcherFixture>
{
    // Tolerances for the 24-unit line-icon canvas; FindFaults scales them with the geometry's size so larger
    // canvases (the 1024-unit brand mark in BrandIconGeometry) are held to the same visual precision.
    private const double IconCanvas = 24;
    private const double Tolerance = 0.05;
    private const double MaxHoleOffset = 0.25;

    // The hole rule targets holes meant to be centred: an icon made of just one closed outline and one hole, the
    // outline roughly square (sides within 10 %) and the hole within 15 % of the outline size from its centre.
    // Deliberately off-centre circles (the sun in a picture frame, a profile badge's head, a toggle knob, a lens
    // under a camera bump, a map-pin dot) fall outside one of those bounds.
    private const double SquareOutlineRatio = 0.10;
    private const double NearCentreRatio = 0.15;

    [Fact]
    public void SourceIcons_StrokesStopAtNodeCirclesAndHolesAreConcentric()
    {
        string srcRoot = Path.Combine(LocateRepositoryRoot(), "src");
        var markup = new List<(string Location, string Data)>();
        foreach (string file in Directory.EnumerateFiles(srcRoot, "*.*", SearchOption.AllDirectories))
        {
            bool isXaml = file.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase);
            bool isCSharp = file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
            string relative = Path.GetRelativePath(srcRoot, file);
            if ((!isXaml && !isCSharp)
                || relative.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || relative.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }

            // Whole-file matching so attribute values that wrap across lines are still inspected.
            string text = File.ReadAllText(file);
            Regex[] patterns = isXaml ? [PathMarkupAttribute(), GeometryElementContent()] : [PathMarkupStringLiteral()];
            foreach (Regex pattern in patterns)
            {
                foreach (Match match in pattern.Matches(text))
                {
                    int line = 1 + text.AsSpan(0, match.Index).Count('\n');
                    markup.Add(($"{relative}:{line}", match.Groups[1].Value));
                }
            }
        }

        var faults = new List<string>();
        int parsed = 0;
        sta.Invoke(() =>
        {
            foreach ((string location, string data) in markup)
            {
                Geometry geometry;
                try
                {
                    geometry = Geometry.Parse(data);
                }
                catch (FormatException)
                {
                    continue;
                }

                parsed++;
                faults.AddRange(FindFaults(geometry).Select(fault => $"{location}: {fault}"));
            }
        });

        // Floor against a scan that silently stops matching (68 geometries when this gate was added).
        Assert.True(parsed >= 60, $"Expected to inspect the desktop icon set, parsed only {parsed} geometries.");
        Assert.True(faults.Count == 0, "Crooked icon geometry:" + Environment.NewLine + string.Join(Environment.NewLine, faults));
    }

    [Theory]
    // Settings gear before #89: teeth centred on (13.4,12), hole on (12,12).
    [InlineData("M12,8.6 A3.4,3.4 0 1,0 12,15.4 A3.4,3.4 0 1,0 12,8.6 M19.4,13 A7.6,7.6 0 0,0 19.4,11 L21.2,9.6 L19.4,6.5 L17.2,7.3 A7.4,7.4 0 0,0 15.5,6.3 L15.2,4 H11.6 L11.3,6.3 A7.4,7.4 0 0,0 9.6,7.3 L7.4,6.5 L5.6,9.6 L7.4,11 A7.6,7.6 0 0,0 7.4,13 L5.6,14.4 L7.4,17.5 L9.6,16.7 A7.4,7.4 0 0,0 11.3,17.7 L11.6,20 H15.2 L15.5,17.7 A7.4,7.4 0 0,0 17.2,16.7 L19.4,17.5 L21.2,14.4 Z", "off the centre")]
    // Route icon before #89: the stem starts at the top node's centre and ends at the bottom node's centre.
    [InlineData("M6,5 V19 M18,7 V10 C18,13 15,14 12,14 H6 M4,5 A2,2 0 1,0 8,5 A2,2 0 1,0 4,5 M16,5 A2,2 0 1,0 20,5 A2,2 0 1,0 16,5 M4,19 A2,2 0 1,0 8,19 A2,2 0 1,0 4,19", "runs into")]
    // Save-tree fork icon before #89: the stem runs straight through the left node, the branch starts at the right node's centre.
    [InlineData("M6,4 V20 M18,6 V10 C18,13 15,14 12,14 H6 M4,6 A2,2 0 1,0 8,6 A2,2 0 1,0 4,6 M16,6 A2,2 0 1,0 20,6 A2,2 0 1,0 16,6", "runs into")]
    // A stroke passing straight through a node.
    [InlineData("M6,2 V22 M4,12 A2,2 0 1,0 8,12 A2,2 0 1,0 4,12", "runs into")]
    public void FindFaults_FlagsKnownCrookedIcons(string data, string expectedFault)
    {
        List<string> faults = [];
        sta.Invoke(() => faults = FindFaults(Geometry.Parse(data)).ToList());

        Assert.Contains(faults, fault => fault.Contains(expectedFault, StringComparison.Ordinal));
    }

    [Theory]
    // Route and fork icons after #89.
    [InlineData("M6,7 V17 M18,7 V10 C18,13 15,14 12,14 H6 M4,5 A2,2 0 1,0 8,5 A2,2 0 1,0 4,5 M16,5 A2,2 0 1,0 20,5 A2,2 0 1,0 16,5 M4,19 A2,2 0 1,0 8,19 A2,2 0 1,0 4,19")]
    [InlineData("M6,8 V20 M18,8 V10 C18,13 15,14 12,14 H6 M4,6 A2,2 0 1,0 8,6 A2,2 0 1,0 4,6 M16,6 A2,2 0 1,0 20,6 A2,2 0 1,0 16,6")]
    // Check mark and info glyph drawn wholly inside a ring.
    [InlineData("M12,2 A10,10 0 1,0 22,12 A10,10 0 0,0 12,2 Z M8.5,12.2 L10.8,14.5 L15.8,9.5")]
    [InlineData("M12,2 A10,10 0 1,0 22,12 A10,10 0 0,0 12,2 Z M12,11 V16 M12,8 V8.4")]
    // Settings gear after #89.
    [InlineData("M12,8.6 A3.4,3.4 0 1,0 12,15.4 A3.4,3.4 0 1,0 12,8.6 M18,13 A7.6,7.6 0 0,0 18,11 L19.8,9.6 L18,6.5 L15.8,7.3 A7.4,7.4 0 0,0 14.1,6.3 L13.8,4 H10.2 L9.9,6.3 A7.4,7.4 0 0,0 8.2,7.3 L6,6.5 L4.2,9.6 L6,11 A7.6,7.6 0 0,0 6,13 L4.2,14.4 L6,17.5 L8.2,16.7 A7.4,7.4 0 0,0 9.9,17.7 L10.2,20 H13.8 L14.1,17.7 A7.4,7.4 0 0,0 15.8,16.7 L18,17.5 L19.8,14.4 Z")]
    // Deliberately off-centre circles: profile badge, picture frame with sun, toggle knob, lens under a camera bump, map-pin dot.
    [InlineData("M5,3 H19 A2,2 0 0,1 21,5 V19 A2,2 0 0,1 19,21 H5 A2,2 0 0,1 3,19 V5 A2,2 0 0,1 5,3 Z M9,10 A3,3 0 1,0 15,10 A3,3 0 1,0 9,10 M7,21 V20 A5,5 0 0,1 17,20 V21")]
    [InlineData("M3,3 H21 V21 H3 Z M7,9 A2,2 0 1,0 11,9 A2,2 0 1,0 7,9 M21,15 L16,10 L5,21")]
    [InlineData("M7,6 H17 A6,6 0 0,1 17,18 H7 A6,6 0 0,1 7,6 Z M4,12 A3,3 0 1,0 10,12 A3,3 0 1,0 4,12")]
    [InlineData("M3,8 H7 L9,5 H15 L17,8 H21 V19 H3 Z M8.5,13 A3.5,3.5 0 1,0 15.5,13 A3.5,3.5 0 1,0 8.5,13")]
    [InlineData("M12,22 C12,22 19,15 19,9.5 A7,7 0 0,0 5,9.5 C5,15 12,22 12,22 Z M9.5,9.5 A2.5,2.5 0 1,0 14.5,9.5 A2.5,2.5 0 1,0 9.5,9.5")]
    // The gear after #89 drawn on a 1024-unit canvas with sub-unit rounding: tolerances scale with the canvas.
    [InlineData("M512,367 A145,145 0 1,0 512,657 A145,145 0 1,0 512,367 M768,555 A324,324 0 0,0 768,469 L845,410 L768,277 L674,311 A316,316 0 0,0 602,269 L589,171 H435 L422,269 A316,316 0 0,0 350,311 L256,277 L179,410 L256,469 A324,324 0 0,0 256,555 L179,614 L256,747 L350,713 A316,316 0 0,0 422,755 L435,853 H589 L602,755 A316,316 0 0,0 674,713 L768,747 L845,614 Z")]
    public void FindFaults_AcceptsWellFormedIcons(string data)
    {
        List<string> faults = [];
        sta.Invoke(() => faults = FindFaults(Geometry.Parse(data)).ToList());

        Assert.Empty(faults);
    }

    private static IEnumerable<string> FindFaults(Geometry geometry)
    {
        List<PathFigure> figures = PathGeometry.CreateFromGeometry(geometry).Figures.ToList();
        Rect overall = geometry.Bounds;
        double scale = overall.IsEmpty ? 1 : Math.Max(1, Math.Max(overall.Width, overall.Height) / IconCanvas);
        double tolerance = Tolerance * scale;
        double maxHoleOffset = MaxHoleOffset * scale;

        var circles = new List<(int Index, Point Center, double Radius)>();
        for (int i = 0; i < figures.Count; i++)
        {
            if (TryGetCircle(figures[i], tolerance, out Point center, out double radius))
            {
                circles.Add((i, center, radius));
            }
        }

        foreach ((int circleIndex, Point center, double radius) in circles)
        {
            for (int j = 0; j < figures.Count; j++)
            {
                if (j == circleIndex || circles.Any(c => c.Index == j))
                {
                    continue;
                }

                List<Point> points = Flatten(figures[j]);
                if (points.Any(p => (p - center).Length > radius + tolerance))
                {
                    for (int k = 1; k < points.Count; k++)
                    {
                        if (DistanceToSegment(center, points[k - 1], points[k]) < radius - tolerance)
                        {
                            yield return $"stroke near ({points[k - 1].X:0.##},{points[k - 1].Y:0.##}) runs into the circle at ({center.X:0.##},{center.Y:0.##})";
                            break;
                        }
                    }
                }

                Rect outline = BoundsOf(figures[j]);
                var hole = new Rect(center.X - radius, center.Y - radius, radius * 2, radius * 2);
                double outlineSize = Math.Max(outline.Width, outline.Height);
                bool roughlySquare = Math.Abs(outline.Width - outline.Height) <= SquareOutlineRatio * outlineSize;
                // Only a lone hole in a lone outline (a gear, a washer); icons with more parts — a profile badge's
                // head and shoulders, a picture frame's sun and hills — place their circles by design.
                if (figures.Count == 2
                    && roughlySquare
                    && IsClosed(figures[j])
                    && outline.Contains(hole)
                    && outline.Width > hole.Width + scale
                    && outline.Height > hole.Height + scale)
                {
                    var outlineCenter = new Point(outline.X + (outline.Width / 2), outline.Y + (outline.Height / 2));
                    double offset = (outlineCenter - center).Length;
                    if (offset > maxHoleOffset && offset <= NearCentreRatio * outlineSize)
                    {
                        yield return $"hole at ({center.X:0.##},{center.Y:0.##}) sits {offset:0.##} off the centre ({outlineCenter.X:0.##},{outlineCenter.Y:0.##}) of its outline";
                    }
                }
            }
        }
    }

    private static bool TryGetCircle(PathFigure figure, double tolerance, out Point center, out double radius)
    {
        center = default;
        radius = 0;
        if (figure.Segments.Count == 0
            || !figure.Segments.All(s => s is ArcSegment arc && Math.Abs(arc.Size.Width - arc.Size.Height) < 1e-6))
        {
            return false;
        }

        if (!figure.IsClosed && (((ArcSegment)figure.Segments[^1]).Point - figure.StartPoint).Length > 0.01)
        {
            return false;
        }

        Rect bounds = BoundsOf(figure);
        if (Math.Abs(bounds.Width - bounds.Height) > tolerance)
        {
            return false;
        }

        center = new Point(bounds.X + (bounds.Width / 2), bounds.Y + (bounds.Height / 2));
        radius = bounds.Width / 2;
        return true;
    }

    private static bool IsClosed(PathFigure figure)
    {
        if (figure.IsClosed)
        {
            return true;
        }

        List<Point> points = Flatten(figure);
        return points.Count > 2 && (points[^1] - points[0]).Length < 0.01;
    }

    private static List<Point> Flatten(PathFigure figure)
    {
        PathGeometry flat = new PathGeometry([figure.Clone()]).GetFlattenedPathGeometry(0.01, ToleranceType.Absolute);
        var points = new List<Point>();
        foreach (PathFigure flatFigure in flat.Figures)
        {
            points.Add(flatFigure.StartPoint);
            foreach (PathSegment segment in flatFigure.Segments)
            {
                switch (segment)
                {
                    case LineSegment line:
                        points.Add(line.Point);
                        break;
                    case PolyLineSegment polyLine:
                        points.AddRange(polyLine.Points);
                        break;
                }
            }
        }

        return points;
    }

    private static double DistanceToSegment(Point point, Point start, Point end)
    {
        Vector segment = end - start;
        double lengthSquared = segment.LengthSquared;
        double t = lengthSquared == 0 ? 0 : Math.Clamp(Vector.Multiply(point - start, segment) / lengthSquared, 0, 1);
        return (point - (start + (t * segment))).Length;
    }

    private static Rect BoundsOf(PathFigure figure) => new PathGeometry([figure.Clone()]).Bounds;

    // Data="…", Setter Value="…", PathGeometry Figures="…" and GeometryDrawing Geometry="…", optionally prefixed
    // with a fill rule (F0/F1).
    [GeneratedRegex("\\b(?:Data|Value|Figures|Geometry)=\"\\s*((?:F[01]\\s*)?[Mm][^\"]*)\"")]
    private static partial Regex PathMarkupAttribute();

    // <Geometry x:Key="…">M…</Geometry>, <StreamGeometry>/<PathGeometry> and <Path.Data> element content.
    [GeneratedRegex("<(?:(?:Stream|Path)?Geometry|Path\\.Data)\\b[^>]*>\\s*((?:F[01]\\s*)?[Mm][^<]*?)\\s*</")]
    private static partial Regex GeometryElementContent();

    // C# icon strings such as SaveSnapshotRowViewModel.TriggerIconPathData: "M6,8 V20 …", "m 4 -2 …", "F1 M…".
    [GeneratedRegex("\"((?:F[01] ?)?[Mm] ?-?[0-9.]+[, ]+-?[0-9.][^\"]*)\"")]
    private static partial Regex PathMarkupStringLiteral();

    public sealed class SharedStaDispatcherFixture : IDisposable
    {
        private readonly Thread _thread;
        private readonly Dispatcher _dispatcher;

        public SharedStaDispatcherFixture()
        {
            using var ready = new ManualResetEventSlim(false);
            Dispatcher? created = null;
            _thread = new Thread(() =>
            {
                created = Dispatcher.CurrentDispatcher;
                ready.Set();
                Dispatcher.Run();
            });
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.IsBackground = true;
            _thread.Start();
            if (!ready.Wait(TimeSpan.FromSeconds(30)) || created is null)
            {
                throw new TimeoutException("Icon geometry shared STA dispatcher startup timed out.");
            }

            _dispatcher = created;
        }

        public void Invoke(Action action)
        {
            Exception? failure = null;
            _dispatcher.Invoke(
                () =>
                {
                    try
                    {
                        action();
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                },
                DispatcherPriority.Normal,
                CancellationToken.None,
                TimeSpan.FromSeconds(60));

            if (failure is not null)
            {
                ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }

        public void Dispose()
        {
            if (!_dispatcher.HasShutdownStarted)
            {
                _dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            }

            _thread.Join(TimeSpan.FromSeconds(10));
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
}
