# AnyInk 1.0.16-trial13 (local trial, not released)
Note method: cache budgets halved (page 64/preview 16/thumb 24 MiB), cleanup timer 30s, memory breakdown log; idle UI (responsive relayout skipped when unchanged, clock deferred while annotating). Palm/blink/shade/fullscreen untouched.
Before: memory peak 1256 MiB, frame p95 42ms. Expect: lower cache ceiling (-104 MiB), fewer UI relayouts; board log wsMiB/gcMiB proves.
