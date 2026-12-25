namespace AhsAnnotate.Models;

/// <summary>Protractor overlay rules: one overlay, one input owner,
/// rotate handle above the arc. Pure logic, headless-tested.</summary>
public static class ProtractorModule
{
    public const double RadiusDip = 150;
    public const double HubHitDip = 30;
    public const double RotateHandleOffsetDip = 178;
    public const double RotateHitDip = 30;
    public static double NormalizeAngle(double deg)
    { double a=deg%360; return a<0?a+360:a; }
    public static (double X,double Y) RotateHandle(double cx,double cy,double angleDeg)
    { double r=(angleDeg-90)*Math.PI/180; return (cx+Math.Cos(r)*RotateHandleOffsetDip, cy+Math.Sin(r)*RotateHandleOffsetDip); }
    public static double AngleFromHandle(double cx,double cy,double x,double y)
        => NormalizeAngle(Math.Atan2(y-cy,x-cx)*180/Math.PI+90);
    public static bool NearHub(double cx,double cy,double x,double y)
        => Math.Pow(x-cx,2)+Math.Pow(y-cy,2)<=HubHitDip*HubHitDip;
    public static bool NearRotateHandle(double cx,double cy,double angleDeg,double x,double y)
    { var h=RotateHandle(cx,cy,angleDeg); return Math.Pow(x-h.X,2)+Math.Pow(y-h.Y,2)<=RotateHitDip*RotateHitDip; }
    /// <summary>Duplicate flavours must not both feed one overlay drag:
    /// touch adoption clears stylus ownership (kapa-kapi fix).</summary>
    public static bool TouchAdoptionClearsStylus(bool overlayDrag) => overlayDrag;
}
