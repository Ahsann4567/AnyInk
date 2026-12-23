namespace AhsAnnotate.Models;

/// <summary>
/// Lightweight ink core (phase 3, Note RawTouchEngine idea in our
/// own code): the live-stroke curve maths — midpoint-quadratic
/// segment sampling and Catmull-Rom tip sampling — written into a
/// caller-owned reusable buffer of value-type samples. The old
/// path allocated a fresh List (plus a control-point list for the
/// tip) for every segment of every frame; on a weak PC those
/// allocations and the GC pauses they cause are felt as ink/eraser
/// micro-lag. This core allocates nothing per sample once the
/// buffer is warm.
///
/// Honest naming: this is an optimized managed core, NOT a native
/// C++ DLL. This build environment has no Windows C++ cross
/// compiler, so a native DLL cannot be produced or verified here;
/// claiming one would be false. The maths is bit-for-bit the same
/// curve as <see cref="InkSmoothing"/> (same subdivision, same
/// sharp-corner rule), so live ink shape is unchanged — only the
/// allocation profile changes. A future native port can implement
/// this exact buffer contract behind the same call sites.
/// </summary>
public readonly struct InkSample
{
    public readonly double X, Y, P;
    public InkSample(double x, double y, double p) { X = x; Y = y; P = p; }
    public InkPoint ToPoint() => new(X, Y, P);
}

/// <summary>Reusable grow-only sample buffer. One per canvas;
/// <see cref="Reset"/> per frame/segment batch, never shrinks.</summary>
public sealed class InkSampleBuffer
{
    private InkSample[] _items = new InkSample[512];
    public int Count { get; private set; }
    public ReadOnlySpan<InkSample> Span => _items.AsSpan(0, Count);
    public InkSample this[int i] => _items[i];

    public void Reset() => Count = 0;

    public void Add(double x, double y, double p)
    {
        if (Count == _items.Length)
            Array.Resize(ref _items, _items.Length * 2);
        _items[Count++] = new InkSample(x, y, p);
    }
}

public static class InkCore
{
    /// <summary>Buffer version of
    /// <see cref="InkSmoothing.SegmentSamples"/>: identical curve,
    /// samples appended to <paramref name="buffer"/>.</summary>
    public static void WriteSegmentSamples(
        InkPoint a, InkPoint b, InkPoint c, bool isFirst,
        InkSampleBuffer buffer)
    {
        double p0x = isFirst ? a.X : (a.X + b.X) / 2;
        double p0y = isFirst ? a.Y : (a.Y + b.Y) / 2;
        double p0p = isFirst ? a.P : (a.P + b.P) / 2;
        double p2x = (b.X + c.X) / 2, p2y = (b.Y + c.Y) / 2;
        double p2p = (b.P + c.P) / 2;
        if (InkSmoothing.IsSharpCorner(a, b, c))
        {
            WriteLineSamples(buffer, p0x, p0y, p0p, b.X, b.Y, b.P);
            WriteLineSamples(buffer, b.X, b.Y, b.P, p2x, p2y, p2p);
            return;
        }
        double approxLen = Dist(p0x, p0y, b.X, b.Y) +
                           Dist(b.X, b.Y, p2x, p2y);
        int steps = Math.Clamp((int)Math.Ceiling(approxLen / 0.3), 2, 256);
        for (int s = 1; s <= steps; s++)
        {
            double t = (double)s / steps, u = 1 - t;
            buffer.Add(
                u * u * p0x + 2 * u * t * b.X + t * t * p2x,
                u * u * p0y + 2 * u * t * b.Y + t * t * p2y,
                u * u * p0p + 2 * u * t * b.P + t * t * p2p);
        }
    }

    /// <summary>Buffer version of
    /// <see cref="InkSmoothing.LiveTipSamples"/>: identical curve,
    /// no control-point list allocation. Control points are read
    /// by index: start, remaining..., predicted?.</summary>
    public static void WriteLiveTipSamples(
        InkPoint start, IReadOnlyList<InkPoint> remaining,
        InkPoint? predicted, InkSampleBuffer buffer)
    {
        int ctrlCount = 1 + remaining.Count + (predicted != null ? 1 : 0);
        if (ctrlCount < 2) return;
        InkPoint Ctrl(int i) =>
            i == 0 ? start :
            i <= remaining.Count ? remaining[i - 1] : predicted!;
        if (ctrlCount == 2)
        {
            var to = Ctrl(1);
            WriteLineSamples(buffer, start.X, start.Y, start.P,
                             to.X, to.Y, to.P);
            return;
        }
        for (int i = 0; i < ctrlCount - 1; i++)
        {
            var p0 = Ctrl(Math.Max(0, i - 1));
            var p1 = Ctrl(i);
            var p2 = Ctrl(i + 1);
            var p3 = Ctrl(Math.Min(ctrlCount - 1, i + 2));
            if (InkSmoothing.IsSharpCorner(p1, p2, p3))
            {
                WriteLineSamples(buffer, p1.X, p1.Y, p1.P,
                                 p2.X, p2.Y, p2.P);
                continue;
            }
            int steps = Math.Clamp(
                (int)Math.Ceiling(Dist(p1.X, p1.Y, p2.X, p2.Y) / 0.3),
                1, 256);
            for (int s = 1; s <= steps; s++)
            {
                double t = (double)s / steps;
                buffer.Add(
                    Catmull(p0.X, p1.X, p2.X, p3.X, t),
                    Catmull(p0.Y, p1.Y, p2.Y, p3.Y, t),
                    Math.Clamp(Catmull(p0.P, p1.P, p2.P, p3.P, t), 0, 1));
            }
        }
    }

    private static void WriteLineSamples(
        InkSampleBuffer buffer,
        double fx, double fy, double fp,
        double tx, double ty, double tp)
    {
        int steps = Math.Clamp(
            (int)Math.Ceiling(Dist(fx, fy, tx, ty) / 0.3), 1, 256);
        for (int s = 1; s <= steps; s++)
        {
            double t = (double)s / steps;
            buffer.Add(fx + (tx - fx) * t,
                       fy + (ty - fy) * t,
                       fp + (tp - fp) * t);
        }
    }

    private static double Catmull(
        double a, double b, double c, double d, double t)
    {
        double t2 = t * t, t3 = t2 * t;
        return 0.5 * ((2 * b) + (-a + c) * t
                      + (2 * a - 5 * b + 4 * c - d) * t2
                      + (-a + 3 * b - 3 * c + d) * t3);
    }

    private static double Dist(double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
