namespace AhsAnnotate.Models;

/// <summary>One HKCU DWORD the app temporarily forces to 0 while
/// fullscreen / screen-annotate is up, so Windows' own 3/4-finger
/// touchscreen gestures (swipe down = show desktop, up = task view)
/// and edge swipes stop stealing the board mid-lesson. Pure data so
/// the plan/restore rules are unit-tested headlessly.</summary>
public sealed record GestureRegistryValue(string KeyPath, string Name)
{
    public string Id => KeyPath + "\\" + Name;
}

/// <summary>Original state of one value, journaled to disk BEFORE the
/// registry is touched so a crash/power cut can restore it on the
/// next start. Existed=false means restore = delete the value.</summary>
public sealed class GestureJournalEntry
{
    public string KeyPath { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Existed { get; set; }
    public int Value { get; set; }
    /// <summary>True only after this run actually wrote the disabled
    /// value. A policy-locked value (observed: HKCU Policies EdgeUI
    /// denied on a school PC) was never changed, so restore must skip
    /// it instead of throwing and leaving a stale journal forever.</summary>
    public bool Changed { get; set; }
}

public static class TouchGestureLogic
{
    /// <summary>Known per-user (HKCU, no admin) switches:
    /// TouchGestureSetting is the Settings &gt; Touch "three- and
    /// four-finger touch gestures" toggle for touchscreens;
    /// PrecisionTouchPad slide switches cover boards that report as
    /// a precision touchpad; AllowEdgeSwipe is the EdgeUI policy
    /// (user scope) for edge swipes. All forced to 0.
    /// Honest limit: some Windows builds cache these settings and
    /// only apply a registry change after sign-out; the fullscreen
    /// guard snap-back remains the in-session safety net.</summary>
    public static readonly IReadOnlyList<GestureRegistryValue> Values =
        new[]
        {
            new GestureRegistryValue(
                @"Control Panel\Desktop", "TouchGestureSetting"),
            new GestureRegistryValue(
                @"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad",
                "ThreeFingerSlideEnabled"),
            new GestureRegistryValue(
                @"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad",
                "FourFingerSlideEnabled"),
            new GestureRegistryValue(
                @"Software\Policies\Microsoft\Windows\EdgeUI",
                "AllowEdgeSwipe"),
        };

    public const int DisabledValue = 0;

    /// <summary>Refcount rule: gestures stay disabled while ANY holder
    /// (fullscreen, overlay) is active; restore only at zero.</summary>
    public static bool ShouldDisable(int holders) => holders > 0;
    public static bool ShouldRestore(int holdersAfterRelease) =>
        holdersAfterRelease <= 0;

    /// <summary>Entries still owed a restore after an attempt:
    /// only values actually changed whose restore failed. Denied /
    /// never-changed values drop out, so the journal can be deleted
    /// instead of reappearing as "stale" on every start.</summary>
    public static List<GestureJournalEntry> RemainingAfterRestore(
        IEnumerable<GestureJournalEntry> entries,
        IReadOnlySet<string> failedIds) =>
        entries.Where(e => e.Changed &&
            failedIds.Contains(e.KeyPath + "\\" + e.Name)).ToList();

    /// <summary>Journal is usable only if every entry names a known
    /// value exactly once; anything else is ignored (never restore
    /// arbitrary registry data from a corrupt/foreign file).</summary>
    public static bool JournalValid(
        IReadOnlyList<GestureJournalEntry>? entries)
    {
        if (entries == null || entries.Count == 0) return false;
        var known = Values.Select(v => v.Id).ToHashSet();
        var seen = new HashSet<string>();
        foreach (var e in entries)
        {
            string id = e.KeyPath + "\\" + e.Name;
            if (!known.Contains(id) || !seen.Add(id)) return false;
        }
        return true;
    }
}
