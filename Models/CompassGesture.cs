namespace AhsAnnotate.Models;

/// <summary>What releasing the mouse does at the end of a compass press.</summary>
public enum CompassReleaseAction
{
    /// <summary>A plain click placed the centre; compass stays armed and
    /// the next press-drag sweeps the arc (precise two-step placement).</summary>
    ArmForSweep,

    /// <summary>Draw the circle/arc ink. The compass itself stays
    /// selected and re-arms for the next use.</summary>
    CompleteInk,

    /// <summary>Nothing drawn, but the compass still stays selected
    /// until explicitly unselected or another tool/shape is chosen.</summary>
    NoInkStaySelected
}

/// <summary>
/// Pure compass gesture maths (no WPF), so the sticky flow AhsAn asked
/// for is unit-testable: press/drag/release draws the circle/arc and
/// the compass remains selected for repeated use. A plain click on
/// the centre arms the classic two-step sweep.
/// </summary>
public static class CompassGesture
{
    /// <summary>Below this radius (page points) there is no circle to draw.</summary>
    public const double MinRadiusPt = 4;

    /// <summary>A press that moved less than this (screen DIP) is a click,
    /// not a drag.</summary>
    public const double ClickSlopDip = 8;

    /// <summary>Once the sweep passes this angle the radius locks, so the
    /// hand wobbling in/out while going around cannot change the circle.</summary>
    public const double RadiusLockSweepRad = 0.61; // ~35 degrees: forgiving

    /// <summary>
    /// Decides a mouse release. <paramref name="sweepPress"/> is the
    /// second press of the two-step flow (centre already armed); it
    /// always completes. A centre press completes only when it was a
    /// real drag with a usable radius; a plain click arms the sweep.
    /// </summary>
    public static CompassReleaseAction DecideRelease(
        bool sweepPress, double radiusPt, double dragScreenDip)
    {
        if (sweepPress)
            return radiusPt >= MinRadiusPt
                ? CompassReleaseAction.CompleteInk
                : CompassReleaseAction.NoInkStaySelected;
        if (radiusPt < MinRadiusPt || dragScreenDip < ClickSlopDip)
            return CompassReleaseAction.ArmForSweep;
        return CompassReleaseAction.CompleteInk;
    }

    /// <summary>
    /// Radius while dragging from the centre (Note-style handy):
    /// the circle simply grows/shrinks with the finger distance for
    /// the whole drag — no lock, no fiddling. Light low-pass so
    /// board wobble does not make the circle jump, fast enough to
    /// feel glued to the finger.
    /// </summary>
    public static (double RadiusPt, bool Locked) RadiusAfterMove(
        double currentRadiusPt, double cursorDistancePt, double sweepRad, bool locked)
    {
        double radius = currentRadiusPt <= 0
            ? cursorDistancePt
            : currentRadiusPt + (cursorDistancePt - currentRadiusPt) * 0.65;
        return (radius, false);
    }

    /// <summary>Sweep snapped for drawing: near a full turn becomes
    /// exactly a full circle; a tiny sweep also means full circle
    /// (press, drag out, release = circle, the handy classroom move).</summary>
    public static double SnapSweep(double sweepRad) => SnapSweep(sweepRad, arcMode: false);

    /// <summary>
    /// Sweep to draw. One-gesture compass (press centre, drag out,
    /// release): a FULL circle unless the hand clearly swept around
    /// (50°+), then that arc. Two-step sweep press: the swept arc,
    /// snapping to full near a complete turn.
    /// </summary>
    public static double SnapSweep(double sweepRad, bool arcMode)
    {
        double abs = Math.Abs(sweepRad);
        double full = sweepRad < 0 ? -2 * Math.PI : 2 * Math.PI;
        if (!arcMode && abs < 0.9) return full;      // drag out = circle
        if (abs < 0.17 || abs > 2 * Math.PI - 0.21) return full;
        return sweepRad;
    }
}
