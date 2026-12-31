using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using AhsAnnotate.Models;

namespace AhsAnnotate.Services;

/// <summary>One raw HID palm decision change. BoardType is
/// "ir" / "capacitive" / "unknown" (the deciding device's
/// kind); Width/Height/Contacts are that device's latest
/// report values (0 on a lift/timeout end).</summary>
public readonly record struct RawPalmDecision(
    bool PalmActive, string BoardType,
    double Width, double Height, uint Contacts,
    bool Heartbeat = false, bool PendingEnd = false);

/// <summary>
/// Own-code raw HID digitizer reader (PalmFormula,
/// 2026-12-27; no vendor DLL): registers for WM_INPUT from
/// HID digitizer touch screens/pads and reads per-contact
/// width/height usages (Digitizer page 0x0D, Width 0x48,
/// Height 0x49) straight from the board report — the data
/// WPF/WM_POINTER withholds on boards that report contact
/// size 0.
///
/// Audit fix (2026-12-27): raw width drives the palm
/// eraser ONLY when the teacher explicitly chose IR or
/// Capacitive in Settings. Auto is log-only until a board
/// session verifies the guess (boardType/source/width and
/// the would-be decision are logged; the cluster fallback
/// owns palm erasing), and raw palm is gated off while
/// multitouch is on. Explicit mode: IR width/height
/// &gt; 300 or capacitive &gt; 158 turns palm mode on, lift
/// ends it (contacts 0, size 0, two below-threshold
/// reports, or &gt;300 ms of silence), and
/// <see cref="PalmDecisionChanged"/> fires on change for
/// the canvas to show the 90x135 eraser cursor. Observed
/// width never decides the kind (monotonic-flip guard);
/// it is a logged hint only.
/// Messages are never marked handled; every failure is
/// swallowed and logged once, input can never break
/// because of this reader. UI-thread affinity: reports,
/// the lift timer and Mode all run on the window thread.
/// </summary>
public sealed class RawHidTouchInput
{
    private const int WM_INPUT = 0x00FF;
    private const int WM_DEVICECHANGE = 0x0219;
    private const int DBT_DEVICEARRIVAL = 0x8000;
    private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;
    private const int DBT_DEVTYP_DEVICEINTERFACE = 5;
    private const int DEVICE_NOTIFY_WINDOW_HANDLE = 0;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIDI_DEVICENAME = 0x20000007;
    private const uint RIDI_PREPARSEDDATA = 0x20000005;
    private const uint RIM_TYPEHID = 2;
    private const ushort UsagePageDigitizer = 0x0D;
    private const ushort UsagePen = 0x02;
    private const ushort UsageTouchScreen = 0x04;
    private const ushort UsageTouchPad = 0x05;
    private const ushort UsageWidth = 0x48;
    private const ushort UsageHeight = 0x49;
    private const ushort UsageContactCount = 0x54;
    private const int HidPInput = 0;

    private readonly Window _window;
    private HwndSource? _source;
    private bool _failedLogged;
    private DateTime _lastLogUtc = DateTime.MinValue;
    private string _lastSignature = "";
    private readonly Dictionary<IntPtr, DeviceCaps> _caps = new();
    private DispatcherTimer? _liftTimer;
    private BoardTypeMode _mode = BoardTypeMode.Auto;
    private bool _aggregatePalm;

    /// <summary>Fires only when aggregate palm state changes
    /// (any device palm on; off when the last palm lifts).
    /// Payload is the device that caused the change. The
    /// canvas owns the eraser cursor (90x135) and mode.</summary>
    public event Action<RawPalmDecision>? PalmDecisionChanged;

    /// <summary>Trial7: fires once, the first time a sized
    /// report proves HID contact size can drive the eraser
    /// on this board (hid58 decode, or caps width on a
    /// known-kind device). From then on the canvas makes
    /// the multi-finger cluster trigger inert: palm erase
    /// is the single big contact only.</summary>
    public event Action? SizeDrivesEraserAvailable;

    private bool _sizeAvailableFired;
    private DateTime _lastPalmHeartbeatUtc = DateTime.MinValue;
    private bool _lastHeartbeatPendingEnd;

    private void NoteSizeAvailable()
    {
        if (_sizeAvailableFired) return;
        _sizeAvailableFired = true;
        DiagnosticsLog.Log("raw-palm",
            "hid size drives eraser: cluster trigger inert");
        try { SizeDrivesEraserAvailable?.Invoke(); }
        catch (Exception ex) { LogFailureOnce(ex); }
    }

