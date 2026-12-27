namespace AhsAnnotate.Models;

/// <summary>Class type chosen in Shapes: General keeps the existing
/// shape grid; a subject loads its pack from the lazy
/// AnyInk.SubjectShapes.dll and shows only that subject's shapes.</summary>
public enum ClassType
{
    General, Science, Medical, Engineering, ICT,
    Chemistry, Biology, Math, Physics
}

public sealed record SubjectShapeInfo(string Id, string Name, ClassType Class);

/// <summary>One vector primitive in normalised -1..1 space.
/// Shade -1 (dark depth face) .. +1 (light front/highlight):
/// renderers derive the 3D-look colour from the shape's own
/// fill/stroke colour, so colour change restyles the whole shape.
/// No real 3D engine: weak PCs draw plain polygons.</summary>
public sealed record SubjectPrimitive(
    double Shade, bool Closed,
    IReadOnlyList<(double X, double Y)> Points);

public static class SubjectShapePolicy
{
    public const string AssemblyName = "AnyInk.SubjectShapes";
    public const string DllFileName = "AnyInk.SubjectShapes.dll";
    public const string CatalogTypeName =
        "AhsAnnotate.Shapes.SubjectShapeCatalog";
    public const int ContractVersion = 2;
    public const string IconAttribution =
        "Subject 3D icons: Microsoft Fluent Emoji, " +
        "Copyright (c) Microsoft Corporation, MIT License.";

    /// <summary>Only a subject choice (or a subject shape already
    /// on the page) may load the pack DLL; General/startup never.</summary>
    public static bool ShouldLoad(ClassType type) =>
        type != ClassType.General;

    public static string Name(ClassType type) => type.ToString();

    public static ClassType Parse(string? text) =>
        Enum.TryParse<ClassType>(text, ignoreCase: true, out var t)
            ? t : ClassType.General;

    /// <summary>Shade a base RGB by -1..1 (dark depth to light
    /// front), clamped. Pure, shared by screen/PNG/PDF.</summary>
    public static (byte R, byte G, byte B) ShadeRgb(
        byte r, byte g, byte b, double shade)
    {
        double s = Math.Clamp(shade, -1, 1);
        static byte Mix(byte c, double target, double f) =>
            (byte)Math.Clamp(Math.Round(c + (target - c) * f), 0, 255);
        return s < 0
            ? (Mix(r, 0, -s * 0.55), Mix(g, 0, -s * 0.55),
               Mix(b, 0, -s * 0.55))
            : (Mix(r, 255, s * 0.55), Mix(g, 255, s * 0.55),
               Mix(b, 255, s * 0.55));
    }
}

/// <summary>Pure mapping of subject primitives through a stroke's
/// four box corners (TL,TR,BR,BL) — move/resize/rotate/flip via
/// the existing selection transforms work unchanged.</summary>
public static class SubjectShapeGeometry
{
    public static List<(SubjectPrimitive Prim,
        List<(double X, double Y)> Points)> MapToPage(
        Stroke s, IReadOnlyList<SubjectPrimitive> prims)
    {
        var result = new List<(SubjectPrimitive,
            List<(double, double)>)>();
        if (s.Points.Count < 4) return result;
        var tl = s.Points[0]; var tr = s.Points[1];
        var bl = s.Points[3];
        double cx = (tl.X + tr.X + s.Points[2].X + bl.X) / 4;
        double cy = (tl.Y + tr.Y + s.Points[2].Y + bl.Y) / 4;
        double ux = (tr.X - tl.X) / 2, uy = (tr.Y - tl.Y) / 2;
        double vx = (bl.X - tl.X) / 2, vy = (bl.Y - tl.Y) / 2;
        foreach (var prim in prims)
            result.Add((prim, prim.Points.Select(p =>
                (cx + ux * p.X + vx * p.Y,
                 cy + uy * p.X + vy * p.Y)).ToList()));
        return result;
    }

    public static List<ShapeGeometry.Seg> Segments(
        Stroke s, IReadOnlyList<SubjectPrimitive> prims)
    {
        var segs = new List<ShapeGeometry.Seg>();
        foreach (var (prim, pts) in MapToPage(s, prims))
        {
            for (int i = 1; i < pts.Count; i++)
                segs.Add(new ShapeGeometry.Seg(
                    pts[i - 1].X, pts[i - 1].Y, pts[i].X, pts[i].Y));
            if (prim.Closed && pts.Count >= 3)
                segs.Add(new ShapeGeometry.Seg(
                    pts[^1].X, pts[^1].Y, pts[0].X, pts[0].Y));
        }
        return segs;
    }

    /// <summary>Parse the DLL's encoded primitive text:
    /// one primitive per line, shade|closed|x,y;x,y;...</summary>
    public static List<SubjectPrimitive> ParseEncoded(string? text)
    {
        var list = new List<SubjectPrimitive>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        foreach (var line in text.Split('\n',
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split('|');
            if (parts.Length != 3) continue;
            if (!double.TryParse(parts[0],
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out double shade)) continue;
            var pts = new List<(double, double)>();
            foreach (var pair in parts[2].Split(';',
                         StringSplitOptions.RemoveEmptyEntries))
            {
                var xy = pair.Split(',');
                if (xy.Length == 2 &&
                    double.TryParse(xy[0],
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out double x) &&
                    double.TryParse(xy[1],
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out double y))
                    pts.Add((Math.Clamp(x, -1.2, 1.2),
                             Math.Clamp(y, -1.2, 1.2)));
            }
            if (pts.Count >= 2)
                list.Add(new SubjectPrimitive(
                    Math.Clamp(shade, -1, 1), parts[1] == "1", pts));
        }
        return list;
    }
}
