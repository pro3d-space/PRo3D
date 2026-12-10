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
        (source : aval<Option<GreyscaleSourceImage>>)
        : aval<ITexture> =
        source |> AVal.map (function
            | Some s ->
                let output = PixImage<float32>(Col.Format.Gray, V2i(s.width, s.height))
                Array.blit s.values 0 output.Volume.Data 0 s.values.Length
                PixTexture2d(PixImageMipMap [| output :> PixImage |], false) :> ITexture
            | None ->
                DefaultTextures.checkerboard.GetValue())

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

    let createGreyscaleScene
        (source : aval<Option<GreyscaleSourceImage>>)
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
