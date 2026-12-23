namespace AhsAnnotate.Models;

/// <summary>
/// Slider drag maths (pure). Root cause of "click works, drag
/// does not" on the board: a finger landing on the TRACK (not
/// the thumb) is captured by the template's RepeatButton, which
/// jumps the value once (IsMoveToPoint) and then swallows every
/// move — the thumb never follows the finger. The fix owns the
/// whole drag in code: press anywhere, capture, and map the
/// finger position to a value on every move. This is that map:
/// the thumb centre travels [thumb/2, width-thumb/2], matching
/// the template's 15 DIP track inset + 30 DIP thumb.
/// </summary>
public static class SliderLogic
{
    public const double ThumbDip = 30;

    public static double ValueFromPosition(
        double x, double width, double minimum, double maximum,
        bool snapToTick, double tickFrequency)
    {
        if (!double.IsFinite(x) || !double.IsFinite(width)
            || width <= ThumbDip || maximum <= minimum)
            return minimum;
        double t = (x - ThumbDip / 2) / (width - ThumbDip);
        t = Math.Clamp(t, 0, 1);
        double value = minimum + t * (maximum - minimum);
        if (snapToTick && tickFrequency > 0)
            value = minimum + Math.Round(
                (value - minimum) / tickFrequency) * tickFrequency;
        return Math.Clamp(value, minimum, maximum);
    }
}
