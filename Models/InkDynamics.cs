namespace AhsAnnotate.Models;

/// <summary>
/// Real-pen dynamics baked into stored pressure at capture time (pure,
/// headless-testable): a fast stroke thins like a brush/fountain pen
/// lifting through the move, a slow deliberate stroke lays full ink.
/// This gives finger/mouse ink (constant reported pressure) the same
/// living width as stylus ink, and adds velocity taper on top of real
/// stylus pressure. The result is stored in InkPoint.P, so screen,
/// autosave, project file and export all show identical dynamics.
/// </summary>
public static class InkDynamics
{
    /// <summary>
    /// Effective pressure for one sample. <paramref name="speedPtPerMs"/>
    /// is pen speed in page points per millisecond (a fast board swipe
    /// is ~2-4, careful writing ~0.2-0.8). Brush thins the most,
    /// fountain/pencil gently; non-pressure ink is untouched by caller.
    /// </summary>
    public static double EffectivePressure(double pressure,
                                           double speedPtPerMs,
                                           InkProfile profile)
    {
        double p = Math.Clamp(pressure, 0.05, 1);
        double speed = Math.Max(0, speedPtPerMs);
        // Chinese-brush velocity curve (Note 3 video, v0.5.4): slow /
        // downward strokes lay full thick ink, fast flicks thin
        // strongly to a hairline, continuously (reciprocal curve, no
        // kink): brush speed 0.2->~1.0, 1->0.72, 2->0.53, 3->0.42.
        double factor = profile == InkProfile.Brush
            ? Math.Clamp(1.12 / (1 + speed * 0.55), 0.30, 1.12)
            : Math.Clamp(1.05 / (1 + speed * 0.28), 0.60, 1.05);
        return Math.Clamp(p * factor, 0.05, 1);
    }

    /// <summary>
    /// Finger contact-size pressure: a fingertip reports ~30-45 DIP,
    /// pressing harder spreads the contact; a passive/silicone stylus
    /// reports small. Boards that report no size get a neutral 0.5.
    /// </summary>
    public static double FingerPressure(double contactSizeDip)
    {
        // Floor at the mouse/pen neutral 0.5 (v0.7.3): a small
        // contact (passive stylus, light fingertip, board that
        // under-reports size) must lay the same ink as the pen at
        // the same thickness setting, never faint/thin. Pressing
        // harder (bigger contact) still swells up to 0.9.
        if (contactSizeDip <= 0) return 0.5;
        return Math.Clamp(0.42 + contactSizeDip / 120.0, 0.5, 0.9);
    }

    /// <summary>
    /// Subdivides a fast finger move into evenly spaced samples no
    /// farther than <paramref name="maxStepPt"/> apart (touch reports
    /// far fewer points than a stylus; without this, fast finger ink
    /// facets into straight chords). Endpoints: returns the interior
    /// points plus the final point, pressures interpolated.
    /// </summary>
    public static List<InkPoint> Subdivide(InkPoint from, InkPoint to,
                                           double maxStepPt)
    {
        var result = new List<InkPoint>();
        double dx = to.X - from.X, dy = to.Y - from.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        int steps = maxStepPt > 0
            ? Math.Clamp((int)Math.Ceiling(dist / maxStepPt), 1, 64)
            : 1;
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            result.Add(new InkPoint(from.X + dx * t, from.Y + dy * t,
                                    from.P + (to.P - from.P) * t));
        }
        return result;
    }
}

/// <summary>What one touch contact should do on the page canvas.</summary>
public enum FingerAction
{
    /// <summary>Track only: resting palm while the stylus writes, or a
    /// palm-rub candidate forming. Never ink, never pan.</summary>
    TrackOnly,
    /// <summary>Write/erase with the selected ink tool (pen,
    /// highlighter, eraser): one finger is a pen.</summary>
    Ink,
    /// <summary>Pointer tool: pan / swipe slides.</summary>
    Pan,
    /// <summary>Select/lasso shape editing with one finger.</summary>
    Edit,
    /// <summary>Laser pointer: fading trail, never pan/ink.</summary>
    Laser
}

/// <summary>
/// One-finger rule (v0.4.0, pure): the selected tool decides what a
/// finger does — pen/highlighter/eraser write, Pointer pans/swipes,
/// Select/Lasso edit. A resting hand while the stylus is actively
/// writing is always TrackOnly (no stray ink, no pan, no erase), and
/// 2 contacts are inert; 3+ belong to the palm duster.
/// </summary>
public static class FingerLogic
{
    public static FingerAction Decide(ToolKind tool, int contactCount,
                                      bool stylusWriting,
                                      bool pageSwapPending)
    {
        if (stylusWriting) return FingerAction.TrackOnly;
        if (contactCount != 1) return FingerAction.TrackOnly;
        return tool switch
        {
            ToolKind.Pen or ToolKind.Highlighter or ToolKind.Eraser or ToolKind.Stamp
                => pageSwapPending ? FingerAction.TrackOnly
                                   : FingerAction.Ink,
            ToolKind.Pointer => FingerAction.Pan,
            ToolKind.Select or ToolKind.Lasso
                => pageSwapPending ? FingerAction.Pan : FingerAction.Edit,
            ToolKind.Laser => FingerAction.Laser,
            // Shapes keep finger pan (drag-box shapes need a
            // precise start; the stylus/mouse draws them).
            _ => FingerAction.Pan
        };
    }
}
