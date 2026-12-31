using System.IO;
using System.Text.Json;
using AhsAnnotate.Models;

namespace AhsAnnotate.Services;

/// <summary>
/// Persisted ink settings (AppData/ink-settings.json): the five front
/// colour slots (custom palette), which slot pen and highlighter each
/// use, their ink colours, and each tool's thickness. Best-effort like
/// the other stores: a corrupt/missing file yields teacher defaults.
/// </summary>
public sealed class InkSettings
{
    public List<string> Palette { get; set; } = InkPalette.NormalizePalette(null);
    public int PenSlot { get; set; } = InkPalette.DefaultPenSlot;
    public int HighlighterSlot { get; set; } = 1;
    public string PenColor { get; set; } =
        InkPalette.DefaultFrontColors[InkPalette.DefaultPenSlot];
    public string HighlighterColor { get; set; } = InkPalette.DefaultFrontColors[1];
    /// <summary>Custom (non-slot) colours: picking wheel/hex/eyedropper
    /// sets these, never the main five.</summary>
    public string CustomPenColor { get; set; } = InkPalette.DefaultCustomColor;
    public string CustomHighlighterColor { get; set; } = InkPalette.DefaultCustomColor;
    public double PenThickness { get; set; } = InkPalette.PenThicknessDefault;
    /// <summary>Per-pen-type thickness memory (v0.7.3): fountain,
    /// brush and pencil each remember their own last thickness, so
    /// switching pen never silently rescales the chosen value.
    /// Keyed by PenType name; missing entries migrate from the
    /// legacy shared PenThickness. PenThickness itself stays as
    /// the current type's value for downgrade compatibility.</summary>
    public Dictionary<string, double> PenThicknessByType { get; set; } = new();
    /// <summary>Last pen type chosen (restored on restart).</summary>
    public PenType PenType { get; set; } = PenType.Fountain;

    /// <summary>Same thickness for every pen/brush (v0.7.4 fixed):
    /// ThicknessFor ignores the type, SetThicknessFor writes the
    /// one shared value to every entry.</summary>
    public double ThicknessFor(PenType type) =>
        InkPalette.ClampPenThickness(PenThickness);

    public void SetThicknessFor(PenType type, double value)
    {
        PenThickness = InkPalette.ClampPenThickness(value);
        foreach (var t in Enum.GetValues<PenType>())
            PenThicknessByType[t.ToString()] = PenThickness;
    }
    /// <summary>One-time v0.7.1 migration marker: settings saved while
    /// the shifted-up 4.5 was the pen default get the restored 3.0
    /// default once, instead of keeping the too-thick smartboard ink
    /// forever. Set on every save from v0.7.1 on, so a deliberate
    /// later choice of 4.5 is never reset again.</summary>
    public bool PenThicknessDefaultRestored { get; set; }
    /// <summary>One-time v0.7.4 marker: fixed presets 1.5/2.0/2.5
    /// with the same 2.0 default for every pen. Saved pre-v0.7.4
    /// thickness resets once to 2.0; slider choices after kept.</summary>
    public bool FixedThicknessPresets { get; set; }
    /// <summary>One-time: inherited near-white pen colour
    /// (old default, invisible on white pages) migrates to
    /// blue once; an explicit white pick afterwards sticks.</summary>
    public bool PenColorVisibleDefault { get; set; }
    /// <summary>One-time marker for the 1/2/3 front-three presets
    /// (default middle 2, same for every pen/brush): settings saved
    /// under the old 1.5/2.0/2.5 presets reset once to the middle
    /// default 2.0, so nobody starts on a stale 1.5/2.5 circle;
    /// slider choices made after this migration are kept.</summary>
    public bool ThicknessPresets123 { get; set; }
    public double HighlighterThickness { get; set; } =
        InkPalette.HighlighterThicknessDefault;

    /// <summary>Note-style intelligent identification in the shapes
    /// picker: rough freehand shapes snap to perfect ones. On by
    /// default (the reference picker's selected mode); picking a
    /// concrete shape or toggling it off is remembered.</summary>
    public bool IntelligentIdentification { get; set; } = true;

    /// <summary>Shape/geometry stroke thickness (own slider, same
    /// settled 1/2/3 preset scale as pen).</summary>
    public double ShapeThickness { get; set; } =
        InkPalette.ShapeThicknessDefault;
    /// <summary>One-time marker for restoring shape presets to the
    /// settled 1/2/3 (default middle 2): a saved exact old default
    /// 4.5 resets once to 2.0; any other saved value was a deliberate
    /// slider/circle choice and stays, and a deliberate 4.5 chosen
    /// after this migration is never reset again.</summary>
    public bool ShapeThicknessPresets123 { get; set; }

