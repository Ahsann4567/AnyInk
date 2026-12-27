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
    /// <summary>Queue a shape-preview paint for the next display
    /// frame. Any number of input samples between frames fold
    /// into one paint of the latest points (FrameCoalescer) —
    /// the same contract live pen ink uses, and why the pen
    /// stayed smooth on the weak PC while shapes did not.</summary>
    private void RequestShapePreview()
    {
        if (_shapePreviewFrames.Request())
            CompositionTarget.Rendering += OnShapePreviewFrame;
    }

    private void OnShapePreviewFrame(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= OnShapePreviewFrame;
        if (_shapePreviewFrames.Consume())
        {
            _lastShapePaintMs = NowMs;
            DrawLiveLayer();
        }
    }

    /// <summary>Live shape preview: DIRECT synchronous vector
    /// overlay, painted on every drag sample on every profile
    /// (weak included — no throttle, no frame coalescer, no
    /// profile gate). Screen-space geometry on a topmost visual,
    /// so neither the page transform, bitmap scaling, supersample
    /// budget nor render tier can hide it. Intelligent shapes
    /// show the live freehand path AND the currently recognised
    /// snapped shape (dashed) as it grows; recognition refreshes
    /// on a cadence (ShapePreviewLogic), the path never waits.
    /// Called on drag begin, every ShapeDragTo sample, view
    /// change, and finish/cancel to clear.</summary>
    private void DrawLiveLayer()
    {
        if (_liveStroke == null ||
            PageSizePt.Width <= 0 || _drag == DragMode.Draw)
        {
            if (_liveShapeShown)
            {
                using (_shapePreviewVisual.RenderOpen()) { }
                using (_liveShapeVisual.RenderOpen()) { }
                _liveShapeShown = false;
                _recognizedPreview = null;
                _lastRecognizeCount = 0;
                _shapeStylusId = null;
                InvalidateVisual();
            }
            return;
        }
        var stroke = _liveStroke!;
        if (stroke.Points.Count == 0) return;
        var brush = LiveBrush(1.0);
        double penWidth = Math.Max(1.0, stroke.Width * ViewScale);
        var pen = new Pen(brush, penWidth)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        pen.Freeze();
        Point Map(InkPoint pt) => PageToScreen(pt.X, pt.Y);
        using (var dc = _shapePreviewVisual.RenderOpen())
        {
            bool freePath = _liveStroke != null &&
                (IntelligentShapes ||
                stroke.Kind is ShapeKind.Freehand
                    or ShapeKind.Polyline or ShapeKind.Curve);
            if (freePath)
            {
                if (stroke.Points.Count == 1)
                {
                    double r = Math.Max(1.5, penWidth / 2);
                    dc.DrawEllipse(brush, null,
                        Map(stroke.Points[0]), r, r);
                }
                else
                {
                    var geo = new StreamGeometry();
                    using (var ctx = geo.Open())
                    {
                        ctx.BeginFigure(Map(stroke.Points[0]),
                                        false, false);
                        for (int i = 1; i < stroke.Points.Count; i++)
                            ctx.LineTo(Map(stroke.Points[i]),
                                       true, false);
                    }
                    geo.Freeze();
                    dc.DrawGeometry(null, pen, geo);
                }
                if (IntelligentShapes)
                {
                    double now = NowMs;
                    if (ShapePreviewLogic.ShouldRecognize(
                            now, _lastRecognizeMs,
                            stroke.Points.Count, _lastRecognizeCount))
                    {
                        _lastRecognizeMs = now;
                        _lastRecognizeCount = stroke.Points.Count;
                        _recognizedPreview =
                            ShapeRecognition.Recognize(stroke.Points);
                        DiagSvc.ShapeRecognized();
                    }
                    if (_recognizedPreview is { } rec)
                    {
                        var ghost = new Stroke
                        {
                            Kind = rec.Kind,
                            Color = stroke.Color,
                            Width = stroke.Width,
                            Points = { rec.A, rec.B },
                        };
                        var ghostPen = new Pen(brush, penWidth + 1.5)
                        {
                            StartLineCap = PenLineCap.Round,
                            EndLineCap = PenLineCap.Round,
                            LineJoin = PenLineJoin.Round,
                            DashStyle = new DashStyle(
                                new DoubleCollection { 4, 3 }, 0),
                        };
                        ghostPen.Freeze();
                        DrawShapeScreen(dc, ghost, ghostPen);
                    }
                }
            }
            else if (stroke.Kind == ShapeKind.Polygon && _drag == DragMode.None)
            {
                // Open draft: placed edges + hover segment +
                // vertex dots (first dot bigger = tap to close).
                for (int i = 1; i < stroke.Points.Count; i++)
                    dc.DrawLine(pen, Map(stroke.Points[i - 1]),
                                Map(stroke.Points[i]));
                if (_polygonHoverValid && stroke.Points.Count > 0)
                {
                    var hover = PageToScreen(_polygonHoverPage.X,
                                             _polygonHoverPage.Y);
                    dc.DrawLine(pen, Map(stroke.Points[^1]), hover);
                    if (stroke.Points.Count >= 3)
                        dc.DrawLine(pen, hover, Map(stroke.Points[0]));
                }
                for (int i = 0; i < stroke.Points.Count; i++)
                    dc.DrawEllipse(brush, null, Map(stroke.Points[i]),
                                   i == 0 ? 7 : 5, i == 0 ? 7 : 5);
            }
            else DrawShapeScreen(dc, stroke, pen);
        }
        _liveShapeShown = true;
        _lastShapePaintMs = NowMs;
        _diagShapePaints++;
        DiagSvc.ShapePainted();
        // Force presentation of the new bounds this frame; the
        // weak PC must not sit on a queued preview until lift.
        InvalidateVisual();
    }

    /// <summary>One shape's outline in screen coordinates
    /// (ellipse/circle as ellipse, everything else as its
    /// defining segments: rectangle, triangle, table grid...).</summary>
    private Brush? ShapeFillBrush(Stroke stroke)
    {
        if (stroke.FillColor == null ||
            !AxesGridFillModule.IsFillable(stroke.Kind)) return null;
        var (a, r, g, b) = ExportSvc.ParseColor(stroke.FillColor);
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private void DrawAxesLabels(DrawingContext dc, Stroke stroke, Pen pen)
    {
        if (stroke.Kind != ShapeKind.Axes || stroke.Points.Count < 2) return;
        var b = ShapeSvc.Bounds(stroke);
        double size = Math.Clamp(13 * ViewScale, 9, 30);
        var typeface = new Typeface(new FontFamily("Segoe UI"),
            FontStyles.Italic, FontWeights.Bold, FontStretches.Normal);
        void Label(string text, double xPt, double yPt)
        {
            var ft = new FormattedText(text,
                System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, typeface, size, pen.Brush, 1.0);
            var at = PageToScreen(xPt, yPt);
            dc.DrawText(ft, new Point(at.X - ft.Width / 2, at.Y - ft.Height / 2));
        }
        Label("X", b.MaxX + 12, b.MaxY);
        Label("Y", b.MinX, b.MinY - 12);
        Label("O", b.MinX - 11, b.MaxY + 11);
    }

    private void DrawShapeScreen(
        DrawingContext dc, Stroke stroke, Pen pen)
    {
        var fill = ShapeFillBrush(stroke);
        if (stroke.Kind is ShapeKind.Ellipse or ShapeKind.Circle)
        {
            var (cx, cy, rx, ry) = ShapeSvc.EllipseParams(stroke);
            if (rx > 0 && ry > 0)
                dc.DrawEllipse(fill, stroke.NoStroke ? null : pen, PageToScreen(cx, cy),
                               rx * ViewScale, ry * ViewScale);
            else if (stroke.Points.Count > 0)
            {
                double r = Math.Max(1.5, pen.Thickness / 2);
                dc.DrawEllipse(pen.Brush, null,
                    PageToScreen(stroke.Points[0].X,
                                 stroke.Points[0].Y), r, r);
            }
            return;
        }
        if (stroke.Kind == ShapeKind.Subject)
        {
            DrawSubjectShapeScreen(dc, stroke, pen);
            return;
        }
        if (stroke.Kind == ShapeKind.Image)
        {
            if (Services.ImageAnnotationImage.DrawQuad(dc, stroke,
                    (x, y) => PageToScreen(x, y)))
                return;
            // Missing file: fall through to the box outline.
        }
        var segs = ShapeSvc.Segments(stroke);
        if (segs.Count == 0 && stroke.Points.Count > 0)
        {
            double r = Math.Max(1.5, pen.Thickness / 2);
            dc.DrawEllipse(pen.Brush, null,
                PageToScreen(stroke.Points[0].X,
                             stroke.Points[0].Y), r, r);
            return;
        }
        if (fill != null)
        {
            var poly = AxesGridFillModule.FillPolygon(stroke);
            if (stroke.Kind == ShapeKind.FillRegion && stroke.NoStroke)
                // Cover original border under this portion only.
                poly = AxesGridFillModule.ExpandPolygon(poly,
                    Math.Max(2.0, stroke.Width));
            if (poly.Count >= 3)
            {
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(PageToScreen(poly[0].X, poly[0].Y), true, true);
                    ctx.PolyLineTo(poly.Skip(1)
                        .Select(q => PageToScreen(q.X, q.Y)).ToList(), true, false);
                }
                geo.Freeze();
                dc.DrawGeometry(fill, null, geo);
            }
        }
        if (!stroke.NoStroke)
        {
            foreach (var seg in segs)
                dc.DrawLine(pen, PageToScreen(seg.X1, seg.Y1),
                            PageToScreen(seg.X2, seg.Y2));
            DrawAxesLabels(dc, stroke, pen);
        }
    }

    /// <summary>Subject pack shape: shaded vector faces (3D look,
    /// no 3D engine). Base colour = Fill if set, else stroke
    /// colour; each face shade derives from it, so colour change
    /// restyles the whole shape. Cached primitives, plain
    /// polygons: weak PC safe.</summary>
    private void DrawSubjectShapeScreen(
        DrawingContext dc, Stroke stroke, Pen pen)
    {
        // Real 3D icon (Fluent Emoji, MIT) into the quad;
        // vector primitives are the fallback.
        if (Services.SubjectIconImage.DrawQuad(
                dc, stroke, (x, y) => PageToScreen(x, y)))
            return;
        var prims = SubjectSvc.Primitives(
            stroke.SubjectShapeId);
        if (prims.Count == 0)
        {
            foreach (var seg in ShapeSvc.Segments(stroke))
                dc.DrawLine(pen, PageToScreen(seg.X1, seg.Y1),
                            PageToScreen(seg.X2, seg.Y2));
            return;
        }
        var (a, br, bg, bb) = ExportSvc.ParseColor(
            stroke.FillColor ?? stroke.Color);
        foreach (var (prim, pts) in
                 SubjectShapeGeometry.MapToPage(stroke, prims))
        {
            if (pts.Count < 2) continue;
            var (sr, sg, sb) = SubjectShapePolicy.ShadeRgb(
                br, bg, bb, prim.Shade);
            var brush = new SolidColorBrush(
                Color.FromArgb(a, sr, sg, sb));
            brush.Freeze();
            if (prim.Closed && pts.Count >= 3)
            {
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(
                        PageToScreen(pts[0].X, pts[0].Y), true, true);
                    ctx.PolyLineTo(pts.Skip(1).Select(
                        q => PageToScreen(q.X, q.Y)).ToList(),
                        true, false);
                }
                geo.Freeze();
                dc.DrawGeometry(brush,
                    stroke.NoStroke ? null : pen, geo);
            }
            else
            {
                var linePen = new Pen(brush, pen.Thickness)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round
                };
                linePen.Freeze();
                for (int i = 1; i < pts.Count; i++)
                    dc.DrawLine(linePen,
                        PageToScreen(pts[i - 1].X, pts[i - 1].Y),
                        PageToScreen(pts[i].X, pts[i].Y));
            }
        }
    }

    /// <summary>Page-to-screen transform for live ink visuals.</summary>
    private TransformGroup ViewTransform() => new()
    {
        Children =
        {
            new ScaleTransform(ViewScale, ViewScale),
            new TranslateTransform(ViewOffset.X, ViewOffset.Y),
        },
    };

    private static DrawingVisual VectorVisual(Action<DrawingContext> draw)
    {
        var visual = new DrawingVisual();
        using var dc = visual.RenderOpen();
        draw(dc);
        return visual;
    }

    // ----- Incremental live ink (fast writing) -----
    //
    // Lag audit (v0.4.0): the old path re-smoothed and re-outlined the
    // ENTIRE live stroke on every sample (O(n^2) over a stroke) and
    // re-smoothed every committed stroke on every base repaint. Now:
    // coalesced stylus packets are all consumed, each new sample
    // appends exactly one ribbon slice visual (O(1)), committed ink
    // uses a smoothed-points cache, and the base layer only repaints
    // when ink/page/view actually change.

    private Brush LiveBrush(double opacity)
    {
        var (_, r, g, b) = ExportSvc.ParseColor(
            _liveStroke?.Color ?? CurrentColor);
        // Wet segments/tip are always opaque geometry
        // (InkSvc.SegmentBrushAlpha): pen ink is
        // opaque outright, highlighter translucency is the
        // wet group's opacity, applied once — segment joints
        // and tip overlap composite like one geometry.
        int alpha = InkSvc.SegmentBrushAlpha;
        _ = opacity; // group opacity carries it now
        int key = (alpha << 24) | (r << 16) | (g << 8) | b;
        if (_liveBrushCache.TryGetValue(key, out var cached)) return cached;
        var brush = new SolidColorBrush(
            Color.FromArgb((byte)alpha, r, g, b));
        brush.Freeze();
        if (_liveBrushCache.Count > 96) _liveBrushCache.Clear();
        _liveBrushCache[key] = brush;
        return brush;
    }

    private double LiveHalfWidth(InkPoint pt, double arcFromStart,
                                 double distFromEnd = double.MaxValue)
    {
        var stroke = _liveStroke!;
        // Same function committed ink uses (InkGeometry.HalfWidthAt).
        // Emitted prefix passes distFromEnd=+inf: it is emitted only
        // once it is a full taper-length behind the tip, so its
        // final end-taper factor is already 1 / start-taper only.
        return InkGeometry.HalfWidthAt(stroke.Width, pt.P,
            stroke.Profile, arcFromStart, distFromEnd,
            stroke.PressureSensitive);
    }

    private double LiveDotRadius(InkPoint pt)
    {
        var stroke = _liveStroke!;
        return stroke.PressureSensitive
            ? InkGeometry.HalfWidth(stroke.Width, pt.P, stroke.Profile)
            : Math.Max(0.5, stroke.Width / 2);
    }

    private double LiveOpacity() => _liveStroke!.EffectiveOpacity;

    /// <summary>Starts the incremental renderer for _liveStroke.</summary>
    private void BeginLiveInk()
    {
        ClearLiveInk();
        var stroke = _liveStroke;
        _wetStats.Reset();
        _wetTool = stroke is { IsHighlighterInk: true }
            ? "Highlighter" : "Pen";
        BeginD3DStrokeIfEnabled();
        AppendLiveInk();
        // Ink is on screen first; only then hand any queued
        // committed-polish to the worker and pause it for the
        // duration of this stroke (prep never competes with
        // the hand, finals wait in the bounded queue).
        if (_inkPolishWorker != null) _inkPolishWorker.Paused = true;
        DrainPendingPolishToWorker();
    }

    /// <summary>True while ink/shape/erase drag is in progress
    /// (cursor must be invisible then: only the ink).</summary>
    public bool IsInkActive => _drag is DragMode.Draw or DragMode.Shape
        or DragMode.Erase || MultiTouchActive;

    /// <summary>Full live-emission state reset (audit fix):
    /// ONE shared reset for stroke end/cancel AND D3D
    /// fallback replay. Replay used to reset only part of
    /// the state, leaving _liveArcLength/_livePrevCenter/
    /// _liveTipCenter from the D3D segment run, so the
    /// replayed WPF ribbon tapered/overlapped wrongly.</summary>
    private void ResetLiveEmissionState()
    {
        _liveStarted = false;
        _liveCurveIndex = 1;
        _liveTipCenter = null;
        _livePrevCenter = null;
        _livePrevLeft = default;
        _livePrevRight = default;
        _livePrevHalf = 0;
        _liveArcLength = 0;
        _liveSuppressPrediction = false;
        _livePending.Clear();
        _liveFinalSamples.Clear();
    }

    private void ClearLiveInk()
    {
        if (_liveFrameHooked)
        {
            CompositionTarget.Rendering -= OnLiveFrame;
            _liveFrameHooked = false;
        }
        _liveTipTimer?.Stop();
        // Segment evidence, once per stroke (never per
        // sample): segments/tip redraws, dirty area vs
        // canvas, full redraws on the writing path.
        if (_wetStats.HasEvidence)
            DiagSvc.Log("wetink",
                _wetStats.Summary("page", _wetTool));
        _wetStats.Reset();
        ClearD3DInk();
        _liveInkVisual.Opacity = 1.0;
        _liveInkVisual.Children.Clear();
        using (_liveTipVisual.RenderOpen()) { }
        _liveInkVisual.Children.Add(_liveTipVisual);
        ResetLiveEmissionState();
        // Lift / cancel / page change: committed ink queued for
        // polish after this point (commit, page rebuild) is
        // drained to the ink worker just before the old idle
        // timer would have rasterised it on the UI thread.
        ArmPolishDrainTimer();
    }

    /// <summary>
    /// Appends final-quality curve segments for samples not yet
    /// rendered. Root cause of the old "pixels while writing, smooth
    /// after lift": live ink was straight ribbon quads between raw
    /// samples — mouse samples are sparse, so fast strokes were
    /// polygons with a staircase edge, while the committed stroke
    /// got midpoint-quadratic smoothing. Now each segment is the
    /// SAME midpoint-quadratic curve the committed stroke uses
    /// (InkSmoothing.SegmentSamples, ~1 pt subdivision, sharp
    /// corners preserved), drawn as ONE filled ribbon polygon per
    /// segment so it anti-aliases as a single vector shape in page
    /// coordinates at any zoom. Segments emit one sample behind the
    /// hand; DrawLiveTip covers the remaining tip + prediction as
    /// a smooth curve, redrawn in place. Still O(new samples).
    /// </summary>
    /// <summary>Frame-coalesced live render: samples are captured
    /// on every event, but chunk+tip bitmaps render at most once
    /// per display frame (pen priority: no wasted bitmaps between
    /// frames, ink still appears in the very next frame).</summary>
    private void AppendLiveInk()
    {
        NoteInteraction();
        if (!_liveStarted) { AppendLiveInkNow(); return; }
        _liveSuppressPrediction = false;
        if (_liveFrameHooked) return;
        _liveFrameHooked = true;
        CompositionTarget.Rendering += OnLiveFrame;
    }

    private void OnLiveFrame(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= OnLiveFrame;
        _liveFrameHooked = false;
        AppendLiveInkNow();
        ArmLiveTipRetract();
        // Polish leftovers from undo/erase while writing: queue
        // them to the (paused) worker; execution waits for lift.
        if (_pendingSupersample.Count > 0)
            DrainPendingPolishToWorker();
    }

    /// <summary>Synchronous flush (lift / view change): every
    /// captured sample is rendered before commit maths runs.</summary>
    private void FlushLiveInk()
    {
        if (_liveFrameHooked)
        {
            CompositionTarget.Rendering -= OnLiveFrame;
            _liveFrameHooked = false;
        }
        if (_liveStroke != null && _drag == DragMode.Draw)
            AppendLiveInkNow();
    }

    private void ArmLiveTipRetract()
    {
        _liveTipTimer ??= new DispatcherTimer
        { Interval = TimeSpan.FromMilliseconds(28) };
        _liveTipTimer.Stop();
        _liveTipTimer.Tick -= LiveTipRetractTick;
        _liveTipTimer.Tick += LiveTipRetractTick;
        _liveTipTimer.Start();
    }

    private void LiveTipRetractTick(object? sender, EventArgs e)
    {
        _liveTipTimer?.Stop();
        if (_drag != DragMode.Draw || _liveStroke == null) return;
        // Hand stopped: predicted tip must not hang off-path.
        _liveSuppressPrediction = true;
        DrawLiveTip();
    }

    private void AppendLiveInkNow()
    {
        NoteInteraction(); // writing: Linear scaling until settled
        // Writing: polish prep stays paused (a mid-stroke view
        // change clears live ink, which would otherwise unpause).
        if (_inkPolishWorker != null && _drag == DragMode.Draw)
            _inkPolishWorker.Paused = true;
        var stroke = _liveStroke;
        if (stroke == null || stroke.Points.Count == 0) return;
        var pts = stroke.Points;

        if (!_liveStarted)
        {
            // Group opacity (re)armed here so a mid-stroke
            // view change (ClearLiveInk + AppendLiveInk)
            // keeps highlighter translucency exactly.
            var (ca, _, _, _) =
                ExportSvc.ParseColor(stroke.Color);
            _liveInkVisual.Opacity =
                InkSvc.GroupOpacity(
                    stroke.IsHighlighterInk, ca,
                    stroke.EffectiveOpacity);
            SyncD3DGroupOpacity(_liveInkVisual.Opacity);
            // Instant ink from the first contact point: DrawLiveTip
            // paints the dot at final dot size immediately, no
            // initial-point filtering or waiting for a second sample.
            var first = pts[0];
            _livePrevHalf = LiveHalfWidth(first, 0, 0);
            _livePrevLeft = (first.X, first.Y - _livePrevHalf);
            _livePrevRight = (first.X, first.Y + _livePrevHalf);
            _liveTipCenter = first.Clone();
            _liveStarted = true;
        }

        while (_liveCurveIndex <= pts.Count - 2)
        {
            int c = _liveCurveIndex++;
            // Ink core: same curve into the reusable buffer, then
            // materialise only the stored points (pending + final
            // share the same instances, as before).
            _liveSampleBuffer.Reset();
            InkSvc.WriteSegmentSamples(
                pts[c - 1], pts[c], pts[c + 1], isFirst: c == 1,
                _liveSampleBuffer);
            for (int i = 0; i < _liveSampleBuffer.Count; i++)
            {
                var sample = _liveSampleBuffer[i].ToPoint();
                _livePending.Add(sample);
                _liveFinalSamples.Add(sample);
            }
        }
        EmitPendingPrefix();

        // Bake hundreds of segment visuals into one so a very long
        // stroke does not grow the visual tree without bound.
        if (_liveInkVisual.Children.Count >
            InkSvc.MaxSegmentVisuals) BakeLiveInk();
        DrawLiveTip();
    }

    /// <summary>Emits pending samples that are a full taper-length
    /// behind the current tip: their final width is already known
    /// exactly, so emitted ink never changes on lift. The rest
    /// stays in the redrawn tip with its live end taper.</summary>
    private void EmitPendingPrefix()
    {
        var stroke = _liveStroke;
        // Highlighter emits segments on the same path as pen:
        // segments are opaque under the group opacity, so
        // joints cannot gap or double-darken (the old reason
        // for redrawing the whole highlighter stroke as one
        // geometry every frame, O(n) per frame).
        if (stroke == null ||
            _livePending.Count == 0 || _liveTipCenter == null) return;
        if (_liveArcScratch.Length < _livePending.Count)
            Array.Resize(ref _liveArcScratch,
                Math.Max(_livePending.Count, _liveArcScratch.Length * 2));
        var cum = _liveArcScratch;
        double arc = 0;
        var prev = _liveTipCenter;
        for (int i = 0; i < _livePending.Count; i++)
        {
            var cur = _livePending[i];
            arc += Math.Sqrt((cur.X - prev.X) * (cur.X - prev.X)
                           + (cur.Y - prev.Y) * (cur.Y - prev.Y));
            cum[i] = arc;
            prev = cur;
        }
        double holdback = InkSvc.HoldbackArc(
            stroke.Width, stroke.Profile, stroke.PressureSensitive);
        int emit = InkSvc.EmitCount(
            new ArraySegment<double>(cum, 0, _livePending.Count),
            arc, holdback,
            InkSvc.MinBatchArc(stroke.IsHighlighterInk),
            maxPending: 240);
        if (emit == 0) return;
        var prefix = _livePending.Take(emit).ToList();
        var lookahead = emit < _livePending.Count
            ? _livePending[emit] : null;
        _livePending.RemoveRange(0, emit);
        EmitLiveRibbon(prefix, lookahead);
    }

    /// <summary>Draws curve samples as one ribbon polygon visual,
    /// continuing exactly from the previous segment's edge. One
    /// opaque fill for every pen type, exactly like committed ink,
    /// so neither shape nor colour changes on lift.</summary>
    private void EmitLiveRibbon(List<InkPoint> samples,
                                InkPoint? lookahead = null)
    {
        if (samples.Count == 0 || _liveTipCenter == null) return;
        bool atStrokeStart = _liveArcLength <= 0;
        var startCenter = _liveTipCenter;
        var centers = new List<InkPoint> { _liveTipCenter };
        centers.AddRange(samples);
        // One overlap quad past the joint + central normal at the
        // boundary: duplicate opaque geometry covers bitmap seams.
        if (lookahead != null) centers.Add(lookahead);
        var lefts = new List<(double X, double Y)> { _livePrevLeft };
        var rights = new List<(double X, double Y)> { _livePrevRight };
        double opacitySum = 0;
        // Exact HalfWidthAt, NO chunk smoothing (v0.7.15): the
        // v0.7.7 kernel smoothed each emitted chunk here but
        // the whole stroke in committed Sections, so live and
        // committed widths differed and overlapped as a fringe
        // beside the stroke. Same function, same normal as
        // Sections = live shape is committed shape.
        var halves = new List<double> { _livePrevHalf };
        double arc = _liveArcLength;
        double arcAtEnd = arc;
        for (int i = 1; i < centers.Count; i++)
        {
            var prev = centers[i - 1];
            var cur = centers[i];
            double dx = cur.X - prev.X, dy = cur.Y - prev.Y;
            arc += Math.Sqrt(dx * dx + dy * dy);
            halves.Add(LiveHalfWidth(cur, arc));
            if (i == samples.Count) arcAtEnd = arc;
            if (i <= samples.Count) opacitySum += LiveOpacity();
        }
        for (int i = 1; i < centers.Count; i++)
        {
            var cur = centers[i];
            // Central-difference normal, exactly as Sections.
            var behind = centers[Math.Max(0, i - 1)];
            var ahead = centers[Math.Min(centers.Count - 1, i + 1)];
            double ddx = ahead.X - behind.X, ddy = ahead.Y - behind.Y;
            double dlen = Math.Sqrt(ddx * ddx + ddy * ddy);
            if (dlen < 1e-6) { ddx = 1; ddy = 0; dlen = 1; }
            double half = halves[i];
            double nx = -ddy / dlen, ny = ddx / dlen;
            lefts.Add((cur.X + nx * half, cur.Y + ny * half));
            rights.Add((cur.X - nx * half, cur.Y - ny * half));
        }
        var brush = LiveBrush(opacitySum / Math.Max(1, samples.Count));
        // NO joint disc (v0.7.15): a disc of radius=half-width at
        // every segment joint protrudes past the ribbon on bends
        // and its AA edge read as a different-colour fringe
        // hugging the stroke. Adjacent segments share the exact
        // edge points, so the ribbon is continuous without it.
        double startHalf = halves[0];
        _wetStats.RecordSegment(
            InkSvc.BoundsOf(lefts, rights)
                .Scaled(ViewScale),
            ActualWidth, ActualHeight);
        var segCap = atStrokeStart
            ? (startCenter.X, startCenter.Y, startHalf)
            : ((double, double, double)?)null;
        if (!TryDrawD3DSegment(lefts, rights, segCap))
            AddLiveVisual(dc => DrawRibbonPolygon(
                dc, brush, lefts, rights, startCap: segCap));
        int endIdx = samples.Count; // centres[0] + samples
        _liveArcLength = arcAtEnd;
        _livePrevHalf = halves[endIdx];
        _livePrevLeft = lefts[endIdx];
        _livePrevRight = rights[endIdx];
        _livePrevCenter = centers[endIdx - 1].Clone();
        _liveTipCenter = centers[endIdx].Clone();
    }

    private static void DrawRibbonPolygon(
        DrawingContext dc, Brush brush,
        List<(double X, double Y)> lefts,
        List<(double X, double Y)> rights,
        (double X, double Y, double R)? startCap = null,
        (double X, double Y, double R)? endCap = null)
    {
        // Open butt-ended ribbon with simplified edge chains =
        // committed edge quality live. Closed midpoint-wrap
        // pinched every chunk joint to zero width (scatter).
        if (lefts.Count < 2 || rights.Count < 2) return;
        dc.DrawGeometry(brush, null,
            ExportSvc.SmoothOpenRibbonGeometry(lefts, rights));
        if (startCap is { } sc && sc.R > 0)
            dc.DrawEllipse(brush, null, new Point(sc.X, sc.Y), sc.R, sc.R);
        if (endCap is { } ec && ec.R > 0)
            dc.DrawEllipse(brush, null, new Point(ec.X, ec.Y), ec.R, ec.R);
    }

    /// <summary>
    /// Live tip (never stored): from the last emitted curve point
    /// through the remaining raw samples to the velocity-predicted
    /// point, as a smooth Catmull-Rom ribbon redrawn in place each
    /// sample. The visible tip is final-quality curve, tracks the
    /// hand between OS packets, and is replaced by real segments
    /// as samples arrive; cleared on lift.
    /// </summary>
    private void DrawLiveTip()
    {
        var stroke = _liveStroke;
        if (stroke == null || _drag != DragMode.Draw ||
            _liveTipCenter == null)
        {
            using (_liveTipVisual.RenderOpen()) { }
            return;
        }
        var pts = stroke.Points;
        // Single contact, no move yet: instant dot at final size.
        if (pts.Count == 1 && _livePending.Count == 0)
        {
            double r = LiveDotRadius(pts[0]);
            var brush = LiveBrush(LiveOpacity());
            var centre = new Point(pts[0].X, pts[0].Y);
            _wetStats.RecordTip(new WetInkSegmentLogic.SegmentRect(
                (centre.X - r) * ViewScale, (centre.Y - r) * ViewScale,
                r * 2 * ViewScale, r * 2 * ViewScale),
                ActualWidth, ActualHeight);
            if (!TryDrawD3DTipDot(centre.X, centre.Y, r))
                ShowTipVisual(dc =>
                    dc.DrawEllipse(brush, null, centre, r, r));
            return;
        }
        // Highlighter tip is the same bounded window as pen
        // (pending + remaining + prediction): the emitted
        // prefix is retained segments, never rebuilt here.
        int remStart = Math.Min(pts.Count, Math.Max(1, _liveCurveIndex));
        var remaining = pts.GetRange(remStart, pts.Count - remStart);
        var predicted = _liveSuppressPrediction
            ? null : InkSmoothing.PredictPoint(pts);
        var tipStart = _livePending.Count > 0
            ? _livePending[^1] : _liveTipCenter;
        _liveSampleBuffer.Reset();
        InkSvc.WriteLiveTipSamples(
            tipStart, remaining, predicted, _liveSampleBuffer);
        var centers = new List<InkPoint>(
            _livePending.Count + _liveSampleBuffer.Count + 2);
        if (_livePrevCenter != null) centers.Add(_livePrevCenter);
        centers.Add(_liveTipCenter);
        centers.AddRange(_livePending);
        for (int i = 0; i < _liveSampleBuffer.Count; i++)
            centers.Add(_liveSampleBuffer[i].ToPoint());
        if (centers.Count < 2) return;
        double windowArc = 0;
        int realCount = centers.Count - (predicted != null ? 1 : 0);
        for (int i = 1; i < realCount; i++)
        {
            double ddx = centers[i].X - centers[i - 1].X;
            double ddy = centers[i].Y - centers[i - 1].Y;
            windowArc += Math.Sqrt(ddx * ddx + ddy * ddy);
        }
        double prevDist = 0;
        if (_livePrevCenter != null)
        {
            prevDist = Math.Sqrt(
                Math.Pow(centers[1].X - centers[0].X, 2) +
                Math.Pow(centers[1].Y - centers[0].Y, 2));
            windowArc -= prevDist;
        }
        // Same Sections/HalfWidthAt as committed ink, with the
        // current total length: end taper already final, so lift
        // changes nothing but removing the predicted extension.
        var sections = InkGeometry.Sections(centers, stroke.Width,
            stroke.Profile, Math.Max(0, _liveArcLength - prevDist),
            _liveArcLength + windowArc, stroke.PressureSensitive);
        var lefts = sections.Select(s => s.Left).ToList();
        var rights = sections.Select(s => s.Right).ToList();
        // Exact joint with emitted ink (v0.7.15): Sections taper
        // narrows the tip start when the window is shorter than
        // the taper, stepping in from the emitted edge and
        // leaving a fringe notch. Pin the first edge to the
        // emitted segment's last edge points.
        int joint = _livePrevCenter != null ? 1 : 0;
        if (lefts.Count > joint)
        {
            lefts[joint] = _livePrevLeft;
            rights[joint] = _livePrevRight;
        }
        var tipBrush = LiveBrush(LiveOpacity());
        var end = centers[^1];
        double endHalf = sections.Count > 0
            ? sections[^1].HalfWidth : _livePrevHalf;
        bool atStart = _liveArcLength <= 0 && _livePrevCenter == null;
        _wetStats.RecordTip(
            InkSvc.BoundsOf(lefts, rights)
                .Scaled(ViewScale),
            ActualWidth, ActualHeight);
        var tipStartCap = atStart
            ? (centers[0].X, centers[0].Y, _livePrevHalf)
            : ((double, double, double)?)null;
        if (!TryDrawD3DTip(lefts, rights, tipStartCap,
                (end.X, end.Y, endHalf)))
            ShowTipVisual(dc => DrawRibbonPolygon(
                dc, tipBrush, lefts, rights,
                startCap: tipStartCap,
                endCap: (end.X, end.Y, endHalf)));
    }

    /// <summary>Live tip + emitted slices: DIRECT VECTOR ink
    /// (perf trial, Note 3 RawTouchEngine idea in own code).
    /// v0.7.16 supersampled every live frame into a fresh
    /// RenderTargetBitmap: a synchronous raster + GPU upload on
    /// the UI thread per frame, felt as touch lag on the board
    /// iGPU. The ribbon geometry is identical fill-only smooth
    /// curve either way; WPF GPU anti-aliases it with zero
    /// per-frame allocation. Committed ink still receives the
    /// full supersampled polish, deferred to idle (below), so
    /// resting ink quality is unchanged.</summary>
    /// <summary>Re-record the ONE persistent tip visual in
    /// place: no new visual, no tree churn per frame, only
    /// the tip window's bounds dirty.</summary>
    private void ShowTipVisual(Action<DrawingContext> draw)
    {
        _liveTipVisual.Transform = ViewTransform();
        using var dc = _liveTipVisual.RenderOpen();
        draw(dc);
    }

    private void AddLiveVisual(Action<DrawingContext> draw)
    {
        var visual = VectorVisual(draw);
        visual.Transform = ViewTransform();
        // Segments stay under the tip (last child).
        _liveInkVisual.Children.Insert(
            Math.Max(0, _liveInkVisual.Children.Count - 1),
            visual);
    }

    private void BakeLiveInk()
    {
        var baked = new DrawingVisual();
        using (var dc = baked.RenderOpen())
        {
            foreach (DrawingVisual child in _liveInkVisual.Children)
            {
                if (ReferenceEquals(child, _liveTipVisual))
                    continue;
                if (child.Transform != null)
                    dc.PushTransform(child.Transform);
                dc.DrawDrawing(child.Drawing);
                if (child.Transform != null) dc.Pop();
            }
        }
        _liveInkVisual.Children.Clear();
        _liveInkVisual.Children.Add(baked);
        _liveInkVisual.Children.Add(_liveTipVisual);
    }

    /// <summary>Discards the in-progress finger stroke (a second
    /// contact landed / stylus took over): the hand is about to rub,
    /// so the partial ink must not commit.</summary>
    private void CancelTouchInk()
    {
        if (!_touchWriting) return;
        _inkFeedOwner = null;
        _touchWriting = false;
        _touchWritingId = null;
        if (_pointerOwner.Owner == PointerOwner.Touch)
            _pointerOwner.Release();
        if (_drag == DragMode.Draw)
        {
            _liveStroke = null;
            ClearLiveInk();
        }
        else if (_drag == DragMode.Erase)
            CommitEraseSession();
        if (_drag is DragMode.Draw or DragMode.Erase)
            _drag = DragMode.None;
        InvalidateVisual();
    }

    // ----- Committed polish on the ink worker thread -----
    //
    // Live ink above stays immediate on the UI thread. What moves
    // off it is committed-ink polish: outlining/simplifying the
    // ribbon and rasterising the 2-3x supersampled bitmap, which
    // used to run on the UI thread in idle batches
    // (SupersampleUpgradeTick -> RecordStrokeVisual -> TryRender)
    // and could still hitch a tool tap / next stroke on a weak
    // board. Now the idle-pending freehand strokes are drained
    // into InkWorkerThread (bounded, coalescing, finals never
    // dropped) just before that idle timer would fire; the
    // worker prepares a frozen bitmap from a stroke snapshot;
    // the UI applies it at DispatcherPriority.Render in a small
    // budgeted slice after re-validating stroke/visual/scale/
    // budget, so stale results drop instead of painting.
    //
    // Scope, honestly: only freehand committed polish is wired
    // (the heavy ribbon case). Shapes/text/subject/image/stamp
    // stay on the existing synchronous idle batch (cheap, or
    // image/text work that must not leave the UI thread), as do
    // select-edit refreshes and the screen overlay. Any worker
    // failure leaves the pending set untouched / re-queues the
    // stroke, so the old idle path remains the fallback.
    //
    // _pendingSupersample / _supersampleTimer / QueueSupersample-
    // Upgrade live in PageCanvas.ViewRender.cs (same partial
    // class): this section only drains what that code queued.
    // A cleaner future step is QueueSupersampleUpgrade enqueueing
    // here directly; the drain keeps behaviour identical without
    // touching that file.

    private sealed record PolishJob(
        Stroke Snapshot, DrawingVisual ExpectedVisual,
        double DisplayScale, long BudgetPixels,
        int Tier, double FactorCap, long Seq);

    private sealed record PolishResult(
        Stroke Stroke, PolishJob Job,
        SupersampledInk.PreparedPolish? Prepared, Exception? Error);

    private InkWorkerThread<Stroke, PolishJob,
        SupersampledInk.PreparedPolish?>? _inkPolishWorker;
    private bool _inkPolishWorkerFailed;
    private readonly Dictionary<Stroke, long> _polishSeqByStroke = new();
    private readonly Queue<PolishResult> _polishApplyQueue = new();
    private readonly object _polishApplyGate = new();
    private bool _polishApplyPosted;
    private DispatcherTimer? _polishDrainTimer;
    private DispatcherTimer? _polishApplyRetryTimer;

    private InkWorkerBudget PolishBudget() => InkWorkerPolicy.For(
        GraphicsSvc.Profile.IsWeak, GraphicsSvc.Profile.IsMid);

    private InkWorkerThread<Stroke, PolishJob,
        SupersampledInk.PreparedPolish?>? EnsurePolishWorker()
    {
        if (_inkPolishWorkerFailed) return null;
        if (_inkPolishWorker != null) return _inkPolishWorker;
        try
        {
            var dispatcher = Dispatcher;
            _inkPolishWorker = new InkWorkerThread<Stroke, PolishJob,
                SupersampledInk.PreparedPolish?>(
                execute: entry => SupersampledInk.PreparePolish(
                    dc => ExportSvc.DrawStrokeWpf(
                        dc, entry.Payload.Snapshot, 1.0),
                    entry.Payload.DisplayScale,
                    entry.Payload.BudgetPixels,
                    entry.Payload.Tier,
                    entry.Payload.FactorCap),
                onResult: (entry, prepared, error) =>
                {
                    // Worker thread: queue + post only. All
                    // visual-tree work happens in the apply slice.
                    lock (_polishApplyGate)
                        _polishApplyQueue.Enqueue(new PolishResult(
                            entry.Key, entry.Payload, prepared, error));
                    PostPolishApply(dispatcher);
                },
                budget: PolishBudget);
            return _inkPolishWorker;
        }
        catch
        {
            _inkPolishWorkerFailed = true;
            return null;
        }
    }

    /// <summary>Arm the one-shot drain just ahead of the idle
    /// supersample timer, so freehand polish is prepared off
    /// the UI thread instead of rasterised on it. If that timer
    /// ever wins the race, its synchronous batch is the old
    /// behaviour — a fallback, never a breakage.</summary>
    private void ArmPolishDrainTimer(int? intervalMs = null)
    {
        if (_inkPolishWorkerFailed || !InkPolishEnabled) return;
        _polishDrainTimer ??= new DispatcherTimer();
        _polishDrainTimer.Stop();
        int delay = GraphicsSvc.Profile.SupersampleUpgradeDelayMs;
        _polishDrainTimer.Interval = TimeSpan.FromMilliseconds(
            intervalMs ?? Math.Clamp(delay - 60, 40, delay));
        _polishDrainTimer.Tick -= PolishDrainTick;
        _polishDrainTimer.Tick += PolishDrainTick;
        _polishDrainTimer.Start();
    }

    private void PolishDrainTick(object? sender, EventArgs e)
    {
        _polishDrainTimer?.Stop();
        if (_inkPolishWorker != null)
            _inkPolishWorker.Paused = _drag == DragMode.Draw;
        DrainPendingPolishToWorker();
    }

    /// <summary>Move pending freehand polish into the worker as
    /// Final jobs (committed ink: never dropped by queue
    /// pressure, coalesced per stroke). Snapshot + expected
    /// visual + scale/tier/budget are captured here on the UI
    /// thread; the worker never reads live stroke state, the
    /// render tier or the profile. Non-freehand pending entries
    /// stay for the existing idle batch.</summary>
    private void DrainPendingPolishToWorker()
    {
        if (_inkPolishWorkerFailed || !InkPolishEnabled
            || _pendingSupersample.Count == 0)
            return;
        if (GraphicsSvc.Profile.InkSupersampleFactor(
                GraphicsSvc.Tier) <= 1)
            return; // vector is final quality on this profile
        var worker = EnsurePolishWorker();
        if (worker == null) return;
        long budgetLeft = GraphicsSvc.Profile.InkBitmapBudgetPixels
            - _inkBitmapPixels;
        if (budgetLeft <= 0) return; // canvas budget full: vector
        // Cap one drain (snapshot clones run on the UI thread):
        // a dense page rebuild must not clone hundreds of
        // strokes in one tick / at stroke begin. The remainder
        // drains on the next drain-timer slice.
        int maxDrain = Math.Max(4, PolishBudget().QueueCapacity / 3);
        int drained = 0;
        foreach (var stroke in _pendingSupersample
                     .Where(s => s.Kind == ShapeKind.Freehand)
                     .ToList())
        {
            if (drained >= maxDrain) break;
            if (!_inkVisuals.TryGetValue(stroke, out var visual)
                || (_visualMembers.TryGetValue(visual, out var members)
                    && members.Count > 1))
            {
                // Gone, or a shared erase visual (replacing it
                // would drop siblings): retire from pending like
                // the idle tick does; a full rebuild re-queues.
                _pendingSupersample.Remove(stroke);
                continue;
            }
            long seq = _polishSeqByStroke.TryGetValue(stroke, out var prev)
                ? prev + 1 : 1;
            var job = new PolishJob(
                Snapshot: stroke.Clone(),
                ExpectedVisual: visual,
                DisplayScale: InkDisplayScale,
                BudgetPixels: budgetLeft,
                Tier: GraphicsSvc.Tier,
                FactorCap: GraphicsSvc.Profile
                    .InkSupersampleFactorCap,
                Seq: seq);
            var result = worker.Enqueue(
                stroke, job, InkJobKind.Final, seq);
            if (result == InkEnqueueResult.WorkerUnavailable)
            {
                // Leave pending untouched: idle tick fallback.
                _inkPolishWorkerFailed = true;
                return;
            }
            _polishSeqByStroke[stroke] = seq;
            _pendingSupersample.Remove(stroke);
            drained++;
        }
        if (_pendingSupersample.Count == 0)
            _supersampleTimer?.Stop();
        else if (drained >= maxDrain
                 && _pendingSupersample.Any(
                     s => s.Kind == ShapeKind.Freehand))
        {
            // More freehand polish waiting: keep it off the
            // synchronous idle timer and drain the next slice
            // after the profile batch delay.
            _supersampleTimer?.Stop();
            ArmPolishDrainTimer(
                GraphicsSvc.Profile.SupersampleUpgradeBatchDelayMs);
        }
    }

    private void PostPolishApply(Dispatcher dispatcher)
    {
        lock (_polishApplyGate)
        {
            if (_polishApplyPosted) return;
            _polishApplyPosted = true;
        }
        try
        {
            dispatcher.BeginInvoke(
                DispatcherPriority.Render, ApplyPolishResults);
        }
        catch
        {
            // Dispatcher shutting down: drop the post; committed
            // vector ink is already on screen.
            lock (_polishApplyGate) _polishApplyPosted = false;
        }
    }

    /// <summary>Apply worker-prepared polish on the UI thread in
    /// one budgeted slice (weak profile: one swap per frame).
    /// Never while a drag/erase is active: polish must not
    /// compete with the hand, and swapping a visual mid-erase
    /// would lose its per-visual mask.</summary>
    private void ApplyPolishResults()
    {
        lock (_polishApplyGate) _polishApplyPosted = false;
        int queued;
        lock (_polishApplyGate) queued = _polishApplyQueue.Count;
        if (queued == 0) return;
        if (InkSvc.ShouldDeferUiWork(
                WetInkSegmentLogic.UiWorkKind.PolishApply,
                inkActive: _drag != DragMode.None
                    || MultiTouchActive)
            || _eraseSnapshot != null)
        {
            _polishApplyRetryTimer ??= new DispatcherTimer();
            _polishApplyRetryTimer.Stop();
            _polishApplyRetryTimer.Interval = TimeSpan.FromMilliseconds(
                200); // one-path polish batch delay
            _polishApplyRetryTimer.Tick -= PolishApplyRetryTick;
            _polishApplyRetryTimer.Tick += PolishApplyRetryTick;
            _polishApplyRetryTimer.Start();
            return;
        }
        var budget = PolishBudget();
        var sw = Stopwatch.StartNew();
        int done = 0;
        while (true)
        {
            PolishResult? result;
            lock (_polishApplyGate)
                result = _polishApplyQueue.Count > 0
                    ? _polishApplyQueue.Dequeue() : null;
            if (result == null) break;
            ApplyPolishResult(result);
            done++;
            if (InkWorkerPolicy.SliceExhausted(
                    done, sw.Elapsed.TotalMilliseconds,
                    budget.UiApplyBudgetMs, budget.MaxApplyPerFrame))
                break;
        }
        lock (_polishApplyGate) queued = _polishApplyQueue.Count;
        if (queued > 0) PostPolishApply(Dispatcher);
    }

    private void PolishApplyRetryTick(object? sender, EventArgs e)
    {
        _polishApplyRetryTimer?.Stop();
        ApplyPolishResults();
    }

    private void ApplyPolishResult(PolishResult result)
    {
        var stroke = result.Stroke;
        var job = result.Job;
        // A newer job for this stroke supersedes this result.
        bool current = _polishSeqByStroke.TryGetValue(stroke, out var seq)
            && seq == job.Seq;
        if (current) _polishSeqByStroke.Remove(stroke);
        if (!current || !InkPolishEnabled) return;
        // Visual identity is the stale check: page change, undo,
        // erase split or rebuild all replace/remove the visual,
        // so a result prepared for the old slot drops here.
        if (!_inkVisuals.TryGetValue(stroke, out var old)
            || !ReferenceEquals(old, job.ExpectedVisual)
            || (_visualMembers.TryGetValue(old, out var members)
                && members.Count > 1))
            return;
        if (result.Error != null)
        {
            // Worker/driver failure for this stroke: one trip
            // through the old synchronous idle path.
            QueueSupersampleUpgrade(stroke);
            return;
        }
        var prepared = result.Prepared;
        if (prepared == null) return; // policy said stay vector
        if (InkSupersample.NeedsReRender(
                job.DisplayScale, InkDisplayScale))
        {
            // Zoom settled elsewhere while preparing: re-polish
            // at the current scale instead of painting soft.
            QueueSupersampleUpgrade(stroke);
            ArmPolishDrainTimer();
            return;
        }
        if (_inkBitmapPixels + prepared.Pixels
            > GraphicsSvc.Profile.InkBitmapBudgetPixels)
            return; // canvas budget filled meanwhile: stay vector
        int index = _inkVisual.Children.IndexOf(old);
        if (index < 0) return;
        var visual = SupersampledInk.WrapPrepared(prepared);
        if (_visualPixels.Remove(old, out long oldPixels))
            _inkBitmapPixels -= oldPixels;
        // Remove, then insert at the same index (z-order kept);
        // never the VisualCollection indexer (board crash,
        // v0.7.18 — see RefreshStrokeVisuals).
        _inkVisual.Children.RemoveAt(index);
        _inkVisual.Children.Insert(index, visual);
        _inkVisuals[stroke] = visual;
        _visualPixels[visual] = prepared.Pixels;
        _inkBitmapPixels += prepared.Pixels;
        _inkBitmapScale = job.DisplayScale;
        if (_visualMembers.ContainsKey(old))
        {
            _visualMembers[visual] = _visualMembers[old];
            _visualMembers.Remove(old);
        }
        InvalidateVisual();
    }

    // ----- Velocity dynamics -----

    private void BeginInkTracking(Point screenPos,
                                  string flavour = "touch")
    {
        _lastInkPagePos = ScreenToPage(screenPos);
        _lastInkAt = DateTime.UtcNow;
        _inkSpeedEma = 0;
        _inkFeedOwner = flavour;
        _inkFeedLastUtc = _lastInkAt;
    }

    /// <summary>Single-owner ink feed: only the flavour that
    /// started the stroke feeds it. Duplicate flavours of the
    /// same fingertip (raw/touch/promoted stylus/mouse) are
    /// dropped before any pressure/time update; another flavour
    /// takes over only after the owner falls silent, so a
    /// suppressed owner never leaves a gap in the path.</summary>
    private bool ClaimInkFeed(string flavour)
    {
        var now = DateTime.UtcNow;
        if (_inkFeedOwner == null || _inkFeedOwner == flavour
            || (now - _inkFeedLastUtc).TotalMilliseconds
               >= InkFeedSilenceMs)
        {
            _inkFeedOwner = flavour;
            _inkFeedLastUtc = now;
            return true;
        }
        return false;
    }

    private void ReleaseInkFeed(string flavour)
    {
        if (_inkFeedOwner == flavour) _inkFeedOwner = null;
    }

    /// <summary>Pressure with brush velocity thinning baked in
    /// (standard pens keep reported pressure at any speed).
    /// <paramref name="sampleMs"/> is the time this sample
    /// represents (event interval / coalesced packet count);
    /// speed is EMA-smoothed so one short interval cannot spike
    /// it. Callers dedupe BEFORE calling: this updates the last
    /// accepted target position.</summary>
    private double DynamicPressure(InkPoint pagePoint, double rawPressure,
                                   double sampleMs)
    {
        double dist = Math.Sqrt(
            Math.Pow(pagePoint.X - _lastInkPagePos.X, 2) +
            Math.Pow(pagePoint.Y - _lastInkPagePos.Y, 2));
        _lastInkPagePos = new Point(pagePoint.X, pagePoint.Y);
        if (_liveStroke == null || !_liveStroke.PressureSensitive)
            return rawPressure;
        double instant = dist / Math.Max(1.0, sampleMs);
        _inkSpeedEma = InkDynamics.SmoothSpeed(
            _inkSpeedEma, instant, sampleMs);
        return InkDynamics.EffectivePressure(
            rawPressure, _inkSpeedEma, _liveStroke.Profile);
    }

}
