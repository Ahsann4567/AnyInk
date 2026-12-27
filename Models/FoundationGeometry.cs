using AhsAnnotate.Models;

namespace AhsAnnotate.Foundation;

/// <summary>Geometry-box maths service (AnyInk.Geometry.dll):
/// compass arc, divider distance, set-square triangles, angle
/// snapping and edge-snap projection behind an interface for
/// the canvas geometry overlays. Adapter forwards to
/// GeometryMath unchanged.</summary>
public interface IGeometryService
{
    double PtToCm(double pt);
    List<InkPoint> CompassArcPoints(
        double cx, double cy, double radius,
        double startAngleRad, double sweepRad,
        double pressure = 0.5);
    double AccumulateSweep(double accumulated,
                           double prevAngleRad,
                           double newAngleRad);
    double Distance(double x1, double y1, double x2, double y2);
    double SnapAngleDeg(double angleDeg, double stepDeg = 15,
                        double toleranceDeg = 3.5);
    ((double X, double Y) A, (double X, double Y) B,
     (double X, double Y) C)
        SetSquareVertices(bool is45, double longLeg);
    (double X, double Y) Transform(
        double localX, double localY, double centerX,
        double centerY, double angleDeg);
    (double X, double Y) InverseTransform(
        double x, double y, double centerX, double centerY,
        double angleDeg);
    ((double X, double Y) Point, double Distance)
        ProjectOnSegment(double px, double py, double x1,
                         double y1, double x2, double y2);
    bool InsideTriangle(double px, double py,
                        (double X, double Y) a,
                        (double X, double Y) b,
                        (double X, double Y) c);
}
