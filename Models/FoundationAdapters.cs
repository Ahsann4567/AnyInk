using AhsAnnotate.Models;

namespace AhsAnnotate.Foundation;

/// <summary>
/// Real adapters for the pure module interfaces (item 3).
/// Each adapter only forwards to the existing static module —
/// no logic, numbers or policy live here, so behaviour is
/// identical to the direct calls they replace. This file
/// compiles into AnyInk.Platform.dll (which references Touch,
/// Canvas, Geometry, Screen and Dock); the interfaces live in
/// their own module DLLs, so a feature module can be replaced
/// behind its interface without touching consumers.
/// </summary>
public sealed class TouchPalmService : ITouchPalmService
{
    public double EraserCursorWidth =>
        PalmFormulaModule.EraserCursorWidth;
    public double EraserCursorHeight =>
        PalmFormulaModule.EraserCursorHeight;
    public int MaxWriters => PalmFormulaModule.MaxWriters;
    public bool IsBigTouch(PalmFormulaPath path, double width,
                           double height) =>
        PalmFormulaModule.IsBigTouch(path, width, height);
    public (bool OverIr, bool OverCapacitive) RawThresholdFlags(
        double width, double height) =>
        PalmFormulaModule.RawThresholdFlags(width, height);
    public PalmFormulaAdmission Admit(
        bool multitouchOn, bool isPen, bool isBigTouch,
        bool eraserTool, int activeWriters,
        double nearestWriterMm, bool nearestWriterYoung) =>
        PalmFormulaModule.Admit(multitouchOn, isPen, isBigTouch,
            eraserTool, activeWriters, nearestWriterMm,
            nearestWriterYoung);
}

public sealed class InkEngineService : IInkEngineService
{
    public byte SegmentBrushAlpha =>
        (byte)WetInkSegmentLogic.SegmentBrushAlpha;
    public int MaxSegmentVisuals =>
        WetInkSegmentLogic.MaxSegmentVisuals;
    public int DeferredUiRetryMs =>
        WetInkSegmentLogic.DeferredUiRetryMs;
    public double HoldbackArc(double width, InkProfile profile,
                              bool pressureSensitive) =>
        WetInkSegmentLogic.HoldbackArc(width, profile,
                                       pressureSensitive);
    public double MinBatchArc(bool isHighlighter) =>
        WetInkSegmentLogic.MinBatchArc(isHighlighter);
    public int EmitCount(IReadOnlyList<double> cumArcFromAnchor,
                         double arcFromAnchorToTip,
                         double holdbackArc, double minBatchArc,
                         int maxPending) =>
        WetInkSegmentLogic.EmitCount(cumArcFromAnchor,
            arcFromAnchorToTip, holdbackArc, minBatchArc,
            maxPending);
    public double GroupOpacity(bool isHighlighter,
                               int colorAlpha,
                               double effectiveOpacity) =>
        WetInkSegmentLogic.GroupOpacity(isHighlighter,
            colorAlpha, effectiveOpacity);
    public WetInkSegmentLogic.SegmentRect BoundsOf(
        IReadOnlyList<(double X, double Y)> lefts,
        IReadOnlyList<(double X, double Y)> rights,
        double pad = 1.0) =>
        WetInkSegmentLogic.BoundsOf(lefts, rights, pad);
    public WetInkSegmentLogic.SegmentRect CapsuleBounds(
        double ax, double ay, double bx, double by,
        double radius) =>
        WetInkSegmentLogic.CapsuleBounds(ax, ay, bx, by, radius);
    public bool ShouldDeferUiWork(
        WetInkSegmentLogic.UiWorkKind kind, bool inkActive) =>
        WetInkSegmentLogic.ShouldDeferUiWork(kind, inkActive);
    public void WriteSegmentSamples(
        InkPoint a, InkPoint b, InkPoint c, bool isFirst,
        InkSampleBuffer buffer) =>
        InkCore.WriteSegmentSamples(a, b, c, isFirst, buffer);
    public void WriteLiveTipSamples(
        InkPoint start, IReadOnlyList<InkPoint> remaining,
        InkPoint? predicted, InkSampleBuffer buffer) =>
        InkCore.WriteLiveTipSamples(start, remaining, predicted,
                                    buffer);
}

