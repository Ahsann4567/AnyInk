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
    Brush,
    /// <summary>Hard pen (Note): uniform width, no pressure, blunt
    /// ends - the classic board marker feel.</summary>
    Hard,
    /// <summary>Bamboo pen (Note): flat-nib calligraphy feel -
    /// strong pressure swell, medium pointed taper.</summary>
    Bamboo,
    /// <summary>Texture pen (Note): grainy edge - deterministic
    /// arc-length width jitter, same live and committed.</summary>
    Texture,
    /// <summary>Magic pen (Note): width pulses gently along the
    /// stroke arc, deterministic live and committed.</summary>
    Magic,
    // Custom textures (trial21, appended): same deterministic
    // arc-length grain family, different grain character.
    TextureChalk,
    TextureCanvas,
    TextureRough,
    TextureDots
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
        return profile switch
        {
            // Chinese brush (Note 3 video): hairline at a feather /
            // fast flick, swelling strongly as the brush presses and
            // slows (bristles splaying). Continuous, no step.
            InkProfile.Brush => 0.16 + 1.58 * Math.Pow(p, 1.35),
            InkProfile.Hard => 1.0,
            InkProfile.Bamboo => 0.30 + 1.35 * Math.Pow(p, 1.2),
            InkProfile.Texture or InkProfile.TextureChalk
                or InkProfile.TextureCanvas
                or InkProfile.TextureRough
                or InkProfile.TextureDots => 0.70 + 0.60 * p,
            InkProfile.Magic => 0.65 + 0.75 * p,
            _ => 0.55 + 0.85 * p
        };
    }

    /// <summary>Half-width of the ribbon at one sample, before end taper.</summary>
    public static double HalfWidth(double baseWidth, double pressure,
                                   InkProfile profile) =>
        Math.Max(0.12, baseWidth * WidthScale(pressure, profile) / 2);

    /// <summary>Arc length (pt) over which an end tapers to its point.</summary>
    public static double TaperLength(double baseWidth, InkProfile profile) =>
        profile switch
        {
            InkProfile.Brush => Math.Clamp(baseWidth * 3.2, 9, 52),
            InkProfile.Bamboo => Math.Clamp(baseWidth * 2.2, 6, 36),
            InkProfile.Hard => Math.Clamp(baseWidth * 0.4, 1.5, 6),
            _ => Math.Clamp(baseWidth * 1.1, 3, 16)
        };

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
        double floor = profile switch
        {
            InkProfile.Brush => 0.03,
            InkProfile.Bamboo => 0.10,
            InkProfile.Hard => 0.85,
            _ => 0.30
        };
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
        if (!pressureSensitive && profile != InkProfile.Hard)
            return Math.Max(0.12, baseWidth / 2);
        double arc = distFromStart;
        double grain = profile switch
        {
            // Deterministic in arc length: live tip, committed ink
            // and export agree exactly (no blink, no re-roll).
            InkProfile.Texture =>
                1.0 + 0.16 * Math.Sin(arc * 2.1)
                    + 0.10 * Math.Sin(arc * 5.7 + 1.3),
            // Chalk: coarse, broken grain - deep slow undulation
            // plus a fast bite, edges crumble like board chalk.
            InkProfile.TextureChalk =>
                1.0 + 0.30 * Math.Sin(arc * 1.1 + 0.6)
                    + 0.22 * Math.Sin(arc * 4.3)
                    + 0.10 * Math.Sin(arc * 11.0 + 2.0),
            // Canvas weave: regular cross-hatch rhythm, even teeth.
            InkProfile.TextureCanvas =>
                1.0 + 0.20 * Math.Sin(arc * 3.6)
                    + 0.20 * Math.Sin(arc * 3.6 + Math.PI / 2),
            // Rough: sharp irregular teeth, dry-brush feel.
            InkProfile.TextureRough =>
                1.0 + 0.26 * Math.Sin(arc * 6.9 + 1.1)
                    + 0.18 * Math.Sin(arc * 13.7)
                    + 0.08 * Math.Sin(arc * 27.0 + 0.4),
            // Dots: strong periodic pinch = dotted grain.
            InkProfile.TextureDots =>
                0.55 + 0.45 * Math.Abs(Math.Sin(arc * 0.9)),
            InkProfile.Magic =>
                1.0 + 0.28 * Math.Sin(arc * 0.55),
            _ => 1.0
        };
        return Math.Max(0.12, HalfWidth(baseWidth, pressure, profile)
            * grain
            * TaperFactor(Math.Min(distFromStart, distFromEnd),
                          baseWidth, profile));
    }

    /// <summary>Trial24 texture ink: NO solid filled ribbon
    /// (user: black shape/fill not needed, only texture/dots
    /// on top). A texture stroke is deterministic grain marks
    /// scattered across the stroke width along its arc: dots /
    /// chalk bites / canvas weave / rough dashes, readable at
    /// a glance, same live and committed (arc-index seeded,
    /// no re-roll, no blink). Mark = centre, radius, dash
    /// angle/length (Length 0 = round dot).</summary>
    public readonly record struct TextureMark(
        double X, double Y, double R, double Angle, double Length);

    public static bool IsTextureProfile(InkProfile profile) =>
        profile is InkProfile.Texture or InkProfile.TextureChalk
            or InkProfile.TextureCanvas or InkProfile.TextureRough
            or InkProfile.TextureDots;

    public static List<TextureMark> TextureMarks(
        IReadOnlyList<InkPoint> pts, double baseWidth,
        InkProfile profile, double arcOffset = 0)
    {
        var marks = new List<TextureMark>();
        if (pts.Count == 0 || !IsTextureProfile(profile))
            return marks;
        // Per-kind grain: spacing along arc, dot size factor,
        // lateral spread, dash length factor. Distinct enough
        // to read: Grain fine dots, Chalk coarse broken bites,
        // Canvas regular weave rows, Rough angular dashes,
        // Dots big clear dots.
        var (spacing, rFactor, spread, dash) = profile switch
        {
            InkProfile.TextureChalk => (3.4, 0.30, 0.85, 0.0),
            InkProfile.TextureCanvas => (3.0, 0.20, 0.80, 0.0),
            InkProfile.TextureRough => (3.8, 0.16, 0.85, 1.6),
            InkProfile.TextureDots => (5.2, 0.44, 0.55, 0.0),
            _ => (2.6, 0.20, 0.80, 0.0), // Grain
        };
        double half = Math.Max(0.6, baseWidth / 2);
        double step = Math.Max(1.6, spacing * Math.Clamp(baseWidth / 4, 0.7, 2.2));
        // Walk the polyline at fixed arc steps; seed each mark
        // from its global arc index so live chunks and the
        // committed stroke place the same grain.
        double arc = arcOffset;
        double nextAt = Math.Ceiling(arc / step) * step;
        for (int i = 0; i < pts.Count; i++)
        {
            var a = pts[Math.Max(0, i - 1)];
            var b = pts[i];
            double segLen = i == 0 ? 0 : Dist(a, b);
            double segStart = arc;
            arc += segLen;
            while (nextAt <= arc || (i == pts.Count - 1 && marks.Count == 0))
            {
                double t = segLen > 1e-9
                    ? Math.Clamp((nextAt - segStart) / segLen, 0, 1) : 0;
                double cx = a.X + (b.X - a.X) * t;
                double cy = a.Y + (b.Y - a.Y) * t;
                double dx = b.X - a.X, dy = b.Y - a.Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 1e-6) { dx = 1; dy = 0; len = 1; }
                double nx = -dy / len, ny = dx / len;
                long idx = (long)Math.Round(nextAt / step);
                // Deterministic hash jitter (no Random state).
                double h1 = Hash01(idx * 2 + (int)profile * 131);
                double h2 = Hash01(idx * 2 + 1 + (int)profile * 131);
                // Canvas weave: regular rows across the width.
                double lateral = profile == InkProfile.TextureCanvas
                    ? ((idx % 3) - 1) * 0.62
                    : (h1 * 2 - 1) * spread;
                double r = Math.Max(0.45,
                    half * rFactor * (0.75 + 0.6 * h2));
                double angle = Math.Atan2(dy, dx)
                    + (profile == InkProfile.TextureRough
                        ? (h1 - 0.5) * 1.2 : 0);
                marks.Add(new TextureMark(
                    cx + nx * lateral * half,
                    cy + ny * lateral * half,
                    r, angle, dash * half));
                // Second offset dot per step for Grain/Chalk/
                // Canvas density (still no solid fill).
                if (profile is InkProfile.Texture
                        or InkProfile.TextureChalk
                        or InkProfile.TextureCanvas)
                {
                    double lat2 = profile == InkProfile.TextureCanvas
                        ? (((idx + 1) % 3) - 1) * 0.62
                        : (h2 * 2 - 1) * spread;
                    marks.Add(new TextureMark(
                        cx + nx * lat2 * half + dx / len * step * 0.45,
                        cy + ny * lat2 * half + dy / len * step * 0.45,
                        r * 0.8, angle, 0));
                }
                nextAt += step;
                if (marks.Count > 20000) return marks; // safety cap
            }
        }
        return marks;
    }

    private static double Hash01(long n)
    {
        unchecked
        {
            ulong x = (ulong)(n * 2654435761L + 1013904223L);
            x ^= x >> 13; x *= 0x5bd1e995UL; x ^= x >> 15;
            return (x & 0xFFFFFF) / 16777216.0;
        }
    }

    public static List<RibbonSection> Sections(
        IReadOnlyList<InkPoint> pts, double baseWidth,
        InkProfile profile = InkProfile.Standard) =>
        Sections(pts, baseWidth, profile, arcOffset: 0,
                 totalLength: null, pressureSensitive: true);

    /// <summary>Sections for a window of a longer stroke: arcOffset
    /// is the arc length before pts[0], totalLength the whole
    /// stroke's arc length (live tip passes its current total, so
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
        var left = SimplifyChain(
            leftChain, EdgeSimplifyTolerancePt);
        var right = SimplifyChain(
            rightChain, EdgeSimplifyTolerancePt);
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
    /// <summary>Edge simplify tolerance, page points.
    /// Trial7: ONE tolerance in ONE unit for live and
    /// committed ink. Committed chains are page-pt; live
    /// D3D chains are DIP, so the caller passes
    /// tolerancePt * ViewScale — same physical tolerance,
    /// no live-vs-committed edge difference at lift.</summary>
    public const double EdgeSimplifyTolerancePt = 0.03;

    public static (List<(double X, double Y)> Left,
                   List<(double X, double Y)> Right) OpenChains(
        IReadOnlyList<(double X, double Y)> lefts,
        IReadOnlyList<(double X, double Y)> rights,
        double tolerance = EdgeSimplifyTolerancePt) =>
        (SimplifyChain(
            new List<(double X, double Y)>(lefts), tolerance),
         SimplifyChain(
            new List<(double X, double Y)>(rights), tolerance));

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
        if (profile is InkProfile.Brush or InkProfile.Bamboo)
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
