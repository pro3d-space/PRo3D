namespace PRo3D.Core.Surface

open System
open FSharp.Data.Adaptive

open Aardvark.Base
open Aardvark.Rendering
open Aardvark.UI
open Aardvark.UI.Primitives
open Aardvark.SceneGraph
open Aardvark.Data.Opc
open Aardvark.VRVis

open PRo3D
open PRo3D.Base
open PRo3D.Core
open PRo3D.Core.Surface

/// Which channel of a multi-channel texture layer a surface shows. The OPC loader
/// (Aardvark.GeoSpatial.Opc TextureLoading) extracts the selected channel of an EXR
/// layer into a single-channel texture; DDS/TIFF layers ignore the selection and
/// load whole. Without a selection the loader takes channel 0.
module TextureChannel =

    /// Channels offered when a layer's channel count cannot be determined: the three of
    /// the usual vector layers (normal, gravity, ...), so a failed probe never locks the
    /// control.
    let fallbackChannels = [ 0; 1; 2 ]

    /// The UI shows the plain channel index.
    let label (channel : int) = string channel

    /// The texture reference the OPC loader gets for a layer and an optional channel.
    let toTextureId (layer : Option<TextureLayer>) (channel : Option<int>) : Option<Aardvark.GeoSpatial.Opc.TextureId> =
        match layer, channel with
        | Some l, Some c ->
            Some { texture = Aardvark.GeoSpatial.Opc.TextureReference.LegacyId l.index
                   channel = Aardvark.GeoSpatial.Opc.ChannelReference.ChannelWithIndex c }
        | Some l, None ->
            Some { texture = Aardvark.GeoSpatial.Opc.TextureReference.LegacyId l.index
                   channel = Aardvark.GeoSpatial.Opc.ChannelReference.NoChannelSelection }
        | None, _ ->
            None

    /// Number of channels an OpenEXR stream declares in its header (the `channels`
    /// attribute, type `chlist`). Reads the header only, not the pixels. None when the
    /// stream is not an EXR file or the header is truncated or malformed.
    let tryReadExrChannelCount (stream : System.IO.Stream) : Option<int> =
        let exrMagic = 20000630
        try
            use r = new System.IO.BinaryReader(stream, System.Text.Encoding.ASCII, true)
            // header strings are null-terminated, at most 255 characters ("long names" flag)
            let readName () =
                let sb = System.Text.StringBuilder()
                let mutable b = r.ReadByte()
                while b <> 0uy && sb.Length <= 255 do
                    sb.Append(char b) |> ignore
                    b <- r.ReadByte()
                if b <> 0uy then None else Some (sb.ToString())
            // chlist: per channel name\0, pixel type (int), pLinear (byte), 3 reserved
            // bytes, x/y sampling (2 ints) = name + 17 bytes; the list ends with a \0
            let countChannels (data : byte[]) =
                let mutable i = 0
                let mutable n = 0
                while i < data.Length && data.[i] <> 0uy do
                    while i < data.Length && data.[i] <> 0uy do
                        i <- i + 1
                    i <- i + 17
                    n <- n + 1
                if i < data.Length then Some n else None
            if r.ReadInt32() <> exrMagic then None
            else
                r.ReadInt32() |> ignore // version and flags
                let rec attributes () =
                    match readName () with
                    | None | Some "" -> None // malformed, or the end of the header without channels
                    | Some name ->
                        match readName () with
                        | None -> None
                        | Some typ ->
                            let size = r.ReadInt32()
                            if size < 0 then None
                            elif name = "channels" && typ = "chlist" then
                                let data = r.ReadBytes size
                                if data.Length < size then None else countChannels data
                            else
                                let skipped = r.ReadBytes size
                                if skipped.Length < size then None else attributes ()
                attributes ()
        with
        | :? System.IO.EndOfStreamException -> None
        | :? System.IO.IOException -> None

    /// The entry of a patch's texture list the OPC loader uses for a layer index
    /// (`TextureReference.LegacyId`): patch.xml lists each texture followed by its
    /// weights, so `textureCount / 2` layers, and the loader wraps the index around them
    /// (Aardvark.GeoSpatial.Opc TextureLoading.textureIdToTexture).
    let loaderLayerSlot (textureCount : int) (layerIndex : int) =
        layerIndex % (max 1 (textureCount / 2))

    /// How many channels the file of `layer` holds in the OPC at `opcDir`, looked up in
    /// one patch the way the loader resolves it. Some n for EXR, Some 1 for DDS/TIFF
    /// (loaded whole, no channel to choose), None when it cannot be determined.
    let private probeChannelCount (opcDir : string) (layerIndex : int) : Option<int> =
        try
            let opcPaths = OpcPaths opcDir
            let patchesDir = opcPaths.Patches_DirAbsPath
            if not (System.IO.Directory.Exists patchesDir) then None
            else
                System.IO.Directory.EnumerateDirectories patchesDir
                |> Seq.tryFind (fun d -> System.IO.File.Exists(System.IO.Path.Combine(d, "patch.xml")))
                |> Option.bind (fun patchDir ->
                    let info = PatchFileInfo.load opcPaths (System.IO.Path.GetFileName patchDir)
                    let slot = loaderLayerSlot (List.length info.Textures) layerIndex
                    match Aardvark.GeoSpatial.Opc.TexturePaths.tryGetLayer info.Textures slot with
                    | Some texture, _ ->
                        let path = Aardvark.GeoSpatial.Opc.TexturePaths.extractTexturePath opcPaths texture
                        if not (System.IO.File.Exists path) then None
                        elif System.IO.Path.GetExtension(path).ToLowerInvariant() = ".exr" then
                            use stream = System.IO.File.OpenRead path
                            tryReadExrChannelCount stream
                        else
                            Some 1
                    | None, _ -> None
                )
        with e ->
            Log.warn "[TextureChannel] could not determine the channels of layer %d in %s: %s" layerIndex opcDir e.Message
            None

    /// Successful probes only: a failure (OPC not reachable yet, share not mounted, ...)
    /// is not stored, so the next lookup probes again instead of keeping the fallback
    /// for the rest of the session.
    let private channelCountCache =
        System.Collections.Concurrent.ConcurrentDictionary<struct (string * int), int>()

    /// Channel count of a surface's texture layer, from the first of the surface's OPCs
    /// that answers. A determined count is cached per OPC directory and layer: the probe
    /// opens one patch.xml and reads one EXR header, once. An undetermined one is retried
    /// on the next lookup.
    let channelCount (opcDirs : list<string>) (layer : TextureLayer) : Option<int> =
        opcDirs |> List.tryPick (fun dir ->
            let key = struct (dir, layer.index)
            match channelCountCache.TryGetValue key with
            | true, n -> Some n
            | false, _ ->
                match probeChannelCount dir layer.index with
                | Some n ->
                    channelCountCache.[key] <- n
                    Some n
                | None -> None
        )

    /// The channel indices offered for a layer with `channelCount` channels: 0 .. n-1 for
    /// a multi-channel layer; none for a single-channel layer or a DDS/TIFF image the
    /// loader reads whole; `fallbackChannels` when the count is unknown.
    let options (channelCount : Option<int>) : list<int> =
        match channelCount with
        | Some n when n > 1 -> List.init n id
        | Some _ -> []
        | None -> fallbackChannels

    /// Whether choosing a channel can change what is shown. False only when the layer is
    /// known to have a single channel, or to be a DDS/TIFF image the loader reads whole;
    /// unknown stays selectable, so a failed probe never locks the control.
    let isSelectable (channelCount : Option<int>) =
        not (List.isEmpty (options channelCount))

