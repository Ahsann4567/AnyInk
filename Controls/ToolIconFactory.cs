using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AhsAnnotate.Controls;

/// <summary>Shared toolbar icon factory + selected-button styling,
/// extracted from MainWindow.Toolbar into AnyInk.Controls.dll so
/// the Screen overlay (AnyInk.ScreenUi.dll) uses the exact same
/// icons without referencing the main window assembly.</summary>
public static class ToolIconFactory
{
    internal static void ClearToolButtonState() { _toolBtnState.Clear(); _pickerBtnState.Clear(); }

    internal static void Place(System.Windows.Controls.Canvas canvas, UIElement el,
                              double left, double top)
    {
        System.Windows.Controls.Canvas.SetLeft(el, left);
        System.Windows.Controls.Canvas.SetTop(el, top);
        canvas.Children.Add(el);
    }

    internal static Polygon Poly(string points, Brush fill, Brush? stroke = null)
    {
        var polygon = new Polygon { Fill = fill };
        foreach (string pair in points.Split(' '))
        {
            var xy = pair.Split(',');
            polygon.Points.Add(new Point(
                double.Parse(xy[0], System.Globalization.CultureInfo.InvariantCulture),
                double.Parse(xy[1], System.Globalization.CultureInfo.InvariantCulture)));
        }
        if (stroke != null) { polygon.Stroke = stroke; polygon.StrokeThickness = 1.7; }
        return polygon;
    }

    internal static System.Windows.Shapes.Rectangle Rect(
        double w, double h, Brush fill, double radius = 0) => new()
    {
        Width = w, Height = h, Fill = fill,
        RadiusX = radius, RadiusY = radius
    };

    /// <summary>A pen standing tip-up in the tray, like the reference:
    /// pencil with wood cone, fountain nib, brush with ferrule, marker



