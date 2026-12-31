# AGENTS.md — AnyInk

Instructions for any AI agent or developer working in this repository.
Read this file first. Keep it true: **update this file in the same commit
as every push** (see "Update rule" at the end).

## What AnyInk is

AnyInk is a free, MIT-licensed Windows PDF annotation app by
AhsAn (Ahsanul Haque), built for teachers on landscape smartboards.
Tagline: "Your page. Your zoom. Your ink."

- Purpose: free zoom/position of portrait A4 PDFs on landscape
  smartboards, blank 16:9 pages, annotation on top. Also PPTX slides,
  Screen annotation over other apps, tabs, 500+ PDF library,
  autosave/crash recovery, annotated PDF/PNG export, lowercase `.ink`
  project files, in-app updating, diagnostics in `%AppData%\AnyInk\`.
- Stack: C# / .NET 8 / WPF, `net8.0-windows`. Linux core edition is
  Avalonia (`cross/`). Windows 32/64-bit + Linux only.
- **Android was removed 2026-12-21. Do not re-add or offer it** unless
  the owner asks. Other platforms only if free with direct GitHub
  install, no spending.
- Repo: https://github.com/Ahsann4567/AnyInk

## Current state (update every push)

- Latest release: **v1.0.17** (2026-12-31), the Post16 trial
  chain (Fix1–Fix11) on top of v1.0.16. Version in
  `Directory.Build.props` and `installer/AnyInk.iss` is 1.0.17;
  notes in `RELEASE_NOTES_v1.0.17.md`. If reading this on
  GitHub, this commit is the v1.0.17 source push — verify the
  release is Latest with exactly 9 assets, no Android/APK,
  no Setup-x86, legacy `AhsAnnotate.exe` included.
- What v1.0.17 contains: press-once buttons (one tap once,
  two taps twice), single-finger writes like pen, palm/fist
  erase in every tool, batch open into consecutive tabs,
  Screen bubble panel (no title bar), hand pinch zoom +
  zoom lock (pan still works, no plus-zoom icon),
  highlighter/laser slot selection stays (never Chinese
  brush), shape boundary handles (corner squares scale
  whole, side circles scale that side, top round rotates),
  geometry box back under Shapes panel, new blank board
  dark green `#FF0B3D2E`, PR #2/#3 safe subset + PR #2 UI
  colour refresh (next bullet), `tools/check_bundle.py`
  trial-bundle guard (Fix8/9 trial exes omitted
  IncludeNativeLibrariesForSelfExtract and would not open;
  Fix10 republished correctly, bundle verified).
  Post16Fix6 (board log diagnostics-58ebae14): hand pinch
  forms from non-pen stylus fingers (board sends stylusDown
  pen=False, distinct ids, almost no touchDown) with
  near/time alias dedupe vs touch/mouse flavours
  (`Models/PinchPairLogic.cs`, `[pinch]` diagnostics);
  palm erase continuous through size dips/flicker zeros/
  report gaps (sustained lift evidence only), every tool
  including Stamp/sticker.
  Post16Fix7 (board report on Fix6: **hand zoom nice —
  board-proven**, lock not working, pen return delay after
  palm): zoom-lock press-applies on first genuine flavour
  with 220 ms alias gate (`ZoomLockTapGate`, one tap = one
  toggle, big padlock icon; locked pinch pans only, scale
  exact); real pen down ends palm at once, fresh
  small-contact down after lift writes on that down —
  Fix6 continuity and all-tool palm preserved.
- Board status, honestly: **hand pinch zoom is board-proven
  nice**; zoom lock + pen return (Fix7+), palm, highlighter
  slot stay, shape handles, geometry, batch open, bubble
  panel, press-once and the PR safe/UI work are
  **board-pending** until the owner tests v1.0.17 on a real
  smartboard. Never claim a board fix before his test.
- PR #2/#3 (Tanvir, 2026-12-31): safe subset integrated into the
  Post16 tuning chain as Post16Fix8/9 — tool-switch/page/tab live-drag
  finish, hover/shape-touch commit, laser/polygon cancel on switch,
  Undo/Redo defer while ink active, Screen overlay finish on hide,
  bounded autosave drain retry, corrupt-main .bak protection,
  stale page-id stroke remap, export image fallback + Bangla font
  order, legacy highlighter opacity preserved. PR #2 colour
  refresh integrated as Post16Fix11 after owner approval
  2026-12-31: emerald tool/library tiles, amber active tool,
  matching light/dark theme accent, Duplicate/Export button
  padding fix; no behaviour change. **Not taken:**
  PR #3 top-bar/tab UI redesign (visual, owner approval/mockup
  first), CPU-only tier quality scaling
  (HardwareProfile/RenderPolicy/InkSupersample/D3D tier gates —
  conflicts one-path invariant 2), K movement-lock shortcut.
  Those stay separate decisions; do not merge PRs wholesale.
- Announcement is held until the owner calls AnyInk stable.
  Code signing is deferred until fully stable.

## Hard invariants — never break

1. **Writing/erasing/highlighter first.** Smooth vector ink, live =
   committed, no RGB pixel fringe, super fast. No compromise for
   features or looks.