module SurfaceProperties =

    [<Literal>]
    let ramp = "Ramp"
    [<Literal>]
    let passthrough = "Passthrough"

    type Action =
        | SetFillMode    of FillMode
        | SetCullMode    of CullMode
        | SetName        of string
        | ToggleVisible 
        | ToggleIsActive
        | SetQuality     of Numeric.Action
        | SetTriangleSize of Numeric.Action
        | SetPriority    of Numeric.Action        
        | SetScalarMap   of Option<ScalarLayer>
        | SetPrimaryTexture of Option<TextureLayer>
        | SetPrimaryTextureChannel of Option<int>
        | SetSecondaryTexture of Option<TextureLayer>
        | SetSecondaryTextureChannel of Option<int>
        | SetTransferFunctionMode of Option<string>
        | SetTFMin of float
        | SetTFMax of float
        | SetColorMappingName of Option<string>
        | ToggleColorMapLegend
        | SetColorMapLegend of bool
        | SetTextureCombiner of TextureCombiner
        | SetBlendFactor of float
        | CountourAppMessage of ContourLineApp.Action
        | LatLonShaderMessage of LatLonShaderApp.Action
        | SetHomePosition
        | ToggleFilterByDistance 
        | ToggleFilterByTriangleSize
        | SetFilterDistance of Numeric.Action
        | ToggleHighlightSelected
        | ToggleHighlightAlways
        | ToggleTextureEnabled
        | PrintIdToConsole

    let update (model : Surface) (act : Action) =
        match act with
        | CountourAppMessage act ->
            { model with contourModel = ContourLineApp.update model.contourModel act }
        | LatLonShaderMessage act ->
            { model with latLonModel = LatLonShaderApp.update model.latLonModel act }
        | SetFillMode mode ->
            { model with fillMode = mode }
        | SetCullMode mode ->
            { model with cullMode = mode }
        | SetName s ->
            { model with name = s }
        | ToggleVisible ->
            { model with isVisible = not model.isVisible }
        | ToggleIsActive ->
            { model with isActive = not model.isActive }
        | ToggleFilterByTriangleSize -> 
            { model with filterByTriangleSize = not model.filterByTriangleSize }
        | SetTriangleSize a ->
            { model with triangleSize = Numeric.update model.triangleSize a}
        | ToggleFilterByDistance ->
            { model with filterByDistance = not model.filterByDistance }
        | SetFilterDistance a ->
            { model with filterDistance = Numeric.update model.filterDistance a}
        | SetQuality a ->
            { model with quality = Numeric.update model.quality a }
        | SetPriority a ->
            { model with priority = Numeric.update model.priority a }
        //| SetScaling a ->
        //    { model with scaling = Numeric.update model.scaling a }
        | SetScalarMap a -> 
            match a with
            | Some s -> 
                let scs = model.scalarLayers |> HashMap.alter s.index (Option.map(fun _ -> s))
                Log.error "[SurfaceProperties] %A" scs
                { model with selectedScalar = Some s} |> Console.print //; scalarLayers = scs 
            | None -> { model with selectedScalar = None }
        // A different layer resets its channel to the loader default (0): the old index
        // may not exist in the new layer.
        | SetPrimaryTexture texture when texture = model.primaryTexture ->
            model
        | SetPrimaryTexture texture ->
            { model with primaryTexture = texture; primaryTextureLayer = None } |> Console.print
        | SetPrimaryTextureChannel channel ->
            { model with primaryTextureLayer = channel } |> Console.print
        | SetSecondaryTexture texture when texture = model.secondaryTexture ->
            model
        | SetSecondaryTexture texture ->
            { model with secondaryTexture = texture; secondaryTextureLayer = None } |> Console.print
        | SetSecondaryTextureChannel channel -> 
            { model with secondaryTextureLayer = channel } |> Console.print
        | SetTransferFunctionMode (Some name) -> 
            match name with
            | _ when name = ramp -> 
                match model.transferFunction with
                | { tf = ColorMaps.TF.Ramp(_,_,_); textureCombiner = _ } -> model
                | _ -> { model with transferFunction = { model.transferFunction with tf = ColorMaps.TF.Ramp(0.0, 1.0, ColorMaps.colorMaps |> Map.toSeq |> Seq.head |> fst); } }
            | _ when name = passthrough-> 
                { model with transferFunction = { model.transferFunction with tf = ColorMaps.TF.Passthrough }}
            | _ -> 
                Log.warn "unkonwn tf mode: %s" name
                model
        | SetTransferFunctionMode None -> 
            model
        | SetTFMin min -> 
            { model with transferFunction = { model.transferFunction with tf = ColorMaps.TF.trySetMin min model.transferFunction.tf; } }
        | SetTFMax max -> 
            { model with transferFunction = { model.transferFunction with tf = ColorMaps.TF.trySetMax max model.transferFunction.tf; } }
        | SetColorMappingName None -> 
            model
        | SetColorMappingName (Some name) ->
            { model with transferFunction = { model.transferFunction with tf = ColorMaps.TF.trySetName name model.transferFunction.tf }  }
        | ToggleColorMapLegend ->
            { model with showColorMapLegend = not model.showColorMapLegend }
        | SetColorMapLegend show ->
            { model with showColorMapLegend = show }
        | SetTextureCombiner c ->
            { model with transferFunction = { model.transferFunction with textureCombiner = c } }
        | SetBlendFactor f -> 
            { model with transferFunction = { model.transferFunction with blendFactor = f }}
        | SetHomePosition -> model
        | ToggleHighlightSelected ->
            { model with highlightSelected = not model.highlightSelected }
        | ToggleHighlightAlways ->
            { model with highlightAlways = not model.highlightAlways }
        | ToggleTextureEnabled ->
            { model with textureEnabled = not model.textureEnabled }
        | PrintIdToConsole ->
            Log.line "\nname: %s"(model.name)
            Log.line "id  : %s"(model.guid.ToString())
            model
           
    let getTextures (layers : seq<AttributeLayer>) =
        layers 
        |> Seq.choose (fun x -> match x with | TextureLayer l -> Some l | _ -> None) 
        |> Seq.mapi(fun i x -> { x with index = i}) 
        |> IndexList.ofSeq

    let getScalars (layers : seq<AttributeLayer>) =
        layers 
        |> Seq.choose (fun x -> match x with | ScalarLayer l -> Some l | _ -> None) 
        |> Seq.mapi(fun i x -> { x with index = i}) 
        |> IndexList.ofSeq

    let getScalarsHmap (layers : seq<AttributeLayer>) =
        layers 
        |> Seq.choose (fun x -> match x with | ScalarLayer l -> Some l | _ -> None) 
        |> Seq.mapi(fun i x -> { x with index = i}) 
        |> Seq.map(fun x -> x.index, x)
        |> HashMap.ofSeq

    let mapTolist (input : amap<_,'a>) : alist<'a> = 
        input |> AMap.toASet |> AList.ofASet |> AList.map snd    
    
    let scalarLayerList (m:AdaptiveSurface) = 
        (m.scalarLayers |> mapTolist)

    //let getSelectedScalar (layer:aval<Option<MScalarLayer>>) = //: Option<ScalarLayer> =
    //    adaptive {
    //            let! layer = layer
    //            match layer with
    //             | Some l ->  let! current = l.Current
    //                          return SetScalarMap (Some current)
    //             | _-> return SetScalarMap None
    //        } |> AVal.force

          
    let view (model : AdaptiveSurface) =        
      require GuiEx.semui (
        Incremental.table (AttributeMap.ofList [clazz "ui celled striped inverted table unstackable"]) <|
            alist {
                // Html.row "Path:"        [Incremental.text (model.importPath |> AVal.map (fun x -> sprintf "%A" x ))]                
                yield Html.row "Name:"               [Html.SemUi.textBox model.name SetName ]
                yield Html.row "Visible:"            [GuiEx.iconCheckBox model.isVisible ToggleVisible ]
                yield Html.row "Active:"             [GuiEx.iconCheckBox model.isActive ToggleIsActive ]
                yield Html.row "Highlight Selected:" [GuiEx.iconCheckBox model.highlightSelected ToggleHighlightSelected ]
                yield Html.row "Highlight Always:"   [GuiEx.iconCheckBox model.highlightAlways ToggleHighlightAlways ]
                yield Html.row "Priority:"           [Numeric.view' [NumericInputType.InputBox] model.priority |> UI.map SetPriority ]       
                yield Html.row "Quality:"            [Numeric.view' [NumericInputType.Slider]   model.quality  |> UI.map SetQuality ]
                yield Html.row "TriangleFilter:"     [GuiEx.iconCheckBox model.filterByTriangleSize ToggleFilterByTriangleSize ]
                yield Html.row "TriangleSize:"       [Numeric.view' [NumericInputType.InputBox]   model.triangleSize  |> UI.map SetTriangleSize ]
                yield Html.row "DistanceFilter:"     [
                    GuiEx.iconCheckBox model.filterByDistance ToggleFilterByDistance
                    |> UI.wrapToolTip DataPosition.Bottom
                        "Hides all geometry farther away than FilterDistance from this surface's home position. Has no effect until a home position is set (see 'Home Position' below)."
                ]
                yield Html.row "FilterDistance:"     [
                    Numeric.view' [NumericInputType.InputBox] model.filterDistance |> UI.map SetFilterDistance
                    |> UI.wrapToolTip DataPosition.Bottom "Radius [m] around the home position kept visible when DistanceFilter is enabled."
                ]
                yield Html.row "Home Position:"      [
                    button [clazz "ui button tiny"; onClick (fun _ -> SetHomePosition )] [
                        i [clazz "home icon"] []
                        Incremental.text (model.homePosition |> AVal.map (function None -> "not set" | Some _ -> "set"))
                    ]
                    |> UI.wrapToolTip DataPosition.Bottom
                        "Stores the current camera position as this surface's home position - the reference point for DistanceFilter. Navigate to the spot of interest, then click."
                ]
                // Html.row "Scale:"       [Numeric.view' [NumericInputType.InputBox]   model.scaling  |> UI.map SetScaling ]
                yield Html.row "Fillmode:"           [Html.SemUi.dropDown model.fillMode SetFillMode]                
                yield Html.row "Scalars:"            [UI.dropDown'' (model |> scalarLayerList)  (AVal.map Adaptify.FSharp.Core.Missing.AdaptiveOption.toOption model.selectedScalar)  (fun x -> SetScalarMap (x |> Option.map(fun y -> y.Current |> AVal.force)))   (fun x -> x.label |> AVal.force)]
                // Html.row "Scalars:"     [UI.dropDown'' (model |> scalarLayerList)  model.selectedScalar   (fun x -> SetScalarMap (x |> Option.map(fun y -> y.Current ))) (fun x -> x.label |> AVal.force)]
                       
                yield Html.row "Cull Faces:"        [Html.SemUi.dropDown model.cullMode SetCullMode]

                yield Html.row "OPCx Info path:"    [div [style "max-width: 200px"] [Incremental.text (model.opcxPath |> AVal.map (function None -> "none" | Some p -> p))]]
                yield Html.row "Texture:"           [
                    GuiEx.iconCheckBox model.textureEnabled ToggleTextureEnabled
                    |> UI.wrapToolTip DataPosition.Bottom
                        "Off draws the surface in plain grey, shaded only by the lighting (sun lighting if on, else a light at the camera) - to compare geometry without the texture."
                ]
                // The channel indices the chosen layer offers; empty (shown as "-", greyed out)
                // without a texture or for a single-channel/DDS/TIFF layer. Probes the layer's
                // file once per OPC and layer (TextureChannel.channelCount caches).
                let channelOptions (texture : aval<Option<TextureLayer>>) : aval<list<int>> =
                    (model.opcPaths, texture) ||> AVal.map2 (fun opcDirs texture ->
                        match texture with
                        | Some layer -> TextureChannel.channelCount opcDirs layer |> TextureChannel.options
                        | None -> []
                    )

                let channelTip =
                    "Index of the channel of a multi-channel (EXR) texture layer to show. For most multitexture layers with three channels, 0 represents X, 1 represents Y and 2 represents Z. Shows '-' and is greyed out while no texture is chosen, or when the layer has a single channel or is an RGB image (DDS/TIFF), where there is nothing to choose."

                let channelDropDown (texture : aval<Option<TextureLayer>>) (channel : aval<Option<int>>) (change : Option<int> -> Action) =
                    let options = channelOptions texture
                    // No "-" entry beside the channels: None means channel 0, so it shows as 0.
                    // A channel past the layer's last one shows as the last, which is what the
                    // loader uses. No options: None, shown as the greyed-out "-".
                    UI.dropDownOrEmptyText
                        options
                        ((options, channel) ||> AVal.map2 (fun options channel ->
                            List.tryLast options
                            |> Option.map (fun last -> min last (Option.defaultValue 0 channel))))
                        change
                        TextureChannel.label
                        "-"
                    |> UI.wrapToolTip DataPosition.Bottom channelTip

                yield Html.row "Primary Texture:"   [UI.dropDown'' model.textureLayers model.primaryTexture  (fun x -> SetPrimaryTexture x) (fun x -> x.label)]
                yield Html.row "Primary Texture Channel:" [
                    channelDropDown model.primaryTexture model.primaryTextureLayer SetPrimaryTextureChannel
                ]
                
                let tfToName (tf : ColorMaps.TF) =
                    match tf with
                    | ColorMaps.TF.Ramp(_,_,_) -> ramp
                    | ColorMaps.TF.Passthrough -> passthrough
                
                yield Html.row "Transfer Function"    [ div [] [UI.dropDown'' (AList.ofList [ramp; passthrough]) (model.transferFunction |> AVal.map (fun tf -> Some (tfToName tf.tf))) SetTransferFunctionMode (fun a -> a)]]
                yield Html.row "Secondary Texture:"   [UI.dropDown'' model.textureLayers model.secondaryTexture (fun x -> SetSecondaryTexture x) (fun x -> x.label)]
                yield Html.row "Secondary Texture Channel:" [
                    channelDropDown model.secondaryTexture model.secondaryTextureLayer SetSecondaryTextureChannel
                ]
                
                let! tf = model.transferFunction

                yield Html.row "Texture Combiner" [Html.SemUi.dropDown (AVal.constant tf.textureCombiner) SetTextureCombiner]  
                        
                match tf.textureCombiner with
                | TextureCombiner.Blend -> 
                    yield 
                        Html.row "Blend Factor" [Aardvark.UI.NoSemUi.numeric { min = 0.0; max = 1.0; smallStep = 0.01; largeStep = 0.1 } "range" AttributeMap.empty (
                                tf.blendFactor |> AVal.constant 
                            ) SetBlendFactor
                        ]
                | _ -> 
                    ()

                match tf.tf with
                | ColorMaps.TF.Ramp(min,max,name) ->
                    yield Html.row "Min" [
                        yield Aardvark.UI.NoSemUi.numeric { min = 0.0; max = 1.0; smallStep = 0.01; largeStep = 0.1 } "text" AttributeMap.empty (
                            match tf.tf with 
                            | ColorMaps.TF.Ramp(min, max, name) -> min |> AVal.constant
                            | _ -> 0.0 |> AVal.constant
                        ) SetTFMin
                    ]
                    yield Html.row "Max" [
                        yield Aardvark.UI.NoSemUi.numeric { min = 0.0; max = 1.0; smallStep = 0.01; largeStep = 0.1 } "text" AttributeMap.empty (
                            match tf.tf with 
                            | ColorMaps.TF.Ramp(min, max, name) -> max |> AVal.constant
                            | _ -> 0.0 |> AVal.constant
                        ) SetTFMax
                    ]
                    let toColorMapName (tf : ColorMaps.TF) =
                        match tf with
                        | ColorMaps.TF.Ramp(_,_,s) -> Some s
                        | _ -> None

                    yield Html.row "Color Map" [
                        yield UI.dropDown'' (ColorMaps.colorMaps |> Map.toSeq |> Seq.map fst |> AList.ofSeq) (toColorMapName tf.tf |> AVal.constant) (fun x -> SetColorMappingName x) (fun s -> s)
                    ]
                    yield Html.row "show legend:" [
                        GuiEx.iconCheckBox model.showColorMapLegend ToggleColorMapLegend
                    ]
                | _ -> ()

                yield Html.row ""  [button [clazz "ui button tiny"; onClick (fun _ -> PrintIdToConsole )] [text "print id"]]
            }
      )

module ColorCorrectionProperties =    

    type Action =
        | SetContrast    of Numeric.Action
        | UseContrast    
        | SetBrightness  of Numeric.Action
        | UseBrightness  
        | SetGamma       of Numeric.Action
        | UseGamma       
        | SetColor       of ColorPicker.Action
        | UseColor
        | UseGrayScale

    let update (model : ColorCorrection) (act : Action) =        
      match act with
        | SetContrast c ->
            { model with contrast = Numeric.update model.contrast c }
        | UseContrast  ->
            { model with useContrast = (not model.useContrast) }
        | SetBrightness b ->
            { model with brightness = Numeric.update model.brightness b }
        | UseBrightness  ->
            { model with useBrightn = (not model.useBrightn) }
        | SetGamma g ->
            { model with gamma = Numeric.update model.gamma g }
        | UseGamma  ->
            { model with useGamma = (not model.useGamma) }
        | SetColor a ->
            { model with color = ColorPicker.update model.color a }
        | UseColor  ->
            { model with useColor = (not model.useColor) }
        | UseGrayScale  ->
            { model with useGrayscale = (not model.useGrayscale) }

    let view (paletteFile : string) (model : AdaptiveColorCorrection) =        
      require GuiEx.semui (
        Html.table [  
          Html.row ""                     []
          Html.row "use color:"           [GuiEx.iconCheckBox model.useColor UseColor ]
          Html.row "color:"               [ColorPicker.viewAdvanced ColorPicker.defaultPalette paletteFile "pro3d" true model.color |> UI.map SetColor ]
          Html.row "grayscale:"           [GuiEx.iconCheckBox model.useGrayscale UseGrayScale ]
          Html.row "use brightness:"      [GuiEx.iconCheckBox model.useBrightn UseBrightness ]
          Html.row "set brightness:"      [Numeric.view' [NumericInputType.Slider; NumericInputType.InputBox]   model.brightness  |> UI.map SetBrightness ] 
          Html.row "use contrast:"        [GuiEx.iconCheckBox model.useContrast UseContrast ] 
          Html.row "set contrast:"        [Numeric.view' [NumericInputType.Slider; NumericInputType.InputBox]   model.contrast  |> UI.map SetContrast ] 
          Html.row "use gamma:"           [GuiEx.iconCheckBox model.useGamma UseGamma ]
          Html.row "set gamma:"           [Numeric.view' [NumericInputType.Slider; NumericInputType.InputBox]   model.gamma  |> UI.map SetGamma ] 
        ]
      )


module RadiometryProperties =    

    type Action =
        | UseRadiometry
        | SetMinR    of Numeric.Action
        | SetMaxR    of Numeric.Action
        | SetMinG    of Numeric.Action
        | SetMaxG    of Numeric.Action
        | SetMinB    of Numeric.Action
        | SetMaxB    of Numeric.Action

    let update (model : Radiometry) (act : Action) =        
      match act with
        | UseRadiometry  ->
            { model with useRadiometry = (not model.useRadiometry) }
        | SetMinR minr ->
            { model with minR = Numeric.update model.minR minr }
        | SetMaxR maxr ->
            { model with maxR = Numeric.update model.maxR maxr }
        | SetMinG ming ->
            { model with minG = Numeric.update model.minG ming }
        | SetMaxG maxg ->
            { model with maxG = Numeric.update model.maxG maxg }
        | SetMinB minb ->
            { model with minB = Numeric.update model.minB minb }
        | SetMaxB maxb ->
            { model with maxB = Numeric.update model.maxB maxb }

    let view (model : AdaptiveRadiometry) =        
      require GuiEx.semui (
        Html.table [        
          Html.row "use radiometry:"      [GuiEx.iconCheckBox model.useRadiometry UseRadiometry ]
          Html.row "set min R:"      [Numeric.view' [NumericInputType.Slider; NumericInputType.InputBox]   model.minR  |> UI.map SetMinR ]
          Html.row "set max R:"      [Numeric.view' [NumericInputType.Slider; NumericInputType.InputBox]   model.maxR  |> UI.map SetMaxR ]
          Html.row "set min G:"      [Numeric.view' [NumericInputType.Slider; NumericInputType.InputBox]   model.minG  |> UI.map SetMinG ]
          Html.row "set max G:"      [Numeric.view' [NumericInputType.Slider; NumericInputType.InputBox]   model.maxG  |> UI.map SetMaxG ]
          Html.row "set min B:"      [Numeric.view' [NumericInputType.Slider; NumericInputType.InputBox]   model.minB  |> UI.map SetMinB ]
          Html.row "set max B:"      [Numeric.view' [NumericInputType.Slider; NumericInputType.InputBox]   model.maxB  |> UI.map SetMaxB ]
        ]
      )