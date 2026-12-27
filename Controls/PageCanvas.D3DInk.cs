using System.Windows;
using System.Windows.Media;
using AhsAnnotate.Foundation;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate.Controls;

// Own D3D ink surface integration (2026-12-27): wet segments
// record/render on the ink thread into a Direct3D shared
// surface; the UI thread only presents it (D3DImage) and
// keeps input/toolbar work. Same segments, same geometry,
// same group opacity as the WPF retained-visual path — the
// surface is a layer, never a quality tier. Any device
// failure falls back to WPF visuals mid-stroke by replaying
// the retained points, so ink is never lost. Multitouch two
// writers and Screen Annotate keep the WPF segment path
// (policy in D3DInkLogic.Decide, logged once per stroke).
public sealed partial class PageCanvas
{
    /// <summary>Settings: own D3D ink surface on/off.
    /// Default off until board A/B verdict.</summary>
    public bool D3DInkEnabled { get; set; }

    private static ID3DInkService? _d3dSvc;
    private static ID3DInkService D3DSvc =>
        _d3dSvc ??= AnyInkServices.Resolve<ID3DInkService>();

    private D3DInkSurface? _d3dSurface;
    private bool _d3dFailed;
    private bool _d3dActiveStroke;
    private string _d3dDecisionLog = "";
    // Presenting visuals: segments under tip, group opacity
    // on the container (highlighter translucency once, joints
    // cannot double-darken). Canvas Clip (toolbar exclusion)
    // applies to the whole element, D3D layer included: no
    // ink over the toolbar glass.
    private readonly DrawingVisual _d3dContainer = new();
    private readonly DrawingVisual _d3dSegmentsVisual = new();
    private readonly DrawingVisual _d3dTipVisual = new();

    private void InitD3DVisuals()
    {
        _d3dContainer.Children.Add(_d3dSegmentsVisual);
        _d3dContainer.Children.Add(_d3dTipVisual);
        AddVisualChild(_d3dContainer);
    }

    /// <summary>Decide + arm the D3D layer for this stroke.
    /// Called from BeginLiveInk before the first segment.</summary>
    private void BeginD3DStrokeIfEnabled()
    {
        _d3dActiveStroke = false;
        var (mode, reason) = D3DSvc.Decide(
            D3DInkEnabled, GraphicsSvc.Tier, _d3dFailed,
            MultiTouchActive);
        string log =
            $"mode={mode} reason={reason} tier={GraphicsSvc.Tier}";
        if (log != _d3dDecisionLog)
        {
            _d3dDecisionLog = log;
            DiagSvc.Log("d3d", $"surface {log}");
        }
        if (mode != D3DInkLogic.InkSurfaceMode.D3D) return;
        try
        {
            _d3dSurface ??= new D3DInkSurface(
                Dispatcher,
                detail => DiagSvc.Log("d3d", detail),
                OnD3DSurfaceFailure);
            double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            _d3dSurface.Resize(ActualWidth, ActualHeight, dpi);
            _d3dSurface.BeginStroke();
            PresentD3DImages();
            _d3dActiveStroke = _d3dSurface.IsHealthy;
            if (!_d3dActiveStroke) _d3dFailed = true;
        }
        catch (Exception ex)
        {
            _d3dFailed = true;
            _d3dActiveStroke = false;
            DiagSvc.Log("d3d",
                $"surface fallback reason=create-failed " +
                $"error={ex.Message}");
        }
    }

    private void PresentD3DImages()
    {
        if (_d3dSurface == null) return;
        var rect = new Rect(0, 0,
            Math.Max(1, ActualWidth), Math.Max(1, ActualHeight));
        using (var dc = _d3dSegmentsVisual.RenderOpen())
            dc.DrawImage(_d3dSurface.SegmentsImage, rect);
        using (var dc = _d3dTipVisual.RenderOpen())
            dc.DrawImage(_d3dSurface.TipImage, rect);
    }

