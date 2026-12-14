# Texture Channels

Chooses which channel of a multi-channel texture layer a surface shows: **X**, **Y** or **Z**.
Some OPC layers store a vector per pixel, for example a surface normal, a gravity vector or
longitude / latitude / radius. A layer like that is drawn one channel at a time, and until now
that was always the first one (X). The primary and the secondary texture each have their own
channel.

## Usage

Select the surface. In **Surfaces → Properties**, each texture has a channel drop-down directly
below it:

- **Primary Texture Channel** sets the channel of the base texture.
- **Secondary Texture Channel** sets the channel the transfer function maps (Ramp), or the one
  shown as it is (Passthrough). The Min / Max range and the contour lines apply to the chosen
  channel.

| Entry | Channel index |
|---|---|
| X | 0 (default) |
| Y | 1 |
| Z | 2 |

Changing the texture keeps the selected channel.

A drop-down is **greyed out** when there is nothing to choose: no texture is selected, the layer
has a single channel, or it is a DDS/TIFF image (see below). It still shows the stored selection.

## Which layers it applies to

The channel is honoured for **OpenEXR** layers only. Those are the multi-channel float layers
(`.exr`) that newer OPC exports write. When a layer loads, the selected channel is extracted into
a single-channel texture. Layers stored as DDS or TIFF ignore the selection and load whole, so an
RGB albedo texture still shows in colour.

To decide whether to grey the drop-down out, PRo3D looks the layer up in one patch of the OPC,
the same way the loader resolves it, and reads the channel count from that EXR file's header
(not its pixels). It does this once per OPC and layer, then keeps the result for the session.
If the count cannot be determined, for example because the OPC is not where the scene says,
the drop-down stays usable rather than locking you out.

The drop-down always offers X, Y and Z. If a channel past the layer's last one is selected
(only possible for a two-channel layer, or a scene saved with a channel for a layer that has
since changed), the loader uses the **last** channel and writes `out of bounds channel index`
to the log: a two-channel layer shows Y when Z is selected.

## Persistence

The selection is saved with the scene, per surface: `primaryTextureLayer` and
`secondaryTextureLayer` hold the channel index. A missing key means no selection, which the loader
treats as channel 0 (X). Scenes saved before this feature therefore load as they did.

## Implementation

- Model: `Surface.primaryTextureLayer` / `Surface.secondaryTextureLayer : Option<int>`
  (`src/PRo3D.Core/Surface-Model.fs`), set through the actions `SetPrimaryTextureChannel` /
  `SetSecondaryTextureChannel` (`src/PRo3D.Core/Surface/Surface-Properties.fs`).
- `TextureChannel.channelCount` (same file) finds the layer's file through
  `TexturePaths.tryGetLayer` / `TexturePaths.extractTexturePath`, with the loader's index mapping
  (`loaderLayerSlot`), and reads the count with `tryReadExrChannelCount`; `isSelectable` turns it
  into the drop-down's enabled state (`UI.dropDownWithEmptyTextEnabled`).
- `TextureChannel.toTextureId` (same file) turns a layer and a channel into the
  `Aardvark.GeoSpatial.Opc.TextureId` the OPC loader gets: `ChannelWithIndex i` with a channel
  selected, `NoChannelSelection` without one.
- `ViewerUtils.attributeParameters` passes the primary id (`Sg.AttributeParameters`), and
  `SecondaryTexture.Sg.applySecondaryTextureId` passes the secondary one
  (`src/PRo3D.Viewer/Viewer/Viewer-Utils.fs`). Both reach
  `Aardvark.GeoSpatial.Opc.TextureLoading.textureIdToTexture`, which extracts the channel from EXR
  files. The shaders are unchanged: the secondary-texture shader reads `.X` of the already
  single-channel texture.

## Tests

`src/Tests/Features/Section13_ContourMultitexturing.fs`, list *Texture channels* (TC-13.2):
the actions, the layer/channel → `TextureId` mapping, the channel labels, the save/load round trip,
loading a scene saved before the field existed, the EXR header reader (synthetic headers, non-EXR
and truncated input), the loader's layer-index mapping and when the drop-down is greyed out. Checking the rendered result needs a
multi-channel EXR OPC, so it is manual: see [tests/layers.md](tests/layers.md) and TC 44 in the
test protocol.

See also [Feature-Multitexture.md](Feature-Multitexture.md).
