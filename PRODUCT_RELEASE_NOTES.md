## 6.5.1
The channel shown for a multi-channel (EXR) surface layer can be chosen (primary and secondary texture).

- Surfaces: **Primary Texture Channel and Secondary Texture Channel** in the surface properties choose which channel of a multi-channel (EXR) layer is shown, by index (0, 1, 2, … as the layer has; for vector layers usually X, Y, Z), e.g. of a normal or gravity vector, instead of always the first; `-` and greyed out for single-channel and DDS/TIFF layers, reset when the layer changes, saved with the scene (docs/TextureChannels.md)

## 6.5.0
The Projected Images panel is organised in four tabs; the selected image can be shown beside the main view.

- Projected Images panel: **four tabs instead of a column of sections**: *Selected Image*, *Settings* (projection and instrument settings), *Images* (filters, image library, image search) and *Projected Images* (the stack); the arrow on *Selected Image* **shows the selected image in the main view, beside the panel**, so it stays in sight while you work in the other tabs (docs/ProjectedImagesPanel.md)

## 6.4.14
Picking on large OPCs is much faster; projected images can be hidden one by one or all at once (P).

- Projected images: an **eye icon per Projection Stack row** hides that image without taking it off the stack, and the **eye in the stack header**, or **P** in the 3D view, hides all projections at once (like opacity 0) (#944, docs/ProjectedImageVisibility.md)
- Picking: **a click on a part of a large OPC not picked before waits much less** - building a patch's triangles for its KdTree took 1-2.5 s and now takes about 0.1 s (1032 x 1032 test-data patch; same triangles, same picks). The log's `loading kd tree` line now times the whole load, tree file and triangles (#945, docs/KdTrees.md)
- Picking: **fewer KdTree patches loaded per pick**: patches are tested front to back and the ones behind the nearest hit are skipped, so a cold pick no longer loads the far side of a body; results are unchanged (#945, ai/RENDERING.md)
- Picking: **surfaces with Flip Z are picked where they are drawn** - picking placed their patches elsewhere than the rendered surface once the surface was moved or rotated, so clicks on it could miss or skip patches. Rendering, shadows and picking now share one surface placement (`SurfaceTransformations.compose`) (#945, ai/RENDERING.md)

## 6.4.13
Image Search checks every image of the Date range without downloading first, with progress; color legends in one dock.

- Image Search (STAC): **with Orientation Source SPICE, every image of the Date range is checked, not only the newest 1000, and nothing is downloaded for an image that does not show the point** -- the check uses the catalog's time and instrument; only the images that show the point download their sidecars. Before, a kernel whose coverage ended before the newest 1000 images left the list empty ("no SPICE coverage") although older images in the range would have shown the point. The status line shows the progress (listing, checking pointing); the time range's listing is reused for the next points for 10 minutes, and a new pick stops it between pages (#942, docs/StacImageSearch.md#checking-before-downloading)
- Projected images / Image Search (STAC): **a sidecar that cannot be used now says which fields it lacks** (e.g. `mbi json lacks required field(s): SUN_POSX/Y/Z, TRG_POSX/Y/Z`) instead of listing every required field (docs/StacImageSearch.md)
- Color legends: **the legends of the main view sit side by side in one dock in the bottom-left corner**, each with a header; a legend can be closed from the view (× in its header) and neighbouring legends swapped (⇄), the order is saved with the scene; new legend for the surface color map (Ramp with a secondary texture) (#846, docs/ColorLegends.md)

## 6.4.12
Supporting profiles are grouped with their polyline or ellipse; new per-point Lineaments export preset.

- Supporting profiles: **a polyline or ellipse and its generated profiles now go into a group of their own**, named after it, so long annotation lists stay readable; the new *Group* checkbox (on by default) in Properties and the drawing toolbar switches it off (#833, docs/SupportingProfiles.md)
- Annotation export: **new preset *Lineaments, per point (along + cross track)***: every annotation, one row per point, with all generated-profile columns, so lineaments and their cross-sections are in one table; the two-file *Lineaments* preset is unchanged (#833, docs/AnnotationExport-CSV.md)

## 6.4.11
Points import from CSV; main menu lists scroll; choose the Image Search download folder.

- Main menu: **menu lists no longer run off the bottom of the window** — every list of the top-left main menu (e.g. *Extras*, *Layout > Reopen Panel*) is capped to the space below it and scrolls when it is longer (docs/MainMenu.md)
- Image Search: **choose where downloaded images go** — a *Download Directory* row under *Catalog* shows the folder the images are saved in (default: the temp folder), opens it with the folder icon and is remembered between sessions (a remembered folder that is not available at start, e.g. on an unplugged drive, falls back to the default for that session); the bin now asks first and deletes only the image folders PRo3D downloaded (docs/StacImageSearch.md)
- Image Library and Image Search: **copy an image's file name** — a copy icon at the end of each row's name puts the file name on the clipboard (docs/MultiImageProjection.md, docs/StacImageSearch.md)
- pro3d-tool unproject (pro3d-tool 0.7.2): **a progress line instead of a log line per row** — rows done, hits, no-hits and failures, elapsed time and time left; rows that did not resolve are summarised by status at the end (docs/Pro3DTool-Unproject.md)
- Import Polygons / Points (CSV): **points import too** — an id with a single row becomes a point annotation, and a file without an id column (e.g. `index,x_m,y_m,z_m`, or the `pro3d-tool unproject` output) is one point per row; *Snap vertices to the surface* applies to points as well (docs/PolygonCsvImport.md)

## 6.4.10
Image Search downloads no longer go into the Image Library; Projection Stack rows can be selected.

- Image Search (STAC): **downloaded images are no longer added to the Image Library** — + puts the image on the projection stack and selects it, a click on a result's name selects it; the library keeps only the imported folder. Images on the stack or selected stay when the results are cleared; the bin removes them ([StacImageSearch.md](docs/StacImageSearch.md))
- Projected Images: **the Projection Stack's rows can be selected** — a click on a row's name selects the image (again: deselects); the selection is highlighted in the stack, the Image Library and the Image Search results alike, whichever list it was made in ([MultiImageProjection.md](docs/MultiImageProjection.md#4-build-the-stack))

## 6.4.9
Image Search finds images listed for other targets too (Other targets checkbox).

- Image Search (STAC): **images listed for another body are found too** — new *Other targets* checkbox (on by default) also checks, by their pointing alone, the catalog's images of other targets in the Date range (e.g. a Didymos frame that shows Dimorphos); such a result shows the catalog's target after its name. Images whose target the loaded SPICE kernel cannot place relative to the surface's body are counted, not listed ([StacImageSearch.md](docs/StacImageSearch.md#images-of-other-targets))

## 6.4.8
Image Search: hover preview, selectable results, Distance filter that works without catalog distances, sun incidence filter again; a projection mode (whole stack, selected or top image); SPICE orientation from the instrument frame with image axes from the instrument kernel; fixes for a SPICE crash, a stuck projected image and missing distances.

- Image Search (STAC): **the sun incidence filter is back**, now without ray casts — keep only the images whose sun incidence at the picked point (against the picked surface normal, sun position from the sidecar) lies in a range, default 0°–90° (daylight); each result's incidence is in its tooltip, images dropped by it are counted in the status line (*off incidence*) ([StacImageSearch.md](docs/StacImageSearch.md#sun-incidence))
- Projected images: **no longer shaded twice under the sun**: `SunDirect` and `SunShadow` leave a projected image unshaded, like the headlight, since the photograph already shows the sun's light and shadows; the surface around it is lit as before (docs/GisView.md, docs/MultiImageProjection.md)
- Projected images: **removing the last image from the projection stack no longer leaves it projected**. Removing a stack row under the mouse kept it as the hover preview through new searches and OPC reloads, until PRo3D was restarted (docs/MultiImageProjection.md)
- Projected images: **Projection Settings → Projection** chooses what is projected: the *Full Stack* (as before), only the *Selected* image, or only the *First in Stack*. A hovered image shows alone in the one-image modes. Saved with the scene (docs/MultiImageProjection.md)
- Image Search (STAC): **hovering a result projects its image**: resting on a row for 0.3 s downloads the image and previews it like a hovered library image, without adding it to the library or the stack. **Clicking a result's name selects it** (highlighted; shown under *Selected Image*). A result on the stack shows the stack icon, which removes it. The bin also removes the downloaded images from the library and the stack (docs/StacImageSearch.md)
- Image projection: **Orientation Source *SPICE* now uses the instrument's own frame (spacecraft CK × frames kernel) and is no longer aimed at the target**, so the frames kernel's mounting, misalignment and twist are applied and pointing errors stay visible; the old behaviour (spacecraft CK only, turned onto the target centre) is kept as *SPICE, aimed at target* (`SpiceAimed`). *SPICE (instrument frame)* is now the **default orientation source**, and the dropdown shows readable labels. pro3d-tool: `--method spice` follows the viewer, `spice-aimed` gives the old one; `simulate-image` gains `--method` (`mbi`, `mbi-spice-position`, `mbi-spice-range`, `spice`/`spice-instrument`, `spice-aimed`) ([MultiImageProjection.md](docs/MultiImageProjection.md#the-frames-kernel-instrument-mounting), [Pro3DTool-SimulateImage.md](docs/Pro3DTool-SimulateImage.md))
- Image projection: **image axes and row flip come from the instrument kernel's pixel layout** — the AFC cameras now project with flipped rows by default (*Instrument Settings › flip*; pixel (0,0) is the lower left corner), the same in the viewer and every pro3d-tool verb; `simulate-image` writes frames in that row order. *SPICE (instrument frame)* takes its image axes from the layout (falling back to the relabelling nearest the spacecraft-attitude camera when the loaded frames kernel names the axes differently — shown as a notice and as a warning in the *Projected Images* panel when the kernel is loaded). Scenes save the flip where it differs from the instrument's default ([InstrumentFieldOfView.md](docs/InstrumentFieldOfView.md#where-the-default-comes-from-the-instrument-kernels-pixel-layout))
- Image lists (library and Image Search): **Distance and Resolution for images whose sidecar has no `TRG_POS`** come from the spacecraft–target range in SPICE at the observation time. They showed 0 km and no resolution, and an active Resolution filter hid every such image (docs/StacImageSearch.md, docs/MultiImageProjection.md)
- Image projection and Image Search: **no more crash in SPICE** (`SPICE(BADSUBSCRIPT)` in `trcpkg`) while a search ran: the projector called SPICE under a different lock than the rest of PRo3D, so a search and the rendering could enter the (single-threaded) SPICE library at the same time. All calls now share one lock
- Image Search (STAC): **the Distance filter no longer empties the results**. It was sent to the catalog as `hera:target_distance`, which a catalog without that property answers with nothing, whatever the range. PRo3D now applies it only itself, on the distance it computes (`TRG_POS`, else SPICE) (docs/StacImageSearch.md)

## 6.4.7
Image Search no longer crawls on large OPCs; everything of 6.4.6 (lighting modes and light button, image time clock, UTC time field, TIFF sidecar fixes).

- Image Search: **no longer crawls on large OPCs.** The per-image check now projects the picked point and tests that the camera is above the point's horizon, instead of casting rays that reloaded KdTree patches all over the body. Range, pixel size and incidence are measured at the picked point; terrain hiding a point above the horizon is no longer detected. (docs/StacImageSearch.md)

## 6.4.6
Lighting modes (Off, Headlight, Sun, Sun with shadows) on a new light button in the tool strip and in GIS View, projected images unshaded without the sun, a clock to set the GIS time from an image, a UTC time field, and fixes for TIFF deliveries without a statistics sidecar or with renamed files.

- Tool strip: **one camera button and one light button**, each showing the current mode, with a small triangle; a click opens the modes to the left. The light button sets the Sun / Lighting Mode of GIS View → Settings (docs/ToolStrip.md)
- GIS: **the observation Time field shows and takes UTC**, like every observation time and the image lists; the calendar before showed local time (an image at 03:16 UTC read as 04:16 in UTC+1). A click on a date/time field opens its picker, a second click closes it (docs/GisView.md)
- Projected images: **a clock next to the fly-to arrow in both image lists** sets the GIS time to the image's observation time, without moving the camera (docs/MultiImageProjection.md, docs/StacImageSearch.md)
- GIS: **Sun / Lighting Mode has a `Headlight` mode**: a light at the camera shades every surface, textured or not (before, `Off` lit only untextured surfaces this way); `Off`, the default for new scenes, now turns all lighting off. Without the sun a projected image shows only its own pixels, never shaded by the headlight. The setting moved to *GIS View → Settings*; older scenes keep their look (docs/GisView.md, docs/MultiImageProjection.md)
- Projected images: **the Date filter spans 2026-11-01 to today**, and the Image Search always asks the catalog for the selected dates, also while the filter is off (docs/MultiImageProjection.md, docs/StacImageSearch.md)
- Projected images: **sidecars are found for images delivered as `.tiff` while the sidecar declares `.tif`, and for image names carrying an instrument suffix the sidecar lacks** (`<obs>_AFC1.tiff` ↔ `<obs>.mbi.json`), in the viewer, folder discovery and `pro3d-tool sample-layers` (docs/MultiImageProjection.md)
- Projected images: **a TIFF delivered without its `<image>.tif.json` statistics sidecar projects instead of rendering black**: its range and data type are read from the image itself (docs/MultiImageProjection.md)

## 6.4.5
A *Projected Images* panel with shared filters for the Image Library and a new STAC Image Search, per-instrument field of view and flip, a new default orientation source, many projection fixes, and copy & paste on macOS.

- macOS: **copy and paste (Cmd+C/V/X/A) work in PRo3D's text fields**, e.g. pasting a password into the image catalog's sign-in. The window now has a menu bar on macOS, whose Edit items carry these shortcuts (docs/KeyboardShortcuts.md)
- Projected images: **the Image Library and the Image Search (STAC) lists look and work the same**: Preview (library thumbnails too), Add, Fly, Instrument, Distance, Date and Resolution columns; the last four sort both ways. The search results show the metadata's distance and resolution, like the library and the filters. *Import Directory* sits at the top of the Image Library, each list's *Images* header says *showing x of y*, and the Filters section's title shows how many are active (docs/MultiImageProjection.md, docs/StacImageSearch.md)
- Projected images: **one set of filters for the Image Library and the Image Search (STAC)**, in its own *Filters* section. A catalog result is checked on its downloaded metadata by the library's own rules; the date and distance ranges also narrow the catalog's answer. The ranges are fixed (distance and resolution on a log scale) and stay when a folder is imported; the Date filter starts at 2026-10-01 to 2027-05-31 (HERA at Didymos). The STAC panel's own time range and the sun incidence filter are gone (docs/MultiImageProjection.md, docs/StacImageSearch.md)
- Projected images: **each image in the projection stack is drawn with its own colour map.** All layers used the selected image's map (and its data type), so different maps set per image did not show on the surface (docs/MultiImageProjection.md)
- Projected images (macOS): **the colour legend shows the colour map's real colours.** It read the map with red and blue swapped, so e.g. Magma's orange and cream appeared as blue and cyan in the legend (docs/MultiImageProjection.md)
- Projected images: **an image's *False Colour* switch now applies on the surface too**, not only in its preview: with it off the image is projected in grey values (docs/MultiImageProjection.md)
- Projected images: **the *Transfer Function* checkbox is now *Apply Image Adjustments*.** While it is off, the selected image's Properties say that Range, Brightness/Contrast and False Colour only change the preview, with a button to turn it on (docs/MultiImageProjection.md)
- Image projection: **each instrument's field of view can be set per scene** in *Projected Images → Instrument Settings*, prefilled from the SPICE instrument kernels. HyperScout-H now defaults to the kernel's paraxial 15.5 × 8.3° (was 15.24 × 8.09°), and TIRI images can be projected (13.3 × 10°, image axes not yet checked against a real image) (#882, docs/InstrumentFieldOfView.md)
- Projected images: **the *Spice* orientation source projects again when the image's sidecar has no target vector.** Its depth range came from the sidecar's `TRG_POS`; with `TRG_POS = 0` the far plane sat at 100 m and nothing was painted. Spice now takes the distance from SPICE, aims at the sidecar's `TARGET` and keeps the spacecraft's roll from the SPICE attitude instead of an arbitrary one (docs/MultiImageProjection.md)
- Projected images: **new orientation source *MbiAttitudeSpiceRange*, now the default: the image's own attitude (`SC_QUAT`, including roll) with the range from SPICE**, for sidecars without a usable `TRG_POS` and for kernels whose spacecraft-to-target direction is less accurate than the measured attitude; also `--method mbi-spice-range` in `pro3d-tool` (docs/MultiImageProjection.md)
- Projected images: **Registration roll/pitch/yaw now turn the projector about the camera, in every orientation source.** Pitch and yaw move the image across the body, as a pointing offset does; before, they rotated the projector about the body centre (and did nothing at all with *MbiBased*). *MbiBased* now also measures `TRG_POS` from the sidecar's `TARGET` body, and an image whose `TRG_POS` is zero shows "no TRG_POS" in the library instead of silently projecting nothing; a zero `TRG_POS` or an all-zero `SC_QUAT` is reported in the log with the orientation source that still works (docs/MultiImageProjection.md)
- Projected images: **per-instrument *flip* in *Projected Images → Instrument Settings*** mirrors that instrument's images vertically, for files stored bottom-up (FITS row order) — a mirrored image cannot be corrected with Registration roll/pitch/yaw. Saved with the scene. The scene's field of view now also reaches the fly-to (docs/InstrumentFieldOfView.md)
- GIS: **Projected Images has its own panel.** Import, stack, library and projection settings moved out of the GIS View into a *Projected Images* tab next to it in the built-in layouts; a saved layout gets it through *Layout → Reopen Panel*. The panel shows the imported folder next to *Import Directory* (or *not set*) and folds into three sections, *Projection Settings*, *Images* (the library, with the selected image's preview **and its display settings**, formerly the rows' *Edit* panels, pinned at its top while scrolling) and *Projected Images* (the stack). **The library can be filtered** by phase angle (sun–target–camera, from the sidecar), instrument, distance, ground resolution (m/px, from distance, instrument field of view and image width) and observation date/time (UTC; range by number or date/time input, or a two-handle slider) (docs/MultiImageProjection.md)
- GIS: **the *Selected Image* preview shows PNG and JPG images**; it stayed white for them, only TIFF and EXR were drawn (docs/MultiImageProjection.md)
- GIS: **selecting a projected image a second time no longer freezes PRo3D.** The colour legend re-read its colour map from a stream that was already at its end, and the image load never returned (docs/MultiImageProjection.md)
- Top bar: **Load SPICE kernel sits next to Reference System**, with the loaded kernel's file name (*default (pck00010.tpc)* until one is) and a check mark (or a red mark; a `--defaultSpiceKernel` that is missing or fails to load is now shown as failed instead of loaded, and PRo3D falls back to its default kernel); the kernel path box left the GIS View, and *Load Spice and Time* was removed from the Projected Images panel (load the kernel with *Load SPICE kernel*; *Fly to* on a library row still sets the scene time to the image's). **Direct Tool Mode moved to the second row**, right of the active tool's chip (docs/GisView.md, docs/DirectToolMode.md)
- GIS: **Brightness / Contrast for projected images**, and *Selected Image › Properties* regrouped into *Data* (channel, range), *Tone* (brightness, contrast — in the preview and on the surface with *Transfer Function* on; a hint warns that the legend no longer matches while they are changed) and *False Colour* (switched by its header checkbox; colour map and legend, which the main view only shows while the colour map is on) (docs/MultiImageProjection.md)
- UI: **tooltips appear after a quarter second**, on macOS too, where the native ones took over a second; PRo3D now draws them itself (docs/Tooltips.md)
- GIS: **projected images now project when the SPICE kernel is loaded after the image folder.** Their projections, computed (and failed) without the kernel, were kept; loading a kernel now recomputes them (docs/MultiImageProjection.md)
- Image search (STAC): **the *Image Search* tool searches a STAC catalog for the instrument images that show the clicked point (or, with Ctrl held, each point the cursor rests on), checked against each image's own pointing and listed by pixel size; selecting the tool connects to the catalog and, if it asks for one, opens a sign-in dialog (user name and password, kept for the session only); hovering a result shows its frustum and footprint in 3D; a click downloads the image and puts it on top of the projection stack.** The catalog comes from `PRO3D_STAC_URL` or the GIS tab; a time range and a sun incidence range narrow every search, and the list shows the best 100. Where the catalog has no footprints (e.g. for a newly visited body), the images without footprint are checked by their pointing alone (docs/StacImageSearch.md)

## 6.4.4
OPC surfaces: tiles around the camera refine again instead of staying coarse.

- Surfaces: **OPC tiles close to the camera refine again.** A patch whose bounding box the camera was inside or right next to could be judged off screen and stay at a coarse level, getting coarser as you zoomed in (#912, docs/SurfaceLevelOfDetail.md)

## 6.4.3
Move whole ellipses, add points to finished lines and polygons, metadata in every export preset, and a save that a broken annotation can no longer stop.

- Annotations: **move a whole ellipse.** In *Edit Annotation* a three-point ellipse has a fifth, white handle at its centre: drag it to move the ellipse, axis lengths and axis ratio kept; a green outline previews the move. **Every ellipse edit now re-fits its plane** to the terrain under its new points, as if drawn there, so dip and strike always match the ellipse; a notice says so, with the dip before and after. Dropping a handle where it is changes nothing. One Ctrl+Z undoes it. **Supporting profiles now follow every ellipse edit**, moved or reshaped, in the directions they had; an edit they cannot follow is refused with a notice (docs/EllipseAnnotations.md)
- Export: **the Boulders, Craters, Lineaments and Fractures presets now include the annotation metadata columns** (confidence, comment, shape model, shape model version, projected images, credit); before, only the Annotation table preset had them (#887, docs/AnnotationExport-CSV.md)
- Annotations: **add points to a finished line, polyline or polygon.** In *Edit Annotation*, Ctrl+click on the selected annotation's line picks up a new point there, and a Ctrl+click on the surface puts it down (Esc cancels). The terrain samples of a Viewpoint/Sky line show as grey dots near the cursor; Ctrl+click one (blue under the cursor) to turn it into a control point where it is, without moving the line. A line that gets a third point becomes a polyline. One Ctrl+Z per added point (#639, docs/AnnotationVertexEditing.md)
- Viewer: **the window title now reads "PRo3D by VRVis supported by community and open source contributors"**, followed by the version
- Saving: **a broken annotation no longer stops the save.** An annotation whose values cannot be stored (e.g. a dip & strike whose angles became NaN) used to abort the whole save with `Serialization of NaN Invalid.`; now it is left out of the annotation file, everything else is saved, and a message names it and asks to contact pro3d@vrvis.at with the log. The annotation stays in the session (#834, #910, docs/SavingScenes.md)

## 6.4.2
A macOS-only fix: surfaces no longer disappear in the main and instrument views.

- Surfaces: **surfaces offscreen (#841) failed to render on macOS** - every surface disappeared (the render task errored with `[GL] Shader compiler returned errors`) because the copy-back shader queried a multisample texture's sample count with a GL extension macOS's OpenGL doesn't have. The count is now passed in directly, needing no extension (#908)

## 6.4.1
Box selection of annotations; confidence, comments and shape model for every annotation; an annotations list that shows thousands at once; Map View pan and an automatic switch for small bodies; drag & drop in the projection stack. **macOS: the tool key is Cmd, no longer Option** (see Input below).

- Annotations: **box selection.** In *Select Annotation* mode, Ctrl+drag a rectangle to select every annotation it touches; Ctrl+Shift+drag adds, Ctrl+Alt+drag toggles, Esc cancels (in Direct Tool Mode without Ctrl). Annotations hidden behind a surface are not selected, decided with the surfaces' KdTrees the way the depth test decides on screen; a Ctrl+click on the hidden part of an annotation no longer selects it either. Delete removes the selection, one Ctrl+Z restores it (#849, #854, docs/AnnotationBoxSelection.md)
- Annotations: **confidence, comment, shape model and images used for every annotation.** With annotations selected, keys **1–4** rate them (a fading *C3* bubble confirms it), **C** opens a comment next to the annotation; the shape model and its credit are taken from the OPC, and the projected images under each point are recorded. All four show in Properties and in the export (six new columns) (#887, docs/AnnotationMetadata.md)
- Surfaces: **Source & Credits** shows the selected OPC's credit, shape model, version, dates, GSD, mission and target (#887)
- Annotations: **the annotations list shows thousands of annotations within a second** (5000 took the browser 2.5-4.5 minutes): each folder lists its annotations in its own scroll box and only the rows in view are in the page. Selecting an annotation elsewhere scrolls the list to it, and a single pick in the 3D view also opens the folders down to it (#900, docs/AnnotationList.md)
- Map View: **small bodies switch to Map View by themselves** when the scene body becomes Phobos, Deimos, Didymos or Dimorphos (top bar, GIS view, or the first imported OPC), with a notice saying so; after an import the camera moves out to an overview (#898, docs/MapView.md)
- Scenes: **the scene body is set from the first imported OPC** (its DSK body, FITS `TARGET` or product name) (#894, docs/SceneBody.md)
- Map View: **pan** with Shift+right-drag or middle-drag; **R** resets the view to straight down, north up, centred (#896, docs/MapView.md)
- Projection stack: **drag & drop** to reorder images (☰ handle); the 3D view shows the new order while dragging, Esc restores it. Hovering an image fades the other layers. Reordering no longer re-uploads the images (#902, docs/MultiImageProjection.md)
- Projection stack: **the image folder and the stack are saved with the scene** and restored when it is opened; a missing folder or image gives a notice (#902)
- Projection stack: after re-importing a folder or sorting the library, **+** and fly-to could act on another image or do nothing (why HSH-1B frames could not be projected after AFC1-1B); fixed (#902)
- Input: **Alt (Option on macOS) no longer acts as Ctrl.** The tool modifier is **Ctrl, and on macOS Cmd** (left or right; the right Cmd key is new). Until now Alt counted as Ctrl without being documented: Alt+click picked and drew, Alt+drag box-selected, Alt+S saved and Alt+Z undid. **Mac users who used Option instead of Cmd: use Cmd.** Alt now only does what a tool says it does, such as the toggle in box selection (Ctrl+Alt+drag, Cmd+Option+drag on macOS) (docs/DirectToolMode.md)
- Input: in Direct Tool Mode, Alt no longer hands the left button back to the camera, so Alt+drag toggles a box selection there as documented
- Annotations: a plain Ctrl+click in the 3D view selects **only** the clicked annotation and clears a multi-selection, so Delete removes only what looks selected; Shift+Ctrl+click adds to the whole selection and keeps the annotation selected by a plain click (docs/AnnotationBoxSelection.md)
- Geological maps: the *Assign unit* eyedropper is **Ctrl+Alt+click** (Cmd+Option+click on macOS), or Alt+click in Direct Tool Mode, now that Alt alone no longer arms the tool (docs/GeologicalMap.md)
- Busy indicator: box selection reads *selecting annotations*, and a Ctrl+click on an annotation that loads part of the surface reads *picking*
- Scenes and annotation files saved with 6.4.1 still open in earlier versions: the new data is stored under new keys they skip

## 6.4.0
The first non-prerelease of the 6.4 line. Everything from `6.4.0-prerelease001` and `-prerelease002` is included: fills that lie on the terrain, supporting profiles, the Image Inspector with shadow measurements, surface comparison, the LatLon grid over projected images and the experimental geological maps (see below). New since `-prerelease002`:

- Annotations: **import polygons from CSV.** *Extras → Import Polygons (\*.csv)...* reads one row per vertex (`polygon_id,x,y,z` in body-fixed metres), PRo3D's own per-point export and `pro3d-tool unproject` output, so polygons digitised on instrument images arrive via unproject. Optionally snaps the vertices onto the surface along the local up, adds sky-projected points along the edges, and computes dip and strike. Each file becomes one annotation group and one undo step (#888, docs/PolygonCsvImport.md)
- Annotations: **three-point ellipses can be edited by their axis ends.** In *Edit annotation* mode, four handles at the ends of the major and minor axes change the axes within the ellipse's plane, one undo step per drop. Four-point ellipses, SBMT imports and ellipses saved before 6.3.4 are not editable (#883)
- Surfaces: **a Texture checkbox draws a surface untextured**, in plain grey, shaded by the sun or, with sun lighting off, by a light fixed to the camera (#868)
- Coordinates: **heights say what they are measured against**: *Height above spheroid* (Mars, Earth, Moon, Phobos, Deimos, Didymos), *Radius from centre* (Dimorphos), *Height along up* (no body), in the HUD and the Coordinate System panel (#866, docs/HeightReference.md)
- Picking: **each KdTree is loaded once per process.** The hover pick and click picks no longer load the same patch again and again (up to 40 s each on a busy machine), and clicks during a load are no longer lost (#874)
- Tools: **`pro3d-tool render-bookmarks`** renders a scene's bookmarks headlessly to PNGs, and **`pro3d-tool render-view`** renders OPCs from explicit cameras, optionally lit by the sun with cast shadows, without a scene file (#871, #878)
- Shadows: cast shadows of OPCs placed by a pre-transform (render-view jobs, legacy `.trafo` files) were coarse or missing; fixed. The sun-shadow bias is now a viewer setting (#889)
- Automation: `GET /activity` tells scripts when PRo3D has settled, so UI tests no longer need fixed sleeps (#876)
- Scenes and annotation files saved with 6.4.0 still open in earlier versions: new data is stored under new keys they skip

## 6.4.0-prerelease002
Adds geological maps, an experimental first version.

- Annotations: **geological maps from contacts and label points**, the way they are built in GIS with the *contacts and points* method (QGIS Mappy). Draw the contacts between units as ordinary annotations in a group (polylines, polygons, lines or ellipses) and place a point with a unit code in each unit; PRo3D derives the units, polygons with holes, and draws them in their legend colours on the terrain, over a whole small body such as Dimorphos with no map projection involved. Contact points snap onto existing contacts within 10 pixels, overshooting ends are trimmed, and the panel lists open ends and conflicting labels. The new *Assign unit* tool (paint brush) assigns a unit by click or drag, Alt+click picks one up, and every assignment is one undo step (#843, docs/GeologicalMap.md)
- Geological maps are **experimental**: the *Geological Maps* panel opens behind a notice, and until *Open anyway* is pressed nothing is drawn or computed. Units are computed as seen from the body's centre, so bodies with overhangs (67P) are not supported; a map needs the scene body set; maps are not shown in the map projection view or in Snapshots and cannot be exported to GeoPackage yet
- Annotations files saved with 6.4.0-prerelease002 still open in earlier versions: maps and unit assignments are stored under new keys they skip
- UI: an on-screen message is no longer cleared early by the timer of the message before it

## 6.4.0-prerelease001
First prerelease of the 6.4 line. Collects the work merged into `develop` since `6.3.0`, together with everything released as `6.3.1` to `6.3.5`.

- Annotations: **fills lie on the terrain.** A filled annotation no longer z-fights with the relief inside its outline: each fill is a closed prism around its triangulation, drawn in a single pass against the surface depth (about 0.12 ms per frame for 10,000 fills). The new viewer setting *Fill Reach (m)* is *auto* by default (#841, docs/AnnotationFill.md)
- Annotations: **supporting profiles for lineaments and craters.** *Properties → Supporting Profiles* generates Sky-projected profiles across a polyline (by spacing or by count) and through an ellipse (compass directions or the major/minor axes). New *Craters* and *Lineaments* export presets write each parent annotation together with its profiles. Toolbar toggles can create the profiles as soon as a polyline or ellipse is finished (#833, docs/SupportingProfiles.md)
- GIS: **Image Inspector**, a new dock panel. It shows the selected projected image in 2D, linked both ways to the 3D view, and measures crater depth and boulder height from shadows: click the rim or the boulder's shadow tip, then the end of the shadow. The second point is triangulated from the camera ray and the sun ray at the image's time. The measurement itself is not saved yet; only the scale bars are (#839, docs/ImageInspector.md, docs/ShadowMeasurement.md)
- Surfaces: **surface comparison works again.** It had been disconnected since 2021, and every action only logged `Message not handled`. Area placement, T to flip the two surfaces (with the area tool active), and the drawing of areas and differences are back. Crashes on unresolved or still-loading surfaces and on identical surfaces are fixed (#827, #829, docs/SurfaceComparison.md)
- Surfaces: **the LatLon grid draws over projected images**, unlit, so it stays readable in shadow and on the night side. The footprint border is solid red and stays visible over the yellow equator; the cursor draws on top of everything (#847, docs/LatLon-Shader.md)
- Export: **`groundDistance` is right on Dimorphos.** It was 0 on every row for spherical-convention bodies (#830)
- Keyboard: **Ctrl+Z / Ctrl+Y / Ctrl+S work from every dock panel**, not only from the focused 3D view, and Ctrl no longer sticks when it is released outside the view. **Ctrl+Shift+Z redoes** (Cmd+Shift+Z on macOS). **Delete removes the selected annotation** from the annotation pages and the 3D view (docs/KeyboardShortcuts.md, docs/AnnotationDeletion.md)
- From the 6.3 patch releases, now also in this line: the map projection view for planets, which follows the 3D cursor; Earth surfaces rotating around the local up; the cross-section curtain without an image; the busy indicator; ellipse and fracture CSV export with surface statistics; and the GIS camera following its source body through mission time (see 6.3.1 – 6.3.5 below)

## 6.3.5
The GIS camera follows its camera source body through mission time.

- GIS: **the Mission Time slider and row click now move the camera** from the camera source body (e.g. HERA) to the observed body, like the Time field already did; before, only the time, the sun and the bodies moved. A new setting, *GIS → Settings → Camera follows camera source body* (on by default, saved with the scene), switches this off to scrub time under your own camera. Choosing bodies or frame and *Re-use settings above* always re-aim; *Fly to* an image and *Load Spice and Time* keep their own camera (#826, docs/GisView.md)
- GIS: nothing moves when the kernel has no data for the camera source at that time (the log says `[SPICE] failed to transform body`), e.g. HERA at the default 2025 time, or a camera source that is fixed in the observed body's frame, such as Didymos seen in `DIMORPHOS_FIXED`
- Snapshots: bookmark replay re-aims at each bookmark's time whatever that setting says
- Scenes saved with 6.3.5 still open in earlier versions: the setting is stored under a new key they skip

## 6.3.4
Boulders and fractures as tables: ellipse axes and orientation, the surface inside each ellipse, and one row per fracture segment.

- Annotations: **the *Boulders (ellipses)* export preset writes one CSV row per ellipse** with its semi-major and semi-minor axis in metres and the azimuth of its long axis (clockwise from local north, 0–180°), at the ellipse centre. Ellipses now keep their shape from the moment they are drawn or imported from an SBMT catalog; a new *Annotation types: ellipses only* filter keeps lines and points out. The `majorDiameter` / `minorDiameter` columns are gone: they were empty for every drawn ellipse and in degrees otherwise (#644, docs/AnnotationExport-CSV.md)
- Annotations: **statistics of the surface inside each ellipse.** With *Ellipse statistics* ticked (the Boulders preset ticks it), every ellipse row carries its true surface area, footprint area and vertex count and, per per-vertex OPC layer, the covered area and the area-weighted mean, std, min and max, integrated over the mesh of the surface the ellipse was drawn on, visible or not. `statisticsNote` says why a row has none (imported ellipse, surface not loaded, a mesh). A 4,800-boulder catalog on Dimorphos takes about 3 s (docs/EllipseStatistics.md)
- Annotations: **the *Fractures (segments)* preset writes one CSV row per segment**, clicked point to clicked point, with its length along the surface, its straight length, its azimuth and both endpoints; `wayLength` repeats the line's total. New granularity *one record per segment*, CSV only
- Color by Category: **semi-major axis, semi-minor axis and long-axis azimuth** of ellipses, the azimuth on the 0–180° hue wheel
- Color by Category: **resampling a surface layer no longer decodes textures per point.** On an imported SBMT catalog (~4,800 ellipses on Dimorphos) it ran for minutes at ~10 GB, decoding every attribute texture at every control point although the chosen layer is per-vertex; it now reads only the chosen per-vertex layer (100 s, +1.3 GB). Point samplers read per-vertex `.aara` layers only (#817, docs/VertexAttributes.md)
- Scenes saved with 6.3.4 still open in earlier versions: the ellipse shape is stored under a new key they skip

## 6.3.3
Feedback while PRo3D is busy, a map that follows the 3D cursor, and a per-point export that no longer takes hours.

- UI: **PRo3D now says what it is doing while it is too busy to draw.** Long operations run on the update thread, which shares one lock with the UI and the render service, so the whole window freezes for their duration — one click on *ArcBall* costs seconds on a cold scene, because it intersects the centre ray against every active surface. A pill at the bottom of the window now names the operation and counts the seconds: picking, camera changes, importing surfaces, loading and saving scenes, exporting annotations and Color by Category's surface resampling. It appears only past 400 ms, so ordinary interaction looks unchanged. `-nobusy` switches it off and `-busyms <n>` moves the threshold (docs/BusyIndicator.md)
- UI: **the hover preview pick is reported too.** It runs in the background, so the window stays responsive — but until a cold patch's KdTree has loaded, the 3D cursor and the *Under Cursor* read-out are still showing the **previous** hit, which looks like a current answer in the wrong place rather than an obvious wait. Several operations at once are reported together, each held to the threshold on its own
- Small bodies and planets: **the map projection view can follow the 3D cursor.** With *Follow cursor* on, the map centres on the preview pick's hit point — the same one the *Cursor* panel reads — and draws it as a green marker beside the orange camera marker. On a planet the data is a speck, so the map is only useful next to the 3D view if it goes where you are looking (#772, docs/MapProjectionView.md)
- Annotations: **a per-point export with surface properties no longer takes hours.** On the HERA Dimorphos OPC it ran for hours at ~10 GB: every layer but Earth is served by the per-vertex `.aara` data, while Earth exists only as an 8652x4324 colour texture that the fallback decoded once per exported point. The fallback now samples only layers the `.opcx` declares as a *Map* with a physical range; colour textures carry no attribute value and are skipped (#809, docs/AnnotationExport.md)
- Annotations: **the texture fallback no longer drops a first texture that is a declared attribute.** It always treated the first non-weights texture as the patch's base colour — right for HERA/Dimorphos, whose first texture is Earth8K, wrong for the `Dimorphos_DRACO1_DRACO2_Earth` export, which puts `DRACO_1` first and gives it its own `.aara`. It is dropped only when the patch does not declare it in `<Attributes>`
- pro3d-tool: **`sample-layers` assembles instrument observations onto a body.** For every vertex of the finest OPC level and every observation it decides whether the image sees the vertex (in frame, facing, unoccluded along a double-precision kd-tree ray cast), where it lands in image coordinates, the incidence, emission and phase there, and every band's value, and writes vertices, per-observation samples and per-vertex layers as CSVs with a manifest (docs/Pro3DTool-SampleLayers.md)
- pro3d-tool: **`simulate-image --product` writes HyperScout and ASPECT cubes** — one 25-plane float `_Stacked.tif` for `HERA_HSH`, 37 single-band float TIFFs for `MILANI_ASPECT_NIR1`, each with statistics and one `.mbi.json` declaring every band file, so a simulated observation is read like a delivered one
- pro3d-tool: **`simulate-image --aim <body>`** turns the planned boresight onto that body's centre by the smallest rotation of the whole instrument basis, keeping the planned roll — Milani's plan leaves Dimorphos 2–3 degrees off ASPECT's boresight, at or over the frame edge. An aimed frame is not the planned observation and says so, per render and as `PRO3DAIM` in the `.mbi.json` (docs/Pro3DTool-SimulateImage.md)
- pro3d-tool: **verbs no longer hang when their GL runtime was created on another thread.** `sun-angles` deadlocked in the full test suite: creating an OPC load runner from any thread other than the one that created the GL application posts to that thread's queue and waits for a drain that never comes. The runner the host already published is reused, and a new one is created only where none exists — the command line tools, whose main thread owns GLFW
- Development: the Expecto suite creates its GL runtime on the main thread before Expecto starts, and a missing pinned SPICE metakernel now fails with setup instructions instead of an obscure error

## 6.3.2
The map projection view works for planets.

- Small bodies and planets: **the Map Projection panel is no longer restricted to small bodies.** It draws for any body the scene is referenced to; without one (a scene observed in `J2000`) it still shows a hint and creates no render control. What made a planet unusable was scale, not correctness: a Jezero OPC tile is 2.7 km across, which on Mars is 0.045 degrees, an eighth of a pixel on a whole-planet map. Three things now make it usable (#772, docs/MapProjectionView.md):
  - **data footprints**: a rectangle per surface where its data is, never smaller than 9 pixels, so sub-pixel data can be seen and aimed at. Data that fills the map, as on a small body, gets none
  - **a camera marker**: the 3D view's position as a crosshair at a constant size on screen, so the map tells you where you are looking from
  - ***Zoom to data*** and a maximum zoom of 32768 (0.6 m/pixel on Mars), where the map's float32 body positions are still worth well under a pixel
- Map projection: opening the panel reads each surface's root bounding box once instead of three times, which is noticeable in a scene with a hundred surfaces

## 6.3.1
Fixes surface transformations in Earth scenes.

- Surfaces: **on Earth, yaw now turns a surface around the local vertical.** Earth scenes are geocentric, but the transformation used the scene's x/y/z axes for Earth, so yaw rotated around Earth's spin axis (53 degrees off the vertical at 37 degrees latitude) and translation ran along the ECEF axes. Earth now uses local north/east/up like Mars and the other bodies, for surface transformations and scale bars. Earth scenes saved with a non-zero transformation load with the surface in a different place and need to be adjusted once; data that is not in Earth-centred coordinates should use the planet *None* (#791, docs/Transformations.md)

## 6.3.0
The first non-prerelease of the 6.3 line: a new window layout system, popouts, and the map projection view for small bodies. Everything from `6.3.0-prerelease001` and `-prerelease002` is included.

- UI: **the window uses Golden Layout.** Panels can be resized, moved between stacks, maximised and popped out into their own windows; closing a popout docks its panels back. The main view cannot be closed, and closed panels come back via *Layout -> Reopen Panel* (#614, based on work by Thomas Ortner in #618)
- UI: **window layouts belong to the user, not the scene.** The layout you leave is restored at the next start (`%APPDATA%/Pro3D/layouts`). Built-in layouts (M2020 is the default) and *My Layouts* (save as, load, rename, delete) are in the *Layout* menu
- Scenes: **saving a scene also stores its layout beside it** (`<scene>.pro3d.layout`), and opening a scene with a different layout asks whether to add it to *My Layouts* and whether to use it. The sidecar can never fail a save; unreadable layout files are reported and ignored
- UI: **popouts work in the installed app.** Popping out a stack opened the system browser instead of a window, and its panels vanished from the main window (pro3d-space/aardium#1). Popouts now open as windows, dock back when closed, and reopen where they were, also on a second display
- Small bodies: **a new Map Projection panel shows the body as a 2D map**, equirectangular or polar stereographic, with the surfaces, a lat/lon graticule and the scene's annotations. Drag pans, the wheel zooms, and the projection is chosen in the panel. It is part of the M2020, PRo3D Core and GIS layouts and available for Phobos, Deimos, Didymos and Dimorphos in a body-fixed scene; other bodies show a hint instead. The same view also runs standalone as `PRo3D.MapProjection.Standalone.exe` (#772, docs/MapProjectionView.md)
- Cross sections: **the curtain is visible without an image**, drawn in its Base Color; a missing image file falls back to that colour instead of hiding the curtain. The image dialog reports back correctly, cancelling keeps the current image, and a path can be typed as a fallback. Moving the camera no longer rebuilds the curtain and reloads its image (#784, docs/CrossSections.md)
- UI: the title bar credits everyone behind PRo3D: *powered by Aardvark and the PRo3D community, led by VRVis*
- Development: the Adaptify output (`*.g.fs`) is no longer checked in; `adapt.cmd` / `adapt.sh`, the build and the test scripts generate it (#774)

## 6.3.0-prerelease002
Collects the work merged since `6.3.0-prerelease001`.

- UI: **popouts work in the installed app.** Popping out a stack opened the system browser instead of a window, and its panels vanished from the main window; running from a build worked. The desktop shell treated the viewer's own address as external (pro3d-space/aardium#1). Popouts now open as windows, dock back when closed, and reopen where they were, also on a second display
- UI: the title bar credits everyone behind PRo3D: *powered by Aardvark and the PRo3D community, led by VRVis*

## 6.3.0-prerelease001
First prerelease of the 6.3.0 line, based on `6.2.0-prerelease003`.

- UI: **the window uses Golden Layout.** Panels can be resized, moved between stacks, maximised and popped out into their own windows; closing a popout docks its panels back. The main view cannot be closed, and closed panels come back via *Layout → Reopen Panel*. The top bar follows the dark panel theme (#614, based on work by Thomas Ortner in #618)
- UI: **window layouts belong to the user, not the scene.** The layout you leave is restored at the next start (`%APPDATA%/Pro3D/layouts`). Built-in layouts (M2020, now with the GIS view, is the default) and *My Layouts* (save as, load, rename, delete) are in the *Layout* menu
- Scenes: **saving a scene also stores its layout beside it** (`<scene>.pro3d.layout`), and opening a scene with a different layout asks whether to add it to *My Layouts* and whether to use it. The sidecar can never fail a save; unreadable layout files are reported and ignored
- Scenes: **the scene format is unchanged.** Scenes keep their `dockConfig`, so PRo3D 6.2 and older still open scenes saved by this version

## 6.2.0-prerelease003
Collects the work merged since `6.2.0-prerelease002`.

- Surfaces: **OPC rendering pays only for the features a surface actually uses.** The two parts that cost even while switched off — the geometry shader stage (triangle-size filtering and face normals) and the cross-section clip, the only `discard` in the stack — are now composed only for surfaces that need them, and switched in at runtime when one is enabled. The geometry stage alone dominated OPC frame time on Apple Silicon
- Surfaces: **the terrain shader is ~27× smaller and starts far faster.** Every `if … then return … else return …` in a shader stage made FShade duplicate the whole rest of the stack, so the generated code grew as the *product* of those branches: 21971 lines, with the last stage inlined 861 times. Written with a single return each, the same shader is ~800 lines with no duplication left. Start-up shader work went from minutes to ~6 s on the first start after an update, and nothing at all on every start after that (reported upstream as FShade#39)
- GIS: **the global planet and the GIS observation are one setting, the scene body.** Picking *Dimorphos* in either place, loading a kernel and adding an image is enough for projection, sun lighting, MapView, lat/lon and measurements to work — no per-surface setup. Scenes observed in a body's own fixed frame get the identity placement, so nothing is transformed twice; surfaces with no body of their own inherit the scene body. Bookmarks contribute time and camera only. *Multi-body scenes and scenes observed in another frame (e.g. `J2000`) are not covered yet (#761)*

## 6.2.0-prerelease002
Collects the work merged since `6.2.0-prerelease001`.

- GIS: **multi-image projection** — an ordered stack of up to 32 same-instrument images projected onto OPC surfaces (top wins), with a stack panel, hover footprints, fly-to and a coverage view. Each image is projected at its own observation time, and the same shader now runs on macOS
- GIS: **pre-transformed surfaces (pre-transformation, Flip Z, SketchFab) get no image projection** instead of a misplaced one; winding correction is opt-in; observation times are UTC
- Annotations: **Outcrop Traces** — the mean attitude of the annotation selection (orientation tensor), repeated at a constant bed thickness, traced where that bedding would crop out on the terrain. Dip&Strike gains a *Selection average* row
- Surfaces: **LatLon graticule overlay** — 1° / 5° / 15° parallels and meridians plus equator and prime meridian, per surface, on reference bodies. Costs nothing while switched off; meridians can break up at rover-scale zoom (#748)
- Annotations: **merge annotations moved to the main view**, and a **reverse flag** for annotation editing and picking
- View planner: the **footprint boundary is drawn again** (as in `6.1.0-prerelease005`)
- Region operations: **merging two regions no longer returns an area larger than their union**
- Development builds **report "development build"** instead of a stale version number

## 6.2.0-prerelease001
First prerelease of the 6.2 line. Collects the work merged since `6.1.0-prerelease004`.

- Tool strip: **navigation mode and the active tool moved out of the top dropdowns into a vertical icon rail** on the right edge of the render view. Icons are grouped and colour-coded (Navigation, Annotation, Selection, Placement, Reference & camera); exactly one navigation icon and one tool icon is lit at all times. The second toolbar row is labelled with the selected tool's name and carries that tool's own controls plus its CTRL-click hint. *Map view* is greyed out when no reference body is loaded, the same rule the old dropdown applied
- Navigation gizmo: the **bottom-left axis gizmo shows the three reference-system axes and its labels follow the selected reference system** — `N` / `E` / `U` on real bodies and ENU, `X` / `Y` / `Z` for `None` / `JPL` — matching the in-scene coordinate cross. Clicking a **circle** snaps the camera (no animation) to an axis-aligned view framing the multi-selected surfaces; with nothing multi-selected the circles are disabled. In MapView the vertical circles are disabled (looking along the polar axis is its gimbal-lock singularity)
- Navigation: **lock a navigation axis** by clicking a gizmo edge — navigation can then only rotate the camera about that axis. ArcBall collapses each step to a twist about the locked world axis around the orbit centre; MapView supports the vertical edge only, as a constant-latitude orbit about the body spin axis. Switching camera mode clears the lock
- GIS: **sun illumination and cast shadows for OPC surfaces** — a *Sun / Lighting Mode* dropdown (Off / `SunDirect` / `SunShadow`) shades surfaces with the real sun position for the current observation time. `SunDirect` uses Lommel-Seeliger photometry over the per-face terrain normal (physically appropriate for dark regolith; plain Lambert over-darkens the limb); `SunShadow` adds a sun-aligned shadow map. Scrubbing the observation time moves the terminator and the shadows. The mode is saved with the scene, so `PRo3D.Snapshots.exe` batch rendering uses it and a sequenced-bookmark run sweeps the sun across bookmarks. One global 4096² shadow map, OPC surfaces only — aimed at small-body scenes; `SunDirect` changes the look compared to older PRo3D versions
- Annotations: **Color by Category** — a global panel that recolours every annotation by one shared attribute instead of its own colour. The override is display-only, nothing is written, so switching it off restores the stored colours exactly. Categorical attributes (annotation type, semantic, surface) get a colour picker per category; cyclic attributes (bearing, dip / strike azimuth) a banded hue wheel; numeric attributes (slope, length, area, height, dip angle, …) the standard false-colour ramp. It can also colour by a **surface scalar (AARA) layer** sampled at the annotation's points, with a separate colour for annotations that have no value
- Annotations: **rose diagram in the Bulk Edit tab** — a 16-sector equal-area polar histogram of the selected polyline / Dip&Strike azimuths, with a circular-mean direction line, a sample count and an uncertainty indication. It is a pure function of the selection, rebuilt live as the selection or the type toggles change; degenerate (NaN) dip directions are excluded so they cannot poison the mean
- MapView: **`Planet.None` gets its own east / north / up frame** (JPL north, ENU up) instead of sharing the ENU branch, which put its north 90° out. Missing cases were added to `getReferenceSystemBasis_local`, small bodies use the body-fixed frame, and the camera up is only refreshed when the sky vector actually moved
- Reference system: the **navigation-gizmo labels, the in-scene coordinate cross and the tilt axis were brought into agreement** — a spurious northing update was removed, the west coordinate line now looks east, the tilt axis colour changed, surface reference-system placement was improved and given an on-screen hint, and the animation was removed from the coordinate-cross gizmo
- Annotations: **the Draw Annotation row hides controls that do not apply** — *Sampling* only shows for viewpoint / sky projection, *Fill / Alpha* only for fillable geometries, and the projection dropdown offers only the projections allowed for the chosen geometry (ellipses → sky only). Annotations that need a reference body are blocked when no body is selected, the Bookmark projection option was removed, "Ref. System" was renamed to "reference system", and a 4-point ellipse whose points do not project onto the body is discarded instead of crashing
- Groups: updated **active / selected group styling** in the group trees, and the fill-colour label text
- Tools: **`pro3d-tool`, a command-line companion published as a dotnet tool**, supersedes `opc-tool`. Verbs: `kdtree` (validate OPC directories and generate KdTrees), `sun-angles` (per-pixel illumination geometry as single-band float32 GeoTIFF), `unproject` (image pixel coordinates → body-fixed surface coordinates on a shape model), `simulate-image` (a simulated instrument image of a body at a SPICE time — Lommel-Seeliger sun lighting, procedural micro-structure, cast shadows, optional de-shaded texture albedo). Nothing in the tool requires the viewer to be installed
- MapView: WASD **invert toggle moved to the toolbar**, plus a MapView controller fix

## 6.1.0-prerelease005
- View planner: the **footprint boundary is drawn again** — creating a view plan placed the rover, let you pick an instrument and showed the instrument view, but no outline of the instrument image ever appeared on the surface. The matrix that projects each OPC patch into the instrument image stopped being computed when the per-patch OPC uniforms were generalised, so every patch was projected with the identity matrix and fell outside the image entirely. Reported as #733, also fixed in 6.0.1
- Builds that did not come from the release pipeline **no longer report a stale version number** — a locally built viewer's title bar read `5.4.0`, several minor lines behind the source it was built from, which is how #733 arrived quoting the wrong version. Such builds now say `development build`; published builds carry the real version, as before

## 6.1.0-prerelease004
- Annotations: **one *Export…* window replaces the eleven fixed export commands** — file type (CSV table, GeoJSON, attitude planes, continuous GeoJSON), scope, one record per annotation vs. per point, coordinate kind and the exported attributes are composed per export instead of being baked into a menu entry. Presets pre-fill the window for the usual cases (GIS/QGIS, annotation table, profile, attitude planes) and stay editable afterwards; per-point exports can additionally sample the OPC surface layers. Saving as native `.pro3d.ann` is unchanged and stays on the menu
- Annotations: geographic export now goes through the **convention-aware coordinate transform** — planetographic, spherical or ellipsoidal per body. The QGIS exporter bypassed it and wrote the string `"Error: No / invalid reference frame set"` inside coordinate arrays for bodies such as Dimorphos; points that cannot be converted now come out as empty cells (CSV) or a `null` geometry (GeoJSON)
- Annotations: each record records **which routine produced its lat/lon/alt** — SPICE, naming the routine, or the surface's per-vertex `.aara` data. The sources disagree about what the third value is (a height above the spheroid, or a distance from the body centre), so `alt` could not be interpreted from the file alone before
- Annotations: **longitude convention and range are explicit settings** — mirroring, a 180° prime-meridian shift, and `-180…180` vs. `0…360` notation, applied to every file type. The old exporters each picked something different without saying so
- Annotations: the window **no longer writes silently wrong or empty files** — a scope matching nothing, a failed write, or geographic coordinates in a scene with no reference frame keep it open with a warning naming what to change
- Annotations: records are written in **group-tree order**, the order shown in the annotation list; the old exports iterated a hash map, so row order varied between runs. *Selected only* now covers the multi-selection as well, which the old profile exports dropped

## 6.1.0-prerelease003
- Surfaces: **numeric controls work again** — Blend Factor, Min, Max and Color Map never appeared in surface properties, and the controls that did render were inert. `NoSemUi` kept its own semantic-ui dependency list pointing at the pre-5.7 resource paths, so all four URLs 404'd; one of them, `essentialstuff.js`, defines the jQuery `numeric` plugin the controls boot with, and its absence aborted the rest of the panel's DOM setup. The GIS entity numerics were broken the same way. Present in shipped 6.0.0

## 6.1.0-prerelease002
- Annotations: the **4-point ellipse is drawn as an ellipse again** — the four clicks were kept as raw points and rendered as an open polyline, because the ellipse fit on the dip/strike plane only handled the 3-point case. A four-point ellipse is now built as two half-ellipses that share the major axis and differ only in the semi-minor axis
- Annotations: the **4-point ellipse is hidden from the geometry selector** for now. The geometry and its update/rendering path are unchanged, so existing annotations still load and draw
- Under Cursor: the read-out adds the picked point's **latitude, longitude and altitude** next to its cartesian position, in the same convention as the Coordinate System panel. The rows are omitted when the conversion is unavailable — a non-planetary reference frame, or a SPICE call that fails

## 6.1.0-prerelease001
- Annotations: **boolean operations** — union two or more selected annotations into one, or cut the selected annotation along a polyline stroke drawn on the terrain. The stroke colours green or red as a live answer to "would this cut". A union of disjoint operands explodes into one annotation per component, a union that would enclose a hole is refused rather than silently dropping it, and both operations undo in a single step
- Annotations: **move control points on the surface** — drag an annotation's vertices to new terrain positions in the new edit mode; Escape puts a grabbed point back, and moving a vertex onto a different surface is reported on screen

## 6.0.0
First stable release of the 6.0 line. The individual changes since 5.x are listed in the `6.0.0-prerelease*` and `6.0.0-rc*` entries below.

- Sequenced bookmarks: **playback keeps the camera pointing where the bookmarks point** — moving between two bookmarks that look the same way lost the view direction and swung the camera up into the sky for the whole segment. Stepping to a bookmark, and batch-rendered snapshots, were unaffected

## 6.0.0-rc2
- Snapshots: **batch-rendered images are no longer black** — sequenced-bookmark animations, panorama collections and command-line snapshot rendering all wrote empty frames, because the offscreen framebuffer the images were rendered into did not match the one the scene was prepared for

## 6.0.0-rc1
- Screenshots: **screenshots are written again** — this completes the fix started in prerelease9, which got the rendering statistics parsing right but left the image download failing. Taking a screenshot blocked the update thread while the render service was waiting for that very thread to release the scene, so the request timed out after 100 seconds and PRo3D froze meanwhile

## 6.0.0-prerelease9
- Surfaces: fixed **holes across OPC surfaces on Apple Silicon Macs** — cross-section clipping ran on every scene even with no cross-section defined, discarding fragments based on a per-vertex attribute that was never filled; Windows and Linux were unaffected
- Reference system: the **coordinate cross no longer vanishes** on click or scroll — refreshing up/north at the camera position also moved the cross's origin onto the camera
- Screenshots: fixed **screenshots failing** with a deserialization error on the `/rendering/stats.json` body
- Annotations: **lat/lon/alt columns** in the CSV export, and the annotation list shows the annotation text instead of its geometry type
- Groups: fixed group activation

## 6.0.0-prerelease8
- Groups: the **active group is visible again** in the surface, annotation, bookmark and GIS trees — the filled/outline circle indicator broke with the Aardvark.Media 5.7 icon set, and the active group name is now highlighted; folder icons are no longer black on the dark panels
- Surfaces: the **DistanceFilter** now explains itself — it only takes effect once a home position is set, so the (previously unlabeled) *Home Position* button moved next to the filter, shows `set`/`not set`, and both rows have tooltips
- Traverses: **sol label size** uses the same screen-size convention as annotation and scale-bar labels, in both the fast and the stable text mode; sizes stored in existing scenes are converted on load, so labels keep their size

## 6.0.0-prerelease7
- Snapshots: fixed a regression that prevented **bookmark / panorama snapshot animations from loading** in `PRo3D.Snapshots.exe` ("Could not read json File") — a required-vs-optional JSON read introduced by an earlier untested merge
- Snapshots: `PRo3D.Snapshots.exe` (the sequenced-bookmark / batch renderer) is now **bundled into the installers** alongside `PRo3D.Viewer`, not only in the standalone zip

## 6.0.0-prerelease6
- Navigation: the camera-mode dropdown now shows **MapView** even when no reference body is loaded — greyed out with a "needs a planet / reference body" note — instead of hiding the option entirely
- Release: restored the non-electron Windows standalone build (`PRo3D.Viewer-<version>-win-x64-standalone.zip`) attached to the draft release alongside the installers

## 6.0.0-prerelease5
- macOS: fixed PRo3D failing to start on Apple Silicon (and Intel) Macs — a stale x86_64 `libCooTransformation` bundled with the instrument-platform wrappers shadowed the correct-architecture SPICE native; removed it so SPICE/CooTransformation initializes on all platforms
- Profiles: multi-attribute profile data extraction and export
- MapView overview camera controller; small-body camera fixes (sky vector, pole guard)
- SBMT annotation import (points + ellipses, chunked UI groups)
- Instrument image projection testbed and fixes: SPICE kernel loading no longer depends on the process working directory; per-hierarchy OPC face-normal winding; `getRotationTrafo` returns honest `None` on failure; mbi-quaternion attitude without a spacecraft CK
- Per-computer user preferences (MapView WASD invert)

## 6.0.0-prerelease4-media57
- Updated to Aardvark.Media 5.7
- Switched from Suave to Giraffe
- Implemented report dialogs

## 6.0.0-prerelease4
- Drawing: added undo/redo support for drawing/annotation edits, including a fix for scenes created before this feature
- Groups: annotations now default to their group's color; removed the redundant top-menu annotation color picker
- Cross sections: added a file dialog for choosing a cross-section image
- RIMFAX: reworked surface selection visualization and added priority rendering so RIMFAX and rover traverse render correctly relative to each other; white-band discard for RIMFAX imagery moved to the traverse section
- Fixed the DnS (Drift and Stare) plane, which had stopped rendering

## 6.0.0-prerelease3
- Snapshots: fixed "could not find PRo3D.Snapshots.exe" — the snapshot/panorama renderer is now resolved beside the running executable and launched with that working directory (previously a relative path failed because SPICE init leaves the process working directory in the kernel config folder)

## 6.0.0-prerelease2
- Dashboards: default to the M2020 docking layout (includes the Traverse panel) and added "M2020" to the Change Mode menu so it can be selected

## 6.0.0-prerelease1
- Apple Silicon: native macOS arm64 builds — PRo3D now runs natively on M-series Macs (no Rosetta), alongside Intel macOS, Windows and Linux
- SPICE: updated to PRo3D.SPICE 1.0.9 with native CooTransformation/cspice libraries for macOS arm64
- Build/release: unified the GitHub draft release so the standalone zip and the installers share one draft, with consistent v-prefixed tags and commit provenance

## 5.9.0-prerelease1
- **Cross sections (experimental preview).** Place a cross section from a line annotation and render an extruded "curtain" along it. This is a preview feature; its model and UI may still change.
  - curtain: surface-relative texture mapping, smoother cross-section clip edge, adjustable base colour, and a button to remove a placed cross section
- Traverse: added a "Fast Text" toggle for sol-number labels — fast batched billboards (default) or numerically stable per-label rendering that does not jitter at distance
- Surface distance filter: fixed — it previously clipped the entire surface and ignored the distance value; now works correctly in stable view space
- Sequenced bookmarks: fixed a crash (NullReferenceException) when playing a sequence containing bookmarks with identical / coincident camera positions
- Camera & picking: fixed surface picks and placements firing while navigating — e.g. placing a coordinate system and then orbiting no longer re-places it
- OBJ surfaces: added a white-pixel discard render stage (with GUI checkbox) and a threshold modifier in surface properties
- removed debug logging that spammed the console during animation

## 5.6.0-prerelease2
- added cross sections
## 5.7.0-prerelease1
- MapView camera controller (overview mode)
- Profile data extraction / multi-attribute export
- MapView rotate fix under Ctrl modifier


## 5.5.0
- triangle Filter for Scene Objects (and Checkbox for de-activation added)
- Preview Cursor
- Recalculation of obj-KDTrees fixed
- Automatic recalculation of Orbit Center when change to ArcBall (to surface in camera center with fallback)
- Ellipse Tool with second kind of AxisEllipses (assymetric with 4Point Selection)


## 5.4.0
- planets updates for local resSys in transforamtions

## 5.3.0-prerelease1
- axis-ellipses added 
- area calculation for closed polygons and ellipses included
- surface intersection preview added

## 5.2.0-prerelease-hera-3
- Linux support   

## 5.2.0-prerelease-hera-2
- ellipse drawing

## 5.2.0-prerelease1            
- reworked trafo system

## 5.1.2           
- fixed legacy traverse scene file / m20 waypoint loading

## 5.1.1            
- added phobos/deimos/moon options in planet selection combo box.

## 5.1.1-prerelease-hera-8  
- ellipse drawing

## 5.1.1-prerelease-hera-7  
- ellipse drawing

## 5.1.0
- native dependency fix for mac

## 5.1.0-prerelease3
- native dependency fix for mac

## 5.1.0-prerelease2
- native dependency fix for mac

## 5.1.0-prerelease1
- native dependency fix for mac

## 5.0.7-prerelease1
- #516
- #525

## 5.0.7
- ViewPlan: lookAt function for distance points, changes pan and tilt
- Trafos: export/import trafos for specific surface

## 5.0.6
- ViewPlan: lookAt function for distance points, changes pan and tilt
- Trafos: export/import trafos for specific surface

## 5.0.5
- first official 5.0 release

## 5.0.4
- updated PRo3d.SPICE/fixed osx cootrafo build (again)

## 5.0.3
- updated PRo3d.SPICE/fixed osx cootrafo build (again)

## 5.0.2 
- updated PRo3d.SPICE/fixed osx cootrafo build

## 5.0.0 
- next major release preparation

## 4.27.0-prerelease2
- tweaked opc parameters
- 
## 4.27.0-prerelease1
- tweaked opc parameters
- 

## 5.0.0-prerelease-hera-7
- product style release for hera deliverable

## 4.26.0-prerelease1
- fixed surface priority
- improved handling of large trajectories
 
## 4.25.0-prerelease7
- distance- and trianglefilter fix
- fixed problem with sequenced bookmarks performance problem when a traverse is loaded
- fixed obj not being rendered with batch rendering

## 4.24.0
- fixed obj not being rendered with batch rendering

## 4.21.0-prerelease3
- bugfix contour lines

## 4.21.0-prerelease2
- Bugfix Entity creation
- Added new default Entities
- Spice Kernel is now loaded when a scene is loaded and a spice kernel is defined in GisApp

## 4.21.0-prerelease1
- added readme to opc-tool

## 4.24.0
- streamlined up kdtree loading

## 4.23.2   
- fixed sequenced bookmark loading in cross-platform scenarios https://github.com/pro3d-space/PRo3D/pull/391

## 4.23.1
- tweaked kdtree split limit epsilon for smaller kdtrees

## 4.23.0
- tweaked kdtree split limit epsilon for smaller kdtrees


## 4.22.0
- further improved kdtree loading on NTFS/macbook

## 4.21.0-prerelease3
- further improved kdtree loading on NTFS/macbook

## 4.21.0-prerelease2
- fixed kdtree loading on NTFS/mac
 
## 4.21.0-prerelease1
- added support to re-create kdtrees 
 
## 4.20.2
- opc tool now supports "ignoreMasterKdTree" option which can be used to force leaf kdtree construction

## 4.20.1
- added readme to opc-tool

## 4.20.0
- added opc tool

## 4.2.0-prerelease1
- added rake to annotations

## 4.20.0-prerelease1
- provex and multitexturing

## 4.12.0-prerelease10
- new trafo version
- distance filter for surface
- increased minimum value for depth image colors 

## 4.12.0-prerelease9
- bugfix sequenced bookmarks paths

## 4.12.0-prerelease8
- various fixes for focal length, batch rendering
- radiometry calculation changed

## 4.12.0-prerelease7
- #261 Zooming enhancements
- #167 radiometry

## 4.12.0-prerelease6
- show depth (+ gui and legend) in instrument view
- #234, snapshots: --renderDepth writes a depth image as tiff
- bugfix: #329 obj without textures import
- bugfix: #157 planet reset stopped
- bugfix: #324 traverse updates
- #314: surface transformation with pivot revised
- bugfix for "save footprint"

## 4.12.0-prerelease5
- opc rendering now works on linux

## 4.12.0-prerelease4
- opc rendering now works on linux

## 4.12.0-prerelease3
- workaround for case-sensitivity problem in isOpc: https://github.com/pro3d-space/PRo3D/issues/280

## 4.12.0-prerelease2
- testing linux deployment

## 4.12.0-prerelease1
- testing linux deployment

## 4.11.1
- #110, #126, #138, #144, #145, #166, #212, #231, #259,
- Transformations, hide exploration center, visibility of annotations- and scalebar text

## 4.11.0-prerelease4
- NewScene crash fixed: https://github.com/pro3d-space/PRo3D/issues/277

## 4.11.0-prerelease3
- #274: objs with multiple geometries fixed

## 4.10.3
- #179 and #246: serialization of viewplans
- #256: load scenes with wrong obj path and possibility to reload the obj

## 4.10.2
- build kdtrees for objs from faces of triangulated mesh copy for #264
- bugfix for large coordinates 
- load obj without textures; show vertex colors instead

## 4.10.1
- making projection measurments fit for profile extractions #247 containing to following features
  - exported projection measurements contain all sampling points
  - when creating a projection measurement users can control the sampling rate #203
  - the selected annotation can be exported as csv in the for of absolute elevation over distance #221
- also supports MSL traverse ingestion

## 4.10.0
- added configurable sampling scheme to measurement projections (viewpoint, sky) as requested in #203

## 4.9.7
- bugfix: near/farplane not set correctly in batch rendering [#241](https://github.com/pro3d-space/PRo3D/issues/241)

## 4.9.5
- fixed kdtree paths on osx
- switched to dotnet6 

## 4.9.4-prerelease3
- testing autodeploy

## 4.9.2-prerelease5
- bugfix: frustum now set correctly when batch rendering


## 4.9.1-prerelease3
- bugfix: frustum for batch rendering
- removed recording of animation, replaced with saving batch file directly (no looping, easing, splines, global animation for batch rendering)
- now allowing saving and restoring scene state for sequenced bookmark animations
- scene states for animation are now identified with data and time and listed under properties of sequenced bookmarks
- added traverses to scene state
- new import for objs with large coordinates

## 4.9.1-prerelease2
 
- bugfix: reading scene with sequenced bookmarks could lead to an error
- bugfix: scale bars not updated correctly when updating scene state for sequenced bookmarks

## 4.9.1-prerelease1

- sequenced bookmarks can now store scene state
- new animation features (easing, smooth path, looping, scene state is applied according to bookmarks)
- batch rendering can now use sequenced bookmarks and scene state
- anti-alisaing for batch rendering
- bugfix: wrong path opening when clicking on batch rendering output path

## 4.9.0-prerelease1

- geoJSON exports now contain sampled points of visible annotations [#217](https://github.com/pro3d-space/PRo3D/issues/217)

## 4.8.2-prerelease1
 
- electron build test   
   
## 4.7.0-prerelease1  

- added Continuous Export of Dip & Strike [#185](https://github.com/pro3d-space/PRo3D/issues/185)
- added Custom Background Color for Screenshots [#183](https://github.com/pro3d-space/PRo3D/issues/183)
- Integration of Mars2020 rover traverse [#127](https://github.com/pro3d-space/PRo3D/issues/127) also including custom sized waypoint labels [#154](https://github.com/pro3d-space/PRo3D/issues/154)

## 4.6.2-prerelease1

- adapted GeoJSON parser to read numeric values
- added file dialog to import traverses in the form of the specified GeoJSON M20_waypoints.json
- added datamodel and GUI to maintain multiple traverses
- added adjustable textsize for waypoints

## 4.6.1-prerelease2

- base 5.2 upgrade

## 4.6.1-prerelease1

- added viewplanner placement for traverse waypoints
- changed text positions for all annotations to center of the object
- fixed instrument view text scaling bug
- added waypoints file to resources

## 4.6.0-prerelease1

- revived viewplanner and footprint projection
- fixed triangle filter (was in projective space)
- added sequenced bookmarks (from other branch)

## 4.5.0-prerelease1

- added traverse loading and visualization (dots, text, lines)
- added local reference frames according to rover poses
- added flyto animation according to rover poses
- added list gui for sols and traverse visibility flags

## 4.4.4-prerelease1

- added csv export for vertical thickness computation
- added csv export of angular error values for dns computation

## 4.4.3-prerelease1

- added vertical thickness computation for TT (True Thickness) annotation tool

## 4.4.2-prerelease1

- added recalculation of all angular values dependent on north and up (dip and strike angle and azimuth, bearing, slope)

## 4.4.1-prerelease1

- fixed "box sequence must not be empty" exception when loading a scene with surfaces that have faulty paths

## 4.4.0-prerelease1

- added dip azimuth to true thickness tool [#17](https://github.com/pro3d-space/PRo3D/issues/17)
  - improved true thickness computation via point over plane height
- merged xzy coordinate system and renamed it to ENU (East North Up) [#117](https://github.com/pro3d-space/PRo3D/issues/117)
- added missing calculation numbers of measurements to csv export (slope, bearing, vertical distance, horizontal distance) [#100](https://github.com/pro3d-space/PRo3D/issues/100)
- added `showText`flag to annotations to show or hide text [#114](https://github.com/pro3d-space/PRo3D/issues/114)

## 4.3.0-prerelease1

- added xzy coordinate system and `sketchfab` transformation to support models created out of agisoft

## 4.2.0-prerelease1

- static screen-shot service that can be found in the `config` tab
- coordinate systems are inferred automatically mostly to distinguish between elipsoid (Mars, Earth) and Euclidean (None, JPL) / Rover Frame Systems

## 4.1.0-prerelease2

- fixed broken priority rendering

## 4.1.0-prerelease1

- using methods as described in `Quinn, D. P., & Ehlmann, B. L. (2019). A PCA‐based framework for determining remotely sensed geological surface orientations and their statistical quality. Earth and Space Science, 6(8), 1378-1408.`
  - using new method for plane fitting
  - added angular error measures
  - added versioned serialization and deserialzation
  - added export of dip and strike annotations as json for attitude integration (annotions>export>attitude planes (*.json))

## 4.0.3

* fixed arcball crash
* macbook pro amd graphics support
* removed automatic recent loading

## 4.0.1

- fixed "flyto animation does not reach destination" issue
- fixed issue with obj annotation when using flipZ https://github.com/pro3d-space/PRo3D/issues/98

## 4.0.0

contains features and fixes from all prereleases since 3.3.1

- features
  - Scalebar integration https://github.com/vrvis/PRo3D/issues/10
  - Import and Visualization of "SceneObjects" https://github.com/vrvis/PRo3D/issues/13
  - Geologic Surface Creation https://github.com/vrvis/PRo3D/issues/19
  - Mastcam-Z Improvements https://github.com/vrvis/PRo3D/issues/53
  - Adjust Focal Length https://github.com/vrvis/PRo3D/issues/54
  - Flip Z direction for surfaces and scene objects
  - Improved annotations performance https://github.com/vrvis/PRo3D/issues/60
  - new color correction UI + ordering of operations https://github.com/vrvis/PRo3D/issues/52
  - annotation picking
    - added picking tolerance in meters for annotation picking to viewconfig to address picking problems at orbital scale.
    - this tolerance does not affect the accuracy of the line picking itself
    - it rather affects performance: having a large tolerance for small scale scenes may result in unnecessary intersections tests
    - picking tolerance is serialized with view config (now version 2), older versions will be intialized with 0.01m
    - numeric control for picking tolerance directly next to interaction dropdown with text "eps.:"
    - removed unnecessary surface intersection computation when trying to pick annotations
    - added pixel-based real-time highlighting when `PickAnnotation` is active
  - annotation properties
    - added properties tab to docking GUI
    - currently only shows annotation properties when an annotation is selected
    - this will not show in already existing scenes. to reset the docking GUI and make properties visible press <kbd>F8</kbd> and save your scene afterwards.
  - geoJson export
    - added geoJSON export via menu > annotations > export xyz (*.json)
    - added geoJSON export via menu > annotations > export (*.json)
    - data is exported as `geometryCollection` of `geometry` objects with 3D coordinates `(lon, lat, alt)` computed via SPICE
  - coordinate prints
    - added print location / coordinate for point annotation
    - added print location / coordinate for bookmark location
    - added long lat alt prints via cootrafo
  - mac support (preliminary, unofficial, testing only)
- fixes
  - fixed screen space scaling of annotation spheres
  - changed lod metric to omit aggressive culling
  - added missing c libs on windows
  - updated CooTrafo build to release - should fix missing ucrtbase
  - fixed crash with goto animation and arc ball controller
  - fixed UNC aardium problem
  - current directory now set to main entry point location https://github.com/vrvis/PRo3D/issues/63, https://github.com/vrvis/PRo3D/issues/62
  - aardium path fix
  - Update navigationMode and exploreCenter in SaveScene and LoadScene
  - Import obj
  - LatLonAlt output sequence changed
  - isSurfaceFolder is always false for objs (in Surfaces) so the red exclamation icon in the little surface menu is shown  
  - fixed picking issues
  - tried to fix color picker history https://github.com/vrvis/PRo3D/issues/56
  - fixed dns colors
  - performance improvements for dns annotations
  - fixed multiselect
  - fixed duplication bug when moving multiple annotations via "select all" in a group mechanic
  - "select all" only selects all leaves in a group not including the leaves of sub groups
  - fixed problem with picking points on surface

## 4.0.0-prerelease6

- updated CooTrafo build to release - should fix missing ucrtbase

## 4.0.0-prerelease5

## 4.0.0-prerelease4

- fixed crash with goto animation and arc ball controller
- fixed screen space scaling of annotation spheres
- changed lod metric to omit aggressive culling
- added missing c libs on windows
- mac support (unofficial, testing only)

## 4.0.0-prerelease3

## 4.0.0-prerelease2

## 4.0.0-prerelease1

## 3.8.0-prerelease3

- fixed UNC aardium problem

## 3.8.0-prerelease3

- current directory now set to main entry point location https://github.com/vrvis/PRo3D/issues/63, https://github.com/vrvis/PRo3D/issues/62

## 3.8.0-prerelease2

- aardium path fix

## 3.8.0-prerelease1

- features:
  - Scalebar integration https://github.com/vrvis/PRo3D/issues/10
  - Import and Visualization of "SceneObjects" https://github.com/vrvis/PRo3D/issues/13
  - Geologic Surface Creation https://github.com/vrvis/PRo3D/issues/19
  - Mastcam-Z Improvements https://github.com/vrvis/PRo3D/issues/53
  - Adjust Focal Length https://github.com/vrvis/PRo3D/issues/54
  - Flip Z direction for surfaces and scene objects
  - Super slow annotations https://github.com/vrvis/PRo3D/issues/60
- bugfixes:
  - Update navigationMode and exploreCenter in SaveScene and LoadScene
  - Import obj
  - LatLonAlt output sequence changed
  - isSurfaceFolder is always false for objs (in Surfaces) so the red exclamation icon in the little surface menu is shown

## 3.7.0-prerelease6

- fixed picking issues
- tried to fix color picker history https://github.com/vrvis/PRo3D/issues/56

## 3.7.0-prerelease5

- new color correction UI + ordering of operations https://github.com/vrvis/PRo3D/issues/52
- fixed dns colors

## 3.7.0-prerelease4

- new color correction UI + ordering of operations https://github.com/vrvis/PRo3D/issues/52
- fixed dns colors

## 3.7.0-prerelease3

- added geoJSON export via menu > annotations > export xyz (*.json)

## 3.7.0-prerelease2

- performance improvements for dns annotations
- fixed multiselect

## 3.7.0-prerelease1

- added geoJSON export via menu > annotations > export (*.json)
- data is exported as `geometryCollection` of `geometry` objects with 3D coordinates `(lon, lat, alt)` computed via SPICE

## 3.6.1-prerelease1

- performance improvements take I

## 3.6.0-prerelease1

- fixed duplication bug when moving multiple annotations via "select all" in a group mechanic
- "select all" only selects all leaves in a group not including the leaves of sub groups

## 3.5.1-prerelease1

- added print location / coordinate for point annotation
- added print location / coordinate for bookmark location
- added long lat alt prints via cootrafo
## 3.4.1-prerelease2

- fixed problem with picking points on surface

## 3.4.1-prerelease1

- added properties tab to docking GUI
- currently only shows annotation properties when an annotation is selected
- this will not show in already existing scenes. to reset the docking GUI and make properties visible press F8 and save your scene afterwards.

## 3.4.0-prerelease2

* added picking tolerance in meters for annotation picking to viewconfig to address picking problems at orbital scale.
  * this tolerance does not affect the accuracy of the line picking itself
  * it rather affects performance: having a large tolerance for small scale scenes may result in unnecessary intersections tests
* picking tolerance is serialized with view config (now version 2), older versions will be intialized with 0.01m
* numeric control for picking tolerance directly next to interaction dropdown with text "eps.:"
* removed unnecessary surface intersection computation when trying to pick annotations

## 3.3.1

* csv export contains visible annotations only
* also added manualDipAngle and trueThickness result to export (NaN of not applicable to annotation)
* fixed error in AnnotationResultsSerialization
* single select annotations / multi select with ctrl + shift
* reactivated tooltips by default, -notooltip in command line supresses all tooltip displays
* fixed annotation flyto (could not reproduce anymore)
* added true thickness measurement tool TT to DrawAnnotation Geometry
* added units to measurement and dip and strike results
* removed positions from measurement properties
* changed direction of vertical distance computation

(contains changes from 3.1.4 prereleases)

## 3.2.1-prerelease

* test prerelease


## 3.2.0
* new deploy system 

