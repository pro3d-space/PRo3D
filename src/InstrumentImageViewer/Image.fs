namespace Aardvark.Opc

open System
open Aardvark.Base
open Aardvark.SceneGraph 
open Aardvark.UI
open Aardvark.UI.Primitives
open Aardvark.Rendering
open FSharp.Data.Adaptive

open System.IO

open Aardvark.Opc.Model

module CoreSg = Aardvark.SceneGraph.SgFSharp.Sg

module Image =

    // GPU path: 8-bit images as R8 (normalized by the GPU), deep images as raw R32F.
    // The source arrays are wrapped, not copied; the upload is the only copy.
    let createRawGreyscaleTexture
        (source : aval<Option<GreyscaleSourceImage>>)
        : aval<ITexture> =
        source |> AVal.map (function
            | Some s ->
                let size = V3l(int64 s.width, int64 s.height, 1L)
                let image =
                    match s.pixels with
                    | Bytes data  -> PixImage<byte>(Col.Format.Gray, data.CreateImageVolume size) :> PixImage
                    | Floats data -> PixImage<float32>(Col.Format.Gray, data.CreateImageVolume size) :> PixImage
                PixTexture2d(PixImageMipMap [| image |], false) :> ITexture
            | None ->
                DefaultTextures.checkerboard.GetValue())

    /// The embedded PNG for a colormap (the same file the UI preview strip shows).
    let private tryColorMapPng (colorMap : ColorMap) : byte[] option =
        let fileName = ColorMap.getColorMapFileName colorMap

        AppDomain.CurrentDomain.GetAssemblies()
        |> Array.tryPick (fun assembly ->
            assembly.GetManifestResourceNames()
            |> Array.tryFind (fun name -> name.EndsWith(fileName, StringComparison.OrdinalIgnoreCase))
            |> Option.map (fun resourceName ->
                use stream = assembly.GetManifestResourceStream(resourceName)
                use memory = new MemoryStream()
                stream.CopyTo(memory)
                memory.ToArray()))

    /// 256 colors of the selected colormap, read from the same PNG as the preview,
    /// sampled along the middle row. Falls back to the analytic approximation
    /// only if the PNG is missing or can't be decoded.
    let private colorMapLut (colorMap : ColorMap) : C4b[] =
        let fromPng =
            tryColorMapPng colorMap
            |> Option.bind (fun bytes ->
                try
                    use stream = new MemoryStream(bytes)
                    let image = PixImage.Load(stream).ToPixImage<byte>(Col.Format.RGBA)
                    let m = image.GetMatrix<C4b>()
                    let w, y = image.Size.X, image.Size.Y / 2
                    Some (Array.init 256 (fun i ->
                        let x = int (round (float i * float (w - 1) / 255.0))
                        m.[x, y]))
                with e ->
                    Log.warn "colormap %A: could not decode PNG (%s), using approximation" colorMap e.Message
                    None)

        match fromPng with
        | Some lut -> lut
        | None -> Array.init 256 (fun i -> GreyscaleColor.sampleColorMap colorMap (float i / 255.0))

    /// 256 x 1 lookup texture for the selected colormap.
    let createGreyscaleColormapTexture
        (colorMap : aval<ColorMap>)
        : aval<ITexture> =

        colorMap |> AVal.map (fun selectedMap ->
            let lut = colorMapLut selectedMap
            let palette = PixImage<byte>(Col.Format.RGBA, V2i(256, 1))
            let mutable pixels = palette.GetMatrix<C4b>()

            for x in 0 .. 255 do
                pixels.[x, 0] <- lut.[x]

            PixTexture2d(PixImageMipMap [| palette :> PixImage |], false) :> ITexture
        )

    let createGreyscaleScene
        (source : aval<Option<GreyscaleSourceImage>>)
        (blackPoint : aval<float>)
        (whitePoint : aval<float>)
        (applyTransferFunction : aval<bool>)
        (colorMap : aval<ColorMap>)
        (imageWidth : aval<int>)
        (imageHeight : aval<int>)
        : ISg =

        // Levels and the source's display stretch folded into one pair of uniforms,
        // expressed in the values the texture actually holds.
        let levels =
            AVal.map3 (fun (src : Option<GreyscaleSourceImage>) (b : float) (w : float) ->
                let lo, hi =
                    match src with
                    | Some s -> GreyscaleSourceImage.sampledRange s
                    | None -> 0.0, 1.0
                let span = hi - lo
                float32 (lo + span * b / 255.0),
                float32 (lo + span * (max (b + 1.0) w) / 255.0)
            ) source blackPoint whitePoint

        let greyMin = levels |> AVal.map fst
        let greyMax = levels |> AVal.map snd


        let imageSize =
            (imageWidth, imageHeight)
            ||> AVal.map2 (fun w h -> V2i(w, h))   

        Sg.fullScreenQuad
        |> CoreSg.texture "GreyRawTexture" (createRawGreyscaleTexture source)
        |> CoreSg.texture "GreyColormapTexture" (createGreyscaleColormapTexture colorMap)
        |> CoreSg.uniform "GreyMin" greyMin
        |> CoreSg.uniform "GreyMax" greyMax
        |> CoreSg.uniform "GreyUseColormap" applyTransferFunction
        |> CoreSg.uniform "GreyscaleImageSize" (imageSize)
        |> CoreSg.shader {
            do! DefaultSurfaces.trafo
            do! GreyscaleShaders.greyscale
        }

    let colorMapDataUrl (colorMap : ColorMap) =
        match tryColorMapPng colorMap with
        | Some bytes -> sprintf "data:image/png;base64,%s" (Convert.ToBase64String bytes)
        | None -> ""
 
    let onResize (cb : V2i -> 'msg) =
        onEvent "onresize" ["{ X: $(this).width(), Y: $(this).height() }"]
            (List.head >> Pickler.json.UnPickleOfString >> cb)
    
    let view2DAnd3DImageAbsolute
        (source : aval<Option<GreyscaleSourceImage>>)
        (gpuSettings : aval<float * float * bool * float * float * float>)
        (colormap : aval<ColorMap>) 
        (imageWidth : aval<int>)
        (imageHeight : aval<int>)=

        let instrumentVisualization =
            createGreyscaleScene
                source
                (AVal.map (fun (b, _, _, _, _, _) -> b) gpuSettings)
                (AVal.map (fun (_, w, _, _, _, _) -> w) gpuSettings)
                (AVal.map (fun (_, _, applyColormap, _, _, _) -> applyColormap) gpuSettings)
                colormap
                imageWidth
                imageHeight
            |> Sg.noEvents

        let cameraView = CameraView.look V3d.OOI V3d.OON V3d.OIO
        let frustum2D  = Frustum.ortho (Box3d(V3d(-1.0, -1.0, 0.1), V3d(1.0, 1.0, 10.0)))
            
        require Html.semui (
                div [] [
                    div [] [
                        // the 2D control
                        let leftControl = [style "position: fixed; left: 0; top: 0; width: 100%; height: 100%"; attribute "showLoader" "false"; onResize SetViewportSize]
                        renderControl (AVal.constant (Camera.create cameraView frustum2D)) leftControl instrumentVisualization
                    
                    ]
                ]
        )