    /// <summary>Trial7: while palm stays active, re-fire
    /// the decision as a heartbeat (throttled) so the
    /// canvas refreshes palm activity from HID reports
    /// themselves. Lift is owned here (tracker timeout /
    /// below-threshold / device removal); the canvas
    /// 80 ms reset timer must never kill a raw palm the
    /// aggregate still holds (trial6: reset at 85-95 ms,
    /// aggregate never re-fired, hand wrote instead).</summary>
    private void MaybePalmHeartbeat(DeviceCaps caps,
        double width, double height, uint contacts)
    {
        if (!caps.Tracker.PalmActive) return;
        var now = DateTime.UtcNow;
        // Fix7: a pending-end change (lift evidence entering
        // or leaving the flicker hold) publishes at once, not
        // after the 250 ms heartbeat throttle — the canvas
        // needs it before the returning pen lands.
        bool pendingEnd = caps.Tracker.PendingEnd;
        if (pendingEnd == _lastHeartbeatPendingEnd
            && (now - _lastPalmHeartbeatUtc)
                .TotalMilliseconds < 250)
            return;
        _lastPalmHeartbeatUtc = now;
        _lastHeartbeatPendingEnd = pendingEnd;
        var decision = new RawPalmDecision(
            true,
            RawHidPalmLogic.BoardTypeName(caps.Kind),
            width, height, contacts, Heartbeat: true,
            PendingEnd: pendingEnd);
        try { PalmDecisionChanged?.Invoke(decision); }
        catch (Exception ex) { LogFailureOnce(ex); }
    }

    /// <summary>Settings board-type mode, default Auto.
    /// Changing it re-decides every known device at once and
    /// ends any active palm (firing palm-off) so a stale
    /// threshold family can never keep erasing.</summary>
    public BoardTypeMode Mode
    {
        get => _mode;
        set
        {
            if (_mode == value) return;
            _mode = value;
            try
            {
                foreach (var device in _caps.Values)
                {
                    bool wasActive = device.Tracker.Reset();
                    DecideKind(device);
                    DiagnosticsLog.Log("raw-palm",
                        $"boardType=" +
                        $"{RawHidPalmLogic.BoardTypeName(device.Kind)} " +
                        $"mode={_mode} width={device.LastWidth:0} " +
                        $"height={device.LastHeight:0} " +
                        $"palm=False source=" +
                        $"{RawHidPalmLogic.SourceName(device.Source)} " +
                        $"reason=mode-change wasActive={wasActive}");
                }
                PublishAggregate(null, 0, 0, 0);
            }
            catch (Exception ex) { LogFailureOnce(ex); }
        }
    }

    /// <summary>Aggregate raw palm state across devices.</summary>
    public bool PalmActive => _aggregatePalm;

    private bool _multiTouchActive;

    /// <summary>Multitouch multi-pen mode (audit fix): while
    /// on, raw palm is log-only and any active raw palm ends
    /// at once — two writers own the contacts.</summary>
    public bool MultiTouchActive
    {
        get => _multiTouchActive;
        set
        {
            if (_multiTouchActive == value) return;
            _multiTouchActive = value;
            if (!value) return;
            try
            {
                foreach (var device in _caps.Values)
                    device.Tracker.Reset();
                PublishAggregate(null, 0, 0, 0);
                DiagnosticsLog.Log("raw-palm",
                    "multitouch on: raw palm gated off");
            }
            catch (Exception ex) { LogFailureOnce(ex); }
        }
    }

    /// <summary>May this device's raw width drive erasing
    /// right now (explicit mode, known kind, no multitouch)?</summary>
    private bool DrivesEraser(DeviceCaps device) =>
        RawHidPalmLogic.MayDriveEraser(
            _mode, device.Kind, _multiTouchActive);

    private sealed class DeviceCaps
    {
        /// <summary>Cached preparsed data (audit fix: was
        /// re-fetched + allocated on every raw report).
        /// Owned here; freed on device-removal eviction.</summary>
        public IntPtr Preparsed;
        public ushort InputReportByteLength;
        public HIDP_VALUE_CAPS[] ValueCaps = Array.Empty<HIDP_VALUE_CAPS>();
        public bool HasWidth;
        public bool HasHeight;
        public string DeviceName = "";
        public int WidthLogicalMax;
        public int HeightLogicalMax;
        public BoardKind Kind = BoardKind.Unknown;
        public BoardKindSource Source =
            BoardKindSource.UncertainFallback;
        public double ObservedMaxDimension;
        public double LastWidth;
        public double LastHeight;
        public uint LastContacts;
        public readonly RawPalmTracker Tracker = new();
    }

    public RawHidTouchInput(Window window)
    {
        _window = window;
        if (PresentationSource.FromVisual(window) is HwndSource ready)
            Attach(ready);
        else
            window.SourceInitialized += (_, _) =>
            {
                if (PresentationSource.FromVisual(window)
                        is HwndSource s)
                    Attach(s);
            };
    }

