# AnyInk Dashboard

Blank, manually maintained performance dashboard for AnyInk.

- Public page: GitHub Pages (see repo Settings → Pages, or the Actions deployment).
- Anyone can open it, add test cases (easy / medium / hard, unlimited), and run draw/erase tests.
- Test types: pen, highlighter, palm eraser, shapes+fill, stamp/texture, full redraw.
- Each case is manual: name, level, type, strokes, points/stroke, width.
- 5 summary numbers per run: total ms, avg ms/case, p95 frame ms, ops/sec, score.
- History is kept in the browser (localStorage), version-wise, with note and improvement % vs previous run. Export/import JSON to share or back up history.
- No auto-update, no auto-compare service — you maintain cases and versions manually.

## Backend note

Native AnyInk is a Windows/WPF app and cannot run inside a browser, so tests run as Canvas simulation of AnyInk-style draw/erase work on the visitor's device. Compare runs on the same device with the same cases. To connect the real backend later, AnyInk would need a local HTTP/WebSocket test endpoint that this page can call.

## Maintain

Edit `index.html` only. Push to `main` — GitHub Actions deploys GitHub Pages automatically.