    // ----- Flat minimal toolbar icons (Gemini trial) -----
    // Same silhouettes/subtype identity as before, one flat
    // colour each: no gradient, gloss or shadow (Tier0 safe).
    // Brushes cached/frozen: built once, zero per-switch cost.
    private static readonly Dictionary<string, Brush> _glossCache = new();
    internal static Brush Gloss(string key, Color top, Color bottom)
    {
        if (_glossCache.TryGetValue(key, out var b)) return b;
        var flat = new SolidColorBrush(Mix(bottom, Colors.Black, 0.10));
        flat.Freeze();
        return _glossCache[key] = flat;
    }
    private static Color Mix(Color a, Color b, double t) => Color.FromArgb(
        (byte)(a.A + (b.A - a.A) * t), (byte)(a.R + (b.R - a.R) * t),
        (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    private static Brush FrozenBrush(Brush brush)
    { if (brush.CanFreeze) brush.Freeze(); return brush; }
    internal static Brush Solid(string hex) =>
        _glossCache.TryGetValue(hex, out var b) ? b
        : _glossCache[hex] = FrozenBrush(new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(hex)));

    internal static System.Windows.Controls.Canvas IconCanvas() =>
        new() { Width = 26, Height = 26 };

    private static void GlossStripe(System.Windows.Controls.Canvas c,
                                    double x, double y, double w)
    {
        // Gemini flat: no gloss stripe.
    }

    /// <summary>The Screen button icon, shared verbatim by the main
    /// toolbar and the screen-annotate overlay toolbar: clicking
    /// Screen must show the SAME icon in the SAME place, never a
    /// different glyph/label the teacher has to hunt for.</summary>
    public static System.Windows.Controls.Canvas MakeScreenIcon()
    {
        var c = IconCanvas();
        c.IsHitTestVisible = false; // button owns the press
        Place(c, Rect(22, 15, Solid("#1A56DB"), 3), 2, 3);
        Place(c, Rect(18, 11, Solid("#FFFFFF"), 2), 4, 5);
        Place(c, Poly("7,13 12,7 15,11 18,8 18,14 7,14", Solid("#2F6FED")), 0, 0);
        Place(c, Rect(8, 3, Solid("#111318"), 1), 9, 19);
        return c;
    }


    /// <summary>Glossy 3D tool icon shared verbatim by the main
    /// toolbar and the screen-annotate toolbar (teacher 2026-12-24:
    /// Screen buttons looked ancient beside the main toolbar).
    /// One factory, same shapes/colours/size, so the two bars can
    /// never drift apart again.</summary>
    public static System.Windows.Controls.Canvas MakeGlossyToolIcon(string tool)
    {
        var c = IconCanvas();
        switch (tool)
        {
            case "Pointer":
                Place(c, Poly("6,2 20,13 13,14.5 16,22 12.5,23.5 9.5,16 5,20",
                    Gloss("ptr", Color.FromRgb(224,242,254), Color.FromRgb(56,189,248)),
                    Solid("#075985")), 0, 0);
                GlossStripe(c, 7, 4, 7);
                break;
            case "Pen":
                Place(c, Poly("17,2 23,8 11,20 5,21 6,15",
                    Gloss("pen", Color.FromRgb(196,181,253), Color.FromRgb(124,58,237)),
                    Solid("#4C1D95")), 0, 0);
                Place(c, Poly("6,15 11,20 5,21", Solid("#F59E0B")), 0, 0);
                Place(c, Poly("17,2 20,5 14,11 11,8", Solid("#EDE9FE")), 0, 0);
                break;
            case "Highlighter":
                Place(c, Poly("14,2 23,11 13,21 4,21 4,12",
                    Gloss("hl", Color.FromRgb(254,240,138), Color.FromRgb(234,179,8)),
                    Solid("#854D0E")), 0, 0);
                Place(c, Poly("14,2 17,5 8,14 4,12", Solid("#FFF7CC")), 0, 0);
                Place(c, Rect(10, 4, Solid("#F97316"), 1), 5, 17);
                break;
            case "Eraser":
                Place(c, Poly("15,3 23,11 14,20 6,20 3,17 3,14",
                    Gloss("era", Color.FromRgb(251,207,232), Color.FromRgb(236,72,153)),
                    Solid("#831843")), 0, 0);
                Place(c, Poly("15,3 18,6 9,15 6,12", Solid("#FFFFFF")), 0, 0);
                Place(c, Rect(19, 3, Solid("#38BDF8"), 1.5), 3, 20);
                break;
            case "Laser":
                Place(c, Poly("4,22 15,11 18,14 7,23",
                    Gloss("las", Color.FromRgb(254,202,202), Color.FromRgb(220,38,38)),
                    Solid("#7F1D1D")), 0, 0);
                var dot = new Ellipse { Width = 9, Height = 9,
                    Fill = Gloss("lasdot", Color.FromRgb(254,226,226), Color.FromRgb(239,68,68)),
                    Stroke = Solid("#991B1B"), StrokeThickness = 1 };
                Place(c, dot, 15, 2);
                GlossStripe(c, 17, 3, 5);
                break;

            case "Pencil":
                Place(c, Poly("17,2 23,8 10,21 4,22 5,16",
                    Gloss("pencil", Color.FromRgb(253,224,71), Color.FromRgb(217,119,6)),
                    Solid("#78350F")), 0, 0);
                Place(c, Poly("5,16 10,21 4,22", Solid("#FDE68A")), 0, 0);
                Place(c, Poly("17,2 23,8 20,11 14,5", Solid("#F472B6")), 0, 0);
                break;
            case "Fountain":
                Place(c, Poly("13,2 20,11 13,24 6,11",
                    Gloss("fount", Color.FromRgb(196,181,253), Color.FromRgb(109,40,217)),
                    Solid("#4C1D95")), 0, 0);
                Place(c, Poly("13,24 13,14", Solid("#EDE9FE")), 0, 0);
                var fdot = new Ellipse { Width = 5, Height = 5, Fill = Solid("#F59E0B") };
                Place(c, fdot, 10.5, 11);
                break;
            case "Brush":
                Place(c, Poly("16,2 22,8 15,13 11,9",
                    Gloss("brush", Color.FromRgb(165,243,252), Color.FromRgb(8,145,178)),
                    Solid("#164E63")), 0, 0);
                Place(c, Poly("11,9 15,13 12,20 4,24 5,16 8,12",
                    Gloss("bristle", Color.FromRgb(251,146,60), Color.FromRgb(234,88,12)),
                    Solid("#7C2D12")), 0, 0);
                break;
            case "Marker":
                Place(c, Poly("14,2 22,10 12,20 5,20 5,13",
                    Gloss("marker", Color.FromRgb(134,239,172), Color.FromRgb(22,163,74)),
                    Solid("#14532D")), 0, 0);
                Place(c, Poly("14,2 17,5 8,14 5,13", Solid("#DCFCE7")), 0, 0);
                Place(c, Rect(12, 4, Solid("#166534"), 1), 4, 20);
                break;
            case "Stamp":
                Place(c, Rect(18, 5, Gloss("stampbase", Color.FromRgb(252,211,77),
                    Color.FromRgb(217,119,6)), 2), 4, 19);
                Place(c, Rect(6, 8, Solid("#92400E"), 2), 10, 11);
                var knob = new Ellipse { Width = 12, Height = 12,
                    Fill = Gloss("stampknob", Color.FromRgb(253,224,71), Color.FromRgb(234,88,12)),
                    Stroke = Solid("#7C2D12"), StrokeThickness = 1 };
                Place(c, knob, 7, 1);
                GlossStripe(c, 10, 3, 6);
                break;
            case "EraserPartial":
                Place(c, Poly("15,3 23,11 14,20 6,20 3,17 3,14",
                    Gloss("era", Color.FromRgb(251,207,232), Color.FromRgb(236,72,153)),
                    Solid("#831843")), 0, 0);
                Place(c, Poly("15,3 18,6 9,15 6,12", Solid("#FFFFFF")), 0, 0);
                Place(c, Poly("3,23 9,23 6,19", Solid("#38BDF8")), 0, 0);
                break;
            case "EraserStroke":
                Place(c, Poly("15,3 23,11 14,20 6,20 3,17 3,14",
                    Gloss("erastroke", Color.FromRgb(254,215,170), Color.FromRgb(249,115,22)),
                    Solid("#7C2D12")), 0, 0);
                Place(c, Poly("2,23 14,23 20,18 23,20 16,25 4,25", Solid("#0EA5E9")), 0, -1);
                break;
            case "EraserClear":
                Place(c, Rect(20, 17, Gloss("eraclear", Color.FromRgb(254,205,211),
                    Color.FromRgb(225,29,72)), 3), 3, 4);
                Place(c, Poly("8,9 12,13 8,17 10,19 13,15 16,19 18,17 14,13 18,9 16,7 13,11 10,7",
                    Solid("#FFFFFF")), 0, 0);
                break;
            case "EraserClearWhole":
                Place(c, Rect(18, 15, Solid("#9F1239"), 3), 6, 2);
                Place(c, Rect(20, 17, Gloss("erawhole", Color.FromRgb(254,205,211),
                    Color.FromRgb(190,18,60)), 3), 3, 6);
                Place(c, Poly("8,11 12,15 8,19 10,21 13,17 16,21 18,19 14,15 18,11 16,9 13,13 10,9",
                    Solid("#FFFFFF")), 0, 0);
                break;
            case "Lasso":
                var loop = new Ellipse { Width = 19, Height = 16,
                    Fill = Gloss("lassofill", Color.FromRgb(255,237,213), Color.FromRgb(253,186,116)), Stroke = Solid("#EA580C"),
                    StrokeThickness = 2.6, StrokeDashArray = new DoubleCollection { 2, 1.2 } };
                Place(c, loop, 3, 2);
                Place(c, Poly("7,17 4,24 11,24 10,18", Solid("#EA580C"), Solid("#7C2D12")), 0, 0);
                break;
            case "RectSelect":
                Place(c, Rect(20, 18, Gloss("rectfill", Color.FromRgb(255,237,213), Color.FromRgb(253,186,116)), 2), 3, 4);
                var box = new System.Windows.Shapes.Rectangle { Width = 20, Height = 18,
                    Fill = Brushes.Transparent, Stroke = Solid("#F97316"),
                    StrokeThickness = 2.6, StrokeDashArray = new DoubleCollection { 2.5, 1.5 } };
                Place(c, box, 3, 4);
                Place(c, Poly("13,10 19,16 15.5,16.5 17,20 14.5,21 13,17.5 11,19",
                    Solid("#FFFFFF"), Solid("#9A3412")), 0, 0);
                break;
            case "Undo":
                Place(c, Poly("10,4 4,10 10,16 10,12 17,12 20,15 20,8 14,5 10,5",
                    Gloss("undo", Color.FromRgb(191,219,254), Color.FromRgb(37,99,235)),
                    Solid("#1E3A8A")), 0, 2);
                break;
            case "Export":
                Place(c, Rect(22, 16, Gloss("exp", Color.FromRgb(165,243,252), Color.FromRgb(8,145,178)), 3), 2, 6);
                var lens = new Ellipse { Width = 10, Height = 10,
                    Fill = Solid("#164E63"), Stroke = Solid("#ECFEFF"), StrokeThickness = 1.6 };
                Place(c, lens, 8, 9);
                Place(c, Rect(8, 4, Solid("#155E75"), 1), 9, 3);
                GlossStripe(c, 4, 7, 8);
                break;
            case "Bubble":
                var bubble = new Ellipse { Width = 20, Height = 20,
                    Fill = Solid("#E8F0FE"),
                    Stroke = Solid("#CFD4DC"), StrokeThickness = 1 };
                Place(c, bubble, 3, 2);
                Place(c, Poly("16,7 19,10 11,18 8,19 9,16",
                    Solid("#1A56DB")), 0, 0);
                break;
            case "Copy":
                Place(c, Rect(15, 15, Gloss("copyback", Color.FromRgb(191,219,254),
                    Color.FromRgb(96,165,250)), 3), 3, 3);
                Place(c, Rect(15, 15, Gloss("copyfront", Color.FromRgb(219,234,254),
                    Color.FromRgb(37,99,235)), 3), 8, 8);
                GlossStripe(c, 11, 10, 8);
                break;
            case "Paste":
                Place(c, Rect(17, 20, Gloss("pasteboard", Color.FromRgb(199,210,254),
                    Color.FromRgb(79,70,229)), 3), 4, 4);
                Place(c, Rect(12, 14, Solid("#EEF2FF"), 2), 6.5, 8);
                Place(c, Rect(9, 5, Gloss("pasteclip", Color.FromRgb(253,224,71),
                    Color.FromRgb(217,119,6)), 2), 8, 2);
                Place(c, Rect(8, 2, Solid("#818CF8"), 1), 8.5, 12);
                Place(c, Rect(8, 2, Solid("#A5B4FC"), 1), 8.5, 16);
                break;
            case "FlipLeft":
                // Dark destination triangle LEFT pointing left.
                Place(c, Poly("11,4 3,13 11,22", Gloss("flipdark",
                    Color.FromRgb(196,181,253), Color.FromRgb(124,58,237)),
                    Solid("#4C1D95")), 0, 0);
                Place(c, Poly("15,4 23,13 15,22", Gloss("fliplight",
                    Color.FromRgb(237,233,254), Color.FromRgb(196,181,253)),
                    Solid("#6D28D9")), 0, 0);
                Place(c, Rect(2, 20, Solid("#4C1D95"), 1), 12, 3);
                GlossStripe(c, 5, 6, 5);
                break;
            case "FlipRight":
                Place(c, Poly("11,4 3,13 11,22", Gloss("fliplight",
                    Color.FromRgb(237,233,254), Color.FromRgb(196,181,253)),
                    Solid("#6D28D9")), 0, 0);
                Place(c, Poly("15,4 23,13 15,22", Gloss("flipdark",
                    Color.FromRgb(196,181,253), Color.FromRgb(124,58,237)),
                    Solid("#4C1D95")), 0, 0);
                Place(c, Rect(2, 20, Solid("#4C1D95"), 1), 12, 3);
                GlossStripe(c, 16, 6, 5);
                break;
            case "FlipUp":
                Place(c, Poly("4,11 13,3 22,11", Gloss("flipdark",
                    Color.FromRgb(196,181,253), Color.FromRgb(124,58,237)),
                    Solid("#4C1D95")), 0, 0);
                Place(c, Poly("4,15 13,23 22,15", Gloss("fliplight",
                    Color.FromRgb(237,233,254), Color.FromRgb(196,181,253)),
                    Solid("#6D28D9")), 0, 0);
                Place(c, Rect(20, 2, Solid("#4C1D95"), 1), 3, 12);
                GlossStripe(c, 6, 5, 5);
                break;
            case "FlipDown":
                Place(c, Poly("4,11 13,3 22,11", Gloss("fliplight",
                    Color.FromRgb(237,233,254), Color.FromRgb(196,181,253)),
                    Solid("#6D28D9")), 0, 0);
                Place(c, Poly("4,15 13,23 22,15", Gloss("flipdark",
                    Color.FromRgb(196,181,253), Color.FromRgb(124,58,237)),
                    Solid("#4C1D95")), 0, 0);
                Place(c, Rect(20, 2, Solid("#4C1D95"), 1), 3, 12);
                GlossStripe(c, 6, 16, 5);
                break;
            case "Move":
                Place(c, Poly("13,2 17,7 14.5,7 14.5,11.5 19,11.5 19,9 24,13 19,17 19,14.5 14.5,14.5 14.5,19 17,19 13,24 9,19 11.5,19 11.5,14.5 7,14.5 7,17 2,13 7,9 7,11.5 11.5,11.5 11.5,7 9,7",
                    Gloss("move", Color.FromRgb(165,243,252), Color.FromRgb(8,145,178)),
                    Solid("#164E63")), 0, 0);
                break;
            case "Duplicate":
                Place(c, Rect(15, 15, Gloss("dupback", Color.FromRgb(254,215,170),
                    Color.FromRgb(249,115,22)), 3), 3, 3);
                Place(c, Rect(15, 15, Gloss("dupfront", Color.FromRgb(255,237,213),
                    Color.FromRgb(234,88,12)), 3), 8, 8);
                Place(c, Poly("13.5,11 17.5,11 17.5,13.5 20,13.5 20,17.5 17.5,17.5 17.5,20 13.5,20 13.5,17.5 11,17.5 11,13.5 13.5,13.5",
                    Solid("#FFFFFF")), 0, 0);
                break;
            case "Delete":
                Place(c, Rect(15, 15, Gloss("trash", Color.FromRgb(254,202,202),
                    Color.FromRgb(220,38,38)), 3), 5.5, 9);
                Place(c, Rect(19, 3.5, Gloss("trashlid", Color.FromRgb(248,113,113),
                    Color.FromRgb(185,28,28)), 1.5), 3.5, 6);
                Place(c, Rect(8, 3, Solid("#991B1B"), 1.5), 9, 3);
                Place(c, Rect(2, 9, Solid("#FFF1F2"), 1), 9.5, 12);
                Place(c, Rect(2, 9, Solid("#FFF1F2"), 1), 14.5, 12);
                GlossStripe(c, 8, 10, 7);
                break;
            case "Plus":
                // Filled glossy green plus, same 3D family/shadow
                // as selection-bar icons (table corner +/-).
                Place(c, Poly("10,3 16,3 16,10 23,10 23,16 16,16 16,23 10,23 10,16 3,16 3,10 10,10",
                    Gloss("plus", Color.FromRgb(187,247,208), Color.FromRgb(22,163,74)),
                    Solid("#14532D")), 0, 0);
                GlossStripe(c, 11, 4, 4);
                break;
            case "Minus":
                Place(c, Rect(20, 7, Gloss("minus", Color.FromRgb(254,202,202),
                    Color.FromRgb(220,38,38)), 3), 3, 9.5);
                var minusEdge = new System.Windows.Shapes.Rectangle
                { Width = 20, Height = 7, RadiusX = 3, RadiusY = 3,
                  Fill = Brushes.Transparent, Stroke = Solid("#7F1D1D"),
                  StrokeThickness = 1 };
                Place(c, minusEdge, 3, 9.5);
                GlossStripe(c, 6, 10.5, 9);
                break;
            case "Close":
                Place(c, Poly("6,4 13,11 20,4 22,6 15,13 22,20 20,22 13,15 6,22 4,20 11,13 4,6",
                    Gloss("cls", Color.FromRgb(254,202,202), Color.FromRgb(220,38,38)),
                    Solid("#7F1D1D")), 0, 0);
                break;
        }
        return c;
    }


    internal static Brush ThemeBrush(string key) =>
        (Brush)Application.Current.Resources[key];

    private static readonly Dictionary<Button, bool> _toolBtnState = new();

    private static readonly Dictionary<string, Color> ToolHues = new()
    {
        ["Pointer"] = Color.FromRgb(30, 127, 232),     // screenshot blue
        ["Pen"] = Color.FromRgb(242, 78, 134),        // screenshot pink
        ["Highlighter"] = Color.FromRgb(250, 204, 21), // yellow
        ["Eraser"] = Color.FromRgb(244, 91, 120),     // screenshot rose
        ["Shapes"] = Color.FromRgb(123, 92, 224),      // screenshot purple
        ["Lasso"] = Color.FromRgb(251, 146, 60),       // orange
        ["Select"] = Color.FromRgb(251, 146, 60),
        ["Thickness"] = Color.FromRgb(34, 211, 238),   // cyan
        ["Lock"] = Color.FromRgb(251, 191, 36),        // amber
        ["Fullscreen"] = Color.FromRgb(129, 140, 248), // indigo
        ["Fit"] = Color.FromRgb(96, 165, 250),         // blue
        ["Laser"] = Color.FromRgb(248, 113, 113),      // red
        ["Undo"] = Color.FromRgb(96, 165, 250),
        ["Clear"] = Color.FromRgb(251, 113, 133),      // rose
        ["Export"] = Color.FromRgb(34, 211, 238),      // cyan
        ["Slide"] = Color.FromRgb(74, 222, 128),       // green
        ["Bubble"] = Color.FromRgb(129, 140, 248),     // indigo
        ["Close"] = Color.FromRgb(248, 113, 113),
        ["Geometry"] = Color.FromRgb(74, 222, 128),
        ["Text"] = Color.FromRgb(96, 165, 250),
        ["Screen"] = Color.FromRgb(74, 222, 128),
    };

    private static Color HueFor(Button button)
    {
        string key = button.Tag as string ?? "";
        if (ToolHues.TryGetValue(key, out var hue)) return hue;
        string name = button.Name ?? "";
        foreach (var (k, v) in ToolHues)
            if (name.Contains(k, StringComparison.OrdinalIgnoreCase))
                return v;
        if (name.Contains("Ruler") || name.Contains("Compass")
            || name.Contains("Divider") || name.Contains("Square")
            || name.Contains("Drafter") || name.Contains("Protractor"))
            return Color.FromRgb(74, 222, 128); // geometry green
        return Color.FromRgb(129, 140, 248);
    }

    private static readonly Dictionary<(Color, bool), Brush> _chipCache = new();

    private static Brush ChipBrush(Color hue, bool active)
    {
        // Cached (v0.7.18): tool switches rebuilt every gradient
        // brush for every button, forcing layout/render churn.
        if (_chipCache.TryGetValue((hue, active), out var cached))
            return cached;
        var made = MakeChipBrush(hue, active);
        _chipCache[(hue, active)] = made;
        return made;
    }

    private static Brush MakeChipBrush(Color hue, bool active)
    {
        var gradient = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
        };
        if (active)
        {
            gradient.GradientStops.Add(new GradientStop(
                Mix(hue, Colors.White, 0.28), 0));
            gradient.GradientStops.Add(new GradientStop(hue, 0.5));
            gradient.GradientStops.Add(new GradientStop(
                Mix(hue, Colors.Black, 0.30), 1));
        }
        else
        {
            // Trial16 screenshot: solid soft-3D tile even when
            // inactive; active gets white ring + brighter top.
            gradient.GradientStops.Add(new GradientStop(
                Mix(hue, Colors.White, 0.22), 0));
            gradient.GradientStops.Add(new GradientStop(hue, 0.55));
            gradient.GradientStops.Add(new GradientStop(
                Mix(hue, Colors.Black, 0.22), 1));
        }
        return FrozenBrush(gradient);
    }

