using AhsAnnotate.Models;

namespace AhsAnnotate.Foundation;

/// <summary>Ink engine service (AnyInk.Canvas.dll): wet-ink
/// segment policy (item 2) plus the InkCore curve sampler,
/// behind one interface for the page canvas, multitouch
/// contacts and the screen overlay. Adapter forwards to
/// WetInkSegmentLogic/InkCore unchanged: segment emission,
/// holdback, group opacity and deferral numbers are identical
/// on every PC (item 1 one-path).</summary>
public interface IInkEngineService
{
    byte SegmentBrushAlpha { get; }
    int MaxSegmentVisuals { get; }
    int DeferredUiRetryMs { get; }
    double HoldbackArc(double width, InkProfile profile,
                       bool pressureSensitive);
    double MinBatchArc(bool isHighlighter);
    int EmitCount(IReadOnlyList<double> cumArcFromAnchor,
                  double arcFromAnchorToTip, double holdbackArc,
                  double minBatchArc, int maxPending);
    double GroupOpacity(bool isHighlighter, int colorAlpha,
                        double effectiveOpacity);
    WetInkSegmentLogic.SegmentRect BoundsOf(
        IReadOnlyList<(double X, double Y)> lefts,
        IReadOnlyList<(double X, double Y)> rights,
        double pad = 1.0);
    WetInkSegmentLogic.SegmentRect CapsuleBounds(
        double ax, double ay, double bx, double by,
        double radius);
    bool ShouldDeferUiWork(WetInkSegmentLogic.UiWorkKind kind,
                           bool inkActive);
    void WriteSegmentSamples(InkPoint a, InkPoint b, InkPoint c,
                             bool isFirst, InkSampleBuffer buffer);
    void WriteLiveTipSamples(InkPoint start,
                             IReadOnlyList<InkPoint> remaining,
                             InkPoint? predicted,
                             InkSampleBuffer buffer);
}

/// <summary>Shape geometry service (AnyInk.Canvas.dll): the
/// bounds/segments/hit-test/transform surface renderers and
/// selection editing consume, behind an interface. Adapter
/// forwards to ShapeGeometry unchanged.</summary>
public interface IShapeGeometryService
{
    (double MinX, double MinY, double MaxX, double MaxY)
        Bounds(Stroke stroke);
    double Radius(Stroke stroke);
    List<ShapeGeometry.Seg> Segments(Stroke stroke);
    (double Cx, double Cy, double Rx, double Ry)
        EllipseParams(Stroke stroke);
    bool HitTest(Stroke stroke, double x, double y,
                 double tolerance,
                 bool includeTableInterior = false);
    InkPoint Constrain(ShapeKind kind, InkPoint start,
                       InkPoint end);
    List<InkPoint> SnapshotPoints(Stroke stroke);
    void Translate(Stroke stroke, double dx, double dy);
    double ScaleAbout(Stroke stroke, double anchorX,
                      double anchorY, double factor);
    void RotateAbout(Stroke stroke, double cx, double cy,
                     double radians);
    ShapeGeometry.Seg TableLineSegment(Stroke stroke,
                                       bool isRow, int index);
    (bool IsRow, int Index, double Distance)? TableLineHit(
        Stroke stroke, double x, double y, double tolerancePt);
    void MoveTableLine(Stroke stroke, bool isRow, int index,
                       double x, double y);
    void EnsureTableLinePositions(Stroke stroke);
}

/// <summary>Subject-shape pack service (AnyInk.Canvas.dll):
/// the lazy AnyInk.SubjectShapes.dll stays lazy — resolving
/// this service constructs only the adapter; the pack loads
/// on the first subject List/Primitives/IconBytes call,
/// exactly as SubjectShapesLoader behaved before.</summary>
public interface ISubjectShapesService
{
    bool IsLoaded { get; }
    IReadOnlyList<SubjectShapeInfo> List(ClassType type);
    IReadOnlyList<SubjectPrimitive> Primitives(string? id);
    byte[]? IconBytes(string? id);
}
