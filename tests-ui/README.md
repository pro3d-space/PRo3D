# tests-ui — Playwright end-to-end tests for the PRo3D UI

Drives the **real PRo3D viewer** (real GPU, real OPC data, real SPICE) through
its browser UI and verifies behavior by DOM state and by **screenshots of the
rendered 3D view**. This is how UI- and rendering-level changes get verified
without a human clicking through the app — if you changed viewer behavior,
run (or write) a spec here rather than declaring victory from a green build.

Machine-local by design: the tests need a GPU and local datasets, so they are
not part of CI. They are cheap to run during development (~20 s per spec once
the shader cache is warm).

## Running

From the repository root, `runUiTests.cmd` / `runUiTests.sh` builds the viewer and
pro3d-tool in Release, installs the npm dependencies if needed and runs every spec
(extra args go to Playwright, e.g. `runUiTests.cmd projection-e2e`);
`runFullTests` runs the Expecto suite first. By hand:

```
cd tests-ui
npm install                       # once
npx playwright install chromium   # once

# data comes from a PRo3D.Resources.TestData checkout
$env:PRO3D_TEST_DATA = "C:\path\to\PRo3D.Resources.TestData"
$env:PRO3D_SPICE_KERNELS = "C:\path\to\spice"   # matching the frames' epoch, see below
npx playwright test                       # all specs
npx playwright test tests/stack-ui.spec.ts

npm run test:projection                   # projection end to end, see below
```

