using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AhsAnnotate.Models;
using AhsAnnotate.Services;
using AhsAnnotate.Foundation;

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
///
/// Threading (2026-12-27, ink worker): the expensive half —
/// recording the ribbon geometry, outlining/simplifying it and
/// rasterising the 2-3x bitmap — is <see cref="PreparePolish"/>,
/// which may run on the dedicated STA ink worker thread
/// (Models/InkWorkerThread) instead of the UI thread. Everything
/// it returns is frozen (bitmap) or a value (bounds/pixels), so
/// it crosses threads safely; the UI thread then only wraps the
/// frozen bitmap in a DrawingVisual (<see cref="WrapPrepared"/>)
/// and swaps it into the visual tree in a budgeted slice.
/// <see cref="TryRender"/> keeps the old synchronous contract
/// (prepare + wrap on the calling thread) for callers that need
/// the visual now (select-edit refresh, screen overlay); the
/// page canvas's deferred polish goes through the worker.
/// </summary>
internal static class SupersampledInk
{
    // Foundation graphics service (item 3), cached once.
    private static IGraphicsService? _graphicsSvc;
    private static IGraphicsService GraphicsSvc =>
        _graphicsSvc ??=
            AnyInkServices.Resolve<IGraphicsService>();

    /// <summary>Worker-prepared polish: frozen bitmap plus where
    /// it sits in local (page/screen) coordinates. Safe to hand
    /// from the worker thread to the UI thread.</summary>
    internal sealed record PreparedPolish(
        RenderTargetBitmap Bitmap, Rect Bounds, long Pixels);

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
    /// Synchronous: runs on the calling (UI) thread.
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
        if (GraphicsSvc.Profile.InkSupersampleFactor(
                GraphicsSvc.Tier) <= 1)
            return null;
        var prepared = PreparePolish(
            draw, displayScale, budgetPixels,
            GraphicsSvc.Tier,
            GraphicsSvc.Profile.InkSupersampleFactorCap);
        if (prepared == null) return null;
        pixels = prepared.Pixels;
        return WrapPrepared(prepared);
    }

    /// <summary>
    /// The heavy half of polish, thread-portable: record
    /// <paramref name="draw"/> into a freezable DrawingGroup
    /// (never a DrawingVisual, which has thread affinity), plan
    /// the bitmap from its exact bounds, rasterise at
    /// supersample resolution and freeze the bitmap. Tier and
    /// factor cap are captured by the caller on the UI thread
    /// (render capability / live profile must not be read from
    /// the worker), as is the remaining canvas pixel budget.
    /// Null = stay vector (same policy as TryRender). May throw
    /// on driver/WIC failure: the worker adapter catches and
    /// falls back to the synchronous idle path for that stroke.
    /// </summary>
    internal static PreparedPolish? PreparePolish(
        Action<DrawingContext> draw, double displayScale,
        long budgetPixels, int tier, double factorCapProfile)
    {
        if (InkSupersample.EffectiveFactor(tier, factorCapProfile) <= 1)
            return null;
        // Record once as vector to learn the exact ink bounds.
        var source = new DrawingGroup();
        // Detached group inherits no canvas TextOptions:
        // force grayscale AA so polished text cannot
        // rasterise with ClearType colour fringe.
        TextOptions.SetTextRenderingMode(
            source, TextRenderingMode.Grayscale);
        TextOptions.SetTextHintingMode(
            source, TextHintingMode.Animated);
        using (var dc = source.Open()) draw(dc);
        var bounds = source.Bounds;
        if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
            return null;
        if (source.CanFreeze) source.Freeze();
        // Pad so the AA edge is never clipped by the bitmap border:
        // ~2 device pixels at display resolution, in local units.
        double pad = Math.Max(0.25, 2.0 / Math.Max(0.05, displayScale));
        bounds.Inflate(pad, pad);

        // Cap by display scale: total raster ~12px/pt max.
        // Trial2: at fit-width on UHD (displayScale ~6) the
        // old 9 ceiling left only ~1.5x supersample and the
        // edge read as an RGB side line; 12 gives ~2x.
        double factorCap = Math.Min(
            factorCapProfile,
            Math.Max(1.0, 12.0 / Math.Max(0.05, displayScale)));
        var plan = InkSupersample.PlanFor(
            bounds.Width, bounds.Height, displayScale, tier,
            factorCap);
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
            dc.DrawDrawing(source);
        // AA on for the raster itself: coverage at 2-3x resolution
        // is what the downscale turns into a smooth edge.
        RenderOptions.SetEdgeMode(raster, EdgeMode.Unspecified);

        var bitmap = new RenderTargetBitmap(
            plan.PixelWidth, plan.PixelHeight, 96, 96,
            PixelFormats.Pbgra32);
        bitmap.Render(raster);
        bitmap.Freeze();
        return new PreparedPolish(bitmap, bounds, plan.Pixels);
    }

    /// <summary>UI-thread half: wrap a frozen worker-prepared
    /// bitmap in its display visual. Cheap (one DrawImage
    /// record); the Fant downscale happens in the compositor.</summary>
    internal static DrawingVisual WrapPrepared(PreparedPolish prepared)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawImage(prepared.Bitmap, prepared.Bounds);
        // Fant downscale of the supersampled bitmap: this filter is
        // the whole point, never Linear (would reintroduce steps).
        RenderOptions.SetBitmapScalingMode(
            visual, BitmapScalingMode.HighQuality);
        RenderOptions.SetEdgeMode(visual, EdgeMode.Unspecified);
        return visual;
    }
}
