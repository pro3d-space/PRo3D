namespace Aardvark.Opc

open System
open System.IO
open System.Text.Json
open Aardvark.Base
open BitMiracle.LibTiff.Classic
open Aardvark.Opc.Model

module GreyscaleSource =

    type private FileKind = TiffFile | JsonFile | OtherFile

    /// One read of the first bytes decides TIFF / JSON / other.
    let private sniff (path : string) : FileKind =
        try
            use stream = File.OpenRead path
            let header = Array.zeroCreate<byte> 64
            let n = stream.Read(header, 0, header.Length)

            let isTiff =
                n >= 4 &&
                ((header.[0] = 0x49uy && header.[1] = 0x49uy && (header.[2] = 42uy || header.[2] = 43uy) && header.[3] = 0uy) ||
                 (header.[0] = 0x4Duy && header.[1] = 0x4Duy && header.[2] = 0uy && (header.[3] = 42uy || header.[3] = 43uy)))

            if isTiff then TiffFile
            else
                let isSkippable (b : byte) =
                    b = 0xEFuy || b = 0xBBuy || b = 0xBFuy || b = 0x20uy || b = 0x09uy || b = 0x0Duy || b = 0x0Auy
                match header |> Seq.take n |> Seq.tryFind (isSkippable >> not) with
                | Some b when b = byte '{' || b = byte '[' -> JsonFile
                | _ -> OtherFile
        with _ ->
            OtherFile

    /// Kept for other callers.
    let isTiffFile (path : string) = sniff path = TiffFile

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

    let private resolveJson (path : string) : Result<string, string> =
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

        // sidecar convention: "x.png.json" describes "x.png"
        let sibling =
            if jsonPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) then
                let s = jsonPath.Substring(0, jsonPath.Length - ".json".Length)
                if File.Exists s then Some s else None
            else None

        match candidates |> List.tryFind isTiffFile, candidates, sibling with
        | Some image, _, _
        | None, image :: _, _
        | None, [], Some image ->
            Log.line "greyscale: %s -> image %s" jsonPath image
            Result.Ok image
        | None, [], None ->
            Result.Error (
                sprintf "%s is JSON, none of its values is an existing file and there is no sibling image. Values: %s"
                    jsonPath (String.Join(" | ", strings)))

    /// Returns the actual image path and its kind; JSON is followed once.
    let private resolve (path : string) : Result<string * FileKind, string> =
        match sniff path with
        | JsonFile -> resolveJson path |> Result.map (fun image -> image, sniff image)
        | kind -> Result.Ok (path, kind)

    let resolveImagePath (path : string) : Result<string, string> =
        resolve path |> Result.map fst

    /// Keeps the raw values: the stretch [rangeMin, rangeMax] -> [0, 1] happens in the shader,
    /// so nothing outside the display range is clipped away here.
    /// The only per-pixel work left is double -> float32 (the reader returns float[]).
    /// Non-finite values become rangeMin (black), as before; NaN must not reach the GPU,
    /// because min/max with NaN is undefined in GLSL and linear filtering would spread it.
    let private rawFloatImage (path : string) (width : int) (height : int) (raw : float[]) =
        let rangeMin, rangeMax =
            match BandValueRange.compute raw with
            | Some r when r.displayMax > r.displayMin -> r.displayMin, r.displayMax
            | Some r -> r.displayMin, r.displayMin + 1.0   // flat image: avoid a zero range
            | None -> 0.0, 1.0

        let fill = float32 rangeMin
        let values = raw |> Array.map (fun v -> if Double.IsFinite v then float32 v else fill)

        Log.line "greyscale: %s display range [%g, %g] (stretched on the GPU)" path rangeMin rangeMax
        { width = width; height = height; pixels = Floats values; rangeMin = rangeMin; rangeMax = rangeMax }

    /// Decodes once and checks the channel count on the decoded image.
    /// The bytes are kept as they are and uploaded as an R8 texture.
    let private loadByteImage (path : string) : Result<GreyscaleSourceImage, string> =
        let image = PixImage<byte>(path)

        //if image.ChannelCount <> 1 then
        //    Result.Error (sprintf "Not a single-channel greyscale image (%d channels): %s" image.ChannelCount path)
        //else
        let width, height = image.Size.X, image.Size.Y
        let volume = image.Volume

        let pixels =
            // a freshly decoded single-channel image is dense and row-major: take its array as is
            if volume.Origin = 0L && volume.DX = 1L && volume.DY = int64 width
                && volume.Data.LongLength = int64 width * int64 height then
                volume.Data
            else
                let data = Array.zeroCreate<byte> (width * height)
                let channel = image.GetChannel(0L)
                for y in 0 .. height - 1 do
                    let row = y * width
                    for x in 0 .. width - 1 do
                        data.[row + x] <- channel.[x, y]
                data

        Result.Ok { width = width; height = height; pixels = Bytes pixels; rangeMin = 0.0; rangeMax = 255.0 }

    /// Opens the TIFF once: layout check and (for >8 bit) pixel read share the handle.
    let private loadTiff (path : string) : Result<GreyscaleSourceImage, string> =
        let deep =
            use tif = Tiff.Open(path, "r")
            if isNull tif then
                Some (Result.Error (sprintf "Could not open TIFF file: %s" path))
            else
                let samplesPerPixel = tif.GetFieldDefaulted(TiffTag.SAMPLESPERPIXEL).[0].ToInt()
                let bitsPerSample = tif.GetFieldDefaulted(TiffTag.BITSPERSAMPLE).[0].ToInt()

                //if samplesPerPixel <> 1 then
                //    Some (Result.Error (sprintf "Not a single-channel greyscale image (%d samples per pixel): %s" samplesPerPixel path))
                if bitsPerSample > 8 then
                    TiffBandReader.readTiffBandAsFloat tif 0
                    |> Result.map (fun (w, h, raw) -> rawFloatImage path w h raw)
                    |> Some
                else
                    None // 8-bit: let PixImage handle it (palette, MINISWHITE, ...)

        match deep with
        | Some result -> result
        | None -> loadByteImage path   // runs after the LibTiff handle is closed

    // ------------------------------------------------------------------
    // Classification by band count (headers only where possible).
    //   1 band   -> greyscale
    //   2 bands  -> greyscale (grey + alpha, the first band is shown)
    //   3 bands  -> RGB
    //   > 3      -> multispectral
    // TIFFs with PHOTOMETRIC=RGB count as RGB even with a 4th (alpha) sample.
    // NetCDF / HDF5 files are always multispectral; their band count is not read here.
    // ------------------------------------------------------------------

    let kindOfBandCount (bands : int) : SourceImageKind =
        if bands > 3 then SourceImageKind.Multispectral
        elif bands = 3 then SourceImageKind.PlainRgbImage
        else SourceImageKind.GreyscaleImage

    /// NetCDF classic ("CDF\001" / "CDF\002") or HDF5 / NetCDF-4 signature.
    let private isNetCdfOrHdf5 (path : string) =
        try
            use stream = File.OpenRead path
            let header = Array.zeroCreate<byte> 8
            let n = stream.Read(header, 0, header.Length)
            let hdf5 = [| 0x89uy; 0x48uy; 0x44uy; 0x46uy; 0x0Duy; 0x0Auy; 0x1Auy; 0x0Auy |]
            (n = 8 && header = hdf5) ||
            (n >= 4 && header.[0] = byte 'C' && header.[1] = byte 'D' && header.[2] = byte 'F' && (header.[3] = 1uy || header.[3] = 2uy))
        with _ ->
            false

    /// Number of entries in an MBI manifest ("mbi_bands": [ ... ]), if the JSON is one.
    let private tryMbiBandCount (path : string) : Option<int> =
        try
            use document = JsonDocument.Parse(File.ReadAllText path)
            let root = document.RootElement
            if root.ValueKind = JsonValueKind.Object then
                match root.TryGetProperty "mbi_bands" with
                | true, bands when bands.ValueKind = JsonValueKind.Array -> Some (bands.GetArrayLength())
                | _ -> None
            else
                None
        with _ ->
            None

    let private classifyTiff (path : string) : Result<SourceImageKind * Option<int>, string> =
        use tif = Tiff.Open(path, "r")
        if isNull tif then
            Result.Error (sprintf "Could not open TIFF file: %s" path)
        else
            let samplesPerPixel = tif.GetFieldDefaulted(TiffTag.SAMPLESPERPIXEL).[0].ToInt()

            // PHOTOMETRIC has no default, so GetField can return null
            let photometric =
                match tif.GetField(TiffTag.PHOTOMETRIC) with
                | null -> -1
                | f -> f.[0].ToInt()

            let kind =
                if photometric = int Photometric.RGB || photometric = int Photometric.YCBCR then
                    SourceImageKind.PlainRgbImage
                else
                    kindOfBandCount samplesPerPixel

            Result.Ok (kind, Some samplesPerPixel)

    /// Decodes the image; ordinary raster formats are never multispectral.
    let private classifyRaster (path : string) : Result<SourceImageKind * Option<int>, string> =
        let channels = PixImage<byte>(path).ChannelCount
        let kind = if channels >= 3 then SourceImageKind.PlainRgbImage else SourceImageKind.GreyscaleImage
        Result.Ok (kind, Some channels)

    /// Kind and band count of an imported file.
    let tryClassify (path : string) : Result<SourceImageKind * Option<int>, string> =
        if not (File.Exists path) then
            Result.Error (sprintf "Image file does not exist: %s" path)
        else
            try
                if isNetCdfOrHdf5 path then
                    Result.Ok (SourceImageKind.Multispectral, None)
                else
                    match sniff path with
                    | JsonFile ->
                        match tryMbiBandCount path with
                        | Some bands when bands <> 1 ->
                            Result.Ok (kindOfBandCount bands, Some bands)
                        | _ ->
                            // single-band MBI or a sidecar: classify the image it points to
                            match resolveJson path with
                            | Result.Error e -> Result.Error e
                            | Result.Ok image when isTiffFile image -> classifyTiff image
                            | Result.Ok image -> classifyRaster image
                    | TiffFile -> classifyTiff path
                    | OtherFile -> classifyRaster path
            with error ->
                Result.Error error.Message

    /// Single entry point: existence, JSON, channel check and decode.
    let tryLoad (path : string) : Result<GreyscaleSourceImage, string> =
        if not (File.Exists path) then
            Result.Error (sprintf "Image file does not exist: %s" path)
        else
            try
                match resolve path with
                | Result.Error e -> Result.Error e
                | Result.Ok (image, TiffFile) -> loadTiff image
                | Result.Ok (image, _) -> loadByteImage image
            with error ->
                Result.Error error.Message