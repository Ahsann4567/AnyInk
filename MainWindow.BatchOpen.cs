using System.IO;
using System.Windows;
using AhsAnnotate.Models;
using AhsAnnotate.Services;

namespace AhsAnnotate;

/// <summary>
/// Point 2: batch open. Many files (multi-select or drag-drop)
/// open as consecutive tabs in the given order, loaded
/// sequentially one at a time (weak-PC memory: background tabs
/// are lazy placeholders, bytes load on first show; PPTX keeps
/// its converted document to avoid reconverting). One failure
/// never stops the rest; progress + Cancel between files; the
/// first successfully opened file in order becomes active.
/// </summary>
public partial class MainWindow
{
    private CancellationTokenSource? _batchOpenCts;

    private void BatchOpenCancel_Click(object sender, RoutedEventArgs e) =>
        _batchOpenCts?.Cancel();

    private async Task BatchOpenAsync(
        List<string> pathList, bool recursiveFolders)
    {
        // Expand folders in place, preserving given order;
        // unsupported files stay in the list so the plan can
        // report them instead of silently dropping them.
        List<string> ordered = await Task.Run(() =>
        {
            var list = new List<string>();
            foreach (string path in pathList)
            {
                if (Directory.Exists(path))
                    list.AddRange(LibraryLogic.ScanFolder(
                        path, recursiveFolders));
                else
                    list.Add(path);
            }
            return list;
        });
        var plan = BatchOpenLogic.Plan(
            ordered, _tabs.Select(t => t.Key));
        if (plan.Count == 0) return;

        SaveCurrentSync(); // outgoing ink safe before tabs change
        CaptureActiveTab();
        using var cts = new CancellationTokenSource();
        _batchOpenCts = cts;
        int opened = 0, failed = 0, skipped = 0;
        var failures = new List<string>();
        DocumentTab? firstTab = null;
        bool cancelled = false;
        try
        {
            for (int i = 0; i < plan.Count; i++)
            {
                if (cts.IsCancellationRequested)
                { cancelled = true; break; }
                var item = plan[i];
                string name = Path.GetFileName(item.Path);
                switch (item.Action)
                {
                    case BatchItemAction.Unsupported:
                        skipped++;
                        failures.Add(name + " (unsupported)");
                        continue;
                    case BatchItemAction.AlreadyOpen:
                        skipped++;
                        firstTab ??= FindTabFor(item.Path);
                        continue;
                }
                SetBusy(true, BatchOpenLogic.ProgressText(
                    i, plan.Count, name));
                try
                {
                    var tab = await ProbeBatchTabAsync(
                        item.Path, keepDocument: firstTab == null);
                    _tabs.Add(tab); // consecutive, order preserved
                    opened++;
                    firstTab ??= tab;
                    RefreshTabBar();
                    DiagSvc.Log("batch-open",
                        $"opened {i + 1}/{plan.Count} {name} " +
                        $"lazy={tab.IsLazy}");
                }
                catch (Exception ex)
                {
                    failed++;
                    failures.Add(name);
                    DiagSvc.AppendError(ex, "BatchOpen " + name);
                    // One failure never stops the rest.
                }
                await Task.Yield(); // weak-PC UI breath
            }
        }
        finally
        {
            _batchOpenCts = null;
            SetBusy(false);
        }
        UpdateLibraryTitle();
        SaveSession();
        RefreshBadgesAsync();
        if (firstTab != null)
            await ActivateTabAsync(firstTab);
        string summary = BatchOpenLogic.SummaryText(
            opened, failed, skipped, cancelled);
        DiagSvc.Log("batch-open", summary);
        if (failed > 0 || cancelled)
            MessageBox.Show(this,
                summary + (failures.Count > 0
                    ? "\n\nCould not open:\n"
                      + string.Join("\n", failures)
                    : ""),
                "AnyInk", MessageBoxButton.OK,
                MessageBoxImage.Warning);
    }

    /// <summary>Loads one file (sequential probe: validates it
    /// and reads its autosave) and returns its tab. Background
    /// tabs drop the document bytes and stay lazy until shown.</summary>
    private async Task<DocumentTab> ProbeBatchTabAsync(
        string path, bool keepDocument)
    {
        string full = Path.GetFullPath(path);
        if (BatchOpenLogic.IsProject(full))
        {
            var (tab, _) = await LoadProjectTabAsync(full);
            if (!keepDocument) MakeLazy(tab, full);
            return tab;
        }
        var entry = _library.FirstOrDefault(e =>
            string.Equals(e.Path, full,
                          StringComparison.OrdinalIgnoreCase));
        if (entry == null)
        {
            entry = new LibraryEntry
            { Path = full, SelectMode = _librarySelectMode };
            _library.Add(entry);
        }
        var (doc, loaded) = await LoadLibraryDocumentAsync(entry, null);
        entry.Visited = true;
        entry.HasAnnotations = loaded.Strokes.Count > 0
            || PageSequence.IsModified(loaded.Pages, doc.PageCount);
        var tab2 = new DocumentTab
        {
            Doc = doc,
            Pages = loaded.Pages,
            Strokes = loaded.Strokes,
            Page = Math.Clamp(entry.Page, 0,
                              Math.Max(0, loaded.Pages.Count - 1)),
            Entry = entry,
            SourceName = entry.Name,
        };
        // PPTX keeps its converted bytes: reconverting on first
        // show would cost far more than the memory it holds.
        if (!keepDocument && !doc.IsPptx) MakeLazy(tab2, full);
        return tab2;
    }

    private static void MakeLazy(DocumentTab tab, string path)
    {
        tab.LazyPath = path;
        tab.Doc = new OpenDocument
        {
            SourcePath = path,
            DisplayName = tab.Doc.DisplayName,
            PageSizes = new[] { new Size(595, 842) },
        };
    }

    /// <summary>First show of a lazy batch tab: load its real
    /// document (bytes + autosave) in place, order unchanged.</summary>
    private async Task<bool> MaterializeLazyTabAsync(DocumentTab tab)
    {
        if (!tab.IsLazy) return true;
        string path = tab.LazyPath!;
        SetBusy(true, "Opening " + Path.GetFileName(path) + "...");
        try
        {
            if (BatchOpenLogic.IsProject(path))
            {
                var (loaded, _) = await LoadProjectTabAsync(path);
                tab.Doc = loaded.Doc;
                tab.Pages = loaded.Pages;
                tab.Strokes = loaded.Strokes;
                tab.Page = loaded.Page;
                tab.ProjectPath = loaded.ProjectPath;
                tab.SourceName = loaded.SourceName;
            }
            else
            {
                var entry = tab.Entry ?? new LibraryEntry
                { Path = path, SelectMode = _librarySelectMode };
                var (doc, loaded) =
                    await LoadLibraryDocumentAsync(entry, null);
                tab.Doc = doc;
                tab.Pages = loaded.Pages;
                tab.Strokes = loaded.Strokes;
                tab.Entry = entry;
            }
            tab.LazyPath = null;
            DiagSvc.Log("batch-open",
                "lazy tab materialized " + Path.GetFileName(path));
            return true;
        }
        catch (Exception ex)
        {
            DiagSvc.AppendError(ex, "MaterializeLazyTab");
            MessageBox.Show(this,
                "Could not open this file.\n\n" + ex.Message,
                "AnyInk", MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }
        finally { SetBusy(false); }
    }
}
