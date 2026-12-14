namespace Aardvark.Opc

open System
open System.Globalization
open Aardvark.Base
open Aardvark.Rendering
open Aardvark.UI
open Aardvark.UI.Primitives
open FSharp.Data.Adaptive

open System.IO

open Aardvark.Opc.Model

module App =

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
    }

    let update (m : Model) (msg : Action) : Model =
        match msg with
        | SetColorMap cmap -> { m with colormap = cmap }

        // keep black < white so the two handles can never cross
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

            match GreyscaleSource.tryLoad fullPath with
            | Result.Error error ->
                Log.warn "Could not load greyscale image: %s" error
                m

            | Result.Ok source ->
                {
                    m with
                        sourceImagePath = Some fullPath
                        source = Some source
                        imageWidth = source.width
                        imageHeight = source.height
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
        ".levels-range::-webkit-slider-thumb{-webkit-appearance:none;width:14px;height:14px;background:transparent;border:none;cursor:ew-resize;pointer-events:auto;}"

    let private injectLevelsCss =
        "if(!document.getElementById('levels-css')){var s=document.createElement('style');s.id='levels-css';s.textContent='" +
        levelsCss + "';document.head.appendChild(s);}"

    let view
        (m : AdaptiveModel)
        (
            showAbsolute2DAnd3DImage :
                aval<Option<GreyscaleSourceImage>> ->
                aval<float * float * bool * float * float * float> ->     // gpuSettings
                aval<int> ->                      // imageWidth
                aval<int> ->                      // imageHeight
                DomNode<Action>
        ) =

        let greyscaleSource = m.source

        let rawHistogram =
            greyscaleSource |> AVal.map (fun s ->
                match s with
                | Some source ->
                    let h = Array.zeroCreate<int> 256
                    for v in source.values do
                        let i = int (v * 255.0f + 0.5f)
                        h.[i] <- h.[i] + 1
                    h
                | None -> Array.zeroCreate<int> 256 
            )

        // Histogram of the INPUT grey values (0..255). Like Photoshop's Levels,
        // it does not change when the black/white points move; only the handles do.
        let inputCounts =
            rawHistogram |> AVal.map (fun h ->
                let counts = Array.zeroCreate<int> 256
                for i in 0 .. h.Length - 1 do
                    let b = min 255 (i * 256 / h.Length)
                    counts.[b] <- counts.[b] + h.[i]
                counts)

        // SVG path of the histogram (viewBox 0..256 x 0..100).
        // The y-scale comes from the bins 1..254 only, so a big spike of pure
        // black (bin 0) or pure white (bin 255) pixels does not squash the rest.
        // Those two bars are cut off at the top (y is clamped to 0).
        let histogramPath : aval<string> =
            inputCounts |> AVal.map (fun c ->
                let innerMax = Array.max c.[1 .. 254]
                let maxC = float (if innerMax > 0 then innerMax else max 1 (Array.max c))
                let sb = Text.StringBuilder "M0,100"
                for i in 0 .. 255 do
                    let y = max 0.0 (100.0 - 100.0 * float c.[i] / maxC)
                    sb.Append(String.Format(CultureInfo.InvariantCulture, " L{0},{1:0.0} L{2},{1:0.0}", i, y, i + 1)) |> ignore
                sb.Append(" L256,100 Z").ToString())

        let levelsHistogramView =
            let black = m.blackPoint.value
            let white = m.whitePoint.value
 
            let inv (f : float) = f.ToString(CultureInfo.InvariantCulture)
 
            // CSS position of value v: thumb centre travels from 7px to (100% - 7px)
            let posOf (v : float) = sprintf "calc(7px + (100%% - 14px) * %s)" (inv (v / 255.0))
 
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
 
            // visible round knob
            //let knob (v : aval<float>) =
            //    Incremental.div
            //        (AttributeMap.ofAMap (amap {
            //            let! v = v
            //            yield style (
            //                sprintf "position: absolute; top: 0; bottom: 4px;width: 14px; height: 14px; border-radius: 50%%; border: 2px solid #fff; box-sizing: border-box; transform: translateX(-50%%); pointer-events: none; left: %s;"
            //                    (posOf v))
            //        }))
            //        AList.empty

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

            onBoot injectLevelsCss (div [style "position: relative; user-select: none;"] [
                text "Input levels"

                div [style "margin: 0 7px;"] [
                    Svg.svg [
                        attribute "viewBox" "0 0 256 100"
                        attribute "preserveAspectRatio" "none"
                        style "display: block; width: 100%; height: 120px; overflow: hidden; border-left: 1px solid #aaa; border-bottom: 1px solid #aaa;"
                    ] [
                        Incremental.Svg.path pathAttributes
                        shade (black |> AVal.map (fun b -> 0.0, b))
                        shade (white |> AVal.map (fun w -> w + 1.0, 255.0 - w))
                    ]
                ]
 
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
               
 
                div [style "padding-top: 10px; display: flex; justify-content: space-between; align-items: center;"] [
                    Numeric.view' [NumericInputType.InputBox] m.blackPoint |> UI.map SetBlackPoint
                    Numeric.view' [NumericInputType.InputBox] m.whitePoint |> UI.map SetWhitePoint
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

                // histogram + black/white handles (replaces the two sliders)
                accordionHist
                    "Levels"
                    "chart bar"
                    true
                    [clazz "item"; style "margin-top: 10px;"]
                    [levelsHistogramView]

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
                        m.imageWidth
                        m.imageHeight
                ]
                div [style "position: fixed; left: 20px; top: 20px; width: 400px"] [
                    accordion "Image" "file image outline" false (clazz "ui inverted segment") [ content ]
                ]
            ])

    let viewFull (m : AdaptiveModel) =
        Log.warn "viewFull called"
        let showImage source gpuSettings width height =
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