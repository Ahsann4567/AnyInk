using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AhsAnnotate.Services;
using Microsoft.Win32;

namespace AhsAnnotate;

/// <summary>One library document: path-only session. Bytes/render exist only
/// while it is the active document; inactive strokes stay in autosave JSON.</summary>
public sealed class LibraryEntry : INotifyPropertyChanged
{
    public required string Path { get; init; }
    private string? _name;
    private string? _folder;
    public string Name => _name ??= System.IO.Path.GetFileName(Path);
    public string Folder =>
        _folder ??= System.IO.Path.GetDirectoryName(Path) ?? "";
    public int Page { get; set; }
    public bool Visited { get; set; }

    private bool _hasAnnotations;
    public bool HasAnnotations
    {
        get => _hasAnnotations;
        set
        {
            if (_hasAnnotations == value) return;
            _hasAnnotations = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasAnnotations)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BadgeVisibility)));
        }
    }

    public Visibility BadgeVisibility => HasAnnotations ? Visibility.Visible : Visibility.Collapsed;

    private bool _isChecked;
    /// <summary>Multi-select checkmark state (library remove-many).</summary>
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CheckVisibility)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CheckCircleVisibility)));
        }
    }

    private bool _selectMode;
    public bool SelectMode
    {
        get => _selectMode;
        set
        {
            if (_selectMode == value) return;
            _selectMode = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CheckAreaVisibility)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CheckCircleVisibility)));
        }
    }

    public Visibility CheckAreaVisibility =>
        SelectMode || IsChecked ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CheckVisibility =>
        IsChecked ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CheckCircleVisibility =>
        SelectMode && !IsChecked ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// Document library (500+ PDFs/images), session journal + crash recovery,
/// restored-annotation banner, and batch export. Only the active document's
/// bytes are held in memory; switching autosaves the current document first.
/// </summary>
public partial class MainWindow
{
    private readonly ObservableCollection<LibraryEntry> _library = new();
    private LibraryEntry? _activeEntry;
    private readonly HashSet<string> _bannerDismissed = new(StringComparer.OrdinalIgnoreCase);
    private bool _suppressLibrarySelection;
    private bool _suppressSlider;
    private CancellationTokenSource? _batchCts;
    private DispatcherTimer? _sessionTimer;

    private LibraryEntry? _contextEntry;
    private MenuItem? _contextCloseItem;
    private int _thumbContextIndex = -1;

    private void InitLibrary(string? initialFile)
    {
        LibraryList.ItemsSource = _library;
        InitKeypad();

        // Library item context menu, built in code: an event handler inside
        // a Style Setter.Value (the old XAML) makes WPF throw
        // "Set connectionId threw an exception" every time item containers
        // are realized, stacking error dialogs when the panel is shown.
        _contextCloseItem = new MenuItem { Header = "Close file (stays in library)" };
        _contextCloseItem.Click += async (_, _) =>
        {
            try
            {
                if (_contextEntry != null &&
                    FindTabFor(_contextEntry.Path) is { } tab)
                    await CloseTabAsync(tab);
            }
            catch (Exception ex)
            { ErrorLog.Append(ex, "LibraryContextClose"); }
        };
        var menu = new ContextMenu();
        var openLocationItem = new MenuItem
            { Header = "Open file location (Explorer)" };
        openLocationItem.Click += (_, _) =>
        {
            if (_contextEntry == null) return;
            try
            {
                System.Diagnostics.Process.Start(new
                    System.Diagnostics.ProcessStartInfo("explorer.exe",
                        "/select,\"" + _contextEntry.Path + "\"")
                    { UseShellExecute = true });
            }
            catch (Exception ex)
            { Services.ErrorLog.Append(ex, "OpenFileLocation"); }
        };
        var copyPathItem = new MenuItem { Header = "Copy file path" };
        copyPathItem.Click += (_, _) =>
        {
            if (_contextEntry == null) return;
            try { Clipboard.SetText(_contextEntry.Path); }
            catch (Exception ex)
            { Services.ErrorLog.Append(ex, "CopyFilePath"); }
        };
        menu.Items.Add(openLocationItem);
        menu.Items.Add(copyPathItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(_contextCloseItem);
        LibraryList.ContextMenu = menu;
        LibraryList.ContextMenuOpening += LibraryList_ContextMenuOpening;

        // Remove (✕) button inside the item DataTemplate: wired here via an
        // attached handler instead of Click= in the template, for the same
        // BAML connectionId reason as the context menu above.
        LibraryList.AddHandler(ButtonBase.ClickEvent,
            new RoutedEventHandler(LibraryRemove_Click));

        // Thumbnail right-click menu (code-built, same connectionId rule):
        // add a blank page after this one, or delete this page.
        var addAfterItem = new MenuItem { Header = "＋ Add blank page after this" };
        addAfterItem.Click += (_, _) =>
        {
            if (_thumbContextIndex >= 0) { GoToPage(_thumbContextIndex); AddPageAfterCurrent(); }
        };
        var deleteItem = new MenuItem { Header = "Delete this page (Ctrl+Z to undo)" };
        deleteItem.Click += (_, _) =>
        {
            if (_thumbContextIndex >= 0) DeletePageAt(_thumbContextIndex);
        };
        var thumbMenu = new ContextMenu();
        thumbMenu.Items.Add(addAfterItem);
        thumbMenu.Items.Add(deleteItem);
        ThumbsList.ContextMenu = thumbMenu;
        ThumbsList.ContextMenuOpening += (_, e) =>
        {
            var item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
            _thumbContextIndex = item != null
                ? ThumbsList.ItemContainerGenerator.IndexFromContainer(item)
                : -1;
            if (_thumbContextIndex < 0) e.Handled = true;
        };
        // Red trash icon on the selected thumbnail (smartboard delete
        // without right-click): attached handler, Tag = slide index.
        ThumbsList.AddHandler(ButtonBase.ClickEvent,
            new RoutedEventHandler(ThumbAction_Click));
        // Multi-select tap handling (checkmarks) for slides + library.
        ThumbsList.PreviewMouseLeftButtonDown += ThumbsList_PreviewMouseDown;
        // Thumbnail drag reorder (mouse + touch).
        ThumbsList.PreviewMouseLeftButtonDown += ThumbsList_DragMouseDown;
        ThumbsList.PreviewMouseMove += ThumbsList_DragMouseMove;
        ThumbsList.PreviewMouseLeftButtonUp += ThumbsList_DragMouseUp;
        ThumbsList.PreviewTouchDown += ThumbsList_DragTouchDown;
        ThumbsList.PreviewTouchMove += ThumbsList_DragTouchMove;
        ThumbsList.PreviewTouchUp += ThumbsList_DragTouchUp;
        ThumbsList.PreviewMouseLeftButtonUp += ThumbsList_PreviewMouseUp;
        LibraryList.PreviewMouseLeftButtonDown += LibraryList_PreviewMouseDown;
        LibraryList.PreviewMouseLeftButtonUp += LibraryList_PreviewMouseUp;

        // Delete key inside the thumbnail panel deletes the selected page.
        ThumbsList.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Delete &&
                (_thumbCheckedIds.Count > 0 || ThumbsList.SelectedIndex >= 0))
            {
                ThumbDelete_Click(this, e);
                e.Handled = true;
            }
        };
        var view = CollectionViewSource.GetDefaultView(_library);
        view.Filter = item =>
        {
            string q = _libraryQuery;
            return q.Length == 0 || item is LibraryEntry e &&
                   (e.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    e.Folder.Contains(q, StringComparison.OrdinalIgnoreCase));
        };

