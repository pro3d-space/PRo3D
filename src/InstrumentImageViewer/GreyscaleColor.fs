namespace Aardvark.Opc

open Aardvark.Base

// Moved here from ShadowHighlightViewer.fs so that Image.fs (which compiles earlier) can see it.
type ColorMap =
    | Magma = 0
    | Plasma = 1
    | TwilightShifted = 2
    | Viridis = 3
    | PiYG = 4
    | Vanimo = 5

module ColorMap =
    let all =
        [ ColorMap.Magma; ColorMap.Plasma; ColorMap.TwilightShifted
          ColorMap.Viridis; ColorMap.PiYG; ColorMap.Vanimo ]

    let next (map : ColorMap) =
        let i = all |> List.findIndex ((=) map)
        all.[(i + 1) % all.Length]

    let getColorMapFileName (map : ColorMap) =
        match map with
        | ColorMap.Magma -> "magma.png"
        | ColorMap.Plasma -> "plasma.png"
        | ColorMap.TwilightShifted -> "twilight_shifted.png"
        | ColorMap.Viridis -> "viridis.png"
        | ColorMap.PiYG -> "piyg.png"
        | ColorMap.Vanimo -> "vanimo.png"
        | _ -> "magma.png"

// Replaces ImageMath.clamp01 and RgbComposite.sampleColorMap from the original project.
module GreyscaleColor =

    let clamp01 (x : float) : float =
        if x < 0.0 then 0.0
        elif x > 1.0 then 1.0
        else x

    let private byteFrom01 value =
        byte (round (clamp01 value * 255.0))

    /// Analytic colormap approximation (same formulas as in ShadowHighlightViewer.fs).
    let sampleColorMap (colorMap : ColorMap) (normalizedValue : float) : C4b =
        let t = clamp01 normalizedValue

        let r, g, b =
            match colorMap with
            | ColorMap.Magma ->
                1.5 * t, t * t * 0.8, 0.25 + 0.75 * t * t * t
            | ColorMap.Plasma ->
                0.2 + 0.8 * t, 0.1 + 0.8 * (1.0 - abs (t - 0.5) * 2.0), 1.0 - 0.7 * t
            | ColorMap.Viridis ->
                0.25 + 0.55 * t, 0.15 + 0.85 * t, 0.75 - 0.55 * t
            | ColorMap.PiYG ->
                1.0 - t, 0.2 + 0.8 * (1.0 - abs (t - 0.5) * 2.0), t
            | ColorMap.TwilightShifted ->
                0.5 + 0.5 * sin (6.28318530718 * t),
                0.5 + 0.5 * sin (6.28318530718 * (t + 0.33)),
                0.5 + 0.5 * sin (6.28318530718 * (t + 0.66))
            | ColorMap.Vanimo ->
                t, 1.0 - abs (t - 0.5) * 2.0, 1.0 - t
            | _ ->
                t, t, t

        C4b(byteFrom01 r, byteFrom01 g, byteFrom01 b, 255uy)