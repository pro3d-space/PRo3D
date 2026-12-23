# Texture Channels

Chooses which channel of a multi-channel texture layer a surface shows, by its index (0, 1, 2, …).
Some OPC layers store a vector per pixel, for example a surface normal, a gravity vector or
longitude / latitude / radius. A layer like that is drawn one channel at a time, and until now
that was always the first one (channel 0). The primary and the secondary texture each have their own
channel.

## Usage

Select the surface. In **Surfaces → Properties**, each texture has a channel drop-down directly
below it:

- **Primary Texture Channel** sets the channel of the base texture.
- **Secondary Texture Channel** sets the channel the transfer function maps (Ramp), or the one
  shown as it is (Passthrough). The Min / Max range and the contour lines apply to the chosen
  channel.

The drop-down lists the channel indices the chosen layer actually has: `0`, `1`, `2` for a
three-channel layer, `0`, `1` for a two-channel one, and so on. Channel 0 is the default. For most
multitexture layers with three channels, 0 represents X, 1 represents Y and 2 represents Z.

Choosing a **different** texture resets its channel to 0, because the old index may not exist in
the new layer. Choosing the same texture again keeps the channel.

A drop-down shows **`-`** as its only entry and is **greyed out** when there is nothing to choose:
no texture is selected, the layer has a single channel, or it is a DDS/TIFF image (see below).

## Which layers it applies to

The channel is honoured for **OpenEXR** layers only. Those are the multi-channel float layers
(`.exr`) that newer OPC exports write. When a layer loads, the selected channel is extracted into
a single-channel texture. Layers stored as DDS or TIFF ignore the selection and load whole, so an
RGB albedo texture still shows in colour.

To decide whether to grey the drop-down out, PRo3D looks the layer up in one patch of the OPC,
the same way the loader resolves it, and reads the channel count from that EXR file's header
(not its pixels). It does this once per OPC and layer, then keeps the result for the session.
If the count cannot be determined, for example because the OPC is not where the scene says,
the drop-down stays usable rather than locking you out, and offers `0`, `1` and `2`. A failed
look-up is not kept: PRo3D tries again the next time the texture is chosen or the properties are
shown, so a drive that was not mounted yet is picked up without a restart.

If a channel past the layer's last one is selected anyway (an unknown count, or a scene saved with
a channel for a layer that has since changed), the loader uses the **last** channel and writes
`out of bounds channel index` to the log.

## Persistence

The selection is saved with the scene, per surface: `primaryTextureLayer` and
`secondaryTextureLayer` hold the channel index. A missing key means no selection, which the loader
treats as channel 0. Scenes saved before this feature therefore load as they did.

## Implementation

- Model: `Surface.primaryTextureLayer` / `Surface.secondaryTextureLayer : Option<int>`
  (`src/PRo3D.Core/Surface-Model.fs`), set through the actions `SetPrimaryTextureChannel` /
  `SetSecondaryTextureChannel` (`src/PRo3D.Core/Surface/Surface-Properties.fs`).
- `TextureChannel.channelCount` (same file) finds the layer's file through
  `TexturePaths.tryGetLayer` / `TexturePaths.extractTexturePath`, with the loader's index mapping
  (`loaderLayerSlot`), and reads the count with `tryReadExrChannelCount`; `options` turns it
  into the offered indices (empty: `-`, greyed out; otherwise only the indices, no `-` entry, via `UI.dropDownOrEmptyText`).
- `SetPrimaryTexture` / `SetSecondaryTexture` reset the channel to `None` when the layer changes.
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
the actions (including the reset on a layer change), the layer/channel → `TextureId` mapping, the offered indices per channel count, the save/load round trip,
loading a scene saved before the field existed, the EXR header reader (synthetic headers, non-EXR
and truncated input), the loader's layer-index mapping and when the drop-down is greyed out. Checking the rendered result needs a
multi-channel EXR OPC, so it is manual: see [tests/layers.md](tests/layers.md) and TC 44 in the
test protocol.

See also [Feature-Multitexture.md](Feature-Multitexture.md).
