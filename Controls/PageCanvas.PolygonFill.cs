using System.Windows;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate.Controls;

// Polygon plotting + fill bucket (2026-12-26 video: teacher
// taps quadrilateral A-B-C-D, fills it, fills sub-triangle
// below x-axis another colour). Own partial: existing shape
// drag/commit paths untouched. Draft lives in _liveStroke
// with _drag None, so lift never commits it; only tapping
// the first vertex dot (>=3 vertices) closes + commits.
public sealed partial class PageCanvas
{
    private (Stroke Stroke, int Index)? _polygonVertex;
    private Point _polygonHoverPage;
    private bool _polygonHoverValid;
    private double _lastPolygonTapMs;
    private Point _lastPolygonTapPos;

    private bool _rubberDraggingVertex;
    internal bool RubberDraftActive =>
        _liveStroke is { Kind: ShapeKind.Polygon
            or ShapeKind.Polyline or ShapeKind.DottedRubberBand }
        && _drag == DragMode.None;
    private bool PolygonDraftActive => RubberDraftActive;
    internal static bool IsRubberKind(ShapeKind k) => k is
        ShapeKind.Polygon or ShapeKind.Polyline
        or ShapeKind.DottedRubberBand;
    internal static bool RubberClosed(ShapeKind k) =>
        k is ShapeKind.Polygon or ShapeKind.DottedRubberBand;
    /// <summary>Tick button centre (screen) near last vertex.</summary>
    internal Point RubberTickCentre()
    {
        var last = _liveStroke!.Points[^1];
        var at = PageToScreen(last.X, last.Y);
        return new Point(at.X + 34, at.Y - 34);
    }
    internal bool RubberCanFinish => RubberDraftActive &&
        _liveStroke!.Points.Count >=
            (RubberClosed(_liveStroke.Kind) ? 3 : 2);
    internal void RubberDragTo(Point pos)
    {
        if (!RubberDraftActive || _liveStroke!.Points.Count == 0)
            return;
        _rubberDraggingVertex = true;
        var page = ScreenToPage(pos);
        var last = _liveStroke.Points[^1];
        last.X = page.X; last.Y = page.Y;
        _polygonHoverPage = page; _polygonHoverValid = true;
        DrawLiveLayer();
    }
    internal void RubberDragEnd() => _rubberDraggingVertex = false;
    internal bool RubberDraggingVertex => _rubberDraggingVertex;
    private bool FinishRubberDraft()
    {
        if (!RubberCanFinish) return false;
        var draft = _liveStroke!;
        _liveStroke = null;
        _polygonHoverValid = false;
        _rubberDraggingVertex = false;
        DrawLiveLayer();
        DiagSvc.Artefact(ToolArtefact.PolygonCreated,
            $"kind={draft.Kind} vertices={draft.Points.Count}");
        StrokeCompleted?.Invoke(draft);
        SetSelection(new[] { draft });
        InvalidateVisual();
        return true;
    }

    /// <summary>Shapes press routing for Polygon / Fill bucket.
    /// Returns true when consumed. Duplicate touch+mouse twin
    /// taps (same spot &lt;300ms) add no extra vertex.</summary>
    private bool TryPolygonFillPress(Point pos)
    {
        if (Tool != ToolKind.Shapes || IntelligentShapes) return false;
        if (CurrentShape == ShapeKind.FillRegion)
            return TryFillBucket(pos);
        if (!IsRubberKind(CurrentShape)) return false;
        double now = NowMs;
        if (now - _lastPolygonTapMs < 300 &&
            (pos - _lastPolygonTapPos).Length < 6)
            return true; // promoted twin of the same tap
        _lastPolygonTapMs = now;
        _lastPolygonTapPos = pos;
        var page = ScreenToPage(pos);
        if (!PolygonDraftActive)
        {
            _liveStroke = new Stroke
            {
                Kind = CurrentShape,
                Color = CurrentColor,
                FillColor = AxesGridFillModule.FillForNew(
                    CurrentShape, ShapeFillColor),
                NoStroke = LineToolModule.NoStrokeForNew(
                    CurrentShape, ShapeStrokeEnabled, false),
                Width = ShapeThickness,
                Opacity = 1,
                PressureSensitive = false,
                Points = { new InkPoint(page.X, page.Y) }
            };
            _polygonHoverValid = false;
            DrawLiveLayer();
            return true;
        }
        var draft = _liveStroke!;
        // Checkmark tick finishes the segment/shape (Note).
        if (RubberCanFinish
            && (pos - RubberTickCentre()).Length <= 24)
            return FinishRubberDraft();
        // Tap first vertex dot: close + commit (closed kinds).
        if (RubberClosed(draft.Kind) && draft.Points.Count >= 3)
        {
            var first = PageToScreen(draft.Points[0].X, draft.Points[0].Y);
            if ((pos - first).Length <= 24)
                return FinishRubberDraft();
        }
        var last = draft.Points[^1];
        if (Math.Abs(page.X - last.X) + Math.Abs(page.Y - last.Y) > 0.5)
            draft.Points.Add(new InkPoint(page.X, page.Y));
        DrawLiveLayer();
        return true;
    }

