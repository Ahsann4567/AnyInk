using AhsAnnotate.Models;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace AnyInk.Cross;

/// <summary>
/// Page + ink surface. Pointer rules mirror Windows v0.7.17:
/// 1 finger writes, 2-finger rub erases only when BOTH travel
/// together (mistouch-safe), 3+ fingers erase immediately.
/// Ink is stored in page points, anchored at any size/zoom.
/// Avalonia renders via Skia (GPU AA): sharp, smooth, single colour.
/// </summary>
public sealed class InkCanvas : Control
{
    public double PageWidthPt { get; set; } = 960;
    public double PageHeightPt { get; set; } = 540;
    public Bitmap? PageBitmap { get; set; }
    public string FillColor { get; set; } = "#FFFFFFFF";
    public List<Stroke> Strokes { get; set; } = new();
    public string PageId { get; set; } = "";
    public ToolKind Tool { get; set; } = ToolKind.Pen;
    public string ColorHex { get; set; } = "#FFDC2626";
    public double Thickness { get; set; } = 2.0;
    public event Action? InkChanged;

    private sealed class Ptr
    {
        public Point Start, Now;
        public double Travel;
    }
    private readonly Dictionary<int, Ptr> _ptrs = new();
    private Stroke? _live;
    private bool _palmErase;

    private (double Scale, double Ox, double Oy) Transform()
    {
        double s = Math.Min(Bounds.Width / PageWidthPt, Bounds.Height / PageHeightPt);
        if (s <= 0 || double.IsNaN(s)) s = 1;
        return (s, (Bounds.Width - PageWidthPt * s) / 2,
                   (Bounds.Height - PageHeightPt * s) / 2);
    }
    private Point ToPage(Point p)
    {
        var (s, ox, oy) = Transform();
        return new Point((p.X - ox) / s, (p.Y - oy) / s);
    }
    private Point ToView(double x, double y)
    {
        var (s, ox, oy) = Transform();
        return new Point(ox + x * s, oy + y * s);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pos = e.GetPosition(this);
        _ptrs[e.Pointer.Id] = new Ptr { Start = pos, Now = pos };
        e.Pointer.Capture(this);
        if (_ptrs.Count >= 3)
        {
            _live = null; _palmErase = true; EraseAt(Centroid());
        }
        else if (_ptrs.Count == 2)
        {
            // Mistouch-safe: second finger alone never erases and
            // never cuts ink already committed; live stroke kept
            // only if it was established before the pair formed.
            foreach (var p in _ptrs.Values) { p.Start = p.Now; p.Travel = 0; }
            if (_live != null && _live.Points.Count < 8) _live = null;
            else CommitLive();
        }
        else if (Tool == ToolKind.Eraser) EraseAt(ToPage(pos));
        else if (Tool is ToolKind.Pen or ToolKind.Highlighter)
        {
            var pp = ToPage(pos);
            _live = new Stroke
            {
                PageId = PageId,
                Color = ColorHex,
                Width = Tool == ToolKind.Highlighter ? Thickness * 9 : Thickness,
                IsHighlighter = Tool == ToolKind.Highlighter,
                PressureSensitive = Tool == ToolKind.Pen,
                Opacity = Tool == ToolKind.Highlighter ? 0.45 : 1,
                Points = { new InkPoint(pp.X, pp.Y, Pressure(e)) },
            };
        }
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_ptrs.TryGetValue(e.Pointer.Id, out var ptr)) return;
        var pos = e.GetPosition(this);
        ptr.Travel += Math.Sqrt(Math.Pow(pos.X - ptr.Now.X, 2) +
                                Math.Pow(pos.Y - ptr.Now.Y, 2));
        ptr.Now = pos;
        if (_ptrs.Count >= 3 || _palmErase) { EraseAt(Centroid()); return; }
        if (_ptrs.Count == 2)
        {
            var ps = _ptrs.Values.ToList();
            var a = ps[0].Now - ps[0].Start;
            var b = ps[1].Now - ps[1].Start;
            double cos = (a.X * b.X + a.Y * b.Y) /
                Math.Max(1e-9, Math.Sqrt(a.X * a.X + a.Y * a.Y) *
                               Math.Sqrt(b.X * b.X + b.Y * b.Y));
            if (ps.All(p => p.Travel >= 18) && cos >= 0.5)
            { _palmErase = true; EraseAt(Centroid()); }
            return;
        }
        if (Tool == ToolKind.Eraser) EraseAt(ToPage(pos));
        else if (_live != null)
        {
            var pp = ToPage(pos);
            var last = _live.Points[^1];
            if (Math.Abs(pp.X - last.X) + Math.Abs(pp.Y - last.Y) > 0.4)
                _live.Points.Add(new InkPoint(pp.X, pp.Y, Pressure(e)));
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _ptrs.Remove(e.Pointer.Id);
        if (_ptrs.Count == 0)
        {
            CommitLive();
            _palmErase = false;
        }
        else if (_ptrs.Count < 2) _palmErase = false;
        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _ptrs.Remove(e.Pointer.Id);
        if (_ptrs.Count == 0) { CommitLive(); _palmErase = false; }
        base.OnPointerCaptureLost(e);
    }

