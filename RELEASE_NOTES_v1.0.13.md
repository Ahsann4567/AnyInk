# AnyInk v1.0.13

v1.0.12-এর পরের সব change, point by point:

1. Compass/divider trap fix: একবার নিলে আর deselect বা অন্য tab-এ যাওয়া যেত না, এখন toolbar, tab, page, অন্য tool, একই icon আবার tap, Esc, right-click, সব পথেই deselect হয়, click আটকায় না।
2. Capture watchdog: stale mouse/touch/stylus capture আটকে থাকলে force-release হয়, window deactivate হলেও escape হয়।
3. Geometry hardening: centre page-এর বাইরে stale থাকলে re-centre হয়, radius page diagonal-এর বেশি commit হয় না, plain tap-এ giant arc বসে না, real drag লাগে।
4. Geometry drag সব flavour-এ: touch/stylus/mouse/raw সব পথে feed পায়, duplicate press swallow হয়, শুধু owner lift-ই finish করে।
5. Selection tool fix, দুর্বল PC: lasso/rectangle drag সব flavour থেকে feed পায়, lift endpoint যোগ হয়, lasso outline ছুঁলেই ink/shape/table select হয়। Double-tap bar শুধু shape-এ, pen ink/stamp-এ নয়।
6. Lag fix, LogInput: input log formatting আর file লেখা background-এ, hand কখনো block হয় না, backlogged হলে drop হয়।
7. Lag fix, toolbar button: ছয়টা main tool button ClickMode Press, tap-এর সঙ্গে সঙ্গে select, double toggle হয় না।
8. Lag fix, gesture config: SetGestureConfig app শুরুতেই apply হয়, শুধু fullscreen toggle-এ নয়।
9. Lag fix, supersample: inertia আর wheel scroll-এর সময় ink polish upgrade block থাকে, hitch কমে।
10. Capture hygiene: SetGeoTool, CancelCompass আর tab change-এ সবসময় mouse/touch/stylus capture release হয়।
11. Stale geo owner: stylus, touch, mouse, তিন flavour-এই stale owner clear হয়, duplicate flavour tick দুইবার বসে না।
12. CaptureMouse order: geometry check-এর পরেই capture হয়, duplicate modal press capture ধরে না।
13. Geometry repaint: দুর্বল/Tier 0 PC-তে frame-এ একবার coalesce হয়, live preview frame rate-এ চলে, radius exact থাকে। Strong PC আগের মতোই।
14. Tier 0 popup shadow: Shapes/geometry popup-এর DropShadowEffect বন্ধ থাকে, diagnostics-এ count থাকে।
15. Diagnostics: GeometryDeselected reason, CaptureWatchdogReleased, GeometryRadiusRejected, SelectFinished selected, InputLogDropped, GestureConfigEarlyApplied, SupersampleBlockedInertiaWheel, GeometryCaptureReleased, StaleGeoOwnerCleared, PopupShadowStripped, সব artefact log হয়।

Windows 32-bit ও 64-bit, এক combined installer, installed multi-file layout। Portable single-file-ও আছে। Android নেই।
