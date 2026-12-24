namespace AhsAnnotate.Models;

/// <summary>
/// Double-click/double-tap detection for existing shapes only.
/// One tap selects/moves; a second tap on the same shape inside
/// the window arms the selection action bar. Duplicate input
/// flavours at nearly the same instant/place do not count as
/// the second tap (board sends touch + promoted mouse twins).
/// </summary>
public sealed class SelectionDoubleTapModule
{
    public const double WindowMs = 500;
    public const double RadiusDip = 56;
    public const double TwinMs = 80;

    private Stroke? _last;
    private double _lastMs = double.NegativeInfinity;
    private double _lastX, _lastY;

    /// <returns>true exactly on the second genuine tap.</returns>
    public bool Register(Stroke stroke, double nowMs,
                         double x, double y)
    {
        double dt = nowMs - _lastMs;
        double dx = x - _lastX, dy = y - _lastY;
        bool same = ReferenceEquals(_last, stroke);
        bool near = dx * dx + dy * dy <= RadiusDip * RadiusDip;
        if (same && near && dt >= TwinMs && dt <= WindowMs)
        {
            Reset();
            return true;
        }
        // Twin flavour of the first tap: keep first timestamp.
        if (!(same && near && dt < TwinMs))
        {
            _last = stroke; _lastMs = nowMs; _lastX = x; _lastY = y;
        }
        return false;
    }

    public void Reset()
    {
        _last = null;
        _lastMs = double.NegativeInfinity;
    }
}
