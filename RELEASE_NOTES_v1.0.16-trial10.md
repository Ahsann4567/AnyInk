# AnyInk v1.0.16-trial10 (TRIAL — board/PC test বাকি)
Local only, GitHub-এ যায়নি। Note-এর আদলে, পন্ডিতি না।
Toolbar shade + fullscreen trial9-এ ঠিক — অপরিবর্তিত।
SegA blink: আগে ঠিক ছিল, v1.0.15-র বিশাল commit-এ D3D
live ink + supersample polish এসে ভেঙেছে। Trial7 polish
swap, trial9 scaling swap সরানো হয়েছে; বাকি ছিল renderer
swap: board-এ D3D MSAA নেই (feather edge), committed WPF
vector AA — lift-এ edge বদলে পুরো লেখা কাঁপত। এখন MSAA
না থাকলে live ink-ও WPF vector (committed-এর একই
renderer, Note-এর মতো একটাই পথ)। Pen-lift log যোগ।
SegB palm: log-এ grip 268x160, বাম হাত 88x289, finger
110, সোজা হাত >=409। Threshold 300->240, either axis।
পাঁচ আঙুল বন্ধই থাকবে।
Test: pen-lift blink, বাম হাত wipe, grip টান, সোজা হাত,
পাঁচ আঙুল (erase হবে না), shade/fullscreen আগের মতো।
