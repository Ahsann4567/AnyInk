namespace AhsAnnotate.Models;

/// <summary>One HKCU DWORD the app temporarily forces to 0 while
/// AnyInk is the active window (fullscreen / screen-annotate
/// included), so Windows' own 3/4/5-finger
/// touchscreen gestures (swipe down = show desktop, up = task view)
/// and edge swipes stop stealing the board mid-lesson. Pure data so
/// the plan/restore rules are unit-tested headlessly.</summary>
public sealed record GestureRegistryValue(
    string KeyPath, string Name, int DisabledValue = 0,
    // Value the permanent block writes back when switched off
    // (the Windows enabled default; not always 1 — Disable*
    // corners enable at 0, GestureVisualization is a bitmask).
    int EnabledValue = 1,
    string Category = "gesture")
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
    /// <summary>Original existed but was not a DWORD: never
    /// overwrite data we cannot restore exactly.</summary>
    public bool Unsupported { get; set; }
}

public static class TouchGestureLogic
{
    /// <summary>Known per-user (HKCU, no admin) switches:
    /// TouchGestureSetting is the Settings &gt; Touch "three- and
    /// four-finger touch gestures" toggle for touchscreens;
    /// PrecisionTouchPad slide switches cover boards that report as
    /// a precision touchpad; AllowEdgeSwipe is the EdgeUI policy
    /// (user scope) for edge swipes. Each is forced to its
    /// DisabledValue (usually 0; Disable* corners 1, Wisp pen
    /// modes 3).
    ///
    /// Audit (documented switches only). Added: DualPressAndHold
    /// (Settings &gt; Touch two-finger press-and-hold toggle),
    /// DisableBRCorner (charms hot corner, sibling of TL/TR),
    /// PenWorkspaceButtonDesiredVisibility (taskbar pen-menu
    /// button; visibility only, pen input untouched).
    /// Deliberately NOT added, essential input: TouchGate and
    /// MultiTouchEnabled (touch/multitouch master switches),
    /// PanningDisabled (single-finger drag), PrecisionTouchPad
    /// ZoomEnabled/PanEnabled (touchpad pinch/scroll the teacher
    /// uses inside AnyInk; touchscreen pinch is in-app anyway),
    /// EraseEnable/RightMaskEnable (pen eraser/barrel), basic
    /// touchpad taps. Not added, undocumented/unusable:
    /// DisableBLCorner (no such switch; reported non-working),
    /// pen Left/RightEdgyEnabled (single reverse-engineered
    /// source), FlickCommands per-direction values (QWORD command
    /// ids, not DWORD switches; FlickMode master covers them),
    /// TouchModeN_* (timings/distances, not switches), HKLM
    /// policies (admin; TurnOffTouchInput kills touch outright).
    ///
    /// Honest limit: some Windows builds cache these settings and
    /// only apply a registry change after sign-out; the shell's
    /// 3/4/5-finger swipes may still fire this session and the
    /// fullscreen guard snap-back (unchanged) remains the
    /// in-session safety net.</summary>
    public static readonly IReadOnlyList<GestureRegistryValue> Values =
        new[]
        {
            // Touchscreen shell: 3/4-finger (5-finger has no
            // documented DWORD; in-app palm handling covers it).
            new GestureRegistryValue(
                @"Control Panel\Desktop", "TouchGestureSetting",
                Category: "touchscreen-3-4-finger"),
            // Precision touchpad 3/4 slide+tap, two-finger tap.
            // One-finger tap/scroll stay: basic pointer use.
            new GestureRegistryValue(
                @"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad",
                "ThreeFingerSlideEnabled", Category: "touchpad"),
            new GestureRegistryValue(
                @"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad",
                "FourFingerSlideEnabled", Category: "touchpad"),
            new GestureRegistryValue(
                @"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad",
                "ThreeFingerTapEnabled", Category: "touchpad"),
            new GestureRegistryValue(
                @"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad",
                "FourFingerTapEnabled", Category: "touchpad"),
            new GestureRegistryValue(
                @"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad",
                "TwoFingerTapEnabled", Category: "touchpad"),
            // Edge swipes: policy (user scope) + Wisp edge flags.
            new GestureRegistryValue(
                @"Software\Policies\Microsoft\Windows\EdgeUI",
                "AllowEdgeSwipe", Category: "edge-swipe"),
            new GestureRegistryValue(
                @"Software\Microsoft\Wisp\Touch",
                "Left_Edgy_Enabled", Category: "edge-swipe"),
            new GestureRegistryValue(
                @"Software\Microsoft\Wisp\Touch",
                "Right_Edgy_Enabled", Category: "edge-swipe"),
            new GestureRegistryValue(
                @"Software\Microsoft\Wisp\Touch",
                "Thumb_Flick_Enabled", Category: "edge-swipe"),
            // Press-and-hold right-click, touch + pen. Pen
            // writing/pressure/barrel button are NOT touched.
            new GestureRegistryValue(
                @"Software\Microsoft\Wisp\Touch",
                "TouchMode_hold", Category: "press-and-hold"),
            // Two-finger press-and-hold (Settings > Touch toggle,
            // newer Windows 11 builds; absent value = untouched
            // original journaled, restore deletes it again).
            new GestureRegistryValue(
                @"Software\Microsoft\Wisp\Touch",
                "DualPressAndHold_Enabled",
                Category: "press-and-hold"),
            new GestureRegistryValue(
                @"Software\Microsoft\Wisp\Pen\SysEventParameters",
                "HoldMode", DisabledValue: 3,
                Category: "press-and-hold"),
            // Pen flicks (3 = disabled for Wisp pen modes).
            new GestureRegistryValue(
                @"Software\Microsoft\Wisp\Pen\SysEventParameters",
                "FlickMode", DisabledValue: 3,
                Category: "pen-flicks"),
            // Touch contact/gesture visual feedback rings.
            new GestureRegistryValue(
                @"Control Panel\Cursors", "ContactVisualization",
                Category: "feedback"),
            new GestureRegistryValue(
                @"Control Panel\Cursors", "GestureVisualization",
                // Enabled default is a bitmask (0x1F), not 1:
                // permanent-off must write 31 back, not 1.
                EnabledValue: 31, Category: "feedback"),
            // Hot corners / charms hint (1 = disabled here, so
            // the enabled default written back is 0).
            new GestureRegistryValue(
                @"Software\Microsoft\Windows\CurrentVersion\ImmersiveShell\EdgeUI",
                "DisableTLCorner", DisabledValue: 1, EnabledValue: 0,
                Category: "hot-corner"),
            new GestureRegistryValue(
                @"Software\Microsoft\Windows\CurrentVersion\ImmersiveShell\EdgeUI",
                "DisableTRCorner", DisabledValue: 1, EnabledValue: 0,
                Category: "hot-corner"),
            new GestureRegistryValue(
                @"Software\Microsoft\Windows\CurrentVersion\ImmersiveShell\EdgeUI",
                "DisableBRCorner", DisabledValue: 1, EnabledValue: 0,
                Category: "hot-corner"),
            new GestureRegistryValue(
                @"Software\Microsoft\Windows\CurrentVersion\ImmersiveShell\EdgeUI",
                "DisableCharmsHint", DisabledValue: 1, EnabledValue: 0,
                Category: "hot-corner"),
            // Taskbar pen-menu/workspace button visibility only
            // (0 = hidden). Pen writing/pressure/eraser/barrel
            // are separate switches and stay untouched.
            new GestureRegistryValue(
                @"Software\Microsoft\Windows\CurrentVersion\PenWorkspace",
                "PenWorkspaceButtonDesiredVisibility",
                Category: "pen-workspace"),
        };

