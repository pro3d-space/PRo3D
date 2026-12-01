namespace Aardvark.Opc

open System
open Aardvark.Base
open BitMiracle.LibTiff.Classic

// --- mostly Claude ---

/// Low-level TIFF band access plus display-range statistics.
/// Lives before MbiLoader.fs in the .fsproj so both MbiLoader and TiffLoader can use it.
module TiffBandReader =

    let private readSampleAsFloat
        (sampleFormat : int)
        (bitsPerSample : int)
        (buffer : byte[])
        (offset : int)
        : float =

        match sampleFormat, bitsPerSample with
        | format, 8
            when format = int SampleFormat.UINT ->

            float buffer.[offset]

        | format, 8
            when format = int SampleFormat.INT ->

            float (sbyte buffer.[offset])

        | format, 16
            when format = int SampleFormat.UINT ->

            BitConverter.ToUInt16(buffer, offset)
            |> float

        | format, 16            
            when format = int SampleFormat.INT ->

            BitConverter.ToInt16(buffer, offset)
            |> float

        | format, 32
            when format = int SampleFormat.UINT ->

            BitConverter.ToUInt32(buffer, offset)
            |> float

        | format, 32
            when format = int SampleFormat.INT ->
                
            BitConverter.ToInt32(buffer, offset)
            |> float

        | format, 32 
            when format = int SampleFormat.IEEEFP ->

            BitConverter.ToSingle(buffer, offset)
            |> float

        | format, 64
            when format = int SampleFormat.IEEEFP ->

            BitConverter.ToDouble(buffer, offset)

        | _ ->
            failwithf
                "Unsupported TIFF SAMPLEFORMAT=%d BITSPERSAMPLE=%d."
                sampleFormat
                bitsPerSample






    let tryReadTiffBandAsFloat
        (path : string)
        (channelIndex : int)
        : Result<int * int * float[], string> =

        try
            use tif =
                Tiff.Open(path, "r")

            if isNull tif then
                Result.Error (
                    sprintf "Could not open TIFF file: %s" path
                )

            elif tif.IsTiled() then
                Result.Error (
                    "Per-channel loading currently supports scanline/strip TIFFs, but this TIFF is tiled."
                )

            else
                let width =
                    tif.GetFieldDefaulted(TiffTag.IMAGEWIDTH).[0]
                        .ToInt()

                let height =
                    tif.GetFieldDefaulted(TiffTag.IMAGELENGTH).[0]
                        .ToInt()

                let bitsPerSample =
                    tif.GetFieldDefaulted(TiffTag.BITSPERSAMPLE).[0]
                        .ToInt()

                let sampleFormat =
                    tif.GetFieldDefaulted(TiffTag.SAMPLEFORMAT).[0]
                        .ToInt()

                let samplesPerPixel =
                    tif.GetFieldDefaulted(TiffTag.SAMPLESPERPIXEL).[0]
                        .ToInt()

                let planarConfig =
                    tif.GetFieldDefaulted(TiffTag.PLANARCONFIG).[0]
                        .ToInt()

                if
                    channelIndex < 0 ||
                    channelIndex >= samplesPerPixel
                then
                    Result.Error (
                        sprintf
                            "Requested TIFF channel %d, but the valid range is 0..%d."
                            channelIndex
                            (samplesPerPixel - 1)
                    )

                elif bitsPerSample % 8 <> 0 then
                    Result.Error (
                        sprintf
                            "Packed TIFF samples with %d bits per sample are not supported."
                            bitsPerSample
                    )

                elif
                    planarConfig <> int PlanarConfig.CONTIG &&
                    planarConfig <> int PlanarConfig.SEPARATE
                then
                    Result.Error (
                        sprintf
                            "Unsupported TIFF PLANARCONFIG=%d."
                            planarConfig
                    )

                else
                    let bytesPerSample =
                        bitsPerSample / 8

                    let scanline =
                        Array.zeroCreate<byte> (tif.ScanlineSize())

                    let values =
                        Array.zeroCreate<float> (width * height)

                    for row in 0 .. height - 1 do
                        let samplePlane =
                            if planarConfig = int PlanarConfig.SEPARATE then
                                int16 channelIndex
                            else
                                0s

                        if not (
                            tif.ReadScanline(
                                scanline,
                                row,
                                samplePlane
                            )
                        ) then
                            failwithf
                                "Could not read TIFF scanline %d for channel %d."
                                row
                                channelIndex

                        for column in 0 .. width - 1 do
                            let sampleOffset =
                                if planarConfig = int PlanarConfig.SEPARATE then
                                    column * bytesPerSample
                                else
                                    (
                                        column * samplesPerPixel +
                                        channelIndex
                                    ) * bytesPerSample

                            let pixelIndex =
                                row * width + column

                            values.[pixelIndex] <-
                                readSampleAsFloat
                                    sampleFormat
                                    bitsPerSample
                                    scanline
                                    sampleOffset

                    Result.Ok (
                        width,
                        height,
                        values
                    )

        with error ->
            Result.Error error.Message

    /// SAMPLEFORMAT and BITSPERSAMPLE from the TIFF header, without reading pixels.
    let tryReadTiffSampleInfo (path : string) : Option<int * int> =
        try
            use tif = Tiff.Open(path, "r")
            if isNull tif then
                None
            else
                let sampleFormat = tif.GetFieldDefaulted(TiffTag.SAMPLEFORMAT).[0].ToInt()
                let bitsPerSample = tif.GetFieldDefaulted(TiffTag.BITSPERSAMPLE).[0].ToInt()
                Some (sampleFormat, bitsPerSample)
        with _ ->
            None

