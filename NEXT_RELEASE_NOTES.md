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

- Surfaces: **Primary Texture Channel and Secondary Texture Channel** in the surface properties choose which channel of a multi-channel (EXR) layer is shown, by index (0, 1, 2, … as the layer has; for vector layers usually X, Y, Z), e.g. of a normal or gravity vector, instead of always the first; `-` and greyed out for single-channel and DDS/TIFF layers, reset when the layer changes, saved with the scene (docs/TextureChannels.md)
