namespace AhsAnnotate.Models;

/// <summary>
/// Pure stamp-icon geometry (Note-style tap stamps). Outlines are
/// defined in normalised coordinates (-1..1) and mapped through the
/// stamp stroke's four box corners, so move / resize / rotate via
/// the selection tools transform the icon exactly, and screen, PNG
/// and PDF export all draw the same segments. No WPF: testable.
/// </summary>
public static class StampGeometry
{
    public static readonly StampKind[] All =
    {
        StampKind.Star, StampKind.Heart, StampKind.Sun,
        StampKind.Smile, StampKind.Sad, StampKind.Flag,
        StampKind.Moon, StampKind.Check, StampKind.Cross,
        StampKind.Arrow, StampKind.Exclaim
    };

    public static string Name(StampKind kind) => kind switch
    {
        StampKind.Check => "Check",
        StampKind.Cross => "Cross",
        StampKind.Heart => "Heart",
        StampKind.Sun => "Sun",
        StampKind.Moon => "Moon",
        StampKind.Arrow => "Arrow",
        StampKind.Exclaim => "Exclamation",
        StampKind.Smile => "Smile",
        StampKind.Sad => "Sad",
        StampKind.Flag => "Flag",
        _ => "Star"
    };

    /// <summary>Outline polylines in normalised space. Each inner list
    /// is one continuous stroke of the icon.</summary>
    public static List<List<(double X, double Y)>> Outline(StampKind kind)
    {
        switch (kind)
        {
            case StampKind.Check:
                return new() { new() { (-0.85, 0.05), (-0.28, 0.68), (0.9, -0.72) } };
            case StampKind.Cross:
                return new()
                {
                    new() { (-0.72, -0.72), (0.72, 0.72) },
                    new() { (0.72, -0.72), (-0.72, 0.72) }
                };
            case StampKind.Heart:
            {
                var pts = new List<(double, double)>();
                for (int i = 0; i <= 40; i++)
                {
                    double t = i * 2 * Math.PI / 40;
                    double x = 16 * Math.Pow(Math.Sin(t), 3);
                    double y = 13 * Math.Cos(t) - 5 * Math.Cos(2 * t)
                             - 2 * Math.Cos(3 * t) - Math.Cos(4 * t);
                    pts.Add((x / 17.0, -y / 17.0));
                }
                return new() { pts };
            }
            case StampKind.Sun:
            {
                var lines = new List<List<(double, double)>>();
                var circle = new List<(double, double)>();
                for (int i = 0; i <= 28; i++)
                {
                    double t = i * 2 * Math.PI / 28;
                    circle.Add((0.48 * Math.Cos(t), 0.48 * Math.Sin(t)));
                }
                lines.Add(circle);
                for (int i = 0; i < 8; i++)
                {
                    double t = i * Math.PI / 4;
                    lines.Add(new()
                    {
                        (0.66 * Math.Cos(t), 0.66 * Math.Sin(t)),
                        (0.95 * Math.Cos(t), 0.95 * Math.Sin(t))
                    });
                }
                return lines;
            }
            case StampKind.Moon:
            {
                var pts = new List<(double, double)>();
                for (int i = 0; i <= 24; i++)
                {
                    double t = Math.PI * 0.42 + i * (Math.PI * 1.16) / 24;
                    pts.Add((0.9 * Math.Cos(t), 0.9 * Math.Sin(t)));
                }
                for (int i = 24; i >= 0; i--)
                {
                    double t = Math.PI * 0.42 + i * (Math.PI * 1.16) / 24;
                    pts.Add((0.38 + 0.72 * Math.Cos(t), 0.86 * Math.Sin(t)));
                }
                pts.Add(pts[0]);
                return new() { pts };
            }
            case StampKind.Arrow:
                return new()
                {
                    new()
                    {
                        (-0.95, 0.28), (0.25, 0.28), (0.25, 0.72),
                        (0.95, 0), (0.25, -0.72), (0.25, -0.28),
                        (-0.95, -0.28), (-0.95, 0.28)
                    }
                };
            case StampKind.Exclaim:
                return new()
                {
                    new() { (0, -0.9), (0, 0.35) },
                    new() { (0, 0.78), (0, 0.82) }
                };
            case StampKind.Smile:
            case StampKind.Sad:
            {
                bool smile = kind == StampKind.Smile;
                var face = new List<(double, double)>();
                for (int i = 0; i <= 32; i++)
                {
                    double t = i * 2 * Math.PI / 32;
                    face.Add((0.9 * Math.Cos(t), 0.9 * Math.Sin(t)));
                }
                var mouth = new List<(double, double)>();
                for (int i = 0; i <= 16; i++)
                {
                    double t = Math.PI * (0.15 + 0.7 * i / 16.0);
                    mouth.Add((0.5 * Math.Cos(t),
                        (smile ? 0.15 : 0.75) + (smile ? 0.45 : -0.45)
                            * Math.Sin(t)));
                }
                return new()
                {
                    face, mouth,
                    new() { (-0.35, -0.3), (-0.33, -0.28) },
                    new() { (0.35, -0.3), (0.33, -0.28) }
                };
            }
            case StampKind.Flag:
                return new()
                {
                    new() { (-0.6, -0.9), (-0.6, 0.9) },
                    new()
                    {
                        (-0.6, -0.9), (0.75, -0.62),
                        (-0.6, -0.25), (-0.6, -0.9)
                    }
                };
            default: // Star
            {
                var pts = new List<(double, double)>();
                for (int i = 0; i <= 10; i++)
                {
                    double r = i % 2 == 0 ? 0.95 : 0.42;
                    double t = -Math.PI / 2 + i * Math.PI / 5;
                    pts.Add((r * Math.Cos(t), r * Math.Sin(t)));
                }
                return new() { pts };
            }
        }
    }

