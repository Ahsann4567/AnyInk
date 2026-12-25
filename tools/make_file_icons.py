#!/usr/bin/env python3
"""File-type icons from the exact approved Emerald logo.

The emerald ribbon mark itself is never redrawn: the kit's
Resources/logo/icon-1024.png is used as-is, with one clean white
label pill (PDF / INK) added at the bottom so the file type reads
instantly, even at 16 px. No gradients, no swoosh, no AI feel.
Versioned output names bust Explorer's icon cache.
Run: python3 tools/make_file_icons.py
"""
from PIL import Image, ImageDraw, ImageFont
import glob, os

ROOT = os.path.join(os.path.dirname(__file__), "..")
BASE = os.path.join(ROOT, "Resources", "logo", "icon-1024.png")
ASSETS = os.path.join(ROOT, "Assets")
SIZES = [(16, 16), (24, 24), (32, 32), (48, 48), (64, 64),
         (128, 128), (256, 256)]
EMERALD = (6, 78, 59, 255)
MINT = (110, 231, 183, 255)
WHITE = (255, 255, 255, 255)
FONT_CANDIDATES = [
    "/usr/share/fonts/truetype/noto/NotoSans-Bold.ttf",
    "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
    "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf",
    r"C:\Windows\Fonts\arialbd.ttf",
    r"C:\Windows\Fonts\segoeuib.ttf",
]


def load_font(size):
    for path in FONT_CANDIDATES:
        if os.path.isfile(path):
            try:
                return ImageFont.truetype(path, size)
            except Exception:
                continue
    for pattern in ("/usr/share/fonts/**/*Sans*Bold*.ttf",
                    "/usr/share/fonts/**/*.ttf"):
        for path in sorted(glob.glob(pattern, recursive=True)):
            try:
                return ImageFont.truetype(path, size)
            except Exception:
                continue
    return ImageFont.load_default(size=size)


def make(label, out):
    img = Image.open(BASE).convert("RGBA")
    s = img.width
    d = ImageDraw.Draw(img, "RGBA")
    font = load_font(int(s * 0.21))
    bbox = d.textbbox((0, 0), label, font=font)
    tw, th = bbox[2] - bbox[0], bbox[3] - bbox[1]
    pad_x, pad_y = int(s * 0.09), int(s * 0.045)
    x1, y1 = s - int(s * 0.07), s - int(s * 0.07)
    x0, y0 = x1 - tw - pad_x * 2, y1 - th - pad_y * 2
    d.rounded_rectangle([x0, y0, x1, y1], radius=(y1 - y0) // 2,
                        fill=WHITE, outline=MINT, width=max(4, s // 128))
    d.text((x0 + pad_x - bbox[0], y0 + pad_y - bbox[1]), label,
           font=font, fill=EMERALD)
    img.save(os.path.join(ASSETS, out), sizes=SIZES)
    img.save(os.path.join(ASSETS, out.replace(".ico", ".png")))
    print(out, "written")


def main():
    os.makedirs(ASSETS, exist_ok=True)
    make("PDF", "pdf-v3.ico")
    make("INK", "project-v2.ico")


if __name__ == "__main__":
    main()
