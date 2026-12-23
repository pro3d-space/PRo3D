# Hiding projected images

Two switches take projected images out of the 3D view without changing the projection
stack ([MultiImageProjection.md](MultiImageProjection.md)), like the eye icons of
annotations, surfaces and scene objects.

## One image: the eye in its stack row

Every row of the *Projection Stack* has an **eye** next to the drag handle. Click it and
that image is no longer projected; its name is dimmed and the eye is crossed out. It keeps
its place in the stack, so a click on the eye brings it back exactly where it was. The
other buttons of the row (↑ / ↓, drag, ✕, fly-to, selecting by the name) work as before.

- **Full Stack**: the hidden image is left out; where it covered others, the next visible
  image below it shows.
- **First in Stack**: the topmost *visible* image is projected.
- **Selected**: the selected image is projected even when it is hidden in the stack: you
  picked it explicitly.
- Hovering a hidden row does not project it, in any mode, and does not fade the other
  layers (its footprint outline and frustum are still shown).
- An annotation drawn now records only the visible stack images as the images it was
  drawn on (its *projected images* provenance), and none while all projections are hidden.
- Removing a hidden image from the stack forgets that it was hidden: added again, it is
  shown.

Hidden images are **saved with the scene** (key `projectedImagesHidden`, the file names,
like `projectedImagesStack`). Older releases ignore the key and project every stack image.

## All images: the eye in the stack header, or P

The eye at the right of the *Projection Stack* header switches **every projection** off:
nothing is projected, in every projection mode, hover previews included, as with an
*Image Opacity* of 0, but the opacity you set is kept. A hovered row still shows its
footprint outline and frustum, so you can see where an image would land. The header then says *all hidden*.
Click the eye again to show them.

**P** in the 3D view (without Ctrl) does the same and says on screen which way it switched
([KeyboardShortcuts.md](KeyboardShortcuts.md)).

This switch is **not saved**: an opened scene always shows its projections.

## For developers

- Model (`src/PRo3D.Core/ProjectedImageList-Model.fs`): `ProjectedImageListModel.hiddenInStack`
  (`HashSet<Guid>`, only stack ids), `projectionsHidden`, and `pendingHidden` (the scene's
  names until the library is imported). Messages `ToggleHiddenInStack`, `ToggleProjectionsHidden`.
- Both act in `ProjectedImageListModel.effectiveStack` only, so the stack texture array and
  the projector matrices (`ProjectedImagesListHelpers`), the coverage view and the focus fade
  stay aligned. `stackFocus` ignores a hidden image.
- Saving: `hiddenFileNames` (`GisApp-Model.fs`); loading: `restoreHidden` after
  `restoreStack` in `SceneLoader` (`src/PRo3D.Viewer/Scene.fs`).
- UI: `eyeIcon` / `stackPanel` in `src/PRo3D.GIS/ProjectedImageListApp.fs`; the P key in the
  `KeyDown` branch of `src/PRo3D.Viewer/Viewer/Viewer.fs`.
- Tests: `visibility` in `src/Tests/ProjectedImageStackTest.fs`; the save/load test in
  `src/Tests/Features/Section12_GisView.fs`.
