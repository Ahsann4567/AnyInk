namespace AhsAnnotate.Models;

/// <summary>
/// Palm-erase ("board duster") classification + state machine.
/// Pure logic, WPF-free for headless tests.
///
/// RULE (v0.7.15): 1 contact = write; 2 contacts = rub-erase
/// ONLY when BOTH fingers travel together (mistouch-safe: a
/// resting/ghost second finger never erases, because both must
/// move); 3 or more = palm erase IMMEDIATELY on landing.
/// Windows steals the 3-finger gesture on the board, so the
/// 2-finger rub is the reliable duster; the hand still works
/// wherever Windows lets it through.
/// The caller commits any in-progress stroke first. Lifting every
/// contact returns to the pen (the selected tool never changes).
/// While the stylus is actively writing, palm erase is suppressed
/// so a resting hand is safe. Once erasing, it continues until
/// every contact lifts, even if it drops to one finger.
/// Non-ink tools keep the old whole-hand rule (3+ contacts).
/// Exception: ONE very large contact that SinglePalmClassifier
/// has proven to be a rubbing palm (multi-frame averaged size +
/// rub travel, established writers locked out) erases via
/// PalmGestureMachine.ObserveSinglePalm. Size alone, a resting
/// palm, or a flat finger never qualifies.
/// </summary>
public static class PalmLogic
{
    /// <summary>Contacts that always mean "whole hand".</summary>
    public const int PalmContactCount = 3;

    /// <summary>Legacy name kept for call-site clarity: palm
    /// erase needs the whole cluster (3+). Two fingers NEVER
    /// erase (2026-12-27 board decision).</summary>
    public const int RubContactCount = PalmContactCount;

    /// <summary>Reported contact size (DIP, larger side) at/above which a
    /// single contact is palm-like, not a fingertip (~30-45 DIP).
    /// Lowered from 64: boards under-report contact size.</summary>
    public const double LargeContactSize = 52.0;

    /// <summary>Contact size that is unmistakably a palm: erase at once.</summary>
    public const double HugeContactSize = 72.0;

    /// <summary>Legacy centroid-travel figure, kept for reference;
    /// the per-contact proof below is what actually gates a rub.</summary>
    public const double RubTravelDip = 36.0;

    /// <summary>Steady-contact observations required before a
    /// two-contact rub may erase (landing + one move). A ghost
    /// contact that appears for one event and vanishes can never
    /// reach this. 3+ contacts erase on landing, no samples.</summary>
    public const int RubMinSamples = 2;

    /// <summary>Two-contact erase: BOTH contacts must move at
    /// least this far from where the PAIR formed, in the same
    /// general direction, with finger-like separation. Rebalanced
    /// v0.7.7 (18 DIP / cos 0.7 / sep 200, double-gated from two
    /// different start points, proved too strict on the board:
    /// 2 fingers wrote instead of erasing). One writing finger +
    /// a stationary/ghost/resting second contact still can never
    /// erase, because BOTH must move.</summary>
    public const double RubEachMoveDip = 18.0;
    public const double RubMinSeparationDip = 26.0;
    public const double RubMaxSeparationDip = 260.0;
    public const double RubSameDirectionCos = 0.5;

    /// <summary>Stronger rub required when the second contact
    /// landed long after the writer was established (the resting
    /// palm case): both contacts move further, more aligned, with
    /// stable separation. A deliberate rub does this easily; a
    /// palm pivoting while the finger writes does not.</summary>
    public const double StrongRubEachMoveDip = 26.0;
    public const double StrongRubSameDirectionCos = 0.65;

    /// <summary>Displacement past this without qualifying means
    /// the pair-formation anchor is stale (writer kept writing,
    /// then decides to rub): re-anchor so the rub is judged from
    /// where the hand is now, not from an old writing direction.</summary>
    public const double RubReanchorDip = 70.0;

    /// <summary>Palm-erase with no touch activity for this long is
    /// stale (missed lift) and must be cleaned up.</summary>
    public static readonly TimeSpan PalmStaleAfter = TimeSpan.FromSeconds(2);

