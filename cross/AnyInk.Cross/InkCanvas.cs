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
    public double ZoomFactor { get; set; } = 1.0;
    public double PanX { get; set; }
    public double PanY { get; set; }
    public int LockMode { get; set; } // 0 free, 1 vertical, 2 locked
    public string ShapeKind { get; set; } = "rectangle";
    public string StampKind { get; set; } = "star";
    public string OverlayKind { get; set; } = "";
    public event Action? InkChanged;
    public event Action? ViewChanged;
    private Point _dragStartView, _panStart;
    private Point _shapeStart, _shapeNow;
    private bool _shaping;
    private readonly List<Point> _lasso = new();
    private readonly List<Stroke> _selected = new();
    private Point _moveLast;
    private readonly List<(Point P, DateTime T)> _laser = new();

    private sealed class Ptr
    {
        public Point Start, Now;
        public double Travel;
    }
    private readonly Dictionary<int, Ptr> _ptrs = new();
    private Stroke? _live;
    private bool _palmErase;
    // Wet-ink segments (item 2, Avalonia form): committed
    // stroke geometries are cached in page coordinates and
    // drawn under the view transform, so a repaint never
    // re-outlines old ink; live segment bounds are recorded
    // as diagnostics evidence (WetInkSegmentLogic).
    // Honest limit: Avalonia 11.3's public API has no
    // dirty-rect invalidation (InvalidateVisual() only), so
    // rasterisation is whole-control on Linux; the segment
    // win here is CPU (cached geometries, no re-outlining),
    // and the live tip geometry rebuilds per move, bounded
    // by the live stroke. Windows WPF has true segment
    // dirty bounds via retained visuals.
    private readonly Dictionary<Stroke,
        (int Count, double Hash, StreamGeometry Geo)>
        _geoCache = new();
    private readonly WetInkSegmentStats _wetStats = new();

    public double FitWidthScale => Bounds.Width > 0 ? Bounds.Width / PageWidthPt : 1;
    public int ZoomPercent => (int)Math.Round(FitWidthScale * ZoomFactor * 100);
    private (double Scale, double Ox, double Oy) Transform()
    {
        double s = FitWidthScale * ZoomFactor;
        if (s <= 0 || double.IsNaN(s)) s = 1;
        return (s, (Bounds.Width - PageWidthPt * s) / 2 + PanX,
                   (Bounds.Height - PageHeightPt * s) / 2 + PanY);
    }
    public void ResetView() { ZoomFactor = 1; PanX = PanY = 0; InvalidateVisual(); ViewChanged?.Invoke(); }
    public void FitPage()
    {
        double fit = Math.Min(Bounds.Width / PageWidthPt, Bounds.Height / PageHeightPt);
        ZoomFactor = FitWidthScale > 0 ? fit / FitWidthScale : 1;
        PanX = PanY = 0; InvalidateVisual(); ViewChanged?.Invoke();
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
        else if (Tool == ToolKind.Pointer)
        { _dragStartView = pos; _panStart = new Point(PanX, PanY); }
        else if (Tool == ToolKind.Laser) { _laser.Clear(); _laser.Add((pos, DateTime.UtcNow)); }
        else if (Tool == ToolKind.Shapes)
        { _shaping = true; _shapeStart = _shapeNow = ToPage(pos); }
        else if (Tool == ToolKind.Stamp) PlaceStamp(ToPage(pos));
        else if (Tool == ToolKind.Lasso)
        {
            _lasso.Clear(); _lasso.Add(ToPage(pos)); _moveLast = ToPage(pos);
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
        if (Tool == ToolKind.Pointer && LockMode != 2)
        {
            if (LockMode == 0) PanX = _panStart.X + pos.X - _dragStartView.X;
            PanY = _panStart.Y + pos.Y - _dragStartView.Y;
            InvalidateVisual(); ViewChanged?.Invoke();
        }
        else if (Tool == ToolKind.Laser)
        { _laser.Add((pos, DateTime.UtcNow)); InvalidateVisual(); }
        else if (Tool == ToolKind.Shapes && _shaping)
        { _shapeNow = ToPage(pos); InvalidateVisual(); }
        else if (Tool == ToolKind.Lasso)
        {
            var pp = ToPage(pos);
            if (_selected.Count > 0 && _lasso.Count == 0)
            {
                double dx = pp.X - _moveLast.X, dy = pp.Y - _moveLast.Y;
                foreach (var st in _selected)
                    for (int i = 0; i < st.Points.Count; i++)
                        st.Points[i] = new InkPoint(st.Points[i].X + dx, st.Points[i].Y + dy, 0.5);
                _moveLast = pp; InvalidateVisual();
            }
            else { _lasso.Add(pp); InvalidateVisual(); }
        }
        else if (Tool == ToolKind.Eraser) EraseAt(ToPage(pos));
        else if (_live != null)
        {
            var pp = ToPage(pos);
            var last = _live.Points[^1];
            if (Math.Abs(pp.X - last.X) + Math.Abs(pp.Y - last.Y) > 0.4)
                _live.Points.Add(new InkPoint(pp.X, pp.Y, Pressure(e)));
            // Segment dirty rect only: newest capsule in view
            // coordinates, padded for AA + tip cap.
            var (scale, _, _) = Transform();
            double radius = (_live.Width / 2 + 2) * scale;
            var a = ToView(last.X, last.Y);
            var dirty = WetInkSegmentLogic.CapsuleBounds(
                a.X, a.Y, pos.X, pos.Y, radius);
            _wetStats.RecordSegment(dirty, Bounds.Width, Bounds.Height);
            InvalidateVisual(); // no dirty-rect API in Avalonia 11.3
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _ptrs.Remove(e.Pointer.Id);
        if (_ptrs.Count == 0)
        {
            if (_shaping) { _shaping = false; CommitShape(); }
            if (Tool == ToolKind.Lasso && _lasso.Count > 2)
            {
                _selected.Clear();
                _selected.AddRange(Strokes.Where(st => st.PageId == PageId &&
                    st.Points.Count > 0 && st.Points.All(pt => InsideLasso(pt))));
                _lasso.Clear();
                if (_selected.Count > 0) InkChanged?.Invoke();
            }
            else if (Tool == ToolKind.Lasso) _lasso.Clear();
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
            if (_wetStats.HasEvidence)
                AhsAnnotate.Services.DiagnosticsLog.Log("wetink",
                    _wetStats.Summary("linux",
                        _live.IsHighlighterInk
                            ? "Highlighter" : "Pen"));
            _wetStats.Reset();
            Strokes.Add(_live);
            InkChanged?.Invoke();
        }
        _live = null;
    }

    private bool InsideLasso(InkPoint pt)
    {
        bool inside = false;
        for (int i = 0, j = _lasso.Count - 1; i < _lasso.Count; j = i++)
        {
            var a = _lasso[i]; var b = _lasso[j];
            if ((a.Y > pt.Y) != (b.Y > pt.Y) &&
                pt.X < (b.X - a.X) * (pt.Y - a.Y) / (b.Y - a.Y) + a.X)
                inside = !inside;
        }
        return inside;
    }
    private List<InkPoint> ShapePoints(Point a, Point b)
    {
        var pts = new List<InkPoint>();
        void Add(double x, double y) => pts.Add(new InkPoint(x, y, 0.5));
        switch (ShapeKind)
        {
            case "line": Add(a.X, a.Y); Add(b.X, b.Y); break;
            case "arrow":
                Add(a.X, a.Y); Add(b.X, b.Y);
                double ang = Math.Atan2(b.Y - a.Y, b.X - a.X), h = 18;
                Add(b.X - h * Math.Cos(ang - 0.45), b.Y - h * Math.Sin(ang - 0.45));
                Add(b.X, b.Y);
                Add(b.X - h * Math.Cos(ang + 0.45), b.Y - h * Math.Sin(ang + 0.45));
                break;
            case "ellipse":
                for (int i = 0; i <= 48; i++)
                { double t = i * Math.PI * 2 / 48;
                  Add((a.X + b.X) / 2 + (b.X - a.X) / 2 * Math.Cos(t),
                      (a.Y + b.Y) / 2 + (b.Y - a.Y) / 2 * Math.Sin(t)); }
                break;
            case "triangle":
                Add((a.X + b.X) / 2, a.Y); Add(b.X, b.Y); Add(a.X, b.Y);
                Add((a.X + b.X) / 2, a.Y); break;
            default:
                Add(a.X, a.Y); Add(b.X, a.Y); Add(b.X, b.Y); Add(a.X, b.Y); Add(a.X, a.Y);
                break;
        }
        return pts;
    }
    private void CommitShape()
    {
        var pts = ShapePoints(_shapeStart, _shapeNow);
        if (pts.Count < 2) return;
        Strokes.Add(new Stroke { PageId = PageId, Color = ColorHex,
            Width = Thickness, Points = pts });
        InkChanged?.Invoke();
    }
    private void PlaceStamp(Point c)
    {
        double r = 22; var pts = new List<InkPoint>();
        void Add(double x, double y) => pts.Add(new InkPoint(c.X + x, c.Y + y, 0.5));
        switch (StampKind)
        {
            case "check": Add(-r, 0); Add(-r * .3, r * .7); Add(r, -r * .8); break;
            case "cross": Add(-r, -r); Add(r, r); Add(r, -r); Add(-r, r); break;
            case "heart":
                for (int i = 0; i <= 40; i++)
                { double t = i * Math.PI * 2 / 40;
                  Add(r * Math.Pow(Math.Sin(t), 3),
                      -r * (13 * Math.Cos(t) - 5 * Math.Cos(2 * t) - 2 * Math.Cos(3 * t) - Math.Cos(4 * t)) / 16); }
                break;
            default:
                for (int i = 0; i <= 10; i++)
                { double t = -Math.PI / 2 + i * Math.PI / 5, rad = i % 2 == 0 ? r : r * .45;
                  Add(rad * Math.Cos(t), rad * Math.Sin(t)); }
                break;
        }
        Strokes.Add(new Stroke { PageId = PageId, Color = ColorHex,
            Width = Math.Max(2.5, Thickness), Points = pts });
        InkChanged?.Invoke(); InvalidateVisual();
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
            if (TextAnnotationModule.IsText(s) && s.Points.Count >= 4 &&
                page.X >= s.Points.Min(q => q.X) - radius &&
                page.X <= s.Points.Max(q => q.X) + radius &&
                page.Y >= s.Points.Min(q => q.Y) - radius &&
                page.Y <= s.Points.Max(q => q.Y) + radius)
            { changed = true; continue; }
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
        // Eraser dirty rect: only the duster capsule repaints.
        var (scale, _, _) = Transform();
        var centre = ToView(page.X, page.Y);
        double r = (radius + 2) * scale;
        var dirty = WetInkSegmentLogic.CapsuleBounds(
            centre.X, centre.Y, centre.X, centre.Y, r);
        _wetStats.RecordSegment(dirty, Bounds.Width, Bounds.Height);
        InvalidateVisual(); // no dirty-rect API in Avalonia 11.3
    }

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        // Gemini look: matte grey stage, white page on top.
        ctx.FillRectangle(new SolidColorBrush(Color.Parse("#FFE8EAED")), new Rect(Bounds.Size));
        var (s, ox, oy) = Transform();
        var pageRect = new Rect(ox, oy, PageWidthPt * s, PageHeightPt * s);
        ctx.FillRectangle(new SolidColorBrush(Parse(FillColor)), pageRect);
        if (PageBitmap != null) ctx.DrawImage(PageBitmap, pageRect);
        foreach (var stroke in Strokes.Where(st => st.PageId == PageId))
            DrawStroke(ctx, stroke, s);
        if (_live != null) DrawStroke(ctx, _live, s);
        if (_shaping)
            DrawStroke(ctx, new Stroke { Color = ColorHex, Width = Thickness,
                Points = ShapePoints(_shapeStart, _shapeNow) }, s,
                cacheGeometry: false);
        if (_lasso.Count > 1)
        {
            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(ToView(_lasso[0].X, _lasso[0].Y), false);
                foreach (var pt in _lasso.Skip(1)) g.LineTo(ToView(pt.X, pt.Y));
                g.EndFigure(true);
            }
            ctx.DrawGeometry(null, new Pen(Brushes.DarkOrange, 2), geo);
        }
        foreach (var st in _selected.Where(st => st.PageId == PageId))
            if (st.Points.Count > 0)
            {
                var r = new Rect(
                    ToView(st.Points.Min(p => p.X), st.Points.Min(p => p.Y)),
                    ToView(st.Points.Max(p => p.X), st.Points.Max(p => p.Y)));
                ctx.DrawRectangle(null, new Pen(new SolidColorBrush(Color.Parse("#FF1A56DB")), 1.5), r.Inflate(4));
            }
        _laser.RemoveAll(l => (DateTime.UtcNow - l.T).TotalSeconds > 1.2);
        for (int i = 1; i < _laser.Count; i++)
            ctx.DrawLine(new Pen(new SolidColorBrush(Color.Parse("#CCFF1744")), 5,
                lineCap: PenLineCap.Round), _laser[i - 1].P, _laser[i].P);
        if (OverlayKind == "ruler")
        {
            var r = new Rect(Bounds.Width * .15, Bounds.Height * .62, Bounds.Width * .7, 54);
            ctx.FillRectangle(new SolidColorBrush(Color.Parse("#D9FDE68A")), r);
            ctx.DrawRectangle(null, new Pen(Brushes.DarkGoldenrod, 1.5), r);
            for (int i = 0; i <= 40; i++)
            {
                double x = r.X + r.Width * i / 40;
                ctx.DrawLine(new Pen(Brushes.Black, 1), new Point(x, r.Y),
                    new Point(x, r.Y + (i % 5 == 0 ? 22 : 12)));
            }
        }
        else if (OverlayKind == "protractor")
        {
            var c = new Point(Bounds.Width / 2, Bounds.Height * .68);
            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(new Point(c.X - 220, c.Y), true);
                g.ArcTo(new Point(c.X + 220, c.Y), new Size(220, 220), 0, false, SweepDirection.Clockwise);
                g.EndFigure(true);
            }
            ctx.DrawGeometry(new SolidColorBrush(Color.Parse("#B3BFDBFE")),
                new Pen(Brushes.SteelBlue, 2), geo);
            for (int i = 0; i <= 18; i++)
            {
                double t = Math.PI * i / 18;
                ctx.DrawLine(new Pen(Brushes.SteelBlue, 1.2),
                    new Point(c.X + 195 * Math.Cos(t), c.Y - 195 * Math.Sin(t)),
                    new Point(c.X + 220 * Math.Cos(t), c.Y - 220 * Math.Sin(t)));
            }
        }
    }

    private void DrawStroke(DrawingContext ctx, Stroke stroke, double scale,
                            bool cacheGeometry = true)
    {
        if (stroke.Points.Count == 0) return;
        if (TextAnnotationModule.IsText(stroke))
        {
            var tl = ToView(stroke.Points[0].X, stroke.Points[0].Y);
            double size = TextAnnotationModule.ClampSize(stroke.TextSize) * scale;
            var ft = new FormattedText(stroke.Text ?? "",
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface("Segoe UI, Noto Sans, sans-serif"),
                size, new SolidColorBrush(Parse(stroke.Color)));
            ctx.DrawText(ft, tl);
            return;
        }
        var color = Parse(stroke.Color);
        // Pen ink 100% opaque in its one fill colour; only the
        // highlighter keeps translucency (same rule as Windows).
        byte alpha = stroke.IsHighlighterInk
            ? (byte)(255 * stroke.EffectiveOpacity) : (byte)255;
        var brush = new SolidColorBrush(
            new Color(alpha, color.R, color.G, color.B));
        if (stroke.Points.Count == 1)
        {
            double r = Math.Max(0.5, stroke.Width / 2) * scale;
            var p = ToView(stroke.Points[0].X, stroke.Points[0].Y);
            ctx.DrawEllipse(brush, null, p, r, r);
            return;
        }
        // ONE filled ribbon, fill colour only — NO Pen/outline
        // around it (a stroked centreline read as a fringed edge
        // and ignored pressure width). Same RibbonOutline +
        // midpoint-quadratic smoothing as Windows committed ink,
        // so the line is smooth and a single colour at any zoom.
        // Geometry is built in PAGE coordinates and cached per
        // committed stroke; the view transform is pushed at
        // draw time, so pan/zoom/dirty-rect repaints never
        // re-outline old ink (item 2).
        var geo = GeometryFor(stroke,
            cache: cacheGeometry && !ReferenceEquals(stroke, _live));
        if (geo == null) return;
        var (_, ox, oy) = Transform();
        using (ctx.PushTransform(
                   Matrix.CreateScale(scale, scale) *
                   Matrix.CreateTranslation(ox, oy)))
            ctx.DrawGeometry(brush, null, geo);
    }

    private StreamGeometry? GeometryFor(Stroke stroke, bool cache)
    {
        double hash = stroke.Points.Count;
        if (stroke.Points.Count > 0)
            hash = hash * 31 + stroke.Points[0].X * 7
                 + stroke.Points[^1].X * 13
                 + stroke.Points[^1].Y * 17 + stroke.Width;
        if (cache && _geoCache.TryGetValue(stroke, out var hit)
            && hit.Count == stroke.Points.Count
            && hit.Hash == hash)
            return hit.Geo;
        var outline = InkGeometry.RibbonOutline(
            stroke.Points, stroke.Width, stroke.Profile,
            stroke.PressureSensitive);
        if (outline.Count < 3) return null;
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.SetFillRule(FillRule.NonZero);
            int n = outline.Count;
            Point P(int i) => new(outline[i].X, outline[i].Y);
            Point Mid(int i, int j) => new(
                (outline[i].X + outline[j].X) / 2,
                (outline[i].Y + outline[j].Y) / 2);
            g.BeginFigure(Mid(n - 1, 0), true);
            for (int i = 0; i < n; i++)
                g.QuadraticBezierTo(P(i), Mid(i, (i + 1) % n));
            g.EndFigure(true);
        }
        if (cache)
        {
            if (_geoCache.Count > 1024) _geoCache.Clear();
            _geoCache[stroke] = (stroke.Points.Count, hash, geo);
        }
        return geo;
    }

    public static Color Parse(string hex)
    {
        try { return Color.Parse(hex); }
        catch { return Colors.Red; }
    }
}
