# AnyInk v1.0.16-trial8 (TRIAL — PC + board test বাকি)
Local only, GitHub-এ যায়নি। Branch: trial/phase-fixes।
SegA: fullscreen canvas refit timing।
Trial7-এ ApplyFit transition-এর ভেতরে synchronous চলত,
WM_SIZE process হওয়ার আগেই, তাই পুরনো ছোট Stage size-এ
fit হতো — PC/board দুটোতেই canvas ছোট থাকত।
Trial8: refit queue হয় (_pendingFit + captured mode),
Stage.SizeChanged-এ final size-এ apply হয়, log-এ
"fullscreen refit applied ... stage=WxH" লেখা থাকে।
Size আগেই final থাকলে Dispatcher fallback consume করে।
Board/PC test বাকি: fullscreen enter/exit-এ canvas
full size কিনা (FitWidth + FitPage), Free zoom অপরিবর্তিত,
maximize/strip trial7-এর মতোই কিনা, diagnostics log।
SegB Note-layer separation: window/fullscreen guard +
native mechanics (bounds pin, atomic bounds commit,
redraw suppression, OS-gesture WndProc block) MainWindow
partial থেকে বের করে নতুন AnyInk.Shell.dll-এ, interface
IWindowShellHost দিয়ে। MainWindow এখন thin host adapter।
Behaviour identical (guard logic verbatim move)।
Chrome/toolbar Business/UI layer-এই থাকে (Note-এর
EasiNote.UI/Business-এর মতো), shell-এ নয়।
