using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using AhsAnnotate.Models;

namespace AhsAnnotate.Controls;

/// <summary>
/// WPF wiring for ButtonPressGate (point 1): one physical tap
/// applies a button exactly once. The promoted mouse twin of a
/// touch/stylus press is marked handled in Preview, so a
/// ClickMode=Press button raises Click once, not twice (Undo
/// twice = once report). No time window: the next genuine tap
/// always counts. Keyboard Click is untouched.
/// </summary>
public static class PressOnce
{
    /// <summary>Suppress twin presses; the button's own Click
    /// (press-mode) is the single action.</summary>
    public static ButtonPressGate Wire(Button button)
    {
        var gate = new ButtonPressGate();
        Wire(button, gate, onGenuinePress: null);
        return gate;
    }

    /// <summary>Press-apply variant: onGenuinePress runs once
    /// per genuine tap on press; twin presses and the following
    /// Click are suppressed through the same gate.</summary>
    public static ButtonPressGate Wire(
        Button button, Action<PressFlavour> onGenuinePress)
    {
        var gate = new ButtonPressGate();
        Wire(button, gate, onGenuinePress);
        return gate;
    }

    private static void Wire(Button button, ButtonPressGate gate,
                             Action<PressFlavour>? onGenuinePress)
    {
        void Down(PressFlavour flavour, int id, bool promoted,
                  RoutedEventArgs e)
        {
            // No press-apply action: the promoted mouse is the
            // Click carrier for ClickMode=Press buttons and
            // must pass once (Post16 fullscreen/pen-tray bug).
            bool genuine = onGenuinePress == null
                ? gate.TryClickCarrierPress(flavour, id, promoted)
                : gate.TryPress(flavour, id, promoted);
            if (!genuine)
            {
                e.Handled = true; // twin: no second Click
                return;
            }
            if (!promoted) onGenuinePress?.Invoke(flavour);
        }
        void Up(PressFlavour flavour, int id)
        {
            gate.Release(flavour, id);
            // Clear pending Click suppression after this input
            // dispatched: a slide-off release Click never fires,
            // and a later keyboard Click must still apply.
            button.Dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                () => gate.ClearPendingClick());
        }
        button.AddHandler(UIElement.PreviewTouchDownEvent,
            new EventHandler<TouchEventArgs>((_, e) =>
                Down(PressFlavour.Touch, e.TouchDevice.Id, false, e)),
            handledEventsToo: true);
        button.AddHandler(UIElement.PreviewStylusDownEvent,
            new StylusDownEventHandler((_, e) =>
                Down(PressFlavour.Stylus, e.StylusDevice.Id, false, e)),
            handledEventsToo: true);
        button.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler((_, e) =>
                Down(PressFlavour.Mouse, 0,
                     promoted: e.StylusDevice != null, e)),
            handledEventsToo: true);
        button.AddHandler(UIElement.PreviewTouchUpEvent,
            new EventHandler<TouchEventArgs>((_, e) =>
                Up(PressFlavour.Touch, e.TouchDevice.Id)),
            handledEventsToo: true);
        button.AddHandler(UIElement.PreviewStylusUpEvent,
            new StylusEventHandler((_, e) =>
                Up(PressFlavour.Stylus, e.StylusDevice.Id)),
            handledEventsToo: true);
        button.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent,
            new MouseButtonEventHandler((_, e) =>
            {
                if (e.StylusDevice == null)
                    Up(PressFlavour.Mouse, 0);
            }),
            handledEventsToo: true);
        // Lost lift must never wedge the button. Deferred to
        // Background so the release Click of this same tap
        // (synchronous in the up dispatch) is judged first.
        void DeferredReset() => button.Dispatcher.BeginInvoke(
            DispatcherPriority.Background, () => gate.Reset());
        button.LostTouchCapture += (_, _) => DeferredReset();
        button.LostStylusCapture += (_, _) => DeferredReset();
        button.LostMouseCapture += (_, _) => DeferredReset();
    }
}
