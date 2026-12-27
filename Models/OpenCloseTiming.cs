namespace AhsAnnotate.Models;

/// <summary>
/// Pure policy + phase recorder for fast opening/closing.
/// Startup work that is not needed for first paint (session
/// restore, registry gesture switches, diagnostics file I/O,
/// backend-worker warm-up, thumbnails) is deferred until after
/// the window is visible; close writes only data that actually
/// changed since the last successful autosave. Every phase is
/// timed into diagnostics so a slow board report shows exactly
/// which phase ate the time instead of one total.
/// </summary>
public static class OpenClosePolicy
{
    /// <summary>Close/emergency autosave is needed only when ink
    /// changed since the last successful write: dirty flag set,
    /// a background job still pending, the debounce timer still
    /// armed, or the last write failed. Unchanged ink (the common
    /// close-after-reading case) must not re-clone, re-serialise
    /// and re-fsync the whole document.</summary>
    public static bool NeedsAutosave(bool dirty, bool pending,
                                     bool timerArmed, bool failed) =>
        dirty || pending || timerArmed || failed;

    /// <summary>Delay before the backend worker warm-up process
    /// spawns. Spawning a second copy of the exe during first
    /// paint competes with startup on weak PCs; the first real
    /// autosave/export still starts it on demand.</summary>
    public static int WorkerWarmUpDelayMs(bool weak, bool hasFile) =>
        4500; // one-path delay for every PC

    /// <summary>Delay after first paint before the registry
    /// gesture switches are applied (18 registry writes +
    /// readbacks + shell broadcasts never belong on the opening
    /// path; per-window gesture block is already early).</summary>
    public static int GestureAcquireDelayMs(bool weak) =>
        900; // one-path delay for every PC

    /// <summary>Thumbnails are built only when the panel is
    /// actually opened, never in the background after every
    /// document/tab switch.</summary>
    public static bool ShouldBuildThumbnails(bool panelVisible) =>
        panelVisible;
}

/// <summary>Thread-safe ordered phase timings for one opening or
/// closing sequence, formatted for the diagnostics summary.</summary>
public sealed class PhaseTimings
{
    private readonly object _gate = new();
    private readonly List<(string Name, double Ms)> _phases = new();

    public void Mark(string name, double ms)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        lock (_gate) _phases.Add((name, Math.Max(0, ms)));
    }

    public IReadOnlyList<(string Name, double Ms)> Snapshot()
    {
        lock (_gate) return _phases.ToList();
    }

    public string Format(string title)
    {
        var phases = Snapshot();
        if (phases.Count == 0) return "";
        return $"[{title}]\n" + string.Join("\n",
            phases.Select(p => $"{p.Name}: {p.Ms:0}ms")) + "\n";
    }
}