    /// <summary>Every category present in <see cref="Values"/>;
    /// the permanent block must cover all of them, not a subset.</summary>
    public static IReadOnlyList<string> Categories =>
        Values.Select(v => v.Category).Distinct().ToList();

    /// <summary>Permanent block covers ALL values/categories
    /// (it previously covered only touchscreen/touchpad/edge,
    /// leaving press-and-hold, pen flicks, feedback rings and
    /// hot corners live at sign-in).</summary>
    public static IReadOnlyList<GestureRegistryValue>
        PermanentValues => Values;

    /// <summary>What the permanent block writes for one value:
    /// its DisabledValue when blocking, its EnabledValue
    /// (Windows enabled default) when unblocking.</summary>
    public static int PermanentTarget(
        GestureRegistryValue v, bool block) =>
        block ? v.DisabledValue : v.EnabledValue;

    /// <summary>A permanent choice made while a temporary hold
    /// is active must survive the hold's restore: point the
    /// journal entry at the permanent target so restore lands
    /// there (verified) instead of undoing the permanent write.
    /// Returns true when an entry was updated.</summary>
    public static bool ApplyPermanentToJournal(
        List<GestureJournalEntry> journal,
        GestureRegistryValue v, int target)
    {
        var e = journal.FirstOrDefault(
            x => x.KeyPath == v.KeyPath && x.Name == v.Name);
        if (e == null || e.Unsupported) return false;
        e.Existed = true;
        e.Value = target;
        e.Changed = true;
        return true;
    }

    /// <summary>Switches that must NEVER enter the disable list:
    /// essential touch/pen/pinch input, plus undocumented
    /// DisableBLCorner. Guard-tested by name.</summary>
    public static readonly IReadOnlyList<string> ForbiddenNames =
        new[]
        {
            "TouchGate", "MultiTouchEnabled", "PanningDisabled",
            "ZoomEnabled", "PanEnabled", "ScrollEnabled",
            "EraseEnable", "RightMaskEnable", "TurnOffTouchInput",
            "DisableBLCorner", "TapsEnabled", "TapAndDrag",
            "RightClickZoneEnabled",
        };

    public static GestureRegistryValue? Find(string keyPath, string name) =>
        Values.FirstOrDefault(v => v.KeyPath == keyPath && v.Name == name);

    /// <summary>Essential pen/touch input is never in the
    /// disable list: no Windows Ink, pressure, barrel-button or
    /// pen-tip switch, none of <see cref="ForbiddenNames"/>, and
    /// no FlickCommands key (per-direction QWORD command ids).
    /// ("Button" alone is not banned: the pen-workspace button
    /// visibility switch is shell UI, not pen input.)</summary>
    public static bool KeepsEssentialPen =>
        Values.All(v => !v.Name.Contains("Ink")
            && !v.Name.Contains("Pressure")
            && !v.Name.Contains("Barrel")
            && !ForbiddenNames.Contains(v.Name)
            && !v.KeyPath.Contains("FlickCommands"));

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
        entries.Where(e => e.Changed && !e.Unsupported &&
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
