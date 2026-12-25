namespace AhsAnnotate.Models;

/// <summary>
/// Stable PPTX contract between the main app and the separate
/// AnyInk.Pptx.dll assembly (user direction 2026-12-24: PPTX
/// section in its own DLL, lazy-loaded only when a .pptx opens,
/// so startup and PDF work never load it).
///
/// The main app holds NO compile-time type reference into the
/// PPTX assembly: it loads it by name on first .pptx open and
/// calls the contract surface below by reflection
/// (Services/PptxDllLoader.cs). The contract surface is:
///   assembly  AnyInk.Pptx
///   type      AhsAnnotate.Services.PptxService (public static)
///   const int ContractVersion  == PptxDllPolicy.ContractVersion
///   method    ConvertToPdf(string path, bool weakPc) returning
///             an object with PdfBytes/SlideCount/AnimationCount/
///             Cacheable/FailedSlides/BlankSlides/ShapesTotal/
///             ShapesDrawn/ShapesHidden/ShapesFailed and Slides
///             (each with Summary()).
/// Changing any of that means bumping ContractVersion on both
/// sides; a mismatch is refused with a clear error instead of
/// a cryptic reflection failure (version-mismatch guard).
/// </summary>
public sealed class PptxConversionResult
{
    public required byte[] PdfBytes { get; init; }
    public required int SlideCount { get; init; }
    public required int AnimationCount { get; init; }
    public required bool Cacheable { get; init; }
    public required int FailedSlides { get; init; }
    public required int BlankSlides { get; init; }
    public required int ShapesTotal { get; init; }
    public required int ShapesDrawn { get; init; }
    public required int ShapesHidden { get; init; }
    public required int ShapesFailed { get; init; }
    /// <summary>Per-slide diagnostic lines (Summary() text).</summary>
    public required IReadOnlyList<string> SlideSummaries { get; init; }
}

/// <summary>Pure load policy for the PPTX DLL: names, contract
/// version and the version-compatibility rule. Headless-tested.</summary>
public static class PptxDllPolicy
{
    public const string AssemblyName = "AnyInk.Pptx";
    public const string DllFileName = "AnyInk.Pptx.dll";
    public const string ServiceTypeName =
        "AhsAnnotate.Services.PptxService";
    public const string ConvertMethodName = "ConvertToPdf";
    public const int ContractVersion = 1;

    /// <summary>Only a .pptx open may trigger the DLL load;
    /// startup, PDF, image and .ink paths never do.</summary>
    public static bool ShouldLoadForPath(string? path) =>
        path != null &&
        string.Equals(System.IO.Path.GetExtension(path), ".pptx",
                      StringComparison.OrdinalIgnoreCase);

    /// <summary>The DLL ships in the same installer/update as the
    /// app, so its version must match the app's major.minor.patch.
    /// Anything else means a partial update or a swapped file:
    /// refuse rather than convert with a mismatched module.</summary>
    public static bool IsVersionCompatible(
        Version? appVersion, Version? dllVersion) =>
        appVersion != null && dllVersion != null &&
        appVersion.Major == dllVersion.Major &&
        appVersion.Minor == dllVersion.Minor &&
        Math.Max(0, appVersion.Build) ==
            Math.Max(0, dllVersion.Build);

    public static bool IsContractCompatible(int dllContract) =>
        dllContract == ContractVersion;
}