    private void Attach(HwndSource source)
    {
        if (_source != null) return;
        _source = source;
        source.AddHook(WndProc);
        try
        {
            var devices = new[]
            {
                new RAWINPUTDEVICE
                {
                    UsagePage = UsagePageDigitizer,
                    Usage = UsageTouchScreen,
                    Flags = 0, // foreground only, no INPUTSINK
                    Target = source.Handle,
                },
                new RAWINPUTDEVICE
                {
                    UsagePage = UsagePageDigitizer,
                    Usage = UsageTouchPad,
                    Flags = 0,
                    Target = source.Handle,
                },
                new RAWINPUTDEVICE
                {
                    UsagePage = UsagePageDigitizer,
                    Usage = UsagePen,
                    Flags = 0,
                    Target = source.Handle,
                },
            };
            bool ok = RegisterRawInputDevices(devices,
                (uint)devices.Length,
                (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            RegisterDeviceInterfaceNotifications(source.Handle);
            DiagnosticsLog.Log("raw-hid",
                $"register digitizer touch ok={ok} " +
                $"err={(ok ? 0 : Marshal.GetLastWin32Error())}");
            EnumerateDevices();
        }
        catch (Exception ex)
        {
            LogFailureOnce(ex);
        }
    }

    private void EnumerateDevices()
    {
        uint count = 0;
        uint size = (uint)Marshal.SizeOf<RAWINPUTDEVICELIST>();
        if (GetRawInputDeviceList(null, ref count, size) != 0
            || count == 0)
        {
            DiagnosticsLog.Log("raw-hid",
                "device list empty/unavailable");
            return;
        }
        var list = new RAWINPUTDEVICELIST[count];
        if (GetRawInputDeviceList(list, ref count, size)
                == unchecked((uint)-1))
            return;
        int digitizers = 0;
        foreach (var entry in list)
        {
            if (entry.Type != RIM_TYPEHID) continue;
            var caps = CapsFor(entry.Device);
            if (caps == null) continue;
            digitizers++;
            DiagnosticsLog.Log("raw-hid",
                $"device handle={entry.Device} " +
                $"name={caps.DeviceName} " +
                $"reportLen={caps.InputReportByteLength} " +
                $"valueCaps={caps.ValueCaps.Length} " +
                $"hasWidth={caps.HasWidth} " +
                $"hasHeight={caps.HasHeight} " +
                $"widthLogicalMax={caps.WidthLogicalMax} " +
                $"heightLogicalMax={caps.HeightLogicalMax}");
            DiagnosticsLog.Log("raw-palm",
                $"boardType=" +
                $"{RawHidPalmLogic.BoardTypeName(caps.Kind)} " +
                $"mode={_mode} width=0 height=0 palm=False " +
                $"source={RawHidPalmLogic.SourceName(caps.Source)} " +
                $"reason=device-enumerated");
        }
        DiagnosticsLog.Log("raw-hid",
            $"digitizer devices with caps={digitizers} " +
            $"(width/height absent = cluster fallback)");
    }

    /// <summary>Native HIDP_VALUE_CAPS size on x64.</summary>
    private const int ValueCapBytes = 72;

    private HIDP_VALUE_CAPS[] ReadValueCaps(
        IntPtr preparsed, ushort count)
    {
        if (count == 0) return Array.Empty<HIDP_VALUE_CAPS>();
        IntPtr buffer = Marshal.AllocHGlobal(
            count * ValueCapBytes);
        try
        {
            ushort filled = count;
            int status = HidP_GetValueCaps(
                HidPInput, buffer, ref filled, preparsed);
            DiagnosticsLog.Log("hid-size",
                $"caps status=0x{status:X8} " +
                $"requested={count} filled={filled}");
            if (status < 0 || filled == 0)
                return Array.Empty<HIDP_VALUE_CAPS>();
            var result = new HIDP_VALUE_CAPS[
                Math.Min(filled, count)];
            for (int i = 0; i < result.Length; i++)
            {
                IntPtr p = buffer + i * ValueCapBytes;
                result[i] = new HIDP_VALUE_CAPS
                {
                    UsagePage = (ushort)Marshal.ReadInt16(p, 0),
                    ReportID = Marshal.ReadByte(p, 2),
                    BitField = (ushort)Marshal.ReadInt16(p, 4),
                    LinkCollection =
                        (ushort)Marshal.ReadInt16(p, 6),
                    LinkUsage = (ushort)Marshal.ReadInt16(p, 8),
                    LinkUsagePage =
                        (ushort)Marshal.ReadInt16(p, 10),
                    IsRange = Marshal.ReadByte(p, 12) != 0,
                    BitSize = (ushort)Marshal.ReadInt16(p, 18),
                    ReportCount =
                        (ushort)Marshal.ReadInt16(p, 20),
                    UnitsExp = (uint)Marshal.ReadInt32(p, 32),
                    Units = (uint)Marshal.ReadInt32(p, 36),
                    LogicalMin = Marshal.ReadInt32(p, 40),
                    LogicalMax = Marshal.ReadInt32(p, 44),
                    PhysicalMin = Marshal.ReadInt32(p, 48),
                    PhysicalMax = Marshal.ReadInt32(p, 52),
                    // Range.NotRange share offset 56: UsageMin
                    // is Usage when IsRange is false.
                    UsageMin = (ushort)Marshal.ReadInt16(p, 56),
                    UsageMax = (ushort)Marshal.ReadInt16(p, 58),
                };
                if (!result[i].IsRange)
                    result[i].UsageMax = result[i].UsageMin;
            }
            return result;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private DeviceCaps? CapsFor(IntPtr device)
    {
        if (_caps.TryGetValue(device, out var cached))
            return cached;
        try
        {
            uint len = 0;
            if (GetRawInputDeviceInfo(device,
                    RIDI_PREPARSEDDATA, IntPtr.Zero, ref len) != 0
                || len == 0)
                return null;
            IntPtr preparsed = Marshal.AllocHGlobal((int)len);
            bool keepPreparsed = false;
            try
            {
                if (GetRawInputDeviceInfo(device,
                        RIDI_PREPARSEDDATA, preparsed, ref len)
                        == unchecked((uint)-1))
                    return null;
                if (HidP_GetCaps(preparsed, out var caps) < 0)
                    return null;
                // Trial4 evidence: every HID device's usage,
                // so a board session proves which layer the
                // board lives on (digitizer vs vendor/mouse).
                DiagnosticsLog.Log("raw-hid",
                    $"hid device usagePage=0x{caps.UsagePage:X2} " +
                    $"usage=0x{caps.Usage:X2} " +
                    $"reportLen={caps.InputReportByteLength} " +
                    $"name={DeviceNameFor(device)}");
                if (caps.UsagePage != UsagePageDigitizer)
                    return null;
                // Trial6 caps parse fix: trial5 dumped 35 caps
                // all zero. HIDP_VALUE_CAPS contains ByValArray
                // fields (non-blittable), so the P/Invoke
                // marshaler never copied the filled array back.
                // Fill a raw buffer and parse fields by offset
                // (native layout, 72 bytes per cap).
                var valueCaps = ReadValueCaps(
                    preparsed, caps.NumberInputValueCaps);
                // Trial5: dump every value cap so a board
                // session shows whether width/height exist at
                // all, and under which page/usage/link.
                foreach (var vc in valueCaps)
                    DiagnosticsLog.Log("hid-size",
                        $"caps page=0x{vc.UsagePage:X2} " +
                        $"usage=0x{vc.UsageMin:X2}-0x{vc.UsageMax:X2} " +
                        $"link={vc.LinkCollection} " +
                        $"bitSize={vc.BitSize} count={vc.ReportCount} " +
                        $"logicalMax={vc.LogicalMax} units=0x{vc.Units:X}");
                int LogicalMaxFor(ushort usage) => valueCaps
                    .Where(c => c.UsagePage == UsagePageDigitizer
                        && c.UsageMin <= usage
                        && usage <= c.UsageMax)
                    .Select(c => c.LogicalMax)
                    .DefaultIfEmpty(0).Max();
                var result = new DeviceCaps
                {
                    Preparsed = preparsed,
                    InputReportByteLength =
                        caps.InputReportByteLength,
                    ValueCaps = valueCaps,
                    HasWidth = valueCaps.Any(c =>
                        c.UsagePage == UsagePageDigitizer
                        && c.UsageMin <= UsageWidth
                        && UsageWidth <= c.UsageMax),
                    HasHeight = valueCaps.Any(c =>
                        c.UsagePage == UsagePageDigitizer
                        && c.UsageMin <= UsageHeight
                        && UsageHeight <= c.UsageMax),
                    DeviceName = DeviceNameFor(device),
                    WidthLogicalMax = LogicalMaxFor(UsageWidth),
                    HeightLogicalMax = LogicalMaxFor(UsageHeight),
                };
                DecideKind(result);
                _caps[device] = result;
                keepPreparsed = true; // cached on the device
                return result;
            }
            finally
            {
                if (!keepPreparsed)
                    Marshal.FreeHGlobal(preparsed);
            }
        }
        catch (Exception ex)
        {
            LogFailureOnce(ex);
            return null;
        }
    }

    /// <summary>RIDI_DEVICENAME: usually a HID interface
    /// path (VID/PID), rarely a friendly name — logged so a
    /// board session shows exactly what identity we had.</summary>
    private string DeviceNameFor(IntPtr device)
    {
        try
        {
            uint chars = 0;
            if (GetRawInputDeviceInfo(device, RIDI_DEVICENAME,
                    IntPtr.Zero, ref chars) != 0 || chars == 0)
                return "";
            IntPtr buffer = Marshal.AllocHGlobal(
                (int)chars * sizeof(char));
            try
            {
                if (GetRawInputDeviceInfo(device, RIDI_DEVICENAME,
                        buffer, ref chars) == unchecked((uint)-1))
                    return "";
                return Marshal.PtrToStringUni(buffer) ?? "";
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        catch (Exception ex)
        {
            LogFailureOnce(ex);
            return "";
        }
    }

    private void DecideKind(DeviceCaps device)
    {
        (device.Kind, device.Source) =
            RawHidPalmLogic.DecideBoardKindDetailed(
                _mode, device.DeviceName,
                device.WidthLogicalMax, device.HeightLogicalMax,
                device.ObservedMaxDimension);
    }

    /// <summary>Recompute aggregate palm; fire + manage the
    /// lift timer only when it actually changes. The timer
    /// runs only while palm is active, so an idle app pays
    /// nothing for the &gt;300 ms silence check.</summary>
    private void PublishAggregate(DeviceCaps? cause,
        double width, double height, uint contacts)
    {
        bool aggregate = _caps.Values.Any(d => d.Tracker.PalmActive);
        if (aggregate && _liftTimer == null)
        {
            _liftTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(100),
                DispatcherPriority.Background,
                (_, _) => OnLiftTimer(),
                _window.Dispatcher);
        }
        if (_liftTimer != null)
        {
            if (aggregate && !_liftTimer.IsEnabled)
                _liftTimer.Start();
            else if (!aggregate && _liftTimer.IsEnabled)
                _liftTimer.Stop();
        }
        if (aggregate == _aggregatePalm) return;
        _aggregatePalm = aggregate;
        var decision = new RawPalmDecision(
            aggregate,
            RawHidPalmLogic.BoardTypeName(
                cause?.Kind ?? BoardKind.Unknown),
            width, height, contacts);
        try { PalmDecisionChanged?.Invoke(decision); }
        catch (Exception ex) { LogFailureOnce(ex); }
    }

    private void OnLiftTimer()
    {
        try
        {
            long nowMs = Environment.TickCount64;
            foreach (var device in _caps.Values)
            {
                var (_, changed) = device.Tracker.Tick(nowMs);
                if (!changed) continue;
                device.LastWidth = 0;
                device.LastHeight = 0;
                device.LastContacts = 0;
                LogDecision(device, 0, 0, 0, "lift-timeout");
                PublishAggregate(device, 0, 0, 0);
            }
        }
        catch (Exception ex) { LogFailureOnce(ex); }
    }

    private void LogDecision(DeviceCaps device, double width,
        double height, uint contacts, string reason) =>
        DiagnosticsLog.Log("raw-palm",
            $"boardType={RawHidPalmLogic.BoardTypeName(device.Kind)} " +
            $"mode={_mode} width={width:0} height={height:0} " +
            $"contacts={contacts} " +
            $"palm={device.Tracker.PalmActive} " +
            $"drivesEraser={DrivesEraser(device)} " +
            $"observedHint=" +
            $"{RawHidPalmLogic.BoardTypeName(RawHidPalmLogic.ObservedKindHint(device.ObservedMaxDimension))} " +
            $"source={RawHidPalmLogic.SourceName(device.Source)} " +
            $"reason={reason}");

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam,
                           IntPtr lParam, ref bool handled)
    {
        // Never handled=true: WPF input runs exactly as before.
        if (msg == WM_INPUT)
        {
            try { HandleRawInput(lParam); }
            catch (Exception ex) { LogFailureOnce(ex); }
        }
        else if (msg == WM_DEVICECHANGE)
        {
            try { HandleDeviceChange(wParam, lParam); }
            catch (Exception ex) { LogFailureOnce(ex); }
        }
        return IntPtr.Zero;
    }

    private void HandleRawInput(IntPtr rawInputHandle)
    {
        uint size = 0;
        uint headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        if (GetRawInputData(rawInputHandle, RID_INPUT,
                IntPtr.Zero, ref size, headerSize) != 0
            || size == 0 || size < headerSize + 8)
            return;
        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            uint filled = size;
            if (GetRawInputData(rawInputHandle, RID_INPUT,
                    buffer, ref filled, headerSize)
                    == unchecked((uint)-1)
                || filled < headerSize + 8 || filled > size)
                return;
            var header = Marshal.PtrToStructure<RAWINPUTHEADER>(buffer);
            if (header.Type != RIM_TYPEHID) return;
            var caps = CapsFor(header.Device);
            if (caps == null
                || caps.InputReportByteLength == 0
                || caps.Preparsed == IntPtr.Zero)
                return;
            // RAWHID follows the header: dwSizeHid, dwCount,
            // then dwCount reports of dwSizeHid bytes. Audit
            // fix: bounds-check the whole payload against the
            // buffer Windows actually filled before trusting
            // dwSizeHid/dwCount for pointer arithmetic.
            IntPtr hidPtr = buffer + (int)headerSize;
            uint sizeHid = (uint)Marshal.ReadInt32(hidPtr);
            uint reportCount =
                (uint)Marshal.ReadInt32(hidPtr + 4);
            if (!RawHidPalmLogic.IsReportBufferValid(
                    filled, headerSize, sizeHid, reportCount))
                return;
            IntPtr reports = hidPtr + 8;
            IntPtr preparsed = caps.Preparsed; // cached per device

            // Width/height paired per contact (link
            // collection, per report): a width from one
            // finger and a height from another never combine.
            var contactsByLink =
                new Dictionary<(uint Report, ushort Link),
                               (double W, double H)>();
            uint contactCount = 0;
            bool hasContactCount = false;
            ushort[] wanted =
                { UsageWidth, UsageHeight, UsageContactCount };
            for (uint r = 0; r < reportCount; r++)
            {
                IntPtr report = reports + (int)(r * sizeHid);
                foreach (var cap in caps.ValueCaps)
                {
                    // Trial5: width/height may live on a vendor
                    // page, not only digitizer 0x0D.
                    if (cap.UsagePage != UsagePageDigitizer
                        && cap.UsageMax < UsageWidth)
                        continue;
                    foreach (ushort usage in wanted)
                    {
                        // int loop variable (audit fix): a
                        // ushort loop over a UsageMax of
                        // 0xFFFF would wrap and spin forever.
                        int usageInt = usage;
                        if (usageInt < cap.UsageMin
                            || usageInt > cap.UsageMax)
                            continue;
                        if (HidP_GetUsageValue(HidPInput,
                                cap.UsagePage, cap.LinkCollection,
                                usage, out uint value,
                                preparsed, report, sizeHid) < 0)
                            continue;
                        if (usage == UsageContactCount)
                        {
                            contactCount = value;
                            hasContactCount = true;
                            continue;
                        }
                        if (value == 0) continue;
                        var key = (r, cap.LinkCollection);
                        contactsByLink.TryGetValue(key,
                            out var pair);
                        if (usage == UsageWidth)
                            pair.W = Math.Max(pair.W, value);
                        else
                            pair.H = Math.Max(pair.H, value);
                        contactsByLink[key] = pair;
                    }
                }
            }
            long nowMs = Environment.TickCount64;
            var pairs = contactsByLink
                .Select(kv => ((int)kv.Key.Link,
                               kv.Value.W, kv.Value.H))
                .ToList();
            var (maxW, maxH) =
                RawHidPalmLogic.LargestContact(pairs);
            // No contact-count usage on this board: pass 1
            // so absence never looks like a lift; lift then
            // comes from size 0 / silence timeout.
            uint contacts = hasContactCount ? contactCount : 1;
            // Audit fix: Auto/multitouch = log-only. The
            // tracker only ever sees a real kind when raw
            // width may drive erasing.
            BoardKind effectiveKind = DrivesEraser(caps)
                ? caps.Kind : BoardKind.Unknown;

            if (pairs.Count == 0)
            {
                // Trial6: fixed-offset size decode for this
                // board's 58-byte report (byte7/9 = 70 finger,
                // 110 palm in trial5 log). Palm drives the
                // eraser through the same aggregate decision
                // as caps-based width; flags byte logged so
                // 0x04 vs 0x07 (tip bit) is provable.
                if (sizeHid == HidReportSizeLogic.ReportLength)
                {
                    var raw = new byte[sizeHid];
                    Marshal.Copy(reports, raw, 0, raw.Length);
                    if (HidReportSizeLogic.TryDecode(
                            raw, out var decoded))
                    {
                        NoteSizeAvailable();
                        caps.LastWidth = decoded.Width;
                        caps.LastHeight = decoded.Height;
                        caps.LastContacts = 1;
                        caps.ObservedMaxDimension = Math.Max(
                            caps.ObservedMaxDimension,
                            Math.Max(decoded.Width,
                                     decoded.Height));
                        var (_, decodedChanged) =
                            caps.Tracker.ObserveDecoded(
                                decoded.IsPalmSize, nowMs);
                        string sig =
                            $"hid58:{decoded.Flags}:" +
                            $"{decoded.Width}x{decoded.Height}:" +
                            $"{caps.Tracker.PalmActive}";
                        if (sig != _lastSignature
                            || (DateTime.UtcNow - _lastLogUtc)
                                .TotalMilliseconds >= 500)
                        {
                            _lastSignature = sig;
                            _lastLogUtc = DateTime.UtcNow;
                            DiagnosticsLog.Log("hid-size",
                                $"w={decoded.Width} " +
                                $"h={decoded.Height} " +
                                $"flags=0x{decoded.Flags:X2} " +
                                $"tip={decoded.TipDown} " +
                                $"palmSize={decoded.IsPalmSize} " +
                                $"palm={caps.Tracker.PalmActive}");
                        }
                        if (decodedChanged)
                        {
                            LogDecision(caps, decoded.Width,
                                decoded.Height, 1,
                                "hid58-palm-change");
                            PublishAggregate(caps,
                                decoded.Width,
                                decoded.Height, 1);
                        }
                        else
                            MaybePalmHeartbeat(caps,
                                decoded.Width,
                                decoded.Height, 1);
                        return;
                    }
                }
                LogReportDiagnostic(caps, reports, sizeHid);

                if (hasContactCount && contactCount == 0)
                {
                    var (_, changed) = caps.Tracker.Observe(
                        effectiveKind, 0, 0, 0, nowMs);
                    caps.LastWidth = 0;
                    caps.LastHeight = 0;
                    caps.LastContacts = 0;
                    if (changed)
                    {
                        LogDecision(caps, 0, 0, 0, "lift");
                        PublishAggregate(caps, 0, 0, 0);
                    }
                }
                else
                {
                    caps.Tracker.NoteReport(nowMs);
                }
                return;
            }

            if (DrivesEraser(caps)) NoteSizeAvailable();
            caps.ObservedMaxDimension = Math.Max(
                caps.ObservedMaxDimension, Math.Max(maxW, maxH));
            caps.LastWidth = maxW;
            caps.LastHeight = maxH;
            caps.LastContacts = contacts;
            var (_, palmChanged) = caps.Tracker.Observe(
                effectiveKind, maxW, maxH, contacts, nowMs);
            if (palmChanged)
            {
                LogDecision(caps, maxW, maxH, contacts,
                    "palm-change");
                PublishAggregate(caps, maxW, maxH, contacts);
            }
            else if (DrivesEraser(caps))
                MaybePalmHeartbeat(caps, maxW, maxH, contacts);

            var (overIr, overCap) =
                PalmFormulaModule.RawThresholdFlags(maxW, maxH);
            bool wouldPalm = RawHidPalmLogic.IsPalm(
                caps.Kind, maxW, maxH);
            string signature =
                $"{contacts}:{maxW}:{maxH}:{overIr}:{overCap}" +
                $":{caps.Kind}:{caps.Tracker.PalmActive}" +
                $":{DrivesEraser(caps)}:{wouldPalm}";
            var now = DateTime.UtcNow;
            if (signature == _lastSignature
                && (now - _lastLogUtc).TotalMilliseconds < 500)
                return;
            _lastSignature = signature;
            _lastLogUtc = now;
            DiagnosticsLog.Log("hid-size",
                $"contact width={maxW:0} height={maxH:0} " +
                $"contacts={contacts} wouldPalm={wouldPalm}");
            DiagnosticsLog.Log("raw-hid",
                $"contact width={maxW:0} height={maxH:0} " +
                $"contacts={contacts} " +
                $"pairs=[{string.Join(",", pairs.Select(
                    q => $"{q.W:0}x{q.H:0}"))}] " +
                $"overIr300={overIr} " +
                $"overCapacitive158={overCap} " +
                $"boardType=" +
                $"{RawHidPalmLogic.BoardTypeName(caps.Kind)} " +
                $"mode={_mode} drivesEraser={DrivesEraser(caps)} " +
                $"wouldPalm={wouldPalm} " +
                $"palm={caps.Tracker.PalmActive} " +
                $"source=" +
                $"{RawHidPalmLogic.SourceName(caps.Source)}");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // ----- Device arrival/removal (caps eviction) -----

    private IntPtr _deviceNotifyHandle;

    /// <summary>Ask Windows for HID device-interface
    /// arrival/removal so a removed board's cached caps +
    /// preparsed data are evicted (audit fix) instead of a
    /// stale handle being trusted forever. Best-effort:
    /// failure only loses eviction, input is unaffected.</summary>
    private void RegisterDeviceInterfaceNotifications(
        IntPtr hwnd)
    {
        try
        {
            var filter = new DEV_BROADCAST_DEVICEINTERFACE
            {
                Size = (uint)Marshal.SizeOf<
                    DEV_BROADCAST_DEVICEINTERFACE>(),
                DeviceType = DBT_DEVTYP_DEVICEINTERFACE,
                Reserved = 0,
                // GUID_DEVINTERFACE_HID
                ClassGuid = new Guid(
                    "4d1e55b2-f16f-11cf-88cb-001111000030"),
                Name = '\0',
            };
            _deviceNotifyHandle = RegisterDeviceNotification(
                hwnd, ref filter, DEVICE_NOTIFY_WINDOW_HANDLE);
            DiagnosticsLog.Log("raw-hid",
                $"device notifications ok=" +
                $"{_deviceNotifyHandle != IntPtr.Zero}");
        }
        catch (Exception ex) { LogFailureOnce(ex); }
    }

    private void HandleDeviceChange(
        IntPtr wParam, IntPtr lParam)
    {
        int eventType = wParam.ToInt32();
        if (eventType is not (DBT_DEVICEARRIVAL
                or DBT_DEVICEREMOVECOMPLETE)
            || lParam == IntPtr.Zero)
            return;
        int deviceType = Marshal.ReadInt32(lParam, 4);
        if (deviceType != DBT_DEVTYP_DEVICEINTERFACE) return;
        // dbcc_name: NUL-terminated interface path after the
        // fixed header (size, type, reserved, guid).
        string path = Marshal.PtrToStringUni(lParam + 28) ?? "";
        if (eventType == DBT_DEVICEARRIVAL)
        {
            DiagnosticsLog.Log("raw-hid",
                $"device arrived path={path}");
            EnumerateDevices();
            return;
        }
        // Removal: evict every cached device whose interface
        // path matches, freeing its preparsed data and
        // ending any palm it owned.
        foreach (var (handle, caps) in _caps.ToList())
        {
            if (!string.Equals(caps.DeviceName, path,
                    StringComparison.OrdinalIgnoreCase))
                continue;
            bool wasActive = caps.Tracker.Reset();
            _caps.Remove(handle);
            if (caps.Preparsed != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(caps.Preparsed);
                caps.Preparsed = IntPtr.Zero;
            }
            DiagnosticsLog.Log("raw-hid",
                $"device removed, caps evicted path={path} " +
                $"wasPalm={wasActive}");
            PublishAggregate(null, 0, 0, 0);
        }
    }

    private byte[]? _lastReportBytes;
    private DateTime _lastHexLogUtc = DateTime.MinValue;

    /// <summary>Trial5 diagnostic: board gives no width/height
    /// usage values, so log the raw report hex + which bytes
    /// changed vs the previous report (throttled). A palm vs
    /// finger session then shows which byte carries size.</summary>
    private void LogReportDiagnostic(DeviceCaps caps,
        IntPtr reports, uint sizeHid)
    {
        try
        {
            int len = (int)Math.Min(sizeHid, 128);
            if (len <= 0) return;
            var bytes = new byte[len];
            Marshal.Copy(reports, bytes, 0, len);
            var now = DateTime.UtcNow;
            bool changed = _lastReportBytes == null
                || !_lastReportBytes.SequenceEqual(bytes);
            if (!changed
                || (now - _lastHexLogUtc).TotalMilliseconds < 250)
            { _lastReportBytes = bytes; return; }
            var diff = new List<string>();
            if (_lastReportBytes != null)
                for (int i = 0; i < len
                        && i < _lastReportBytes.Length; i++)
                    if (bytes[i] != _lastReportBytes[i])
                        diff.Add($"{i}:{_lastReportBytes[i]}->{bytes[i]}");
            _lastReportBytes = bytes;
            _lastHexLogUtc = now;
            DiagnosticsLog.Log("hid-size",
                $"report len={sizeHid} hex=" +
                $"{Convert.ToHexString(bytes)} " +
                $"changed=[{string.Join(",", diff)}] " +
                $"hasWidth={caps.HasWidth} hasHeight={caps.HasHeight}");
        }
        catch (Exception ex) { LogFailureOnce(ex); }
    }

    private void LogFailureOnce(Exception ex)
    {
        if (_failedLogged) return;
        _failedLogged = true;
        DiagnosticsLog.Log("raw-hid",
            $"reader failed, cluster fallback stays: {ex.Message}");
    }

    // ----- Win32 / HID interop (own declarations) -----

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICELIST
    {
        public IntPtr Device;
        public uint Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint Type;
        public uint Size;
        public IntPtr Device;
        public IntPtr WParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_VALUE_CAPS
    {
        public ushort UsagePage;
        public byte ReportID;
        [MarshalAs(UnmanagedType.U1)] public bool IsAlias;
        public ushort BitField;
        public ushort LinkCollection;
        public ushort LinkUsage;
        public ushort LinkUsagePage;
        [MarshalAs(UnmanagedType.U1)] public bool IsRange;
        [MarshalAs(UnmanagedType.U1)] public bool IsStringRange;
        [MarshalAs(UnmanagedType.U1)] public bool IsDesignatorRange;
        [MarshalAs(UnmanagedType.U1)] public bool IsAbsolute;
        [MarshalAs(UnmanagedType.U1)] public bool HasNull;
        public byte Reserved;
        public ushort BitSize;
        public ushort ReportCount;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 5)]
        public ushort[] Reserved2;
        public uint UnitsExp;
        public uint Units;
        public int LogicalMin;
        public int LogicalMax;
        public int PhysicalMin;
        public int PhysicalMax;
        public ushort UsageMin;
        public ushort UsageMax;
        public ushort StringMin;
        public ushort StringMax;
        public ushort DesignatorMin;
        public ushort DesignatorMax;
        public ushort DataIndexMin;
        public ushort DataIndexMax;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEV_BROADCAST_DEVICEINTERFACE
    {
        public uint Size;
        public uint DeviceType;
        public uint Reserved;
        public Guid ClassGuid;
        public char Name;
    }

    [DllImport("user32.dll", SetLastError = true,
        CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterDeviceNotification(
        IntPtr recipient,
        ref DEV_BROADCAST_DEVICEINTERFACE filter, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(
        RAWINPUTDEVICE[] devices, uint count, uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputDeviceList(
        RAWINPUTDEVICELIST[]? list, ref uint count, uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputDeviceInfo(
        IntPtr device, uint command, IntPtr data, ref uint size);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(
        IntPtr rawInput, uint command, IntPtr data,
        ref uint size, uint headerSize);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(
        IntPtr preparsed, out HIDP_CAPS caps);

    [DllImport("hid.dll")]
    private static extern int HidP_GetValueCaps(
        int reportType, IntPtr valueCaps,
        ref ushort valueCapsLength, IntPtr preparsed);

    [DllImport("hid.dll")]
    private static extern int HidP_GetUsageValue(
        int reportType, ushort usagePage, ushort linkCollection,
        ushort usage, out uint usageValue,
        IntPtr preparsed, IntPtr report, uint reportLength);
}
