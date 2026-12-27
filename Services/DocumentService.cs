using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using PDFtoImage;
using SkiaSharp;
using AhsAnnotate.Foundation;

namespace AhsAnnotate.Services;

/// <summary>An opened document: a PDF or a single image page. Fully self-contained; no external software is ever required.</summary>
public sealed class OpenDocument
{
    public required string SourcePath { get; init; }
    public required string DisplayName { get; init; }
    public bool IsImage { get; init; }
    /// <summary>Imported .pptx: PdfBytes holds the slide PDF the
    /// PPTX section generated; SourcePath stays the .pptx so
    /// autosave identity follows the presentation file.</summary>
    public bool IsPptx { get; init; }
    public byte[]? PdfBytes { get; init; }
    public BitmapSource? ImageBitmap { get; init; }
    /// <summary>Original image file bytes (image documents), kept so a
    /// .ink project can embed the source exactly as it was.</summary>
    public byte[]? ImageBytes { get; init; }

    /// <summary>Page sizes in PDF points.</summary>
    public required IReadOnlyList<Size> PageSizes { get; init; }

    public int PageCount => PageSizes.Count;

    /// <summary>Original page sizes as plain tuples for the pure page-sequence logic.</summary>
    public IReadOnlyList<(double WidthPt, double HeightPt)> OriginalSizes =>
        PageSizes.Select(s => (s.Width, s.Height)).ToList();
}

public static class DocumentService
{
    public static readonly string[] PdfExtensions = { ".pdf", ".pptx" };
    public static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp" };
    public static bool IsSupported(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return PdfExtensions.Contains(ext) || ImageExtensions.Contains(ext);
    }

    public static OpenDocument OpenPdf(string sourcePath, byte[] pdfBytes, string displayName)
    {
        var sizes = Conversion.GetPageSizes(pdfBytes, password: null)
            .Select(s => new Size(Math.Max(1, s.Width), Math.Max(1, s.Height)))
            .ToList();
        if (sizes.Count == 0)
            throw new InvalidDataException("This PDF has no pages.");
        return new OpenDocument
        {
            SourcePath = sourcePath,
            DisplayName = displayName,
            PdfBytes = pdfBytes,
            PageSizes = sizes
        };
    }

    /// <summary>Blank landscape start (no PDF needed): a real
    /// one-page 16:9 PDF (960x540 pt = 1920x1080 ratio) generated
    /// in memory, so every existing path — tabs, add page, tools,
    /// autosave, .ink save, PDF/PNG export — works unchanged.
    /// SourcePath is a unique AppData path (autosave identity);
    /// the file itself need not exist.</summary>
    public static OpenDocument CreateBlankLandscape() =>
        CreateBlankLandscape(null);

    /// <summary>Blank landscape under a given synthetic path:
    /// crash/update recovery recreates the blank document with its
    /// journaled path so the autosave keyed by that path (ink + page
    /// sequence) is found again. Null mints a fresh unique path.</summary>
    public static OpenDocument CreateBlankLandscape(string? sourcePath)
    {
        using var pdf = new PdfSharpCore.Pdf.PdfDocument();
        pdf.Info.Title = "Blank page";
        pdf.Info.Creator = "AnyInk";
        var page = pdf.AddPage();
        page.Width = PdfSharpCore.Drawing.XUnit.FromPoint(960);
        page.Height = PdfSharpCore.Drawing.XUnit.FromPoint(540);
        using (var gfx = PdfSharpCore.Drawing.XGraphics.FromPdfPage(page))
            gfx.DrawRectangle(PdfSharpCore.Drawing.XBrushes.White,
                0, 0, 960, 540);
        using var ms = new MemoryStream();
        pdf.Save(ms, closeStream: false);
        sourcePath ??= Path.Combine(
            AnyInkServices.Resolve<IAppCacheService>()
                .AppDataDir,
            "blank-pages",
            "blank-" + Guid.NewGuid().ToString("N") + ".pdf");
        return OpenPdf(sourcePath, ms.ToArray(), "Blank page");
    }

