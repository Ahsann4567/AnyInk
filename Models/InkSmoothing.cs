namespace AhsAnnotate.Models;

/// <summary>
/// Note 3-style pen smoothing (pure, no WPF): raw stylus/mouse samples are
/// turned into a smooth path with midpoint quadratic curves, pressure is
/// low-pass filtered so width never jitters, and near-duplicate samples
/// are dropped. The smoothed points are what gets stored, drawn and
/// exported, so screen ink and exported ink always match.
/// </summary>
public static class InkSmoothing
{
    /// <summary>
    /// Smooths a freehand stroke's points. Short strokes (dot, tap) pass
    /// through unchanged. The first and last points are preserved exactly
    /// so the ink starts/ends where the pen touched/lifted.
    /// </summary>
    public static List<InkPoint> Smooth(IReadOnlyList<InkPoint> raw)
    {
        if (raw.Count < 3)
            return raw.Select(p => p.Clone()).ToList();

        // 1) Drop samples closer than 0.4 pt to the previous kept sample
        //    (hand tremor / duplicate OS events), always keep the last.
        var pts = new List<InkPoint> { raw[0].Clone() };
        for (int i = 1; i < raw.Count - 1; i++)
        {
            var last = pts[^1];
            double dx = raw[i].X - last.X, dy = raw[i].Y - last.Y;
            if (dx * dx + dy * dy >= 0.0625)
                pts.Add(raw[i].Clone());
        }
        pts.Add(raw[^1].Clone());
        if (pts.Count < 3) return pts;

        // 2) Pressure low-pass, two passes (v0.7.3): board pressure
        //    is quantised/jittery and width scallops on both edges
        //    read as stair-steps. Two neighbour blends keep width
        //    change gradual like a real fountain pen.
        for (int pass = 0; pass < 3; pass++)
        {
            var pressures = new double[pts.Count];
            for (int i = 0; i < pts.Count; i++)
            {
                double prev = pts[Math.Max(0, i - 1)].P;
                double next = pts[Math.Min(pts.Count - 1, i + 1)].P;
                pressures[i] = 0.25 * prev + 0.5 * pts[i].P + 0.25 * next;
            }
            for (int i = 0; i < pts.Count; i++) pts[i].P = pressures[i];
        }

        // 3) Midpoint quadratic smoothing: curve passes through segment
        //    midpoints with the raw samples as control points, sampled
        //    finely enough that exported polylines look like the screen.
        //    Intentional sharp corners (direction change > ~55° on
        //    real-length segments) are preserved, not rounded away:
        //    intelligent beautification cleans the handwriting without
        //    changing its character.
        var result = new List<InkPoint> { pts[0].Clone() };
        for (int i = 1; i < pts.Count - 1; i++)
            result.AddRange(SegmentSamples(
                pts[i - 1], pts[i], pts[i + 1], isFirst: i == 1));
        result.Add(pts[^1].Clone());
        return ThinStored(result);
    }

    /// <summary>Stored-point thinning (trial): the curve
    /// subdivision above emits ~0.3 pt steps — board log had
    /// ~3,900 stored points per stroke, which made eraser
    /// cutting, autosave JSON and GC all heavy. Stored ink
    /// only needs ~1.2 pt spacing (render geometry is a
    /// ribbon through these points; corners and pressure
    /// changes are kept). File format unchanged: old files
    /// with dense points still load, new strokes are lean.</summary>
    public const double StoredMinSpacingPt = 1.2;

    public static List<InkPoint> ThinStored(
        IReadOnlyList<InkPoint> pts)
    {
        if (pts.Count < 3)
            return pts.Select(p => p.Clone()).ToList();
        var kept = new List<InkPoint> { pts[0].Clone() };
        for (int i = 1; i < pts.Count - 1; i++)
        {
            var last = kept[^1];
            double d = Dist(last, pts[i]);
            bool corner = IsSharpCorner(last, pts[i], pts[i + 1]);
            bool pressureStep =
                Math.Abs(pts[i].P - last.P) >= 0.08;
            if (d >= StoredMinSpacingPt || corner || pressureStep)
                kept.Add(pts[i].Clone());
        }
        kept.Add(pts[^1].Clone());
        return kept;
    }

