namespace PRo3D

open System
open System.Drawing

open Aardvark.Base
open FSharp.Data.Adaptive
open Aardvark.Application
open Aardvark.SceneGraph
open Aardvark.UI
open Aardvark.UI.Operators
open Aardvark.UI.Primitives
open Aardvark.Rendering.Text

open PRo3D.Base

module FalseColorLegendApp = 
            
    type Action =
        | UseFalseColors    
        /// shows/hides the legend; unlike the UseFalseColors toggle, sending it twice is harmless
        | SetUseFalseColors of bool
        | SetLowerBound     of Numeric.Action
        | SetUpperBound     of Numeric.Action
        | SetInterval       of Numeric.Action
        | InvertMapping     
        | SetLowerColor     of ColorPicker.Action //C4b
        | SetUpperColor     of ColorPicker.Action //C4b  

    let bindOption (m : aval<Option<'a>>) (defaultValue : 'b) (project : 'a -> aval<'b>)  : aval<'b> =
        m |> AVal.bind (function | None   -> AVal.constant defaultValue       
                                 | Some v -> project v)
    
   
    let update (model : FalseColorsModel) (act : Action) =
        match act with
        | UseFalseColors -> 
            { model with useFalseColors = (not model.useFalseColors) }                    
        | SetUseFalseColors show ->
            { model with useFalseColors = show }
        | SetLowerBound l -> 
            { model with lowerBound = Numeric.update model.lowerBound l }
        | SetUpperBound u -> 
            { model with upperBound = Numeric.update model.upperBound u }
        | SetInterval i -> 
            { model with interval = Numeric.update model.interval i }
        | InvertMapping ->
            { model with invertMapping = not model.invertMapping }
        | SetLowerColor lc -> 
            { model with lowerColor = ColorPicker.update model.lowerColor lc }
        | SetUpperColor uc -> 
            { model with upperColor = ColorPicker.update model.upperColor uc }
            
            
    //let myCss = { kind = Stylesheet; name = "semui-overrides"; url = "semui-overrides.css" }

    module UI =
        let viewScalarMappingProperties (paletteFile : string) (model:AdaptiveFalseColorsModel) = 
            require GuiEx.semui (
                Html.table [  
                    Html.row "show legend:"             [GuiEx.iconCheckBox model.useFalseColors UseFalseColors ]
                    Html.row "max:"                     [Numeric.view' [InputBox] model.upperBound |> UI.map SetUpperBound ]
                    Html.row "min:"                     [Numeric.view' [InputBox] model.lowerBound |> UI.map SetLowerBound ]
                    Html.row "interval:"                [Numeric.view' [InputBox] model.interval |> UI.map SetInterval ]
                    Html.row "upper color:"             [ColorPicker.viewAdvanced ColorPicker.defaultPalette paletteFile "pro3d" true model.upperColor |> UI.map SetUpperColor ]
                    Html.row "lower color:"             [ColorPicker.viewAdvanced ColorPicker.defaultPalette paletteFile "pro3d" true model.lowerColor |> UI.map SetLowerColor ]
                    Html.row "invert mapping:"          [GuiEx.iconCheckBox model.invertMapping InvertMapping ]
                ]                
            )

        let viewDepthLegendProperties (model:AdaptiveFalseColorsModel) = 
            require GuiEx.semui (
                Html.table [  
                    Html.row "show legend:"             [GuiEx.iconCheckBox model.useFalseColors UseFalseColors ]
                    Html.row "max:"                     [Numeric.view' [InputBox] model.upperBound |> UI.map SetUpperBound ]
                    Html.row "min:"                     [Numeric.view' [InputBox] model.lowerBound |> UI.map SetLowerBound ]
                    Html.row "interval:"                [Numeric.view' [InputBox] model.interval |> UI.map SetInterval ]
                    //Html.row "upper color:"             [ColorPicker.viewAdvanced ColorPicker.defaultPalette colorPaletteStore "pro3d" model.upperColor |> UI.map SetUpperColor ]
                    //Html.row "lower color:"             [ColorPicker.viewAdvanced ColorPicker.defaultPalette colorPaletteStore "pro3d" model.lowerColor |> UI.map SetLowerColor ]
                    //tml.row "invert mapping:"          [GuiEx.iconCheckBox model.invertMapping InvertMapping ]
                ]                
            )
            


    module Draw =
        open System.Linq.Expressions

        let getColor (hue : float32) =
            let currHSV     = HSVf(hue, 1.0f, 1.0f)
            currHSV.ToC3f().ToC3b()

        /// Upper limit for the number of range gaps. The legend never renders more than
        /// 100 buckets; this ceiling only exists so `numOfRangeGaps + 2` cannot overflow
        /// `int` when `interval` is tiny relative to the bound range.
        [<Literal>]
        let maxRangeGaps = 100000

        /// `round(|range| / interval)` as a non-negative, overflow-safe `int`.
        /// A non-positive or non-finite `interval` (e.g. the user dialing the interval
        /// input down to 0) yields 0 gaps instead of dividing by zero — whose infinite
        /// result used to saturate `int` and then overflow `numOfRangeGaps + 2` into a
        /// negative bucket count, causing an out-of-range list access during label layout.
        let rangeGapCount (range : float) (interval : float) : int =
            if interval <= 0.0 || Double.IsNaN interval || Double.IsInfinity interval then
                0
            else
                let gaps = System.Math.Round (abs range / interval)
                if Double.IsNaN gaps || gaps <= 0.0 then 0
                elif gaps >= float maxRangeGaps then maxRangeGaps
                else int gaps

        /// Pure scalar -> ramp color. Shared by the adaptive `getColorDnS` below and by
        /// token-based callers that cannot use an aval-returning helper (ColorByCategory,
        /// which resolves colors inside the packed renderer's AVal.custom).
        let getColorForValue
            (lowerBound : float) (upperBound : float) (interval : float)
            (lowerColor : C4b)   (upperColor : C4b)   (invert : bool)
            (value : float) : C4b =

            // the ramp is seeded with the *upper* color as its start hue and the *lower*
            // color as its end hue; kept as-is so existing DnS coloring is unchanged
            let hsvStart = HSVf.FromC3f (upperColor.ToC3f())
            let hsvEnd   = HSVf.FromC3f (lowerColor.ToC3f())

            let range = upperBound - lowerBound
            let numOfRangeGaps = rangeGapCount range interval
            let numOfStops = if (numOfRangeGaps + 2) > 100 then 100 else (numOfRangeGaps + 2)

            let hStepSize =
              if hsvStart.H < hsvEnd.H then
                (hsvEnd.H - hsvStart.H) / (single (numOfStops-1))
              else
                ((hsvEnd.H + 1.0f) - hsvStart.H) / (single (numOfStops-1))

            let pos =
                if interval > 0.0 && lowerBound < value then
                    int (System.Math.Round ((value - lowerBound) / interval)) //+1
                else 0
            let pos' =
                match upperBound < value with
                    | true -> numOfRangeGaps + 1
                    | _ -> pos

            let currColor =
              if invert then
                getColor (hsvStart.H + (hStepSize * (single (pos'))))
              else
                getColor (hsvEnd.H - (hStepSize * (single (pos'))))

            currColor.ToC3f().ToC4b()

        let getColorDnS (model : AdaptiveFalseColorsModel) (angle: aval<float>) =
            adaptive {
                let! dipAngle = angle
                let! fcInterval     = model.interval.value
                let! startColor     = model.upperColor.c
                let! endColor       = model.lowerColor.c
                let! invertMapping  = model.invertMapping
                let! fcUpperBound   = model.upperBound.value
                let! fcLowerBound   = model.lowerBound.value

                return
                    getColorForValue
                        fcLowerBound fcUpperBound fcInterval
                        endColor startColor invertMapping
                        dipAngle
            }

        let getShaderParams (model : AdaptiveFalseColorsModel) : aval<FalseColorsShaderParams> = 
            adaptive {
                let! fcInterval     = model.interval.value
                let! startColor     = model.lowerColor.c
                let! endColor       = model.upperColor.c
                let! invertMapping  = model.invertMapping
                let! fcUpperBound   = model.upperBound.value
                let! fcLowerBound   = model.lowerBound.value
                             
                let hsvStart = HSVf.FromC3f (startColor.ToC3f())
                let hsvEnd   = HSVf.FromC3f (endColor.ToC3f())

                let range = fcUpperBound - fcLowerBound
                let numOfRangeGaps = rangeGapCount range fcInterval
                let numOfStops = if (numOfRangeGaps + 2) > 100 then 100 else (numOfRangeGaps + 2)

                let hStepSize =
                  if hsvStart.H < hsvEnd.H then 
                    (hsvEnd.H - hsvStart.H) / (single (numOfStops-1)) 
                  else 
                    ((hsvEnd.H + 1.0f) - hsvStart.H) / (single (numOfStops-1))

                return { 
                    hsvStart = V3d((float)hsvStart.H, (float)hsvStart.S, (float)hsvStart.V)
                    hsvEnd = V3d(hsvEnd.H, hsvEnd.S, hsvEnd.V)
                    interval = (float)fcInterval
                    inverted = invertMapping
                    lowerBound = fcLowerBound
                    upperBound = fcUpperBound
                    stepS = (float)hStepSize
                    numOfRG = (float)numOfRangeGaps
                }
            }

        let createStoppsSimple (numOfStops : int) = 
            [ 0 .. numOfStops-1 ]
            |> List.map (fun i ->  ((float32 i) / (float32 (numOfStops-1))), C3b.White)
           
        let createStopps (numOfStops : int) (startColor : C4b) (endColor : C4b) (inverted : bool) =
            let inverted = (not inverted)
            let hsvStart = HSVf.FromC3f (startColor.ToC3f())
            let hsvEnd   = HSVf.FromC3f (endColor.ToC3f())
            let stepSize = 1.0 / (float numOfStops)

            let hStepSize =
              if hsvStart.H < hsvEnd.H then 
                (hsvEnd.H - hsvStart.H) / (single (numOfStops-1)) 
              else 
                ((hsvEnd.H + 1.0f) - hsvStart.H) / (single (numOfStops-1))

            let mutable stops = 
              if not inverted then 
                [(1.0f, getColor hsvStart.H)]
              else 
                [(1.0f, getColor hsvEnd.H)]

            for i = 1 to (numOfStops-1) do
                let currColor = 
                  if not inverted then
                    getColor (hsvStart.H + (hStepSize * (single (i-1))))
                  else 
                    getColor (hsvEnd.H - (hStepSize * (single (i-1))))

                let percentage = System.Math.Round ((stepSize * (float (numOfStops - i))), 5)
                let addElement = (single percentage, currColor)
                stops <- addElement :: stops
                if (numOfStops < 100) then 
                    let nextColor = 
                      if not inverted then 
                        getColor (hsvStart.H + (hStepSize * (single i)))
                      else 
                        getColor (hsvEnd.H - (hStepSize * (single i)))
                                    
                    let otherElement = (single percentage, nextColor)
                    stops <- otherElement :: stops

            let laststop = 
              if not inverted then 
                (0.0f, getColor hsvEnd.H) 
              else 
                (0.0f, getColor hsvStart.H)
            stops <- laststop :: stops
            stops
                
        let buildSvgStop (off:float32) (col:C3b) = 
                let offset = sprintf "%f%%" (off * 100.0f)
                let color = sprintf "stop-color:rgb(%i,%i,%i);stop.opacity:1" col.R col.G col.B
                //printfn "offset : %s  style : %s" offset color                

                Svg.stop ["offset" => offset; style color]

        let buildGradiantsOfImage (rev : bool) (numberOfStops : int) (stream : System.IO.Stream) =
            // The stream lives in the model and is read on every legend rebuild
            // (re-selecting a projected image, changing its range, ...). Without
            // rewinding, the second read starts at the end and the DevIL load of the
            // empty rest never returns -- on the UI thread, so the whole app froze.
            if stream.CanSeek then stream.Seek(0L, System.IO.SeekOrigin.Begin) |> ignore
            // in RGBA explicitly: the channel order a loader returns differs by platform
            // (BGRA on Windows, RGBA on macOS) -- reading it as BGRA swapped red and
            // blue on macOS, so the legend showed colours the image did not
            let image = PixImage.Load(stream).ToPixImage<Byte>(Col.Format.RGBA)
            let width = image.Width
            let numberOfStops = if width < numberOfStops then width else numberOfStops
            let step = (float32 width) / (float32 numberOfStops)
            let data = image.Data

            [0 .. 1 .. (numberOfStops-1)]
            |> List.map(fun i ->
                let index    = if rev then int ((float32 i) * step) * 4 else int ((float32 (numberOfStops - 1 - i) * step)) * 4
                let position = ((float32 i) / (float32 numberOfStops))
                let value = C3b(data.[index], data.[index+1], data.[index+2])
                (position,  value)
                )

    
        /// SVG ramp + background + value labels for one legend. Pure (no adaptive reads),
        /// so it is shared by the two-color ramp (`createFalseColorLegendBasics`) and the
        /// named-image ramp (`createColorMapLegendBasics`) below.
        let private legendBody
            (id : string) (fcLowerBound : float) (fcUpperBound : float) (fcInterval : float)
            (startColor : C4b) (endColor : C4b) (invertMapping : bool)
            (imageStops : Option<list<float32 * C3b>>) : list<DomNode<'msg>> =
            [
                    let range = (fcUpperBound - fcLowerBound) |> abs
                    let numOfRangeGaps = rangeGapCount range fcInterval
                    
                    let isImage = imageStops.IsSome

                    let numOfBuckets = 
                        if isImage then 7
                        else if (numOfRangeGaps + 2) > 100 then 100 
                        else if numOfRangeGaps < 4 then 5 
                        else (numOfRangeGaps + 2)
                                 
                    let numOfLabels =  
                        if numOfBuckets > 100 then 25
                        else if numOfBuckets > 25 then (numOfBuckets / 4)
                        else numOfBuckets - 2

                    let stopList, gradient =
                        match imageStops with 
                        | Some stopList -> 
                            let stopListSimple = createStoppsSimple numOfBuckets

                            let svgStopList = 
                                stopList
                                |> List.map (fun a ->
                                    let (off, col) = a
                                    buildSvgStop off col)
                                |> AList.ofList

                            let imgGrad = 
                                Incremental.Svg.linearGradient 
                                    (AttributeMap.ofList [  "x1" => "0%"; "y1" => "0%"; 
                                    "x2" => "0%"; "y2" => "100%";
                                    "pointer-events" => "none";]) svgStopList
                                
                                //Incremental.Svg.image 
                                //    (AttributeMap.ofList [  
                                //    "src" => img; 
                                //    "alt" => "False Colors"; 
                                //    //"transform" => "rotate(90deg);"; 
                                //    "x1" => "0%"; "y1" => "0%"; 
                                //    "x2" => "100%"; "y2" => "100%";
                                //    "pointer-events" => "none";
                                //    "object-fit" => "fill";
                                //])

                            stopListSimple, imgGrad
                        | None -> 
                            let stopList = createStopps numOfBuckets startColor endColor invertMapping 
                            
                            let svgstopList = 
                                stopList
                                |> List.map (fun a ->
                                    let (off, col) = a
                                    buildSvgStop off col)
                                |> AList.ofList

                            let grad = 
                                Incremental.Svg.linearGradient 
                                    (AttributeMap.ofList [  "x1" => "0%"; "y1" => "0%"; 
                                    "x2" => "0%"; "y2" => "100%";
                                    "pointer-events" => "none";]) svgstopList

                            stopList, grad

                    //changeWithFileName
                    yield Svg.defs [] [
                        onBoot ("$('#__ID__').attr('id','" + id + "')") (
                            gradient
                        )]
                        
                    yield Svg.rect [
                        "fill"          => "#EEEEEE";
                        "width"         => "42px";
                        "height"        => "98%"; //95%
                        "x"             => "8px";    
                        "y"             => "1.75%";
                        "rx"            => "5";       
                        "ry"            => "5";
                        "stroke"        => "black";
                        "stroke-width"  => "1px";
                        "opacity"       => "0.5";
                    ]

                    // SVG-RECT applies previously defined gradient (by #id)
                    yield Svg.rect [
                        "style"         => "fill:url(#" + id + ")";
                        "width"         => "10px";  
                        "height"        => "95%"//95%
                        "x"             => "12px";      
                        "y"             => "2.5%"; 
                        "stroke"        => "white";
                        "stroke-width"  => "1px";
                        "rx"            => "3";
                        "ry"            => "3";
                    ]

                    let startValue = if isImage then 1 else 0
                   
                    let labelInterval = range / (float (numOfLabels + startValue))
                    
                    let filteri f s = 
                        s
                        |> List.mapi (fun i v -> (i,v))
                        |> List.filter (fun v -> f (fst v) (snd v))
                        |> List.map (fun v -> snd v)
                    
                    let mapOffset (l : list<float32 * C3b>) = 
                        l |> List.map fst    
                    
                    let numOfLabels, labelPosList = 
                        if (numOfBuckets < 26) then
                            if isImage then 
                                let list = stopList |> mapOffset 
                                list.Length, list
                            else
                                let list = 
                                    stopList          
                                    |> mapOffset
                                    |> filteri (fun i _ -> (i % 2) = 1)
                                numOfLabels, list                            
                        else 
                            let list = 
                                [startValue .. numOfLabels]
                                |> List.map (fun a -> (single a) / (single numOfLabels))
                            numOfLabels, list
                    
                    for i in startValue..numOfLabels do 
                        let a = ((List.item (numOfLabels - i) labelPosList) * 0.95f) + 0.03f
                        let output = fcLowerBound + (labelInterval * (float (i-startValue)))
                        let toPercent value = sprintf ("%f") value + "%"
                        let label = sprintf "%.4f" output
                      
                        yield Svg.text ([ "x" => "25px"; "y" => toPercent (a * 100.0f); "text-anchor" => "left";
                                                                                        "font-size" => "10";
                                                                                        "fill" => "#ffffff";
                                                                                        "pointer-events" => "none";]) label
            ]

        let createFalseColorLegendBasics (id : string) (falseColor : AdaptiveFalseColorsModel) =
            alist {
                let! enabled        = falseColor.useFalseColors
                let! fcUpperBound   = falseColor.upperBound.value
                let! fcLowerBound   = falseColor.lowerBound.value
                let! fcInterval     = falseColor.interval.value
                let! startColor     = falseColor.upperColor.c
                let! endColor       = falseColor.lowerColor.c
                let! invertMapping  = falseColor.invertMapping
                let! imageStream    = falseColor.imageFileStream

                if enabled then
                    let imageStops = imageStream |> Option.map (buildGradiantsOfImage invertMapping 100)
                    yield! legendBody id fcLowerBound fcUpperBound fcInterval startColor endColor invertMapping imageStops
            }

        /// Gradient stops of each colour map's LUT image (PRo3D.Base.ColorMaps), read once
        /// on first use: the image does not change, so a legend rebuild (new range, another
        /// surface) does not decode the PNG again. None for a colour map whose image is
        /// missing or unreadable.
        let private colorMapStops : Map<string, Lazy<Option<list<float32 * C3b>>>> =
            ColorMaps.colorMaps
            |> Map.map (fun name _ ->
                lazy (
                    match ColorMaps.tryGetLegendStream name with
                    | None ->
                        Log.warn "[ColorMapLegend] no legend image for colour map %s" name
                        None
                    | Some stream ->
                        use stream = stream
                        try
                            Some (buildGradiantsOfImage false 100 stream)
                        with e ->
                            Log.warn "[ColorMapLegend] could not read the legend image of colour map %s: %s" name e.Message
                            None
                ))

        /// Legend for a surface's Color Map transfer function (PRo3D.Base.ColorMaps): the
        /// named LUT image remapped to [lowerBound, upperBound]. Unlike
        /// `createFalseColorLegendBasics` there are no user-editable ramp colors or
        /// interval — reuses `legendBody`'s image-gradient path with filler values for
        /// those (`startColor`/`endColor` only matter for the two-color path; `interval`
        /// only feeds the bucket count on that same path).
        /// Empty for a colour map name without a legend image (`colorMapStops`): a scene
        /// may name any colour map, and a missing image must not take the view down.
        let createColorMapLegendBasics
            (id : string) (colorMapName : string) (lowerBound : float) (upperBound : float) : list<DomNode<'msg>> =
            match Map.tryFind colorMapName colorMapStops |> Option.bind (fun stops -> stops.Value) with
            | Some stops -> legendBody id lowerBound upperBound 0.0 C4b.White C4b.White false (Some stops)
            | None -> []

    let viewDnSLegendProperties paletteFile lifter (model : AdaptiveFalseColorsModel) =
        UI.viewScalarMappingProperties paletteFile model |> UI.map lifter

    let viewScalarsLegendProperties paletteFile lifter (model : AdaptiveFalseColorsModel) = 
        UI.viewScalarMappingProperties paletteFile model |> UI.map lifter

    let viewDepthLegendProperties lifter (model : AdaptiveFalseColorsModel) = 
        UI.viewDepthLegendProperties  model |> UI.map lifter

   