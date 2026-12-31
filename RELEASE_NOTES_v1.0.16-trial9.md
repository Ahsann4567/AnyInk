# AnyInk v1.0.16-trial9 (TRIAL — board/PC test বাকি)
Local only, GitHub-এ যায়নি। Note-এর আদলে, পন্ডিতি না।
Palm eraser trial8-এ প্রথম কাজ করেছে, পাঁচ আঙুল বন্ধ — সেই
behaviour অপরিবর্তিত (regression gate)।
SegA eraser smoothness: centroid EMA 0.55->0.75 (হাতের সঙ্গে
tighter), erase capsule coalesce 3.5->2.0 DIP (finer path)।
Log-এ queue max ছিল 4, slice mean 0.3ms — headroom আছে।
SegB blink: pen তোলার 250ms পর page scaling Linear->
HighQuality swap-ই ছিল কাঁপুনি। এখন fixed HighQuality,
settle swap নেই (Note: একটাই fixed path)।
SegC startup Maximized (welcome পুরো screen), toolbar clip
hole rounded dock-এর ভেতরে inset (পেছনের shade)।
Test: palm wipe smoothness, pen-lift blink, startup,
toolbar shade, fullscreen/maximize আগের মতো কিনা।
