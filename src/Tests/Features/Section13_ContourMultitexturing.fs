/// Section 13 — Contour Lines and Multitexturing
///   TC-13.1 (Contour Lines), TC-13.2 (Multitexturing), TC-13.3 (Cross Sections)
///
///   Contour lines go through ContourLineApp.update, multitexturing through
///   SurfaceProperties.update, cross sections through CrossSectionApp.update.
module PRo3D.Tests.Section13_ContourMultitexturing

open Aardvark.Base
open Aardvark.UI.Primitives              // Numeric, ColorPicker
open Aardvark.GeoSpatial.Opc             // TextureReference, ChannelReference

open Chiron
open Expecto

open PRo3D.Base                          // TextureCombiner
open PRo3D.Core
open PRo3D.Core.Surface                  // SurfaceProperties
open PRo3D.Tests

// TC-13.1 Contour Lines
let private contourTests =
    testList "Contour lines" [

        test "TC-13.1 contour lines start disabled" {
            Expect.isFalse ContourLineModel.initial.enabled "contours should be off by default"
        }

        test "TC-13.1 ToggleEnabled turns contour lines on" {
            let m = ContourLineApp.update ContourLineModel.initial ContourLineApp.Action.ToggleEnabled
            Expect.isTrue m.enabled "contour lines should be enabled after toggling"
        }

        test "TC-13.1 SetDistance changes the contour spacing" {
            let m = ContourLineApp.update ContourLineModel.initial (ContourLineApp.Action.SetDistance (Numeric.SetValue 25.0))
            Expect.floatClose Accuracy.high m.distance.value 25.0 "contour spacing should be 25"
        }

        test "TC-13.1 SetLineWidth changes the contour line width" {
            let m = ContourLineApp.update ContourLineModel.initial (ContourLineApp.Action.SetLineWidth (Numeric.SetValue 3.0))
            Expect.floatClose Accuracy.high m.width.value 3.0 "contour line width should be 3"
        }
    ]

// TC-13.4 LatLon Shader (graticule overlay)
let private latLonTests =
    testList "LatLon shader" [

        test "TC-13.4 the graticule starts disabled" {
            Expect.isFalse LatLonShaderModel.initial.enabled "the LatLon shader should be off by default"
        }

        test "TC-13.4 ToggleEnabled turns the graticule on" {
            let m = LatLonShaderApp.update LatLonShaderModel.initial LatLonShaderApp.Action.ToggleEnabled
            Expect.isTrue m.enabled "the graticule should be enabled after toggling"
        }

        test "TC-13.4 ToggleLat flips the parallel granularity it names" {
            let m = LatLonShaderApp.update LatLonShaderModel.initial (LatLonShaderApp.Action.ToggleLat 1)
            Expect.isTrue m.lat1 "the 1° parallels should be on after toggling"
            let m2 = LatLonShaderApp.update m (LatLonShaderApp.Action.ToggleLat 15)
            Expect.isFalse m2.lat15 "the 15° parallels should be off after toggling (on by default)"
            Expect.isTrue m2.lat1 "toggling 15° must not touch the 1° flag"
        }

        test "TC-13.4 ToggleLon flips the meridian granularity it names" {
            let m = LatLonShaderApp.update LatLonShaderModel.initial (LatLonShaderApp.Action.ToggleLon 5)
            Expect.isFalse m.lon5 "the 5° meridians should be off after toggling (on by default)"
            Expect.equal m.lon1 LatLonShaderModel.initial.lon1 "toggling 5° must not touch the 1° flag"
        }

        test "TC-13.4 ToggleLat ignores an unknown granularity" {
            let m = LatLonShaderApp.update LatLonShaderModel.initial (LatLonShaderApp.Action.ToggleLat 7)
            Expect.equal m LatLonShaderModel.initial "7° is not an offered level, model unchanged"
        }

        test "TC-13.4 the offered levels are 1, 5 and 15" {
            Expect.equal LatLonShaderApp.levels [ 1; 5; 15 ] "the graticule granularities are 1°, 5° and 15°"
        }

        test "TC-13.4 SetLineColor changes the line colour" {
            let m = LatLonShaderApp.update LatLonShaderModel.initial (LatLonShaderApp.Action.SetLineColor (ColorPicker.Action.SetColor C4b.Red))
            Expect.equal m.lineColor.c C4b.Red "the line colour should be red"
        }
    ]

