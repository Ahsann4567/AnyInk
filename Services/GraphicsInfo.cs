using System.Runtime.InteropServices;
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

    private static readonly Lazy<HardwareProfile> ProfileLazy = new(() =>
        HardwareProfile.For(Tier, TotalRamBytes(),
                            Environment.ProcessorCount,
                            isX86: !Environment.Is64BitProcess));

    /// <summary>Weak/strong profile for this machine (cached).</summary>
    public static HardwareProfile Profile => ProfileLazy.Value;

    public static string Label => RenderPolicy.Label(Tier) +
        (Profile.IsWeak ? " · Weak-PC mode"
                    : Profile.IsMid ? " · Mid profile" : "");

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
    /// Weak PCs only: cap the managed heap (30% of RAM) so the GC
    /// returns memory instead of ballooning into paging on a 4 GB
    /// machine. This is the runtime equivalent of ConserveMemory,
    /// scoped to weak hardware so a strong PC is untouched (a
    /// runtimeconfig ConserveMemory would apply to every PC).
    /// Best-effort: any failure leaves the GC exactly as it was.
    /// Call once at startup, before the first window.
    /// </summary>
    public static void ApplyGcLimitIfWeak()
    {
        long limit = Profile.GcHeapHardLimitBytes;
        if (limit <= 0) return;
        try
        {
            AppContext.SetData("System.GC.HeapHardLimit", (ulong)limit);
            GC.RefreshMemoryLimit();
            ErrorLog.AppendInfo(
                $"GC heap hard limit {limit / (1024 * 1024)} MiB " +
                "(Weak-PC mode)", "Startup");
        }
        catch (Exception ex)
        {
            ErrorLog.Append(ex, "ApplyGcLimitIfWeak");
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
