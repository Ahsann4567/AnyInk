namespace AhsAnnotate.Models;

/// <summary>
/// TesterFix round (2026-12-27 board report) pure decisions.
/// One module so every rule is headless-testable; canvas/window
/// only apply the verdicts. Own code only.
/// </summary>
public static class TesterFixModule
{
    // ----- 1. Palm erase instant on rub, resting palm safe -----
    /// <summary>Minimal rub proof: centroid must actually travel
    /// this far (cumulative path) AND displace this far from
    /// where the cluster landed. ~2 mm is one board sample or
    /// two of a real rub (Note-like instant), while a resting
    /// palm's contact jitter displaces well under 1 mm.</summary>
    public const double PalmRubProofMm = 2.0;
    public const double PalmRubDisplacementMm = 1.0;
    /// <summary>Single large palm (size known): same idea,
    /// slightly more travel because one contact's centroid is
    /// noisier than a cluster's.</summary>
    public const double SinglePalmRubMm = 3.0;

    public static double PalmRubProofDip(double dipPerMm) =>
        Math.Max(1.2, PalmAreaModule.MmToDip(
            PalmRubProofMm, dipPerMm));
    public static double SinglePalmRubDip(double dipPerMm) =>
        Math.Max(2.0, PalmAreaModule.MmToDip(
            SinglePalmRubMm, dipPerMm));

    // ----- 2. Toolbar press always wins -----
    /// <summary>A press inside the toolbar rect while the canvas
    /// holds capture/owner state is a toolbar press trapped by
    /// stale capture (lost lift): clear the owner, release
    /// capture, let the toolbar have it. A genuine canvas drag
    /// never presses inside the toolbar rect.</summary>
    public static bool ToolbarPressWins(
        bool pressInToolbarRect, bool canvasCaptured,
        bool ownerActive) =>
        // Mouse capture is the trapping mechanism; an owner
        // without capture cannot stop a toolbar press (the
        // other hand may tap colour while writing).
        pressInToolbarRect && canvasCaptured;

    /// <summary>Capture watchdog: captured with the button up,
    /// or captured with no drag/owner at all, is stranded —
    /// release it so the next toolbar tap is not routed to the
    /// canvas. A live drag with the button down is never cut.</summary>
    public static bool CaptureIsStranded(
        bool captured, bool buttonDown, bool dragActive) =>
        captured && (!buttonDown || !dragActive);

    public static bool PointInRect(
        double x, double y,
        double left, double top, double width, double height) =>
        width > 0 && height > 0
        && x >= left && x < left + width
        && y >= top && y < top + height;

    // ----- 3. Copy annotation colour change -----
    public enum FrontColourAction { SelectPen, RecolourSelection }

    /// <summary>Front five colours: normally Pen instantly
    /// (settled rule). Only an ACTIVE annotation selection —
    /// selection bar visible, or a Select/Lasso selection —
    /// recolours instead, and only when at least one selected
    /// stroke may take a pen colour (ink always; text via Pen;
    /// shapes via Shapes — those rules stay).</summary>
    public static FrontColourAction FrontColour(
        bool hasSelection, bool selectionBarArmed, ToolKind tool,
        IReadOnlyList<ShapeKind> selectedKinds)
    {
        if (!hasSelection || selectedKinds.Count == 0)
            return FrontColourAction.SelectPen;
        bool active = selectionBarArmed
            || tool is ToolKind.Select or ToolKind.Lasso;
        if (!active) return FrontColourAction.SelectPen;
        return selectedKinds.Any(k => CanRecolour(k, tool))
            ? FrontColourAction.RecolourSelection
            : FrontColourAction.SelectPen;
    }

    /// <summary>Colour routing per kind (settled): ink takes
    /// pen colour in any selection context; text only from the
    /// Pen/Text colour context; shapes only from Shapes.
    /// <paramref name="colourContext"/> is the popover the
    /// colour came from (pen picker = Pen even while the
    /// Select tool holds the selection).</summary>
    public static bool CanRecolour(ShapeKind kind,
                                   ToolKind colourContext) =>
        kind switch
        {
            ShapeKind.Freehand => true,
            ShapeKind.Text => colourContext
                is ToolKind.Pen or ToolKind.Text,
            ShapeKind.Image => false,
            _ => colourContext == ToolKind.Shapes,
        };

    // ----- 5. Distortion white box only for shape/image -----
    public enum SelectionHandles
    {
        /// <summary>Ink/annotation: move + uniform resize
        /// (round handles) + rotate. No distort corners,
        /// no edge-midpoint free transform, no white box.</summary>
        Uniform,
        /// <summary>Shape/image free transform as requested
        /// earlier: corner distort + edge drag (white box).</summary>
        FreeTransform,
    }

    public static SelectionHandles HandlesFor(
        IReadOnlyList<ShapeKind> selectedKinds) =>
        selectedKinds.Count > 0 && selectedKinds.All(k =>
            k is not (ShapeKind.Freehand or ShapeKind.Text
                      or ShapeKind.Stamp or ShapeKind.Axes))
            ? SelectionHandles.FreeTransform
            : SelectionHandles.Uniform;

    // ----- 6. Eraser + annotation never together -----
    /// <summary>While a palm/eraser cluster is active, a writer
    /// landing/moving inside the cluster area cannot annotate
    /// (it is part of the hand, or its ink would be erased
    /// under it). A far-apart second teacher still writes.
    /// On lift the eraser releases and the next finger writes
    /// at once (no stuck state).</summary>
    public static bool WriterBlockedByEraser(
        bool eraserActive, double distanceDip, double clusterJoinDip) =>
        eraserActive && clusterJoinDip > 0
        && distanceDip <= clusterJoinDip;

