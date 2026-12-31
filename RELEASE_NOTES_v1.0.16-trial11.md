# AnyInk v1.0.16-trial11 (TRIAL — board test বাকি)
Local only, GitHub-এ যায়নি। Note-এর আদলে।
সব ঠিক, শুধু palm বাম হাতে বাম->ডান চলত না, মাঝে মাঝে
erase-এর বদলে লেখা হতো। কারণ: palm decision blocked
অবস্থায় এলে ফেলে দেওয়া হতো, heartbeat আর শুরু করত না;
আর landing stroke 500ms পেরোলে commit হয়ে লেখা থেকে যেত।
এখন blocked decision pending থাকে, heartbeat-এ retry হয়;
landing-এর কাছের stroke 2s পর্যন্ত discard। Decision log-এ
w/h/strokeAge/startDist, step log-এ dir=L2R/R2L।
Blink/shade/fullscreen/পাঁচ-আঙুল-বন্ধ অপরিবর্তিত।
Test: বাম হাত বাম->ডান wipe x5, ডান হাত ডান->বাম x5,
লেখা হয় কিনা, পাঁচ আঙুল, blink/shade/fullscreen।
