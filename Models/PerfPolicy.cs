namespace AhsAnnotate.Models;

/// <summary>
/// Performance policy (Note 3 method ideas, own implementation):
/// raw input goes straight to a direct vector live-ink path, and
/// expensive polish (supersampled bitmap rasterisation) is deferred
/// to idle time instead of blocking the hand. Note 3 splits the
/// same way: a native raw-touch engine paints ink immediately,
/// heavier modules load lazily, and the shell stays light.
///
/// Why: a RenderTargetBitmap per live frame forces a synchronous
/// raster + GPU upload on the UI thread; on a smartboard iGPU that
/// stall is felt as touch lag, and the same stall at stroke lift
/// makes the next stroke / tool tap feel late. Vector ribbon ink
/// is the exact same fill-only geometry, GPU anti-aliased, with
/// zero allocation per frame. Committed ink still gets the full
/// supersampled treatment, just after the hand stops.
///
/// Pure policy, no WPF types: covered by LogicTests headlessly.
/// </summary>
public static class PerfPolicy
{
    /// <summary>Live ink (tip + emitted slices + screen overlay)
    /// is always direct vector, never a per-frame bitmap.</summary>
    public static bool LiveInkUsesBitmap(int tier) => false;

    /// <summary>Idle delay before committed vector ink is upgraded
    /// to supersampled bitmaps. Long enough that continuous
    /// writing / tool taps never pay for polish, short enough
    /// that resting ink reaches final quality quickly.</summary>
    public const int SupersampleUpgradeDelayMs = 400;

    /// <summary>Max strokes upgraded per idle tick, so a dense
    /// page upgrades in small slices between frames instead of
    /// one long hitch.</summary>
    public const int SupersampleUpgradeBatch = 4;

    /// <summary>Delay between upgrade batches while a backlog
    /// drains.</summary>
    public const int SupersampleUpgradeBatchDelayMs = 120;

    /// <summary>True when the upgrade may run now: hand idle, no
    /// drag, no erase session draining. Polish never competes
    /// with the hand.</summary>
    public static bool CanUpgradeSupersample(
        bool dragActive, bool eraseActive, int pendingCount) =>
        CanUpgradeSupersample(dragActive, eraseActive,
            inertiaActive: false, wheelActive: false, pendingCount);

    public static bool CanUpgradeSupersample(
        bool dragActive, bool eraseActive, bool inertiaActive,
        bool wheelActive, int pendingCount) =>
        LagFixPolicy.CanUpgradeSupersample(dragActive, eraseActive,
            inertiaActive, wheelActive, pendingCount);

    /// <summary>Tool selection fast path: re-selecting the already
    /// active tool (no popover intent) does no UI work at all.</summary>
    public static bool ToolSelectIsNoOp(
        bool sameTool, bool keepPopover) => sameTool && !keepPopover;

    /// <summary>Raw WM_POINTER fast path (Note raw-touch method, own
    /// code): a touch contact may start ink immediately, before WPF
    /// promotes it, only for ink tools on a settled page with no
    /// other contact/drag — every other case stays on the proven
    /// WPF touch/palm pipeline, which then adopts the raw stroke.</summary>
    public static bool RawPointerMayStartInk(
        bool isTouch, bool inkTool, bool pageSwapPending,
        bool dragActive, bool otherContactDown, bool eyedropperArmed,
        bool geometryActive) =>
        isTouch && inkTool && !pageSwapPending && !dragActive
        && !otherContactDown && !eyedropperArmed && !geometryActive;

    /// <summary>Dock icons never move on hover/press (teacher rule):
    /// every icon fixed, only the selected one rises slightly above
    /// the others while staying inside the toolbar shade. The dock
    /// gives a 40 DIP button about 13 DIP of space above it (border,
    /// top padding, centring and margin), so a 6 DIP rise puts it
    /// near the top border without crossing it. It stays there until
    /// another is selected. RenderTransform only, layout fixed,
    /// Tier0: instant, no animation cost.</summary>
    public const double SelectedIconRiseDip = -6.0;
    public static double DockIconScale(bool selected, bool hovered,
                                       bool pressed) => 1.0;
    public static double DockIconRise(bool selected, bool hovered,
                                      bool pressed) =>
        selected ? SelectedIconRiseDip : 0.0;

    // ----- Tool buttons apply on PRESS, not Click -----
    // Same lesson as the thickness circles (MainWindow.Toolbar):
    // on the smartboard a tap that moves a hair, or whose release
    // lands a pixel off the button while the weak PC is busy,
    // never raises Click — the tool felt dead and needed a second
    // tap, while other taps worked first time. Press-apply fixes
    // that, but one physical tap arrives in several flavours
    // (touch/stylus press, then the promoted mouse press, then
    // Click on release): applying every flavour would select the
    // tool and immediately re-tap it (opening its popover).
    // Rule: a press applies unless it is a DIFFERENT flavour on
    // the same button within the duplicate window (the promoted
    // twin of the press that just applied); same-flavour presses
    // always apply, so a genuine fast double-tap still opens the
    // popover. Click applies only when no press applied on that
    // button recently (keyboard/accessibility path stays live).
    public enum ToolPressSource { Mouse, Touch, Stylus }

    /// <summary>Promoted-twin window: touch/stylus -> mouse
    /// promotion lands within a few ms; 500 ms also covers a
    /// laggy weak-PC queue without eating a deliberate re-tap in
    /// another flavour (that tap still works 0.5 s later).</summary>
    public const double ToolPressDuplicateWindowMs = 180;

    /// <summary>Click-after-press window: Click follows the
    /// release of the press that already applied.</summary>
    public const double ToolClickAfterPressWindowMs = 700;

    public static bool ToolPressShouldApply(
        ToolPressSource source, ToolPressSource? lastSource,
        bool sameButton, double msSinceLastPress) =>
        !sameButton || lastSource == null
        || lastSource == source
        || msSinceLastPress > ToolPressDuplicateWindowMs
        || msSinceLastPress < 0;

    // A deduped promoted-twin press must NEVER re-arm the
    // release Click: on the board every stylus/touch tap
    // produces a twin, so re-arming made every tap apply
    // twice (press opened the popover, Click closed it).
    // One physical tap applies exactly once, on press.
    public static bool ToolClickShouldApply(
        bool sameButton, double msSinceLastPress) =>
        !sameButton
        || msSinceLastPress > ToolClickAfterPressWindowMs
        || msSinceLastPress < 0;

    /// <summary>Clear-whole-annotation double confirmation: both
    /// answers must be Yes; No or Cancel at either step aborts.</summary>
    public static bool ClearWholeConfirmed(bool firstYes, bool secondYes) =>
        firstYes && secondYes;
}