    /// <summary>Eraser behaviour: Partial / Stroke / ClearAll.</summary>
    public EraserMode EraserMode { get; set; } = EraserMode.Partial;

    /// <summary>Last stamp icon chosen in the pen tray.</summary>
    public StampKind Stamp { get; set; } = StampKind.Star;
    /// <summary>Stamp half-size (own slider, wide range).</summary>
    public double StampSize { get; set; } = InkPalette.StampSizeDefault;
    /// <summary>Last custom texture chosen for the Texture pen.</summary>
    public TextureKind TextureKind { get; set; } = TextureKind.Grain;

    /// <summary>Text annotation default size (Gemini trial).</summary>
    public double TextSize { get; set; } =
        TextAnnotationModule.DefaultSize;

    /// <summary>Last selection flavour: Lasso (priority) or Rectangle.</summary>
    public bool SelectionLasso { get; set; } = true;

    /// <summary>Toolbar flipped left-right (canonical children in
    /// exact reverse order, icons upright). Persisted so the
    /// teacher's handedness choice survives restart.</summary>
    public bool ToolbarFlipped { get; set; }

    /// <summary>Thumb eraser (single large-contact rub): off by
    /// default, teacher opts in from the eraser options.</summary>
    public bool ThumbEraserEnabled { get; set; }
    /// <summary>Settings toggles (teacher/PC choice, persisted):
    /// palm-cluster erase, diagnostics log, neighbour-page
    /// prefetch (off saves RAM/CPU on weak PCs), idle ink polish
    /// (supersample upgrade; off keeps plain vector ink).</summary>
    public bool PalmEraseEnabled { get; set; } = true;
    /// <summary>Multitouch multi-pen mode: off = normal
    /// palm-cluster erase; on = per-contact ink + palm-area
    /// eraser. Off by default.</summary>
    public bool MultiTouchEnabled { get; set; }
    /// <summary>Permanent Windows 3/4-finger gesture block on
    /// this PC (opt-in; needs one sign-out to apply, because
    /// Windows caches the shell setting at sign-in).</summary>
    public bool WinGesturesOffPermanent { get; set; }
    public bool DiagnosticsEnabled { get; set; } = true;
    public bool PrefetchEnabled { get; set; } = true;
    public bool InkPolishEnabled { get; set; } = true;
    /// <summary>Own D3D ink surface (separate ink layer,
    /// background-thread segment rendering). Default OFF
    /// until a board A/B verdict: the proven WPF retained-
    /// visual path stays default; turning it on is the board
    /// test, and any device failure falls back automatically.</summary>
    public bool D3DInkEnabled { get; set; }
    /// <summary>Board type for raw HID palm decision:
    /// Auto (app decides per board from device identity/caps/
    /// width range) / Ir / Capacitive. Default Auto; the
    /// teacher never has to supply both boards' information.</summary>
    public string BoardTypeMode { get; set; } = "Auto";
    /// <summary>Plug-in feature modules the teacher disabled
    /// in Settings (module ids). Built-ins are enabled unless
    /// listed here; a missing/broken module never crashes
    /// the core.</summary>
    public List<string> DisabledPluginModules { get; set; } = new();
    /// <summary>External plug-in DLLs the teacher explicitly
    /// consented to in Settings, as "filename.dll|sha256"
    /// keys. Empty = no external DLL is ever loaded; a
    /// replaced DLL (different hash) needs fresh consent.</summary>
    public List<string> ConsentedPluginModules { get; set; } = new();
    /// <summary>Theme: Light / Dark / System (follow Windows).</summary>
    public string ThemeMode { get; set; } = "Light";