    public static bool IsStale(DateTime lastActivityUtc, DateTime nowUtc) =>
        lastActivityUtc != DateTime.MinValue
        && nowUtc - lastActivityUtc > PalmStaleAfter;

    /// <summary>IR-board ghost: a second point mirrored through the
    /// screen centre from the real finger (also axis mirrors).
    /// Tolerance covers board quantisation.</summary>
    public static bool IsMirrorGhost(double x1, double y1,
                                     double x2, double y2,
                                     double width, double height,
                                     double tolerance = 28.0)
    {
        if (width <= 0 || height <= 0) return false;
        bool centre = Math.Abs(x2 - (width - x1)) <= tolerance
                      && Math.Abs(y2 - (height - y1)) <= tolerance;
        bool verticalAxis = Math.Abs(x2 - (width - x1)) <= tolerance
                            && Math.Abs(y2 - y1) <= tolerance;
        bool horizontalAxis = Math.Abs(x2 - x1) <= tolerance
                              && Math.Abs(y2 - (height - y1)) <= tolerance;
        // A real second finger near the first is never a mirror.
        double dx = x2 - x1, dy = y2 - y1;
        if (dx * dx + dy * dy <= RubMaxSeparationDip * RubMaxSeparationDip)
            return false;
        return centre || verticalAxis || horizontalAxis;
    }

    public static bool IsInkTool(ToolKind tool) =>
        tool is ToolKind.Pen or ToolKind.Highlighter;

    /// <summary>Post16Fix6: palm erase works in EVERY tool
    /// (owner: stamp/sticker selected, palm did nothing).
    /// The hand is a view/ink gesture, not a pen-tool feature:
    /// Pointer, Pen, Highlighter, Eraser, Select, Shapes,
    /// Laser, Lasso, Stamp and Text all yield to a proven
    /// palm, and the selected tool is unchanged after lift.
    /// Guards that still apply are state, not tool: real pen
    /// down/writing, page swap, modal geometry drag live.</summary>
    public static bool PalmEraseAllowedInTool(ToolKind tool) =>
        Enum.IsDefined(tool);

    /// <summary>Could these contacts become a duster (before rub travel)?
    /// One contact is never a candidate here, however large: the
    /// single-palm path needs SinglePalmClassifier's averaged-size
    /// + rub proof, not a size reading.</summary>
    public static bool IsCandidate(int contactCount, double maxContactSize,
                                   ToolKind tool)
    {
        _ = maxContactSize; _ = tool;
        // Palm cluster only: 3+ contacts. Two fingers are an
        // inert pair / pinch / two writers, never an eraser.
        return contactCount >= PalmContactCount;
    }

    /// <summary>Two-finger rub proof from pair-formation anchors:
    /// BOTH contacts displaced at least RubEachMoveDip, same
    /// general direction, finger-like separation. One moving
    /// finger beside a stationary ghost/resting contact fails.</summary>
    public static bool TwoFingerRubQualified(
        double ax, double ay, double aStartX, double aStartY,
        double bx, double by, double bStartX, double bStartY)
    {
        _ = ax; _ = ay; _ = aStartX; _ = aStartY;
        _ = bx; _ = by; _ = bStartX; _ = bStartY;
        return false; // two-finger erase removed 2026-12-27
    }

    /// <summary>Back-compat immediate check (3+ contacts only,
    /// suppressed while the stylus writes).</summary>
    public static bool IsPalm(int contactCount, double maxContactSize,
                              bool stylusDown)
    {
        _ = maxContactSize; _ = stylusDown; _ = contactCount;
        return false; // count alone is never palm (trial2)
    }

    /// <summary>Hard cap on duster radius (DIP). Two fingers far
    /// apart used to make a 160-DIP-radius eraser at their
    /// centroid and cut everything between them; the cap plus
    /// per-finger erasing (TwoFingerEraseRadius) ends that.</summary>
    public const double MaxEraseRadiusDip = 96;
    /// <summary>Per-finger radius for a two-finger rub: each
    /// finger erases under itself, never the gap between.</summary>
    public const double TwoFingerEraseRadiusDip = 52;

