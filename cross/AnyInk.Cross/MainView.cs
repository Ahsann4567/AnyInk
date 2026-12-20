using AhsAnnotate.Models;
using AhsAnnotate.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using PDFtoImage;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using SkiaSharp;

namespace AnyInk.Cross;

/// <summary>
/// Cross-platform AnyInk (Linux + Android), based on Windows
/// v0.7.17 core: blank landscape page, PDF open/render, pen /
/// highlighter / eraser, palm multi-touch, colour wheel,
/// thickness 1.5/2.0/2.5, .ink save/open (same format as
/// Windows), annotated PDF/PNG export, fullscreen.
/// </summary>
public sealed class MainView : UserControl
{
    private readonly InkCanvas _canvas = new();
    private readonly TextBlock _status = new() { Text = "AnyInk — blank page" };
    private readonly List<PageEntry> _pages = new();
    private readonly List<Stroke> _strokes = new();
    private readonly Stack<List<Stroke>> _undo = new();
    private byte[]? _pdfBytes;
    private string _docName = "Blank page";
    private int _pageIndex;
    private string _color = "#FFDC2626";
    private double _thickness = 2.0;
    private ToolKind _tool = ToolKind.Pen;
    private readonly Dictionary<string, Button> _toolButtons = new();

    public MainView()
    {
        _pages.Add(PageEntry.Blank(960, 540, "#FFFFFFFF"));
        _canvas.Strokes = _strokes;
        _canvas.InkChanged += () =>
        {
            _undo.Push(_strokes.Take(Math.Max(0, _strokes.Count - 1)).ToList());
            _status.Text = $"{_docName} — page {_pageIndex + 1}/{_pages.Count}";
        };

        var toolbar = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            Background = new SolidColorBrush(Color.Parse("#FF1E2430")),
        };
        void Add(Control c) { c.Margin = new Thickness(3); toolbar.Children.Add(c); }

        Add(MakeButton("New blank", () => NewBlank()));
        Add(MakeButton("Open PDF/.ink", async () => await OpenAsync()));
        Add(MakeButton("◀", () => Goto(_pageIndex - 1)));
        Add(MakeButton("▶", () => Goto(_pageIndex + 1)));
        Add(MakeButton("+ Page", () =>
        {
            var cur = _pages[_pageIndex];
            _pages.Insert(_pageIndex + 1,
                PageEntry.Blank(cur.WidthPt, cur.HeightPt, "#FFFFFFFF"));
            Goto(_pageIndex + 1);
        }));
        foreach (var (label, tool) in new[]
        {
            ("✋ Pointer", ToolKind.Pointer), ("🖊 Pen", ToolKind.Pen),
            ("🖍 Highlighter", ToolKind.Highlighter),
            ("🧽 Eraser", ToolKind.Eraser),
        })
        {
            var b = MakeButton(label, () => SetTool(tool));
            _toolButtons[label] = b; Add(b);
        }
        foreach (double t in new[] { 1.5, 2.0, 2.5 })
        {
            double captured = t;
            Add(MakeButton(t.ToString("0.0"), () =>
            { _thickness = captured; SyncCanvas(); }));
        }
        foreach (string hex in new[]
            { "#FFFFFFFF", "#FFFFFF00", "#FF00C853", "#FFFF80AB", "#FF2979FF",
              "#FF000000", "#FFDC2626" })
        {
            string captured = hex;
            var b = new Button
            {
                Width = 34, Height = 34,
                Background = new SolidColorBrush(InkCanvas.Parse(hex)),
                CornerRadius = new CornerRadius(17),
            };
            b.Click += (_, _) => { _color = captured; SyncCanvas(); };
            Add(b);
        }
        var wheel = new ColorWheelControl();
        wheel.ColorPicked += hex => { _color = hex; SyncCanvas(); };
        var wheelBtn = MakeButton("🎨 Wheel", () =>
        {
            wheel.SelectedHex = _color;
            var fly = new Flyout { Content = wheel };
            fly.ShowAt(_canvas);
        });
        Add(wheelBtn);
        Add(MakeButton("↩ Undo", Undo));
        Add(MakeButton("Save .ink", async () => await SaveInkAsync()));
        Add(MakeButton("Export PDF", async () => await ExportPdfAsync()));
        Add(MakeButton("Export PNG", async () => await ExportPngAsync()));
        Add(MakeButton("⛶ Fullscreen", ToggleFullscreen));

