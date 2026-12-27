#!/usr/bin/env python3
"""Right-size the DEFAULT (non-UHD) raster resources (item 4).

Audit (2026-12-27): almost every UI icon is vector (Theme.xaml
geometries + ToolIconFactory); the only large rasters in
AnyInk.Resource.dll were the 2400px About logos, the 512px
icon.png and the pdf/project .ico files (256px frame = ~45% of
each file). The full-size originals now live in the lazy
AnyInk.Resource.Uhd.dll, loaded only on a UHD panel; the
default pack carries the same artwork right-sized for its
display size, so visuals are identical and default startup is
lighter:

  logo.png / logo-dark.png  2400x640 -> 780x208
      (About shows it 260 DIP wide; 780px is a 3x supersample,
       crisp past 200% Windows scaling + max UiScale)
  icon.png                  512x512  -> 256x256 (existing
      Resources/logo/icon-256.png, same artwork)
  pdf-v3.ico/project-v2.ico drop the 256px frame (frames up to
      128px stay byte-identical; Explorer extra-large icons on
      a non-UHD panel upscale the 128 frame, the UHD pack and
      the installer keep the full .ico)

creator.jpg (200x200, 7 KB) and AnyInk.ico (window icon,
needed at startup) stay full-size in the default pack.
Originals in Assets/ are never modified. Run from repo root:
  python3 tools/make_default_resources.py
"""
import pathlib
import shutil
import struct

from PIL import Image

ROOT = pathlib.Path(__file__).resolve().parent.parent
OUT = ROOT / "Assets" / "default"
OUT.mkdir(parents=True, exist_ok=True)


def resize_png(src: pathlib.Path, dst: pathlib.Path, width: int):
    im = Image.open(src).convert("RGBA")
    height = round(im.height * width / im.width)
    im.resize((width, height), Image.LANCZOS).save(dst, optimize=True)
    print(dst.relative_to(ROOT), f"{im.width}x{im.height}",
          "->", f"{width}x{height}", dst.stat().st_size)


def strip_ico_frame(src: pathlib.Path, dst: pathlib.Path,
                    max_px: int = 128):
    data = src.read_bytes()
    count = struct.unpack("<H", data[4:6])[0]
    keep = []
    for i in range(count):
        entry = data[6 + i * 16:22 + i * 16]
        w = entry[0] or 256
        size, off = struct.unpack("<II", entry[8:16])
        if w <= max_px:
            keep.append((entry, data[off:off + size]))
    out = bytearray(struct.pack("<HHH", 0, 1, len(keep)))
    offset = 6 + 16 * len(keep)
    blobs = bytearray()
    for entry, blob in keep:
        out += entry[:8] + struct.pack("<II", len(blob), offset)
        blobs += blob
        offset += len(blob)
    dst.write_bytes(bytes(out) + bytes(blobs))
    print(dst.relative_to(ROOT), f"{count} frames -> {len(keep)}",
          dst.stat().st_size)


resize_png(ROOT / "Assets/logo.png", OUT / "logo.png", 780)
resize_png(ROOT / "Assets/logo-dark.png", OUT / "logo-dark.png", 780)
shutil.copyfile(ROOT / "Resources/logo/icon-256.png", OUT / "icon.png")
print("Assets/default/icon.png 256x256", (OUT / "icon.png").stat().st_size)
strip_ico_frame(ROOT / "Assets/pdf-v3.ico", OUT / "pdf-v3.ico")
strip_ico_frame(ROOT / "Assets/project-v2.ico", OUT / "project-v2.ico")
