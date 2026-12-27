namespace AhsAnnotate.Models;

/// <summary>
/// Weak-PC slide-change / page-scroll speed policy (user point
/// 2026-12-24 16:51: slide change and page up/down scroll must
/// be fast on the weak PC). Pure, headless-tested.
///
/// Targets: a prefetched neighbour swaps in under
/// <see cref="InstantThresholdMs"/> ms (one frame or two); a
/// cache miss shows a preview first, never waits for full DPI.
/// Wheel page changes accumulate delta (trackpads send small
/// deltas) with a short cooldown, instead of the old flat
/// 350 ms ignore window that made fast scrolling feel stuck.
/// </summary>
public static class SlideSpeedPolicy
{
    public const double InstantThresholdMs = 50;
    public const int WheelDeltaPerSlide = 120;
    public const double WheelCooldownMs = 90;
    public const double WheelStaleResetMs = 400;

    public static bool IsInstant(double elapsedMs) =>
        elapsedMs <= InstantThresholdMs;

    /// <summary>Prefetch starts at once in the background (zero
    /// added latency goal); cancellation on the next flip keeps
    /// rapid flipping from queueing useless renders, and an
    /// urgent render always outranks background prefetch.</summary>
    public static int PrefetchDelayMs(bool weakPc) => 0;

    /// <summary>Neighbour prefetch order: next first (reading
    /// direction), then previous; landscape slides also get
    /// ±2 (small bitmaps, instant double-flip), portrait pages
    /// only ±1 (big bitmaps, weak-PC memory).</summary>
    public static int[] PrefetchOrder(bool landscape) =>
        landscape ? new[] { 1, -1, 2, -2 } : new[] { 1, -1 };

    /// <summary>Weak-PC budget for ±2 landscape prefetch: only
    /// when one slide bitmap is small enough that four cached
    /// neighbours stay well inside a 4 GB machine.</summary>
    public static bool ShouldPrefetchDistance(
        int distance, bool landscape, bool weakPc,
        double estimatedBitmapBytes)
    {
        if (distance <= 1) return true;
        if (!landscape) return false;
        // Memory safety: measured RAM-weak PCs get a smaller
        // ±2 bitmap budget (crash safety, not quality —
        // neighbours still render on demand at full DPI).
        double cap = weakPc ? 8.0 * 1024 * 1024
                            : 12.0 * 1024 * 1024;
        return estimatedBitmapBytes <= cap;
    }
    /// <summary>Cache DPI tolerance: a 1-DPI wobble used to
    /// clear page+preview cache; reverse swipe waited
    /// 260-297 ms. Within 12% keep cached bitmap.</summary>
    public static bool CacheDpiCloseEnough(int cachedDpi, int dpi) =>
        cachedDpi > 0 && dpi > 0
        && Math.Abs(cachedDpi - dpi) <= Math.Max(8, dpi * 0.12);

}

/// <summary>Wheel-delta accumulator for slide changes: one
/// standard notch (120) changes one slide; small trackpad
/// deltas add up; excess carries (capped) so a fast flick can
/// flip again after the short cooldown instead of being
/// swallowed; reversing direction resets the carry.</summary>
public sealed class WheelSlideAccumulator
{
    private double _carry;
    private double _lastChangeMs = double.NegativeInfinity;
    private double _lastDeltaMs = double.NegativeInfinity;

    /// <returns>+1 next slide, -1 previous, 0 no change yet.
    /// Delta sign follows WPF: negative = scroll down = next.</returns>
    public int Add(int delta, double nowMs)
    {
        if (delta == 0) return 0;
        if (nowMs - _lastDeltaMs > SlideSpeedPolicy.WheelStaleResetMs)
            _carry = 0;
        _lastDeltaMs = nowMs;
        if (_carry != 0 && Math.Sign(delta) != Math.Sign(_carry))
            _carry = 0; // reversal: old carry must not fight back
        _carry = Math.Clamp(_carry + delta,
            -2 * SlideSpeedPolicy.WheelDeltaPerSlide,
             2 * SlideSpeedPolicy.WheelDeltaPerSlide);
        if (Math.Abs(_carry) < SlideSpeedPolicy.WheelDeltaPerSlide)
            return 0;
        if (nowMs - _lastChangeMs < SlideSpeedPolicy.WheelCooldownMs)
            return 0; // carry kept: next delta after cooldown flips
        _lastChangeMs = nowMs;
        int direction = _carry < 0 ? 1 : -1;
        _carry -= Math.Sign(_carry) *
                  SlideSpeedPolicy.WheelDeltaPerSlide;
        return direction;
    }

}
