namespace AhsAnnotate.Models;

/// <summary>
/// Screen bubble panel geometry (post-v1.0.16 points 4+5):
/// the Screen button goes into the round bubble only — no full
/// toolbar/title bar along the bottom. Tapping the bubble
/// expands a small panel beside it (right by default, left
/// when the bubble is near the right edge so the panel never
/// leaves the screen); tapping again collapses it. Dragging
/// the bubble moves it and never toggles the panel.
/// Pure/WPF-free for LogicTests; lives in AnyInk.Dock.dll.
/// </summary>
public enum BubblePanelSide { Right, Left }

public static class BubblePanelLogic
{
    public const double BubbleSize = 68;
    public const double PanelWidth = 228;
    public const double PanelGap = 8;

    /// <summary>Tap vs drag: movement under this (DIP, either
    /// axis combined) is a tap; beyond it the bubble drags and
    /// the panel state does not change.</summary>
    public const double TapSlopDip = 10;

    public static bool IsTap(double dxDip, double dyDip) =>
        dxDip * dxDip + dyDip * dyDip <= TapSlopDip * TapSlopDip;

    /// <summary>Panel side for a bubble at bubbleLeft (screen
    /// DIP) on a monitor [monitorLeft, monitorLeft+monitorWidth).
    /// Right unless the panel would cross the right edge; left
    /// only when it fits there, else right clamped by caller.</summary>
    public static BubblePanelSide SideFor(
        double bubbleLeft, double monitorLeft, double monitorWidth)
    {
        double panelRightEdge = bubbleLeft + BubbleSize
            + PanelGap + PanelWidth;
        double monitorRight = monitorLeft + monitorWidth;
        if (panelRightEdge <= monitorRight)
            return BubblePanelSide.Right;
        double panelLeftEdge = bubbleLeft - PanelGap - PanelWidth;
        return panelLeftEdge >= monitorLeft
            ? BubblePanelSide.Left
            : BubblePanelSide.Right;
    }

    /// <summary>Window bounds (left, width) for the bubble
    /// window so the BUBBLE itself never moves when the panel
    /// opens/closes: opening left shifts the window left by
    /// panel+gap; opening right only widens it.</summary>
    public static (double Left, double Width) WindowBounds(
        double bubbleLeft, bool expanded, BubblePanelSide side)
    {
        if (!expanded) return (bubbleLeft, BubbleSize);
        double width = BubbleSize + PanelGap + PanelWidth;
        return side == BubblePanelSide.Left
            ? (bubbleLeft - PanelGap - PanelWidth, width)
            : (bubbleLeft, width);
    }

    /// <summary>Slide-add fit (peer caution): the captured
    /// screen annotation lands on the slide with a margin,
    /// aspect ratio preserved exactly; later corner resize
    /// keeps the same ratio (only resize, never stretch).</summary>
    public static (double X, double Y, double W, double H) FitWithMargin(
        double pageW, double pageH, double imgW, double imgH,
        double marginFraction = 0.06)
    {
        if (pageW <= 0 || pageH <= 0 || imgW <= 0 || imgH <= 0)
            return (0, 0, Math.Max(1, pageW), Math.Max(1, pageH));
        double availW = pageW * (1 - 2 * marginFraction);
        double availH = pageH * (1 - 2 * marginFraction);
        double scale = Math.Min(availW / imgW, availH / imgH);
        double w = imgW * scale, h = imgH * scale;
        return ((pageW - w) / 2, (pageH - h) / 2, w, h);
    }

    /// <summary>Corner resize keeping aspect: height follows
    /// width by the original ratio, clamped inside the page.</summary>
    public static (double W, double H) ResizeKeepingRatio(
        double newWidth, double ratioWH,
        double maxW, double maxH)
    {
        if (ratioWH <= 0 || newWidth <= 0) return (1, 1);
        double w = Math.Min(newWidth, maxW);
        double h = w / ratioWH;
        if (h > maxH) { h = maxH; w = h * ratioWH; }
        return (Math.Max(1, w), Math.Max(1, h));
    }

    /// <summary>Capture resolution cap for weak PCs: longest
    /// side at most this many pixels, ratio preserved.</summary>
    public const int CaptureMaxSidePx = 2560;
    public static (int W, int H) CapCapture(int w, int h)
    {
        if (w <= 0 || h <= 0) return (w, h);
        int longest = Math.Max(w, h);
        if (longest <= CaptureMaxSidePx) return (w, h);
        double s = (double)CaptureMaxSidePx / longest;
        return (Math.Max(1, (int)Math.Round(w * s)),
                Math.Max(1, (int)Math.Round(h * s)));
    }
}
