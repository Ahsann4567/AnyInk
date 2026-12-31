namespace AhsAnnotate.Models;

/// <summary>
/// One physical tap = exactly one button action (post-v1.0.16
/// point 1). Identity-based, NO time window: a deliberate fast
/// second tap always counts, however soon after the first.
///
/// Why buttons fired twice: dock buttons are ClickMode=Press, so
/// Click raises on press. One board tap arrives as touch/stylus
/// press (Click #1) plus the promoted mouse press (Click #2) —
/// Undo twice for one tap. The old tool-button guard used a
/// 180/700 ms window, which could also eat a genuine fast re-tap.
///
/// Rule: dedupe ONLY the same pointer's twin.
///  - A promoted mouse press (WPF reports the originating
///    stylus/touch device on it) never applies.
///  - A mouse press while a touch/stylus contact is still down
///    on the same button is that contact's promotion twin.
///  - A duplicate down for an already-down contact id is inert.
///  - Every distinct contact (new touch id, new stylus id, real
///    mouse after lift) applies exactly once.
///  - Click suppression: a press that already applied suppresses
///    its own Click (press-mode Click during the down, or the
///    release Click of a press-apply button). The pending
///    suppression is consumed by that Click, cleared by the
///    caller's dispatcher after release, and cleared by the next
///    genuine press — so keyboard/accessibility Click (no press)
///    always applies, and two taps always apply twice.
/// Pure/WPF-free for LogicTests; lives in AnyInk.Dock.dll.
/// </summary>
public enum PressFlavour { Mouse, Touch, Stylus }

public sealed class ButtonPressGate
{
    private readonly HashSet<string> _active = new();
    private bool _appliedThisCycle;
    private bool _pendingClickSuppress;
    private bool _clickCarrierFired;

    public int ActiveContacts => _active.Count;

    private static string Key(PressFlavour flavour, int id) =>
        flavour + ":" + id;

    /// <summary>True when this press is a genuine new tap and the
    /// action must apply now (press-apply buttons) or its Click
    /// may proceed (ClickMode=Press buttons). False = twin of a
    /// tap that already counted; the caller marks it handled so
    /// no second Click raises.</summary>
    public bool TryPress(PressFlavour flavour, int id,
                         bool promotedMouse = false)
    {
        if (promotedMouse) return false; // same pointer, mouse twin
        string key = Key(flavour, id);
        if (_active.Contains(key)) return false; // duplicate down
        // Board pen tap arrives as touch+stylus+mouse triple:
        // a second flavour while the first contact is still down
        // on this button is the SAME tap, never a second apply
        // (auto-switch / popover toggle report).
        if (_active.Any(k => !k.StartsWith(flavour + ":",
                                StringComparison.Ordinal)))
            return false;
        if (flavour == PressFlavour.Mouse
            && _active.Any(k => !k.StartsWith("Mouse:",
                                StringComparison.Ordinal)))
            return false; // promotion of the held touch/stylus
        _active.Add(key);
        _appliedThisCycle = true;
        _pendingClickSuppress = false; // new tap, old pending dies
        return true;
    }

