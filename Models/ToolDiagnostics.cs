namespace AhsAnnotate.Models;

/// <summary>
/// Visual-artefact diagnostics (board rule 2026-12-24): the log
/// must show what the SCREEN did, not only counters — compass/
/// divider click dot, drag line creation, intelligent writing
/// alongside an instrument, capture owner, tool transitions.
/// Counters are plain longs bumped on the input path (no string,
/// no I/O); the buffered async writer formats them off-thread,
/// so diagnostics cannot lag writing.
/// </summary>
public enum ToolArtefact
{
    CompassClickDot,
    CompassDragLine,
    CompassInkCommitted,
    DividerClickDot,
    DividerDragLine,
    DividerTickStamped,
    IntelligentWritingAlongsideGeometry,
    ShapePreviewFed,
    ShapePreviewBlockedByGeometry,
    CaptureOwnerClaimed,
    CaptureReleased,
    CaptureHeldAfterLift,
    ToolTransition,
    GeometryDismissed,
    GeometryDeselected,
    CaptureWatchdogReleased,
    DuplicateFlavourSwallowed,
    StampPlaced,
    StampTwinSwallowed,
    TableLineGrabbedByPointer,
    PenWroteOverTableLine,
    MultiPageColourApplied,
    MultiPageDeleted,
    MultiPageDuplicated,
    SelectedPagesExported,
    MultiSelectAll,
    MultiSelectCleared,
    FullscreenEntered,
    FullscreenExited,
    ToolbarFlipped,
    ToolbarBubbleCollapsed,
    ToolbarBubbleExpanded,
    ScreenToolbarShown,
    ScreenTitleBarFixed,
    ThicknessPresetApplied,
    ThicknessPreviewSample,
    ThicknessPreviewCommit,
    ColourPreviewSample,
    ColourPreviewCommit,
    TableRowAdded,
    TableRowRemoved,
    TableColumnAdded,
    TableColumnRemoved,
    TableAreaChosen,
    TableCreateConfirmed,
    TableCreateCancelled,
    ShapesPanelClosedForTable,
    SelectionFlipped,
    SelectionFlipAdjacentCreated,
    SelectionBarShown,
    SelectionBarSuppressed,
    SelectionCopied,
    SelectionPasted,
    ClipboardCleared,
    BubbleControlTapped,
    ToolbarIconSubtype,
    SelectPress,
    SelectDragSample,
    SelectFinished,
    GeometrySelected,
    GeometryUseEnded,
    GeometryPressSwallowed,
    GeometryRadiusRejected,
    GeometryRecentred,
    DividerUseEnded,
    InputLogQueued,
    InputLogDropped,
    GestureConfigEarlyApplied,
    SupersampleBlockedInertiaWheel,
    GeometryCaptureReleased,
    StaleGeoOwnerCleared,
    GeometryRepaintCoalesced,
    PopupShadowStripped,
    AxesShapeCreated,
    MathGridPageAdded,
    ShapeFillApplied,
    ShapeFillTargetChanged,
    PptxDllLoaded,
    PptxDllVersionMismatch,
    SlideChangeInstant,
    SlideChangeWaited,
    // Gemini UI trial (appended): theme applied once at startup,
    // Text tool lifecycle, separate Geometry panel, recent grid.
    GeminiUiApplied,
    TextToolUsed,
    TextAnnotationCreated,
    TextAnnotationEdited,
    TextAnnotationDeleted,
    GeometryPanelOpened,
    RecentFileOpened,
    LineShapeStarted,
    LineShapeCommitted,
    LineShapeDiscarded,
    ShapePressCreatedNew,
    ProtractorShown,
    ProtractorRotated,
    ProtractorMoved,
    SelectCancelled,
    AxesShapeDiscarded,
    SubjectShapesLoaded,
    SubjectShapeCreated,
    PolygonCreated,
    PolygonVertexMoved,
    FillBucketApplied,
    FillBucketMissed,
    FreeTransformDrag,
    FreeScreenshotCopied,
    FreeScreenshotNewSlide,
    FreeScreenshotThisSlide
}

public sealed class ToolArtefactCounters
{
    private readonly long[] _counts =
        new long[Enum.GetValues<ToolArtefact>().Length];

    public void Bump(ToolArtefact kind) =>
        Interlocked.Increment(ref _counts[(int)kind]);

    public long Of(ToolArtefact kind) =>
        Interlocked.Read(ref _counts[(int)kind]);

    public string Describe()
    {
        var parts = new List<string>();
        foreach (var kind in Enum.GetValues<ToolArtefact>())
        {
            long n = Of(kind);
            if (n > 0) parts.Add($"{kind}={n}");
        }
        return parts.Count == 0 ? "none" : string.Join(" ", parts);
    }
}
