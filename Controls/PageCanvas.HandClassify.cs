using System.Windows;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate.Controls;

// Point 6 (post-v1.0.16): hand touch instantly erases, single
// finger writes like a pen. This partial owns ONLY the instant
// big-contact decision + pen-near suppression; the erase
// session itself is the existing palm pipeline (PalmLaser),
// so undo/partial-erase/lift behaviour cannot diverge.
public sealed partial class PageCanvas
{
    private DateTime _penHoverUtc = DateTime.MinValue;

    /// <summary>Real pen hovering (move with no contact): the
    /// writing hand is near, touch must stay inert.</summary>
    private void NotePenHover() => _penHoverUtc = DateTime.UtcNow;

    private bool PenNearNow =>
        _realPenDown
        || (DateTime.UtcNow - _penHoverUtc).TotalMilliseconds < 350;

    /// <summary>Classify + log every hand decision so the board
    /// log shows size/shape/cluster/wipe evidence, not a guess.</summary>
    private HandIntent ClassifyHand(
        int contacts, double widthDip, double heightDip,
        double clusterSpanDip, double wipeTravelDip = 0)
    {
        var evidence = new HandEvidence(
            contacts, widthDip, heightDip, clusterSpanDip,
            wipeTravelDip, _realPenDown, PenNearNow,
            EstablishedWriter: _touchWriting
                && (DateTime.UtcNow - _liveStrokeStartedUtc)
                       .TotalMilliseconds
                   >= FingerStrokeGate.ProvisionalWindowMs);
        var intent = HandClassifyLogic.Classify(evidence);
        DiagSvc.Log("hand",
            HandClassifyLogic.Describe(evidence, intent)
            + $" tool={Tool}");
        return intent;
    }

    /// <summary>Sole big contact (side of hand / fist, either
    /// hand) starts the duster at landing — no rub proof wait,
    /// no white scribble first. Ordinary single finger returns
    /// false here and writes like a pen on the normal path.
    /// Pen down/near suppresses touch eraser entirely.</summary>
    private bool TryInstantHandErase(
        Point pos, double widthDip, double heightDip)
    {
        if (!PalmEraseEnabled || PageSwapPending || _palmActive)
            return false;
        // Every tool (Post16Fix6), stamp/sticker included.
        if (!PalmLogic.PalmEraseAllowedInTool(Tool)) return false;
        if (_geoDrag != GeoDrag.None) return false;
        if (widthDip <= 0 && heightDip <= 0) return false;
        var intent = ClassifyHand(1, widthDip, heightDip, 0);
        if (intent != HandIntent.PalmEraser) return false;
        // Established writer flattening mid-stroke never
        // converts to eraser (writing wins).
        if (_touchWriting
            && (DateTime.UtcNow - _liveStrokeStartedUtc)
                   .TotalMilliseconds
               >= FingerStrokeGate.ProvisionalWindowMs)
            return false;
        // Provisional finger ink from this same landing is the
        // hand's own mark: cancel whole, no dot left behind.
        if (_touchWriting)
        {
            double ageMs = (DateTime.UtcNow - _liveStrokeStartedUtc)
                .TotalMilliseconds;
            if (FingerStrokeGate.IsProvisional(true, ageMs, 0)
                || _contacts.Count <= 1)
                CancelTouchInk();
            else
                EndTouchInk(); // established writing commits
        }
        _palm.ObserveSinglePalm(Tool, qualified: true,
                                StylusWriting);
        if (!_palmActive) return false;
        EndToolDragForPalm();
        _inkTwoFingerInert = false;
        _touchId = null;
        _touchVelocity = new Vector(0, 0);
        _inertiaTimer.Stop();
        ArmPalmResetTimer();
        BeginEraseSession(partialOnly: true);
        _lastPalmActivityUtc = DateTime.UtcNow;
        BeginPalmRub(pos, "instant-hand");
        // Instant means erase from the landing point on the
        // first wipe sample; PalmEraseStep's rub proof is the
        // existing ~2mm gate, seeded at the landing centroid.
        DiagSvc.Log("hand",
            $"instantHandErase pos={pos} w={widthDip:0} h={heightDip:0} tool={Tool}");
        WritingStarted?.Invoke(this, EventArgs.Empty);
        PalmEraseStep();
        return true;
    }
}
