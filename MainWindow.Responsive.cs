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

    private void InitResponsive()
    {
        if (_responsiveInit) return;
        _responsiveInit = true;
        // Popovers scroll instead of clipping on short stages.
        foreach (var pop in new[] { PenPop, HighlighterPop, EraserPop, SelectPop, ShapesPop, PageColourPop, AboutOverlay })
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

    internal void ApplyResponsive()
    {
        try
        {
            double winW = ActualWidth, winH = ActualHeight;
            double stageW = Stage?.ActualWidth ?? 0;
            double stageH = Stage?.ActualHeight ?? 0;
            if (winW <= 0 || winH <= 0) return;

            _topBarNaturalWidth = NaturalWidth(TopBarContent, _topBarNaturalWidth, 24);
            // +68: room for the fullscreen Fit button beside zoom.
            _toolbarNaturalWidth = NaturalWidth(ToolbarContent, _toolbarNaturalWidth, 68);
            _uiScale = ChromeLogic.UiScale(winW, winH,
                                           _topBarNaturalWidth,
                                           _toolbarNaturalWidth);
            var transform = Math.Abs(_uiScale - 1) < 0.001
                ? Transform.Identity
                : new ScaleTransform(_uiScale, _uiScale);

            // Uniform scale on every piece of chrome.
            foreach (var el in new FrameworkElement?[]
                     {
                         TopBarContent, TabBarContent, Toolbar, SelectionBar, ThumbsPanel,
                         LibraryPanel, PenPop, HighlighterPop, EraserPop, SelectPop, ShapesPop,
                         PageColourPop, AboutOverlay, StartScreen,
                         RestoreBanner, UpdateBanner, BatchOverlay,
                         GoToOverlay, BusyOverlay, ToolbarPill, ClockText,
                     })
            {
                if (el != null) el.LayoutTransform = transform;
            }
            if (TopBar != null)
                TopBar.Padding = _uiScale >= 0.999
                    ? new Thickness(12, 8, 12, 8)
                    : new Thickness(8, 5, 8, 5);
            // Toolbar cache crispness under the UiScale transform:
            // only touch RenderAtScale on a real change (setting it
            // invalidates the cache for one re-raster).
            if (_toolbarCache != null)
            {
                double want = RenderPolicy.CacheRenderAtScale(_uiScale);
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
            Services.ErrorLog.Append(ex, "ApplyResponsive");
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
        if (ThumbsPanel != null)
        {
            ThumbsPanel.Width = ChromeLogic.ClampPanelWidth(232, stageW, 24, 204);
            ThumbsPanel.MaxHeight = Math.Max(240, stageH - 88);
        }
        if (LibraryPanel != null)
        {
            LibraryPanel.Width = ChromeLogic.ClampPanelWidth(320, stageW);
            LibraryPanel.MaxHeight = Math.Max(240, stageH - 88);
        }
        ClampPop(PenPop, 580, 110, stageW, stageH, bottom: true);
        ClampPop(HighlighterPop, 470, 150, stageW, stageH, bottom: true);
        ClampPop(EraserPop, 340, 230, stageW, stageH, bottom: true);
        ClampPop(SelectPop, 320, 330, stageW, stageH, bottom: true);
        ClampPop(ShapesPop, 580, 140, stageW, stageH, bottom: true);
        ClampPop(PageColourPop, 286, 256, stageW, stageH, bottom: false);
        if (AboutOverlay != null)
        {
            AboutOverlay.Width = ChromeLogic.ClampPanelWidth(430, stageW);
            AboutOverlay.MaxHeight = Math.Max(240, stageH - 32);
        }
        if (StartScreen != null)
        {
            StartScreen.MaxWidth = Math.Max(300, stageW - 32);
            StartScreen.MaxHeight = Math.Max(240, stageH - 32);
        }
        foreach (var banner in new Border?[] { RestoreBanner, UpdateBanner, BatchOverlay, GoToOverlay, BusyOverlay })
        {
            if (banner == null) continue;
            banner.MaxWidth = Math.Max(280, stageW - 24);
            banner.MaxHeight = Math.Max(200, stageH - 32);
        }
    }

    private static void ClampPop(Border? pop, double designW, double desiredLeft,
                                 double stageW, double stageH, bool bottom)
    {
        if (pop == null) return;
        pop.Width = ChromeLogic.ClampPanelWidth(designW, stageW);
        double left = ChromeLogic.ClampPopoverLeft(desiredLeft, pop.Width, stageW);
        pop.Margin = bottom
            ? new Thickness(left, 0, 0, 64)
            : new Thickness(left, 12, 0, 0);
        pop.MaxHeight = Math.Max(220, stageH - 96);
    }
}
