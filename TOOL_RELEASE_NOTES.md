## 0.7.2
- `unproject` shows its progress on one line instead of a log line per row: rows done, hits, no-hits and other failures, elapsed time and time left. On a terminal the line updates in place; redirected to a file it is written every 10 %. Rows that did not resolve are summarised once at the end, per status, with the first line numbers and the reasons. The output table and the exit code are unchanged. See docs/Pro3DTool-Unproject.md

## 0.7.1
- fix — the image size is read from the image itself (from the header, for a TIFF) when there is no `<image>.json` statistics sidecar, as for AFC images delivered with only the image and its `.mbi.json`. In 0.7.0 every row of such an image came back `no-pointing` ("the sidecar does not declare the image size")

## 0.7.0
Brings the tool's cameras in line with the PRo3D 6.4 viewer. **AFC results differ from 0.6.x**. Re-run AFC work done with earlier versions.

- **AFC image rows are flipped** (`unproject`, `sun-angles`, `sample-layers`, `simulate-image`). The instrument kernel puts AFC pixel (0,0) at the lower-left corner, so a file that stores line 0 first is stored bottom-up. Up to 0.6.1 the tools treated it as top-down, which mirrored every AFC pixel vertically: in `unproject`, pixel (x, y) of an H-row frame landed where (x, H−1−y) belongs. `simulate-image` now writes AFC frames in the instrument's row order. ASPECT and HyperScout are unchanged
- **`--method spice` changed meaning**: it is now SPICE only, meaning the SPK position and the instrument's own frame (CK × frames kernel), not aimed. The old behaviour (SPICE position and spacecraft attitude, turned onto the target) is now `--method spice-aimed`. If the loaded frames kernel names the AFC axes differently from the instrument kernel's pixel layout, the tool falls back to the nearest axis relabelling and says so once per instrument
- `--method mbi-spice-range` (`unproject`, `sun-angles`, `sample-layers`): uses the sidecar's `SC_QUAT` attitude with the target on the boresight at the SPICE range, for sidecars without `TRG_POS`. The default stays `mbi`. A zero `TRG_POS` or `SC_QUAT` is now an error naming the field rather than an empty result
- `simulate-image --mbi … --method mbi-spice-position`: uses `SC_QUAT` at the SPICE spacecraft position, not re-aimed
- The projector is expressed relative to the surface's own SPICE body (`--body`). The camera no longer depends on an observer, so `unproject --observer` is still accepted but has no effect
- fix — `.mbi.json` sidecars are now found for `.tiff` images and for image names with an instrument suffix; previously such rows came back `no-image`
- fix — HyperScout field of view from the instrument kernel's paraxial field, 15.5° × 8.3° (was 15.24° × 8.09°). TIRI images are now accepted (13.3° × 10°), but their image axes are not yet validated against a real image
- fix — one lock around all SPICE calls (crash `SPICE(BADSUBSCRIPT)` in `trcpkg`)

## 0.6.1
- fix — `render-view`: an OPC given a `trafo` lost its cast shadows or got coarse ones. The shadow map's bounds applied the trafo twice, so they covered the wrong region: Didymos placed 1.15 km from Dimorphos widened them to about twice the size, and an OPC moved by kilometres was outside them and cast no shadows at all. OPCs without a trafo were not affected
- The shadow bias of `render-view` and `render-bookmarks` comes from the scene's viewer configuration (*Shadow Bias (texels)*, default 1.5 as in 0.6.0); `render-view` uses the default

