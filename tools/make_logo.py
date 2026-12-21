#!/usr/bin/env python3
"""AnyInk logo assets: shape-only app icon + full identity logo.

Concept (user-approved board image): rounded board rectangle, an "A"
ink stroke across it, diagonal pen breaking the top-right edge.
Navy #142B4A / blue #1D5FD6 / cyan #0284C7 (darkened for
contrast on the white plate: cyan was ~1.9:1, now ~4:1), flat vector.
Software surfaces use ONLY the shape (icon); identity surfaces
(About, start screen, README) use the full AnyInk logo.
The icon and the full logo sit on a WHITE/light plate with a navy
board outline, so the symbol stays clearly visible on dark taskbars,
dark start/About panels and light surfaces alike (a navy plate with
a white board outline vanished into dark backgrounds).
Run: python3 tools/make_logo.py
"""
import glob, math, os
from PIL import Image, ImageDraw, ImageFont

NAVY = (20, 43, 74); BLUE = (29, 95, 214); CYAN = (2, 132, 199); WHITE = (255, 255, 255)
INK_DARK_BG = (127, 179, 255)  # "Ink" on navy: readable, not washed
PLATE = (219, 234, 254); PLATE_EDGE = (20, 43, 74)  # light-blue plate, navy edge: visible on white title bar AND dark taskbar
ROOT = os.path.join(os.path.dirname(__file__), "..")
ASSETS = os.path.join(ROOT, "Assets"); os.makedirs(ASSETS, exist_ok=True)

# Symbol geometry in a 512 box (shared by SVG + PNG).
BOARD = (58, 148, 372, 364)          # x0,y0,x1,y1 rounded board
BOARD_R, BOARD_W = 34, 27
# A-stroke: cubic segments (p0,p1,p2,p3)
A_SEGS = [((112, 322), (150, 238), (178, 196), (208, 196)),
          ((208, 196), (236, 196), (252, 262), (292, 322))]
A_W = 25
# Ink cross-stroke sweeping to the pen tip
CROSS = ((128, 292), (190, 262), (252, 292), (318, 306)); CROSS_W = 17
# Pen: tip at PEN_TIP, axis angle, body length/width
PEN_TIP = (318, 306); PEN_ANG = math.radians(-52); PEN_LEN, PEN_W = 205, 46

def bez(p, t):
    u = 1 - t
    return tuple(u**3*p[0][i] + 3*u*u*t*p[1][i] + 3*u*t*t*p[2][i] + t**3*p[3][i] for i in (0, 1))

def pen_points(scale=1.0, ox=0.0, oy=0.0, bold=1.0):
    """Pen outline: pointed tip, straight body, rounded cyan end cap."""
    ux, uy = math.cos(PEN_ANG), math.sin(PEN_ANG)      # along pen, tip->end
    vx, vy = -uy, ux                                    # perpendicular
    tx, ty = PEN_TIP
    def pt(a, b): return ((tx + a*ux + b*vx)*scale + ox, (ty + a*uy + b*vy)*scale + oy)
    hw = PEN_W/2*bold
    body = [pt(34, -hw), pt(PEN_LEN-26, -hw), pt(PEN_LEN-26, hw), pt(34, hw)]
    tip = [pt(0, 0), pt(40, -hw+3), pt(40, hw-3)]
    cap_c = pt(PEN_LEN-26, 0)
    return body, tip, cap_c, hw*scale

def draw_symbol(d, scale, ox, oy, board_colour, a_colour=BLUE, cross_colour=CYAN, bold=1.0):
    s = lambda v: v*scale
    d.rounded_rectangle([BOARD[0]*scale+ox, BOARD[1]*scale+oy, BOARD[2]*scale+ox, BOARD[3]*scale+oy],
                        radius=s(BOARD_R), outline=board_colour+(255,), width=max(1, round(s(BOARD_W*bold))))
    for seg, col, w in [(A_SEGS[0], a_colour, A_W*bold), (A_SEGS[1], a_colour, A_W*bold), (CROSS, cross_colour, CROSS_W*bold)]:
        pts = [(x*scale+ox, y*scale+oy) for x, y in (bez(seg, t/60) for t in range(61))]
        d.line(pts, fill=col+(255,), width=max(1, round(s(w))), joint="curve")
        for x, y in pts[::3]:
            r = s(w)/2; d.ellipse([x-r, y-r, x+r, y+r], fill=col+(255,))
        for x, y in (pts[0], pts[-1]):
            r = s(w)/2; d.ellipse([x-r, y-r, x+r, y+r], fill=col+(255,))
    body, tip, cap_c, hw = pen_points(scale, ox, oy, bold)
    d.polygon(tip, fill=BLUE+(255,))
    d.polygon(body, fill=BLUE+(255,))
    d.ellipse([cap_c[0]-hw, cap_c[1]-hw, cap_c[0]+hw, cap_c[1]+hw], fill=CYAN+(255,))
    # white nib slit
    ux, uy = math.cos(PEN_ANG), math.sin(PEN_ANG)
    p0 = ((PEN_TIP[0]+14*ux)*scale+ox, (PEN_TIP[1]+14*uy)*scale+oy)
    p1 = ((PEN_TIP[0]+58*ux)*scale+ox, (PEN_TIP[1]+58*uy)*scale+oy)
    d.line([p0, p1], fill=WHITE+(255,), width=max(1, round(s(7))))

