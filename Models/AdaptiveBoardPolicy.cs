namespace AhsAnnotate.Models;

/// <summary>Stroke-jump guard (kept from the old adaptive
/// module; the adaptive quality levels and live frame governor
/// were removed 2026-12-27: one optimized path for all PCs,
/// quality never steps down or up by machine or frame time).</summary>
public static class AdaptiveBoardPolicy
{
    /// <summary>Two-finger stroke combine guard: a move/lift
    /// farther than this from the contact's last point in one
    /// step is not handwriting (a hand cannot teleport 60 mm
    /// between samples); it is another finger reported under
    /// the same id, an alias flavour, or a lift position at
    /// the other finger/centroid. Such a jump must split the
    /// stroke, never draw a connecting line between fingers.</summary>
    public const double StrokeJumpMm = 60.0;
    public static bool IsStrokeJump(double dxDip, double dyDip,
                                    double dipPerMm)
    {
        double limit = PalmAreaModule.MmToDip(StrokeJumpMm, dipPerMm);
        return dxDip * dxDip + dyDip * dyDip > limit * limit;
    }
}