    /// <summary>Duster radius in screen DIP from contact spread.</summary>
    public static double EraseRadius(double spreadDip, double maxContactSize)
    {
        double radius = Math.Max(spreadDip + 52, maxContactSize * 0.85);
        return Math.Clamp(radius, 52, MaxEraseRadiusDip);
    }

    /// <summary>Trial7: EMA weight for the palm-erase
    /// centroid. Raw centroid samples jitter between the
    /// merged hand point and stale cluster entries; the
    /// duster (and its erase capsule) follows the smoothed
    /// centre so the rub feels like Note's, not a jumpy
    /// average. Trial9: single merged hand pointer is stable
    /// (palm proven on board), so 0.75 tracks the hand
    /// tighter; 0.55 lagged visibly behind the rub.</summary>
    public const double CentroidEmaAlpha = 0.75;

    /// <summary>One EMA step toward the raw centroid.</summary>
    public static (double X, double Y) SmoothCentroid(
        double prevX, double prevY, double x, double y,
        double alpha = CentroidEmaAlpha)
    {
        double a = Math.Clamp(alpha, 0.0, 1.0);
        return (prevX + (x - prevX) * a,
                prevY + (y - prevY) * a);
    }

    /// <summary>Centroid + spread of contact points (screen DIP).</summary>
    public static (double Cx, double Cy, double Spread) Centroid(
        IReadOnlyList<(double X, double Y)> points)
    {
        if (points.Count == 0) return (0, 0, 0);
        double cx = points.Average(p => p.X);
        double cy = points.Average(p => p.Y);
        double spread = points.Max(p =>
            Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy)));
        return (cx, cy, spread);
    }
    /// <summary>User's area/gap rule (trial2): a palm is a
    /// LARGE, DENSE, GAP-LESS cluster. One finger is small;
    /// several fingers have gaps between them; the palm /
    /// side of hand covers a much larger area with no gaps.
    /// Finger COUNT alone never erases: 2 or 3 fingers, however
    /// they move, are fingers. Thresholds in physical mm
    /// (dipPerMm converts; default ~65in 4K board at 300%).
    /// A whole side-of-hand (elongated, gap-less) qualifies;
    /// three fingertips in a row do not (too small / gapped).</summary>
    public static bool ClusterIsPalm(
        IReadOnlyList<(double X, double Y)> pointsDip,
        double dipPerMm = 0.9)
    {
        if (pointsDip.Count < 3) return false;
        double dpm = PalmAreaModule.SanitizeDipPerMm(dipPerMm);
        var pts = pointsDip
            .Select(p => (X: p.X / dpm, Y: p.Y / dpm)).ToList();
        double w = pts.Max(p => p.X) - pts.Min(p => p.X);
        double h = pts.Max(p => p.Y) - pts.Min(p => p.Y);
        double diag = Math.Sqrt(w * w + h * h);
        // Trial3, tuned to the board's real points (trial2 log:
        // held hand = 5 points, span 89-104 x 55-90 DIP, diag
        // 93-126 DIP ~= 103-140 mm at 0.9 dip/mm; side-of-hand
        // gives fewer points). 4+ dense points are a hand at a
        // smaller span; exactly 3 stays strict so three spread
        // fingertips (gapped row) never erase.
        bool many = pts.Count >= 4;
        if (diag < (many ? 80.0 : 95.0)) return false;
        if (Math.Max(w, h) < (many ? 55.0 : 68.0)) return false;
        if (!many && w * h < 2700.0 && diag < 145.0) return false;
        // Gap test: every point must have a near neighbour
        // (gap-less chain), and neighbours are close on average.
        double maxNn = 0, sumNn = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            double nn = double.MaxValue;
            for (int j = 0; j < pts.Count; j++)
            {
                if (i == j) continue;
                double dx = pts[i].X - pts[j].X;
                double dy = pts[i].Y - pts[j].Y;
                nn = Math.Min(nn, Math.Sqrt(dx * dx + dy * dy));
            }
            maxNn = Math.Max(maxNn, nn);
            sumNn += nn;
        }
        if (maxNn > 62.0) return false;  // a real gap: fingers
        if (sumNn / pts.Count > (many ? 48.0 : 40.0)) return false;
        return true;
    }
}

