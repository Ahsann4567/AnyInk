#!/usr/bin/env python3
"""Static check: every {StaticResource Key} in a XAML file must resolve
to a key defined in App.xaml (application scope, visible to all
windows) or in that same file. A key defined only in another window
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
defined = {}
for path in files:
    text = open(path, encoding="utf-8").read()
    defined[path] = set(re.findall(r'x:Key="([^"]+)"', text))

app_keys = set()
for path, keys in defined.items():
    if os.path.basename(path) == "App.xaml":
        app_keys = keys

failures = []
# Forward reference inside App.xaml itself: a style above the brush it
# StaticResources resolves to DependencyProperty.UnsetValue at runtime
# and crashes layout (v1.0.7). Keys must be defined before first use
# in App.xaml. (Other files resolve against the finished App dictionary,
# so order there does not matter.)
app_path = next((p for p in files if os.path.basename(p) == "App.xaml"), None)
if app_path:
    text = open(app_path, encoding="utf-8").read()
    first_def = {}
    for m in re.finditer(r'x:Key="([^"]+)"', text):
        first_def.setdefault(m.group(1), m.start())
    for m in re.finditer(r"\{StaticResource ([A-Za-z0-9_]+)\}", text):
        key = m.group(1)
        if key in first_def and first_def[key] > m.start():
            line = text[:m.start()].count("\n") + 1
            failures.append(f"App.xaml:{line}: forward StaticResource "
                            f"'{key}' (defined later in same dictionary)")

for path in files:
    text = open(path, encoding="utf-8").read()
    refs = set(re.findall(r"\{StaticResource ([A-Za-z0-9_]+)\}", text))
    missing = refs - app_keys - defined[path]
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
