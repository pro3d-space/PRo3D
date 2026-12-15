namespace Aardvark.Opc

open Aardvark.Base

open FShade
open Aardvark.Rendering.Effects

module GreyscaleShaders =

    let greyRawSampler =
        sampler2d {
            texture uniform?GreyRawTexture
            filter Filter.MinMagLinear
            addressU WrapMode.Clamp
            addressV WrapMode.Clamp
        }

    let greyColormapSampler =
        sampler2d {
            texture uniform?GreyColormapTexture
            filter Filter.MinMagLinear
            addressU WrapMode.Clamp
            addressV WrapMode.Clamp
        }

    type UniformScope with
        member x.GreyMin : float32 = uniform?GreyMin
        member x.GreyMax : float32 = uniform?GreyMax
        member x.GreyUseColormap : bool = uniform?GreyUseColormap
        member x.GreyscaleImageSize : V2i = uniform?GreyscaleImageSize
        member x.ViewportSize : V2i = uniform?ViewportSize        

    let greyscale (v : Vertex) =
        fragment {
        let vp  = uniform.ViewportSize
        let img = uniform.GreyscaleImageSize

        // fit the image inside the viewport, centered (letterbox / pillarbox)
        let hasImage = img.X > 0 && img.Y > 0 && vp.X > 0 && vp.Y > 0

        let tc =
            if not hasImage then
                v.tc
            else
                let vpAspect  = float32 vp.X  / float32 vp.Y
                let imgAspect = float32 img.X / float32 img.Y
                if vpAspect > imgAspect then
                    // viewport is wider: image fills the height, bars left and right
                    let k = vpAspect / imgAspect
                    V2f((v.tc.X - 0.5f) * k + 0.5f, v.tc.Y)
                else
                    // viewport is taller: image fills the width, bars top and bottom
                    let k = imgAspect / vpAspect
                    V2f(v.tc.X, (v.tc.Y - 0.5f) * k + 0.5f)

        let outside = tc.X < 0.0f || tc.X > 1.0f || tc.Y < 0.0f || tc.Y > 1.0f

        let value = greyRawSampler.Sample(tc).X
        // GreyMin/GreyMax are now in raw data units, which can be tiny (e.g. reflectance),
        // so the guard only protects against a zero range.
        let range = max 1e-30f (uniform.GreyMax - uniform.GreyMin)
        let t = min 1.0f (max 0.0f ((value - uniform.GreyMin) / range))

        let color =
            if uniform.GreyUseColormap then
                let n = float32 greyColormapSampler.Size.X
                let u = (t * (n - 1.0f) + 0.5f) / n
                greyColormapSampler.Sample(V2f(u, 0.5f))
            else
                V4f(t, t, t, 1.0f)

        return if outside then V4f(0.0f, 0.0f, 0.0f, 1.0f) else color
    }