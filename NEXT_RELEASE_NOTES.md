# Next release notes

Release-note entries for changes merged since the last release, collected here until the next
release folds them into `PRODUCT_RELEASE_NOTES.md`.

- **Add** an entry here with every user-visible change, in the same change (PR) as the change
  itself, in the style of `PRODUCT_RELEASE_NOTES.md`: one bullet, area first, the effect for
  the user in bold, the issue/PR and the doc page in parentheses at the end.
- **Do not** add a section to `PRODUCT_RELEASE_NOTES.md` for unreleased work. The build parses
  every `##` heading there as a version (`Build.fs`, `ReleaseNotes.load`); an `## Unreleased`
  heading fails every build.
- **When releasing**, move the bullets below into the new version's section of
  `PRODUCT_RELEASE_NOTES.md`, write its one-line summary, and leave this file with the header
  and an empty list (docs/Build-Deploy-System.md).

## Pending

- Projected images: an **eye icon per Projection Stack row** hides that image without taking it off the stack, and the **eye in the stack header**, or **P** in the 3D view, hides all projections at once (like opacity 0) (docs/ProjectedImageVisibility.md)
- Picking: **a click on a part of a large OPC not picked before waits much less** - building a patch's triangles for its KdTree took 1-2.5 s and now takes about 0.1 s (1032 x 1032 test-data patch; same triangles, same picks). The log's `loading kd tree` line now times the whole load, tree file and triangles (docs/KdTrees.md)
- Picking: **fewer KdTree patches loaded per pick**: patches are tested front to back and the ones behind the nearest hit are skipped, so a cold pick no longer loads the far side of a body; results are unchanged (#927, ai/RENDERING.md)
- Picking: **surfaces with Flip Z are picked where they are drawn** - picking placed their patches elsewhere than the rendered surface once the surface was moved or rotated, so clicks on it could miss or skip patches. Rendering, shadows and picking now share one surface placement (`SurfaceTransformations.compose`) (ai/RENDERING.md)
