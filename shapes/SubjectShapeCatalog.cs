using System.Globalization;
using System.Text;

namespace AhsAnnotate.Shapes;

/// <summary>
/// Subject shape packs (Science/Medical/Engineering/ICT/
/// Chemistry/Biology/Math/Physics), compiled ONLY into
/// AnyInk.SubjectShapes.dll and lazy-loaded when a subject
/// class type is chosen. Vector primitives in normalised
/// -1..1 space with a shade value per face: depth faces dark,
/// front faces light, highlight brightest — a 3D look with no
/// 3D engine, so weak PCs draw plain polygons with no lag.
/// Contract: ListEncoded(className) -> "id|Name" lines;
/// PrimitivesEncoded(id) -> "shade|closed|x,y;x,y" lines.
/// </summary>
public static class SubjectShapeCatalog
{
    public const int ContractVersion = 2;

    private sealed record Prim(double Shade, bool Closed,
        List<(double X, double Y)> Pts);

    private sealed record Def(string Id, string Name, string Class,
        Func<List<Prim>> Build);

    // ----- primitive helpers (normalised -1..1) -----

    private static Prim Poly(double shade, params (double, double)[] pts) =>
        new(shade, true, pts.ToList());

    private static Prim Line(double shade, params (double, double)[] pts) =>
        new(shade, false, pts.ToList());

    private static Prim Ellipse(double shade, double cx, double cy,
        double rx, double ry, int steps = 28)
    {
        var pts = new List<(double, double)>();
        for (int i = 0; i < steps; i++)
        {
            double t = i * 2 * Math.PI / steps;
            pts.Add((cx + rx * Math.Cos(t), cy + ry * Math.Sin(t)));
        }
        return new Prim(shade, true, pts);
    }

    private static Prim Rect(double shade, double x0, double y0,
        double x1, double y1) =>
        Poly(shade, (x0, y0), (x1, y0), (x1, y1), (x0, y1));

    /// <summary>3D-look box: dark depth offset + light front.</summary>
    private static List<Prim> Box3D(double x0, double y0,
        double x1, double y1, double d = 0.22)
    {
        return new()
        {
            Poly(-0.7, (x0 + d, y0 - d), (x1 + d, y0 - d),
                 (x1 + d, y1 - d), (x0 + d, y1 - d)),
            Poly(-0.25, (x0, y0), (x0 + d, y0 - d),
                 (x1 + d, y0 - d), (x1, y0)),
            Poly(-0.45, (x1, y0), (x1 + d, y0 - d),
                 (x1 + d, y1 - d), (x1, y1)),
            Rect(0.35, x0, y0, x1, y1),
        };
    }

    private static List<Prim> Cylinder(double cx, double top,
        double bottom, double rx)
    {
        double ry = rx * 0.32;
        return new()
        {
            Poly(-0.35, (cx - rx, top), (cx + rx, top),
                 (cx + rx, bottom), (cx - rx, bottom)),
            Ellipse(0.45, cx, top, rx, ry),
            Line(-0.7, (cx - rx, bottom), (cx - rx * 0.5, bottom + ry),
                 (cx + rx * 0.5, bottom + ry), (cx + rx, bottom)),
            Line(0.8, (cx - rx * 0.55, top + 0.12),
                 (cx - rx * 0.55, bottom - 0.08)),
        };
    }

    private static List<Prim> Sphere(double cx, double cy, double r)
    {
        return new()
        {
            Ellipse(0.15, cx, cy, r, r, 36),
            Ellipse(0.75, cx - r * 0.38, cy - r * 0.42,
                    r * 0.28, r * 0.18, 20),
            Line(-0.55, (cx - r, cy), (cx - r * 0.5, cy + r * 0.28),
                 (cx + r * 0.5, cy + r * 0.28), (cx + r, cy)),
        };
    }

    private static List<Prim> Flask()
    {
        return new()
        {
            Poly(0.3, (-0.22, -0.9), (0.22, -0.9), (0.22, -0.35),
                 (0.85, 0.85), (-0.85, 0.85), (-0.22, -0.35)),
            Poly(-0.35, (-0.55, 0.25), (0.55, 0.25),
                 (0.85, 0.85), (-0.85, 0.85)),
            Rect(0.7, -0.3, -0.98, 0.3, -0.86),
            Ellipse(0.85, -0.3, 0.55, 0.1, 0.1, 14),
            Ellipse(0.85, 0.22, 0.68, 0.07, 0.07, 12),
        };
    }