    /// <summary>True when b is an intentional corner: the hand
    /// changed direction sharply on segments long enough to be
    /// deliberate (tiny jitter never counts).</summary>
    public static bool IsSharpCorner(InkPoint a, InkPoint b, InkPoint c)
    {
        double v1x = b.X - a.X, v1y = b.Y - a.Y;
        double v2x = c.X - b.X, v2y = c.Y - b.Y;
        double l1 = Math.Sqrt(v1x * v1x + v1y * v1y);
        double l2 = Math.Sqrt(v2x * v2x + v2y * v2y);
        if (l1 < 2.5 || l2 < 2.5) return false;
        double cos = (v1x * v2x + v1y * v2y) / (l1 * l2);
        return cos < 0.574; // direction change > ~55 degrees
    }

    /// <summary>
    /// Samples of ONE midpoint-quadratic curve segment centred on b:
    /// from midpoint(a,b) (or a itself for the first segment) through
    /// control point b to midpoint(b,c), subdivided to ~1 pt steps so
    /// sparse mouse samples become a curve, never a polygon. Sharp
    /// corners sample as two straight runs through b. Excludes the
    /// start point, includes the end point, so consecutive segments
    /// join exactly. This is the SAME curve the committed stroke
    /// uses, emitted incrementally while writing — live ink is
    /// final-quality in real time, no jump on lift.
    /// </summary>
    public static List<InkPoint> SegmentSamples(
        InkPoint a, InkPoint b, InkPoint c, bool isFirst)
    {
        var p0 = isFirst ? a : Midpoint(a, b);
        var p2 = Midpoint(b, c);
        var samples = new List<InkPoint>();
        if (IsSharpCorner(a, b, c))
        {
            AddLineSamples(samples, p0, b);
            AddLineSamples(samples, b, p2);
            return samples;
        }
        double approxLen = Dist(p0, b) + Dist(b, p2);
        int steps = Math.Clamp((int)Math.Ceiling(approxLen / 0.3), 2, 256);
        for (int s = 1; s <= steps; s++)
            samples.Add(Quadratic(p0, b, p2, (double)s / steps));
        return samples;
    }

    /// <summary>Whole-stroke live smoothing (screen overlay, where
    /// the current stroke redraws each repaint): same midpoint
    /// curve + corner preservation as committed ink, endpoints
    /// exact, sparse samples interpolated to ~1 pt steps.</summary>
    public static List<InkPoint> SmoothLive(IReadOnlyList<InkPoint> raw)
    {
        if (raw.Count < 2)
            return raw.Select(p => p.Clone()).ToList();
        var result = new List<InkPoint> { raw[0].Clone() };
        if (raw.Count == 2)
        {
            AddLineSamples(result, raw[0], raw[1]);
            return result;
        }
        for (int i = 1; i < raw.Count - 1; i++)
            result.AddRange(SegmentSamples(
                raw[i - 1], raw[i], raw[i + 1], isFirst: i == 1));
        AddLineSamples(result, result[^1], raw[^1]);
        return result;
    }

    /// <summary>
    /// Samples for the not-yet-committed tip of a live stroke: from
    /// the last emitted curve point, through the remaining raw
    /// samples, to the predicted point. Catmull-Rom through the
    /// control points, subdivided to ~1 pt, so the tip the teacher
    /// sees is a smooth curve at final quality — never a straight
    /// quad to a sparse mouse sample. Excludes the start point.
    /// </summary>
    public static List<InkPoint> LiveTipSamples(
        InkPoint start, IReadOnlyList<InkPoint> remaining,
        InkPoint? predicted)
    {
        var ctrl = new List<InkPoint> { start };
        ctrl.AddRange(remaining);
        if (predicted != null) ctrl.Add(predicted);
        var samples = new List<InkPoint>();
        if (ctrl.Count < 2) return samples;
        if (ctrl.Count == 2)
        {
            AddLineSamples(samples, ctrl[0], ctrl[1]);
            return samples;
        }
        for (int i = 0; i < ctrl.Count - 1; i++)
        {
            var p0 = ctrl[Math.Max(0, i - 1)];
            var p1 = ctrl[i];
            var p2 = ctrl[i + 1];
            var p3 = ctrl[Math.Min(ctrl.Count - 1, i + 2)];
            // Sharp turn at p2: straight runs keep the corner.
            if (IsSharpCorner(p1, p2, p3))
            {
                AddLineSamples(samples, p1, p2);
                continue;
            }
            int steps = Math.Clamp(
                (int)Math.Ceiling(Dist(p1, p2) / 0.3), 1, 256);
            for (int s = 1; s <= steps; s++)
                samples.Add(CatmullRom(p0, p1, p2, p3, (double)s / steps));
        }
        return samples;
    }

