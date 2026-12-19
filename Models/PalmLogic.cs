namespace AhsAnnotate.Models;

/// <summary>
/// Palm-erase ("board duster") gesture classification + state machine.
/// Pure logic, WPF-free for headless tests.
///
/// Teacher's rule: with the PEN tool selected, rubbing the board with
/// several fingers / the whole hand erases automatically; lifting the
/// hand returns to the pen by itself (the selected tool never changes).
///
/// Smartboards report a hand inconsistently, so detection is layered:
///  1. 3+ simultaneous contacts: whole hand, erase immediately.
///  2. 2 contacts while an ink tool (pen/highlighter) is selected:
///     erase once the hand actually rubs (centroid travel), so a
///     resting second finger or pinch does not erase by accident.
///     Many boards merge fingers, so waiting for 3 contacts meant the
///     duster often never started at all.
///  3. One large contact (board merges the palm into a single touch
///     with a big reported size): erase after a short rub, or at once
///     when the contact is unmistakably a palm.
/// While the stylus is actively writing, palm erase is suppressed so a
/// resting hand is safe; mere stylus-down/hover state must NOT block
/// touch tracking (a stale stylus flag previously killed the duster).
/// Once erasing, it continues until every contact lifts, even if the
/// rub drops to one finger on the way.
/// </summary>
public static class PalmLogic
{
    /// <summary>Contacts that always mean "whole hand".</summary>
    public const int PalmContactCount = 3;

    /// <summary>Contacts that mean "rub to erase" with an ink tool.</summary>
    public const int RubContactCount = 2;

    /// <summary>Reported contact size (DIP, larger side) at/above which a
    /// single contact is palm-like, not a fingertip (~30-45 DIP).
    /// Lowered from 64: boards under-report contact size.</summary>
    public const double LargeContactSize = 52.0;

    /// <summary>Contact size that is unmistakably a palm: erase at once.</summary>
    public const double HugeContactSize = 72.0;

    /// <summary>Centroid travel (DIP) that turns a 2-finger / large
    /// contact candidate into an actual rub-erase. Small enough to feel
    /// instant, large enough that resting fingers do not erase.</summary>
    public const double RubTravelDip = 14.0;

    public static bool IsInkTool(ToolKind tool) =>
        tool is ToolKind.Pen or ToolKind.Highlighter;

    /// <summary>Could these contacts become a duster (before rub travel)?</summary>
    public static bool IsCandidate(int contactCount, double maxContactSize,
                                   ToolKind tool)
    {
        if (contactCount >= PalmContactCount) return true;
        if (contactCount >= RubContactCount && IsInkTool(tool)) return true;
        // One contact with an ink tool is ALWAYS a writing finger,
        // however large the board reports it (v0.5.4: a big fingertip
        // contact was classified palm, so finger writing dropped
        // mid-stroke). Single-contact palm only for non-ink tools.
        return contactCount >= 1 && !IsInkTool(tool)
               && maxContactSize >= LargeContactSize;
    }

    /// <summary>Back-compat immediate check (3+ contacts / large contact,
    /// suppressed while the stylus writes).</summary>
    public static bool IsPalm(int contactCount, double maxContactSize,
                              bool stylusDown)
    {
        if (stylusDown) return false;
        if (contactCount >= PalmContactCount) return true;
        return contactCount >= 1 && maxContactSize >= LargeContactSize;
    }

    /// <summary>Duster radius in screen DIP from contact spread.
    /// Two-finger rubs get a hand-sized radius too.</summary>
    public static double EraseRadius(double spreadDip, double maxContactSize)
    {
        double radius = Math.Max(spreadDip + 52, maxContactSize * 0.85);
        return Math.Clamp(radius, 64, 160);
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

    private double _lastCx, _lastCy, _travel;
    private bool _hasCentroid;
    private int _lastContactCount;

    /// <summary>Feed the current touch state. Returns the new phase.
    /// <paramref name="stylusWriting"/> = stylus is actively laying ink
    /// (not merely down/hovering): suppresses/ends the duster.</summary>
    public PalmPhase Observe(ToolKind tool, int contactCount,
                             double maxContactSize, bool stylusWriting,
                             double centroidX, double centroidY)
    {
        if (contactCount <= 0)
        {
            Phase = PalmPhase.Idle;
            _travel = 0;
            _hasCentroid = false;
            return Phase;
        }

        if (stylusWriting)
        {
            // Writing wins: a resting hand must not erase. Caller commits
            // any rub already erased as one undo unit.
            Phase = PalmPhase.Idle;
            _travel = 0;
            _hasCentroid = false;
            return Phase;
        }

        if (Phase == PalmPhase.Erasing)
        {
            // Keep erasing until the hand fully lifts, even at 1 finger.
            _lastCx = centroidX; _lastCy = centroidY; _hasCentroid = true;
            return Phase;
        }

        if (!PalmLogic.IsCandidate(contactCount, maxContactSize, tool))
        {
            Phase = PalmPhase.Idle;
            _travel = 0;
            _hasCentroid = false;
            return Phase;
        }

        if (Phase == PalmPhase.Idle)
        {
            ToolBefore = tool;
            _travel = 0;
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
        }
        _lastContactCount = contactCount;
        _lastCx = centroidX; _lastCy = centroidY; _hasCentroid = true;

        bool immediate = contactCount >= PalmLogic.PalmContactCount
                         || (contactCount >= 2
                             && maxContactSize >= PalmLogic.HugeContactSize);
        if (immediate || _travel >= PalmLogic.RubTravelDip)
            Phase = PalmPhase.Erasing;
        return Phase;
    }

    /// <summary>Hand lifted: back to idle; the selected tool (pen) is
    /// exactly as it was before the rub.</summary>
    public ToolKind Lift()
    {
        Phase = PalmPhase.Idle;
        _travel = 0;
        _hasCentroid = false;
        return ToolBefore;
    }

    public void Reset() => Lift();
}
