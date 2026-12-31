using System.Runtime.InteropServices;
using Microsoft.Win32;
using System.Windows.Media;
using AhsAnnotate.Models;

namespace AhsAnnotate.Services;

/// <summary>
/// Thin WPF/OS adapter over <see cref="RenderPolicy"/> and
/// <see cref="HardwareProfile"/>: reads the live render tier and,
/// once, the machine's RAM + logical cores.
///
/// Tier is read on demand (not cached) so the About line stays
/// truthful if the tier changes mid-session (driver reset, RDP
/// session, GPU switch). The profile is computed once from the
/// tier at first use: RAM/cores do not change, and if the tier
/// later drops, every consumer still takes min(tier rule, profile
/// rule), so a drop is honoured; a rise never un-weakens a weak
/// PC mid-session.
/// </summary>
public static class GraphicsInfo
{
    public static int Tier => RenderPolicy.TierFromRaw(RenderCapability.Tier);

    private static readonly Lazy<HardwareProfile> BaseProfile = new(() =>
    {
        var (px, dpi, panelW, panelH) = PrimaryDisplay();
        var (gpuBytes, gpuSource) = GpuMemory();
        return HardwareProfile.For(Tier, TotalRamBytes(),
                            Environment.ProcessorCount,
                            isX86: !Environment.Is64BitProcess,
                            gpuMemoryBytes: gpuBytes,
                            displayPixels: px, dpiScale: dpi,
                            gpuSource: gpuSource,
                            displayWidthPx: panelW,
                            displayHeightPx: panelH);
    });

    /// <summary>The one profile for every PC. Measured
    /// RAM/GPU/panel ride along for diagnostics only.</summary>
    public static HardwareProfile Profile => BaseProfile.Value;

