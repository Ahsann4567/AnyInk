namespace AhsAnnotate.Models;

/// <summary>Highlighter visibility (pure, no WPF). Board report:
/// yellow highlight on a white page was near-invisible (pale
/// #FACC15 at 45% opacity on a projector = contrast ~zero).
/// Fix: stronger opacity, and the laid colour is saturated/
/// deepened so it always reads as a highlight on white, while
/// keeping the chosen hue. White/grey (no hue) becomes amber.</summary>
public static class HighlighterModule
{
    public const double Opacity = 0.55;

    /// <summary>Live render sample step: wide translucent ribbon needs
    /// far fewer centres than pen ink. Adaptive by width keeps weak
    /// PCs smooth (one geometry/frame) and high-end beautiful.</summary>
    public static double RenderStepPt(double widthPt)
        => Math.Clamp(widthPt / 6.0, 2.0, 8.0);

    public static List<InkPoint> Decimate(IReadOnlyList<InkPoint> pts, double widthPt)
    {
        if (pts.Count <= 2) return pts.ToList();
        double step = RenderStepPt(widthPt);
        var result = new List<InkPoint> { pts[0] };
        for (int i = 1; i < pts.Count - 1; i++)
        {
            var last = result[^1];
            double dx = pts[i].X-last.X, dy = pts[i].Y-last.Y;
            if (dx*dx+dy*dy >= step*step) result.Add(pts[i]);
        }
        result.Add(pts[^1]);
        return result;
    }

    public static string VisibleColour(string? hex)
    {
        var (_, r, g, b) = ColorMath.SplitHex(hex);
        var (h, s, v) = ColorMath.RgbToHsv(r, g, b);
        if (s < 0.12) return "#FFF59E0B"; // white/grey -> amber
        s = Math.Max(s, 0.88);
        v = Math.Min(v, 0.94);
        var (rr, gg, bb) = ColorMath.HsvToRgb(h, s, v);
        return ColorMath.ToHex(rr, gg, bb);
    }
}
