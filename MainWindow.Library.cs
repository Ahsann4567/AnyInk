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
    // True while startup is rebuilding the previous session: journal
    // writes are suppressed so a crash mid-restore leaves the
    // original journal intact and recovery is offered again, instead
    // of a half-restored journal silently dropping the rest.
    private bool _restoringSession;
    // True once the update restart has journaled RestoreAfterUpdate:
    // every later journal write (above all OnClosing's clean-shutdown
    // write during the update shutdown) must preserve that flag, or
    // the relaunched app would see a clean close and reopen nothing.
    // Cleared only when the update restart fails and the app stays.
    private bool _updateRestoreJournaled;

    internal void ClearUpdateRestoreJournal() =>
        _updateRestoreJournaled = false;

    private LibraryEntry? _contextEntry;
    private MenuItem? _contextCloseItem;
    private int _thumbContextIndex = -1;

    /// <summary>Second-instance file forward (single-instance
    /// guard): open in this running copy instead of a rival
    /// process racing autosave/session files.</summary>
    public async Task OpenExternalFileAsync(string path)
    {
        if (File.Exists(path))
            await AddPathsAsync(new[] { path },
                                recursiveFolders: false, activate: true);
    }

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
            { DiagSvc.AppendError(ex, "LibraryContextClose"); }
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
            { DiagSvc.AppendError(ex, "OpenFileLocation"); }
        };
        var copyPathItem = new MenuItem { Header = "Copy file path" };
        copyPathItem.Click += (_, _) =>
        {
            if (_contextEntry == null) return;
            try { Clipboard.SetText(_contextEntry.Path); }
            catch (Exception ex)
            { DiagSvc.AppendError(ex, "CopyFilePath"); }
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
        ThumbsList.LostMouseCapture += (_, _) => ThumbDragEnd();
        ThumbsList.PreviewTouchDown += ThumbsList_PreviewTouchDown;
        ThumbsList.PreviewTouchMove += ThumbsList_PreviewTouchMove;
        ThumbsList.PreviewTouchUp += ThumbsList_PreviewTouchUp;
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
        _sessionTimer.Tick += (_, _) =>
        {
            _sessionTimer.Stop();
            if (InkSvc.ShouldDeferUiWork(
                    Models.WetInkSegmentLogic.UiWorkKind.Persistence,
                    inkActive: Canvas?.IsInkActive == true))
            {
                _sessionTimer.Interval = TimeSpan.FromMilliseconds(
                    InkSvc.DeferredUiRetryMs);
                _sessionTimer.Start();
                return;
            }
            _sessionTimer.Interval =
                TimeSpan.FromMilliseconds(600);
            SaveSession();
        };

        // Session restore deferred until after first paint:
        // the start screen shows at once, restore/initial-file
        // work runs at Background priority behind it.
        ContentRendered += (_, _) =>
            _ = Dispatcher.BeginInvoke(
                DispatcherPriority.Background, async () =>
            {
                try { await StartupAsync(initialFile); }
                catch (Exception ex)
                { DiagSvc.AppendError(ex, "Loaded:Startup"); }
            });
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
            DiagSvc.AppendError(ex, "StartupAsync");
        }
    }

    private async Task StartupCoreAsync(string? initialFile)
    {
        double phaseStart = Models.AppStartupClock.ElapsedMs;
        var previous = SessionSvc.Load();
        DiagSvc.Phase(true, "sessionLoad",
            Models.AppStartupClock.ElapsedMs - phaseStart);
        phaseStart = Models.AppStartupClock.ElapsedMs;
        bool restored = false;
        if (SessionSvc.ShouldRestoreAfterUpdate(previous))
        {
            // Update restart: reopen the same tabs silently — the
            // teacher asked for the update, not for a crash prompt.
            restored = await RestoreSessionAsync(previous!);
        }
        else if (SessionSvc.NeedsRecovery(previous))
        {
            int tabCount = SessionSvc.RestorableTabs(previous).Count;
            int fileCount = (previous?.Entries ?? new List<SessionEntry>())
                .Count(e => e != null && File.Exists(e.Path));
            string what = tabCount > 0
                ? $"Restore the previous session ({tabCount} open tab(s), " +
                  $"{fileCount} library file(s)) with annotations?"
                : $"Restore the previous library ({fileCount} file(s)) " +
                  "with annotations?";
            var answer = MessageBox.Show(this,
                "AnyInk did not close properly last time (crash or power cut).\n" +
                what + "\n\n" +
                "আগের library annotation-সহ ফিরিয়ে আনবেন?",
                "Recover session", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Yes)
                restored = await RestoreSessionAsync(previous!);
            // No: the journal is replaced below; annotations stay in
            // their autosaves and return when a file is reopened.
        }

        if (restored)
            DiagSvc.Phase(true, "sessionRestore",
                Models.AppStartupClock.ElapsedMs - phaseStart);
        SaveSession(); // running now: CleanShutdown = false until normal close

        if (!string.IsNullOrEmpty(initialFile) && File.Exists(initialFile))
        {
            // Already reopened by the restore (update relaunch arg):
            // keep the restored active tab instead of switching to
            // this file or opening a duplicate tab.
            string initialFull = Path.GetFullPath(initialFile);
            bool alreadyOpen = restored && _tabs.Any(t =>
                string.Equals(t.ProjectPath, initialFull,
                    StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t.Entry?.Path, initialFull,
                    StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t.Doc.SourcePath, initialFull,
                    StringComparison.OrdinalIgnoreCase));
            if (!alreadyOpen)
            {
                double openStart = Models.AppStartupClock.ElapsedMs;
                await AddPathsAsync(new[] { initialFile },
                                    recursiveFolders: false, activate: true);
                DiagSvc.Phase(true, "initialFileOpen",
                    Models.AppStartupClock.ElapsedMs - openStart);
            }
        }
    }

    /// <summary>
    /// Rebuilds the journaled session: library entries first, then
    /// every open tab in order (library, project, blank), then the
    /// previously active tab is activated. Tabs are built without
    /// activating each one — no render/banner/dialog per tab, no
    /// duplicates (journal is de-duplicated and already-open tabs
    /// are reused), and one summary dialog covers anything that
    /// could not be reopened. Journal writes are suppressed until
    /// the restore finishes (see _restoringSession).
    /// </summary>
    private async Task<bool> RestoreSessionAsync(SessionData previous)
    {
        _restoringSession = true;
        SetBusy(true, "Restoring session...");
        var skipped = new List<string>();
        var notes = new List<string>();
        try
        {
            // Library first (existing entries win; journal tabs whose
            // file is missing from Entries still get their entry).
            foreach (var e in previous.Entries
                         .Where(e => File.Exists(e.Path)))
            {
                if (_library.Any(x => string.Equals(x.Path, e.Path,
                        StringComparison.OrdinalIgnoreCase))) continue;
                _library.Add(new LibraryEntry
                {
                    Path = e.Path, Page = e.Page, Visited = true,
                    SelectMode = _librarySelectMode,
                });
            }

            var journalTabs = SessionSvc.RestorableTabs(previous);
            // Which restored tab becomes active: the journaled active
            // tab when it survived, else the tab nearest its place.
            string? activeKey = previous.ActiveTabIndex >= 0 &&
                                previous.ActiveTabIndex < previous.Tabs.Count
                ? SessionSvc.TabKey(previous.Tabs[previous.ActiveTabIndex])
                : null;
            DocumentTab? activeTab = null;
            var restoredTabs = new List<DocumentTab>();

            foreach (var journal in journalTabs)
            {
                // De-duplication safety net (journal already deduped):
                // never open the same document twice.
                if (FindTabFor(journal.Path) is { } already)
                {
                    restoredTabs.Add(already);
                    if (SessionSvc.TabKey(journal) == activeKey)
                        activeTab = already;
                    continue;
                }
                try
                {
                    DocumentTab tab = journal.Kind switch
                    {
                        SessionTab.KindProject =>
                            await RestoreProjectTabAsync(journal, notes),
                        SessionTab.KindBlank =>
                            await LoadBlankTabAsync(journal),
                        _ => await LoadLibraryTabAsync(journal),
                    };
                    _tabs.Add(tab);
                    restoredTabs.Add(tab);
                    if (SessionSvc.TabKey(journal) == activeKey)
                        activeTab = tab;
                }
                catch (Exception ex)
                {
                    // One bad file must not lose the rest of the
                    // session; its annotations remain in autosave.
                    DiagSvc.AppendError(ex, "RestoreSession:" + journal.Path);
                    skipped.Add(Path.GetFileName(journal.Path));
                }
            }

            UpdateLibraryTitle();
            RefreshBadgesAsync();
            RefreshTabBar(revealOpen: true);

            if (restoredTabs.Count > 0)
            {
                activeTab ??= restoredTabs[Math.Clamp(
                    previous.ActiveTabIndex, 0, restoredTabs.Count - 1)];
                _activeTab = null; // force full activation path
                await ActivateTabAsync(activeTab);
            }
            else if (_library.Count > 0)
            {
                // Library restored but no tab was open: show it so
                // the next file is one click away.
                ShowStartScreen();
                LibraryPanel.Visibility = Visibility.Visible;
            }

            if (skipped.Count > 0 || notes.Count > 0)
            {
                string message = "";
                if (skipped.Count > 0)
                    message += "These files could not be reopened " +
                        "(missing or unreadable). Their annotations are " +
                        "still autosaved and will return if the file is " +
                        "opened again:\n" + string.Join("\n", skipped);
                if (notes.Count > 0)
                    message += (message.Length > 0 ? "\n\n" : "") +
                        "Project notes:\n" + string.Join("\n", notes);
                MessageBox.Show(this, message, "Recover session",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return true;
        }
        catch (Exception ex)
        {
            DiagSvc.AppendError(ex, "RestoreSessionAsync");
            return _tabs.Count > 0;
        }
        finally
        {
            _restoringSession = false;
            SetBusy(false);
        }
    }

    private async Task<DocumentTab> RestoreProjectTabAsync(
        SessionTab journal, List<string> notes)
    {
        var (tab, warnings) = await LoadProjectTabAsync(
            Path.GetFullPath(journal.Path));
        // Journal page/view are newer than the project manifest.
        ApplyJournalView(tab, journal);
        foreach (string warning in warnings)
            notes.Add(Path.GetFileName(journal.Path) + ": " + warning);
        return tab;
    }

    /// <summary>Rebuilds a library tab from its journal entry,
    /// reusing/creating its library entry. When the tab was saved
    /// as a project, the project-keyed autosave (where live edits
    /// went) wins over the source-keyed one.</summary>
    private async Task<DocumentTab> LoadLibraryTabAsync(SessionTab journal)
    {
        var entry = _library.FirstOrDefault(x => string.Equals(
            x.Path, journal.Path, StringComparison.OrdinalIgnoreCase));
        if (entry == null)
        {
            entry = new LibraryEntry
            {
                Path = journal.Path, Page = journal.Page, Visited = true,
                SelectMode = _librarySelectMode,
            };
            _library.Add(entry);
        }
        entry.Visited = true;
        var (doc, loaded) = await LoadLibraryDocumentAsync(
            entry, journal.ProjectPath);
        var tab = new DocumentTab
        {
            Doc = doc,
            Pages = loaded.Pages,
            Strokes = loaded.Strokes,
            Page = Math.Clamp(journal.Page, 0,
                              Math.Max(0, loaded.Pages.Count - 1)),
            Entry = entry,
            ProjectPath = journal.ProjectPath,
            // Dual autosave identity (project + source) may be
            // stale on restore: one write at close re-syncs both.
            AutosaveDirty = !string.IsNullOrWhiteSpace(journal.ProjectPath),
            SourceName = string.IsNullOrWhiteSpace(journal.SourceName)
                ? entry.Name : journal.SourceName,
        };
        ApplyJournalView(tab, journal);
        entry.Page = tab.Page;
        entry.HasAnnotations = tab.Strokes.Count > 0 ||
            Models.PageSequence.IsModified(tab.Pages, doc.PageCount);
        return tab;
    }

    /// <summary>Opens a library document + its autosave off the UI
    /// thread. With a project path, an existing project-keyed
    /// autosave wins (live edits autosave there after Save Project);
    /// otherwise the source-keyed autosave loads, as always.</summary>
    private static async Task<(OpenDocument Doc, LoadedAnnotations Loaded)>
        LoadLibraryDocumentAsync(LibraryEntry entry, string? projectPath)
    {
        return await Task.Run(() =>
        {
            string ext = Path.GetExtension(entry.Path).ToLowerInvariant();
            var opened = ext == ".pdf"
                ? Docs.OpenPdf(entry.Path,
                      File.ReadAllBytes(entry.Path), entry.Name)
                : ext == ".pptx"
                    ? Docs.OpenPptx(entry.Path, entry.Name)
                    : Docs.OpenImage(entry.Path);
            if (!string.IsNullOrWhiteSpace(projectPath) &&
                AutosaveSvc.TryLoadDocument(
                    projectPath, opened.OriginalSizes, out var projectInk))
                return (opened, projectInk);
            return (opened, AutosaveSvc.LoadDocument(
                entry.Path, opened.OriginalSizes));
        });
    }

    // ----- Session journal -----

    /// <summary>
    /// Journals the whole session: library, every open tab in order
    /// (library/project/blank), and which tab is active. Called on
    /// tab open/close/switch, page change (debounced), project save,
    /// library change, normal close (cleanShutdown), emergency close
    /// and update restart (restoreAfterUpdate) — so a crash, power
    /// cut or update at any point reopens exactly these tabs.
    /// Suppressed while a restore is rebuilding the session.
    /// </summary>
    // Session journal writes are serialised on a background
    // chain: capture is cheap UI work, fsync/replace is not and
    // must never sit on opening/tab-switch/close paths. Order is
    // preserved; close waits the chain before its final write.
    private readonly object _sessionWriteLock = new();
    private Task _sessionWriteChain = Task.CompletedTask;

    private void SaveSession(bool cleanShutdown = false,
                             bool restoreAfterUpdate = false,
                             bool sync = false)
    {
        var data = CaptureSessionData(cleanShutdown, restoreAfterUpdate);
        if (data == null) return;
        if (sync) { SessionSvc.Save(data); return; }
        lock (_sessionWriteLock)
        {
            _sessionWriteChain = _sessionWriteChain.ContinueWith(
                _ => SessionSvc.Save(data),
                TaskScheduler.Default);
        }
    }

    private Task SessionWritesDrained()
    {
        lock (_sessionWriteLock) return _sessionWriteChain;
    }

    /// <summary>UI-thread snapshot of the session journal; the disk
    /// write itself can run in the background (instant close).</summary>
    private SessionData? CaptureSessionData(bool cleanShutdown = false,
                             bool restoreAfterUpdate = false)
    {
        if (_restoringSession) return null;
        if (restoreAfterUpdate) _updateRestoreJournaled = true;
        else if (_updateRestoreJournaled)
        {
            // Shutdown writes after the update journal (OnClosing
            // clean-shutdown, emergency save, session timer) keep
            // the restore flag and stay unclean.
            restoreAfterUpdate = true;
            cleanShutdown = false;
        }
        if (_activeTab != null && _doc != null)
        {
            if (_tabActivationInProgress)
            {
                // Canvas still shows the outgoing tab: journal the
                // incoming tab's stored view, only page/mode are live.
                _activeTab.Page = _page;
                _activeTab.Mode = _mode;
                _activeTab.Entry = _activeEntry;
            }
            else CaptureActiveTab();
        }
        if (_activeEntry != null) _activeEntry.Page = _page;
        // Background tabs: their library entry page follows the tab.
        foreach (var tab in _tabs)
            if (tab.Entry != null) tab.Entry.Page = tab.Page;
        return new SessionData
        {
            CleanShutdown = cleanShutdown,
            RestoreAfterUpdate = restoreAfterUpdate,
            ActivePath = _activeEntry?.Path,
            Entries = _library.Select(e => new SessionEntry
                { Path = e.Path, Page = e.Page }).ToList(),
            Tabs = _tabs.Select(SessionTabFor).ToList(),
            ActiveTabIndex = _activeTab == null
                ? -1 : _tabs.IndexOf(_activeTab),
        };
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
        catch (Exception ex) { DiagSvc.AppendError(ex, "EmergencySave:autosave"); }
        try { SaveSession(cleanShutdown: false, sync: true); }
        catch (Exception ex) { DiagSvc.AppendError(ex, "EmergencySave:session"); }
    }

    // Background autosave (audit H3): serialize+write off the UI
    // thread, single-flight, coalescing to the latest snapshot.
    // Every snapshot gets a monotonic sequence number; writers hold
    // _autosaveWriteGate around AutosaveSvc.Save (shared .tmp/.bak
    // paths) and skip any job a newer save has already superseded, so
    // a slow background write can never overwrite a sync save.
    private readonly object _autosaveLock = new();
    private readonly object _autosaveWriteGate = new();
    private Task? _autosaveTask;
    private long _autosaveSeq;
    private long _autosaveWrittenSeq;
    // Changed-only close tracking: _inkChangeSeq bumps on every
    // ScheduleAutosave; _autosaveDirty clears only when a write
    // of the latest change succeeds.
    private long _inkChangeSeq;
    private long _autosaveSavedChangeSeq = -1;
    private volatile bool _autosaveDirty;
    // Data-safety honesty: true when the last autosave attempt
    // (after retries) failed. Close prompts must not claim ink is
    // autosaved while this is set.
    private volatile bool _autosaveFailed;
    private bool _autosaveFailureNotified;

    private System.Windows.Threading.DispatcherTimer?
        _autosaveWarnTimer;

    private void NoteAutosaveResult(bool ok, string context)
    {
        if (ok)
        {
            _autosaveFailed = false;
            _autosaveFailureNotified = false;
            try
            {
                if (Dispatcher.CheckAccess()) _autosaveWarnTimer?.Stop();
                else Dispatcher.BeginInvoke(() =>
                    _autosaveWarnTimer?.Stop());
            }
            catch { }
            return;
        }
        _autosaveFailed = true;
        DiagSvc.AppendInfo("Autosave failed: " + context, "Autosave");
        // Never interrupt annotation with a warning: resilient
        // retries/fallbacks keep running in the background, and
        // only if saving is STILL failing after a grace period —
        // and the hand is not writing — is the teacher told, once.
        // Close-time honesty (AutosaveAssurance) is unaffected.
        if (_autosaveFailureNotified) return;
        // NoteAutosaveResult runs on the drain thread too:
        // DispatcherTimer belongs to the UI thread.
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() =>
                NoteAutosaveResult(false, context));
            return;
        }
        _autosaveWarnTimer ??= new System.Windows.Threading.DispatcherTimer();
        _autosaveWarnTimer.Stop();
        _autosaveWarnTimer.Interval = TimeSpan.FromSeconds(45);
        _autosaveWarnTimer.Tick -= AutosaveWarnTick;
        _autosaveWarnTimer.Tick += AutosaveWarnTick;
        _autosaveWarnTimer.Start();
    }

    private void AutosaveWarnTick(object? sender, EventArgs e)
    {
        if (!_autosaveFailed || _autosaveFailureNotified)
        {
            _autosaveWarnTimer?.Stop();
            return;
        }
        if (Canvas?.IsInkActive == true)
        {
            // Hand is writing: defer, do not pop up mid-stroke.
            if (_autosaveWarnTimer != null)
                _autosaveWarnTimer.Interval = TimeSpan.FromSeconds(15);
            return;
        }
        _autosaveWarnTimer?.Stop();
        _autosaveFailureNotified = true;
        try
        {
            MessageBox.Show(this,
                "AnyInk could not autosave your annotations " +
                "(disk full or file locked?). Your ink is still " +
                "on screen — please save an .ink file or export " +
                "the annotated PDF before closing.\n\n" +
                "Autosave হয়নি। বন্ধ করার আগে .ink save বা PDF export করুন।",
                "AnyInk — autosave failed",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch { /* notification must never break saving */ }
    }

    private string AutosaveAssurance() => _autosaveFailed
        ? "WARNING: autosave FAILED — closing may lose these " +
          "annotations. Choose Yes to save an .ink file."
        : "Your annotations stay autosaved and will be " +
          "restored when you reopen this file.";

    private bool SaveTabAutosave(DocumentTab tab)
    {
        // Lazy batch tab never shown: its autosave on disk is
        // untouched; never write placeholder pages over it.
        if (tab.IsLazy) return true;
        // Changed-only: a clean tab's ink is already on disk.
        if (!tab.AutosaveDirty && !_autosaveFailed) return true;
        // A tab saved as a project has two autosave identities: live
        // edits autosave under the project path, reopening the source
        // file reads the source path. Write both on close paths so
        // neither reopen route can resurrect stale ink.
        bool ok = true;
        var saveSw = System.Diagnostics.Stopwatch.StartNew();
        var paths = new List<string> { tab.Doc.SourcePath };
        if (!string.IsNullOrWhiteSpace(tab.ProjectPath) &&
            !string.Equals(tab.ProjectPath, tab.Doc.SourcePath,
                StringComparison.OrdinalIgnoreCase))
            paths.Add(tab.ProjectPath);
        long seq;
        lock (_autosaveLock)
        {
            _autosavePending = null;
            seq = ++_autosaveSeq;
        }
        lock (_autosaveWriteGate)
        {
            foreach (string path in paths)
            {
                try
                {
                    ok = AutosaveSvc.Save(path, tab.Strokes,
                                              tab.Pages, tab.Doc.PageCount) && ok;
                }
                catch (Exception ex)
                { DiagSvc.AppendError(ex, "SaveTabAutosave"); ok = false; }
            }
            lock (_autosaveLock)
                if (ok && seq > _autosaveWrittenSeq)
                    _autosaveWrittenSeq = seq;
        }
        if (ok) tab.AutosaveDirty = false;
        DiagSvc.Autosave(ok,
            saveSw.Elapsed.TotalMilliseconds, tab.Strokes.Count, "tab");
        NoteAutosaveResult(ok, tab.Doc.DisplayName);
        return ok;
    }
    // Pending job holds REFERENCES only (phase 3): the heavy deep
    // clone of every stroke point used to run on the UI thread in
    // SaveCurrentBackground, felt as a click/tool hitch on dense
    // pages. Now the UI copies two reference arrays (cheap) and
    // DrainAutosave deep-clones on its background thread.
    private (long Seq, long ChangeSeq, string Path,
             Models.Stroke[] Strokes,
             Models.PageEntry[] Pages, int Count)? _autosavePending;

    private void SaveCurrentBackground()
    {
        if (_doc == null || string.IsNullOrEmpty(_doc.SourcePath)) return;
        // Changed-only: nothing changed since the last
        // successful write = no clone/serialise/fsync at all.
        if (!_autosaveDirty
            && Volatile.Read(ref _inkChangeSeq)
                == Volatile.Read(ref _autosaveSavedChangeSeq))
        {
            DiagSvc.Log("autosave",
                "skip reason=unchanged seq=" +
                Volatile.Read(ref _inkChangeSeq));
            return;
        }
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
            _autosavePending = (++_autosaveSeq,
                Volatile.Read(ref _inkChangeSeq),
                path, strokes, pages, count);
            _autosaveTask ??= Task.Run(DrainAutosave);
        }
    }

    private void DrainAutosave()
    {
        // Item 5: allocation failure during clone/serialise
        // sheds caches (queued on the UI thread) and requeues
        // this snapshot a bounded number of times instead of
        // dropping it — autosave retry/fallback preserved.
        //
        // F-PERS-1: the save-retry loop below is ALSO bounded.
        // AnnotationStore.Save already retries across fallback
        // dirs, so a drain-level retry only helps transient
        // (worker/IPC) failures. On a permanent failure (disk
        // full / read-only AppData) the old unbounded loop spun
        // forever on the background thread. After
        // MaxDrainAutosaveAttempts the job is dropped: the last
        // good autosave on disk is untouched, _autosaveFailed
        // stays set (close-time warning), and the existing
        // 45 s autosave warning surfaces once to the teacher.
        // A later change schedules a fresh job, so a fixed disk
        // resumes saving normally.
        const int MaxDrainAutosaveAttempts = 5;
        long oomJobSeq = -1;
        int oomRetries = 0;
        while (true)
        {
            (long Seq, long ChangeSeq, string Path,
             Models.Stroke[] Strokes,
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
                {
                    lock (_autosaveLock)
                        if (job.Seq <= _autosaveWrittenSeq) continue;
                    // Phase-1 split: background autosave runs in
                    // the worker process; any worker problem falls
                    // back to the exact in-process save below.
                    // Bounded retries with backoff (F-PERS-1):
                    // AnnotationStore itself retries + falls back
                    // to other locations, so the drain only retries
                    // a few times, then gives up on this snapshot
                    // instead of spinning forever on a permanent
                    // failure. Sleep happens OUTSIDE the write gate
                    // so a sync close-save is never blocked behind it.
                    bool ok = false;
                    bool superseded = false;
                    for (int attempt = 0; !ok && attempt < MaxDrainAutosaveAttempts; attempt++)
                    {
                        if (attempt > 0)
                        {
                            NoteAutosaveResult(false, job.Path);
                            Thread.Sleep(Math.Min(30000,
                                2000 * (1 << Math.Min(4, attempt - 1))));
                            lock (_autosaveLock)
                            {
                                if (job.Seq <= _autosaveWrittenSeq ||
                                    _autosavePending != null)
                                { superseded = true; break; } // superseded by newer ink
                            }
                        }
                        lock (_autosaveWriteGate)
                        {
                            lock (_autosaveLock)
                                if (job.Seq <= _autosaveWrittenSeq)
                                { superseded = true; break; }
                            var saveSw = System.Diagnostics
                                .Stopwatch.StartNew();
                            // Trial6: worker IPC stall was the
                            // 5038ms autosave spike (trial5 log
                            // 17:54:28, all other saves 20-175ms).
                            // Small pages save in-process
                            // (measured tens of ms); worker only
                            // for large stroke counts.
                            ok = (strokes.Count >= 100
                                     && BackendSvc.TryAutosave(
                                         job.Path, strokes, pages,
                                         job.Count))
                                 || AutosaveSvc.Save(
                                     job.Path, strokes, pages, job.Count);
                            DiagSvc.Autosave(ok,
                                saveSw.Elapsed.TotalMilliseconds,
                                strokes.Count, "background");
                            if (ok)
                                lock (_autosaveLock)
                                    if (job.Seq > _autosaveWrittenSeq)
                                        _autosaveWrittenSeq = job.Seq;
                        }
                    }
                    if (!ok && !superseded)
                    {
                        // F-PERS-1: retries exhausted on a permanent
                        // failure. Stop retrying this snapshot; the
                        // last good autosave on disk is untouched,
                        // _autosaveFailed stays set, and the warning
                        // below surfaces once (45 s grace, never
                        // mid-stroke). A later change schedules a
                        // fresh job and retries from scratch.
                        DiagSvc.AppendInfo(
                            "Autosave gave up after " +
                            MaxDrainAutosaveAttempts +
                            " attempts (disk full or file locked?): " +
                            job.Path, "Autosave");
                        NoteAutosaveResult(false, job.Path);
                    }
                    if (ok)
                    {
                        Interlocked.Exchange(
                            ref _autosaveSavedChangeSeq,
                            Math.Max(job.ChangeSeq,
                                Volatile.Read(
                                    ref _autosaveSavedChangeSeq)));
                        if (job.ChangeSeq >=
                            Volatile.Read(ref _inkChangeSeq))
                        {
                            _autosaveDirty = false;
                            if (_activeTab != null)
                                _activeTab.AutosaveDirty = false;
                        }
                        NoteAutosaveResult(true, job.Path);
                    }
                }
            }
            catch (Exception ex)
            {
                // Never let one failed write kill the drain loop (a dead
                // task used to stop autosave for the rest of the session).
                DiagSvc.AppendError(ex, "DrainAutosave");
                if (ex is OutOfMemoryException)
                {
                    RequestPressureShedFromBackground();
                    if (oomJobSeq != job.Seq)
                    {
                        oomJobSeq = job.Seq;
                        oomRetries = 0;
                    }
                    bool requeue = false;
                    lock (_autosaveLock)
                    {
                        if (oomRetries < 5
                            && job.Seq > _autosaveWrittenSeq
                            && _autosavePending == null)
                        {
                            _autosavePending = job;
                            requeue = true;
                        }
                    }
                    DiagSvc.Log("memory",
                        $"autosaveOom seq={job.Seq} " +
                        $"retry={oomRetries} requeued={requeue}");
                    if (requeue)
                    {
                        oomRetries++;
                        NoteAutosaveResult(false, job.Path);
                        Thread.Sleep(2000);
                        continue;
                    }
                }
                NoteAutosaveResult(false, job.Path);
            }
        }
    }

    private sealed record AutosaveSnapshot(
        long Seq, long ChangeSeq, string Path, string SourcePath,
        Models.Stroke[] Strokes, Models.PageEntry[] Pages, int Count);

    /// <summary>UI-thread reference snapshot only (cheap); cloning,
    /// serialising and fsync happen in WriteAutosaveSnapshot, which
    /// instant-close runs in the background after the window hides.</summary>
    private AutosaveSnapshot? CaptureAutosaveSnapshot()
    {
        Canvas?.FlushEraseAndFinalize();
        if (_doc == null || string.IsNullOrEmpty(_doc.SourcePath))
            return null;
        // Changed-only: unchanged ink already on disk is not
        // re-cloned/re-serialised/re-fsynced at close (that full
        // rewrite was the multi-second closing load).
        bool pending;
        lock (_autosaveLock) pending = _autosavePending != null;
        if (!Models.OpenClosePolicy.NeedsAutosave(
                _autosaveDirty, pending,
                _autosaveTimer.IsEnabled, _autosaveFailed))
            return null;
        string path = _activeTab?.ProjectPath ?? _doc.SourcePath;
        long seq;
        lock (_autosaveLock)
        {
            _autosavePending = null;
            seq = ++_autosaveSeq;
        }
        if (_activeEntry != null)
        {
            _activeEntry.Page = _page;
            _activeEntry.HasAnnotations = (_strokes?.Count ?? 0) > 0 ||
                Models.PageSequence.IsModified(_pages, _doc.PageCount);
        }
        return new AutosaveSnapshot(seq,
            Volatile.Read(ref _inkChangeSeq), path, _doc.SourcePath,
            (_strokes ?? new List<Models.Stroke>()).ToArray(),
            _pages.ToArray(), _doc.PageCount);
    }

    private bool WriteAutosaveSnapshot(AutosaveSnapshot snap, string mode)
    {
        var strokes = snap.Strokes.Select(x => x.Clone()).ToList();
        var pages = snap.Pages.Select(x => x.Clone()).ToList();
        bool ok;
        lock (_autosaveWriteGate)
        {
            var saveSw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                ok = AutosaveSvc.Save(
                    snap.Path, strokes, pages, snap.Count);
                if (!string.Equals(snap.Path, snap.SourcePath,
                        StringComparison.OrdinalIgnoreCase))
                    ok = AutosaveSvc.Save(
                        snap.SourcePath, strokes, pages, snap.Count) && ok;
            }
            catch (Exception ex)
            { DiagSvc.AppendError(ex, "WriteAutosaveSnapshot"); ok = false; }
            DiagSvc.Autosave(ok,
                saveSw.Elapsed.TotalMilliseconds, strokes.Count, mode);
            lock (_autosaveLock)
                if (ok && snap.Seq > _autosaveWrittenSeq)
                    _autosaveWrittenSeq = snap.Seq;
        }
        if (ok)
            Interlocked.Exchange(ref _autosaveSavedChangeSeq,
                Math.Max(snap.ChangeSeq,
                    Volatile.Read(ref _autosaveSavedChangeSeq)));
        if (ok && snap.ChangeSeq >= Volatile.Read(ref _inkChangeSeq))
        {
            _autosaveDirty = false;
            if (_activeTab != null) _activeTab.AutosaveDirty = false;
        }
        NoteAutosaveResult(ok, snap.Path);
        return ok;
    }

    private bool SaveCurrentSync()
    {
        var snap = CaptureAutosaveSnapshot();
        return snap == null || WriteAutosaveSnapshot(snap, "sync");
    }

    // ----- Import -----

    private async Task AddPathsAsync(IEnumerable<string>? paths, bool recursiveFolders, bool activate)
    {
        var pathList = (paths ?? Enumerable.Empty<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (pathList.Count == 0) return;
        // Point 2: opening files (multi-select / drag-drop)
        // opens consecutive tabs in order, sequentially.
        // Folder import (activate:false) keeps library-only
        // behaviour exactly as before.
        if (activate)
        {
            await BatchOpenAsync(pathList, recursiveFolders);
            return;
        }
        // .ink projects open as tabs directly (never library entries:
        // the embedded document + editable ink live in the project).
        var projectPaths = pathList
            .Where(p => ProjectSvc.IsProjectPath(p) && File.Exists(p))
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
                bool has = AutosaveSvc.HasAnnotations(entry.Path);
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
        catch (Exception ex) { DiagSvc.AppendError(ex, "ImportFolder_Click"); }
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
            var (doc, loaded) = await LoadLibraryDocumentAsync(entry, null);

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
            UpdateDockVisibility();
            CloseFileBtn.Visibility = Visibility.Visible;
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
            // Journal the new tab before its first render, like
            // ActivateTabAsync: a crash while it opens still
            // recovers it. Flag: canvas view is not this tab's yet.
            _tabActivationInProgress = true;
            SaveSession();
            try { await RenderCurrentPageAsync(); }
            finally { _tabActivationInProgress = false; }
            // Thumbnails deferred until panel opens (Count_Click).

            // Suggestion banner when previous annotation came back.
            RestoreBanner.Visibility =
                entry.HasAnnotations && !_fullscreen && !_bannerDismissed.Contains(entry.Path)
                    ? Visibility.Visible
                    : Visibility.Collapsed;

            SaveSession();
        }
        catch (Exception ex)
        {
            DiagSvc.AppendError(ex, "ActivateEntryAsync");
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
        { DiagSvc.AppendError(ex, "LibraryList_SelectionChanged"); }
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
        catch (Exception ex) { DiagSvc.AppendError(ex, "LibraryRemove_Click"); }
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
            catch (Exception ex) { DiagSvc.AppendError(ex, "CopyFilePath"); }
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
            { DiagSvc.AppendError(ex, "OpenFileLocation"); }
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
            SaveTabAutosave(tab);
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
        if (activeRemoved) _activeEntry = null; // journal: no active file
        SaveSession();

        if (!activeRemoved) { RefreshTabBar(); return; }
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
        Canvas?.ResetTouchInput(commitLive: true); // PR3 TS-03 + touch/palm/pinch, before reset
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
        RefreshRecentGrid();
        StartScreen.Visibility = Visibility.Visible;
        UpdateDockVisibility();
        CloseFileBtn.Visibility = Visibility.Collapsed;
        RestoreBanner.Visibility = Visibility.Collapsed;
        ThumbsPanel.Visibility = Visibility.Collapsed;
        ClosePopovers();
        Title = "AnyInk";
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
        catch (Exception ex) { DiagSvc.AppendError(ex, "ExportAll_Click"); }
    }

    private async Task ExportAll_ClickAsync()
    {
        if (!ExportModuleEnabled) return;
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
                if (!isActive && !AutosaveSvc.HasAnnotations(entry.Path))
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
                            ? Docs.OpenPdf(entry.Path, File.ReadAllBytes(entry.Path), entry.Name)
                            : ext == ".pptx"
                                ? Docs.OpenPptx(entry.Path, entry.Name)
                                : Docs.OpenImage(entry.Path);
                        var loaded = activeStrokes != null && activePages != null
                            ? new LoadedAnnotations(activePages, activeStrokes)
                            : AutosaveSvc.LoadDocument(entry.Path, doc.OriginalSizes);
                        bool modified = Models.PageSequence.IsModified(
                            loaded.Pages, doc.PageCount);
                        if (loaded.Strokes.Count == 0 && !modified)
                            throw new InvalidOperationException("no annotations");
                        if (!BackendSvc.TryExportPdf(
                                doc, loaded.Pages, loaded.Strokes, output))
                            ExportSvc.ExportPdf(doc, loaded.Pages, loaded.Strokes, output);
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
        if (PageSliderDragging)
        {
            // Dragging: show the target slide number only;
            // navigation commits on release, so no render per
            // tick fights the finger.
            if (GoToBox != null)
                GoToBox.Text =
                    ((int)Math.Round(e.NewValue)).ToString();
            return;
        }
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