    private static void AddLineSamples(
        List<InkPoint> samples, InkPoint from, InkPoint to)
    {
        int steps = Math.Clamp(
            (int)Math.Ceiling(Dist(from, to) / 0.3), 1, 256);
        for (int s = 1; s <= steps; s++)
        {
            double t = (double)s / steps;
            samples.Add(new InkPoint(
                from.X + (to.X - from.X) * t,
                from.Y + (to.Y - from.Y) * t,
                from.P + (to.P - from.P) * t));
        }
    }

    private static InkPoint CatmullRom(
        InkPoint p0, InkPoint p1, InkPoint p2, InkPoint p3, double t)
    {
        double t2 = t * t, t3 = t2 * t;
        double F(double a, double b, double c, double d) =>
            0.5 * ((2 * b) + (-a + c) * t
                   + (2 * a - 5 * b + 4 * c - d) * t2
                   + (-a + 3 * b - 3 * c + d) * t3);
        return new InkPoint(
            F(p0.X, p1.X, p2.X, p3.X),
            F(p0.Y, p1.Y, p2.Y, p3.Y),
            Math.Clamp(F(p0.P, p1.P, p2.P, p3.P), 0, 1));
    }

    /// <summary>Live input filter: blends each raw sample toward the
    /// previous kept point, stronger for small jittery moves, weaker
    /// (near-raw) for fast deliberate moves, so live ink is smooth
    /// with no perceptible lag. Pure and unit-testable.</summary>
    public static InkPoint FilterPoint(InkPoint last, InkPoint raw) =>
        FilterPoint(last, raw, 16.0);

    /// <summary>Dt-aware: dense coalesced packets must not compound
    /// the blend into lag (alpha scaled by sample interval).</summary>
    public static InkPoint FilterPoint(InkPoint last, InkPoint raw,
                                       double sampleMs)
    {
        double dx = raw.X - last.X, dy = raw.Y - last.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        // alpha near-raw from the FIRST sample (v0.5.4): heavy
        // damping shrank lift-and-write strokes (dots, nukta, short
        // flicks missed). 0.82 tiny moves -> 0.99 fast; the curve
        // sampling, not input lag, shapes the line.
        double alpha = Math.Clamp(0.82 + dist * 0.04, 0.82, 0.99);
        double k = Math.Clamp(sampleMs / 16.0, 0.15, 2.0);
        alpha = 1.0 - Math.Pow(1.0 - alpha, k);
        // Pressure blends slower than position (0.45, restored
        // v0.7.15): 0.35 lagged width behind the hand, so the
        // live edge trailed the committed edge as a fringe.
        double pAlpha = 1.0 - Math.Pow(1.0 - 0.45, k);
        return new InkPoint(last.X + dx * alpha, last.Y + dy * alpha,
                            last.P + (raw.P - last.P) * pAlpha);
    }

    /// <summary>Predicted next point for live rendering only (never
    /// stored): extrapolate the last segment a short way along its
    /// velocity so the visible tip keeps up with the hand between
    /// OS samples. Replaced by real points as they arrive; null when
    /// the hand is slow/stopped (prediction would overshoot).</summary>
    public static InkPoint? PredictPoint(IReadOnlyList<InkPoint> pts)
    {
        if (pts.Count < 2) return null;
        var a = pts[^2]; var b = pts[^1];
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 2.0) return null;
        double extend = Math.Min(len * 0.35, 8.0);
        return new InkPoint(b.X + dx / len * extend,
                            b.Y + dy / len * extend, b.P);
    }

    private static InkPoint Midpoint(InkPoint a, InkPoint b) =>
        new((a.X + b.X) / 2, (a.Y + b.Y) / 2, (a.P + b.P) / 2);

    private static InkPoint Quadratic(InkPoint p0, InkPoint p1, InkPoint p2, double t)
    {
        double u = 1 - t;
        return new InkPoint(
            u * u * p0.X + 2 * u * t * p1.X + t * t * p2.X,
            u * u * p0.Y + 2 * u * t * p1.Y + t * t * p2.Y,
            u * u * p0.P + 2 * u * t * p1.P + t * t * p2.P);
    }

    private static double Dist(InkPoint a, InkPoint b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}
