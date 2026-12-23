namespace AhsAnnotate.Models;

/// <summary>
/// Pure planning maths for incremental live ink on the screen
/// overlay (no WPF, headless-testable). The overlay used to
/// re-smooth and re-outline the WHOLE live stroke on every
/// repaint: O(n) work per sample, O(n^2) over one long stroke,
/// plus a full-element repaint each time. Now the smoothed
/// curve is generated once, segment by segment, exactly as
/// <see cref="InkSmoothing.SmoothLive"/> builds it:
///
///   SmoothLive(raw) = [raw0]
///     + SegmentSamples(raw[i-1], raw[i], raw[i+1]) for i = 1..n-2
///     + TailSamples(last segment end, raw[n-1])
///
/// Segment i depends only on raw[i-1..i+1], so once raw[i+1]
/// exists that segment can never change again when more points
/// arrive. The canvas therefore emits smoothed samples into
/// retained prefix visuals once they are a holdback arc behind
/// the tip (past the end taper, so their final width is already
/// known exactly) and redraws only the bounded tip window
/// (pending samples + tail) per display frame. The committed
/// stroke is untouched: on lift the window still stores
/// SmoothLive(all raw points) verbatim, so final ink, eraser,
/// undo, clear and screenshot behaviour are identical.
/// </summary>
public static class ScreenLiveInkLogic
{
    /// <summary>
    /// The straight tail of SmoothLive: line samples from the
    /// last generated curve point (midpoint of the last two raw
    /// samples, or raw0 for a two-point stroke) to the last raw
    /// sample, subdivided exactly like InkSmoothing's private
    /// AddLineSamples (~0.3 pt steps, 1..256). Excludes the
    /// start point, includes the end point exactly, so
    /// prefix + tail reconstructs SmoothLive point for point
    /// (guarded by LogicTests at every raw prefix length).
    /// </summary>
    public static List<InkPoint> TailSamples(InkPoint from, InkPoint to)
    {
        double dx = to.X - from.X, dy = to.Y - from.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        int steps = Math.Clamp((int)Math.Ceiling(dist / 0.3), 1, 256);
        var samples = new List<InkPoint>(steps);
        for (int s = 1; s <= steps; s++)
        {
            double t = (double)s / steps;
            samples.Add(new InkPoint(
                from.X + dx * t,
                from.Y + dy * t,
                from.P + (to.P - from.P) * t));
        }
        return samples;
    }

    /// <summary>
    /// Arc length (DIP) of smoothed samples kept in the redrawn
    /// tip behind the hand. Pressure ink: at least the end-taper
    /// length (+1 for the one-sample opaque overlap quad), so an
    /// emitted sample's HalfWidthAt can never change again as
    /// the stroke grows — emitted prefix width IS final width.
    /// Highlighter has no taper (constant width); a shorter
    /// holdback still keeps the tip window bounded while its
    /// larger batch (below) keeps translucent butt joints rare.
    /// </summary>
    public static double HoldbackArc(double width, InkProfile profile,
                                     bool pressureSensitive) =>
        pressureSensitive
            ? Math.Max(InkGeometry.TaperLength(width, profile) + 1, 10.0)
            : 12.0;

    /// <summary>
    /// Smallest emitted prefix chunk (arc DIP) worth a retained
    /// visual: batching avoids a visual + joint every sample.
    /// Highlighter chunks are longer because its translucent
    /// chunks must abut with no overlap (overlap would
    /// double-darken), so joints are kept few and far apart.
    /// </summary>
    public static double MinBatchArc(bool isHighlighter) =>
        isHighlighter ? 48.0 : 12.0;

    /// <summary>
    /// How many pending smoothed samples may be emitted into the
    /// retained prefix now. <paramref name="cumArcFromAnchor"/>
    /// is each pending sample's arc distance from the last
    /// emitted sample (the anchor), ascending;
    /// <paramref name="arcFromAnchorToTip"/> is the arc from the
    /// anchor through all pending samples and the tail to the
    /// current tip. A sample may emit only while it stays at
    /// least <paramref name="holdbackArc"/> behind the tip.
    /// Emission is batched: nothing emits until the emittable
    /// arc reaches <paramref name="minBatchArc"/>, unless the
    /// pending count hits <paramref name="maxPending"/> (slow,
    /// dense writing must not grow the tip window without
    /// bound). Returns 0..pending count; the caller keeps the
    /// rest in the tip.
    /// </summary>
    public static int EmitCount(IReadOnlyList<double> cumArcFromAnchor,
                                double arcFromAnchorToTip,
                                double holdbackArc,
                                double minBatchArc,
                                int maxPending)
    {
        double limit = arcFromAnchorToTip - holdbackArc;
        int emit = 0;
        while (emit < cumArcFromAnchor.Count &&
               cumArcFromAnchor[emit] <= limit)
            emit++;
        if (emit == 0) return 0;
        if (cumArcFromAnchor[emit - 1] < minBatchArc &&
            cumArcFromAnchor.Count < maxPending)
            return 0;
        return emit;
    }

    /// <summary>
    /// Semicircle end-cap outline points from the left section
    /// point to the right section point, bulging through
    /// centre + outward * radius — the same cap RibbonOutline
    /// puts on committed ink (8 arc steps), as a standalone
    /// polygon that abuts the ribbon's butt edge exactly.
    /// Abutting (not a full ellipse) matters for the translucent
    /// highlighter: an ellipse cap would overlap the ribbon
    /// interior and double-darken a semicircle at each end.
    /// First point is exactly <paramref name="left"/>, last is
    /// exactly <paramref name="right"/>; every point is
    /// <paramref name="radius"/> from the centre.
    /// </summary>
    public static List<(double X, double Y)> CapArcPoints(
        double centreX, double centreY,
        (double X, double Y) left, (double X, double Y) right,
        double outwardX, double outwardY, double radius)
    {
        var points = new List<(double, double)> { left };
        if (radius <= 0) { points.Add(right); return points; }
        double a0 = Math.Atan2(left.Y - centreY, left.X - centreX);
        double outward = Math.Atan2(outwardY, outwardX);
        double sweep = Math.PI;
        double mid = a0 + sweep / 2;
        double diff = Math.Atan2(Math.Sin(mid - outward),
                                 Math.Cos(mid - outward));
        if (Math.Abs(diff) > Math.PI / 2) sweep = -Math.PI;
        const int steps = 8;
        for (int s = 1; s < steps; s++)
        {
            double a = a0 + sweep * s / steps;
            points.Add((centreX + Math.Cos(a) * radius,
                        centreY + Math.Sin(a) * radius));
        }
        points.Add(right);
        return points;
    }
}
