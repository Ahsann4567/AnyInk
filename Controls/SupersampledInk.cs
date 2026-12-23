using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate.Controls;

/// <summary>
/// Supersampled ink rasterisation (v0.7.16): draws the exact same
/// vector ink geometry into a bitmap at 2-3x display resolution
/// (see <see cref="InkSupersample"/>) and returns a visual showing
/// that bitmap in the ink's local coordinates. The compositor
/// downscales it with the high-quality Fant filter, so stroke edges
/// are sharp (geometry untouched) and smooth (coverage gradient
/// instead of pixel staircase), in a single colour with no fringe:
/// the bitmap background is transparent and the ink brush is the
/// one opaque colour the vector path used.
///
/// Returns null when policy says stay vector (Tier 0 weak PC,
/// degenerate bounds, caps) — callers then use their existing
/// vector drawing unchanged. Geometry, stroke data and export are
/// never touched: this is display rasterisation only.
/// </summary>
internal static class SupersampledInk
{
    /// <summary>Device pixels per DIP on this element's monitor
    /// (1.0 when not yet connected to a presentation source).</summary>
    public static double DpiScale(Visual visual)
    {
        try
        {
            double scale = VisualTreeHelper.GetDpi(visual).PixelsPerDip;
            return double.IsFinite(scale) && scale > 0 ? scale : 1.0;
        }
        catch
        {
            return 1.0;
        }
    }

    /// <summary>
    /// Rasterise <paramref name="draw"/> (local coordinates) at
    /// supersample resolution for display at
    /// <paramref name="displayScale"/> device px per local unit.
    /// <paramref name="pixels"/> reports the bitmap size so callers
    /// can enforce the canvas budget. Null = stay vector.
    /// </summary>
    /// <param name="budgetPixels">Largest bitmap still allowed by the
    /// caller's canvas budget; bigger plans stay vector instead of
    /// allocating a raster that would immediately be discarded.</param>
    public static DrawingVisual? TryRender(
        Action<DrawingContext> draw, double displayScale,
        out long pixels, long budgetPixels = long.MaxValue)
    {
        pixels = 0;
        // Weak PC / Tier 0: vector is the final quality. Return
        // BEFORE recording, so a weak PC never outlines every
        // stroke twice just to learn it stays vector.
        if (GraphicsInfo.Profile.InkSupersampleFactor(
                GraphicsInfo.Tier) <= 1)
            return null;
        // Record once as vector to learn the exact ink bounds.
        var source = new DrawingVisual();
        using (var dc = source.RenderOpen()) draw(dc);
        var bounds = source.Drawing?.Bounds ?? Rect.Empty;
        if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
            return null;
        // Pad so the AA edge is never clipped by the bitmap border:
        // ~2 device pixels at display resolution, in local units.
        double pad = Math.Max(0.25, 2.0 / Math.Max(0.05, displayScale));
        bounds.Inflate(pad, pad);

        var plan = InkSupersample.PlanFor(
            bounds.Width, bounds.Height, displayScale, GraphicsInfo.Tier,
            GraphicsInfo.Profile.InkSupersampleFactorCap);
        if (!plan.UseBitmap || plan.Pixels > budgetPixels) return null;

        // Scale local units to bitmap pixels exactly: the bitmap
        // covers bounds, so px-per-unit derives from the plan.
        double pxPerUnit = plan.PixelWidth / bounds.Width;
        var raster = new DrawingVisual
        {
            Transform = new TransformGroup
            {
                Children =
                {
                    new TranslateTransform(-bounds.X, -bounds.Y),
                    new ScaleTransform(pxPerUnit, pxPerUnit),
                },
            },
        };
        using (var dc = raster.RenderOpen())
            dc.DrawDrawing(source.Drawing);
        // AA on for the raster itself: coverage at 2-3x resolution
        // is what the downscale turns into a smooth edge.
        RenderOptions.SetEdgeMode(raster, EdgeMode.Unspecified);

        var bitmap = new RenderTargetBitmap(
            plan.PixelWidth, plan.PixelHeight, 96, 96,
            PixelFormats.Pbgra32);
        bitmap.Render(raster);
        bitmap.Freeze();
        pixels = plan.Pixels;

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawImage(bitmap, bounds);
        // Fant downscale of the supersampled bitmap: this filter is
        // the whole point, never Linear (would reintroduce steps).
        RenderOptions.SetBitmapScalingMode(
            visual, BitmapScalingMode.HighQuality);
        RenderOptions.SetEdgeMode(visual, EdgeMode.Unspecified);
        return visual;
    }
}
