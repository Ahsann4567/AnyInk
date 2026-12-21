namespace AhsAnnotate.Models;

/// <summary>How a pressure stroke's width behaves along its path.
/// Ink opacity never varies: pen ink is 100% opaque.</summary>
public enum InkProfile
{
    /// <summary>Fountain/pencil: gentle pressure width, soft round-ish
    /// ends with a light taper (S Pen fountain feel).</summary>
    Standard,
    /// <summary>Brush: strong pressure width dynamics and long
    /// pointed tapers at both ends, like a real brush lifting off
    /// the paper (Note 3 brush pen). Colour stays fully opaque.</summary>
    Brush
}

/// <summary>
/// Vector ink outline (pure, no WPF): a pressure stroke becomes ONE
/// filled ribbon polygon — left edge forward, end cap, right edge
/// back, start cap — instead of many separate line segments.
/// Segment-by-segment drawing scallops the edges wherever the width
/// changes; a single filled geometry anti-aliases as one smooth shape
/// at any zoom/DPI, so the ink is true vector, never raster.
///
/// Brush feel: width follows a stronger pressure curve and both
/// ends taper to a point over an arc-length window (so even a
/// constant-pressure finger/mouse stroke starts and ends pointed,
/// never blunt). No alpha slices: overlapping opaque ink keeps one
/// uniform colour (v0.5.9).
/// </summary>
public static class InkGeometry
{
    /// <summary>Width multiplier for a pressure sample (0..1).</summary>
    public static double WidthScale(double pressure) =>
        WidthScale(pressure, InkProfile.Standard);

    public static double WidthScale(double pressure, InkProfile profile)
    {
        double p = Math.Clamp(pressure, 0, 1);
        return profile == InkProfile.Brush
            // Chinese brush (Note 3 video): hairline at a feather /
            // fast flick, swelling strongly as the brush presses and
            // slows (bristles splaying). Continuous, no step.
            ? 0.16 + 1.58 * Math.Pow(p, 1.35)
            : 0.55 + 0.85 * p;
    }

    /// <summary>Half-width of the ribbon at one sample, before end taper.</summary>
    public static double HalfWidth(double baseWidth, double pressure,
                                   InkProfile profile) =>
        Math.Max(0.12, baseWidth * WidthScale(pressure, profile) / 2);

    /// <summary>Arc length (pt) over which an end tapers to its point.</summary>
    public static double TaperLength(double baseWidth, InkProfile profile) =>
        profile == InkProfile.Brush
            ? Math.Clamp(baseWidth * 3.2, 9, 52)
            : Math.Clamp(baseWidth * 1.1, 3, 16);

    /// <summary>
    /// End-taper factor (0..1) for a sample <paramref name="distFromEnd"/>
    /// pt along the path from the nearer end. Smoothstep so the taper
    /// itself has no visible kink; the very tip keeps a hair of width
    /// so the polygon stays well-formed (the cap extends it to a point).
    /// </summary>
    public static double TaperFactor(double distFromEnd, double baseWidth,
                                     InkProfile profile)
    {
        double len = TaperLength(baseWidth, profile);
        double t = Math.Clamp(distFromEnd / len, 0, 1);
        double smooth = t * t * (3 - 2 * t);
        double floor = profile == InkProfile.Brush ? 0.03 : 0.30;
        return floor + (1 - floor) * smooth;
    }

    /// <summary>Cross-section of the ribbon at every sample: left/right
    /// edge points and half-widths (pressure + taper applied). Shared
    /// by the outline and the incremental live renderer so both agree
    /// exactly.</summary>
    public readonly record struct RibbonSection(
        (double X, double Y) Left, (double X, double Y) Right,
        double HalfWidth);

    /// <summary>THE half-width function (v0.5.4): live tip, emitted
    /// live ribbon, committed ink and export all call this with the
    /// sample's arc distance from each end, so the stroke shape can
    /// never change on lift (old live ink had no end taper and
    /// committed ink re-smoothed widths: flat, then fill).</summary>
    public static double HalfWidthAt(double baseWidth, double pressure,
        InkProfile profile, double distFromStart, double distFromEnd,
        bool pressureSensitive = true)
    {
        if (!pressureSensitive) return Math.Max(0.12, baseWidth / 2);
        return Math.Max(0.12, HalfWidth(baseWidth, pressure, profile)
            * TaperFactor(Math.Min(distFromStart, distFromEnd),
                          baseWidth, profile));
    }

