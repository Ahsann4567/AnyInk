using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AhsAnnotate.Models;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;
using AhsAnnotate.Foundation;

namespace AhsAnnotate.Services;

/// <summary>
/// Exports annotated documents.
/// PDF export is vector: original pages are imported untouched with
/// PdfSharpCore and strokes are drawn on top as polylines in PDF point
/// coordinates (XGraphics origin is the page top-left, matching how ink is
/// stored), preserving pen width and colour. Pen ink exports 100%
/// opaque; only highlighter translucency is preserved.
/// </summary>
public static class ExportService
{
    /// <summary>Points to draw for a stroke (stored = final).</summary>
    internal static List<InkPoint> InkPointsFor(Stroke stroke, bool live)
    {
        // Stored points ARE the final curve samples (v0.5.4): live
        // ink, committed ink and export draw the identical points.
        // Re-smoothing here changed width/shape on lift.
        return stroke.Points;
    }

    /// <summary>True vector ribbon geometry (v0.7.3): the closed
    /// outline is drawn as quadratic Bézier curves through edge
    /// midpoints (outline vertices are control points), so the
    /// edge is a smooth curve at ANY zoom instead of straight
    /// PolyLineTo facets that read as stair-steps on the board.
    /// No edge pen: it fattened/hardened the edge and made live
    /// width differ from committed width. Shared by committed
    /// ink, live ink and the screen overlay (live = final).</summary>
    internal static StreamGeometry SmoothRibbonGeometry(
        IReadOnlyList<(double X, double Y)> outline, double scale = 1.0)
    {
        var geo = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var ctx = geo.Open())
        {
            int n = outline.Count;
            Point P(int i) => new(outline[i].X * scale, outline[i].Y * scale);
            Point Mid(int i, int j) => new(
                (outline[i].X + outline[j].X) / 2 * scale,
                (outline[i].Y + outline[j].Y) / 2 * scale);
            ctx.BeginFigure(Mid(n - 1, 0), true, true);
            var curves = new Point[n * 2];
            for (int i = 0; i < n; i++)
            {
                curves[i * 2] = P(i);
                curves[i * 2 + 1] = Mid(i, (i + 1) % n);
            }
            ctx.PolyQuadraticBezierTo(curves, true, false);
        }
        geo.Freeze();
        return geo;
    }

    /// <summary>Live chunk/tip ribbon: Bezier-smooth each edge
    /// chain, close butt ends straight across. Never the closed
    /// midpoint-wrap of SmoothRibbonGeometry, which pinched every
    /// live chunk joint to zero width (scatter edge while writing,
    /// smooth on lift).</summary>
    internal static StreamGeometry SmoothOpenRibbonGeometry(
        IReadOnlyList<(double X, double Y)> lefts,
        IReadOnlyList<(double X, double Y)> rights)
    {
        var (left, right) = Models.InkGeometry.OpenChains(lefts, rights);
        var geo = new StreamGeometry { FillRule = FillRule.Nonzero };
        using var ctx = geo.Open();
        if (left.Count < 2 || right.Count < 2) return geo;
        static Point P((double X, double Y) q) => new(q.X, q.Y);
        static Point Mid((double X, double Y) a, (double X, double Y) b) =>
            new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        ctx.BeginFigure(P(left[0]), true, true);
        var curves = new List<Point>();
        for (int i = 1; i < left.Count - 1; i++)
        { curves.Add(P(left[i])); curves.Add(Mid(left[i], left[i + 1])); }
        curves.Add(P(left[^1])); curves.Add(P(left[^1]));
        ctx.PolyQuadraticBezierTo(curves, true, false);
        ctx.LineTo(P(right[^1]), true, false); // butt end, full width
        curves.Clear();
        for (int i = right.Count - 2; i >= 1; i--)
        { curves.Add(P(right[i])); curves.Add(Mid(right[i], right[i - 1])); }
        curves.Add(P(right[0])); curves.Add(P(right[0]));
        ctx.PolyQuadraticBezierTo(curves, true, false);
        geo.Freeze();
        return geo;
    }

    /// <summary>
    /// Exports exactly the live page sequence: original pages imported
    /// untouched, added blank pages created at the same size with their
    /// detected slide-colour fill, deleted original pages absent, ink on
    /// top of its own page (stable PageId). The source file is never
    /// modified.
    /// </summary>
    public static void ExportPdf(OpenDocument doc, IReadOnlyList<PageEntry> pages,
                                 IReadOnlyCollection<Stroke> strokes, string outputPath)
    {
        using var output = new PdfDocument();
        output.Info.Title = Path.GetFileNameWithoutExtension(doc.DisplayName) + " (annotated)";
        output.Info.Author = "AhsAn (Ahsanul Haque)";
        output.Info.Creator = "AnyInk";

        var strokeList = strokes.ToList();
        PageSequence.AssignStrokePageIds(strokeList);
        var plan = PageSequence.BuildExportPlan(pages, strokeList);

        using var input = doc.IsImage
            ? null
            : PdfReader.Open(new MemoryStream(doc.PdfBytes!), PdfDocumentOpenMode.Import);

        byte[]? imagePng = null; // encode once, reuse per copy
        foreach (var (entry, pageStrokes) in plan)
        {
            PdfPage page;
            if (entry.OriginalIndex is int original && input != null &&
                original >= 0 && original < input.PageCount)
            {
                page = output.AddPage(input.Pages[original]);
            }
            else if (entry.OriginalIndex is int bad && !doc.IsImage
                     && !entry.IsImagePage)
            {
                // Corrupt sequence: fail loudly instead of
                // silently exporting a blank page in its place.
                throw new InvalidDataException(
                    $"Page index {bad} is outside the document.");
            }
            else if (entry.OriginalIndex is int && doc.IsImage)
            {
                var size = doc.PageSizes[0];
                page = output.AddPage();
                page.Width = XUnit.FromPoint(size.Width);
                page.Height = XUnit.FromPoint(size.Height);
                using var gfx = XGraphics.FromPdfPage(page);
                byte[] png = imagePng ??= EncodePng(doc.ImageBitmap!);
                using var xImage = XImage.FromStream(() => new MemoryStream(png));
                gfx.DrawImage(xImage, 0, 0, size.Width, size.Height);
                DrawStrokes(gfx, pageStrokes);
                continue;
            }
            else if (entry.IsImagePage)
            {
                // Added screenshot/image page: image fills the page,
                // ink drawn on top. Missing file -> fill fallback.
                page = output.AddPage();
                page.Width = XUnit.FromPoint(entry.WidthPt);
                page.Height = XUnit.FromPoint(entry.HeightPt);
                using var gfx = XGraphics.FromPdfPage(page);
                string? imagePath = AnyInkServices
            .Resolve<IAutosaveService>()
            .PageImagePath(doc.SourcePath, entry);
                if (imagePath != null && File.Exists(imagePath))
                {
                    // F-PERS-2: a locked, truncated or undecodable
                    // PNG must not abort the whole export. Mirror
                    // the try/catch fallback already used on the
                    // shape-image paths (DrawShapePdf): fall back
                    // to the fill below, keep the page's ink, and
                    // continue with the remaining pages.
                    bool imageDrawn = false;
                    try
                    {
                        byte[] png = File.ReadAllBytes(imagePath);
                        using var xImage = XImage.FromStream(() => new MemoryStream(png));
                        gfx.DrawImage(xImage, 0, 0, entry.WidthPt, entry.HeightPt);
                        imageDrawn = true;
                    }
                    catch (Exception ex)
                    {
                        ErrorLog.Append(ex,
                            "ExportService.ExportPdf:image-page " + imagePath);
                    }
                    if (!imageDrawn)
                    {
                        var (_, fr, fg, fb) = ColorMath.SplitHex(entry.FillColor);
                        gfx.DrawRectangle(new XSolidBrush(XColor.FromArgb(255, fr, fg, fb)),
                            0, 0, entry.WidthPt, entry.HeightPt);
                    }
                }
                else
                {
                    var (_, fr, fg, fb) = ColorMath.SplitHex(entry.FillColor);
                    gfx.DrawRectangle(new XSolidBrush(XColor.FromArgb(255, fr, fg, fb)),
                        0, 0, entry.WidthPt, entry.HeightPt);
                }
                DrawStrokes(gfx, pageStrokes);
                continue;
            }
            else
            {
                // Added blank page: same size, slide-colour fill.
                page = output.AddPage();
                page.Width = XUnit.FromPoint(entry.WidthPt);
                page.Height = XUnit.FromPoint(entry.HeightPt);
                var (_, r, g, b) = ColorMath.SplitHex(entry.FillColor);
                using var gfx = XGraphics.FromPdfPage(page);
                gfx.DrawRectangle(new XSolidBrush(XColor.FromArgb(255, r, g, b)),
                    0, 0, entry.WidthPt, entry.HeightPt);
                if (entry.MathGrid) DrawMathGridPdf(gfx, entry);
                DrawStrokes(gfx, pageStrokes);
                continue;
            }

            if (pageStrokes.Count == 0) continue;
            using var pageGfx = XGraphics.FromPdfPage(page);
            DrawStrokes(pageGfx, pageStrokes);
        }

        string tmpPdf = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { output.Save(tmpPdf); File.Move(tmpPdf, outputPath, overwrite: true); }
        finally { try { if (File.Exists(tmpPdf)) File.Delete(tmpPdf); } catch { } }
    }

    /// <summary>Math grid background in exported PDF: minor/major
    /// lines + optional centre axes, under the ink.</summary>
    private static void DrawMathGridPdf(XGraphics gfx, PageEntry entry)
    {
        foreach (var line in AxesGridFillModule.GridLines(
                     entry.WidthPt, entry.HeightPt, entry.MathGridAxes))
        {
            var (r, g, b) = AxesGridFillModule.GridColour(
                entry.FillColor, line.Kind);
            var pen = new XPen(XColor.FromArgb(255, r, g, b),
                AxesGridFillModule.GridLineWidthPt(line.Kind));
            gfx.DrawLine(pen, line.X1, line.Y1, line.X2, line.Y2);
        }
    }

    private static void DrawStrokes(XGraphics gfx, IEnumerable<Stroke> strokes)
    {
        foreach (var stroke in strokes)
        {
            if (stroke.Points.Count == 0) continue;
            var (a, r, g, b) = ParseColor(stroke.Color);
            int alpha = stroke.IsHighlighterInk
                ? (int)Math.Round(a * stroke.EffectiveOpacity)
                : 255;
            var color = XColor.FromArgb(alpha, r, g, b);

            if (stroke.IsShape)
            {
                DrawShapePdf(gfx, stroke, color);
                continue;
            }

            var inkPoints = InkPointsFor(stroke, live: false);
            if (inkPoints.Count == 1)
            {
                double dotR = stroke.PressureSensitive
                    ? InkGeometry.HalfWidth(stroke.Width, inkPoints[0].P, stroke.Profile)
                    : Math.Max(0.5, stroke.Width / 2);
                var brush = new XSolidBrush(color);
                gfx.DrawEllipse(brush, inkPoints[0].X - dotR, inkPoints[0].Y - dotR, dotR * 2, dotR * 2);
                continue;
            }

            if (!stroke.PressureSensitive)
            {
                var outline = InkGeometry.RibbonOutline(
                    inkPoints, stroke.Width, stroke.Profile,
                    pressureSensitive: false);
                if (outline.Count >= 3)
                    gfx.DrawPolygon(new XSolidBrush(color),
                        outline.Select(o => new XPoint(o.X, o.Y)).ToArray(),
                        XFillMode.Winding);
            }
            else
            {
                // One filled vector ribbon: smooth variable-width ink in
                // the exported PDF, no segment scalloping.
                var outline = InkGeometry.RibbonOutline(
                    inkPoints, stroke.Width, stroke.Profile);
                if (outline.Count >= 3)
                    gfx.DrawPolygon(new XSolidBrush(color),
                        outline.Select(o => new XPoint(o.X, o.Y)).ToArray(),
                        XFillMode.Winding);
            }
        }
    }


    /// <summary>Text annotation on screen/PNG: glyphs only (box
    /// outline is hit-test geometry, never drawn). Rotation from
    /// the TL->TR edge so selection rotate keeps working. Font
    /// stack includes Bangla-capable Windows fonts.</summary>
    private static void DrawTextWpf(DrawingContext dc, Stroke stroke,
                                    Brush brush, double scale)
    {
        if (string.IsNullOrEmpty(stroke.Text) ||
            stroke.Points.Count < 4) return;
        var tl = stroke.Points[0];
        var tr = stroke.Points[1];
        double boxW = Math.Max(10, Math.Sqrt(
            Math.Pow(tr.X - tl.X, 2) + Math.Pow(tr.Y - tl.Y, 2)));
        double angle = Math.Atan2(tr.Y - tl.Y, tr.X - tl.X) *
                       180 / Math.PI;
        double size = TextAnnotationModule.ClampSize(stroke.TextSize)
                      * scale;
        var typeface = new Typeface(
            new FontFamily("Segoe UI, Nirmala UI, Hind Siliguri, " +
                           "Noto Sans Bengali, Arial"),
            FontStyles.Normal, FontWeights.SemiBold,
            FontStretches.Normal);
        var ft = new FormattedText(stroke.Text,
            System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, typeface, size, brush, 1.0)
        {
            MaxTextWidth = boxW * scale,
            LineHeight = size * 1.32,
        };
        dc.PushTransform(new RotateTransform(angle,
            tl.X * scale, tl.Y * scale));
        try { dc.DrawText(ft, new Point(tl.X * scale, tl.Y * scale)); }
        finally { dc.Pop(); }
    }

    /// <summary>Text annotation in PDF export: wrapped lines,
    /// rotation preserved. Bangla text tries the installed
    /// Bangla-capable fonts (Nirmala UI, Hind Siliguri, Noto Sans
    /// Bengali) first; Latin text tries Segoe UI, then Helvetica
    /// so it never silently disappears.</summary>
    private static void DrawTextPdf(XGraphics gfx, Stroke shape,
                                    XColor color)
    {
        if (string.IsNullOrEmpty(shape.Text) ||
            shape.Points.Count < 4) return;
        var tl = shape.Points[0];
        var tr = shape.Points[1];
        double boxW = Math.Max(10, Math.Sqrt(
            Math.Pow(tr.X - tl.X, 2) + Math.Pow(tr.Y - tl.Y, 2)));
        double angle = Math.Atan2(tr.Y - tl.Y, tr.X - tl.X) *
                       180 / Math.PI;
        double size = TextAnnotationModule.ClampSize(shape.TextSize);
        // EXP-H2: Bangla text must not vanish in PDF export. The
        // old code tried only "Segoe UI" and fell back to Helvetica,
        // which has no Bangla glyphs. For text containing Bengali
        // characters (U+0980–U+09FF) try the Bangla-capable Windows
        // fonts the WPF path (DrawTextWpf) and the PPTX path
        // (PptxService.ComplexScriptFamily) already rely on, in
        // the same order, before falling back to Segoe UI /
        // Helvetica for Latin text. No font is bundled in this
        // repo — these are installed system fonts, so on a PC
        // without any of them the Helvetica fallback (and the
        // vanishing glyphs) still applies.
        // Limitation, not fixed here: PdfSharpCore draws unshaped
        // glyphs (see PptxService.DrawComplexLine), so Bangla
        // conjuncts / vowel-sign reordering may still render
        // imperfectly even with a Bangla font; the full fix is
        // rasterising complex-script lines the way PptxService
        // does with SkiaSharp.
        static bool HasBengali(string text) =>
            text.Any(c => c >= '\u0980' && c <= '\u09FF');
        string[] families = HasBengali(shape.Text)
            ? new[] { "Nirmala UI", "Hind Siliguri",
                      "Noto Sans Bengali", "Segoe UI", "Helvetica" }
            : new[] { "Segoe UI", "Helvetica" };
        XFont? font = null;
        foreach (string family in families[..^1])
        {
            try { font = new XFont(family, size, XFontStyle.Bold); break; }
            catch { /* try the next family */ }
        }
        // Last family is the final fallback: if it also fails,
        // let its exception propagate, as the old code did.
        font ??= new XFont(families[^1], size, XFontStyle.Bold);
        var brush = new XSolidBrush(color);
        var state = gfx.Save();
        try
        {
            if (Math.Abs(angle) > 0.01)
                gfx.RotateAtTransform(angle, new XPoint(tl.X, tl.Y));
            double y = tl.Y;
            foreach (string rawLine in shape.Text.Split('\n'))
            {
                string line = "";
                foreach (string word in rawLine.Split(' '))
                {
                    string trial = line.Length == 0 ? word
                        : line + " " + word;
                    if (line.Length > 0 &&
                        gfx.MeasureString(trial, font).Width > boxW)
                    {
                        gfx.DrawString(line, font, brush, tl.X, y,
                            XStringFormats.TopLeft);
                        y += size * 1.32;
                        line = word;
                    }
                    else line = trial;
                }
                gfx.DrawString(line, font, brush, tl.X, y,
                    XStringFormats.TopLeft);
                y += size * 1.32;
            }
        }
        finally { gfx.Restore(state); }
    }

    /// <summary>Vector shape drawing for PDF export (line/arrow/rect/ellipse/triangle/axes).</summary>
    private static void DrawShapePdf(XGraphics gfx, Stroke shape, XColor color)
    {
        if (shape.Kind == ShapeKind.Text)
        {
            DrawTextPdf(gfx, shape, color);
            return;
        }
        if (shape.Kind == ShapeKind.Image)
        {
            var pngBytes = ImageAnnotationImage.Bytes(shape.ImageFile);
            if (pngBytes is { Length: > 0 } && shape.Points.Count >= 4)
            {
                try
                {
                    var ximg = XImage.FromStream(
                        () => new MemoryStream(pngBytes));
                    var tl = shape.Points[0]; var tr = shape.Points[1];
                    var bl = shape.Points[3];
                    double w = Math.Sqrt(Math.Pow(tr.X - tl.X, 2) +
                                         Math.Pow(tr.Y - tl.Y, 2));
                    double h = Math.Sqrt(Math.Pow(bl.X - tl.X, 2) +
                                         Math.Pow(bl.Y - tl.Y, 2));
                    double cx = shape.Points.Average(q => q.X);
                    double cy = shape.Points.Average(q => q.Y);
                    double angle = Math.Atan2(tr.Y - tl.Y, tr.X - tl.X)
                                   * 180 / Math.PI;
                    double det = (tr.X - tl.X) * (bl.Y - tl.Y)
                               - (tr.Y - tl.Y) * (bl.X - tl.X);
                    var state = gfx.Save();
                    gfx.TranslateTransform(cx, cy);
                    gfx.RotateTransform(angle);
                    if (det < 0) gfx.ScaleTransform(1, -1);
                    gfx.DrawImage(ximg, -w / 2, -h / 2, w, h);
                    gfx.Restore(state);
                    return;
                }
                catch { /* outline fallback below */ }
            }
            var missPen = MakePen(color, shape.Width);
            foreach (var seg in ShapeGeometry.Segments(shape))
                gfx.DrawLine(missPen, seg.X1, seg.Y1, seg.X2, seg.Y2);
            return;
        }
        if (shape.Kind == ShapeKind.Subject)
        {
            var iconBytes = AnyInkServices.Resolve<ISubjectShapesService>()
                .IconBytes(
                shape.SubjectShapeId);
            if (iconBytes is { Length: > 0 } && shape.Points.Count >= 4)
            {
                try
                {
                    var ximg = XImage.FromStream(
                        () => new MemoryStream(iconBytes));
                    var tl = shape.Points[0]; var tr = shape.Points[1];
                    var bl = shape.Points[3];
                    double w = Math.Sqrt(Math.Pow(tr.X - tl.X, 2) +
                                         Math.Pow(tr.Y - tl.Y, 2));
                    double h = Math.Sqrt(Math.Pow(bl.X - tl.X, 2) +
                                         Math.Pow(bl.Y - tl.Y, 2));
                    double cx = shape.Points.Average(q => q.X);
                    double cy = shape.Points.Average(q => q.Y);
                    double angle = Math.Atan2(tr.Y - tl.Y, tr.X - tl.X)
                                   * 180 / Math.PI;
                    double det = (tr.X - tl.X) * (bl.Y - tl.Y)
                               - (tr.Y - tl.Y) * (bl.X - tl.X);
                    var state = gfx.Save();
                    gfx.TranslateTransform(cx, cy);
                    gfx.RotateTransform(angle);
                    if (det < 0) gfx.ScaleTransform(1, -1);
                    gfx.DrawImage(ximg, -w / 2, -h / 2, w, h);
                    gfx.Restore(state);
                    return;
                }
                catch { /* vector fallback below */ }
            }
            var prims = AnyInkServices.Resolve<ISubjectShapesService>()
                .Primitives(
                shape.SubjectShapeId);
            var (sa, sr0, sg0, sb0) = ParseColor(
                shape.FillColor ?? shape.Color);
            var outline = MakePen(color, shape.Width);
            foreach (var (prim, pts) in
                     SubjectShapeGeometry.MapToPage(shape, prims))
            {
                if (pts.Count < 2) continue;
                var (sr, sg, sb) = SubjectShapePolicy.ShadeRgb(
                    sr0, sg0, sb0, prim.Shade);
                var face = XColor.FromArgb(sa, sr, sg, sb);
                var xpts = pts.Select(
                    q => new XPoint(q.X, q.Y)).ToArray();
                if (prim.Closed && xpts.Length >= 3)
                {
                    gfx.DrawPolygon(new XSolidBrush(face), xpts,
                        XFillMode.Winding);
                    if (!shape.NoStroke)
                        gfx.DrawPolygon(outline, xpts);
                }
                else
                {
                    var lp = MakePen(face, shape.Width);
                    for (int i = 1; i < xpts.Length; i++)
                        gfx.DrawLine(lp, xpts[i - 1], xpts[i]);
                }
            }
            if (prims.Count == 0 && !shape.NoStroke)
                foreach (var seg in ShapeGeometry.Segments(shape))
                    gfx.DrawLine(outline, seg.X1, seg.Y1,
                                 seg.X2, seg.Y2);
            return;
        }
        if (shape.Kind == ShapeKind.Stamp)
        {
            var brush = new XSolidBrush(color);
            double box = ShapeGeometry.Bounds(shape) is var bb
                ? Math.Max(bb.MaxX - bb.MinX, bb.MaxY - bb.MinY) : 20;
            var thick = MakePen(color, Math.Max(2, box * 0.2));
            foreach (var line in StampGeometry.MapToPage(shape))
            {
                var pts = line.Select(q => new XPoint(q.X, q.Y)).ToArray();
                if (StampGeometry.IsFilled(shape.Stamp) && pts.Length >= 3 &&
                    Math.Abs(line[0].X - line[^1].X) < 0.01 &&
                    Math.Abs(line[0].Y - line[^1].Y) < 0.01)
                    gfx.DrawPolygon(brush, pts, XFillMode.Winding);
                else
                    for (int i = 1; i < pts.Length; i++)
                        gfx.DrawLine(thick, pts[i - 1], pts[i]);
            }
            return;
        }
        var pen = MakePen(color, shape.Width);
        XSolidBrush? fillBrush = null;
        if (shape.FillColor != null &&
            AxesGridFillModule.IsFillable(shape.Kind))
        {
            var (fa, fr, fg, fb) = ParseColor(shape.FillColor);
            fillBrush = new XSolidBrush(XColor.FromArgb(fa, fr, fg, fb));
        }
        if (shape.Kind is ShapeKind.Ellipse or ShapeKind.Circle)
        {
            var (cx, cy, rx, ry) = ShapeGeometry.EllipseParams(shape);
            if (rx > 0 && ry > 0)
            {
                if (fillBrush != null)
                    gfx.DrawEllipse(fillBrush, cx - rx, cy - ry, rx * 2, ry * 2);
                if (!shape.NoStroke)
                    gfx.DrawEllipse(pen, cx - rx, cy - ry, rx * 2, ry * 2);
            }
            return;
        }
        if (fillBrush != null)
        {
            var poly = AxesGridFillModule.FillPolygon(shape);
            if (shape.Kind == ShapeKind.FillRegion && shape.NoStroke)
                poly = AxesGridFillModule.ExpandPolygon(poly, Math.Max(2.0, shape.Width));
            if (poly.Count >= 3)
                gfx.DrawPolygon(fillBrush,
                    poly.Select(q => new XPoint(q.X, q.Y)).ToArray(),
                    XFillMode.Winding);
        }
        if (!shape.NoStroke)
            foreach (var seg in ShapeGeometry.Segments(shape))
                gfx.DrawLine(pen, seg.X1, seg.Y1, seg.X2, seg.Y2);
        if (!shape.NoStroke && shape.Kind == ShapeKind.Axes)
        {
            var bb = ShapeGeometry.Bounds(shape);
            var font = new XFont("Helvetica", 13,
                XFontStyle.Bold | XFontStyle.Italic);
            var brush2 = new XSolidBrush(color);
            var fmt = new XStringFormat
            {
                Alignment = XStringAlignment.Center,
                LineAlignment = XLineAlignment.Center
            };
            gfx.DrawString("X", font, brush2, bb.MaxX + 12, bb.MaxY, fmt);
            gfx.DrawString("Y", font, brush2, bb.MinX, bb.MinY - 12, fmt);
            gfx.DrawString("O", font, brush2, bb.MinX - 11, bb.MaxY + 11, fmt);
        }
    }

    private static XPen MakePen(XColor color, double width) =>
        new(color, Math.Max(0.25, width)) { LineCap = XLineCap.Round, LineJoin = XLineJoin.Round };

    /// <summary>Exports one sequence page (original or added blank),
    /// composited with its ink, as a PNG at the given DPI.</summary>
    public static void ExportPagePng(OpenDocument doc, PageEntry entry,
        IReadOnlyCollection<Stroke> strokes, string outputPath, int dpi = 200)
    {
        var bitmap = AnyInkServices.Resolve<IDocumentService>()
            .RenderEntry(doc, entry, dpi);
        double pxPerPt = dpi / 72.0;
        int widthPx = Math.Max(1, (int)Math.Round(entry.WidthPt * pxPerPt));
        int heightPx = Math.Max(1, (int)Math.Round(entry.HeightPt * pxPerPt));

        var strokeList = strokes.ToList();
        PageSequence.AssignStrokePageIds(strokeList);

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, widthPx, heightPx));
            dc.DrawImage(bitmap, new Rect(0, 0, widthPx, heightPx));
            foreach (var stroke in PageSequence.StrokesFor(strokeList, entry))
                DrawStrokeWpf(dc, stroke, pxPerPt);
        }

        var target = new RenderTargetBitmap(widthPx, heightPx, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        string tmpPng = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = File.Create(tmpPng))
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(target));
                encoder.Save(fs);
            }
            File.Move(tmpPng, outputPath, overwrite: true);
        }
        finally { try { if (File.Exists(tmpPng)) File.Delete(tmpPng); } catch { } }
    }

    internal static void DrawStrokeWpf(DrawingContext dc, Stroke stroke, double scale,
                                       bool live = false)
    {
        if (stroke.Points.Count == 0) return;
        var (a, r, g, b) = ParseColor(stroke.Color);
        byte alpha = stroke.IsHighlighterInk
            ? (byte)Math.Round(a * stroke.EffectiveOpacity)
            : (byte)255;
        var brush = new SolidColorBrush(Color.FromArgb(alpha, r, g, b));
        brush.Freeze();

        Point Map(InkPoint p) => new(p.X * scale, p.Y * scale);

        if (stroke.Kind == ShapeKind.Image)
        {
            if (ImageAnnotationImage.DrawQuad(dc, stroke,
                    (x, y) => new Point(x * scale, y * scale)))
                return;
            // Missing file: box outline, never a silent blank.
            var missPen = new Pen(brush, Math.Max(0.25, stroke.Width * scale));
            missPen.Freeze();
            foreach (var seg in ShapeGeometry.Segments(stroke))
                dc.DrawLine(missPen, new Point(seg.X1 * scale, seg.Y1 * scale),
                            new Point(seg.X2 * scale, seg.Y2 * scale));
            return;
        }
        if (stroke.Kind == ShapeKind.Subject)
        {
            if (SubjectIconImage.DrawQuad(dc, stroke,
                    (x, y) => new Point(x * scale, y * scale)))
                return;
            var prims = AnyInkServices.Resolve<ISubjectShapesService>()
                .Primitives(
                stroke.SubjectShapeId);
            var (sa, sr0, sg0, sb0) = ParseColor(
                stroke.FillColor ?? stroke.Color);
            var subjOutline = new Pen(brush,
                Math.Max(0.25, stroke.Width * scale))
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            subjOutline.Freeze();
            foreach (var (prim, pts) in
                     SubjectShapeGeometry.MapToPage(stroke, prims))
            {
                if (pts.Count < 2) continue;
                var (sr, sg, sb) = SubjectShapePolicy.ShadeRgb(
                    sr0, sg0, sb0, prim.Shade);
                var faceBrush = new SolidColorBrush(
                    Color.FromArgb(sa, sr, sg, sb));
                faceBrush.Freeze();
                if (prim.Closed && pts.Count >= 3)
                {
                    var geo = new StreamGeometry();
                    using (var ctx = geo.Open())
                    {
                        ctx.BeginFigure(new Point(
                            pts[0].X * scale, pts[0].Y * scale),
                            true, true);
                        ctx.PolyLineTo(pts.Skip(1).Select(q =>
                            new Point(q.X * scale, q.Y * scale))
                            .ToList(), true, false);
                    }
                    geo.Freeze();
                    dc.DrawGeometry(faceBrush,
                        stroke.NoStroke ? null : subjOutline, geo);
                }
                else
                {
                    var lp = new Pen(faceBrush, subjOutline.Thickness)
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round,
                        LineJoin = PenLineJoin.Round
                    };
                    lp.Freeze();
                    for (int i = 1; i < pts.Count; i++)
                        dc.DrawLine(lp,
                            new Point(pts[i - 1].X * scale,
                                      pts[i - 1].Y * scale),
                            new Point(pts[i].X * scale,
                                      pts[i].Y * scale));
                }
            }
            if (prims.Count == 0 && !stroke.NoStroke)
                foreach (var seg in ShapeGeometry.Segments(stroke))
                    dc.DrawLine(subjOutline,
                        new Point(seg.X1 * scale, seg.Y1 * scale),
                        new Point(seg.X2 * scale, seg.Y2 * scale));
            return;
        }
        if (stroke.Kind == ShapeKind.Stamp)
        {
            double box = ShapeGeometry.Bounds(stroke) is var bb
                ? Math.Max(bb.MaxX - bb.MinX, bb.MaxY - bb.MinY) : 20;
            var thick = new Pen(brush, Math.Max(1.5, box * 0.2) * scale)
            { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round,
              LineJoin = PenLineJoin.Round };
            thick.Freeze();
            foreach (var line in StampGeometry.MapToPage(stroke))
            {
                bool closed = line.Count >= 3 &&
                    Math.Abs(line[0].X - line[^1].X) < 0.01 &&
                    Math.Abs(line[0].Y - line[^1].Y) < 0.01;
                if (StampGeometry.IsFilled(stroke.Stamp) && closed)
                {
                    var geo = new StreamGeometry { FillRule = FillRule.Nonzero };
                    using (var ctx = geo.Open())
                    {
                        ctx.BeginFigure(new Point(line[0].X * scale, line[0].Y * scale), true, true);
                        ctx.PolyLineTo(line.Skip(1).Select(q =>
                            new Point(q.X * scale, q.Y * scale)).ToList(), true, false);
                    }
                    geo.Freeze();
                    dc.DrawGeometry(brush, null, geo);
                }
                else
                    for (int i = 1; i < line.Count; i++)
                        dc.DrawLine(thick,
                            new Point(line[i - 1].X * scale, line[i - 1].Y * scale),
                            new Point(line[i].X * scale, line[i].Y * scale));
            }
            return;
        }
        if (stroke.Kind == ShapeKind.Text)
        {
            DrawTextWpf(dc, stroke, brush, scale);
            return;
        }
        if (stroke.IsShape)
        {
            var shapePen = new Pen(brush, Math.Max(0.25, stroke.Width * scale))
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            shapePen.Freeze();
            Brush? fillBrush = null;
            if (stroke.FillColor != null &&
                AxesGridFillModule.IsFillable(stroke.Kind))
            {
                var (fa, fr, fg, fb) = ParseColor(stroke.FillColor);
                fillBrush = new SolidColorBrush(
                    Color.FromArgb(fa, fr, fg, fb));
                fillBrush.Freeze();
            }
            if (stroke.Kind is ShapeKind.Ellipse or ShapeKind.Circle)
            {
                var (cx, cy, rx, ry) = ShapeGeometry.EllipseParams(stroke);
                if (rx > 0 && ry > 0)
                    dc.DrawEllipse(fillBrush, stroke.NoStroke ? null : shapePen, new Point(cx * scale, cy * scale), rx * scale, ry * scale);
            }
            else
            {
                if (fillBrush != null)
                {
                    var poly = AxesGridFillModule.FillPolygon(stroke);
                    if (stroke.Kind == ShapeKind.FillRegion && stroke.NoStroke)
                        poly = AxesGridFillModule.ExpandPolygon(poly, Math.Max(2.0, stroke.Width));
                    if (poly.Count >= 3)
                    {
                        var geo = new StreamGeometry();
                        using (var ctx = geo.Open())
                        {
                            ctx.BeginFigure(new Point(poly[0].X * scale, poly[0].Y * scale), true, true);
                            ctx.PolyLineTo(poly.Skip(1).Select(q =>
                                new Point(q.X * scale, q.Y * scale)).ToList(), true, false);
                        }
                        geo.Freeze();
                        dc.DrawGeometry(fillBrush, null, geo);
                    }
                }
                if (!stroke.NoStroke)
                    foreach (var seg in ShapeGeometry.Segments(stroke))
                        dc.DrawLine(shapePen, new Point(seg.X1 * scale, seg.Y1 * scale),
                                    new Point(seg.X2 * scale, seg.Y2 * scale));
                if (!stroke.NoStroke && stroke.Kind == ShapeKind.Axes)
                {
                    var bb2 = ShapeGeometry.Bounds(stroke);
                    double size = Math.Clamp(13 * scale, 8, 60);
                    var typeface = new Typeface(new FontFamily("Segoe UI"),
                        FontStyles.Italic, FontWeights.Bold, FontStretches.Normal);
                    void Label(string text, double xPt, double yPt)
                    {
                        var ft = new FormattedText(text,
                            System.Globalization.CultureInfo.InvariantCulture,
                            FlowDirection.LeftToRight, typeface, size, brush, 1.0);
                        dc.DrawText(ft, new Point(xPt * scale - ft.Width / 2,
                                                  yPt * scale - ft.Height / 2));
                    }
                    Label("X", bb2.MaxX + 12, bb2.MaxY);
                    Label("Y", bb2.MinX, bb2.MinY - 12);
                    Label("O", bb2.MinX - 11, bb2.MaxY + 11);
                }
            }
            return;
        }

        var inkPoints = InkPointsFor(stroke, live);
        // Trial24: texture pen = grain marks only, NO solid
        // black filled ribbon underneath.
        if (InkGeometry.IsTextureProfile(stroke.Profile))
        {
            foreach (var m in InkGeometry.TextureMarks(
                         inkPoints, stroke.Width, stroke.Profile))
            {
                if (m.Length > 0)
                {
                    var pen = new Pen(brush,
                        Math.Max(0.5, m.R * 1.4 * scale))
                    { StartLineCap = PenLineCap.Round,
                      EndLineCap = PenLineCap.Round };
                    pen.Freeze();
                    double ca = Math.Cos(m.Angle), sa = Math.Sin(m.Angle);
                    dc.DrawLine(pen,
                        new Point((m.X - ca * m.Length / 2) * scale,
                                  (m.Y - sa * m.Length / 2) * scale),
                        new Point((m.X + ca * m.Length / 2) * scale,
                                  (m.Y + sa * m.Length / 2) * scale));
                }
                else
                    dc.DrawEllipse(brush, null,
                        new Point(m.X * scale, m.Y * scale),
                        m.R * scale, m.R * scale);
            }
            return;
        }
        if (inkPoints.Count == 1)
        {
            double radius = (stroke.PressureSensitive
                ? InkGeometry.HalfWidth(stroke.Width, inkPoints[0].P, stroke.Profile)
                : Math.Max(0.5, stroke.Width / 2)) * scale;
            dc.DrawEllipse(brush, null, Map(inkPoints[0]), radius, radius);
            return;
        }

        // Pressure ink as ONE filled vector ribbon (variable width,
        // tapered ends), Bézier edges (v0.7.3). Nonzero fill:
        // EvenOdd punched holes where the ribbon crossed itself.
        // One opaque fill, no edge pen: overlap stays one uniform
        // colour and live width equals committed width exactly.
        var outline = InkGeometry.RibbonOutline(
            inkPoints, stroke.Width, stroke.Profile,
            stroke.PressureSensitive);
        if (outline.Count < 3) return;
        dc.DrawGeometry(brush, null, SmoothRibbonGeometry(outline, scale));
    }

    internal static (byte A, byte R, byte G, byte B) ParseColor(string hex)
    {
        try
        {
            string h = hex.TrimStart('#');
            if (h.Length == 6) h = "FF" + h;
            return (Convert.ToByte(h[..2], 16), Convert.ToByte(h[2..4], 16),
                    Convert.ToByte(h[4..6], 16), Convert.ToByte(h[6..8], 16));
        }
        catch
        {
            return (255, 220, 38, 38);
        }
    }

    private static byte[] EncodePng(BitmapSource bitmap) =>
        RunOnSta(() =>
        {
            using var ms = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            encoder.Save(ms);
            return ms.ToArray();
        });

    /// <summary>WPF visuals/render targets/encoders are not safe
    /// on MTA thread-pool threads on every GPU driver/WIC codec.
    /// Run such work on a dedicated STA thread (already-STA
    /// callers, e.g. the backend worker, run inline).</summary>
    internal static T RunOnSta<T>(Func<T> work)
    {
        if (Thread.CurrentThread.GetApartmentState()
            == ApartmentState.STA)
            return work();
        T? result = default;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();
        if (error != null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo
                .Capture(error).Throw();
        return result!;
    }

    internal static void RunOnSta(Action work) =>
        RunOnSta<object?>(() => { work(); return null; });
}
