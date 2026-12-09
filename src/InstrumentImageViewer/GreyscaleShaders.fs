namespace Aardvark.Opc

open Aardvark.Base

// Own module and own uniform names (Grey*) so nothing clashes with ShadowHighlightShader,
// which is [<AutoOpen>] and already declares MinValue/MaxValue/InstrumentImage/...
module GreyscaleShaders =
    open FShade
    open Aardvark.Rendering.Effects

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
        /// black point on the normalized [0,1] image
        member x.GreyMin : float32 = uniform?GreyMin
        /// white point on the normalized [0,1] image
        member x.GreyMax : float32 = uniform?GreyMax
        member x.GreyUseColormap : bool = uniform?GreyUseColormap
        member x.GreyscaleImageSize : V2i = uniform?GreyscaleImageSize
        member x.ViewportSize : V2i = uniform?ViewportSize

    let greyscale (v : Vertex) =
            fragment {
            let vp  = uniform.ViewportSize
            let img = uniform.GreyscaleImageSize

            let vpAspect  = float32 vp.X  / float32 vp.Y
            let imgAspect = float32 img.X / float32 img.Y

            // fit the image inside the viewport, centered
            let hasImage = img.X > 0 && img.Y > 0

            let tc =
                if not hasImage then
                    v.tc                                   // nothing loaded: fill the window
                else
                    let vpAspect  = float32 vp.X  / float32 vp.Y
                    let imgAspect = float32 img.X / float32 img.Y
                    if vpAspect > imgAspect then    // window is wider than the image
                        let k = vpAspect / imgAspect
                        V2f((v.tc.X - 0.5f) * k + 0.5f, (v.tc.Y - 0.5f) * k + 0.5f)
                    else
                        let k = imgAspect / vpAspect
                        V2f((v.tc.X - 0.5f) * k + 0.5f, (v.tc.Y - 0.5f) * k + 0.5f)

            let outside = tc.X < 0.0f || tc.X > 1.0f || tc.Y < 0.0f || tc.Y > 1.0f

            let value = greyRawSampler.Sample(tc).X
            let range = max 0.000001f (uniform.GreyMax - uniform.GreyMin)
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