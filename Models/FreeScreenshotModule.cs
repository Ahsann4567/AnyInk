namespace AhsAnnotate.Models;

/// <summary>
/// Free (area) screenshot pure logic (2026-12-26): drag any
/// rectangle on the Screen overlay, the crop copies straight to
/// the clipboard, then pastes onto a new slide or the existing
/// slide where it free-scales like a shape. No WPF dependency,
/// unit-testable headlessly.
/// </summary>
public static class FreeScreenshotModule
{
    /// <summary>Smallest useful crop edge in DIP; a tap or a hair
    /// drag is a cancel, never a 1px screenshot.</summary>
    public const double MinEdgeDip = 12;

    /// <summary>Normalise a drag (any direction) to x/y/w/h,
    /// clamped inside the overlay stage.</summary>
    public static (double X, double Y, double W, double H) Normalize(
        double x1, double y1, double x2, double y2,
        double stageW, double stageH)
    {
        double x = Math.Clamp(Math.Min(x1, x2), 0, Math.Max(0, stageW));
        double y = Math.Clamp(Math.Min(y1, y2), 0, Math.Max(0, stageH));
        double r = Math.Clamp(Math.Max(x1, x2), 0, Math.Max(0, stageW));
        double b = Math.Clamp(Math.Max(y1, y2), 0, Math.Max(0, stageH));
        return (x, y, Math.Max(0, r - x), Math.Max(0, b - y));
    }

    public static bool IsUsable(double w, double h) =>
        w >= MinEdgeDip && h >= MinEdgeDip;

    /// <summary>DIP crop rect -> pixel crop rect inside a captured
    /// bitmap of pxW x pxH (overlay DIP size dipW x dipH).</summary>
    public static (int X, int Y, int W, int H) CropPixels(
        double x, double y, double w, double h,
        double dipW, double dipH, int pxW, int pxH)
    {
        double sx = dipW > 0 ? pxW / dipW : 1;
        double sy = dipH > 0 ? pxH / dipH : 1;
        int ix = Math.Clamp((int)Math.Round(x * sx), 0, Math.Max(0, pxW - 1));
        int iy = Math.Clamp((int)Math.Round(y * sy), 0, Math.Max(0, pxH - 1));
        int iw = Math.Clamp((int)Math.Round(w * sx), 1, pxW - ix);
        int ih = Math.Clamp((int)Math.Round(h * sy), 1, pxH - iy);
        return (ix, iy, iw, ih);
    }

    /// <summary>Quad (TL,TR,BR,BL page points) for pasting the
    /// crop on the existing slide: centred, aspect preserved,
    /// fits inside 84% of the page, never upscaled past the
    /// crop's natural point size (px at 96dpi -> pt).</summary>
    public static List<InkPoint> FitQuad(
        double pageW, double pageH, int imgPxW, int imgPxH)
    {
        double naturalW = Math.Max(24, imgPxW * 72.0 / 96.0);
        double naturalH = Math.Max(24, imgPxH * 72.0 / 96.0);
        double maxW = Math.Max(24, pageW * 0.84);
        double maxH = Math.Max(24, pageH * 0.84);
        double scale = Math.Min(1, Math.Min(maxW / naturalW,
                                            maxH / naturalH));
        double w = naturalW * scale, h = naturalH * scale;
        double x = (pageW - w) / 2, y = (pageH - h) / 2;
        return new List<InkPoint>
        {
            new(x, y), new(x + w, y), new(x + w, y + h), new(x, y + h)
        };
    }
}
