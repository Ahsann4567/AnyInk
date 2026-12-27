using AhsAnnotate.Models;

namespace AhsAnnotate.Foundation;

/// <summary>Screen-annotate logic service (AnyInk.Screen.dll):
/// bubble placement, overlay erase hit-testing, screenshot
/// naming and free-area crop maths behind an interface. The
/// overlay/bubble WINDOWS stay in AnyInk.ScreenUi.dll and stay
/// lazy (constructed only when Screen first opens, as before);
/// this service is pure logic and loads no UI assembly.</summary>
public interface IScreenAnnotateService
{
    double DistanceToSegment(double px, double py, double ax,
                             double ay, double bx, double by);
    bool StrokeHit(Stroke stroke, double cx, double cy,
                   double radius);
    List<Stroke> EraseHit(IReadOnlyList<Stroke> strokes,
                          double cx, double cy, double radius);
    (double X, double Y) BubbleDefaultPosition(
        double bubbleSize, double screenW, double screenH);
    (double X, double Y) ClampBubble(
        double x, double y, double bubbleSize, double monLeft,
        double monTop, double monW, double monH);
    string ScreenshotFileName(DateTime now);
    (double X, double Y, double W, double H) NormalizeFreeRect(
        double x1, double y1, double x2, double y2,
        double stageW, double stageH);
    bool IsUsableFreeRect(double w, double h);
    (int X, int Y, int W, int H) CropPixels(
        double x, double y, double w, double h, double dipW,
        double dipH, int pxW, int pxH);
    List<InkPoint> FitQuad(double pageW, double pageH,
                           int imgPxW, int imgPxH);
}
