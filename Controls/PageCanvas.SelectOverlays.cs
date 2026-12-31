using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate.Controls;

// Safe-coding separation (2026-12-24): this partial owns ONLY
// the tool area named in the file. Shared core (fields, view
// transform, rendering surface, undo events) stays in
// PageCanvas.cs; per-tool rules/state live in Models/*ToolModule.cs.
// Exact text move from the former monolith: behaviour unchanged.
public sealed partial class PageCanvas
{
    /// <summary>Selection bounds in stage DIP (for the floating
    /// Duplicate/Delete/Done icons at the shape's right corner).</summary>
    public Rect? SelectionScreenBounds()
    {
        if (SelectionBoundsPage() is not { } b) return null;
        var p0 = PageToScreen(b.MinX, b.MinY);
        var p1 = PageToScreen(b.MaxX, b.MaxY);
        return new Rect(p0.X - 6, p0.Y - 6,
                        Math.Max(4, p1.X - p0.X + 12),
                        Math.Max(4, p1.Y - p0.Y + 12));
    }

    private (double MinX, double MinY, double MaxX, double MaxY)? SelectionBoundsPage()
    {
        if (_selected.Count == 0) return null;
        if (_selBoundsCacheValid) return _selBoundsCache;
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var s in _selected)
        {
            var b = ShapeSvc.Bounds(s);
            minX = Math.Min(minX, b.MinX); minY = Math.Min(minY, b.MinY);
            maxX = Math.Max(maxX, b.MaxX); maxY = Math.Max(maxY, b.MaxY);
        }
        _selBoundsCache = (minX, minY, maxX, maxY);
        _selBoundsCacheValid = true;
        _selBoundsMoveDx = _moveTotalDx;
        _selBoundsMoveDy = _moveTotalDy;
        return _selBoundsCache;
    }

    private void DrawSelection(DrawingContext dc)
    {
        var accent = new SolidColorBrush(Color.FromRgb(79, 70, 229));
        if (_drag == DragMode.SelectLasso && _lassoPoints.Count >= 2)
        {
            // Freeform lasso loop: dashed outline + soft fill, closing
            // back to the start so the circled area is obvious.
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(PageToScreen(_lassoPoints[0].X, _lassoPoints[0].Y),
                                true, true);
                ctx.PolyLineTo(_lassoPoints.Skip(1)
                    .Select(p => PageToScreen(p.X, p.Y)).ToList(), true, false);
            }
            geo.Freeze();
            var pen = new Pen(accent, 1.6) { DashStyle = DashStyles.Dash };
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(36, 79, 70, 229)),
                            pen, geo);
        }
        if (_drag == DragMode.SelectRect)
        {
            var p0 = PageToScreen(Math.Min(_selectRectStart.X, _selectRectCurrent.X),
                                  Math.Min(_selectRectStart.Y, _selectRectCurrent.Y));
            var p1 = PageToScreen(Math.Max(_selectRectStart.X, _selectRectCurrent.X),
                                  Math.Max(_selectRectStart.Y, _selectRectCurrent.Y));
            var pen = new Pen(accent, 1.4) { DashStyle = DashStyles.Dash };
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(36, 79, 70, 229)), pen,
                             new Rect(p0, p1));
        }

        // Polygon/fill-region vertex dots (drag to edit).
        if (_selected.Count == 1 &&
            _selected[0].Kind is ShapeKind.Polygon or ShapeKind.FillRegion)
        {
            foreach (var pt in _selected[0].Points)
            {
                var at = PageToScreen(pt.X, pt.Y);
                dc.DrawEllipse(Brushes.White,
                    new Pen(accent, 2), at, 6, 6);
            }
        }
        if (_tableLine is { } line && Strokes.Contains(line.Stroke))
        {
            // Only the clicked line is selected: accent overlay on
            // that line alone, grip dots at ends + middle.
            var seg = ShapeSvc.TableLineSegment(
                line.Stroke, line.IsRow, line.Index);
            var a = PageToScreen(seg.X1, seg.Y1);
            var bpt = PageToScreen(seg.X2, seg.Y2);
            dc.DrawLine(new Pen(accent, 4) { StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round }, a, bpt);
            foreach (var grip in new[] { a, bpt,
                         new Point((a.X + bpt.X) / 2, (a.Y + bpt.Y) / 2) })
                dc.DrawEllipse(Brushes.White, new Pen(accent, 1.8),
                               grip, 6, 6);
        }

        if (SelectionBoundsPage() is { } b)
        {
            var p0 = PageToScreen(b.MinX, b.MinY);
            var p1 = PageToScreen(b.MaxX, b.MaxY);
            var rect = new Rect(p0.X - 6, p0.Y - 6, Math.Max(4, p1.X - p0.X + 12), Math.Max(4, p1.Y - p0.Y + 12));
            var pen = new Pen(accent, 1.6) { DashStyle = DashStyles.Dash };
            dc.DrawRectangle(null, pen, rect);
            // Corner handles + rotate handle above top centre.
            // Shape/image: white-box free-transform corners as
            // before. Ink/annotation: round uniform-resize
            // handles only — no distortion white box (tester).
            var quadPts = new[] { rect.TopLeft, rect.TopRight,
                                  rect.BottomRight, rect.BottomLeft };
            // Shape boundary per teacher image: 4 corner squares
            // (scale whole), 4 side-middle circles (resize that
            // side), top round rotate handle below.
            bool freeHandles = FreeTransformModule.CanFree(_selected)
                || (_selected.Count > 0
                    && _selected.All(st => st.IsShape));
            foreach (var corner in quadPts)
                if (freeHandles)
                    dc.DrawRectangle(Brushes.White,
                        new Pen(accent, 1.6),
                        new Rect(corner.X - 8, corner.Y - 8, 16, 16));
                else
                    dc.DrawEllipse(Brushes.White,
                        new Pen(accent, 1.8), corner, 8, 8);
            // Edge-midpoint side dots: shape selections always
            // (resize that side only), free selections as before.
            if (FreeTransformModule.CanFree(_selected)
                || (_selected.Count > 0
                    && _selected.All(st => st.IsShape)))
                for (int i = 0; i < 4; i++)
                {
                    var mid = new Point(
                        (quadPts[i].X + quadPts[(i + 1) % 4].X) / 2,
                        (quadPts[i].Y + quadPts[(i + 1) % 4].Y) / 2);
                    dc.DrawEllipse(Brushes.White, new Pen(accent, 1.6),
                        mid, 7, 7);
                }
            // Live distorted quad outline while free-dragging.
            if (_drag == DragMode.SelectFree && _freeQuad != null)
            {
                var qpen = new Pen(accent, 1.8);
                for (int i = 0; i < 4; i++)
                {
                    var qa = PageToScreen(_freeQuad[i].X, _freeQuad[i].Y);
                    var qb = PageToScreen(
                        _freeQuad[(i + 1) % 4].X, _freeQuad[(i + 1) % 4].Y);
                    dc.DrawLine(qpen, qa, qb);
                    dc.DrawRectangle(accent, null,
                        new Rect(qa.X - 6, qa.Y - 6, 12, 12));
                }
            }
            var rot = new Point((rect.Left + rect.Right) / 2, rect.Top - 30);
            dc.DrawLine(new Pen(accent, 1.4), new Point(rot.X, rect.Top), rot);
            dc.DrawEllipse(Brushes.White, new Pen(accent, 1.6), rot, 10, 10);
            dc.DrawEllipse(accent, null, rot, 3, 3);
        }
    }

    private void DrawOverlays(DrawingContext dc)
    {
        DrawPalmFeedback(dc);
        DrawGeometryOverlays(dc);
        if (_protractorVisible) DrawProtractor(dc);
        if (_rulerVisible) DrawRuler(dc);
        DrawLaser(dc);
    }

    /// <summary>Esc handling: dismisses geometry overlays first.
    /// Returns true when something was dismissed.</summary>
    public bool DismissOverlays()
    {
        // Compass cancel also restores the previous tool (one-shot).
        bool any = CancelCompass() || DismissGeometryOverlays();
        if (_rulerVisible) { _rulerVisible = false; any = true; }
        if (_protractorVisible) { _protractorVisible = false; any = true; }
        if (any) InvalidateVisual();
        return any;
    }

    private void DrawRuler(DrawingContext dc)
    {
        dc.PushTransform(new TranslateTransform(_rulerCenter.X, _rulerCenter.Y));
        dc.PushTransform(new RotateTransform(_rulerAngleDeg));

        // Roller scale like the photo: white/cream plastic, INCH scale
        // along the top edge, CM scale along the bottom, soft shadow,
        // bevel highlight and a red centre line.
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(75, 0, 0, 0)), null,
            new Rect(-RulerLength / 2 + 3, -RulerWidth / 2 + 6, RulerLength, RulerWidth), 6, 6);
        var body = new LinearGradientBrush(
            Color.FromArgb(242, 255, 255, 255), Color.FromArgb(232, 226, 232, 240), 90);
        body.Freeze();
        var edge = new Pen(new SolidColorBrush(Color.FromArgb(240, 100, 116, 139)), 1.5);
        edge.Freeze();
        dc.DrawRoundedRectangle(body, edge,
            new Rect(-RulerLength / 2, -RulerWidth / 2, RulerLength, RulerWidth), 6, 6);
        dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)), 1.8),
            new Point(-RulerLength / 2 + 6, -RulerWidth / 2 + 2.5),
            new Point(RulerLength / 2 - 6, -RulerWidth / 2 + 2.5));
        // Red centre line (roller scales carry one for parallel work).
        dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(200, 220, 38, 38)), 1.4),
            new Point(-RulerLength / 2 + 8, 0), new Point(RulerLength / 2 - 8, 0));

        var tickPen = new Pen(new SolidColorBrush(Color.FromArgb(235, 30, 41, 59)), 1);
        tickPen.Freeze();
        var textBrush = new SolidColorBrush(Color.FromArgb(235, 30, 41, 59));
        textBrush.Freeze();
        // Inch ticks along the top edge (96 DIP per inch, 1/8 steps).
        for (double inch = 0; inch * 96 <= RulerLength - 16; inch += 0.125)
        {
            double x = -RulerLength / 2 + 8 + inch * 96;
            bool whole = Math.Abs(inch - Math.Round(inch)) < 0.01;
            bool half = Math.Abs(inch * 2 - Math.Round(inch * 2)) < 0.01;
            dc.DrawLine(tickPen, new Point(x, -RulerWidth / 2),
                        new Point(x, -RulerWidth / 2 + (whole ? 14 : half ? 10 : 6.5)));
            if (whole && inch > 0)
                DrawSmallText(dc, ((int)inch).ToString(), new Point(x - 4, -RulerWidth / 2 + 15), textBrush, 9.5);
        }
        // Centimetre/mm ticks along the bottom edge (37.795 DIP per cm).
        for (double cm = 0; cm * 37.795 <= RulerLength - 16; cm += 0.5)
        {
            double x = -RulerLength / 2 + 8 + cm * 37.795;
            bool whole = Math.Abs(cm - Math.Round(cm)) < 0.01;
            dc.DrawLine(tickPen, new Point(x, RulerWidth / 2),
                        new Point(x, RulerWidth / 2 - (whole ? 14 : 8)));
            if (whole && cm > 0)
                DrawSmallText(dc, ((int)cm).ToString(), new Point(x - 4, RulerWidth / 2 - 25), textBrush, 9.5);
        }
        DrawSmallText(dc, "INCH", new Point(-RulerLength / 2 + 8, -RulerWidth / 2 + 15), textBrush, 8.5);
        DrawSmallText(dc, "CM", new Point(-RulerLength / 2 + 8, RulerWidth / 2 - 25), textBrush, 8.5);
        DrawSmallText(dc, $"{((_rulerAngleDeg % 360) + 360) % 360:0}°",
            new Point(RulerLength / 2 - 42, -9), textBrush, 11);

        // Rotate handle at the right end (large touch target).
        dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(80, 0, 0, 0)), null,
            new Point(RulerLength / 2 + 20, 3.5), 14, 14);
        dc.DrawEllipse(Brushes.White, edge, new Point(RulerLength / 2 + 18, 0), 14, 14);
        DrawSmallText(dc, "⟳", new Point(RulerLength / 2 + 11, -10), textBrush, 15);

        dc.Pop();
        dc.Pop();
    }

    private void DrawProtractor(DrawingContext dc)
    {
        // Yellow translucent protractor like the photo: outer 0-180
        // scale, inner reverse scale, degree numbers, inner cut-out
        // semicircle and centre crosshair.
        var centre = _protractorCenter;
        double radius = ProtractorRadius;
        // Single overlay only: no offset shadow copy (board report:
        // double protractor) and rotation about the hub.
        dc.PushTransform(new RotateTransform(_protractorAngleDeg, centre.X, centre.Y));
        var body = new LinearGradientBrush(
            Color.FromArgb(205, 253, 224, 71), Color.FromArgb(185, 250, 204, 21), 90);
        body.Freeze();
        var edge = new Pen(new SolidColorBrush(Color.FromArgb(240, 202, 138, 4)), 1.8);
        edge.Freeze();


        // Body with inner cut-out (EvenOdd: outer + inner semicircle).
        var bodyGeo = new StreamGeometry { FillRule = FillRule.EvenOdd };
        using (var ctx = bodyGeo.Open())
        {
            ctx.BeginFigure(new Point(centre.X - radius, centre.Y), true, true);
            ctx.ArcTo(new Point(centre.X + radius, centre.Y), new Size(radius, radius),
                0, false, SweepDirection.Clockwise, true, false);
            double inner = radius * 0.52;
            ctx.BeginFigure(new Point(centre.X - inner, centre.Y), true, true);
            ctx.ArcTo(new Point(centre.X + inner, centre.Y), new Size(inner, inner),
                0, false, SweepDirection.Clockwise, true, false);
        }
        bodyGeo.Freeze();
        dc.DrawGeometry(body, edge, bodyGeo);

        var tickPen = new Pen(new SolidColorBrush(Color.FromArgb(235, 113, 63, 18)), 1);
        tickPen.Freeze();
        var textBrush = new SolidColorBrush(Color.FromArgb(240, 113, 63, 18));
        textBrush.Freeze();
        for (int deg = 0; deg <= 180; deg += 5)
        {
            double rad = deg * Math.PI / 180;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);
            bool ten = deg % 10 == 0;
            // Outer scale ticks.
            dc.DrawLine(tickPen,
                new Point(centre.X - cos * (radius - (ten ? 16 : 10)),
                          centre.Y - sin * (radius - (ten ? 16 : 10))),
                new Point(centre.X - cos * radius, centre.Y - sin * radius));
            // Inner reverse-scale ticks.
            double innerR = radius * 0.62;
            dc.DrawLine(tickPen,
                new Point(centre.X - cos * innerR, centre.Y - sin * innerR),
                new Point(centre.X - cos * (innerR + (ten ? 12 : 7)),
                          centre.Y - sin * (innerR + (ten ? 12 : 7))));
            if (ten)
            {
                // Outer numbers 0..180 left-to-right, inner numbers
                // reversed, like a real protractor.
                var outerLabel = new Point(
                    centre.X - cos * (radius - 30) - (deg >= 100 ? 11 : 7),
                    centre.Y - sin * (radius - 30) - 7);
                DrawSmallText(dc, deg.ToString(), outerLabel, textBrush, 10.5);
                var innerLabel = new Point(
                    centre.X - cos * (radius * 0.62 + 24) - (180 - deg >= 100 ? 10 : 6),
                    centre.Y - sin * (radius * 0.62 + 24) - 6);
                DrawSmallText(dc, (180 - deg).ToString(), innerLabel, textBrush, 9);
            }
        }
        // Baseline + centre crosshair + drag hub.
        dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(220, 113, 63, 18)), 1.6),
            new Point(centre.X - radius, centre.Y), new Point(centre.X + radius, centre.Y));
        dc.DrawLine(tickPen, new Point(centre.X - 14, centre.Y), new Point(centre.X + 14, centre.Y));
        dc.DrawLine(tickPen, new Point(centre.X, centre.Y - 14), new Point(centre.X, centre.Y + 6));
        dc.DrawEllipse(Brushes.White, edge, centre, 10, 10);
        dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(202, 138, 4)), null, centre, 3, 3);
        DrawSmallText(dc, "PROTRACTOR", new Point(centre.X - 34, centre.Y - radius * 0.40),
            textBrush, 9.5);
        // Rotate handle above arc, large touch target.
        var handle = new Point(centre.X, centre.Y - ProtractorModule.RotateHandleOffsetDip);
        dc.DrawLine(edge, new Point(centre.X, centre.Y - radius), handle);
        dc.DrawEllipse(Brushes.White, edge, handle, 16, 16);
        DrawSmallText(dc, "⟳", new Point(handle.X - 8, handle.Y - 11), textBrush, 16);
        DrawSmallText(dc, $"{ProtractorModule.NormalizeAngle(_protractorAngleDeg):0}°",
            new Point(handle.X + 20, handle.Y - 8), textBrush, 11);
        dc.Pop();
    }

    private void DrawLaser(DrawingContext dc)
    {
        if (_laser.Count == 0) return;
        var now = DateTime.UtcNow;
        for (int i = 1; i < _laser.Count; i++)
        {
            double age = (now - _laser[i].At).TotalMilliseconds;
            byte alpha = (byte)Math.Clamp(255 * (1 - age / 900), 0, 255);
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(alpha, 239, 68, 68)), 3.4)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            dc.DrawLine(pen, _laser[i - 1].Pos, _laser[i].Pos);
        }
        var head = _laser[^1].Pos;
        double headAge = (now - _laser[^1].At).TotalMilliseconds;
        byte headAlpha = (byte)Math.Clamp(255 * (1 - headAge / 900), 0, 255);
        dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(
            (byte)(headAlpha * 90 / 255), 239, 68, 68)), null, head, 11, 11);
        dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(
            headAlpha, 239, 68, 68)), null, head, 5, 5);
    }

    private static void DrawSmallText(DrawingContext dc, string text, Point at, Brush brush, double size)
    {
        var ft = new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush,
            Application.Current?.MainWindow is { } mw ? VisualTreeHelper.GetDpi(mw).PixelsPerDip : 1.0);
        dc.DrawText(ft, at);
    }

    // ----- Ruler helpers -----

    private Point RulerLocal(Point screen)
    {
        double rad = -_rulerAngleDeg * Math.PI / 180;
        double dx = screen.X - _rulerCenter.X, dy = screen.Y - _rulerCenter.Y;
        return new Point(dx * Math.Cos(rad) - dy * Math.Sin(rad),
                         dx * Math.Sin(rad) + dy * Math.Cos(rad));
    }

    private Point RulerToScreen(Point local)
    {
        double rad = _rulerAngleDeg * Math.PI / 180;
        return new Point(_rulerCenter.X + local.X * Math.Cos(rad) - local.Y * Math.Sin(rad),
                         _rulerCenter.Y + local.X * Math.Sin(rad) + local.Y * Math.Cos(rad));
    }

    private bool NearRulerRotateHandle(Point screen) =>
        _rulerVisible && (screen - RulerToScreen(new Point(RulerLength / 2 + 18, 0))).Length <= 15;

    private bool InsideRulerBody(Point screen)
    {
        if (!_rulerVisible) return false;
        var l = RulerLocal(screen);
        return Math.Abs(l.X) <= RulerLength / 2 && Math.Abs(l.Y) < RulerWidth / 2 - 10;
    }

    /// <summary>All overlay edges the pen can snap to (screen DIP):
    /// roller-scale long edges plus geometry-box edges.</summary>
    private List<(Point A, Point B)> SnapSegments()
    {
        var segments = new List<(Point, Point)>();
        if (_rulerVisible)
        {
            foreach (double edge in new[] { -RulerWidth / 2, RulerWidth / 2 })
                segments.Add((RulerToScreen(new Point(-RulerLength / 2, edge)),
                              RulerToScreen(new Point(RulerLength / 2, edge))));
        }
        segments.AddRange(GeometrySnapSegments());
        return segments;
    }

    /// <summary>If the pen starts within 16 DIP of an overlay edge,
    /// remember that edge so the stroke glues to it (straight lines
    /// along ruler / set square / drafter, like real geometry work).</summary>
    private bool TryBeginEdgeSnap(Point screen)
    {
        _snapSegment = null;
        double best = 16;
        foreach (var seg in SnapSegments())
        {
            var (_, dist) = GeometrySvc.ProjectOnSegment(
                screen.X, screen.Y, seg.A.X, seg.A.Y, seg.B.X, seg.B.Y);
            if (dist < best)
            {
                best = dist;
                _snapSegment = seg;
            }
        }
        return _snapSegment != null;
    }

    private Point SnapToEdge(Point screen)
    {
        if (_snapSegment is not { } seg) return screen;
        var (point, _) = GeometrySvc.ProjectOnSegment(
            screen.X, screen.Y, seg.A.X, seg.A.Y, seg.B.X, seg.B.Y);
        return new Point(point.X, point.Y);
    }

    // ----- Mouse input -----

    private double PressureOf(MouseEventArgs e)
    {
        try
        {
            if (e.StylusDevice != null)
            {
                var points = e.StylusDevice.GetStylusPoints(this);
                if (points.Count > 0)
                    return Math.Clamp(points[^1].PressureFactor, 0.05, 1.0);
            }
        }
        catch { /* mouse fallback below */ }
        return 0.5;
    }

}
