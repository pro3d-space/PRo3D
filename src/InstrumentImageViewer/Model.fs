namespace Aardvark.Opc.Model

open Aardvark.UI.Primitives
open Adaptify

open Aardvark.Base

type ImageStatistics = {
    mean   : float
    median : float
}

type SourceImageKind =
    | Multispectral
    | PlainRgbImage
    | GreyscaleImage

type HistogramMode =
    | Raw       // y-scale from all bins (pure black / white included)
    | Scaled    // y-scale from bins 1..254 (pure black / white cut off at the top)
    | Output    // after the levels mapping (what the shader shows)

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

/// Pixel data exactly as it is uploaded to the GPU, row-major.
type GreyscalePixels =
    | Bytes  of byte[]      // 8-bit images -> R8 texture, sampled as 0..1
    | Floats of float32[]   // deep TIFFs   -> R32F texture, raw (unstretched) values

/// rangeMin/rangeMax are the raw values that map to black (0) and white (255).
/// The stretch itself is done in the shader (see GreyscaleSourceImage.sampledRange).
[<ReferenceEquality>]
type GreyscaleSourceImage =
    {
        width    : int
        height   : int
        pixels   : GreyscalePixels
        rangeMin : float
        rangeMax : float
    }

module GreyscaleSourceImage =
    /// The values the shader actually samples for black (0) and white (255).
    /// R8 textures are normalized by the GPU, so 0..255 arrives as 0..1.
    let sampledRange (s : GreyscaleSourceImage) =
        match s.pixels with
        | Bytes _  -> 0.0, 1.0
        | Floats _ -> s.rangeMin, s.rangeMax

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
    histogramMode : HistogramMode
    imageStatistics : Option<ImageStatistics>
    sourceImageKind : SourceImageKind
    bandCount : Option<int>     // bands of the imported file; None if not known (NetCDF / HDF5)
}

type Action =
    | SetColorMap of ColorMap
    | SetBlackPoint of Numeric.Action
    | SetWhitePoint of Numeric.Action
    | ToggleTransferFunction 
    | LoadImage of string 
    | SetViewportSize of V2i
    | StepHistogramMode of int  // -1 = previous mode, +1 = next mode
    | SetSourceImageKind of SourceImageKind
    | Nop