| Env var | Meaning | Default |
|---|---|---|
| `PRO3D_EXE` | viewer binary | `../bin/Release/net9.0/PRo3D.Viewer.exe` |
| `PRO3D_TEST_DATA` | PRo3D.Resources.TestData checkout; the specs use `HERA/Dimorphos_opc` | — (required unless the two below are set) |
| `PRO3D_SCENE` | `.pro3d` scene to load (`""` = empty PRo3D) | the test-data scene template, with its paths rewritten to the checkout and `PRO3D_SPICE_KERNELS` |
| `PRO3D_IMAGE_DIR` | image folder for import-driven specs | `HERA/Dimorphos_opc/AFC_2027-03-21` in the test data |
| `PRO3D_PORT` | HTTP port for the viewer | 54321 |
| `PRO3D_SELECT_IMAGE` / `PRO3D_STACK_IMAGES` | specific images for the projection specs | first library row |
| `PRO3D_AFC_DIR` | AFC frames with sidecars for `looking-at-dimorphos` | `PRO3D_IMAGE_DIR` |
| `PRO3D_SPICE_KERNELS` | SPICE kernel tree, written into the scene and handed to `pro3d-tool` | — |
| `PRO3D_E2E_OPCS` | OPC directories for `projection-e2e`, `;`-separated | the test-data Dimorphos |
| `PRO3D_E2E_SCENE_TEMPLATE` | scene `projection-e2e` derives its own from | the test-data scene template |
| `PRO3D_E2E_DATE` / `PRO3D_E2E_EPOCH` | observation for `projection-e2e` | 2027-03-21 / 20:00:00 |
| `PRO3D_E2E_SCENE_EPOCH` | scene time for its cross-epoch fly-to case | 14:00:00 |
| `PRO3D_PYTHON` | interpreter with numpy, for the data generator | `python` |
| `PRO3D_MAP_EXE` | standalone map projection app for `map-projection` | `../bin/Release/net9.0/PRo3D.MapProjection.Standalone.exe` |
| `PRO3D_DOC_SHOTS` | `1` also writes the screenshots a spec takes into the documentation (`ellipse-annotation` → the manual's `pics`) | unset |

Current specs:

| spec | what it proves |
|---|---|
| `projection-e2e` | **the projection is correct**: generates a frame of the OPC with its sidecar, projects it through the UI, and requires the render to reproduce it (details below) |
| `projection-smoke` | import → stack → the projection visibly lands on the surface |
| `image-inspector` | the Image Inspector panel (docs/ImageInspector.md): its render reproduces the selected frame with the identity beating every mirror/rotation (panel and projection agree); hovering an on-body pixel reports a surface hit and draws the 3D marker, a space corner reports none; Ctrl-hovering the 3D view puts the cyan crosshair into the panel |
| `stack-ui` | add/toggle/reorder/remove through the GIS tab |
| `hover-flyto` | hover preview + footprint, exact reversion, fly-to camera move |
| `looking-at-dimorphos` | fly-to lands looking at the body, at the size the sidecar's range predicts |
| `window-layouts` | window layouts (docs/WindowLayouts.md): built-in layouts, close/reopen, reload and restart restore, the layout library, the sidecar beside saved scenes (a failing sidecar never fails the save), the offer when opening a scene with another layout, broken layout files reported to the user, popouts. Each case uses its own `PRO3D_LAYOUT_DIR` |
| `cross-section-curtain` | Create cross section clips the surface; the curtain renders in its base color without an image; the (stubbed) open dialog, cancel, remove and a typed path each put the right image, or none, on the curtain |
| `map-projection` | the map projection panel (#772, docs/MapProjectionView.md): the standalone `PRo3D.MapProjection.Standalone.exe` draws the synthetic annotations (`fixtures/map-projection-annotations.pro3d.ann`) and the graticule where the projection puts it, dragging moves the map by the drag, polar north puts the prime meridian below the pole, a planet gets a map with the camera marker, a scene without a body gets the hint; PRo3D's `?page=mapprojection` shows the same map. Needs `dotnet build src/PRo3D.MapProjection.Standalone -c Release` |
| `scene-body-from-opc` | the first OPC names its body (#894, docs/SceneBody.md): an empty PRo3D, one OPC through *Import OPCs*, and the overlay shows Dimorphos with the message saying why -- the test data's OPC by its product name (`..._dimo_...`), the HERA V4 global OPC by its FITS TARGET (with `PRO3D_V4_OPCS`) |
| `scene-body` | the planet and the GIS observed body are one setting (#758): a GIS-only scene gets its planet on load and map view navigates; a J2000 scene loads unchanged and switches to body-fixed on request; picking the planet sets up the GIS |
| `ellipse-annotation` | an AxisEllipse drawn on Dimorphos really is an ellipse *on the terrain*: the drawn curve is read back out of the render and fitted, which the manual's old body-less figure fails by 5x; the outline is closed and 201 points long; and with no reference body the ellipse entries are greyed out with their reason. Produces the manual's ellipse figure |
| `annotation-profile-export` | the multi-attribute profile export (docs/MultiAttributeProfile.md): a sky-projected Line drawn on Dimorphos through the UI, exported with the Profile preset plus *Surface properties*; the CSV must have more than 10 rows, every per-vertex layer filled on every row and varying along the line, SPICE lat/lon for Dimorphos, and `0 < groundDistance <= distance` (#830). Produces the doc's screenshots under `PRO3D_DOC_SHOTS=1` |
| `supporting-profiles` | supporting profiles (docs/SupportingProfiles.md, #833) on Dimorphos through the UI: an AxisEllipse and a Sky polyline, *Properties → Supporting Profiles → Generate* for each; then the *Craters* export (one crater row, and in `craters_profiles.csv` its four compass profiles per point with `parentKey`, directions, azimuths, `distance` from 0, varying `alt`) and a *Lineaments* export (the polyline as the one lineament, its profiles one spacing apart in `lineaments_profiles.csv`, about the requested length). A second test ticks *Lineament profiles* and *Crater profiles* in the toolbar (found by their tooltips) and checks that finishing a polyline and an ellipse creates their profiles with no button pressed |
| `busy-indicator` | the busy indicator (docs/BusyIndicator.md) reports a stall *while* it is happening. The stall is a switch to ArcBall, which picks the centre ray against every surface synchronously — ~4 s on the Dimorphos data, cold. Through it, `/busy` keeps answering within 27 ms (so it is not behind `app.lock`) and the client-side overlay counts up `camera 0.1s … 3.9s`, then clears. An OPC import covers a second label. Also checks the idle contract, that the pill is click-through, and that `-nobusy` leaves nothing behind. Launches with `-busyms 1` |
| `memory-status` | the memory chip (docs/MemoryStatus.md): `/memory` answers with sane numbers and the hover panel lists them; the ArcBall switch's cold KdTree load is counted while `/memory` keeps answering and the panel is open; the top bar with no scene, a short and a 100-character scene name at 1920/1280/1024/800 px - main row never overflows, chip fully visible, long name cut with the whole path as tooltip, panel inside the window and above the docked panels; `-nomemory` leaves no chip and keeps the scene name at the right edge. Screenshots in `artifacts/memory-status/` |
| `annotation-fill` | a filled annotation lies on the terrain (#841, docs/AnnotationFill.md): a sky-projected Polygon drawn on Dimorphos with *Fill* on tints more than 90 % of the pixels inside its outline -- including the bulge of the body above the plane of its corners, which the old flat fill sheet lay under -- and leaves the terrain outside it alone |
| `screenshot` | the *Screenshots* panel saves the main view (docs/Screenshots.md): with a render page, the full GUI and the instrument view live, the panel's camera button writes a 500 x 500 PNG (`--screenshotDirectory`) that matches a server screenshot of the main view, while the instrument view's control renders a different picture |
| `keyboard-undo` | Ctrl+Z / Ctrl+Y from anywhere and Delete on the annotation pages (docs/KeyboardShortcuts.md, docs/AnnotationDeletion.md): two Sky lines on Dimorphos; Delete in the *Surfaces* panel deletes none, in *Properties* and in the focused 3D view the selected one, Ctrl+Z restores it; Ctrl+Z / Ctrl+Y in the *properties* panel undo and redo one, and Ctrl+Shift+Z redoes too; Ctrl+Z inside the toolbar's number field undoes no annotation, outside it on the top-level page it undoes; with the render control focused by hovering, Ctrl+Z undoes exactly one (the render control's keydown bubbles to its page body and must not undo twice). Focus is asserted before every press |
| `annotation-metadata` | annotation metadata (#887, docs/AnnotationMetadata.md) on Dimorphos: the first AFC frame on the projection stack, flown to; a Sky line drawn in its footprint lists that frame under *Images Used*. Keys in the 3D view, the draw tool still active (draw, rate, draw on): 2 rates the line just drawn, a C2 bubble appears beside it and fades, C opens the comment dialog beside the annotation with its text field focused, Enter saves and gives the keys back. *Properties* shows confidence, comment, shape model and image; the default CSV export carries `confidence`, `comment` (a comma and quotes intact), `shapeModel`, `shapeModelVersion`, `shapeModelCredit` and `projectedImages`. Needs `PRO3D_SPICE_KERNELS` |
| `height-reference-docshots` | every place PRo3D shows a height (docs/HeightReference.md, #866) on Dimorphos: the HUD label, *Coordinate System*, *Under Cursor* (incl. the OPC layers), *Measurements*, *Color by Category*, *Curtain Settings* and the export window; each label must carry its tooltip, whose text is drawn into the shot as a numbered callout. Writes the shots and a mosaic to `artifacts/height-reference/` |
| `vertex-insertion` | adding points to an annotation (#639, docs/AnnotationVertexEditing.md) on Dimorphos: a Sky polyline at 16 m sampling; in *Edit annotation* walking the cursor along the line, Ctrl held, a sample turns blue within a few pixels of it and nowhere between; Ctrl+click between two samples picks a new point up (green rubber band to both neighbours), the drop adds it and the line runs through it; Esc after a pick-up adds nothing, Ctrl+Z takes an added point back; Ctrl+click on a blue sample adds a handle on it and leaves the drawn line as it was |

### `projection-e2e` — generate, project, compare

The regression test for image projection. Per OPC it:

1. runs `scripts/make-projection-test-data.py`, which renders one HERA/AFC-1
   frame with `pro3d-tool simulate-image --write-mbi` (the sidecar describes the
   camera the render actually used) and writes a scene set up for projection;
2. opens that scene, imports the frame, sets *Orientation Source* MBI and
   *Transfer Function* off, flies to the frame and adds it to the stack;
3. requires the render to reproduce the frame (`registration` in `src/image.ts`):
   correlation > 0.9 at zero shift, the peak within 2 px of zero shift, the
   identity beating every mirror/rotation, gray staying gray — and > 90 %
   coverage from the shader's own coverage view with < 2 % spill.

It runs twice: once with the scene already at the frame's epoch, and once with
the scene 6 h earlier (`PRO3D_E2E_SCENE_EPOCH`, default 14:00), where fly-to has to
move the scene time to the frame's epoch *before* computing the camera — the other
order leaves the body rotated half a turn out from under it. Both run again with the
scene set up the single-body way (docs/SceneBody.md): the observed body in its fixed
frame, the surface not bound in the GIS Surfaces list, no planet saved -- the frame has
to land through the inherited scene body in a body-fixed world. About two minutes on a
warm shader cache; generated data, screenshots and the measured numbers land in
`artifacts/e2e/<label>/` and the test output.

Prerequisites beyond the other specs: a Release build of **`PRo3D.Tool`** as
well as the viewer (`bin/Release/net9.0/PRo3D.Tool.exe`), Python with numpy,
and a kernel tree **matching the default epoch**:
it was chosen against `hera_plan_v182_20260820`, and ESA's plan kernels move
HERA's future trajectory between releases — with an older plan the generator
fails with "the body does not appear in the frame". Set `PRO3D_SPICE_KERNELS`
(or change `PRO3D_E2E_EPOCH`).

## How it works — read this before writing a spec

**Launching** (`src/pro3d.ts`): the viewer runs with `--server` (no Aardium
window) and `--scene`. Server mode blocks on `Console.Read()` — the launcher
keeps stdin an **open pipe**; with stdin at EOF the app exits immediately.
Closing stdin is also how `stop()` shuts it down cleanly.

**Panels are pages.** Every docking panel is its own aardvark.media page:
`http://localhost:<port>/?page=render`, `?page=gis`, … Open them as separate
Playwright pages in one browser context — they share the server-side app
state, so clicking in the GIS page changes what the render page shows. No
golden-layout iframe navigation needed.

**Native dialogs are stubbed.** File/directory pickers go through
`top.aardvark.dialog.showOpenDialog` (an Electron API that does not exist in
plain Chromium). Inject a stub before clicking the button:

```js
await gis.evaluate(`(() => {
  window.aardvark = window.aardvark || {};
  window.aardvark.dialog = { showOpenDialog: () =>
    Promise.resolve({ canceled: false, filePaths: ["C:/data/images"] }) };
})()`);
```

The chosen paths flow back through `aardvark.processEvent(..., 'onchoose', …)`
which works in any browser.

**Click via single-shot DOM `evaluate`, not Playwright locators-with-actions.**
The incremental UI re-renders elements often enough that Playwright's
actionability retry loop (scroll/stability checks) can starve indefinitely.
Find the element inside one `page.evaluate` and call `.click()` /
`dispatchEvent` directly (see `clickRowIcon` in the specs). Prefer matching
the row that *contains* the target icon over sibling-walking from a text
node. Hover handlers are triggered with
`el.dispatchEvent(new MouseEvent("mouseenter"))`.

**Judging the 3D view = screenshots + pixel math** (`src/image.ts`):

- `streamLive(buf)` — the server renders its AARDVARK loading splash INTO the
  stream (bright logo, pure black background); the live viewer clears to dark
  gray `#2A2A2A`. Never trust a frame before `streamLive` is true — the splash
  fools any naive brightness check.
- `litFraction(buf)` — fraction of lit pixels in the *central* region only:
  the false-color legend (left edge) and the HUD text (top left) are DOM
  overlays that count as "content" otherwise.
- Then wait for two consecutive near-identical frames (`diffPng < 0.1 %`) so
  OPC/LoD streaming has settled — an *empty* view is perfectly "stable", which
  is why the lit gate must come first.
- Assertions compare before/after screenshots (`diffPng`), with baselines
  captured **after** any step that adds overlays (importing images shows the
  false-color legend; a baseline from before pollutes every diff).

**Shader-cache cold starts.** Any textual change to a composed surface shader
changes the effect id; the ~300 KB surface program then compiles from scratch
on the next app start — **surfaces are simply absent for up to minutes, with
zero log output**. The gates above absorb this (they wait up to 10 min), but
budget for it: give specs `test.setTimeout(15 * 60_000)` and don't conclude
"my shader broke rendering" from an early empty screenshot. Subsequent runs
are fast.

**Probes** (`src/probe-*.ts`, run with `npx tsx src/<probe>.ts`) are one-shot
diagnostic scripts using the same launcher — for dumping DOM structure, taking
ad-hoc screenshots, or capturing the documentation image set
(`probe-docs-shots.ts` regenerates `docs/images/multiProjection-*.png`).
Two `tsx` quirks: pass `page.evaluate` code as **strings** (tsx's transform
injects an `__name` helper that doesn't exist in the page), and remember
probes bypass Playwright's reporting entirely.

## Writing a new spec — checklist

1. Launch once per file (`beforeAll` / `afterAll` with `launchPro3d`).
2. Open the panels you need as pages; stub dialogs before clicking import.
3. Gate every render-view screenshot on `streamLive` + `litFraction`, then
   frame stability; capture baselines after overlay-adding steps.
4. Interact via single-shot `evaluate` clicks; poll DOM state with
   `expect.poll` (updates arrive asynchronously while the app re-renders).
5. Keep data paths behind `PRO3D_*` env vars with sensible local defaults.
6. When a spec fails, look at the artifacts before theorizing:
   `artifacts/*.png`, `test-results/**/test-failed-*.png`, and the app log
   `pro3d.log` (in this directory; the latest launch only) or, for any earlier
   launch of the run, `artifacts/logs/pro3d-<start time>.log`. A render view
   stuck on the loading splash is a hang or a crash, not slowness: check the log
   and take a thread dump of the viewer (`dotnet-stack report -p <pid>`).