    public static void SetToolButtonActive(Button? button, bool active,
        bool dockRise = false, Action<Button,double>? setDockBaseScale = null)
    {
        if (button == null) return;
        if (_toolBtnState.TryGetValue(button, out var was) && was == active)
            return;
        _toolBtnState[button] = active;
        bool pickerCell = button.Style ==
            Application.Current.Resources["LabelButton"];
        if (pickerCell)
        {
            button.Background = active
                ? ThemeBrush("ActivePillBrush")
                : ThemeBrush("SurfaceMutedBrush");
            button.Foreground = active
                ? ThemeBrush("AccentBrush") : ThemeBrush("TextBrush");
            button.BorderBrush = active
                ? ThemeBrush("AccentBrush")
                : ThemeBrush("IconBorderBrush");
            button.BorderThickness = new Thickness(active ? 2 : 1.2);
        }
        else
        {
            // Pre-interface-update toolbar vibe: colourful 3D hue
            // chip, white icon, thick white ring when selected.
            var hue = HueFor(button);
            button.Background = ChipBrush(hue, active);
            button.Foreground = active
                ? Brushes.White
                : FrozenBrush(new SolidColorBrush(
                    Mix(hue, Colors.White, 0.30)));
            button.BorderBrush = active
                ? Brushes.White
                : FrozenBrush(new SolidColorBrush(
                    Color.FromArgb(140, hue.R, hue.G, hue.B)));
            button.BorderThickness = new Thickness(active ? 2.5 : 1);
        }
        button.FontWeight = active ? FontWeights.Bold
                                   : FontWeights.SemiBold;
        // Dock tools: selected rises slightly inside the shade,
        // near its top border; everything else stays fixed.
        setDockBaseScale?.Invoke(button, dockRise && active ? 1.01 : 1.0);
    }

