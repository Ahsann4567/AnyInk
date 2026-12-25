namespace AhsAnnotate.Models;

/// <summary>Thumbnail touch-drag decision policy (pure, tested).
/// Exact timing: reorder arms only after a 450 ms hold with no
/// more than 8 DIP movement. A normal drag becomes direct-follow
/// scrolling after 4 DIP vertical movement and can never reorder,
/// however long it lasts. Release velocity drives inertia.</summary>
public static class ThumbnailDragPolicy
{
    public const double LongPressMs = 450;
    public const double LongPressMoveSlopDip = 8;
    public const double ScrollThresholdDip = 4;
    public const double InertiaStopPxPerSec = 24;
    public const double MaxInertiaPxPerSec = 4200;

    public enum Decision { Pending, Scroll, ReorderArmed }

    public static Decision Decide(double heldMs, double moveDip,
                                  bool scrolling)
    {
        if (scrolling) return Decision.Scroll;
        if (moveDip > LongPressMoveSlopDip) return Decision.Scroll;
        if (heldMs >= LongPressMs) return Decision.ReorderArmed;
        return Decision.Pending;
    }

    public static bool IsScrollStart(double dyDip) =>
        Math.Abs(dyDip) >= ScrollThresholdDip;

    public static double ClampVelocity(double pxPerSec) =>
        Math.Clamp(pxPerSec, -MaxInertiaPxPerSec, MaxInertiaPxPerSec);

    /// <summary>Exponential inertia decay, frame-rate independent:
    /// velocity halves roughly every 180 ms.</summary>
    public static double DecayVelocity(double pxPerSec, double dtMs) =>
        pxPerSec * Math.Pow(0.5, Math.Max(0, dtMs) / 180.0);

    public static bool InertiaAlive(double pxPerSec) =>
        Math.Abs(pxPerSec) >= InertiaStopPxPerSec;
}
