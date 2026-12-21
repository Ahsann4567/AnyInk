namespace AhsAnnotate.Models;

/// <summary>
/// Pure colour maths (no WPF): HSV &lt;-&gt; RGB for the colour wheel, hex
/// parsing/formatting, dominant page-background detection from raw BGRA
/// pixels, and the recent-colours list rule. Headless-testable.
/// </summary>
public static class ColorMath
{
    /// <summary>HSV (h 0..360, s/v 0..1) to RGB bytes.</summary>
    public static (byte R, byte G, byte B) HsvToRgb(double h, double s, double v)
    {
        h = ((h % 360) + 360) % 360;
        s = Math.Clamp(s, 0, 1);
        v = Math.Clamp(v, 0, 1);
        double c = v * s;
        double x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        double m = v - c;
        (double r, double g, double b) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };
        return ((byte)Math.Round((r + m) * 255),
                (byte)Math.Round((g + m) * 255),
                (byte)Math.Round((b + m) * 255));
    }

    /// <summary>RGB bytes to HSV (h 0..360, s/v 0..1).</summary>
    public static (double H, double S, double V) RgbToHsv(byte r8, byte g8, byte b8)
    {
        double r = r8 / 255.0, g = g8 / 255.0, b = b8 / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double d = max - min;
        double h = 0;
        if (d > 1e-9)
        {
            if (max == r) h = 60 * (((g - b) / d) % 6);
            else if (max == g) h = 60 * ((b - r) / d + 2);
            else h = 60 * ((r - g) / d + 4);
        }
        if (h < 0) h += 360;
        double s = max <= 1e-9 ? 0 : d / max;
        return (h, s, max);
    }

    public static string ToHex(byte r, byte g, byte b) => $"#FF{r:X2}{g:X2}{b:X2}";

    /// <summary>Parses #RGB, #RRGGBB, #AARRGGBB (with or without #).
    /// Returns canonical #AARRGGBB, or null when malformed.</summary>
    public static string? ParseHex(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string h = text.Trim().TrimStart('#').ToUpperInvariant();
        if (h.Length is not (3 or 6 or 8) || h.Any(c => !Uri.IsHexDigit(c)))
            return null;
        return h.Length switch
        {
            3 => $"#FF{Expand(h[0])}{Expand(h[1])}{Expand(h[2])}",
            6 => "#FF" + h,
            _ => "#" + h
        };

        static string Expand(char c) => new(c, 2);
    }

    /// <summary>Splits a canonical #AARRGGBB (or #RRGGBB) into bytes.</summary>
    public static (byte A, byte R, byte G, byte B) SplitHex(string? hex)
    {
        string? canonical = ParseHex(hex);
        if (canonical == null) return (255, 220, 38, 38);
        string h = canonical[1..];
        return (Convert.ToByte(h[..2], 16), Convert.ToByte(h[2..4], 16),
                Convert.ToByte(h[4..6], 16), Convert.ToByte(h[6..8], 16));
    }

    /// <summary>
    /// EXACT background colour of a rendered page: the most common
    /// exact pixel colour in the border ring (corners/edges are
    /// almost always slide background, not content). No quantizing,
    /// no averaging — the returned hex is a colour that literally
    /// occurs in the slide's edge pixels, so a blank page filled
    /// with it is indistinguishable from the slide background
    /// (the old bucket-average could land a few steps off and show
    /// as a visible difference beside the original slide).
    /// Transparent pixels are ignored; falls back to white on
    /// empty input. A gradient background has no single exact
    /// colour: the most common edge colour is the closest solid.
    /// </summary>
    public static string ExactBorderColor(byte[]? bgra, int width, int height, int stride)
    {
        if (bgra == null || width <= 0 || height <= 0 || stride < width * 4)
            return "#FFFFFFFF";

        var counts = new Dictionary<int, long>();
        int ring = Math.Max(2, Math.Min(width, height) / 40); // ~2.5% border
        int step = Math.Max(1, Math.Min(width, height) / 400);

        void Sample(int x, int y)
        {
            int i = y * stride + x * 4;
            if (i < 0 || i + 3 >= bgra.Length) return;
            if (bgra[i + 3] < 128) return; // transparent: not background
            int key = (bgra[i + 2] << 16) | (bgra[i + 1] << 8) | bgra[i];
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }

        for (int x = 0; x < width; x += step)
            for (int y = 0; y < ring; y += step) { Sample(x, y); Sample(x, height - 1 - y); }
        for (int y = 0; y < height; y += step)
            for (int x = 0; x < ring; x += step) { Sample(x, y); Sample(width - 1 - x, y); }
        // Corners at full weight: they are the purest background.
        foreach (var (cx, cy) in new[] { (0, 0), (width - 1, 0),
                                         (0, height - 1), (width - 1, height - 1) })
            Sample(cx, cy);

        if (counts.Count == 0) return "#FFFFFFFF";
        int best = counts.MaxBy(kv => kv.Value).Key;
        return ToHex((byte)(best >> 16), (byte)(best >> 8), (byte)best);
    }

    /// <summary>Kept name for existing callers: now exact (see
    /// <see cref="ExactBorderColor"/>), never an averaged colour.</summary>
    public static string DominantBorderColor(byte[]? bgra, int width, int height, int stride) =>
        ExactBorderColor(bgra, width, height, stride);

    /// <summary>
    /// Sticky page-colour rule: once the teacher picks a colour for new
    /// pages it wins for every subsequent Add Page until changed again;
    /// before any manual pick, the source slide's colour is used.
    /// </summary>
    public static string ResolvePageFill(string? stickyColor, string? sourceColor) =>
        ParseHex(stickyColor) ?? ParseHex(sourceColor) ?? "#FFFFFFFF";

    /// <summary>Perceived luminance 0..1 of an RGB colour (Rec. 709).</summary>
    public static double Luminance(byte r, byte g, byte b) =>
        (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;

    /// <summary>
    /// Adaptive clock text colour for a sampled background: plain thin
    /// digits, no outline — white on dark backgrounds, near-black on
    /// light ones. Mid-tones also request a subtle 1px shadow so the
    /// digits stay readable without heavy strokes.
    /// </summary>
    public static (string Hex, bool Shadow) ClockTextFor(byte r, byte g, byte b)
    {
        double lum = Luminance(r, g, b);
        bool shadow = lum is >= 0.32 and <= 0.68;
        return lum < 0.52 ? ("#FFFFFFFF", shadow) : ("#FF111827", shadow);
    }

    /// <summary>
    /// Adaptive glass toolbar stops for the sampled slide colour
    /// behind it: the glass darkens on light slides and pales on
    /// dark slides, so white icons and the toolbar edge stay
    /// readable on both while the translucent glass vibe (slide
    /// showing through, highlight border) is kept. Returns three
    /// gradient stops + border as #AARRGGBB.
    /// </summary>
    public static (string Top, string Mid, string Bottom, string Border)
        GlassStopsFor(byte r, byte g, byte b)
    {
        double lum = Luminance(r, g, b);
        // t=0 dark slide -> pale steel glass; t=1 light slide ->
        // deep navy glass. Smooth between, no pop on page change.
        double t = Math.Clamp((lum - 0.08) / 0.75, 0, 1);
        string Mix(byte a1, byte r1, byte g1, byte b1,
                   byte a2, byte r2, byte g2, byte b2) =>
            $"#{(byte)(a1 + (a2 - a1) * t):X2}" +
            $"{(byte)(r1 + (r2 - r1) * t):X2}" +
            $"{(byte)(g1 + (g2 - g1) * t):X2}" +
            $"{(byte)(b1 + (b2 - b1) * t):X2}";
        return (
            Mix(0xA6, 0x8A, 0xA3, 0xC4, 0x8C, 0x46, 0x5A, 0x7D),
            Mix(0x8C, 0x6B, 0x82, 0xA6, 0x66, 0x36, 0x4A, 0x68),
            Mix(0xB3, 0x4A, 0x5E, 0x7D, 0x99, 0x20, 0x2E, 0x47),
            Mix(0xE6, 0xFF, 0xFF, 0xFF, 0xB8, 0xFF, 0xFF, 0xFF));
    }

    /// <summary>Average colour of a BGRA pixel region (clamped to the
    /// bitmap). Null when the region does not intersect the bitmap.</summary>
    public static (byte R, byte G, byte B)? AverageRegion(
        byte[]? bgra, int width, int height, int stride,
        int x, int y, int w, int h)
    {
        if (bgra == null || width <= 0 || height <= 0 || stride < width * 4)
            return null;
        int x0 = Math.Clamp(x, 0, width), x1 = Math.Clamp(x + w, 0, width);
        int y0 = Math.Clamp(y, 0, height), y1 = Math.Clamp(y + h, 0, height);
        if (x1 <= x0 || y1 <= y0) return null;
        int stepX = Math.Max(1, (x1 - x0) / 24);
        int stepY = Math.Max(1, (y1 - y0) / 12);
        long count = 0, sumR = 0, sumG = 0, sumB = 0;
        for (int yy = y0; yy < y1; yy += stepY)
            for (int xx = x0; xx < x1; xx += stepX)
            {
                int i = yy * stride + xx * 4;
                if (i < 0 || i + 2 >= bgra.Length) continue;
                sumB += bgra[i]; sumG += bgra[i + 1]; sumR += bgra[i + 2];
                count++;
            }
        if (count == 0) return null;
        return ((byte)(sumR / count), (byte)(sumG / count), (byte)(sumB / count));
    }

    // ----- Segmented round colour wheel (v0.7.13) -----
    // Like a printed colour fan: 24 hues around, 6 rings, DARK on the
    // outside gradually LIGHT toward the centre, white hub. One tap on
    // a segment selects that exact colour immediately.
    public const int WheelHues = 24;
    public const int WheelRings = 6;
    public const double WheelCenterFraction = 0.16;

    // Ring 0 = outermost (darkest) .. ring 5 = innermost (lightest).
    private static readonly (double S, double V)[] WheelRingHsv =
    {
        (1.00, 0.36), (1.00, 0.55), (1.00, 0.78),
        (0.92, 1.00), (0.58, 1.00), (0.26, 1.00),
    };

    /// <summary>Exact colour of one wheel segment. Ring -1 = white hub.</summary>
    public static string WheelSegmentColor(int hueIndex, int ringIndex)
    {
        if (ringIndex < 0) return "#FFFFFFFF";
        int hue = ((hueIndex % WheelHues) + WheelHues) % WheelHues;
        int ring = Math.Clamp(ringIndex, 0, WheelRings - 1);
        var (sat, val) = WheelRingHsv[ring];
        var (r, g, b) = HsvToRgb(hue * 360.0 / WheelHues, sat, val);
        return ToHex(r, g, b);
    }

    /// <summary>Segment under a polar point: angle clockwise from top
    /// (0 = top/red, 90 = right), radius 0..1 of the wheel radius.
    /// Null outside the wheel; ring -1 is the white centre hub.</summary>
    public static (int HueIndex, int RingIndex)? WheelSegmentAt(
        double angleFromTopDeg, double radiusFraction)
    {
        if (double.IsNaN(angleFromTopDeg) || double.IsNaN(radiusFraction)
            || radiusFraction > 1.0) return null;
        if (radiusFraction <= WheelCenterFraction) return (0, -1);
        double step = 360.0 / WheelHues;
        double a = ((angleFromTopDeg % 360) + 360) % 360;
        int hue = (int)Math.Floor((a + step / 2) / step) % WheelHues;
        double t = (radiusFraction - WheelCenterFraction)
                   / (1 - WheelCenterFraction); // 0 inner .. 1 outer
        int fromInner = Math.Clamp((int)Math.Floor(t * WheelRings),
                                   0, WheelRings - 1);
        return (hue, WheelRings - 1 - fromInner);
    }

    /// <summary>Nearest wheel segment to an arbitrary colour, for the
    /// selected-segment ring. Near-white maps to the hub.</summary>
    public static (int HueIndex, int RingIndex) NearestWheelSegment(string? hex)
    {
        var (_, r, g, b) = SplitHex(hex);
        var (h, s, v) = RgbToHsv(r, g, b);
        if (s < 0.10 && v > 0.92) return (0, -1);
        double step = 360.0 / WheelHues;
        int hue = (int)Math.Round(h / step) % WheelHues;
        int best = 0; double bestDist = double.MaxValue;
        for (int ring = 0; ring < WheelRings; ring++)
        {
            var (rs, rv) = WheelRingHsv[ring];
            double d = (s - rs) * (s - rs) * 1.6 + (v - rv) * (v - rv);
            if (d < bestDist) { bestDist = d; best = ring; }
        }
        return (hue, best);
    }

    /// <summary>Recent-colours rule: newest first, de-duplicated
    /// (case-insensitive), capped. Returns a new list.</summary>
    public static List<string> PushRecent(IEnumerable<string>? recent, string color, int cap = 12)
    {
        var list = new List<string>();
        string? canonical = ParseHex(color);
        if (canonical != null) list.Add(canonical);
        if (recent != null)
            foreach (string c in recent)
            {
                string? parsed = ParseHex(c);
                if (parsed == null) continue;
                if (list.Any(x => string.Equals(x, parsed, StringComparison.OrdinalIgnoreCase)))
                    continue;
                list.Add(parsed);
                if (list.Count >= cap) break;
            }
        return list.Take(cap).ToList();
    }
}

/// <summary>
/// Eyedropper duplicate-flavour guard (pure, headless-testable).
/// One finger tap on the board arrives as several events (touch +
/// finger-as-stylus + promoted mouse) in board-dependent order.
/// Whichever flavour picks first disarms the eyedropper; the same
/// finger's other flavours land milliseconds later at the same
/// spot and must not then draw ink / start a drag with the colour
/// just picked. A genuinely new tap — later, or far from the pick
/// — is never blocked.
/// </summary>
public static class EyedropperLogic
{
    /// <summary>Duplicate flavours of one tap land well inside
    /// this window; a deliberate next tap does not.</summary>
    public const double DuplicateWindowMs = 400;

    /// <summary>Same fingertip, another flavour: this close (DIP)
    /// to the pick counts as the same tap.</summary>
    public const double DuplicateRadiusDip = 40;

    public static bool IsDuplicatePick(
        double nowMs, double pickedMs, double dxDip, double dyDip)
    {
        double age = nowMs - pickedMs;
        if (age < 0 || age > DuplicateWindowMs) return false;
        return dxDip * dxDip + dyDip * dyDip
               <= DuplicateRadiusDip * DuplicateRadiusDip;
    }
}
