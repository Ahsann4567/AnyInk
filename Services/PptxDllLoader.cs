using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using AhsAnnotate.Models;

namespace AhsAnnotate.Services;

/// <summary>
/// Lazy loader for the separate AnyInk.Pptx.dll (PPTX section in
/// its own assembly, user direction 2026-12-24). Nothing in the
/// main app references PPTX types at compile time, so startup
/// and PDF/image/.ink work never load the DLL; the first .pptx
/// conversion (worker process, or in-process fallback) loads it
/// by name — from the single-file bundle in the portable build,
/// or beside AnyInk.exe in the installed multi-file layout —
/// checks contract + version, and calls the stable contract in
/// Models/PptxContracts.cs by reflection.
/// </summary>
public static class PptxDllLoader
{
    private static readonly object Gate = new();
    private static MethodInfo? _convert;

    /// <summary>True once the DLL has been loaded in this
    /// process (diagnostics / About can prove laziness).</summary>
    public static bool IsLoaded
    {
        get { lock (Gate) return _convert != null; }
    }

    public static PptxConversionResult ConvertToPdf(
        string path, bool weakPc)
    {
        MethodInfo convert = EnsureLoaded();
        object? raw;
        try
        {
            raw = convert.Invoke(null, new object[] { path, weakPc });
        }
        catch (TargetInvocationException tie)
            when (tie.InnerException != null)
        {
            // Surface the converter's own error, not reflection's.
            throw tie.InnerException;
        }
        if (raw == null)
            throw new InvalidOperationException(
                "PPTX module returned no result.");
        return Map(raw);
    }

    private static MethodInfo EnsureLoaded()
    {
        lock (Gate)
        {
            if (_convert != null) return _convert;
            var sw = Stopwatch.StartNew();
            Assembly asm = LoadAssembly();
            Version? dllVersion = asm.GetName().Version;
            Version? appVersion =
                Assembly.GetExecutingAssembly().GetName().Version;
            Type? service = asm.GetType(PptxDllPolicy.ServiceTypeName);
            int contract = service?
                .GetField("ContractVersion",
                          BindingFlags.Public | BindingFlags.Static)?
                .GetRawConstantValue() is int c ? c : -1;
            if (service == null ||
                !PptxDllPolicy.IsContractCompatible(contract) ||
                !PptxDllPolicy.IsVersionCompatible(
                    appVersion, dllVersion))
            {
                DiagnosticsLog.Artefact(
                    ToolArtefact.PptxDllVersionMismatch,
                    $"app={appVersion} dll={dllVersion} " +
                    $"contract={contract} " +
                    $"expected={PptxDllPolicy.ContractVersion}");
                throw new InvalidOperationException(
                    "The PPTX module (AnyInk.Pptx.dll) does not " +
                    "match this AnyInk version. Please reinstall " +
                    "or update AnyInk so the app and its PPTX " +
                    "module are the same version.");
            }
            MethodInfo? method = service.GetMethod(
                PptxDllPolicy.ConvertMethodName,
                BindingFlags.Public | BindingFlags.Static,
                binder: null,
                types: new[] { typeof(string), typeof(bool) },
                modifiers: null);
            if (method == null)
                throw new InvalidOperationException(
                    "The PPTX module is missing its converter " +
                    "entry point. Please reinstall AnyInk.");
            _convert = method;
            DiagnosticsLog.Artefact(
                ToolArtefact.PptxDllLoaded,
                $"version={dllVersion} contract={contract} " +
                $"loadMs={sw.ElapsedMilliseconds}");
            ErrorLog.AppendInfo(
                $"AnyInk.Pptx.dll loaded lazily: version " +
                $"{dllVersion}, contract {contract}, " +
                $"{sw.ElapsedMilliseconds}ms",
                "PptxDllLoader");
            return _convert;
        }
    }

    private static Assembly LoadAssembly()
    {
        // Portable single-file: the DLL is inside the bundle and
        // loadable by simple name. Installed layout: it sits
        // beside AnyInk.exe and deps.json resolves it by name too.
        try
        {
            return Assembly.Load(
                new AssemblyName(PptxDllPolicy.AssemblyName));
        }
        catch (Exception ex) when (
            ex is FileNotFoundException or FileLoadException or
            BadImageFormatException)
        {
            string beside = Path.Combine(
                AppContext.BaseDirectory, PptxDllPolicy.DllFileName);
            if (File.Exists(beside))
                return AssemblyLoadContext.Default
                    .LoadFromAssemblyPath(beside);
            DiagnosticsLog.Artefact(
                ToolArtefact.PptxDllVersionMismatch,
                $"missing dll beside={beside} error={ex.Message}");
            throw new InvalidOperationException(
                "The PPTX module (AnyInk.Pptx.dll) was not found " +
                "next to AnyInk. Please reinstall or update " +
                "AnyInk.", ex);
        }
    }

    private static PptxConversionResult Map(object raw)
    {
        Type t = raw.GetType();
        object? Get(string name) =>
            t.GetProperty(name)?.GetValue(raw);
        int Int(string name) => Get(name) is int v ? v : 0;
        var summaries = new List<string>();
        if (Get("Slides") is System.Collections.IEnumerable slides)
        {
            foreach (object? slide in slides)
            {
                if (slide == null) continue;
                summaries.Add(slide.GetType()
                    .GetMethod("Summary", Type.EmptyTypes)?
                    .Invoke(slide, null) as string ?? "");
            }
        }
        return new PptxConversionResult
        {
            PdfBytes = Get("PdfBytes") as byte[]
                ?? throw new InvalidOperationException(
                    "PPTX module returned no PDF."),
            SlideCount = Int("SlideCount"),
            AnimationCount = Int("AnimationCount"),
            Cacheable = Get("Cacheable") is true,
            FailedSlides = Int("FailedSlides"),
            BlankSlides = Int("BlankSlides"),
            ShapesTotal = Int("ShapesTotal"),
            ShapesDrawn = Int("ShapesDrawn"),
            ShapesHidden = Int("ShapesHidden"),
            ShapesFailed = Int("ShapesFailed"),
            SlideSummaries = summaries,
        };
    }
}
