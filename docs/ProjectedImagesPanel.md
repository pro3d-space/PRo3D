# Projected Images panel: tabs and the detached Selected Image

The *Projected Images* panel (a docked panel, `projectedimages` in the window layout)
holds everything for [projecting instrument images](MultiImageProjection.md) onto the
surface. Below the SPICE hint at its top, a strip of four tabs splits it; the strip
stays at the top while the panel scrolls.

| tab | holds |
|---|---|
| **Selected Image** | the selected image: *Preview Image* (its 2D preview) and *Properties* (Data, Tone, False Colour) |
| **Settings** | *Projection Settings* (open by default) and *Instrument Settings* ([InstrumentFieldOfView.md](InstrumentFieldOfView.md)) |
| **Images** | *Filters*, *Image Library* (open by default) and *Image Search (STAC)* ([StacImageSearch.md](StacImageSearch.md)) |
| **Projected Images** | the projection stack, without sub-sections |

The panel opens on *Images*. Each tab keeps its state (open sections, inputs,
scroll position inside lists) while another one is shown. The open tab is not saved
with the scene, and a scene that is opened starts on *Images* again.

## Selected Image beside the main view

The *Selected Image* tab has a small **arrow** in its top-left corner. Click it and the
tab's content moves into the **main view**, along its right edge, i.e. next to the
docked panels, over the rendering. The arrow turns blue while it is on. Now you can
look at the selected image (its preview and settings) while working in another tab,
e.g. clicking through the library on *Images* or reordering the stack on *Projected
Images*.

- The overlay's header shows the image's file name. Its blue **arrow** (pointing
  right) puts the content back into the tab; so does the arrow on the tab, or
  *Show it here* on the *Selected Image* tab, which says where the content went.
- The overlay is shown only while the *Projected Images* panel is part of the window
  layout. Close the panel and the overlay goes too; reopen it (*Layout › Reopen
  Panel*) and it is back.
- The main view's tool strip moves to the overlay's left while it is shown, so the
  tools stay reachable.
- Clicks, the mouse wheel and the Delete key inside the overlay stay there: they do not
  move the camera, open the context menu or delete the selected annotation. Ctrl+Z,
  Ctrl+Y and Ctrl+S still undo, redo and save.
- The overlay is 380 px wide (at most the main view's width minus 80 px) and scrolls
  on its own.
- Not saved: a new session and an opened scene start with it off.

## For developers

- Model: `ProjectedImageListModel.panelTab` (`ProjectedImagesTab`) and
  `selectedImageDetached`; messages `SetPanelTab`, `ToggleSelectedImageDetached`
  (`src/PRo3D.Core/ProjectedImageList-Model.fs`).
- The tab content is built in `ProjectedImageListApp.view`; all four panes stay mounted
  and are hidden with `display: none`. The Selected Image content is
  `ProjectedImageListApp.selectedImagePanel`; it exists only once: the tab unmounts its
  copy while detached, because the 2D preview is a render control.
- The overlay is `ProjectedImageListApp.selectedImageOverlay` (via
  `GisApp.viewSelectedImageOverlay`), mounted by the `render` page in `ViewerGUI` while
  `selectedImageDetached` is on and `LayoutOps.panelIds` of the current layout contains
  `projectedimages`.
- Styles: `.pro3d-pi-*` and `.pro3d-selected-image-*` in
  `src/PRo3D.Viewer/resources/semui-overrides.css`; `.pro3d-selected-image-dock.open ~
  .pro3d-toolstrip` moves the tool strip.
