# AnyInk v1.0.16-trial4 (TRIAL — board test বাকি)

Local only, main/GitHub-এ merge হয়নি। Branch: trial/phase-fixes।

SegA palm (Note method, নিজেদের code): native স্তর থেকে
contact width/height — WM_TOUCH cxContact/cyContact (mm) +
WM_POINTER rcContact/rcContactRaw; threshold পার হলেই
gesture eraser (ছোট অক্ষ >54, বড় অক্ষ >81 DIP, যেকোনো
orientation), তোলা মাত্র বন্ধ, primary point ছাড়া বাকি
ignore, manipulation handled। এক point-এ merge হওয়া
হাতের পাশও এখন palm। Log: [contact-size] path/axes/big,
[palm-formula] bigSingleContact, [raw-hid] সব HID usage।
SegB gesture: WM_GESTURE swallow, fullscreen-এ restore/
size syscommand block, z-order pin, RegisterTouchWindow
verify (TWF_WANTPALM), এক contact-এও steal snap-back।
SegC D3D: wet ink feather AA (1px alpha edge) full
resolution-এ — 4K-তে MSAA budget-এ বাদ পড়ত বলেই live
scatter ছিল। Supersample bitmap budget অর্ধেক (memory)।
Board test বাকি: contact size আদৌ আসে কিনা log প্রমাণ।
