using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AhsAnnotate.Models;

namespace AhsAnnotate;

/// <summary>
/// One responsive scale for the whole UI, so it fits beautifully on
/// ANY monitor (teacher's formula request). Baseline 1920x1080 DIP;
/// ChromeLogic.UiScale derives a single factor from the window DIP
/// size — a 4K smartboard at 150-300% Windows scaling reports a
/// much smaller DIP size, which is why the fixed chrome used to run
/// off the right edge and the toolbar filled ~91% of the width.
/// The same factor scales top bar, bottom toolbar, thumbnail and
/// library panels, popovers, clock, bubble and overlays uniformly:
/// everything stays visible, nothing hidden, no overflow menu.
/// Recomputed on every resize / fullscreen / monitor change (DIP
/// size changes fire SizeChanged). The page view transform is never
/// touched here (view invariant; A4 Fit Width intact).
/// </summary>
public partial class MainWindow
{
    private bool _responsiveInit;
    private double _topBarNaturalWidth;
    private double _toolbarNaturalWidth;
    private double _uiScale = 1;
    private (double W, double H, double Scale) _lastResponsive;

    private void InitResponsive()
    {
        if (_responsiveInit) return;
        _responsiveInit = true;
        // Popovers scroll instead of clipping on short stages.
        foreach (var pop in new[] { PenPop, HighlighterPop, EraserPop, SelectPop, ShapesPop, GeometryPop, PageColourPop, AboutOverlay })
            MakeScrollable(pop);
        SizeChanged += (_, _) => ApplyResponsive();
        ApplyResponsive();
    }

    private static void MakeScrollable(Border? border)
    {
        if (border?.Child is not UIElement child || child is ScrollViewer) return;
        border.Child = null;
        border.Child = new ScrollViewer
        {
            Content = child,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            PanningMode = PanningMode.VerticalOnly,
        };
    }

    internal void ApplyResponsive(bool force = false)
    {
        // During an atomic fullscreen transition intermediate
        // SizeChanged events must not relayout/present half-states;
        // the transition runs this once, forced, before presenting.
        if (!force && FullscreenTransitionModule
                .SuppressIntermediateLayout(FullscreenTransitioning))
            return;
        try
        {
            double winW = ActualWidth, winH = ActualHeight;
            double stageW = Stage?.ActualWidth ?? 0;
            double stageH = Stage?.ActualHeight ?? 0;
            if (winW <= 0 || winH <= 0) return;

            _topBarNaturalWidth = NaturalWidth(TopBarContent, _topBarNaturalWidth, 24);
            // Fit pill is always in the dock now (measured in
            // ToolbarContent); small margin only.
            _toolbarNaturalWidth = NaturalWidth(ToolbarContent, _toolbarNaturalWidth, 24);
            _uiScale = ChromeLogic.UiScale(winW, winH,
                                           _topBarNaturalWidth,
                                           _toolbarNaturalWidth);
            // Note idle-UI: unchanged size+scale = no relayout
            // work at all (SizeChanged storms during annotation
            // must not re-transform 22 chrome elements).
            if (!force && _lastResponsive == (winW, winH, _uiScale))
                return;
            _lastResponsive = (winW, winH, _uiScale);
            var transform = Math.Abs(_uiScale - 1) < 0.001
                ? Transform.Identity
                : new ScaleTransform(_uiScale, _uiScale);

            // Uniform scale on every piece of chrome.
            foreach (var el in new FrameworkElement?[]
                     {
                         TopBarContent, TabBarContent, Toolbar, SelectionBar, TableColBar, TableRowBar, ThumbsPanel,
                         LibraryPanel, PenPop, HighlighterPop, EraserPop, SelectPop, ShapesPop, GeometryPop,
                         PageColourPop, AboutOverlay, SettingsOverlay,
                         RestoreBanner, UpdateBanner, BatchOverlay,
                         GoToOverlay, BusyOverlay, ToolbarPill, ClockText,
                     })
            {
                if (el != null) el.LayoutTransform = transform;
            }
            if (TopBar != null)
                TopBar.Padding = _uiScale >= 0.999
                    ? new Thickness(10, 3, 10, 3)
                    : new Thickness(8, 3, 8, 3);
            // Toolbar cache crispness under the UiScale transform:
            // only touch RenderAtScale on a real change (setting it
            // invalidates the cache for one re-raster).
            if (_toolbarCache != null)
            {
                double want = RenderPolicy.CacheRenderAtScale(
                    _uiScale,
                    GraphicsSvc.Profile.ToolbarCacheMaxScale);
                if (Math.Abs(_toolbarCache.RenderAtScale - want) > 0.01)
                    _toolbarCache.RenderAtScale = want;
            }
            AnchorToolbar(); // fixed bottom-centre, always

            if (stageW > 0 && stageH > 0)
                ClampPanels(stageW / _uiScale, stageH / _uiScale);
        }
        catch (Exception ex)
        {
            // Chrome sizing must never take the app down.
            DiagSvc.AppendError(ex, "ApplyResponsive");
        }
    }

