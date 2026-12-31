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
    private string _color = "#FF00C853";
    private double _thickness = 2.0; // middle of front three 1/2/3
    private ToolKind _tool = ToolKind.Pen;
    

    private readonly Dictionary<ToolKind, Border> _toolChips = new();
    private readonly TextBlock _pageLabel = new();
    private readonly TextBlock _zoomLabel = new();
    private readonly TextBlock _clock = new();
    private readonly Dictionary<string, Border> _colorChips = new();
    private readonly Dictionary<double, Border> _thickChips = new();
    private readonly Stack<List<Stroke>> _redo = new();
    private Border? _lockChip;
    private Border? _toolbar;
    private bool _fitPage;

    public MainView()
    {
        _pages.Add(PageEntry.Blank(1280, 720, PageSequence.DefaultBlankFillColor));
        _canvas.Strokes = _strokes;
        _canvas.InkChanged += () =>
        {
            _undo.Push(_strokes.Take(Math.Max(0, _strokes.Count - 1)).ToList());
            SyncStatus();
        };

        var root = new Grid();
        root.Children.Add(_canvas);
        _canvas.ViewChanged += SyncZoom;

        // Clock top-right, thin plain digits only (Windows look).
        _clock.Foreground = Solid("#FF475569"); _clock.FontSize = 17;
        _clock.HorizontalAlignment = HorizontalAlignment.Right;
        _clock.VerticalAlignment = VerticalAlignment.Top;
        _clock.Margin = new Thickness(0, 10, 18, 0);
        void Tick() => _clock.Text = DateTime.Now.ToString("h:mm:ss tt");
        Tick();
        var timer = new Avalonia.Threading.DispatcherTimer
            { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Tick(); timer.Start();
        root.Children.Add(_clock);

        // Long bottom-centre glass toolbar, flush, as Windows screenshot.
        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 2,
            Margin = new Thickness(8, 5, 8, 5),
        };
        void Sep() => bar.Children.Add(new Border
        {
            Width = 1, Margin = new Thickness(5, 9, 5, 9),
            Background = Solid("#FFCFD4DC"),
        });
        Button ToolBtn(string icon, ToolKind tool, string tip, Action<Button>? again = null)
        {
            var chip = new Border { CornerRadius = new CornerRadius(13), Padding = new Thickness(1.5) };
            var btn = Chip(new ToolIcon(icon), tip);
            btn.Click += (_, _) =>
            {
                if (_tool == tool && again != null) again(btn);
                else SetTool(tool);
            };
            chip.Child = btn; _toolChips[tool] = chip; bar.Children.Add(chip);
            return btn;
        }
        Button PlainBtn(string icon, string tip, Action act)
        {
            var btn = Chip(new ToolIcon(icon), tip);
            btn.Click += (_, _) => act();
            bar.Children.Add(btn); return btn;
        }
        TextBlock Label(string text, double size = 14)
        {
            var t = new TextBlock { Text = text, Foreground = Solid("#FF111318"),
                FontSize = size, FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center };
            return t;
        }
        Button TextBtn(string text, string tip, Action act, double w = 40)
        {
            var btn = new Button { Content = Label(text), Width = w, Height = 46,
                Background = Brushes.White, CornerRadius = new CornerRadius(11),
                BorderBrush = Solid("#FFCFD4DC"), BorderThickness = new Thickness(1),
                Padding = new Thickness(2) };
            ToolTip.SetTip(btn, tip);
            btn.Click += (_, _) => act();
            bar.Children.Add(btn); return btn;
        }

        var grip = Chip(new ToolIcon("grip"), "File menu");
        grip.Width = 26;
        grip.Click += (_, _) => ShowFileMenu(grip);
        bar.Children.Add(grip);
        ToolBtn("pointer", ToolKind.Pointer, "Pointer (drag to pan)");
        ToolBtn("pen", ToolKind.Pen, "Pen (tap again for options)", b => ShowToolOptions(b));
        ToolBtn("highlighter", ToolKind.Highlighter, "Highlighter / Laser (tap again)", b => ShowToolOptions(b));
        ToolBtn("eraser", ToolKind.Eraser, "Eraser");
        ToolBtn("shapes", ToolKind.Shapes, "Shapes (tap again to choose)", b => ShowShapeOptions(b));
        var geoBtn = Chip(new ToolIcon("geometry"), "Geometry box");
        geoBtn.Click += (_, _) => ShowGeometryOptions(geoBtn);
        bar.Children.Add(geoBtn);
        var screenBtn = Chip(new ToolIcon("screen"), "Screen annotate");
        screenBtn.Click += (_, _) => ShowScreenOptions(screenBtn);
        bar.Children.Add(screenBtn);
        ToolBtn("lasso", ToolKind.Lasso, "Lasso select (loop strokes, then drag to move)");
        Sep();
        foreach (string hex in new[]
            { "#FFFFFFFF", "#FFFFFF00", "#FF00C853", "#FFFF4081", "#FF2979FF" })
        {
            string captured = hex;
            var dot = new Border
            {
                Width = 30, Height = 30, CornerRadius = new CornerRadius(15),
                Background = new SolidColorBrush(InkCanvas.Parse(hex)),
                BorderBrush = Solid("#FFCFD4DC"), BorderThickness = new Thickness(1.5),
            };
            var chip = new Border { CornerRadius = new CornerRadius(4),
                Padding = new Thickness(3), Child = dot,
                VerticalAlignment = VerticalAlignment.Center };
            var btn = new Button { Content = chip, Width = 42, Height = 46,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Padding = new Thickness(1) };
            ToolTip.SetTip(btn, "Colour (tap again for wheel)");
            btn.Click += (_, _) =>
            {
                if (_color == captured) ShowToolOptions(btn);
                else { _color = captured; SyncCanvas(); }
            };
            _colorChips[hex] = chip;
            bar.Children.Add(btn);
        }
        Sep();
        foreach (double t in new[] { 1.0, 2.0, 3.0 })
        {
            double captured = t;
            double d = t == 1.0 ? 9 : t == 2.0 ? 15 : 25;
            var dot = new Border { Width = d, Height = d,
                CornerRadius = new CornerRadius(d / 2), Background = Solid("#FF4F5663"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center };
            var chip = new Border { Width = 42, Height = 42,
                CornerRadius = new CornerRadius(11), Child = dot,
                Background = Brushes.White,
                BorderBrush = Solid("#FFCFD4DC"), BorderThickness = new Thickness(1) };
            var btn = new Button { Content = chip, Width = 46, Height = 46,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Padding = new Thickness(1) };
            ToolTip.SetTip(btn, $"Thickness {t:0.0}");
            btn.Click += (_, _) => { _thickness = captured; SyncCanvas(); };
            _thickChips[t] = chip;
            bar.Children.Add(btn);
        }
        Sep();
        PlainBtn("undo", "Undo", Undo);
        PlainBtn("redo", "Redo", Redo);
        Sep();
        var fitBtn = new Button { Content = Label("Fit"), Width = 48, Height = 46,
            Background = Solid("#FFE8F0FE"), CornerRadius = new CornerRadius(11),
            BorderBrush = Solid("#FF1A56DB"), BorderThickness = new Thickness(1.5),
            Padding = new Thickness(2) };
        ToolTip.SetTip(fitBtn, "Fit Width / Fit Page");
        fitBtn.Click += (_, _) =>
        {
            _fitPage = !_fitPage;
            if (_fitPage) _canvas.FitPage(); else _canvas.ResetView();
            SyncZoom();
        };
        bar.Children.Add(fitBtn);
        TextBtn("−", "Zoom out", () => ZoomBy(0.85), 36);
        _zoomLabel.Foreground = Solid("#FF1A56DB"); _zoomLabel.FontSize = 14;
        _zoomLabel.FontWeight = FontWeight.SemiBold;
        _zoomLabel.VerticalAlignment = VerticalAlignment.Center;
        _zoomLabel.Width = 52; _zoomLabel.TextAlignment = TextAlignment.Center;
        bar.Children.Add(_zoomLabel);
        TextBtn("+", "Zoom in", () => ZoomBy(1.18), 36);
        Sep();
        PlainBtn("first", "First page", () => Goto(0));
        PlainBtn("last", "Last page", () => Goto(_pages.Count - 1));
        Sep();
        PlainBtn("prev", "Previous page", () => Goto(_pageIndex - 1));
        _pageLabel.Foreground = Solid("#FF111318"); _pageLabel.FontSize = 14;
        _pageLabel.FontWeight = FontWeight.SemiBold;
        _pageLabel.VerticalAlignment = VerticalAlignment.Center;
        _pageLabel.Width = 48; _pageLabel.TextAlignment = TextAlignment.Center;
        bar.Children.Add(_pageLabel);
        PlainBtn("next", "Next page", () => Goto(_pageIndex + 1));
        TextBtn("+", "Add page", () =>
        {
            var cur = _pages[_pageIndex];
            _pages.Insert(_pageIndex + 1,
                PageEntry.Blank(cur.WidthPt, cur.HeightPt,
                    cur.IsBlank
                        ? cur.FillColor
                          ?? PageSequence.DefaultBlankFillColor
                        : PageSequence.DefaultBlankFillColor));
            Goto(_pageIndex + 1);
        }, 38);
        Sep();
        _lockChip = new Border { CornerRadius = new CornerRadius(13),
            Padding = new Thickness(1.5) };
        var lockBtn = Chip(new ToolIcon("lock"), "Movement lock: Free / Vertical / Locked");
        lockBtn.Click += (_, _) =>
        {
            _canvas.LockMode = (_canvas.LockMode + 1) % 3;
            _lockChip.Background = _canvas.LockMode == 0
                ? (IBrush)Brushes.Transparent : Solid("#FFE8F0FE");
            _status.Text = _canvas.LockMode switch
            { 1 => "Vertical only", 2 => "Locked", _ => "Free movement" };
        };
        _lockChip.Child = lockBtn;
        bar.Children.Add(_lockChip);
        var fsChip = new Border { CornerRadius = new CornerRadius(13),
            Padding = new Thickness(1.5), Background = Brushes.Transparent,
            BorderBrush = Solid("#FFCFD4DC"), BorderThickness = new Thickness(1.5) };
        var fsBtn = Chip(new ToolIcon("fullscreen"), "Fullscreen (F11)");
        fsBtn.Click += (_, _) => ToggleFullscreen();
        fsChip.Child = fsBtn;
        bar.Children.Add(fsChip);

        _toolbar = new Border
        {
            Child = bar, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = Glass(), CornerRadius = new CornerRadius(18, 18, 0, 0),
            BorderBrush = Solid("#FFCFD4DC"), BorderThickness = new Thickness(1, 1, 1, 0),
        };
        root.Children.Add(_toolbar);
        Content = root;

        SizeChanged += (_, e) =>
        {
            double scale = Math.Clamp(e.NewSize.Width / 1500.0, 0.5, 1.0);
            _toolbar.RenderTransform = new ScaleTransform(scale, scale);
            _toolbar.RenderTransformOrigin = new RelativePoint(0.5, 1, RelativeUnit.Relative);
            SyncZoom();
        };
        SetTool(ToolKind.Pen);
        ShowPage();
    }

    private static SolidColorBrush Solid(string hex) =>
        new(Color.Parse(hex));
    private static LinearGradientBrush Glass() => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse("#FFFFFFFF"), 0),
            new GradientStop(Color.Parse("#FFFFFFFF"), 1),
        },
    };

    private Button Chip(Control content, string tip)
    {
        var b = new Button
        {
            Content = content, Width = 46, Height = 46,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(4),
        };
        ToolTip.SetTip(b, tip);
        return b;
    }

    private void ShowFileMenu(Control anchor)
    {
        var panel = new StackPanel { Spacing = 4, Margin = new Thickness(6) };
        void Item(string label, Action act)
        {
            var b = new Button
            {
                Content = label, MinHeight = 44, MinWidth = 210,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                FontSize = 15,
            };
            b.Click += (_, _) => act();
            panel.Children.Add(b);
        }
        Item("📄  New blank page", NewBlank);
        Item("📂  Open PDF / .ink…", async () => await OpenAsync());
        Item("💾  Save .ink…", async () => await SaveInkAsync());
        Item("⬇  Export PDF…", async () => await ExportPdfAsync());
        Item("🖼  Export PNG…", async () => await ExportPngAsync());
        new Flyout { Content = panel }.ShowAt(anchor);
    }

    private void ShowToolOptions(Control anchor)
    {
        var panel = new StackPanel { Spacing = 10, Margin = new Thickness(8) };
        // Front colours
        var colors = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (string hex in new[]
            { "#FFFFFFFF", "#FFFFFF00", "#FF00C853", "#FFFF80AB", "#FF2979FF",
              "#FF000000", "#FFDC2626" })
        {
            string captured = hex;
            var dot = new Border
            {
                Width = 40, Height = 40, CornerRadius = new CornerRadius(20),
                Background = new SolidColorBrush(InkCanvas.Parse(hex)),
                BorderBrush = Solid("#94A3B8"), BorderThickness = new Thickness(1.5),
            };
            var b = new Button
            {
                Content = dot, Background = Brushes.Transparent,
                BorderThickness = new Thickness(0), Padding = new Thickness(2),
            };
            b.Click += (_, _) => { _color = captured; SyncCanvas(); };
            colors.Children.Add(b);
        }
        panel.Children.Add(colors);
        // Thickness front three 1 / 2 / 3 (default middle 2)
        var thick = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (double t in new[] { 1.0, 2.0, 3.0 })
        {
            double captured = t;
            var b = new Button
            {
                Content = t.ToString("0.0"), MinWidth = 64, MinHeight = 44,
                FontSize = 16,
                Background = Solid(Math.Abs(_thickness - t) < 0.01
                    ? "#FFE8F0FE" : "#FFFFFFFF"),
                Foreground = Solid("#FF111318"), CornerRadius = new CornerRadius(12),
            };
            b.Click += (_, _) => { _thickness = captured; SyncCanvas(); };
            thick.Children.Add(b);
        }
        var wheelBtn = new Button
        {
            Content = new ToolIcon("wheel"), Width = 52, Height = 44,
            Background = Brushes.White, CornerRadius = new CornerRadius(12),
        };
        ToolTip.SetTip(wheelBtn, "Colour wheel");
        thick.Children.Add(wheelBtn);
        panel.Children.Add(thick);
        var fly = new Flyout { Content = panel, Placement = PlacementMode.Top };
        wheelBtn.Click += (_, _) =>
        {
            var wheel = new ColorWheelControl { SelectedHex = _color };
            wheel.ColorPicked += hex => { _color = hex; SyncCanvas(); };
            fly.Hide();
            new Flyout { Content = wheel, Placement = PlacementMode.Top }.ShowAt(anchor);
        };
        var laserBtn = new Button { Content = "🔴 Laser pointer", MinHeight = 44,
            FontSize = 15, HorizontalContentAlignment = HorizontalAlignment.Left };
        laserBtn.Click += (_, _) => { fly.Hide(); SetTool(ToolKind.Laser); };
        panel.Children.Add(laserBtn);
        fly.ShowAt(anchor);
    }

    private void SetTool(ToolKind tool)
    {
        _tool = tool; SyncCanvas();
        foreach (var (kind, chip) in _toolChips)
        {
            bool sel = kind == tool;
            chip.Background = sel
                ? new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                    GradientStops =
                    {
                        new GradientStop(Color.Parse("#FFE8F0FE"), 0),
                        new GradientStop(Color.Parse("#FFE8F0FE"), 1),
                    },
                }
                : (IBrush)Brushes.Transparent;
            chip.BorderBrush = sel ? Solid("#FF1A56DB") : Brushes.Transparent;
            chip.BorderThickness = new Thickness(sel ? 1.5 : 0);
        }
    }
    private void SyncCanvas()
    {
        _canvas.Tool = _tool;
        _canvas.ColorHex = _color;
        _canvas.Thickness = _thickness;
        foreach (var (hex, chip) in _colorChips)
        {
            bool sel = hex == _color;
            chip.BorderBrush = sel ? Solid("#FF1A56DB") : Brushes.Transparent;
            chip.BorderThickness = new Thickness(sel ? 1.5 : 0);
        }
        foreach (var (t, chip) in _thickChips)
        {
            bool sel = Math.Abs(t - _thickness) < 0.01;
            chip.Background = Solid(sel ? "#FFE8F0FE" : "#FFFFFFFF");
            chip.BorderBrush = sel ? Solid("#FF1A56DB") : Solid("#FFCFD4DC");
            chip.BorderThickness = new Thickness(sel ? 2.5 : 1);
            if (chip.Child is Border dot)
                dot.Background = Solid(sel ? "#FF1A56DB" : "#FF4F5663");
        }
    }
    private void SyncZoom() => _zoomLabel.Text = _canvas.ZoomPercent + "%";
    private void ZoomBy(double f)
    {
        _canvas.ZoomFactor = Math.Clamp(_canvas.ZoomFactor * f, 0.25, 6);
        _canvas.InvalidateVisual(); SyncZoom();
    }
    private void SyncStatus()
    {
        _status.Text = $"{_docName} — page {_pageIndex + 1}/{_pages.Count}";
        _pageLabel.Text = $"{_pageIndex + 1}/{_pages.Count}"; SyncZoom();
    }
    private void Undo()
    {
        if (_undo.Count == 0) return;
        _redo.Push(_strokes.ToList());
        var prev = _undo.Pop();
        _strokes.Clear(); _strokes.AddRange(prev);
        _canvas.InvalidateVisual();
    }
    private void Redo()
    {
        if (_redo.Count == 0) return;
        _undo.Push(_strokes.ToList());
        var next = _redo.Pop();
        _strokes.Clear(); _strokes.AddRange(next);
        _canvas.InvalidateVisual();
    }
    private void ShowShapeOptions(Control anchor)
    {
        var panel = new StackPanel { Spacing = 4, Margin = new Thickness(6) };
        void Item(string label, Action act)
        {
            var b = new Button { Content = label, MinHeight = 44, MinWidth = 200,
                HorizontalContentAlignment = HorizontalAlignment.Left, FontSize = 15 };
            b.Click += (_, _) => act();
            panel.Children.Add(b);
        }
        foreach (string shape in new[] { "line", "arrow", "rectangle", "ellipse", "triangle" })
        {
            string captured = shape;
            Item(char.ToUpper(shape[0]) + shape[1..],
                () => { _canvas.ShapeKind = captured; SetTool(ToolKind.Shapes); });
        }
        Item("⭐ Stamp…", () => ShowStampOptions(anchor));
        new Flyout { Content = panel, Placement = PlacementMode.Top }.ShowAt(anchor);
    }
    private void ShowStampOptions(Control anchor)
    {
        var panel = new StackPanel { Spacing = 4, Margin = new Thickness(6) };
        foreach (string stamp in new[] { "star", "check", "cross", "heart" })
        {
            string captured = stamp;
            var b = new Button { Content = char.ToUpper(stamp[0]) + stamp[1..],
                MinHeight = 44, MinWidth = 180, FontSize = 15,
                HorizontalContentAlignment = HorizontalAlignment.Left };
            b.Click += (_, _) => { _canvas.StampKind = captured; SetTool(ToolKind.Stamp); };
            panel.Children.Add(b);
        }
        new Flyout { Content = panel, Placement = PlacementMode.Top }.ShowAt(anchor);
    }
    private void ShowGeometryOptions(Control anchor)
    {
        var panel = new StackPanel { Spacing = 4, Margin = new Thickness(6) };
        void Item(string label, string kind)
        {
            var b = new Button { Content = label, MinHeight = 44, MinWidth = 210,
                HorizontalContentAlignment = HorizontalAlignment.Left, FontSize = 15 };
            b.Click += (_, _) =>
            {
                _canvas.OverlayKind = _canvas.OverlayKind == kind ? "" : kind;
                _canvas.InvalidateVisual();
            };
            panel.Children.Add(b);
        }
        Item("📏 Ruler (toggle)", "ruler");
        Item("📐 Protractor (toggle)", "protractor");
        panel.Children.Add(new TextBlock
        { Text = "Compass / set squares: Windows version", FontSize = 12 });
        new Flyout { Content = panel, Placement = PlacementMode.Top }.ShowAt(anchor);
    }
    private void ShowScreenOptions(Control anchor)
    {
        var panel = new StackPanel { Spacing = 4, Margin = new Thickness(6) };
        var b = new Button { Content = "⛶ Fullscreen annotate", MinHeight = 44,
            MinWidth = 220, FontSize = 15,
            HorizontalContentAlignment = HorizontalAlignment.Left };
        b.Click += (_, _) => ToggleFullscreen();
        panel.Children.Add(b);
        panel.Children.Add(new TextBlock
        { Text = "Annotating over other apps: Windows version", FontSize = 12 });
        new Flyout { Content = panel, Placement = PlacementMode.Top }.ShowAt(anchor);
    }
    private void NewBlank()
    {
        _pdfBytes = null; _docName = "Blank page";
        _pages.Clear(); _strokes.Clear(); _undo.Clear();
        _pages.Add(PageEntry.Blank(1280, 720, PageSequence.DefaultBlankFillColor));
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
        SyncStatus();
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
            if (TextAnnotationModule.IsText(s))
            {
                using var font = new SKFont(SKTypeface.Default,
                    (float)TextAnnotationModule.ClampSize(s.TextSize) * scale);
                using var tp = new SKPaint { Color = col, IsAntialias = true };
                float ty = (float)s.Points[0].Y * scale + font.Size;
                foreach (string line in TextAnnotationModule.Lines(s.Text))
                { c.DrawText(line, (float)s.Points[0].X * scale, ty, font, tp);
                  ty += font.Size * 1.32f; }
                continue;
            }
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