    private void SyncD3DGroupOpacity(double opacity) =>
        _d3dContainer.Opacity = opacity;

    private void ClearD3DInk()
    {
        _d3dActiveStroke = false;
        _d3dContainer.Opacity = 1.0;
        _d3dSurface?.Clear();
    }

    /// <summary>Device loss / queue wedge on the ink thread:
    /// session falls back to WPF permanently and the live
    /// stroke replays as retained visuals from its retained
    /// points — no ink lost, writing continues.</summary>
    private void OnD3DSurfaceFailure(string reason)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _d3dFailed = true;
            DiagSvc.Log("d3d",
                $"surface fallback reason={reason} " +
                $"device={_d3dSurface?.DeviceDescription}");
            if (!_d3dActiveStroke) return;
            _d3dActiveStroke = false;
            _d3dSurface?.Clear();
            _d3dContainer.Opacity = 1.0;
            if (_liveStroke == null || _drag != DragMode.Draw)
                return;
            // Replay: FULL shared emission reset (arc length,
            // prev/tip centres, taper state — audit fix),
            // then re-emit every retained sample as WPF
            // segment visuals + tip.
            ResetLiveEmissionState();
            _liveInkVisual.Children.Clear();
            using (_liveTipVisual.RenderOpen()) { }
            _liveInkVisual.Children.Add(_liveTipVisual);
            AppendLiveInkNow();
        });
    }

    private (double X, double Y) PageToDip(
        (double X, double Y) pt) =>
        (pt.X * ViewScale + ViewOffset.X,
         pt.Y * ViewScale + ViewOffset.Y);

    private List<(double X, double Y)> ChainToDip(
        List<(double X, double Y)> chain) =>
        chain.Select(PageToDip).ToList();

    private (byte R, byte G, byte B) LiveRgb()
    {
        var (_, r, g, b) = ExportSvc.ParseColor(
            _liveStroke?.Color ?? CurrentColor);
        return (r, g, b);
    }

    /// <summary>Route one emitted segment to the D3D layer.
    /// Returns false when the WPF visual path must draw it.</summary>
    private bool TryDrawD3DSegment(
        List<(double X, double Y)> lefts,
        List<(double X, double Y)> rights,
        (double X, double Y, double R)? startCap)
    {
        if (!_d3dActiveStroke || _d3dSurface == null)
            return false;
        var (r, g, b) = LiveRgb();
        (double, double, double)? cap = startCap is { } sc
            ? (sc.X * ViewScale + ViewOffset.X,
               sc.Y * ViewScale + ViewOffset.Y,
               sc.R * ViewScale)
            : null;
        _d3dSurface.DrawSegment(
            ChainToDip(lefts), ChainToDip(rights), r, g, b, cap);
        return true;
    }

    private bool TryDrawD3DTip(
        List<(double X, double Y)> lefts,
        List<(double X, double Y)> rights,
        (double X, double Y, double R)? startCap,
        (double X, double Y, double R)? endCap)
    {
        if (!_d3dActiveStroke || _d3dSurface == null)
            return false;
        var (r, g, b) = LiveRgb();
        (double, double, double)? Map(
            (double X, double Y, double R)? c) => c is { } v
            ? (v.X * ViewScale + ViewOffset.X,
               v.Y * ViewScale + ViewOffset.Y,
               v.R * ViewScale)
            : null;
        _d3dSurface.DrawTip(
            ChainToDip(lefts), ChainToDip(rights), r, g, b,
            Map(startCap), Map(endCap));
        return true;
    }

    private bool TryDrawD3DTipDot(
        double cxPage, double cyPage, double radiusPage)
    {
        if (!_d3dActiveStroke || _d3dSurface == null)
            return false;
        var (r, g, b) = LiveRgb();
        _d3dSurface.DrawTipDot(
            cxPage * ViewScale + ViewOffset.X,
            cyPage * ViewScale + ViewOffset.Y,
            radiusPage * ViewScale, r, g, b);
        return true;
    }
}
