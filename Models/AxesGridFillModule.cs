namespace AhsAnnotate.Models;

/// <summary>Axes shape, math-grid page and shape fill rules —
/// isolated pure logic (no UI), unit-tested headlessly.
/// Fill is separate from stroke colour: FillColor null = no fill.
/// Grid is page background, never ink.</summary>
public static class AxesGridFillModule
{
    public const double MinorStepPt = 18;   // ~6.35mm
    public const double MajorEvery = 5;     // major each 90pt

    public const double AxesMinBoxPt = 36;
    public static bool AxesBoxBigEnough(double w,double h)
        => w>=AxesMinBoxPt && h>=AxesMinBoxPt;
    public static bool IsFillable(ShapeKind kind) => kind is
        ShapeKind.Rectangle or ShapeKind.Square or ShapeKind.Ellipse
        or ShapeKind.Circle or ShapeKind.Triangle
        or ShapeKind.RightTriangle or ShapeKind.Trapezoid
        or ShapeKind.Table;

    /// <summary>Fill for a newly drawn shape: only closed kinds
    /// take it; axes/line/arrow/open paths stay unfilled.</summary>
    public static string? FillForNew(ShapeKind kind, string? fill) =>
        IsFillable(kind) ? fill : null;

    /// <summary>Closed outline polygon (page points) for fill
    /// rendering/export, or empty when not fillable. Ellipse/
    /// circle are drawn as ellipses by callers, not polygons.</summary>
    public static List<(double X, double Y)> FillPolygon(Stroke s)
    {
        if (!IsFillable(s.Kind) || s.Points.Count < 2)
            return new();
        if (s.Kind is ShapeKind.Ellipse or ShapeKind.Circle)
            return new();
        var segs = ShapeGeometry.Segments(s);
        if (segs.Count == 0) return new();
        // Table segments are the whole grid; its fill is the box.
        if (s.Kind == ShapeKind.Table && s.Points.Count >= 4)
            return s.Points.Take(4).Select(p => (p.X, p.Y)).ToList();
        var pts = new List<(double, double)> { (segs[0].X1, segs[0].Y1) };
        foreach (var seg in segs) pts.Add((seg.X2, seg.Y2));
        return pts;
    }

    public enum GridLineKind { Minor, Major, Axis }
    public readonly record struct GridLine(
        double X1, double Y1, double X2, double Y2, GridLineKind Kind);

    /// <summary>Full-page grid lines in page points. Minor light,
    /// major stronger every 5th, optional centre X/Y axes.
    /// Lines are centred so the centre axis sits on a major line
    /// and the grid is symmetric for graph work.</summary>
    public static List<GridLine> GridLines(
        double widthPt, double heightPt, bool centreAxes)
    {
        var lines = new List<GridLine>();
        if (widthPt <= 0 || heightPt <= 0) return lines;
        double cx = widthPt / 2, cy = heightPt / 2;
        for (int i = 0; ; i++)
        {
            double dx = i * MinorStepPt;
            if (cx - dx < -0.01 && cx + dx > widthPt + 0.01 && i > 0) break;
            var kind = i == 0 && centreAxes ? GridLineKind.Axis
                : i % (int)MajorEvery == 0 ? GridLineKind.Major
                : GridLineKind.Minor;
            if (cx + dx <= widthPt + 0.01)
                lines.Add(new(Math.Min(cx + dx, widthPt), 0,
                              Math.Min(cx + dx, widthPt), heightPt, kind));
            if (i > 0 && cx - dx >= -0.01)
                lines.Add(new(Math.Max(cx - dx, 0), 0,
                              Math.Max(cx - dx, 0), heightPt, kind));
            if (dx > Math.Max(widthPt, heightPt)) break;
        }
        for (int i = 0; ; i++)
        {
            double dy = i * MinorStepPt;
            if (cy - dy < -0.01 && cy + dy > heightPt + 0.01 && i > 0) break;
            var kind = i == 0 && centreAxes ? GridLineKind.Axis
                : i % (int)MajorEvery == 0 ? GridLineKind.Major
                : GridLineKind.Minor;
            if (cy + dy <= heightPt + 0.01)
                lines.Add(new(0, Math.Min(cy + dy, heightPt),
                              widthPt, Math.Min(cy + dy, heightPt), kind));
            if (i > 0 && cy - dy >= -0.01)
                lines.Add(new(0, Math.Max(cy - dy, 0),
                              widthPt, Math.Max(cy - dy, 0), kind));
            if (dy > Math.Max(widthPt, heightPt)) break;
        }
        return lines;
    }

    /// <summary>Grid line colour that stays visible on any page
    /// fill: dark lines on light pages, light lines on dark.</summary>
    public static (byte R, byte G, byte B) GridColour(
        string? pageFill, GridLineKind kind)
    {
        var (_, r, g, b) = ColorMath.SplitHex(pageFill);
        double lum = (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;
        bool light = lum > 0.55;
        return kind switch
        {
            GridLineKind.Axis => light
                ? ((byte)71, (byte)85, (byte)105)
                : ((byte)203, (byte)213, (byte)225),
            GridLineKind.Major => light
                ? ((byte)148, (byte)184, (byte)220)
                : ((byte)100, (byte)116, (byte)139),
            _ => light
                ? ((byte)203, (byte)224, (byte)242)
                : ((byte)51, (byte)65, (byte)85),
        };
    }

    public static double GridLineWidthPt(GridLineKind kind) => kind switch
    {
        GridLineKind.Axis => 1.4,
        GridLineKind.Major => 0.8,
        _ => 0.45,
    };

    /// <summary>Tick positions along an axis of the given length:
    /// every 36pt from the origin, stopping before the arrowhead.</summary>
    public static List<double> AxisTicks(double lengthPt)
    {
        var ticks = new List<double>();
        for (double t = 36; t < lengthPt - 14; t += 36)
            ticks.Add(t);
        return ticks;
    }
}
