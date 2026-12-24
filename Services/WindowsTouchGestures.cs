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
/// <see cref="TouchGestureLogic.Values"/>) are forced to 0, originals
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

    /// <summary>Early block from OnSourceInitialized: OS
    /// gesture messages are blocked for the main window from
    /// the start, not only after the first fullscreen toggle.
    /// Fullscreen exit must not restore this early block; app
    /// close Restore does. Policy-guarded, never throws.</summary>
    public static bool ApplyEarly(HwndSource? source)
    {
        bool ok = Apply(source, "source-initialized");
        if (ok && source != null)
        {
            lock (Gate) EarlyApplied.Add(source.Handle);
            DiagnosticsLog.Artefact(
                Models.ToolArtefact.GestureConfigEarlyApplied,
                $"hwnd={source.Handle}");
        }
        return ok;
    }

    /// <summary>Fullscreen-exit restore that preserves an
    /// early-applied block (LagFixPolicy).</summary>
    public static bool RestoreOnFullscreenExit(HwndSource? source)
    {
        bool early;
        lock (Gate)
            early = source != null
                    && EarlyApplied.Contains(source.Handle);
        if (!Models.LagFixPolicy
                .ShouldRestoreOnFullscreenExit(early))
            return true; // early block stays until app close
        return Restore(source, "exit-fullscreen");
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
            if (GestureOriginals.ContainsKey(hwnd)) return true;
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
                ErrorLog.AppendInfo(
                    $"SetGestureConfig applied ({reason}) hwnd={hwnd}: " +
                    "all OS gesture messages blocked for this window " +
                    "(trial; shell 3/4-finger swipes are a separate " +
                    "path, registry switches still apply)", "Input");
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

    /// <summary>Read the window's current per-gesture config so
    /// Restore can put it back exactly. Null on any failure.</summary>
    private static GestureConfig[]? CaptureGestureConfig(IntPtr hwnd)
    {
        try
        {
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

    private static void DisableLocked(string reason)
    {
        // A journal already on disk (crash, then fullscreen again
        // before startup restore ran) holds the TRUE originals:
        // keep it, never overwrite with our own disabled values.
        _journal = LoadJournal() ?? CaptureOriginals();
        SaveJournal(_journal); // on disk BEFORE touching registry
        var changed = new List<string>();
        foreach (var e in _journal)
        {
            string id = e.KeyPath + "\\" + e.Name;
            if (DeniedValueIds.Contains(id)) { e.Changed = false; continue; }
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(e.KeyPath)
                    ?? throw new InvalidOperationException(
                        "Registry key could not be created: " + e.KeyPath);
                key.SetValue(e.Name, TouchGestureLogic.DisabledValue,
                             RegistryValueKind.DWord);
                e.Changed = true;
                changed.Add(e.Name);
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
        ErrorLog.AppendInfo(
            $"touch gestures disabled ({reason}): " +
            (changed.Count == 0
                ? "no switch could be changed"
                : string.Join(", ", changed.Select(n => n + "=0"))) +
            ". Note: some Windows builds apply this only after " +
            "sign-out; fullscreen snap-back covers this session.",
            "Input");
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
                restored++;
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
            $"touch gestures restored to originals ({reason})", "Input");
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
        try
        {
            SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE,
                IntPtr.Zero, "Policy", SMTO_ABORTIFHUNG, 200, out _);
            SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE,
                IntPtr.Zero, "intl", SMTO_ABORTIFHUNG, 200, out _);
        }
        catch { /* best effort */ }
    }

    private const int WM_SETTINGCHANGE = 0x001A;
    private const int SMTO_ABORTIFHUNG = 0x0002;
    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, int msg, IntPtr wParam, string lParam,
        int flags, int timeout, out IntPtr result);
}
