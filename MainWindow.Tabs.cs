using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate;

/// <summary>
/// Document tabs (v0.4.0) + raw/editable .ink project files.
///
/// Each tab owns its document, page sequence, ink, current page,
/// undo/redo stacks and view (zoom + pan). The MainWindow fields
/// (_doc/_pages/_strokes/_page/_undo/_redo) always mirror the ACTIVE
/// tab, so all existing single-document code (rendering, export,
/// autosave, page ops) works unchanged; switching tabs captures the
/// outgoing tab's state and loads the incoming one's. The tab bar
/// shows in windowed mode only — fullscreen shows just the active
/// tab, exiting fullscreen brings the bar back to switch tabs.
/// Library open adds a tab or activates the existing one.
/// </summary>
public partial class MainWindow
{
    private sealed class DocumentTab
    {
        public required OpenDocument Doc { get; set; }
        public List<PageEntry> Pages { get; set; } = new();
        public List<Stroke> Strokes { get; set; } = new();
        public int Page { get; set; }
        public Stack<UndoEntry> Undo { get; set; } = new();
        public Stack<UndoEntry> Redo { get; set; } = new();
        public LibraryEntry? Entry { get; set; }
        /// <summary>Project (.ink) path when this tab came from / was saved as a
        /// project (Ctrl+S then saves straight back to it).</summary>
        public string? ProjectPath { get; set; }
        /// <summary>Original source file name (project manifest).</summary>
        public string SourceName { get; set; } = "";
        public double ViewScale { get; set; }
        public Point ViewOffset { get; set; }
        public bool HasView { get; set; }
        public ViewMode Mode { get; set; } = ViewMode.FitWidth;
        /// <summary>Ink/pages changed since last successful
        /// autosave (changed-only close: clean tabs are not
        /// rewritten at close).</summary>
        public bool AutosaveDirty { get; set; }

        public string Key => TabLogic.KeyFor(
            ProjectPath != null && Entry == null
                ? ProjectPath
                : Doc.SourcePath);
        public bool IsProject => ProjectPath != null && Entry == null;
    }

    private readonly List<DocumentTab> _tabs = new();
    private DocumentTab? _activeTab;
    // Whole-app close .ink prompt (v0.7.12): OnClosing cancels the
    // first close, asks per annotated tab, then re-closes with
    // _allowAppClose set. Cancel at any point stays in the app.
    private bool _allowAppClose;
    // True while a tab activation is rendering: the canvas still
    // shows the outgoing tab, so SaveSession must journal the
    // incoming tab's stored view, not capture the canvas view.
    private bool _tabActivationInProgress;
    private bool _appClosePromptRunning;
    private (double Scale, Point Offset)? _pendingTabView;

    // ----- Tab state capture / load -----

    /// <summary>Snapshots the active fields into the active tab.</summary>
    private void CaptureActiveTab()
    {
        if (_activeTab == null || _doc == null) return;
        _activeTab.Doc = _doc;
        _activeTab.Pages = _pages;
        _activeTab.Strokes = _strokes;
        _activeTab.Page = _page;
        _activeTab.Undo = _undo;
        _activeTab.Redo = _redo;
        _activeTab.Entry = _activeEntry;
        _activeTab.ViewScale = Canvas.ViewScale;
        _activeTab.ViewOffset = Canvas.ViewOffset;
        _activeTab.HasView = true;
        _activeTab.Mode = _mode;
        _activeTab.AutosaveDirty = _autosaveDirty;
    }

    private void LoadTabFields(DocumentTab tab)
    {
        _doc = tab.Doc;
        _pages = tab.Pages;
        _strokes = tab.Strokes;
        _page = Math.Clamp(tab.Page, 0, Math.Max(0, _pages.Count - 1));
        _undo = tab.Undo;
        _redo = tab.Redo;
        _activeEntry = tab.Entry;
        _mode = tab.Mode;
        _autosaveDirty = tab.AutosaveDirty;
    }

    private DocumentTab? FindTabFor(string path)
    {
        int index = TabLogic.FindTab(
            _tabs.Select(t => t.Key).ToList(), path);
        return index >= 0 ? _tabs[index] : null;
    }