    private static double Pressure(PointerEventArgs e)
    {
        double p = e.GetCurrentPoint(null).Properties.Pressure;
        return p > 0 ? Math.Clamp(p, 0.1, 1) : 0.5;
    }
    private Point Centroid() => ToPage(new Point(
        _ptrs.Values.Average(p => p.Now.X), _ptrs.Values.Average(p => p.Now.Y)));

    private void CommitLive()
    {
        if (_live is { Points.Count: > 0 })
        {
            Strokes.Add(_live);
            InkChanged?.Invoke();
        }
        _live = null;
    }

    /// <summary>Partial erase: split strokes at the erased span.</summary>
    public void EraseAt(Point page)
    {
        const double radius = 26;
        bool changed = false;
        var result = new List<Stroke>();
        foreach (var s in Strokes)
        {
            if (s.PageId != PageId) { result.Add(s); continue; }
            var run = new List<InkPoint>();
            void Flush()
            {
                if (run.Count > 0)
                {
                    result.Add(new Stroke
                    {
                        PageId = s.PageId, Page = s.Page, Kind = s.Kind,
                        Color = s.Color, Width = s.Width, Opacity = s.Opacity,
                        IsHighlighter = s.IsHighlighter,
                        PressureSensitive = s.PressureSensitive, Pen = s.Pen,
                        Points = new List<InkPoint>(run),
                    });
                    run.Clear();
                }
            }
            foreach (var pt in s.Points)
            {
                double d = Math.Sqrt(Math.Pow(pt.X - page.X, 2) +
                                     Math.Pow(pt.Y - page.Y, 2));
                if (d <= radius) { Flush(); changed = true; }
                else run.Add(pt);
            }
            Flush();
        }
        if (changed)
        {
            Strokes.Clear(); Strokes.AddRange(result);
            InkChanged?.Invoke();
        }
        InvalidateVisual();
    }

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        ctx.FillRectangle(Brushes.DarkSlateGray, new Rect(Bounds.Size));
        var (s, ox, oy) = Transform();
        var pageRect = new Rect(ox, oy, PageWidthPt * s, PageHeightPt * s);
        ctx.FillRectangle(new SolidColorBrush(Parse(FillColor)), pageRect);
        if (PageBitmap != null) ctx.DrawImage(PageBitmap, pageRect);
        foreach (var stroke in Strokes.Where(st => st.PageId == PageId))
            DrawStroke(ctx, stroke, s);
        if (_live != null) DrawStroke(ctx, _live, s);
    }

    private void DrawStroke(DrawingContext ctx, Stroke stroke, double scale)
    {
        if (stroke.Points.Count == 0) return;
        var color = Parse(stroke.Color);
        color = new Color((byte)(255 * stroke.EffectiveOpacity),
                          color.R, color.G, color.B);
        var brush = new SolidColorBrush(color);
        double w = Math.Max(1, stroke.Width * scale);
        var pen = new Pen(brush, w, lineCap: PenLineCap.Round,
                          lineJoin: PenLineJoin.Round);
        if (stroke.Points.Count == 1)
        {
            var p = ToView(stroke.Points[0].X, stroke.Points[0].Y);
            ctx.DrawEllipse(brush, null, p, w / 2, w / 2);
            return;
        }
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(ToView(stroke.Points[0].X, stroke.Points[0].Y), false);
            foreach (var pt in stroke.Points.Skip(1))
                g.LineTo(ToView(pt.X, pt.Y));
            g.EndFigure(false);
        }
        ctx.DrawGeometry(null, pen, geo);
    }

    public static Color Parse(string hex)
    {
        try { return Color.Parse(hex); }
        catch { return Colors.Red; }
    }
}
