# AnyInk v1.0.12

v1.0.11-এর পরের সব change, point by point:

1. Pen/geometry trap fix: compass/divider বের করে রাখলে pen আটকে যেত, এখন Pen/Highlighter/main tool select করলেই modal geometry dismiss হয়।
2. Diagnostics complete: সব tool, geometry, compass/divider, stamp, slider, page change, PPTX conversion ms, screen artefact (click dot, drag line, capture owner) log হয় diagnostics-summary.txt-তে।
3. Settings panel: Thumb eraser (default off), Palm erase, Clock, Intelligent shapes, Toolbar flipped, Prefetch, Ink polish, Diagnostics toggles। Thumb eraser শুধু Settings-এ, eraser panel-এ নয়।
4. Geometry visible: compass/divider/set square/drafter select করলেই centre-এ visible, finger/stylus direct drag, divider lock।
5. Divider hang fix: capture release, keyboard Esc লাগে না।
6. Compass/divider single-owner: duplicate touch/mouse flavour-এ intelligent writing alongside হয় না, compass sweep resize হয়।
7. Shape live preview সব flavour-এ: touch/stylus/mouse/raw সব পথে live preview, weak PC-তেও।
8. Sticky compass/divider: ব্যবহারের পর selected-ই থাকে, auto Intelligent হয় না, নিজে unselect বা অন্য tool নিলে ছাড়ে।
9. Modular safe coding: প্রতি tool আলাদা module/logic, PageCanvas monolith ভাঙা, artefact diagnostics। এখনো shared core/toolbar sync/ScreenAnnotate internals পুরো আলাদা নয়।
10. Thumbnail multi-select: checked page Colour, Duplicate, Export, All/Clear, Delete exact checked page-ই, PDF original colour বদলায় না, শুধু added blank page।
11. Fullscreen smooth: black/split/stick কমাতে atomic transition, একটাই bounds commit, page position/zoom বদলায় না।
12. Bubble/flip side: flip অনুযায়ী bubble side, flip bar arrow-height, collapse icon Screen bubble icon-ই, six dots gone, icon-only।
13. Screen annotate: button main toolbar-এর glossy 3D style, title/top bar fixed সরে না।
14. Shape thickness real-time: slider টানার সময়ই live মোটা-চিকন, pen/highlighter/brightness-ও live, preset 1/2/3 default 2 সব tool-এ।
15. Table: drag area ছাড়লেই exact জায়গায় table, popup নেই, corner glossy 3D plus/minus, row/column equal alignment, Pointer line slide, Pen table-এর ওপর লেখে।
16. Installed layout: multi-file, AnyInk.exe ছোট, DLL/Resources আলাদা, এক combined installer, portable single-file optional। Zip trial আর দেওয়া হয় না।
17. Shapes panel: Table click করলেই panel বন্ধ, redundant table option gone, Paste button Shapes-এর ভেতরে।
18. Selection bar: shape double-tap করলেই আসে, আঁকলেই আসে না; pen ink/stamp-এ bar নেই; Done tick gone; icon filled glossy 3D + shadow।
19. Copy/Paste: Copy click করলে ওই জায়গা replace হয়ে Paste icon, extra popup নেই; অন্য slide-এ Shapes Paste।
20. Flip চারদিকে: left/right/up/down গা ঘেঁষে mirrored shape exact alignment, symbol direction action direction-এর সঙ্গে মিলে, সব shape/compass/divider/table-এ কাজ করে।
21. Toolbar icon logic: selected subtype-এর exact picker icon full-size, pen শুধু মাথার point zoom crop, eraser চার mode আলাদা, laser/lasso/rectangle আলাদা।
22. Startup crash fix: picker icon replace-এ পুরনো visual disconnect আগে, app খোলার আগেই crash বন্ধ।
23. Eraser panel ঠিক চার mode: Partial, Whole stroke, Clear all, Clear whole annotation।

Zoom +/- আগের flat icon-ই থাকল, table corner glossy 3D plus/minus থাকল।
Windows 32-bit ও 64-bit, এক combined installer। Android নেই।
