namespace Aardvark.Opc

open System.IO
open Aardvark.Base
open Aardvark.Rendering
open Aardvark.SceneGraph
open FSharp.Data.Adaptive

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

        colorMap
        |> AVal.map (fun selectedMap ->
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
        : ISg =

        let greyMin = blackPoint |> AVal.map (fun b -> float32 (b / 255.0))
        let greyMax =
            (blackPoint, whitePoint)
            ||> AVal.map2 (fun b w -> float32 ((max (b + 1.0) w) / 255.0))

        Sg.fullScreenQuad
        |> Sg.texture "GreyRawTexture" (createRawGreyscaleTexture sourcePath)
        |> Sg.texture "GreyColormapTexture" (createGreyscaleColormapTexture colorMap)
        |> Sg.uniform "GreyMin" greyMin
        |> Sg.uniform "GreyMax" greyMax
        |> Sg.uniform "GreyUseColormap" applyTransferFunction
        |> Sg.shader {
            do! DefaultSurfaces.trafo
            do! GreyscaleShaders.greyscale
        }