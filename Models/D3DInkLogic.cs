namespace AhsAnnotate.Models;

/// <summary>
/// Own D3D ink surface policy + geometry (2026-12-27, AhsAn's
/// order: build the D3D surface so wet ink is a separate ink
/// layer, not UI-thread recording). Pure logic, no WPF/native:
/// LogicTests cover every decision here.
///
/// Path decision, one path on every PC (item 1): the D3D
/// surface is a presentation/recording layer for the SAME wet
/// segments, never a quality tier. It runs only when the
/// teacher turned it on in Settings (default Off until a board
/// A/B verdict: this build cannot be GPU-verified on the Linux
/// dev machine, so the proven WPF path stays the default),
/// the WPF render tier is hardware (Tier 1+; Tier 0 software
/// rendering would make a D3D surface pointless and risky on
/// a 128MB iGPU with no acceleration), no device failure has
/// been seen this session, and the stroke is the single-writer
/// page path (multitouch two writers and the screen overlay
/// keep the retained-visual path, which already segments).
/// Any failure flips the session to the WPF path permanently:
/// ink is never lost, the live stroke replays as WPF visuals.
///
/// Geometry: the D3D layer draws the identical ribbon the WPF
/// path fills — same simplified edge chains (InkGeometry.
/// OpenChains), same quadratic-Bezier edge smoothing flattened
/// to triangles, same round caps. Segments are opaque; the
/// highlighter group opacity is applied once by the presenting
/// visual, exactly like the WPF wet group, so joints cannot
/// double-darken or dash.
/// </summary>
public static class D3DInkLogic
{
    public enum InkSurfaceMode { Wpf, D3D }

    /// <summary>Why the surface is / is not in use; logged in
    /// diagnostics as the d3d line reason.</summary>
    public enum FallbackReason
    {
        None,
        DisabledInSettings,
        SoftwareRenderTier,
        DeviceFailed,
        MultiTouchWriters,
        ScreenOverlay,
    }

    public static (InkSurfaceMode Mode, FallbackReason Reason)
        Decide(bool enabledInSettings, int renderTier,
               bool deviceFailed, bool multiTouchActive,
               bool screenOverlay = false)
    {
        if (!enabledInSettings)
            return (InkSurfaceMode.Wpf,
                    FallbackReason.DisabledInSettings);
        if (deviceFailed)
            return (InkSurfaceMode.Wpf,
                    FallbackReason.DeviceFailed);
        if (renderTier <= 0)
            return (InkSurfaceMode.Wpf,
                    FallbackReason.SoftwareRenderTier);
        if (screenOverlay)
            return (InkSurfaceMode.Wpf,
                    FallbackReason.ScreenOverlay);
        if (multiTouchActive)
            return (InkSurfaceMode.Wpf,
                    FallbackReason.MultiTouchWriters);
        return (InkSurfaceMode.D3D, FallbackReason.None);
    }

    /// <summary>Hard pixel budget for one D3D ink surface, the
    /// same number on every PC (one-path): a 4K board at 300%
    /// DPI is 3840x2160 physical = 8.3Mpx, so the cap sits just
    /// above it; larger/zoomed surfaces scale down instead of
    /// allocating unbounded GPU memory on a 128MB iGPU. Two
    /// surfaces (segments + tip) at the cap in A8R8G8B8 is
    /// ~64MB worst case, inside the shared-memory budget;
    /// typical board surfaces are far smaller.</summary>
    public const long MaxSurfacePixels = 8_388_608;

    /// <summary>Surface pixel size for a DIP area at a DPI
    /// scale, capped to MaxSurfacePixels by uniform scale-down.
    /// Returns the effective DIP-to-pixel scale actually used
    /// (vertex coordinates multiply by it). Never zero.</summary>
    public static (int PixelWidth, int PixelHeight,
                   double EffectiveScale)
        SurfaceSize(double dipWidth, double dipHeight,
                    double dpiScale)
    {
        double scale = dpiScale > 0.1 ? dpiScale : 1.0;
        double w = Math.Max(1, dipWidth) * scale;
        double h = Math.Max(1, dipHeight) * scale;
        double pixels = w * h;
        if (pixels > MaxSurfacePixels)
        {
            double shrink = Math.Sqrt(MaxSurfacePixels / pixels);
            w *= shrink;
            h *= shrink;
            scale *= shrink;
        }
        return (Math.Max(1, (int)Math.Round(w)),
                Math.Max(1, (int)Math.Round(h)), scale);
    }

