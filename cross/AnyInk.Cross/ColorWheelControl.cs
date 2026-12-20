using AhsAnnotate.Models;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace AnyInk.Cross;

/// <summary>Round segmented colour wheel (same maths as Windows
/// v0.7.13): 24 hues x 6 rings, dark outside to light centre,
/// white hub. One tap selects immediately.</summary>
public sealed class ColorWheelControl : Control
{
    public string SelectedHex { get; set; } = "#FFDC2626";
    public event Action<string>? ColorPicked;

    public ColorWheelControl() { Width = 190; Height = 190; }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Pick(e.GetPosition(this));
    }
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            e.Pointer.Type == PointerType.Touch)
            Pick(e.GetPosition(this));
    }

    private void Pick(Point p)
    {
        double cx = Bounds.Width / 2, cy = Bounds.Height / 2;
        double dx = p.X - cx, dy = p.Y - cy;
        double r = Math.Sqrt(dx * dx + dy * dy) / (Math.Min(cx, cy) - 2);
        double angle = Math.Atan2(dx, -dy) * 180 / Math.PI;
        var seg = ColorMath.WheelSegmentAt(angle, r);
        if (seg is { } s)
        {
            SelectedHex = ColorMath.WheelSegmentColor(s.HueIndex, s.RingIndex);
            ColorPicked?.Invoke(SelectedHex);
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        double cx = Bounds.Width / 2, cy = Bounds.Height / 2;
        double radius = Math.Min(cx, cy) - 2;
        var (selHue, selRing) = ColorMath.NearestWheelSegment(SelectedHex);
        for (int ring = 0; ring < ColorMath.WheelRings; ring++)
        {
            double outer = radius * (ColorMath.WheelCenterFraction +
                (1 - ColorMath.WheelCenterFraction) *
                (ColorMath.WheelRings - ring) / ColorMath.WheelRings);
            double inner = radius * (ColorMath.WheelCenterFraction +
                (1 - ColorMath.WheelCenterFraction) *
                (ColorMath.WheelRings - ring - 1) / ColorMath.WheelRings);
            for (int hue = 0; hue < ColorMath.WheelHues; hue++)
            {
                double a0 = (hue - 0.5) * 360.0 / ColorMath.WheelHues;
                double a1 = (hue + 0.5) * 360.0 / ColorMath.WheelHues;
                var geo = Segment(cx, cy, inner + 1, outer - 1, a0, a1);
                var brush = new SolidColorBrush(InkCanvas.Parse(
                    ColorMath.WheelSegmentColor(hue, ring)));
                bool selected = hue == selHue && ring == selRing;
                ctx.DrawGeometry(brush,
                    selected ? new Pen(Brushes.White, 3) : null, geo);
            }
        }
        ctx.DrawEllipse(Brushes.White,
            selRing < 0 ? new Pen(Brushes.Black, 2) : null,
            new Point(cx, cy), radius * ColorMath.WheelCenterFraction,
            radius * ColorMath.WheelCenterFraction);
    }

    private static StreamGeometry Segment(double cx, double cy,
        double inner, double outer, double a0Deg, double a1Deg)
    {
        Point P(double r, double deg)
        {
            double rad = deg * Math.PI / 180;
            return new Point(cx + r * Math.Sin(rad), cy - r * Math.Cos(rad));
        }
        var geo = new StreamGeometry();
        using var g = geo.Open();
        g.BeginFigure(P(outer, a0Deg), true);
        g.ArcTo(P(outer, a1Deg), new Size(outer, outer), 0, false,
                SweepDirection.Clockwise);
        g.LineTo(P(inner, a1Deg));
        g.ArcTo(P(inner, a0Deg), new Size(inner, inner), 0, false,
                SweepDirection.CounterClockwise);
        g.EndFigure(true);
        return geo;
    }
}
