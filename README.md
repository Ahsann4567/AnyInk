<div align="center">

<img src="Assets/icon.png" width="96" alt="AnyInk icon"/>

# AnyInk

**Your page. Your zoom. Your ink.**

A free, open-source PDF annotation app for Windows 10 and 11, built for teaching and presenting.

[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)

</div>

## Why AnyInk?

Annotate a portrait A4 PDF on a landscape monitor and most tools shrink the page
into a small compact rectangle in the middle of the screen, with wasted space on
both sides. AnyInk breaks that limitation:

- **Fit Width by default** — the page fills the full width of your 1920×1080 or 4K
  monitor. Scroll or drag to move through it. The page is never forced small.
- **Your zoom, your position** — toolbar / Ctrl+wheel zoom, drag to position
  the page; pointer-tool swipe right/left changes slide, up/down scrolls.
  That zoom and position stay **fixed** when you switch to the pen, change
  pages, or enter fullscreen. Nothing ever auto-refits behind your back.
- **Neat, clean fullscreen** — the whole screen is just the PDF and a floating
  toolbar at the bottom centre. No app name, no top options, no clutter.
  Perfect for classes, recordings and presentations.
- **No blank space, no white flash** — scrolling stops exactly flush at
  the page's top/bottom edges (Fit Width/Fit Page have no blank margin),
  and slide changes swap instantly from a pre-rendered previous/next
  cache: no white screen, no transition effect, the slide simply changes.
- **Ink anchored to the page** — annotations are stored in PDF page
  coordinates, so they stay exactly where you wrote them at any zoom.

## Features

### Library — 500+ files
- Open **many PDFs/images at once** (multi-select dialog, drag and drop files
  or folders), or **Import folder** (optionally including subfolders).
  No hard cap: the library comfortably holds **500+ files**.
- **Library panel** (`Ctrl+L`): searchable, virtualized list with an
  "✎ annotated" badge per file; click to switch documents, ✕ to remove.
  **☑ Select** checks many PDFs (tap, `Ctrl`+click, `Shift` range) and
  **Remove** takes them all out of the library together — files on disk
  and their annotations are untouched.
  Library files are path-only sessions, so 500 files cost almost no
  RAM. Switching autosaves first.
- **Document tabs**: opening a document adds a tab (opening it again
  activates its tab); the tab bar shows in windowed mode with
  **＋ Open** for another document, ✕ / middle-click closes a tab,
  `Ctrl+Tab` cycles. Each tab keeps its own page, zoom/position,
  undo history and autosave, and annotates/exports separately.
  Fullscreen shows only the active tab; exit fullscreen to switch.
- **Export all annotated**: pick an output folder and every annotated file
  is exported as `<name>-annotated.pdf`, one at a time (load → export →
  release), with progress, cancel, and an exported/skipped/failed summary.

### Annotating
- Open **PDF** files and **images** (PNG, JPG, BMP, GIF, WebP). Fully
  self-contained: AnyInk never requires any other software.
- View modes: **Fit Width**, **Fit Page**, **Free Zoom**, plus manual zoom
  − / % / + in the toolbar, Ctrl+mouse-wheel zoom anchored at the cursor,
  middle-mouse pan. Portrait A4 still opens Fit Width, filling the screen.
