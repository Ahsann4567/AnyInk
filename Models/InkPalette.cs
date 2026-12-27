namespace AhsAnnotate.Models;

/// <summary>
/// Pure ink-settings logic (no WPF): the five front colours, their
/// editable slots, and per-tool thickness ranges/presets. The toolbar
/// front dots and the pen/highlighter popover grids are the SAME five
/// slots. A colour pick (wheel / hex / recent / eyedropper) is a
/// CUSTOM colour and never touches the main five; a slot changes
/// only when the teacher explicitly arms that slot for editing
/// (pencil badge) and then picks. Headless-testable.
/// </summary>
public static class InkPalette
{
    public const int SlotCount = 5;

    /// <summary>Front five, teacher's defaults: white, yellow, green,
    /// pink, blue.</summary>
    public static readonly string[] DefaultFrontColors =
    {
        "#FFFFFFFF", // white
        "#FFFACC15", // yellow
        "#FF22C55E", // green
        "#FFEC4899", // pink
        "#FF3B82F6", // blue
    };

    /// <summary>Exactly five valid slot colours: persisted values are
    /// canonicalised, missing/invalid slots fall back to the default
    /// for that slot (never to another slot's colour).</summary>
    public static List<string> NormalizePalette(IEnumerable<string>? colors)
    {
        var list = colors?.ToList() ?? new List<string>();
        var result = new List<string>(SlotCount);
        for (int i = 0; i < SlotCount; i++)
            result.Add(i < list.Count
                ? ColorMath.ParseHex(list[i]) ?? DefaultFrontColors[i]
                : DefaultFrontColors[i]);
        return result;
    }

    public static int NormalizeSlot(int slot) =>
        Math.Clamp(slot, 0, SlotCount - 1);

    /// <summary>Slot whose colour equals <paramref name="hex"/>, else -1.</summary>
    public static int SlotOf(IReadOnlyList<string> palette, string? hex)
    {
        string? parsed = ColorMath.ParseHex(hex);
        if (parsed == null) return -1;
        for (int i = 0; i < palette.Count; i++)
            if (string.Equals(palette[i], parsed, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    public const string DefaultCustomColor = "#FF8B5CF6"; // violet

    /// <summary>Default pen slot: blue. White was the old
    /// default and is invisible on a white page — the board
    /// report "pen does not write until colour is selected"
    /// was white ink on white. White stays a front colour
    /// for dark slides, chosen explicitly.</summary>
    public const int DefaultPenSlot = 4;

    public static bool IsNearWhite(string? hex)
    {
        var parsed = ColorMath.ParseHex(hex);
        if (parsed == null) return false;
        var (_, r, g, b) = ColorMath.SplitHex(parsed);
        return r >= 235 && g >= 235 && b >= 235;
    }

    /// <summary>Palette separation rule: with no slot armed for
    /// editing, a pick is custom-only and the palette is untouched.
    /// With a slot armed, the pick rewrites exactly that slot.
    /// Returns true when the palette changed.</summary>
    public static bool ApplyPick(List<string> palette, int? editingSlot, string hex)
    {
        string? parsed = ColorMath.ParseHex(hex);
        if (parsed == null || editingSlot is not int slot ||
            slot < 0 || slot >= palette.Count)
            return false;
        palette[slot] = parsed;
        return true;
    }

    // ----- Thickness: pen and highlighter are independent -----

    public const double PenThicknessMin = 0.5;
    public const double PenThicknessMax = 24.0;
    public const double PenThicknessDefault = 2.0;

    public const double HighlighterThicknessMin = 2.0;
    public const double HighlighterThicknessMax = 64.0;
    public const double HighlighterThicknessDefault = 20.0;

    /// <summary>Toolbar front three circles, pen values
    /// (small/medium/large). Teacher decision: 1 / 2 / 3, default
    /// the middle 2, the SAME for every pen and brush (one shared
    /// thickness, no per-pen multiplier); the popover slider inside
    /// is for anyone who wants more or less than the circles.</summary>
    public static readonly double[] PenThicknessPresets = { 1.0, 2.0, 3.0 };

    /// <summary>Same front three circles while the highlighter is the
    /// active tool. A highlighter is a wide translucent band, so its
    /// three levels stay wide (1/2/3 would be a pen line); its own
    /// popover slider gives more/less the same way.</summary>
    public static readonly double[] HighlighterThicknessPresets = { 20.0, 36.0, 54.0 };

    /// <summary>Shape/geometry stroke thickness: its own slider in the
    /// shapes picker, independent of pen thickness, but on the SAME
    /// settled scale. (The old 4.5 default and the 2/4.5/8 front
    /// circles invented around it in Dec 2026 silently changed the
    /// preset scale for shapes/compass only — removed.)</summary>
    public const double ShapeThicknessDefault = 2.0;

    /// <summary>Same front three circles while Shapes is the active
    /// tool: they set shape thickness (and restyle the selected
    /// shape/table/compass art), never pen thickness. The values are
    /// the settled 1 / 2 / 3, default middle 2, exactly the pen
    /// presets — no tool silently changes the preset scale; the
    /// shapes-picker slider still gives more/less (thicker included).</summary>
    public static readonly double[] ShapeThicknessPresets =
        PenThicknessPresets;
    public static double ClampShapeThickness(double value) =>
        ClampPenThickness(value);

    /// <summary>Stamp half-size range: tiny rating stars to big
    /// markers, teacher slider in the stamp panel.</summary>
    public const double StampSizeMin = 4.0;
    public const double StampSizeMax = 72.0;
    public const double StampSizeDefault = 14.0;
    public static double ClampStampSize(double value) =>
        double.IsFinite(value)
            ? Math.Clamp(value, StampSizeMin, StampSizeMax)
            : StampSizeDefault;

    public static double ClampPenThickness(double value) =>
        double.IsFinite(value)
            ? Math.Clamp(value, PenThicknessMin, PenThicknessMax)
            : PenThicknessDefault;

    public static double ClampHighlighterThickness(double value) =>
        double.IsFinite(value)
            ? Math.Clamp(value, HighlighterThicknessMin, HighlighterThicknessMax)
            : HighlighterThicknessDefault;

    /// <summary>Index of the preset exactly matching a thickness (the
    /// toolbar circle to light), or -1 for an in-between slider value:
    /// no circle is lit rather than a wrong one.</summary>
    public static int MatchingPresetIndex(IReadOnlyList<double> presets, double value)
    {
        for (int i = 0; i < presets.Count; i++)
            if (Math.Abs(presets[i] - value) < 0.01) return i;
        return -1;
    }

    /// <summary>Nearest preset index (toolbar circle to light for
    /// any slider value, including in-between values and the 3.0
    /// default): the front circles and the slider are one state,
    /// so one circle always shows where the thickness sits.</summary>
    public static int NearestPresetIndex(IReadOnlyList<double> presets, double value)
    {
        int best = 0;
        for (int i = 1; i < presets.Count; i++)
            if (Math.Abs(presets[i] - value) < Math.Abs(presets[best] - value))
                best = i;
        return best;
    }

    /// <summary>Preview-dot diameter (DIP) for an effective stroke width
    /// in PDF points, inside the popover's preview circle: grows with
    /// the slider, clamped so it never bursts the circle.</summary>
    public static double PreviewDotDiameter(double effectiveWidthPt) =>
        Math.Clamp(2.0 + effectiveWidthPt * 1.6, 3.0, 38.0);
}
