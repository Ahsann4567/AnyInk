using System.Windows.Controls;
using AhsAnnotate.Controls;
using AhsAnnotate.Models;

namespace AhsAnnotate;

/// <summary>
/// Point 1 wiring: every dock button applies exactly once per
/// physical tap. Repeatable buttons (Undo/Redo/page/tab) keep
/// their ClickMode=Press Click as the single step; PressOnce
/// suppresses only the same pointer's promoted-mouse twin, so
/// Undo twice = two taps, never one tap counted twice, and a
/// fast intentional second tap is never eaten by a time window.
/// Tool/colour buttons press-apply through the same gate.
/// </summary>
public partial class MainWindow
{
    private readonly Dictionary<Button, ButtonPressGate> _pressGates = new();
    private bool _toolPressApplying;

    /// <summary>Wire a button once; returns its gate. With an
    /// apply action the button press-applies on genuine taps.</summary>
    private ButtonPressGate PressGateFor(
        Button button, Action<PressFlavour>? apply = null)
    {
        if (_pressGates.TryGetValue(button, out var existing))
            return existing;
        var gate = apply == null
            ? PressOnce.Wire(button)
            : PressOnce.Wire(button, apply);
        _pressGates[button] = gate;
        return gate;
    }

    /// <summary>True when a Click belongs to a press that
    /// already applied (suppress it). Keyboard/accessibility
    /// Click has no press and applies.</summary>
    private bool ToolClickIsPressRelease(object sender)
    {
        if (_toolPressApplying) return false;
        return sender is Button b
            && _pressGates.TryGetValue(b, out var gate)
            && !gate.ClickShouldApply();
    }

    private bool _dockPressWired;
    private void WireDockPressOnce()
    {
        if (_dockPressWired) return;
        _dockPressWired = true;
        foreach (Button? button in new Button?[]
                 {
                     UndoBtn, RedoBtn, PrevTabBtn, NextTabBtn,
                     AddPageToolbarBtn, PrevPageBtn, CountBtn,
                     NextPageBtn, FullscreenBtn,
                     FlipLeftBtn, FlipRightBtn,
                 })
        {
            if (button != null) PressGateFor(button);
        }
        // Zoom lock press-applies (Post16Fix7): the first
        // genuine flavour toggles once. As a click-carrier
        // button it depended on the promoted-mouse Click,
        // which on this board (finger = stylusDown pen=False)
        // could never arrive or arrive twice from sequential
        // flavours — lock looked dead / toggled back to Free.
        if (ZoomLockBtn != null)
            PressGateFor(ZoomLockBtn,
                flavour => ToggleZoomLock($"press:{flavour}"));
        DiagSvc.Log("button-press",
            "dock press-once wired (identity twin dedupe, no time window)");
    }
}
