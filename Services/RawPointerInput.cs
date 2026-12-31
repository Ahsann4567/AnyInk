using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using AhsAnnotate.Controls;
using AhsAnnotate.Models;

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
/// Native engine (Models/NativeTouchEngine.cs, pure/tested):
/// pen pressure/tilt/eraser-end via GetPointerPenInfo, touch
/// pressure/orientation and contact size on BOTH axes via
/// GetPointerTouchInfo, per-sample frameId + PerformanceCount
/// from the typed history APIs, exact-repeat coalesced samples
/// dropped before the canvas, and a cached screen->canvas
/// affine transform so a history batch costs arithmetic per
/// sample instead of PointFromScreen + TranslatePoint (two
/// visual-tree walks) per sample. The canvas API is still
/// single-sample (RawPointerMove), so a batch is delivered as
/// sequential calls with the accepted count as packetCount;
/// pressure/tilt are normalised, tracked and logged per
/// contact, never smuggled into contactSize (palm logic reads
/// that as a real size).
///
/// Safety: messages are never marked handled, so WPF input,
/// toolbar, popovers and the existing touch/palm pipeline all
/// run exactly as before and adopt raw-started strokes. Only a
/// press that hit-tests onto the page canvas itself may start
/// raw ink; moves only feed an already-active drag.
/// </summary>
public sealed class RawPointerInput
{
    private const int WM_TOUCH = 0x0240;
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
    private readonly NativeTouchEngine _engine =
        new(Stopwatch.Frequency);

    // Reused coalesced-history buffers (newest first). Typed
    // history carries per-sample pressure/tilt/contact; the
    // generic buffer is the fallback when a driver refuses the
    // typed call.
    private POINTER_INFO[] _history = new POINTER_INFO[64];
    private POINTER_TOUCH_INFO[] _touchHistory =
        new POINTER_TOUCH_INFO[64];
    private POINTER_PEN_INFO[] _penHistory =
        new POINTER_PEN_INFO[64];
    private NativePointerSample[] _batch =
        new NativePointerSample[64];
    private bool[] _accepted = new bool[64];

