namespace AhsAnnotate.Models;

/// <summary>
/// Pure supersampling policy for ink rasterisation (v0.7.16).
///
/// Why: ink geometry is exact vector data, but WPF rasterises it at
/// display resolution, so a thin diagonal stroke edge lands on whole
/// device pixels and reads as a staircase on the smartboard. The fix
/// is not more geometry smoothing (that changes the stroke shape);
/// it is rasterising the SAME geometry at 2-3x display resolution
/// into a bitmap and letting the compositor downscale it with the
/// high-quality (Fant) filter. Coverage then varies smoothly across
/// the edge: sharp (geometry untouched, single colour) and smooth
/// (no pixel steps, no fringe colour).
///
/// No WPF types here so the logic tests cover it headlessly; the
/// thin WPF adapter is Controls/SupersampledInk.
/// </summary>
public static class InkSupersample
{
    /// <summary>Hard cap on one stroke bitmap's pixels (~8 MB at
    /// 4 bytes/px; trial4 halved for the 4GB fleet PC). A
    /// page-spanning stroke at high zoom reduces its factor to
    /// fit instead of allocating without bound.</summary>
    public const long MaxBitmapPixels = 2_000_000;

    /// <summary>Hard cap on one bitmap side (GPU texture limit).</summary>
    public const int MaxBitmapDimension = 8192;

    /// <summary>Total committed-ink bitmap budget per canvas
    /// (~48 MB worst case; trial4 halved — trial3 peak was
    /// 1192 MiB on the 16GB board, fleet has a 4GB PC). Beyond
    /// it new strokes fall back to plain vector rendering:
    /// identical geometry, just display-res AA.</summary>
    public const long MaxCanvasPixels = 12_000_000;

    /// <summary>Supersample factor by render tier. Tier 0 (software
    /// rendering, weak PC) returns 1 = no bitmap at all, keep the
    /// existing vector path exactly; partial GPU gets 2x, full GPU
    /// 3x. Lightweight first: never tax a weak board PC. Tier
    /// values below 0 are treated as Tier 0 (software).</summary>
    public static double FactorForTier(int tier) => tier switch
    {
        <= 0 => 1.0,
        1 => 2.0,
        _ => 3.0,
    };

    /// <summary>Tier factor capped by the hardware profile
    /// (HardwareProfile): a weak PC reporting Tier 2 (UHD iGPU,
    /// 4 GB RAM) caps at 1 = vector-only committed ink. An invalid
    /// cap never raises the factor above the tier's own.</summary>
    public static double EffectiveFactor(int tier, double factorCap) =>
        double.IsFinite(factorCap) && factorCap > 0
            ? Math.Min(FactorForTier(tier), factorCap)
            : FactorForTier(tier);

    /// <summary>One rasterisation plan: bitmap pixel size plus the
    /// effective factor actually achieved after caps. UseBitmap is
    /// false when the caller must keep plain vector rendering
    /// (Tier 0, degenerate bounds/scale, or caps crushed the factor
    /// to ~1 where a bitmap buys nothing but memory).</summary>
    public readonly record struct Plan(
        bool UseBitmap, int PixelWidth, int PixelHeight,
        double EffectiveFactor)
    {
        public long Pixels => (long)PixelWidth * PixelHeight;
    }

    private static readonly Plan Vector = new(false, 0, 0, 1.0);

    /// <summary>
    /// Plan a bitmap for ink whose local bounds are
    /// <paramref name="boundsWidth"/> x <paramref name="boundsHeight"/>
    /// (page points or screen DIP) and which will be displayed at
    /// <paramref name="displayScale"/> device pixels per local unit
    /// (view scale x DPI scale). The bitmap is factor x that size,
    /// capped by <see cref="MaxBitmapPixels"/> and
    /// <see cref="MaxBitmapDimension"/> with aspect preserved.
    /// </summary>
    public static Plan PlanFor(double boundsWidth, double boundsHeight,
                               double displayScale, int tier) =>
        PlanFor(boundsWidth, boundsHeight, displayScale, tier,
                factorCap: double.PositiveInfinity);

    /// <summary>PlanFor with a hardware-profile factor cap
    /// (weak PC cap 1 always returns the vector plan).</summary>
    public static Plan PlanFor(double boundsWidth, double boundsHeight,
                               double displayScale, int tier,
                               double factorCap)
    {
        double factor = EffectiveFactor(tier, factorCap);
        if (factor <= 1.0) return Vector;
        if (!double.IsFinite(boundsWidth) || !double.IsFinite(boundsHeight)
            || !double.IsFinite(displayScale)
            || boundsWidth <= 0 || boundsHeight <= 0 || displayScale <= 0)
            return Vector;

        double pxPerUnit = displayScale * factor;
        double w = boundsWidth * pxPerUnit;
        double h = boundsHeight * pxPerUnit;

        // Cap total pixels first (aspect preserved), then each side.
        double pixels = w * h;
        if (pixels > MaxBitmapPixels)
        {
            double shrink = Math.Sqrt(MaxBitmapPixels / pixels);
            w *= shrink;
            h *= shrink;
        }
        double side = Math.Max(w, h);
        if (side > MaxBitmapDimension)
        {
            double shrink = MaxBitmapDimension / side;
            w *= shrink;
            h *= shrink;
        }

        // Epsilon: 200 x 3.2 x 3 is 1920.0000000000002 in binary;
        // that must be a 1920px bitmap, not 1921.
        int pixelWidth = Math.Max(1, (int)Math.Ceiling(w - 1e-6));
        int pixelHeight = Math.Max(1, (int)Math.Ceiling(h - 1e-6));
        double effective = pixelWidth / (boundsWidth * displayScale);
        // Caps crushed supersampling to display resolution: a bitmap
        // would cost memory and buy no smoothness. Stay vector.
        if (effective < 1.25) return Vector;
        return new Plan(true, pixelWidth, pixelHeight, effective);
    }

    /// <summary>True when a committed-ink bitmap rendered at
    /// <paramref name="renderedScale"/> should be re-rasterised for
    /// <paramref name="currentScale"/> (zoom settled far from the
    /// scale the bitmaps were made at, so they would upscale and
    /// soften or waste memory downscaling). Within +-25% the Fant
    /// downscale/upscale is visually lossless, so no re-render.</summary>
    public static bool NeedsReRender(double renderedScale,
                                     double currentScale)
    {
        if (!double.IsFinite(renderedScale) || !double.IsFinite(currentScale)
            || renderedScale <= 0 || currentScale <= 0)
            return false;
        double ratio = currentScale / renderedScale;
        return ratio > 1.25 || ratio < 0.8;
    }
}
