namespace AhsAnnotate.Models;

/// <summary>Role of one simultaneous contact in multitouch mode.</summary>
public enum MultiTouchRole { Writer, PalmEraser, ToolEraser, Ignored }

/// <summary>
/// Multitouch arbitration (Settings toggle, persisted; OFF =
/// the normal single-writer + two-finger/palm-rub rules,
/// untouched). ON: every small finger / passive pen / active
/// pen is its own writer (two teachers annotate together,
/// per-contact ink), and only a LARGE contact (palm/fist,
/// averaged size at the proven single-palm medium threshold)
/// erases. Two small fingers therefore WRITE — the
/// two-finger-eraser conflict is resolved by physical
/// contact area (PalmAreaModule: up to 20 mm writer,
/// 30 mm+ palm, 20-30 mm ambiguous writer unless ramp+rub
/// proof), not by count. Pure/WPF-free for LogicTests.
/// </summary>
public static class MultiTouchModule
{
    /// <summary>Legacy fallback palm threshold in DIP at the
    /// logical 96-DPI scale (30 mm). Real classification
    /// converts with the panel's actual DIP-per-mm.</summary>
    public const double PalmAreaDip =
        PalmAreaModule.PalmMinMm * PalmAreaModule.FallbackDipPerMm;
    /// <summary>Legacy fixed-DIP rub figure. Real proof is
    /// physical (TesterFixModule.SinglePalmRubDip, ~3 mm):
    /// 10 DIP was ~15 mm on a 4K@300% board, so the duster
    /// felt dead for the first rub. A resting palm beside a
    /// writing pen still never eats ink.</summary>
    public const double PalmRubTravelDip = 10.0;
    /// <summary>Same fingertip in another flavour (touch +
    /// promoted stylus/mouse) within this radius is an alias,
    /// never a second writer.</summary>
    public const double AliasRadiusDip = 20.0;
    /// <summary>Simultaneous contacts cap (board reports 40;
    /// two teachers need far fewer — extra contacts are inert
    /// so a whole forearm cannot spawn strokes).</summary>
    public const int MaxContacts = 10;
    /// <summary>Writer-lock travel: past this a contact can
    /// never upgrade to palm mid-stroke.</summary>
    public const double WriterLockTravelDip = 24.0;
    public const double WriterLockAfterMs = 700.0;

    public static MultiTouchRole Classify(
        bool isPen, double contactSizeDip, bool eraserTool,
        double dipPerMm = PalmAreaModule.FallbackDipPerMm)
    {
        if (eraserTool) return MultiTouchRole.ToolEraser;
        if (isPen) return MultiTouchRole.Writer;
        // 30 mm+ palm; 20 mm and below writer; 20-30 mm
        // ambiguous stays writer at landing (ramp+rub proof
        // may upgrade it while young, see below). Unknown
        // size (0) never erases.
        return PalmAreaModule.ZoneForDip(contactSizeDip, dipPerMm)
                == PalmAreaZone.Palm
            ? MultiTouchRole.PalmEraser
            : MultiTouchRole.Writer;
    }

    /// <summary>Size ramped up after landing (palm reports
    /// small first): upgrade a tentative writer to palm only
    /// while it is still young/short — an established writer
    /// never switches, however flat the finger gets.</summary>
    public static bool ShouldUpgradeToPalm(
        double averageSizeDip, int sizeSamples,
        double travelDip, double ageMs,
        double dipPerMm = PalmAreaModule.FallbackDipPerMm,
        double firstSizeDip = 0)
    {
        if (ageMs >= WriterLockAfterMs) return false;
        double averageMm =
            PalmAreaModule.DipToMm(averageSizeDip, dipPerMm);
        // Clear palm ramp: averaged 30 mm+ while still young
        // and short-travelled.
        if (averageMm >= PalmAreaModule.PalmMinMm
            && sizeSamples >= 2
            && travelDip < WriterLockTravelDip)
            return true;
        // Ambiguous 20-30 mm: only a finger-sized landing
        // that ramped up and rubbed proves palm; steady flat
        // finger writing never upgrades. Established travel
        // (past the writer lock) also never upgrades.
        return travelDip < Math.Max(WriterLockTravelDip,
                   PalmAreaModule.MmToDip(10, dipPerMm))
            && PalmAreaModule.AmbiguousRampRubProof(
                PalmAreaModule.DipToMm(firstSizeDip, dipPerMm),
                averageMm, sizeSamples, travelDip, ageMs,
                dipPerMm);
    }