    /// <summary>ClickMode=Press buttons with NO press-apply
    /// action (Fullscreen, Undo, pen tray picks): WPF raises
    /// their Click from the promoted MOUSE press, not from the
    /// touch/stylus press. Suppressing that twin (the Post16
    /// bug) killed the only Click, so fullscreen/pen options
    /// were dead on touch. Here the first promoted mouse is
    /// the Click carrier and must pass; only duplicates of it
    /// are suppressed. Genuine touch/stylus arms a new cycle.
    /// True = let this press proceed (Click may raise).</summary>
    public bool TryClickCarrierPress(PressFlavour flavour, int id,
                                     bool promotedMouse = false)
    {
        if (promotedMouse)
        {
            if (_clickCarrierFired) return false;
            _clickCarrierFired = true;
            _appliedThisCycle = true;
            return true;
        }
        string key = Key(flavour, id);
        if (_active.Contains(key)) return false;
        if (flavour != PressFlavour.Mouse
            && _active.Any(k => !k.StartsWith(flavour + ":",
                                StringComparison.Ordinal)))
            return false; // triple-flavour twin of same tap
        if (flavour == PressFlavour.Mouse
            && _active.Any(k => !k.StartsWith("Mouse:",
                                StringComparison.Ordinal)))
        {
            // Promotion twin without the stylus flag: carrier.
            if (_clickCarrierFired) return false;
            _clickCarrierFired = true;
            _appliedThisCycle = true;
            return true;
        }
        _active.Add(key);
        _appliedThisCycle = true;
        _pendingClickSuppress = false;
        // Real mouse carries its own Click; touch/stylus arms
        // a fresh cycle whose promoted mouse will carry it.
        _clickCarrierFired = flavour == PressFlavour.Mouse;
        return true;
    }

    /// <summary>Contact lifted. When the last contact of an
    /// applied cycle lifts, its release Click (if any) is the
    /// one to suppress.</summary>
    public void Release(PressFlavour flavour, int id)
    {
        _active.Remove(Key(flavour, id));
        if (_active.Count == 0 && _appliedThisCycle)
        {
            _appliedThisCycle = false;
            _pendingClickSuppress = true;
        }
    }

    /// <summary>Lost-lift cleanup (capture loss / deactivation):
    /// never leave a button wedged by a phantom contact.</summary>
    public void Reset()
    {
        _active.Clear();
        _appliedThisCycle = false;
        _pendingClickSuppress = false;
        _clickCarrierFired = false;
    }

    /// <summary>May a Click apply? No when it belongs to a press
    /// that already applied (still down: press-mode Click; or
    /// just released: pending suppression, consumed here). Yes
    /// for keyboard/accessibility Click with no press.</summary>
    public bool ClickShouldApply()
    {
        if (_appliedThisCycle) return false;
        if (_pendingClickSuppress)
        {
            _pendingClickSuppress = false;
            return false;
        }
        return true;
    }

    /// <summary>Caller clears the pending suppression just after
    /// the release input dispatched (dispatcher Background), so a
    /// later keyboard Click is never swallowed when the release
    /// Click never fired (slide-off).</summary>
    public void ClearPendingClick() => _pendingClickSuppress = false;
}

/// <summary>Tool select is idempotent: re-selecting the active
/// tool with no popover intent does nothing; a genuine second
/// tap on the active tool is the popover intent and applies.</summary>
public static class ToolSelectLogic
{
    public static bool IsNoOp(bool sameTool, bool popoverIntent) =>
        sameTool && !popoverIntent;
}

/// <summary>
/// Pen-tray pick lock (laser/highlighter -> Chinese brush
/// report): per-button gates cannot stop a twin flavour of one
/// board tap landing on the NEIGHBOURING tray button after the
/// first pick reflows/closes the popover (Highlighter and Laser
/// both sit beside Bamboo/Chinese brush). First tray pick wins
/// for the whole contact cycle: a different tray button is
/// blocked until the contact lifts (caller ReleaseAll on lift,
/// deferred past queued twin input) or a lost-lift timeout.
/// Same-button re-pick always counts; a deliberate different
/// pick after lift always counts.
/// </summary>
public sealed class TrayPickGate
{
    public const double LostLiftTimeoutMs = 700;
    private object? _winner;
    private DateTime _pickedAt = DateTime.MinValue;

    public bool TryPick(object button, DateTime now)
    {
        if (_winner != null && !ReferenceEquals(_winner, button)
            && (now - _pickedAt).TotalMilliseconds
                < LostLiftTimeoutMs)
            return false; // neighbour twin of the winning pick
        _winner = button;
        _pickedAt = now;
        return true;
    }

    /// <summary>Contact lifted: next deliberate pick, any
    /// button, counts.</summary>
    public void ReleaseAll() => _winner = null;
}