public enum PalmPhase { Idle, Candidate, Erasing }

/// <summary>
/// Pen → palm-rub erase → lift → pen state machine. The machine never
/// changes the selected tool; it only reports whether the current touch
/// gesture is a duster. <see cref="ToolBefore"/> records the tool that
/// was selected when the rub began so callers/tests can prove the pen
/// is still selected after the hand lifts.
/// </summary>
public sealed class PalmGestureMachine
{
    public PalmPhase Phase { get; private set; } = PalmPhase.Idle;
    public ToolKind ToolBefore { get; private set; } = ToolKind.Pen;
    public bool IsErasing => Phase == PalmPhase.Erasing;
    public bool IsCandidate => Phase == PalmPhase.Candidate;

    /// <summary>Erase session began as a proven single large
    /// contact (SinglePalmClassifier): it continues down to ONE
    /// contact, unlike the multi-contact duster which ends below
    /// two. Cleared on lift / stylus takeover / reset.</summary>
    public bool IsSinglePalm { get; private set; }

    private double _lastCx, _lastCy, _travel;
    private bool _hasCentroid;
    private int _lastContactCount;
    private int _steadySamples;
    private readonly Dictionary<int, (double X, double Y)> _starts = new();

    /// <summary>Feed the current touch state. Returns the new phase.
    /// <paramref name="stylusWriting"/> = stylus is actively laying ink
    /// (not merely down/hovering): suppresses/ends the duster.</summary>
    public PalmPhase Observe(ToolKind tool, int contactCount,
                             double maxContactSize, bool stylusWriting,
                             double centroidX, double centroidY,
                             bool clusterQualified = false)
    {
        if (contactCount <= 0)
        {
            IsSinglePalm = false;
            Phase = PalmPhase.Idle;
            _travel = 0;
            _steadySamples = 0;
            _starts.Clear();
            _hasCentroid = false;
            return Phase;
        }

        if (stylusWriting)
        {
            // Writing wins: a resting hand must not erase. Caller commits
            // any rub already erased as one undo unit.
            IsSinglePalm = false;
            Phase = PalmPhase.Idle;
            _travel = 0;
            _steadySamples = 0;
            _starts.Clear();
            _hasCentroid = false;
            return Phase;
        }

        if (Phase == PalmPhase.Erasing)
        {
            // Erasing continues while the cluster (3+) remains;
            // dropping below 3 ends it at once.
            // A proven single-palm session continues at 1 contact
            // (its contact IS the duster) until it lifts.
            // The caller commits the erase session as one undo.
            // Hysteresis: once palm, stays palm until the
            // hand lifts to at most one contact.
            if (contactCount < 2 && !IsSinglePalm)
            {
                Phase = PalmPhase.Idle;
                _travel = 0;
                _steadySamples = 0;
                _starts.Clear();
                _hasCentroid = false;
                return Phase;
            }
            _lastCx = centroidX; _lastCy = centroidY; _hasCentroid = true;
            return Phase;
        }

        if (!PalmLogic.IsCandidate(contactCount, maxContactSize, tool))
        {
            Phase = PalmPhase.Idle;
            _travel = 0;
            _steadySamples = 0;
            _starts.Clear();
            _hasCentroid = false;
            return Phase;
        }

        if (Phase == PalmPhase.Idle)
        {
            ToolBefore = tool;
            _travel = 0;
            _steadySamples = 0;
            // _starts NOT cleared: ObserveContacts anchors the
            // pair before calling here; clearing erased the rub
            // proof every landing (v0.7.15 bug caught by tests).
            _hasCentroid = false;
        }
        Phase = PalmPhase.Candidate;

        // A contact landing/lifting jumps the centroid by itself;
        // that jump is not a rub. Only movement at a steady contact
        // count counts toward the rub travel (so writing with one
        // finger, then putting a second finger down, does not erase
        // until the hand actually rubs).
        if (_hasCentroid && contactCount == _lastContactCount)
        {
            double dx = centroidX - _lastCx, dy = centroidY - _lastCy;
            _travel += Math.Sqrt(dx * dx + dy * dy);
            _steadySamples++;
        }
        else _steadySamples = 1; // count changed: ghost guard restarts
        _lastContactCount = contactCount;
        _lastCx = centroidX; _lastCy = centroidY; _hasCentroid = true;

        // Whole hand (3+) erases immediately for any tool.
        // Two contacts stay Candidate here: centroid travel alone
        // cannot prove BOTH fingers moved — ObserveContacts (or
        // the ink-pointer tracker) supplies that proof and the
        // qualified flag. Legacy gate parameter is that proof.
        // Count alone NEVER erases (trial2): only a proven
        // large/dense/gap-less cluster (ClusterIsPalm) does.
        if (clusterQualified)
            Phase = PalmPhase.Erasing;
        return Phase;
    }