    private static List<Prim> Microscope()
    {
        return new()
        {
            Rect(-0.4, -0.85, 0.78, 0.85, 0.95),
            Poly(0.3, (-0.15, -0.95), (0.35, -0.95),
                 (0.05, 0.1), (-0.45, 0.1)),
            Rect(0.65, -0.2, -1.0, 0.4, -0.82),
            Rect(-0.2, -0.7, 0.28, 0.7, 0.42),
            Poly(-0.55, (0.45, 0.42), (0.75, 0.42),
                 (0.75, 0.8), (0.45, 0.8)),
            Ellipse(0.8, -0.05, 0.35, 0.16, 0.06, 16),
        };
    }

    private static List<Prim> Atom()
    {
        var prims = new List<Prim>();
        foreach (double rot in new[] { 0.0, Math.PI / 3, -Math.PI / 3 })
        {
            var pts = new List<(double, double)>();
            for (int i = 0; i <= 36; i++)
            {
                double t = i * 2 * Math.PI / 36;
                double x = 0.95 * Math.Cos(t), y = 0.36 * Math.Sin(t);
                pts.Add((x * Math.Cos(rot) - y * Math.Sin(rot),
                         x * Math.Sin(rot) + y * Math.Cos(rot)));
            }
            prims.Add(new Prim(-0.2, false, pts));
        }
        prims.AddRange(Sphere(0, 0, 0.3));
        return prims;
    }

