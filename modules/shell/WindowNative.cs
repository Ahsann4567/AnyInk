using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using AhsAnnotate.Models;

namespace AhsAnnotate.Shell;

/// <summary>
/// Native window mechanics moved verbatim from
/// MainWindow.FullscreenTransition (trial8): one-commit
/// bounds, redraw suppression, and the WndProc subclass that
/// blocks OS gestures/syscommands and pins fullscreen
/// bounds. No WM_GETMINMAXINFO override (trial7: default
/// maximized geometry is correct).
/// </summary>
public static class WindowNative
{
    public static void SetBoundsAtomic(
        Window window, Rect dip, bool topmost)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero && OperatingSystem.IsWindows())
        {
            var dpi = VisualTreeHelper.GetDpi(window);
            var (x, y, w, h) =
                FullscreenTransitionModule.PhysicalBounds(
                    dip.Left, dip.Top, dip.Width, dip.Height,
                    dpi.DpiScaleX, dpi.DpiScaleY);
            bool ok = SetWindowPos(hwnd,
                topmost ? HwndTopmost : HwndNotopmost,
                x, y, w, h,
                SwpFrameChanged | SwpNoActivate | SwpNoCopyBits);
            if (ok) return;
        }
        window.Left = dip.Left;
        window.Top = dip.Top;
        window.Width = dip.Width;
        window.Height = dip.Height;
    }

    public static bool SuppressRedraw(
        Window window, bool suppress,
        Action<Exception, string> logError)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindows())
            return false;
        try
        {
            SendMessage(hwnd, WmSetRedraw,
                suppress ? IntPtr.Zero : new IntPtr(1),
                IntPtr.Zero);
            if (!suppress)
                RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero,
                    RdwInvalidate | RdwAllChildren | RdwUpdateNow);
            return true;
        }
        catch (Exception ex)
        {
            logError(ex, "FullscreenSuppressRedraw");
            return false;
        }
    }

    private const int WmSetRedraw = 0x000B;
    private const uint SwpNoCopyBits = 0x0100;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint RdwInvalidate = 0x0001;
    private const uint RdwAllChildren = 0x0080;
    private const uint RdwUpdateNow = 0x0100;
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNotopmost = new(-2);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd,
        IntPtr insertAfter, int x, int y, int width, int height,
        uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int msg,
        IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr hwnd,
        IntPtr updateRect, IntPtr updateRegion, uint flags);
}

/// <summary>WndProc subclass: while fullscreen or a hand is
/// on the board, the OS may not minimize/move/restore this
/// window and fullscreen bounds+z-order are pinned.</summary>
public sealed class GestureBlocker
{
    private readonly IWindowShellHost _host;
    private readonly Func<bool> _transitioning;
    private readonly Func<bool> _suppress;
    private WndProcDelegate? _proc;
    private IntPtr _origWndProc;

    public GestureBlocker(IWindowShellHost host,
        Func<bool> transitioning, Func<bool> suppress)
    {
        _host = host;
        _transitioning = transitioning;
        _suppress = suppress;
    }

    public void Install()
    {
        if (!OperatingSystem.IsWindows()) return;
        var window = _host.Window;
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        _proc = GestureBlockProc;
        _origWndProc = SetWindowLongPtr(hwnd, GwlpWndProc,
            Marshal.GetFunctionPointerForDelegate(_proc));
        _host.Log("bounds",
            $"gesture subclass installed orig={_origWndProc}");
        window.Closed += (_, _) =>
        {
            if (_origWndProc != IntPtr.Zero)
                SetWindowLongPtr(hwnd, GwlpWndProc, _origWndProc);
        };
    }

    private delegate IntPtr WndProcDelegate(
        IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    private const int GwlpWndProc = -4;
    private const int WmSysCommand = 0x0112;
    private const int WmWindowPosChanging = 0x0046;
    private const int WmGesture = 0x0119;
    private const int ScSize = 0xF000;
    private const int ScMove = 0xF010;
    private const int ScMinimize = 0xF020;
    private const int ScRestore = 0xF120;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public IntPtr Hwnd, HwndInsertAfter;
        public int X, Y, Cx, Cy;
        public uint Flags;
    }

    private IntPtr GestureBlockProc(IntPtr hwnd, int msg,
        IntPtr wParam, IntPtr lParam)
    {
        try
        {
            int contacts = _host.TouchContactCount;
            bool palm = _host.PalmErasing;
            bool fullscreen = _host.IsFullscreen;
            if (msg == WmGesture && !_host.IsClosing
                && (fullscreen || contacts >= 2 || palm))
            {
                _host.Log("gestures",
                    $"blocked WM_GESTURE fullscreen={fullscreen} " +
                    $"contacts={contacts} palm={palm}");
                return IntPtr.Zero;
            }
            if (msg == WmSysCommand && !_host.IsClosing
                && !_transitioning() && !_suppress())
            {
                int cmd = (int)wParam & 0xFFF0;
                if ((cmd == ScMinimize
                        && (fullscreen || contacts >= 3 || palm))
                    || (cmd == ScMove
                        && (fullscreen || contacts >= 2 || palm))
                    || (fullscreen
                        && (cmd == ScRestore || cmd == ScSize)))
                {
                    _host.Log("gestures",
                        $"blocked syscommand {cmd:X4} " +
                        $"fullscreen={fullscreen} " +
                        $"contacts={contacts} palm={palm}");
                    return IntPtr.Zero;
                }
            }
            if (msg == WmWindowPosChanging && fullscreen
                && !_transitioning() && !_suppress()
                && !_host.IsClosing && lParam != IntPtr.Zero)
            {
                var wp = Marshal.PtrToStructure<WindowPos>(lParam);
                wp.Flags |= SwpNoMove | SwpNoSize | SwpNoZOrder;
                Marshal.StructureToPtr(wp, lParam, false);
            }
        }
        catch (Exception ex)
        {
            _host.LogError(ex, "GestureBlockProc");
        }
        return _origWndProc != IntPtr.Zero
            ? CallWindowProc(_origWndProc, hwnd, msg, wParam, lParam)
            : IntPtr.Zero;
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(
        IntPtr hwnd, int index, IntPtr newLong);

    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProc(
        IntPtr prevProc, IntPtr hwnd, int msg,
        IntPtr wParam, IntPtr lParam);
}
