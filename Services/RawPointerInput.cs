using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using AhsAnnotate.Controls;

namespace AhsAnnotate.Services;

/// <summary>
/// Raw WM_POINTER input (Note 3 raw-touch method, own code —
/// no Note code/DLLs): Windows delivers WM_POINTERDOWN/UPDATE/UP
/// to the window before WPF promotes a contact to touch/stylus/
/// mouse events. Feeding the canvas from here starts ink on the
/// first sample and supplies every coalesced history point, so
/// writing, erasing, shape drag, selection and file movement
/// track the hand with no promotion delay.
///
/// Safety: messages are never marked handled, so WPF input,
/// toolbar, popovers and the existing touch/palm pipeline all
/// run exactly as before and adopt raw-started strokes. Only a
/// press that hit-tests onto the page canvas itself may start
/// raw ink; moves only feed an already-active drag.
/// </summary>
public sealed class RawPointerInput
{
    private const int WM_POINTERUPDATE = 0x0245;
    private const int WM_POINTERDOWN = 0x0246;
    private const int WM_POINTERUP = 0x0247;
    private const int WM_POINTERLEAVE = 0x024A;
    private const int WM_POINTERCAPTURECHANGED = 0x024C;
    private const uint POINTER_FLAG_CANCELED = 0x00008000;
    private const uint PT_TOUCH = 2;
    private const uint PT_PEN = 3;

    private readonly Window _window;
    private readonly PageCanvas _canvas;
    private HwndSource? _source;
    private readonly HashSet<uint> _tracked = new();
    private POINTER_INFO[] _history = new POINTER_INFO[64];
    private double _dipPerPx = double.NaN;

    public RawPointerInput(Window window, PageCanvas canvas)
    {
        _window = window;
        _canvas = canvas;
        if (PresentationSource.FromVisual(window) is HwndSource ready)
            Attach(ready);
        else
            window.SourceInitialized += (_, _) =>
            {
                if (PresentationSource.FromVisual(window) is HwndSource s)
                    Attach(s);
            };
    }

    private void Attach(HwndSource source)
    {
        if (_source != null) return;
        _source = source;
        source.AddHook(WndProc);
        _window.DpiChanged += (_, _) => _dipPerPx = double.NaN;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam,
                           IntPtr lParam, ref bool handled)
    {
        // Never handled=true: WPF promotion must still happen.
        try
        {
            switch (msg)
            {
                case WM_POINTERDOWN:
                case WM_POINTERUPDATE:
                case WM_POINTERUP:
                case WM_POINTERLEAVE:
                case WM_POINTERCAPTURECHANGED:
                    Handle(msg, (uint)(wParam.ToInt64() & 0xFFFF));
                    break;
            }
        }
        catch { /* raw path must never break input */ }
        return IntPtr.Zero;
    }

    private void Handle(int msg, uint pointerId)
    {
        // Lift/cancel cleanup must not depend on GetPointerInfo
        // succeeding for a pointer that is already gone.
        if (msg is WM_POINTERUP or WM_POINTERLEAVE
            or WM_POINTERCAPTURECHANGED)
        {
            _tracked.Remove(pointerId);
            _canvas.RawPointerUp((int)pointerId);
            return;
        }
        if (msg == WM_POINTERUPDATE && !_tracked.Contains(pointerId))
            return; // hover/toolbar/other-window samples: no work
        if (!GetPointerInfo(pointerId, out var info)) return;
        if (info.pointerType is not (PT_TOUCH or PT_PEN)) return;
        if ((info.pointerFlags & POINTER_FLAG_CANCELED) != 0)
        {
            _tracked.Remove(pointerId);
            _canvas.RawPointerUp((int)pointerId);
            return;
        }
        bool isTouch = info.pointerType == PT_TOUCH;
        var pos = ToCanvas(info.ptPixelLocation);
        if (pos == null) return;

        if (msg == WM_POINTERDOWN)
        {
            // Only a press whose topmost hit is the page itself
            // starts raw ink — toolbar/popover/panel presses
            // hit-test to those overlays, not through them.
            if (!HitCanvas(info.ptPixelLocation, pos.Value)) return;
            _tracked.Add(pointerId);
            _canvas.RawPointerDown((int)pointerId, isTouch,
                                   pos.Value,
                                   ContactSize(pointerId, isTouch));
            return;
        }

        // UPDATE: feed every coalesced history sample (oldest
        // first), then the current point, as one packet batch so
        // pressure timing uses the real elapsed interval.
        double contact = ContactSize(pointerId, isTouch);
        int history = HistoryCount(pointerId, info.historyCount);
        int total = history + 1;
        for (int i = history; i >= 1; i--)
        {
            var p = ToCanvas(_history[i].ptPixelLocation);
            if (p != null)
                _canvas.RawPointerMove((int)pointerId, p.Value, contact,
                                       packetCount: total,
                                       lastPacket: false);
        }
        _canvas.RawPointerMove((int)pointerId, pos.Value, contact,
                               packetCount: total, lastPacket: true);
    }