        _sessionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _sessionTimer.Tick += (_, _) => { _sessionTimer.Stop(); SaveSession(); };

        Loaded += async (_, _) =>
        {
            try { await StartupAsync(initialFile); }
            catch (Exception ex) { ErrorLog.Append(ex, "Loaded:Startup"); }
        };
    }

    private async Task StartupAsync(string? initialFile)
    {
        try
        {
            await StartupCoreAsync(initialFile);
        }
        catch (Exception ex)
        {
            // Startup must never die on a bad session journal or file:
            // log it and continue to the start screen.
            ErrorLog.Append(ex, "StartupAsync");
        }
    }

    private async Task StartupCoreAsync(string? initialFile)
    {
        var previous = SessionStore.Load();
        if (SessionStore.NeedsRecovery(previous))
        {
            int count = (previous?.Entries ?? new List<SessionEntry>())
                .Count(e => e != null && File.Exists(e.Path));
            var answer = MessageBox.Show(this,
                $"AnyInk did not close properly last time (crash or power cut).\n" +
                $"Restore the previous library ({count} file(s)) with annotations?\n\n" +
                "আগের library annotation-সহ ফিরিয়ে আনবেন?",
                "Recover session", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Yes)
            {
                foreach (var e in (previous?.Entries ?? new List<SessionEntry>())
                             .Where(e => e != null && File.Exists(e.Path)))
                    _library.Add(new LibraryEntry { Path = e.Path, Page = e.Page, Visited = true, SelectMode = _librarySelectMode });
                UpdateLibraryTitle();
                RefreshBadgesAsync();
                var active = _library.FirstOrDefault(e =>
                    string.Equals(e.Path, previous?.ActivePath, StringComparison.OrdinalIgnoreCase))
                    ?? _library.FirstOrDefault();
                if (active != null) await ActivateEntryAsync(active);
            }
        }

        SaveSession(); // running now: CleanShutdown = false until normal close

        if (!string.IsNullOrEmpty(initialFile) && File.Exists(initialFile))
            await AddPathsAsync(new[] { initialFile }, recursiveFolders: false, activate: true);
    }

    // ----- Session journal -----

    private void SaveSession(bool cleanShutdown = false)
    {
        if (_activeEntry != null) _activeEntry.Page = _page;
        SessionStore.Save(new SessionData
        {
            CleanShutdown = cleanShutdown,
            ActivePath = _activeEntry?.Path,
            Entries = _library.Select(e => new SessionEntry { Path = e.Path, Page = e.Page }).ToList()
        });
    }

    private void ScheduleSessionSave()
    {
        _sessionTimer?.Stop();
        _sessionTimer?.Start();
    }

    /// <summary>True while App is fatally closing: OnClosing must
    /// not prompt for .ink save (that would cancel the close and
    /// leave a faulting app running) and must keep the session
    /// journal CleanShutdown=false so recovery is offered next start.
    /// Annotations are already autosaved by EmergencySave.</summary>
    private bool _emergencyClosing;
    internal bool EmergencyClosing => _emergencyClosing;

    internal void PrepareEmergencyClose()
    {
        _emergencyClosing = true;
        _allowAppClose = true;
    }

    /// <summary>Final autosave + session write; called on close and on unhandled exceptions.</summary>
    public void EmergencySave()
    {
        try { SaveCurrentSync(); }
        catch (Exception ex) { ErrorLog.Append(ex, "EmergencySave:autosave"); }
        try { SaveSession(cleanShutdown: false); }
        catch (Exception ex) { ErrorLog.Append(ex, "EmergencySave:session"); }
    }

    // Background autosave (audit H3): serialize+write off the UI
    // thread, single-flight, coalescing to the latest snapshot.
    // Every snapshot gets a monotonic sequence number; writers hold
    // _autosaveWriteGate around AnnotationStore.Save (shared .tmp/.bak
    // paths) and skip any job a newer save has already superseded, so
    // a slow background write can never overwrite a sync save.
    private readonly object _autosaveLock = new();
    private readonly object _autosaveWriteGate = new();
    private Task? _autosaveTask;
    private long _autosaveSeq;
    private long _autosaveWrittenSeq;
    // Pending job holds REFERENCES only (phase 3): the heavy deep
    // clone of every stroke point used to run on the UI thread in
    // SaveCurrentBackground, felt as a click/tool hitch on dense
    // pages. Now the UI copies two reference arrays (cheap) and
    // DrainAutosave deep-clones on its background thread.
    private (long Seq, string Path, Models.Stroke[] Strokes,
             Models.PageEntry[] Pages, int Count)? _autosavePending;

    private void SaveCurrentBackground()
    {
        if (_doc == null || string.IsNullOrEmpty(_doc.SourcePath)) return;
        var strokes = (_strokes ?? new List<Models.Stroke>()).ToArray();
        var pages = _pages.ToArray();
        if (_activeEntry != null)
        {
            _activeEntry.Page = _page;
            _activeEntry.HasAnnotations = strokes.Length > 0 ||
                Models.PageSequence.IsModified(pages, _doc.PageCount);
        }
        string path = _activeTab?.ProjectPath ?? _doc.SourcePath;
        int count = _doc.PageCount;
        lock (_autosaveLock)
        {
            _autosavePending = (++_autosaveSeq, path, strokes, pages, count);
            _autosaveTask ??= Task.Run(DrainAutosave);
        }
    }

    private void DrainAutosave()
    {
        while (true)
        {
            (long Seq, string Path, Models.Stroke[] Strokes,
             Models.PageEntry[] Pages, int Count) job;
            lock (_autosaveLock)
            {
                if (_autosavePending == null) { _autosaveTask = null; return; }
                job = _autosavePending.Value;
                _autosavePending = null;
                if (job.Seq <= _autosaveWrittenSeq) continue; // superseded
            }
            try
            {
                // Deep clone HERE, off the UI thread (phase 3), and
                // outside the write gate so a sync close-save is
                // never blocked behind cloning. The UI may mutate a
                // stroke mid-clone (selection move): worst case this
                // best-effort snapshot is a hair stale or the clone
                // throws and the job is skipped — the mutation
                // itself schedules a newer autosave, and the sync
                // close-save remains exact.
                var strokes = job.Strokes.Select(s => s.Clone()).ToList();
                var pages = job.Pages.Select(p => p.Clone()).ToList();
                lock (_autosaveWriteGate)
                {
                    // A sync save (or a newer job) may have written while
                    // this worker waited for the gate: never let an older
                    // snapshot land after a newer one.
                    lock (_autosaveLock)
                        if (job.Seq <= _autosaveWrittenSeq) continue;
                    // Phase-1 split: background autosave runs in
                    // the worker process; any worker problem falls
                    // back to the exact in-process save below.
                    if (!Services.BackendWorker.TryAutosave(
                            job.Path, strokes, pages, job.Count))
                        AnnotationStore.Save(job.Path, strokes, pages, job.Count);
                    lock (_autosaveLock)
                        if (job.Seq > _autosaveWrittenSeq) _autosaveWrittenSeq = job.Seq;
                }
            }
            catch (Exception ex)
            {
                // Never let one failed write kill the drain loop (a dead
                // task used to stop autosave for the rest of the session).
                ErrorLog.Append(ex, "DrainAutosave");
                lock (_autosaveLock)
                    if (job.Seq > _autosaveWrittenSeq) _autosaveWrittenSeq = job.Seq;
            }
        }
    }

    private void SaveCurrentSync()
    {
        Canvas?.FlushEraseAndFinalize();
        // Flush: snapshot the current state, then write it under the
        // same write gate as the background drain. The pending flag is
        // cleared and the sequence advanced first, so an unstarted
        // background job is skipped instead of racing (and an in-flight
        // one finishes before this newer write begins, never after).
        if (_doc == null || string.IsNullOrEmpty(_doc.SourcePath)) return;
        // Untouched document (no ink, unmodified sequence, no
        // pending background job): nothing to write. The clone +
        // fsync on every file switch was pure open delay.
        if ((_strokes?.Count ?? 0) == 0 && !_autosaveTimer.IsEnabled &&
            !Models.PageSequence.IsModified(_pages, _doc.PageCount))
        {
            lock (_autosaveLock)
                if (_autosavePending == null) return;
        }
        var strokes = (_strokes ?? new List<Models.Stroke>()).Select(s => s.Clone()).ToList();
        var pages = _pages.Select(p => p.Clone()).ToList();
        string path = _activeTab?.ProjectPath ?? _doc.SourcePath;
        int count = _doc.PageCount;
        long seq;
        lock (_autosaveLock)
        {
            _autosavePending = null;
            seq = ++_autosaveSeq;
        }
        lock (_autosaveWriteGate)
        {
            AnnotationStore.Save(path, strokes, pages, count);
            lock (_autosaveLock)
                if (seq > _autosaveWrittenSeq) _autosaveWrittenSeq = seq;
        }
        if (_activeEntry != null)
        {
            _activeEntry.Page = _page;
            _activeEntry.HasAnnotations = strokes.Count > 0 ||
                Models.PageSequence.IsModified(pages, count);
        }
    }

    // ----- Import -----

    private async Task AddPathsAsync(IEnumerable<string>? paths, bool recursiveFolders, bool activate)
    {
        var pathList = (paths ?? Enumerable.Empty<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (pathList.Count == 0) return;
        // .ink projects open as tabs directly (never library entries:
        // the embedded document + editable ink live in the project).
        var projectPaths = pathList
            .Where(p => ProjectFile.IsProjectPath(p) && File.Exists(p))
            .ToList();
        if (projectPaths.Count > 0)
        {
            pathList = pathList.Except(projectPaths).ToList();
            foreach (string project in projectPaths)
                await OpenProjectAsync(project);
            if (pathList.Count == 0) return;
        }
        var existing = _library.Select(e => e.Path).ToList();
        SetBusy(true, "Importing...");
        List<string> newFiles;
        try
        {
            newFiles = await Task.Run(() =>
                LibraryLogic.ExpandPaths(pathList, recursiveFolders, existing));
        }
        finally { SetBusy(false); }

        var added = new List<LibraryEntry>();
        foreach (string file in newFiles)
        {
            var entry = new LibraryEntry { Path = file, SelectMode = _librarySelectMode };
            _library.Add(entry);
            added.Add(entry);
        }
        UpdateLibraryTitle();
        SaveSession();

        if (activate)
        {
            // Activate the first newly added file, or the already-known one.
            var target = added.FirstOrDefault()
                ?? _library.FirstOrDefault(e => pathList.Any(p =>
                    string.Equals(Path.GetFullPath(p), e.Path, StringComparison.OrdinalIgnoreCase)));
            if (target != null) await ActivateEntryAsync(target);
        }
        else if (added.Count > 0 && _doc == null)
        {
            await ActivateEntryAsync(added[0]);
        }
        // Badge scan (disk head-read per library entry) after the
        // file is open, never competing with first-page render.
        RefreshBadgesAsync();
    }

    private int _badgeGeneration;
    private string _libraryQuery = "";
    private DispatcherTimer? _librarySearchTimer;

    private void RefreshBadgesAsync()
    {
        // Single-flight by generation: a slow older scan must
        // never overwrite a newer one's results, and UI updates
        // batch into one dispatch for changed badges only.
        int generation = ++_badgeGeneration;
        var entries = _library.ToList();
        _ = Task.Run(() =>
        {
            var changed = new List<(LibraryEntry Entry, bool Has)>();
            foreach (var entry in entries)
            {
                if (generation != _badgeGeneration) return;
                bool has = AnnotationStore.HasAnnotations(entry.Path);
                if (entry.HasAnnotations != has)
                    changed.Add((entry, has));
            }
            if (changed.Count == 0 || generation != _badgeGeneration)
                return;
            Dispatcher.BeginInvoke(() =>
            {
                if (generation != _badgeGeneration) return;
                foreach (var (entry, has) in changed)
                    entry.HasAnnotations = has;
            });
        });
    }

    private void UpdateLibraryTitle()
    {
        LibraryTitle.Text = _library.Count == 0 ? "Library" : $"Library · {_library.Count} file(s)";
        LibraryBtnText.Text = _library.Count == 0 ? "Library" : $"Library ({_library.Count})";
    }

    private async void ImportFolder_Click(object sender, RoutedEventArgs e)
    {
        try { await ImportFolder_ClickAsync(); }
        catch (Exception ex) { ErrorLog.Append(ex, "ImportFolder_Click"); }
    }

    private async Task ImportFolder_ClickAsync()
    {
        var dialog = new OpenFolderDialog { Title = "Import folder of PDFs / images" };
        if (dialog.ShowDialog(this) != true) return;
        bool recursive = RecursiveCheck.IsChecked == true;
        int before = _library.Count;
        await AddPathsAsync(new[] { dialog.FolderName }, recursive, activate: false);
        int addedCount = _library.Count - before;
        LibraryPanel.Visibility = Visibility.Visible;
        MessageBox.Show(this,
            addedCount > 0
                ? $"Imported {addedCount} file(s). Library now holds {_library.Count} file(s)."
                : "No new PDF/image files found in that folder.",
            "AnyInk", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ----- Switching documents -----

    private async Task ActivateEntryAsync(LibraryEntry? entry)
    {
        if (entry == null || string.IsNullOrWhiteSpace(entry.Path) || _closing) return;
        if (ReferenceEquals(entry, _activeEntry) && _doc != null) return;
        // Already open in a tab: activate it (page/zoom/undo intact)
        // instead of reloading the document.
        if (FindTabFor(entry.Path) is { } openTab)
        {
            openTab.Entry = entry;
            await ActivateTabAsync(openTab);
            return;
        }
        SaveCurrentSync(); // never lose the outgoing document's ink

        SetBusy(true, "Opening " + entry.Name + "...");
        try
        {
            var (doc, loaded) = await Task.Run(() =>
            {
                string ext = Path.GetExtension(entry.Path).ToLowerInvariant();
                var opened = ext == ".pdf"
                    ? DocumentService.OpenPdf(entry.Path, File.ReadAllBytes(entry.Path), entry.Name)
                    : ext == ".pptx"
                        ? DocumentService.OpenPptx(entry.Path, entry.Name)
                        : DocumentService.OpenImage(entry.Path);
                // Autosave parse also off the UI thread.
                return (opened, AnnotationStore.LoadDocument(entry.Path, opened.OriginalSizes));
            });

            bool firstVisit = !entry.Visited;
            entry.Visited = true;
            CaptureActiveTab(); // outgoing tab keeps its state
            var tab = new DocumentTab
            {
                Doc = doc,
                Pages = loaded.Pages,
                Strokes = loaded.Strokes,
                Page = Math.Clamp(entry.Page, 0,
                                  Math.Max(0, loaded.Pages.Count - 1)),
                Entry = entry,
                SourceName = entry.Name,
            };
            _tabs.Add(tab);
            _activeTab = tab;
            ClearRenderCache(); // cache belongs to the outgoing document
            LoadTabFields(tab);
            entry.HasAnnotations = _strokes.Count > 0 ||
                Models.PageSequence.IsModified(_pages, doc.PageCount);
            _thumbCts?.Cancel();
            _thumbsLoaded = false;

            Title = doc.DisplayName + " — AnyInk";
            StartScreen.Visibility = Visibility.Collapsed;
            CloseFileBtn.Visibility = Visibility.Visible;
            ExportPdfBtn.IsEnabled = true;
            if (ExportPdfMenuBtn != null) ExportPdfMenuBtn.IsEnabled = true;
            ExportPngBtn.IsEnabled = true;
            
            
            if (AddPageToolbarBtn != null) AddPageToolbarBtn.IsEnabled = true;
            ThumbsPanel.Visibility = Visibility.Collapsed;
            ClosePopovers();
            // Thumbnails deferred until after first page shows:
            // building 500 ThumbItems on the UI thread sat in
            // front of the first render (panel is collapsed).
            UpdatePageUi();
            UpdateUndoButtons();
            UpdateDocButtons();
            SyncLibrarySelection();
            RefreshTabBar(revealOpen: true);

            // Previous document stays displayed until this one's first
            // bitmap is ready, then swaps instantly — no white screen.
            // First open: Fit Width once, applied at swap time. Later
            // switches keep zoom/position exactly (no refit).
            _fitWidthOnNextSwap = firstVisit;
            Canvas.PageSwapPending = true;
            await RenderCurrentPageAsync();
            _ = Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Background,
                () => { if (ReferenceEquals(doc, _doc)) BuildThumbnails(); });

            // Suggestion banner when previous annotation came back.
            RestoreBanner.Visibility =
                entry.HasAnnotations && !_fullscreen && !_bannerDismissed.Contains(entry.Path)
                    ? Visibility.Visible
                    : Visibility.Collapsed;

            SaveSession();
        }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "ActivateEntryAsync");
            if (!_closing)
                MessageBox.Show(this, "Could not open this file.\n\n" + ex.Message,
                    "AnyInk", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { SetBusy(false); }
    }

    private void SyncLibrarySelection()
    {
        if (LibraryList == null) return;
        _suppressLibrarySelection = true;
        try
        {
            LibraryList.SelectedItem = _activeEntry; // null clears selection
            if (_activeEntry != null) LibraryList.ScrollIntoView(_activeEntry);
        }
        finally
        {
            _suppressLibrarySelection = false;
        }
    }

    private async void LibraryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try { await LibraryList_SelectionChangedAsync(); }
        catch (Exception ex)
        { ErrorLog.Append(ex, "LibraryList_SelectionChanged"); }
    }

    private async Task LibraryList_SelectionChangedAsync()
    {
        if (_suppressLibrarySelection) return;
        // Multi-select gestures toggle checkmarks only; no activation.
        if (_librarySelectMode ||
            (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0)
            return;
        if (LibraryList.SelectedItem is LibraryEntry entry)
            await ActivateEntryAsync(entry);
    }

    private void Library_Click(object sender, RoutedEventArgs e)
    {
        LibraryPanel.Visibility = LibraryPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
        if (LibraryPanel.Visibility == Visibility.Visible)
            RefreshBadgesAsync();
    }

    private void LibrarySearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        // Debounce: refreshing the whole 500-entry view on every
        // keystroke lagged typing on weak PCs.
        _librarySearchTimer ??= new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(160)
        };
        _librarySearchTimer.Stop();
        _librarySearchTimer.Tick -= LibrarySearchDebounced;
        _librarySearchTimer.Tick += LibrarySearchDebounced;
        _librarySearchTimer.Start();
    }

    private void LibrarySearchDebounced(object? sender, EventArgs e)
    {
        _librarySearchTimer?.Stop();
        string q = LibrarySearch.Text.Trim();
        if (q == _libraryQuery) return;
        _libraryQuery = q;
        CollectionViewSource.GetDefaultView(_library).Refresh();
    }

    /// <summary>Trash / colour icon tap on the selected thumbnail
    /// (attached handler; Tag = "trash:{index}" or "colour:{index}").</summary>
    private void ThumbAction_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not Button { Tag: string tag }) return;
        var parts = tag.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[1], out int index)) return;
        e.Handled = true;
        if (parts[0] == "trash") DeletePageAt(index);
        else if (parts[0] == "colour") OpenPageColour(index);
    }

    private async void LibraryRemove_Click(object sender, RoutedEventArgs e)
    {
        try { await LibraryRemove_ClickAsync(e); }
        catch (Exception ex) { ErrorLog.Append(ex, "LibraryRemove_Click"); }
    }

    private async Task LibraryRemove_ClickAsync(RoutedEventArgs e)
    {
        // Attached handler on LibraryList: the button is e.OriginalSource.
        // Visible per-item icon buttons: copy|path / loc|path; bare
        // path = remove. One click, no right-click menu needed.
        if (e.OriginalSource is not Button { Tag: string tag }) return;
        e.Handled = true;
        if (tag.StartsWith("copy|", StringComparison.Ordinal))
        {
            try { Clipboard.SetText(tag[5..]); }
            catch (Exception ex) { Services.ErrorLog.Append(ex, "CopyFilePath"); }
            return;
        }
        if (tag.StartsWith("loc|", StringComparison.Ordinal))
        {
            try
            {
                System.Diagnostics.Process.Start(new
                    System.Diagnostics.ProcessStartInfo("explorer.exe",
                        "/select,\"" + tag[4..] + "\"")
                    { UseShellExecute = true });
            }
            catch (Exception ex)
            { Services.ErrorLog.Append(ex, "OpenFileLocation"); }
            return;
        }
        string path = tag;
        var entry = _library.FirstOrDefault(x =>
            string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
        if (entry == null) return;
        await RemoveLibraryEntriesAsync(new[] { entry });
    }

    /// <summary>
    /// Removes entries from the library only: files on disk and their
    /// annotation autosaves are untouched. If the open file is among
    /// them, the next remaining file opens (or the start screen).
    /// </summary>
    private async Task RemoveLibraryEntriesAsync(IReadOnlyList<LibraryEntry> entries)
    {
        if (entries.Count == 0) return;
        bool activeRemoved = _activeEntry != null && entries.Contains(_activeEntry);
        if (activeRemoved) SaveCurrentSync();
        // Tabs of removed files close too (autosaved; files stay on disk).
        foreach (var tab in _tabs
                     .Where(t => t.Entry != null && entries.Contains(t.Entry) &&
                                 !ReferenceEquals(t, _activeTab))
                     .ToList())
        {
            AnnotationStore.Save(tab.Doc.SourcePath, tab.Strokes,
                                 tab.Pages, tab.Doc.PageCount);
            _tabs.Remove(tab);
        }
        if (activeRemoved && _activeTab != null &&
            _activeTab.Entry != null && entries.Contains(_activeTab.Entry))
        {
            _tabs.Remove(_activeTab);
            _activeTab = null;
        }
        foreach (var entry in entries)
        {
            entry.IsChecked = false;
            _library.Remove(entry);
        }
        UpdateLibraryTitle();
        UpdateLibraryHeader();
        SaveSession();

        if (!activeRemoved) { RefreshTabBar(); return; }
        _activeEntry = null;
        _page = 0;
        _doc = null;
        _pages = new List<Models.PageEntry>();
        _strokes = new List<Models.Stroke>();
        if (_tabs.Count > 0)
        {
            // Other tabs remain: land on the nearest one.
            await ActivateTabAsync(_tabs[^1]);
            return;
        }
        var next = _library.FirstOrDefault();
        if (next != null)
            await ActivateEntryAsync(next);
        else
            ShowStartScreen();
    }

    // ----- Close current file (back to start, app stays open) -----

    private void CloseFile_Click(object sender, RoutedEventArgs e) => CloseCurrentFile();

    /// <summary>
    /// Closes the open file and returns to the start screen. Annotations
    /// are autosaved first; the file stays in the library list so it can
    /// be reopened with one click — closing is not removing.
    /// </summary>
    private void CloseCurrentFile()
    {
        if (_doc == null) return;
        if (_activeTab != null)
        {
            // Close = close the active tab (neighbour tab activates,
            // or the start screen when it was the only one).
            _ = CloseTabAsync(_activeTab);
            return;
        }
        if (_fullscreen) ToggleFullscreen(); // start screen is a windowed view
        SaveCurrentSync(); // ink is safe before the view goes away
        _autosaveTimer.Stop();
        _renderTimer.Stop();
        _renderCts?.Cancel();
        _prefetchCts?.Cancel();
        _activeEntry = null;
        _page = 0;
        _doc = null;
        _pages = new List<Models.PageEntry>();
        _strokes = new List<Models.Stroke>();
        _undo.Clear();
        _redo.Clear();
        UpdateUndoButtons();
        ShowStartScreen();
        if (_library.Count > 0)
            LibraryPanel.Visibility = Visibility.Visible; // pick the next file
        SaveSession(); // no active file in the journal now
    }

    private void ShowStartScreen()
    {
        _thumbCts?.Cancel();
        _thumbsLoaded = false;
        ClearRenderCache();
        _displayedDoc = null;
        _displayedPageId = null;
        Canvas.SetPage(null, new Size(0, 0), Array.Empty<Models.Stroke>());
        StartScreen.Visibility = Visibility.Visible;
        CloseFileBtn.Visibility = Visibility.Collapsed;
        RestoreBanner.Visibility = Visibility.Collapsed;
        ThumbsPanel.Visibility = Visibility.Collapsed;
        ClosePopovers();
        Title = "AnyInk";
        ExportPdfBtn.IsEnabled = false;
        if (ExportPdfMenuBtn != null) ExportPdfMenuBtn.IsEnabled = false;
        ExportPngBtn.IsEnabled = false;
        
        
        if (AddPageToolbarBtn != null) AddPageToolbarBtn.IsEnabled = false;
        // No document: just clear stale thumbnails, never rebuild them.
        _thumbs.Clear();
        if (ThumbsList != null) ThumbsList.ItemsSource = _thumbs;
        UpdatePageUi();
        UpdateDocButtons();
        SyncLibrarySelection();
        RefreshTabBar();
    }

    /// <summary>Library item context menu: close that file if it is open
    /// (it stays in the library). The menu itself is built in InitLibrary;
    /// here we only record which entry was right-clicked.</summary>
    private void LibraryList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        _contextEntry = item?.DataContext as LibraryEntry;
        if (_contextEntry == null)
        {
            e.Handled = true; // right-click on empty list area: no menu
            return;
        }
        if (_contextCloseItem != null)
            _contextCloseItem.IsEnabled =
                _contextEntry != null && FindTabFor(_contextEntry.Path) != null;
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node != null)
        {
            if (node is T match) return match;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    // ----- Restored-annotation banner -----

    private void BannerExport_Click(object sender, RoutedEventArgs e)
    {
        RestoreBanner.Visibility = Visibility.Collapsed;
        if (_activeEntry != null) _bannerDismissed.Add(_activeEntry.Path);
        ExportPdf_Click(sender, e);
    }

    private void BannerLater_Click(object sender, RoutedEventArgs e)
    {
        RestoreBanner.Visibility = Visibility.Collapsed;
        if (_activeEntry != null) _bannerDismissed.Add(_activeEntry.Path);
    }

    // ----- Batch export: one file at a time, never all in memory -----

    private void BatchCancel_Click(object sender, RoutedEventArgs e) => _batchCts?.Cancel();

    private async void ExportAll_Click(object sender, RoutedEventArgs e)
    {
        try { await ExportAll_ClickAsync(); }
        catch (Exception ex) { ErrorLog.Append(ex, "ExportAll_Click"); }
    }

    private async Task ExportAll_ClickAsync()
    {
        if (_library.Count == 0)
        {
            MessageBox.Show(this, "The library is empty. Add files or import a folder first.",
                "AnyInk", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new OpenFolderDialog { Title = "Export all annotated files to folder" };
        if (dialog.ShowDialog(this) != true) return;
        string outputFolder = dialog.FolderName;

        SaveCurrentSync();
        var entries = _library.ToList();
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int exported = 0, skipped = 0;
        bool cancelled = false;
        var failures = new List<string>();

        _batchCts = new CancellationTokenSource();
        var token = _batchCts.Token;
        BatchOverlay.Visibility = Visibility.Visible;
        ExportAllBtn.IsEnabled = false;
        try
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (token.IsCancellationRequested) { cancelled = true; break; }
                var entry = entries[i];
                BatchText.Text = $"{i + 1} / {entries.Count} · {entry.Name}";
                BatchBar.Value = entries.Count == 0 ? 100 : (double)i / entries.Count * 100;

                bool isActive = ReferenceEquals(entry, _activeEntry);
                if (!isActive && !AnnotationStore.HasAnnotations(entry.Path))
                {
                    skipped++;
                    continue;
                }
                try
                {
                    string output = LibraryLogic.BatchOutputPath(outputFolder, entry.Path, claimed);
                    // Deep clone like single export: the UI stays live
                    // while ExportPdf runs on the worker and may mutate
                    // the active strokes/pages.
                    var activeStrokes = isActive
                        ? _strokes.Select(s => s.Clone()).ToList() : null;
                    var activePages = isActive
                        ? _pages.Select(p => p.Clone()).ToList() : null;
                    await Task.Run(() =>
                    {
                        string ext = Path.GetExtension(entry.Path).ToLowerInvariant();
                        var doc = ext == ".pdf"
                            ? DocumentService.OpenPdf(entry.Path, File.ReadAllBytes(entry.Path), entry.Name)
                            : ext == ".pptx"
                                ? DocumentService.OpenPptx(entry.Path, entry.Name)
                                : DocumentService.OpenImage(entry.Path);
                        var loaded = activeStrokes != null && activePages != null
                            ? new LoadedAnnotations(activePages, activeStrokes)
                            : AnnotationStore.LoadDocument(entry.Path, doc.OriginalSizes);
                        bool modified = Models.PageSequence.IsModified(
                            loaded.Pages, doc.PageCount);
                        if (loaded.Strokes.Count == 0 && !modified)
                            throw new InvalidOperationException("no annotations");
                        if (!Services.BackendWorker.TryExportPdf(
                                doc, loaded.Pages, loaded.Strokes, output))
                            ExportService.ExportPdf(doc, loaded.Pages, loaded.Strokes, output);
                        // doc (with its bytes) goes out of scope here: one at a time.
                    }, token);
                    exported++;
                }
                catch (OperationCanceledException) { cancelled = true; break; }
                catch (Exception ex)
                {
                    if (ex.Message == "no annotations") skipped++;
                    else failures.Add($"{entry.Name}: {ex.Message}");
                }
            }
            BatchBar.Value = 100;
        }
        finally
        {
            BatchOverlay.Visibility = Visibility.Collapsed;
            ExportAllBtn.IsEnabled = true;
            _batchCts.Dispose();
            _batchCts = null;
        }

        string summary =
            $"Exported: {exported}\nSkipped (no annotation): {skipped}\nFailed: {failures.Count}\n\n" +
            $"Folder: {outputFolder}";
        if (failures.Count > 0)
            summary += "\n\n" + string.Join("\n", failures.Take(12)) +
                       (failures.Count > 12 ? $"\n... and {failures.Count - 12} more" : "");
        if (cancelled)
            summary = "Export cancelled.\n\n" + summary;
        MessageBox.Show(this, summary, "Export all annotated",
            MessageBoxButton.OK,
            failures.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    // ----- Go to slide / page slider -----

    private void PageSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSlider || _doc == null) return;
        int target = (int)Math.Round(e.NewValue) - 1;
        // Slide changer: a step continues flush (next top / prev
        // bottom); a jump lands at the chosen page's top.
        GoToPage(target, Models.ViewGeometry.EntryDirectionFor(_page, target));
    }

    // In-app numeric keypad: tapping the thumbnail page-number box
    // (or Go, or Ctrl+G) opens big touch keys inside the app, so
    // fullscreen smartboard use never depends on the Windows touch
    // keyboard appearing. Physical keyboard digits work too.
    private string _keypadEntry = "";
    private bool _keypadFresh = true;

    private void InitKeypad()
    {
        if (KeypadPanel == null || KeypadPanel.Children.Count > 0) return;
        foreach (string key in new[]
                 { "1", "2", "3", "4", "5", "6", "7", "8", "9",
                   "Clear", "0", "\u232b" })
        {
            var button = new Button
            {
                Style = (Style)Application.Current.Resources["LabelButton"],
                Content = key,
                FontSize = key.Length > 1 ? 14 : 22,
                FontWeight = FontWeights.Bold,
                MinHeight = 60,
                Margin = new Thickness(3),
                ToolTip = key switch
                {
                    "Clear" => "Clear the number",
                    "\u232b" => "Backspace",
                    _ => "Slide number digit " + key
                }
            };
            string captured = key;
            button.Click += (_, _) => KeypadPress(captured);
            KeypadPanel.Children.Add(button);
        }
    }

    private void KeypadPress(string key)
    {
        switch (key)
        {
            case "Clear":
                (_keypadEntry, _keypadFresh) = Models.KeypadLogic.PressClear();
                break;
            case "\u232b":
                (_keypadEntry, _keypadFresh) =
                    Models.KeypadLogic.PressBackspace(_keypadEntry, _keypadFresh);
                break;
            default:
                if (key.Length == 1)
                    (_keypadEntry, _keypadFresh) = Models.KeypadLogic.PressDigit(
                        _keypadEntry, _keypadFresh, key[0]);
                break;
        }
        UpdateKeypadDisplay();
    }

    private void UpdateKeypadDisplay()
    {
        if (GoToDisplay != null)
            GoToDisplay.Text = _keypadEntry.Length > 0 ? _keypadEntry : "\u2013";
        if (GoToBox != null)
            GoToBox.Text = _keypadEntry;
    }

    /// <summary>Tapping the thumbnail page-number box opens the pad
    /// (mouse, stylus and finger all promote to this press).</summary>
    private void GoToBox_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        ShowGoToOverlay();
        e.Handled = true; // never focus a text box / summon OS keyboard
    }

    private void GoToBox_PreviewTouchDown(object sender, TouchEventArgs e)
    {
        ShowGoToOverlay();
        e.Handled = true; // finger tap: in-app pad, no OS keyboard
    }

    private void GoTo_Click(object sender, RoutedEventArgs e) => ShowGoToOverlay();

    private void GoToBig_Click(object sender, RoutedEventArgs e)
    {
        if (Models.KeypadLogic.TargetPage(_keypadEntry, LivePageCount) is { } target)
        {
            GoToOverlay.Visibility = Visibility.Collapsed;
            GoToPage(target, Models.ViewGeometry.EntryDirectionFor(_page, target));
        }
        // Empty entry: pad stays open, nothing to go to yet.
    }

    private void GoToCancel_Click(object sender, RoutedEventArgs e)
    {
        GoToOverlay.Visibility = Visibility.Collapsed;
        if (GoToBox != null) GoToBox.Text = (_page + 1).ToString();
    }

    private void ShowGoToOverlay()
    {
        if (_doc == null) return;
        InitKeypad();
        GoToLabel.Text = $"Go to slide (1\u2013{LivePageCount})";
        _keypadEntry = (_page + 1).ToString();
        _keypadFresh = true; // first digit replaces the current number
        UpdateKeypadDisplay();
        GoToOverlay.Visibility = Visibility.Visible;
    }

    /// <summary>Physical-keyboard entry while the pad is open
    /// (digits, backspace, Enter = Go, Escape = close). Returns true
    /// when the key was consumed. Called from Window_PreviewKeyDown.</summary>
    private bool KeypadKeyDown(Key key)
    {
        if (GoToOverlay?.Visibility != Visibility.Visible) return false;
        char? digit = key switch
        {
            >= Key.D0 and <= Key.D9 => (char)('0' + (key - Key.D0)),
            >= Key.NumPad0 and <= Key.NumPad9 => (char)('0' + (key - Key.NumPad0)),
            _ => null
        };
        if (digit is { } d) { KeypadPress(d.ToString()); return true; }
        switch (key)
        {
            case Key.Back: KeypadPress("\u232b"); return true;
            case Key.Delete: KeypadPress("Clear"); return true;
            case Key.Enter: GoToBig_Click(this, new RoutedEventArgs()); return true;
            case Key.Escape: GoToCancel_Click(this, new RoutedEventArgs()); return true;
            default: return false;
        }
    }

}