        var dock = new DockPanel();
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(_status, Dock.Bottom);
        dock.Children.Add(toolbar);
        dock.Children.Add(_status);
        dock.Children.Add(_canvas);
        Content = dock;
        SetTool(ToolKind.Pen);
        ShowPage();
    }

    private Button MakeButton(string label, Action action)
    {
        var b = new Button
        {
            Content = label, MinHeight = 40, MinWidth = 44,
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.Parse("#FF2E3A4E")),
        };
        b.Click += (_, _) => action();
        return b;
    }

    private void SetTool(ToolKind tool)
    {
        _tool = tool; SyncCanvas();
        foreach (var (label, b) in _toolButtons)
            b.Background = new SolidColorBrush(Color.Parse(
                label.Contains(tool.ToString()) ? "#FF6D28D9" : "#FF2E3A4E"));
    }
    private void SyncCanvas()
    {
        _canvas.Tool = _tool;
        _canvas.ColorHex = _color;
        _canvas.Thickness = _thickness;
    }
    private void Undo()
    {
        if (_undo.Count == 0) return;
        var prev = _undo.Pop();
        _strokes.Clear(); _strokes.AddRange(prev);
        _canvas.InvalidateVisual();
    }
    private void NewBlank()
    {
        _pdfBytes = null; _docName = "Blank page";
        _pages.Clear(); _strokes.Clear(); _undo.Clear();
        _pages.Add(PageEntry.Blank(960, 540, "#FFFFFFFF"));
        _pageIndex = 0; ShowPage();
    }
    private void Goto(int index)
    {
        _pageIndex = Math.Clamp(index, 0, _pages.Count - 1);
        ShowPage();
    }

    private void ShowPage()
    {
        var page = _pages[_pageIndex];
        _canvas.PageWidthPt = page.WidthPt;
        _canvas.PageHeightPt = page.HeightPt;
        _canvas.PageId = page.Id;
        _canvas.FillColor = page.FillColor ?? "#FFFFFFFF";
        _canvas.PageBitmap = null;
        if (_pdfBytes != null && page.OriginalIndex is int idx)
        {
            try
            {
                using var bmp = Conversion.ToImage(_pdfBytes, idx, password: null,
                    new PDFtoImage.RenderOptions(Dpi: 180, WithAnnotations: true));
                using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
                _canvas.PageBitmap = new Bitmap(data.AsStream());
            }
            catch (Exception ex) { _status.Text = "PDF render: " + ex.Message; }
        }
        _status.Text = $"{_docName} — page {_pageIndex + 1}/{_pages.Count}";
        SyncCanvas();
        _canvas.InvalidateVisual();
    }

    private TopLevel? Top => TopLevel.GetTopLevel(this);

    private async Task OpenAsync()
    {
        if (Top == null) return;
        var files = await Top.StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("PDF / AnyInk project")
                    { Patterns = new[] { "*.pdf", "*.ink" } },
                },
            });
        if (files.Count == 0) return;
        await using var stream = await files[0].OpenReadAsync();
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        byte[] bytes = ms.ToArray();
        string name = files[0].Name;
        try
        {
            if (name.EndsWith(".ink", StringComparison.OrdinalIgnoreCase))
            {
                string tmp = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".ink");
                await File.WriteAllBytesAsync(tmp, bytes);
                var data = ProjectFile.Load(tmp, (m, doc) =>
                    m.SourceKind == "pdf" && doc.Length > 0
                        ? Conversion.GetPageSizes(doc, password: null)
                            .Select(s => ((double)s.Width, (double)s.Height)).ToList()
                        : new List<(double, double)>());
                _pdfBytes = data.DocumentBytes.Length > 0 &&
                    data.Manifest.SourceKind == "pdf" ? data.DocumentBytes : null;
                _pages.Clear(); _pages.AddRange(data.Pages);
                _strokes.Clear(); _strokes.AddRange(data.Strokes);
                _docName = data.Manifest.DisplayName;
                _pageIndex = Math.Clamp(data.Manifest.CurrentPage, 0, _pages.Count - 1);
            }
            else
            {
                _pdfBytes = bytes; _docName = name;
                var sizes = Conversion.GetPageSizes(bytes, password: null);
                _pages.Clear(); _strokes.Clear();
                for (int i = 0; i < sizes.Count; i++)
                    _pages.Add(PageEntry.Original(i, sizes[i].Width, sizes[i].Height));
                _pageIndex = 0;
            }
            _undo.Clear();
            ShowPage();
        }
        catch (Exception ex) { _status.Text = "Open failed: " + ex.Message; }
    }

    private async Task SaveInkAsync()
    {
        if (Top == null) return;
        var file = await Top.StorageProvider.SaveFilePickerAsync(
            new FilePickerSaveOptions
            {
                SuggestedFileName = Path.GetFileNameWithoutExtension(_docName) + ".ink",
                DefaultExtension = "ink",
            });
        if (file == null) return;
        string tmp = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".ink");
        ProjectFile.Save(tmp, new ProjectData
        {
            Manifest = new ProjectManifest
            {
                DisplayName = _docName,
                SourceName = _docName,
                SourceKind = _pdfBytes != null ? "pdf" : "image",
                CurrentPage = _pageIndex,
                AppVersion = "0.7.17-cross",
                CreatedUtc = DateTime.UtcNow.ToString("o"),
            },
            DocumentBytes = _pdfBytes ?? Array.Empty<byte>(),
            Pages = _pages,
            Strokes = _strokes,
        });
        await using var outStream = await file.OpenWriteAsync();
        await outStream.WriteAsync(await File.ReadAllBytesAsync(tmp));
        _status.Text = "Saved .ink — open it on Windows/Android/Linux";
    }

    private byte[] RenderPagePng(PageEntry page, int dpi = 180)
    {
        int w = Math.Max(1, (int)(page.WidthPt * dpi / 72));
        int h = Math.Max(1, (int)(page.HeightPt * dpi / 72));
        using var surface = SKSurface.Create(new SKImageInfo(w, h));
        var c = surface.Canvas;
        c.Clear(SKColors.White);
        if (_pdfBytes != null && page.OriginalIndex is int idx)
        {
            using var bmp = Conversion.ToImage(_pdfBytes, idx, password: null,
                new PDFtoImage.RenderOptions(Dpi: dpi, WithAnnotations: true));
            c.DrawBitmap(bmp, 0, 0);
        }
        else if (page.FillColor != null &&
                 SKColor.TryParse(page.FillColor, out var fill))
            c.Clear(fill);
        float scale = dpi / 72f;
        foreach (var s in _strokes.Where(st => st.PageId == page.Id))
        {
            if (s.Points.Count == 0) continue;
            SKColor.TryParse(s.Color, out var col);
            using var paint = new SKPaint
            {
                Color = col.WithAlpha((byte)(255 * s.EffectiveOpacity)),
                StrokeWidth = (float)s.Width * scale,
                IsStroke = true, IsAntialias = true,
                StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round,
            };
            using var path = new SKPath();
            path.MoveTo((float)s.Points[0].X * scale, (float)s.Points[0].Y * scale);
            foreach (var pt in s.Points.Skip(1))
                path.LineTo((float)pt.X * scale, (float)pt.Y * scale);
            if (s.Points.Count == 1)
                c.DrawCircle(path.Bounds.MidX, path.Bounds.MidY,
                             paint.StrokeWidth / 2, paint);
            else c.DrawPath(path, paint);
        }
        using var img = surface.Snapshot();
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private async Task ExportPngAsync()
    {
        if (Top == null) return;
        var file = await Top.StorageProvider.SaveFilePickerAsync(
            new FilePickerSaveOptions
            { SuggestedFileName = "anyink-page.png", DefaultExtension = "png" });
        if (file == null) return;
        await using var s = await file.OpenWriteAsync();
        await s.WriteAsync(RenderPagePng(_pages[_pageIndex]));
        _status.Text = "Exported PNG";
    }

    private async Task ExportPdfAsync()
    {
        if (Top == null) return;
        var file = await Top.StorageProvider.SaveFilePickerAsync(
            new FilePickerSaveOptions
            {
                SuggestedFileName =
                    Path.GetFileNameWithoutExtension(_docName) + "-annotated.pdf",
                DefaultExtension = "pdf",
            });
        if (file == null) return;
        using var doc = new PdfDocument();
        foreach (var page in _pages)
        {
            var pdfPage = doc.AddPage();
            pdfPage.Width = page.WidthPt;
            pdfPage.Height = page.HeightPt;
            using var gfx = XGraphics.FromPdfPage(pdfPage);
            using var imgStream = new MemoryStream(RenderPagePng(page));
            using var img = XImage.FromStream(() => new MemoryStream(imgStream.ToArray()));
            gfx.DrawImage(img, 0, 0, page.WidthPt, page.HeightPt);
        }
        using var ms = new MemoryStream();
        doc.Save(ms, false);
        await using var s = await file.OpenWriteAsync();
        await s.WriteAsync(ms.ToArray());
        _status.Text = "Exported annotated PDF";
    }

    private void ToggleFullscreen()
    {
        if (Top is Window w)
            w.WindowState = w.WindowState == WindowState.FullScreen
                ? WindowState.Normal : WindowState.FullScreen;
    }
}