    private Point? ToCanvas(POINT screenPx)
    {
        try
        {
            var windowDip = _window.PointFromScreen(
                new Point(screenPx.X, screenPx.Y));
            return _window.TranslatePoint(windowDip, _canvas);
        }
        catch { return null; }
    }

    private bool HitCanvas(POINT screenPx, Point canvasPos)
    {
        try
        {
            if (canvasPos.X < 0 || canvasPos.Y < 0
                || canvasPos.X > _canvas.ActualWidth
                || canvasPos.Y > _canvas.ActualHeight)
                return false;
            var windowDip = _window.PointFromScreen(
                new Point(screenPx.X, screenPx.Y));
            var hit = VisualTreeHelper.HitTest(_window, windowDip);
            for (DependencyObject? v = hit?.VisualHit; v != null;
                 v = VisualTreeHelper.GetParent(v))
                if (ReferenceEquals(v, _canvas)) return true;
            return false;
        }
        catch { return false; }
    }

    private double ContactSize(uint pointerId, bool isTouch)
    {
        if (!isTouch) return 0;
        try
        {
            if (GetPointerTouchInfo(pointerId, out var touch))
            {
                // rcContact is in screen pixels; approximate DIP
                // with the window's DPI scale via a 100px probe.
                double w = Math.Abs(touch.rcContact.Right
                                    - touch.rcContact.Left);
                double h = Math.Abs(touch.rcContact.Bottom
                                    - touch.rcContact.Top);
                if (double.IsNaN(_dipPerPx))
                {
                    var a = _window.PointFromScreen(new Point(0, 0));
                    var b = _window.PointFromScreen(new Point(100, 0));
                    _dipPerPx = Math.Abs(b.X - a.X) / 100.0;
                }
                return Math.Max(w, h) * (_dipPerPx > 0 ? _dipPerPx : 1);
            }
        }
        catch { }
        return 0;
    }

    // Fills the reused _history buffer (newest first) and returns
    // how many older samples precede the current point. The
    // buffer grows to the reported history (capped) instead of
    // failing outright above a fixed 32, which dropped the whole
    // history on fast boards.
    private int HistoryCount(uint pointerId, uint reported)
    {
        if (reported <= 1) return 0;
        uint want = Math.Min(reported, 256);
        if (_history.Length < want)
            _history = new POINTER_INFO[want];
        uint count = want;
        try
        {
            if (!GetPointerInfoHistory(pointerId, ref count, _history))
            {
                // Buffer still too small: count now holds the
                // required size; retry once with it (capped).
                if (count <= want || count > 1024) return 0;
                _history = new POINTER_INFO[count];
                uint retry = count;
                if (!GetPointerInfoHistory(pointerId, ref retry,
                                           _history))
                    return 0;
                count = retry;
            }
        }
        catch { return 0; }
        return count <= 1 ? 0 : (int)count - 1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_INFO
    {
        public uint pointerType;
        public uint pointerId;
        public uint frameId;
        public uint pointerFlags;
        public IntPtr sourceDevice;
        public IntPtr hwndTarget;
        public POINT ptPixelLocation;
        public POINT ptHimetricLocation;
        public POINT ptPixelLocationRaw;
        public POINT ptHimetricLocationRaw;
        public uint dwTime;
        public uint historyCount;
        public int inputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public uint ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_TOUCH_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint touchFlags;
        public uint touchMask;
        public RECT rcContact;
        public RECT rcContactRaw;
        public uint orientation;
        public uint pressure;
    }

    [DllImport("user32.dll")]
    private static extern bool GetPointerInfo(uint pointerId,
                                              out POINTER_INFO info);

    [DllImport("user32.dll")]
    private static extern bool GetPointerTouchInfo(
        uint pointerId, out POINTER_TOUCH_INFO info);

    [DllImport("user32.dll")]
    private static extern bool GetPointerInfoHistory(
        uint pointerId, ref uint entriesCount,
        [Out] POINTER_INFO[]? pointerInfo);
}
