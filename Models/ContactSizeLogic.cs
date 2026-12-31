namespace AhsAnnotate.Models;

/// <summary>
/// Raw contact-size conversions + single-contact palm rule
/// (trial4). Board evidence (trial3 log 00:22:32-36): the
/// side of the hand arrives at the WPF layer as ONE stylus
/// point with size=0, so cluster rules can never see it.
/// Note/EasiNote reads the real contact width/height from its
/// native touch SDK before that merge; AnyInk must read the
/// same fact from the OS input layer (WM_TOUCH cxContact/
/// cyContact, WM_POINTER rcContact) and feed it here.
///
/// Units, never mixed:
///  - WM_TOUCH TOUCHINPUT cxContact/cyContact: hundredths of
///    a millimetre (only valid when TOUCHINPUTMASKF_CONTACTAREA
///    is set in dwMask).
///  - WM_POINTER POINTER_TOUCH_INFO rcContact: screen pixels.
/// Both convert to DIP, then the Note WPF-path threshold
/// applies (width &gt; 54 and height &gt; 81 DIP), orientation-
/// insensitive: a merged palm rect may arrive rotated, so the
/// smaller axis must clear 54 and the larger 81 either way.
/// Pure/WPF-free for LogicTests; lives in AnyInk.Touch.dll.
/// </summary>
public static class ContactSizeLogic
{
    /// <summary>WM_TOUCH contact axis (1/100 mm) to DIP.
    /// 0/invalid stays 0 ("unknown"), never fabricated.</summary>
    public static double TouchHundredthsMmToDip(
        int hundredthsMm, double dipPerMm)
    {
        if (hundredthsMm <= 0 || !double.IsFinite(dipPerMm)
            || dipPerMm <= 0)
            return 0;
        return hundredthsMm / 100.0 * dipPerMm;
    }

    /// <summary>WM_POINTER rcContact axis (screen px) to DIP.</summary>
    public static double PointerPxToDip(
        int pixels, double dipPerPx)
    {
        if (pixels <= 0 || !double.IsFinite(dipPerPx)
            || dipPerPx <= 0)
            return 0;
        return pixels * dipPerPx;
    }

    /// <summary>One contact, however it arrived, is a palm
    /// when both axes clear the Note WPF thresholds
    /// (smaller &gt; 54 DIP, larger &gt; 81 DIP). A fingertip
    /// (~10-15 mm) and a pen tip never qualify; a merged
    /// side-of-hand rect does. Unknown axes never qualify.</summary>
    public static bool IsBigSingleContact(
        double widthDip, double heightDip)
    {
        if (!double.IsFinite(widthDip)
            || !double.IsFinite(heightDip)
            || widthDip <= 0 || heightDip <= 0)
            return false;
        double small = Math.Min(widthDip, heightDip);
        double large = Math.Max(widthDip, heightDip);
        return small > PalmFormulaModule.WpfWidthThreshold
            && large > PalmFormulaModule.WpfHeightThreshold;
    }

    /// <summary>May a big-contact reading convert a live
    /// stroke to palm erase? Only while the stroke is young
    /// (landing scribble, retroactive window): an established
    /// writer flattening a finger mid-sentence must never
    /// lose the stroke to the duster.</summary>
    public const double ConvertWindowMs = 700.0;

    public static bool MayConvertStroke(
        bool strokeLive, double strokeAgeMs) =>
        !strokeLive
        || (double.IsFinite(strokeAgeMs)
            && strokeAgeMs >= 0
            && strokeAgeMs < ConvertWindowMs);
}