    // Cached screen-px -> canvas-DIP transform + the layout
    // signature it was probed under. Any signature drift
    // (window move/resize, dock flip moving the canvas, UI
    // scale change moving its corner, DPI) re-probes once.
    private NativeCanvasTransform _transform;
    private bool _transformValid;
    private double _sigOriginX, _sigOriginY;
    private double _sigCornerX, _sigCornerY;
    private double _sigWinLeft, _sigWinTop;
    private double _dipPerPx = double.NaN; // slow-path fallback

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
        _window.DpiChanged += (_, _) => InvalidateTransform();
        _window.LocationChanged += (_, _) =>
            _transformValid = false;
        _window.SizeChanged += (_, _) => _transformValid = false;
        _canvas.SizeChanged += (_, _) => _transformValid = false;
    }

    private void InvalidateTransform()
    {
        _transformValid = false;
        _dipPerPx = double.NaN;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam,
                           IntPtr lParam, ref bool handled)
    {
        // Never handled=true: WPF promotion must still happen.
        try
        {
            switch (msg)
            {
                case WM_TOUCH:
                    HandleTouch(wParam, lParam);
                    break;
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

    // ----- WM_TOUCH contact size (trial4, Note method) -----
    // The board merges a palm into one stylus point (size=0)
    // at the WPF layer; WM_TOUCH is the native layer below
    // it and TOUCHINPUT carries the real contact area
    // (cxContact/cyContact, hundredths of a millimetre, valid
    // when dwMask has TOUCHINPUTMASKF_CONTACTAREA). Observe
    // only: never handled, handle never closed here (WPF
    // owns it and closes after its own processing), so the
    // existing touch/stylus pipeline runs exactly as before.
    // Axes are cached on the canvas for the stylus/mouse
    // flavour of the same contact to adopt.
    private const uint TouchEventMove = 0x0001;
    private const uint TouchEventDown = 0x0002;
    private const uint TouchEventUp = 0x0004;
    private const uint TouchMaskContactArea = 0x0004;
    private readonly HashSet<uint> _touchBigLogged = new();
    private bool _touchSeenLogged;
    private bool _pointerSeenLogged;
    private readonly HashSet<uint> _pointerTypesSeen = new();

    private void HandleTouch(IntPtr wParam, IntPtr lParam)
    {
        int count = (int)(wParam.ToInt64() & 0xFFFF);
        if (count <= 0 || count > 64 || lParam == IntPtr.Zero)
            return;
        var inputs = new TOUCHINPUT[count];
        if (!GetTouchInputInfo(lParam, (uint)count, inputs,
                Marshal.SizeOf<TOUCHINPUT>()))
        {
            if (!_touchSeenLogged)
            {
                _touchSeenLogged = true;
                DiagnosticsLog.Log("contact-size",
                    "path=wm-touch GetTouchInputInfo failed " +
                    $"err={Marshal.GetLastWin32Error()}");
            }
            return;
        }
        if (!_touchSeenLogged)
        {
            _touchSeenLogged = true;
            DiagnosticsLog.Log("contact-size",
                "path=wm-touch first message received");
        }
        bool haveTransform = EnsureTransform();
        double dipPerMm =
            PhysicalDisplayMetrics.For(_canvas).DipPerMm;
        foreach (var t in inputs)
        {
            bool down = (t.dwFlags & TouchEventDown) != 0;
            bool up = (t.dwFlags & TouchEventUp) != 0;
            bool hasArea =
                (t.dwMask & TouchMaskContactArea) != 0;
            double wDip = hasArea
                ? ContactSizeLogic.TouchHundredthsMmToDip(
                    t.cxContact, dipPerMm)
                : 0;
            double hDip = hasArea
                ? ContactSizeLogic.TouchHundredthsMmToDip(
                    t.cyContact, dipPerMm)
                : 0;
            // x/y are hundredths of a screen pixel.
            var pos = MapPoint(
                new POINT { X = t.x / 100, Y = t.y / 100 },
                haveTransform);
            if (pos != null && (wDip > 0 || hDip > 0))
                _canvas.NoteRawContactAxes(
                    pos.Value, wDip, hDip);
            bool big = ContactSizeLogic.IsBigSingleContact(
                wDip, hDip);
            if (down || up || (big
                    && _touchBigLogged.Add(t.dwID)))
                DiagnosticsLog.Log("contact-size",
                    $"path=wm-touch id={t.dwID} " +
                    $"event={(down ? "down" : up ? "up" : "move")} " +
                    $"cxMm={t.cxContact / 100.0:0.0} " +
                    $"cyMm={t.cyContact / 100.0:0.0} " +
                    $"axesDip={wDip:0}x{hDip:0} " +
                    $"mask={t.dwMask:X} area={(hasArea ? 1 : 0)} " +
                    $"big={(big ? 1 : 0)} " +
                    $"dipPerMm={dipPerMm:0.00}");
            if (up) _touchBigLogged.Remove(t.dwID);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOUCHINPUT
    {
        public int x;
        public int y;
        public IntPtr hSource;
        public uint dwID;
        public uint dwFlags;
        public uint dwMask;
        public uint dwTime;
        public IntPtr dwExtraInfo;
        public int cxContact;
        public int cyContact;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTouchInputInfo(
        IntPtr touchInput, uint count,
        [Out] TOUCHINPUT[] inputs, int size);

    private void Handle(int msg, uint pointerId)
    {
        // Lift/cancel cleanup must not depend on GetPointerInfo
        // succeeding for a pointer that is already gone.
        if (msg is WM_POINTERUP or WM_POINTERLEAVE
            or WM_POINTERCAPTURECHANGED)
        {
            EndPointer(pointerId);
            return;
        }
        if (msg == WM_POINTERUPDATE && !_tracked.Contains(pointerId))
            return; // hover/toolbar/other-window samples: no work
        if (!GetPointerInfo(pointerId, out var info)) return;
        // Trial5 evidence: trial4 log had NO contact-size line
        // at all, so either WM_POINTER never arrives or the
        // board reports a pointerType we reject here (mouse=4
        // on merged-palm boards). Log first sighting per type.
        if (_pointerTypesSeen.Add(info.pointerType))
            DiagnosticsLog.Log("contact-size",
                $"path=wm-pointer pointerType={info.pointerType} " +
                $"id={pointerId} accepted=" +
                $"{(info.pointerType is PT_TOUCH or PT_PEN ? 1 : 0)}");
        if (info.pointerType is not (PT_TOUCH or PT_PEN)) return;
        if ((info.pointerFlags & POINTER_FLAG_CANCELED) != 0)
        {
            EndPointer(pointerId);
            return;
        }
        bool isTouch = info.pointerType == PT_TOUCH;
        bool haveTransform = EnsureTransform();
        var current = ReadCurrent(pointerId, in info, isTouch,
                                  haveTransform);
        if (current == null) return;

        if (msg == WM_POINTERDOWN)
        {
            if (!_pointerSeenLogged)
            {
                _pointerSeenLogged = true;
                DiagnosticsLog.Log("contact-size",
                    "path=wm-pointer first message received");
            }
            // Native contact axes (rcContact) cached for the
            // stylus/mouse flavour to adopt (Note method).
            _canvas.NoteRawContactAxes(
                new Point(current.Value.X, current.Value.Y),
                current.Value.ContactWidthDip,
                current.Value.ContactHeightDip);
            DiagnosticsLog.Log("contact-size",
                $"path=wm-pointer id={pointerId} " +
                $"touch={(isTouch ? 1 : 0)} " +
                $"axesDip={current.Value.ContactWidthDip:0}x" +
                $"{current.Value.ContactHeightDip:0} " +
                $"big={(ContactSizeLogic.IsBigSingleContact(current.Value.ContactWidthDip, current.Value.ContactHeightDip) ? 1 : 0)}");
            // Only a press whose topmost hit is the page itself
            // starts raw ink — toolbar/popover/panel presses
            // hit-test to those overlays, not through them.
            var pos = new Point(current.Value.X, current.Value.Y);
            if (!HitCanvas(pos)) return;
            _tracked.Add(pointerId);
            _engine.Accept(current.Value, isFinalInBatch: true);
            _canvas.RawPointerDown((int)pointerId, isTouch, pos,
                                   current.Value.ContactSizeDip);
            return;
        }

        DeliverBatch(pointerId, isTouch, info.historyCount,
                     current.Value, haveTransform);
    }

    private void EndPointer(uint pointerId)
    {
        _tracked.Remove(pointerId);
        // One diagnostics line per real contact (never per
        // sample): what the device actually reported — pressure
        // or its absence, both contact axes, dropped repeats,
        // speed — so a board report carries data, not adjectives.
        var predicted = _engine.PredictedPoint(pointerId);
        if (_engine.Reset(pointerId) is { } session
            && (session.Samples >= 8
                || session.DuplicatesDropped > 0
                || session.PressureSamples > 0))
        {
            string pressure = session.PressureSamples > 0
                ? $"{session.MeanPressure01:0.00}"
                : "none";
            string pred = predicted is { } p
                ? $"{p.X:0},{p.Y:0}"
                : "none";
            DiagnosticsLog.Log("native-touch",
                $"id={pointerId} kind={session.Kind} " +
                $"samples={session.Samples} " +
                $"dupes={session.DuplicatesDropped} " +
                $"pressure={pressure} " +
                $"contactMax={session.MaxContactWidthDip:0}x" +
                $"{session.MaxContactHeightDip:0} " +
                $"speed={session.SpeedDipPerMs:0.00}dip/ms " +
                $"eraserEnd={session.EraserEnd} pred={pred}");
        }
        _canvas.RawPointerUp((int)pointerId);
    }

    // UPDATE: feed every coalesced history sample (oldest
    // first), then the current point. Exact repeats are dropped
    // by the engine first; packetCount is the ACCEPTED count so
    // the canvas pressure clock divides by real samples, and
    // only the current point carries lastPacket.
    private void DeliverBatch(uint pointerId, bool isTouch,
                              uint reportedHistory,
                              NativePointerSample current,
                              bool haveTransform)
    {
        int older = FillHistory(pointerId, isTouch,
                                reportedHistory, out int typed);
        int batchCount = 0;
        EnsureBatchCapacity(older + 1);
        for (int i = older; i >= 1; i--)
        {
            var sample = HistorySample(i, typed, isTouch,
                                       haveTransform);
            if (sample != null) _batch[batchCount++] = sample.Value;
        }
        _batch[batchCount++] = current;

        _engine.NoteBatch(batchCount);
        int accepted = 0;
        for (int i = 0; i < batchCount; i++)
        {
            _accepted[i] = _engine.Accept(
                _batch[i], isFinalInBatch: i == batchCount - 1);
            if (_accepted[i]) accepted++;
            else DiagnosticsLog.ArtefactCount(
                ToolArtefact.DuplicateFlavourSwallowed);
        }
        for (int i = 0; i < batchCount; i++)
        {
            if (!_accepted[i]) continue;
            var s = _batch[i];
            _canvas.RawPointerMove(
                (int)pointerId, new Point(s.X, s.Y),
                s.ContactSizeDip, packetCount: accepted,
                lastPacket: i == batchCount - 1);
        }
    }

    private void EnsureBatchCapacity(int count)
    {
        if (_batch.Length >= count) return;
        _batch = new NativePointerSample[count];
        _accepted = new bool[count];
    }

    // ----- sample construction -----

    private NativePointerSample? ReadCurrent(
        uint pointerId, in POINTER_INFO info, bool isTouch,
        bool haveTransform)
    {
        var pos = MapPoint(info.ptPixelLocation, haveTransform);
        if (pos == null) return null;
        double contactW = 0, contactH = 0;
        double pressure = double.NaN, orientation = double.NaN;
        double tiltX = double.NaN, tiltY = double.NaN;
        bool eraserEnd = false;
        try
        {
            if (isTouch
                && GetPointerTouchInfo(pointerId, out var touch))
            {
                (contactW, contactH) = ContactAxes(
                    touch.rcContact, haveTransform);
                if (contactW <= 0 && contactH <= 0)
                    (contactW, contactH) = ContactAxes(
                        touch.rcContactRaw, haveTransform);
                pressure = NativeTouchNormalize.TouchPressure01(
                    touch.pressure, touch.touchMask);
                orientation = NativeTouchNormalize.OrientationDeg(
                    touch.orientation, touch.touchMask);
            }
            else if (!isTouch
                     && GetPointerPenInfo(pointerId, out var pen))
            {
                pressure = NativeTouchNormalize.PenPressure01(
                    pen.pressure, pen.penMask);
                tiltX = NativeTouchNormalize.TiltDeg(
                    pen.tiltX, pen.penMask, xAxis: true);
                tiltY = NativeTouchNormalize.TiltDeg(
                    pen.tiltY, pen.penMask, xAxis: false);
                eraserEnd = NativeTouchNormalize.IsEraserEnd(
                    pen.penFlags);
            }
        }
        catch { /* typed read is enrichment, never a blocker */ }
        return new NativePointerSample(
            pointerId,
            isTouch ? NativePointerKind.Touch
                    : NativePointerKind.Pen,
            pos.Value.X, pos.Value.Y, info.frameId,
            info.PerformanceCount, info.dwTime,
            contactW, contactH, pressure, orientation,
            tiltX, tiltY, eraserEnd);
    }

    // typed: 0 = generic POINTER_INFO history, 1 = touch,
    // 2 = pen. Index i is newest-first (1 = previous sample).
    private NativePointerSample? HistorySample(
        int i, int typed, bool isTouch, bool haveTransform)
    {
        POINTER_INFO info;
        double contactW = 0, contactH = 0;
        double pressure = double.NaN, orientation = double.NaN;
        double tiltX = double.NaN, tiltY = double.NaN;
        bool eraserEnd = false;
        if (typed == 1)
        {
            var touch = _touchHistory[i];
            info = touch.pointerInfo;
            (contactW, contactH) = ContactAxes(
                touch.rcContact, haveTransform);
            pressure = NativeTouchNormalize.TouchPressure01(
                touch.pressure, touch.touchMask);
            orientation = NativeTouchNormalize.OrientationDeg(
                touch.orientation, touch.touchMask);
        }
        else if (typed == 2)
        {
            var pen = _penHistory[i];
            info = pen.pointerInfo;
            pressure = NativeTouchNormalize.PenPressure01(
                pen.pressure, pen.penMask);
            tiltX = NativeTouchNormalize.TiltDeg(
                pen.tiltX, pen.penMask, xAxis: true);
            tiltY = NativeTouchNormalize.TiltDeg(
                pen.tiltY, pen.penMask, xAxis: false);
            eraserEnd = NativeTouchNormalize.IsEraserEnd(
                pen.penFlags);
        }
        else
        {
            info = _history[i];
        }
        var pos = MapPoint(info.ptPixelLocation, haveTransform);
        if (pos == null) return null;
        return new NativePointerSample(
            info.pointerId,
            isTouch ? NativePointerKind.Touch
                    : NativePointerKind.Pen,
            pos.Value.X, pos.Value.Y, info.frameId,
            info.PerformanceCount, info.dwTime,
            contactW, contactH, pressure, orientation,
            tiltX, tiltY, eraserEnd);
    }

    // rcContact is in screen pixels; convert each axis with its
    // own scale (non-uniform UI scaling stays honest). The rect
    // is used even when the contact-area mask bit is clear —
    // boards in the field report a real rect without the bit,
    // and palm sizing already depends on it; a zero rect stays
    // zero ("unknown"), never fabricated.
    private (double W, double H) ContactAxes(RECT rc,
                                             bool haveTransform)
    {
        double dipX, dipY;
        if (haveTransform)
        {
            dipX = _transform.DipPerPxX;
            dipY = _transform.DipPerPxY;
        }
        else
        {
            dipX = dipY = FallbackDipPerPx();
        }
        return (NativeTouchNormalize.ContactAxisDip(
                    Math.Abs(rc.Right - rc.Left), dipX),
                NativeTouchNormalize.ContactAxisDip(
                    Math.Abs(rc.Bottom - rc.Top), dipY));
    }

    private double FallbackDipPerPx()
    {
        try
        {
            if (double.IsNaN(_dipPerPx))
            {
                var a = _window.PointFromScreen(new Point(0, 0));
                var b = _window.PointFromScreen(new Point(100, 0));
                _dipPerPx = Math.Abs(b.X - a.X) / 100.0;
            }
        }
        catch { }
        return _dipPerPx > 0 ? _dipPerPx : 1;
    }

    // ----- cached canvas transform -----

    private Point? MapPoint(POINT screenPx, bool haveTransform)
    {
        if (haveTransform)
        {
            var (x, y) = _transform.Apply(screenPx.X, screenPx.Y);
            return new Point(x, y);
        }
        return SlowToCanvas(screenPx.X, screenPx.Y);
    }

    private Point? SlowToCanvas(double screenPxX, double screenPxY)
    {
        try
        {
            var windowDip = _window.PointFromScreen(
                new Point(screenPxX, screenPxY));
            return _window.TranslatePoint(windowDip, _canvas);
        }
        catch { return null; }
    }

    // One signature check per message (two TranslatePoint
    // probes), then arithmetic per sample. Re-probes the full
    // affine only when the layout actually moved.
    private bool EnsureTransform()
    {
        try
        {
            var origin = _canvas.TranslatePoint(
                new Point(0, 0), _window);
            var corner = _canvas.TranslatePoint(
                new Point(_canvas.ActualWidth,
                          _canvas.ActualHeight), _window);
            if (_transformValid
                && Near(origin.X, _sigOriginX)
                && Near(origin.Y, _sigOriginY)
                && Near(corner.X, _sigCornerX)
                && Near(corner.Y, _sigCornerY)
                && Near(_window.Left, _sigWinLeft)
                && Near(_window.Top, _sigWinTop))
                return true;

            const double span = 256;
            var p0 = SlowToCanvas(0, 0);
            var px = SlowToCanvas(span, 0);
            var py = SlowToCanvas(0, span);
            if (p0 == null || px == null || py == null)
            {
                _transformValid = false;
                return false;
            }
            var probed = NativeCanvasTransform.FromProbes(
                span,
                (p0.Value.X, p0.Value.Y),
                (px.Value.X, px.Value.Y),
                (py.Value.X, py.Value.Y));
            if (!probed.IsUsable)
            {
                _transformValid = false;
                return false;
            }
            _transform = probed;
            _sigOriginX = origin.X;
            _sigOriginY = origin.Y;
            _sigCornerX = corner.X;
            _sigCornerY = corner.Y;
            _sigWinLeft = _window.Left;
            _sigWinTop = _window.Top;
            _transformValid = true;
            return true;
        }
        catch
        {
            _transformValid = false;
            return false;
        }
    }

    private static bool Near(double a, double b) =>
        double.IsFinite(a) && double.IsFinite(b)
        && Math.Abs(a - b) <= 0.01;

    private bool HitCanvas(Point canvasPos)
    {
        try
        {
            if (canvasPos.X < 0 || canvasPos.Y < 0
                || canvasPos.X > _canvas.ActualWidth
                || canvasPos.Y > _canvas.ActualHeight)
                return false;
            var windowDip = _canvas.TranslatePoint(
                canvasPos, _window);
            var hit = VisualTreeHelper.HitTest(_window, windowDip);
            for (DependencyObject? v = hit?.VisualHit; v != null;
                 v = VisualTreeHelper.GetParent(v))
                if (ReferenceEquals(v, _canvas)) return true;
            return false;
        }
        catch { return false; }
    }

    // ----- coalesced history -----

    // Fills the reused typed buffer (newest first) and returns
    // how many older samples precede the current point. Typed
    // history first (per-sample pressure/tilt/contact); generic
    // POINTER_INFO history as fallback. Buffers grow to the
    // reported history (capped) instead of failing outright
    // above a fixed size, which dropped the whole history on
    // fast boards.
    private int FillHistory(uint pointerId, bool isTouch,
                            uint reported, out int typed)
    {
        typed = 0;
        if (reported <= 1) return 0;
        if (isTouch)
        {
            int n = FillTyped(pointerId, reported,
                              ref _touchHistory,
                              TouchHistoryCall);
            if (n > 0) { typed = 1; return n; }
        }
        else
        {
            int n = FillTyped(pointerId, reported,
                              ref _penHistory, PenHistoryCall);
            if (n > 0) { typed = 2; return n; }
        }
        return FillTyped(pointerId, reported, ref _history,
                         GenericHistoryCall);
    }

    private delegate bool HistoryCall<T>(uint pointerId,
                                         ref uint entriesCount,
                                         T[] buffer);
    private static readonly HistoryCall<POINTER_INFO>
        GenericHistoryCall = GetPointerInfoHistory;
    private static readonly HistoryCall<POINTER_TOUCH_INFO>
        TouchHistoryCall = GetPointerTouchInfoHistory;
    private static readonly HistoryCall<POINTER_PEN_INFO>
        PenHistoryCall = GetPointerPenInfoHistory;

    private static int FillTyped<T>(uint pointerId, uint reported,
                                    ref T[] buffer,
                                    HistoryCall<T> call)
    {
        uint want = Math.Min(reported, 256);
        if (buffer.Length < want) buffer = new T[want];
        uint count = want;
        try
        {
            if (!call(pointerId, ref count, buffer))
            {
                // Buffer still too small: count now holds the
                // required size; retry once with it (capped).
                if (count <= want || count > 1024) return 0;
                buffer = new T[count];
                uint retry = count;
                if (!call(pointerId, ref retry, buffer))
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

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_PEN_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint penFlags;
        public uint penMask;
        public uint pressure;
        public uint rotation;
        public int tiltX;
        public int tiltY;
    }

    [DllImport("user32.dll")]
    private static extern bool GetPointerInfo(uint pointerId,
                                              out POINTER_INFO info);

    [DllImport("user32.dll")]
    private static extern bool GetPointerTouchInfo(
        uint pointerId, out POINTER_TOUCH_INFO info);

    [DllImport("user32.dll")]
    private static extern bool GetPointerPenInfo(
        uint pointerId, out POINTER_PEN_INFO info);

    [DllImport("user32.dll")]
    private static extern bool GetPointerInfoHistory(
        uint pointerId, ref uint entriesCount,
        [Out] POINTER_INFO[]? pointerInfo);

    [DllImport("user32.dll")]
    private static extern bool GetPointerTouchInfoHistory(
        uint pointerId, ref uint entriesCount,
        [Out] POINTER_TOUCH_INFO[]? pointerInfo);

    [DllImport("user32.dll")]
    private static extern bool GetPointerPenInfoHistory(
        uint pointerId, ref uint entriesCount,
        [Out] POINTER_PEN_INFO[]? pointerInfo);
}
