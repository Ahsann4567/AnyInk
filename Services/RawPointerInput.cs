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
    private const uint PT_TOUCH = 2;
    private const uint PT_PEN = 3;

    private readonly Window _window;
    private readonly PageCanvas _canvas;
    private HwndSource? _source;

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
                    Handle(msg, (uint)(wParam.ToInt64() & 0xFFFF));
                    break;
            }
        }
        catch { /* raw path must never break input */ }
        return IntPtr.Zero;
    }

    private void Handle(int msg, uint pointerId)
    {
        if (!GetPointerInfo(pointerId, out var info)) return;
        if (info.pointerType is not (PT_TOUCH or PT_PEN)) return;
        bool isTouch = info.pointerType == PT_TOUCH;

        if (msg == WM_POINTERUP)
        {
            _canvas.RawPointerUp((int)pointerId);
            return;
        }

        var pos = ToCanvas(info.ptPixelLocation);
        if (pos == null) return;
        double contact = ContactSize(pointerId, isTouch);

        if (msg == WM_POINTERDOWN)
        {
            // Only a press on the page itself starts raw ink —
            // toolbar/popover presses hit-test elsewhere.
            if (!HitCanvas(pos.Value)) return;
            _canvas.RawPointerDown((int)pointerId, isTouch,
                                   pos.Value, contact);
            return;
        }

        // UPDATE: feed every coalesced history sample (oldest
        // first), then the current point. Boards report faster
        // than WPF mouse-move; dropping these faceted fast ink.
        foreach (var sample in History(pointerId, isTouch))
        {
            var p = ToCanvas(sample);
            if (p != null)
                _canvas.RawPointerMove((int)pointerId, p.Value, contact);
        }
        _canvas.RawPointerMove((int)pointerId, pos.Value, contact);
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

    private bool HitCanvas(Point canvasPos)
    {
        try
        {
            var hit = VisualTreeHelper.HitTest(_canvas, canvasPos);
            return hit?.VisualHit != null;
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
                var a = _window.PointFromScreen(new Point(0, 0));
                var b = _window.PointFromScreen(new Point(100, 0));
                double dipPerPx = Math.Abs(b.X - a.X) / 100.0;
                return Math.Max(w, h) * (dipPerPx > 0 ? dipPerPx : 1);
            }
        }
        catch { }
        return 0;
    }

    private IEnumerable<POINT> History(uint pointerId, bool isTouch)
    {
        // GetPointerInfoHistory returns newest-first entries.
        uint count = 32;
        var entries = new POINTER_INFO[count];
        bool ok;
        try
        {
            ok = GetPointerInfoHistory(pointerId, ref count, entries);
        }
        catch { yield break; }
        if (!ok || count <= 1) yield break;
        for (int i = (int)Math.Min(count, 32) - 1; i >= 1; i--)
            yield return entries[i].ptPixelLocation;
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
