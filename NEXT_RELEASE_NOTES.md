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

- Memory: **a short chip in the top bar shows the process size; hovering it lists the loaded KdTrees and their size against the budget and the managed heap**, updated every 2 s and also while a cold KdTree load blocks the window; `-nomemory` turns it off. Top bar: **a long scene file name is cut with an ellipsis** (tooltip: the whole path) instead of pushing the scene name out of view (docs/MemoryStatus.md)
- Surface comparison: **surfaces are compared as they are drawn**, with their surface transformation, import pre-transform and SPICE binding (it ignored the pre-transform and the binding, so registered surfaces were compared unregistered; the coordinate system measurements now include the pre-transform too), and **large areas no longer exhaust memory**: vertices are filtered into the area while walking the KdTrees and at most 4000 distances are cast (a large area on a fine model: minutes and around 10 GB before, about half a minute now); the busy indicator shows while it computes (docs/SurfaceComparison.md)
