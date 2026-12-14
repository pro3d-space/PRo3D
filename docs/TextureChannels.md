# Texture Channels

Chooses which channel of a multi-channel texture layer a surface shows: **X**, **Y** or **Z**.
Some OPC layers store a vector per pixel, for example a surface normal, a gravity vector or
longitude / latitude / radius. A layer like that is drawn one channel at a time, and until now
that was always the first one (X). The primary and the secondary texture each have their own
channel.

## Usage

Select the surface. In **Surfaces → Properties**, each texture has a **Channel** drop-down
directly below it:

- **Primary Texture → Channel** sets the channel of the base texture.
- **Secondary Texture → Channel** sets the channel the transfer function maps (Ramp), or the one
  shown as it is (Passthrough). The Min / Max range and the contour lines apply to the chosen
  channel.

| Entry | Channel index |
|---|---|
| X | 0 (default) |
| Y | 1 |
| Z | 2 |

Changing the texture keeps the selected channel.

## Which layers it applies to

The channel is honoured for **OpenEXR** layers only. Those are the multi-channel float layers
(`.exr`) that newer OPC exports write. When a layer loads, the selected channel is extracted into
a single-channel texture. Layers stored as DDS or TIFF ignore the selection and load whole, so an
RGB albedo texture still shows in colour.

If a channel past the layer's last one is selected, the loader uses the **last** channel and
writes `out of bounds channel index` to the log. A single-channel EXR layer therefore looks the
same for X, Y and Z, and a two-channel layer shows Y when Z is selected. The surface's texture
layers do not record how many channels they have, so the drop-down always offers X, Y and Z.

## Persistence

The selection is saved with the scene, per surface: `primaryTextureLayer` and
`secondaryTextureLayer` hold the channel index. A missing key means no selection, which the loader
treats as channel 0 (X). Scenes saved before this feature therefore load as they did.

## Implementation

- Model: `Surface.primaryTextureLayer` / `Surface.secondaryTextureLayer : Option<int>`
  (`src/PRo3D.Core/Surface-Model.fs`), set through the actions `SetPrimaryTextureChannel` /
  `SetSecondaryTextureChannel` (`src/PRo3D.Core/Surface/Surface-Properties.fs`).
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
the actions, the layer/channel → `TextureId` mapping, the channel labels, the save/load round trip
and loading a scene saved before the field existed. Checking the rendered result needs a
multi-channel EXR OPC, so it is manual: see [tests/layers.md](tests/layers.md) and TC 44 in the
test protocol.

See also [Feature-Multitexture.md](Feature-Multitexture.md).
