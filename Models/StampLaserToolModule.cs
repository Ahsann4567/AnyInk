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

    /// <summary>Stamp-pen trail spacing (trial21): stickers sit
    /// about one sticker-width apart along the pen path, never
    /// closer than the twin-dedupe radius, never absurdly far.</summary>
    public static double TrailSpacingDip(double stampHalfPage,
                                         double viewScale)
    {
        double half = InkPalette.ClampStampSize(stampHalfPage);
        double scale = double.IsFinite(viewScale) && viewScale > 0
            ? viewScale : 1.0;
        return Math.Clamp(half * scale * 1.8, 18.0, 96.0);
    }

    public static bool ShouldTrailPlace(double lastX, double lastY,
                                        double x, double y,
                                        double spacingDip)
    {
        double dx = x - lastX, dy = y - lastY;
        return dx * dx + dy * dy >= spacingDip * spacingDip;
    }

    public ToolPressOutcome Press(InputFlavour f, int id) =>
        Session.Press(f, id);
    public bool Release(InputFlavour f, int id) => Session.Release(f, id);
    public void Cancel() => Session.Cancel();
}
