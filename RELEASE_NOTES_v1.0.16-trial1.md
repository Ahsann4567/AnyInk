# AnyInk v1.0.16-trial1 (TRIAL — board test বাকি)

main-এ merge হয়নি। Branch: trial/phase-fixes। Board-এ test করে
diagnostics log মিলিয়ে তারপর সিদ্ধান্ত।

Phase 1 (state): এক tap = এক apply (dedupe double-apply বন্ধ,
pen/shape/geometry popover স্থির থাকবে); stale pointer cleanup
(যেকোনো flavour lift-এ finger শেষ, 3s idle prune); cluster palm-এ
spread + freshness শর্ত (দুই আঙুল/ভূত pointer-এ eraser নয়)।
Phase 2 (graphics): Tier 2 supersample 3x ফেরত (RGB pixel কমবে),
polish delay 800->400ms; maximized bounds = work area (ডানদিকের
সাদা strip যাওয়ার কথা); GPU scan per-adapter try/catch।
Phase 3 (performance): stored stroke point thinning (~1.2pt spacing,
format একই, পুরনো file চলবে); erase queue backlog coalesce।
Phase 4 (settings): একটাই "Palm erase" switch; board type Auto
auto-detect-এই raw palm চলবে (log-only নয়), override advanced;
multitouch palm gate করে না; front colour tooltip-এ নম্বর+hex।

এই trial-এ নেই: D3D default ON (opt-in-ই আছে, board A/B বাকি),
annotation gzip, shell refactor, registry gesture স্তর তোলা।