public sealed class ShapeGeometryService : IShapeGeometryService
{
    public (double MinX, double MinY, double MaxX, double MaxY)
        Bounds(Stroke stroke) => ShapeGeometry.Bounds(stroke);
    public double Radius(Stroke stroke) =>
        ShapeGeometry.Radius(stroke);
    public List<ShapeGeometry.Seg> Segments(Stroke stroke) =>
        ShapeGeometry.Segments(stroke);
    public (double Cx, double Cy, double Rx, double Ry)
        EllipseParams(Stroke stroke) =>
        ShapeGeometry.EllipseParams(stroke);
    public bool HitTest(Stroke stroke, double x, double y,
                        double tolerance,
                        bool includeTableInterior = false) =>
        ShapeGeometry.HitTest(stroke, x, y, tolerance,
                              includeTableInterior);
    public InkPoint Constrain(ShapeKind kind, InkPoint start,
                              InkPoint end) =>
        ShapeGeometry.Constrain(kind, start, end);
    public List<InkPoint> SnapshotPoints(Stroke stroke) =>
        ShapeGeometry.SnapshotPoints(stroke);
    public void Translate(Stroke stroke, double dx, double dy) =>
        ShapeGeometry.Translate(stroke, dx, dy);
    public double ScaleAbout(Stroke stroke, double anchorX,
                             double anchorY, double factor) =>
        ShapeGeometry.ScaleAbout(stroke, anchorX, anchorY,
                                 factor);
    public void RotateAbout(Stroke stroke, double cx, double cy,
                            double radians) =>
        ShapeGeometry.RotateAbout(stroke, cx, cy, radians);
    public ShapeGeometry.Seg TableLineSegment(
        Stroke stroke, bool isRow, int index) =>
        ShapeGeometry.TableLineSegment(stroke, isRow, index);
    public (bool IsRow, int Index, double Distance)?
        TableLineHit(Stroke stroke, double x, double y,
                     double tolerancePt) =>
        ShapeGeometry.TableLineHit(stroke, x, y, tolerancePt);
    public void MoveTableLine(Stroke stroke, bool isRow,
                              int index, double x, double y) =>
        ShapeGeometry.MoveTableLine(stroke, isRow, index, x, y);
    public void EnsureTableLinePositions(Stroke stroke) =>
        ShapeGeometry.EnsureTableLinePositions(stroke);
}

public sealed class SubjectShapesService : ISubjectShapesService
{
    // Adapter construction loads nothing: SubjectShapesLoader
    // itself lazy-loads AnyInk.SubjectShapes.dll on first
    // subject use, exactly as before.
    public bool IsLoaded => SubjectShapesLoader.IsLoaded;
    public IReadOnlyList<SubjectShapeInfo> List(ClassType type) =>
        SubjectShapesLoader.List(type);
    public IReadOnlyList<SubjectPrimitive> Primitives(
        string? id) => SubjectShapesLoader.Primitives(id);
    public byte[]? IconBytes(string? id) =>
        SubjectShapesLoader.IconBytes(id);
}

public sealed class GeometryService : IGeometryService
{
    public double PtToCm(double pt) => GeometryMath.PtToCm(pt);
    public List<InkPoint> CompassArcPoints(
        double cx, double cy, double radius,
        double startAngleRad, double sweepRad,
        double pressure = 0.5) =>
        GeometryMath.CompassArcPoints(cx, cy, radius,
            startAngleRad, sweepRad, pressure);
    public double AccumulateSweep(double accumulated,
                                  double prevAngleRad,
                                  double newAngleRad) =>
        GeometryMath.AccumulateSweep(accumulated, prevAngleRad,
                                     newAngleRad);
    public double Distance(double x1, double y1, double x2,
                           double y2) =>
        GeometryMath.Distance(x1, y1, x2, y2);
    public double SnapAngleDeg(double angleDeg,
                               double stepDeg = 15,
                               double toleranceDeg = 3.5) =>
        GeometryMath.SnapAngleDeg(angleDeg, stepDeg,
                                  toleranceDeg);
    public ((double X, double Y) A, (double X, double Y) B,
            (double X, double Y) C)
        SetSquareVertices(bool is45, double longLeg) =>
        GeometryMath.SetSquareVertices(is45, longLeg);
    public (double X, double Y) Transform(
        double localX, double localY, double centerX,
        double centerY, double angleDeg) =>
        GeometryMath.Transform(localX, localY, centerX, centerY,
                               angleDeg);
    public (double X, double Y) InverseTransform(
        double x, double y, double centerX, double centerY,
        double angleDeg) =>
        GeometryMath.InverseTransform(x, y, centerX, centerY,
                                      angleDeg);
    public ((double X, double Y) Point, double Distance)
        ProjectOnSegment(double px, double py, double x1,
                         double y1, double x2, double y2) =>
        GeometryMath.ProjectOnSegment(px, py, x1, y1, x2, y2);
    public bool InsideTriangle(double px, double py,
                               (double X, double Y) a,
                               (double X, double Y) b,
                               (double X, double Y) c) =>
        GeometryMath.InsideTriangle(px, py, a, b, c);
}

