using System.IO;
using System.Reflection;
using System.Runtime.Loader;

namespace AhsAnnotate.Models;

/// <summary>Lazy loader for AnyInk.SubjectShapes.dll (subject
/// shape packs in their own assembly, backend separate): loaded
/// only when a subject class type is chosen or a subject shape
/// must render/export. General shapes and startup never load it.
/// Results are cached, so per-frame rendering never reflects.
/// A missing/mismatched DLL degrades to a plain box outline
/// instead of crashing the board.</summary>
public static class SubjectShapesLoader
{
    private static readonly object Gate = new();
    private static MethodInfo? _list;
    private static MethodInfo? _prims;
    private static MethodInfo? _icon;
    private static bool _failed;
    private static readonly Dictionary<string,
        IReadOnlyList<SubjectPrimitive>> PrimCache = new();
    private static readonly Dictionary<string, byte[]?> IconCache = new();
    private static readonly Dictionary<ClassType,
        IReadOnlyList<SubjectShapeInfo>> ListCache = new();

    public static bool IsLoaded
    {
        get { lock (Gate) return _prims != null; }
    }

    public static IReadOnlyList<SubjectShapeInfo> List(ClassType type)
    {
        if (!SubjectShapePolicy.ShouldLoad(type))
            return Array.Empty<SubjectShapeInfo>();
        lock (Gate)
        {
            if (ListCache.TryGetValue(type, out var hit)) return hit;
            var result = new List<SubjectShapeInfo>();
            try
            {
                EnsureLoaded();
                if (_list?.Invoke(null,
                        new object[] { type.ToString() })
                    is string text)
                    foreach (var line in text.Split('\n',
                                 StringSplitOptions.RemoveEmptyEntries))
                    {
                        var p = line.Trim().Split('|');
                        if (p.Length == 2)
                            result.Add(new SubjectShapeInfo(
                                p[0], p[1], type));
                    }
            }
            catch { _failed = true; }
            ListCache[type] = result;
            return result;
        }
    }

    public static IReadOnlyList<SubjectPrimitive> Primitives(
        string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return Array.Empty<SubjectPrimitive>();
        lock (Gate)
        {
            if (PrimCache.TryGetValue(id, out var hit)) return hit;
            IReadOnlyList<SubjectPrimitive> result =
                Array.Empty<SubjectPrimitive>();
            try
            {
                EnsureLoaded();
                if (_prims?.Invoke(null, new object[] { id })
                    is string text)
                    result = SubjectShapeGeometry.ParseEncoded(text);
            }
            catch { _failed = true; }
            PrimCache[id] = result;
            return result;
        }
    }

    /// <summary>Real 3D icon PNG bytes from the lazy pack
    /// (Microsoft Fluent Emoji, MIT), cached; null = vector
    /// fallback. Loads the pack only for a subject shape.</summary>
    public static byte[]? IconBytes(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (Gate)
        {
            if (IconCache.TryGetValue(id, out var hit)) return hit;
            byte[]? result = null;
            try
            {
                EnsureLoaded();
                if (_icon?.Invoke(null, new object[] { id })
                    is byte[] bytes && bytes.Length > 0)
                    result = bytes;
            }
            catch { _failed = true; }
            IconCache[id] = result;
            return result;
        }
    }

    private static void EnsureLoaded()
    {
        if (_prims != null || _failed) return;
        Assembly asm;
        try
        {
            asm = Assembly.Load(new AssemblyName(
                SubjectShapePolicy.AssemblyName));
        }
        catch (Exception ex) when (
            ex is FileNotFoundException or FileLoadException
                or BadImageFormatException)
        {
            string beside = Path.Combine(AppContext.BaseDirectory,
                SubjectShapePolicy.DllFileName);
            if (!File.Exists(beside)) { _failed = true; return; }
            asm = AssemblyLoadContext.Default
                .LoadFromAssemblyPath(beside);
        }
        Type? catalog = asm.GetType(
            SubjectShapePolicy.CatalogTypeName);
        int contract = catalog?
            .GetField("ContractVersion",
                BindingFlags.Public | BindingFlags.Static)?
            .GetRawConstantValue() is int c ? c : -1;
        if (catalog == null ||
            contract != SubjectShapePolicy.ContractVersion)
        {
            _failed = true;
            return;
        }
        _list = catalog.GetMethod("ListEncoded",
            BindingFlags.Public | BindingFlags.Static,
            binder: null, types: new[] { typeof(string) },
            modifiers: null);
        _prims = catalog.GetMethod("PrimitivesEncoded",
            BindingFlags.Public | BindingFlags.Static,
            binder: null, types: new[] { typeof(string) },
            modifiers: null);
        _icon = catalog.GetMethod("IconPng",
            BindingFlags.Public | BindingFlags.Static,
            binder: null, types: new[] { typeof(string) },
            modifiers: null);
        if (_list == null || _prims == null) _failed = true;
    }
}