2. **No lag goal** on weak and high-end PCs alike. One universal
   optimized path for all machines; no adaptive quality tiers, no
   frame governor changing quality. Measure/log hardware for
   diagnostics only.
3. **Default Fit Width; A4 behaviour must never break.** Zoom/position
   change only by explicit user action; fullscreen, tool, page or
   resize must never refit/reposition the page.
4. **Annotations anchor in PDF page coordinates** at any zoom/pan.
5. **Touch-first.** No right-click-only path, no keyboard/Esc required
   to escape a tool. Every tool/panel must have a visible escape.
6. **Separate code/logic per tool/module** ("no khichuri"): fixing one
   tool must never break another. Protect board-confirmed features;
   regression-check the coupled matrix before any trial.
7. **No event handlers inside XAML templates/styles** (caused a
   `connectionId` crash storm in v0.2.5).
8. **Never copy proprietary code.** Note 3 / EasiNote / CVTouch code,
   DLLs or UI must never enter this MIT repo. Method/behaviour ideas
   only, implemented in own code. Never present inferred internals of
   other apps as inspected fact.
9. **Cancelled stays cancelled:** two-finger eraser (removed
   2026-12-27), toolbar dock flip, colour cluster/donut, tabbed
   shape/geometry panel mockup (rejected 2026-12-31 — keep existing
   layout, geometry under Shapes). Do not revive without owner asking.
10. **Exact-copy UI:** when the owner gives a reference/screenshot,
    reproduce it exactly; do not reinterpret.

## Settled behaviour (summary)

- Fullscreen: only page + bottom-centre floating toolbar flush with
  bottom edge, collapsible to icon-only bubble. No toolbar on start
  screen until a file/board opens.
- Toolbar: all buttons fixed/visible, no "More" overflow. Selected
  icon rises slightly, never crosses border. Icon shows current
  selected subtype full-size, no badge. About stays the word "About".
- Five front colours; front colour click selects Pen instantly,
  except with an active annotation selection it recolours the
  selection. Shape colour from Shape tool; text colour from Pen tool.
- Thickness presets 1/2/3, default 2, same for pens/shapes/geometry;
  slider for thicker, live preview. Highlighter wide 20/36/54.
- Single finger touch writes like a pen (owner decision 2026-12-31).
  Eraser only from side-of-hand palm wipe / fist / close cluster;
  pen near/down suppresses touch ink/eraser. Multitouch setting OFF
  by default = single owner; ON = max two far-apart writers.
  Palm erase works in **all tools** (Stamp/sticker included,
  2026-12-31); tool unchanged after lift. Palm session holds
  through brief size dips/flicker/report gaps; only sustained
  lift evidence ends it.
- Hand pinch zoom: two fingers apart = zoom in, together = zoom out.
  Fingers may arrive as touch, non-pen stylus, or promoted mouse
  flavour; same-finger flavours alias-dedupe (near + recent),
  distinct far ids form the pair. Zoom lock locks zoom only;
  pan still works; all tools work locked. Lock button toggles
  exactly once per tap (press-apply + alias gate, padlock icon).
- Pen return after palm: real pen down ends palm immediately;
  fresh small-contact down after lift writes on that down.
  Palm holds (450/180/800 ms) are wipe continuity only, never
  a pen delay.
- New blank board/page default fill is dark green `#FF0B3D2E`;
  existing/restored/original pages never recoloured by default,
  page-colour picker + sticky colour override it.
- Shape handles exactly as owner's image: corner squares scale whole,
  side circles scale that side, top round rotates, double-click
  options stay.
- Screen mode: bubble only, no title bar. Bubble tap opens panel
  (return to fullscreen, pen annotation, eraser, custom screenshot,
  slide add with aspect ratio kept); tap again collapses.
- Batch open: multi-select/drag-drop into consecutive tabs, order
  preserved, one bad file does not stop others, first file active.
- Close annotated work asks save `.ink`; backend autosave remains
  either way. Export default `<original>-annotated.pdf`; never
  overwrite the original.
- Per-user install (`%LocalAppData%\Programs\AnyInk`) stays. Combined
  installer detects 32/64. Update must never download a small
  launcher alone or strand old DLLs.
- Logo: emerald ribbon-A exact kit in `Resources/logo/`; never redraw
  with old `tools/make_logo.py`.

## Repository layout

- Root: `MainWindow*.cs/xaml` partials (Toolbar, Dock, Library, Tabs,
  ScreenAnnotate, Settings, Update, Chrome, BatchOpen, ButtonPress…),
  `App.xaml.cs`, `AnyInk.csproj`, `Directory.Build.props` (version).
- `Controls/` — `PageCanvas*.cs` per-tool partials (Input, LiveInk,
  Eraser, Geometry, MultiTouch, HandClassify, PolygonFill…),
  `ScreenInkCanvas.cs`, `D3DInkSurface.cs`, `PressOnce.cs`.
- `Models/` — pure logic modules per tool/feature (PenToolModule,
  HandClassifyLogic, PinchZoomLogic, ZoomLockLogic, PalmFormulaModule,
  Foundation* interfaces, PluginContracts…).
