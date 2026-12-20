namespace AhsAnnotate.Models;

/// <summary>Which input flavour owns the current drag.</summary>
public enum PointerOwner { None, Touch, Mouse, Stylus }

/// <summary>
/// One pointer-owner rule (v0.7.3, pure): the first contact owns
/// the stroke whatever flavour the board reports it as. Boards
/// report one finger as touch + promoted stylus + promoted mouse
/// in board-dependent order; whichever arrives first starts the
/// stroke, a later touch event ADOPTS it (touch moves are the
/// complete path), and promoted events from the non-owner are
/// ignored instead of ending/restarting the stroke (the
/// dot-line-dot hand-writing failure). A real pen always wins
/// over a finger.
/// </summary>
public sealed class PointerOwnership
{
    public PointerOwner Owner { get; private set; } = PointerOwner.None;
    public bool IsOwned => Owner != PointerOwner.None;

    /// <summary>Claim for a new drag. False when another flavour
    /// already owns it (promoted duplicate: ignore).</summary>
    public bool TryClaim(PointerOwner flavour)
    {
        if (Owner == PointerOwner.None || Owner == flavour)
        {
            Owner = flavour;
            return true;
        }
        return false;
    }

    /// <summary>Touch arriving after its own promoted mouse/stylus
    /// event already started the stroke: touch takes ownership
    /// without restarting, so the middle of the path is kept.</summary>
    public bool AdoptByTouch()
    {
        if (Owner is PointerOwner.Mouse or PointerOwner.Stylus)
        {
            Owner = PointerOwner.Touch;
            return true;
        }
        return Owner == PointerOwner.Touch;
    }

    /// <summary>Real pen landing while a finger writes: pen wins,
    /// caller commits the finger ink first.</summary>
    public void TakeOverByPen() => Owner = PointerOwner.Stylus;

    public void Release() => Owner = PointerOwner.None;
}