## 0.6.0
- `render-bookmarks` — new verb: opens a `.pro3d` scene headlessly and renders its plain bookmarks to PNG as the viewer shows them. Select by name, `*` / `?` wildcards or GUID; a JSON job file can hold several passes; writes a `renders.json` manifest. `--lod-level n` fixes the OPC level of detail to depth `n`. See docs/Pro3DTool-RenderBookmarks.md
- `render-view` — new verb: renders OPCs without a scene file, each placed by a 4×4 transformation, from explicitly given cameras (location, forward, up, horizontal field of view), optionally lit by a given sun position with or without cast shadows. Input is a JSON job; the tool itself uses no SPICE. Validated against comet-toolbox, simulate-image and a ray-cast of the kernels' DSK. See docs/Pro3DTool-RenderView.md
- Both verbs are built on the new `PRo3D.SceneRender` library, which can also be used in-process. pro3d-tool now references the viewer, so the package is larger (about 86 MB)
- fix — HERA AFC-1/AFC-2 now use the instrument kernel's 5.5° field of view (was a hardcoded 5.5307°, 0.56% too wide; #801). This affects every verb that builds an AFC camera: `simulate-image` draws the body 1.1% larger in area than before, and `sun-angles`, `unproject` and `sample-layers` map AFC pixels 0.56% closer to the image centre. AFC frames simulated by earlier versions were rendered with the old value
- fix — sun shadows in `render-view` and `render-bookmarks` (the viewer's shadow pass) no longer speckle sunlit surfaces with acne: the shadow bias now scales with the shadow map's texel size instead of a fixed 3 cm
- fix — `unproject` and the occlusion test of `sample-layers` missed triangles with edges below about 3.2e-4 file units, i.e. facets finer than about 30 cm in a shape model in kilometres (such as the 5 cm DART Dimorphos patch). See docs/KdTrees.md

## 0.5.0
First release on NuGet since 0.2.0: 0.3.0 and 0.4.0 below were never published, so this is the first package containing `unproject`, `simulate-image` and the `kdtree` fixes.

- `sample-layers` — new verb: assembles observations from several instruments onto a body, keyed by shape-model vertex. For every OPC vertex and every image it decides whether the image sees it (in frame, facing, not occluded by the terrain), where it lands in the image, the incidence/emission/phase angles, and every band's value at the nearest pixel. Writes `vertices.csv`, one CSV per image, one CSV per requested OPC layer (`--attributes`, default `Slope`) and a `manifest.json` with epochs, instruments and band wavelengths. Reads AFC PNGs, ASPECT 2B per-band TIFFs and HyperScout 1B stacked TIFFs as delivered. Needs SPICE kernels and kd-trees; no GPU
- `simulate-image` — `--product` writes HyperScout (one 25-plane float `_Stacked.tif`) and ASPECT (37 single-band float TIFFs) in their delivered layout, with a synthetic spectrum so that bands differ; without it these instruments render a PNG at their product size
- `simulate-image` — `--aim <body>` turns the planned boresight onto a body, keeping the planned roll. An aimed frame is not the planned observation: every aimed render warns, and its sidecar carries `PRO3DAIM`
- `simulate-image` — the camera takes position, pointing and roll from the kernels' attitude for the instrument frame (the planned attitude with `hera_plan.tm`) instead of a look-at convention; the image-axis convention is per instrument. `--observer` defaults to the spacecraft carrying `--instrument` (MILANI for ASPECT)
- `simulate-image` — `--write-mbi` writes an `.mbi.json` describing the exact render camera, verified against the viewer's own reader; `--mbi` renders the camera an existing image's sidecar describes; `--project` renders an image through PRo3D's projection shader (`--project-shader single|stack`); `--texture-layer` and `--texture-only` render a chosen OPC texture layer
- fix — `sun-angles` and `simulate-image` could hang when their GL runtime had been created on another thread (seen when called from a host such as the test suite; the command line was not affected)

## 0.4.0
- `simulate-image` — new verb: renders a simulated instrument image of a body at a SPICE time (spacecraft position from SPK, look-at pointing, instrument frustum). Lommel-Seeliger + 5% Lambert photometry per the measured Dimorphos behaviour (Li et al. 2024), procedural value-noise micro-structure via normal perturbation, cast shadows from an orthographic sun depth map, deterministic auto-exposure to an 8-bit greyscale PNG. `--deshade` (off by default, the correction is approximate) fits and divides out the illumination baked into the OPC texture and uses it as albedo, with constant-albedo fallback where the mosaic is shadowed or unobserved. `--distance` overrides the camera range along the SPICE direction for close-ups and layer-by-layer validation (`--micro-amplitude 0 --no-shadows`, then re-enable one layer at a time)

## 0.3.0
- `unproject` — converts a table of `image, x, y` rows into body-fixed surface coordinates by unprojecting each pixel through its instrument camera and intersecting the shape model. Output keeps one row per input row, in input order, with the input's own columns carried through, plus x/y/z, lat/lon/alt, range, and one column per per-vertex attribute layer the OPC carries. Needs SPICE kernels and pre-built kd-trees; no GPU
- `unproject` — the observing spacecraft is derived per image from its instrument, so one input file may mix AFC (Hera) and ASPECT (Milani) images; `--observer` overrides it
- `unproject` — `--pixel-convention image|fits` declares how the input addresses pixels (0-based top-left, or 1-based bottom-left). It cannot be inferred from the imagery, so it is declared and echoed in the log
- `kdtree` — `--degreesofparallelism` now treats `0` (the default, i.e. the option unspecified) and `-1` as "use all available cores"; `1` is single threaded. Previously `0` meant single threaded, which `1` already covered, and made sequential the accidental default. Reported by a tester
- docs — corrected the `kdtree` option spellings: the options are lower-case (`--skippatchvalidation`, `--ignoremasterkdtree`, `--degreesofparallelism`), and the camel-case forms the docs previously showed are rejected

## 0.2.0
Published from the `unproject` branch ahead of the merge, so it is a partial release: it
contains the `unproject` verb but none of the `kdtree` changes listed under 0.3.0. Prefer
0.3.0, which is the first release containing both.

## 0.1.0
First release of `pro3d-tool`, which supersedes `opc-tool`.

- `kdtree` — validates OPC directories and generates KdTrees. Carried over from `opc-tool` with unchanged option names, so `opc-tool <options> <dir>` becomes `pro3d-tool kdtree <options> <dir>`. Needs no GPU and no display
- `kdtree` — fixes an inverted guard inherited from `opc-tool`: patch validation ran only when `--skippatchvalidation` was passed, and `--generatedds` could never produce a DDS file because the conversion was skipped precisely when it was requested
- `sun-angles` — writes per-pixel incidence, emission and phase angles for instrument images as single-band float32 TIFFs in radians, pixel-aligned to the source image, with NaN as nodata and a JSON provenance sidecar. Batch by default over a folder of images
- `sun-angles` — `--false-color` additionally writes one PNG per angle, using the same colour ramp as PRo3D.ProjectionTestbed so results are directly comparable
- `sun-angles` — SPICE kernels come from `--kernel-root` or `$PRO3D_SPICE_KERNELS`; there is no implicit default, so it fails when no kernel tree is given rather than computing geometry from kernels the caller did not choose