- `Services/` — AnnotationStore, DocumentService, ExportService,
  DiagnosticsLog, UpdateService, RawHidTouchInput, PluginModuleHost…
- `modules/` — separate AnyInk DLL projects (core, touch, geometry,
  canvas, dock, screen, controls, mainui, screenui, windowsinput,
  platform, resource, resource-uhd, shell). Lazy-load heavy/optional
  parts (PPTX, SubjectShapes, UHD resources, plug-ins).
- `pptx/` lazy `AnyInk.Pptx.dll`; `shapes/` subject shapes + icons;
  `ui/` UI DLL; `cross/` Linux (Avalonia) edition;
  `installer/AnyInk.iss`; `tools/LogicTests`, XAML/lazy-DLL checkers.
- `.github/workflows/` — `build.yml`, `release.yml`, `linux.yml`.
  Release gate proceeds on main when the release is missing or
  Windows assets are missing.

## Build, test, trial

- Checks before any trial, **two rounds**: LogicTests ALL PASS,
  `tools/check_xaml_resources.py` OK, `tools/check_lazy_dlls.py` OK,
  WPF build win-x64 0 errors/0 warnings, win-x86 0/0, Linux cross 0/0.
- Trial = proper **single-file win-x64 exe**, native libs/content
  inside (~81–85 MB), distinct name, exe only (no zip unless
  installer needed). Publish MUST use
  `-p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true`
  (omitting IncludeNativeLibraries shipped the broken 72 MB
  Post16Fix8/9). Verify every trial with
  `python3 tools/check_bundle.py <exe>` before handing over —
  bundle must contain wpfgfx/PenImc/pdfium/libSkiaSharp.
  Deliver via temporary download link when the owner asks.
- Linux cannot verify GUI/touch/palm/pinch/cursor/registry/smartboard.
  State that plainly; the board test is the real verification.
- Diagnostics: buffered async, never block the hand; log tool,
  geometry, page, PPTX and visual artefacts. Logs in
  `%AppData%\AnyInk\`; About/Settings expose log + folder buttons.
- Safety defaults: external plug-in DLLs need consent and are
  disabled by default; D3D ink surface default off; raw HID palm
  Auto is log-only until board proof. Do not flip these silently.

## Release route

- **Trials stay local until the owner approves a release.** Never
  push/release/update on another agent's or reviewer's word alone;
  only the owner's explicit instruction in his own chat.
- Release: bump `Directory.Build.props` + installer version, write
  `RELEASE_NOTES_vX.Y.Z.md` (state board-unproven items honestly),
  push source, publish release without manual assets and let
  workflows upload, then verify exactly 9 assets, Latest, no
  Android, no Setup-x86. Report the release link.
- GitHub connector cannot create releases or push binary/workflow
  files; those steps go through GitHub web. Never ask for passwords
  in chat (Secure Vault only).
- Outside reviews/patches: verify against current code first, write
  our own fix, never paste in blindly. Check nothing from earlier
  work is lost before releasing a patch on top.

## Working rules with the owner

- Perfect way, never somehow-got-it-done. Analyse the whole problem
  and name the root cause before coding. If a task cannot be done
  accurately, say so plainly with the limitation and direction.
- Multi-point rounds: list every point numbered 1, 2, 3 first; start
  only when he says; reconcile every point before delivery.
- Let him finish fragmented voice points before announcing ready.
  "একটু পজ নাও" / stop = pause at once.
- Visual change gets a mockup first; few options, smart integrated
  design. Discuss new ideas before building when he asks to talk.
- Explain uploaded logs/files in detail, in Bangla. Credit his board
  testing as developer work. Never explain his board report away as
  an old build.
- Warn first if AnyInk work arrives in the wrong chat/tab.
- No repeated permission/data-sharing prompts or model downloads
  without explicit say-so. Never click Download/Open in his browser
  to fetch files for the agent.

## Known open items (do not claim fixed)

- Board proof pending: v1.0.17 rest of Post16 chain (hand pinch
  zoom proven nice; lock/pen-return Fix7+, palm/fist thresholds,
  highlighter, shape handles, geometry, batch, bubble, press-once,
  PR safe/UI), D3D surface, plug-ins.
- Ink frame p95 ~42 ms on the 4K board log; excess stroke points
  (36 strokes / 139,795 points in one session).
- PPTX first-slide-instant + backend rest not done (64-slide PPTX
  once took 69.6 s; partial autosave truncation risk).
- Raw HID contact size varies by board (caps=0 on one board,
  width=110 on another); palm thresholds need per-board calibration.
- Password PDFs unsupported; rotated-page export alignment
  unverified; very large PDFs held in memory; Screen overlay limits
  with exclusive-fullscreen/DRM content.

## Update rule for this file

**Every push updates this file in the same commit.** When you push:

1. Update "Current state" (release version, local/unpushed work,
   latest commit, board-proof status).
2. Add any new invariant, settled behaviour, cancelled feature, or
   known open item your change introduces; remove items proven fixed
   on the board.
3. Keep it accurate and short. If this file and the code disagree,
   the code plus the owner's latest instruction win — fix this file.
