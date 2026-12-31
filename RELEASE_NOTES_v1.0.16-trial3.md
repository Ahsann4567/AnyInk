# AnyInk v1.0.16-trial3 (TRIAL — board test বাকি)

Local only, main/GitHub-এ merge হয়নি। Branch: trial/phase-fixes।

SegA palm: promoted mouse প্রতিটা নতুন আঙুলের জায়গায় লাফিয়ে
সেই আঙুলকে duplicate বানিয়ে দিত, cluster 2-এর বেশি বাড়ত না
(trial2 log 00:00:30) — mouse-hop এখন synthetic finger হিসেবে
pin হয়। Threshold board-এর আসল span অনুযায়ী (5 point,
89-104x55-90 DIP)। Hysteresis: হাত পুরো না ওঠা পর্যন্ত palm।
দুই আঙুল কখনো erase নয় — অক্ষত।
SegB gesture: পাঁচ-আঙুল টানে app minimize/move in-app block
(WM_SYSCOMMAND + fullscreen bounds pin), registry নির্ভর নয়।
SegC bounds: fullscreen exit-এর পর maximized clamp আবার ধরে।
SegD graphics: একটাই fixed path সব PC-তে (Note-এর ধাঁচে) —
D3D default ON, option নয়; tier অনুযায়ী quality scaling বাদ;
supersample fixed 3x; D3D fail হলে automatic WPF fallback।
Trade-off: দুর্বল PC-তে ভারী হতে পারে — board test-এ যাচাই বাকি।