    private static readonly List<Def> All = new()
    {
        // ---------- Science ----------
        new("science-atom", "Atom", "Science", Atom),
        new("science-flask", "Flask", "Science", Flask),
        new("science-magnet", "Magnet", "Science", () => new()
        {
            Poly(0.3, (-0.75, -0.9), (-0.25, -0.9), (-0.25, 0.25),
                 (0.25, 0.25), (0.25, -0.9), (0.75, -0.9),
                 (0.75, 0.55), (0.55, 0.9), (-0.55, 0.9), (-0.75, 0.55)),
            Rect(0.8, -0.75, -0.9, -0.25, -0.45),
            Rect(-0.6, 0.25, -0.9, 0.75, -0.45),
        }),
        new("science-bulb", "Bulb", "Science", () => new()
        {
            Ellipse(0.45, 0, -0.25, 0.68, 0.68, 32),
            Rect(-0.5, -0.3, 0.45, 0.3, 0.85),
            Line(0.85, (-0.35, -0.6), (-0.15, -0.25), (0.15, -0.25),
                 (0.35, -0.6)),
        }),
        new("science-thermometer", "Thermometer", "Science", () => new()
        {
            Rect(0.35, -0.16, -0.95, 0.16, 0.55),
            Ellipse(-0.3, 0, 0.68, 0.34, 0.34, 24),
            Rect(0.8, -0.07, -0.3, 0.07, 0.6),
        }),
        new("science-planet", "Planet", "Science", () =>
        {
            var p = Sphere(0, -0.05, 0.58);
            p.Add(Line(-0.5, (-0.98, 0.28), (-0.5, 0.48),
                       (0.5, 0.48), (0.98, 0.28)));
            p.Add(Line(0.6, (-0.98, 0.28), (-0.5, 0.08),
                       (0.5, 0.08), (0.98, 0.28)));
            return p;
        }),
        new("science-microscope", "Microscope", "Science", Microscope),
        new("science-prism", "Prism", "Science", () => new()
        {
            Poly(0.35, (0, -0.85), (0.85, 0.75), (-0.85, 0.75)),
            Poly(-0.45, (0, -0.85), (0.3, -0.62), (1.0, 0.55),
                 (0.85, 0.75)),
            Line(0.85, (-0.95, -0.15), (-0.32, 0.05)),
            Line(0.85, (0.42, 0.25), (0.98, 0.05)),
            Line(0.5, (0.42, 0.25), (0.98, 0.3)),
            Line(-0.2, (0.42, 0.25), (0.98, 0.55)),
        }),

        // ---------- Medical ----------
        new("medical-heart", "Heart", "Medical", () => new()
        {
            Poly(0.3, (-0.85, -0.35), (-0.45, -0.85), (0, -0.45),
                 (0.45, -0.85), (0.85, -0.35), (0.55, 0.45),
                 (0, 0.95), (-0.55, 0.45)),
            Ellipse(0.8, -0.38, -0.42, 0.2, 0.13, 16),
        }),
        new("medical-brain", "Brain", "Medical", () => new()
        {
            Ellipse(0.3, 0, -0.05, 0.9, 0.72, 36),
            Line(-0.55, (0, -0.75), (0, 0.62)),
            Line(0.75, (-0.6, -0.35), (-0.3, -0.55), (-0.12, -0.25)),
            Line(0.75, (0.6, -0.35), (0.3, -0.55), (0.12, -0.25)),
            Line(-0.4, (-0.55, 0.25), (-0.25, 0.1), (-0.1, 0.35)),
            Line(-0.4, (0.55, 0.25), (0.25, 0.1), (0.1, 0.35)),
        }),
        new("medical-lungs", "Lungs", "Medical", () => new()
        {
            Rect(0.6, -0.12, -0.95, 0.12, -0.25),
            Poly(0.3, (-0.15, -0.3), (-0.85, -0.05), (-0.9, 0.8),
                 (-0.2, 0.9)),
            Poly(0.3, (0.15, -0.3), (0.85, -0.05), (0.9, 0.8),
                 (0.2, 0.9)),
            Line(-0.5, (-0.12, -0.3), (-0.5, 0.15)),
            Line(-0.5, (0.12, -0.3), (0.5, 0.15)),
        }),
        new("medical-syringe", "Syringe", "Medical", () => new()
        {
            Poly(0.35, (-0.75, -0.75), (-0.15, -0.95),
                 (0.55, 0.35), (0.3, 0.6)),
            Poly(-0.45, (-0.45, -0.35), (0.05, -0.5),
                 (0.45, 0.25), (0.1, 0.42)),
            Line(0.8, (0.42, 0.48), (0.92, 0.95)),
            Rect(0.7, -0.95, -0.98, -0.55, -0.72),
        }),
        new("medical-stethoscope", "Stethoscope", "Medical", () => new()
        {
            Line(0.2, (-0.7, -0.9), (-0.7, 0.1), (-0.35, 0.55),
                 (0.3, 0.55), (0.55, 0.3)),
            Line(0.2, (0.7, -0.9), (0.7, 0.1), (0.35, 0.55)),
            Ellipse(-0.45, 0.62, 0.55, 0.34, 0.34, 24),
            Ellipse(0.8, 0.62, 0.55, 0.17, 0.17, 18),
            Ellipse(0.7, -0.7, -0.92, 0.12, 0.12, 12),
            Ellipse(0.7, 0.7, -0.92, 0.12, 0.12, 12),
        }),
        new("medical-bone", "Bone", "Medical", () => new()
        {
            Poly(0.35, (-0.55, -0.55), (-0.2, -0.9), (0.15, -0.65),
                 (0.55, -0.25), (0.9, -0.45), (0.9, 0.05),
                 (0.55, 0.3), (0.2, 0.65), (0.45, 0.95),
                 (-0.05, 0.95), (-0.3, 0.6), (-0.7, 0.3),
                 (-0.95, 0.45), (-0.9, -0.05), (-0.55, -0.2)),
            Ellipse(0.8, -0.45, -0.45, 0.16, 0.1, 14),
        }),
        new("medical-tooth", "Tooth", "Medical", () => new()
        {
            Poly(0.4, (-0.75, -0.75), (0.75, -0.75), (0.85, -0.1),
                 (0.55, 0.9), (0.22, 0.25), (-0.22, 0.25),
                 (-0.55, 0.9), (-0.85, -0.1)),
            Ellipse(0.85, -0.35, -0.45, 0.24, 0.13, 16),
        }),
        new("medical-ecg", "ECG", "Medical", () => new()
        {
            Rect(0.15, -0.95, -0.6, 0.95, 0.6),
            Line(0.85, (-0.9, 0), (-0.45, 0), (-0.3, -0.3),
                 (-0.12, 0.45), (0.05, -0.5), (0.2, 0), (0.9, 0)),
        }),

        // ---------- Engineering ----------
        new("eng-gear", "Gear", "Engineering", () =>
        {
            var pts = new List<(double, double)>();
            for (int i = 0; i < 8; i++)
            {
                double a = i * Math.PI / 4;
                foreach (var (da, r) in new[]
                         { (-0.16, 0.72), (-0.16, 0.97),
                           (0.16, 0.97), (0.16, 0.72) })
                    pts.Add((r * Math.Cos(a + da),
                             r * Math.Sin(a + da)));
            }
            return new()
            {
                new Prim(0.3, true, pts),
                Ellipse(-0.55, 0, 0, 0.34, 0.34, 24),
                Ellipse(0.8, -0.3, -0.45, 0.18, 0.1, 14),
            };
        }),
        new("eng-beam", "Beam", "Engineering", () => new()
        {
            Rect(0.45, -0.95, -0.75, 0.95, -0.45),
            Rect(-0.25, -0.18, -0.45, 0.18, 0.45),
            Rect(0.45, -0.95, 0.45, 0.95, 0.75),
            Line(0.85, (-0.95, -0.6), (0.95, -0.6)),
        }),
        new("eng-truss", "Truss", "Engineering", () => new()
        {
            Line(0.3, (-0.95, 0.7), (0.95, 0.7)),
            Line(0.3, (-0.95, 0.7), (-0.48, -0.55), (0, 0.7),
                 (0.48, -0.55), (0.95, 0.7)),
            Line(-0.5, (-0.48, -0.55), (0.48, -0.55)),
            Line(-0.5, (-0.48, -0.55), (-0.48, 0.7)),
            Line(-0.5, (0.48, -0.55), (0.48, 0.7)),
        }),
        new("eng-motor", "Motor", "Engineering", () =>
        {
            var p = Cylinder(-0.15, -0.65, 0.65, 0.62);
            p.Add(Rect(-0.6, 0.47, -0.14, 0.95, 0.14));
            p.Add(Rect(0.6, -0.75, 0.72, 0.45, 0.92));
            return p;
        }),
        new("eng-circuit", "Circuit", "Engineering", () => new()
        {
            Line(0.2, (-0.9, -0.6), (0.9, -0.6), (0.9, 0.6),
                 (-0.9, 0.6), (-0.9, -0.6)),
            Rect(0.55, -0.35, -0.85, 0.35, -0.35),
            Ellipse(-0.4, 0.9, 0, 0.22, 0.22, 18),
            Line(0.85, (-0.9, 0), (-0.55, 0)),
            Rect(0.7, -0.62, -0.18, -0.48, 0.18),
        }),
        new("eng-bolt", "Bolt", "Engineering", () => new()
        {
            Poly(0.35, (0, -0.95), (0.8, -0.48), (0.8, 0.48),
                 (0, 0.95), (-0.8, 0.48), (-0.8, -0.48)),
            Ellipse(-0.5, 0, 0, 0.42, 0.42, 24),
            Ellipse(0.8, -0.3, -0.5, 0.2, 0.1, 14),
        }),
        new("eng-crane", "Crane", "Engineering", () => new()
        {
            Line(0.3, (-0.7, 0.95), (-0.7, -0.85), (0.9, -0.85)),
            Line(-0.5, (-0.7, -0.85), (0.35, -0.2)),
            Line(0.6, (0.65, -0.85), (0.65, 0.15)),
            Poly(-0.4, (0.45, 0.15), (0.85, 0.15),
                 (0.75, 0.55), (0.55, 0.55)),
            Rect(0.5, -0.95, 0.82, -0.45, 0.98),
        }),
        new("eng-dimension", "Dimension", "Engineering", () => new()
        {
            Line(0.3, (-0.9, 0), (0.9, 0)),
            Poly(0.75, (-0.9, 0), (-0.6, -0.18), (-0.6, 0.18)),
            Poly(0.75, (0.9, 0), (0.6, -0.18), (0.6, 0.18)),
            Line(-0.5, (-0.9, -0.55), (-0.9, 0.55)),
            Line(-0.5, (0.9, -0.55), (0.9, 0.55)),
        }),

        // ---------- ICT ----------
        new("ict-database", "Database", "ICT", () =>
        {
            var p = Cylinder(0, -0.75, 0.75, 0.72);
            p.Add(Line(-0.5, (-0.72, -0.2), (-0.36, 0.02),
                       (0.36, 0.02), (0.72, -0.2)));
            p.Add(Line(-0.5, (-0.72, 0.3), (-0.36, 0.52),
                       (0.36, 0.52), (0.72, 0.3)));
            return p;
        }),
        new("ict-server", "Server", "ICT", () =>
        {
            var p = Box3D(-0.85, -0.75, 0.6, 0.75);
            p.Add(Line(-0.5, (-0.85, -0.25), (0.6, -0.25)));
            p.Add(Line(-0.5, (-0.85, 0.25), (0.6, 0.25)));
            p.Add(Ellipse(0.9, 0.35, -0.5, 0.09, 0.09, 12));
            p.Add(Ellipse(0.9, 0.35, 0, 0.09, 0.09, 12));
            p.Add(Ellipse(0.9, 0.35, 0.5, 0.09, 0.09, 12));
            return p;
        }),
        new("ict-flowchart", "Flowchart", "ICT", () => new()
        {
            Rect(0.35, -0.8, -0.45, 0.8, 0.45),
            Poly(-0.45, (0.8, -0.45), (1.0, -0.65),
                 (1.0, 0.25), (0.8, 0.45)),
            Line(0.85, (-0.6, -0.2), (0.6, -0.2)),
            Line(0.85, (-0.6, 0.12), (0.35, 0.12)),
        }),
        new("ict-decision", "Decision", "ICT", () => new()
        {
            Poly(0.35, (0, -0.9), (0.92, 0), (0, 0.9), (-0.92, 0)),
            Poly(-0.45, (0, -0.9), (0.2, -0.7), (1.0, 0.15),
                 (0.92, 0)),
            Ellipse(0.85, 0, 0, 0.16, 0.16, 16),
        }),
        new("ict-logic-gate", "Logic Gate", "ICT", () => new()
        {
            Poly(0.35, (-0.55, -0.75), (0.1, -0.75), (0.75, -0.4),
                 (0.9, 0), (0.75, 0.4), (0.1, 0.75), (-0.55, 0.75)),
            Line(0.7, (-0.95, -0.4), (-0.55, -0.4)),
            Line(0.7, (-0.95, 0.4), (-0.55, 0.4)),
            Line(0.7, (0.9, 0), (1.0, 0)),
        }),
        new("ict-network", "Network", "ICT", () => new()
        {
            Line(-0.4, (0, -0.65), (-0.7, 0.55)),
            Line(-0.4, (0, -0.65), (0.7, 0.55)),
            Line(-0.4, (-0.7, 0.55), (0.7, 0.55)),
            Ellipse(0.45, 0, -0.65, 0.3, 0.3, 20),
            Ellipse(0.45, -0.7, 0.55, 0.3, 0.3, 20),
            Ellipse(0.45, 0.7, 0.55, 0.3, 0.3, 20),
        }),
        new("ict-cloud", "Cloud", "ICT", () => new()
        {
            Ellipse(0.35, -0.35, 0.15, 0.55, 0.45, 28),
            Ellipse(0.5, 0.25, -0.15, 0.62, 0.55, 28),
            Rect(0.35, -0.85, 0.15, 0.85, 0.55),
            Ellipse(0.85, -0.1, -0.35, 0.3, 0.16, 16),
        }),
        new("ict-cpu", "CPU", "ICT", () =>
        {
            var p = Box3D(-0.62, -0.62, 0.45, 0.62, 0.18);
            p.Add(Rect(-0.45, -0.35, -0.35, 0.18, 0.35));
            foreach (double t in new[] { -0.45, -0.15, 0.15, 0.45 })
            {
                p.Add(Line(0.7, (t - 0.1, -0.62), (t - 0.1, -0.95)));
                p.Add(Line(0.7, (t - 0.1, 0.62), (t - 0.1, 0.95)));
                p.Add(Line(0.7, (-0.62, t), (-0.95, t)));
            }
            return p;
        }),

        // ---------- Chemistry ----------
        new("chem-benzene", "Benzene Ring", "Chemistry", () =>
        {
            var outer = new List<(double, double)>();
            var circle = new List<(double, double)>();
            for (int i = 0; i < 6; i++)
            {
                double t = Math.PI / 6 + i * Math.PI / 3;
                outer.Add((0.9 * Math.Cos(t), 0.9 * Math.Sin(t)));
            }
            for (int i = 0; i < 36; i++)
            {
                double t = i * 2 * Math.PI / 36;
                circle.Add((0.56 * Math.Cos(t), 0.56 * Math.Sin(t)));
            }
            return new List<Prim>
            {
                new(0.3, true, outer),
                new(-0.5, true, circle),
            };
        }),
        new("chem-molecule", "Molecule", "Chemistry", () =>
        {
            var p = new List<Prim>
            {
                Line(-0.4, (-0.6, -0.5), (0.15, 0.05)),
                Line(-0.4, (0.15, 0.05), (0.65, -0.45)),
                Line(-0.4, (0.15, 0.05), (0.05, 0.7)),
            };
            p.AddRange(Sphere(-0.62, -0.52, 0.34));
            p.AddRange(Sphere(0.68, -0.48, 0.3));
            p.AddRange(Sphere(0.02, 0.72, 0.28));
            p.AddRange(Sphere(0.15, 0.05, 0.24));
            return p;
        }),
        new("chem-test-tube", "Test Tube", "Chemistry", () => new()
        {
            Poly(0.3, (-0.32, -0.9), (0.32, -0.9), (0.32, 0.55),
                 (0.15, 0.9), (-0.15, 0.9), (-0.32, 0.55)),
            Poly(-0.4, (-0.32, 0.05), (0.32, 0.05), (0.32, 0.55),
                 (0.15, 0.9), (-0.15, 0.9), (-0.32, 0.55)),
            Rect(0.7, -0.42, -0.98, 0.42, -0.84),
            Ellipse(0.85, -0.12, 0.45, 0.08, 0.08, 12),
        }),
        new("chem-flask", "Flask", "Chemistry", Flask),
        new("chem-periodic-cell", "Periodic Cell", "Chemistry", () =>
        {
            var p = Box3D(-0.8, -0.8, 0.55, 0.8, 0.2);
            p.Add(Line(0.85, (-0.55, -0.45), (-0.2, -0.45)));
            p.Add(Ellipse(0.85, -0.12, 0.15, 0.3, 0.3, 20));
            p.Add(Line(-0.5, (-0.55, 0.6), (0.3, 0.6)));
            return p;
        }),
        new("chem-bond", "Bond", "Chemistry", () =>
        {
            var p = new List<Prim>
            {
                Line(-0.3, (-0.45, -0.12), (0.45, -0.12)),
                Line(-0.3, (-0.45, 0.12), (0.45, 0.12)),
            };
            p.AddRange(Sphere(-0.68, 0, 0.34));
            p.AddRange(Sphere(0.68, 0, 0.34));
            return p;
        }),
        new("chem-burette", "Burette", "Chemistry", () => new()
        {
            Rect(0.35, -0.18, -0.95, 0.18, 0.35),
            Poly(-0.4, (-0.18, 0.35), (0.18, 0.35), (0.05, 0.9),
                 (-0.05, 0.9)),
            Rect(0.7, -0.45, 0.18, 0.45, 0.34),
            Line(0.85, (-0.18, -0.6), (0.05, -0.6)),
            Line(0.85, (-0.18, -0.25), (0.05, -0.25)),
            Ellipse(0.8, 0, 0.95, 0.07, 0.07, 10),
        }),
        new("chem-atom", "Atom", "Chemistry", Atom),

        // ---------- Biology ----------
        new("bio-cell", "Cell", "Biology", () => new()
        {
            Ellipse(0.3, 0, 0, 0.92, 0.78, 36),
            Ellipse(-0.45, -0.1, 0.05, 0.38, 0.32, 24),
            Ellipse(0.8, -0.18, -0.05, 0.15, 0.11, 14),
            Ellipse(0.65, 0.55, -0.4, 0.14, 0.1, 12),
            Ellipse(0.65, 0.45, 0.45, 0.17, 0.11, 12),
            Ellipse(0.65, -0.62, 0.4, 0.12, 0.09, 12),
        }),
        new("bio-dna", "DNA", "Biology", () =>
        {
            var left = new List<(double, double)>();
            var right = new List<(double, double)>();
            var p = new List<Prim>();
            for (int i = 0; i <= 40; i++)
            {
                double y = -0.92 + i * 1.84 / 40;
                double x = 0.55 * Math.Sin(i * Math.PI / 10);
                left.Add((x, y));
                right.Add((-x, y));
                if (i % 5 == 0)
                    p.Add(Line(-0.45, (x, y), (-x, y)));
            }
            p.Add(new Prim(0.45, false, left));
            p.Add(new Prim(-0.15, false, right));
            return p;
        }),
        new("bio-leaf", "Leaf", "Biology", () => new()
        {
            Poly(0.35, (-0.85, 0.85), (-0.7, -0.2), (0, -0.85),
                 (0.85, -0.9), (0.7, 0.25), (0.05, 0.8)),
            Line(-0.55, (-0.8, 0.8), (0.78, -0.82)),
            Line(0.75, (-0.35, 0.35), (-0.55, -0.05)),
            Line(0.75, (0.1, -0.1), (-0.1, -0.5)),
        }),
        new("bio-flower", "Flower", "Biology", () =>
        {
            var p = new List<Prim>();
            for (int i = 0; i < 6; i++)
            {
                double t = i * Math.PI / 3;
                p.Add(Ellipse(0.4, 0.52 * Math.Cos(t),
                              -0.25 + 0.52 * Math.Sin(t),
                              0.34, 0.34, 20));
            }
            p.Add(Ellipse(-0.45, 0, -0.25, 0.3, 0.3, 20));
            p.Add(Line(-0.3, (0, 0.05), (0, 0.95)));
            p.Add(Poly(0.55, (0, 0.65), (0.55, 0.45), (0.6, 0.8),
                       (0.05, 0.9)));
            return p;
        }),
        new("bio-fish", "Fish", "Biology", () => new()
        {
            Poly(0.35, (-0.95, 0), (-0.35, -0.55), (0.45, -0.45),
                 (0.7, 0), (0.45, 0.45), (-0.35, 0.55)),
            Poly(-0.45, (0.65, 0), (0.98, -0.55), (0.98, 0.55)),
            Ellipse(0.9, -0.55, -0.12, 0.1, 0.1, 12),
            Line(-0.5, (-0.15, -0.45), (-0.3, 0), (-0.15, 0.45)),
        }),
        new("bio-butterfly", "Butterfly", "Biology", () => new()
        {
            Ellipse(0.4, -0.52, -0.35, 0.48, 0.42, 24),
            Ellipse(0.4, 0.52, -0.35, 0.48, 0.42, 24),
            Ellipse(-0.25, -0.45, 0.42, 0.4, 0.36, 22),
            Ellipse(-0.25, 0.45, 0.42, 0.4, 0.36, 22),
            Ellipse(-0.65, 0, 0.05, 0.13, 0.72, 20),
            Line(0.7, (0, -0.62), (-0.45, -0.95)),
            Line(0.7, (0, -0.62), (0.45, -0.95)),
        }),
        new("bio-microscope", "Microscope", "Biology", Microscope),
        new("bio-chromosome", "Chromosome", "Biology", () => new()
        {
            Poly(0.35, (-0.55, -0.9), (-0.15, -0.9), (0.05, -0.15),
                 (0.3, -0.9), (0.7, -0.9), (0.35, 0.05),
                 (0.7, 0.9), (0.3, 0.9), (0.05, 0.25),
                 (-0.15, 0.9), (-0.55, 0.9), (-0.2, 0.05)),
            Ellipse(-0.55, 0.08, 0.05, 0.14, 0.14, 14),
        }),

        // ---------- Math ----------
        new("math-cube", "Cube", "Math", () => Box3D(-0.78, -0.55, 0.45, 0.85, 0.38)),
        new("math-cone", "Cone", "Math", () => new()
        {
            Poly(0.3, (0, -0.92), (0.82, 0.68), (-0.82, 0.68)),
            Ellipse(-0.45, 0, 0.68, 0.82, 0.24, 28),
            Line(0.85, (-0.18, -0.55), (-0.45, 0.55)),
        }),
        new("math-cylinder", "Cylinder", "Math",
            () => Cylinder(0, -0.72, 0.72, 0.72)),
        new("math-sphere", "Sphere", "Math", () => Sphere(0, 0, 0.92)),
        new("math-pyramid", "Pyramid", "Math", () => new()
        {
            Poly(0.45, (0, -0.9), (0.9, 0.72), (-0.35, 0.72)),
            Poly(-0.4, (0, -0.9), (-0.35, 0.72), (-0.92, 0.35)),
            Poly(-0.15, (-0.92, 0.35), (-0.35, 0.72), (0.9, 0.72),
                 (0.45, 0.35)),
        }),
        new("math-prism", "Prism", "Math", () => new()
        {
            Poly(0.45, (-0.85, 0.65), (-0.35, -0.55), (0.35, 0.65)),
            Poly(-0.35, (-0.35, -0.55), (0.25, -0.85), (0.95, 0.35),
                 (0.35, 0.65)),
            Poly(-0.6, (0.35, 0.65), (0.95, 0.35), (0.95, 0.75),
                 (-0.85, 0.75)),
        }),
        new("math-angle", "Angle", "Math", () => new()
        {
            Line(0.35, (-0.85, 0.75), (0.9, 0.75)),
            Line(0.35, (-0.85, 0.75), (0.55, -0.8)),
            Line(0.8, (-0.25, 0.75), (-0.12, 0.35), (0.25, 0.12)),
            Ellipse(-0.5, -0.85, 0.75, 0.1, 0.1, 12),
        }),
        new("math-graph", "Graph", "Math", () => new()
        {
            Line(0.2, (-0.85, 0.85), (0.92, 0.85)),
            Line(0.2, (-0.85, 0.85), (-0.85, -0.92)),
            Line(0.8, (-0.7, 0.55), (-0.25, 0.1), (0.15, 0.35),
                 (0.55, -0.45), (0.85, -0.7)),
            Rect(-0.35, -0.55, 0.35, -0.3, 0.85),
            Rect(-0.15, 0.0, -0.05, 0.25, 0.85),
        }),

        // ---------- Physics ----------
        new("physics-lens", "Lens", "Physics", () => new()
        {
            Poly(0.4, (0, -0.95), (0.42, -0.45), (0.42, 0.45),
                 (0, 0.95), (-0.42, 0.45), (-0.42, -0.45)),
            Line(0.85, (-0.95, 0), (0.95, 0)),
            Line(-0.5, (-0.95, -0.45), (0, 0), (0.95, 0.45)),
            Line(-0.5, (-0.95, 0.45), (0, 0), (0.95, -0.45)),
        }),
        new("physics-mirror", "Mirror", "Physics", () => new()
        {
            Rect(0.45, -0.14, -0.9, 0.14, 0.9),
            Line(-0.55, (0.14, -0.75), (0.5, -0.45)),
            Line(-0.55, (0.14, -0.25), (0.5, 0.05)),
            Line(-0.55, (0.14, 0.25), (0.5, 0.55)),
            Line(0.8, (-0.95, -0.5), (-0.14, 0), (-0.95, 0.5)),
        }),
        new("physics-pulley", "Pulley", "Physics", () => new()
        {
            Ellipse(0.35, 0, -0.35, 0.55, 0.55, 28),
            Ellipse(-0.55, 0, -0.35, 0.2, 0.2, 18),
            Line(0.7, (-0.55, -0.35), (-0.55, 0.45)),
            Line(0.7, (0.55, -0.35), (0.55, 0.7)),
            Rect(-0.4, -0.85, 0.45, -0.25, 0.9),
            Rect(0.55, 0.3, 0.7, 0.8, 0.95),
        }),
        new("physics-spring", "Spring", "Physics", () =>
        {
            var pts = new List<(double, double)> { (-0.95, 0) };
            for (int i = 0; i < 6; i++)
            {
                double x = -0.7 + i * 0.24;
                pts.Add((x, i % 2 == 0 ? -0.45 : 0.45));
            }
            pts.Add((0.75, 0));
            pts.Add((0.95, 0));
            return new()
            {
                new Prim(0.45, false, pts),
                Rect(-0.5, -1.0, -0.6, -0.92, 0.6),
            };
        }),
        new("physics-wave", "Wave", "Physics", () =>
        {
            var pts = new List<(double, double)>();
            for (int i = 0; i <= 48; i++)
            {
                double x = -0.95 + i * 1.9 / 48;
                pts.Add((x, 0.55 * Math.Sin(i * Math.PI / 8)));
            }
            return new()
            {
                Line(-0.45, (-0.95, 0), (0.95, 0)),
                new Prim(0.7, false, pts),
            };
        }),
        new("physics-battery", "Battery", "Physics", () => new()
        {
            Rect(0.35, -0.85, -0.45, 0.65, 0.45),
            Rect(-0.5, 0.65, -0.2, 0.88, 0.2),
            Rect(0.75, -0.65, -0.25, -0.15, 0.25),
            Line(0.85, (0.18, -0.22), (0.18, 0.22)),
            Line(0.85, (0.02, 0), (0.34, 0)),
        }),
        new("physics-resistor", "Resistor", "Physics", () => new()
        {
            Line(0.6, (-0.98, 0), (-0.55, 0)),
            Line(0.6, (0.55, 0), (0.98, 0)),
            Poly(0.35, (-0.55, 0), (-0.42, -0.42), (-0.2, 0.42),
                 (0, -0.42), (0.2, 0.42), (0.42, -0.42), (0.55, 0)),
        }),
        new("physics-pendulum", "Pendulum", "Physics", () =>
        {
            var p = new List<Prim>
            {
                Rect(-0.5, -0.8, -0.98, 0.8, -0.8),
                Line(0.6, (0, -0.8), (0.55, 0.45)),
                Line(-0.45, (0, -0.8), (0, 0.75)),
            };
            p.AddRange(Sphere(0.62, 0.62, 0.34));
            return p;
        }),
    };