    /// <summary>Apply the one-time pen-default restore (see
    /// <see cref="PenThicknessDefaultRestored"/>). Only the exact
    /// shifted-up default 4.5 is reset; any other saved thickness
    /// was a deliberate choice and stays. Called on load only,
    /// never from Normalized, so saving a deliberate 4.5 is safe.</summary>
    public InkSettings ApplyPenDefaultRestore()
    {
        if (!PenThicknessDefaultRestored)
        {
            if (Math.Abs(PenThickness - 4.5) < 0.01)
                PenThickness = InkPalette.PenThicknessDefault;
            PenThicknessDefaultRestored = true;
        }
        if (!FixedThicknessPresets)
        {
            PenThickness = InkPalette.PenThicknessDefault; // 2.0
            PenThicknessByType.Clear();
            FixedThicknessPresets = true;
        }
        if (!ThicknessPresets123)
        {
            // 1/2/3 presets: reset once to the middle default 2.0,
            // shared by every pen/brush; later slider choices kept.
            PenThickness = InkPalette.PenThicknessDefault; // 2.0
            PenThicknessByType.Clear();
            ThicknessPresets123 = true;
        }
        if (!ShapeThicknessPresets123)
        {
            if (Math.Abs(ShapeThickness - 4.5) < 0.01)
                ShapeThickness = InkPalette.ShapeThicknessDefault;
            ShapeThicknessPresets123 = true;
        }
        return this;
    }

    /// <summary>Canonicalise everything after load (or before save).</summary>
    public InkSettings Normalized()
    {
        Palette = InkPalette.NormalizePalette(Palette);
        PenSlot = InkPalette.NormalizeSlot(PenSlot);
        HighlighterSlot = InkPalette.NormalizeSlot(HighlighterSlot);
        PenColor = ColorMath.ParseHex(PenColor) ?? Palette[PenSlot];
        HighlighterColor = ColorMath.ParseHex(HighlighterColor) ?? Palette[HighlighterSlot];
        CustomPenColor = ColorMath.ParseHex(CustomPenColor) ?? InkPalette.DefaultCustomColor;
        CustomHighlighterColor = ColorMath.ParseHex(CustomHighlighterColor) ?? InkPalette.DefaultCustomColor;
        PenThickness = InkPalette.ClampPenThickness(PenThickness);
        if (!Enum.IsDefined(PenType)) PenType = PenType.Fountain;
        // One shared thickness for every pen/brush (v0.7.4).
        var byType = new Dictionary<string, double>();
        foreach (var type in Enum.GetValues<PenType>())
            byType[type.ToString()] = PenThickness;
        PenThicknessByType = byType;
        HighlighterThickness = InkPalette.ClampHighlighterThickness(HighlighterThickness);
        ShapeThickness = InkPalette.ClampShapeThickness(ShapeThickness);
        if (!Enum.IsDefined(EraserMode)) EraserMode = EraserMode.Partial;
        if (!Enum.IsDefined(Stamp)) Stamp = StampKind.Star;
        StampSize = InkPalette.ClampStampSize(StampSize);
        TextSize = TextAnnotationModule.ClampSize(TextSize);
        ThemeMode = ThemeModule.Parse(ThemeMode).ToString();
        BoardTypeMode = BoardTypeMode?.Trim().ToLowerInvariant() switch
        {
            "ir" => "Ir",
            "capacitive" => "Capacitive",
            _ => "Auto",
        };
        DisabledPluginModules = (DisabledPluginModules ?? new())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(128).ToList();
        ConsentedPluginModules = (ConsentedPluginModules ?? new())
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Select(key => key.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Take(128).ToList();
        if (!PenColorVisibleDefault
            && InkPalette.IsNearWhite(PenColor))
        {
            PenSlot = InkPalette.DefaultPenSlot;
            PenColor = Palette[PenSlot];
            if (InkPalette.IsNearWhite(PenColor))
                PenColor = InkPalette.DefaultFrontColors[
                    InkPalette.DefaultPenSlot];
        }
        return this;
    }
}

public static class InkSettingsStore
{
    private static string FilePath =>
        Path.Combine(AnnotationStore.AppDataDir, "ink-settings.json");

    public static InkSettings Load()
    {
        try
        {
            string source = File.Exists(FilePath) ? FilePath
                : FilePath + ".bak";
            if (!File.Exists(source)) return new InkSettings().Normalized();
            var settings = JsonSerializer.Deserialize<InkSettings>(
                File.ReadAllText(source));
            return (settings ?? new InkSettings())
                .ApplyPenDefaultRestore().Normalized();
        }
        catch { return new InkSettings().Normalized(); }
    }

    public static void Save(InkSettings settings)
    {
        try
        {
            Directory.CreateDirectory(AnnotationStore.AppDataDir);
            string tmp = FilePath + "." +
                Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                AnnotationStore.WriteTextDurable(tmp,
                    JsonSerializer.Serialize(settings.Normalized()));
                if (File.Exists(FilePath))
                    File.Replace(tmp, FilePath, FilePath + ".bak");
                else
                    File.Move(tmp, FilePath);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); }
                catch { }
            }
        }
        catch { /* best-effort: never crash over a settings write */ }
    }
}
