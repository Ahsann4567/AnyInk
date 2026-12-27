namespace AhsAnnotate.Models;

/// <summary>Physical contact-size zone. The user's scale, read
/// as centimetres: a single touch up to 2 cm is a pen/finger
/// writer (several at once in multitouch), 3 cm and above is
/// palm-eraser safe zone (above 14 cm is still palm), and
/// 2-3 cm is ambiguous and stays a writer unless a size ramp
/// plus rub proves a palm landing.</summary>
public enum PalmAreaZone { Unknown, Writer, Ambiguous, Palm }

/// <summary>
/// Physical palm-area definition, pure/WPF-free.
///
/// Contact size arrives in DIP (larger side of the contact
/// rectangle). DIP is not a physical unit on a smartboard:
/// a 65-inch 4K panel and a laptop can both report 1920 DIP
/// across very different physical widths. Conversion therefore
/// uses the panel's real pixels-per-mm divided by the Windows
/// DPI scale (DIP = physical px / scale), supplied by
/// Services/PhysicalDisplayMetrics from the monitor's EDID
/// physical size. When the panel reports no trustworthy
/// physical size, the fallback assumes the logical 96-DPI DIP
/// is physical (96/25.4 DIP per mm) and diagnostics say so.
/// </summary>
public static class PalmAreaModule
{
    public const double WriterMaxMm = 20.0;
    public const double PalmMinMm = 30.0;
    /// <summary>Ambiguous contacts may only prove palm at/above
    /// this averaged size, with a clear ramp and a rub.</summary>
    public const double AmbiguousProofMinMm = 24.0;
    public const double AmbiguousRampRatio = 1.5;
    public const double FallbackDipPerMm = 96.0 / 25.4;

    public static double SanitizeDipPerMm(double dipPerMm) =>
        double.IsFinite(dipPerMm) && dipPerMm is >= 0.2 and <= 10.0
            ? dipPerMm : FallbackDipPerMm;

    /// <summary>DIP-per-mm from panel pixels, panel physical
    /// width and Windows DPI scale. NaN when inputs are not
    /// trustworthy (caller falls back and logs the source).</summary>
    public static double DipPerMmFromPhysical(
        double pixelWidth, double physicalWidthMm, double dpiScale)
    {
        if (!double.IsFinite(pixelWidth)
            || !double.IsFinite(physicalWidthMm)
            || !double.IsFinite(dpiScale)
            || pixelWidth is < 640 or > 20000
            || physicalWidthMm is < 100 or > 5000
            || dpiScale is < 0.5 or > 5.0)
            return double.NaN;
        double dipPerMm = pixelWidth / physicalWidthMm / dpiScale;
        return dipPerMm is >= 0.2 and <= 10.0
            ? dipPerMm : double.NaN;
    }

    public static double DipToMm(double sizeDip, double dipPerMm) =>
        sizeDip > 0 && double.IsFinite(sizeDip)
            ? sizeDip / SanitizeDipPerMm(dipPerMm) : 0;

    public static double MmToDip(double mm, double dipPerMm) =>
        mm * SanitizeDipPerMm(dipPerMm);

    public static PalmAreaZone Zone(double sizeMm) =>
        sizeMm <= 0 || !double.IsFinite(sizeMm)
            ? PalmAreaZone.Unknown
            : sizeMm <= WriterMaxMm ? PalmAreaZone.Writer
            : sizeMm < PalmMinMm ? PalmAreaZone.Ambiguous
            : PalmAreaZone.Palm;

    public static PalmAreaZone ZoneForDip(
        double sizeDip, double dipPerMm) =>
        Zone(DipToMm(sizeDip, dipPerMm));

    /// <summary>Ambiguous 20-30 mm proof: the contact landed
    /// finger-sized (first sample at/below 20 mm), then ramped
    /// at least 1.5x to an averaged 24 mm+, over at least 3
    /// size samples, and actually rubbed. A flat finger that
    /// simply writes at a steady 24 mm never qualifies, and an
    /// established writer (long travel/age) never switches.</summary>
    public static bool AmbiguousRampRubProof(
        double firstMm, double averageMm, int sizeSamples,
        double travelDip, double ageMs, double dipPerMm)
    {
        double rubDip = MmToDip(6, dipPerMm);
        return firstMm is > 0 and <= WriterMaxMm
            && averageMm >= AmbiguousProofMinMm
            && averageMm < PalmMinMm
            && averageMm >= firstMm * AmbiguousRampRatio
            && sizeSamples >= 3
            && travelDip >= rubDip
            && ageMs < 700;
    }
}
