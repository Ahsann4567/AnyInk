# AnyInk v1.0.16-trial5 (TRIAL — board test বাকি)
Local only, GitHub-এ যায়নি। Branch: trial/phase-fixes।
SegA palm মাপ: HID report সরাসরি parse (vendor page সহ),
[hid-size] caps dump + report hex/changed-byte diagnostic,
WM_POINTER pointerType evidence log (trial4-এ contact-size
লাইনই ছিল না)।
SegB eraser: lag কমাতে coalesce+mask throttle; palm erase-এর
সময় stray finger ink dot block (dot-link bug)।
SegC কলম তোলার পর বদল: commit-এই final supersampled
visual, 250ms পর vector->bitmap swap নয়।
SegD bounds: window/maximized দুই অবস্থাতেই work-area clamp
size/location change-এ (সাদা/dock strip)।
Board test বাকি: [hid-size]/pointerType log প্রমাণ।