    private bool TryFillBucket(Point pos)
    {
        double now = NowMs;
        if (now - _lastPolygonTapMs < 300 &&
            (pos - _lastPolygonTapPos).Length < 6)
            return true;
        _lastPolygonTapMs = now;
        _lastPolygonTapPos = pos;
        var page = ScreenToPage(pos);
        var target = PolygonFillModule.TargetAt(Strokes, page.X, page.Y);
        // Portion-wise: overlapping shapes split into portions,
        // only the tapped portion colours, others unchanged.
        var region = PolygonFillModule.Portion(Strokes, page.X, page.Y)
            ?? (target == null ? null
                : PolygonFillModule.Subregion(target, Strokes, page.X, page.Y));
        if (region == null || region.Count < 3)
        {
            DiagSvc.ArtefactCount(ToolArtefact.FillBucketMissed);
            return true; // consumed: bucket tap never starts a shape
        }
        string colour = ShapeFillColor ?? CurrentColor;
        var fill = new Stroke
        {
            Kind = ShapeKind.FillRegion,
            Color = colour,
            FillColor = colour,
            NoStroke = true,
            Width = 1,
            Opacity = 1,
            PressureSensitive = false,
            Points = region.Select(p => new InkPoint(p.X, p.Y)).ToList()
        };
        DiagSvc.Artefact(ToolArtefact.FillBucketApplied,
            $"target={target!.Kind} vertices={region.Count}");
        StrokeCompleted?.Invoke(fill);
        SetSelection(new[] { fill });
        InvalidateVisual();
        return true;
    }

    /// <summary>Selected polygon/fill-region vertex grab: press
    /// on a vertex dot drags only that vertex (reuses the
    /// SelectMove drag machinery + transform undo).</summary>
    private bool TryBeginPolygonVertex(Point pos)
    {
        if (_selected.Count != 1) return false;
        var s = _selected[0];
        if (s.Kind is not (ShapeKind.Polygon or ShapeKind.FillRegion))
            return false;
        for (int i = 0; i < s.Points.Count; i++)
        {
            var at = PageToScreen(s.Points[i].X, s.Points[i].Y);
            if ((pos - at).Length <= 20)
            {
                _polygonVertex = (s, i);
                _drag = DragMode.SelectMove;
                _transformBefore = SnapshotSelection();
                _lastPagePos = ScreenToPage(pos);
                DiagSvc.ArtefactCount(
                    ToolArtefact.PolygonVertexMoved);
                return true;
            }
        }
        return false;
    }

    /// <summary>Hover preview point for the open polygon draft
    /// (mouse/stylus move with no button). Cheap: one segment.</summary>
    private void PolygonHoverTo(Point pos)
    {
        if (!PolygonDraftActive) return;
        _polygonHoverPage = ScreenToPage(pos);
        _polygonHoverValid = true;
        DrawLiveLayer();
    }

    /// <summary>Cancel an open draft (tool change / Esc path):
    /// nothing committed, preview cleared.</summary>
    public void CancelPolygonDraft()
    {
        if (!PolygonDraftActive) return;
        _liveStroke = null;
        _rubberDraggingVertex = false;
        _polygonHoverValid = false;
        DrawLiveLayer();
        InvalidateVisual();
    }
}
