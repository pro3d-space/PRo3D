namespace Aardvark.Opc

open System
open System.Globalization
open Aardvark.Base
open Aardvark.UI
open Aardvark.UI.Primitives
open FSharp.Data.Adaptive

open System.IO

open Aardvark.Opc.Model

module App =

    module HistogramMode =
        let all = [| Raw; Scaled; Output |]

        let name = function
            | Raw    -> "Raw"
            | Scaled -> "Scaled"
            | Output -> "Output"

        let description = function
            | Raw    -> "all bins"
            | Scaled -> "without pure black / white"
            | Output -> "after levels, without pure black / white"

        let tooltip = function
            | Raw    -> "Raw: input levels 0–255, y-axis scaled to the tallest bin. Shows the true distribution, including clipped pure black / white."
            | Scaled -> "Scaled: input levels 0–255, y-axis ignores pure black (0) and white (255) when scaling. Same values as Raw, but scaled for better visibility."
            | Output -> "Output: levels after the black / white point mapping, i.e. what is displayed. Y-axis ignores 0 and 255."
        
        /// next (+1) or previous (-1) mode, wrapping around
        let step (d : int) (mode : HistogramMode) =
            let i = Array.findIndex ((=) mode) all
            all.[((i + d) % all.Length + all.Length) % all.Length]

    module Metadata =
      
        open System.Text.Json

        // finds a property with the given name anywhere in the JSON tree
        let rec private tryFindProperty (name : string) (e : JsonElement) : Option<JsonElement> =
            match e.ValueKind with
            | JsonValueKind.Object ->
                match e.TryGetProperty name with
                | true, v -> Some v
                | _ -> e.EnumerateObject() |> Seq.tryPick (fun p -> tryFindProperty name p.Value)
            | JsonValueKind.Array ->
                e.EnumerateArray() |> Seq.tryPick (tryFindProperty name)
            | _ -> None

        let private tryParse (json : string) : Option<ImageStatistics> =
            use doc = JsonDocument.Parse json
            match tryFindProperty "image_statistics" doc.RootElement with
            | None -> None
            | Some stats ->
                // "image_statistics": [ { ... } ]  -> first entry (one per band)
                let s =
                    if stats.ValueKind = JsonValueKind.Array then
                        if stats.GetArrayLength() > 0 then Some stats.[0] else None
                    else Some stats
                let num (o : JsonElement) (n : string) =
                    match o.TryGetProperty n with
                    | true, v when v.ValueKind = JsonValueKind.Number -> Some (v.GetDouble())
                    | _ -> None
                match s with
                | Some o ->
                    match num o "mean", num o "median" with
                    | Some mean, Some median -> Some { mean = mean; median = median }
                    | _ -> None
                | None -> None

        // the image itself (if it is a .json) or a sidecar next to it
        let private candidatePaths (imagePath : string) =
            [
                if Path.GetExtension(imagePath).ToLowerInvariant() = ".json" then imagePath
                imagePath + ".json"
                Path.ChangeExtension(imagePath, ".json")
            ] |> List.distinct

        let tryLoadStatistics (imagePath : string) : Option<ImageStatistics> =
            candidatePaths imagePath |> List.tryPick (fun p ->
                if File.Exists p then
                    try tryParse (File.ReadAllText p)
                    with e ->
                        Log.warn "Could not read image statistics from %s: %s" p e.Message
                        None
                else None)


    let initial : Model = {
        image = None;
        sourceImagePath = None;
        imageWidth = 0
        imageHeight = 0
        viewportSize = V2i.Zero
        colormap = ColorMap.Viridis
        blackPoint = { Numeric.init with min = 0.0; max = 254.0; step = 1.0; value = 0.0 }
        whitePoint = { Numeric.init with min = 0.0; max = 255.0; step = 1.0; value = 255.0 }
        applyTransferFunction = false
        source = None
        histogramMode = HistogramMode.Scaled
        imageStatistics = None
        sourceImageKind = SourceImageKind.GreyscaleImage
        bandCount = None
    }

    let private isPlainRgbImagePath (path : string) =
        match Path.GetExtension(path).ToLowerInvariant() with
        | ".png"
        | ".jpg"
        | ".jpeg"
        | ".webp" -> true
        | _ -> false

    let update (m : Model) (msg : Action) : Model =
        match msg with
        | SetColorMap cmap -> { m with colormap = cmap }

        | SetBlackPoint action ->
            let bp = Numeric.update m.blackPoint action
            { m with blackPoint = { bp with value = clamp 0.0 (m.whitePoint.value - 1.0) bp.value } }

        | SetWhitePoint action ->
            let wp = Numeric.update m.whitePoint action
            { m with whitePoint = { wp with value = clamp (m.blackPoint.value + 1.0) 255.0 wp.value } }

        | ToggleTransferFunction ->
            { m with applyTransferFunction = not m.applyTransferFunction }
        | LoadImage path ->
            let fullPath = Path.GetFullPath path

            let classification =
                if isPlainRgbImagePath fullPath then Result.Ok (SourceImageKind.PlainRgbImage, None)
                else GreyscaleSource.tryClassify fullPath

            match classification with
            | Result.Error error ->
                Log.warn "Could not determine the image kind of %s: %s" fullPath error
                m

            | Result.Ok (kind, bandCount) when kind <> SourceImageKind.GreyscaleImage ->
                // RGB and multispectral images: no pixels are loaded, the UI shows placeholders
                Log.warn "%A image recognized (%s bands): %s. Showing placeholder controls."
                    kind (bandCount |> Option.map string |> Option.defaultValue "unknown number of") fullPath
                {
                    m with
                        sourceImageKind = kind
                        bandCount = bandCount
                        sourceImagePath = Some fullPath
                        source = None
                        imageWidth = 0
                        imageHeight = 0
                        imageStatistics = Metadata.tryLoadStatistics fullPath
                        image =
                            Some {
                                colorMap = m.colormap
                                useFalseColor = false
                                defaultMinValues = [ 0.0 ]
                                defaultMaxValues = [ 255.0 ]
                                inputMinValue = m.blackPoint
                                inputMaxValue = m.whitePoint
                                texture = fullPath
                            }
                }

            | Result.Ok (_, bandCount) ->
                match GreyscaleSource.tryLoad fullPath with
                | Result.Error error ->
                    Log.warn "Could not load greyscale image: %s" error
                    m

                | Result.Ok source ->
                    {
                        m with
                            sourceImageKind = SourceImageKind.GreyscaleImage
                            bandCount = bandCount
                            sourceImagePath = Some fullPath
                            source = Some source
                            imageWidth = source.width
                            imageHeight = source.height
                            imageStatistics = Metadata.tryLoadStatistics fullPath
                            image =
                                Some {
                                    colorMap = m.colormap
                                    useFalseColor = false
                                    defaultMinValues = [ 0.0 ]
                                    defaultMaxValues = [ 255.0 ]
                                    inputMinValue = m.blackPoint
                                    inputMaxValue = m.whitePoint
                                    texture = fullPath
                                }
                    }
        | SetViewportSize size -> { m with viewportSize = size }
        | StepHistogramMode d ->
            { m with histogramMode = HistogramMode.step d m.histogramMode }
        | SetSourceImageKind kind -> { m with sourceImageKind = kind }
        | Nop -> m

    // ------------------------------------------------------------------
    // Range slider with two handles.
    // Two <input type=range> lie exactly on top of each other. Their tracks
    // ignore the mouse (pointer-events: none), only their (invisible) thumbs
    // catch it. The visible track, the highlighted range and the two knobs
    // are plain divs positioned from the model.
    // Thumb width = 14px  ->  everything is inset by 7px on both sides.
    //
    // Pseudo-element rules (::-webkit-slider-thumb) can't be inline styles,
    // so this small sheet is injected into <head> once via onBoot.
    // ------------------------------------------------------------------
    let private levelsCss =
        ".levels-range{-webkit-appearance:none;appearance:none;background:transparent;pointer-events:none;outline:none;}" +
        ".levels-range::-webkit-slider-runnable-track{-webkit-appearance:none;height:14px;background:transparent;border:none;}" +
        ".levels-range::-webkit-slider-thumb{-webkit-appearance:none;width:14px;height:14px;background:transparent;border:none;cursor:ew-resize;pointer-events:auto;}" +
        ".levels-info .levels-info-tip{display:none;}" +
        ".levels-info:hover .levels-info-tip{display:block;}"

    let private injectLevelsCss =
        "if(!document.getElementById('levels-css')){var s=document.createElement('style');s.id='levels-css';s.textContent='" +
        levelsCss + "';document.head.appendChild(s);}"

    let view
        (m : AdaptiveModel)
        (
            showAbsolute2DAnd3DImage :
                aval<Option<GreyscaleSourceImage>> ->
                aval<float * float * bool * float * float * float> ->     // gpuSettings
                DomNode<Action>
        ) =

        let greyscaleSource = m.source

        let rawHistogram =
            greyscaleSource |> AVal.map (fun s ->
                let h = Array.zeroCreate<int> 256
                match s with
                | Some source ->
                    match source.pixels with
                    | Bytes data ->
                        for v in data do
                            h.[int v] <- h.[int v] + 1
                    | Floats data ->
                        // raw values: rangeMin -> level 0, rangeMax -> level 255 (like the shader);
                        // values outside the display range pile up at 0 / 255, as before
                        let min = source.rangeMin
                        //let min = 0.0
                        let max = source.rangeMax
                        //let max = 1.0
                        let lo = float32 min
                        let scale = 255.0f / float32 (max - min)    
                        for v in data do
                            let x = (v - lo) * scale + 0.5f
                            let i = if x <= 0.0f then 0 elif x >= 255.0f then 255 else int x
                            h.[i] <- h.[i] + 1
                | None -> ()
                h
            )

        let inputCounts =
            rawHistogram |> AVal.map (fun h ->
                let counts = Array.zeroCreate<int> 256
                for i in 0 .. h.Length - 1 do
                    let b = min 255 (i * 256 / h.Length)
                    counts.[b] <- counts.[b] + h.[i]
                counts)

        let outputCounts : aval<int[]> =
            AVal.map3 (fun (h : int[]) (b : float) (w : float) ->
                let counts = Array.zeroCreate<int> 256
                let lo = b / 255.0
                let range = (max (b + 1.0) w) / 255.0 - lo
                for i in 0 .. h.Length - 1 do
                    if h.[i] > 0 then
                        let v = float i / float (h.Length - 1)          // value of fine bin i
                        let t = min 1.0 (max 0.0 ((v - lo) / range))    // same as the shader
                        let o = int (t * 255.0 + 0.5)                   // output level
                        counts.[o] <- counts.[o] + h.[i]
                counts) rawHistogram m.blackPoint.value m.whitePoint.value

        let displayedCounts : aval<int[]> =
            m.histogramMode |> AVal.bind (function
                | Output       -> outputCounts
                | Raw | Scaled -> inputCounts)

        // selects bin with most pixels that is not bin 0 or bin 255
        let histogramMax : aval<int> =
            (displayedCounts, m.histogramMode) ||> AVal.map2 (fun c mode ->
                match mode with
                | Raw -> max 1 (Array.max c)
                | Scaled | Output ->
                    let innerMax = Array.max c.[1 .. 254]
                    if innerMax > 0 then innerMax else max 1 (Array.max c))

        let histogramPath : aval<string> =
            (displayedCounts, histogramMax) ||> AVal.map2 (fun c maxC ->
                let maxC = float maxC
                let sb = Text.StringBuilder "M0,100"
                // 1 screen pixel in viewBox units (box is 120 px tall, viewBox 100 units). 
                /// Any non-zero bins will always be at least 1 px tall, so they are visible.
                let onePixel = 100.0 / 120.0
                for i in 0 .. 255 do
                    let y = max 0.0 (100.0 - 100.0 * float c.[i] / maxC)
                    // any bin that holds pixels is at least 1 px tall
                    let y = if c.[i] > 0 then min y (100.0 - onePixel) else y
                    sb.Append(String.Format(CultureInfo.InvariantCulture, " L{0},{1:0.00} L{2},{1:0.00}", i, y, i + 1)) |> ignore
                sb.Append(" L256,100 Z").ToString())

        let levelsHistogramView =
            let black = m.blackPoint.value
            let white = m.whitePoint.value
 
            let inv (f : float) = f.ToString(CultureInfo.InvariantCulture)
 
            let posOf (v : float) = sprintf "calc(7px + (100%% - 14px) * %s)" (inv (v / 255.0))
 
            // compact number format for the axis labels
            let fmtValue (v : float) =
                let a = abs v
                if v = Math.Floor v && a < 1e7 then v.ToString("0", CultureInfo.InvariantCulture)
                elif a >= 1e5 || a < 1e-3 then v.ToString("0.##e0", CultureInfo.InvariantCulture)
                else v.ToString("G4", CultureInfo.InvariantCulture)

            // data values at the left / right edge of the x-axis
            let axisRange : aval<Option<float * float>> =
                adaptive {
                    let! src = m.source
                    match src with
                    | None -> return None
                    | Some s ->
                        let! mode = m.histogramMode
                        match mode with
                        | Raw | Scaled ->
                            return Some (s.rangeMin, s.rangeMax)
                        | Output ->
                            // same mapping as GreyMin / GreyMax in Image.createGreyscaleScene
                            let! b = black
                            let! w = white
                            let extent = s.rangeMax - s.rangeMin
                            return Some (s.rangeMin + extent * b / 255.0,
                                         s.rangeMin + extent * (max (b + 1.0) w) / 255.0)
                }

            let axisLabels =
                Incremental.div
                    (AttributeMap.ofList [
                        style "display: flex; justify-content: space-between; margin: 0 7px 4px 7px; font-size: 11px; color: #aaa; font-variant-numeric: tabular-nums;"
                    ])
                    (alist {
                        let! range = axisRange
                        let! mode = m.histogramMode
                        match range with
                        | Some (lo, hi) ->
                            let leftTip, rightTip =
                                match mode with
                                | Output       -> "Data value at the black point (output 0)", "Data value at the white point (output 255)"
                                | Raw | Scaled -> "Range min: data value of bin 0", "Range max: data value of bin 255"
                            yield span [attribute "title" leftTip]  [text (fmtValue lo)]
                            yield span [attribute "title" rightTip] [text (fmtValue hi)]
                        | None -> ()
                    })

            // highlighted part of the track between the two handles
            let rangeFill =
                Incremental.div
                    (AttributeMap.ofAMap (amap {
                        let! b = black
                        let! w = white
                        yield style (
                            sprintf "position: absolute; height: 0px; border-radius: 2px; left: %s; width: calc((100%% - 14px) * %s);"
                                (posOf b) (inv ((w - b) / 255.0)))
                    }))
                    AList.empty

            // visible triangle knob (points up at the track)
            let knob (color : string) (outline : string) (v : aval<float>) =
                Incremental.div
                    (AttributeMap.ofAMap (amap {
                        let! v = v
                        yield style (
                            sprintf "position: absolute; top: 0; bottom: 4px; width: 0; height: 0; border-left: 7px solid transparent; border-right: 7px solid transparent; border-bottom: 12px solid %s; filter: drop-shadow(0 0 1px %s); transform: translateX(-50%%); pointer-events: none; left: %s;"
                                color outline (posOf v))
                    }))
                    AList.empty
 
            // invisible input that does the dragging
            let rangeInput (v : aval<float>) (zIndex : aval<int>) (toMsg : float -> Action) =
                let syncValue =
                    "var e = document.getElementById('__ID__');" +
                    "var sync = function() { e.min = 0; e.max = 255; e.value = e.getAttribute('value'); };" +
                    "sync();" +
                    "new MutationObserver(sync).observe(e, { attributes: true, attributeFilter: ['value'] });"

                onBoot syncValue (
                    Incremental.input
                        (AttributeMap.ofAMap (amap {
                            yield clazz "levels-range"
                            yield attribute "type" "range"
                            yield attribute "min" "0"
                            yield attribute "max" "255"
                            yield attribute "step" "1"
                            yield onEvent "oninput" ["event.target.value"] (fun args ->
                                match args with
                                | s :: _ ->
                                    match Double.TryParse(s.Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture) with
                                    | true, f -> toMsg f
                                    | _ -> Nop
                                | [] -> Nop)
                            let! z = zIndex
                            yield style (sprintf "position: absolute; left: 0; top: 0; width: 100%%; height: 14px; margin: 0; padding: 0; z-index: %d;" z)
                            let! value = v
                            yield attribute "value" (string (int (round value)))
                        }))
                )
 
            // When both handles sit on top of each other, the one that can still
            // move apart must be on top: in the right half that's the black one.
            let blackZ = black |> AVal.map (fun b -> if b > 127.0 then 3 else 1)
            let mid = AVal.map2 (fun b w -> (b + w) / 2.0) black white
 
            // darken the clipped ranges (below black / above white)
            let shade (xw : aval<float * float>) =
                Incremental.Svg.rect
                    (AttributeMap.ofAMap (amap {
                        yield attribute "y" "0"
                        yield attribute "height" "100"
                        yield attribute "fill" "rgba(0,0,0,0.45)"
                        let! (x, w) = xw
                        yield attribute "x" (x.ToString(CultureInfo.InvariantCulture))
                        yield attribute "width" ((max 0.0 w).ToString(CultureInfo.InvariantCulture))
                    }))

            let pathAttributes =
                AttributeMap.ofAMap (
                    amap {
                        yield attribute "fill" "#aaa"
                        let! d = histogramPath
                        yield attribute "d" d
                    })

            let arrowButton (icon : string) (d : int) =
                button [
                    clazz "ui mini inverted basic icon button"
                    style "margin: 0; padding: 4px 6px;"
                    onClick (fun _ -> StepHistogramMode d)
                    attribute "title" (if d < 0 then "Previous histogram mode" else "Next histogram mode")
                ] [ i [clazz (icon + " icon")] [] ]

            let countsAttributes =
                AttributeMap.ofAMap (amap {
                    yield style "position: relative; margin: 0 7px;"
                    let! c = displayedCounts
                    yield attribute "data-counts" ("[" + String.Join(",", c) + "]")
                })

            let hoverScript = """
                var root = document.getElementById('__ID__');
                var svg = root.querySelector('svg');
                var tip = root.querySelector('.hist-tip');
                var marker = root.querySelector('.hist-marker');
                var last = null, counts = [], total = 0;

                function current() {
                    var s = root.getAttribute('data-counts') || '[]';
                    if (s !== last) {
                        last = s;
                        counts = JSON.parse(s);
                        total = counts.reduce(function (a, b) { return a + b; }, 0);
                    }
                    return counts;
                }

                svg.addEventListener('mousemove', function (e) {
                    var c = current();
                    if (!c.length) return;
                    var r = svg.getBoundingClientRect();
                    var x = e.clientX - r.left;
                    var bin = Math.min(c.length - 1, Math.max(0, Math.floor(x / r.width * c.length)));
                    var share = total > 0 ? ' (' + (100 * c[bin] / total).toFixed(2) + ' %)' : '';
                    tip.textContent = ' ' + bin + ': ' + c[bin].toLocaleString('en-US') + ' px' + share;
                    tip.style.display = 'block';
                    tip.style.left = (x > r.width / 2 ? x - tip.offsetWidth - 8 : x + 8) + 'px';

                    var w = r.width / c.length;
                    marker.style.display = 'block';
                    marker.style.left = (bin * w) + 'px';
                    marker.style.width = Math.max(1, w) + 'px';
                });

                svg.addEventListener('mouseleave', function () {
                    tip.style.display = 'none';
                    marker.style.display = 'none';
                });
            """

            onBoot injectLevelsCss (div [style "position: relative; user-select: none; padding-left: 18px;"] [

                div [style "display: flex; justify-content: flex-end; align-items: center; margin-bottom: 4px;"] [
                    div [style "display: flex; align-items: center; gap: 6px;"] [
                        arrowButton "chevron left" -1
                        Incremental.div
                            (AttributeMap.ofAMap (amap {
                                yield style "min-width: 52px; text-align: center; font-weight: bold; cursor: help;"
                                let! mode = m.histogramMode
                                yield attribute "title" (HistogramMode.tooltip mode)
                            }))
                            (AList.ofList [
                                Incremental.text (m.histogramMode |> AVal.map HistogramMode.name)
                            ])
                        arrowButton "chevron right" 1
                    ]
                ]

                onBoot hoverScript (
                    Incremental.div countsAttributes (AList.ofList [

                        div [style "position: absolute; left: -24px; top: 0; width: 16px; height: 120px; display: flex; align-items: center; justify-content: center; pointer-events: none;"] [
                            span [style "writing-mode: vertical-rl; transform: rotate(180deg); white-space: nowrap;"] [
                                text "Frequencies"
                            ]
                        ]

                        div [clazz "hist-marker"; style "display: none; position: absolute; top: 0; height: 120px; background: rgba(178, 217, 2, 0.35); pointer-events: none;"] []

                        div [clazz "hist-tip"; style "display: none; position: absolute; top: 18px; padding: 2px 6px; font-size: 11px; white-space: nowrap; color: #fff; background: rgba(0, 0, 0, 0.8); border: 1px solid #555; border-radius: 3px; pointer-events: none;"] []

                        Svg.svg [
                            attribute "viewBox" "0 0 256 100"
                            attribute "preserveAspectRatio" "none"
                            style "display: block; width: 100%; height: 120px; overflow: hidden; border-left: 1px solid #aaa; border-bottom: 1px solid #aaa;"
                        ] [
                            Incremental.Svg.path pathAttributes
                            let showShade = m.histogramMode |> AVal.map (fun mode -> mode <> Output)
                            shade ((black, showShade) ||> AVal.map2 (fun b show -> if show then (0.0, b) else (0.0, 0.0)))
                            shade ((white, showShade) ||> AVal.map2 (fun w show -> if show then (w + 1.0, 255.0 - w) else (0.0, 0.0)))
                        ]
                    ])
                )
                 
                // one slider, two handles
                div [style "position: relative; height: 4px;"] [
                    rangeFill
                    knob "#b2d902" "#000" black
                    knob "#888"    "#000" mid    
                    knob "#b2d902" "#000" white
                    rangeInput black blackZ (fun v -> SetBlackPoint (Numeric.SetValue v))
                    rangeInput white (AVal.constant 2) (fun v -> SetWhitePoint (Numeric.SetValue v))
                ]

                // black -> white ramp
                div [style "margin: 2px 7px 4px 7px; height: 6px; background: linear-gradient(to right, #000, #fff);"] []
               
                axisLabels

                div [style "padding-top: 10px; display: flex; justify-content: space-between; align-items: center;"] [
                    Numeric.view' [NumericInputType.InputBox] m.blackPoint |> UI.map SetBlackPoint
                    Numeric.view' [NumericInputType.InputBox] m.whitePoint |> UI.map SetWhitePoint
                ]

                let infoRow (label : string) (cls : string) (value : aval<string>) =
                    div [style "display: flex; justify-content: space-between; gap: 16px;"] [
                        span [style "color: #aaa;"] [text label]
                        span [clazz cls; style "min-width: 60px; text-align: right; font-variant-numeric: tabular-nums;"] [
                            Incremental.text value
                        ]
                    ]

                let statValue (pick : ImageStatistics -> float) =
                    m.imageStatistics |> AVal.map (function
                        | Some s -> fmtValue (pick s)
                        | None   -> "")

                div [style "padding-top: 10px;"] [
                    div [clazz "levels-info"; style "position: relative; display: inline-flex; align-items: center; gap: 4px; cursor: help;"] [
                        i [clazz "info circle icon"; style "margin: 0;"] []
                        text "Information"
                        div [clazz "levels-info-tip"; style "position: absolute; left: 0; bottom: 100%; margin-bottom: 6px; padding: 4px 8px; font-size: 11px; white-space: nowrap; color: #fff; background: rgba(0, 0, 0, 0.8); border: 1px solid #555; border-radius: 3px; z-index: 10; pointer-events: none;"] [
                            infoRow "Mean:"         "levels-info-mean"   (statValue (fun s -> s.mean))
                            infoRow "Median:"       "levels-info-median" (statValue (fun s -> s.median))
                            infoRow "Pixel number:" "levels-info-pixels"
                                ((m.imageWidth, m.imageHeight) ||> AVal.map2 (fun w h ->
                                    if w > 0 && h > 0 then
                                        (int64 w * int64 h).ToString("N0", CultureInfo.InvariantCulture)
                                    else ""))
                        ]
                    ]
                ]
            ])

        let jsImportDialog =
            "top.aardvark.dialog.showOpenDialog({title: 'Select image', filters: [{name: 'Images', extensions: ['mbi', 'json', 'tif', 'tiff', 'nc', 'png', 'jpg', 'jpeg', 'webp']}], properties: ['openFile']}).then(result => {if (!result.canceled && result.filePaths && result.filePaths.length > 0) {aardvark.processEvent('__ID__', 'onchoose', result.filePaths);}}).catch(error => {console.error('Could not open image dialog:', error);});"

        let gpuSettings =
            AVal.custom (fun token ->
                let black = m.blackPoint.value.GetValue token
                let white = m.whitePoint.value.GetValue token
                let useColormap = m.applyTransferFunction.GetValue token
                black, white, useColormap, 0.0, 0.0, 0.0)

        let accordionHist text' icon active styling content' =
            let title = if active then "title active inverted" else "title inverted"
            let content = if active then "content active" else "content"

            onBoot "$('#__ID__ > .ui.accordion').accordion({ exclusive: false, selector: { title: '> .title', content: '> .content' } });" (
                div styling [
                        div [clazz "ui inverted accordion fluid"] [
                            div [clazz title; style "background-color: #282828"] [
                                    i [clazz ("dropdown icon")] []
                                    text text'
                                    div [style "float:right"] [i [clazz (icon + " icon")] []]

                            ]
                            div [clazz content;  style "overflow-y : auto; "] (
                                [
                                ] @ content'
                            )
                        ]
                ]
            )

        // ------------------------------------------------------------------
        // Visibility by the kind of the imported image.
        // ------------------------------------------------------------------
        let onlyForKind (kind : SourceImageKind) (node : DomNode<Action>) =
            Incremental.div
                AttributeMap.empty
                (alist {
                    let! current = m.sourceImageKind
                    if current = kind then
                        yield node
                })

        let onlyForGreyscaleImage = onlyForKind SourceImageKind.GreyscaleImage
        let onlyForPlainRGBImage  = onlyForKind SourceImageKind.PlainRgbImage
        let onlyForMultispectral  = onlyForKind SourceImageKind.Multispectral

        // ------------------------------------------------------------------
        // RGB placeholders: same layout as the RGB panels of the full image
        // mapping app, but empty and without any events. Every control is
        // disabled and the content ignores the mouse; only the accordion
        // titles still open and close.
        // ------------------------------------------------------------------
        let placeholderStyle = "opacity: 0.45; pointer-events: none; user-select: none;"

        let placeholderNoteFor (what : string) =
            div [style "font-size: 11px; color: #aaa; padding: 4px 5px;"] [
                text (sprintf "Not available for %s yet." what)
            ]

        let placeholderNote = placeholderNoteFor "RGB images"

        let placeholderControl (withSlider : bool) =
            div [style "display: flex; align-items: center; gap: 6px;"] [
                if withSlider then
                    input [
                        attribute "type" "range"
                        attribute "disabled" "disabled"
                        attribute "tabindex" "-1"
                        style "flex: 1;"
                    ]
                input [
                    attribute "type" "text"
                    attribute "disabled" "disabled"
                    attribute "tabindex" "-1"
                    attribute "value" ""
                    style "width: 60px;"
                ]
            ]

        let placeholderRows (rows : list<string * bool>) =
            Html.table [
                for label, withSlider in rows do
                    Html.row label [ placeholderControl withSlider ]
            ]

        let placeholderResetButton =
            div [style "display: flex; justify-content: flex-end; padding: 5px;"] [
                button [
                    clazz "ui tiny inverted disabled button"
                    attribute "type" "button"
                    attribute "disabled" "disabled"
                    attribute "tabindex" "-1"
                ] [ text "Reset" ]
            ]

        let placeholderPanel (withReset : bool) (body : list<DomNode<Action>>) =
            div [style placeholderStyle] [
                if withReset then yield placeholderResetButton
                yield! body
            ]

        let rgbHighlightsShadowsPlaceholder =
            accordionHist "Highlights and Shadows" "sliders horizontal" false
                [clazz "item"; style "margin-top: 10px;"]
                [
                    placeholderNote
                    placeholderPanel true [
                        div [style "font-weight: bold; margin-bottom: 6px;"] [ text "Highlights" ]
                        placeholderRows [ "Amount:", true; "Tone:", true; "Radius:", true ]
                        div [style "font-weight: bold; margin-bottom: 6px;"] [ text "Shadows" ]
                        placeholderRows [ "Amount:", true; "Tone:", true; "Radius:", true ]
                    ]
                ]

        let rgbAdjustmentsPlaceholder =
            accordionHist "Adjustments" "sliders horizontal" false
                [clazz "item"; style "margin-top: 10px;"]
                [
                    placeholderNote
                    placeholderPanel true [
                        placeholderRows [
                            "Color (Saturation):", true
                            "Brightness:", true
                            "Midtone Contrast:", true
                            "Black Clip:", false
                            "White Clip:", false
                        ]
                    ]
                ]

        let rgbHistogramPlaceholder =
            accordionHist "RGB Histogram" "sliders horizontal" false
                [clazz "item"; style "margin-top: 10px;"]
                [
                    placeholderNote
                    placeholderPanel false [
                        div [style "font-size: 11px; color: #aaa; margin-bottom: 4px;"] [
                            text "Original image RGB channel histograms"
                        ]
                        div [style "height: 120px; border-left: 1px solid #aaa; border-bottom: 1px solid #aaa;"] []
                        div [style "display: flex; justify-content: space-between; font-size: 11px; color: #aaa;"] [
                            span [] [ text "0" ]
                            span [] [ text "255" ]
                        ]
                    ]
                ]

        // ------------------------------------------------------------------
        // Multispectral placeholders: the onlyForMultispectral panels of the
        // full image mapping app (mode selector, band ratio expressions,
        // spectral analysis, the two buttons and the band table), empty and
        // without any events.
        // ------------------------------------------------------------------
        let msInfo =
            div [style "font-size: 11px; color: #aaa; padding: 4px 5px;"] [
                Incremental.text (
                    m.bandCount |> AVal.map (function
                        | Some n -> sprintf "Multispectral image with %d bands. Not available yet." n
                        | None   -> "Multispectral image (NetCDF / HDF5). Not available yet."))
            ]

        let placeholderCheckbox (label : string) (isChecked : bool) =
            span [style "display: inline-flex; align-items: center; gap: 6px; margin-right: 12px;"] [
                input [
                    attribute "type" "checkbox"
                    attribute "disabled" "disabled"
                    attribute "tabindex" "-1"
                    if isChecked then attribute "checked" "checked"
                ]
                text label
            ]

        let placeholderExpressionRow (label : string) =
            div [style "display: flex; align-items: center; gap: 6px; margin-bottom: 6px;"] [
                span [style "width: 20px;"] [ text label ]
                input [
                    attribute "type" "text"
                    attribute "disabled" "disabled"
                    attribute "tabindex" "-1"
                    attribute "placeholder" "e.g. B6/B4"
                    style "flex: 1; font-family: monospace;"
                ]
                select [
                    attribute "disabled" "disabled"
                    attribute "tabindex" "-1"
                    style "width: 25px; font-family: monospace;"
                ] [ option [attribute "value" ""] [ text "" ] ]
            ]

        let placeholderButton (label : string) =
            div [style ("display: flex; justify-content: flex-end; padding: 5px; " + placeholderStyle)] [
                button [
                    clazz "ui tiny inverted disabled button"
                    attribute "type" "button"
                    attribute "disabled" "disabled"
                    attribute "tabindex" "-1"
                ] [ text label ]
            ]

        // visualizationModeSelector + bandRatioExpressionEditor
        let msModeAndExpressionsPlaceholder =
            div [] [
                msInfo
                div [clazz "item"; style ("border-bottom: solid 1px black; padding: 5px; " + placeholderStyle)] [
                    div [style "margin-bottom: 6px;"] [ text "Mode:" ]
                    div [style "display: flex; align-items: center; flex-wrap: wrap;"] [
                        placeholderCheckbox "RGB mapping" true
                        placeholderCheckbox "Transfer function" false
                    ]
                ]
                div [clazz "item"; style ("padding: 5px; " + placeholderStyle)] [
                    placeholderExpressionRow "R"
                    placeholderExpressionRow "G"
                    placeholderExpressionRow "B"
                ]
            ]

        let msSpectralAnalysisPlaceholder =
            accordionHist "Selected Bands Spectral Analysis" "sliders horizontal" false
                [clazz "item"; style "margin-top: 10px;"]
                [
                    placeholderNoteFor "multispectral images"
                    placeholderPanel false [
                        div [clazz "ui inverted segment"; style "margin-top: 10px; height: 120px;"] []
                    ]
                ]

        // contentImages: one row per band, wavelengths unknown here
        let msBandTablePlaceholder =
            let cell = "width: 120px; height: 40px; border-right: 1px solid rgba(255,255,255,.1); display: flex; justify-content: center; align-items: center;"
            div [style "border: 2px solid black; margin-top: 10px"] [
                div [style "display: flex; font-weight: bold; border-bottom: 2px solid black; background: black"] [
                    div [style cell] [ text "Band" ]
                    div [style cell] [ text "Wavelengths" ]
                ]
                // the list itself stays scrollable; only the rows are greyed out
                Incremental.div
                    (AttributeMap.ofList [ style "max-height: calc(100vh - 300px); overflow: auto;" ])
                    (alist {
                        let! bands = m.bandCount
                        for b in 1 .. defaultArg bands 0 do
                            yield
                                div [style ("display: flex; border: 1px solid rgba(255,255,255,0.5); " + placeholderStyle)] [
                                    div [style cell] [ text (sprintf "Band %d" b) ]
                                    div [style cell] [ text "-" ]
                                ]
                    })
            ]

        let content =
            div [style "overflow-y: auto; max-height: calc(100vh - 20vh);"] [

                div [clazz "ui inverted list"] [
                    div [clazz "item"; style "border-bottom: solid 1px black; padding: 5px; display: flex; justify-content: space-between; align-items: center;"] [
                        div [] [text "Data:"]
                        button [clazz "ui button tiny";
                                style "margin-left: auto;"
                                Dialogs.onChooseDirectory (Guid.NewGuid()) (fun (guid, chosen) -> LoadImage (chosen) );
                                clientEvent "onclick" (jsImportDialog) ] [
                                text "Import Image"
                        ]
                    ]
                ]

                onlyForGreyscaleImage (
                    accordionHist
                        "Histogram"
                        "chart bar"
                        true
                        [clazz "item"; style "margin-top: 10px;"]
                        [levelsHistogramView]
                )

                onlyForPlainRGBImage rgbHighlightsShadowsPlaceholder
                onlyForPlainRGBImage rgbAdjustmentsPlaceholder
                onlyForPlainRGBImage rgbHistogramPlaceholder

                onlyForMultispectral msModeAndExpressionsPlaceholder
                onlyForMultispectral msSpectralAnalysisPlaceholder
                onlyForMultispectral (placeholderButton "Compute Complete Spectral Profile")
                onlyForMultispectral (placeholderButton "Toggle Pixel Detection")
                onlyForMultispectral msBandTablePlaceholder

                onlyForGreyscaleImage (
                    accordionHist "Transfer function" "sliders horizontal" false [clazz "item"; style "margin-top: 10px;"] [
                        div [] [
                            Html.table [
                                Html.row "Apply transfer function:" [
                                    Incremental.div AttributeMap.empty (
                                        alist {
                                            let! enabled = m.applyTransferFunction

                                            yield
                                                input [
                                                    attribute "type" "checkbox"
                                                    onClick (fun _ -> ToggleTransferFunction)

                                                    if enabled then
                                                        attribute "checked" "checked"
                                                ]
                                        }
                                    )
                                ]

                                Html.row "Transfer function:" [
                                    Html.SemUi.dropDown
                                        m.colormap
                                        SetColorMap
                                ]
                            ]

                            Incremental.div
                                AttributeMap.empty
                                (
                                    alist {
                                        let! colorMap = m.colormap

                                        yield
                                            img [
                                                attribute
                                                    "src"
                                                    (Image.colorMapDataUrl colorMap)

                                                style
                                                    "display: block; width: 100%; height: 28px; margin-top: 10px;"
                                            ]
                                    }
                                )
                        ]
                    ]
                )

            ]

        let accordion text' icon active styling content' =
                let title = if active then "title active inverted" else "title inverted"
                let content = if active then "content active" else "content"

                onBoot "$('#__ID__').accordion();" (
                    div [styling] [
                        div [clazz "ui inverted accordion fluid"] [
                            div [clazz title; style "background-color: #282828"] [
                                    i [clazz ("dropdown icon")] []
                                    text text'
                                    div [style "float:right"] [i [clazz (icon + " icon")] []]

                            ]
                            div [clazz content;  style "overflow-y : auto; "] content'
                        ]
                    ]
                )

        require Html.semui (
            body [] [

                div [] [
                    showAbsolute2DAnd3DImage
                        m.source
                        gpuSettings
                ]
                div [style "position: fixed; left: 20px; top: 20px; width: 400px"] [
                    accordion "Image" "file image outline" false (clazz "ui inverted segment") [ content ]
                ]
            ])

    let viewFull (m : AdaptiveModel) =
        let showImage source gpuSettings =
                    Image.view2DAnd3DImageAbsolute source gpuSettings m.colormap m.imageWidth m.imageHeight
        view m showImage

    let app
        : App<Model, AdaptiveModel, Action> =
        {
            initial = initial
            update = update
            unpersist = Unpersist.instance
            threads = fun _ -> ThreadPool.empty
            view = viewFull
        }