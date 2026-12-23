using System.IO;

namespace AhsAnnotate.Models;

/// <summary>
/// Pure PPTX (Office Open XML) maths: EMU conversion, colour parsing,
/// package part-path resolution and group-shape transforms.
/// No WPF, no PDF, no IO — unit-testable headlessly.
/// Coordinates here are PDF points unless a name says Emu.
/// </summary>
public static class PptxLogic
{
    /// <summary>English Metric Units per PDF point (914400 EMU/inch ÷ 72).</summary>
    public const double EmuPerPoint = 12700.0;

    public static double EmuToPt(double emu) => emu / EmuPerPoint;

    public static bool IsPptxExtension(string? path) =>
        path != null &&
        string.Equals(Path.GetExtension(path), ".pptx",
                      StringComparison.OrdinalIgnoreCase);

    /// <summary>Parse a DrawingML srgbClr value ("RRGGBB", hex).
    /// Returns false for anything else (scheme/system colours are the
    /// caller's problem — they need theme resolution we do not do).</summary>
    public static bool TryParseSrgb(string? hex, out (byte R, byte G, byte B) rgb)
    {
        rgb = (0, 0, 0);
        if (string.IsNullOrWhiteSpace(hex)) return false;
        hex = hex.Trim().TrimStart('#');
        if (hex.Length != 6) return false;
        if (!byte.TryParse(hex.AsSpan(0, 2),
                System.Globalization.NumberStyles.HexNumber, null, out byte r) ||
            !byte.TryParse(hex.AsSpan(2, 2),
                System.Globalization.NumberStyles.HexNumber, null, out byte g) ||
            !byte.TryParse(hex.AsSpan(4, 2),
                System.Globalization.NumberStyles.HexNumber, null, out byte b))
            return false;
        rgb = (r, g, b);
        return true;
    }

    /// <summary>DrawingML alpha (a:alpha @val, 100000 = fully opaque)
    /// to a 0–255 byte. Missing/invalid values mean opaque.</summary>
    public static byte AlphaToByte(double? val100k)
    {
        if (val100k is not double v || double.IsNaN(v)) return 255;
        return (byte)Math.Clamp(Math.Round(v / 100000.0 * 255.0), 0, 255);
    }

    /// <summary>
    /// Resolve an OPC relationship target against the directory of the
    /// part that owns the relationship (e.g. baseDir "ppt/slides",
    /// target "../media/image1.png" → "ppt/media/image1.png").
    /// A leading '/' means package-absolute. Returns null when the
    /// target escapes the package root or is an external URI.
    /// </summary>
    public static string? ResolvePartPath(string baseDir, string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return null;
        target = target.Trim().Replace('\\', '/');
        // External targets (http:, file:, ...) are never package parts.
        int colon = target.IndexOf(':');
        int slash = target.IndexOf('/');
        if (colon > 0 && (slash < 0 || colon < slash)) return null;
        try { target = Uri.UnescapeDataString(target); }
        catch { /* keep the raw target */ }

        var parts = new List<string>();
        if (!target.StartsWith('/'))
        {
            foreach (string seg in baseDir.Replace('\\', '/').Split('/'))
                if (seg.Length > 0 && seg != ".") parts.Add(seg);
        }
        foreach (string seg in target.Split('/'))
        {
            if (seg.Length == 0 || seg == ".") continue;
            if (seg == "..")
            {
                if (parts.Count == 0) return null; // escapes the package
                parts.RemoveAt(parts.Count - 1);
            }
            else parts.Add(seg);
        }
        return parts.Count == 0 ? null : string.Join("/", parts);
    }

    /// <summary>Directory portion of a package part path
    /// ("ppt/slides/slide1.xml" → "ppt/slides"; "x.xml" → "").</summary>
    public static string PartDirectory(string partPath)
    {
        int i = partPath.LastIndexOf('/');
        return i < 0 ? "" : partPath[..i];
    }

    /// <summary>Relationships part for a given part
    /// ("ppt/slides/slide1.xml" → "ppt/slides/_rels/slide1.xml.rels").</summary>
    public static string RelsPartPath(string partPath)
    {
        string dir = PartDirectory(partPath);
        string name = dir.Length == 0 ? partPath : partPath[(dir.Length + 1)..];
        return (dir.Length == 0 ? "_rels/" : dir + "/_rels/") + name + ".rels";
    }

    /// <summary>Axis-aligned rectangle in PDF points.</summary>
    public readonly record struct PptxRect(double X, double Y, double Width, double Height);

