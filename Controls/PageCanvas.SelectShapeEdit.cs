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
    /// <summary>Handles/move for the current selection. Returns true
    /// when the press grabbed a handle or the selection body.</summary>
    private bool TryGrabSelection(Point pos, bool handlesOnly = false)
    {
        if (SelectionBoundsPage() is not { } b) return false;
        var page = ScreenToPage(pos);
        var p0 = PageToScreen(b.MinX, b.MinY);
        var p1 = PageToScreen(b.MaxX, b.MaxY);
        var rect = new Rect(p0.X - 6, p0.Y - 6,
            Math.Max(4, p1.X - p0.X + 12), Math.Max(4, p1.Y - p0.Y + 12));
        // Rotate handle above top centre.
        var rot = new Point((rect.Left + rect.Right) / 2, rect.Top - 30);
        if ((pos - rot).Length <= 20)
        {
            _drag = DragMode.SelectRotate;
            _rotateCentre = new Point((b.MinX + b.MaxX) / 2, (b.MinY + b.MaxY) / 2);
            _rotatePrevAngle = Math.Atan2(page.Y - _rotateCentre.Y, page.X - _rotateCentre.X);
            _transformBefore = SnapshotSelection();
            _lastPagePos = page;
            return true;
        }
        // Shape dotted-boundary handles (teacher, from Shape
        // tool itself): corner dot scales the WHOLE shape
        // small/big anchored opposite; side dot resizes only
        // that side. Before free-transform distort.
        if (_selected.Count > 0 && _selected.All(st => st.IsShape))
        {
            var quad = new[]
            {
                rect.TopLeft, rect.TopRight,
                rect.BottomRight, rect.BottomLeft
            };
            for (int i = 0; i < 4; i++)
            {
                var mid = new Point(
                    (quad[i].X + quad[(i + 1) % 4].X) / 2,
                    (quad[i].Y + quad[(i + 1) % 4].Y) / 2);
                if (Math.Abs(pos.X - mid.X) <= 24 &&
                    Math.Abs(pos.Y - mid.Y) <= 24)
                {
                    _transformBefore = SnapshotSelection();
                    _freeBox = b; _freeCorner = -1; _freeEdge = i;
                    _freeStartPage = page; _edgeResize = true;
                    _freeQuad = FreeTransformModule.QuadOf(b);
                    _freeSnapshot = _selected.Select(st => (st,
                        st.Points.Select(p => p.Clone()).ToList()))
                        .ToList();
                    _drag = DragMode.SelectFree;
                    _lastPagePos = page;
                    return true;
                }
            }
            var shapeCorners = new[]
            {
                (Screen: rect.TopLeft, Anchor: new Point(b.MaxX, b.MaxY)),
                (Screen: rect.TopRight, Anchor: new Point(b.MinX, b.MaxY)),
                (Screen: rect.BottomLeft, Anchor: new Point(b.MaxX, b.MinY)),
                (Screen: rect.BottomRight, Anchor: new Point(b.MinX, b.MinY)),
            };
            foreach (var (screen, anchor) in shapeCorners)
                if (Math.Abs(pos.X - screen.X) <= 24 &&
                    Math.Abs(pos.Y - screen.Y) <= 24)
                {
                    _drag = DragMode.SelectScale;
                    _scaleAnchor = anchor;
                    _scaleStartDist = Math.Max(1,
                        (page - _scaleAnchor).Length);
                    _transformBefore = SnapshotSelection();
                    _lastPagePos = page;
                    return true;
                }
        }
        // Free transform first (2026-12-26): corner drag moves
        // only that corner, edge-midpoint drag moves that edge;
        // the shape distorts hand-like, not fixed scale.
        if (FreeTransformModule.CanFree(_selected))
        {
            var quadScreen = new[]
            {
                rect.TopLeft, rect.TopRight,
                rect.BottomRight, rect.BottomLeft
            };
            for (int i = 0; i < 4; i++)
                if (Math.Abs(pos.X - quadScreen[i].X) <= 22 &&
                    Math.Abs(pos.Y - quadScreen[i].Y) <= 22)
                    return BeginFreeTransform(b, corner: i, edge: -1, page);
            for (int i = 0; i < 4; i++)
            {
                var mid = new Point(
                    (quadScreen[i].X + quadScreen[(i + 1) % 4].X) / 2,
                    (quadScreen[i].Y + quadScreen[(i + 1) % 4].Y) / 2);
                if (Math.Abs(pos.X - mid.X) <= 22 &&
                    Math.Abs(pos.Y - mid.Y) <= 22)
                    return BeginFreeTransform(b, corner: -1, edge: i, page);
            }
        }
        // Any corner resizes, anchored at the opposite corner.
        var corners = new[]
        {
            (Screen: rect.TopLeft, Anchor: new Point(b.MaxX, b.MaxY)),
            (Screen: rect.TopRight, Anchor: new Point(b.MinX, b.MaxY)),
            (Screen: rect.BottomLeft, Anchor: new Point(b.MaxX, b.MinY)),
            (Screen: rect.BottomRight, Anchor: new Point(b.MinX, b.MinY)),
        };
        foreach (var (screen, anchor) in corners)
        {
            if (Math.Abs(pos.X - screen.X) <= 20 && Math.Abs(pos.Y - screen.Y) <= 20)
            {
                _drag = DragMode.SelectScale;
                _scaleAnchor = anchor;
                _scaleStartDist = Math.Max(1, (page - _scaleAnchor).Length);
                _transformBefore = SnapshotSelection();
                _lastPagePos = page;
                return true;
            }
        }
        if (!handlesOnly && page.X >= b.MinX && page.X <= b.MaxX && page.Y >= b.MinY && page.Y <= b.MaxY)
        {
            _drag = DragMode.SelectMove;
            _transformBefore = SnapshotSelection();
            _lastPagePos = page;
            return true;
        }
        return false;
    }

    private bool BeginFreeTransform(
        (double MinX, double MinY, double MaxX, double MaxY) box,
        int corner, int edge, Point page)
    {
        _transformBefore = SnapshotSelection();
        foreach (var stroke in _selected)
            FreeTransformModule.ConvertToPolygon(stroke);
        _freeBox = box;
        _edgeResize = false;
        _freeCorner = corner;
        _freeEdge = edge;
        _freeStartPage = page;
        _freeQuad = FreeTransformModule.QuadOf(box);
        _freeSnapshot = _selected.Select(st => (st,
            st.Points.Select(p => p.Clone()).ToList())).ToList();
        _drag = DragMode.SelectFree;
        _lastPagePos = page;
        DiagSvc.Artefact(ToolArtefact.FreeTransformDrag,
            corner >= 0 ? $"corner={corner}" : $"edge={edge}");
        return true;
    }

    /// <summary>Start a shape drag (mouse, finger, raw pointer):
    /// the shape is live from the first sample — DrawLiveLayer
    /// paints it while dragging, never only after release.</summary>
    private void BeginShapeDrag(Point pos)
    {
        // Defence in depth: a modal instrument press can never
        // also start a (intelligent) shape, whatever flavour
        // routed here.
        if (GeometryBlocksInkAt(pos))
        {
            // Would-be intelligent/shape writing alongside a
            // modal instrument: blocked here, and now visible
            // in diagnostics instead of only on the board.
            DiagSvc.Artefact(
                ToolArtefact.IntelligentWritingAlongsideGeometry,
                $"blocked geo={ActiveGeoTool} tool={Tool} intelligent={IntelligentShapes}");
            return;
        }
        var p = ScreenToPage(pos);
        bool freePath = IntelligentShapes ||
            CurrentShape is ShapeKind.Polyline or ShapeKind.Curve;
        _liveStroke = new Stroke
        {
            Kind = IntelligentShapes ? ShapeKind.Freehand : CurrentShape,
            Color = CurrentColor,
            FillColor = AxesGridFillModule.FillForNew(
                IntelligentShapes ? ShapeKind.Freehand : CurrentShape,
                ShapeFillColor),
            NoStroke = LineToolModule.NoStrokeForNew(
                IntelligentShapes ? ShapeKind.Freehand : CurrentShape,
                ShapeStrokeEnabled, IntelligentShapes),
            Width = ShapeThickness,
            Opacity = 1,
            PressureSensitive = false,
            TableRows = TableRows, TableCols = TableCols,
            SubjectShapeId = CurrentShape == ShapeKind.Subject
                ? CurrentSubjectShapeId : null,
            BenzeneCircle = BenzeneCircleDefault,
            Points = { new InkPoint(p.X, p.Y) }
        };
        if (!freePath)
        {
            _liveStroke.Points.Add(new InkPoint(p.X, p.Y));
            if (_liveStroke.Kind is ShapeKind.Table or ShapeKind.Subject)
            {
                _liveStroke.Points.Add(new InkPoint(p.X, p.Y));
                _liveStroke.Points.Add(new InkPoint(p.X, p.Y));
            }
        }
        _drag = DragMode.Shape;
        if (_liveStroke.Kind == ShapeKind.Line)
            DiagSvc.ArtefactCount(ToolArtefact.LineShapeStarted);
        _diagShapeSamples = 1;
        _diagShapePaints = 0;
        _diagShapeStartMs = NowMs;
        DiagSvc.ShapeSample();
        _recognizedPreview = null;
        _lastRecognizeCount = 0;
        _shapeStylusId = null;
        DrawLiveLayer(); // first dot synchronously, not next sample
    }

    /// <summary>Live shape drag move, shared by mouse / finger /
    /// raw pointer: updates the end point (or free path) and
    /// repaints the preview in the same frame.</summary>
    private void ShapeDragTo(Point pos, double pressure = 0.5)
    {
        if (_liveStroke == null) return;
        _diagShapeSamples++;
        DiagSvc.ShapeSample();
        var p = ScreenToPage(pos);
        bool freePath = IntelligentShapes ||
            _liveStroke.Kind is ShapeKind.Polyline or ShapeKind.Curve;
        if (freePath)
        {
            var last = _liveStroke.Points[^1];
            if (Math.Abs(p.X - last.X) + Math.Abs(p.Y - last.Y) > 0.04)
                _liveStroke.Points.Add(new InkPoint(p.X, p.Y, pressure));
        }
        else
        {
            var end = new InkPoint(p.X, p.Y);
            if (_liveStroke.Kind == ShapeKind.Square ||
                (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                end = ShapeSvc.Constrain(_liveStroke.Kind,
                                              _liveStroke.Points[0], end);
            SetShapeEnd(end);
        }
        // DIRECT synchronous preview on EVERY sample, every
        // profile: the weak PC showed no live rectangle and only
        // a dot/chord for intelligent shapes when this was
        // throttled/coalesced behind the render queue.
        NoteInteraction();
        DrawLiveLayer();
    }

    /// <summary>Pointer click exactly on a table line: only
    /// that line selects, drag slides it. Pen never calls this
    /// — pen always writes. Cell-interior clicks never select
    /// the whole table — that is lasso/rectangle's job.</summary>
    private bool TryBeginTableLine(Point pos)
    {
        var page = ScreenToPage(pos);
        double tol = 14.0 / Math.Max(0.2, ViewScale);
        for (int i = Strokes.Count - 1; i >= 0; i--)
        {
            if (ShapeSvc.TableLineHit(Strokes[i], page.X, page.Y,
                    tol) is not { } hit) continue;
            _selected.Clear();
            InvalidateSelectionBounds();
            _tableLine = (Strokes[i], hit.IsRow, hit.Index);
            DiagSvc.ArtefactCount(
                ToolArtefact.TableLineGrabbedByPointer);
            _drag = DragMode.TableLine;
            _transformBefore = SnapshotStrokes(new[] { Strokes[i] });
            _lastPagePos = page;
            SelectionChanged?.Invoke();
            InvalidateVisual();
            return true;
        }
        return false;
    }

    /// <summary>Pointer click on a shape: select it and start editing
    /// (drag moves). Returns false on empty area (swipe/scroll).</summary>
    private bool TryBeginShapeEdit(Point pos, bool shapesOnly = false)
    {
        if (TryBeginPolygonVertex(pos)) return true;
        // Pointer: a table line press wins over whole-shape
        // editing and slides only that line. Pen never takes a
        // line (it writes); Shapes NEVER takes a line either:
        // grid/interior press falls through to whole-table
        // select/move below, handles scale it.
        if (!shapesOnly && _selected.Count == 0 &&
            TryBeginTableLine(pos)) return true;
        // Shapes tool grabs only a shape selection (a freehand
        // selection from Pointer/Select is left to those tools).
        var existingHit = HitStroke(pos, shapesOnly);
        // Bar normally hidden: double-tap arms it, Select/
        // Lasso arm at once (SelectionBarModule.ShouldArm).
        bool armed = existingHit != null &&
            RegisterExistingShapeTap(existingHit, pos);
        if ((!shapesOnly || _selected.All(st => st.IsShape)) &&
            TryGrabSelection(pos, handlesOnly: shapesOnly && existingHit == null))
        {
            _selectionBarArmed = armed &&
                SelectionBarModule.IsEligible(_selected, Tool);
            SelectionChanged?.Invoke();
            return true;
        }
        if (existingHit is { } hit)
        {
            SetSelection(new[] { hit }, showBar: armed);
            _drag = DragMode.SelectMove;
            _transformBefore = SnapshotSelection();
            _lastPagePos = ScreenToPage(pos);
            return true;
        }
        if (_selected.Count > 0 || _tableLine != null) ClearSelection();
        return false;
    }

    /// <summary>Queue one transform paint. Samples between frames
    /// fold into it; a sample arriving a frame or more after the
    /// last paint flushes immediately, so a weak PC whose
    /// Rendering callbacks starve behind input still shows the
    /// drag moving (paint rate stays capped at ~60/s either way).</summary>
    private void RequestTransformPaint(bool visuals,
                                       bool selectionChanged)
    {
        _overlayPaintPending = true;
        if (visuals) _transformVisualsPending = true;
        if (selectionChanged) _selectionChangedPending = true;
        if (NowMs - _lastTransformPaintMs >= 16)
            FlushTransformPaint();
        else if (_transformFrames.Request())
        {
            _transformFrameHooked = true;
            CompositionTarget.Rendering += OnTransformFrame;
        }
    }

    private void OnTransformFrame(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= OnTransformFrame;
        _transformFrameHooked = false;
        if (_transformFrames.Consume()) FlushTransformPaint();
    }

    /// <summary>Drop a queued frame paint without dropping pending
    /// transform state (rect/lasso lift paints synchronously
    /// instead; a pending scale is never discarded unapplied).</summary>
    private void CancelTransformFrame()
    {
        _transformFrames.Cancel();
        if (_transformFrameHooked)
        {
            CompositionTarget.Rendering -= OnTransformFrame;
            _transformFrameHooked = false;
        }
    }

    /// <summary>Rect/lasso lift: the caller paints the final
    /// selection synchronously, so the queued overlay paint dies.</summary>
    private void CancelOverlayPaint()
    {
        CancelTransformFrame();
        _overlayPaintPending = false;
    }

    /// <summary>Apply any deferred scale, re-record pending
    /// visuals once, notify selection listeners once, invalidate
    /// once. Called per frame while dragging and synchronously
    /// on lift/interruption (FinishTransformDrag) so the final
    /// position is exact before the undo snapshot.</summary>
    private void FlushTransformPaint()
    {
        CancelTransformFrame();
        if (!_overlayPaintPending && !_transformVisualsPending &&
            !_selectionChangedPending &&
            _tableLineVisualPending == null &&
            _pendingScaleFactor == null)
            return;
        _overlayPaintPending = false;
        _lastTransformPaintMs = NowMs;
        bool hadScale = _pendingScaleFactor.HasValue;
        if (hadScale) ApplyPendingScale();
        if (_transformVisualsPending)
        {
            RefreshSelectedVisuals(supersample: false);
            _transformVisualsPending = false;
        }
        if (_tableLineVisualPending is { } lineStroke)
        {
            RefreshStrokeVisuals(new[] { lineStroke },
                                 supersample: false);
            _tableLineVisualPending = null;
        }
        // Bounds cache before SelectionChanged: its handler reads
        // SelectionScreenBounds for the action icons.
        if (_selBoundsCacheValid && _selBoundsCache is { } b &&
            (_selBoundsMoveDx != _moveTotalDx ||
             _selBoundsMoveDy != _moveTotalDy))
        {
            double mdx = _moveTotalDx - _selBoundsMoveDx;
            double mdy = _moveTotalDy - _selBoundsMoveDy;
            _selBoundsCache = (b.MinX + mdx, b.MinY + mdy,
                               b.MaxX + mdx, b.MaxY + mdy);
            _selBoundsMoveDx = _moveTotalDx;
            _selBoundsMoveDy = _moveTotalDy;
        }
        if (hadScale || _transformBoundsStale)
        {
            InvalidateSelectionBounds();
            _transformBoundsStale = false;
        }
        if (_selectionChangedPending)
        {
            _selectionChangedPending = false;
            SelectionChanged?.Invoke(); // action icons follow
        }
        InvalidateVisual();
    }

    /// <summary>Apply the latest deferred scale factor from the
    /// drag-start snapshot, writing scaled coordinates into the
    /// existing point objects (identical arithmetic to clone +
    /// ScaleAbout, zero allocation for dense ink).</summary>
    private void ApplyPendingScale()
    {
        double factor = _pendingScaleFactor!.Value;
        _pendingScaleFactor = null;
        if (_transformBefore == null) return;
        foreach (var item in _transformBefore)
        {
            var pts = item.Stroke.Points;
            if (pts.Count == item.Before.Count)
            {
                for (int i = 0; i < pts.Count; i++)
                {
                    pts[i].X = _scaleAnchor.X +
                        (item.Before[i].X - _scaleAnchor.X) * factor;
                    pts[i].Y = _scaleAnchor.Y +
                        (item.Before[i].Y - _scaleAnchor.Y) * factor;
                    pts[i].P = item.Before[i].P;
                }
            }
            else
            {
                item.Stroke.Points =
                    item.Before.Select(pt => pt.Clone()).ToList();
                ShapeSvc.ScaleAbout(item.Stroke, _scaleAnchor.X,
                                         _scaleAnchor.Y, factor);
            }
            item.Stroke.Width =
                Math.Max(0.25, item.WidthBefore * factor);
            if (item.Stroke.Kind == ShapeKind.Text &&
                item.TextSizeBefore is { } tsb)
                item.Stroke.TextSize =
                    TextAnnotationModule.ClampSize(tsb * factor);
        }
    }

    /// <summary>Shared select-drag move (mouse + touch + raw).
    /// Samples only update transform state; painting coalesces
    /// to one flush per frame (RequestTransformPaint). Duplicate
    /// samples (WPF move repeating the raw position) are free.</summary>
    private void SelectDragTo(Point pos)
    {
        DiagSvc.ArtefactCount(ToolArtefact.SelectDragSample);
        NoteInteraction();
        var page = ScreenToPage(pos);
        switch (_drag)
        {
            case DragMode.Shape:
                ShapeDragTo(pos);
                return;
            case DragMode.SelectRect:
                _selectRectCurrent = page;
                RequestTransformPaint(visuals: false,
                                      selectionChanged: false);
                return;
            case DragMode.SelectLasso:
                AppendLassoPoint(page);
                RequestTransformPaint(visuals: false,
                                      selectionChanged: false);
                return;
            case DragMode.TableLine:
            {
                if (_tableLine is { } line)
                {
                    ShapeSvc.MoveTableLine(line.Stroke, line.IsRow,
                                                line.Index, page.X, page.Y);
                    _tableLineVisualPending = line.Stroke;
                    _transformBoundsStale = true;
                    RequestTransformPaint(visuals: false,
                                          selectionChanged: false);
                }
                _lastPagePos = page;
                return;
            }
            case DragMode.SelectMove:
            {
                if (_polygonVertex is { } vertex)
                {
                    vertex.Stroke.Points[vertex.Index] =
                        new InkPoint(page.X, page.Y);
                    _lastPagePos = page;
                    _transformBoundsStale = true;
                    RequestTransformPaint(visuals: true,
                                          selectionChanged: true);
                    return;
                }
                double dx = page.X - _lastPagePos.X, dy = page.Y - _lastPagePos.Y;
                _lastPagePos = page;
                if (dx == 0 && dy == 0) return;
                foreach (var stroke in _selected)
                    ShapeSvc.Translate(stroke, dx, dy);
                _moveTotalDx += dx;
                _moveTotalDy += dy;
                RequestTransformPaint(visuals: true,
                                      selectionChanged: true);
                return;
            }
            case DragMode.SelectFree:
            {
                if (_freeSnapshot == null) return;
                if (_edgeResize)
                {
                    var (fx, fy, ax, ay) =
                        FreeTransformModule.EdgeResize(
                            _freeBox, _freeEdge, page.X, page.Y);
                    foreach (var (stroke, points) in _freeSnapshot)
                        for (int i = 0; i < points.Count &&
                             i < stroke.Points.Count; i++)
                            stroke.Points[i] = new InkPoint(
                                ax + (points[i].X - ax) * fx,
                                ay + (points[i].Y - ay) * fy,
                                points[i].P);
                    _lastPagePos = page;
                    _transformBoundsStale = true;
                    RequestTransformPaint(visuals: true,
                                          selectionChanged: true);
                    return;
                }
                double fdx = page.X - _freeStartPage.X;
                double fdy = page.Y - _freeStartPage.Y;
                _freeQuad = FreeTransformModule.DragQuad(
                    _freeBox, _freeCorner, _freeEdge, fdx, fdy);
                foreach (var (stroke, points) in _freeSnapshot)
                    for (int i = 0; i < points.Count &&
                         i < stroke.Points.Count; i++)
                    {
                        var w = FreeTransformModule.Warp(
                            points[i].X, points[i].Y, _freeBox, _freeQuad);
                        stroke.Points[i] =
                            new InkPoint(w.X, w.Y, points[i].P);
                    }
                _lastPagePos = page;
                _transformBoundsStale = true;
                RequestTransformPaint(visuals: true,
                                      selectionChanged: true);
                return;
            }
            case DragMode.SelectScale:
            {
                if (_transformBefore == null) return;
                double factor = Math.Clamp(
                    (page - _scaleAnchor).Length / _scaleStartDist,
                    0.05, 20);
                if (_pendingScaleFactor == factor) return;
                // Deferred: applied once per frame from the Before
                // snapshot, not cloned per sample.
                _pendingScaleFactor = factor;
                RequestTransformPaint(visuals: true,
                                      selectionChanged: true);
                return;
            }
            case DragMode.SelectRotate:
            {
                double angle = Math.Atan2(page.Y - _rotateCentre.Y,
                                          page.X - _rotateCentre.X);
                double delta = angle - _rotatePrevAngle;
                while (delta > Math.PI) delta -= 2 * Math.PI;
                while (delta < -Math.PI) delta += 2 * Math.PI;
                _rotatePrevAngle = angle;
                if (delta == 0) return;
                foreach (var stroke in _selected)
                    ShapeSvc.RotateAbout(stroke, _rotateCentre.X,
                                              _rotateCentre.Y, delta);
                _transformBoundsStale = true;
                RequestTransformPaint(visuals: true,
                                      selectionChanged: true);
                return;
            }
            default:
                return;
        }
    }

    /// <summary>Shared select-drag finish: box/lasso select or transform undo.</summary>
    private void EndSelectDrag()
    {
        CancelOverlayPaint();
        if (_drag == DragMode.SelectLasso)
        {
            FinishLasso();
        }
        else if (_drag == DragMode.SelectRect)
        {
            FinishRect();
        }
        else FinishTransformDrag();
        _drag = DragMode.None;
        InvalidateVisual();
    }

    /// <summary>Rectangle press, exactly like lasso: grabbing the
    /// existing selection's handles/body moves/resizes the group;
    /// anywhere else — over ink, shapes or a table interior too —
    /// starts the selection box. (Before, a press on ink/shape
    /// moved that one item instead of boxing, so the box could
    /// only start on empty area / table interior and rectangle
    /// selection felt like it only ever took the table.) A tap
    /// still click-selects in <see cref="FinishRect"/>.</summary>
    private void BeginSelect(Point pos)
    {
        var page = ScreenToPage(pos);
        _lastPagePos = page;
        if (TryGrabSelection(pos)) return;
        DiagSvc.Artefact(ToolArtefact.SelectPress,
            "kind=Rectangle");
        _drag = DragMode.SelectRect;
        _selectRectStart = page;
        _selectRectCurrent = page;
        InvalidateVisual();
    }

    /// <summary>Rectangle release, lasso's sibling: everything
    /// whose outline intersects the box (contained ink included,
    /// box-inside-table/shape included) becomes the selection —
    /// ink, shapes and tables alike. A tap-sized box is a click:
    /// select the ink under it, or clear (same as lasso tap).</summary>
    private void FinishRect()
    {
        double minX = Math.Min(_selectRectStart.X, _selectRectCurrent.X);
        double maxX = Math.Max(_selectRectStart.X, _selectRectCurrent.X);
        double minY = Math.Min(_selectRectStart.Y, _selectRectCurrent.Y);
        double maxY = Math.Max(_selectRectStart.Y, _selectRectCurrent.Y);
        // A real drag (even a long thin box) selects; only a
        // tap-sized press is a click.
        if (maxX - minX > 6 || maxY - minY > 6)
        {
            _selected.Clear();
            _selected.AddRange(LassoGeometry.SelectInRect(
                Strokes, minX, minY, maxX, maxY));
            _selectionBarArmed =
                SelectionBarModule.IsEligible(_selected, Tool);
            if (_selectionBarArmed) _selectionBarArmCount++;
            InvalidateSelectionBounds();
            DiagSvc.Artefact(ToolArtefact.SelectFinished,
                $"kind=Rectangle selected={_selected.Count}");
            SelectionChanged?.Invoke();
        }
        else
        {
            var screen = PageToScreen(_selectRectStart.X,
                                      _selectRectStart.Y);
            if (HitStroke(screen) is { } hit)
                SetSelection(new[] { hit },
                    showBar: RegisterExistingShapeTap(hit, screen));
            else
                ClearSelection();
            DiagSvc.Artefact(ToolArtefact.SelectFinished,
                $"kind=RectangleTap selected={_selected.Count}");
        }
        InvalidateVisual();
    }

    /// <summary>Lasso press: grabbing the existing selection's handles
    /// or body moves/resizes the group (same as Select); anywhere else
    /// starts a freeform loop around the annotations to take.</summary>
    private void BeginLasso(Point pos)
    {
        _lastPagePos = ScreenToPage(pos);
        if (TryGrabSelection(pos)) return;
        DiagSvc.Artefact(ToolArtefact.SelectPress,
            "kind=Lasso");
        _drag = DragMode.SelectLasso;
        _lassoPoints.Clear();
        var page = ScreenToPage(pos);
        _lassoPoints.Add(new InkPoint(page.X, page.Y));
        InvalidateVisual();
    }

    private void AppendLassoPoint(Point page)
    {
        if (_lassoPoints.Count > 0)
        {
            var last = _lassoPoints[^1];
            double dx = page.X - last.X, dy = page.Y - last.Y;
            // ~3 DIP between kept points: smooth loop, bounded count.
            double minStep = 3.0 / Math.Max(0.2, ViewScale);
            if (dx * dx + dy * dy < minStep * minStep) return;
        }
        _lassoPoints.Add(new InkPoint(page.X, page.Y));
    }

    /// <summary>Lasso release: everything whose outline is fully inside
    /// the loop becomes the selection (move/resize handles, corner
    /// Duplicate/Delete/Done and undo all work as for box select).
    /// A tap-sized loop is a click: select the ink under it, or clear.</summary>
    private void FinishLasso()
    {
        var polygon = _lassoPoints.ToList();
        _lassoPoints.Clear();
        if (polygon.Count >= 3 && LassoGeometry.Area(polygon) > 25)
        {
            _selected.Clear();
            _selected.AddRange(LassoGeometry.SelectIntersecting(Strokes, polygon));
            _selectionBarArmed =
                SelectionBarModule.IsEligible(_selected, Tool);
            if (_selectionBarArmed) _selectionBarArmCount++;
            InvalidateSelectionBounds();
            DiagSvc.Artefact(ToolArtefact.SelectFinished,
                $"kind=Lasso selected={_selected.Count} points={polygon.Count}");
            SelectionChanged?.Invoke();
        }
        else if (polygon.Count > 0)
        {
            var screen = PageToScreen(polygon[0].X, polygon[0].Y);
            if (HitStroke(screen) is { } hit)
                SetSelection(new[] { hit },
                    showBar: RegisterExistingShapeTap(hit, screen));
            else
                ClearSelection();
            DiagSvc.Artefact(ToolArtefact.SelectFinished,
                $"kind=LassoTap selected={_selected.Count}");
        }
        InvalidateVisual();
    }

    /// <summary>Recolour / re-thickness the selection (shape edit via
    /// colour dots + thickness circles). Returns undo items, or null
    /// when nothing is selected / nothing changed.</summary>
    public List<TransformItem>? ApplySelectionStyle(string? color, double? width,
                                                    bool shapesOnly = false)
    {
        if (_selected.Count == 0) return null;
        var items = new List<TransformItem>();
        foreach (var stroke in _selected)
        {
            if (shapesOnly && !stroke.IsShape) continue;
            string beforeColor = stroke.Color;
            double beforeWidth = stroke.Width;
            if (color != null) stroke.Color = color;
            if (width != null) stroke.Width = Math.Max(0.25, width.Value);
            if (stroke.Color != beforeColor || stroke.Width != beforeWidth)
                items.Add(new TransformItem(stroke,
                    ShapeSvc.SnapshotPoints(stroke), beforeWidth,
                    ShapeSvc.SnapshotPoints(stroke), stroke.Width,
                    beforeColor, stroke.Color));
        }
        if (items.Count == 0) return null;
        RefreshSelectedVisuals(supersample: true);
        InvalidateVisual();
        return items;
    }

    /// <summary>Real-time thickness/colour preview: ONE slider
    /// sample restyles the selected targets and any live shape
    /// drag preview immediately (vector refresh, no supersample
    /// raster per move). Undo is NOT pushed per sample; the
    /// gesture captured the before-state once and
    /// CommitSelectionStyle turns the whole drag into one undo
    /// unit at the exact final value.</summary>
    public void PreviewSelectionStyle(
        ThicknessPreviewGesture gesture, string? color,
        double? width, Func<Stroke, bool>? filter = null,
        ToolKind? colourContext = null)
    {
        // Colour routing: shape colour only from Shapes,
        // text colour only from Pen/Text, ink from any
        // selection context. colourContext is the popover
        // the colour came from: the pen picker recolours a
        // copied annotation even while Select holds it
        // (tester: copy colour change did not work).
        var context = colourContext ?? Tool;
        var targets = _selected
            .Where(st => filter == null || filter(st))
            .Where(st => color == null
                || TesterFixModule.CanRecolour(st.Kind, context))
            .ToList();
        gesture.Begin(targets);
        var changed = gesture.Preview(width, color);
        if (changed.Count > 0)
        {
            RefreshStrokeVisuals(changed, supersample: false);
            InvalidateVisual();
        }
        // Live shape drag preview follows the same sample: the
        // line being drawn thickens/recolours under the hand,
        // not only after release.
        if (_drag == DragMode.Shape && _liveStroke is { } live &&
            (filter == null || filter(live)))
        {
            if (width != null)
                live.Width = Math.Max(0.25, width.Value);
            if (color != null) live.Color = color;
            DrawLiveLayer();
        }
        DiagSvc.ArtefactCount(width != null
            ? ToolArtefact.ThicknessPreviewSample
            : ToolArtefact.ColourPreviewSample);
    }

    /// <summary>Release/pause commit for a preview gesture:
    /// supersampled quality restored once, one undo item list
    /// (before = gesture start, after = exact final value).</summary>
    public List<TransformItem>? CommitSelectionStyle(
        ThicknessPreviewGesture gesture)
    {
        int samples = gesture.Samples;
        double? finalWidth = gesture.LastWidth;
        var changes = gesture.Commit();
        if (changes.Count == 0) return null;
        RefreshStrokeVisuals(
            changes.Select(c => c.Stroke), supersample: true);
        InvalidateVisual();
        DiagSvc.Artefact(
            finalWidth != null
                ? ToolArtefact.ThicknessPreviewCommit
                : ToolArtefact.ColourPreviewCommit,
            $"samples={samples} targets={changes.Count} " +
            $"finalWidth={finalWidth?.ToString("0.0") ?? "-"}");
        return changes.Select(c => new TransformItem(
            c.Stroke, ShapeSvc.SnapshotPoints(c.Stroke),
            c.WidthBefore, ShapeSvc.SnapshotPoints(c.Stroke),
            c.WidthAfter, c.ColorBefore, c.ColorAfter)).ToList();
    }

    /// <summary>Apply fill (null = no fill) to selected fillable
    /// shapes; returns undo items. Live preview follows at once.</summary>
    public List<TransformItem>? ApplyShapeFill(string? fill)
    {
        ShapeFillColor = fill;
        var items = new List<TransformItem>();
        foreach (var stroke in _selected)
        {
            if (!AxesGridFillModule.IsFillable(stroke.Kind)) continue;
            if (stroke.FillColor == fill) continue;
            items.Add(new TransformItem(stroke,
                ShapeSvc.SnapshotPoints(stroke), stroke.Width,
                ShapeSvc.SnapshotPoints(stroke), stroke.Width,
                FillBefore: stroke.FillColor, FillAfter: fill,
                FillChanged: true));
            stroke.FillColor = fill;
        }
        if (items.Count > 0)
        {
            RefreshStrokeVisuals(items.Select(i => i.Stroke),
                supersample: true);
            InvalidateVisual();
        }
        if (_drag == DragMode.Shape && _liveStroke is { } live)
        {
            live.FillColor = AxesGridFillModule.FillForNew(live.Kind, fill);
            DrawLiveLayer();
        }
        DiagSvc.Artefact(ToolArtefact.ShapeFillApplied,
            $"fill={fill ?? "none"} targets={items.Count} selected={_selected.Count} pendingNext={(items.Count==0?1:0)}");
        return items.Count > 0 ? items : null;
    }

    /// <summary>Stroke checkbox on/off for selected shapes;
    /// returns undo items. New shapes follow ShapeStrokeEnabled.</summary>
    public List<TransformItem>? ApplyShapeStroke(bool enabled)
    {
        ShapeStrokeEnabled = enabled;
        var items = new List<TransformItem>();
        foreach (var stroke in _selected)
        {
            if (!stroke.IsShape || stroke.NoStroke == !enabled) continue;
            if (!enabled && LineToolModule.RequiresStroke(stroke.Kind))
                continue; // open shape would vanish entirely
            string? colorAfter = enabled &&
                stroke.Kind == ShapeKind.FillRegion
                ? CurrentColor : stroke.Color;
            double widthAfter = enabled &&
                stroke.Kind == ShapeKind.FillRegion
                ? Math.Max(ShapeThickness, stroke.Width) : stroke.Width;
            items.Add(new TransformItem(stroke,
                ShapeSvc.SnapshotPoints(stroke), stroke.Width,
                ShapeSvc.SnapshotPoints(stroke), widthAfter,
                ColorBefore: stroke.Color, ColorAfter: colorAfter,
                NoStrokeBefore: stroke.NoStroke,
                NoStrokeAfter: !enabled, NoStrokeChanged: true));
            stroke.NoStroke = !enabled;
            if (colorAfter != null) stroke.Color = colorAfter;
            stroke.Width = widthAfter;
        }
        if (items.Count > 0)
        {
            RefreshStrokeVisuals(items.Select(i => i.Stroke),
                supersample: true);
            InvalidateVisual();
        }
        if (_drag == DragMode.Shape && _liveStroke is { } live)
        { live.NoStroke = !enabled; DrawLiveLayer(); }
        DiagSvc.Artefact(ToolArtefact.ShapeFillApplied,
            $"stroke={(enabled ? "on" : "none")} targets={items.Count} selected={_selected.Count} pendingNext={(items.Count==0?1:0)}");
        return items.Count > 0 ? items : null;
    }

    /// <summary>Benzene inner style for selected benzene shapes
    /// (undoable via Kind snapshot fields are untouched; style
    /// flips are one transform item per shape).</summary>
    public List<TransformItem>? ApplyBenzeneCircle(bool circle)
    {
        BenzeneCircleDefault = circle;
        var items = new List<TransformItem>();
        foreach (var stroke in _selected)
        {
            if (stroke.Kind != ShapeKind.Benzene ||
                stroke.BenzeneCircle == circle) continue;
            items.Add(new TransformItem(stroke,
                ShapeSvc.SnapshotPoints(stroke), stroke.Width,
                ShapeSvc.SnapshotPoints(stroke), stroke.Width,
                BenzeneCircleBefore: stroke.BenzeneCircle,
                BenzeneCircleAfter: circle));
            stroke.BenzeneCircle = circle;
        }
        if (items.Count > 0)
        {
            RefreshStrokeVisuals(items.Select(i => i.Stroke), supersample: true);
            InvalidateVisual();
        }
        return items.Count > 0 ? items : null;
    }

    /// <summary>The single selected table, or null. The +/-
    /// controls show only for exactly this selection; pen
    /// writing over the table and Pointer line-slide are
    /// separate paths and never see these controls.</summary>
    public Stroke? SelectedTable =>
        _selected.Count == 1 &&
        _selected[0].Kind == ShapeKind.Table
            ? _selected[0] : null;

    /// <summary>One +/- tap = one row/column inside the table,
    /// one undo unit. Axis re-aligns evenly across the same box;
    /// ink preserved by TableEditModule.</summary>
    public List<TransformItem>? ResizeSelectedTable(
        bool rows, int delta)
    {
        if (SelectedTable is not { } table) return null;
        ShapeSvc.EnsureTableLinePositions(table);
        var before = SnapshotStrokes(new[] { table })[0];
        if (!TableEditModule.ResizeAxis(table, rows, delta))
            return null;
        var item = before with
        {
            After = ShapeSvc.SnapshotPoints(table),
            WidthAfter = table.Width,
            ColorAfter = table.Color,
            TableRowsAfter = new List<double>(table.TableRowPositions),
            TableColsAfter = new List<double>(table.TableColPositions),
            TableRowCountAfter = table.TableRows,
            TableColCountAfter = table.TableCols
        };
        TableRows = table.TableRows; // last-used for next table
        TableCols = table.TableCols;
        RefreshStrokeVisuals(new[] { table }, supersample: true);
        InvalidateSelectionBounds();
        InvalidateVisual();
        DiagSvc.Artefact(
            rows
                ? (delta > 0 ? ToolArtefact.TableRowAdded
                             : ToolArtefact.TableRowRemoved)
                : (delta > 0 ? ToolArtefact.TableColumnAdded
                             : ToolArtefact.TableColumnRemoved),
            $"rows={table.TableRows} cols={table.TableCols}");
        SelectionChanged?.Invoke(); // +/- positions follow
        return new List<TransformItem> { item };
    }

    /// <summary>Adjacent flip: mirrored copies touching the
    /// original across shared edge; original untouched.
    /// Caller adds copies as one undo Added entry and selects
    /// them with bar armed so flip can chain.</summary>
    public List<Stroke> CreateFlipAdjacent(FlipDirection direction)
    {
        if (_selected.Count == 0 ||
            !SelectionBarModule.IsEligible(_selected, Tool))
            return new();
        var copies = SelectionFlipModule.CreateAdjacent(_selected, direction);
        var ob = SelectionFlipModule.BoundsOf(_selected);
        var cb = SelectionFlipModule.BoundsOf(copies);
        DiagSvc.Artefact(
            ToolArtefact.SelectionFlipAdjacentCreated,
            $"direction={direction} strokes={copies.Count} " +
            $"original={ob.MinX:0.#},{ob.MinY:0.#}-{ob.MaxX:0.#},{ob.MaxY:0.#} " +
            $"copy={cb.MinX:0.#},{cb.MinY:0.#}-{cb.MaxX:0.#},{cb.MaxY:0.#} " +
            "kinds=" + string.Join(",",
                _selected.Select(x => x.Kind).Distinct()));
        return copies;
    }

    /// <summary>Selection-bar Move button drag: same SelectMove
    /// machinery + transform undo as dragging the shape body.
    /// Screen positions are canvas coordinates.</summary>
    public bool BeginSelectionButtonMove(Point pos)
    {
        if (_selected.Count == 0 || _drag != DragMode.None) return false;
        _drag = DragMode.SelectMove;
        _transformBefore = SnapshotSelection();
        _lastPagePos = ScreenToPage(pos);
        DiagSvc.Artefact(ToolArtefact.SelectionBarShown,
            "reason=move-button-drag");
        return true;
    }

    public void SelectionButtonMoveTo(Point pos)
    {
        if (_drag == DragMode.SelectMove) SelectDragTo(pos);
    }

    public void EndSelectionButtonMove()
    {
        if (_drag != DragMode.SelectMove) return;
        EndSelectDrag();
        SelectionChanged?.Invoke();
    }

    private List<TransformItem> SnapshotSelection() =>
        SnapshotStrokes(_selected);

    private static List<TransformItem> SnapshotStrokes(
        IEnumerable<Stroke> strokes) =>
        strokes.Select(s => new TransformItem(
            s, ShapeSvc.SnapshotPoints(s), s.Width,
            ShapeSvc.SnapshotPoints(s), s.Width,
            TableRowsBefore: new List<double>(s.TableRowPositions),
            TableRowsAfter: new List<double>(s.TableRowPositions),
            TableColsBefore: new List<double>(s.TableColPositions),
            TableColsAfter: new List<double>(s.TableColPositions),
            TableRowCountBefore: s.TableRows,
            TableRowCountAfter: s.TableRows,
            TableColCountBefore: s.TableCols,
            TableColCountAfter: s.TableCols,
            TextBefore: s.Text, TextAfter: s.Text,
            TextSizeBefore: s.TextSize,
            TextSizeAfter: s.TextSize,
            KindBefore: s.Kind, KindAfter: s.Kind)).ToList();

    /// <summary>Cancels a transform drag, restoring the
    /// before snapshot with NO undo entry: a palm landing on
    /// a selection handle must erase, not shrink/distort the
    /// selection and commit it (tester point 3).</summary>
    internal void CancelTransformDrag()
    {
        FlushTransformPaint();
        if (_transformBefore != null)
        {
            foreach (var t in _transformBefore)
            {
                t.Stroke.Points =
                    t.Before.Select(p => p.Clone()).ToList();
                if (t.KindBefore is { } kb) t.Stroke.Kind = kb;
                t.Stroke.Width = t.WidthBefore;
            }
            RefreshStrokeVisuals(
                _transformBefore.Select(t => t.Stroke),
                supersample: true);
        }
        _transformBefore = null;
        _freeSnapshot = null;
        _freeQuad = null;
        _freeCorner = _freeEdge = -1;
        _polygonVertex = null;
        InvalidateSelectionBounds();
        InvalidateVisual();
    }

    /// <summary>Finishes a transform drag (move/scale/rotate/table
    /// line): one undo unit when anything actually changed,
    /// including custom table line positions.</summary>
    private void FinishTransformDrag()
    {
        _polygonVertex = null;
        _freeSnapshot = null;
        _freeQuad = null;
        _freeCorner = _freeEdge = -1;
        // Synchronous flush: deferred scale applied and final
        // visuals/selection state painted BEFORE the undo
        // snapshot below, exactly as the last per-sample paint
        // used to leave them.
        FlushTransformPaint();
        if (_transformBefore == null) return;
        var items = _transformBefore
            .Select(t => t with
            {
                After = ShapeSvc.SnapshotPoints(t.Stroke),
                WidthAfter = t.Stroke.Width,
                TableRowsAfter = new List<double>(
                    t.Stroke.TableRowPositions),
                TableColsAfter = new List<double>(
                    t.Stroke.TableColPositions),
                TableRowCountAfter = t.Stroke.TableRows,
                TableColCountAfter = t.Stroke.TableCols,
                TextAfter = t.Stroke.Text,
                TextSizeAfter = t.Stroke.TextSize,
                KindAfter = t.Stroke.Kind
            })
            .Where(t => t.WidthBefore != t.WidthAfter ||
                        t.Before.Zip(t.After).Any(pair =>
                            pair.First.X != pair.Second.X ||
                            pair.First.Y != pair.Second.Y) ||
                        !(t.TableRowsBefore ?? new()).SequenceEqual(
                            t.TableRowsAfter ?? new()) ||
                        !(t.TableColsBefore ?? new()).SequenceEqual(
                            t.TableColsAfter ?? new()) ||
                        t.TableRowCountBefore != t.TableRowCountAfter ||
                        t.TableColCountBefore != t.TableColCountAfter ||
                        t.TextBefore != t.TextAfter ||
                        t.TextSizeBefore != t.TextSizeAfter ||
                        t.KindBefore != t.KindAfter)
            .ToList();
        if (items.Count > 0) SelectionTransformed?.Invoke(items);
        else RefreshStrokeVisuals(
            _transformBefore.Select(t => t.Stroke), supersample: true);
        _transformBefore = null;
    }
}
