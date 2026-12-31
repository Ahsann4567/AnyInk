#!/usr/bin/env python3
"""Verify a single-file AnyInk trial exe really contains its native libs.

Post16Fix8/9 shipped at 72 MB instead of ~85 MB because the publish
command omitted -p:IncludeNativeLibrariesForSelfExtract=true: the
bundle had no wpfgfx/PenImc/pdfium/libSkiaSharp, so the app could
not open at all. Run this on every trial exe before handing it over:

    python3 tools/check_bundle.py <AnyInk-...exe>

Exit 0 = bundle complete, exit 1 = something required is missing.
"""
import struct
import sys

SIG = bytes([
    0x8b, 0x12, 0x02, 0xb9, 0x6a, 0x61, 0x20, 0x38, 0x72, 0x7b, 0x93,
    0x02, 0x14, 0xd7, 0xa0, 0x32, 0x13, 0xf5, 0xb9, 0xe6, 0xef, 0xae,
    0x33, 0x18, 0xee, 0x3b, 0x2d, 0xce, 0x24, 0xb3, 0x6a, 0xae,
])

REQUIRED = [
    # WPF native runtime: without these the window never opens.
    "wpfgfx_cor3.dll", "PenImc_cor3.dll", "PresentationNative_cor3.dll",
    "D3DCompiler_47_cor3.dll", "vcruntime140_cor3.dll",
    # PDF rendering.
    "pdfium.dll", "libSkiaSharp.dll", "libHarfBuzzSharp.dll",
    # Managed shell + core modules.
    "AnyInk.Shell.dll", "AnyInk.Core.dll", "AnyInk.Canvas.dll",
    "AnyInk.Controls.dll", "AnyInk.Touch.dll", "AnyInk.Geometry.dll",
    "AnyInk.Pptx.dll", "AnyInk.SubjectShapes.dll",
    "PresentationFramework.dll", "System.Private.CoreLib.dll",
]


def bundle_names(path):
    data = open(path, "rb").read()
    i = data.rfind(SIG)
    if i < 0:
        return None, len(data)
    off = struct.unpack_from("<q", data, i - 8)[0]
    p = off
    major, _minor, count = struct.unpack_from("<iii", data, p)
    p += 12

    def read7(p):
        v = s = 0
        while True:
            b = data[p]
            p += 1
            v |= (b & 0x7F) << s
            if not b & 0x80:
                return v, p
            s += 7

    ln, p = read7(p)
    p += ln  # bundle id
    if major >= 2:
        p += 40  # deps/runtimeconfig offsets + flags
    names = {}
    for _ in range(count):
        _offset, size = struct.unpack_from("<qq", data, p)
        p += 16
        if major >= 6:
            p += 8  # compressed size
        p += 1  # type
        ln, p = read7(p)
        names[data[p:p + ln].decode()] = size
        p += ln
    return names, len(data)


def main():
    if len(sys.argv) != 2:
        print("usage: check_bundle.py <exe>")
        return 2
    names, size = bundle_names(sys.argv[1])
    if names is None:
        print("FAIL: no .NET single-file bundle signature found")
        return 1
    missing = [n for n in REQUIRED if n not in names]
    print(f"bundle files={len(names)} exe bytes={size}")
    if missing:
        print("FAIL missing from bundle:", ", ".join(missing))
        print("Publish must use -p:PublishSingleFile=true "
              "-p:IncludeNativeLibrariesForSelfExtract=true "
              "-p:EnableCompressionInSingleFile=true")
        return 1
    print("OK bundle complete (native WPF + pdfium + Skia inside)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
