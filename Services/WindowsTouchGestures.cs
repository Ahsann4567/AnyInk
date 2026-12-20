using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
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

    private static void DisableLocked(string reason)
    {
        // A journal already on disk (crash, then fullscreen again
        // before startup restore ran) holds the TRUE originals:
        // keep it, never overwrite with our own disabled values.
        _journal = LoadJournal() ?? CaptureOriginals();
        SaveJournal(_journal); // on disk BEFORE touching registry
        foreach (var v in TouchGestureLogic.Values)
        {
            using var key = Registry.CurrentUser.CreateSubKey(v.KeyPath);
            key?.SetValue(v.Name, TouchGestureLogic.DisabledValue,
                          RegistryValueKind.DWord);
        }
        BroadcastSettingChange();
        ErrorLog.AppendInfo(
            $"touch gestures disabled ({reason}): " +
            string.Join(", ", TouchGestureLogic.Values.Select(
                v => v.Name + "=0")) +
            ". Note: some Windows builds apply this only after " +
            "sign-out; fullscreen snap-back covers this session.",
            "Input");
    }

    private static void RestoreLocked(string reason)
    {
        _journal ??= LoadJournal();
        if (_journal == null) return;
        foreach (var e in _journal)
        {
            using var key = Registry.CurrentUser.CreateSubKey(e.KeyPath);
            if (key == null) continue;
            if (e.Existed)
                key.SetValue(e.Name, e.Value, RegistryValueKind.DWord);
            else
                key.DeleteValue(e.Name, throwOnMissingValue: false);
        }
        _journal = null;
        try { File.Delete(JournalPath); } catch { /* best effort */ }
        BroadcastSettingChange();
        ErrorLog.AppendInfo(
            $"touch gestures restored to originals ({reason})", "Input");
    }

    private static List<GestureJournalEntry> CaptureOriginals()
    {
        var entries = new List<GestureJournalEntry>();
        foreach (var v in TouchGestureLogic.Values)
        {
            using var key = Registry.CurrentUser.OpenSubKey(v.KeyPath);
            object? raw = key?.GetValue(v.Name);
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
