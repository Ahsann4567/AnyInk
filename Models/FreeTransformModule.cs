namespace AhsAnnotate.Models;

/// <summary>
/// Hand-like free transform (2026-12-26): dragging a selection
/// corner moves ONLY that corner; dragging an edge midpoint
/// moves that whole edge — the shape distorts/skews following
/// the hand, not a fixed proportional scale. Pure bilinear
/// warp of the selection bbox quad over the defining points,
/// applied from the drag-start snapshot (no drift, weak-PC
/// safe: points only, paint coalesced by the canvas).
/// Closed two-point shapes (rectangle/ellipse/triangle...)
/// first convert to their outline polygon so a corner can
/// truly distort them into a trapezoid/oval-quad; fill and
/// stroke colour carry over, undo restores kind + points.
/// </summary>
public static class FreeTransformModule
{
    /// <summary>Free transform (distort white box) is for
    /// shape/image selections only (tester: resize white box /
    /// distortion edit not needed on annotation). Ink/text/
    /// stamp/axes selections get move + uniform resize +
    /// rotate; a mixed ink+shape selection is uniform too,
    /// so copied writing can never be distorted by a corner.</summary>
    public static bool CanFree(IReadOnlyList<Stroke> strokes) =>
        strokes.Count > 0 && TesterFixModule.HandlesFor(
            strokes.Select(s => s.Kind).ToList())
            == TesterFixModule.SelectionHandles.FreeTransform;

    public static bool NeedsConvert(ShapeKind kind) => kind is
        ShapeKind.Rectangle or ShapeKind.Square or ShapeKind.Ellipse
        or ShapeKind.Circle or ShapeKind.Triangle
        or ShapeKind.RightTriangle or ShapeKind.Trapezoid
        or ShapeKind.Benzene;

    /// <summary>Convert a closed two-point shape to its outline
    /// polygon in place. Returns true when converted.</summary>
    public static bool ConvertToPolygon(Stroke s)
    {
        if (!NeedsConvert(s.Kind)) return false;
        var outline = PolygonFillModule.Outline(s);
        if (outline.Count < 3) return false;
        s.Kind = ShapeKind.Polygon;
        s.Points = outline
            .Select(p => new InkPoint(p.X, p.Y)).ToList();
        return true;
    }

    /// <summary>Bilinear warp: (u,v) in the original bbox maps
    /// into quad TL,TR,BR,BL. Identity quad = unchanged.</summary>
    public static (double X, double Y) Warp(
        double x, double y,
        (double MinX, double MinY, double MaxX, double MaxY) box,
        IReadOnlyList<(double X, double Y)> quad)
    {
        double w = Math.Max(1e-9, box.MaxX - box.MinX);
        double h = Math.Max(1e-9, box.MaxY - box.MinY);
        double u = (x - box.MinX) / w, v = (y - box.MinY) / h;
        double topX = quad[0].X + (quad[1].X - quad[0].X) * u;
        double topY = quad[0].Y + (quad[1].Y - quad[0].Y) * u;
        double botX = quad[3].X + (quad[2].X - quad[3].X) * u;
        double botY = quad[3].Y + (quad[2].Y - quad[3].Y) * u;
        return (topX + (botX - topX) * v,
                topY + (botY - topY) * v);
    }

    /// <summary>Side-dot resize (teacher): dragging one side
    /// dot resizes ONLY that side — left/right scale X anchored
    /// at the opposite side, top/bottom scale Y anchored at the
    /// opposite side. No distortion, opposite side fixed,
    /// minimum size kept so a shape never flips/vanishes.
    /// Edge: 0 top, 1 right, 2 bottom, 3 left.</summary>
    public static (double Fx, double Fy, double AnchorX,
                   double AnchorY) EdgeResize(
        (double MinX, double MinY, double MaxX, double MaxY) box,
        int edge, double pageX, double pageY)
    {
        double w = Math.Max(1e-9, box.MaxX - box.MinX);
        double h = Math.Max(1e-9, box.MaxY - box.MinY);
        const double minPt = 4.0;
        return edge switch
        {
            0 => (1.0, Math.Max(minPt, box.MaxY - pageY) / h,
                  box.MinX, box.MaxY),
            2 => (1.0, Math.Max(minPt, pageY - box.MinY) / h,
                  box.MinX, box.MinY),
            1 => (Math.Max(minPt, pageX - box.MinX) / w, 1.0,
                  box.MinX, box.MinY),
            _ => (Math.Max(minPt, box.MaxX - pageX) / w, 1.0,
                  box.MaxX, box.MinY),
        };
    }

    public static (double X, double Y)[] QuadOf(
        (double MinX, double MinY, double MaxX, double MaxY) box) =>
        new[]
        {
            (box.MinX, box.MinY), (box.MaxX, box.MinY),
            (box.MaxX, box.MaxY), (box.MinX, box.MaxY)
        };

    /// <summary>Quad after dragging corner (0 TL,1 TR,2 BR,3 BL)
    /// or edge (0 top,1 right,2 bottom,3 left) by delta.</summary>
    public static (double X, double Y)[] DragQuad(
        (double MinX, double MinY, double MaxX, double MaxY) box,
        int corner, int edge, double dx, double dy)
    {
        var quad = QuadOf(box);
        if (corner is >= 0 and < 4)
            quad[corner] = (quad[corner].X + dx, quad[corner].Y + dy);
        else if (edge is >= 0 and < 4)
        {
            int a = edge, b = (edge + 1) % 4;
            quad[a] = (quad[a].X + dx, quad[a].Y + dy);
            quad[b] = (quad[b].X + dx, quad[b].Y + dy);
        }
        return quad;
    }
}
