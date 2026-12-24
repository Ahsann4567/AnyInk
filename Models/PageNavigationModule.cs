namespace AhsAnnotate.Models;

/// <summary>Page navigation module: slider drag, swipe, wheel.
/// Slider drags move the thumb live and navigate on release;
/// one swipe = one slide; wheel changes are rate-gated.</summary>
public sealed class PageNavigationModule
{
    public ToolSession Session { get; } = new();
    private double _lastWheelMs = double.NegativeInfinity;
    public const double WheelGateMs = 350;

    public bool WheelMayChangePage(double nowMs)
    {
        if (nowMs - _lastWheelMs < WheelGateMs) return false;
        _lastWheelMs = nowMs;
        return true;
    }

    /// <summary>Slider: drag shows number, release navigates.</summary>
    public static bool SliderNavigatesOnRelease => true;
    public static int SwipeSlidesPerGesture => 1;

    public void Cancel() => Session.Cancel();
}
