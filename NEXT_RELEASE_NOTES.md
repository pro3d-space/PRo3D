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

- Supporting profiles: **a polyline or ellipse and its generated profiles now go into a group of their own**, named after it, so long annotation lists stay readable; the new *Group* checkbox (on by default) in Properties and the drawing toolbar switches it off (#833, docs/SupportingProfiles.md)
- Annotation export: **new preset *Lineaments, per point (along + cross track)***: every annotation, one row per point, with all generated-profile columns, so lineaments and their cross-sections are in one table; the two-file *Lineaments* preset is unchanged (#833, docs/AnnotationExport-CSV.md)

