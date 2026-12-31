# AnyInk v1.0.16-trial7 (TRIAL — board test বাকি)
Local only, GitHub-এ যায়নি। Branch: trial/phase-fixes।
SegA palm: HID size থাকলে palm = single big contact only,
five-finger cluster inert। Hand pointer position সরাসরি
eraser-এ feed (আগে centroid stale/(0,0) ছিল, rub proof
qualify করত না)। Raw palm 80ms timer-এ মরে না (lift
RawHid-এর, heartbeat refresh), hand লিখতে পারে না
(writing gate), young landing stroke discard, EMA centroid,
overlay-only refresh, mask throttle 16ms।
SegB window/strip: GETMINMAXINFO + maximized clamp delete
(default maximized -6,-6 frame-ই ঠিক, client = work area),
toolbar clip দুই corner transform (strip fix), startup
centred ~92% work area, fullscreen enter/exit-এ
FitWidth/FitPage refit (Free untouched), transition log।
SegC blink/sharp: delayed supersample/polish swap পুরোপুরি
delete (vector final), D3D container commit-এ সঙ্গে সঙ্গে
hide, clear ack-এ restore, predicted tip final flush-এ
suppress, feather centre ramp 1px (255@-0.5, 0@+0.5),
simplify tolerance live/committed এক unit।
Board test বাকি: palm side wipe, blink, sharpness,
strip/maximize, fullscreen canvas size, startup position।