def icon_image(size=1024):
    SS = 4; S = size*SS
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0)); d = ImageDraw.Draw(img)
    # White/light plate (visible on dark AND light), navy board.
    d.rounded_rectangle([0, 0, S-1, S-1], radius=S*0.20, fill=PLATE+(255,),
                        outline=PLATE_EDGE+(255,), width=max(4, S//42))
    # Title-bar/taskbar icon is shown at 16-32px: symbol must fill the
    # frame with bold strokes or it reads as a tiny invisible smudge.
    draw_symbol(d, S/512*1.12, -S*0.055, -S*0.01, NAVY, bold=1.55)
    return img.resize((size, size), Image.LANCZOS)

def font(px):
    """Bold sans at the requested size on every CI OS.

    The old version only knew the Linux DejaVu path and silently fell
    back to Pillow's tiny bitmap default on the Windows runner, so the
    released logo plate had the symbol but an effectively invisible
    wordmark. Never fall back silently: a logo without its name must
    fail the build, not ship.
    """
    candidates = [
        r"C:\Windows\Fonts\arialbd.ttf", r"C:\Windows\Fonts\segoeuib.ttf",
        "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
        "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf",
        "/usr/share/fonts/truetype/noto/NotoSans-Bold.ttf",
        "/System/Library/Fonts/Supplemental/Arial Bold.ttf",
    ]
    for pattern in (r"C:\Windows\Fonts\*bd.ttf", "/usr/share/fonts/**/*Bold*.ttf",
                    "/usr/share/fonts/**/*-Bold.ttf"):
        candidates += sorted(glob.glob(pattern, recursive=True))
    for path in candidates:
        try:
            f = ImageFont.truetype(path, px)
        except Exception:
            continue
        # Prove it really scales: wordmark must be wide at this size.
        if f.getlength("AnyInk") > px * 2.5:
            return f
    raise SystemExit("make_logo: no bold sans font found; refusing to "
                     "generate a logo with a missing wordmark")

def logo_image(w=1800, dark=False):
    SS = 2; W, H = w*SS, int(w*0.34)*SS
    img = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    # White plate behind the full logo (start screen / About are dark
    # panels: the navy wordmark needs the plate to be seen at all).
    # Rounded corners stay transparent so it reads as a plate, and
    # the pale edge keeps it defined on white pages (README) too.
    if dark:
        d.rectangle([0, 0, W-1, H-1], fill=NAVY+(255,))
    else:
        d.rounded_rectangle([0, 0, W-1, H-1], radius=H*0.16,
                            fill=PLATE+(255,), outline=PLATE_EDGE+(255,),
                            width=max(2, H//90))
    sym = H*0.92
    draw_symbol(d, sym/512, H*0.02, (H-sym)/2, WHITE if dark else NAVY)
    f = font(int(H*0.42)); x = sym + H*0.10; y = H/2
    any_c = WHITE if dark else NAVY
    d.text((x, y), "Any", font=f, fill=any_c+(255,), anchor="lm")
    x += d.textlength("Any", font=f)
    d.text((x, y), "Ink", font=f, fill=(INK_DARK_BG if dark else BLUE)+(255,), anchor="lm")
    # Guard: wordmark region must contain plenty of navy/blue pixels.
    region = img.crop((int(sym + H*0.05), int(H*0.15), W, int(H*0.85))).convert("RGB")
    plate = NAVY if dark else PLATE
    ink = sum(1 for px in region.resize((400, 140)).getdata()
              if sum(abs(a-b) for a, b in zip(px, plate)) > 120)
    if ink < 1500:
        raise SystemExit(f"make_logo: wordmark missing/weak ({ink} ink px); not shipping")
    return img.resize((w, int(w*0.34)), Image.LANCZOS)

def svg_symbol(board, scale=1.0, ox=0.0, oy=0.0):
    def P(x, y): return f"{x*scale+ox:.1f} {y*scale+oy:.1f}"
    a = " ".join(f"M{P(*A_SEGS[0][0])} C{P(*A_SEGS[0][1])} {P(*A_SEGS[0][2])} {P(*A_SEGS[0][3])} "
                 f"C{P(*A_SEGS[1][1])} {P(*A_SEGS[1][2])} {P(*A_SEGS[1][3])}" for _ in [0])
    cross = f"M{P(*CROSS[0])} C{P(*CROSS[1])} {P(*CROSS[2])} {P(*CROSS[3])}"
    body, tip, cap, hw = pen_points(scale, ox, oy)
    poly = lambda pts: " ".join(f"{x:.1f},{y:.1f}" for x, y in pts)
    ux, uy = math.cos(PEN_ANG), math.sin(PEN_ANG)
    slit = ((PEN_TIP[0]+14*ux)*scale+ox, (PEN_TIP[1]+14*uy)*scale+oy,
            (PEN_TIP[0]+58*ux)*scale+ox, (PEN_TIP[1]+58*uy)*scale+oy)
    return f'''<rect x="{BOARD[0]*scale+ox:.1f}" y="{BOARD[1]*scale+oy:.1f}" width="{(BOARD[2]-BOARD[0])*scale:.1f}" height="{(BOARD[3]-BOARD[1])*scale:.1f}" rx="{BOARD_R*scale:.1f}" fill="none" stroke="{board}" stroke-width="{BOARD_W*scale:.1f}"/>
<path d="{a}" fill="none" stroke="#1D5FD6" stroke-width="{A_W*scale:.1f}" stroke-linecap="round"/>
<path d="{cross}" fill="none" stroke="#0284C7" stroke-width="{CROSS_W*scale:.1f}" stroke-linecap="round"/>
<polygon points="{poly(tip)}" fill="#1D5FD6"/><polygon points="{poly(body)}" fill="#1D5FD6"/>
<circle cx="{cap[0]:.1f}" cy="{cap[1]:.1f}" r="{hw:.1f}" fill="#0284C7"/>
<line x1="{slit[0]:.1f}" y1="{slit[1]:.1f}" x2="{slit[2]:.1f}" y2="{slit[3]:.1f}" stroke="#FFFFFF" stroke-width="{7*scale:.1f}" stroke-linecap="round"/>'''

icon_svg = f'''<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 512 512">
<rect width="512" height="512" rx="102" fill="#DBEAFE" stroke="#142B4A" stroke-width="12"/>
{svg_symbol("#142B4A", 1.12, -28, -5)}
</svg>'''
logo_svg = f'''<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1500 512">
<rect width="1500" height="512" rx="82" fill="#FFFFFF" stroke="#648CBE" stroke-width="6"/>
{svg_symbol("#142B4A")}
<text x="545" y="330" font-family="Poppins,Inter,Montserrat,'DejaVu Sans',sans-serif" font-size="215" font-weight="700" letter-spacing="-4"><tspan fill="#142B4A">Any</tspan><tspan fill="#1D5FD6">Ink</tspan></text>
</svg>'''
logo_dark_svg = f'''<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1500 512">
<rect width="1500" height="512" fill="#142B4A"/>
{svg_symbol("#FFFFFF")}
<text x="545" y="330" font-family="Poppins,Inter,Montserrat,'DejaVu Sans',sans-serif" font-size="215" font-weight="700" letter-spacing="-4"><tspan fill="#FFFFFF">Any</tspan><tspan fill="#7FB3FF">Ink</tspan></text>
</svg>'''

def main():
    icon = icon_image(1024)
    icon.resize((512, 512), Image.LANCZOS).save(os.path.join(ASSETS, "icon.png"))
    icon.save(os.path.join(ASSETS, "AnyInk.ico"),
              sizes=[(16,16),(24,24),(32,32),(48,48),(64,64),(128,128),(256,256)])
    logo_image().save(os.path.join(ASSETS, "logo.png"))
    logo_image(dark=True).save(os.path.join(ASSETS, "logo-dark.png"))
    for name, svg in (("icon.svg", icon_svg), ("logo.svg", logo_svg), ("logo-dark.svg", logo_dark_svg)):
        open(os.path.join(ASSETS, name), "w").write(svg + "\n")
    cross = os.path.join(ROOT, "cross", "AnyInk.Cross", "Assets"); os.makedirs(cross, exist_ok=True)
    icon.resize((512, 512), Image.LANCZOS).save(os.path.join(cross, "icon.png"))
    logo_image().save(os.path.join(cross, "logo.png"))
    print("logo assets written")


if __name__ == "__main__":
    main()
