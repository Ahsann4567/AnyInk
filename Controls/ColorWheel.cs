using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using AhsAnnotate.Models;

namespace AhsAnnotate.Controls;

/// <summary>
/// Segmented round colour wheel (v0.7.13), like a printed colour fan:
/// 24 hues around, 6 rings, dark on the outside gradually light toward
/// the white centre hub. One tap/click on a segment selects that exact
/// colour immediately (dragging across segments keeps picking); the
/// selected segment carries a bold white ring. Brightness slider still
/// fine-adjusts (and reaches black/grey from the hub). Used by pen,
/// highlighter, shape and page-colour palettes alike.
/// </summary>
public sealed class ColorWheel : FrameworkElement
{
    public double Hue { get; private set; }        // 0..360
    public double Saturation { get; private set; } // 0..1
    public double Brightness { get; private set; } = 1; // 0..1

    private string _currentHex = "#FFFFFFFF";
    private (int Hue, int Ring)? _lastPicked;

    /// <summary>Raised immediately when a segment is tapped/dragged over.</summary>
    public event Action<string>? ColorPicked;

    public string CurrentHex => _currentHex;

    public void SetColor(string hex)
    {
        string? parsed = ColorMath.ParseHex(hex);
        if (parsed == null || parsed == _currentHex) return;
        _currentHex = parsed;
        var (_, r, g, b) = ColorMath.SplitHex(parsed);
        var (h, s, v) = ColorMath.RgbToHsv(r, g, b);
        if (s > 0.02) Hue = h; // keep hue for greys/black/white
        Saturation = s;
        Brightness = Math.Max(0.02, v);
        InvalidateVisual();
    }

    public void SetBrightness(double value)
    {
        double clamped = Math.Clamp(value, 0.02, 1);
        if (Math.Abs(clamped - Brightness) < 0.0001) return;
        Brightness = clamped;
        var (r, g, b) = ColorMath.HsvToRgb(Hue, Saturation, Brightness);
        _currentHex = ColorMath.ToHex(r, g, b);
        InvalidateVisual();
    }

    private double Radius => Math.Min(ActualWidth, ActualHeight) / 2 - 4;
    private Point Center => new(ActualWidth / 2, ActualHeight / 2);

    // Point on the wheel: angle clockwise from top (0 = top/red).
    private static Point Polar(Point center, double radius, double angleFromTopDeg)
    {
        double rad = (angleFromTopDeg - 90) * Math.PI / 180;
        return new Point(center.X + Math.Cos(rad) * radius,
                         center.Y + Math.Sin(rad) * radius);
    }