    public static string ListEncoded(string className)
    {
        var sb = new StringBuilder();
        foreach (var d in All)
            if (string.Equals(d.Class, className,
                    StringComparison.OrdinalIgnoreCase))
                sb.Append(d.Id).Append('|').Append(d.Name).Append('\n');
        return sb.ToString();
    }

    /// <summary>Embedded 3D icon resource name for a shape id
    /// (Microsoft Fluent Emoji, MIT; see icons/README.md).</summary>
    public static string IconResourceName(string id) =>
        "AhsAnnotate.icons." + id + ".png";

    /// <summary>Real 3D icon PNG bytes for a shape id, or empty
    /// (caller falls back to vector primitives).</summary>
    public static byte[] IconPng(string id)
    {
        try
        {
            using var stream = typeof(SubjectShapeCatalog).Assembly
                .GetManifestResourceStream(IconResourceName(id));
            if (stream == null) return Array.Empty<byte>();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }
        catch { return Array.Empty<byte>(); }
    }

    public static string PrimitivesEncoded(string id)
    {
        var def = All.FirstOrDefault(d => d.Id == id);
        if (def == null) return "";
        var sb = new StringBuilder();
        foreach (var prim in def.Build())
        {
            sb.Append(prim.Shade.ToString("0.###",
                    CultureInfo.InvariantCulture))
              .Append('|').Append(prim.Closed ? '1' : '0').Append('|');
            sb.Append(string.Join(";", prim.Pts.Select(p =>
                p.X.ToString("0.###", CultureInfo.InvariantCulture) +
                "," +
                p.Y.ToString("0.###", CultureInfo.InvariantCulture))));
            sb.Append('\n');
        }
        return sb.ToString();
    }
}
