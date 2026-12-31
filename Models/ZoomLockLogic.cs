namespace AhsAnnotate.Models;

/// <summary>
/// Fullscreen pinch zoom + zoom lock (post-v1.0.16 point 3).
/// Two fingers spread/pinch zoom freely (also in Pen tool, as
/// long as no pen/finger stroke is established); the middle
/// dock zoom button locks the zoom when the teacher is
/// satisfied. ONLY zoom locks: pan still works (two-finger
/// drag while locked, since a single finger writes), every
/// tool keeps working, annotation stays in page coordinates —
/// zoom+pan change the view only, never the ink.
/// Pure/WPF-free for LogicTests; lives in AnyInk.Touch.dll.
/// </summary>
public enum ZoomLockState { Free, Locked }

public static class ZoomLockLogic
{
    public static ZoomLockState Toggle(ZoomLockState state) =>
        state == ZoomLockState.Free
            ? ZoomLockState.Locked
            : ZoomLockState.Free;

    /// <summary>May a two-finger pair pinch-zoom now? Never
    /// while zoom is locked, a real pen is down, a palm erase
    /// is live, the page is swapping, or an established stroke
    /// is being written (pen active = no pinch). A provisional
    /// finger stroke may be cancelled by the pair instead.</summary>
    public static bool CanPinch(
        ZoomLockState state, bool penDown, bool palmActive,
        bool pageSwapPending, bool establishedStroke,
        ToolKind tool) =>
        state == ZoomLockState.Free
        && !penDown && !palmActive && !pageSwapPending
        && !establishedStroke;
        // Hand zoom is a view gesture, not a tool: two fingers
        // apart/together zoom in every tool (fullscreen and
        // normal, portrait and landscape). Sticky geometry is
        // guarded by the caller, real pen/palm above.

    /// <summary>Locked zoom: two fingers drag = pan only. No
    /// zoom change, no stroke, no eraser from the pair.</summary>
    public static bool LockedPairPans(
        ZoomLockState state, bool penDown, bool palmActive) =>
        state == ZoomLockState.Locked && !penDown && !palmActive;

    /// <summary>Scale after a pinch step: locked = unchanged,
    /// exactly, whatever factor the fingers asked for.</summary>
    public static double ApplyScale(
        ZoomLockState state, double scale, double factor,
        double minScale, double maxScale) =>
        state == ZoomLockState.Locked
            ? scale
            : Math.Clamp(scale * factor, minScale, maxScale);

    /// <summary>Eraser radius in PAGE units from a screen-DIP
    /// radius: hit-testing must not grow/shrink with zoom, so
    /// the same wipe erases the same ink at any zoom+pan.</summary>
    public static double PageRadius(double screenDip, double viewScale) =>
        viewScale > 0 ? screenDip / viewScale : screenDip;

    /// <summary>Dock icon: hand-zoom, never a plus/magnifier
    /// click-zoom. Locked shows the padlock variant.</summary>
    public static string IconKey(ZoomLockState state) =>
        state == ZoomLockState.Locked
            ? "HandZoomLocked" : "HandZoom";

    /// <summary>One locked-pair step: scale EXACTLY unchanged,
    /// offset moves by the centroid delta only (pan). The
    /// canvas clamps the offset; scale never moves, whatever
    /// separation change the fingers asked for.</summary>
    public static (double Scale, double OffsetX, double OffsetY)
        LockedPairStep(double scale, double offsetX, double offsetY,
                       double centroidDx, double centroidDy) =>
        (scale, offsetX + centroidDx, offsetY + centroidDy);

    public static string IndicatorText(ZoomLockState state,
                                       int zoomPercent) =>
        state == ZoomLockState.Locked
            ? $"Zoom locked {zoomPercent}% — two fingers pan, tap to unlock"
            : $"Hand zoom {zoomPercent}% — two fingers apart/together, tap to lock zoom";
}

/// <summary>
/// One physical tap on the zoom-lock button = exactly one
/// toggle (Post16Fix7, board report "lock option not
/// working"). The button used to rely on the promoted-mouse
/// Click carrier: on this board a finger arrives as
/// stylusDown pen=False, and that carrier either never
/// arrives (promotion suppressed by a handled press) or
/// arrives twice from sequential flavours after the press
/// gate reset on lift — toggling twice back to Free, so the
/// lock looked dead and pinch kept zooming. The button now
/// press-applies on the FIRST genuine flavour; this gate
/// absorbs any second genuine press inside the alias window
/// (sequential touch/stylus/mouse twin of the same tap, or a
/// second finger landing on the button). A deliberate
/// unlock tap after seeing the padlock is far outside the
/// window and always counts. Pure/WPF-free for LogicTests.
/// </summary>
public sealed class ZoomLockTapGate
{
    /// <summary>Same-tap flavour twins land within this of
    /// the first press; a deliberate re-tap does not.</summary>
    public const double AliasWindowMs = 220.0;

    private double _lastToggleMs = double.MinValue;

    /// <summary>True = this press toggles. False = alias twin
    /// of the tap that just toggled; ignore it whole.</summary>
    public bool TryToggle(double nowMs)
    {
        if (nowMs - _lastToggleMs < AliasWindowMs)
            return false;
        _lastToggleMs = nowMs;
        return true;
    }
}