// TC-13.2 Multitexturing — texture channel selection (docs/TextureChannels.md)
let private textureChannelTests =

    let layer : TextureLayer = { version = TextureLayer.current; label = "Normal"; index = 3 }

    let roundTrip (s : Surface) : Surface =
        s
        |> Json.serialize
        |> Json.formatWith JsonFormattingOptions.Pretty
        |> Json.parse
        |> Json.deserialize

    /// A minimal OpenEXR header: magic, version, a `compression` attribute, then the
    /// `channels` chlist with the given names, then the end-of-header null byte.
    let exrHeader (channelNames : list<string>) =
        use ms = new System.IO.MemoryStream()
        use w = new System.IO.BinaryWriter(ms)
        let cstr (s : string) = w.Write(System.Text.Encoding.ASCII.GetBytes s); w.Write 0uy
        w.Write 20000630                // magic
        w.Write 2                       // version 2, single part, scanlines
        cstr "compression"; cstr "compression"; w.Write 1; w.Write 0uy
        let chlist =
            use c = new System.IO.MemoryStream()
            use cw = new System.IO.BinaryWriter(c)
            for n in channelNames do
                cw.Write(System.Text.Encoding.ASCII.GetBytes n); cw.Write 0uy
                cw.Write 2              // pixel type FLOAT
                cw.Write [| 0uy; 0uy; 0uy; 0uy |] // pLinear + 3 reserved
                cw.Write 1; cw.Write 1  // x/y sampling
            cw.Write 0uy                // end of the channel list
            cw.Flush()
            c.ToArray()
        cstr "channels"; cstr "chlist"; w.Write chlist.Length; w.Write chlist
        w.Write 0uy                     // end of header
        w.Flush()
        ms.ToArray()

    let channelsOf (bytes : byte[]) =
        use s = new System.IO.MemoryStream(bytes)
        TextureChannel.tryReadExrChannelCount s

    testList "Texture channels" [

        test "TC-13.2 the EXR header of a three-channel layer reports three channels" {
            Expect.equal (channelsOf (exrHeader [ "X"; "Y"; "Z" ])) (Some 3) "X, Y, Z"
        }

        test "TC-13.2 the EXR header of a single-channel layer reports one channel" {
            Expect.equal (channelsOf (exrHeader [ "Y" ])) (Some 1) "one channel"
        }

        test "TC-13.2 a file that is not an EXR reports no channel count" {
            Expect.isNone (channelsOf (Array.init 64 byte)) "wrong magic number"
            Expect.isNone (channelsOf [||]) "empty file"
        }

        test "TC-13.2 a truncated EXR header reports no channel count" {
            let full = exrHeader [ "X"; "Y"; "Z" ]
            Expect.isNone (channelsOf full.[.. full.Length - 30]) "header cut inside the channel list"
        }

        test "TC-13.2 the channel drop-down is greyed out only for single-channel layers" {
            Expect.isTrue  (TextureChannel.isSelectable (Some 3)) "three channels: selectable"
            Expect.isTrue  (TextureChannel.isSelectable (Some 2)) "two channels: selectable"
            Expect.isFalse (TextureChannel.isSelectable (Some 1)) "single channel or DDS/TIFF: greyed out"
            Expect.isTrue  (TextureChannel.isSelectable None) "unknown: stays selectable"
        }

        test "TC-13.2 layer indices map onto patch textures the way the loader does" {
            // patch.xml lists texture + weights per layer: 6 entries = 3 layers
            Expect.equal (TextureChannel.loaderLayerSlot 6 0) 0 "layer 0"
            Expect.equal (TextureChannel.loaderLayerSlot 6 2) 2 "layer 2"
            Expect.equal (TextureChannel.loaderLayerSlot 6 4) 1 "an index past the layers wraps around"
            Expect.equal (TextureChannel.loaderLayerSlot 0 5) 0 "no textures: slot 0, no division by zero"
        }

        test "TC-13.2 the channel count of a layer in a missing OPC is unknown" {
            let missing = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pro3d-no-such-opc-" + string (System.Guid.NewGuid()))
            Expect.isNone (TextureChannel.channelCount [ missing ] layer) "no OPC, no count"
            Expect.isTrue (TextureChannel.channelCount [ missing ] layer |> TextureChannel.isSelectable) "so the drop-down stays usable"
        }

        test "TC-13.2 a new surface has no channel selected for either texture" {
            let s = makeSurface "s"
            Expect.isNone s.primaryTextureLayer "primary channel should default to None (loader default, channel 0)"
            Expect.isNone s.secondaryTextureLayer "secondary channel should default to None (loader default, channel 0)"
        }

        test "TC-13.2 SetPrimaryTextureChannel selects the channel" {
            let s = SurfaceProperties.update (makeSurface "s") (SurfaceProperties.Action.SetPrimaryTextureChannel (Some 2))
            Expect.equal s.primaryTextureLayer (Some 2) "the primary texture channel should be 2"
            Expect.isNone s.secondaryTextureLayer "the secondary channel must not change"
        }

        test "TC-13.2 SetPrimaryTextureChannel None resets the channel" {
            let s = SurfaceProperties.update (makeSurface "s") (SurfaceProperties.Action.SetPrimaryTextureChannel (Some 1))
            let s = SurfaceProperties.update s (SurfaceProperties.Action.SetPrimaryTextureChannel None)
            Expect.isNone s.primaryTextureLayer "the primary channel should be reset"
        }

        test "TC-13.2 changing the texture resets the selected channel" {
            let s = { makeSurface "s" with primaryTexture = Some layer; secondaryTexture = Some layer }
            let s = SurfaceProperties.update s (SurfaceProperties.Action.SetPrimaryTextureChannel (Some 2))
            let s = SurfaceProperties.update s (SurfaceProperties.Action.SetSecondaryTextureChannel (Some 1))
            let other = { layer with index = 0; label = "RGB" }
            let p = SurfaceProperties.update s (SurfaceProperties.Action.SetPrimaryTexture (Some other))
            Expect.isNone p.primaryTextureLayer "a different primary layer resets its channel"
            Expect.equal p.secondaryTextureLayer (Some 1) "the secondary channel is untouched"
            let q = SurfaceProperties.update s (SurfaceProperties.Action.SetSecondaryTexture (Some other))
            Expect.isNone q.secondaryTextureLayer "a different secondary layer resets its channel"
            Expect.equal q.primaryTextureLayer (Some 2) "the primary channel is untouched"
        }

        test "TC-13.2 choosing the same texture again keeps the selected channel" {
            let s = { makeSurface "s" with primaryTexture = Some layer }
            let s = SurfaceProperties.update s (SurfaceProperties.Action.SetPrimaryTextureChannel (Some 2))
            let s = SurfaceProperties.update s (SurfaceProperties.Action.SetPrimaryTexture (Some layer))
            Expect.equal s.primaryTextureLayer (Some 2) "same layer, same channel"
        }

        test "TC-13.2 the offered channels are the layer's channel indices" {
            Expect.equal (TextureChannel.options (Some 3)) [ 0; 1; 2 ] "three channels: 0, 1, 2"
            Expect.equal (TextureChannel.options (Some 2)) [ 0; 1 ] "two channels: no index 2"
            Expect.equal (TextureChannel.options (Some 5)) [ 0; 1; 2; 3; 4 ] "every channel of a wider layer"
            Expect.isEmpty (TextureChannel.options (Some 1)) "single channel or DDS/TIFF: nothing to choose ('-')"
            Expect.equal (TextureChannel.options None) [ 0; 1; 2 ] "unknown: the usual three"
            Expect.equal (TextureChannel.label 2) "2" "the label is the index"
        }

        test "TC-13.2 toTextureId with a channel requests that channel" {
            match TextureChannel.toTextureId (Some layer) (Some 1) with
            | Some id ->
                Expect.equal id.texture (TextureReference.LegacyId 3) "the layer index"
                Expect.equal id.channel (ChannelReference.ChannelWithIndex 1) "channel 1"
            | None -> failtest "expected a texture id"
        }

        test "TC-13.2 toTextureId without a channel leaves the choice to the loader" {
            match TextureChannel.toTextureId (Some layer) None with
            | Some id ->
                Expect.equal id.texture (TextureReference.LegacyId 3) "the layer index"
                Expect.equal id.channel ChannelReference.NoChannelSelection "no channel selection"
            | None -> failtest "expected a texture id"
        }

        test "TC-13.2 toTextureId without a texture gives no texture" {
            Expect.isNone (TextureChannel.toTextureId None (Some 2)) "no layer, no texture id"
        }

        test "TC-13.2 both channels survive a scene save and load" {
            let s =
                { makeSurface "s" with
                    primaryTexture        = Some layer
                    primaryTextureLayer   = Some 2
                    secondaryTexture      = Some { layer with index = 4; label = "Gravity" }
                    secondaryTextureLayer = Some 1 }
            let r = roundTrip s
            Expect.equal r.primaryTextureLayer (Some 2) "primary channel persisted"
            Expect.equal r.secondaryTextureLayer (Some 1) "secondary channel persisted"
        }

        test "TC-13.2 a scene saved before channel selection loads with no primary channel" {
            let s = { makeSurface "s" with primaryTexture = Some layer }
            let old =
                match Json.serialize s with
                | Json.Object o -> Json.Object (Map.remove "primaryTextureLayer" o)
                | other -> failtestf "a surface should serialize to a JSON object, got %A" other
            let r : Surface = Json.deserialize old
            Expect.isNone r.primaryTextureLayer "a missing field reads as None"
            Expect.equal r.primaryTexture (Some layer) "the texture itself is unaffected"
        }
    ]

