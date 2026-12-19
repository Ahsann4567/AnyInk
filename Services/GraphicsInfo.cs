using System.Windows.Media;
using AhsAnnotate.Models;

namespace AhsAnnotate.Services;

/// <summary>
/// Thin WPF adapter over <see cref="RenderPolicy"/>: reads the live
/// render tier. Tier is read on demand (not cached at startup) so the
/// About line stays truthful if the tier changes mid-session (driver
/// reset, RDP session, GPU switch).
/// </summary>
public static class GraphicsInfo
{
    public static int Tier => RenderPolicy.TierFromRaw(RenderCapability.Tier);

    public static string Label => RenderPolicy.Label(Tier);
}
