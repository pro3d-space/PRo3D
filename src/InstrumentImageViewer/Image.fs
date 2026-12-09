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

    /// GPU path: normalized [0,1] float32 values, full precision.
    let createRawGreyscaleTexture
        (sourcePath : aval<Option<string>>)
        : aval<ITexture> =

        AVal.custom (fun token ->
            match sourcePath.GetValue token with
            | Some path when File.Exists path ->
                match GreyscaleSource.tryLoad path with
                | Result.Ok source ->
                    let output = PixImage<float32>(Col.Format.Gray, V2i(source.width, source.height))
                    Array.blit source.values 0 output.Volume.Data 0 source.values.Length
                    PixTexture2d(PixImageMipMap [| output :> PixImage |], false) :> ITexture

                | Result.Error error ->
                    Log.warn "Could not load greyscale image %s: %s" path error
                    DefaultTextures.checkerboard.GetValue()

            | _ ->
                DefaultTextures.checkerboard.GetValue()
        )

    /// 256 x 1 lookup texture for the selected colormap.
    let createGreyscaleColormapTexture
        (colorMap : aval<ColorMap>)
        : aval<ITexture> =

        
        AVal.custom (fun token ->
            let selectedMap = colorMap.GetValue token
            let palette = PixImage<byte>(Col.Format.RGBA, V2i(256, 1))
            let mutable pixels = palette.GetMatrix<C4b>()

            for x in 0 .. 255 do
                pixels.[x, 0] <- GreyscaleColor.sampleColorMap selectedMap (float x / 255.0)

            PixTexture2d(PixImageMipMap [| palette :> PixImage |], false) :> ITexture
        )

    /// 256-bin histogram of the image after the black/white stretch
    /// (same logic as greyscaleCounts in the original App.fs, without the UI).
    let greyscaleCounts
        (sourcePath : aval<Option<string>>)
        (blackPoint : aval<float>)
        (whitePoint : aval<float>)
        : aval<int[]> =

        AVal.custom (fun token ->
            let counts = Array.zeroCreate<int> 256
            let black = blackPoint.GetValue token
            let white = max (black + 1.0) (whitePoint.GetValue token)

            match sourcePath.GetValue token with
            | Some path when File.Exists path ->
                match GreyscaleSource.tryLoad path with
                | Result.Ok source ->
                    for value in source.values do
                        let grey = 255.0 * float value
                        let bin =
                            255.0 * GreyscaleColor.clamp01 ((grey - black) / (white - black))
                            |> round
                            |> int
                        counts.[bin] <- counts.[bin] + 1
                | Result.Error error ->
                    Log.warn "Could not load greyscale histogram source: %s" error
            | _ -> ()

            counts
        )

    let createGreyscaleScene
        (sourcePath : aval<Option<string>>)
        (blackPoint : aval<float>)
        (whitePoint : aval<float>)
        (applyTransferFunction : aval<bool>)
        (colorMap : aval<ColorMap>)
        (imageWidth : aval<int>)
        (imageHeight : aval<int>)
        : ISg =

        let greyMin = blackPoint |> AVal.map (fun b -> float32 (b / 255.0))
        let greyMax =
            (blackPoint, whitePoint)
            ||> AVal.map2 (fun b w -> float32 ((max (b + 1.0) w) / 255.0))


        let imageSize =
            (imageWidth, imageHeight)
            ||> AVal.map2 (fun w h -> V2i(w, h))   

        Sg.fullScreenQuad
        |> CoreSg.texture "GreyRawTexture" (createRawGreyscaleTexture sourcePath)
        |> CoreSg.texture "GreyColormapTexture" (createGreyscaleColormapTexture colorMap)
        |> CoreSg.uniform "GreyMin" greyMin
        |> CoreSg.uniform "GreyMax" greyMax
        |> CoreSg.uniform "GreyUseColormap" applyTransferFunction
        |> CoreSg.uniform "GreyscaleImageSize" (imageSize)
        |> CoreSg.shader {
            do! DefaultSurfaces.trafo
            do! GreyscaleShaders.greyscale
        }

               
    let createSplineTexture
        (spline : aval<TransferSpline>)
        (samples : int)
        : aval<ITexture> =

        spline
        |> AVal.map (fun s ->
            let image = PixImage<float32>(Col.Format.Gray, V2i(samples, 1))
            let data = image.Volume.Data

            for i in 0 .. samples - 1 do
                let x = float i / float (samples - 1)
                data.[i] <- float32 (TransferSpline.evaluate s x)

            PixTexture2d(PixImageMipMap [| image :> PixImage |], false) :> ITexture)

    
    let createStretchedGreyscaleTexture
        (sourcePath : aval<Option<string>>)
        (blackPoint : aval<float>)
        (whitePoint : aval<float>)
        (applyColormap : aval<bool>)
        (colormap : aval<ColorMap>)
        : aval<ITexture> =

        AVal.custom (fun token ->
            match sourcePath.GetValue token with
            | Some path when File.Exists path ->
                match GreyscaleSource.tryLoad path with
                | Result.Ok source ->
                    let output = PixImage<byte>(Col.Format.RGBA, V2i(source.width, source.height))
                    let mutable pixels = output.GetMatrix<C4b>()

                    // black/white points are 0..255 on the display-normalized image
                    let black = blackPoint.GetValue token
                    let white = max (black + 1.0) (whitePoint.GetValue token)

                    let applyColormap = applyColormap.GetValue token
                    let selectedColorMap = colormap.GetValue token

                    for y in 0 .. source.height - 1 do
                        for x in 0 .. source.width - 1 do
                            let grey = 255.0 * float source.values.[y * source.width + x]
                            let stretched =
                                255.0 * GreyscaleColor.clamp01 ((grey - black) / (white - black))
                                |> round
                                |> byte

                            pixels.[x, y] <-
                                if applyColormap then
                                    GreyscaleColor.sampleColorMap
                                        selectedColorMap
                                        (float stretched / 255.0)
                                else
                                    C4b(stretched, stretched, stretched, 255uy)

                    PixTexture2d(
                        PixImageMipMap [| output :> PixImage |],
                        false
                    ) :> ITexture

                | Result.Error error ->
                    Log.warn "Could not load greyscale image %s: %s" path error
                    DefaultTextures.checkerboard.GetValue()

            | _ ->
                DefaultTextures.checkerboard.GetValue()
        )


    
    let colorMapDataUrl (colorMap : ColorMap) =
        let fileName = ColorMap.getColorMapFileName colorMap

        let resource =
            AppDomain.CurrentDomain.GetAssemblies()
            |> Array.tryPick (fun assembly ->
                assembly.GetManifestResourceNames()
                |> Array.tryFind (fun name ->
                    name.EndsWith(fileName, StringComparison.OrdinalIgnoreCase)
                )
                |> Option.map (fun resourceName ->
                    assembly, resourceName
                )
            )

        match resource with
        | Some (assembly, resourceName) ->
            use stream = assembly.GetManifestResourceStream(resourceName)
            use memory = new MemoryStream()

            stream.CopyTo(memory)

            sprintf
                "data:image/png;base64,%s"
                (Convert.ToBase64String(memory.ToArray()))

        | None ->
            ""
 
    let onResize (cb : V2i -> 'msg) =
        onEvent "onresize" ["{ X: $(this).width(), Y: $(this).height() }"]
            (List.head >> Pickler.json.UnPickleOfString >> cb)
    
    let view2DAnd3DImageAbsolute
        (sourceImagePath : aval<Option<string>>)
        (gpuSettings : aval<float * float * bool * float * float * float>)
        (colormap : aval<ColorMap>) 
        (imageWidth : aval<int>)
        (imageHeight : aval<int>)=

        let instrumentVisualization =
            createGreyscaleScene
                sourceImagePath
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

    let view (m : AdaptiveImage) =
        let content = 
            Html.table [ 
                Html.row "False Color:" [
                    
                    Html.SemUi.dropDown m.colorMap SetColorMap
                ]
            ]

        let transferFunctionPreview =
            Incremental.div
                AttributeMap.empty
                (
                    alist {
                        let! active = m.useFalseColor
                        let! colorMap = m.colorMap

                        if active then
                            yield
                                img [
                                    attribute "src" (colorMapDataUrl colorMap)
                                    style "display: block; width: 100%; height: 28px; margin-top: 10px;"
                                ]
                    }
                )

        require Html.semui (
            div [] [
                div [style "position: relative; paddingLeft: 25px; paddingTop: 25px; width: 100%"] [
                    content
                    transferFunctionPreview
                ]
            ]
        )