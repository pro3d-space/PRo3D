# TODOs (deferred follow-ups)

## CooTransformation cleanup follow-ups

- **Rename `SphericalCoo.altitude`.** The field's meaning depends on the body's
  `ConventionKind`:
  - `Planetographic` → height above the spheroid surface (the natural
    "altitude" interpretation).
  - `Ellipsoidal` → height above the tri-axial surface (same natural
    interpretation).
  - `Spherical` → **radial distance from body centre** (SPICE `reclat`
    convention), not a height above any surface.

  The current single-field name `altitude` is therefore a misnomer for the
  Spherical case. The semantics are documented at the type definition in
  `src/PRo3D.Base/CooTransformation.fs` and surfaced in the GUI via the
  per-body "Convention" row in `ViewerGUI.fs` / `ReferenceSystem.fs`, but the
  field name itself should be renamed at the next breaking-change pass.

  Candidates:
  - rename to `verticalCoord` / `r` / `radial` (generic, no semantic).
  - split into a discriminated union (`Altitude of double | Radius of
    double`) — most precise, but ripples through every caller that reads
    `sc.altitude`.

  Rippling scope: ~16 caller files currently read `.altitude` directly.
  Defer until we are ready to absorb that breaking change.

## Residue from the untested hera3d merge (commit b8b87a8d, 2026-01-07)

That commit ("First try to merge hera3d into develop - conflicts basically
resolved but untested", 194 files, single parent a7fc38bc) hand-reconciled
hera3d onto develop and was never run. The load-breaking regression it
introduced — `SnapshotAnimation.FromJson` flipped `Json.tryRead "CameraAnimation"`
→ `Json.read`, breaking bookmark/panorama snapshot loading — is fixed separately.
The JSON round-trip audit was otherwise clean; these are the remaining still-live
slips to clean up (none break file loading):

- **Remove the hardcoded HERA debug SPICE call in the viewer entry point.**
  `src/PRo3D.Viewer/Program.fs:164` runs
  `getRelState "HERA" "SUN" "MARS" (DateTime.Parse "2025-03-12T11:26:13.011Z") "HERA_AFC-1"`
  on every launch and discards the result. Debug residue; it sits inside `main`'s
  `try`, so at best it's noise, at worst it logs/throws on non-HERA setups. Delete it.
- **Dead `camera` binding in `CooTransformation.transformBody`.**
  `src/PRo3D.Base/GisModels.fs:440` computes `let camera = CameraView.ofTrafo t.Inverse`
  and immediately shadows it on line 441 with `CameraView.lookAt rel.pos V3d.Zero V3d.OOI`
  (so the first `camera` and `t.Inverse` are dead). Classic "kept both sides"
  merge smell — decide which is intended and drop the other.
- **Confirm (not clearly a bug): snapshot near/far recalculation was rerouted.**
  `src/PRo3D.Snapshots/Viewer/SnapshotGenerator.fs` — the old
  `NearFarRecalculation.Both/FarPlane/NoRecalculation` mode logic was commented out
  and replaced by the per-snapshot `nearFarPlane` path. Likely intended with the new
  `nearFarPlane` feature, but it silently drops the previous far-plane-only behavior;
  confirm no batch flow relied on it.
- (Already fixed since, no action) The duplicate `defaultDashboard` binding that
  forced `DashboardModes.gis` was corrected to `DashboardModes.m2020`
  (`InitialViewerModel.fs:73`).

## Small-body bearing / pitch overlay

The text overlay (`ViewerGUI.fs:132+`) currently shows `n/a` for bearing
and pitch when the active planet is a small body (per
`CooTransformation.isSmallBody`). The underlying math is wrong on
irregular small bodies for two reasons; suppressing the readouts is the
interim "better nothing than crap" workaround.

1. **`ReferenceSystem.northVector`** (`ReferenceSystem.fs:77-79`) builds
   `east = V3d.OOI.Cross(up)` — i.e. it assumes world +Z is the body's
   spin pole / north pole. For Earth/Mars this matches the IAU
   convention. For Dimorphos in `DIMORPHOS_SHM` (= DARTSOC, the frame
   the loaded SPC OBJs live in) the spin pole is **−Z**, so the derived
   "north" points 180° wrong. See `plans/archive/sbmtImport.md` "Coordinate frame
   knowledge" for the proof.
2. **`AnnotationHelpers.pitch`** (`AnnotationHelpers.fs:44`) measures
   forward-direction angle against `Plane3d(up.Normalized, 0.0)` — a
   plane through the *world* origin, not the camera position. For a
   planet-scale body the camera is at the surface so this approximates
   horizon; for a 170 m asteroid where the camera sits a body-radius
   away, the global-plane reading is meaningless.

Fix sketch:
- Make `northVector` take the body's spin-pole direction explicitly
  (resolved from PCK / SPICE, or via a small lookup keyed on `Planet`).
  Add a singularity fallback for camera positions near the pole.
- Recompute pitch against a tangent plane at the camera location
  (`Plane3d(up.Normalized, camera.Location)`), not through origin.
- Re-enable the overlay rows for small bodies once both are in.

## Sidecars without geometry cannot project

- **Let a sidecar without SUN_POS / EARTPOS / SC_QUAT / TRG_POS parse.** A
  sidecar that carries DATE-OBS and INSTRUME but none of the position/attitude
  headers is rejected by `Tiff_Mbi_Json.tryParseMbiValue`
  (`src/PRo3D.Core/InstrumentMetadata.fs`), so its image fails with "no usable
  mbi sidecar", in every projection method. Projection Method = Spice needs only the time and the
  instrument (pose from the kernels), so these images could project.
  Make the geometry fields optional in `Mbi` (or zero, as already handled for
  SC_QUAT/TRG_POS by `StacSearch.pointingProblem`), and keep MbiBased /
  MbiAttitudeSpiceRange reporting what is missing. Check every consumer of
  `sunPos`/`earthPos` (lighting, sun incidence, filters) for the absent case.
  Reproduce with `src/Tests/StacProjectionLiveTest.fs` (`--stac-live`): it
  reports which fields are missing (`mbi json lacks required field(s): ...`).

## Show the loaded kernel's coverage (Image Search, GIS tab)

- The 1000-checks problem itself is fixed (features/stac-live-check): with the
  SPICE methods every item of the Date range is pre-checked from its catalog
  entry, without downloads (docs/StacImageSearch.md, "Checking before
  downloading"). Still open, and failsafe (any error: no coverage shown, nothing
  narrowed), in a file of its own: read the loaded meta-kernel's coverage of the
  spacecraft relative to the scene body (SPK) and of its attitude (CK) -- a small
  managed DAF reader (each SPK/CK segment summary carries body/frame and start/end
  ET), no native change needed -- and
  - say it on the status line ("kernel covers until <date>; N images are
    later") instead of the bare "no SPICE coverage" count,
  - show it next to the loaded kernel (GIS tab),
  - intersect the catalog query's time range with it, so the listing does not
    page through items no check can place (the pre-check rejects them cheaply,
    but the pages still have to be fetched).
