using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AnyInk.Cross;

/// <summary>Filled glossy 3D toolbar icons, same shapes/colours as
/// Windows v0.7.18: solid gradient body, gloss highlight, soft
/// shadow, no thin stroke outlines.</summary>
public sealed class ToolIcon : Control
{
    public string Kind { get; set; } = "pen";
    public ToolIcon(string kind) { Kind = kind; Width = 40; Height = 40; IsHitTestVisible = false; }

    private static IBrush Gloss(string top, string bottom) =>
        new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.Parse(top), 0),
                new GradientStop(Color.Parse(bottom), 1),
            },
        };
    private static IBrush Solid(string hex) => new SolidColorBrush(Color.Parse(hex));

    private static StreamGeometry Poly(params (double, double)[] pts)
    {
        var g = new StreamGeometry();
        using var c = g.Open();
        c.BeginFigure(new Point(pts[0].Item1, pts[0].Item2), true);
        foreach (var p in pts.Skip(1)) c.LineTo(new Point(p.Item1, p.Item2));
        c.EndFigure(true);
        return g;
    }

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        using var _ = ctx.PushTransform(Matrix.CreateScale(Bounds.Width / 26, Bounds.Height / 26));
        // soft ground shadow
        ctx.DrawEllipse(Solid("#55000000"), null, new Point(13, 23.5), 9, 2.5);
        void P(IBrush fill, string edge, params (double, double)[] pts) =>
            ctx.DrawGeometry(fill, new Pen(Solid(edge), 1), Poly(pts));
        void GlossStripe(double x, double y, double w) =>
            ctx.DrawEllipse(Solid("#88FFFFFF"), null, new Point(x + w / 2, y + 2), w / 2, 2);
        void RRect(IBrush fill, string edge, double x, double y, double w, double h, double r) =>
            ctx.DrawRectangle(fill, new Pen(Solid(edge), 1), new RoundedRect(new Rect(x, y, w, h), r));

        switch (Kind)
        {
            case "pointer":
                P(Gloss("#E0F2FE", "#38BDF8"), "#075985",
                    (6, 2), (20, 13), (13, 14.5), (16, 22), (12.5, 23.5), (9.5, 16), (5, 20));
                GlossStripe(7, 4, 7); break;
            case "pen":
                P(Gloss("#C4B5FD", "#7C3AED"), "#4C1D95",
                    (17, 2), (23, 8), (11, 20), (5, 21), (6, 15));
                P(Solid("#F59E0B"), "#92400E", (6, 15), (11, 20), (5, 21));
                P(Solid("#EDE9FE"), "#4C1D95", (17, 2), (20, 5), (14, 11), (11, 8));
                break;
            case "highlighter":
                P(Gloss("#FEF08A", "#EAB308"), "#854D0E",
                    (14, 2), (23, 11), (13, 21), (4, 21), (4, 12));
                P(Solid("#FFF7CC"), "#854D0E", (14, 2), (17, 5), (8, 14), (4, 12));
                RRect(Solid("#F97316"), "#9A3412", 5, 17, 10, 4, 1);
                break;
            case "eraser":
                P(Gloss("#FBCFE8", "#EC4899"), "#831843",
                    (15, 3), (23, 11), (14, 20), (6, 20), (3, 17), (3, 14));
                P(Solid("#FFFFFF"), "#831843", (15, 3), (18, 6), (9, 15), (6, 12));
                RRect(Solid("#38BDF8"), "#075985", 3, 20, 19, 3, 1.5);
                break;
            case "undo":
                P(Gloss("#BFDBFE", "#2563EB"), "#1E3A8A",
                    (10, 6), (4, 12), (10, 18), (10, 14), (17, 14), (20, 17), (20, 10), (14, 7), (10, 7));
                GlossStripe(8, 7, 8); break;
            case "prev":
                P(Gloss("#A5F3FC", "#0891B2"), "#164E63",
                    (18, 3), (7, 13), (18, 23), (18, 17), (21, 17), (21, 9), (18, 9));
                break;
            case "next":
                P(Gloss("#A5F3FC", "#0891B2"), "#164E63",
                    (8, 3), (19, 13), (8, 23), (8, 17), (5, 17), (5, 9), (8, 9));
                break;
            case "add":
                RRect(Gloss("#BBF7D0", "#16A34A"), "#14532D", 5, 3, 16, 20, 3);
                P(Solid("#FFFFFF"), "#14532D",
                    (11.5, 8), (14.5, 8), (14.5, 11.5), (18, 11.5), (18, 14.5),
                    (14.5, 14.5), (14.5, 18), (11.5, 18), (11.5, 14.5), (8, 14.5),
                    (8, 11.5), (11.5, 11.5));
                GlossStripe(7, 4, 8); break;
            case "file":
                P(Gloss("#FDE68A", "#F59E0B"), "#92400E",
                    (3, 7), (10, 7), (13, 10), (23, 10), (23, 21), (3, 21));
                P(Solid("#FEF3C7"), "#92400E", (3, 12), (23, 12), (21, 21), (5, 21));
                break;
            case "fullscreen":
                RRect(Gloss("#DDD6FE", "#8B5CF6"), "#4C1D95", 3, 5, 20, 16, 3);
                RRect(Solid("#1E1B4B"), "#4C1D95", 5, 7, 16, 12, 2);
                P(Solid("#FFFFFF"), "#4C1D95", (8, 9), (12, 9), (8, 13));
                P(Solid("#FFFFFF"), "#4C1D95", (18, 17), (14, 17), (18, 13));
                break;
            case "shapes":
                ctx.DrawEllipse(Gloss("#FED7AA", "#F97316"), new Pen(Solid("#7C2D12"), 1), new Point(9, 9), 6, 6);
                RRect(Gloss("#A5F3FC", "#0891B2"), "#164E63", 11, 12, 12, 10, 2);
                P(Gloss("#DDD6FE", "#8B5CF6"), "#4C1D95", (8, 14), (14, 23), (2, 23));
                break;
            case "geometry":
                P(Gloss("#FEF9C3", "#EAB308"), "#854D0E", (3, 23), (23, 3), (23, 23));
                P(Solid("#FFFFFF"), "#854D0E", (13, 16), (20, 16), (20, 23));
                break;
            case "screen":
                RRect(Gloss("#BBF7D0", "#16A34A"), "#14532D", 2, 4, 22, 15, 3);
                RRect(Solid("#052E16"), "#14532D", 4, 6, 18, 11, 2);
                P(Solid("#FDE047"), "#854D0E", (7, 15), (12, 9), (15, 12), (19, 8), (19, 15));
                RRect(Solid("#334155"), "#0F172A", 10, 20, 6, 3, 1);
                break;
            case "lasso":
                ctx.DrawEllipse(null, new Pen(Solid("#F97316"), 3), new Point(12, 11), 8.5, 8.5);
                ctx.DrawEllipse(null, new Pen(Solid("#FDBA74"), 1.2), new Point(12, 11), 8.5, 8.5);
                P(Gloss("#FED7AA", "#EA580C"), "#7C2D12", (16, 17), (24, 24), (20, 25), (14, 19));
                break;
            case "redo":
                P(Gloss("#A7F3D0", "#059669"), "#064E3B",
                    (16, 6), (22, 12), (16, 18), (16, 14), (9, 14), (6, 17), (6, 10), (12, 7), (16, 7));
                GlossStripe(9, 7, 8); break;
            case "fit":
                RRect(Gloss("#BFDBFE", "#2563EB"), "#1E3A8A", 3, 5, 20, 16, 3);
                P(Solid("#FFFFFF"), "#1E3A8A", (7, 8), (12, 8), (7, 13));
                P(Solid("#FFFFFF"), "#1E3A8A", (19, 18), (14, 18), (19, 13));
                break;
            case "lock":
                RRect(Gloss("#FDE68A", "#F59E0B"), "#92400E", 5, 11, 16, 12, 3);
                ctx.DrawEllipse(null, new Pen(Solid("#92400E"), 3), new Point(13, 11), 5.5, 5.5);
                ctx.DrawEllipse(Solid("#451A03"), null, new Point(13, 16.5), 2.2, 2.8);
                break;
            case "grip":
                for (int r = 0; r < 3; r++) for (int c = 0; c < 2; c++)
                    ctx.DrawEllipse(Solid("#CBD5E1"), null, new Point(10 + c * 6, 7 + r * 6), 1.7, 1.7);
                break;
            case "first":
                P(Gloss("#C7D2FE", "#4F46E5"), "#312E81", (13, 4), (5, 13), (13, 22));
                P(Gloss("#C7D2FE", "#4F46E5"), "#312E81", (22, 4), (14, 13), (22, 22));
                break;
            case "last":
                P(Gloss("#C7D2FE", "#4F46E5"), "#312E81", (13, 4), (21, 13), (13, 22));
                P(Gloss("#C7D2FE", "#4F46E5"), "#312E81", (4, 4), (12, 13), (4, 22));
                break;
            case "stamp":
                P(Gloss("#FDE047", "#EAB308"), "#854D0E",
                    (13, 2), (16, 9), (23, 9), (17.5, 14), (19.5, 22), (13, 17.5),
                    (6.5, 22), (8.5, 14), (3, 9), (10, 9));
                break;
            case "wheel":
                for (int i = 0; i < 8; i++)
                {
                    double a = i * Math.PI / 4;
                    var col = new[] { "#EF4444", "#F97316", "#EAB308", "#22C55E",
                        "#06B6D4", "#3B82F6", "#8B5CF6", "#EC4899" }[i];
                    ctx.DrawEllipse(Solid(col), new Pen(Brushes.White, 0.8),
                        new Point(13 + 7.5 * Math.Cos(a), 13 + 7.5 * Math.Sin(a)), 4.2, 4.2);
                }
                ctx.DrawEllipse(Brushes.White, null, new Point(13, 13), 3.5, 3.5);
                break;
        }
    }
}
