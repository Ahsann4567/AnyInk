# AnyInk Dashboard

Blank, manually maintained performance dashboard for AnyInk.

- Public page: GitHub Pages (see repo Settings → Pages, or the Actions deployment).
- Exactly 200 default test cases are loaded: 12 test types × 10 drawing angles (0°–180°) × 10 user profiles (teacher, student, presenter, artist, engineer, doctor, child, left-hand, multi-touch, palm-heavy), easy/medium/hard.
- Default run is 200 cases every time. The run count can be reduced or increased (1–1000, −10/+10 buttons); counts above the loaded cases repeat cases with new seeds. Anyone can also add manual cases (unlimited) or reset to the 200 defaults.
- Test types: pen (stroke throughput), highlighter, palm eraser, shapes+fill, stamp/texture, full redraw, zoom/pan redraw, colour change, add/remove strokes, undo/redo, save/load (serialize), long session (leak/degradation soak).
- Each case is manual: name, level, type, strokes, points/stroke, width.
- One click runs all 200 default cases. The visible result is only: circle overall score (/100) + easy time + medium time + hard time.
- Other market-standard scores (FPS, frame p50/p95/p99/max, jank, long tasks, latency estimate, frame-budget proxy, heap Δ, throughput, degradation) are still computed and stored internally in history/export, but hidden from the page.
- History is kept in the browser (localStorage), version-wise, showing only date, version, cases, overall score, and easy/medium/hard time. Export/import JSON to share or back up history.
- No auto-update, no auto-compare service — you maintain cases and versions manually.

## Backend note

Native AnyInk is a Windows/WPF app and cannot run inside a browser, so tests run as Canvas simulation of AnyInk-style vector draw/erase work on the visitor's device. CPU/GPU and input-latency figures are browser proxies/estimates and are labelled as such in the page. Compare runs on the same device with the same cases. To connect the real backend later, AnyInk would need a local HTTP/WebSocket test endpoint that this page can call.

## Maintain

Edit `index.html` only. Push to `main` — GitHub Actions deploys GitHub Pages automatically.
