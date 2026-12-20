using System.Windows;
using System.Windows.Media;

namespace AhsAnnotate.Controls;

/// <summary>Small board-duster glyph shown only while the hand is
/// actively erasing. No ring/circle feedback anywhere.</summary>
internal static class DusterGlyph
{
    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c); b.Freeze(); return b;
    }

    private static readonly Brush Body = Frozen(Color.FromRgb(0x8B, 0x5E, 0x34));
    private static readonly Brush BodyTop = Frozen(Color.FromRgb(0xA9, 0x74, 0x43));
    private static readonly Brush Felt = Frozen(Color.FromRgb(0x47, 0x55, 0x69));
    private static readonly Brush Edge = Frozen(Color.FromArgb(200, 0x1E, 0x29, 0x3B));
    private static readonly Pen EdgePen = MakePen();
    private static Pen MakePen()
    {
        var p = new Pen(Edge, 1.4); p.Freeze(); return p;
    }

    public static void Draw(DrawingContext dc, Point centre, double radiusDip)
    {
        double w = Math.Clamp(radiusDip * 2.2, 42, 110);
        double h = w * 0.62;
        double x = centre.X - w / 2, y = centre.Y - h / 2;
        double feltH = h * 0.34;
        // Felt pad (bottom), wooden body above with a lighter top face.
        dc.DrawRoundedRectangle(Felt, EdgePen,
            new Rect(x, y + h - feltH, w, feltH), 3, 3);
        dc.DrawRoundedRectangle(Body, EdgePen,
            new Rect(x, y, w, h - feltH + 2), 5, 5);
        dc.DrawRoundedRectangle(BodyTop, null,
            new Rect(x + 3, y + 3, w - 6, (h - feltH) * 0.42), 4, 4);
    }
}
