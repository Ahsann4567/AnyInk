using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AhsAnnotate.Models;

namespace AhsAnnotate.Services;

/// <summary>
/// Pasted screenshot/image annotation bitmaps: frozen decode
/// cached by file name, drawn into the stroke's quad so move /
/// free-scale / rotate transform it exactly like a shape.
/// Bytes live in the page-images store (never in the autosave
/// JSON); a just-pasted crop registers its bitmap directly so
/// it shows instantly with no decode wait.
/// </summary>
public static class ImageAnnotationImage
{
    private static readonly Dictionary<string, BitmapSource?> Cache = new();
    private static readonly object Gate = new();

    public static void Register(string fileName, BitmapSource bitmap)
    {
        if (!bitmap.IsFrozen) bitmap.Freeze();
        lock (Gate) Cache[Path.GetFileName(fileName)] = bitmap;
    }

    public static BitmapSource? For(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        string name = Path.GetFileName(fileName);
        lock (Gate)
        {
            if (Cache.TryGetValue(name, out var hit)) return hit;
            BitmapSource? image = null;
            try
            {
                string? path = AnnotationStore.FindImageFile(name);
                if (path != null)
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.UriSource = new Uri(path);
                    bmp.EndInit();
                    bmp.Freeze();
                    image = bmp;
                }
            }
            catch { image = null; }
            Cache[name] = image;
            return image;
        }
    }

    /// <summary>PNG bytes for PDF export / .ink embedding.</summary>
    public static byte[]? Bytes(string? fileName)
    {
        try
        {
            string? path = AnnotationStore.FindImageFile(fileName);
            return path != null ? File.ReadAllBytes(path) : null;
        }
        catch { return null; }
    }

    /// <summary>Draw into quad TL,TR,BR,BL. False when the image
    /// file is missing (caller draws the box outline instead,
    /// never a silent blank).</summary>
    public static bool DrawQuad(DrawingContext dc, Stroke stroke,
        Func<double, double, Point> map)
    {
        if (stroke.Points.Count < 4) return false;
        var image = For(stroke.ImageFile);
        if (image == null) return false;
        var tl = map(stroke.Points[0].X, stroke.Points[0].Y);
        var tr = map(stroke.Points[1].X, stroke.Points[1].Y);
        var bl = map(stroke.Points[3].X, stroke.Points[3].Y);
        var matrix = new Matrix(
            tr.X - tl.X, tr.Y - tl.Y,
            bl.X - tl.X, bl.Y - tl.Y,
            tl.X, tl.Y);
        if (Math.Abs(matrix.Determinant) < 1e-9) return false;
        dc.PushTransform(new MatrixTransform(matrix));
        dc.DrawImage(image, new Rect(0, 0, 1, 1));
        dc.Pop();
        return true;
    }
}