- **Mouse wheel**: scrolls through a tall page first; at the top/bottom
  edge the next notch changes the slide (with a cooldown so one flick
  doesn't skip slides). If the whole page fits, wheel changes slide
  directly. `Shift+wheel` always changes slide. Slide changer: prev/next,
  slide-count thumbnail toggle, page slider, and go-to-slide (`Ctrl+G`).
- **Movement lock** (toolbar, `K`): **Free** → **Vertical only** (page moves
  up/down, never left/right) → **Locked** (page fixed). Fullscreen defaults
  to Vertical only, so a hand/touch drag slides the page smoothly up and
  down while it stays horizontally centred exactly as positioned.
  One finger follows the selected tool: **pen/highlighter/eraser +
  finger writes** (passive/silicone stylus too), **Pointer + finger
  pans/swipes slides**. A resting palm while the stylus writes never
  inks, pans or erases.
- Floating bottom-centre **toolbar** (draggable): pointer, pen, highlighter,
  eraser, **select**, **shapes**, 5 ink colours, 3 pen thicknesses,
  undo/redo, zoom, page previous/next, slide count, movement lock,
  fullscreen toggle.
- **Select tool** (`S`) and **Lasso tool** (`Q`): drag a box, or draw a
  freeform loop, around annotations; drag inside to move
  them, drag the corner handle to resize, `Delete` removes them — ideal
  with the page Locked, so the background stays fixed while only the ink
  moves. A touch **Duplicate** bar appears for the selection
  (`Ctrl+C`/`Ctrl+V`/`Ctrl+D` too). Undo/redo cover move/resize/delete.
- **Note-style pen options** (click the pen again): Fountain, Brush, Pencil
  and Marker pen types, thickness slider, 10-colour palette. Stylus pressure
  is supported for fountain/brush/pencil. The **Brush** pen has real
  brush feel: width and opacity follow pressure and speed, both ends
  taper to a point (also for finger/mouse ink), exported exactly as
  drawn. Writing is incremental — each sample appends one ink slice,
  never a full redraw — so fast writing stays smooth with no lag.
- **Shapes for maths/geometry** (`T`, Note intelligent-identification
  style): thickness slider with preview, shape grid (circle, ellipse,
  rectangle, right triangle, trapezoid, triangle, square, polyline,
  dotted line, curve, arrow, line, axes), front-colour grid with
  eyedropper, and the geometry instruments below. With **intelligent
  identification** on, draw a rough circle/ellipse/rectangle/square/
  triangle/line/arrow freehand and it snaps to the perfect shape
  (unrecognised ink stays freehand); turn it off to drag shapes out.
  `Shift` constrains to square/circle/45°. Shapes are stored in page
  coordinates and exported as vectors.
- **Add page / delete page**: one click on **＋ Page** (top bar, toolbar,
  `Ctrl+Shift+N`, or thumbnail right-click) inserts a blank page right
  after the current one — same size, background colour sampled exactly
  from the slide's edge pixels (same hex code, no visible difference) —
  ready to write on. The 🎨 colour
  swatch beside the trash icon (or the panel **Colour** button) opens a
  palette + wheel + exact hex code + eyedropper (tap any part of the
  slide to use its colour): an added blank page recolours at once, and the picked
  colour becomes the sticky default for every new page until changed
  (this session only — a fresh start matches the slide colour again;
  original slides are never recoloured).
  **Any** page can
  be deleted, including original PDF pages (skip content in class):
  **Delete page** button, `Ctrl+Delete`, or — smartboard-friendly, no
  right-click needed — tap a slide in the thumbnail panel and tap the
  red trash icon on it (the panel header also has **＋ Add** / **Delete**
  buttons). **☑ Select** in the slide panel checks many slides (tap,
  `Ctrl`+click, `Shift` range) and one **Delete** removes them together
  (at least one page always remains). Thumbnail right-click still works
  too. The source file is never modified;
  additions/deletions live in the autosave and apply to export, and
  `Ctrl+Z` restores deleted pages with their ink.
- **Geometry box** (shapes popover): **compass** (press the
  centre, drag around, release — the instrument puts itself away and the
  drawn circle/arc stays **selected**: drag to move, corner to resize,
  **Duplicate**/`Ctrl+D` to copy it beside; tap elsewhere to deselect and
  write; a plain click on the centre
  arms the two-step sweep, `Esc`/right-click cancels), **divider** (measure distance
  in cm, lock it, click to stamp equal-length marks), **45° and 60°/30°
  set squares** and a **parallel drafter** (drag to move, ⟳/wheel to
  rotate with 15° snapping, pen snaps along their edges), plus the
  **roller scale** (inch/cm) and **protractor**. Instruments are drawn
  like the real geometry-box tools (red/black compass with pencil,
  blue/silver divider, yellow protractor, blue/red set squares, silver
  drafter with red joints, white roller), are overlays only (never
  exported), and `Esc` dismisses them. Toolbar and popover buttons are
  sized for smartboard fingers.
- **Colour wheel** (pen/highlighter popover): pick any colour from the
  HSV wheel + brightness slider, type a hex code, or reuse recent colours
  (remembered between runs). Applies to pen, highlighter and shapes.
- **Smooth pen**: strokes are curve-smoothed with pressure filtering, so
  writing feels like a Note stylus — no jitter — and exported ink matches
  the screen exactly.
- **Laser pointer** (`L`, inside the highlighter options): fading
  trail for presenting, never saved.
- **Eraser options**: stroke eraser and clear-all-ink for the page.
- **Air Command-style radial quick menu**: right-click with a drawing tool.

### Autosave, crash recovery, export
- **Strong autosave**: ink is saved ~150 ms after every stroke, shape,
  erase, undo or move, atomically (tmp + replace) with the previous good
  copy kept as `.bak`; a corrupt autosave falls back to the backup.
- **Crash recovery**: a session journal remembers the library, active file
  and page. If AnyInk or the PC crashes, next startup offers to restore
  the previous library with annotations. Opening a file whose annotation
  came back shows a suggestion banner: export the annotated PDF now, or Later.
- **Export annotated PDF**: exports exactly the live page sequence —
  original pages preserved, added blank pages created with their slide
  colour, deleted pages absent — with strokes and shapes drawn on top as
  crisp vectors (highlighter transparency included). Batch export
  respects added/deleted pages too.
  `Ctrl+Shift+E`. **Export page as PNG** for a single annotated page.
- Keyboard shortcuts: `V` pointer, `P` pen, `H` highlighter, `E` eraser,
  `S` select, `T` shapes, `L` laser, `K` movement lock, `Delete` delete
  selection, `Ctrl+Z` / `Ctrl+Y` undo/redo, `PageUp`/`PageDown` and
  `←`/`→` pages, `Ctrl+G` go to slide (in-app numeric keypad — tap the slide-number box in the thumbnail panel; no Windows touch keyboard needed), `Q` lasso, `Ctrl+L` library, `Ctrl+Shift+N` add page, `Ctrl+Delete` delete page, `Ctrl+C`/`Ctrl+V`/`Ctrl+D` copy/paste/duplicate selection, `+`/`−` zoom,
  `F11` fullscreen (covers the whole monitor, taskbar included),
  `Esc` exit/close, `Ctrl+O` open, `Ctrl+W` close tab/file (file
  stays in the library), `Ctrl+Tab` switch tab, `Ctrl+S` save
  project, `Ctrl+Shift+S` save project as.
- **Editable project file (.ink)**: **Project** button (top bar) or
  `Ctrl+S` saves the document *and* its annotations together — embedded
  PDF/image, page sequence, ink and page images in one file. Open it
  on another PC (Open dialog, drag-and-drop, double-click after
  Open-with registration, or the start-screen button) and every
  annotation is re-editable; export works as usual. Unsaved edits are
  still autosaved and recovered on reopen.
- **Desktop shortcut + Open with**: first run offers a Desktop shortcut;
  the top-bar **Shortcut** button creates/repairs it anytime and adds
  AnyInk to the PDF and .ink right-click "Open with" menus
  (per-user only, your default PDF app is untouched).
- **Close file** (← Close button or `Ctrl+W`): autosaves and returns to
  the start screen without quitting; the file stays in the library.
- **About** (top bar / start screen): who made AnyInk and why,
  version, license and credits.
- **Hideable toolbar**: tap the six dots on the toolbar (or `Ctrl+H`)
  and it collapses into a small round pen bubble on the left side — drag
  the bubble anywhere by hand, tap it to bring the full toolbar back.
  Dragging the six dots still moves the whole toolbar.
- **Screen annotate**: the **Screen** button in the bottom toolbar
  or top bar (or radial menu) goes straight to drawing over whatever
  app/browser is behind, with the bottom toolbar in its own flush
  bottom-centre position and the **Screen** toggle visible in it —
  click Screen again to return exactly where you were, fullscreen,
  page, zoom and toolbar restored. Pen, highlighter, eraser, laser,
  palm erase, undo, clear, a screenshot-with-ink button (saved to
  `Pictures\AnyInk`), and a fast **＋ Slide** button that
  inserts the annotated screenshot as a new page after the current
  slide (annotatable and exported with the document). `Esc` or the
  ● button shrinks to a small floating bubble (ink preserved) so
  you can use the app behind; tap the bubble to draw again.
- **Palm erase (board duster)**: rub the smartboard with two fingers
  or your whole hand and ink erases like a duster, with a soft circle
  showing the duster area; lifting the hand returns to the pen by
  itself. The stylus always wins (palm erase never triggers while it
  writes, and a resting palm is inert), and the whole rub is one
  undo (`Ctrl+Z`).
- **Real-time clock**: current Windows time top-right, 12-hour with
  seconds, plain thin digits only — no background, no outline; the
  colour adapts to the slide behind it (white on dark, near-black on
  light) so it stays readable on any colour, updating every second. Turn it on/off with the top-bar **Clock** button (or the radial
  menu) before presenting; the choice is remembered, and when on it also
  shows in fullscreen. It never blocks the pen and is never exported.
- Per-monitor DPI awareness: sharp on 1080p, 4K and mixed-DPI setups.
- Mouse, touch and stylus input.

## The name

**AnyInk** — any ink, on any page: pen, brush, highlighter, shapes and
geometry over your PDFs, slides and screen. (Earlier releases were called
AhsAnnotate; old .AhsAn/.anyink/.ahsa project files still open.)

Created by **AhsAn (Ahsanul Haque)**.

## Download

Two ways to get AnyInk from the
[Releases](https://github.com/Ahsann4567/AnyInk/releases) page.
Windows 10/11 (64-bit); neither needs a .NET runtime install.

### Install (recommended)

Download **`AnyInk-Setup.exe`** and run it. It installs just for your
user account (no admin password) into
`%LocalAppData%\Programs\AnyInk`, adds a Start Menu shortcut, and can
add a Desktop shortcut and a PDF right-click "Open with" entry (your
default PDF app is not changed). Uninstall any time from Windows Settings.
In-app updates keep working because the install folder is writable.

### Portable

Download **`AnyInk.exe`** — a single self-contained file. Put it
anywhere and run it; no installation. On first run it offers to create a
Desktop shortcut and the PDF "Open with" entry.

## Updating

AnyInk updates itself from inside the app. A few seconds after startup
it quietly checks the GitHub Releases page (silent if you are offline — it
never blocks annotating); you can also click **Update** in the top bar any
time to check manually. The current version is shown next to the app name.

When a newer version exists, a banner offers **Update now** or **Later**
(Later remembers that version and won't nag again until an even newer one
comes out). Update now downloads the new exe to
`%AppData%\AnyInk\updates\` with progress and cancel, verifies it, then
asks to restart: annotations are autosaved, the portable exe is replaced in
place (the old one is kept as `.old` until the swap succeeds), and
AnyInk relaunches with your file. If the exe lives somewhere not
writable (e.g. Program Files), the app says so, keeps the downloaded file,
and offers to open the release page instead.

If anything ever goes wrong, details are written to
`%AppData%\AnyInk\error.log` (with the app version and stack trace),
so a bug report can include that file.

## Build from source

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
git clone https://github.com/Ahsann4567/AnyInk.git
cd AnyInk
dotnet build -c Release
dotnet run -c Release
```

Publish a self-contained single-file executable:

```powershell
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
  -o publish
```

## Technology

- C# / .NET 8 / WPF (Windows 10/11)
- [PDFtoImage](https://github.com/sungaila/PDFtoImage) (MIT) — PDF rendering
  via PDFium + SkiaSharp
- [PdfSharpCore](https://github.com/ststeiger/PdfSharpCore) (MIT) — vector
  annotated-PDF export

See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Roadmap

- Screen annotation overlay (draw over any app)
- Text boxes
- Two-page / continuous scroll view
- PPTX support only if a self-contained renderer becomes viable;
  AnyInk will never require PowerPoint or LibreOffice.

## License

[MIT](LICENSE) — free to use, modify and share.
Copyright (c) 2026 AhsAn (Ahsanul Haque).
