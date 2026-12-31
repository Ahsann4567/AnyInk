#!/usr/bin/env python3
"""Static check: every {StaticResource Key} in a XAML file must resolve
to a key defined at application scope (modules/resource/Theme.xaml,
merged into App.xaml by the App shell; App.xaml itself counted too)
or in that same file. A key defined only in another window
(e.g. MainWindow) throws at runtime when that window opens — this
crashed Screen annotate mode in v0.3.1 (Divider was MainWindow-only).

Usage: python3 tools/check_xaml_resources.py [project-dir]
Exit 1 with a list of unresolvable references.
"""
import glob
import os
import re
import sys

root = sys.argv[1] if len(sys.argv) > 1 else os.path.dirname(
    os.path.dirname(os.path.abspath(__file__)))

files = sorted(glob.glob(os.path.join(root, "*.xaml")))
theme_path = os.path.join(root, "modules", "resource", "Theme.xaml")
if os.path.exists(theme_path):
    files.append(theme_path)
defined = {}
for path in files:
    text = open(path, encoding="utf-8").read()
    defined[path] = set(re.findall(r'x:Key="([^"]+)"', text))

app_keys = set()
for path, keys in defined.items():
    if os.path.basename(path) in ("App.xaml", "Theme.xaml"):
        app_keys |= keys

failures = []
# Forward reference inside the theme dictionary itself: a style above
# the brush it StaticResources resolves to
# DependencyProperty.UnsetValue at runtime and crashes layout
# (v1.0.7). Keys must be defined before first use in Theme.xaml.
# (Other files resolve against the finished App dictionary, so order
# there does not matter.)
app_path = next((p for p in files
                 if os.path.basename(p) == "Theme.xaml"), None)
if app_path:
    text = open(app_path, encoding="utf-8").read()
    first_def = {}
    for m in re.finditer(r'x:Key="([^"]+)"', text):
        first_def.setdefault(m.group(1), m.start())
    for m in re.finditer(r"\{StaticResource ([A-Za-z0-9_]+)\}", text):
        key = m.group(1)
        if key in first_def and first_def[key] > m.start():
            line = text[:m.start()].count("\n") + 1
            failures.append(f"Theme.xaml:{line}: forward StaticResource "
                            f"'{key}' (defined later in same dictionary)")

for path in files:
    text = open(path, encoding="utf-8").read()
    refs = set(re.findall(r"\{StaticResource ([A-Za-z0-9_]+)\}", text))
    # Keys from dictionaries this file merges (pack URI component path
    # maps to the same relative path in the repo, e.g. Icons3D.xaml).
    merged_keys = set()
    for src in re.findall(r'Source="pack://application:[^"]*?component/([^"]+)"', text):
        merged_path = os.path.join(root, src)
        if src.endswith(".xaml") and os.path.exists(merged_path):
            merged_keys |= set(re.findall(
                r'x:Key="([^"]+)"',
                open(merged_path, encoding="utf-8").read()))
    missing = refs - app_keys - defined[path] - merged_keys
    for key in sorted(missing):
        failures.append(f"{os.path.basename(path)}: StaticResource "
                        f"'{key}' not in App.xaml or this file")

if failures:
    print("XAML resource check FAILED:")
    for line in failures:
        print("  " + line)
    sys.exit(1)
print(f"XAML resource check OK ({len(files)} files, "
      f"{len(app_keys)} app-scope keys)")