public sealed class ScreenAnnotateService
    : IScreenAnnotateService
{
    public double DistanceToSegment(double px, double py,
                                    double ax, double ay,
                                    double bx, double by) =>
        ScreenInkLogic.DistanceToSegment(px, py, ax, ay, bx, by);
    public bool StrokeHit(Stroke stroke, double cx, double cy,
                          double radius) =>
        ScreenInkLogic.StrokeHit(stroke, cx, cy, radius);
    public List<Stroke> EraseHit(IReadOnlyList<Stroke> strokes,
                                 double cx, double cy,
                                 double radius) =>
        ScreenInkLogic.EraseHit(strokes, cx, cy, radius);
    public (double X, double Y) BubbleDefaultPosition(
        double bubbleSize, double screenW, double screenH) =>
        ScreenInkLogic.BubbleDefaultPosition(bubbleSize, screenW,
                                             screenH);
    public (double X, double Y) ClampBubble(
        double x, double y, double bubbleSize, double monLeft,
        double monTop, double monW, double monH) =>
        ScreenInkLogic.ClampBubble(x, y, bubbleSize, monLeft,
                                   monTop, monW, monH);
    public string ScreenshotFileName(DateTime now) =>
        ScreenInkLogic.ScreenshotFileName(now);
    public (double X, double Y, double W, double H)
        NormalizeFreeRect(double x1, double y1, double x2,
                          double y2, double stageW,
                          double stageH) =>
        FreeScreenshotModule.Normalize(x1, y1, x2, y2, stageW,
                                       stageH);
    public bool IsUsableFreeRect(double w, double h) =>
        FreeScreenshotModule.IsUsable(w, h);
    public (int X, int Y, int W, int H) CropPixels(
        double x, double y, double w, double h, double dipW,
        double dipH, int pxW, int pxH) =>
        FreeScreenshotModule.CropPixels(x, y, w, h, dipW, dipH,
                                        pxW, pxH);
    public List<InkPoint> FitQuad(double pageW, double pageH,
                                  int imgPxW, int imgPxH) =>
        FreeScreenshotModule.FitQuad(pageW, pageH, imgPxW,
                                     imgPxH);
}

public sealed class DockService : IDockService
{
    public double MaxMagnify => DockLogic.MaxMagnify;
    public double MaxTotalScale => DockLogic.MaxTotalScale;
    public double MagnifyFactor(double distanceDip) =>
        DockLogic.MagnifyFactor(distanceDip);
    public double OverlapCap(double ownWidthDip,
                             double neighbourWidthDip,
                             double pitchDip,
                             double neighbourScale) =>
        DockLogic.OverlapCap(ownWidthDip, neighbourWidthDip,
                             pitchDip, neighbourScale);
    public double TotalScale(double baseScale,
                             double distanceDip, bool pressed,
                             double overlapCap =
                                 DockLogic.MaxTotalScale,
                             bool enabled = true) =>
        DockLogic.TotalScale(baseScale, distanceDip, pressed,
                             overlapCap, enabled);
    public double RiseDip(double distanceDip) =>
        DockLogic.RiseDip(distanceDip);
    public string ThicknessLabel(double pt) =>
        DockLogic.ThicknessLabel(pt);
    public string LabelFor(string? name, string? tag,
                           string? toolTip) =>
        DockLogic.LabelFor(name, tag, toolTip);
    public double LabelLeft(double iconCentreX, double labelWidth,
                            double dockWidth) =>
        DockLogic.LabelLeft(iconCentreX, labelWidth, dockWidth);
    public string ToolLabel(ToolKind tool) =>
        DockLogic.ToolLabel(tool);
    public ToolbarSelectionModule.Plan DecideToolTap(
        ToolKind current, ToolKind tapped, GeoToolKind geo,
        bool uiSynced, bool keepPopover,
        bool hasActiveSelection = false) =>
        ToolbarSelectionModule.Decide(current, tapped, geo,
            uiSynced, keepPopover, hasActiveSelection);
}

/// <summary>Pure-module registrations (lazy factories: nothing
/// is constructed until first resolve, so registering can never
/// load a lazy pack DLL or slow startup).</summary>
public static class FoundationPureDefaults
{
    public static void Register(IServiceRegistry registry)
    {
        registry.Register<ITouchPalmService>(
            () => new TouchPalmService());
        registry.Register<IInkEngineService>(
            () => new InkEngineService());
        registry.Register<IShapeGeometryService>(
            () => new ShapeGeometryService());
        registry.Register<ISubjectShapesService>(
            () => new SubjectShapesService());
        registry.Register<IGeometryService>(
            () => new GeometryService());
        registry.Register<IScreenAnnotateService>(
            () => new ScreenAnnotateService());
        registry.Register<IDockService>(() => new DockService());
    }
}