// TC-13.2 Multitexturing
let private multiTextureTests =
    testList "Multitexturing" [

        test "TC-13.2 SetTextureCombiner selects the blend combiner" {
            let s = SurfaceProperties.update (makeSurface "s") (SurfaceProperties.Action.SetTextureCombiner TextureCombiner.Blend)
            Expect.equal s.transferFunction.textureCombiner TextureCombiner.Blend "the texture combiner should be Blend"
        }

        test "TC-13.2 SetBlendFactor sets the blend factor" {
            let s = SurfaceProperties.update (makeSurface "s") (SurfaceProperties.Action.SetBlendFactor 0.5)
            Expect.floatClose Accuracy.high s.transferFunction.blendFactor 0.5 "the blend factor should be 0.5"
        }

        test "TC-13.2 SetSecondaryTextureChannel selects the channel" {
            let s = SurfaceProperties.update (makeSurface "s") (SurfaceProperties.Action.SetSecondaryTextureChannel (Some 1))
            Expect.equal s.secondaryTextureLayer (Some 1) "the secondary texture channel should be 1"
        }

        textureChannelTests
    ]

// TC-13.3 Cross Sections
let private crossSectionTests =
    testList "Cross sections" [

        test "TC-13.3 the curtain starts disabled" {
            Expect.isFalse CrossSectionModel.initial.curtainEnabled "the curtain should be off by default"
        }

        test "TC-13.3 ToggleCurtainEnabled turns the curtain on" {
            let m = CrossSectionApp.update CrossSectionModel.initial CrossSectionAction.ToggleCurtainEnabled
            Expect.isTrue m.curtainEnabled "the curtain should be enabled after toggling"
        }

        test "TC-13.3 ToggleClippingEnabled flips clipping" {
            let m = CrossSectionApp.update CrossSectionModel.initial CrossSectionAction.ToggleClippingEnabled
            Expect.equal m.clippingEnabled (not CrossSectionModel.initial.clippingEnabled) "clipping should toggle"
        }

        test "TC-13.3 SetCurtainExtrusionDepth sets the depth" {
            let m = CrossSectionApp.update CrossSectionModel.initial (CrossSectionAction.SetCurtainExtrusionDepth (Numeric.SetValue 7.0))
            Expect.floatClose Accuracy.high m.curtainExtrusionDepth.value 7.0 "the extrusion depth should be 7"
        }

        test "TC-13.3 ChangeCurtainBaseColor sets the curtain colour" {
            let m = CrossSectionApp.update CrossSectionModel.initial
                        (CrossSectionAction.ChangeCurtainBaseColor (ColorPicker.Action.SetColor C4b.Red))
            Expect.equal m.curtainBaseColor.c C4b.Red "the curtain base colour should be red"
        }
    ]

let tests =
    testList "Section 13 — Contour Lines and Multitexturing" [
        contourTests
        latLonTests
        multiTextureTests
        crossSectionTests
    ]
