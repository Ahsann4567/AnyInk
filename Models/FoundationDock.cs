using AhsAnnotate.Models;

namespace AhsAnnotate.Foundation;

/// <summary>Dock/toolbar service (AnyInk.Dock.dll): dock
/// magnification maths, labels and the tool-tap selection plan
/// behind an interface for MainWindow's dock/toolbar. Adapter
/// forwards to DockLogic/ToolbarSelectionModule unchanged —
/// toolbar behaviour, rise, overlap cap and labels identical.</summary>
public interface IDockService
{
    double MaxMagnify { get; }
    double MaxTotalScale { get; }
    double MagnifyFactor(double distanceDip);
    double OverlapCap(double ownWidthDip,
                      double neighbourWidthDip, double pitchDip,
                      double neighbourScale);
    double TotalScale(double baseScale, double distanceDip,
                      bool pressed,
                      double overlapCap = DockLogic.MaxTotalScale,
                      bool enabled = true);
    double RiseDip(double distanceDip);
    string ThicknessLabel(double pt);
    string LabelFor(string? name, string? tag, string? toolTip);
    double LabelLeft(double iconCentreX, double labelWidth,
                     double dockWidth);
    string ToolLabel(ToolKind tool);
    ToolbarSelectionModule.Plan DecideToolTap(
        ToolKind current, ToolKind tapped, GeoToolKind geo,
        bool uiSynced, bool keepPopover,
        bool hasActiveSelection = false);
}