    /// <summary>Palm duster radius from physical contact
    /// area: half the contact, clamped 12-28 mm, in DIP.</summary>
    public static double PalmEraseRadiusDip(
        double sizeDip,
        double dipPerMm = PalmAreaModule.FallbackDipPerMm)
    {
        double radiusMm = Math.Clamp(
            PalmAreaModule.DipToMm(sizeDip, dipPerMm) / 2, 12, 28);
        return PalmAreaModule.MmToDip(radiusMm, dipPerMm);
    }

    public static bool IsAlias(double dx, double dy) =>
        dx * dx + dy * dy <= AliasRadiusDip * AliasRadiusDip;

    /// <summary>Alias radius in physical mm. The old fixed
    /// 20 DIP is 30 mm on a 4K board at 300% scaling
    /// (dipPerMm 0.67), so separate palm fingers aliased into
    /// ONE contact and palm erase could never form. Same
    /// fingertip flavours land within a few mm; 9 mm keeps
    /// them one writer without swallowing neighbours.</summary>
    public const double AliasRadiusMm = 9.0;
    public static bool IsAliasMm(double dxDip, double dyDip,
                                 double dipPerMm)
    {
        double r = PalmAreaModule.MmToDip(AliasRadiusMm, dipPerMm);
        return dxDip * dxDip + dyDip * dyDip <= r * r;
    }

    // ----- Palm cluster (size-less boards) -----
    // Boards that report contact size 0 split a palm into
    // several finger contacts. Two or more young size-unknown contacts
    // landing close together (graph edge <= 55 mm, total span
    // <= 140 mm) are one palm; two teachers writing far apart
    // never cluster, and two contacts alone never cluster
    // (two-finger writing stays writing in multitouch).
    // Two contacts NEVER cluster: two-finger writing is writing.
    // A palm split by a size-less board lands 3+ contacts.
    public const int ClusterMinContacts = 3;
    public const double ClusterEdgeMm = 58.0;
    public const double ClusterSpanMm = 170.0;
    public const double ClusterRubMm = TesterFixModule.PalmRubProofMm;

    /// <summary>Indices of the largest close cluster among
    /// candidate points (DIP), or empty when fewer than
    /// ClusterMinContacts cluster together. Pure for tests.</summary>
    public static int[] PalmClusterIndices(
        IReadOnlyList<(double X, double Y)> ptsDip,
        double dipPerMm)
    {
        int n = ptsDip.Count;
        if (n < ClusterMinContacts) return Array.Empty<int>();
        double edge = PalmAreaModule.MmToDip(ClusterEdgeMm, dipPerMm);
        double span = PalmAreaModule.MmToDip(ClusterSpanMm, dipPerMm);
        var seen = new bool[n];
        int[] best = Array.Empty<int>();
        for (int i = 0; i < n; i++)
        {
            if (seen[i]) continue;
            var group = new List<int> { i };
            seen[i] = true;
            for (int g = 0; g < group.Count; g++)
                for (int j = 0; j < n; j++)
                {
                    if (seen[j]) continue;
                    double dx = ptsDip[j].X - ptsDip[group[g]].X;
                    double dy = ptsDip[j].Y - ptsDip[group[g]].Y;
                    if (dx * dx + dy * dy <= edge * edge)
                    { seen[j] = true; group.Add(j); }
                }
            if (group.Count < ClusterMinContacts
                || group.Count <= best.Length) continue;
            double minX = group.Min(k => ptsDip[k].X);
            double maxX = group.Max(k => ptsDip[k].X);
            double minY = group.Min(k => ptsDip[k].Y);
            double maxY = group.Max(k => ptsDip[k].Y);
            double diag = Math.Sqrt((maxX - minX) * (maxX - minX)
                                  + (maxY - minY) * (maxY - minY));
            if (diag <= span && PalmLogic.ClusterIsPalm(
                    group.Select(k => ptsDip[k]).ToList(), dipPerMm))
                best = group.ToArray();
        }
        return best;
    }
}
