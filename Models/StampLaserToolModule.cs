namespace AhsAnnotate.Models;

/// <summary>Stamp + laser module. Stamp: one tap, one stamp —
/// duplicate flavours at the same spot inside the window are
/// swallowed here, in stamp's own state, nowhere else.</summary>
public sealed class StampLaserToolModule
{
    public ToolSession Session { get; } = new();
    public StampKind Current { get; set; } = StampKind.Star;

    private double _lastPlacedMs = double.NegativeInfinity;
    private double _lastX, _lastY;
    public const double DedupeWindowMs = 250;
    public const double DedupeRadiusDip = 16;

    /// <summary>True = place one stamp now; false = twin press.</summary>
    public bool TryPlace(double nowMs, double x, double y)
    {
        double dx = x - _lastX, dy = y - _lastY;
        if (nowMs - _lastPlacedMs < DedupeWindowMs
            && dx * dx + dy * dy <= DedupeRadiusDip * DedupeRadiusDip)
            return false;
        _lastPlacedMs = nowMs;
        _lastX = x; _lastY = y;
        return true;
    }

    public ToolPressOutcome Press(InputFlavour f, int id) =>
        Session.Press(f, id);
    public bool Release(InputFlavour f, int id) => Session.Release(f, id);
    public void Cancel() => Session.Cancel();
}
