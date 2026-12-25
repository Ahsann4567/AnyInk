using System.IO;
using System.Text.Json;

namespace AhsAnnotate.Services;

/// <summary>One library document in the saved session (path + page only).</summary>
public sealed class SessionEntry
{
    public string Path { get; set; } = "";
    public int Page { get; set; }
}

/// <summary>
/// One open tab in the saved session. Kind is "library" (Path = the
/// document in the library; ProjectPath set when the tab was also
/// saved as an .ink project, so Ctrl+S and the project-keyed autosave
/// keep working after restore), "project" (Path = the .ink file), or
/// "blank" (Path = the synthetic blank-pages path whose autosave holds
/// the ink; the file itself need not exist). Page/view/mode restore
/// the tab exactly where it was left.
/// </summary>
public sealed class SessionTab
{
    public const string KindLibrary = "library";
    public const string KindProject = "project";
    public const string KindBlank = "blank";

    public string Kind { get; set; } = KindLibrary;
    public string Path { get; set; } = "";
    public string? ProjectPath { get; set; }
    public string? SourceName { get; set; }
    public int Page { get; set; }
    public bool HasView { get; set; }
    public double ViewScale { get; set; }
    public double ViewOffsetX { get; set; }
    public double ViewOffsetY { get; set; }
    /// <summary>MainWindow.ViewMode as int (0 FitWidth, 1 FitPage, 2 Free).</summary>
    public int Mode { get; set; }
}

/// <summary>
/// Session journal: library paths, every open tab (library, project
/// and blank) in order, which tab is active, and how the previous run
/// ended. Written while running with CleanShutdown=false and flipped
/// to true on normal close, so a crash or power cut is detected on
/// next startup and recovery can be offered. An update restart sets
/// RestoreAfterUpdate instead: the next start silently reopens the
/// same tabs (no crash prompt). Annotations themselves live in
/// <see cref="AnnotationStore"/>, keyed by each tab's path, so
/// restoring a tab restores its ink. Journals written by older
/// versions (Entries + ActivePath only) still load and recover.
/// </summary>
public sealed class SessionData
{
    public bool CleanShutdown { get; set; } = true;
    /// <summary>Set only by the update restart: reopen Tabs silently
    /// on next start. Cleared by the first journal write of the new
    /// run, so it can never restore twice.</summary>
    public bool RestoreAfterUpdate { get; set; }
    public string? ActivePath { get; set; }
    public List<SessionEntry> Entries { get; set; } = new();
    public List<SessionTab> Tabs { get; set; } = new();
    /// <summary>Index into Tabs, or -1 when no tab was active.</summary>
    public int ActiveTabIndex { get; set; } = -1;
}

