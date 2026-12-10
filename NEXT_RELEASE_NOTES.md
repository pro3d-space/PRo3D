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
- Projected images / Image Search (STAC): **a sidecar that cannot be used now says which fields it lacks** (e.g. `mbi json lacks required field(s): SUN_POSX/Y/Z, TRG_POSX/Y/Z`) instead of listing every required field (docs/StacImageSearch.md)
- Image Search (STAC): **with Orientation Source SPICE, every image of the Date range is checked, not only the newest 1000, and nothing is downloaded for an image that does not show the point** -- the check uses the catalog's time and instrument; only the images that show the point download their sidecars. Before, a kernel whose coverage ended before the newest 1000 images left the list empty ("no SPICE coverage") although older images in the range would have shown the point. The status line shows the progress (listing, checking pointing); the time range's listing is reused for the next points for 10 minutes, and a new pick stops it between pages (docs/StacImageSearch.md#checking-before-downloading)
