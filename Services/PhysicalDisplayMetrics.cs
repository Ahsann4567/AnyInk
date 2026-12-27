using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using AhsAnnotate.Models;

namespace AhsAnnotate.Services;

/// <summary>Physical display scale for palm-area mm conversion:
/// panel pixels-per-mm (EDID physical size via GetDeviceCaps
/// HORZRES/HORZSIZE on the monitor the window sits on) divided
/// by the actual Windows DPI scale. Cached briefly so the
/// pointer path never pays native calls per sample. When the
/// panel reports no trustworthy physical size (some TVs report
/// a placeholder), falls back to logical 96-DPI DIP and says
/// so in <see cref="Source"/> for diagnostics.</summary>
public static class PhysicalDisplayMetrics
{
    public readonly record struct Metrics(
        double DipPerMm, string Source, double DpiScale,
        int PixelWidth, int PhysicalWidthMm);

    private static Metrics _cached;
    private static IntPtr _cachedHwnd;
    private static DateTime _cachedUtc = DateTime.MinValue;
    private static readonly object Gate = new();

    public static Metrics For(Visual visual)
    {
        double scale = 1;
        IntPtr hwnd = IntPtr.Zero;
        try
        {
            scale = VisualTreeHelper.GetDpi(visual).DpiScaleX;
            if (Window.GetWindow(visual) is { } window
                && PresentationSource.FromVisual(window)
                    is HwndSource source)
                hwnd = source.Handle;
        }
        catch { }
        lock (Gate)
        {
            if (_cached.DipPerMm > 0 && hwnd == _cachedHwnd
                && Math.Abs(scale - _cached.DpiScale) < 0.01
                && (DateTime.UtcNow - _cachedUtc).TotalSeconds < 5)
                return _cached;
            _cached = Measure(hwnd, scale);
            _cachedHwnd = hwnd;
            _cachedUtc = DateTime.UtcNow;
            return _cached;
        }
    }

    private static Metrics Measure(IntPtr hwnd, double scale)
    {
        try
        {
            if (hwnd != IntPtr.Zero && OperatingSystem.IsWindows())
            {
                IntPtr monitor = MonitorFromWindow(hwnd, 2);
                var info = new MonitorInfoEx
                {
                    Size = Marshal.SizeOf<MonitorInfoEx>(),
                };
                if (monitor != IntPtr.Zero
                    && GetMonitorInfo(monitor, ref info))
                {
                    IntPtr dc = CreateDC(info.DeviceName, null,
                                         null, IntPtr.Zero);
                    if (dc != IntPtr.Zero)
                    {
                        try
                        {
                            int pxW = GetDeviceCaps(dc, HorzRes);
                            int pxH = GetDeviceCaps(dc, VertRes);
                            int mmW = GetDeviceCaps(dc, HorzSize);
                            int mmH = GetDeviceCaps(dc, VertSize);
                            double dipPerMm =
                                PalmAreaModule.DipPerMmFromPhysical(
                                    pxW, mmW, scale);
                            // Placeholder EDID sizes betray
                            // themselves by aspect mismatch.
                            bool aspectOk = pxH > 0 && mmH > 0
                                && Math.Abs(
                                    (double)pxW / pxH
                                    - (double)mmW / mmH)
                                   / ((double)pxW / pxH) < 0.08;
                            if (!double.IsNaN(dipPerMm) && aspectOk)
                                return new Metrics(
                                    dipPerMm, "panel-edid", scale,
                                    pxW, mmW);
                        }
                        finally { DeleteDC(dc); }
                    }
                }
            }
        }
        catch { }
        return new Metrics(PalmAreaModule.FallbackDipPerMm,
                           "logical-96dpi-fallback", scale, 0, 0);
    }

    private const int HorzSize = 4;
    private const int VertSize = 6;
    private const int HorzRes = 8;
    private const int VertRes = 10;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfoEx
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(
        IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(
        IntPtr monitor, ref MonitorInfoEx info);

    [DllImport("gdi32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr CreateDC(
        string driver, string? device, string? output,
        IntPtr initData);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(IntPtr dc, int index);
}
