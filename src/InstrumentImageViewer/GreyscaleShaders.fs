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

    let greyscale (v : Vertex) =
        fragment {
            let value = greyRawSampler.Sample(v.tc).X
            let range = max 0.000001f (uniform.GreyMax - uniform.GreyMin)
            let t = min 1.0f (max 0.0f ((value - uniform.GreyMin) / range))

            let result =
                if uniform.GreyUseColormap then
                    let n = float32 greyColormapSampler.Size.X
                    let u = (t * (n - 1.0f) + 0.5f) / n
                    greyColormapSampler.Sample(V2f(u, 0.5f))
                else
                    V4f(t, t, t, 1.0f)

            return result
        }