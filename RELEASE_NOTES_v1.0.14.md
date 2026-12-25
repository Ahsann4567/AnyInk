# AnyInk v1.0.14

v1.0.13-এর পরের সব change, point by point:

1. X-Y Axis: drag box-এ X/Y axis, arrowhead, tick, origin cross, X/Y/O label, sticky, move/resize/colour/thickness, flip/copy/delete, export ও .ink-এ থাকে।
2. Math Grid page: thumbnail panel থেকে grid page যোগ হয়, Axes On/Off toggle, grid ink নয় তাই eraser-এ মোছে না, PDF/PNG export-এ grid আসে।
3. Shape Fill: Stroke ও Fill-এর পাশে checkbox, tick মানেই সেই colour target ও on, untick মানেই নেই, আলাদা No fill নেই, দুটোই off হতে পারে না। Fill on থাকলেও line/arrow invisible হয় না।
4. PPTX আলাদা lazy DLL: AnyInk.Pptx.dll শুধু প্রথম .pptx খুললেই load হয়, startup/PDF/image/.ink-এ load হয় না, version mismatch guard ও diagnostics আছে।
5. Slide change instant: background prefetch delay 0 ms, দুই দিকের neighbour preview cache, weak PC-তেও cache থেকে swap, diagnostics-এ ms ও cache source থাকে।
6. Start screen: Welcome, Open File / Blank Board / Screen Annotate / App Settings বড় card subtitleসহ, Recent Files বড় card, View All/grid/list/Sort। Start-এ toolbar বসে না, file/board খুললেই dock আসে, সব tab বন্ধ হলে dock চলে যায়। Corner-এ শুধু Settings icon, search/photo/notification নেই, ছবি শুধু About-এর ভেতরে।
7. Settings: ছয় category General/Pen & Tools/Performance/Display/Saving & Export/Diagnostics, প্রতিটা সত্যিই কাজ করে, search filter, Set for this PC, Save .ink/Export PDF/PNG, diagnostics path।
8. Theme Light/Dark/Use System: persisted, Use System Windows-এর সঙ্গে live বদলায়, Light eye-comfort soft, দুই mode-এই icon contrast ঠিক।
9. Emerald logo: final emerald ribbon A exact kit থেকে app/taskbar/installer/start/about-এ, PDF ও INK file icon একই mark-এর সঙ্গে পরিষ্কার PDF/INK লেখা।
10. Bottom toolbar আগের vibe: dark glass shade, colourful chip, white icon, selected icon shade-এর ভেতরেই একটু উপরে ওঠে, border পার হয় না। পাঁচটি আলাদা colour option, প্রতিটা আলাদা round tap।
11. Top bar: AnyInk logo/name বাদ, File একদম বাম edge-এ, Library তার পাশে।
12. Thumbnail drag: 4 DIP টানলেই direct finger-follow scroll inertiaসহ, 450 ms hold করলেই long-press reorder, normal drag কখনো reorder করে না।
13. Colour picker: Done button নেই, select করলেই apply, বাইরে click করলেই auto-close, hang নেই।
14. Highlighter visible ও smooth: opacity ও saturated colour বাড়ানো, live stroke একটাই geometry, ভেতরে ছোট gap/dash নেই, weak ও high-end দুটোতেই smooth।
15. Text tool যোগ হয়েছে, geometry ও shapes আলাদা section, Screen/lasso/hide bubble/flip icon সব feature রয়ে গেছে, কোনোটা বাদ যায়নি।
16. Full-check bug fix: dense table line drag crash, screenshot page re-save orphan, file touch/copy হলে autosave ink হারানো, background autosave race, corrupt .ink warning, crafted autosave sanitize, session active tab, worker pipe CurrentUserOnly, settings/project fsync ও backup, lost capture ghost drag, slider wedge, keyboard repeat delete, thumbnail stranded state, CI workflow fix, Android workflow delete, version এক জায়গা থেকে।
17. Protractor: double overlay বাদ single, kapa-kapi root fix, rotate handle degreeসহ, hub drag move, সব flavour-এ কাজ করে।
18. Log fix: fullscreen exit window screen-এর বাইরে যাবে না, capture live select drag চুরি করবে না, SelectFinished/SelectCancelled record, Fill target log পরিষ্কার, flat Axes আর তৈরি হবে না minimum 36x36pt।

Windows 32-bit ও 64-bit, এক combined installer, installed multi-file layout। Portable single-file-ও আছে। Android নেই।