public static class SessionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    // Sanity caps for a corrupt/hand-edited journal; far above real use
    // (library holds 500+ files, tabs are hand-opened).
    private const int MaxEntries = 10000;
    private const int MaxTabs = 500;

    public static string SessionPath => Path.Combine(AnnotationStore.AppDataDir, "session.json");

    public static SessionData? Load() => LoadFrom(AnnotationStore.AppDataDir);

    public static SessionData? LoadFrom(string appDataDir)
    {
        string file = Path.Combine(appDataDir, "session.json");
        foreach (string candidate in new[] { file, file + ".bak" })
        {
            try
            {
                if (!File.Exists(candidate)) continue;
                var data = JsonSerializer.Deserialize<SessionData>(File.ReadAllText(candidate), JsonOptions);
                if (data != null) return Normalize(data);
            }
            catch (Exception ex)
            {
                // Fall through to .bak; a corrupt journal loses the
                // recovery offer, so leave a trace.
                ErrorLog.Append(ex, "SessionStore.Load");
            }
        }
        return null;
    }

    public static void Save(SessionData data) => SaveTo(AnnotationStore.AppDataDir, data);

    public static void SaveTo(string appDataDir, SessionData data)
    {
        try
        {
            Directory.CreateDirectory(appDataDir);
            string file = Path.Combine(appDataDir, "session.json");
            string tmp = file + "." + Guid.NewGuid().ToString("N")
                         + ".tmp";
            // fsync before the move: the journal's whole job is
            // surviving a crash/power cut, so its bytes must be on
            // disk, not only in the OS cache. Normalize a copy so a
            // duplicated/invalid tab can never reach disk, without
            // mutating the caller's snapshot.
            AnnotationStore.WriteTextDurable(
                tmp, JsonSerializer.Serialize(Normalize(Clone(data)), JsonOptions));
            // Atomic replace keeping previous journal as .bak
            // (a plain copy could corrupt .bak mid-crash).
            if (File.Exists(file))
                File.Replace(tmp, file, file + ".bak");
            else
                File.Move(tmp, file);
        }
        catch (Exception ex)
        {
            // Session journal is best-effort, but a failing journal
            // silently kills crash recovery — log it.
            ErrorLog.Append(ex, "SessionStore.Save");
        }
    }

    private static SessionData Clone(SessionData data) => new()
    {
        CleanShutdown = data.CleanShutdown,
        RestoreAfterUpdate = data.RestoreAfterUpdate,
        ActivePath = data.ActivePath,
        ActiveTabIndex = data.ActiveTabIndex,
        Entries = (data.Entries ?? new List<SessionEntry>())
            .Select(e => e == null ? null! : new SessionEntry
            { Path = e.Path, Page = e.Page }).ToList(),
        Tabs = (data.Tabs ?? new List<SessionTab>())
            .Select(t => t == null ? null! : new SessionTab
            {
                Kind = t.Kind, Path = t.Path,
                ProjectPath = t.ProjectPath, SourceName = t.SourceName,
                Page = t.Page, HasView = t.HasView,
                ViewScale = t.ViewScale, ViewOffsetX = t.ViewOffsetX,
                ViewOffsetY = t.ViewOffsetY, Mode = t.Mode,
            }).ToList(),
    };

    /// <summary>Identity key for de-duplication: one tab per document.
    /// A library tab and a project tab are different tabs even for the
    /// same underlying PDF (independent ink, by design); two blank
    /// tabs differ by their unique synthetic paths.</summary>
    public static string TabKey(SessionTab? tab)
    {
        if (tab == null || string.IsNullOrWhiteSpace(tab.Path)) return "";
        string kind = NormalizeKind(tab.Kind);
        if (kind.Length == 0) return "";
        string path;
        try { path = Path.GetFullPath(tab.Path.Trim()).ToLowerInvariant(); }
        catch { path = tab.Path.Trim().ToLowerInvariant(); }
        return kind + "|" + path;
    }

    private static string NormalizeKind(string? kind) =>
        (kind ?? "").Trim().ToLowerInvariant() switch
        {
            SessionTab.KindLibrary => SessionTab.KindLibrary,
            SessionTab.KindProject => SessionTab.KindProject,
            SessionTab.KindBlank => SessionTab.KindBlank,
            _ => "",
        };

    /// <summary>
    /// True only for the synthetic blank-document path
    /// (.../blank-pages/blank-&lt;id&gt;.pdf). A blank tab is restored
    /// by recreating the blank document under this exact path so its
    /// autosave (keyed by the path) is found again; anything else in
    /// a journal must not be trusted as a blank identity.
    /// </summary>
    public static bool IsBlankSyntheticPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            string file = Path.GetFileName(path.Trim());
            string? dir = Path.GetDirectoryName(path.Trim());
            string parent = dir == null ? "" : Path.GetFileName(dir);
            return string.Equals(parent, "blank-pages",
                       StringComparison.OrdinalIgnoreCase)
                   && file.StartsWith("blank-",
                       StringComparison.OrdinalIgnoreCase)
                   && file.EndsWith(".pdf",
                       StringComparison.OrdinalIgnoreCase)
                   && file.Length > "blank-.pdf".Length;
        }
        catch { return false; }
    }

    /// <summary>
    /// Repairs a journal in place: drops null/blank/duplicate entries
    /// and tabs (first occurrence wins, order kept), clamps pages and
    /// view values, and fixes ActiveTabIndex (falling back to the tab
    /// matching the legacy ActivePath, else -1 = no active tab).
    /// </summary>
    public static SessionData Normalize(SessionData data)
    {
        var seenEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        data.Entries = (data.Entries ?? new List<SessionEntry>())
            .Where(e => e != null && !string.IsNullOrWhiteSpace(e.Path))
            .Select(e => { e.Path = e.Path.Trim();
                           e.Page = Math.Clamp(e.Page, 0, 100000); return e; })
            .Where(e => seenEntries.Add(e.Path))
            .Take(MaxEntries)
            .ToList();

        string? activeKey = data.ActiveTabIndex >= 0
            && data.Tabs != null
            && data.ActiveTabIndex < data.Tabs.Count
            && data.Tabs[data.ActiveTabIndex] != null
            && !string.IsNullOrWhiteSpace(data.Tabs[data.ActiveTabIndex].Path)
            ? TabKey(new SessionTab
              {
                  Kind = NormalizeKind(data.Tabs[data.ActiveTabIndex].Kind),
                  Path = data.Tabs[data.ActiveTabIndex].Path.Trim(),
              })
            : null;
        var seenTabs = new HashSet<string>(StringComparer.Ordinal);
        var tabs = new List<SessionTab>();
        foreach (var tab in data.Tabs ?? new List<SessionTab>())
        {
            if (tab == null || string.IsNullOrWhiteSpace(tab.Path)) continue;
            tab.Kind = NormalizeKind(tab.Kind);
            if (tab.Kind.Length == 0) continue;
            tab.Path = tab.Path.Trim();
            if (tab.Kind == SessionTab.KindBlank &&
                !IsBlankSyntheticPath(tab.Path)) continue;
            if (!seenTabs.Add(TabKey(tab))) continue; // duplicate tab
            tab.Page = Math.Clamp(tab.Page, 0, 100000);
            tab.Mode = Math.Clamp(tab.Mode, 0, 2);
            if (string.IsNullOrWhiteSpace(tab.ProjectPath) ||
                tab.Kind != SessionTab.KindLibrary)
                tab.ProjectPath = null;
            else
                tab.ProjectPath = tab.ProjectPath.Trim();
            if (!double.IsFinite(tab.ViewScale) || tab.ViewScale <= 0 ||
                !double.IsFinite(tab.ViewOffsetX) ||
                !double.IsFinite(tab.ViewOffsetY))
            {
                tab.HasView = false;
                tab.ViewScale = 0;
                tab.ViewOffsetX = 0;
                tab.ViewOffsetY = 0;
            }
            tabs.Add(tab);
            if (tabs.Count >= MaxTabs) break;
        }
        data.Tabs = tabs;
        if (activeKey != null)
        {
            data.ActiveTabIndex = tabs.FindIndex(
                t => TabKey(t) == activeKey);
        }

        if (data.ActiveTabIndex < 0 || data.ActiveTabIndex >= tabs.Count)
        {
            data.ActiveTabIndex = -1;
            if (!string.IsNullOrWhiteSpace(data.ActivePath))
            {
                string active = data.ActivePath.Trim();
                for (int i = 0; i < tabs.Count; i++)
                    if (tabs[i].Kind == SessionTab.KindLibrary &&
                        string.Equals(tabs[i].Path, active,
                            StringComparison.OrdinalIgnoreCase))
                    { data.ActiveTabIndex = i; break; }
            }
        }
        return data;
    }

    /// <summary>Can this tab be reopened now? Library/project files
    /// must still exist; a blank tab needs only its synthetic path
    /// (its ink is in the autosave, not in a file).</summary>
    public static bool IsRestorable(SessionTab? tab) =>
        tab != null && NormalizeKind(tab.Kind) switch
        {
            SessionTab.KindBlank => IsBlankSyntheticPath(tab.Path),
            SessionTab.KindLibrary or SessionTab.KindProject =>
                !string.IsNullOrWhiteSpace(tab.Path) && File.Exists(tab.Path),
            _ => false,
        };

    /// <summary>
    /// The tabs to reopen, in journal order, de-duplicated and limited
    /// to ones whose files still exist (blank tabs always qualify).
    /// A pre-tab journal (Entries + ActivePath only) synthesizes the
    /// one library tab the old recovery would have opened; with no
    /// ActivePath it synthesizes none, so a file the teacher had
    /// closed is not reopened unasked.
    /// </summary>
    public static List<SessionTab> RestorableTabs(SessionData? data)
    {
        if (data == null) return new List<SessionTab>();
        var normalized = Normalize(Clone(data));
        if (normalized.Tabs.Count > 0)
            return normalized.Tabs.Where(IsRestorable).ToList();
        if (!string.IsNullOrWhiteSpace(normalized.ActivePath) &&
            File.Exists(normalized.ActivePath))
        {
            var entry = normalized.Entries.FirstOrDefault(e =>
                string.Equals(e.Path, normalized.ActivePath,
                    StringComparison.OrdinalIgnoreCase));
            return new List<SessionTab>
            {
                new()
                {
                    Kind = SessionTab.KindLibrary,
                    Path = normalized.ActivePath.Trim(),
                    Page = entry?.Page ?? 0,
                },
            };
        }
        return new List<SessionTab>();
    }

    /// <summary>True when anything from the journal can be restored:
    /// a restorable tab, or a library file that still exists.</summary>
    public static bool HasRestorable(SessionData? data) =>
        data != null &&
        (RestorableTabs(data).Count > 0 ||
         (data.Entries ?? new List<SessionEntry>())
             .Any(e => e != null && !string.IsNullOrWhiteSpace(e.Path) &&
                       File.Exists(e.Path)));

    /// <summary>
    /// True when the previous session ended abnormally (crash/power
    /// cut, not a normal close and not an update restart) and
    /// something restorable remains, i.e. recovery should be offered.
    /// </summary>
    public static bool NeedsRecovery(SessionData? data) =>
        data != null && !data.CleanShutdown && !data.RestoreAfterUpdate &&
        HasRestorable(data);

    /// <summary>
    /// True when the previous run restarted for an update and its
    /// tabs should silently reopen. The flag is explicit intent, so
    /// it wins even if CleanShutdown was also written.
    /// </summary>
    public static bool ShouldRestoreAfterUpdate(SessionData? data) =>
        data != null && data.RestoreAfterUpdate && HasRestorable(data);
}
