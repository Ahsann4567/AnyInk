# AnyInk v1.0.17

Everything since v1.0.16 (the Post16 trial chain, Fix1–Fix11),
point by point. Board-proven and board-pending parts are stated
separately — this release is **not** claimed fully board-proven.

## Board-proven

1. Hand pinch zoom on the real board: "hand zoom nice"
   (owner's board report on Post16Fix6). Two fingers apart =
   zoom in, together = zoom out, including fingers the board
   sends as non-pen stylus contacts.

## In this version (board test still pending unless said above)

2. Zoom lock + pen return (Post16Fix7 onwards, after the Fix6
   board report that the lock did not work and the pen was
   slow to return after palm): lock button toggles exactly
   once per tap (big padlock icon, no plus-zoom icon); locked
   pinch pans only, scale stays exact, unlock restores zoom.
   Real pen down ends palm at once, and a fresh small-contact
   down after lift writes on that same down.
3. Palm/fist erase: side-of-hand/fist erases instantly in
   every tool (Stamp/sticker included), continuous through
   brief size dips/flicker/report gaps — only sustained lift
   evidence ends it; mid-rub/big-contact downs never end it.
   Single finger touch writes like a pen (owner decision);
   pen near/down suppresses touch ink/eraser.
4. Press-once buttons: one tap = one action, two taps = two
   (Undo/Redo/page/tab/tool/thickness/zoom included), across
   touch/stylus/promoted-mouse flavours of the same tap.
5. Highlighter/laser slot selection stays: selecting or
   re-tapping Highlighter/Laser never falls back to the last
   pen (no surprise Chinese brush); colour panels target the
   active highlighter; every pen subtype shows its own icon.
6. Shape boundary handles exactly as the owner's image:
   corner squares scale the whole shape, side circles scale
   that side only, top round handle rotates, double-click
   options stay; handles grab without Move mode.
7. Geometry box back under the Shapes panel, as before
   (the separate/tabbed popover was rejected and removed).
8. Batch open: multi-select/drag-drop many files into
   consecutive tabs in order, first file active, one bad
   file does not stop the others.
9. Screen mode bubble: no full title bar; bubble tap opens
   the small panel (return to fullscreen, pen annotation,
   eraser, custom screenshot, slide add with aspect ratio
   kept), tap again collapses it.
10. New blank board/page opens dark green; existing/restored
    pages are never recoloured, page-colour change and
    sticky colour still work.
11. PR #2/#3 safe subset integrated (own code, verified
    against current code): tool-switch/page/tab live-drag
    finish, hover/shape-touch commit, laser/polygon cancel
    on switch, Undo/Redo defer while ink is active, Screen
    overlay finish on hide, bounded autosave drain retry,
    corrupt-main .bak protection, stale page-id stroke
    remap, export image fallback + Bangla font order,
    legacy highlighter opacity preserved.
12. PR #2 UI colour refresh (owner-approved): emerald
    tool/library tiles, amber active tool, matching
    light/dark theme accent, Duplicate/Export button
    padding fix. No behaviour change.
    Not taken: PR #3 top-bar/tab UI redesign, CPU-only tier
    quality scaling, K movement-lock shortcut.
13. Trial-bundle guard (`tools/check_bundle.py`): every
    single-file trial is verified to contain its native
    WPF/pdfium/Skia libraries before handover (the Fix8/9
    trial exes were missing them and would not open; they
    were republished correctly in Fix10).

## Still board-pending

- Zoom lock and instant pen return after palm (Fix7+),
  palm/fist thresholds and all-tool palm, highlighter/laser
  slot stay, shape handles, geometry under Shapes, batch
  open, Screen bubble panel, press-once buttons, PR safe
  subset and colour refresh on the real smartboard.
- Weak-PC/board frame timing re-measure (ink p95 was
  ~42 ms on the 4K board log) and long-session behaviour.

Windows 32-bit and 64-bit, one combined installer, installed
multi-file layout. Portable single-file also available.
Linux edition included. No Android.
