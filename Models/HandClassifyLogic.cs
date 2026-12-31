namespace AhsAnnotate.Models;

/// <summary>
/// Hand-vs-finger classification (post-v1.0.16 point 6).
/// AhsAn's decision: a single finger writes like a pen; only
/// the side of the hand / fist wiping erases, instantly.
/// Ordinary touch never erases. Classification is by contact
/// SIZE, SHAPE (elongated side-of-hand, round fist), CLUSTER
/// (3+ close contacts = one hand on a size-less board) and WIPE
/// travel as supporting evidence — never speed alone (a fast
/// finger is still writing; a slow resting hand still erases
/// when it wipes).
///
/// Pen wins: a real pen down or hovering near suppresses touch
/// ink AND touch eraser, so the resting writing hand (left or
/// right — no handedness bias anywhere here) can never erase
/// or scribble beside the pen.
///
/// Pure/WPF-free for LogicTests; lives in AnyInk.Touch.dll.
/// Diagnostics: callers log Describe(...) for every decision.
/// </summary>
public enum HandIntent { Writer, PalmEraser, Inert }

public readonly record struct HandEvidence(
    int ContactCount,
    double MaxWidthDip,
    double MaxHeightDip,
    double ClusterSpanDip,
    double WipeTravelDip,
    bool PenDown,
    bool PenNear,
    bool EstablishedWriter);

public static class HandClassifyLogic
{
    /// <summary>Side-of-hand elongated rect: long axis at least
    /// this, short axis at least ElongatedSmallDip, aspect at
    /// least ElongatedAspect. A fingertip is near-round and far
    /// smaller; a flat finger stays under both axes.</summary>
    public const double ElongatedLargeDip = 95;
    public const double ElongatedSmallDip = 38;
    public const double ElongatedAspect = 1.8;

    /// <summary>Fist / palm heel: both axes at least this.</summary>
    public const double FistAxisDip = 72;

    /// <summary>3+ contacts within this span are one hand, not
    /// three teachers. Far-apart contacts never cluster.</summary>
    public const double ClusterSpanMaxDip = 300;

    public static bool IsBigContact(double widthDip, double heightDip)
    {
        if (!double.IsFinite(widthDip) || !double.IsFinite(heightDip)
            || widthDip <= 0 || heightDip <= 0)
            return false;
        double small = Math.Min(widthDip, heightDip);
        double large = Math.Max(widthDip, heightDip);
        if (ContactSizeLogic.IsBigSingleContact(widthDip, heightDip))
            return true; // proven Note WPF-path thresholds
        if (small >= FistAxisDip) return true; // fist / palm heel
        return large >= ElongatedLargeDip
            && small >= ElongatedSmallDip
            && large / small >= ElongatedAspect; // side of hand
    }

    public static HandIntent Classify(HandEvidence e)
    {
        // Real pen down/near: touch is the resting hand. Neither
        // ink nor eraser may come from it.
        if (e.PenDown || e.PenNear) return HandIntent.Inert;
        if (e.ContactCount <= 0) return HandIntent.Inert;

        bool big = IsBigContact(e.MaxWidthDip, e.MaxHeightDip);
        if (e.ContactCount == 1)
        {
            // Single finger writes like a pen. Only a proven
            // big/elongated/fist contact is the hand, instantly.
            // An established writer flattening mid-stroke is
            // protected by the caller's convert window, not here.
            return big ? HandIntent.PalmEraser : HandIntent.Writer;
        }
        if (e.ContactCount == 2)
        {
            // Two ordinary fingers never erase (pinch / inert).
            // A hand split into two reports carries a big axis.
            return big ? HandIntent.PalmEraser : HandIntent.Inert;
        }
        // 3+: one hand when close together (size-less board),
        // whatever the reported sizes. Far apart = not a hand.
        if (e.ClusterSpanDip > 0
            && e.ClusterSpanDip <= ClusterSpanMaxDip)
            return HandIntent.PalmEraser;
        return big ? HandIntent.PalmEraser : HandIntent.Inert;
    }

    /// <summary>One diagnostics line per classification: the
    /// board log must show WHY ink/eraser/inert was chosen.</summary>
    public static string Describe(HandEvidence e, HandIntent intent) =>
        $"handClassify intent={intent} contacts={e.ContactCount} " +
        $"w={e.MaxWidthDip:0} h={e.MaxHeightDip:0} " +
        $"big={IsBigContact(e.MaxWidthDip, e.MaxHeightDip)} " +
        $"span={e.ClusterSpanDip:0} wipe={e.WipeTravelDip:0} " +
        $"penDown={e.PenDown} penNear={e.PenNear} " +
        $"established={e.EstablishedWriter}";
}

/// <summary>
/// Provisional finger stroke (peer caution): a finger stroke is
/// live from the first sample (no writing lag) but not yet
/// committed during a short window. If a second contact proves
/// pinch or palm inside that window, the provisional stroke is
/// cancelled whole — no dot, no short scribble left behind.
/// An established stroke (older, or travelled) is real writing:
/// a later second contact never cancels it. Pen strokes are
/// never provisional.
/// </summary>
public static class FingerStrokeGate
{
    public const double ProvisionalWindowMs = 450;
    public const double ProvisionalTravelDip = 60;

    public static bool IsProvisional(bool isFinger, double ageMs,
                                     double travelDip) =>
        isFinger
        && double.IsFinite(ageMs) && ageMs >= 0
        && ageMs < ProvisionalWindowMs
        && travelDip < ProvisionalTravelDip;

    /// <summary>Second contact arrived: cancel the provisional
    /// stroke only when the pair means pinch or palm. A second
    /// ordinary finger beside established writing cancels
    /// nothing (it is inert / palm-candidate handled elsewhere).</summary>
    public static bool CancelOnSecondContact(
        bool provisional, HandIntent secondIntent, bool pinchForming) =>
        provisional
        && (pinchForming || secondIntent == HandIntent.PalmEraser);
}