/// Value ranges for one band.
/// data*    : full finite range, used for the slider bounds of float data
/// display* : robust stretch, used as the initial / reset min-max of the transfer function
type BandValueRange =
    {
        dataMin    : float
        dataMax    : float
        displayMin : float
        displayMax : float
    }

/// What a band starts with in the UI: transfer-function min/max and slider bounds.
type BandDisplayRange =
    {
        defaultMin : float
        defaultMax : float
        sliderMin  : float
        sliderMax  : float
    }

module BandValueRange =

    /// Upper bound on samples used for percentiles; larger bands are strided.
    let private maxSamples = 1_000_000

    /// Pixels at or below this count as background (empty sky, masked areas).
    /// Same value as MinimumObjectSignal.init.signal, which the RGB composite uses for its
    /// foreground mask. For integer DN data it only excludes zeros.
    let backgroundThreshold = 0.002

    /// Below this many foreground samples the image is treated as having no distinct target.
    let private minForegroundSamples = 100

    /// Fraction clipped at each end of the foreground histogram (ImageJ-style auto contrast).
    let private clipFraction = 0.005

    let private percentile (sorted : float[]) (p : float) =
        sorted.[int (Math.Round(p * float (sorted.Length - 1)))]

    /// Full range plus an auto-contrast stretch.
    /// The stretch is taken from the cumulative histogram of the FOREGROUND only
    /// (finite values above backgroundThreshold), clipping 0.5 % at each end.
    /// Without this, a frame that is mostly empty background puts nearly all
    /// percentiles at 0, and a few bright pixels set the top, so the target ends up
    /// in the bottom few percent of the range and renders black.
    let compute (values : float[]) : Option<BandValueRange> =
        let stride = max 1 (values.Length / maxSamples)

        let finite =
            [|
                for i in 0 .. stride .. values.Length - 1 do
                    let v = values.[i]
                    if Double.IsFinite v then yield v
            |]

        if finite.Length = 0 then
            None
        else
            Array.sortInPlace finite

            let dataMin = finite.[0]
            let dataMax = finite.[finite.Length - 1]

            let dataMin, dataMax =
                if dataMax > dataMin then dataMin, dataMax else dataMin, dataMin + 1.0

            // finite is sorted, so the foreground is a suffix of it
            let firstForeground =
                match Array.tryFindIndex (fun v -> v > backgroundThreshold) finite with
                | Some i -> i
                | None -> finite.Length

            let foreground = finite.[firstForeground ..]

            let stretchSource =
                if foreground.Length >= minForegroundSamples then foreground else finite

            let displayMin, displayMax =
                let lo = percentile stretchSource clipFraction
                let hi = percentile stretchSource (1.0 - clipFraction)
                if hi > lo then lo, hi else dataMin, dataMax

            Log.line
                "value range: data [%g, %g], foreground %.1f%% of pixels, median %g, stretch [%g, %g]"
                dataMin
                dataMax
                (100.0 * float foreground.Length / float finite.Length)
                (percentile stretchSource 0.5)
                displayMin
                displayMax

            Some {
                dataMin = dataMin
                dataMax = dataMax
                displayMin = displayMin
                displayMax = displayMax
            }

    /// Reads one TIFF channel and computes its range.
    let tryComputeForTiffChannel (path : string) (channelIndex : int) : Option<BandValueRange> =
        match TiffBandReader.tryReadTiffBandAsFloat path channelIndex with
        | Result.Ok (_, _, values) ->
            compute values
        | Result.Error error ->
            Log.warn "Could not compute value range for %s channel %d: %s" path channelIndex error
            None