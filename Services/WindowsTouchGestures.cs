using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Interop;
using AhsAnnotate.Models;
using Microsoft.Win32;

namespace AhsAnnotate.Services;

/// <summary>
/// Temporarily disables Windows' own 3/4-finger touchscreen gestures
/// and edge swipes while AnyInk is fullscreen or screen-annotating
/// (v0.7.14). Board verdict: a 3-finger palm-erase rub sometimes
/// shrank the window instead of erasing — Windows read the rub as
/// "swipe down = show desktop". The known HKCU switches (see
/// <see cref="TouchGestureLogic.Values"/>) are forced to their
/// disabled values, originals
/// journaled to disk first, and restored exactly (value back, or
/// deleted if it never existed) when the last holder releases, on
/// app close, or on next start after a crash (stale journal).
///
/// Trial addition: Apply(hwnd)/Restore(hwnd) block OS gesture
/// messages (WM_GESTURE: pan/zoom/rotate/two-finger-tap/
/// press-and-tap) for one window via SetGestureConfig, capturing
/// the window's original configuration first so Restore puts it
/// back exactly. Callable only — nothing calls it yet, so board
/// behaviour is unchanged until a caller wires it (e.g. window
/// OnSourceInitialized -> Apply, close -> Restore). Honest limit:
/// SetGestureConfig governs gesture messages to THIS window; the
/// shell's system-wide 3/4-finger swipes (show desktop etc.) are
/// a different path and may still fire — the registry switches
/// below remain the tool for those. Every failure is a logged
/// no-op, never a throw.
///
/// Honest limit: some Windows builds cache these settings and only
/// apply a registry change after sign-out, so this may not bite in
/// the very first session on every board. It is still applied (it
/// persists for later sessions while fullscreen), WM_SETTINGCHANGE
/// is broadcast to nudge Explorer, and the fullscreen guard's fast
/// snap-back covers the gap. Never throws.
/// </summary>
public static class WindowsTouchGestures
{
    private static readonly object Gate = new();
    private static int _holders;
    private static List<GestureJournalEntry>? _journal;
    // Values Windows policy-locked this session (e.g. HKCU Policies
    // EdgeUI on a managed/school PC): skip silently after one info
    // line instead of an exception stack on every fullscreen toggle.
    private static readonly HashSet<string> DeniedValueIds = new();

    private static string JournalPath => Path.Combine(
        AnnotationStore.AppDataDir, "touch-gestures-journal.json");

    /// <summary>Take a hold (fullscreen / overlay). First hold
    /// journals originals and disables the gestures.</summary>
    public static void Acquire(string reason)
    {
        lock (Gate)
        {
            _holders++;
            if (_holders > 1) return;
            try { DisableLocked(reason); }
            catch (Exception ex)
            {
                ErrorLog.Append(ex, "WindowsTouchGestures.Acquire");
            }
        }
    }

    /// <summary>Drop a hold; last release restores originals.</summary>
    public static void Release(string reason)
    {
        lock (Gate)
        {
            if (_holders > 0) _holders--;
            if (!TouchGestureLogic.ShouldRestore(_holders)) return;
            try { RestoreLocked(reason); }
            catch (Exception ex)
            {
                ErrorLog.Append(ex, "WindowsTouchGestures.Release");
            }
        }
    }

    /// <summary>App closing: restore regardless of holders.</summary>
    public static void ReleaseAll(string reason)
    {
        lock (Gate)
        {
            _holders = 0;
            try { RestoreLocked(reason); }
            catch (Exception ex)
            {
                ErrorLog.Append(ex, "WindowsTouchGestures.ReleaseAll");
            }
        }
    }

    /// <summary>Startup: a journal left behind means the previous run
    /// died while gestures were disabled — put the user's original
    /// settings back before doing anything else.</summary>
    public static void RestoreStaleJournal()
    {
        lock (Gate)
        {
            try
            {
                if (_holders > 0 || !File.Exists(JournalPath)) return;
                _journal = LoadJournal();
                if (_journal == null)
                {
                    File.Delete(JournalPath); // corrupt: never trust it
                    return;
                }
                ErrorLog.AppendInfo(
                    "touch gestures: stale journal found (previous run " +
                    "ended while disabled), restoring originals", "Input");
                RestoreLocked("stale-journal");
            }
            catch (Exception ex)
            {
                ErrorLog.Append(ex, "WindowsTouchGestures.RestoreStale");
            }
        }
    }