    /// <summary>PPTX section entry: only ever called for a .pptx
    /// import. Conversion runs in the backend worker process
    /// (measured RAM-weak PC downscales slide images for
    /// crash safety, other PCs full quality); any worker
    /// problem falls back to the same
    /// self-contained converter in-process. The result is a slide
    /// PDF, so annotation/autosave/export work unchanged.</summary>
    public static OpenDocument OpenPptx(string path, string displayName)
    {
        // Crash-safety only (audit fix): measured RAM
        // weakness downscales slide images; quality path
        // IsWeak stays false for every PC.
        bool weak = AnyInkServices.Resolve<IGraphicsService>()
            .Profile.MeasuredWeak;
        // Converted-deck cache (pptx4 converter version in the
        // name): reopening the same PPTX used to reconvert every
        // slide (parse + font sync + shaping + raster) before the
        // first slide could show. Identity key
        // (path+size+mtime+profile) reconverts on any edit, and
        // the version bump orphans decks cached blank/white by
        // older converters.
        string? cachePath = null;
        try
        {
            var info = new FileInfo(path);
            cachePath = AnyInkServices
                .Resolve<IAppCacheService>()
                .PptxCachePath(info.FullName, info.Length,
                    info.LastWriteTimeUtc.Ticks, weak);
        }
        catch { cachePath = null; /* cache is best-effort */ }
        if (cachePath != null)
        {
            try
            {
                if (File.Exists(cachePath))
                {
                    byte[] cached = File.ReadAllBytes(cachePath);
                    if (cached.Length > 4 && cached[0] == (byte)'%' &&
                        cached[1] == (byte)'P' && cached[2] == (byte)'D' &&
                        cached[3] == (byte)'F')
                    {
                        var hit = OpenPdf(path, cached, displayName);
                        ErrorLog.AppendInfo(
                            $"PPTX cache hit: {hit.PageCount} slides " +
                            $"({Path.GetFileName(cachePath)})",
                            "DocumentService.OpenPptx");
                        return new OpenDocument
                        {
                            SourcePath = hit.SourcePath,
                            DisplayName = hit.DisplayName,
                            IsPptx = true,
                            PdfBytes = hit.PdfBytes,
                            PageSizes = hit.PageSizes
                        };
                    }
                }
            }
            catch (Exception ex)
            {
                // Corrupt/truncated cache: reconvert below and
                // overwrite it (cachePath stays set) instead of
                // failing the open or serving it forever.
                ErrorLog.Append(ex,
                    "DocumentService.OpenPptx cache read; reconverting");
            }
        }
        byte[] pdfBytes;
        bool cacheable;
        string diagDetail;
        var convertSw = System.Diagnostics.Stopwatch.StartNew();
        var converted = AnyInkServices
            .Resolve<IBackendWorkerService>()
            .TryConvertPptx(path, weak);
        if (converted != null)
        {
            var c = converted.Value;
            pdfBytes = c.PdfBytes;
            cacheable = c.Cacheable;
            diagDetail =
                $"worker {convertSw.ElapsedMilliseconds}ms: {c.Slides} slides, {c.Animations} animations, " +
                $"shapes {c.ShapesDrawn}/{c.ShapesTotal} drawn, " +
                $"{c.ShapesHidden} hidden, {c.ShapesFailed} failed, " +
                $"{c.BlankSlides} blank slides, " +
                $"{c.FailedSlides} failed slides, cacheable={c.Cacheable}";
            // Per-slide lines were logged by the worker itself.
            ErrorLog.AppendInfo("PPTX converted in " + diagDetail,
                                "DocumentService.OpenPptx");
        }
        else
        {
            var local = AnyInkServices
                .Resolve<IPptxConversionService>()
                .ConvertToPdf(path, weak);
            pdfBytes = local.PdfBytes;
            cacheable = local.Cacheable;
            diagDetail =
                $"in-process {convertSw.ElapsedMilliseconds}ms: {local.SlideCount} slides, " +
                $"{local.AnimationCount} animations, " +
                $"shapes {local.ShapesDrawn}/{local.ShapesTotal} drawn, " +
                $"{local.ShapesHidden} hidden, " +
                $"{local.ShapesFailed} failed, " +
                $"{local.BlankSlides} blank slides, " +
                $"{local.FailedSlides} failed slides, " +
                $"cacheable={local.Cacheable}";
            ErrorLog.AppendInfo(
                "PPTX converted in " + diagDetail + "\nper-slide:\n" +
                string.Join("\n", local.SlideSummaries),
                "DocumentService.OpenPptx");
        }
        AnyInkServices.Resolve<IDiagnosticsService>()
            .PptxConversion(diagDetail);
        var doc = OpenPdf(path, pdfBytes, displayName);
        if (cachePath != null && cacheable)
        {
            try
            {
                Directory.CreateDirectory(
                    Path.GetDirectoryName(cachePath)!);
                string tmp = cachePath + ".tmp";
                File.WriteAllBytes(tmp, pdfBytes);
                File.Move(tmp, cachePath, overwrite: true);
            }
            catch { /* cache write never blocks opening */ }
        }
        else if (cachePath != null)
        {
            // Blank/failed conversion: never cache it. The next
            // open reconverts instead of serving white forever.
            ErrorLog.AppendInfo(
                "PPTX conversion not cached (blank/failed): " +
                diagDetail, "DocumentService.OpenPptx");
        }
        return new OpenDocument
        {
            SourcePath = doc.SourcePath,
            DisplayName = doc.DisplayName,
            IsPptx = true,
            PdfBytes = doc.PdfBytes,
            PageSizes = doc.PageSizes
        };
    }

