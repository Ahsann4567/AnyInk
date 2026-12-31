# AnyInk v1.0.16

v1.0.15-এর পরের সব change (trial1–trial24), point by point।
Board-proven অংশ আর board-pending অংশ আলাদা করে বলা আছে —
এই release-কে পুরোপুরি board-proven বলে দাবি করা হচ্ছে না।

## Board-proven

1. Side-of-hand palm eraser প্রথমবার কাজ করেছে (trial8);
   five-finger eraser বন্ধ। Trial10-এ সব সমস্যা সমাধান,
   শুধু বাঁ হাত left-to-right-এ মাঝে মাঝে লিখে ফেলত;
   trial11-এ পুরো হাত সুন্দরভাবে কাজ করেছে।
2. Toolbar shade fixed, fullscreen fixed (trial9)।
3. Pen-lift blink: live আর committed ink একই vector renderer
   যেখানে D3D MSAA চলে না (trial10)।
4. Shape-in-shape আর double-tap Move (trial2)।

## এই version-এ যা আছে

5. Palm: HID contact size, threshold 150 (fist 200×34,
   finger সর্বোচ্চ 110), pending-decision retry, landing-stroke
   discard — fist wipe এখনো board-confirm বাকি।
6. Window/fullscreen আলাদা `AnyInk.Shell.dll`-এ (Note-এর
   layer mould); fullscreen refit timing fix; ApplyFit
   NullReference fix (trial20)।
7. Cache budget অর্ধেক, cleanup 30s, idle UI relayout skip,
   clock defer — long-session memory/frame board-এ মাপা বাকি।
8. Note-এর সাত pen: Hard-tipped pen, Paintbrush, Highlighter,
   Chinese brush, Laser Pen, Stamp pen, Texture pen।
   Highlighter আর Laser pen popover-এর ভেতরেই; বড় popover,
   black title-এ clicked pen-এর নাম, নিচে নাম নেই, distinct
   pen icon; colour grid + eyedropper + colour wheel;
   Stamp sticker grid + trail, Texture pattern grid
   (black fill নেই, শুধু marks/dots)।
9. 3-part split dock: Left/Center/Right pill, corner+bottom
   flush, gap touch canvas-এ যায়, soft-3D icon, whole-toolbar
   side flip, light mode-এ light / dark mode-এ dark toolbar,
   পাতলা title bar, round bubble।
10. Rubber band / dotted rubber band / polygon: click করে
    vertex, drag-এ magnifier, green tick-এ finish; Fill
    popover Shapes-এর ভেতরে, divider-ও Shapes-এর ভেতরে।
11. Dual-monitor maximize/shaking fix, selected tool থেকে
    যাওয়া (Highlighter ছাড়লে Chinese brush-এ যাবে না) —
    trial24, PC/board confirm বাকি।

## এখনো বাকি

- Weak 4GB studio PC test।
- Fist wipe, সাত pen, 3-dock, pattern — board hard test।
- Frame p95 আর long-session memory board-এ আবার মাপা।

Windows 32-bit ও 64-bit, এক combined installer, installed
multi-file layout। Portable single-file-ও আছে।