    // ----- SetGestureConfig trial (per-window OS gesture block) --

    // Gesture ids / flags (winuser.h). dwID 0 = global config;
    // GC_ALLGESTURES in dwBlock blocks every gesture message.
    private const uint GidZoom = 3;
    private const uint GidPan = 4;
    private const uint GidRotate = 5;
    private const uint GidTwoFingerTap = 6;
    private const uint GidPressAndTap = 7;
    private const uint GcAllGestures = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct GestureConfig
    {
        public uint Id;
        public uint Want;
        public uint Block;
    }

    // Original per-window configs captured before blocking, keyed
    // by hwnd. A null value means capture failed: Restore then
    // re-enables all gestures explicitly (logged).
    private static readonly Dictionary<IntPtr, GestureConfig[]?>
        GestureOriginals = new();
    private static readonly HashSet<IntPtr> EarlyApplied = new();
    // FEEDBACK_TYPE 1..11: touch/pen contact, tap, double-tap,
    // press-and-hold, right-tap, barrel + gesture press-and-tap
    // visual feedback. Originals captured per window.
    private static readonly Dictionary<IntPtr, bool?[]>
        FeedbackOriginals = new();

    /// <summary>Early block from OnSourceInitialized: OS
    /// gesture messages are blocked for the main window from
    /// the start, not only after the first fullscreen toggle.
    /// Fullscreen exit must not restore this early block; app
    /// close Restore does. Policy-guarded, never throws.</summary>
    public static bool ApplyEarly(HwndSource? source) =>
        ApplyEarly(source?.Handle ?? IntPtr.Zero);

    /// <summary>IntPtr form for the Foundation gesture-block
    /// service (interface carries no WPF types). Identical
    /// behaviour: zero hwnd is the same logged no-op.</summary>
    public static bool ApplyEarly(IntPtr hwnd)
    {
        bool ok = Apply(hwnd, "source-initialized");
        if (ok && hwnd != IntPtr.Zero)
        {
            lock (Gate) EarlyApplied.Add(hwnd);
            DiagnosticsLog.Artefact(
                Models.ToolArtefact.GestureConfigEarlyApplied,
                $"hwnd={hwnd}");
        }
        return ok;
    }

    /// <summary>Fullscreen-exit restore that preserves an
    /// early-applied block (LagFixPolicy).</summary>
    public static bool RestoreOnFullscreenExit(HwndSource? source) =>
        RestoreOnFullscreenExit(source?.Handle ?? IntPtr.Zero);

    /// <summary>IntPtr form; see ApplyEarly(IntPtr).</summary>
    public static bool RestoreOnFullscreenExit(IntPtr hwnd)
    {
        bool early;
        lock (Gate)
            early = hwnd != IntPtr.Zero
                    && EarlyApplied.Contains(hwnd);
        if (!Models.LagFixPolicy
                .ShouldRestoreOnFullscreenExit(early))
            return true; // early block stays until app close
        return Restore(hwnd, "exit-fullscreen");
    }

