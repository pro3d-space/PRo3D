namespace Aardvark.Opc.Model

open Aardvark.UI.Primitives
open Adaptify

open Aardvark.Base

type ColorMap =
    | Magma = 0
    | Plasma = 1
    | TwilightShifted = 2
    | Viridis = 3
    | PiYG = 4
    | Vanimo = 5 
    
type HistogramBin =
    {
        lower    : float
        upper    : float
        count    : int
        fraction : float
    }

type RgbSelectedBandHistogram =
    {
        label : string
        bandIndices : int[] option
        histogram : HistogramBin[]
    }

module ColorMap =
    let getColorMapFileName (map: ColorMap) =
        match map with
        | ColorMap.Magma -> "magma.png"
        | ColorMap.Plasma -> "plasma.png"
        | ColorMap.TwilightShifted -> "twilight_shifted.png"
        | ColorMap.Viridis -> "viridis.png"
        | ColorMap.PiYG -> "piyg.png"
        | ColorMap.Vanimo -> "vanimo.png"
        | _ -> "magma.png"

/// values in [0,1], row-major; rangeMin/rangeMax are the raw values mapped to 0 and 1.
[<ReferenceEquality>]
type GreyscaleSourceImage =
    {
        width    : int
        height   : int
        values   : float32[]
        rangeMin : float
        rangeMax : float
    }

[<ModelType>]
type Image =
    {
        colorMap        : ColorMap
        useFalseColor   : bool
        defaultMinValues : list<float>
        defaultMaxValues : list<float>
        inputMinValue : NumericInput
        inputMaxValue : NumericInput
        texture : string
    }

[<ModelType>]
type Model = { 
    source : Option<GreyscaleSourceImage>
    image  : Option<Image>
    sourceImagePath   : Option<string>
    applyTransferFunction : bool
    blackPoint : NumericInput
    whitePoint : NumericInput
    colormap : ColorMap
    viewportSize : V2i
    imageWidth : int
    imageHeight : int
}

type Action =
    | SetColorMap of ColorMap
    | SetBlackPoint of Numeric.Action
    | SetWhitePoint of Numeric.Action
    | ToggleTransferFunction 
    | LoadImage of string 
    | SetViewportSize of V2i
    | Nop