    /// <summary>GPU memory + source from the registry only
    /// (no DXGI/WMI): Display class and Video class adapter
    /// keys, qwMemorySize (dedicated, QWORD or REG_BINARY —
    /// the binary shape the old long/int-only reader missed,
    /// hence gpu=unknown on the tester board), MemorySize and
    /// AdapterRAM variants. Max over adapters; the winning
    /// value name + adapter string are logged as the source
    /// so a board log shows dedicated vs shared/ambiguous.
    /// 0 = unknown: adaptive policy decides by panel.</summary>
    private static (long Bytes, string Source) GpuMemory()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return (0, "non-windows");
            long best = 0;
            string bestSource = "unknown";
            string lastError = "";
            void Consider(RegistryKey sub, string where)
            {
              try
              {
                string adapter =
                    sub.GetValue("HardwareInformation.AdapterString")
                        as string
                    ?? sub.GetValue("DriverDesc") as string
                    ?? sub.GetValue("Device Description") as string
                    ?? "";
                foreach (string key in new[]
                         { "HardwareInformation.qwMemorySize",
                           "HardwareInformation.MemorySize",
                           "HardwareInformation.AdapterRAM",
                           "AdapterRAM", "MemorySize",
                           "DedicatedVideoMemory",
                           "SharedSystemMemory" })
                {
                    long v = TesterFixModule.ParseGpuMemoryValue(
                        sub.GetValue(key));
                    if (v > best)
                    {
                        best = v;
                        string kind = key.Contains("qwMemorySize")
                            || key.Contains("Dedicated")
                            ? "dedicated" : "shared-or-ambiguous";
                        bestSource = $"{where}:{key}({kind})"
                            + (adapter.Length > 0
                                ? $"[{adapter}]" : "");
                    }
                }
              }
              catch (Exception ex)
              {
                // One bad adapter subkey must not kill the scan
                // (trial fix: gpu=unknown registry-error).
                lastError = $"{where}:{ex.GetType().Name}";
              }
            }
            foreach (string classPath in new[]
                     { @"SYSTEM\CurrentControlSet\Control\Class\" +
                       "{4d36e968-e325-11ce-bfc1-08002be10318}",
                       @"SYSTEM\CurrentControlSet\Control\Video" })
            {
                using var cls = Registry.LocalMachine
                    .OpenSubKey(classPath);
                if (cls == null) continue;
                string where = classPath.Contains("Video")
                    ? "Video" : "DisplayClass";
                foreach (string name in cls.GetSubKeyNames())
                {
                  try
                  {
                    using var sub = cls.OpenSubKey(name);
                    if (sub == null) continue;
                    Consider(sub, where);
                    // Video\{guid}\0000 layout: one level down.
                    foreach (string child in sub.GetSubKeyNames())
                    {
                        if (child.Length != 4
                            || !child.All(char.IsDigit)) continue;
                        using var leaf = sub.OpenSubKey(child);
                        if (leaf != null) Consider(leaf, where);
                    }
                  }
                  catch (Exception ex)
                  {
                      lastError =
                          $"{where}\\{name}:{ex.GetType().Name}";
                  }
                }
            }
            if (best == 0 && lastError.Length > 0)
                bestSource = $"unknown(lastError={lastError})";
            return (best, bestSource);
        }
        catch (Exception ex)
        {
            return (0, $"registry-error:{ex.GetType().Name}");
        }
    }

    /// <summary>Primary panel pixels + size + DPI scale at
    /// startup (before any window): GetDC
    /// HORZRES/VERTRES/LOGPIXELSX. Panel size selects only
    /// the UHD resource pack (item 4), never quality.</summary>
    private static (long Pixels, double DpiScale, int WidthPx,
        int HeightPx) PrimaryDisplay()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return (0, 1, 0, 0);
            IntPtr dc = GetDC(IntPtr.Zero);
            if (dc == IntPtr.Zero) return (0, 1, 0, 0);
            try
            {
                int w = GetDeviceCaps(dc, 8);   // HORZRES
                int h = GetDeviceCaps(dc, 10);  // VERTRES
                int dpi = GetDeviceCaps(dc, 88); // LOGPIXELSX
                long px = w > 0 && h > 0 ? (long)w * h : 0;
                double scale = dpi > 0 ? dpi / 96.0 : 1;
                return (px, scale, Math.Max(0, w), Math.Max(0, h));
            }
            finally { ReleaseDC(IntPtr.Zero, dc); }
        }
        catch { return (0, 1, 0, 0); }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(IntPtr dc, int index);

    public static string Label => RenderPolicy.Label(Tier);

    /// <summary>Full diagnostic line for the startup log.</summary>
    public static string Describe() => Profile.Describe();

    /// <summary>
    /// Total physical RAM in bytes (0 = unknown). Primary source
    /// is the OS physical-memory total (GlobalMemoryStatusEx),
    /// because GC.GetGCMemoryInfo().TotalAvailableMemoryBytes can
    /// reflect a heap limit / 32-bit address-space cap instead of
    /// installed RAM on the win-x86 build, which would misclassify
    /// a strong PC running the x86 exe as weak. The GC figure is
    /// the fallback when the OS call fails.
    /// </summary>
    private static long TotalRamBytes()
    {
        try
        {
            var status = new MemoryStatusEx
            {
                Length = (uint)Marshal.SizeOf<MemoryStatusEx>(),
            };
            if (GlobalMemoryStatusEx(ref status)
                && status.TotalPhys > 0
                && status.TotalPhys <= (ulong)long.MaxValue)
                return (long)status.TotalPhys;
        }
        catch { /* fall through to the GC figure */ }
        try
        {
            long gc = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            return gc > 0 ? gc : 0;
        }
        catch
        {
            return 0; // unknown RAM: profile fails open (strong)
        }
    }

    /// <summary>
    /// One identical safety rule for every PC: cap the managed
    /// heap at 30% of known RAM (x86 at most 1 GiB) so the GC
    /// returns memory instead of ballooning into paging. Crash
    /// safety only; it never changes quality or budgets.
    /// Best-effort: any failure leaves the GC exactly as it was.
    /// Call once at startup, before the first window.
    /// </summary>
    public static void ApplyGcSafetyLimit()
    {
        long limit = Profile.GcHeapHardLimitBytes;
        if (limit <= 0) return;
        try
        {
            AppContext.SetData("System.GC.HeapHardLimit", (ulong)limit);
            GC.RefreshMemoryLimit();
            ErrorLog.AppendInfo(
                $"GC heap hard limit {limit / (1024 * 1024)} MiB " +
                "(one-path safety rule)", "Startup");
        }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "ApplyGcSafetyLimit");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(
        ref MemoryStatusEx buffer);
}
