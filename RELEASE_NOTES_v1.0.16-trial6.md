# AnyInk v1.0.16-trial6 (TRIAL — board test বাকি)
Local only, GitHub-এ যায়নি। Branch: trial/phase-fixes।
SegA palm: HID58 byte7/9 decode (70 finger, 110 palm, threshold 90),
[hid-size] w= h= flags= log; caps raw-buffer parse fix।
SegB autosave: 100 stroke-এর নিচে in-process (5038ms spike fix)।
SegC bounds: maximized posChanging work-area clamp (strip)।
SegD blink/sharp: feather 0.5px, live ink commit পর্যন্ত থাকে।
SegE eraser fresh centroid, synthetic pointer expiry
(two-finger stuck), dot guard।
SegF committed ink vector DrawingVisual AA, bitmap swap নয়।
Board test বাকি: palm side wipe, blink, sharpness, strip।