    /// <summary>Above this many pixels MSAA is dropped
    /// entirely (audit fix): the MSAA render target costs
    /// level x the texture bytes again, and at board sizes
    /// (1080p+) that dwarfed the surface budget the pixel
    /// cap was supposed to enforce. Edge AA at that size
    /// comes from the geometry density; small surfaces keep
    /// full MSAA.</summary>
    public const long MsaaMaxPixels = 2_000_000; // ~2 Mpx

    /// <summary>Total GPU byte cap for both surfaces
    /// (segments + tip, texture + MSAA target each).</summary>
    public const long MaxTotalSurfaceBytes = 64L * 1024 * 1024;

    /// <summary>Bytes for <paramref name="surfaces"/>
    /// surfaces of w x h A8R8G8B8, MSAA target included.</summary>
    public static long SurfaceBytes(
        int pixelWidth, int pixelHeight, int msaaLevel,
        int surfaces = 2)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0 || surfaces <= 0)
            return 0;
        long pixels = (long)pixelWidth * pixelHeight;
        long perSurface = pixels * 4
                          * (1 + Math.Max(0, msaaLevel));
        return perSurface * surfaces;
    }

    /// <summary>MSAA level actually used for a surface of
    /// this size: the probed level (4/2/0), dropped above
    /// <see cref="MsaaMaxPixels"/> and stepped down until
    /// the total byte cap holds.</summary>
    public static int MsaaLevelFor(
        int pixelWidth, int pixelHeight, int probedLevel)
    {
        long pixels = (long)Math.Max(0, pixelWidth)
                      * Math.Max(0, pixelHeight);
        int level = probedLevel >= 4 ? 4
            : probedLevel >= 2 ? 2 : 0;
        if (pixels > MsaaMaxPixels) return 0;
        while (level > 0
               && SurfaceBytes(pixelWidth, pixelHeight, level)
                  > MaxTotalSurfaceBytes)
            level = level == 4 ? 2 : 0;
        return level;
    }

    /// <summary>Queue bound for segment jobs waiting on the ink
    /// thread. Segments are never dropped; past this bound the
    /// surface reports failure and the stroke falls back to WPF
    /// visuals (replayed from the retained points), so a wedged
    /// GPU can never eat ink or grow memory without bound.</summary>
    public const int MaxQueuedSegments = 512;

    /// <summary>Flatten one quadratic Bezier (start, control,
    /// end) into polyline points excluding the start, including
    /// the end. Subdivisions scale with chord length so long
    /// edges stay smooth and short ones stay cheap; the result
    /// is the same curve WPF fills, as triangles.</summary>
    public static void FlattenQuadratic(
        (double X, double Y) start, (double X, double Y) control,
        (double X, double Y) end, List<(double X, double Y)> into)
    {
        double chord = Math.Sqrt(
            Math.Pow(end.X - start.X, 2) +
            Math.Pow(end.Y - start.Y, 2));
        int steps = (int)Math.Clamp(Math.Ceiling(chord / 2.0), 2, 16);
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            double u = 1 - t;
            into.Add((
                u * u * start.X + 2 * u * t * control.X +
                    t * t * end.X,
                u * u * start.Y + 2 * u * t * control.Y +
                    t * t * end.Y));
        }
    }

    /// <summary>One edge chain as the smooth curve WPF draws:
    /// quadratic Beziers through edge midpoints with the chain
    /// vertices as control points (SmoothOpenRibbonGeometry),
    /// flattened. Endpoints are exact.</summary>
    public static List<(double X, double Y)> FlattenEdgeChain(
        IReadOnlyList<(double X, double Y)> chain)
    {
        var pts = new List<(double X, double Y)>();
        if (chain.Count == 0) return pts;
        pts.Add(chain[0]);
        if (chain.Count == 1) return pts;
        var cur = chain[0];
        for (int i = 1; i < chain.Count - 1; i++)
        {
            var mid = ((chain[i].X + chain[i + 1].X) / 2,
                       (chain[i].Y + chain[i + 1].Y) / 2);
            FlattenQuadratic(cur, chain[i], mid, pts);
            cur = mid;
        }
        // Final vertex exact (WPF curves to left[^1] twice).
        FlattenQuadratic(cur, chain[^1], chain[^1], pts);
        return pts;
    }

    /// <summary>Resample a polyline to exactly count points by
    /// arc length (endpoints exact), so the two ribbon edges
    /// pair up into a triangle strip.</summary>
    public static List<(double X, double Y)> Resample(
        IReadOnlyList<(double X, double Y)> pts, int count)
    {
        var outPts = new List<(double X, double Y)>(count);
        if (pts.Count == 0 || count <= 0) return outPts;
        if (count == 1 || pts.Count == 1)
        {
            for (int i = 0; i < count; i++) outPts.Add(pts[0]);
            return outPts;
        }
        var cum = new double[pts.Count];
        for (int i = 1; i < pts.Count; i++)
            cum[i] = cum[i - 1] + Math.Sqrt(
                Math.Pow(pts[i].X - pts[i - 1].X, 2) +
                Math.Pow(pts[i].Y - pts[i - 1].Y, 2));
        double total = cum[^1];
        int seg = 1;
        for (int i = 0; i < count; i++)
        {
            double target = total * i / (count - 1);
            while (seg < pts.Count - 1 && cum[seg] < target) seg++;
            double segLen = cum[seg] - cum[seg - 1];
            double t = segLen < 1e-12
                ? 0 : (target - cum[seg - 1]) / segLen;
            outPts.Add((
                pts[seg - 1].X +
                    (pts[seg].X - pts[seg - 1].X) * t,
                pts[seg - 1].Y +
                    (pts[seg].Y - pts[seg - 1].Y) * t));
        }
        outPts[0] = pts[0];
        outPts[^1] = pts[^1];
        return outPts;
    }

    /// <summary>Triangle-strip vertices for one wet ribbon
    /// segment: alternating left/right edge points of the same
    /// smoothed chains WPF fills. Empty when degenerate.</summary>
    public static List<(double X, double Y)> RibbonStrip(
        IReadOnlyList<(double X, double Y)> lefts,
        IReadOnlyList<(double X, double Y)> rights)
    {
        var strip = new List<(double X, double Y)>();
        if (lefts.Count < 2 || rights.Count < 2) return strip;
        var (left, right) = InkGeometry.OpenChains(lefts, rights);
        if (left.Count < 2 || right.Count < 2) return strip;
        var flatLeft = FlattenEdgeChain(left);
        var flatRight = FlattenEdgeChain(right);
        int count = Math.Max(flatLeft.Count, flatRight.Count);
        var l = Resample(flatLeft, count);
        var r = Resample(flatRight, count);
        for (int i = 0; i < count; i++)
        {
            strip.Add(l[i]);
            strip.Add(r[i]);
        }
        return strip;
    }

    /// <summary>Triangle-fan vertices for a round cap/dot:
    /// centre first, then the rim. Segment count scales with
    /// radius so small dots stay cheap and wide highlighter
    /// caps stay round.</summary>
    public static List<(double X, double Y)> CapFan(
        double cx, double cy, double radius)
    {
        var fan = new List<(double X, double Y)>();
        if (radius <= 0) return fan;
        int rim = (int)Math.Clamp(
            Math.Ceiling(radius * 2), 12, 48);
        fan.Add((cx, cy));
        for (int i = 0; i <= rim; i++)
        {
            double a = 2 * Math.PI * i / rim;
            fan.Add((cx + radius * Math.Cos(a),
                     cy + radius * Math.Sin(a)));
        }
        return fan;
    }

    /// <summary>Clamp a dirty rectangle (DIP) to the surface
    /// DIP bounds for D3DImage.AddDirtyRect; empty when the
    /// segment lies wholly outside (ink under the toolbar clip
    /// or off-page still records, it just presents nothing).</summary>
    public static (int X, int Y, int Width, int Height)
        ClampDirty(double x, double y, double width,
                   double height, double surfaceDipWidth,
                   double surfaceDipHeight)
    {
        int x0 = (int)Math.Clamp(Math.Floor(x), 0,
                                 Math.Max(0, surfaceDipWidth));
        int y0 = (int)Math.Clamp(Math.Floor(y), 0,
                                 Math.Max(0, surfaceDipHeight));
        int x1 = (int)Math.Clamp(Math.Ceiling(x + width), 0,
                                 Math.Max(0, surfaceDipWidth));
        int y1 = (int)Math.Clamp(Math.Ceiling(y + height), 0,
                                 Math.Max(0, surfaceDipHeight));
        return (x0, y0, Math.Max(0, x1 - x0),
                Math.Max(0, y1 - y0));
    }
}
