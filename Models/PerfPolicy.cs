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
        !dragActive && !eraseActive && pendingCount > 0;

    /// <summary>Tool selection fast path: re-selecting the already
    /// active tool (no popover intent) does no UI work at all.</summary>
    public static bool ToolSelectIsNoOp(
        bool sameTool, bool keepPopover) => sameTool && !keepPopover;
}
