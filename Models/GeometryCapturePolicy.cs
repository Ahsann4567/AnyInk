namespace AhsAnnotate.Models;

/// <summary>
/// Capture/owner hygiene for the measurement instruments
/// (compass/divider first), verified against the board trap
/// report 2026-12-24: on a low-end PC a missed lift left mouse/
/// touch capture on the canvas, so later toolbar/tab taps were
/// routed to the canvas and the instrument looked impossible to
/// deselect. Pure decisions only; PageCanvas wires them to WPF
/// capture, MainWindow to popup shadows. A separate DLL would
/// not change any of this state, so the boundary lives here.
/// </summary>
public static class GeometryCapturePolicy
{
    /// <summary>Same-press duplicate flavours (touch + finger-as-
    /// stylus + promoted mouse) land within this window at almost
    /// the same point. An owner from such a press is NOT stale:
    /// clearing it would let the duplicate re-run the press
    /// (e.g. stamp a second divider tick).</summary>
    public const double DuplicateFlavourWindowMs = 400;
    public const double DuplicateFlavourRadiusDip = 32;

    /// <summary>Owner with no drag running is stale (its lift was
    /// lost) unless this press is plausibly a duplicate flavour
    /// of the press that claimed the owner. A live drag is never
    /// stale here; the capture watchdog owns that case.</summary>
    public static bool OwnerIsStale(
        bool dragActive, bool ownerHeld,
        double msSinceOwnerPress, double distanceDip)
    {
        if (dragActive || !ownerHeld) return false;
        bool duplicateFlavour =
            msSinceOwnerPress >= 0
            && msSinceOwnerPress <= DuplicateFlavourWindowMs
            && distanceDip <= DuplicateFlavourRadiusDip;
        return !duplicateFlavour;
    }

    /// <summary>Mouse capture is taken only AFTER the geometry
    /// checks: a duplicate modal press (instrument already owned
    /// by touch/stylus) must never capture, or the canvas keeps
    /// stealing later toolbar/tab clicks. A geometry press that
    /// actually starts the instrument captures; ordinary tool
    /// presses capture as before.</summary>
    public static bool MouseCaptureAllowed(
        bool geometryBlocksInk, bool geoPressOwned,
        bool geometryPressStarted) =>
        geometryBlocksInk
            ? !geoPressOwned && geometryPressStarted
            : true;

    /// <summary>Geometry drag repaint: weak/Tier-0 PCs coalesce
    /// to one repaint per rendered frame (state still updates on
    /// every sample, so radius/sweep stay exact and the preview
    /// follows at frame rate). Strong PCs repaint per sample.</summary>
    public static bool CoalesceGeometryRepaint(int tier, bool weakPc) =>
        true; // one-path: coalesce on every PC

    /// <summary>Popup/panel drop shadows (ShapesPop and the other
    /// geometry-bearing popovers) are a per-frame blur raster in
    /// software rendering: off on Tier 0 and on weak PCs of any
    /// tier, on otherwise. Same rule as the toolbar shadow.</summary>
    public static bool PopupShadowEnabled(int tier, bool weakPc) =>
        false; // one-path: popup shadow off everywhere
}