    // ----- 7. Autosave changed-only, longer debounce -----
    public enum AutosaveDecision
    {
        Save, SkipUnchanged, WaitIdle, WaitInkActive,
    }

    public static AutosaveDecision Autosave(
        bool dirty, bool inkActive,
        double msSinceLastChange, double msSinceFirstPending,
        int delayMs, int maxDelayMs)
    {
        if (!dirty) return AutosaveDecision.SkipUnchanged;
        if (inkActive) return AutosaveDecision.WaitInkActive;
        if (msSinceLastChange >= delayMs
            || msSinceFirstPending >= maxDelayMs)
            return AutosaveDecision.Save;
        return AutosaveDecision.WaitIdle;
    }

    // ----- 8. GPU registry value parsing -----
    /// <summary>Display-class registry values arrive as QWORD
    /// (long), DWORD (int, sometimes negative past 2 GiB),
    /// REG_BINARY byte arrays (little-endian 4/8 bytes — the
    /// shape the old reader missed, hence gpu=unknown), or
    /// numeric strings. 0 = unusable.</summary>
    public static long ParseGpuMemoryValue(object? value)
    {
        switch (value)
        {
            case long l: return l > 0 ? l : 0;
            case int i: return (uint)i;
            case uint u: return u;
            case ulong ul:
                return ul <= long.MaxValue ? (long)ul : 0;
            case byte[] bytes when bytes.Length >= 8:
                long v = BitConverter.ToInt64(bytes, 0);
                return v > 0 ? v : 0;
            case byte[] bytes when bytes.Length >= 4:
                return BitConverter.ToUInt32(bytes, 0);
            case string s when long.TryParse(
                    s.Trim(), out long parsed):
                return parsed > 0 ? parsed : 0;
            default: return 0;
        }
    }
}

/// <summary>
/// Rub proof tracker for a palm cluster / hand: cumulative
/// centroid path + max displacement from landing. Qualifies
/// once, stays qualified until Reset (lift). Resting palm:
/// jitter path grows slowly but displacement stays ~0, so it
/// never qualifies. Back-and-forth rub: path grows fast and
/// displacement passes 1 mm within a sample or two.
/// </summary>
public sealed class PalmRubTracker
{
    private double _startX, _startY, _lastX, _lastY;
    private bool _seeded;
    public double CumulativeDip { get; private set; }
    public double MaxDisplacementDip { get; private set; }
    public bool Qualified { get; private set; }
    /// <summary>Ms from landing to qualification (latency log).</summary>
    public double QualifiedAfterMs { get; private set; } = -1;
    private double _seedMs;

    public void Reset(double x, double y, double nowMs)
    {
        _startX = _lastX = x;
        _startY = _lastY = y;
        _seeded = true;
        _seedMs = nowMs;
        CumulativeDip = 0;
        MaxDisplacementDip = 0;
        Qualified = false;
        QualifiedAfterMs = -1;
    }

    /// <summary>Carry qualification across cluster-leader
    /// succession (leader lifted mid-rub).</summary>
    public void ForceQualify(double x, double y, double nowMs)
    {
        if (!_seeded) Reset(x, y, nowMs);
        Qualified = true;
        if (QualifiedAfterMs < 0)
            QualifiedAfterMs = Math.Max(0, nowMs - _seedMs);
    }

    public void Clear()
    {
        _seeded = false;
        CumulativeDip = 0;
        MaxDisplacementDip = 0;
        Qualified = false;
        QualifiedAfterMs = -1;
    }

    /// <summary>Feed one centroid sample. True once qualified
    /// (and on every later sample until Reset/Clear).</summary>
    public bool Observe(double x, double y, double nowMs,
                        double dipPerMm)
    {
        if (!_seeded) Reset(x, y, nowMs);
        double dx = x - _lastX, dy = y - _lastY;
        CumulativeDip += Math.Sqrt(dx * dx + dy * dy);
        _lastX = x; _lastY = y;
        double sx = x - _startX, sy = y - _startY;
        MaxDisplacementDip = Math.Max(MaxDisplacementDip,
            Math.Sqrt(sx * sx + sy * sy));
        if (!Qualified
            && CumulativeDip >= TesterFixModule.PalmRubProofDip(dipPerMm)
            && MaxDisplacementDip >= Math.Max(1.0,
                PalmAreaModule.MmToDip(
                    TesterFixModule.PalmRubDisplacementMm, dipPerMm)))
        {
            Qualified = true;
            QualifiedAfterMs = Math.Max(0, nowMs - _seedMs);
        }
        return Qualified;
    }
}

/// <summary>
/// Undo ordering (pure): every user action pushes exactly
/// one entry in action order. Deferred commits (erase-drain
/// finalize, style-gesture timer) must flush BEFORE any newer
/// action pushes and before Undo/Redo pops, or they land on
/// top of a newer action and Undo takes the wrong command
/// (tester report). Phantom (empty) entries never push.
/// Coalescing is only for one continuous gesture (wheel /
/// brightness drag samples), never discrete picks.
/// </summary>
public static class UndoOrderPolicy
{
    public static bool IsPhantom(
        int added, int removed, int transforms,
        bool hasPageOp, bool hasMove, int pageColours) =>
        added == 0 && removed == 0 && transforms == 0
        && !hasPageOp && !hasMove && pageColours == 0;

    /// <summary>Flush a pending deferred commit before this
    /// push/pop unless the push IS that deferred commit.</summary>
    public static bool ShouldFlushDeferred(
        bool deferredPending, bool pushingDeferredCommit) =>
        deferredPending && !pushingDeferredCommit;

    public static bool MayCoalesce(
        bool continuousGesture, double msSinceLastStylePush) =>
        continuousGesture && msSinceLastStylePush >= 0
        && msSinceLastStylePush < 1500;
}
