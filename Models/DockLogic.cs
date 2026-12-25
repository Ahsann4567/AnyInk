namespace AhsAnnotate.Models;

/// <summary>
/// Pure premium-dock maths (no WPF types, logic-testable):
/// mouse-only magnification falloff and short tool labels.
/// Magnification is a RenderTransform only — layout never moves,
/// so neighbouring buttons never shift under the finger/mouse.
/// </summary>
public static class DockLogic
{
    /// <summary>Hovered icon grows lightly to ~1.10x (before base).</summary>
    public const double MaxMagnify = 1.10;

    /// <summary>Hard cap on total scale so a selected (already
    /// 1.14x) tool under the mouse stays tasteful, not huge.</summary>
    public const double MaxTotalScale = 1.22;

    /// <summary>Light hover zoom + neighbour shrink (teacher):
    /// hovered ~1.10, immediate neighbours (~42 DIP) ~0.95 so
    /// icons never touch/overlap, back to 1.0 two seats away.</summary>
    public static double MagnifyFactor(double distanceDip)
    {
        double ad = Math.Abs(distanceDip);
        double grow = (MaxMagnify - 1.0) * Math.Exp(-Math.Pow(ad / 28.0, 2));
        double shrink = 0.06 * Math.Exp(-Math.Pow((ad - 48.0) / 26.0, 2));
        return 1.0 + grow - shrink;
    }

    /// <summary>Smallest clear gap (DIP) kept between neighbouring
    /// dock buttons at any magnification: they never touch.</summary>
    public const double MinNeighbourGapDip = 1.0;

    /// <summary>Overlap cap for one dock button: the largest scale
    /// whose half-width still leaves <see cref="MinNeighbourGapDip"/>
    /// clear of a neighbour <paramref name="pitchDip"/> away
    /// (centre to centre) currently scaled by
    /// <paramref name="neighbourScale"/>. The selected base (1.14)
    /// alone overran the 42-DIP pitch, and selected+hover (1.22)
    /// overran it by more, so magnification and the selected base
    /// are both capped by the actual neighbour geometry instead of
    /// one flat maximum. Floored at 1.0: a plain button is never
    /// shrunk below its layout size to make room — the growing
    /// neighbour is the one capped (both sides capped this way
    /// keeps the pair clear, since an uncapped plain pair already
    /// fits its pitch with the margins to spare).</summary>
    public static double OverlapCap(double ownWidthDip,
                                    double neighbourWidthDip,
                                    double pitchDip,
                                    double neighbourScale)
    {
        if (ownWidthDip <= 0 || neighbourWidthDip <= 0 || pitchDip <= 0)
            return MaxTotalScale;
        double room = pitchDip - MinNeighbourGapDip
                      - neighbourWidthDip * neighbourScale / 2.0;
        return Math.Max(1.0, 2.0 * room / ownWidthDip);
    }

    /// <summary>Total render scale = base (selected 1.14 / colour
    /// 1.12 / plain 1.0) x magnification x press, capped by the
    /// flat maximum and by the neighbour overlap cap. A disabled
    /// button never magnifies and never press-shrinks: it rests at
    /// its (capped) base scale however close the mouse is.</summary>
    public static double TotalScale(double baseScale, double distanceDip,
                                    bool pressed,
                                    double overlapCap = MaxTotalScale,
                                    bool enabled = true)
    {
        double cap = Math.Min(MaxTotalScale, overlapCap);
        if (!enabled) return Math.Min(baseScale, cap);
        double scale = baseScale * MagnifyFactor(distanceDip);
        if (pressed) scale *= 0.92;
        return Math.Min(scale, cap);
    }

    /// <summary>Hovered icon rises a few DIP above the dock.</summary>
    public static double RiseDip(double distanceDip)
    {
        double d = Math.Abs(distanceDip) / 55.0;
        return -4.0 * Math.Exp(-d * d);
    }

    /// <summary>Thickness dock label: the actual point value a
    /// click sets ("1 pt" / "2 pt" / "3 pt", slider values like
    /// "2.4 pt" likewise) — never the word "Thickness".</summary>
    public static string ThicknessLabel(double pt) =>
        pt.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)
        + " pt";

    /// <summary>Short floating label for a toolbar control, derived
    /// from its name/tag/tooltip so every existing control gets a
    /// label without renaming handlers or changing order. Empty
    /// means NO label: colour buttons never show a name, and
    /// thickness circles show their pt value instead (resolved
    /// live by the dock, which knows the active tool).</summary>
    public static string LabelFor(string? name, string? tag,
                                  string? toolTip)
    {
        string key = (tag ?? "") + " " + (name ?? "");
        if (key.Contains("Pointer")) return "Pointer";
        if (key.Contains("Highlighter")) return "Highlighter";
        if (key.Contains("Pen")) return "Pen";
        if (key.Contains("Eraser")) return "Eraser";
        if (key.Contains("Geometry")) return "Geometry";
        if (key.Contains("Text")) return "Text";
        if (key.Contains("Shapes")) return "Shapes";
        if (key.Contains("Screen")) return "Screen annotate";
        if (key.Contains("Select") || key.Contains("Lasso"))
            return "Select";
        if (key.Contains("Undo")) return "Undo";
        if (key.Contains("Redo")) return "Redo";
        if (key.Contains("Fit")) return "Fit";
        if (key.Contains("ZoomOut")) return "Zoom out";
        if (key.Contains("ZoomIn")) return "Zoom in";
        if (key.Contains("PrevTab")) return "Previous tab";
        if (key.Contains("NextTab")) return "Next tab";
        if (key.Contains("PrevPage")) return "Previous page";
        if (key.Contains("NextPage")) return "Next page";
        if (key.Contains("Count")) return "Slides";
        if (key.Contains("AddPage")) return "Add page";
        if (key.Contains("Lock")) return "Movement lock";
        if (key.Contains("Fullscreen")) return "Fullscreen (F11)";
        if (key.Contains("Colour") || key.Contains("Color")) return "";
        if (key.Contains("Thickness")) return ""; // pt value, live-resolved
        if (key.Contains("Grip")) return "Hide toolbar";
        if (!string.IsNullOrWhiteSpace(toolTip))
        {
            // "Front colour — tap to use..." -> "Front colour"
            string first = toolTip.Split('—', ':', '(')[0].Trim();
            if (first.Length > 0 && first.Length <= 24) return first;
        }
        return "Tool";
    }

    /// <summary>Left edge for the floating name pill so its centre
    /// sits EXACTLY over the icon centre (middle-aligned), clamped
    /// only at the dock edges. Pure + tested: the board report was
    /// Highlighter/Eraser names landing over Pointer/Pen.</summary>
    public static double LabelLeft(double iconCentreX, double labelWidth,
                                   double dockWidth)
    {
        if (labelWidth <= 0) return iconCentreX;
        double maxLeft = Math.Max(0, dockWidth - labelWidth);
        return Math.Clamp(iconCentreX - labelWidth / 2.0, 0, maxLeft);
    }

    /// <summary>Label shown when a tool becomes active.</summary>
    public static string ToolLabel(ToolKind tool) => tool switch
    {
        ToolKind.Pointer => "Pointer",
        ToolKind.Pen => "Pen",
        ToolKind.Highlighter => "Highlighter",
        ToolKind.Laser => "Laser pointer",
        ToolKind.Eraser => "Eraser",
        ToolKind.Shapes => "Shapes",
        ToolKind.Select => "Select: Rectangle",
        ToolKind.Lasso => "Select: Lasso",
        ToolKind.Stamp => "Stamp",
        ToolKind.Text => "Text",
        _ => tool.ToString(),
    };
}