    public static List<RibbonSection> Sections(
        IReadOnlyList<InkPoint> pts, double baseWidth,
        InkProfile profile = InkProfile.Standard) =>
        Sections(pts, baseWidth, profile, arcOffset: 0,
                 totalLength: null, pressureSensitive: true);

    /// <summary>Sections for a window of a longer stroke: arcOffset
    /// is the arc length before pts[0], totalLength the whole
    /// stroke's arc length (live tip passes its current total, so
    /// its end taper is already the final taper).</summary>
    public static List<RibbonSection> Sections(
        IReadOnlyList<InkPoint> pts, double baseWidth,
        InkProfile profile, double arcOffset, double? totalLength,
        bool pressureSensitive)
    {
        int n = pts.Count;
        var sections = new List<RibbonSection>(Math.Max(0, n));
        if (n < 2) return sections;

        // Arc length from each end, for the taper.
        var fromStart = new double[n];
        for (int i = 1; i < n; i++)
            fromStart[i] = fromStart[i - 1] + Dist(pts[i - 1], pts[i]);
        double total = totalLength ?? (arcOffset + fromStart[^1]);

        var half = new double[n];
        for (int i = 0; i < n; i++)
        {
            double arc = arcOffset + fromStart[i];
            half[i] = HalfWidthAt(baseWidth, pts[i].P, profile,
                                  arc, Math.Max(0, total - arc),
                                  pressureSensitive);
        }
        // NO half-width smoothing (v0.7.15 regression fix): the
        // v0.7.7 5-tap kernel ran over the WHOLE stroke here but
        // over each emitted CHUNK in the live ribbon, so live
        // width != committed width and the overlap read as a
        // different-colour fringe beside the stroke. Pressure is
        // already continuous (input filter + velocity curve);
        // exact HalfWidthAt everywhere keeps live == committed.

        for (int i = 0; i < n; i++)
        {
            // Direction from neighbours (central difference, the
            // pre-v0.7.7 normal the live emitter also uses): the
            // 1.2 pt arc window made committed edges sit beside
            // live edges on curves (fringe), for no smoothness
            // gain once samples are 0.3 pt apart.
            var prev = pts[Math.Max(0, i - 1)];
            var next = pts[Math.Min(n - 1, i + 1)];
            double dx = next.X - prev.X, dy = next.Y - prev.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-6) { dx = 1; dy = 0; len = 1; }
            double nx = -dy / len, ny = dx / len;
            sections.Add(new RibbonSection(
                (pts[i].X + nx * half[i], pts[i].Y + ny * half[i]),
                (pts[i].X - nx * half[i], pts[i].Y - ny * half[i]),
                half[i]));
        }
        return sections;
    }

    /// <summary>
    /// Closed outline points for a smoothed stroke. Returns empty for
    /// fewer than 2 points. Brush ends close to a point extended a
    /// little beyond the last sample (the brush tip flick); standard
    /// ends keep a small round cap inside the taper.
    /// </summary>
    public static List<(double X, double Y)> RibbonOutline(
        IReadOnlyList<InkPoint> pts, double baseWidth,
        InkProfile profile = InkProfile.Standard,
        bool pressureSensitive = true)
    {
        var outline = new List<(double, double)>();
        var sections = Sections(pts, baseWidth, profile, 0, null,
                                pressureSensitive);
        if (sections.Count < 2) return outline;
        int n = sections.Count;

        // Simplify each edge chain before filling: stored samples
        // are ~1 pt apart, and hundreds of near-collinear polygon
        // vertices rasterised as visible perpendicular banding /
        // seams along the stroke. One continuous simplified
        // geometry (0.06 pt tolerance, far below a screen pixel at
        // teaching zoom) fills as a single smooth shape.
        // Manual chains: LINQ Select/ToList allocated enumerators
        // on every visual re-record during an erase drag.
        var leftChain = new List<(double, double)>(n);
        var rightChain = new List<(double, double)>(n);
        foreach (var section in sections)
        {
            leftChain.Add(section.Left);
            rightChain.Add(section.Right);
        }
        // NO Chaikin corner-cutting (v0.7.15 regression fix):
        // Chaikin + the Bezier-through-midpoints fill smoothed
        // the edge TWICE, shrinking the ribbon inward on every
        // bend (wobbly, narrower, fringe against the live tip).
        // One smoothing only: simplify, then the Bezier fill.
        var left = SimplifyChain(leftChain, 0.03);
        var right = SimplifyChain(rightChain, 0.03);
        outline.AddRange(left);
        AddEndCap(outline, pts[^1], pts[^2], sections[^1], sections[^1].Left, profile);
        for (int i = right.Count - 1; i >= 0; i--) outline.Add(right[i]);
        AddEndCap(outline, pts[0], pts[1], sections[0], sections[0].Right, profile);
        return outline;
    }

    /// <summary>Outline of a WINDOW of a stroke (live chunk/tip):
    /// simplified edge chains like committed ink, butt ends (no
    /// end caps, no midpoint-wrap pinch). Caller overlaps one
    /// quad into the next window to cover bitmap seams.</summary>
    public static (List<(double X, double Y)> Left,
                   List<(double X, double Y)> Right) OpenChains(
        IReadOnlyList<(double X, double Y)> lefts,
        IReadOnlyList<(double X, double Y)> rights) =>
        (SimplifyChain(new List<(double X, double Y)>(lefts), 0.03),
         SimplifyChain(new List<(double X, double Y)>(rights), 0.03));

    /// <summary>Douglas-Peucker simplification of one ribbon edge.
    /// Keeps endpoints and every point that bends the edge by more
    /// than the tolerance; drops the dense near-collinear samples
    /// that caused slice-like banding in the filled geometry.</summary>
    public static List<(double X, double Y)> SimplifyChain(
        List<(double X, double Y)> chain, double tolerance = 0.06)
    {
        int n = chain.Count;
        if (n <= 2) return chain;
        var keep = new bool[n];
        keep[0] = keep[n - 1] = true;
        var stack = new Stack<(int Lo, int Hi)>();
        stack.Push((0, n - 1));
        while (stack.Count > 0)
        {
            var (lo, hi) = stack.Pop();
            if (hi <= lo + 1) continue;
            var a = chain[lo];
            var b = chain[hi];
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            int farthest = -1;
            double farthestDist = tolerance;
            for (int i = lo + 1; i < hi; i++)
            {
                double dist = len < 1e-9
                    ? Math.Sqrt(Math.Pow(chain[i].X - a.X, 2) +
                                Math.Pow(chain[i].Y - a.Y, 2))
                    : Math.Abs(dy * chain[i].X - dx * chain[i].Y +
                               b.X * a.Y - b.Y * a.X) / len;
                if (dist > farthestDist)
                {
                    farthestDist = dist;
                    farthest = i;
                }
            }
            if (farthest < 0) continue;
            keep[farthest] = true;
            stack.Push((lo, farthest));
            stack.Push((farthest, hi));
        }
        var result = new List<(double, double)>();
        for (int i = 0; i < n; i++)
            if (keep[i]) result.Add(chain[i]);
        return result;
    }

    private static void AddEndCap(List<(double, double)> outline,
        InkPoint end, InkPoint neighbour, RibbonSection section,
        (double X, double Y) from, InkProfile profile)
    {
        double dx = end.X - neighbour.X, dy = end.Y - neighbour.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-6) { dx = 1; dy = 0; len = 1; }
        dx /= len; dy /= len;
        if (profile == InkProfile.Brush)
        {
            // Pointed flick: one tip point beyond the last sample.
            double reach = Math.Max(1.2, section.HalfWidth * 2.2);
            outline.Add((end.X + dx * reach, end.Y + dy * reach));
            return;
        }
        // Standard: small semicircle through the outward direction.
        double radius = Math.Max(0.12, section.HalfWidth);
        double a0 = Math.Atan2(from.Y - end.Y, from.X - end.X);
        double outward = Math.Atan2(dy, dx);
        double sweep = Math.PI;
        double mid = a0 + sweep / 2;
        double diff = Math.Atan2(Math.Sin(mid - outward),
                                 Math.Cos(mid - outward));
        if (Math.Abs(diff) > Math.PI / 2) sweep = -Math.PI;
        const int steps = 8;
        for (int s = 1; s < steps; s++)
        {
            double a = a0 + sweep * s / steps;
            outline.Add((end.X + Math.Cos(a) * radius,
                         end.Y + Math.Sin(a) * radius));
        }
    }

    private static double Dist(InkPoint a, InkPoint b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}
