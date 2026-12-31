# AnyInk v1.0.16-trial2 (TRIAL — board test বাকি)

Local only, main/GitHub-এ merge হয়নি। Branch: trial/phase-fixes।

Seg1 palm only: area/gap সিদ্ধান্ত (বড় ঘন gap-ছাড়া cluster = palm,
আঙুলের সংখ্যায় কখনো erase নয়, দুই/তিন আঙুলের eraser বাদ),
hysteresis (হাত ওঠা পর্যন্ত palm, তারপর pen সঙ্গে সঙ্গে),
লেখার মাঝে ছোট cluster লেখা মুছবে না/নষ্ট করবে না।
Seg2 settings: palm সবসময় on, palm/thumb switch settings থেকে বাদ।
Seg3 shape: normal drag-এ সবসময় নতুন shape (existing-এর উপরেও);
move শুধু double-tap option-এর Move বা selection tool দিয়ে।
Seg4 RGB: supersample ceiling 9->12, bitmap budget 12Mpx,
polish delay 250/120ms, polish-এ grayscale AA, D3D Fant।
Seg5 bounds: maximized clamp subclass দিয়ে (আগের hook চলতই না),
সঙ্গে belt clamp + log evidence।
