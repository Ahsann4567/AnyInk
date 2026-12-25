#!/usr/bin/env python3
"""Install the exact user-chosen Emerald logo kit (separate process).

Usage: python3 tools/logo/install_emerald_logo.py <AnyInk_Emerald_Logo_Kit.zip>
No recreation: SVG/PNG/ICO bytes are copied verbatim from the kit.
Only derived file is logo-dark.png = exact lockup composited on a
white plate so the dark "Any" wordmark stays readable in Dark mode.
"""
import hashlib, io, os, sys, zipfile
from PIL import Image, ImageDraw

ROOT = os.path.join(os.path.dirname(__file__), "..", "..")
MAP = {  # kit name -> destinations (relative to repo root)
    "windows/anyink.ico": ["Assets/AnyInk.ico", "Resources/logo/AnyInk.ico"],
    "anyink-emerald-512.png": ["Assets/icon.png", "Resources/logo/icon.png",
                               "cross/AnyInk.Cross/Assets/icon.png"],
    "anyink-emerald-icon.svg": ["Assets/icon.svg", "Resources/logo/icon.svg"],
    "anyink-emerald-icon-flat.svg": ["Resources/logo/icon-flat.svg"],
    "anyink-emerald-mono-dark.svg": ["Resources/logo/mono-dark.svg"],
    "anyink-emerald-mono-white.svg": ["Resources/logo/mono-white.svg"],
    "anyink-emerald-lockup-horizontal.svg": ["Assets/logo.svg", "Resources/logo/logo.svg"],
    "anyink-emerald-lockup-2400x640.png": ["Assets/logo.png", "Resources/logo/logo.png",
                                           "cross/AnyInk.Cross/Assets/logo.png"],
    "anyink-emerald-2048.png": ["Resources/logo/icon-2048.png"],
    "anyink-emerald-1024.png": ["Resources/logo/icon-1024.png"],
    "anyink-emerald-256.png": ["Resources/logo/icon-256.png"],
    "anyink-emerald-128.png": ["Resources/logo/icon-128.png"],
    "anyink-emerald-64.png": ["Resources/logo/icon-64.png"],
    "anyink-emerald-48.png": ["Resources/logo/icon-48.png"],
    "anyink-emerald-32.png": ["Resources/logo/icon-32.png"],
    "anyink-emerald-16.png": ["Resources/logo/icon-16.png"],
    "AnyInk_Emerald_Logo_Spec_Sheet.pdf": ["Resources/logo/spec-sheet.pdf"],
}

def main():
    if len(sys.argv) != 2:
        raise SystemExit(__doc__)
    z = zipfile.ZipFile(sys.argv[1])
    names = set(z.namelist())
    missing = [n for n in MAP if n not in names]
    if missing:
        raise SystemExit(f"kit missing: {missing}")
    for name, dests in MAP.items():
        data = z.read(name)
        if name.endswith(".png"):
            im = Image.open(io.BytesIO(data)); im.verify()
        if name.endswith(".svg") and b"#064E3B" not in data and "mono" not in name:
            raise SystemExit(f"{name}: emerald #064E3B not found")
        if name.endswith(".ico") and data[:4] != b"\x00\x00\x01\x00":
            raise SystemExit(f"{name}: not an ICO")
        for dest in dests:
            path = os.path.join(ROOT, dest)
            os.makedirs(os.path.dirname(path), exist_ok=True)
            open(path, "wb").write(data)
        print(name, len(data), hashlib.sha256(data).hexdigest()[:12], "->", ", ".join(dests))
    # Dark-mode plate: exact lockup, white rounded plate behind it.
    lockup = Image.open(io.BytesIO(z.read("anyink-emerald-lockup-2400x640.png"))).convert("RGBA")
    plate = Image.new("RGBA", lockup.size, (0, 0, 0, 0))
    ImageDraw.Draw(plate).rounded_rectangle(
        [0, 0, lockup.width - 1, lockup.height - 1],
        radius=lockup.height // 6, fill=(255, 255, 255, 255))
    plate.alpha_composite(lockup)
    for dest in ("Assets/logo-dark.png", "Resources/logo/logo-dark.png"):
        plate.save(os.path.join(ROOT, dest))
    print("logo-dark.png (exact lockup on white plate) written")

if __name__ == "__main__":
    main()
