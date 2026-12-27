#!/usr/bin/env python3
"""Guard: PPTX/SubjectShapes/UHD-resources stay lazy.

Main-app code must reach those modules only through the string
contracts + reflection loaders. A direct type reference would
silently load the DLL at startup/first use of the referencing
type and defeat the weak-PC separation. Fail the build instead.
"""
import pathlib
import re
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
# Files allowed to name the lazy types (contracts/loaders/comments).
ALLOWED = {
    "Models/PptxContracts.cs",
    "Models/SubjectShapeContracts.cs",
    "Models/SubjectShapesLoader.cs",
    "Services/PptxDllLoader.cs",
    "Services/SubjectIconImage.cs",
    "Models/Stroke.cs",
    "Models/UhdResourceLogic.cs",
}
# Source that compiles into the lazy DLLs, never the main app.
EXCLUDE_DIRS = {"obj", "bin", "cross", "tools", "pptx", "shapes", "modules"}
FORBIDDEN = re.compile(
    r"\b(PptxService|PptxLogic|SubjectShapeCatalog|UhdResourcePack)\b")
# The UHD pack assembly name / pack URI may be named only by
# the selection logic and the lazy-load service; any other
# reference would load AnyInk.Resource.Uhd.dll on a non-UHD
# panel (or at startup) and defeat the separation.
UHD_ALLOWED = {
    "Models/UhdResourceLogic.cs",
    "Services/FoundationCacheServices.cs",
    # Plug-in host names every AnyInk assembly only to exclude
    # copies from plug-in discovery; a string never loads it.
    "Services/PluginModuleHost.cs",
}
UHD_FORBIDDEN = re.compile(r"AnyInk\.Resource\.Uhd")

bad = []
for path in ROOT.rglob("*.cs"):
    rel = path.relative_to(ROOT).as_posix()
    if any(part in EXCLUDE_DIRS or part.startswith("publish")
           for part in path.relative_to(ROOT).parts):
        continue
    if rel in ("Services/PptxService.cs", "Models/PptxLogic.cs"):
        continue  # lazy-DLL sources, excluded in AnyInk.csproj
    if rel in ALLOWED:
        continue
    if rel not in UHD_ALLOWED:
        for i, line in enumerate(path.read_text(encoding="utf-8",
                                                errors="ignore").splitlines(), 1):
            code = line.split("//")[0]
            if UHD_FORBIDDEN.search(code):
                bad.append(f"{rel}:{i}: {line.strip()}")
    for i, line in enumerate(path.read_text(encoding="utf-8",
                                            errors="ignore").splitlines(), 1):
        code = line.split("//")[0]
        if FORBIDDEN.search(code):
            bad.append(f"{rel}:{i}: {line.strip()}")

# XAML must never name the UHD pack: a pack URI in markup
# loads the assembly when the window is built, UHD or not.
for path in ROOT.rglob("*.xaml"):
    rel = path.relative_to(ROOT).as_posix()
    if any(part in EXCLUDE_DIRS or part.startswith("publish")
           for part in path.relative_to(ROOT).parts):
        continue
    if UHD_FORBIDDEN.search(path.read_text(encoding="utf-8",
                                            errors="ignore")):
        bad.append(f"{rel}: XAML references AnyInk.Resource.Uhd")

if bad:
    print("Lazy DLL guard FAILED - direct reference to lazy module type:")
    print("\n".join(bad))
    sys.exit(1)
print("Lazy DLL guard OK (PPTX/SubjectShapes/UHD reached only via contracts)")