    public static OpenDocument OpenImage(string path) =>
        OpenImageBytes(path, File.ReadAllBytes(path), Path.GetFileName(path));

    /// <summary>Image document from embedded bytes (project file):
    /// SourcePath is the .ink path, DisplayName the original name.</summary>
    public static OpenDocument OpenImageBytes(string sourcePath, byte[] bytes,
                                              string displayName)
    {
        using var stream = new MemoryStream(bytes);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        frame.Freeze();
        // Treat image pixels as 96-DPI pixels: points = pixels * 72/96.
        var size = new Size(Math.Max(1, frame.PixelWidth * 72.0 / 96.0),
                            Math.Max(1, frame.PixelHeight * 72.0 / 96.0));
        return new OpenDocument
        {
            SourcePath = sourcePath,
            DisplayName = displayName,
            IsImage = true,
            ImageBitmap = frame,
            ImageBytes = bytes,
            PageSizes = new[] { size }
        };
    }

    /// <summary>
    /// Renders one page to a frozen BitmapSource at the given DPI.
    /// Safe to call from a background thread (PDFium calls are serialised
    /// inside PDFtoImage).
    /// </summary>
    // PDFium serialises internally, so a background render
    // (prefetch/thumbnail) already running blocks the page the
    // teacher just flipped to. Background renders therefore
    // wait while any urgent render is active or queued.
    private static int _urgentRenders;

    public static BitmapSource RenderPage(OpenDocument doc, int page,
                                          int dpi,
                                          bool background = false)
    {
        if (doc.IsImage)
            return doc.ImageBitmap!;
        if (background)
        {
            while (Volatile.Read(ref _urgentRenders) > 0)
                Thread.Sleep(10);
        }
        else Interlocked.Increment(ref _urgentRenders);
        try
        {
            using SKBitmap bitmap = Conversion.ToImage(
                doc.PdfBytes!, page, password: null,
                new RenderOptions(Dpi: Math.Clamp(dpi, 36, 600),
                    WithAnnotations: true, WithFormFill: true));
            return ToBitmapSource(bitmap);
        }
        finally
        {
            if (!background)
                Interlocked.Decrement(ref _urgentRenders);
        }
    }