    /// <summary>Block OS gesture messages for this window
    /// (SetGestureConfig, GC_ALLGESTURES). Idempotent: a second
    /// Apply on the same hwnd keeps the first captured originals.
    /// Safe no-op (returns false, logged) on a zero hwnd,
    /// non-Windows, or any API failure.</summary>
    public static bool Apply(IntPtr hwnd, string reason = "trial")
    {
        lock (Gate)
        {
            if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindows())
            {
                ErrorLog.AppendInfo(
                    $"SetGestureConfig Apply skipped ({reason}): " +
                    (hwnd == IntPtr.Zero ? "zero hwnd" : "not Windows"),
                    "Input");
                return false;
            }
            if (GestureOriginals.ContainsKey(hwnd))
            {
                ApplyFeedbackOff(hwnd, reason);
                return true;
            }
            try
            {
                GestureOriginals[hwnd] = CaptureGestureConfig(hwnd);
                var block = new[]
                {
                    new GestureConfig
                    {
                        Id = 0, Want = 0, Block = GcAllGestures,
                    },
                };
                bool ok = SetGestureConfig(hwnd, 0,
                    (uint)block.Length, block,
                    (uint)Marshal.SizeOf<GestureConfig>());
                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    GestureOriginals.Remove(hwnd);
                    ErrorLog.AppendInfo(
                        $"SetGestureConfig Apply failed ({reason}) " +
                        $"hwnd={hwnd} win32Error={err}; gestures " +
                        "unchanged", "Input");
                    return false;
                }
                var readback = CaptureGestureConfig(hwnd);
                string verify = readback == null
                    ? "readback unavailable"
                    : string.Join(",", readback.Select(c =>
                        $"id{c.Id}:want{c.Want}/block{c.Block}"));
                ErrorLog.AppendInfo(
                    $"SetGestureConfig applied ({reason}) hwnd={hwnd}: " +
                    "all OS gesture messages blocked for this window " +
                    $"(verify {verify}; shell 3/4/5-finger swipes " +
                    "are a separate path, registry switches still " +
                    "apply)", "Input");
                DiagnosticsLog.Log("gestures",
                    $"SetGestureConfig applied ({reason}) " +
                    $"hwnd={hwnd} verify {verify}");
                ApplyFeedbackOff(hwnd, reason);
                VerifyTouchWindow(hwnd, reason);
                return true;
            }
            catch (Exception ex)
            {
                // DllNotFound / EntryPointNotFound on odd builds:
                // logged no-op, input keeps working as before.
                GestureOriginals.Remove(hwnd);
                ErrorLog.Append(ex, "WindowsTouchGestures.Apply");
                return false;
            }
        }
    }

    /// <summary>HwndSource convenience for WPF callers:
    /// Apply(PresentationSource.FromVisual(window) as HwndSource)
    /// once the window has a handle. Null source = logged no-op.</summary>
    public static bool Apply(HwndSource? source,
                             string reason = "trial") =>
        Apply(source?.Handle ?? IntPtr.Zero, reason);

    /// <summary>Restore the window's captured gesture config
    /// exactly. No-op (false) when Apply never succeeded for this
    /// hwnd; failures are logged, never thrown. Call before the
    /// window handle is destroyed.</summary>
    public static bool Restore(IntPtr hwnd, string reason = "trial")
    {
        lock (Gate)
        {
            if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindows())
                return false;
            if (!GestureOriginals.TryGetValue(hwnd, out var original))
                return false;
            GestureOriginals.Remove(hwnd);
            EarlyApplied.Remove(hwnd);
            RestoreFeedback(hwnd, reason);
            try
            {
                // Capture failed at Apply time: explicitly re-enable
                // every gesture id rather than leaving the block on.
                var config = original ?? new[]
                {
                    new GestureConfig { Id = GidZoom, Want = 1 },
                    new GestureConfig { Id = GidPan, Want = 1 },
                    new GestureConfig { Id = GidRotate, Want = 1 },
                    new GestureConfig { Id = GidTwoFingerTap, Want = 1 },
                    new GestureConfig { Id = GidPressAndTap, Want = 1 },
                };
                bool ok = SetGestureConfig(hwnd, 0,
                    (uint)config.Length, config,
                    (uint)Marshal.SizeOf<GestureConfig>());
                ErrorLog.AppendInfo(
                    ok
                        ? $"SetGestureConfig restored ({reason}) " +
                          $"hwnd={hwnd}" +
                          (original == null
                              ? " (originals uncaptured: all gestures " +
                                "re-enabled)"
                              : " to captured originals")
                        : $"SetGestureConfig Restore failed ({reason}) " +
                          $"hwnd={hwnd} win32Error=" +
                          $"{Marshal.GetLastWin32Error()}",
                    "Input");
                return ok;
            }
            catch (Exception ex)
            {
                ErrorLog.Append(ex, "WindowsTouchGestures.Restore");
                return false;
            }
        }
    }

    /// <summary>HwndSource convenience; see Apply(HwndSource).</summary>
    public static bool Restore(HwndSource? source,
                               string reason = "trial") =>
        Restore(source?.Handle ?? IntPtr.Zero, reason);

    private static void ApplyFeedbackOff(IntPtr hwnd, string reason)
    {
        if (FeedbackOriginals.ContainsKey(hwnd)) return;
        var originals = new bool?[11];
        int verifiedOff = 0;
        for (uint type = 1; type <= 11; type++)
        {
            try
            {
                uint size = 4; int value = 0;
                if (GetWindowFeedbackSetting(hwnd, type, 0,
                        ref size, ref value))
                    originals[type - 1] = value != 0;
                int off = 0;
                if (SetWindowFeedbackSetting(hwnd, type, 0, 4, ref off))
                {
                    uint rs = 4; int read = -1;
                    if (GetWindowFeedbackSetting(hwnd, type, 0,
                            ref rs, ref read) && read == 0)
                        verifiedOff++;
                }
            }
            catch { /* older build: logged by count below */ }
        }
        FeedbackOriginals[hwnd] = originals;
        DiagnosticsLog.Log("gestures",
            $"window feedback off ({reason}) hwnd={hwnd} " +
            $"verifiedOff={verifiedOff}/11");
        ErrorLog.AppendInfo(
            $"window feedback off ({reason}) hwnd={hwnd} " +
            $"verifiedOff={verifiedOff}/11", "Input");
    }

    private static void RestoreFeedback(IntPtr hwnd, string reason)
    {
        if (!FeedbackOriginals.TryGetValue(hwnd, out var originals))
            return;
        FeedbackOriginals.Remove(hwnd);
        int restored = 0;
        for (uint type = 1; type <= 11; type++)
        {
            // Uncaptured original: re-enable (Windows default).
            int value = originals[type - 1] == false ? 0 : 1;
            try
            {
                if (SetWindowFeedbackSetting(hwnd, type, 0, 4,
                        ref value))
                    restored++;
            }
            catch { /* window may already be gone */ }
        }
        DiagnosticsLog.Log("gestures",
            $"window feedback restored ({reason}) hwnd={hwnd} " +
            $"restored={restored}/11");
    }

    /// <summary>Trial4: WM_TOUCH delivery (the native contact-
    /// size layer) needs the window registered as a touch
    /// window. WPF normally registers it; verify and log, and
    /// register with TWF_WANTPALM only if it is missing, so
    /// palm contacts are reported instead of rejected by the
    /// OS before the app can classify them (Note method:
    /// the app, not the OS, decides palm vs finger).</summary>
    private static void VerifyTouchWindow(
        IntPtr hwnd, string reason)
    {
        try
        {
            uint flags = 0;
            bool isTouch = IsTouchWindow(hwnd, ref flags);
            bool registered = isTouch;
            if (!isTouch)
                registered = RegisterTouchWindow(
                    hwnd, TwfWantPalm);
            DiagnosticsLog.Log("gestures",
                $"touchWindow ({reason}) hwnd={hwnd} " +
                $"isTouchWindow={isTouch} flags={flags:X} " +
                $"registered={registered} " +
                $"err={(registered ? 0 : Marshal.GetLastWin32Error())}");
        }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "WindowsTouchGestures.TouchWindow");
        }
    }

    private const uint TwfWantPalm = 0x00000002;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterTouchWindow(
        IntPtr hwnd, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsTouchWindow(
        IntPtr hwnd, ref uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowFeedbackSetting(
        IntPtr hwnd, uint feedback, uint flags, uint size,
        ref int config);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowFeedbackSetting(
        IntPtr hwnd, uint feedback, uint flags, ref uint size,
        ref int config);

    /// <summary>Read the window's current per-gesture config so
    /// Restore can put it back exactly. Null on any failure.</summary>
    private static GestureConfig[]? CaptureGestureConfig(IntPtr hwnd)
    {
        try
        {
            // Global config first (id 0): some builds reject
            // the per-id array with win32Error=87.
            var global = new[] { new GestureConfig { Id = 0 } };
            if (GetGestureConfig(hwnd, 0, 1, global,
                    (uint)Marshal.SizeOf<GestureConfig>()))
                return global;
            var config = new[]
            {
                new GestureConfig { Id = GidZoom },
                new GestureConfig { Id = GidPan },
                new GestureConfig { Id = GidRotate },
                new GestureConfig { Id = GidTwoFingerTap },
                new GestureConfig { Id = GidPressAndTap },
            };
            bool ok = GetGestureConfig(hwnd, 0, (uint)config.Length,
                config, (uint)Marshal.SizeOf<GestureConfig>());
            if (!ok)
                ErrorLog.AppendInfo(
                    $"GetGestureConfig failed hwnd={hwnd} " +
                    $"win32Error={Marshal.GetLastWin32Error()}; " +
                    "Restore will re-enable all gestures", "Input");
            return ok ? config : null;
        }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "WindowsTouchGestures.CaptureGesture");
            return null;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetGestureConfig(
        IntPtr hwnd, uint reserved, uint count,
        [In] GestureConfig[] config, uint size);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGestureConfig(
        IntPtr hwnd, uint reserved, uint count,
        [In, Out] GestureConfig[] config, uint size);


    /// <summary>Permanent opt-in block: writes ALL gesture
    /// switches (every category — touchscreen, touchpad, edge,
    /// press-and-hold, pen flicks, feedback, hot corners,
    /// pen-workspace button) and does NOT restore them on
    /// deactivate/close, so the disabled values are present at
    /// sign-in (Windows caches them then — the temporary hold
    /// alone could never bite). Off writes each value's enabled
    /// default back (EnabledValue: Disable* corners 0,
    /// GestureVisualization bitmask 31, Wisp modes 1, rest 1).
    /// Every write is read back and logged per value; a
    /// non-DWORD original is never overwritten and a
    /// policy-locked value is skipped, both counted as not
    /// verified. A choice made during a temporary hold is
    /// folded into the journal so the hold's restore lands on
    /// the permanent target instead of undoing it.
    /// Honest limit: the shell may cache these until sign-out,
    /// so 3/4/5-finger swipes can still fire this session; the
    /// fullscreen snap-back (unchanged) covers the gap.
    /// Essential pen/touch/pinch switches are never written
    /// (TouchGestureLogic.ForbiddenNames). Never throws.</summary>
    public static bool SetPermanentGestureBlock(bool off)
    {
        lock (Gate)
        {
            bool allOk = true;
            var detail = new List<string>();
            bool journalTouched = false;
            foreach (var v in TouchGestureLogic.PermanentValues)
            {
                int target = TouchGestureLogic
                    .PermanentTarget(v, off);
                if (DeniedValueIds.Contains(v.Id))
                {
                    allOk = false;
                    detail.Add($"{v.Name}:policy-locked skipped");
                    continue;
                }
                try
                {
                    using var key = Registry.CurrentUser
                        .CreateSubKey(v.KeyPath);
                    if (key == null)
                    {
                        allOk = false;
                        detail.Add($"{v.Name}:key unavailable");
                        continue;
                    }
                    object? raw = key.GetValue(v.Name);
                    if (raw != null && raw is not int)
                    {
                        // Never overwrite data we cannot put
                        // back exactly (same rule as the hold).
                        allOk = false;
                        detail.Add(
                            $"{v.Name}:non-DWORD original skipped");
                        continue;
                    }
                    key.SetValue(v.Name, target,
                                 RegistryValueKind.DWord);
                    bool verified = key.GetValue(v.Name) is int got
                                    && got == target;
                    if (!verified) allOk = false;
                    detail.Add(verified
                        ? $"{v.Name}={target} verified"
                        : $"{v.Name}:readback NOT {target}");
                    if (verified && _journal != null)
                        journalTouched |= TouchGestureLogic
                            .ApplyPermanentToJournal(
                                _journal, v, target);
                }
                catch (Exception ex) when (IsAccessDenied(ex))
                {
                    allOk = false;
                    DeniedValueIds.Add(v.Id);
                    detail.Add($"{v.Name}:policy-locked skipped");
                }
                catch (Exception ex)
                {
                    allOk = false;
                    detail.Add($"{v.Name}:failed {ex.GetType().Name}");
                }
            }
            if (journalTouched && _journal != null)
            {
                try { SaveJournal(_journal); }
                catch (Exception ex)
                {
                    ErrorLog.Append(ex,
                        "WindowsTouchGestures.PermanentJournal");
                }
            }
            string summary =
                $"permanent gesture block off={off} " +
                $"categories={string.Join("+", TouchGestureLogic.Categories)} " +
                $"verified={allOk}: {string.Join(", ", detail)}. " +
                "Note: shell may apply only after sign-out; " +
                "fullscreen snap-back covers this session.";
            DiagnosticsLog.Log("gestures", summary);
            ErrorLog.AppendInfo(summary, "Input");
            BroadcastSettingChange();
            return allOk;
        }
    }

    private static void DisableLocked(string reason)
    {
        // A journal already on disk (crash, then fullscreen again
        // before startup restore ran) holds the TRUE originals:
        // keep it, never overwrite with our own disabled values.
        _journal = LoadJournal() ?? CaptureOriginals();
        // Journal from an older build may lack newer switches:
        // capture those originals now (untouched so far) and
        // merge, so every known switch is covered this hold.
        var knownIds = _journal
            .Select(e => e.KeyPath + "\\" + e.Name).ToHashSet();
        foreach (var extra in CaptureOriginals())
            if (!knownIds.Contains(extra.KeyPath + "\\" + extra.Name))
                _journal.Add(extra);
        SaveJournal(_journal); // on disk BEFORE touching registry
        var changed = new List<string>();
        var verified = new List<string>();
        foreach (var e in _journal)
        {
            string id = e.KeyPath + "\\" + e.Name;
            if (e.Unsupported)
            {
                e.Changed = false;
                verified.Add($"{e.Name}:unsupported-original skipped");
                continue;
            }
            if (DeniedValueIds.Contains(id)) { e.Changed = false; continue; }
            int target = TouchGestureLogic.Find(e.KeyPath, e.Name)
                ?.DisabledValue ?? TouchGestureLogic.DisabledValue;
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(e.KeyPath)
                    ?? throw new InvalidOperationException(
                        "Registry key could not be created: " + e.KeyPath);
                key.SetValue(e.Name, target, RegistryValueKind.DWord);
                // Read back: only a verified 0 counts as
                // applied (policy/driver may silently revert).
                object? applied = key.GetValue(e.Name);
                e.Changed = applied is int av && av == target;
                if (e.Changed)
                {
                    changed.Add(e.Name);
                    verified.Add(
                        $"{e.Name}:{(e.Existed ? e.Value.ToString() : "absent")}->{target} verified");
                }
                else
                    verified.Add(
                        $"{e.Name}:readback={(applied?.ToString() ?? "absent")} NOT applied");
            }
            catch (Exception ex) when (IsAccessDenied(ex))
            {
                // One policy-locked value must not abort the rest,
                // and it was never changed: restore skips it.
                e.Changed = false;
                if (DeniedValueIds.Add(id))
                    ErrorLog.AppendInfo(
                        $"touch gestures: {id} is policy-locked " +
                        "(access denied); skipping it this session, " +
                        "other switches still apply", "Input");
            }
        }
        // Persist Changed flags; if nothing could be changed there
        // is nothing to restore after a crash, so no journal.
        if (changed.Count == 0)
        {
            try { File.Delete(JournalPath); } catch { /* best effort */ }
        }
        else SaveJournal(_journal);
        if (changed.Count > 0) BroadcastSettingChange();
        string summary =
            $"touch gestures disabled ({reason}): " +
            (verified.Count == 0
                ? "no switch could be changed"
                : string.Join(", ", verified)) +
            ". Note: some Windows builds apply this only after " +
            "sign-out; fullscreen snap-back covers this session.";
        ErrorLog.AppendInfo(summary, "Input");
        DiagnosticsLog.Log("gestures", summary);
    }

    private static void RestoreLocked(string reason)
    {
        _journal ??= LoadJournal();
        if (_journal == null) return;
        var failed = new HashSet<string>();
        int restored = 0;
        foreach (var e in _journal)
        {
            // Never-changed (policy-locked) values need no restore.
            // Legacy journals have Changed=false throughout; those
            // entries are attempted once below via the fallback.
            if (e.Unsupported) continue;
            if (!e.Changed && _journal.Any(x => x.Changed)) continue;
            string id = e.KeyPath + "\\" + e.Name;
            if (DeniedValueIds.Contains(id)) continue;
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(e.KeyPath);
                if (key == null) continue;
                if (e.Existed)
                    key.SetValue(e.Name, e.Value, RegistryValueKind.DWord);
                else
                    key.DeleteValue(e.Name, throwOnMissingValue: false);
                object? back = key.GetValue(e.Name);
                bool okBack = e.Existed
                    ? back is int bv && bv == e.Value
                    : back == null;
                if (okBack) restored++;
                else if (e.Changed) failed.Add(id);
                DiagnosticsLog.Log("gestures",
                    $"restore {e.Name} -> " +
                    $"{(e.Existed ? e.Value.ToString() : "absent")} " +
                    $"readback={(back?.ToString() ?? "absent")} " +
                    $"verified={okBack}");
            }
            catch (Exception ex) when (IsAccessDenied(ex))
            {
                if (DeniedValueIds.Add(id))
                    ErrorLog.AppendInfo(
                        $"touch gestures: cannot restore {id} " +
                        "(policy-locked); leaving it and clearing " +
                        "the journal instead of retrying forever",
                        "Input");
                // Not added to failed: we cannot restore it, and
                // keeping the journal made every start report a
                // stale journal and throw again (v1.0.8 log).
            }
            catch (Exception)
            {
                if (e.Changed) failed.Add(id);
            }
        }
        var remaining = TouchGestureLogic.RemainingAfterRestore(
            _journal, failed);
        if (remaining.Count == 0)
        {
            _journal = null;
            try { File.Delete(JournalPath); } catch { /* best effort */ }
        }
        else
        {
            _journal = remaining;
            SaveJournal(remaining);
        }
        if (restored > 0) BroadcastSettingChange();
        ErrorLog.AppendInfo(
            $"touch gestures restored to originals ({reason}) " +
            $"verified={restored} failed={failed.Count}", "Input");
        DiagnosticsLog.Log("gestures",
            $"restored ({reason}) verified={restored} " +
            $"failed={failed.Count}");
    }

    private static bool IsAccessDenied(Exception ex) =>
        ex is UnauthorizedAccessException
            or System.Security.SecurityException;

    private static List<GestureJournalEntry> CaptureOriginals()
    {
        var entries = new List<GestureJournalEntry>();
        foreach (var v in TouchGestureLogic.Values)
        {
            object? raw = null;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(v.KeyPath);
                raw = key?.GetValue(v.Name);
            }
            catch (Exception ex) when (IsAccessDenied(ex))
            {
                if (DeniedValueIds.Add(v.Id))
                    ErrorLog.AppendInfo(
                        $"touch gestures: {v.Id} is policy-locked " +
                        "(access denied); skipping it this session",
                        "Input");
            }
            entries.Add(new GestureJournalEntry
            {
                KeyPath = v.KeyPath,
                Name = v.Name,
                Existed = raw is int,
                Value = raw is int i ? i : 0,
                Unsupported = raw != null && raw is not int,
            });
        }
        return entries;
    }

    private static List<GestureJournalEntry>? LoadJournal()
    {
        try
        {
            if (!File.Exists(JournalPath)) return null;
            var entries = JsonSerializer.Deserialize<
                List<GestureJournalEntry>>(File.ReadAllText(JournalPath));
            return TouchGestureLogic.JournalValid(entries)
                ? entries : null;
        }
        catch { return null; }
    }

    private static void SaveJournal(List<GestureJournalEntry> entries)
    {
        Directory.CreateDirectory(AnnotationStore.AppDataDir);
        string tmp = JournalPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(entries));
        File.Move(tmp, JournalPath, overwrite: true);
    }

    // Nudge Explorer/shell to re-read settings; some builds honour
    // it immediately, others still want sign-out (logged above).
    private static void BroadcastSettingChange()
    {
        // Fire-and-forget: 7 shell broadcasts can each wait up
        // to 200ms on a hung window — that wait must never sit
        // on opening, deactivation or closing.
        _ = Task.Run(() =>
        {
        try
        {
            SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE,
                IntPtr.Zero, "Policy", SMTO_ABORTIFHUNG, 200, out _);
            SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE,
                IntPtr.Zero, "intl", SMTO_ABORTIFHUNG, 200, out _);
            SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE,
                IntPtr.Zero, "PrecisionTouchPad",
                SMTO_ABORTIFHUNG, 200, out _);
            foreach (string area in new[]
                     { "Touch", "Pen", "Cursors", "EdgeUI",
                       "PenWorkspace" })
                SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE,
                    IntPtr.Zero, area, SMTO_ABORTIFHUNG, 200, out _);
        }
        catch { /* best effort */ }
        });
    }

    private const int WM_SETTINGCHANGE = 0x001A;
    private const int SMTO_ABORTIFHUNG = 0x0002;
    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, int msg, IntPtr wParam, string lParam,
        int flags, int timeout, out IntPtr result);
}
