# AnyInk v1.0.15

v1.0.14-এর পরের সব change, point by point. Board test এখনো বাকি, এই release board-proven বলে দাবি করা হচ্ছে না।

1. Subject-wise shapes: Shapes panel-এ CLASS TYPE (General/Science/Medical/Engineering/ICT/Chemistry/Biology/Math/Physics), General আগের মতোই, subject pack আলাদা lazy DLL, real 3D icon (Microsoft Fluent Emoji, MIT), move/resize/rotate/flip/copy/colour/undo/.ink/export সব pipeline-এ।
2. Polygon: tap করে corner বসিয়ে close, vertex drag edit। Fill bucket: closed shape-এর ভেতরে tap করলে শুধু ওই portion রঙ হয়, overlapping shape-এর আলাদা অংশ আলাদা রঙ, axis/diagonal দিয়ে ভাগ হওয়া sub-region আলাদা fill।
3. Shape free transform: corner/edge drag-এ হাতে distort/skew, fill থাকে, undo আগের shape ফেরায়।
4. Benzene fixed shape: মাঝখানে ঠিক centre-এ circle default, toggle-এ alternating double bonds।
5. Stroke/Fill selected shape: Stroke off করলে ওই shape-এর border সত্যিই যায় (bucket fill হলেও), Fill off করলে fill যায়, অন্য portion অক্ষত।
6. Annotation copy: double tap-এ Copy/Duplicate/Delete, normally hidden; Selection tool-এ select করলেই option আসে; Copy slot Paste হয়ে যায়; text copy plain text clipboard-এ; copied annotation-এর colour front colour দিয়ে বদলায়।
7. Front পাঁচ colour click মানেই Pen tool সেই colour-এ সঙ্গে সঙ্গে; shape colour Shape tool থেকে, text colour Pen tool থেকে।
8. Palm eraser: দুই আঙুলের eraser বাদ; palm cluster (3+ contact) আর proven বড় touch-এ erase, scribble discard, resting palm erase করে না, lift-এর সঙ্গে সঙ্গে পরের আঙুল লেখে। Multitouch Settings on/off: off-তে single-owner, on-তে সর্বোচ্চ দুই writer, তৃতীয় আঙুল ignored, বড় touch palm-erase।
9. Windows gesture: disturbing gesture সব off while active, restore exact; 3/4-finger swipe-এ snap-back, Settings-এ permanent block toggle ও Windows Touch settings button।
10. Toolbar hang fix: toolbar tap সবসময় জেতে, annotation toolbar-এর পেছনে/উপরে ওঠে না, ink toolbar glass-এর উপর দেখা যায় না।
11. Undo শেষ action-ই ফেরায়, ink selection-এ white distortion box নেই।
12. Screen Free Screenshot: area drag করে সরাসরি copy, New Slide বা This Slide-এ free scale বসানো, Ctrl+V image paste।
13. Diagnostics: About/Settings-এ Summary/Diagnostics log/Error log তিন button আর AppData folder সরাসরি খোলার button।
14. Fast open/close: changed-only close save, deferred startup, instant close, colour select-এ Pen instant।
15. Board fix: Pen default blue (সাদা page-এ invisible নয়), palm cluster, close dialog বড় in-app, 4K bitmap/supersample budget, autosave frequency কম, fullscreen bounds clamp, reverse swipe cache।
16. Separate DLL architecture: Core/Touch/Geometry/Screen/Dock/Canvas/Controls/MainUi/ScreenUi/WindowsInput/Platform/Resource/UHD resource আলাদা DLL, exe শুধু shell; PPTX/SubjectShapes lazy।
17. One optimized path: low/high-end আলাদা mode নেই, সব PC-তে একই quality/budget/timing, RAM/GPU/panel শুধু diagnostics log।
18. Wet ink segment rendering: highlighter segment ধরে আঁকে, পুরো canvas redraw হয় না, লেখার সময় ভারী UI কাজ পিছিয়ে যায়।
19. Foundation interface layer: 32টা service interface, module interface দিয়ে কথা বলে; plug-in module যোগ/বাদ core না ছুঁয়ে, বাইরের DLL consent ছাড়া load-ই হয় না।
20. Cache timer cleanup ও UHD resource: slide/thumbnail/PPTX cache budget ও timer পরিষ্কার, current page কখনো evict নয়; UHD resource শুধু 4K panel-এ load।
21. Memory/CPU log ও out-of-memory সামলানো: pressure-এ cache shed, ink/autosave/current page কখনো ফেলে না।
22. D3D ink surface: আলাদা ink layer, fail করলে WPF path-এ fallback, Settings toggle, default off।
23. Raw HID palm: board type Auto-তে শুধু log (board প্রমাণ ছাড়া erasing চালায় না), explicit IR/Capacitive setting-এ width threshold-এ palm eraser, cluster fallback সবসময় আছে।
24. Overall audit fix: plugin consent/security, settings save-এ disabled list রক্ষা, D3D fallback/MSAA budget, raw HID parser bounds, eraser/export gating, weak-board safety budget, memory warning, cache cleanup scope।

Windows 32-bit ও 64-bit, এক combined installer, installed multi-file layout। Portable single-file-ও আছে। Android নেই।