    private static StreamGeometry Sector(Point center, double innerR,
                                         double outerR, double startDeg,
                                         double endDeg)
    {
        var geo = new StreamGeometry();
        using var ctx = geo.Open();
        ctx.BeginFigure(Polar(center, innerR, startDeg), true, true);
        ctx.LineTo(Polar(center, outerR, startDeg), true, false);
        ctx.ArcTo(Polar(center, outerR, endDeg),
                  new Size(outerR, outerR), 0, false,
                  SweepDirection.Clockwise, true, false);
        ctx.LineTo(Polar(center, innerR, endDeg), true, false);
        ctx.ArcTo(Polar(center, innerR, startDeg),
                  new Size(innerR, innerR), 0, false,
                  SweepDirection.Counterclockwise, true, false);
        geo.Freeze();
        return geo;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double radius = Radius;
        if (radius <= 8) return;
        var center = Center;
        double hubR = radius * ColorMath.WheelCenterFraction;
        double ringW = (radius - hubR) / ColorMath.WheelRings;
        double step = 360.0 / ColorMath.WheelHues;
        var selected = ColorMath.NearestWheelSegment(_currentHex);

        // Soft shadow for a tactile feel.
        dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(80, 0, 0, 0)), null,
            new Point(center.X + 2, center.Y + 5), radius, radius);

        for (int ring = 0; ring < ColorMath.WheelRings; ring++)
        {
            // Ring 0 outermost (dark) .. innermost lightest.
            double outerR = radius - ring * ringW;
            double innerR = outerR - ringW;
            for (int hue = 0; hue < ColorMath.WheelHues; hue++)
            {
                var (_, r, g, b) = ColorMath.SplitHex(
                    ColorMath.WheelSegmentColor(hue, ring));
                double mid = hue * step;
                var geo = Sector(center, innerR + 0.8, outerR - 0.8,
                                 mid - step / 2 + 0.7, mid + step / 2 - 0.7);
                dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(r, g, b)),
                                null, geo);
            }
        }

        // White centre hub.
        dc.DrawEllipse(Brushes.White,
            new Pen(new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)), 1),
            center, hubR - 0.8, hubR - 0.8);

        // Selected segment: bold white ring with dark edge, unmistakable.
        if (selected.RingIndex < 0)
        {
            dc.DrawEllipse(null, new Pen(Brushes.Black, 4.6),
                           center, hubR - 1, hubR - 1);
            dc.DrawEllipse(null, new Pen(Brushes.White, 2.6),
                           center, hubR - 1, hubR - 1);
        }
        else
        {
            double outerR = radius - selected.RingIndex * ringW;
            double innerR = outerR - ringW;
            double mid = selected.HueIndex * step;
            var geo = Sector(center, innerR + 1.2, outerR - 1.2,
                             mid - step / 2 + 1.0, mid + step / 2 - 1.0);
            dc.DrawGeometry(null, new Pen(Brushes.Black, 4.6), geo);
            dc.DrawGeometry(null, new Pen(Brushes.White, 2.6), geo);
        }

        // Outer rim + gloss.
        dc.DrawEllipse(null,
            new Pen(new SolidColorBrush(Color.FromArgb(110, 255, 255, 255)), 1.2),
            center, radius, radius);
        dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)), null,
            new Point(center.X - radius * 0.34, center.Y - radius * 0.46),
            radius * 0.5, radius * 0.26);
    }

    private bool _dragging;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _dragging = true;
        _lastPicked = null;
        CaptureMouse();
        Pick(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragging && e.LeftButton == MouseButtonState.Pressed)
            Pick(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        _dragging = false;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    // Touch directly (smartboard finger): same instant segment pick.
    protected override void OnTouchDown(TouchEventArgs e)
    {
        base.OnTouchDown(e);
        _dragging = true;
        _lastPicked = null;
        e.TouchDevice.Capture(this);
        Pick(e.GetTouchPoint(this).Position);
        e.Handled = true;
    }

    protected override void OnTouchMove(TouchEventArgs e)
    {
        base.OnTouchMove(e);
        if (_dragging) Pick(e.GetTouchPoint(this).Position);
        e.Handled = true;
    }

    protected override void OnTouchUp(TouchEventArgs e)
    {
        base.OnTouchUp(e);
        _dragging = false;
        e.TouchDevice.Capture(null);
        e.Handled = true;
    }

    private void Pick(Point pos)
    {
        var center = Center;
        double dx = pos.X - center.X, dy = pos.Y - center.Y;
        double radius = Math.Max(1, Radius);
        double fraction = Math.Sqrt(dx * dx + dy * dy) / radius;
        double angleFromTop = Math.Atan2(dx, -dy) * 180 / Math.PI;
        var segment = ColorMath.WheelSegmentAt(angleFromTop, fraction);
        if (segment == null) return; // outside the wheel: no pick
        if (_lastPicked == segment.Value) return; // same segment, already applied
        _lastPicked = segment.Value;
        string hex = ColorMath.WheelSegmentColor(
            segment.Value.HueIndex, segment.Value.RingIndex);
        SetColor(hex);
        ColorPicked?.Invoke(hex); // immediate, like the old grid click
    }
}
