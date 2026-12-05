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
public sealed partial class IconGeometryGateTests
{
    private const double Tolerance = 0.05;
    private const double MaxHoleOffset = 0.25;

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

            Regex pattern = isXaml ? PathMarkupAttribute() : PathMarkupStringLiteral();
            string[] lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                foreach (Match match in pattern.Matches(lines[i]))
                {
                    markup.Add(($"{relative}:{i + 1}", match.Groups[1].Value));
                }
            }
        }

        var faults = new List<string>();
        int parsed = 0;
        RunOnSta(() =>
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
        RunOnSta(() => faults = FindFaults(Geometry.Parse(data)).ToList());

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
    public void FindFaults_AcceptsWellFormedIcons(string data)
    {
        List<string> faults = [];
        RunOnSta(() => faults = FindFaults(Geometry.Parse(data)).ToList());

        Assert.Empty(faults);
    }

    private static IEnumerable<string> FindFaults(Geometry geometry)
    {
        List<PathFigure> figures = PathGeometry.CreateFromGeometry(geometry).Figures.ToList();
        var circles = new List<(int Index, Point Center, double Radius)>();
        for (int i = 0; i < figures.Count; i++)
        {
            if (TryGetCircle(figures[i], out Point center, out double radius))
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
                if (points.Any(p => (p - center).Length > radius + Tolerance))
                {
                    for (int k = 1; k < points.Count; k++)
                    {
                        if (DistanceToSegment(center, points[k - 1], points[k]) < radius - Tolerance)
                        {
                            yield return $"stroke near ({points[k - 1].X:0.##},{points[k - 1].Y:0.##}) runs into the circle at ({center.X:0.##},{center.Y:0.##})";
                            break;
                        }
                    }
                }

                Rect outline = BoundsOf(figures[j]);
                var hole = new Rect(center.X - radius, center.Y - radius, radius * 2, radius * 2);
                if (IsClosed(figures[j]) && outline.Contains(hole) && outline.Width > hole.Width + 1 && outline.Height > hole.Height + 1)
                {
                    var outlineCenter = new Point(outline.X + (outline.Width / 2), outline.Y + (outline.Height / 2));
                    double offset = (outlineCenter - center).Length;
                    if (offset > MaxHoleOffset)
                    {
                        yield return $"hole at ({center.X:0.##},{center.Y:0.##}) sits {offset:0.##} off the centre ({outlineCenter.X:0.##},{outlineCenter.Y:0.##}) of its outline";
                    }
                }
            }
        }
    }

    private static bool TryGetCircle(PathFigure figure, out Point center, out double radius)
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
        if (Math.Abs(bounds.Width - bounds.Height) > Tolerance)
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

    [GeneratedRegex("(?:Data|Value)=\"([Mm][^\"]*)\"")]
    private static partial Regex PathMarkupAttribute();

    // C# icon strings such as SaveSnapshotRowViewModel.TriggerIconPathData: "M<number>,<number> ...".
    [GeneratedRegex("\"(M[0-9.]+[, ][0-9][^\"]*)\"")]
    private static partial Regex PathMarkupStringLiteral();

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "Icon geometry STA check timed out.");

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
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
