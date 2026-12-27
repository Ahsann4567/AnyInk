using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AhsAnnotate.Models;
using AhsAnnotate.Foundation;

namespace AhsAnnotate.Services;

/// <summary>
/// Real 3D subject icons (Microsoft Fluent Emoji, MIT — see
/// About/Acknowledgements): decoded once per shape id from the
/// lazy AnyInk.SubjectShapes.dll pack, frozen, cached. Drawing
/// is one affine-mapped image into the shape's quad (move /
/// resize / rotate / flip / free-distort all follow), so weak
/// PCs pay no per-frame decode or vector cost.
/// </summary>
public static class SubjectIconImage
{
    private static readonly Dictionary<string, BitmapImage?> Cache = new();
    private static readonly object Gate = new();

    public static BitmapImage? For(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (Gate)
        {
            if (Cache.TryGetValue(id, out var hit)) return hit;
            BitmapImage? image = null;
            try
            {
                var bytes = AnyInkServices
                    .Resolve<ISubjectShapesService>()
                    .IconBytes(id);
                if (bytes is { Length: > 0 })
                {
                    image = new BitmapImage();
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.StreamSource = new MemoryStream(bytes);
                    image.EndInit();
                    image.Freeze();
                }
            }
            catch { image = null; }
            Cache[id] = image;
            return image;
        }
    }

    /// <summary>Draw the icon into quad TL,TR,BR,BL (screen or
    /// export coordinates). False when no icon (vector fallback).</summary>
    public static bool DrawQuad(DrawingContext dc, Stroke stroke,
        Func<double, double, Point> map)
    {
        if (stroke.Points.Count < 4) return false;
        var image = For(stroke.SubjectShapeId);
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
