namespace AhsAnnotate.Models;

/// <summary>Which touch path a width/height pair came from.
/// Thresholds are only ever applied in their own path/unit:
/// a raw HID value is never compared against the WPF
/// threshold and vice versa (no invented conversion).</summary>
public enum PalmFormulaPath
{
    /// <summary>WPF TouchPoint size (DIP).</summary>
    Wpf,
    /// <summary>Raw board value, IR board units.</summary>
    IrRaw,
    /// <summary>Raw board value, capacitive board units.</summary>
    CapacitiveRaw,
    /// <summary>Raw value, board type not established:
    /// logged only, never drives the eraser.</summary>
    UnknownRaw,
}

/// <summary>Admission decision for one new contact.</summary>
public enum PalmFormulaAdmission
{
    Writer,
    PalmEraser,
    /// <summary>Swallowed whole: no ink, no erase, no
    /// selection change; its moves/lift are inert.</summary>
    Ignored,
}

/// <summary>
/// PalmFormula (2026-12-27, AhsAn-approved method, own code):
/// the app takes touch over instead of fighting OS gestures.
/// Capture at touch start + manipulation Handled=true +
/// single owner point (Multitouch OFF) means a 3/4/5-finger
/// gesture never forms inside the app; a big touch is the
/// palm eraser and lift ends it at once. Multitouch ON is
/// the safe variant: at most two small far-apart writers,
/// a third small finger is ignored, a big touch erases.
///
/// Big-touch thresholds (user-supplied figures, applied
/// only in their matching path): IR raw width or height
/// &gt; 240 (trial10 board-calibrated, see IrThreshold),
/// capacitive raw width or height &gt; 158, WPF
/// width &gt; 54 AND height &gt; 81. Eraser cursor 90x135
/// in the same unit family as the WPF path. Where no width
/// is reported at all (board logs: size 0), the existing
/// 3+ contact cluster fallback stays in charge.
/// Pure/WPF-free for LogicTests; lives in AnyInk.Touch.dll.
/// </summary>
public static class PalmFormulaModule
{
    // Trial12 board calibration (30 Dec logs): finger
    // 70, max finger 110, fist edge 200x34, grip-pull
    // 268x160, left-hand 88x289, straight palm >=409.
    // Board sees contact size only, not hand shape: a
    // fist is a mid-size contact. 150 sits above the
    // largest finger (110) and below fist (200),
    // axis-symmetric (either axis), Note gesture mould.
    public const double IrThreshold = 150.0;
    public const double CapacitiveThreshold = 158.0;
    public const double WpfWidthThreshold = 54.0;
    public const double WpfHeightThreshold = 81.0;
    public const double EraserCursorWidth = 90.0;
    public const double EraserCursorHeight = 135.0;

    /// <summary>Safe multitouch: two teachers, never ten
    /// fingers. A third small contact is ignored so no
    /// 3/4/5-finger gesture can form inside the app.</summary>
    public const int MaxWriters = 2;

    /// <summary>Two small contacts closer than this are one
    /// hand, not two teachers: the later one is ignored
    /// (unless it lands near-simultaneously with young
    /// neighbours, when it may still join a palm cluster).</summary>
    public const double CloseWriterMm = 70.0;

    /// <summary>Big touch = palm, per path. Unknown raw
    /// values never qualify: board type must be established
    /// from diagnostics before a raw threshold may erase.</summary>
    public static bool IsBigTouch(PalmFormulaPath path,
                                  double width, double height)
    {
        if (width <= 0 && height <= 0) return false;
        return path switch
        {
            PalmFormulaPath.IrRaw =>
                width > IrThreshold || height > IrThreshold,
            PalmFormulaPath.CapacitiveRaw =>
                width > CapacitiveThreshold
                || height > CapacitiveThreshold,
            PalmFormulaPath.Wpf =>
                width > WpfWidthThreshold
                && height > WpfHeightThreshold,
            _ => false,
        };
    }

    /// <summary>Which raw thresholds a value would cross,
    /// for diagnostics only (board-type calibration).</summary>
    public static (bool OverIr, bool OverCapacitive)
        RawThresholdFlags(double width, double height) =>
        (IsBigTouch(PalmFormulaPath.IrRaw, width, height),
         IsBigTouch(PalmFormulaPath.CapacitiveRaw, width, height));

    /// <summary>
    /// Admission for a new contact.
    /// OFF (single owner): the first point owns the canvas;
    /// a later small finger is ignored, a later big touch
    /// takes over as palm eraser (writing then palm-rub
    /// must erase), a real pen always writes.
    /// ON (safe multitouch): big touch erases alongside
    /// writers; small writers are capped at two and must
    /// be far apart; everything else is ignored.
    /// </summary>
    public static PalmFormulaAdmission Admit(
        bool multitouchOn, bool isPen, bool isBigTouch,
        bool eraserTool, int activeWriters,
        double nearestWriterMm, bool nearestWriterYoung)
    {
        if (eraserTool) return PalmFormulaAdmission.PalmEraser;
        if (isPen) return PalmFormulaAdmission.Writer;
        if (isBigTouch) return PalmFormulaAdmission.PalmEraser;
        if (!multitouchOn)
            return activeWriters == 0
                ? PalmFormulaAdmission.Writer
                : PalmFormulaAdmission.Ignored;
        if (activeWriters >= MaxWriters)
            return PalmFormulaAdmission.Ignored;
        // Close second contact beside an established writer
        // is one hand, not a second teacher. Beside a young
        // writer it may still be a palm landing in pieces,
        // so it is admitted as a cluster candidate writer
        // (its tentative ink is discarded if the cluster
        // forms, exactly as before).
        if (activeWriters > 0 && !nearestWriterYoung
            && nearestWriterMm >= 0
            && nearestWriterMm < CloseWriterMm)
            return PalmFormulaAdmission.Ignored;
        return PalmFormulaAdmission.Writer;
    }
}