    /// <summary>Picker cells (pen tray, stamps, eraser/select/
    /// shape modes): selected = pale pill + accent border + bold
    /// label; unselected = white + hairline.</summary>
    private static readonly Dictionary<Button, bool> _pickerBtnState = new();
    internal static void SetPickerButtonActive(Button? button,
                                               bool active,
                                               Action<Button,double>? setDockBaseScale = null)
    {
        if (button == null) return;
        if (_pickerBtnState.TryGetValue(button, out var was) && was == active)
            return;
        _pickerBtnState[button] = active;
        button.Background = active
            ? ThemeBrush("ActivePillBrush")
            : ThemeBrush("SurfaceMutedBrush");
        button.Foreground = active
            ? ThemeBrush("AccentBrush") : ThemeBrush("TextBrush");
        button.BorderBrush = active
            ? ThemeBrush("AccentBrush")
            : ThemeBrush("IconBorderBrush");
        button.BorderThickness = new Thickness(active ? 2 : 1.2);
        setDockBaseScale?.Invoke(button, 1.0); // picker cells never move
        if (button.Content is StackPanel panel)
            foreach (var label in panel.Children.OfType<TextBlock>())
                label.FontWeight = active ? FontWeights.Bold
                                          : FontWeights.Normal;
    }

    // ----- Eraser modes (labelled picker) -----
}