    /// <summary>
    /// Renders one page of the live sequence: an original page from the
    /// source, or an added blank page as a solid fill of its detected
    /// slide colour. Safe on a background thread.
    /// </summary>
    public static BitmapSource RenderEntry(OpenDocument doc,
                                           Models.PageEntry entry,
                                           int dpi,
                                           bool background = false)
    {
        if (entry.OriginalIndex is int index)
            return RenderPage(doc,
                Math.Clamp(index, 0, doc.PageCount - 1), dpi,
                background);
        if (entry.IsImagePage)
        {
            var image = LoadPageImage(doc.SourcePath, entry);
            if (image != null)
            {
                // Thumbnail renders (low dpi) must not retain a full
                // 4K screenshot bitmap per page (audit H1).
                if (dpi <= 60 && image.PixelWidth > 320)
                {
                    double scale = 320.0 / image.PixelWidth;
                    var small = new System.Windows.Media.Imaging.TransformedBitmap(
                        image, new System.Windows.Media.ScaleTransform(scale, scale));
                    small.Freeze();
                    return small;
                }
                return image;
            }
            // Missing image file: fall through to the fill so the page
            // (and its ink) still shows instead of crashing.
        }
        return RenderBlankPage(entry, dpi);
    }

    /// <summary>Loads an added screenshot/image page PNG from the
    /// autosave page-images folder. Frozen, safe on any thread.</summary>
    public static BitmapSource? LoadPageImage(string sourcePath, Models.PageEntry entry)
    {
        string? path = AnyInkServices.Resolve<IAutosaveService>()
            .PageImagePath(sourcePath, entry);
        if (path == null || !File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(stream,
                BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            frame.Freeze();
            return frame;
        }
        catch (Exception ex)
        {
            // Page falls back to its fill colour; the screenshot
            // itself is missing/corrupt, which must be diagnosable.
            ErrorLog.Append(ex, "DocumentService.LoadPageImage");
            return null;
        }
    }

    /// <summary>Solid-fill bitmap for an added blank page at the given DPI.</summary>
    public static BitmapSource RenderBlankPage(Models.PageEntry entry, int dpi)
    {
        double pxPerPt = Math.Clamp(dpi, 36, 600) / 72.0;
        int widthPx = Math.Max(1, (int)Math.Round(entry.WidthPt * pxPerPt));
        int heightPx = Math.Max(1, (int)Math.Round(entry.HeightPt * pxPerPt));
        // Solid colour: cap at ~1600px wide, stretched to the page.
        // A 420-DPI blank was a 65 MiB bitmap of one colour.
        if (widthPx > 1600)
        {
            heightPx = Math.Max(1, heightPx * 1600 / widthPx);
            widthPx = 1600;
        }
        var (_, r, g, b) = Models.ColorMath.SplitHex(entry.FillColor);
        var bitmap = new WriteableBitmap(widthPx, heightPx, 96, 96,
            System.Windows.Media.PixelFormats.Bgra32, null);
        // One scanline buffer copied into every row: the old full-frame
        // byte[] was a second, duplicated solid-colour bitmap on the LOH
        // (several MiB) allocated on every added-page render.
        var row = new byte[widthPx * 4];
        for (int i = 0; i < row.Length; i += 4)
        {
            row[i] = b;
            row[i + 1] = g;
            row[i + 2] = r;
            row[i + 3] = 255;
        }
        bitmap.Lock();
        try
        {
            int stride = bitmap.BackBufferStride;
            IntPtr buffer = bitmap.BackBuffer;
            for (int y = 0; y < heightPx; y++)
                System.Runtime.InteropServices.Marshal.Copy(
                    row, 0, IntPtr.Add(buffer, y * stride), row.Length);
            if (entry.MathGrid)
            {
                // Math grid background baked into the page bitmap:
                // canvas, thumbnail and PNG export all show it,
                // shapes/ink draw over it. Not ink, never erased.
                double sx = widthPx / Math.Max(1, entry.WidthPt);
                double sy = heightPx / Math.Max(1, entry.HeightPt);
                {
                    void Plot(int x, int y, byte pr, byte pg, byte pb)
                    {
                        if (x < 0 || y < 0 || x >= widthPx || y >= heightPx) return;
                        IntPtr px = IntPtr.Add(buffer, y * stride + x * 4);
                        System.Runtime.InteropServices.Marshal.WriteByte(px, 0, pb);
                        System.Runtime.InteropServices.Marshal.WriteByte(px, 1, pg);
                        System.Runtime.InteropServices.Marshal.WriteByte(px, 2, pr);
                        System.Runtime.InteropServices.Marshal.WriteByte(px, 3, 255);
                    }
                    foreach (var line in Models.AxesGridFillModule.GridLines(
                                 entry.WidthPt, entry.HeightPt, entry.MathGridAxes))
                    {
                        var (gr, gg, gb) = Models.AxesGridFillModule
                            .GridColour(entry.FillColor, line.Kind);
                        int thick = Math.Max(1, (int)Math.Round(
                            Models.AxesGridFillModule
                                .GridLineWidthPt(line.Kind) * sx));
                        if (Math.Abs(line.X1 - line.X2) < 0.01)
                        {
                            int x = (int)Math.Round(line.X1 * sx);
                            for (int y = 0; y < heightPx; y++)
                                for (int t = 0; t < thick; t++)
                                    Plot(x + t, y, gr, gg, gb);
                        }
                        else
                        {
                            int y = (int)Math.Round(line.Y1 * sy);
                            for (int x = 0; x < widthPx; x++)
                                for (int t = 0; t < thick; t++)
                                    Plot(x, y + t, gr, gg, gb);
                        }
                    }
                }
            }
            bitmap.AddDirtyRect(new Int32Rect(0, 0, widthPx, heightPx));
        }
        finally { bitmap.Unlock(); }
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>
    /// Exact background colour of a rendered page bitmap: the most
    /// common exact edge pixel colour, so an added blank page matches
    /// the slide background hex-for-hex, no visible difference.
    /// </summary>
    public static string SampleBackgroundColor(BitmapSource? bitmap)
    {
        if (bitmap == null) return "#FFFFFFFF";
        try
        {
            BitmapSource bgra = bitmap.Format == System.Windows.Media.PixelFormats.Bgra32
                ? bitmap
                : new FormatConvertedBitmap(bitmap,
                    System.Windows.Media.PixelFormats.Bgra32, null, 0);
            // Border strips only (audit: full-frame copy per add-page).
            int w = bgra.PixelWidth, h = bgra.PixelHeight;
            var counts = new Dictionary<int, int>();
            void CountStrip(int x, int y, int sw, int sh)
            {
                if (sw <= 0 || sh <= 0) return;
                var px = new byte[sw * sh * 4];
                bgra.CopyPixels(new Int32Rect(x, y, sw, sh), px, sw * 4, 0);
                for (int i = 0; i + 3 < px.Length; i += 4)
                {
                    int key = (px[i + 3] << 24) | (px[i + 2] << 16) |
                              (px[i + 1] << 8) | px[i];
                    counts[key] = counts.TryGetValue(key, out int n) ? n + 1 : 1;
                }
            }
            int strip = Math.Max(1, Math.Min(4, h / 2));
            CountStrip(0, 0, w, strip);
            CountStrip(0, h - strip, w, strip);
            CountStrip(0, 0, strip, h);
            CountStrip(w - strip, 0, strip, h);
            if (counts.Count == 0) return "#FFFFFFFF";
            int best = counts.MaxBy(kv => kv.Value).Key;
            return $"#{(best >> 24) & 255:X2}{(best >> 16) & 255:X2}" +
                   $"{(best >> 8) & 255:X2}{best & 255:X2}";
        }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "DocumentService.SampleBackgroundColor");
            return "#FFFFFFFF";
        }
    }

    public static BitmapSource ToBitmapSource(SKBitmap bitmap)
    {
        // Direct pixel copy. The old PNG encode+decode round-trip cost
        // more than the PDFium render itself on large pages and was the
        // main reason opening a file felt slow.
        SKBitmap source = bitmap;
        bool disposeSource = false;
        if (bitmap.ColorType != SKColorType.Bgra8888)
        {
            source = new SKBitmap(new SKImageInfo(bitmap.Width, bitmap.Height,
                SKColorType.Bgra8888, SKAlphaType.Premul));
            using var canvas = new SKCanvas(source);
            canvas.DrawBitmap(bitmap, 0, 0);
            disposeSource = true;
        }
        try
        {
            var image = new WriteableBitmap(source.Width, source.Height,
                96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
            image.WritePixels(new Int32Rect(0, 0, source.Width, source.Height),
                source.Bytes, source.RowBytes, 0);
            image.Freeze();
            return image;
        }
        finally
        {
            if (disposeSource) source.Dispose();
        }
    }
}
