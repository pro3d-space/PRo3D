namespace Aardvark.Opc

open System
open System.IO
open System.Text.Json
open Aardvark.Base
open BitMiracle.LibTiff.Classic
open Aardvark.Opc.Model


// --- mostly Claude ---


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

    /// A JSON descriptor (e.g. "x.tif.json") is resolved to the image file it references:
    /// every string in it is tried as a path (absolute, or relative to the JSON's folder),
    /// TIFFs first.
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

        match candidates |> List.tryFind isTiffFile, candidates with
        | Some image, _
        | None, image :: _ ->
            Log.line "greyscale: %s -> image %s" jsonPath image
            Result.Ok image
        | None, [] ->
            Result.Error (
                sprintf "%s is JSON and none of its values is an existing file. Values: %s"
                    jsonPath (String.Join(" | ", strings)))

    /// Returns the actual image path and its kind; JSON is followed once.
    let private resolve (path : string) : Result<string * FileKind, string> =
        match sniff path with
        | JsonFile -> resolveJson path |> Result.map (fun image -> image, sniff image)
        | kind -> Result.Ok (path, kind)

    let resolveImagePath (path : string) : Result<string, string> =
        resolve path |> Result.map fst

    let private clamp01 (v : float) = if v < 0.0 then 0.0 elif v > 1.0 then 1.0 else v

    let private stretchRaw (path : string) (width : int) (height : int) (raw : float[]) =
        let rangeMin, rangeMax =
            match BandValueRange.compute raw with
            | Some r -> r.displayMin, r.displayMax
            | None -> 0.0, 1.0

        let scale = 1.0 / (rangeMax - rangeMin)
        let values =
            raw |> Array.map (fun v ->
                if Double.IsFinite v then float32 (clamp01 ((v - rangeMin) * scale)) else 0.0f)

        Log.line "greyscale: %s stretched from [%g, %g] to [0, 1]" path rangeMin rangeMax
        { width = width; height = height; values = values; rangeMin = rangeMin; rangeMax = rangeMax }

    /// Decodes once and checks the channel count on the decoded image.
    let private loadByteImage (path : string) : Result<GreyscaleSourceImage, string> =
        let image = PixImage<byte>(path)

        if image.ChannelCount <> 1 then
            Result.Error (sprintf "Not a single-channel greyscale image (%d channels): %s" image.ChannelCount path)
        else
            let width, height = image.Size.X, image.Size.Y
            let values = Array.zeroCreate<float32> (width * height)
            let channel = image.GetChannel(0L)

            for y in 0 .. height - 1 do
                let row = y * width
                for x in 0 .. width - 1 do
                    values.[row + x] <- float32 channel.[x, y] / 255.0f

            Result.Ok { width = width; height = height; values = values; rangeMin = 0.0; rangeMax = 255.0 }

    /// Opens the TIFF once: layout check and (for >8 bit) pixel read share the handle.
    let private loadTiff (path : string) : Result<GreyscaleSourceImage, string> =
        let deep =
            use tif = Tiff.Open(path, "r")
            if isNull tif then
                Some (Result.Error (sprintf "Could not open TIFF file: %s" path))
            else
                let samplesPerPixel = tif.GetFieldDefaulted(TiffTag.SAMPLESPERPIXEL).[0].ToInt()
                let bitsPerSample = tif.GetFieldDefaulted(TiffTag.BITSPERSAMPLE).[0].ToInt()

                if samplesPerPixel <> 1 then
                    Some (Result.Error (sprintf "Not a single-channel greyscale image (%d samples per pixel): %s" samplesPerPixel path))
                elif bitsPerSample > 8 then
                    TiffBandReader.readTiffBandAsFloat tif 0
                    |> Result.map (fun (w, h, raw) -> stretchRaw path w h raw)
                    |> Some
                else
                    None // 8-bit: let PixImage handle it (palette, MINISWHITE, ...)

        match deep with
        | Some result -> result
        | None -> loadByteImage path   // runs after the LibTiff handle is closed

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