    /// <summary>Closed icons render filled solid (not outline).</summary>
    public static bool IsFilled(StampKind kind) => kind is
        StampKind.Star or StampKind.Heart or StampKind.Moon
        or StampKind.Arrow or StampKind.Sun or StampKind.Flag;

    /// <summary>Four box corners (TL, TR, BR, BL) for a stamp centred
    /// at (cx, cy) with the given half-size, in page points.</summary>
    public static List<InkPoint> BoxPoints(double cx, double cy, double half) => new()
    {
        new(cx - half, cy - half), new(cx + half, cy - half),
        new(cx + half, cy + half), new(cx - half, cy + half)
    };

    /// <summary>Map normalised outline points through the stamp's box
    /// corners (basis vectors, so rotation is preserved).</summary>
    public static List<List<(double X, double Y)>> MapToPage(Stroke s)
    {
        var result = new List<List<(double, double)>>();
        if (s.Points.Count < 4) return result;
        var tl = s.Points[0]; var tr = s.Points[1]; var bl = s.Points[3];
        double cx = (tl.X + tr.X + s.Points[2].X + bl.X) / 4;
        double cy = (tl.Y + tr.Y + s.Points[2].Y + bl.Y) / 4;
        double ux = (tr.X - tl.X) / 2, uy = (tr.Y - tl.Y) / 2;
        double vx = (bl.X - tl.X) / 2, vy = (bl.Y - tl.Y) / 2;
        foreach (var line in Outline(s.Stamp))
            result.Add(line.Select(p =>
                (cx + ux * p.X + vx * p.Y, cy + uy * p.X + vy * p.Y)).ToList());
        return result;
    }

    /// <summary>All outline segments in page coordinates.</summary>
    public static List<ShapeGeometry.Seg> Segments(Stroke s)
    {
        var segs = new List<ShapeGeometry.Seg>();
        foreach (var line in MapToPage(s))
            for (int i = 1; i < line.Count; i++)
                segs.Add(new ShapeGeometry.Seg(
                    line[i - 1].X, line[i - 1].Y, line[i].X, line[i].Y));
        return segs;
    }
}
