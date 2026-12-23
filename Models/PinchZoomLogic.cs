namespace AhsAnnotate.Models;

/// <summary>Pure two-finger pinch classification. Pinch = finger
/// separation changes materially; rub-erase = both fingers travel
/// together with separation roughly stable, so the two never
/// qualify at once. One finger may stay still while the other
/// moves away/toward (common pinch).</summary>
public static class PinchZoomLogic
{
    /// <summary>Separation must change at least this much (DIP)
    /// before a candidate pair may zoom. Raised from 14: a
    /// one-finger portrait pan plus a ghost/second blob easily
    /// drifted separation 14 DIP and zoomed instead of panning.</summary>
    public const double QualifyDistanceChangeDip = 20.0;
    public const double MinSeparationDip = 36.0;
    /// <summary>Relative floor too: wide-apart fingers jitter more
    /// in absolute DIP, so the change must also be a real fraction
    /// of the starting separation.</summary>
    public const double QualifyRelativeChange = 0.07;
    /// <summary>Consecutive qualifying moves required to activate:
    /// one noisy sample never zooms; activation catch-up still
    /// applies the full accumulated travel, so nothing is lost.</summary>
    public const int QualifyStreakMoves = 2;

    public static double Distance(double ax, double ay, double bx, double by)
    {
        double dx = ax - bx, dy = ay - by;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public static bool Qualifies(double startDistance, double distance,
                                 double centroidTravelDip)
    {
        if (startDistance < MinSeparationDip || distance <= 0) return false;
        double change = Math.Abs(distance - startDistance);
        // Separation change must dominate: a rub/pan moves the
        // centroid far while separation barely changes. A genuine
        // pinch moves the fingers apart/together, so the centroid
        // stays comparatively still.
        return change >= QualifyDistanceChangeDip
               && change >= startDistance * QualifyRelativeChange
               && change >= centroidTravelDip * 0.75;
    }

    /// <summary>Per-move zoom factor, clamped so one noisy sample
    /// cannot jump the page.</summary>
    public static double Factor(double lastDistance, double distance)
    {
        if (lastDistance <= 0 || distance <= 0) return 1.0;
        return Math.Clamp(distance / lastDistance, 0.82, 1.22);
    }

    /// <summary>Activation catch-up factor: the separation change
    /// accumulated while the candidate was still qualifying is real
    /// finger travel over many samples, not one noisy sample, so it
    /// is applied in full when the pinch activates instead of being
    /// discarded (the old code re-anchored at activation and the
    /// first qualifying travel of pinch did nothing). Only a sanity bound
    /// applies, far outside any qualifying travel.</summary>
    public static double ActivationFactor(double startDistance,
                                          double distance)
    {
        if (startDistance <= 0 || distance <= 0) return 1.0;
        return Math.Clamp(distance / startDistance, 0.5, 2.0);
    }

    /// <summary>
    /// One combined pinch step: the page point under the OLD
    /// centroid lands exactly under the NEW centroid at the new
    /// scale, in a single view change. The old code zoomed anchored
    /// at the new centroid and then panned by the centroid delta
    /// (two view notifications per move), which over/under-applied
    /// the pan by delta x (1 - factor): the page drifted away from
    /// the fingers whenever zoom and pan combined. Lock modes:
    /// locked = no change at all; vertical-only = scale still
    /// applies but the horizontal offset never moves (matching
    /// ZoomAt). Offset clamping stays with the caller, which owns
    /// the page/viewport geometry.
    /// </summary>
    public static (double Scale, double OffsetX, double OffsetY) Transform(
        double oldCentroidX, double oldCentroidY,
        double newCentroidX, double newCentroidY,
        double factor, double scale, double offsetX, double offsetY,
        double minScale, double maxScale,
        bool locked, bool verticalOnly)
    {
        if (locked || scale <= 0) return (scale, offsetX, offsetY);
        double newScale = Math.Clamp(scale * factor, minScale, maxScale);
        // Page point under the old centroid, re-anchored under the
        // new centroid at the new scale.
        double pageX = (oldCentroidX - offsetX) / scale;
        double pageY = (oldCentroidY - offsetY) / scale;
        double newOffsetX = verticalOnly
            ? offsetX
            : newCentroidX - pageX * newScale;
        double newOffsetY = newCentroidY - pageY * newScale;
        return (newScale, newOffsetX, newOffsetY);
    }
}