    /// <summary>Switches to an already-open tab: autosaves the
    /// outgoing document, restores the incoming tab's page, ink,
    /// undo history and exact zoom/position.</summary>
    private async Task ActivateTabAsync(DocumentTab tab)
    {
        Canvas?.EscapeStickyGeometry(Models.GeometryEscapeReason.Tab);
        // Belt-and-braces: no mouse/touch/stylus capture may
        // survive a tab switch, sticky instrument or not — a
        // stranded capture routes the next tab/toolbar tap to
        // the canvas (low-end compass/divider trap).
        Canvas?.ForceReleaseGeometryCapture("ActivateTab");
        if (_closing) return;
        if (ReferenceEquals(tab, _activeTab) && _doc != null)
        {
            RefreshTabBar(revealOpen: true);
            return;
        }
        // TS-02/TS-03: commit the live stroke to the outgoing
        // document BEFORE SaveCurrentSync/CaptureActiveTab swap
        // _strokes — otherwise the lift stamps it into the new
        // tab's list, at old-page coordinates.
        Canvas?.FinishLiveDragForSwitch();
        // TS-06: clear the selection synchronously, mirroring
        // GoToPage — Copy/Delete in the gap before SetPage runs
        // must not act on the outgoing tab's strokes.
        Canvas?.ClearSelection();
        SaveCurrentSync(); // outgoing ink is safe before the switch
        CaptureActiveTab();
        _activeTab = tab;
        LoadTabFields(tab);
        // Checked pages belong to the outgoing document only:
        // "orig:3" here is a different page there, so checks
        // never carry across tabs.
        ClearThumbChecks();
        _thumbSelectMode = false;
        _pageColourTargetIds = new();
        ClearRenderCache(); // cache belongs to the outgoing document
        _thumbCts?.Cancel();
        _thumbsLoaded = false;

        Title = tab.Doc.DisplayName + " — AnyInk";
        StartScreen.Visibility = Visibility.Collapsed;
        UpdateDockVisibility();
        CloseFileBtn.Visibility = Visibility.Visible;
        UpdateDocButtons();
        ThumbsPanel.Visibility = Visibility.Collapsed;
        ClosePopovers();
        // Thumbnails deferred (see ActivateEntryAsync).
        UpdatePageUi();
        UpdateUndoButtons();
        UpdateSegButtons();
        SyncLibrarySelection();
        RefreshTabBar(revealOpen: true);

        // Restore this tab's exact view at bitmap-swap time; a tab
        // never viewed yet gets Fit Width once (first-open rule).
        _pendingTabView = tab.HasView
            ? (tab.ViewScale, tab.ViewOffset) : null;
        _fitWidthOnNextSwap = !tab.HasView;
        Canvas!.PageSwapPending = true;
        // Journal NOW, before the first render: a crash/power cut
        // while this tab opens must still recover it (blank and
        // project tabs exist only in this journal). The flag keeps
        // SaveSession from capturing the outgoing canvas view.
        _tabActivationInProgress = true;
        SaveSession();
        try
        {
            await RenderCurrentPageAsync();
            // Thumbnails deferred until panel opens (Count_Click).
            if (_pendingTabView is { } pending)
            {
                // Swap already happened without consuming it (cached page):
                // apply now so the tab still lands where it was left.
                _pendingTabView = null;
                _applyingFit = true;
                Canvas.RestoreView(pending.Scale, pending.Offset);
                _applyingFit = false;
                UpdateSegButtons();
            }
        }
        finally { _tabActivationInProgress = false; }
        SaveSession();
    }

    /// <summary>One place for document button state
    /// (audit fix): export/save are open AND export-module
    /// enabled; nothing else sets these buttons directly.</summary>
    private void UpdateDocButtons()
    {
        bool open = _doc != null;
        bool export = open && ExportModuleEnabled;
        if (ExportPdfBtn != null) ExportPdfBtn.IsEnabled = export;
        if (ExportPdfMenuBtn != null)
            ExportPdfMenuBtn.IsEnabled = export;
        if (ExportPngBtn != null) ExportPngBtn.IsEnabled = export;
        if (AddPageToolbarBtn != null)
            AddPageToolbarBtn.IsEnabled = open;
        if (SaveProjectBtn != null)
            SaveProjectBtn.IsEnabled = export;
        if (SaveProjectAsBtn != null)
            SaveProjectAsBtn.IsEnabled = export;
    }

    /// <summary>Any open tab with annotations/page changes?
    /// Captures the active tab first so its live ink counts.</summary>
    private bool AnyAnnotatedTabOpen()
    {
        CaptureActiveTab();
        return _tabs.Any(tab => PageSequence.CloseSavePromptNeeded(
            tab.Strokes.Count, tab.Pages, tab.Doc.PageCount));
    }