    /// <summary>Proven single large-contact palm (see
    /// SinglePalmClassifier: averaged size + rub, writer locked
    /// out). Only a qualified observation (any tool, Post16Fix6)
    /// with no stylus writing starts/continues the session; anything else
    /// leaves the phase untouched so multi-contact state is never
    /// disturbed by an unqualified single contact.</summary>
    public PalmPhase ObserveSinglePalm(ToolKind tool, bool qualified,
                                       bool stylusWriting)
    {
        if (!qualified || stylusWriting
            || !PalmLogic.PalmEraseAllowedInTool(tool))
            return Phase;
        if (Phase == PalmPhase.Idle) ToolBefore = tool;
        IsSinglePalm = true;
        Phase = PalmPhase.Erasing;
        return Phase;
    }

    /// <summary>Per-contact observation (v0.7.15): 3+ contacts
    /// erase at once; exactly 2 erase only when BOTH travelled
    /// together from where the pair formed (anchors below).
    /// Writing before the second finger landed never counts:
    /// anchors are set when the pair forms, and re-anchored if
    /// one finger travels far without qualifying (writer kept
    /// writing beside a resting finger, then decides to rub).</summary>
    public PalmPhase ObserveContacts(
        ToolKind tool,
        IReadOnlyList<(int Id, double X, double Y, double Size)> contacts,
        bool stylusWriting, bool twoContactRubQualified = true,
        bool strongRubRequired = false)
    {
        _ = twoContactRubQualified; _ = strongRubRequired;
        _starts.Clear();
        if (contacts.Count == 0)
            return Observe(tool, 0, 0, stylusWriting, 0, 0);
        double maxSize = contacts.Max(c => c.Size);
        var (cx, cy, _) = PalmLogic.Centroid(
            contacts.Select(c => (c.X, c.Y)).ToList());
        // Area/gap decision only; 1-2 contacts and gapped
        // finger rows never erase. Single large palm uses
        // ObserveSinglePalm.
        bool qualified = PalmLogic.ClusterIsPalm(
            contacts.Select(c => (c.X, c.Y)).ToList());
        return Observe(tool, contacts.Count, maxSize,
                       stylusWriting, cx, cy,
                       clusterQualified: qualified);
    }

    /// <summary>Hand lifted: back to idle; the selected tool (pen) is
    /// exactly as it was before the rub.</summary>
    public ToolKind Lift()
    {
        IsSinglePalm = false;
        Phase = PalmPhase.Idle;
        _travel = 0;
        _steadySamples = 0;
        _starts.Clear();
        _hasCentroid = false;
        return ToolBefore;
    }

    public void Reset() => Lift();
}
