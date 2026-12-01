namespace Aardvark.Opc

open System
open System.IO
open System.Text.Json
open System.Collections.Concurrent
open Aardvark.Base
open BitMiracle.LibTiff.Classic


// --- mostly Claude ---

/// A single-channel image for greyscale mode, already normalized for display.
/// values are in [0, 1], row-major (index = y * width + x).
/// rangeMin / rangeMax are the raw data values that map to 0 and 1.
type GreyscaleSourceImage =
    {
        width    : int
        height   : int
        values   : float32[]
        rangeMin : float
        rangeMax : float
    }

/// Loads images for greyscale mode.
/// PixImage<byte> squeezes 16-bit and float TIFFs into 8 bits, which turns calibrated
/// data such as reflectance 0..0.5 black. TIFFs with more than 8 bits per sample are
/// therefore read raw and auto-stretched (foreground histogram, see BandValueRange);
/// everything else keeps the old 8-bit behaviour (value / 255).
/// Place this file after TiffBandReader.fs and before Image.fs in the .fsproj.
module GreyscaleSource =

    /// True if the file starts with a TIFF or BigTIFF header, regardless of its name.
    /// (LibTiff in the old TiffLoader also ignored the name, so "x.tif.json" loads too.)
    let isTiffFile (path : string) =
        try
            use stream = File.OpenRead path
            let header = Array.zeroCreate<byte> 4

            stream.Read(header, 0, 4) = 4 &&
                match header with
                | [| 0x49uy; 0x49uy; 42uy; 0uy |]        // "II*" little-endian TIFF
                | [| 0x4Duy; 0x4Duy; 0uy; 42uy |]        // "MM*" big-endian TIFF
                | [| 0x49uy; 0x49uy; 43uy; 0uy |]        // BigTIFF, little-endian
                | [| 0x4Duy; 0x4Duy; 0uy; 43uy |] -> true // BigTIFF, big-endian
                | _ -> false
        with _ ->
            false

    let private isTiff (path : string) =
        isTiffFile path

    /// SAMPLESPERPIXEL and BITSPERSAMPLE from the TIFF header.
    let private tryReadTiffLayout (path : string) : Option<int * int> =
        try
            use tif = Tiff.Open(path, "r")
            if isNull tif then
                None
            else
                let samplesPerPixel = tif.GetFieldDefaulted(TiffTag.SAMPLESPERPIXEL).[0].ToInt()
                let bitsPerSample = tif.GetFieldDefaulted(TiffTag.BITSPERSAMPLE).[0].ToInt()
                Some (samplesPerPixel, bitsPerSample)
        with _ ->
            None

    let private needsRawTiffLoading (path : string) =
        isTiff path &&
            match tryReadTiffLayout path with
            | Some (_, bitsPerSample) -> bitsPerSample > 8
            | None -> false

    let private looksLikeJson (path : string) =
        try
            use stream = File.OpenRead path
            let mutable b = stream.ReadByte()
            // skip UTF-8 BOM and whitespace
            while b = 0xEF || b = 0xBB || b = 0xBF || b = 0x20 || b = 0x09 || b = 0x0D || b = 0x0A do
                b <- stream.ReadByte()
            b = int '{' || b = int '['
        with _ ->
            false

    /// All string values anywhere in the JSON document.
    let private jsonStrings (path : string) : list<string> =
        use document = JsonDocument.Parse(File.ReadAllText path)

        let rec walk (element : JsonElement) : seq<string> =
            seq {
                match element.ValueKind with
                | JsonValueKind.String -> yield element.GetString()
                | JsonValueKind.Object -> for p in element.EnumerateObject() do yield! walk p.Value
                | JsonValueKind.Array -> for e in element.EnumerateArray() do yield! walk e
                | _ -> ()
            }

        walk document.RootElement
        |> Seq.filter (String.IsNullOrWhiteSpace >> not)
        |> List.ofSeq

    /// A JSON descriptor (e.g. "x.tif.json") is resolved to the image file it references:
    /// every string in it is tried as a path (absolute, or relative to the JSON's folder),
    /// TIFFs first. Any other file is returned unchanged.
    let resolveImagePath (path : string) : Result<string, string> =
        if not (looksLikeJson path) then
            Result.Ok path
        else
            let jsonPath = Path.GetFullPath path
            let directory = Path.GetDirectoryName jsonPath
            let strings = try jsonStrings jsonPath with _ -> []

            let candidates =
                strings
                |> List.choose (fun s ->
                    try
                        let s = if s.StartsWith("file:", StringComparison.OrdinalIgnoreCase) then Uri(s).LocalPath else s
                        let full = Path.GetFullPath(if Path.IsPathRooted s then s else Path.Combine(directory, s))
                        if File.Exists full && not (String.Equals(full, jsonPath, StringComparison.OrdinalIgnoreCase))
                        then Some full
                        else None
                    with _ ->
                        None
                )
                |> List.distinct

            match candidates |> List.tryFind isTiffFile, candidates with
            | Some image, _
            | None, image :: _ ->
                Log.line "greyscale: %s -> image %s" jsonPath image
                Result.Ok image
            | None, [] ->
                Result.Error (
                    sprintf "%s is JSON and none of its values is an existing file. Values: %s"
                        jsonPath (String.Join(" | ", strings)))

    let private isSingleChannelFile (path : string) : bool =
        if isTiff path then
            match tryReadTiffLayout path with
            | Some (samplesPerPixel, _) -> samplesPerPixel = 1
            | None -> false
        else
            try PixImage<byte>(path).ChannelCount = 1
            with _ -> false

    /// True for greyscale images. Reads only the header for TIFFs; follows JSON descriptors.
    let isSingleChannel (path : string) : bool =
        match resolveImagePath path with
        | Result.Ok image -> isSingleChannelFile image
        | Result.Error _ -> false

    let private clamp01 (value : float) =
        if value < 0.0 then 0.0 elif value > 1.0 then 1.0 else value

    let private loadRawTiff (path : string) : Result<GreyscaleSourceImage, string> =
        match TiffBandReader.tryReadTiffBandAsFloat path 0 with
        | Result.Error error ->
            Result.Error error

        | Result.Ok (width, height, raw) ->
            let rangeMin, rangeMax =
                match BandValueRange.compute raw with
                | Some range -> range.displayMin, range.displayMax
                | None -> 0.0, 1.0

            // BandValueRange guarantees rangeMax > rangeMin
            let scale = 1.0 / (rangeMax - rangeMin)

            let values =
                raw
                |> Array.map (fun value ->
                    if Double.IsFinite value then float32 (clamp01 ((value - rangeMin) * scale))
                    else 0.0f
                )

            Log.line "greyscale: %s stretched from [%g, %g] to [0, 1]" path rangeMin rangeMax

            Result.Ok {
                width = width
                height = height
                values = values
                rangeMin = rangeMin
                rangeMax = rangeMax
            }

    let private loadByteImage (path : string) : Result<GreyscaleSourceImage, string> =
        let source = PixImage<byte>(path).ToPixImage<byte>(Col.Format.Gray)
        let pixels = source.GetMatrix<byte>()
        let width = source.Size.X
        let height = source.Size.Y

        let values =
            Array.init (width * height) (fun index ->
                float32 pixels.[index % width, index / width] / 255.0f
            )

        Result.Ok {
            width = width
            height = height
            values = values
            rangeMin = 0.0
            rangeMax = 255.0
        }

    // keyed by path, size and write time, so an overwritten file is reloaded;
    // the black/white point sliders re-run the textures, this avoids re-decoding each time
    let private cache =
        ConcurrentDictionary<struct (string * int64 * int64), Lazy<Result<GreyscaleSourceImage, string>>>()

    let private tryLoadFile (path : string) : Result<GreyscaleSourceImage, string> =
        try
            let info = FileInfo path
            let key = struct (info.FullName, info.Length, info.LastWriteTimeUtc.Ticks)

            let load () =
                try
                    if needsRawTiffLoading path then loadRawTiff path
                    else loadByteImage path
                with error ->
                    Result.Error error.Message

            cache.GetOrAdd(key, fun _ -> lazy (load ())).Value
        with error ->
            Result.Error error.Message

    /// Loads a greyscale image; a JSON descriptor is first resolved to the image it references.
    let tryLoad (path : string) : Result<GreyscaleSourceImage, string> =
        match resolveImagePath path with
        | Result.Ok image -> tryLoadFile image
        | Result.Error error -> Result.Error error