    /// <summary>Whole software closing with annotated file(s) open:
    /// same .ink popup as the Close button, per annotated tab.
    /// Backend autosave runs first and is never deleted — No still
    /// keeps annotations for reopen; Yes saves an explicit .ink
    /// (for another PC); Cancel (or cancelling the save dialog)
    /// stays in the app. Only after every tab is answered does
    /// the app actually close.</summary>
    private async Task PromptSaveInkBeforeAppCloseAsync()
    {
        if (_appClosePromptRunning) return;
        _appClosePromptRunning = true;
        try
        {
            // Prompt first, saves in background: sync fsync of
            // every tab before the popup was the close hang.
            // Final close writes active + dirty background tabs
            // in the background and only then exits.
            SaveCurrentBackground();
            CaptureActiveTab();
            foreach (var tab in _tabs.ToList())
            {
                // Export module disabled: no .ink prompt
                // (autosave still protects the ink).
                if (!ExportModuleEnabled
                    || !PageSequence.CloseSavePromptNeeded(
                        tab.Strokes.Count, tab.Pages,
                        tab.Doc.PageCount))
                    continue;
                Activate();
                DiagSvc.Info("close",
                    $"prompt shown tab={tab.Doc.DisplayName}");
                var answer = Controls.InAppDialog.ShowYesNoCancel(this,
                    $"Save \u201c{tab.Doc.DisplayName}\u201d as an " +
                    "editable .ink file before closing AnyInk?\n\n" +
                    "Yes \u2014 choose where to save the .ink file.\n" +
                    "No \u2014 close without a .ink file. " +
                    AutosaveAssurance() + "\n" +
                    "Cancel \u2014 keep AnyInk open.",
                    "AnyInk \u2014 save as .ink?");
                DiagSvc.Info("close",
                    $"prompt answer={answer}");
                if (answer == MessageBoxResult.Cancel)
                { _allowAppClose = false; return; }
                if (answer == MessageBoxResult.Yes)
                {
                    if (!ReferenceEquals(tab, _activeTab))
                        await ActivateTabAsync(tab);
                    if (!await SaveProjectAsync(saveAs: true))
                        return; // dialog cancelled/failed: stay
                }
            }
            _allowAppClose = true;
            // Defer the re-close: this prompt runs inside the
            // first OnClosing (MessageBox pumps messages), and a
            // Close() issued re-entrantly while that outer close
            // is still on the stack is ignored by WPF — the app
            // stayed open after No and needed a second X click.
            // Posting to the dispatcher lets the cancelled outer
            // close unwind first, then this close runs for real.
            _ = Dispatcher.BeginInvoke(new Action(Close),
                System.Windows.Threading.DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            _allowAppClose = false;
            DiagSvc.AppendError(ex, "PromptSaveInkBeforeAppClose");
        }
        finally
        {
            _appClosePromptRunning = false;
        }
    }

    /// <summary>Closes one tab (autosaved first; the file/project on
    /// disk and the library entry are untouched). Closing the active
    /// tab activates its neighbour; closing the last tab returns to
    /// the start screen — single-document behaviour intact.</summary>
    private async Task CloseTabAsync(DocumentTab tab)
    {
        int index = _tabs.IndexOf(tab);
        if (index < 0) return;
        bool wasActive = ReferenceEquals(tab, _activeTab);
        int countBefore = _tabs.Count;
        // Backend autosave FIRST and always: whatever the teacher
        // chooses in the .ink prompt below (even No), the
        // autosaved annotations remain and reopening restores
        // them. The prompt is only about an explicit .ink file.
        if (wasActive)
        {
            SaveCurrentSync();
            CaptureActiveTab();
        }
        else
        {
            SaveTabAutosave(tab);
        }
        // Close button / tab X / Ctrl+W on an annotated slide or
        // PDF: ask about saving an editable .ink file. Yes =
        // .ink save dialog, No = close (autosave remains),
        // Cancel = stay. No annotations/changes = no popup.
        if (ExportModuleEnabled
            && PageSequence.CloseSavePromptNeeded(
                tab.Strokes.Count, tab.Pages, tab.Doc.PageCount))
        {
            Activate();
            var answer = Controls.InAppDialog.ShowYesNoCancel(this,
                $"Save “{tab.Doc.DisplayName}” as an editable " +
                ".ink file before closing?\n\n" +
                "Yes — choose where to save the .ink file.\n" +
                "No — close without a .ink file. " +
                AutosaveAssurance() + "\n" +
                "Cancel — keep it open.",
                "AnyInk — save as .ink?");
            if (answer == MessageBoxResult.Cancel) return; // stay
            if (answer == MessageBoxResult.Yes)
            {
                // Save dialog works on the active tab: bring a
                // background tab forward first so the right
                // document is saved.
                if (!wasActive)
                {
                    await ActivateTabAsync(tab);
                    wasActive = true;
                    index = _tabs.IndexOf(tab);
                    countBefore = _tabs.Count;
                }
                // Dialog cancelled / save failed: stay open.
                if (!await SaveProjectAsync(saveAs: true)) return;
            }
            // No: fall through and close; autosave untouched.
        }
        _tabs.Remove(tab);

        if (!wasActive)
        {
            RefreshTabBar();
            SaveSession(); // closed tab leaves the recovery journal
            return;
        }
        _activeTab = null;
        _autosaveTimer.Stop();
        _renderTimer.Stop();
        if (_tabs.Count > 0)
        {
            int target = TabLogic.ActiveAfterClose(index, index, countBefore);
            await ActivateTabAsync(_tabs[Math.Clamp(target, 0,
                                                     _tabs.Count - 1)]);
            return;
        }
        // Last tab closed: exactly the old Close-file behaviour.
        if (_fullscreen) ToggleFullscreen();
        _renderCts?.Cancel();
        _prefetchCts?.Cancel();
        _activeEntry = null;
        _page = 0;
        _doc = null;
        _pages = new List<PageEntry>();
        _strokes = new List<Stroke>();
        _undo = new Stack<UndoEntry>();
        _redo = new Stack<UndoEntry>();
        UpdateUndoButtons();
        ShowStartScreen();
        if (_library.Count > 0)
            LibraryPanel.Visibility = Visibility.Visible;
        SaveSession();
    }

    /// <summary>Steps to the neighbouring tab, wrapping around both
    /// ends (after the last tab comes the first again). Used by
    /// Ctrl+Tab and the fullscreen ⏪/⏩ buttons; switching never
    /// touches fullscreen, and ActivateTabAsync restores the target
    /// tab's own page, zoom and ink.</summary>
    private void CycleTab(int direction)
    {
        if (_tabs.Count < 2 || _activeTab == null) return;
        int next = TabLogic.WrapIndex(_tabs.IndexOf(_activeTab),
                                      direction, _tabs.Count);
        if (next >= 0) _ = ActivateTabAsync(_tabs[next]);
    }

        private void PrevTab_Click(object sender, RoutedEventArgs e)
    { ReleaseStickyCapture(); CycleTab(-1); }

        private void NextTab_Click(object sender, RoutedEventArgs e)
    { ReleaseStickyCapture(); CycleTab(1); }

    /// <summary>Fullscreen ⏪/⏩ tab buttons beside the zoom controls:
    /// shown only in fullscreen (windowed mode has the tab bar), and
    /// dimmed/disabled while a single tab is open.</summary>
    private void UpdateFullscreenTabButtons()
    {
        bool show = true; // Trial15 LeftDock: always visible
        bool enabled = _tabs.Count >= 2;
        if (PrevTabBtn != null)
        {
            PrevTabBtn.Visibility = show
                ? Visibility.Visible : Visibility.Collapsed;
            PrevTabBtn.IsEnabled = enabled;
        }
        if (NextTabBtn != null)
        {
            NextTabBtn.Visibility = show
                ? Visibility.Visible : Visibility.Collapsed;
            NextTabBtn.IsEnabled = enabled;
        }
    }

    // ----- Tab bar UI -----

    /// <summary>Rebuilds the tab strip. Visible in windowed mode
    /// whenever at least one document is open; fullscreen hides it
    /// (only the active tab shows there).</summary>
    private void RefreshTabBar(bool revealOpen = false)
    {
        UpdateFullscreenTabButtons();
        if (TabBar == null || TabStrip == null) return;
        TabBar.Visibility = _tabs.Count > 0 && !_fullscreen
            ? Visibility.Visible : Visibility.Collapsed;
        TabStrip.Children.Clear();
        foreach (var tab in _tabs)
        {
            var captured = tab;
            bool active = ReferenceEquals(tab, _activeTab);
            // ONE button per tab: the page name, with a small ×
            // close button INSIDE it on the right. Clicking the
            // name area activates the tab; clicking the × closes
            // it (the × marks the click Handled so it does not
            // also activate). Previously this was two separate
            // side-by-side buttons (name button + × button).
            var tabButton = new Button
            {
                Style = (Style)Application.Current.Resources["LabelButton"],
                ToolTip = tab.IsProject
                    ? tab.ProjectPath + "\nAnyInk project — annotations stay editable"
                    : tab.Doc.SourcePath,
                Margin = new Thickness(0, 0, 8, 0),
                Padding = new Thickness(10, 4, 6, 4),
                MinHeight = 32,
                FontSize = 12.5,
            };
            if (active)
            {
                tabButton.Background = (System.Windows.Media.Brush)
                    Application.Current.Resources["ActivePillBrush"];
                tabButton.Foreground = (System.Windows.Media.Brush)
                    Application.Current.Resources["AccentBrush"];
                tabButton.BorderBrush = (System.Windows.Media.Brush)
                    Application.Current.Resources["AccentBrush"];
            }
            var titleText = new TextBlock
            {
                Text = TabLogic.TitleFor(tab.Doc.DisplayName,
                                         tab.IsProject),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var close = new Button
            {
                Style = (Style)Application.Current.Resources["IconOnlyButton"],
                Width = 22,
                Height = 22,
                Content = "✕",
                FontSize = 10,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Close tab (annotations autosaved)",
            };
            close.Click += async (s, e) =>
            {
                // Stop the click bubbling up to the tab button:
                // closing must not also activate this tab.
                e.Handled = true;
                await CloseTabAsync(captured);
            };
            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            content.Children.Add(titleText);
            content.Children.Add(close);
            tabButton.Content = content;
            tabButton.Click += async (_, _) => await ActivateTabAsync(captured);
            tabButton.PreviewMouseDown += async (_, e) =>
            {
                if (e.ChangedButton == MouseButton.Middle)
                {
                    e.Handled = true;
                    await CloseTabAsync(captured);
                }
            };
            TabStrip.Children.Add(tabButton);
        }
        if (revealOpen) RevealTabPlus();
    }

    /// <summary>After a tab is added or activated, scroll the
    /// strip so ＋ Open is in view (it sits after the last tab and
    /// overflowed off-screen with many tabs, unreachable with the
    /// scrollbar hidden for height stability). Deferred to
    /// Background priority so the rebuilt strip has laid out and
    /// the scroll extent is final; a no-op in fullscreen / with
    /// no tabs, where the bar is collapsed.</summary>
    private void RevealTabPlus()
    {
        if (TabPlusBtn == null || _tabs.Count == 0 || _fullscreen)
            return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!_fullscreen && _tabs.Count > 0)
                TabPlusBtn?.BringIntoView();
        });
    }

    private void TabPlus_Click(object sender, RoutedEventArgs e) =>
        Open_Click(sender, e);

    /// <summary>New blank page (most important start): annotation
    /// with no PDF at all — one blank landscape 16:9 page in a new
    /// tab, add pages and use every tool, save .ink / export as
    /// usual. Each click is a fresh blank document.</summary>
    private void NewBlankPage_Click(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        SaveCurrentSync();
        CaptureActiveTab();
        var doc = Docs.CreateBlankLandscape();
        var tab = new DocumentTab
        {
            Doc = doc,
            // The first page is a real blank entry (not the generated
            // PDF's original page): page colour must recolour it at
            // once, exactly like an added page. The generated PDF is
            // only the export/project carrier.
            Pages = new List<PageEntry>
            {
                PageEntry.Blank(960, 540, "#FFFFFFFF")
            },
            Strokes = new List<Stroke>(),
            Page = 0,
            Entry = null,
            SourceName = doc.DisplayName,
            Mode = ViewMode.FitPage,
        };
        _tabs.Add(tab);
        _activeTab = null; // force full activation path
        _ = ActivateTabAsync(tab);
    }

    // ----- Project file (.ink): save / open -----

    private void SaveProject_Click(object sender, RoutedEventArgs e) =>
        _ = SaveProjectAsync(saveAs: false);

    private void SaveProjectAs_Click(object sender, RoutedEventArgs e) =>
        _ = SaveProjectAsync(saveAs: true);

    /// <summary>
    /// Saves the active tab as a raw/editable .ink project: embedded
    /// source document + page sequence + ink + page images. Ctrl+S
    /// saves straight back to the project path when there is one;
    /// otherwise (or Ctrl+Shift+S) a save dialog asks where.
    /// </summary>
    private async Task<bool> SaveProjectAsync(bool saveAs)
    {
        if (_doc == null || _activeTab == null) return false;
        if (!ExportModuleEnabled)
        {
            DiagSvc.Log("plugin",
                "save .ink blocked: export module disabled");
            return false;
        }
        string? path = !saveAs ? _activeTab.ProjectPath : null;
        if (path == null)
        {
            var dialog = new SaveFileDialog
            {
                Title = "Save editable project (.ink)",
                Filter = "AnyInk project (.ink)|*.ink",
                FileName = Path.GetFileNameWithoutExtension(
                               _doc.DisplayName) + ProjectSvc.Extension,
                DefaultExt = ProjectSvc.Extension,
                AddExtension = true,
            };
            if (dialog.ShowDialog(this) != true) return false;
            path = dialog.FileName;
        }

        var doc = _doc;
        var tab = _activeTab;
        var pages = _pages.Select(p => p.Clone()).ToList();
        var strokes = _strokes.Select(s => s.Clone()).ToList();
        int currentPage = _page;
        double viewScale = Canvas.ViewScale;
        var viewOffset = Canvas.ViewOffset;
        SetBusy(true, "Saving project...");
        try
        {
            var warnings = await Task.Run(() =>
            {
                var images = new Dictionary<string, byte[]>();
                var missing = new List<string>();
                foreach (var stroke in strokes.Where(
                             s => s.Kind == ShapeKind.Image &&
                                  !string.IsNullOrWhiteSpace(s.ImageFile)))
                {
                    string? imagePath =
                        AutosaveSvc.FindImageFile(stroke.ImageFile);
                    if (imagePath != null && File.Exists(imagePath))
                        images[Path.GetFileName(stroke.ImageFile!)] =
                            File.ReadAllBytes(imagePath);
                    else
                        missing.Add(stroke.ImageFile!);
                }
                foreach (var entry in pages.Where(p => p.IsImagePage))
                {
                    string? imagePath =
                        AutosaveSvc.PageImagePath(doc.SourcePath, entry);
                    if (imagePath != null && File.Exists(imagePath))
                        images[Path.GetFileName(entry.ImageFile!)] =
                            File.ReadAllBytes(imagePath);
                    else
                        missing.Add(entry.ImageFile ?? entry.Id);
                }
                byte[] documentBytes = doc.IsImage
                    ? doc.ImageBytes ?? Array.Empty<byte>()
                    : doc.PdfBytes ?? Array.Empty<byte>();
                if (documentBytes.Length == 0)
                    throw new InvalidDataException(
                        "The source document bytes are unavailable.");
                ProjectSvc.Save(path, new ProjectData
                {
                    Manifest = new ProjectManifest
                    {
                        AppVersion = typeof(MainWindow).Assembly
                            .GetName().Version?.ToString(3) ?? "",
                        DisplayName = doc.DisplayName,
                        SourceName = string.IsNullOrWhiteSpace(tab.SourceName)
                            ? doc.DisplayName : tab.SourceName,
                        SourceKind = doc.IsImage ? "image" : "pdf",
                        SourceExtension = doc.IsImage
                            ? Path.GetExtension(
                                  string.IsNullOrWhiteSpace(tab.SourceName)
                                      ? doc.DisplayName : tab.SourceName)
                            : ".pdf",
                        CurrentPage = currentPage,
                        ViewScale = viewScale,
                        ViewOffsetX = viewOffset.X,
                        ViewOffsetY = viewOffset.Y,
                    },
                    DocumentBytes = documentBytes,
                    Pages = pages,
                    Strokes = strokes,
                    PageImages = images,
                });
                // Later edits must autosave against the new project
                // too, so reopening it restores post-save ink (not just
                // the ink embedded at save time). Write it here on the
                // worker with the already-cloned snapshot: the old code
                // re-cloned and re-wrote everything synchronously on the
                // UI thread right after this task returned.
                try
                {
                    lock (_autosaveLock)
                    {
                        _autosavePending = null;
                        ++_autosaveSeq;
                    }
                    lock (_autosaveWriteGate)
                        AutosaveSvc.Save(path, strokes,
                            pages, doc.PageCount);
                }
                catch (Exception ex) { DiagSvc.AppendError(ex, "SaveProjectAutosave"); }
                return missing;
            });
            tab.ProjectPath = path;
            if (string.IsNullOrWhiteSpace(tab.SourceName))
                tab.SourceName = doc.DisplayName;
            RefreshTabBar();
            // Journal the project path at once: crash recovery must
            // reopen this tab as a project (project-keyed autosave),
            // not as a plain library/blank tab.
            SaveSession();
            if (warnings.Count > 0)
                MessageBox.Show(this,
                    "Project saved, but these page images were missing " +
                    "and could not be embedded:\n" +
                    string.Join("\n", warnings),
                    "AnyInk", MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            return true;
        }
        catch (Exception ex)
        {
            DiagSvc.AppendError(ex, "SaveProjectAsync");
            MessageBox.Show(this, "Project save failed.\n\n" + ex.Message,
                "AnyInk", MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }
        finally { SetBusy(false); }
    }

    private void OpenProject_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open AnyInk project (.ink)",
            Filter = "AnyInk project|*.ink;*.AhsAn;*.anyink;*.ahsa|All files|*.*",
        };
        if (dialog.ShowDialog(this) == true)
            _ = OpenProjectAsync(dialog.FileName);
    }

    /// <summary>
    /// Opens a .ink project as a new tab (or activates its existing
    /// tab): embedded document, page sequence and re-editable ink
    /// restored, page images extracted beside the autosave, exact
    /// page/view from the manifest. A newer autosave for the same
    /// project file (edits after the last Save Project) wins over
    /// the embedded annotations, like crash recovery for PDFs.
    /// </summary>
    internal async Task OpenProjectAsync(string path)
    {
        if (_closing || string.IsNullOrWhiteSpace(path)) return;
        string full = Path.GetFullPath(path);
        if (FindTabFor(full) is { } existing)
        {
            await ActivateTabAsync(existing);
            return;
        }
        SaveCurrentSync();
        SetBusy(true, "Opening project...");
        try
        {
            var (tab, warnings) = await LoadProjectTabAsync(full);
            CaptureActiveTab();
            _tabs.Add(tab);
            _activeTab = null; // force full activation path below
            await ActivateTabAsync(tab);
            if (warnings.Count > 0)
                MessageBox.Show(this,
                    "Project opened with notes:\n" +
                    string.Join("\n", warnings),
                    "AnyInk", MessageBoxButton.OK,
                    MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            DiagSvc.AppendError(ex, "OpenProjectAsync");
            if (!_closing)
                MessageBox.Show(this,
                    "Could not open this project.\n\n" + ex.Message,
                    "AnyInk", MessageBoxButton.OK,
                    MessageBoxImage.Warning);
        }
        finally { SetBusy(false); }
    }

    /// <summary>
    /// Loads a .ink project into a not-yet-open tab: embedded
    /// document, page sequence and re-editable ink, page images
    /// extracted beside the autosave, exact page/view from the
    /// manifest, newer autosave winning over embedded ink. Shared
    /// by Open Project and crash/update session restore; the caller
    /// adds the tab and decides when to activate it. Throws on a
    /// unreadable project — the caller reports it.
    /// </summary>
    private async Task<(DocumentTab Tab, List<string> Warnings)>
        LoadProjectTabAsync(string full)
    {
        var (doc, data) = await Task.Run(() =>
        {
            OpenDocument? opened = null;
            var project = ProjectSvc.Load(full, (manifest, bytes) =>
            {
                string display = string.IsNullOrWhiteSpace(
                                     manifest.DisplayName)
                    ? Path.GetFileName(full)
                    : manifest.DisplayName;
                opened = manifest.SourceKind == "image"
                    ? Docs.OpenImageBytes(full, bytes, display)
                    : Docs.OpenPdf(full, bytes, display);
                return opened.OriginalSizes;
            });
            // Extract page images where the renderer/exporter
            // already look for them (autosave page-images folder).
            if (project.PageImages.Count > 0)
            {
                string dir = AutosaveSvc.PageImagesDir(full);
                Directory.CreateDirectory(dir);
                foreach (var (name, bytes) in project.PageImages)
                {
                    string target = Path.Combine(
                        dir, Path.GetFileName(name));
                    string tmp = target + ".tmp";
                    File.WriteAllBytes(tmp, bytes);
                    File.Move(tmp, target, overwrite: true);
                }
            }
            // Newer autosave (unsaved edits) wins over embedded ink.
            if (AutosaveSvc.TryLoadDocument(
                    full, opened!.OriginalSizes, out var autosave))
            {
                project = new ProjectData
                {
                    Manifest = project.Manifest,
                    DocumentBytes = project.DocumentBytes,
                    Pages = autosave.Pages,
                    Strokes = autosave.Strokes,
                    PageImages = project.PageImages,
                    Warnings = project.Warnings,
                };
            }
            return (opened!, project);
        });

        var tab = new DocumentTab
        {
            Doc = doc,
            Pages = data.Pages,
            Strokes = data.Strokes,
            Page = Math.Clamp(data.Manifest.CurrentPage, 0,
                              Math.Max(0, data.Pages.Count - 1)),
            Entry = null,
            ProjectPath = full,
            SourceName = string.IsNullOrWhiteSpace(
                             data.Manifest.SourceName)
                ? doc.DisplayName : data.Manifest.SourceName,
            ViewScale = data.Manifest.ViewScale,
            ViewOffset = new Point(data.Manifest.ViewOffsetX,
                                   data.Manifest.ViewOffsetY),
            HasView = data.Manifest.ViewScale > 0,
            Mode = data.Manifest.ViewScale > 0
                ? ViewMode.Free : ViewMode.FitWidth,
        };
        return (tab, data.Warnings);
    }

    // ----- Session journal: tab identity -----

    /// <summary>Journal form of one open tab. A tab with a library
    /// entry is a library tab (ProjectPath rides along when it was
    /// saved as .ink); without an entry, a ProjectPath makes it a
    /// project tab; otherwise it is a blank tab known only by its
    /// synthetic path. Matches DocumentTab.Key/IsProject.</summary>
    private static SessionTab SessionTabFor(DocumentTab tab) => new()
    {
        Kind = tab.Entry != null ? SessionTab.KindLibrary
             : tab.ProjectPath != null ? SessionTab.KindProject
             : SessionTab.KindBlank,
        Path = tab.Entry?.Path ?? tab.ProjectPath ?? tab.Doc.SourcePath,
        ProjectPath = tab.Entry != null ? tab.ProjectPath : null,
        SourceName = tab.SourceName,
        Page = tab.Page,
        HasView = tab.HasView,
        ViewScale = tab.ViewScale,
        ViewOffsetX = tab.ViewOffset.X,
        ViewOffsetY = tab.ViewOffset.Y,
        Mode = (int)tab.Mode,
    };

    /// <summary>File to pass as the update-relaunch argument: the
    /// active tab's project or library path (a blank tab has no
    /// real file). The session journal is the primary restore path;
    /// this is only the fallback if the journal cannot be read.</summary>
    private string? ActiveTabRelaunchPath =>
        _activeTab?.ProjectPath ?? _activeTab?.Entry?.Path;

    /// <summary>Rebuilds a blank tab from its journal entry: the
    /// blank document is recreated under the same synthetic path,
    /// so the autosave keyed by that path returns its ink and page
    /// sequence. No autosave yet (crashed before first save) means
    /// the untouched single blank page, exactly as created.</summary>
    private async Task<DocumentTab> LoadBlankTabAsync(SessionTab journal)
    {
        var (doc, loaded, hasAutosave) = await Task.Run(() =>
        {
            var blank = Docs.CreateBlankLandscape(journal.Path);
            bool found = AutosaveSvc.TryLoadDocument(
                journal.Path, blank.OriginalSizes, out var autosave);
            return (blank, autosave, found);
        });
        var pages = hasAutosave && loaded.Pages.Count > 0
            ? loaded.Pages
            : new List<PageEntry> { PageEntry.Blank(960, 540, "#FFFFFFFF") };
        var tab = new DocumentTab
        {
            Doc = doc,
            Pages = pages,
            Strokes = hasAutosave ? loaded.Strokes : new List<Stroke>(),
            Page = Math.Clamp(journal.Page, 0,
                              Math.Max(0, pages.Count - 1)),
            Entry = null,
            SourceName = string.IsNullOrWhiteSpace(journal.SourceName)
                ? doc.DisplayName : journal.SourceName,
            Mode = ViewMode.FitPage,
        };
        ApplyJournalView(tab, journal);
        if (!journal.HasView && journal.Mode == 0)
            tab.Mode = ViewMode.FitPage; // blank pages start Fit Page
        return tab;
    }

    /// <summary>Journal page/view/mode are newer than any manifest
    /// or library record: they win when present.</summary>
    private static void ApplyJournalView(DocumentTab tab,
                                         SessionTab journal)
    {
        tab.Page = Math.Clamp(journal.Page, 0,
                              Math.Max(0, tab.Pages.Count - 1));
        tab.Mode = (ViewMode)Math.Clamp(journal.Mode, 0, 2);
        if (journal.HasView)
        {
            tab.ViewScale = journal.ViewScale;
            tab.ViewOffset = new Point(journal.ViewOffsetX,
                                       journal.ViewOffsetY);
            tab.HasView = true;
        }
    }

}
