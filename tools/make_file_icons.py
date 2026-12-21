#!/usr/bin/env python3
"""Generates Assets/pdf.ico + Assets/project.ico for AnyInk.

PDF icon: white page with folded corner on the app's indigo->teal
gradient, red ink swoosh, and a bold "PDF" ribbon — reads as PDF at
a glance and as AnyInk by style. Project icon: same page/gradient
with an "INK" ribbon. Run: python3 tools/make_file_icons.py
"""
from PIL import Image, ImageDraw, ImageFilter, ImageFont
import math, os

S = 1024
FONT_CANDIDATES = [
    "/usr/share/fonts/truetype/noto/NotoSans-Bold.ttf",
    "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
    r"C:\Windows\Fonts\arialbd.ttf",
    r"C:\Windows\Fonts\segoeuib.ttf",
]
FONT = next((f for f in FONT_CANDIDATES if os.path.exists(f)), None)
ROOT = os.path.join(os.path.dirname(__file__), "..", "Assets")
SIZES = [(16, 16), (24, 24), (32, 32), (48, 48), (64, 64),
         (128, 128), (256, 256)]


def lerp(a, b, t):
    return tuple(int(a[i] + (b[i] - a[i]) * t) for i in range(3))


def base():
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    bg = Image.new("RGBA", (S, S))
    bd = ImageDraw.Draw(bg)
    top, bottom = (79, 70, 229), (13, 148, 136)  # app indigo -> teal
    for y in range(S):
        bd.line([(0, y), (S, y)], fill=lerp(top, bottom, y / S) + (255,))
    mask = Image.new("L", (S, S), 0)
    ImageDraw.Draw(mask).rounded_rectangle(
        [8, 8, S - 8, S - 8], radius=210, fill=255)
    img.paste(bg, (0, 0), mask)
    d = ImageDraw.Draw(img, "RGBA")
    d.rounded_rectangle([10, 10, S - 10, S - 10], radius=208,
                        outline=(255, 255, 255, 70), width=5)
    return img


def page(img):
    d = ImageDraw.Draw(img, "RGBA")
    px0, py0, px1, py1 = 262, 120, 762, 904
    shadow = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    ImageDraw.Draw(shadow).rounded_rectangle(
        [px0 + 14, py0 + 30, px1 + 14, py1 + 30], radius=36,
        fill=(0, 0, 0, 130))
    img.alpha_composite(shadow.filter(ImageFilter.GaussianBlur(24)))
    pg = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    pd = ImageDraw.Draw(pg)
    for y in range(py0, py1):
        t = (y - py0) / (py1 - py0)
        pd.line([(px0, y), (px1, y)],
                fill=lerp((255, 255, 255), (226, 232, 240), t) + (255,))
    pmask = Image.new("L", (S, S), 0)
    ImageDraw.Draw(pmask).rounded_rectangle(
        [px0, py0, px1, py1], radius=36, fill=255)
    img.paste(pg, (0, 0), pmask)
    d = ImageDraw.Draw(img, "RGBA")
    d.rounded_rectangle([px0, py0, px1, py1], radius=36,
                        outline=(148, 163, 184, 170), width=4)
    fold = 110
    d.polygon([(px1 - fold, py0 + 4), (px1 - 4, py0 + fold),
               (px1 - fold, py0 + fold)], fill=(203, 213, 225, 255))
    d.line([(px1 - fold, py0 + 4), (px1 - fold, py0 + fold),
            (px1 - 4, py0 + fold)], fill=(148, 163, 184, 200), width=4)
    for i, w in enumerate([300, 360, 240]):
        y = py0 + 150 + i * 62
        d.rounded_rectangle([px0 + 56, y, px0 + 56 + w, y + 24],
                            radius=12, fill=(148, 163, 184, 120))
    return px0, py0, px1, py1


def swoosh(img, px0, py1, px1):
    d = ImageDraw.Draw(img, "RGBA")

    def bez(p0, p1, p2, p3, t):
        u = 1 - t
        return (u**3 * p0[0] + 3 * u * u * t * p1[0] +
                3 * u * t * t * p2[0] + t**3 * p3[0],
                u**3 * p0[1] + 3 * u * u * t * p1[1] +
                3 * u * t * t * p2[1] + t**3 * p3[1])

    pts = [bez((px0 + 56, py1 - 470), (px0 + 190, py1 - 600),
               (px0 + 300, py1 - 420), (px1 - 70, py1 - 540), t / 70)
           for t in range(71)]
    for i in range(len(pts) - 1):
        w = 26 * (0.55 + 0.45 * math.sin(math.pi * i / len(pts)))
        d.line([pts[i], pts[i + 1]], fill=(220, 38, 38, 255), width=int(w))
        d.ellipse([pts[i][0] - w / 2, pts[i][1] - w / 2,
                   pts[i][0] + w / 2, pts[i][1] + w / 2],
                  fill=(220, 38, 38, 255))


def ribbon(img, text, color):
    d = ImageDraw.Draw(img, "RGBA")
    font = ImageFont.truetype(FONT, 310) if FONT else ImageFont.load_default(size=310)
    bbox = d.textbbox((0, 0), text, font=font)
    tw, th = bbox[2] - bbox[0], bbox[3] - bbox[1]
    rx0, ry0 = (S - tw) // 2 - 56, S - 430
    rx1, ry1 = (S + tw) // 2 + 56, S - 430 + th + 84
    shadow = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    ImageDraw.Draw(shadow).rounded_rectangle(
        [rx0 + 8, ry0 + 16, rx1 + 8, ry1 + 16], radius=44,
        fill=(0, 0, 0, 120))
    img.alpha_composite(shadow.filter(ImageFilter.GaussianBlur(16)))
    d = ImageDraw.Draw(img, "RGBA")
    d.rounded_rectangle([rx0, ry0, rx1, ry1], radius=44, fill=color)
    d.rounded_rectangle([rx0, ry0, rx1, ry1], radius=44,
                        outline=(255, 255, 255, 90), width=4)
    d.text(((S - tw) / 2 - bbox[0], ry0 + 36 - bbox[1]), text,
           font=font, fill=(255, 255, 255, 255))


def make(text, color, out):
    img = base()
    px0, py0, px1, py1 = page(img)
    swoosh(img, px0, py1, px1)
    ribbon(img, text, color)
    img.save(os.path.join(ROOT, out), sizes=SIZES)
    print(out, "written")


os.makedirs(ROOT, exist_ok=True)
make("PDF", (220, 38, 38, 255), "pdf-v2.ico")
make("INK", (79, 70, 229, 255), "project.ico")
