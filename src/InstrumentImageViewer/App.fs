namespace Aardvark.Opc

open System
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
        transferSpline = TransferSpline.init
    }

    let update (m : Model) (msg : Action) : Model = 
        match msg with
        | SetColorMap cmap -> { m with colormap = cmap }
        | SetBlackPoint action -> { m with blackPoint = Numeric.update m.blackPoint action }
        | SetWhitePoint action -> { m with whitePoint = Numeric.update m.whitePoint action }
        | ToggleTransferFunction ->
            { m with applyTransferFunction = not m.applyTransferFunction }
        | SplineMovePoint (index, x, y) -> { m with transferSpline = TransferSpline.movePoint index x y m.transferSpline }
        | SplineSetTangent (index, slope) -> { m with transferSpline = TransferSpline.setTangent index slope m.transferSpline }
        | SplineResetTangent index -> { m with transferSpline = TransferSpline.resetTangent index m.transferSpline }
        | SplineAddPoint (x, y) -> { m with transferSpline = TransferSpline.addPoint x y m.transferSpline }
        | SplineRemovePoint index -> { m with transferSpline = TransferSpline.removePoint index m.transferSpline }
        | ResetSpline -> { m with transferSpline = TransferSpline.init }
        | LoadImage path ->
            let fullPath = Path.GetFullPath path

            if not (File.Exists fullPath) then
                Log.warn "Image file does not exist: %s" fullPath
                m
            elif not (GreyscaleSource.isSingleChannel fullPath) then
                Log.warn "Not a single-channel greyscale image: %s" fullPath
                m
            else
                match GreyscaleSource.tryLoad fullPath with
                | Result.Error error ->
                    Log.warn "Could not load greyscale image: %s" error
                    m

                | Result.Ok source ->
                    {
                        m with
                            sourceImagePath = Some fullPath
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
        | Nop -> m


    let view
        (runtime : IRuntime)
        (m : AdaptiveModel)
        (
            showAbsolute2DAnd3DImage :
                aval<Option<string>> ->
                aval<ITexture> ->                 // outputTexture
                aval<ITexture> ->                 // colormapTexture
                aval<float * float * bool * float * float * float> ->     // gpuSettings
                aval<int> ->                      // imageWidth
                aval<int> ->                      // imageHeight
                DomNode<Action>
        ) =

        // does the sourceImagePath always point to the correct file? 
        let greyscaleSourcePath : aval<Option<string>> =
            m.sourceImagePath |> AVal.map (Option.filter File.Exists)
    
        let greyscaleSource =
            greyscaleSourcePath
            |> AVal.map (Option.bind (fun path ->
                match GreyscaleSource.tryLoad path with
                | Result.Ok source -> Some source
                | Result.Error error ->
                    Log.warn "Could not load greyscale image %s: %s" path error
                    None))

        let colormapTextureDefault = 
                    Image.createGreyscaleColormapTexture m.colormap 

        let colormapTexture =
            greyscaleSourcePath
            |> AVal.bind (function
                | Some _ -> Image.createGreyscaleColormapTexture m.colormap
                | None -> colormapTextureDefault)
       
        let greyscaleCounts : aval<int[]> =
            AVal.custom (fun token ->
                let counts = Array.zeroCreate<int> 256

                let black = m.blackPoint.value.GetValue token
                let white = max (black + 1.0) (m.whitePoint.value.GetValue token)

                match greyscaleSource.GetValue token with
                | Some source ->
                    for value in source.values do
                        let grey = 255.0 * float value
                        let stretched =
                            255.0 * GreyscaleColor.clamp01 ((grey - black) / (white - black))
                            |> round
                            |> int
                        counts.[stretched] <- counts.[stretched] + 1
                | None -> ()

                counts
            )

        let greyscaleHistogramView =
            Incremental.div AttributeMap.empty (
                alist {

                    let! counts = greyscaleCounts
                    let maxCount = counts |> Array.max |> max 1

                    yield
                        div [] [
                            text "Pixels"

                            div [
                                style "height: 120px; display: flex; align-items: flex-end; border-left: 1px solid #aaa; border-bottom: 1px solid #aaa;"
                            ] [
                                for grey in 0 .. 255 do
                                    div [
                                        attribute
                                            "title"
                                            (sprintf
                                                "Grey value %d: %d pixels"
                                                grey
                                                counts.[grey])

                                        style (
                                            sprintf
                                                "flex: 1; min-width: 1px; height: %.2f%%; background: #aaa;"
                                                (100.0
                                                    * float counts.[grey]
                                                    / float maxCount)
                                        )
                                    ] []
                            ]

                            div [
                                style "display: flex; justify-content: space-between;"
                            ] [
                                text "0 (black)"
                                text "Grey value"
                                text "255 (white)"
                            ]
                        ]
                }
            )

        let jsImportDialog =
            "top.aardvark.dialog.showOpenDialog({title: 'Select image', filters: [{name: 'Images', extensions: ['mbi', 'json', 'tif', 'tiff', 'nc', 'png', 'jpg', 'jpeg', 'webp']}], properties: ['openFile']}).then(result => {if (!result.canceled && result.filePaths && result.filePaths.length > 0) {aardvark.processEvent('__ID__', 'onchoose', result.filePaths);}}).catch(error => {console.error('Could not open image dialog:', error);});"

        let gpuSettings =
            AVal.custom (fun token ->
                let black = m.blackPoint.value.GetValue token
                let white = m.whitePoint.value.GetValue token
                let useColormap = m.applyTransferFunction.GetValue token
                black, white, useColormap, 0.0, 0.0, 0.0)
      

        let outputTexture : aval<ITexture> =
            Log.warn "Using GPU transfer function for rendering"
            AVal.constant (DefaultTextures.checkerboard.GetValue())

        //let transferFunctionReference : aval<ColorMap * bool> =
        //    (m.colormap, m.applyTransferFunction) ||> AVal.map2 (fun c b -> c, b)

        //let transferFunctionEditor =
        //    div [] [
        //        Html.table [
        //            Html.row "False Color:" [
        //                Html.SemUi.dropDown
        //                    (transferFunctionReference |> AVal.map fst)
        //                    SetColorMap
        //            ]
        //        ]
        //        Incremental.div AttributeMap.empty (
        //            alist {
        //                let! (colorMap, useFalseColor) = transferFunctionReference
        //                if useFalseColor then
        //                    yield
        //                        img [
        //                            attribute "src" (Image.colorMapDataUrl colorMap)
        //                            style "display: block; width: 100%; height: 28px; margin-top: 10px;"
        //                        ]
        //            })
        //    ]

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
            div [style "overlow-y: auto; max-height: calc(100vh - 20vh);"] [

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

                accordionHist
                    "Grey-value histogram"
                    "chart bar"
                    false
                    [clazz "item"; style "margin-top: 10px;"]
                    [greyscaleHistogramView]

                accordionHist "Edit" "sliders horizontal" false [clazz "item"; style "margin-top: 10px;"] [
                    div [] [
                        Html.table [
                                
                            Html.row "Black point:" [
                                Numeric.view'
                                    [NumericInputType.Slider]
                                    m.blackPoint
                                |> UI.map SetBlackPoint
                            ]

                            Html.row "White point:" [
                                Numeric.view'
                                    [NumericInputType.Slider]
                                    m.whitePoint
                                |> UI.map SetWhitePoint
                            ]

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
                        m.sourceImagePath
                        outputTexture                        
                        colormapTexture
                        gpuSettings
                        m.imageWidth
                        m.imageHeight
                ]
                div [style "position: fixed; left: 20px; top: 20px; width: 400px"] [
                    accordion "Texture Mapping" "file image outline" false (clazz "ui inverted segment") [ content ]
                ]
            ])

    let viewFull (runtime : IRuntime) (m : AdaptiveModel) = 
        Log.warn "viewFull called"
        let showImage path outputTex colormapTex gpuSettings width height =
                    Image.view2DAnd3DImageAbsolute path gpuSettings m.colormap
        view runtime m showImage 
        
    let app
        (runtime : IRuntime)
        : App<Model, AdaptiveModel, Action> =
        {
            initial = initial
            update = update
            unpersist = Unpersist.instance
            threads = fun _ -> ThreadPool.empty
            view = viewFull runtime //fun m -> view runtime m showAbsolute2DAnd3DImage
        }