    /// <summary>
    /// Scale+translate mapping local (group child) point coordinates to
    /// slide point coordinates: x' = x·Sx + Tx, y' = y·Sy + Ty.
    /// </summary>
    public readonly record struct PptxTransform(double Sx, double Sy, double Tx, double Ty)
    {
        public static PptxTransform Identity => new(1, 1, 0, 0);

        public PptxRect MapRect(PptxRect r) => new(
            r.X * Sx + Tx,
            r.Y * Sy + Ty,
            r.Width * Sx,
            r.Height * Sy);

        /// <summary>
        /// Compose this (parent) transform with a group shape's own
        /// transform. The group maps its child coordinate space
        /// (chOff/chExt) onto its slide rectangle (off/ext):
        /// child x → off.X + (x − chOff.X) · ext.Width / chExt.Width.
        /// Degenerate chExt (zero) falls back to a plain offset.
        /// All inputs are in points.
        /// </summary>
        public PptxTransform ComposeGroup(PptxRect offExt, PptxRect chOffExt)
        {
            double kx = chOffExt.Width > 0 ? offExt.Width / chOffExt.Width : 1;
            double ky = chOffExt.Height > 0 ? offExt.Height / chOffExt.Height : 1;
            // Group-local mapping: x → x·k + (off − chOff·k).
            double gx = offExt.X - chOffExt.X * kx;
            double gy = offExt.Y - chOffExt.Y * ky;
            return new PptxTransform(
                Sx * kx,
                Sy * ky,
                Sx * gx + Tx,
                Sy * gy + Ty);
        }
    }

    /// <summary>Run font size: DrawingML @sz is hundredths of a point.
    /// Missing/invalid → the 18 pt default; clamped to a sane range so a
    /// corrupt deck cannot ask for a 10-metre glyph.</summary>
    public static double FontSizePt(double? szHundredths, double fallback = 18)
    {
        if (szHundredths is not double v || double.IsNaN(v) || v <= 0)
            return fallback;
        return Math.Clamp(v / 100.0, 1, 400);
    }

    /// <summary>Line height for a run size, honouring an optional
    /// lnSpc percentage (100000 = 100%) when present.</summary>
    public static double LineHeightPt(double fontSizePt, double? lnSpcPct100k)
    {
        double factor = 1.2;
        if (lnSpcPct100k is double p && p > 0)
            factor = Math.Clamp(p / 100000.0, 0.5, 3.0) * 1.2;
        return fontSizePt * factor;
    }

    /// <summary>normAutofit @fontScale (100000 = 100%): PowerPoint
    /// stores the shrink it applied so text fits its shape.
    /// Ignoring it renders autofit text too big and clipped.</summary>
    public static double AutofitFontScale(double? fontScale100k) =>
        fontScale100k is double v && v > 0
            ? Math.Clamp(v / 100000.0, 0.1, 1.0) : 1.0;

    /// <summary>Extra shrink when laid-out text still overflows
    /// its box (font metrics differ from PowerPoint's): scale to
    /// fit, never grow, floor so text stays readable.</summary>
    public static double OverflowFitScale(double totalHeight,
                                          double boxHeight)
    {
        if (totalHeight <= 0 || boxHeight <= 0 ||
            totalHeight <= boxHeight) return 1.0;
        return Math.Clamp(boxHeight / totalHeight, 0.5, 1.0);
    }

    /// <summary>Common baseline offset for a mixed-size line:
    /// PowerPoint aligns runs on one baseline, not their tops.
    /// Ascent ≈ 0.8 em for the fonts in these decks.</summary>
    public static double BaselinePt(double maxFontSizePt) =>
        Math.Max(0, maxFontSizePt) * 0.8;

    /// <summary>Master txStyles category for a shape. Only real
    /// placeholders take title/body styles; autoshapes and text
    /// boxes (the designed pills/cards in these decks) take
    /// otherStyle. Defaulting a missing placeholder type to
    /// "body" gave every pill the body bullet, body font size
    /// and body alignment — the extra • and off-size text.</summary>
    public static string TxStyleCategory(bool isPlaceholder,
                                         string? placeholderType) =>
        !isPlaceholder ? "otherStyle"
        : placeholderType is "title" or "ctrTitle" ? "titleStyle"
        : placeholderType is "body" or "subTitle" or "obj"
            ? "bodyStyle"
            : "otherStyle";

    /// <summary>Vertical anchor offset inside the text box.
    /// Overflow is NOT clamped to zero: PowerPoint centres /
    /// bottom-anchors overflowing text symmetrically, and
    /// clamping pushed big titles down over the card below.</summary>
    public static double AnchorOffset(string? anchor, double boxHeight,
                                      double totalHeight) =>
        anchor switch
        {
            "ctr" => (boxHeight - totalHeight) / 2,
            "b" => boxHeight - totalHeight,
            _ => 0
        };

    /// <summary>Horizontal alignment offset for one line, likewise
    /// unclamped so a centred line wider than its pill overflows
    /// evenly instead of sticking out only on the right.</summary>
    public static double AlignOffset(string? align, double boxWidth,
                                     double indentX, double lineWidth) =>
        align switch
        {
            "ctr" => (boxWidth - indentX - lineWidth) / 2,
            "r" => boxWidth - indentX - lineWidth,
            _ => 0
        };
}