    private static double NaturalWidth(FrameworkElement? el, double cached, double extra)
    {
        if (cached > 0 || el == null) return cached;
        el.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return el.DesiredSize.Width + extra;
    }

    // ----- Panels / popovers / overlays: clamp + scroll -----
    // Sizes here are in unscaled (design) units; the uniform scale
    // transform shrinks them to the real stage.

    private void ClampPanels(double stageW, double stageH)
    {
        // Margins are parent-space DIP (LayoutTransform does not
        // scale them): scale them with the UI or panels/popovers
        // drift away from the dock whenever the scale changes
        // (fullscreen/resize) — same shifting family as Screen.
        double m = _uiScale > 0 ? _uiScale : 1;
        if (ThumbsPanel != null)
        {
            ThumbsPanel.Width = ChromeLogic.ClampPanelWidth(232, stageW, 24, 204);
            ThumbsPanel.MaxHeight = Math.Max(240, stageH - 88);
            ThumbsPanel.Margin = new Thickness(12 * m, 12 * m, 0, 62 * m);
        }
        if (LibraryPanel != null)
        {
            LibraryPanel.Width = ChromeLogic.ClampPanelWidth(320, stageW);
            LibraryPanel.MaxHeight = Math.Max(240, stageH - 88);
            LibraryPanel.Margin = new Thickness(12 * m, 12 * m, 0, 62 * m);
        }
        // Anchor each popover to its live toolbar button centre
        // (clamped to the stage), instead of fixed constants that
        // detach on ultrawide/narrow/scaled displays.
        ClampPop(PenPop, 580, AnchorLeft(PenBtn, 580, 110), stageW, stageH, bottom: true);
        ClampPop(HighlighterPop, 470, AnchorLeft(HighlighterBtn, 470, 150), stageW, stageH, bottom: true);
        ClampPop(EraserPop, 340, AnchorLeft(EraserBtn, 340, 230), stageW, stageH, bottom: true);
        ClampPop(SelectPop, 320, AnchorLeft(SelectBtn, 320, 330), stageW, stageH, bottom: true);
        ClampPop(ShapesPop, 580, AnchorLeft(ShapesBtn, 580, 140), stageW, stageH, bottom: true);
        ClampPop(GeometryPop, 560, AnchorLeft(GeometryBtn, 560, 180), stageW, stageH, bottom: true);
        ClampPop(PageColourPop, 286, 256, stageW, stageH, bottom: false);
        if (AboutOverlay != null)
        {
            AboutOverlay.Width = ChromeLogic.ClampPanelWidth(430, stageW);
            AboutOverlay.MaxHeight = Math.Max(240, stageH - 32);
        }
        if (SettingsOverlay != null)
        {
            SettingsOverlay.Width = ChromeLogic.ClampPanelWidth(780, stageW);
            SettingsOverlay.MaxHeight = Math.Max(300, stageH - 32);
        }
        foreach (var banner in new Border?[] { RestoreBanner, UpdateBanner, BatchOverlay, GoToOverlay, BusyOverlay })
        {
            if (banner == null) continue;
            banner.MaxWidth = Math.Max(280, stageW - 24);
            banner.MaxHeight = Math.Max(200, stageH - 32);
        }
    }

    private double AnchorLeft(FrameworkElement? button, double popDesignW,
                              double fallback)
    {
        try
        {
            if (button == null || Stage == null ||
                button.ActualWidth <= 0 || !button.IsVisible)
                return fallback;
            var centre = button.TransformToAncestor(Stage)
                .Transform(new Point(button.ActualWidth / 2, 0));
            double m = _uiScale > 0 ? _uiScale : 1;
            return centre.X / m - popDesignW / 2;
        }
        catch { return fallback; }
    }

    private void ClampPop(Border? pop, double designW, double desiredLeft,
                                 double stageW, double stageH, bool bottom)
    {
        if (pop == null) return;
        pop.Width = ChromeLogic.ClampPanelWidth(designW, stageW);
        double left = ChromeLogic.ClampPopoverLeft(desiredLeft, pop.Width, stageW);
        double m = _uiScale > 0 ? _uiScale : 1;
        pop.Margin = bottom
            ? new Thickness(left * m, 0, 0, 76 * m)
            : new Thickness(left * m, 12 * m, 0, 0);
        pop.MaxHeight = Math.Max(220, stageH - 96);
    }
}
