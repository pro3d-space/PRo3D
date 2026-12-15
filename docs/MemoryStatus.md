# Memory diagnostics

A short chip in the top bar, left of the scene name, shows how big the process is. Hovering it
opens a panel with what the picking caches hold against their budget and the managed heap.

Synopsis: a top-bar chip with the process size; on hover, loaded KdTrees against their budget and the managed heap
Status: Unreleased
Interacts with: [KdTrees.md](KdTrees.md) (the budget it shows), [BusyIndicator.md](BusyIndicator.md) (same design)

```
… Load SPICE kernel  kernel.tm ✓   ▣ 0.9 GB   📁 testdata-scene.pro3d
                    ┌──────────────────────────────────────┐
                    │ Process (working set)         0.9 GB │
                    │ Managed heap                  0.4 GB │
                    │ Picking                              │
                    │ KdTrees loaded                     1 │
                    │ KdTree memory     157 / 2048 MB (8%) │
                    └──────────────────────────────────────┘
```

| Row | Meaning |
| --- | --- |
| chip, *Process (working set)* | the process's working set: managed heap plus native memory (textures, OpenGL, …) |
| *Managed heap* | the .NET managed heap (`GC.GetTotalMemory`) |
| *KdTrees loaded* | lazy KdTrees loaded and held for picking (one per patch that was picked); `(+2 loading)` while loads are in progress |
| *KdTree memory* | their estimated size (triangles plus the tree file) against the budget; the chip turns amber when the loaded trees exceed it |

The KdTree numbers are the ones the store evicts by. When *KdTree memory* stays near the
budget while you pick around a large OPC, the least recently used trees are being dropped and
loaded again; raise `PRO3D_KDTREE_BUDGET_MB` (see [KdTrees.md](KdTrees.md#lazy-kdtree-caches))
if memory allows. A count that drops back to 0 after ten minutes without picking is the idle
eviction at work.

The chip is deliberately short: further diagnostics become rows of the panel, not more text in
the top bar.

## Top bar layout

The chip never shrinks; the scene name is the one item of the main row that gives way. A long
scene file name ends in an ellipsis, and its tooltip shows the whole path. (Before, a long name
pushed the row wider than the window: the page scrolled sideways and the name left the view
below ~1400 px.)

## Turning it off

| Flag | Effect |
| --- | --- |
| `-nomemory` | no chip in the page and no polling; the scene name keeps the right edge |

The UI tests launch PRo3D with `-nomemory` (the numbers change every couple of seconds and
would keep screenshots from settling); `memory-status.spec.ts` turns it on.

## How it works

Like the busy indicator it is client side, fed by a route that takes no lock:

- `GET /memory` (`MemoryStatus.toJson`, `src/PRo3D.Viewer/MemoryStatus.fs`) answers
  `{"kdtree":{"loaded":14,"loading":0,"bytes":859832320,"budget":2147483648},"heap":…,"process":…}`.
  The KdTree part is `DebugKdTreesX.stats ()`, a snapshot of the store's concurrent
  dictionary that never waits for a load or an eviction; the route is mounted whether or
  not the chip is shown.
- `startMemoryStatus` in `resources/utilities.js` polls it every 2 s, one request at a time,
  and touches the DOM only when a number changed. The panel's content is a list of
  `[label, value]` rows (`rows`), so a new diagnostic is one more row there plus a field in
  `/memory`.
- The panel opens on CSS `:hover` (`semui-overrides.css`), so it opens - and keeps counting -
  while a cold KdTree load blocks the update thread.
- The chip is built in `TopMenu.memoryChip` (`ViewerGUI.fs`); with `-nomemory` it is not
  emitted at all.

The caches are process-wide stores, not model state, and the numbers matter most while a cold
KdTree load blocks the update thread - when nothing driven from the model can repaint. So this
is not an adaptive value, for the same reasons as [BusyIndicator.md](BusyIndicator.md#why-it-is-built-the-way-it-is).

Tests: `stats` in the KdTree store test (`src/Tests/ProfileAttributeExtractionTest.fs`, #874),
and `tests-ui/tests/memory-status.spec.ts`: the route; the panel's rows; a cold load counted
while `/memory` keeps answering and the panel is open; the top bar with no scene, a short and a
100-character scene name at 1920/1280/1024/800 px (no overflow, chip visible, name cut with the
whole path as tooltip, panel inside the window and above the docked panels); `-nomemory`.
