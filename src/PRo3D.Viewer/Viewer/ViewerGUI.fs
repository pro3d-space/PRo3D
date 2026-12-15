namespace PRo3D.Viewer


open System
open System.IO
open System.Runtime.InteropServices


open Aardvark.Base
open FSharp.Data.Adaptive
open Aardvark.Rendering
open Aardvark.UI
open Aardvark.UI.Operators
open Aardvark.UI.Primitives
open Aardvark.UI.Primitives.Golden
open PRo3D
open PRo3D.Base
open PRo3D.Base.Annotation

open PRo3D.Core
open PRo3D.Core.Drawing
open PRo3D.Core.Surface
open PRo3D.Bookmarkings

open PRo3D.SimulatedViews

open Adaptify
open Adaptify.FSharp.Core
open FSharp.Data.Adaptive
open PRo3D.Core.Gis
open PRo3D.ImageMapping

module Gui =            
    
    let pitchAndBearing (r:AdaptiveReferenceSystem) (view:aval<CameraView>) =
        adaptive {
          let! up    = r.up.value
          let! north = r.northO//r.north.value   
          let! v     = view
        
          return (Calculations.pitch up v.Forward, Calculations.bearing up north v.Forward)
        }

    let falseColorAttributes =
        [        
                "display"               => "block"; 
                "width"                 => "55px"; 
                "height"                => "75%"; 
                "preserveAspectRatio"   => "xMidYMid meet"; 
                "viewBox"               => "0 0 5% 100%" 
                "style"                 => "position:absolute; left: 0%; top: 25%"
                "pointer-events"        => "None"
        ] 
        |> AttributeMap.ofList
    
    /// the loaded annotations, for the attributes that need to enumerate them (surfaces)
    let annotationSet (m : AdaptiveModel) : aset<AdaptiveAnnotation> =
        m.drawing.annotations.flat
        |> AMap.toASet
        |> ASet.choose (fun (_, leaf) ->
            match leaf with
            | AdaptiveAnnotations a -> Some a
            | _ -> None)

    /// distinct, sorted scalar-layer labels across every loaded surface's `.opcx`; the
    /// choices offered in Color by Category's "surface attribute" dropdown
    let surfaceScalarLayerLabels (m : AdaptiveModel) : aval<list<string>> =
        AVal.custom (fun t ->
            m.scene.surfacesModel.surfaces.flat.Content.GetValue t
            |> HashMap.toValueList
            |> List.collect (fun leaf ->
                match leaf with
                | AdaptiveSurfaces s ->
                    s.scalarLayers.Content.GetValue t
                    |> HashMap.toValueList
                    |> List.map (fun (l : AdaptiveScalarLayer) -> l.label.GetValue t)
                | _ -> [])
            |> List.distinct
            |> List.sort)

    /// true when Color by Category's cached surface samples no longer match the current
    /// inputs (layer, planet, annotation points) — drives the "resample" button's stale style.
    /// Comparing a live stamp catches every edit path, undo included, without hooking
    /// individual actions.
    ///
    /// Reads the planet and deliberately not `referenceSystem.up`: navigating rewrites that
    /// vector from the camera position, so depending on it here re-evaluated this aval — and
    /// flagged the button — on every camera movement. See `ColorByCategory.stampOf`.
    let colorByCategorySurfaceStale (m : AdaptiveModel) : aval<bool> =
        AVal.custom (fun t ->
            let cbc   = m.drawing.colorByCategory
            let layer = cbc.surfaceLayer.GetValue t
            let store = cbc.surfaceSamples.GetValue t
            if cbc.attributeKind.GetValue t <> ColorAttributeKind.SurfaceAttribute || layer = "" then
                false
            elif store.layer <> layer || HashMap.isEmpty store.entries then
                true
            else
                let planet = m.scene.referenceSystem.planet.GetValue t
                let annos =
                    (annotationSet m).Content.GetValue t
                    |> HashSet.toList
                    |> List.map (fun a -> a.key, a.points.Content.GetValue t |> IndexList.toArray)
                ColorByCategory.stampOf layer planet annos <> store.stamp)

    let depthColorLegend (m : AdaptiveModel) =
        let falseColorSvg = FalseColorLegendApp.Draw.createFalseColorLegendBasics "DepthLegend" m.footPrint.depthColorLegend
        Incremental.Svg.svg falseColorAttributes falseColorSvg

    // ------------------------------------------------------------------ color legend dock
    // The render view's color legends share one dock in the bottom-left corner, above the
    // navigation gizmo: one tile per visible legend, side by side, each with a header
    // (title + close button) and a swap button between neighbours. The left-to-right
    // order is ViewConfigModel.colorLegendOrder. See docs/ColorLegends.md.

    /// One legend of the dock.
    type private LegendTile = {
        /// title and the message of the close button; None while the legend is hidden
        header : aval<Option<string * ViewerAction>>
        /// width of the legend's svg in px
        width  : int
        /// svg content, drawn below the header
        body   : alist<DomNode<ViewerAction>>
    }

    /// width of the svg of a plain false-color ramp: bar plus its value labels
    let private rampLegendWidth = 80

    /// keeps clicks on a legend's header/buttons from reaching the render view. mouseup is
    /// deliberately let through: a drag started in the render view and released over a
    /// legend must still reach the body's onMouseUp (EndDragging), or the drag never ends.
    let private stopPropagation =
        "$('#__ID__').on('mousedown click dblclick contextmenu wheel', function(e) { e.stopPropagation(); });"

    let private dnsLegendTile (m : AdaptiveModel) =
        let legend = m.drawing.dnsColorLegend
        {
            header =
                legend.useFalseColors |> AVal.map (fun show ->
                    if show then
                        Some ("Dip angle [°]", DnSColorLegendMessage (FalseColorLegendApp.SetUseFalseColors false))
                    else None)
            width  = rampLegendWidth
            body   = FalseColorLegendApp.Draw.createFalseColorLegendBasics "DnsLegend" legend
        }

    let private colorByCategoryLegendTile (m : AdaptiveModel) =
        let close =
            ViewerAction.DrawingMessage (
                DrawingAction.ColorByCategoryMessage (
                    ColorByCategoryAction.LegendMessage (FalseColorLegendApp.SetUseFalseColors false)))
        {
            header =
                ColorByCategory.Draw.legendTitle m.drawing.colorByCategory
                |> AVal.map (Option.map (fun title -> title, close))
            width  = rampLegendWidth
            body   = ColorByCategory.Draw.legend m.drawing.colorByCategory
        }

    /// the single-selected surface, if any
    let private selectedSurface (m : AdaptiveModel) : aval<Option<AdaptiveSurface>> =
        let surfaces = m.scene.surfacesModel.surfaces
        adaptive {
            let! selected = surfaces.singleSelectLeaf
            match selected with
            | None -> return None
            | Some id ->
                let! leaf = AMap.tryFind id surfaces.flat
                match leaf with
                | Some (AdaptiveSurfaces surface) -> return Some surface
                | _ -> return None
        }

    /// the selected scalar layer of the single-selected surface, with that surface
    let private selectedScalarLayer (selected : aval<Option<AdaptiveSurface>>) : aval<Option<AdaptiveSurface * AdaptiveScalarLayer>> =
        adaptive {
            let! selected = selected
            match selected with
            | None -> return None
            | Some surface ->
                let! scalar = surface.selectedScalar
                match scalar with
                | AdaptiveSome scalar -> return Some (surface, scalar)
                | AdaptiveNone        -> return None
        }

    let private scalarLegendTile (selected : aval<Option<AdaptiveSurface>>) =
        let selected = selectedScalarLayer selected
        {
            header =
                adaptive {
                    let! selected = selected
                    match selected with
                    | None -> return None
                    | Some (surface, scalar) ->
                        let! show = scalar.colorLegend.useFalseColors
                        if not show then
                            return None
                        else
                            let! label = scalar.label
                            let! name  = surface.name
                            // routed to the single-selected surface's selected scalar layer
                            let close =
                                SurfaceActions (SurfaceAppAction.ScalarsColorLegendMessage (FalseColorLegendApp.SetUseFalseColors false))
                            return Some (sprintf "%s — %s" label name, close)
                }
            width  = rampLegendWidth
            body   =
                alist {
                    let! selected = selected
                    match selected with
                    | Some (_, scalar) ->
                        yield! FalseColorLegendApp.Draw.createFalseColorLegendBasics "ScalarLegend" scalar.colorLegend
                    | None -> ()
                }
        }

    /// The Color Map legend of a surface, as (min, max, colour map name), while the legend
    /// is switched on and the ramp's colours are on screen: a secondary texture is loaded
    /// and the texture combiner draws it (anything but Primary).
    ///
    /// Value types on purpose: a bind downstream rebuilds only when the value changes
    /// shallowly, so moving the blend factor (which also replaces `transferFunction`)
    /// leaves the legend alone. An option or a reference tuple would rebuild it every time.
    let private visibleColorMap (surface : AdaptiveSurface) : aval<ValueOption<struct (float * float * string)>> =
        let hasSecondary = surface.secondaryTexture |> AVal.map Option.isSome
        let ramp =
            surface.transferFunction |> AVal.map (fun tf ->
                match tf.tf, tf.textureCombiner with
                | ColorMaps.TF.Ramp (lo, hi, name),
                  (TextureCombiner.Secondary | TextureCombiner.Multiply | TextureCombiner.Blend) ->
                    ValueSome (struct (lo, hi, name))
                | _ -> ValueNone)
        adaptive {
            let! show = surface.showColorMapLegend
            if not show then
                return ValueNone
            else
                let! hasSecondary = hasSecondary
                if not hasSecondary then
                    return ValueNone
                else
                    return! ramp
        }

    let private colorMapLegendTile (selected : aval<Option<AdaptiveSurface>>) =
        let colorMap =
            selected |> AVal.bind (function
                | Some surface -> visibleColorMap surface
                | None -> AVal.constant ValueNone)
        let close =
            SurfaceActions (SurfaceAppAction.SurfacePropertiesMessage (SurfaceProperties.SetColorMapLegend false))
        {
            header =
                adaptive {
                    let! colorMap = colorMap
                    match colorMap with
                    | ValueNone -> return None
                    | ValueSome _ ->
                        let! selected = selected
                        match selected with
                        | Some surface ->
                            let! name = surface.name
                            return Some (sprintf "Color Map — %s" name, close)
                        | None -> return None
                }
            width  = rampLegendWidth
            body   =
                alist {
                    let! colorMap = colorMap
                    match colorMap with
                    | ValueSome (struct (lo, hi, name)) ->
                        yield! FalseColorLegendApp.Draw.createColorMapLegendBasics "ColorMapLegend" name lo hi
                    | ValueNone -> ()
                }
        }

    let private projectedImageLegendTile (m : AdaptiveModel) =
        let selected = PRo3D.GIS.ProjectedImagesListAppHelper.getSelectedImage m.scene.gisApp.projectedImageList
        {
            header =
                adaptive {
                    let! selected = selected
                    match selected with
                    | None -> return None
                    | Some image ->
                        let! show = image.falseColorModel.useFalseColors
                        // only while the image's colour map is on (Properties › False Colour):
                        // without it the image shows grey values the legend's colours do not describe
                        let! colourMapOn = image.falseColorPreview
                        if not (show && colourMapOn) then
                            return None
                        else
                            let! texture = image.texture
                            let! channel = image.selectedChannel
                            let name = Path.GetFileNameWithoutExtension texture
                            let title =
                                match channel.name with
                                | Some c when c <> "" -> sprintf "%s · %s" name c
                                | _ -> name
                            let close =
                                GisAppMessage (
                                    GisAppAction.ProjectedImageListMessage (
                                        ProjectedImageListMessage.ImageMessage (image.id, SetFalseColorLegend false)))
                            return Some (title, close)
                }
            width  = rampLegendWidth
            body   =
                alist {
                    let! selected = selected
                    match selected with
                    | Some image ->
                        yield! FalseColorLegendApp.Draw.createFalseColorLegendBasics "ProjectedLegend" image.falseColorModel
                    | None -> ()
                }
        }

    /// statistics of the selected comparison area, with the area's label
    let private selectedAreaStatistics (m : AdaptiveModel) =
        let comparison = m.scene.comparisonApp
        adaptive {
            let! selected = comparison.selectedArea
            match selected with
            | None -> return None
            | Some id ->
                let! area = AMap.tryFind id comparison.areas
                match area with
                | None -> return None
                | Some area ->
                    let! statistics = area.statistics
                    match statistics with
                    | AdaptiveSome statistics ->
                        let! label = area.label
                        return Some (label, statistics)
                    | AdaptiveNone -> return None
        }

    let private comparisonLegendTile (m : AdaptiveModel) =
        let selected = selectedAreaStatistics m
        {
            header =
                adaptive {
                    let! selected = selected
                    match selected with
                    | None -> return None
                    | Some (label, statistics) ->
                        let! show = statistics.colorLegend.useFalseColors
                        if not show then
                            return None
                        else
                            let close =
                                ComparisonMessage (
                                    PRo3D.Comparison.ComparisonAction.UpdateSelectedArea (
                                        PRo3D.Comparison.AreaSelectionAction.SetLegendVisible false))
                            return Some (sprintf "Distance [m] — %s" label, close)
                }
            width  = rampLegendWidth
            body   =
                alist {
                    let! selected = selected
                    match selected with
                    | Some (_, statistics) ->
                        // own gradient id: "ScalarLegend" is taken by the surface scalar legend
                        yield! FalseColorLegendApp.Draw.createFalseColorLegendBasics "ComparisonLegend" statistics.colorLegend
                    | None -> ()
                }
        }

    let private legendTileNode (tile : LegendTile) =
        let title =
            tile.header |> AVal.map (function Some (title, _) -> title | None -> "")
        let titleAttributes =
            amap {
                yield clazz "pro3d-legend-title"
                let! title = title
                yield attribute "title" title
            } |> AttributeMap.ofAMap
        let closeAttributes =
            amap {
                yield clazz "close icon pro3d-legend-close"
                yield attribute "title" "Hide this legend (show it again from its panel)"
                let! header = tile.header
                match header with
                | Some (_, close) -> yield onClick (fun _ -> close)
                | None -> ()
            } |> AttributeMap.ofAMap
        let svgAttributes =
            [
                "class"                 => "pro3d-legend-svg"
                "width"                 => sprintf "%dpx" tile.width
                "preserveAspectRatio"   => "xMidYMid meet"
                "pointer-events"        => "None"
            ] |> AttributeMap.ofList

        div [clazz "pro3d-legend-tile"] [
            // only the header takes the mouse; the ramp stays click-through for navigation
            onBoot stopPropagation (
                div [clazz "pro3d-legend-header"] [
                    Incremental.span titleAttributes (AList.single (Incremental.text title))
                    Incremental.i closeAttributes AList.empty
                ]
            )
            Incremental.Svg.svg svgAttributes tile.body
        ]

    let private legendSwapButton (left : ColorLegendKind) (right : ColorLegendKind) =
        onBoot stopPropagation (
            div [
                clazz "pro3d-legend-swap"
                attribute "title" "Swap these two legends"
                onClick (fun _ -> ConfigPropertiesMessage (ConfigProperties.SwapColorLegends (left, right)))
            ] [ i [clazz "exchange icon"] [] ]
        )

    /// All color legends of the render view, side by side in the bottom-left corner.
    let colorLegendDock (m : AdaptiveModel) =
        let surface    = selectedSurface m
        let dns        = dnsLegendTile m
        let cbc        = colorByCategoryLegendTile m
        let scalar     = scalarLegendTile surface
        let colorMap   = colorMapLegendTile surface
        let projected  = projectedImageLegendTile m
        let comparison = comparisonLegendTile m

        let tileOf (kind : ColorLegendKind) =
            match kind with
            | ColorLegendKind.DipAndStrike      -> dns
            | ColorLegendKind.ColorByCategory   -> cbc
            | ColorLegendKind.SurfaceScalar     -> scalar
            | ColorLegendKind.SurfaceColorMap   -> colorMap
            | ColorLegendKind.ProjectedImage    -> projected
            | ColorLegendKind.SurfaceComparison -> comparison

        // built once and reused, so swapping two legends only reorders the tiles
        let nodes = ColorLegendKind.all |> List.map (fun kind -> kind, legendTileNode (tileOf kind))
        let nodeOf (kind : ColorLegendKind) =
            nodes |> List.tryPick (fun (k, node) -> if k = kind then Some node else None)

        // Which legends are shown, as one bit per kind (bit i = ColorLegendKind.all.[i]).
        // Only whether a header is set counts, not its title or close message, and an int
        // is compared by value: renaming a surface or switching an EXR channel changes a
        // header but not the mask, so the dock is not rebuilt. The isSome nodes are built
        // here, outside the custom, which reads them with its token (ai/CONVENTIONS.md rule 4).
        let isShown =
            ColorLegendKind.all |> List.map (fun kind -> (tileOf kind).header |> AVal.map Option.isSome)
        let shownMask =
            AVal.custom (fun t ->
                isShown |> List.fold (fun (mask, bit) shown ->
                    ((if shown.GetValue t then mask ||| bit else mask), bit <<< 1)) (0, 1)
                |> fst)
        let bitOf (kind : ColorLegendKind) =
            ColorLegendKind.all
            |> List.tryFindIndex ((=) kind)
            |> Option.map (fun i -> 1 <<< i)
            |> Option.defaultValue 0

        let content =
            alist {
                let! order = m.scene.config.colorLegendOrder
                let! mask  = shownMask
                // the visible legends in dock order
                let visible = order |> List.filter (fun kind -> mask &&& bitOf kind <> 0)
                match visible with
                | [] -> ()
                | first :: _ ->
                    match nodeOf first with
                    | Some node -> yield node
                    | None -> ()
                    for left, right in List.pairwise visible do
                        yield legendSwapButton left right
                        match nodeOf right with
                        | Some node -> yield node
                        | None -> ()
            }

        Incremental.div (AttributeMap.ofList [clazz "pro3d-legend-dock"]) content

    
    /// The box selection rectangle (docs/AnnotationBoxSelection.md), drawn while a drag is in
    /// progress. Same origin as the render control, which is where the drag coordinates are taken.
    let selectionRectangle (m : AdaptiveModel) =

        let attr =
            amap{
                yield style "fill:white;stroke:green;stroke-width:2;fill-opacity:0.1;stroke-opacity:0.9"
                let! box = m.multiSelectBox
                match box with
                | Some b ->
                    let p = MultiSelectionBox.pixelBox b
                    let f (v : float) = v.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)
                    yield attribute "x" (f p.Min.X)
                    yield attribute "y" (f p.Min.Y)
                    yield attribute "width" (f p.SizeX)
                    yield attribute "height" (f p.SizeY)
                | None ->
                    yield attribute "visibility" "hidden"
            } |> AttributeMap.ofAMap

        let selectionRectangle = Incremental.Svg.rect attr //Incremental.Svg.rect attr AList.empty

        let canvasAttributes = 
            [
                "style" => "position:absolute; left: 0; top: 0"
                "width" => "100%"
                "height" => "100%"
                attribute "pointer-events" "None"   
            ]

        Svg.svg canvasAttributes [ selectionRectangle ]

    let textOverlays (m : AdaptiveReferenceSystem) (cv : aval<CameraView>) = 
        div [js "oncontextmenu" "event.preventDefault();"] [ 
            let planet = 
                m.planet 
                |> AVal.map(fun x -> 
                    match x with
                    | Planet.Mars  -> "Mars (IAU ellipsoid)"
                    | Planet.Earth -> "Earth (ellipsoid)"
                    | Planet.JPL   -> "JPL Rover Frame"
                    | Planet.None  -> "None xyz"          
                    | Planet.ENU   -> "ENU"
                    | Planet.Moon  -> "Moon"
                    | Planet.Deimos -> "Deimos"
                    | Planet.Phobos -> "Phobos"
                    | Planet.Dimorphos -> "Dimorphos"
                    | Planet.Didymos -> "Didymos"
                    | _ -> "[TextOverlays] missing text representation for selected planet."
                )  
            
            let pnb = pitchAndBearing m cv

            // Bearing/pitch suppressed on small bodies. The current math
            // (AnnotationHelpers.bearing/pitch + ReferenceSystem.northVector)
            // assumes world +Z is the body's north pole and computes pitch
            // against a global plane through origin -- both wrong for small
            // irregular bodies like Dimorphos (north pole is -Z in SHM, and
            // the camera sits a body-radius away from origin). Better to show
            // nothing than nonsense. See TODOS.md "small-body bearing/pitch
            // overlay" before re-enabling.
            let pitch =
                AVal.map2 (fun (p,_) planet ->
                    if CooTransformation.isSmallBody planet then "n/a"
                    else sprintf "%s deg" ((p : float).ToString("0.00"))) pnb m.planet
            let bearing =
                AVal.map2 (fun (_,b) planet ->
                    if CooTransformation.isSmallBody planet then "n/a"
                    else sprintf "%s deg" ((b : float).ToString("0.00"))) pnb m.planet
            
            let position = cv |> AVal.map(fun x -> x.Location.ToString("0.00"))
            
            let spericalc =
                AVal.map2 (fun (a : CameraView) b ->
                    CooTransformation.tryGetLatLonAlt b a.Location
                ) cv m.planet

            // the reference system's up, never the camera's: in a local frame the value is
            // the coordinate along that up, and must not change when the view tilts
            let altitude =
                AVal.map3 (fun (a : CameraView) b up ->
                    CooTransformation.tryGetHeight a.Location up b) cv m.planet m.up.value

            // the HUD ignores the mouse, so no tooltip: the label itself has to say what
            // the number is (docs/HeightReference.md)
            let altLabel =
                m.planet |> AVal.map (fun p -> CooTransformation.HeightReference.label p + ": ")

            let formatCoo (project : CooTransformation.SphericalCoo -> string) =
                spericalc |> AVal.map (function
                    | Some sc -> project sc
                    | None    -> "conversion failed (set planet)")

            let lon = formatCoo (fun x -> sprintf "%s deg" ((360.0 - x.longitude).ToString()))
            let lat = formatCoo (fun x -> sprintf "%s deg" (x.latitude.ToString()))

            let alt2 =
                altitude |> AVal.map (function
                    | Some v -> sprintf "%s m" (v.ToString("0.00"))
                    | None   -> "conversion failed (set planet)")

            let conventionLabel =
                m.planet |> AVal.map (fun p ->
                    match CooTransformation.getConvention p with
                    | CooTransformation.Planetographic    -> "planetographic"
                    | CooTransformation.Spherical r       -> sprintf "spherical r=%.1fm" r
                    | CooTransformation.Ellipsoidal _     -> "ellipsoidal"
                    | CooTransformation.NonPlanetary      -> "n/a")
                                                   
            let style' = "color: white; font-family: Roboto Mono"
            
            yield div [
                clazz "ui"; 
                style "position: absolute; top: 15px; left: 15px; float:left; pointer-events:None" 
                ] [                
                yield table [] [
                    tr [] [
                        td [style style'] [Incremental.text planet]
                    ]
                    tr [] [
                        td [style style'] [text "Bearing: "]
                        td [style style'] [Incremental.text bearing]
                    ]
                    tr [] [
                        td [style style'] [text "Pitch: "]
                        td [style style'] [Incremental.text pitch]
                    ]
                    tr [] [
                        td [style style'] [text "Position: "]
                        td [style style'] [Incremental.text position]
                    ]
                    tr [] [
                        td [style style'] [text "Latitude: "]
                        td [style style'] [Incremental.text lat]
                    ]
                    tr [] [
                        td [style style'] [text "Longitude: "]
                        td [style style'] [Incremental.text lon]
                    ]
                    //tr[][
                    //    td[style style'][text "Altitude: "]
                    //    td[style style'][Incremental.text alt]
                    //]
                    tr [] [
                        td [style style'] [Incremental.text altLabel]
                        td [style style'] [Incremental.text alt2]
                    ]
                    tr [] [
                        td [style style'] [text "Convention: "]
                        td [style style'] [Incremental.text conventionLabel]
                    ]
                ]
            ]
        ]
    
    let textOverlaysInstrumentView (m : AdaptiveViewPlanModel)  = 
        let instrument =
            adaptive {
                let! id = m.selectedViewPlan
                match id with
                | Some v -> 
                    let! vp = m.viewPlans |> AMap.tryFind v
                    match vp with
                    | Some selVp -> 
                        return! (AVal.bindAdaptiveOption selVp.selectedInstrument "No instrument selected" (fun a -> a.id)) 
                    | None -> return ""
                | None -> return "" 
            } 
        div [js "oncontextmenu" "event.preventDefault();"] [                         
            yield div [clazz "ui"; style "position: absolute; top: 15px; left: 15px; float:left" ] [
                //arrowOverlay
                yield table [] [
                    tr [] [
                        td [style "color: white; font-family: Roboto Mono"] [Incremental.text instrument]
                    ]
                ]
            ]                              
        ]
    
    /// Busy indicator: a small pill that fades in while an update has been blocking longer
    /// than `Config.busyIndicatorMilliseconds`.
    ///
    /// Everything about it is client side, and has to be: during the stall it reports on,
    /// the server holds `app.lock` and cannot touch this DOM at all, so a model-driven
    /// indicator could only ever say "that was slow" afterwards. The boot script polls
    /// `/busy` and animates with CSS. Do not "simplify" this into an adaptive value.
    /// See docs/BusyIndicator.md.
    ///
    /// A function, not a value: the threshold has to be read when the page is built, after
    /// `Program.fs` has applied `-nobusy` / `-busyms`, not whenever this module happens to
    /// be initialised.
    let busyOverlay () : DomNode<'msg> =
        onBoot (sprintf "startBusyIndicator('__ID__', %d);" Config.busyIndicatorMilliseconds) (
            // Hidden and inert *inline*, not via the class. `startBusyIndicator` returns
            // before it injects its stylesheet when the indicator is off (-nobusy), and
            // an unstyled div would then sit visible in the page's normal flow and could
            // take a click. The script only ever overrides `display`.
            div [ clazz "pro3d-busy"; style "display:none; pointer-events:none" ] [
                div [ clazz "pro3d-busy-spinner" ] []
                div [ clazz "pro3d-busy-text" ] []
            ])

    let textOverlaysUserFeedback (m : AdaptiveScene)  =
        div [js "oncontextmenu" "event.preventDefault();"] [ 
            let style' = "color: white; font-family: Roboto Mono; font-size:16;"
            
            yield div [clazz "ui"; style "text-align: right; width: 250px; position: absolute; top: 15px; right: 15px; float:right" ] [ //float:left
                //arrowOverlay
                yield table [] [
                    tr [] [
                        td [style style'] [Incremental.text m.userFeedback]
                    ]
                ]
                // for UI tests (tests-ui surfaceShadersReady): "ready" once linked
                yield Incremental.div (
                    AttributeMap.ofListCond [
                        always <| style "display: none"
                        "data-surface-shaders",
                            ViewerUtils.SharedEffectPool.ready
                            |> AVal.map (fun r -> Some (AttributeValue.String (if r then "ready" else "compiling")))
                    ]) AList.empty
            ]                              
        ]

    /// Accent colour per tool group. Single source of truth for the tool strip's icon
    /// colours (Gui.ToolStrip) and the selected-tool label on the secondary toolbar
    /// row - the label is tinted with the active tool's colour so the row visibly
    /// belongs to whichever icon is lit in the strip.
    module ToolColors =
        // Held as (r, g, b) rather than a hex string so the same definition yields both
        // the solid chip colour and a toned down translucent wash of it.
        let navigation = (0x4a, 0xa3, 0xff)   // blue
        let annotation = (0x3f, 0xb9, 0x50)   // green
        let selection  = (0xe3, 0xb3, 0x41)   // amber
        let placement  = (0xb0, 0x83, 0xf0)   // violet
        let reference  = (0x4f, 0xd1, 0xc5)   // teal
        /// the light flyout (Sun / Lighting Mode)
        let lighting   = (0xf5, 0xd7, 0x6e)   // warm yellow
        /// interactions that are hidden from the UI and so belong to no group
        let neutral    = (0xcc, 0xcc, 0xcc)

        let hex ((r, g, b) : int * int * int) = sprintf "#%02x%02x%02x" r g b

        /// Translucent version of a group colour. `alpha` is a CSS literal passed through
        /// verbatim - formatting a float here would emit a decimal comma under a German
        /// locale and silently void the declaration.
        let rgba (alpha : string) ((r, g, b) : int * int * int) =
            sprintf "rgba(%d, %d, %d, %s)" r g b alpha

        /// Group an interaction belongs to, expressed as its colour. This is also what
        /// defines the grouping drawn in the tool strip, so an interaction added to a
        /// group here must be added to the matching block of `ToolStrip.view` too.
        let ofInteraction (i : Interactions) =
            match i with
            | Interactions.DrawAnnotation
            | Interactions.PickAnnotation
            | Interactions.CutAnnotation
            | Interactions.EditAnnotation
            | Interactions.AssignUnit               -> annotation
            | Interactions.PickSurface
            | Interactions.SelectArea               -> selection
            | Interactions.PlaceRover
            | Interactions.PickDistancePoint
            | Interactions.PlaceSceneObject
            | Interactions.PlaceScaleBar
            | Interactions.PickPivotPoint           -> placement
            | Interactions.PlaceCoordinateSystem
            | Interactions.PickSurfaceRefSys
            | Interactions.PickExploreCenter        -> reference
            | _                                     -> neutral

    module TopMenu =                       

        let jsImportOPCDialog =
            "top.aardvark.dialog.showOpenDialog({tile: 'Select directory to discover OPCs and import', filters: [{ name: 'OPC (directories)'}], properties: ['openDirectory', 'multiSelections']}).then(result => {top.aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});"
           
        let jsImportOBJDialog =
            "top.aardvark.dialog.showOpenDialog({tile: 'Select *.obj files to import', filters: [{ name: 'OBJ (*.obj)', extensions: ['obj']}], properties: ['openFile', 'multiSelections']}).then(result => {top.aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});"
        
        let jsImportglTfDialog =
            "top.aardvark.dialog.showOpenDialog({tile: 'Select *.gltf files to import', filters: [{ name: 'glTF (*.gltf)', extensions: ['gltf']}], properties: ['openFile', 'multiSelections']}).then(result => {top.aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});"
        
        let jsImportSceneObjectDialog =
            "top.aardvark.dialog.showOpenDialog({tile: 'Select *.obj or *.dae files to import', filters: [{ name: 'OBJ (*.obj)', extensions: ['obj']}, { name: 'DAE (*.dae)', extensions: ['dae']}], properties: ['openFile', 'multiSelections']}).then(result => {top.aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});"

        let jsImportPLYDialog =
            "top.aardvark.dialog.showOpenDialog({tile: 'Select *.ply files to import', filters: [{ name: 'PLY (*.ply)', extensions: ['ply']}], properties: ['openFile', 'multiSelections']}).then(result => {top.aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});"                    

        let private importSurface =
            [
                text "Surfaces"
                i [clazz "dropdown icon"] [] 
                div [ clazz "menu"] [
                    div [ clazz "ui inverted item";
                        Dialogs.onChooseFiles ImportDiscoveredSurfacesThreads;
                        clientEvent "onclick" (jsImportOPCDialog)
                    ] [
                        text "Import OPCs"
                    ]
                    //div [ clazz "ui inverted item"; 
                    //    Dialogs.onChooseFiles (curry ViewerAction.ImportObject MeshLoaderType.Assimp);
                    //    clientEvent "onclick" (jsImportOBJDialog)
                    //] [
                    //    text "Import (*.obj) using assimp"
                    //]
                    div [ clazz "ui inverted item"; 
                        Dialogs.onChooseFiles (curry ViewerAction.ImportObject MeshLoaderType.Wavefront);
                        clientEvent "onclick" (jsImportOBJDialog)
                    ] [
                        text "Import (*.obj)"
                    ]
                    //div [ clazz "ui inverted item"; 
                    //    Dialogs.onChooseFiles (curry ViewerAction.ImportObject MeshLoaderType.GlTf);
                    //    clientEvent "onclick" (jsImportOBJDialog)
                    //] [
                    //    text "Import (*.gltf) "
                    //]
                    div [ clazz "ui inverted item"; 
                        Dialogs.onChooseFiles (curry ViewerAction.ImportObject MeshLoaderType.Ply);
                        clientEvent "onclick" (jsImportPLYDialog)
                    ] [
                        text "Import (*.ply)"
                    ]                    
                ]
            ]

        let private importSCeneObject =
            [
                text "Scene Objects"
                i [clazz "dropdown icon"] [] 
                div [ clazz "menu"] [
                    div [ clazz "ui inverted item"; 
                        Dialogs.onChooseFiles ImportSceneObject;
                        clientEvent "onclick" (jsImportSceneObjectDialog)
                    ] [
                        text "Import (*.obj or *.dae)"
                    ]
                ]
            ]
        

        let private scene (m:AdaptiveModel) =
            let jsSaveSceneDialog = 
                "top.aardvark.dialog.showSaveDialog({ title:'Save Scene as', filters:  [{ name: 'Scene (*.pro3d)', extensions: ['pro3d'] }] }).then(result => {top.aardvark.processEvent('__ID__', 'onsave', result.filePath);});"

            let saveSceneDialog (m:AdaptiveModel) = 
                adaptive {
                    let! path = m.scene.scenePath
                    return 
                        match path with
                        | Some p ->
                            div [ clazz "ui inverted item"; onMouseClick (fun _ -> SaveScene p)] [text "Save"]
                        | None ->
                            div [
                                clazz "ui inverted item"
                                Dialogs.onSaveFile SaveScene
                                clientEvent "onclick" jsSaveSceneDialog
                            ] [ text "Save" ]
                }

            let jsOpenSceneDialog = "top.aardvark.dialog.showOpenDialog({ title:'Open scene', filters: [{ name: 'Scene (*.pro3d, *.scn)', extensions: ['pro3d','scn']},], properties: ['openFile']}).then(result => {top.aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});"

            [
                text "Scene" 
                i [clazz "dropdown icon"] []
                div [ clazz "menu"] [
                    //save scene
                    Incremental.div AttributeMap.empty (AList.ofAValSingle (saveSceneDialog m))

                    //save scene as
                    div [ 
                        clazz "ui inverted item"; Dialogs.onSaveFile SaveAs;
                        clientEvent "onclick" jsSaveSceneDialog
                    ] [
                        text "Save as"
                    ]

                    //load scene
                    div [ 
                        clazz "ui inverted item"
                        Dialogs.onChooseFiles(fun x -> 
                            match (x |> List.tryHead) with 
                            | Some y -> LoadScene y 
                            | None -> NoAction "no scene selected"
                        )

                        clientEvent "onclick" jsOpenSceneDialog
                    ] [      
                        text "Open"
                    ]

                    //new scene
                    div [ clazz "ui inverted item"; onMouseClick (fun _ -> NewScene)] [
                        text "New"
                    ]

                    //recent scenes
                    div [ clazz "ui inverted item" ] [
                        onBoot """$('#__ID__').popup({inline:true,hoverable:true, position   : 'right center'});""" (
                            text "Recent"
                        )
                
                        div [clazz "ui flowing popup bottom left transition hidden"] [
                            Incremental.div (AttributeMap.ofList [clazz "ui link list"]) (
                                alist {
                                    let! recentScenes = m.recent.recentScenes                                    
                                    let last10Scenes =
                                        if recentScenes.Length > 10 then
                                            recentScenes |> List.take 10
                                        else
                                            recentScenes
        
                                    for s in last10Scenes do
                                        yield a [clazz "item inverted"; onClick (fun _ -> LoadScene s.path)] [
                                             span [style "color:black"] [Incremental.text (AVal.constant s.name)]
                                        ]                                    
                                } 
                            )
                        ] 
                    ] 
                ]
            ]        
        
        let fixAllBrokenPaths =
            let jsLocateSurfacesDialog = 
                "top.aardvark.dialog.showOpenDialog({title:'Select directory to locate OPCs', filters: [{ name: 'OPC (directories)'}], properties: ['openDirectory']}).then(result => {top.aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});"

            let ui = 
                alist {
                    yield
                        div [ 
                            clazz "ui item";
                            Dialogs.onChooseFiles  SurfaceAppAction.ChangeImportDirectories;
                            clientEvent "onclick" jsLocateSurfacesDialog 
                        ] [
                            text "Locate Surfaces"
                        ]
                }
        
            Incremental.div(AttributeMap.Empty) ui |> UI.map SurfaceActions   
            
        let fixAllBrokenOBJPaths =
            let jsLocateOBJDialog = 
                "top.aardvark.dialog.showOpenDialog({title:'Select directory to locate OBJs', filters: [{ name: 'OBJs (*.obj)', extensions: ['obj']}], properties: ['openFile']}).then(result => {top.aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});"

            let ui = 
                alist {
                    yield
                        div [ 
                            clazz "ui item";
                            Dialogs.onChooseFiles  SurfaceAppAction.ChangeOBJImportDirectories;
                            clientEvent "onclick" jsLocateOBJDialog 
                        ] [
                            text "Locate OBJ Surfaces"
                        ]
                }
        
            Incremental.div(AttributeMap.Empty) ui |> UI.map SurfaceActions      

        let fixAllBrokenSOPaths =
            let jsLocateSODialog = 
                "top.aardvark.dialog.showOpenDialog({title:'Select directory to locate Scene Objects', filters: [{ name: 'OBJ (*.obj)', extensions: ['obj']}, { name: 'DAE (*.dae)', extensions: ['dae']}], properties: ['openFile', 'multiSelections']}).then(result => {top.aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});"

            let ui = 
                alist {
                    yield
                        div [ 
                            clazz "ui item";
                            Dialogs.onChooseFiles  SceneObjectAction.ChangeSOImportDirectories;
                            clientEvent "onclick" jsLocateSODialog 
                        ] [
                            text "Locate Scene Objects"
                        ]
                }
        
            Incremental.div(AttributeMap.Empty) ui |> UI.map SceneObjectsMessage      
            
        let jsOpenAnnotationFileDialog = 
            "top.aardvark.dialog.showOpenDialog({ title: 'Import Annotations', filters: [{ name: 'Annotations (*.ann)', extensions: ['ann']},], properties: ['openFile']}).then(result => {top.aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});"

        let jsExportAnnotationsFileDialog = 
            "top.aardvark.dialog.showSaveDialog({ title: 'Save Annotations as', filters:  [{ name: 'Annotations (*.pro3d.ann)', extensions: ['pro3d.ann'] }] }).then(result => {top.aardvark.processEvent('__ID__', 'onsave', result.filePath);});"

        // Every data export lives in the export window now; only the native
        // round-trip format stays here, since it has no settings. The automatic
        // GeoJSON stream is armed from the window too (its "Continuous GeoJSON"
        // file type) and switched off again in the config panel.
        let annotationMenu : DomNode<ViewerAction> =
            let drawingItem attributes children =
                div attributes children |> UI.map DrawingMessage

            div [ clazz "ui dropdown item"] [
                text "Annotations"
                i [clazz "dropdown icon"] []
                div [ clazz "menu"] [
                    drawingItem [
                        clazz "ui inverted item"
                        Dialogs.onChooseFiles AddAnnotations
                        clientEvent "onclick" jsOpenAnnotationFileDialog
                    ] [
                        text "Import Directory"
                    ]
                    drawingItem [
                        clazz "ui inverted item"; onMouseClick (fun _ -> Clear)
                    ] [
                        text "Clear"
                    ]
                    div [
                        clazz "ui inverted item"
                        onClick (fun _ -> AnnotationExportMessage AnnotationExportAction.Open)
                    ] [
                        text "Export..."
                    ]
                    drawingItem [
                        clazz "ui inverted item"
                        Dialogs.onSaveFile ExportAsAnnotations
                        clientEvent "onclick" jsExportAnnotationsFileDialog
                    ] [
                        text "Save as 'PRo3D' annotations (*.pro3d.ann)"
                    ]
                ]
            ]

        // Checkbox-style menu item bound to a single bool flag on
        // `m.userPreferences`. Click toggles the flag — the update handler
        // dispatches SetUserPreferences which both updates the model and
        // writes the JSON file under %APPDATA%/Pro3D.
        let prefToggle (label : string)
                       (getter : UserPreferences -> bool)
                       (setter : bool -> UserPreferences -> UserPreferences)
                       (m : AdaptiveModel) =
            let iconAttrs =
                amap {
                    let! prefs = m.userPreferences
                    yield clazz (if getter prefs then "check square outline icon" else "square outline icon")
                } |> AttributeMap.ofAMap

            div [ clazz "ui item"
                  onClick (fun _ ->
                      let prefs = AVal.force m.userPreferences
                      SetUserPreferences (setter (not (getter prefs)) prefs)) ] [
                Incremental.i iconAttrs AList.empty
                text (" " + label)
            ]

        /// Load SPICE kernel's file dialog and message: the main menu entry and the
        /// button next to the Reference System dropdown.
        let private jsLoadSpice = "top.aardvark.dialog.showOpenDialog({title:'Load SPICE kernel' , filters: [{ name: 'SPICE Kernel (*.spk, *.pck, *.ik, *.ck, *.tm)', extensions: ['spk','pck','ik','ck','tm']},], properties: ['openFile']}).then(result => {top.aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});"
        let private loadSpiceKernel (paths : list<string>) =
            match paths with
            | [p] -> ViewerAction.GisAppMessage (GisAppAction.SetSpiceKernel p)
            | _ -> ViewerAction.Nop

        /// Keeps every list of the main (top-left) menu inside the window: on hover, each submenu
        /// on the path from the hovered element up to the menu root gets a max-height of the
        /// space left below where it opens (below the root button for the root's own menu,
        /// top-aligned with its item for nested ones) and the class `pro3d-menu-scroll`, which makes it
        /// scroll with an always-visible scrollbar when it is longer (semui-overrides.css).
        /// Only leaf menus are capped: scrolling a menu that holds further submenus or popups
        /// (the root menu, Scene with its Recent popup, Layout with Reopen Panel) would clip them, since
        /// `overflow` other than `visible` clips absolutely positioned children. Those menus are short.
        let private fitMenusToWindow =
            "var root = this; var it = event.target.closest('.dropdown.item'); " +
            "while (it && root.contains(it)) { " +
            "var m = it.querySelector(':scope > .menu'); " +
            "if (m && !m.querySelector('.dropdown, .popup')) { " +
            "var r = it.getBoundingClientRect(); " +
            "var top = it === root ? r.bottom : r.top; " +
            "m.style.maxHeight = Math.max(120, window.innerHeight - top - 8) + 'px'; " +
            "m.classList.add('pro3d-menu-scroll'); } " +
            "it = it.parentElement && it.parentElement.closest('.dropdown.item'); }"

        let menu (m : AdaptiveModel) =
            let subMenu name menuItems =
                div [ clazz "ui dropdown item"] [
                  text name
                  i [clazz "dropdown icon"] [] 
                  div [ clazz "menu"] menuItems
                ]           
            let menuItem name action =
                div [ 
                    clazz "ui inverted item"
                    onClick (fun _ -> action)
                ] [
                    text name
                ]
                    

            div [clazz "menu-bar"] [
                // menu
                div [ clazz "ui top menu"; style "z-index: 10000; padding:0px; margin:0px"] [
                    onBoot "$('#__ID__').dropdown('on', 'hover');" (
                        div [ clazz "ui dropdown item"; style "padding:0px 5px"; clientEvent "onmouseover" fitMenusToWindow ] [
                            i [clazz "large sidebar icon"; style "margin:0px 2px"] []
                            
                            div [ clazz "ui menu"] [
            
                                //import surfaces
                                div [ clazz "ui dropdown item"; style "width: 150px"] importSurface
                            
                                //scene menu
                                div [ clazz "ui dropdown item"] (scene m)
                            
                                //annotations menu
                                annotationMenu;   
                                LayoutApp.UI.menu m.layout |> UI.map LayoutMessage
                                
                                //scene objects
                                div [ clazz "ui dropdown item"; style "width: 150px"] importSCeneObject
                                                            
                                //Extras Menu
                                div [ clazz "ui dropdown item"] [
                                    text "Extras"
                                    i [clazz "dropdown icon"] [] 
                                    div [ clazz "menu"] [
                                        //fixes all broken surface import paths
                                        fixAllBrokenPaths
                                        //fixes all broken obj import paths
                                        fixAllBrokenOBJPaths
                                        //fixes all broken scene obj paths
                                        fixAllBrokenSOPaths

                                        let jsOpenOldAnnotationsFileDialogue = "top.aardvark.dialog.showOpenDialog({title:'Import legacy annotations from PRo3D 1.0' , filters: [{ name: 'Annotations (*.xml)', extensions: ['xml']},], properties: ['openFile']}).then(result => {top.aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});"

                                        div [ clazz "ui item";
                                            Dialogs.onChooseFiles ImportPRo3Dv1Annotations;
                                            clientEvent "onclick" jsOpenOldAnnotationsFileDialogue ] [
                                            text "Import v1 Annotations (*.xml)"
                                        ]

                                        // SBMT structure files: real fixtures sometimes have no extension
                                        // (e.g. boulder catalogs) so the filter is wide. Frame is hardcoded
                                        // to DIMORPHOS_SHM in the handler -- see plans/archive/sbmtImport.md.
                                        let jsOpenSbmtFileDialogue = "top.aardvark.dialog.showOpenDialog({title:'Import SBMT annotations', filters: [{ name: 'SBMT structure files', extensions: ['txt', '*']}], properties: ['openFile', 'multiSelections']}).then(result => {top.aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});"

                                        div [ clazz "ui item";
                                            Dialogs.onChooseFiles ImportSbmtAnnotations;
                                            clientEvent "onclick" jsOpenSbmtFileDialogue ] [
                                            text "Import SBMT Annotations"
                                        ]

                                        // polygon CSVs in the body-fixed frame (docs/PolygonCsvImport.md):
                                        // opens the import window, which has the options and the file dialog
                                        div [ clazz "ui item";
                                            onClick (fun _ -> PolygonImportMessage PolygonImportAction.ShowImportWindow) ] [
                                            text "Import Polygons / Points (*.csv)..."
                                        ]

                                        let jsImportTraverseDialog = "top.aardvark.dialog.showOpenDialog({title:'Import Traverse files' , filters: [{ name: 'Traverses (*.json)', extensions: ['json']},], properties: ['openFile', 'multiSelections']}).then(result => {top.aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});"

                                        div [ clazz "ui item"; Dialogs.onChooseFiles ImportTraverse; clientEvent "onclick" jsImportTraverseDialog ] [
                                            text "Import Traverses (*.json)"
                                        ]
                                        //div [ clazz "ui item";
                                        //    Dialogs.onChooseFiles ImportSurfaceTrafo;
                                        //    clientEvent "onclick" ("top.aardvark.processEvent('__ID__', 'onchoose', top.aardvark.dialog.showOpenDialog({filters: [{ name: 'xml', extensions: ['xml']},],properties: ['openFile']}));") ] [
                                        //    text "Import Surface Trafos"
                                        //]
                                        //div [ clazz "ui item";
                                        //    Dialogs.onChooseFiles ImportRoverPlacement;
                                        //    clientEvent "onclick" ("top.aardvark.processEvent('__ID__', 'onchoose', top.aardvark.dialog.showOpenDialog({properties: ['openFile']}));") ] [
                                        //    text "Rover Placement"
                                        //]
                                        
                                        div [ clazz "ui item"; 
                                            clientEvent "onclick" (sprintf "aardvark.electron.shell.openPath('%s')" (Config.configPath.Replace("\\","\\\\")))] [
                                            text "Open Configuration Folder"
                                        ]

                                        div [ clazz "ui item"; 
                                            clientEvent "onclick" "aardvark.electron.shell.openExternal('https://github.com/pro3d-space/PRo3D/blob/develop/CREDITS.MD')"] [
                                            text "3rd Party Licences"
                                        ]


                                        let jsOpenPose = "top.aardvark.dialog.showOpenDialog({title:'Import Pose File' , filters: [{ name: 'Pose Data (*.json)', extensions: ['json']},], properties: ['openFile']}).then(result => {top.aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});"
                                        div [ clazz "ui item"; Dialogs.onChooseFiles ViewerAction.LoadPoseDefinitionFile; clientEvent "onclick" jsOpenPose ] [
                                            text "Load Pose Definition File"
                                        ]


                                        div [ clazz "ui item"; Dialogs.onChooseFiles loadSpiceKernel; clientEvent "onclick" jsLoadSpice ] [
                                            text "Load SPICE kernel"
                                        ]


                                        // SP: remove code if loading of projected images does work
                                        let jsImportImages = "top.aardvark.dialog.showOpenDialog({tile: 'Select directory to import images from', filters: [{ name: 'OPC (directories)'}], properties: ['openDirectory']}).then(result => {top.aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});"
                                        div [ clazz "ui item"; Dialogs.onChooseFiles (function [p] -> ViewerAction.GisAppMessage (GisAppAction.ProjectedImageListMessage (ProjectedImageListApp.loadDirMessage p)) | _ -> ViewerAction.Nop); clientEvent "onclick" jsImportImages ] [
                                            text "Load Image Projections"
                                        ]

                                        

                                        //menuItem "Create Pose File from SBookmarks" SBookmarksToPoseDefinition // for debugging
                                        div [clazz "ui item"; clientEvent "onclick" "aardvark.showReportDialog?.()"] [ // server-mode (i.e. deploy version) only
                                            text "Report Issue"
                                        ]
                                        div [clazz "ui item"; clientEvent "onclick" "aardvark.showLogViewer?.()"] [ // server-mode (i.e. deploy version) only
                                            text "View Log"
                                        ]
                                        a [style "visibility:hidden"; clazz "invisibleCrashButton"] []

                                        //let jsImportTrafosDialog = "top.aardvark.dialog.showOpenDialog({title:'Import Transformation files' , filters: [{ name: 'Trafos (*.json)', extensions: ['json']},], properties: ['openFile']}).then(result => {top.aardvark.processEvent('__ID__', 'onchoose', result.filePaths);});"

                                        //div [ clazz "ui item"; Dialogs.onChooseFiles ImportTrafo; clientEvent "onclick" jsImportTrafosDialog ] [
                                        //    text "Import Transformation (*.json)"
                                        //]

                                        //div [clazz "ui item"; onClick (fun _ ->  ViewerAction.Nop)] [
                                        //    text "Send Crash Report"
                                        //    a [attribute "href" "mailto:hs@pro3d.com?attach=C:\\Program Files (x86)\\ProcessExplorer\\procexp64.exe"] [text "go"]
                                        //]
                                    ]
                                ]

                                // Preferences: per-computer settings persisted to
                                // %APPDATA%/Pro3D/userPreferences.json. NOT part of
                                // the scene file or any bookmark.
                                div [ clazz "ui dropdown item"] [
                                    text "Preferences"
                                    i [clazz "dropdown icon"] []
                                    div [ clazz "menu"] [
                                        div [clazz "header"; style "padding: 6px 10px; color: black; font-weight: bold"] [
                                            text "MapView controls"
                                        ]
                                        prefToggle "Invert W / S (forward-back)"
                                            (fun p -> p.mapInvertForward)
                                            (fun b p -> { p with mapInvertForward = b })
                                            m
                                        prefToggle "Invert A / D (strafe)"
                                            (fun p -> p.mapInvertStrafe)
                                            (fun b p -> { p with mapInvertStrafe = b })
                                            m
                                    ]
                                ]
                            ]
                        ]
                    )
                ]
            ]
        
        /// The Transformations model of the single selected surface, or None when nothing
        /// is selected (or the selection no longer exists in the group tree). Same lookup
        /// `SurfaceApp.viewTranslationTools` does for the Transformations panel.
        let private selectedSurfaceTransformation (m : AdaptiveModel) =
            adaptive {
                let! guid = m.scene.surfacesModel.surfaces.singleSelectLeaf
                match guid with
                | None -> return None
                | Some id ->
                    let! exists = (m.scene.surfacesModel.surfaces.flat |> AMap.keys) |> ASet.contains id
                    if not exists then return None
                    else
                        let! leaf = m.scene.surfacesModel.surfaces.flat |> AMap.find id
                        match leaf with
                        | AdaptiveSurfaces surf -> return Some surf.transformation
                        | _ -> return None
            }

        let dynamicTopMenu (m:AdaptiveModel) =
            adaptive {
                let! interaction = m.interaction
                match interaction with
                | Interactions.DrawAnnotation ->
                    return Drawing.UI.viewAnnotationToolsHorizontal Config.colorPaletteStore m.scene.referenceSystem.planet m.drawing |> UI.map DrawingMessage
                | Interactions.PlaceRover ->
                    return ViewPlanApp.UI.viewSelectRover m.scene.viewPlans.roverModel |> UI.map RoverMessage
                | Interactions.PlaceCoordinateSystem -> 
                    let measurementTooltip = "Measurement to adapt the size of the axis gizmo"
                    let visibilityTooltip = "Toggle visibility of axis gizmo"
                    return Html.Layout.horizontal [
                        Html.Layout.boxH [ Html.SemUi.dropDown' m.scene.referenceSystem.scaleChart m.scene.referenceSystem.selectedScale ReferenceSystemAction.SetScale id ] |> UI.wrapToolTip DataPosition.Bottom measurementTooltip
                        Html.Layout.boxH [ GuiEx.iconToggle m.scene.referenceSystem.isVisible "unhide icon" "hide icon" ReferenceSystemAction.ToggleVisible  ] |> UI.wrapToolTip DataPosition.Bottom visibilityTooltip                     
                        ] |> UI.map ReferenceSystemMessage 
                | Interactions.PickSurfaceRefSys ->
                    // Mirrors the Place Coordinate System row: a unit dropdown sizing the
                    // cross, and an eye toggling it. Both act on the selected surface's
                    // Transformations, so with nothing selected they render greyed and
                    // inert rather than vanishing - the row keeps its shape either way.
                    let measurementTooltip = "Measurement to adapt the size of the surface reference system"
                    let visibilityTooltip  = "Toggle visibility of the surface reference system"
                    let! trafo = selectedSurfaceTransformation m

                    let sizeInMetres, isVisible =
                        match trafo with
                        | Some t -> t.refSysSize.value, t.showTrafoRefSys
                        | None   -> AVal.constant 0.0, AVal.constant false

                    // `refSysSize` is metres, the chart is the same unit list the global
                    // reference system uses. Convert with the same `scaleToSize`; a size
                    // typed into the Transformations panel that matches no entry shows as
                    // the nearest one.
                    let selectedScale =
                        (sizeInMetres, m.scene.referenceSystem.scaleChart |> AList.toAVal)
                        ||> AVal.map2 (fun size chart ->
                            chart
                            |> IndexList.toList
                            |> List.sortBy (fun label -> abs (PRo3D.Core.Sg.scaleToSize label - size))
                            |> List.tryHead
                            |> Option.defaultValue "2m")

                    let row =
                        Html.Layout.horizontal [
                            Html.Layout.boxH [
                                Html.SemUi.dropDown' m.scene.referenceSystem.scaleChart selectedScale
                                    (fun label ->
                                        TransformationApp.Action.SetRefSysSize
                                            (Numeric.Action.SetValue (PRo3D.Core.Sg.scaleToSize label))) id
                            ] |> UI.wrapToolTip DataPosition.Bottom measurementTooltip
                            Html.Layout.boxH [
                                GuiEx.iconToggle isVisible "unhide icon" "hide icon"
                                    TransformationApp.Action.ToggleRefSysVisible
                            ] |> UI.wrapToolTip DataPosition.Bottom visibilityTooltip
                        ] |> UI.map (SurfaceAppAction.TranslationMessage >> SurfaceActions)

                    match trafo with
                    | Some _ -> return row
                    | None ->
                        return div [ style "opacity:0.45; pointer-events:none"
                                     attribute "title" "select a surface to change its reference system" ] [ row ]
                | Interactions.PickAnnotation ->
                     return Html.Layout.horizontal [
                        Html.Layout.boxH [text "eps.:"]
                        Html.Layout.boxH [
                            Numeric.view' [InputBox] m.scene.config.pickingTolerance |> UI.map (fun x -> (ConfigProperties.Action.SetPickingTolerance x) |> ConfigPropertiesMessage)] 
                     ]
                | Interactions.PlaceScaleBar ->
                    return ScaleBarsDrawing.UI.viewScaleBarToolsHorizontal m.scaleBarsDrawing |> UI.map ScaleBarsDrawingMessage
                | Interactions.PickPivotPoint ->
                    return Html.Layout.horizontal [
                        Html.Layout.boxH [text "for:"]
                        Html.Layout.boxH [ Html.Layout.boxH [ Html.SemUi.dropDown m.pivotType SetPivotType ] ]
                     ]
                | _ -> 
                  return div [] []
            }
            
        let style' = "color: white; font-family: Roboto Mono"

        /// The scene's file name, right-aligned in the main row: the one item of the row that
        /// gives way. A long name is cut with an ellipsis (the whole path is its tooltip)
        /// instead of pushing the row wider than the window - it used to scroll the whole
        /// page sideways and take the scene name out of view below ~1400 px.
        let scenepath (m:AdaptiveModel) =
            Incremental.div (AttributeMap.ofList [clazz "pro3d-scene-name"]) (
                alist {
                    let! scenePath = m.scene.scenePath
                    match scenePath with
                    | Some p ->
                        yield
                            i [clazz "large folder icon" ; clientEvent "onclick" (Electron.showItemInFolder p)] []
                            |> UI.wrapToolTip DataPosition.Bottom "open folder"
                        yield span [clazz "pro3d-scene-name-text"; attribute "title" p] [text (Path.GetFileName p)]
                    | None ->
                        yield span [clazz "pro3d-scene-name-text"] [text "*new scene"]
                }
            )

        /// Memory diagnostics, folded into a short chip left of the scene name: the process
        /// size, and on hover a panel with what the picking caches hold against their budget
        /// and the managed heap. More diagnostics go into that panel, not onto the screen.
        ///
        /// Client side for the same reason as `busyOverlay`: the caches are not model state,
        /// and the numbers matter most while a cold load blocks the update thread - the boot
        /// script polls `/memory`, and the panel opens on CSS :hover, so both keep working
        /// while the server is frozen. See docs/MemoryStatus.md.
        ///
        /// `None` with `-nomemory`: then nothing is emitted at all, and the scene name keeps
        /// the right edge. Read when the page is built, after `Program.fs` applied the flag.
        let memoryChip () : Option<DomNode<'msg>> =
            if not Config.memoryStatus then None
            else
                onBoot "startMemoryStatus('__ID__');" (
                    div [clazz "item topmenu pro3d-memory"] [
                        i [clazz "microchip icon"] []
                        span [clazz "pro3d-memory-short"] [text "…"]
                        div [clazz "pro3d-memory-details"] []
                    ])
                |> Some
            
        /// How the hint lines below name the gesture that runs the active tool. Direct
        /// Tool Mode puts the tool on a plain left click, so the modifier must drop out
        /// of the text or every hint reads wrong.
        let private clickGesture (directToolMode : bool) =
            if directToolMode then "Click"
            else
                let ctrl = if RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.OSX) then "CMD" else "CTRL"
                sprintf "%s+click" ctrl

        let interactionText (directToolMode : bool) (i : Interactions) =
            let click = clickGesture directToolMode
            match i with
            | Interactions.PickExploreCenter     -> sprintf "%s to place arcball center" click
            | Interactions.PlaceCoordinateSystem -> sprintf "%s to place coordinate cross" click
            | Interactions.DrawAnnotation        -> sprintf "%s to pick point on surface" click
            | Interactions.PickAnnotation        ->
                // the drag gesture is armed exactly like the click (docs/AnnotationBoxSelection.md)
                let drag = click.Replace("click", "drag").Replace("Click", "Drag")
                sprintf "%s on annotation to select, %s to box-select (+SHIFT add, +ALT toggle)" click drag
            | Interactions.CutAnnotation         -> sprintf "%s to draw separating polyline" click
            | Interactions.PickSurface           -> sprintf "%s on surface to select" click
            | Interactions.PlaceRover            -> sprintf "%s to (1) place rover and (2) pick lookat" click
            | Interactions.TrafoControls         -> "not implemented"
            | Interactions.PlaceSurface          -> "not implemented"
            | Interactions.PlaceScaleBar         -> sprintf "%s to place scale bar" click
            | Interactions.PlaceSceneObject      -> sprintf "%s to place scene object" click
            | Interactions.PickPivotPoint        -> sprintf "%s to place pivot point" click
            | Interactions.PickSurfaceRefSys     -> sprintf "%s to place additional reference system for selected surface" click
            | Interactions.SelectArea            -> sprintf "%s to place a comparison area, +/- to resize, ENTER to finish, T to flip the surfaces" click
            | Interactions.PickStacPoint         -> sprintf "%s to search the catalog for images of that point, or hold CTRL and move to search continuously" click
            //| Interactions.PickLinking           -> "CTRL+click to place point on surface"
            | _ -> ""

        /// As interactionText, but also reflects whether a control point is currently in hand.
        /// Click-to-grab has no drag affordance to feel out, so the hint line is most of what makes
        /// the gesture discoverable.
        ///
        /// `ellipse` is the stored shape when the annotation being edited is a three-point ellipse:
        /// its four handles do different things, so the line names them by the colours they are
        /// drawn in (EllipseEditColors) and gives the axis lengths they change. `grabbedIndex` is
        /// the handle in hand, or -1.
        let interactionTextWithState (directToolMode : bool) (i : Interactions) (grabbedIndex : int) (ellipse : Option<EllipticAnnotationResult>) =
            let click = clickGesture directToolMode
            let grabbed = grabbedIndex >= 0
            let colors = PackedRendering.EllipseEditColors.majorName, PackedRendering.EllipseEditColors.minorName
            match i, ellipse with
            | Interactions.EditAnnotation, Some r ->
                let major = 2.0 * r.semiMajorAxis.Length
                let minor = 2.0 * r.semiMinorAxis.Length
                match grabbedIndex with
                | 0 | 1 -> sprintf "%s to drop this end of the major axis (%.2f m) - the opposite end stays, the minor axis keeps its length; ESC to cancel" click major
                | 2 | 3 -> sprintf "%s to set the minor axis (%.2f m) - it stays at right angles to the major axis; ESC to cancel" click minor
                | EllipseEdit.CentreHandle -> sprintf "%s to move the ellipse here - axes kept, fitted to the terrain there on drop; ESC to cancel" click
                | _ -> sprintf "%s a handle to move it: %s = major axis (%.2f m), %s = minor axis (%.2f m), %s = centre (moves the whole ellipse)" click (fst colors) major (snd colors) minor PackedRendering.EllipseEditColors.centreName
            | _ ->
            match i with
            | Interactions.EditAnnotation when grabbed -> sprintf "%s to drop the point, ESC to cancel" click
            | Interactions.EditAnnotation -> sprintf "%s a vertex of the selected annotation to move it, its line to add one, a grey sample dot to make it a vertex" click
            | Interactions.AssignUnit -> sprintf "%s or drag across units of the active map to give them the active unit, Alt+%s to pick a unit" click click
            | _ -> interactionText directToolMode i

        let interactionTooltip (i : Interactions) : string =
            match i with 
            | Interactions.PickExploreCenter     -> "Pick the camera pivot point if ArcBall navigation is activated."
            | Interactions.PlaceCoordinateSystem -> "Pick a point on the surface and choose a unit of measurement to adapt the size of the axis gizmo."
            | Interactions.PickSurfaceRefSys     -> "Pick a point on the selected surface to give it its own reference system, and choose a unit of measurement to adapt the size of its cross."
            | Interactions.DrawAnnotation        -> "Choose an annotation mode to draw an annotation on a surface."
            | Interactions.PlaceRover            -> "Select a rover model in the rover menu."
            | Interactions.PickAnnotation        -> "Select an annotation in the main view. The selected annotation will be highlighted green."
            | Interactions.EditAnnotation        -> "Move the vertices of the selected annotation. Its control points appear as handles; click one to pick it up, move the cursor over the surface and click again to put it down. Click its line to add a point there; near the cursor its terrain samples show as grey dots, and clicking one makes it a vertex where it is. Clicking another annotation selects it."
            | Interactions.AssignUnit            -> "Geological maps: click a unit of the active map to give it the active legend unit (Geological Maps panel), or drag across several. Alt+click makes the unit under the cursor the active one."
            | Interactions.PickSurface           -> "Select a surface in the main view. The selected surface will be highlighted green."
            | Interactions.SelectArea            -> "Place areas for the Comparison panel (Surface Comparison dashboard). Pick both surfaces there, then press Update Measurements to colour each area by the distance between them."
            | Interactions.PlaceScaleBar         -> ""
            | Interactions.PlaceSceneObject      -> ""
            | Interactions.PickPivotPoint        -> ""
            | Interactions.PickStacPoint         -> "Find the catalog images that show a point: click the surface, or hold Ctrl and move over it. The results, time range and sun incidence filter are in the Projected Images panel, Images tab, under Image Search (STAC)."
            | _ -> ""

        /// Display name of the selected tool, shown as the secondary-toolbar chip. Covers
        /// exactly the interactions reachable from the tool strip (`Gui.ToolStrip.view`);
        /// hidden interactions fall back to the generic label.
        let interactionName (i : Interactions) : string =
            match i with
            | Interactions.DrawAnnotation        -> "Draw Annotation"
            | Interactions.PickAnnotation        -> "Select Annotation"
            | Interactions.CutAnnotation         -> "Cut Annotation"
            | Interactions.EditAnnotation        -> "Edit Annotation"
            | Interactions.AssignUnit            -> "Assign Unit"
            | Interactions.PickSurface           -> "Select Surface"
            | Interactions.SelectArea            -> "Comparison Area"
            | Interactions.PlaceRover            -> "Place Rover"
            | Interactions.PickDistancePoint     -> "Place Distance Point"
            | Interactions.PlaceSceneObject      -> "Place Scene Object"
            | Interactions.PlaceScaleBar         -> "Place Scalebar"
            | Interactions.PickPivotPoint        -> "Pick Pivot Point"
            | Interactions.PlaceCoordinateSystem -> "Place Coordinate System"
            | Interactions.PickSurfaceRefSys     -> "Place Surface Reference System"
            | Interactions.PickExploreCenter     -> "Pick Explore Center"
            | Interactions.PickStacPoint         -> "Image Search"
            | _                                  -> "Tool Settings"

        let directToolModeTooltip =
            "Direct Tool Mode: the active tool runs on the left mouse button, no Ctrl needed. \
             Middle button pans, right button orbits, wheel zooms. Hold Ctrl to orbit with the \
             left button as well."

        /// Load SPICE kernel (as in the main menu) with the loaded kernel next to it, styled
        /// like the Projected Images panel's "Import Directory" box: a subtle box the button
        /// sits on, so the label reads as the button's extension. The label shows the
        /// kernel's file name (the tooltip the whole path) and its state: a green check, or a
        /// red mark when it failed to load.
        let private spiceKernelButton (model : AdaptiveModel) =
            let kernelState =
                adaptive {
                    let! kernel = model.scene.gisApp.spiceKernel
                    let! ok = model.scene.gisApp.spiceKernelLoadSuccess
                    return kernel |> Option.map (fun k -> k.FullPath, ok)
                }
            let labelAttributes =
                amap {
                    yield style "flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap"
                    let! state = kernelState
                    match state with
                    | Some (path, true) -> yield attribute "title" (sprintf "SPICE kernel loaded: %s" path)
                    | Some (path, false) -> yield attribute "title" (sprintf "SPICE kernel could not be loaded: %s (see the log). The kernels loaded before stay in use; at startup that is the built-in default pck00010.tpc" path)
                    // without --defaultSpiceKernel or a kernel loaded here, CooTransformation.initCooTrafo
                    // loads its bundled planetary-constants kernel (pck00010.tpc) at startup
                    | None -> yield attribute "title" "Built-in default kernel pck00010.tpc (planet radii and orientations). It has no spacecraft or mission data: load a mission kernel for image projection and the GIS View"
                } |> AttributeMap.ofAMap
            let label =
                alist {
                    let! state = kernelState
                    match state with
                    | Some (path, ok) ->
                        yield text (System.IO.Path.GetFileName path)
                        if not ok then yield span [style "margin-left: 4px; color: #db2828"] [text "(failed)"]
                    | None ->
                        yield span [style "font-style: italic; opacity: 0.7"] [text "default (pck00010.tpc)"]
                }
            let icon =
                alist {
                    let! state = kernelState
                    match state with
                    | Some (_, true) -> yield i [clazz "green check icon"; style "margin: 0"] []
                    | Some (_, false) -> yield i [clazz "red exclamation triangle icon"; style "margin: 0"] []
                    | None -> ()
                }
            div [style "display: flex; align-items: center; gap: 6px; max-width: 280px; padding-right: 6px; border: 1px solid rgba(255,255,255,0.15); border-radius: .28571429rem; background: rgba(255,255,255,0.03)"] [
                button [clazz "ui mini button"
                        style "flex-shrink: 0; margin: -1px 0 -1px -1px"
                        attribute "title" "Load a SPICE kernel (meta-kernel .tm or a single kernel file)"
                        Dialogs.onChooseFiles loadSpiceKernel
                        clientEvent "onclick" jsLoadSpice] [
                    text "Load SPICE kernel"
                ]
                Incremental.div labelAttributes label
                Incremental.span (AttributeMap.ofList [style "flex-shrink: 0"]) icon
            ]

        let topMenuItems (model : AdaptiveModel) = [
            div [style "font-weight: bold;margin-left: 1px; margin-right:1px"]
                [Incremental.text (LayoutApp.displayName model.layout |> AVal.map (sprintf "Layout: %s"))]

            // The navigation-mode and interaction selectors live in the vertical tool
            // strip overlaid on the right edge of the render view (Gui.ToolStrip), and
            // the ctrl-click hint for the selected tool sits at the far end of the
            // secondary toolbar row - see `secondaryToolbarRow` below.

            // the SPICE kernel sits with the reference system: the planet decides the
            // body, the kernel whether its positions and times can be resolved
            Html.Layout.horizontal [
                Html.Layout.boxH [ div [style "font-weight:bold"] [text "Reference System:"] ]
                Html.Layout.boxH [ Html.SemUi.dropDown model.scene.referenceSystem.planet ReferenceSystemAction.SetPlanet ] |> UI.map ReferenceSystemMessage
                Html.Layout.boxH [ spiceKernelButton model ]
            ]
        ]

        // The secondary toolbar is always rendered (even when the active
        // interaction has no tool controls) so the dock below never jumps
        // when switching tools. `dynamicTopMenu` returns an empty div for
        // interactions without a secondary toolbar; the row height stays
        // stable thanks to the wrapping `.ui.menu`'s min-height.

        // Interactions that actually contribute controls to the secondary
        // toolbar row (i.e. `dynamicTopMenu` returns something non-empty).
        let private hasSecondaryTools (i : Interactions) =
            match i with
            | Interactions.DrawAnnotation
            | Interactions.PlaceRover
            | Interactions.PlaceCoordinateSystem
            | Interactions.PickSurfaceRefSys
            | Interactions.PickAnnotation
            | Interactions.PlaceScaleBar
            | Interactions.PickPivotPoint -> true
            | _ -> false

        let secondaryToolbarRow (m : AdaptiveModel) =
            // When the row carries no controls we drop the semantic-ui `item` class so
            // its trailing vertical divider (`:before`) is not left as a
            // stray tick; the row keeps its height via `.pro3d-topbar .ui.menu`.
            let itemAttribs =
                amap {
                    let! interaction = m.interaction
                    if hasSecondaryTools interaction
                    then yield clazz "item topmenu"
                    else yield clazz "topmenu pro3d-toolbar-empty"
                } |> AttributeMap.ofAMap

            // Row label: a white-on-colour chip in the active tool's group colour, showing
            // the selected tool's name, so the row reads as belonging to whichever icon is
            // lit in the tool strip.
            let label =
                let attribs =
                    amap {
                        let! interaction = m.interaction
                        yield clazz "pro3d-toolsettings-chip"
                        yield style (sprintf "background:%s"
                                             (ToolColors.hex (ToolColors.ofInteraction interaction)))
                    } |> AttributeMap.ofAMap
                div [clazz "item topmenu pro3d-toolsettings-label"] [
                    Incremental.div attribs (AList.ofList [
                        Incremental.text (m.interaction |> AVal.map interactionName) ])
                ]

            // Ctrl-click hint for the selected tool, flowing straight on after that tool's
            // settings. It is prose about the tool the strip has selected, so it belongs
            // with the tool's settings rather than on the main row.
            // the stored shape of the annotation being edited, when it is an editable ellipse
            let editedEllipse =
                adaptive {
                    let! interaction = m.interaction
                    if interaction <> Interactions.EditAnnotation then return None else
                    match! m.drawing.annotations.singleSelectLeaf with
                    | None -> return None
                    | Some id ->
                        match! AMap.tryFind id m.drawing.annotations.flat with
                        | Some (AdaptiveAnnotations ann) ->
                            let! geometry   = ann.geometry
                            let! projection = ann.projection
                            let! elliptic   = ann.ellipticResults
                            return if EllipseEdit.isEditable geometry projection elliptic then elliptic else None
                        | _ -> return None
                }

            let hint =
                div [clazz "item topmenu"; style "font-style:italic"] [
                    Incremental.text (
                        adaptive {
                            let! direct      = m.directToolMode
                            let! interaction = m.interaction
                            let! grab        = m.drawing.vertexGrab
                            let! ellipse     = editedEllipse
                            let grabbedIndex = match grab with Some g -> g.pointIndex | None -> -1
                            return interactionTextWithState direct interaction grabbedIndex ellipse
                        })
                ]

            // The row itself is untinted. To wash it in a toned down version of the active
            // tool's colour instead, make these attributes incremental and add
            //   background: ToolColors.rgba "0.16" (ToolColors.ofInteraction interaction)
            // (`ToolColors.rgba` is kept around for exactly that).
            // Hands the left mouse button to the active tool and moves navigation onto the
            // middle and right buttons (picking = ctrlFlag <> directToolMode). It changes
            // how every tool is used, so it sits right of the tool chip, with the tool
            // settings. See docs/DirectToolMode.md.
            let directToolMode =
                div [clazz "item topmenu"] [
                    Html.Layout.horizontal [
                        Html.Layout.boxH [ div [style "font-weight:bold"] [text "Direct Tool Mode:"] ]
                        Html.Layout.boxH [ GuiEx.iconCheckBox m.directToolMode ViewerAction.ToggleDirectToolMode ]
                    ] |> UI.wrapToolTip DataPosition.Bottom directToolModeTooltip
                ]

            div [clazz "ui menu pro3d-secondary-toolbar"; style "padding:0; margin:0"] [
                label
                directToolMode
                Incremental.div itemAttribs (AList.ofAValSingle (dynamicTopMenu m))
                hint
            ]

        let getTopMenu (m:AdaptiveModel) =
            div [clazz "pro3d-topbar"] [
                div [clazz "ui menu"; style "padding:0; margin:0"] [
                    yield (menu m)
                    for t in (topMenuItems m) do
                        yield div [clazz "item topmenu"] [t]
                    // memory chip and scene name pinned to the right edge of the main row
                    // (`margin-left:auto` on the first of them, in the flex `.ui.menu`)
                    match memoryChip () with
                    | Some chip ->
                        yield chip
                        yield div [clazz "item topmenu pro3d-scene-item"] [ scenepath m ]
                    | None ->
                        yield div [clazz "item topmenu pro3d-scene-item"; style "margin-left:auto"] [ scenepath m ]
                ]
                secondaryToolbarRow m
            ]
        
    /// Vertical icon strip overlaid on the right edge of the main render view. It replaces the
    /// navigation-mode and interaction dropdowns that used to live in the top menu.
    ///
    /// Both selections are enum-valued model fields (`navigation.navigationMode` and
    /// `interaction`), so "nothing selected" is not representable: exactly one navigation icon
    /// and exactly one tool icon is highlighted at all times. The groups below therefore cover
    /// every interaction the old dropdown offered, i.e. every `Interactions` case NOT in
    /// `Interactions.hideSet` - keep the two in sync when un-hiding an interaction, otherwise
    /// that interaction becomes unreachable and (if selected via F-key) shows no active icon.
    module ToolStrip =

        /// One strip button. `isEnabled` is only ever false for MapView without a reference
        /// body; a disabled button dispatches nothing so the model cannot enter that state.
        let private buttonAt
            (tooltipPosition : DataPosition)
            (color     : string)
            (icon      : string)
            (isActive  : aval<bool>)
            (isEnabled : aval<bool>)
            (tooltip   : string)
            (action    : 'msg) =

            let attribs =
                amap {
                    let! active  = isActive
                    let! enabled = isEnabled
                    // active and disabled are independent: MapView can be the current mode
                    // while the scene has no reference body, and it must still read as the
                    // one active navigation icon - just greyed out.
                    let cls =
                        (if active then "pro3d-tool active" else "pro3d-tool")
                        + (if enabled then "" else " disabled")
                    yield clazz cls
                    yield style (sprintf "--tool-color:%s" color)
                    if enabled then
                        yield onClick (fun _ -> action)
                } |> AttributeMap.ofAMap

            Incremental.div attribs (AList.ofList [ i [clazz (icon + " icon")] [] ])
            |> UI.wrapToolTip tooltipPosition tooltip

        let private button color icon isActive isEnabled tooltip action =
            buttonAt DataPosition.Left color icon isActive isEnabled tooltip action

        /// A strip button that shows the current choice (icon, tooltip; `filled` draws it
        /// as the active chip), with a small triangle saying it opens: a click lays the
        /// choices out to its left, in a row; picking one, or a click anywhere else,
        /// closes them. Open/closed is page state only (a class), nothing of the model.
        let private flyout (color : string) (current : aval<string * string * bool>) (choices : list<DomNode<'msg>>) =
            let mainAttribs =
                amap {
                    let! (_, tooltip, filled) = current
                    yield clazz (if filled then "pro3d-tool pro3d-flyout-main active" else "pro3d-tool pro3d-flyout-main")
                    yield style (sprintf "--tool-color:%s" color)
                    yield attribute "title" tooltip
                } |> AttributeMap.ofAMap
            let main =
                Incremental.div mainAttribs (
                    alist {
                        let! (icon, _, _) = current
                        yield i [clazz (icon + " icon")] []
                        yield i [clazz "caret left icon pro3d-flyout-caret"] []
                    })
            let boot =
                "var el = document.getElementById('__ID__');" +
                "el.addEventListener('click', function (e) {" +
                "  if (e.target.closest('.pro3d-flyout-main')) { el.classList.toggle('open'); }" +
                "  else if (e.target.closest('.pro3d-flyout-choice')) { el.classList.remove('open'); }" +
                "});" +
                "document.addEventListener('mousedown', function (e) { if (!el.contains(e.target)) { el.classList.remove('open'); } }, true);"
            onBoot boot (
                div [clazz "pro3d-flyout"] [
                    main
                    div [clazz "pro3d-flyout-choices"] (choices |> List.map (fun c -> div [clazz "pro3d-flyout-choice"] [c]))
                ])

        let private navButton (icon : string) (tooltip : string) (mode : NavigationMode)
                              (current : aval<NavigationMode>) (isEnabled : aval<bool>) =
            buttonAt DataPosition.Top (ToolColors.hex ToolColors.navigation) icon
                   (current |> AVal.map (fun x -> x = mode))
                   isEnabled
                   tooltip
                   (NavigationMessage (Navigation.Action.SetNavigationMode mode))

        /// The colour is looked up rather than passed in, so `ToolColors.ofInteraction`
        /// stays the one place that says which group a tool belongs to.
        let private toolButton (icon : string) (tooltip : string)
                               (interaction : Interactions) (current : aval<Interactions>) =
            button (ToolColors.hex (ToolColors.ofInteraction interaction)) icon
                   (current |> AVal.map (fun x -> x = interaction))
                   (AVal.constant true)
                   tooltip
                   (SetInteraction interaction)

        /// A one-shot command button - it fires an action on the current selection rather
        /// than switching the interaction mode, so it never reads as "active".
        let private actionButton (color : string) (icon : string) (tooltip : string) (action : ViewerAction) =
            button color icon (AVal.constant false) (AVal.constant true) tooltip action

        let private divider = div [clazz "pro3d-tool-divider"] []

        /// The camera modes' icon and tooltip, for the flyout and its choices.
        let private cameraIcon (mode : NavigationMode) =
            match mode with
            | NavigationMode.FreeFly -> "rocket", "Camera: Free fly - move the camera freely"
            // trailing ◎ echoes the bullseye "Pick ArcBall orbit centre" tool
            | NavigationMode.ArcBall -> "dot circle outline", "Camera: ArcBall - orbit the camera around a pivot point  ◎"
            | NavigationMode.MapView -> "map", "Camera: Map view - top down, up is north, speed scales with altitude (needs a planet)"
            | _ -> "video", "Camera"

        /// The lighting modes' icon and tooltip: the Sun / Lighting Mode of GIS View ->
        /// Settings, the same model value.
        let private lightingIcon (mode : PRo3D.ImageMapping.LightingMode) =
            match mode with
            | PRo3D.ImageMapping.LightingMode.Off -> "lightbulb outline", "Light: Off - no lighting at all"
            | PRo3D.ImageMapping.LightingMode.Headlight -> "lightbulb", "Light: Headlight - a light at the camera shows the surfaces' shape"
            | PRo3D.ImageMapping.LightingMode.SunDirect -> "sun", "Light: Sun - shaded by the real sun direction"
            | PRo3D.ImageMapping.LightingMode.SunShadow -> "cloud sun", "Light: Sun with shadows - sun shading plus cast shadows"
            | _ -> "lightbulb outline", "Light"

        let view (m : AdaptiveModel) : DomNode<ViewerAction> =
            let navMode     = m.navigation.navigationMode
            let interaction = m.interaction
            let lightingMode = m.scene.gisApp.projectedImageList.lightingMode

            // MapView orients to the planet centre with up = north, so it needs a reference
            // body. Same rule the old dropdown applied via `dropDownDisabled`.
            let mapViewEnabled =
                m.scene.referenceSystem.planet |> AVal.map (fun p -> p <> Planet.None)

            let tool icon tooltip i = toolButton icon tooltip i interaction

            // Clicks must not reach the render body underneath: it starts a camera drag /
            // selection rectangle on mousedown and opens the context menu on right click.
            // Navigation and tools sit in two separate panels with a small gap, so the
            // blue navigation group reads as distinct from the interaction tools. Both
            // panels share the button width and padding, so the icon columns line up.
            onBoot "$('#__ID__').on('mousedown mouseup click dblclick contextmenu wheel', function(e) { e.stopPropagation(); });" (
                div [clazz "pro3d-toolstrip"] [
                  // --- light and camera: one button each, showing the current mode; a click
                  // opens the choices to the left. Outside the scrolling tool panel, so the
                  // choices are not cut off by it.
                  div [clazz "pro3d-toolstrip-group pro3d-toolstrip-nav"] [
                    let lightColor = ToolColors.hex ToolColors.lighting
                    let lightButton (mode : PRo3D.ImageMapping.LightingMode) =
                        let icon, tooltip = lightingIcon mode
                        buttonAt DataPosition.Top lightColor icon
                                 (lightingMode |> AVal.map (fun x -> x = mode)) (AVal.constant true) tooltip
                                 (ViewerAction.GisAppMessage (GisAppAction.ProjectedImageListMessage (PRo3D.ImageMapping.ProjectedImageListMessage.SetLightingMode mode)))
                    flyout lightColor
                        (lightingMode |> AVal.map (fun mode ->
                            let icon, tooltip = lightingIcon mode
                            icon, tooltip + " (click to change)", mode <> PRo3D.ImageMapping.LightingMode.Off))
                        [ lightButton PRo3D.ImageMapping.LightingMode.Off
                          lightButton PRo3D.ImageMapping.LightingMode.Headlight
                          lightButton PRo3D.ImageMapping.LightingMode.SunDirect
                          lightButton PRo3D.ImageMapping.LightingMode.SunShadow ]

                    flyout (ToolColors.hex ToolColors.navigation)
                        (navMode |> AVal.map (fun mode ->
                            let icon, tooltip = cameraIcon mode
                            icon, tooltip + " (click to change)", true))
                        [ navButton (fst (cameraIcon NavigationMode.FreeFly)) (snd (cameraIcon NavigationMode.FreeFly))
                                    NavigationMode.FreeFly navMode (AVal.constant true)
                          navButton (fst (cameraIcon NavigationMode.ArcBall)) (snd (cameraIcon NavigationMode.ArcBall))
                                    NavigationMode.ArcBall navMode (AVal.constant true)
                          navButton (fst (cameraIcon NavigationMode.MapView)) (snd (cameraIcon NavigationMode.MapView))
                                    NavigationMode.MapView navMode mapViewEnabled ]
                  ]

                  // --- tool panel (scrolls when the view is short) -----------------------
                  div [clazz "pro3d-toolstrip-group pro3d-toolstrip-tools"] [
                    // --- annotations ------------------------------------------------------
                    tool "pencil"        "Draw annotation" Interactions.DrawAnnotation
                    tool "mouse pointer" "Select annotation" Interactions.PickAnnotation
                    tool "cut"           "Cut annotation - draw a stroke that cuts the selected annotation" Interactions.CutAnnotation
                    actionButton (ToolColors.hex ToolColors.annotation) "pro3d-union"
                                 "Union selected annotations (2 or more)"
                                 (ViewerAction.DrawingMessage (DrawingAction.UnionSelectedAnnotations None))
                    tool "move"          "Edit annotation - move the control points of the selected annotation" Interactions.EditAnnotation
                    tool "paint brush"   "Assign unit - click or drag across units of the active geological map" Interactions.AssignUnit

                    divider

                    // --- selection --------------------------------------------------------
                    tool "mouse pointer" "Select surface" Interactions.PickSurface
                    tool "crop"  "Comparison area - place an area for Surface Comparison" Interactions.SelectArea

                    divider

                    // --- placement --------------------------------------------------------
                    tool "pro3d-tire" "Place rover" Interactions.PlaceRover
                    tool "marker"   "Place distance point for the selected view plan" Interactions.PickDistancePoint
                    tool "cube"     "Place scene object" Interactions.PlaceSceneObject
                    tool "ruler" "Place scale bar" Interactions.PlaceScaleBar
                    tool "anchor"   "Pick pivot point for placing / transforming" Interactions.PickPivotPoint

                    divider

                    // --- reference systems & camera ---------------------------------------
                    tool "pro3d-coordinate-cross" "Place coordinate cross" Interactions.PlaceCoordinateSystem
                    tool "pro3d-surface-ref-sys" "Place an additional reference system on a surface" Interactions.PickSurfaceRefSys
                    tool "bullseye"   "Pick the ArcBall orbit centre. Press 'C' (no annotation selected) to set the pivot point to the body center" Interactions.PickExploreCenter

                    divider

                    // --- data ------------------------------------------------------------------
                    tool "search" "Image search - click the surface, or hold Ctrl and move over it, to find catalog images of that point (GIS tab: Image Search)" Interactions.PickStacPoint
                  ]
                ]
            )

    module Annotations =
      
        let viewAnnotationProperties (model : AdaptiveModel) =
            let view = (fun leaf ->
                match leaf with
                  | AdaptiveAnnotations ann -> AnnotationProperties.view Config.colorPaletteStore ann
                  | _ -> div [style "font-style:italic"] [ text "no annotation selected" ])
            
            model.drawing.annotations |> GroupsApp.viewSelected view AnnotationMessage

        // Bulk edit surface: targets the green multi-selection (selectedLeaves), which stays
        // distinct from the single-selection that drives the Properties panel. Fields bind to a
        // representative annotation but every edit is routed (write-only) to all selected.
        let viewBulkAnnotationProperties (model : AdaptiveModel) =
            let annotations = model.drawing.annotations
            adaptive {
                let! selected = annotations.selectedLeaves.Content
                let selectedList = selected |> HashSet.toList
                let count = selectedList |> List.length
                let! single = annotations.singleSelectLeaf

                // representative the fields show: the single-selected one when it is part of the
                // multi-selection, otherwise the first selected leaf (e.g. after a group Select All)
                let repId =
                    match single with
                    | Some id when selectedList |> List.exists (fun ts -> ts.id = id) -> Some id
                    | _ -> selectedList |> List.tryHead |> Option.map (fun ts -> ts.id)

                if count < 2 then
                    return div [style "font-style:italic; padding:5px"]
                               [ text "Select two or more annotations (multi-select via the cube icons or a group's Select All) to bulk edit." ]
                else
                    match repId with
                    | None -> return div [] []
                    | Some id ->
                        match! AMap.tryFind id annotations.flat with
                        | Some (AdaptiveAnnotations ann) ->
                            let header =
                                h5 [clazz "ui inverted horizontal divider header"; style "padding-top: 1rem"]
                                   [ text (sprintf "%d annotations selected — edits apply to all" count) ]
                            let clear =
                                div [style "padding: 5px 0px"] [
                                    button [
                                        clazz "ui tiny button"
                                        onClick (fun _ -> ViewerAction.DrawingMessage(DrawingAction.GroupsMessage(GroupsAppAction.ClearSelection)))
                                    ] [ text "Clear selection" ]
                                ]
                            let fields =
                                AnnotationProperties.viewBulk Config.colorPaletteStore ann
                                |> UI.map ViewerAction.AnnotationBulkMessage

                            // Dip-direction rose over the selection, restricted to the geometry
                            // types the user enabled. dipAzimuth is a stored field (read via the
                            // adaptive dnsResults option); see `angles` below for the shape of the
                            // adaptive graph this builds and what invalidates it.
                            let roseHeader =
                                h5 [clazz "ui inverted horizontal divider header"; style "padding-top: 1rem"]
                                   [ text "Dip direction rose" ]
                            // Activation button: the rose (and its type toggles) only exist while
                            // the feature is switched on, so nothing is binned when it is off.
                            let roseActivation =
                                Incremental.div (AttributeMap.ofList [style "padding: 5px 0px"]) (
                                    alist {
                                        let! enabled = model.roseEnabled
                                        yield button [
                                            clazz (if enabled then "ui tiny blue button" else "ui tiny button")
                                            onClick (fun _ -> ViewerAction.SetRoseEnabled (not enabled))
                                        ] [
                                            i [clazz (if enabled then "toggle on icon" else "toggle off icon")] []
                                            text (if enabled then "Rose diagram on" else "Rose diagram off")
                                        ]
                                    })
                            let toggles =
                                require GuiEx.semui (
                                    Html.table [
                                        Html.row "Polyline:" [ GuiEx.iconCheckBoxSet model.roseUsePolyline ViewerAction.SetRoseUsePolyline ]
                                        Html.row "DnS:"      [ GuiEx.iconCheckBoxSet model.roseUseDnS      ViewerAction.SetRoseUseDnS ]
                                    ])
                            // Dip azimuths of the selected annotations, collected as one
                            // incremental aggregate rather than one lookup per annotation:
                            //  * a single AMap.filter reader on `flat` replaces N AMap.tryFind
                            //    calls. AMap.tryFind is documented as re-evaluating on *every*
                            //    change of the map, so N of them turned finishing, deleting or
                            //    importing a single annotation into N invalidated lookups; the
                            //    filter sees the same event as one incremental add/remove.
                            //  * AMap.chooseA caches (geometry, azimuth) per annotation, so an
                            //    edit to one annotation re-reads that one and nothing else.
                            //  * the type toggles are applied at the *leaf*, filtering the already
                            //    collected map. Binding them above the per-annotation work would
                            //    make every checkbox click tear that whole subtree down and
                            //    rebuild it.
                            // The selection itself is still whole-value: it is bound by the
                            // enclosing adaptive block, which rebuilds the panel anyway.
                            // Annotations with no dip and strike surface here as NaN (the
                            // bindAdaptiveOption default), which RoseDiagram.includes rejects
                            // along with a genuinely NaN dipAzimuth.
                            let angles : aval<list<float>> =
                                let ids = selected |> HashSet.map (fun ts -> ts.id)
                                let perAnnotation =
                                    annotations.flat
                                    |> AMap.filter (fun annoId _ -> ids |> HashSet.contains annoId)
                                    |> AMap.chooseA (fun _ leaf ->
                                        match leaf with
                                        | AdaptiveAnnotations a ->
                                            AVal.map2
                                                (fun geo az -> Some(geo, az))
                                                a.geometry
                                                (AVal.bindAdaptiveOption a.dnsResults nan (fun d -> d.dipAzimuth))
                                        | _ -> AVal.constant None)
                                    |> AMap.toAVal
                                // Single fold - no intermediate list, one traversal per
                                // invalidation. RoseDiagram.includes is the one place that
                                // decides whether an annotation counts, shared with the tests.
                                let selectEnabled
                                    (perAnno : HashMap<System.Guid, PRo3D.Base.Annotation.Geometry * float>)
                                    usePoly useDns =
                                    perAnno
                                    |> HashMap.fold (fun acc _ (geo, az) ->
                                        if RoseDiagram.includes usePoly useDns geo az
                                        then az :: acc
                                        else acc) []
                                AVal.map3 selectEnabled perAnnotation model.roseUsePolyline model.roseUseDnS
                            let rose =
                                Incremental.div AttributeMap.empty (
                                    alist {
                                        let! enabled = model.roseEnabled
                                        if enabled then
                                            yield toggles
                                            let! angs = angles
                                            if List.isEmpty angs then
                                                yield div [style "font-style:italic; padding:5px"]
                                                          [ text "No dip directions in selection (enable a type, or select Polyline / DnS annotations)." ]
                                            else
                                                yield RoseDiagram.view angs
                                    })

                            return div [] [ header; fields; roseHeader; roseActivation; rose; clear ]
                        | _ ->
                            return div [style "font-style:italic; padding:5px"] [ text "no annotation selected" ]
            }

        /// Outcrop traces: the mean attitude of the current selection, the bed thickness of
        /// the modelled sequence, and what is actually being drawn.
        ///
        /// Its own accordion rather than a section inside Bulk Edit, because that panel
        /// refuses to render below two selected annotations and outcrop traces must work for
        /// one. The appearance settings (trace width, smoothing, projection radius) are on
        /// the config page instead - they are scene settings, set once and left alone.
        let viewOutcropTraces (model : AdaptiveModel) =
            let m = model.outcropTraces
            let up = model.scene.referenceSystem.up.value
            let north = model.scene.referenceSystem.northO

            let activation =
                Incremental.div (AttributeMap.ofList [style "padding: 5px 0px"]) (
                    alist {
                        let! enabled = m.enabled
                        yield button [
                            clazz (if enabled then "ui tiny blue button" else "ui tiny button")
                            onClick (fun _ -> ViewerAction.OutcropTraceMessage OutcropTraceAction.ToggleEnabled)
                        ] [
                            i [clazz (if enabled then "toggle on icon" else "toggle off icon")] []
                            text (if enabled then "Outcrop traces on" else "Outcrop traces off")
                        ]
                    })

            let toggles =
                require GuiEx.semui (
                    Html.table [
                        Html.row "Polyline:" [ GuiEx.iconCheckBoxSet m.usePolyline (ViewerAction.OutcropTraceMessage << OutcropTraceAction.SetUsePolyline) ]
                        Html.row "DnS:"      [ GuiEx.iconCheckBoxSet m.useDnS      (ViewerAction.OutcropTraceMessage << OutcropTraceAction.SetUseDnS) ]
                    ])

            // The readout is what makes the combination trustworthy: it names the attitude
            // being drawn, and says plainly why nothing is drawn when nothing is.
            let readout =
                Incremental.div (AttributeMap.ofList [style "padding: 5px 0px"]) (
                    alist {
                        let! attitude = ViewerUtils.outcropTraceAttitude model
                        let! up = up
                        let! north = north
                        match attitude with
                        | None ->
                            yield div [style "font-style:italic"]
                                      [ text "No planes in the selection (enable a type, or select DnS / Polyline annotations)." ]
                        | Some a ->
                            match a.shape with
                            | Cluster ->
                                let dip, dipDir = OutcropTrace.dipAndDipDirection up north a
                                let source =
                                    if a.count = 1 then "1 annotation"
                                    else sprintf "%d annotations" a.count
                                yield div [] [
                                    text (sprintf "Mean attitude of %s - %.1f° / %.1f° (dip / dip direction), S₁ = %.2f"
                                                  source dip dipDir a.s.X) ]
                            | NoDominantAttitude ->
                                yield div [style "font-style:italic"] [
                                    text (sprintf "The selection has no dominant attitude (S₁ = %.2f) - a mean attitude would be meaningless."
                                                  a.s.X) ]
                            | Girdle axis ->
                                let trend, plunge = OutcropTrace.trendAndPlunge up north axis
                                yield div [style "font-style:italic"] [
                                    text (sprintf "The poles form a girdle, not a cluster (S₁ = %.2f, S₂ = %.2f): the selection is folded, so no single attitude represents it. Fold axis (π-axis) ≈ %03.0f/%02.0f."
                                                  a.s.X a.s.Y trend plunge) ]
                    })

            // The two distances the user actually works with, both in metres and both with
            // a Fit that seeds them from the measurements. Bed thickness first: a value far
            // too small paints the terrain a solid colour and far too large shows one line,
            // both of which read as "the feature is broken".
            //
            // The Numeric controls are built OUTSIDE any adaptive block that reads their
            // value, and this is not a style point. Putting them inside one makes the
            // control invalidate its own subtree the moment it is touched, so the input
            // under the cursor is destroyed and rebuilt mid-edit: buttons still work,
            // because a click fires once and the rebuild happens after, but typing and
            // dragging are impossible. Only the Fit buttons and the summary - which have no
            // editable state to lose - depend on the values.
            let usableAttitude =
                ViewerUtils.outcropTraceAttitude model
                |> AVal.map (function
                    | Some a when a.shape = Cluster -> Some a
                    | _ -> None)

            let fitBedThickness =
                Incremental.div AttributeMap.empty (
                    alist {
                        let! usable = usableAttitude
                        let! radius = m.projectionRadius.value
                        match usable with
                        | Some _ ->
                            yield button [
                                clazz "ui tiny compact button"
                                style "margin-left: 6px"
                                onClick (fun _ -> ViewerAction.OutcropTraceMessage (OutcropTraceAction.FitBedThickness radius))
                            ] [ text "Fit" ]
                        | None -> ()
                    })

            let fitProjectionRadius =
                Incremental.div AttributeMap.empty (
                    alist {
                        let! usable = usableAttitude
                        match usable with
                        | Some a ->
                            yield button [
                                clazz "ui tiny compact button"
                                style "margin-left: 6px"
                                onClick (fun _ ->
                                    ViewerAction.OutcropTraceMessage
                                        (OutcropTraceAction.FitProjectionRadius (OutcropTrace.fitProjectionRadius a)))
                            ] [ text "Fit" ]
                        | None -> ()
                    })

            // What the two distances add up to, so the extrapolation is visible next to the
            // control that causes it rather than inferred.
            let summary =
                Incremental.div AttributeMap.empty (
                    alist {
                        let! usable = usableAttitude
                        let! radius = m.projectionRadius.value
                        let! bedThk = m.bedThickness.value
                        match usable with
                        | Some a ->
                            let count = if bedThk > 0.0 then 2.0 * radius / bedThk else 1.0
                            // The span is the evidence behind the extrapolation, so it sits
                            // next to it. One annotation spans nothing, and saying "0 m"
                            // reads as a bug rather than as "everything here rests on a
                            // single measurement", which is what it actually means.
                            let evidence =
                                if a.count = 1 then "from a single measurement"
                                else sprintf "measurements span %.0f m" (2.0 * a.spread)
                            yield div [style "font-size: 0.9em; opacity: 0.8"] [
                                text (sprintf "%.0f traces over %.0f m; %s"
                                              count (2.0 * radius) evidence) ]
                        | None -> ()
                    })

            let distances =
                require GuiEx.semui (
                    Html.table [
                        Html.row "Bed Thickness (m):" [
                            Numeric.view' [InputBox] m.bedThickness
                            |> UI.map (ViewerAction.OutcropTraceMessage << OutcropTraceAction.SetBedThickness)
                            fitBedThickness
                        ]
                        Html.row "Projection Radius (m):" [
                            Numeric.view' [InputBox] m.projectionRadius
                            |> UI.map (ViewerAction.OutcropTraceMessage << OutcropTraceAction.SetProjectionRadius)
                            fitProjectionRadius
                        ]
                        Html.row "Phase Offset (m):" [
                            Numeric.view' [InputBox] m.phaseOffset
                            |> UI.map (ViewerAction.OutcropTraceMessage << OutcropTraceAction.SetPhaseOffset)
                        ]
                        Html.row "" [ summary ]
                    ])

            // Appearance is one panel down from the distances rather than one panel away, but
            // still visually subordinate: these are set once and then left alone, while
            // everything above changes with the selection. Contour lines make the same call -
            // line distance, width and border sit together in surface properties.
            let appearance =
                require GuiEx.semui (
                    Html.table [
                        Html.row "Trace Width (m):" [
                            Numeric.view' [InputBox] m.traceWidth
                            |> UI.map (ViewerAction.OutcropTraceMessage << OutcropTraceAction.SetTraceWidth)
                        ]
                        Html.row "Trace Smoothing (m):" [
                            Numeric.view' [InputBox] m.traceSmoothing
                            |> UI.map (ViewerAction.OutcropTraceMessage << OutcropTraceAction.SetTraceSmoothing)
                        ]
                        Html.row "Colour:" [
                            ColorPicker.view m.color
                            |> UI.map (ViewerAction.OutcropTraceMessage << OutcropTraceAction.SetColor)
                        ]
                    ])

            Incremental.div AttributeMap.empty (
                alist {
                    let! enabled = m.enabled
                    yield activation
                    if enabled then
                        yield toggles
                        yield readout
                        yield distances
                        yield h5 [clazz "ui inverted horizontal divider header"] [ text "Appearance" ]
                        yield appearance
                })

        let viewAnnotationResults (model : AdaptiveModel) =
            let view = (fun leaf ->
                match leaf with
                  | AdaptiveAnnotations ann -> AnnotationProperties.viewResults ann model.scene.referenceSystem.up.value model.scene.referenceSystem.planet
                  | _ -> div [style "font-style:italic"] [ text "no annotation selected" ])
            
            model.drawing.annotations |> GroupsApp.viewSelected view AnnotationMessage
                       
        /// Mean attitude of the whole selection, shown under the per-annotation numbers.
        ///
        /// Shares `ViewerUtils.outcropTraceAttitude`, so this and the Outcrop Traces panel
        /// can never report different numbers, and the average stays available with outcrop
        /// traces switched off - which is where a geologist looks for it first.
        let viewSelectionAttitude (model : AdaptiveModel) =
            Incremental.div (AttributeMap.ofList [style "padding-top: 6px"]) (
                alist {
                    let! attitude = ViewerUtils.outcropTraceAttitude model
                    let! up = model.scene.referenceSystem.up.value
                    let! north = model.scene.referenceSystem.northO
                    match attitude with
                    | Some a when a.count > 1 ->
                        yield h5 [clazz "ui inverted horizontal divider header"] [ text "Selection average" ]
                        match a.shape with
                        | Cluster ->
                            let dip, dipDir = OutcropTrace.dipAndDipDirection up north a
                            yield require GuiEx.semui (
                                Html.table [
                                    Html.row "Annotations:"    [ text (sprintf "%d" a.count) ]
                                    Html.row "Dipping Angle:"  [ text (sprintf "%.2f deg" dip) ]
                                    Html.row "Dip Direction:"  [ text (sprintf "%.2f deg" dipDir) ]
                                    Html.row "Clustering S1:"  [ text (sprintf "%.3f" a.s.X) ]
                                ])
                        | NoDominantAttitude ->
                            yield div [style "font-style:italic"] [
                                text (sprintf "No dominant attitude in the selection (S1 = %.2f)." a.s.X) ]
                        | Girdle axis ->
                            let trend, plunge = OutcropTrace.trendAndPlunge up north axis
                            yield div [style "font-style:italic"] [
                                text (sprintf "The selection is folded (S1 = %.2f, S2 = %.2f); fold axis approx %03.0f/%02.0f."
                                              a.s.X a.s.Y trend plunge) ]
                    | _ ->
                        yield div [] []
                })

        let viewDipAndStrike (model : AdaptiveModel) = 
            let view = (fun leaf ->
                match leaf with
                  | AdaptiveAnnotations ann -> DipAndStrike.viewUI ann
                  | _ -> div [style "font-style:italic"] [ text "no annotation selected" ])
        
            (model.drawing.annotations |> GroupsApp.viewSelected view DnSProperties)
            |> AVal.map (fun perAnnotation ->
                div [] [ perAnnotation; viewSelectionAttitude model ])
            
        let viewDnSColorLegendUI (model : AdaptiveModel) =
            model.drawing.dnsColorLegend
            |> FalseColorLegendApp.viewDnSLegendProperties Config.colorPaletteStore DnSColorLegendMessage
            |> AVal.constant

        /// Unlike the other Properties panels this one is global rather than per-selection,
        /// so it does not go through GroupsApp.viewSelected.
        let viewColorByCategory (model : AdaptiveModel) =
            ColorByCategory.view Config.colorPaletteStore (annotationSet model)
                (surfaceScalarLayerLabels model) (colorByCategorySurfaceStale model) model.drawing.colorByCategory
            |> UI.map (fun a -> ViewerAction.DrawingMessage(DrawingAction.ColorByCategoryMessage a))
            |> AVal.constant
          
        let annotationLeafButtonns' (model : AdaptiveModel) = 
            let ts = model.drawing.annotations.activeChild
            let sel = model.drawing.annotations.singleSelectLeaf
            adaptive {  
                let! ts = ts
                let! sel = sel
                match sel with
                | Some _ -> return (GroupsApp.viewLeafButtons ts |> UI.map AnnotationGroupsMessageViewer)
                | None -> return div [style "font-style:italic"] [ text "no annotation group selected" ]
            }      
            
        let annotationLeafButtonns (model : AdaptiveModel) =           
            AVal.map2(fun ts sel -> 
                match sel with
                | Some _ -> (GroupsApp.viewLeafButtons ts |> UI.map AnnotationGroupsMessageViewer)
                | None -> div [style "font-style:italic"] [ text "no annotation group selected" ]
            ) model.drawing.annotations.activeChild model.drawing.annotations.singleSelectLeaf
            
        let annotationGroupProperties (model : AdaptiveModel) =                            
            GroupsApp.viewUI model.drawing.annotations 
            |> UI.map AnnotationGroupsMessageViewer 
            |> AVal.constant
        
        let annotationGroupButtons (model : AdaptiveModel) = 
            model.drawing.annotations.activeGroup 
            |> AVal.map (fun x -> GroupsApp.viewGroupButtons x |> UI.map AnnotationGroupsMessageViewer)            
            
        let annotationUI (m : AdaptiveModel) = 
            
            let buttons = 
                m.drawing.annotations.lastSelectedItem
                |> AVal.bind (fun x -> 
                    match x with 
                    | SelectedItem.Group -> annotationGroupButtons m
                    | _ -> annotationLeafButtonns m 
                )

            div [] [
                GuiEx.accordion "Annotations" "Write" true [
                    GroupsApp.viewSelectionButtons |> UI.map AnnotationGroupsMessageViewer
                    Drawing.UI.viewAnnotationGroups m.drawing |> UI.map ViewerAction.DrawingMessage
                   // DrawingApp.UI.viewAnnotationToolsHorizontal m.drawing |> UI.map DrawingMessage // CHECK-merge viewAnnotationGroups
                ]
                GuiEx.accordion "Curtain Settings" "Expand" false [
                    CrossSectionApp.viewCurtainSettings m.scene.crossSectionModel |> UI.map CrossSectionMessage
                ]
                GuiEx.accordion "Confidence & Comments" "comment outline" false [
                    AnnotationMetadataApp.viewSettings m.annotationMetadata |> UI.map AnnotationMetadataMessage
                ]
                GuiEx.accordion "Dip&Strike ColorLegend" "paint brush" false [
                    Incremental.div AttributeMap.empty (AList.ofAValSingle(viewDnSColorLegendUI m))
                ] 
                GuiEx.accordion "Actions" "Asterisk" true [
                    Incremental.div AttributeMap.empty (AList.ofAValSingle (buttons))
                ]
            ]

    module AnnotationExport =

        let exportWindow (m : AdaptiveModel) =
            // the window lives in PRo3D.Core and is compiled before DrawingModel,
            // so the state of the background export is handed in from here
            let state : ContinuousExportState = {
                isRunning = m.drawing.automaticGeoJsonExport.enabled
                target    = m.drawing.automaticGeoJsonExport.lastGeoJsonPathXyz
            }
            AnnotationExportApp.viewModal state m.annotationExport
            |> UI.map AnnotationExportMessage

    module Config =

        /// Read-out of the OPC per-vertex attribute layers under the 3D cursor.
        ///
        /// The values come from the hit patch's `*.aara` attribute layers, barycentrically
        /// interpolated at the picked point - not from sampling the attribute textures.
        /// Texture sampling costs an image decode per layer, which is fine for profile
        /// extraction but not per mouse move, so surfaces without per-vertex layers show
        /// nothing here and say so.
        let underCursor (m : AdaptiveModel) : DomNode<ViewerAction> =
            // several opened namespaces carry records with `name` / `surfaceName` fields,
            // so the types below are spelled out to keep field resolution unambiguous
            let formatValues (values : float[]) =
                values |> Array.map (sprintf "%g") |> String.concat "; "

            let hint (message : string) =
                div [style "color: #cccccc; padding: 4px"] [text message]

            let content =
                alist {
                    let! enabled = m.scene.config.showPreviewIntersection
                    if not enabled then
                        yield hint "Preview cursor is off - enable \"Show Preview Cursor\" above."
                    else
                        let! cursor = m.cursorAttributes
                        match cursor with
                        | None ->
                            yield hint "Hold CTRL and move the mouse over a surface."
                        | Some (cursor : CursorAttributes) ->
                            let hit : AttributeHit = cursor.hit
                            // SPICE lat/lon/alt of the picked point, shown only when available.
                            // tryGetLatLonAlt is total: None for non-planetary frames
                            // (Planet.None/JPL/ENU) and when the native PGRREC call reports an
                            // error. Its out-params are nan-seeded, so a wrapper returning
                            // success without writing cannot yield silent zeros - the finiteness
                            // filter turns that into None as well. Either way the rows are just
                            // omitted; the rest of the read-out is unaffected.
                            let! planet = m.scene.referenceSystem.planet
                            let spherical =
                                CooTransformation.tryGetLatLonAlt planet hit.position
                                |> Option.filter (fun sc ->
                                    Double.IsFinite sc.latitude &&
                                    Double.IsFinite sc.longitude &&
                                    Double.IsFinite sc.altitude)
                            yield Html.table [
                                yield Html.row "Surface:"  [text cursor.surfaceName]
                                yield Html.row "Patch:"    [text hit.patchName]
                                yield Html.row "Position:" [text (hit.position.ToString("0.000"))]
                                match spherical with
                                | Some sc ->
                                    // raw convention, matching the Coordinate System panel
                                    yield Html.row "Latitude:"  [text (sprintf "%s deg" (sc.latitude.ToString("0.00000")))]
                                    yield Html.row "Longitude:" [text (sprintf "%s deg" (sc.longitude.ToString("0.00000")))]
                                    // plain title, not UI.wrapToolTip: this table re-renders on
                                    // every mouse move and a Semantic popup would boot each time
                                    yield Html.row (CooTransformation.HeightReference.label planet + ":") [
                                        span [ if UI.enabletoolTips then yield attribute "title" (CooTransformation.HeightReference.description planet) ]
                                             [ text (sprintf "%s m" (sc.altitude.ToString("0.00"))) ] ]
                                | None -> ()
                                for a : SampledAttribute in hit.attributes do
                                    yield Html.row (a.name + ":") [
                                        span [ if UI.enabletoolTips then yield attribute "title" (CooTransformation.HeightReference.layerDescription a.name) ]
                                             [ text (formatValues a.values) ] ]
                            ]
                            if hit.attributes.IsEmpty then
                                // either the surface ships no *.aara layers at all, or the hit
                                // triangle touches the position grid's skirt, which carries none
                                yield hint "No per-vertex attribute layers cover this point."
                }

            Incremental.div AttributeMap.empty content

        let config (model : AdaptiveModel) =
            ConfigProperties.view model.scene.config
            |> UI.map ConfigPropertiesMessage
            |> AVal.constant
              
        let configUI (m : AdaptiveModel) =
            div [] [
                GuiEx.accordion "ViewerConfig" "Settings" true [
                    Incremental.div AttributeMap.empty (AList.ofAValSingle (config m))
                ]
                GuiEx.accordion "Coordinate System" "Map Signs" false [
                    ReferenceSystemApp.UI.view m.scene.referenceSystem |> UI.map ReferenceSystemMessage
                ]
                GuiEx.accordion "Camera" "Camera Retro" false [
                    CameraProperties.view m.scene.referenceSystem m.navigation.camera
                ]
                GuiEx.accordion "Frustum" "Settings" false [
                    FrustumProperties.view m.scene.config.frustumModel |> UI.map FrustumMessage
                ]
                GuiEx.accordion "Screenshots" "Settings" false [
                    ScreenshotApp.view m.screenshotDirectory m.scene.screenshotModel |> UI.map ScreenshotMessage
                ]
                GuiEx.accordion "Under Cursor" "Crosshairs" true [
                    underCursor m
                ]
            ]

    module ViewPlanner =
        let viewPlanProperties (model : AdaptiveModel) =
              //model.scene.viewPlans |> ViewPlan.UI.viewRoverProperties ViewPlanMessage 
              model.scene.viewPlans |> ViewPlanApp.UI.viewRoverProperties ViewPlanMessage model.footPrint.isVisible model.footPrint.isDepthVisible
        
        let viewPlannerUI (m : AdaptiveModel) =             
            div [] [
                GuiEx.accordion "ViewPlans" "Write" true [
                    ViewPlanApp.UI.viewViewPlans m.scene.viewPlans |> UI.map ViewPlanMessage
                ]
                GuiEx.accordion "Properties" "Content" true [
                    Incremental.div AttributeMap.empty (viewPlanProperties m |> AList.ofAValSingle)
                ]
            ]

    module SceneObjects =
        let sceneObjectsUI (m : AdaptiveModel) =             
            div [] [
                GuiEx.accordion "SceneObjects" "Write" true [
                    SceneObjectsApp.UI.viewSceneObjects m.scene.sceneObjectsModel 
                ]
                GuiEx.accordion "Transformation" "expand arrows alternate " false [
                    Incremental.div AttributeMap.empty (AList.ofAValSingle(SceneObjectsApp.UI.viewTranslationTools m.scene.sceneObjectsModel))
                ]
               
            ] 
            |> UI.map SceneObjectsMessage      
          
    module Traverse =

        let traverseUI (m : AdaptiveModel) =
            div [] [
                yield GuiEx.accordion "Rover Traverses" "Write" true [
                    RoverTraverseApp.UI.viewTraverses m.scene.referenceSystem m.scene.traverses
                ]
                yield
                    GuiEx.accordion
                        "RIMFAX Traverses"
                        "Write"
                        true
                        [RimfaxTraverseApp.UI.viewTraverses m.scene.referenceSystem m.scene.traverses]
                yield GuiEx.accordion "WayPoint Traverses" "Write" true [
                    WayPointsTraverseApp.UI.viewTraverses m.scene.referenceSystem m.scene.traverses
                ]
                //yield GuiEx.accordion "Strategic Annotations" "Write" true [
                    // not yet implemented
                    // StrategicAnnotationsTraverseApp.UI.viewTraverses m.scene.referenceSystem m.scene.traverses
                //]
                //yield GuiEx.accordion "Planned Targets" "Write" true [
                    // not yet implemented
                    // PlannedTargetsTraverseApp.UI.viewTraverses m.scene.referenceSystem m.scene.traverses
                //]
                yield GuiEx.accordion "Actions" "Asterisk" true [
                    Incremental.div AttributeMap.empty (AList.ofAValSingle(TraverseApp.UI.viewActions m.scene.traverses))
                ]
                yield GuiEx.accordion "Properties" "Content" true [
                    Incremental.div AttributeMap.empty (AList.ofAValSingle(TraverseApp.UI.viewProperties m.scene.traverses))
                ]
                yield GuiEx.accordion "Sols" "road" true [
                    Incremental.div AttributeMap.empty (AList.ofAValSingle(TraverseApp.UI.viewSols m.scene.referenceSystem m.scene.traverses))
                ]
            ] 
            |> UI.map TraverseMessage

    module ScaleBars = 
        
        let scaleBarsUI (m : AdaptiveModel) = 
            div [] [
                GuiEx.accordion "ScaleBars" "Write" true [
                    ScaleBarsApp.UI.viewScaleBars m.scene.scaleBars
                ]
                // Todo: properties
                GuiEx.accordion "Properties" "Content" true [
                    Incremental.div AttributeMap.empty (AList.ofAValSingle(ScaleBarsApp.UI.viewProperties m.scene.scaleBars))
                ]
                GuiEx.accordion "Transformation" "expand arrows alternate " false [
                    Incremental.div AttributeMap.empty (AList.ofAValSingle(ScaleBarsApp.UI.viewTranslationTools m.scene.scaleBars))
                ]
            ] 
            |> UI.map ScaleBarsMessage

    module GeologicSurfaces = 
        
        let geologicSurfacesUI (m : AdaptiveModel) =           
            let annos = m.drawing.annotations

            div [] [
                br []
                GeologicSurfacesApp.UI.addMesh

                GuiEx.accordion "GeologicSurfaces" "Write" true [
                    GeologicSurfacesApp.UI.viewGeologicSurfaces m.scene.geologicSurfacesModel
                ]
                GuiEx.accordion "Properties" "Content" true [
                    Incremental.div AttributeMap.empty (AList.ofAValSingle(GeologicSurfacesApp.UI.viewProperties m.scene.geologicSurfacesModel)) 
                ]
            ] 
            |> UI.map GeologicSurfacesMessage

    module Bookmarks =
        let bookmarkGroupProperties (model : AdaptiveModel) =                                       
            GroupsApp.viewUI model.scene.bookmarks 
            |> UI.map BookmarkUIMessage 
            |> AVal.constant
                
        let viewBookmarkProperties (model : AdaptiveModel) = 
            let view = (fun leaf ->
                match leaf with
                | AdaptiveBookmarks bm -> Bookmarks.UI.view bm
                | _ -> div [style "font-style:italic"] [ text "no bookmark selected" ]
            )
    
            model.scene.bookmarks |> GroupsApp.viewSelected view BookmarkUIMessage
        
        let bookmarksLeafButtonns (model : AdaptiveModel) = 
            let ts = model.scene.bookmarks.activeChild
            let sel = model.scene.bookmarks.singleSelectLeaf
            adaptive {  
                let! ts = ts
                let! sel = sel
                match sel with
                | Some _ -> return (GroupsApp.viewLeafButtons ts |> UI.map BookmarkUIMessage)
                | None -> return div [style "font-style:italic"] [text "no bookmark selected"]
            } 
        
        let bookmarksGroupButtons (model : AdaptiveModel) = 
            let ts = model.scene.bookmarks.activeGroup
            adaptive {  
                let! ts = ts
                return (GroupsApp.viewGroupButtons ts |> UI.map BookmarkUIMessage)
            } 
        
        let bookmarkUI (m : AdaptiveModel) = 
            let item2 = 
                m.scene.bookmarks.lastSelectedItem 
                |> AVal.bind (fun x -> 
                    match x with 
                    | SelectedItem.Group -> bookmarkGroupProperties m
                    | _ -> viewBookmarkProperties m 
                )
            let buttons =
                m.scene.bookmarks.lastSelectedItem 
                |> AVal.bind (fun x -> 
                    match x with 
                    | SelectedItem.Group -> bookmarksGroupButtons m
                    | _ -> bookmarksLeafButtonns m 
                )
            div [] [
                br []
                Bookmarks.UI.viewGUI |> UI.map BookmarkMessage
      
                GuiEx.accordion "Bookmarks" "Write" true [
                    //Groups.viewSelectionButtons |> UI.map BookmarkUIMessage
                    Bookmarks.viewBookmarksGroups m.scene.bookmarks |> UI.map BookmarkMessage
                ]                
                GuiEx.accordion "Properties" "Content" true [
                    Incremental.div AttributeMap.empty ( item2 |> AList.ofAValSingle)
                ] 
                GuiEx.accordion "Actions" "Asterisk" true [
                    Incremental.div AttributeMap.empty (AList.ofAValSingle (buttons))
                ]
            ]

    module SequencedBookmarks =

        let sequencedBookmarksUI (m : AdaptiveModel) =           
          div [] [
              yield br []
              yield (SequencedBookmarksApp.UI.viewBookmarkControls m.scene.sequencedBookmarks)
              yield GuiEx.accordion "SequencedBookmarks" "Write" true [
                  SequencedBookmarksApp.UI.viewSequencedBookmarks m.scene.sequencedBookmarks
              ]        
              yield GuiEx.accordion "Properties" "Content" true [
                  Incremental.div AttributeMap.empty (AList.ofAValSingle(SequencedBookmarksApp.UI.viewProperties m.scene.sequencedBookmarks)) 
              ]
              yield GuiEx.accordion "Animation" "Write" true [
                SequencedBookmarksApp.UI.viewAnimationGUI m.scene.sequencedBookmarks
              ]   
              yield GuiEx.accordion "Snapshots" "Write" true [
                  SequencedBookmarksApp.UI.viewSnapshotGUI m.scene.sequencedBookmarks
              ] 
              yield GuiEx.accordion "Depth Panoramas" "Write" true [
                  SequencedBookmarksApp.UI.viewPanoramaDepthGUI m.scene.sequencedBookmarks
              ]      
          ] |> UI.map SequencedBookmarkMessage
    
    /// The page-body key handler's message on the annotation pages: Delete deletes the
    /// selected annotations (one undo step), everything else is a Ctrl shortcut.
    let annotationShortcut (k : Aardvark.Application.Keys) (shift : bool) : ViewerAction =
        match k with
        | Aardvark.Application.Keys.Delete -> ViewerAction.DrawingMessage DrawingAction.DeleteSelectedAnnotations
        | _ -> CtrlShortcut (k, shift)

    //TODO refactor: two codes for resize attachments
    module Pages =
        let mutable renderViewportSizeId = System.Guid.NewGuid().ToString()
        let pageRouting viewerDependencies bodyAttributes (m : AdaptiveModel) viewInstrumentView viewRenderView (runtime : IRuntime) (request : IHttpRequest) =
            // Every dock panel is its own document: each page body carries the Ctrl+Z/Y/S
            // handler so the shortcuts work in whichever panel has focus; the annotation pages
            // also take Delete (docs/KeyboardShortcuts.md).
            let ctrlShortcut : Attribute<ViewerAnimationAction> =
                Events.onCtrlShortcut (fun k shift -> CtrlShortcut (k, shift)) |> ViewerUtils.mapAttribute ViewerMessage
            let annotationShortcuts : Attribute<ViewerAnimationAction> =
                Events.onCtrlShortcutOrDelete annotationShortcut |> ViewerUtils.mapAttribute ViewerMessage
            let annotationBodyAttributes = annotationShortcuts :: bodyAttributes
            let bodyAttributes = ctrlShortcut :: bodyAttributes

            match request.QueryParam "page" with
            | Some "instrumentview" ->
                let id = System.Guid.NewGuid().ToString()

                let onResize (cb : V2i -> 'msg) =
                    onEvent "onresize" ["{ X: $(document).width(), Y: $(document).height()  }"] (List.head >> Pickler.json.UnPickleOfString >> cb)

                let onFocus (cb : V2i -> 'msg) =
                    onEvent "onfocus" ["{ X: $(document).width(), Y: $(document).height()  }"] (List.head >> Pickler.json.UnPickleOfString >> cb)

                let instrumentViewAttributes =
                    amap {
                        let! hor, vert = ViewPlanApp.getInstrumentResolution m.scene.viewPlans
                        let height = "height:" + (vert/uint32(2)).ToString() + ";" //uint32(2)
                        let width = "width:" + (hor/uint32(2)).ToString() + ";" //uint32(2)
                        yield onResize (fun s -> OnResize(s, id))
                        yield onFocus (fun s -> OnResize(s, id))
                        yield style ("background: #1B1C1E;" + height + width)
                        yield Events.onClick (fun _ -> SwitchViewerMode ViewerMode.Instrument)
                    } |> AttributeMap.ofAMap
                      |> AttributeMap.mapAttributes (AttributeValue.map ViewerMessage)

                require (viewerDependencies) (
                    body [ ctrlShortcut; style "background: #1B1C1E; width:100%; height:100%; overflow-y:auto; overflow-x:auto;"] [
                      Incremental.div instrumentViewAttributes (
                        alist {
                            yield viewInstrumentView runtime id m 
                            yield textOverlaysInstrumentView m.scene.viewPlans
                            yield depthColorLegend m
                        } )
                    ]
                )
            | Some "mapprojection" ->
                // map projection panel (#772); gates itself to small bodies
                require (viewerDependencies) (
                    body [ ctrlShortcut; style "background: #1B1C1E; width:100%; height:100%; overflow:hidden" ] [
                        MapProjectionHost.view m |> UI.map ViewerMessage
                    ]
                )
            | Some "imageinspector" ->
                // selected projected image in 2D, hover-linked to 3D (docs/dev/shadowEstimation.md)
                require (viewerDependencies) (
                    body [ ctrlShortcut; style "background: #1B1C1E; width:100%; height:100%; overflow:hidden" ] [
                        ImageInspector.view m |> UI.map ViewerMessage
                    ]
                )
            | Some "render" -> 
                require (viewerDependencies) (

                    renderViewportSizeId <- System.Guid.NewGuid().ToString()

                    let onResize (cb : V2i -> 'msg) =
                        onEvent "onresize" ["{ X: $(document).width(), Y: $(document).height()  }"] (List.head >> Pickler.json.UnPickleOfString >> cb)

                    let onFocus (cb : V2i -> 'msg) =
                        onEvent "onfocus" ["{ X: $(document).width(), Y: $(document).height()  }"] (List.head >> Pickler.json.UnPickleOfString >> cb)

                    let renderViewAttributes : list<Attribute<ViewerAnimationAction>> = 
                        [
                        style "background: #1B1C1E; height:100%; width:100%"
                        Events.onCtrlShortcutOrDelete annotationShortcut
                        Events.onClick (fun _ -> SwitchViewerMode ViewerMode.Standard)
                        onResize (fun s -> OnResize(s, renderViewportSizeId))
                        onFocus (fun s -> OnResize(s, renderViewportSizeId))
                        onMouseDown (fun button pos -> StartDragging (pos, button))
                     //   onMouseMove (fun delta -> Dragging delta)
                        onMouseUp (fun button pos -> EndDragging (pos, button))
                        //onMouseEnter (fun pos ->  (MouseIn pos))
                        onMouseOut (fun pos ->  (MouseOut pos))
                        ] |> List.map (ViewerUtils.mapAttribute ViewerMessage)

                    body renderViewAttributes [ //[ style "background: #1B1C1E; height:100%; width:100%"] [
                        //div [style "background:#000;"] [
                        Incremental.div (AttributeMap.ofList [style "background:#000;"]) (
                            alist {
                                yield viewRenderView runtime renderViewportSizeId m
                                yield textOverlays m.scene.referenceSystem m.navigation.camera.view
                                yield textOverlaysUserFeedback m.scene
                                yield colorLegendDock m |> UI.map ViewerMessage
                                yield selectionRectangle m
                                // comment dialog floating next to the selected annotation (#887)
                                let commentEditor = m.annotationMetadata |> AVal.map (fun s -> s.comment)
                                let commentPosition =
                                    adaptive {
                                        match! commentEditor with
                                        | None -> return None
                                        | Some ed ->
                                            let! view = m.navigation.camera.view
                                            let! frustum = m.frustum
                                            return AnnotationMetadataApp.screenPosition view frustum ed.anchor
                                    }
                                yield AnnotationMetadataApp.commentDialog commentEditor commentPosition (AnnotationMetadataMessage >> ViewerMessage)
                                // the bubble confirming a rating beside each rated annotation (#887)
                                yield AnnotationMetadataApp.ratingBalloons
                                        (m.annotationMetadata |> AVal.map (fun s -> s.balloon))
                                        m.navigation.camera.view m.frustum
                                // the Projected Images panel's Selected Image tab, along the
                                // right edge, while its arrow is on and that panel is in the
                                // layout. Before the tool strip: `.open ~ .pro3d-toolstrip`
                                // moves the strip to the panel's left (semui-overrides.css).
                                let selectedImageShown =
                                    AVal.map2
                                        (fun detached (layout : Aardvark.UI.Primitives.Golden.WindowLayout) ->
                                            detached && List.contains "projectedimages" (LayoutOps.panelIds layout))
                                        m.scene.gisApp.projectedImageList.selectedImageDetached
                                        m.layout.current
                                // built once; mounted only while shown (its 2D preview is a
                                // render control and the panel's tab unmounts its own copy)
                                let selectedImageOverlay =
                                    GisApp.viewSelectedImageOverlay m.scene.gisApp
                                    |> UI.map GisAppMessage
                                    |> UI.map ViewerMessage
                                yield Incremental.div
                                        (amap {
                                            let! shown = selectedImageShown
                                            yield clazz (if shown then "pro3d-selected-image-dock open" else "pro3d-selected-image-dock")
                                         } |> AttributeMap.ofAMap)
                                        (alist {
                                            let! shown = selectedImageShown
                                            if shown then yield selectedImageOverlay
                                        })
                                // navigation + interaction selector, overlaid on the right edge
                                yield ToolStrip.view m |> UI.map ViewerMessage
                                // axis gizmo, bottom-left corner: click an axis to look along it
                                // onto the multi-selected surfaces; disabled with no selection,
                                // and Up/Down disabled in MapView (nadir is its gimbal-lock axis)
                                let gizmoHasSelection =
                                    m.scene.surfacesModel.surfaces.selectedLeaves.Content
                                    |> AVal.map (HashSet.isEmpty >> not)
                                let gizmoAxisEnabled =
                                    AVal.map2
                                        (fun sel mode a ->
                                            sel &&
                                            not (mode = NavigationMode.MapView &&
                                                 (a = NavigationGizmo.Up || a = NavigationGizmo.Down)))
                                        gizmoHasSelection m.navigation.navigationMode
                                // "" while the gizmo is fully usable: no tooltip, wrapper stays click-through
                                let gizmoHint =
                                    AVal.map2
                                        (fun sel mode ->
                                            if not sel then
                                                "Select at least one surface to use the navigation gizmo."
                                            elif mode = NavigationMode.MapView then
                                                "Vertical (up/down) views are not available in Map View - use the horizontal axes."
                                            else "")
                                        gizmoHasSelection m.navigation.navigationMode
                                // Which edges can be clicked to lock an axis: ArcBall any,
                                // MapView only the vertical edge, FreeFly none.
                                let gizmoEdgeLockEnabled =
                                    m.navigation.navigationMode
                                    |> AVal.map (fun mode a ->
                                        match mode, a with
                                        | NavigationMode.ArcBall, _                     -> true
                                        | NavigationMode.MapView, NavigationAxis.UpDown -> true
                                        | _                                            -> false)
                                yield NavigationGizmo.view
                                        (fun a -> OrientCameraToGizmoAxis a)
                                        (fun a -> ToggleNavigationAxisLock a)
                                        gizmoAxisEnabled
                                        gizmoEdgeLockEnabled
                                        m.navigation.lockedAxis
                                        gizmoHint
                                        m.navigation.camera.view
                                        m.scene.referenceSystem
                                      |> UI.map ViewerMessage
                                //yield PRo3D.Linking.LinkingApp.sceneOverlay m.linkingModel |> UI.map LinkingActions
                                //                                                           |> UI.map ViewerMessage
                            }
                        )
                    ]                
                )
            | Some "surfaces" -> 
                require (viewerDependencies) (
                    body bodyAttributes
                        [SurfaceApp.surfaceUI m.scene.scenePath Config.colorPaletteStore m.scene.referenceSystem m.scene.surfacesModel |> UI.map SurfaceActions |> UI.map ViewerMessage]
                )
            | Some "annotations" -> 
                require (viewerDependencies) (body annotationBodyAttributes [Annotations.annotationUI m
                                                                        |> UI.map ViewerMessage])
            | Some "validation" -> 
                require (viewerDependencies) (body bodyAttributes [HeightValidatorApp.viewUI m.heighValidation 
                                                                            |> UI.map HeightValidation
                                                                            |> UI.map ViewerMessage])
            | Some "bookmarks" -> 
                require (viewerDependencies) (body bodyAttributes [Bookmarks.bookmarkUI m |> UI.map ViewerMessage])
            | Some "comparison" -> 
                require (viewerDependencies) (body bodyAttributes [PRo3D.ComparisonApp.view m.scene.comparisonApp m.scene.surfacesModel
                                                                    |> UI.map ComparisonMessage
                                                                    |> UI.map ViewerMessage])
            | Some "sceneobjects" -> 
                require (viewerDependencies) (body bodyAttributes [SceneObjects.sceneObjectsUI m |> UI.map ViewerMessage])
            | Some "scalebars" -> 
                require (viewerDependencies) (body bodyAttributes [ScaleBars.scaleBarsUI m |> UI.map ViewerMessage])
            | Some "traverse" -> 
                require (viewerDependencies) (body bodyAttributes [Traverse.traverseUI m |> UI.map ViewerMessage])
            | Some "geomaps" ->
                require (viewerDependencies) (
                    body bodyAttributes [
                        GeologicalMapApp.UI.view m.drawing.annotations m.drawing.geologicalMaps
                        |> UI.map (DrawingAction.GeologicalMapMessage >> ViewerAction.DrawingMessage >> ViewerMessage)
                    ])
            | Some "geologicSurf" -> 
                require (viewerDependencies) (body bodyAttributes [GeologicSurfaces.geologicSurfacesUI m |> UI.map ViewerMessage])
            | Some "sequencedBookmarks" -> 
                require (viewerDependencies) (body bodyAttributes [SequencedBookmarks.sequencedBookmarksUI m |> UI.map ViewerMessage])
            | Some "properties" ->
                let prop = 
                    m.drawing.annotations.lastSelectedItem
                    |> AVal.bind (fun x -> 
                        match x with 
                        | SelectedItem.Group -> Annotations.annotationGroupProperties m
                        | _ -> Annotations.viewAnnotationProperties m
                    )

                let results = 
                    m.drawing.annotations.lastSelectedItem
                    |> AVal.bind (fun x -> 
                        match x with 
                        | SelectedItem.Group -> Annotations.annotationGroupProperties m
                        | _ -> Annotations.viewAnnotationResults m 
                    )

                let blurg ()=
                    [
                        GuiEx.accordion "Properties" "Content" true [
                                           Incremental.div AttributeMap.empty (AList.ofAValSingle prop)
                        ]

                        GuiEx.accordion "Bulk Edit" "edit" false [
                            Incremental.div AttributeMap.empty (AList.ofAValSingle (Annotations.viewBulkAnnotationProperties m))
                        ]

                        GuiEx.accordion "Supporting Profiles" "chart line" false [
                            PRo3D.Core.Drawing.UI.viewSupportingProfiles m.drawing
                            |> UI.map ViewerAction.DrawingMessage
                        ]

                        GuiEx.accordion "Measurements" "Content" true [
                            Incremental.div AttributeMap.empty (AList.ofAValSingle results)                                        
                        ]
                        
                        GuiEx.accordion "Dip&Strike" "Calculator" false [
                            Incremental.div AttributeMap.empty (AList.ofAValSingle(Annotations.viewDipAndStrike m))]

                        GuiEx.accordion "Outcrop Traces" "map outline" false [
                            Annotations.viewOutcropTraces m
                        ]
                        GuiEx.accordion "Color by Category" "Theme" false [
                            Incremental.div AttributeMap.empty (AList.ofAValSingle(Annotations.viewColorByCategory m))]
                    ]

                require (viewerDependencies) (body annotationBodyAttributes (blurg() |> List.map (UI.map ViewerMessage)))
            | Some "config" ->
                require (viewerDependencies) (body bodyAttributes [Config.configUI m |> UI.map ViewerMessage])
            | Some "viewplanner" -> 
                require (viewerDependencies) (body bodyAttributes [ViewPlanner.viewPlannerUI m |> UI.map ViewerMessage])
            //| Some "minerva" -> 
            //   //let pos = m.scene.navigation.camera.view |> AVal.map(fun x -> x.Location)
            //    let minervaItems = 
            //        PRo3D.Minerva.MinervaApp.viewFeaturesGui m.minervaModel |> List.map (UI.map MinervaActions)

            //    let linkingItems =
            //        [
            //            Html.SemUi.accordion "Linked Products" "Image" false [
            //                PRo3D.Linking.LinkingApp.viewSideBar m.linkingModel |> UI.map LinkingActions
            //            ]
            //        ]

            //    require (viewerDependencies @ Html.semui) (
            //        body bodyAttributes (minervaItems  @ linkingItems
            //                                |> List.map ( UI.map ViewerMessage))
            //    )
            //| Some "linking" ->
            //    require (viewerDependencies) (
            //        body bodyAttributes [
            //            PRo3D.Linking.LinkingApp.viewHorizontalBar m.minervaModel.session.selection.highlightedFrustra m.linkingModel 
            //                    |> UI.map LinkingActions
            //                    |> UI.map ViewerMessage
            //        ]
            //    )
            //| Some "corr_logs" ->
            //    CorrelationPanelsApp.viewLogs m.correlationPlot
            //    |> UI.map CorrelationPanelMessage
            //| Some "corr_svg" -> 
            //    CorrelationPanelsApp.viewSvg m.correlationPlot
            //    |> UI.map CorrelationPanelMessage
            //| Some "corr_semantics" -> 
            //    CorrelationPanelsApp.viewSemantics m.correlationPlot
            //    |> UI.map CorrelationPanelMessage
            //| Some "corr_mappings" -> 
            //    require (myCss) (
            //        body bodyAttributes [
            //            CorrelationPanelsApp.viewMappings m.correlationPlot |> UI.map CorrelationPanelMessage
            //        ] )
            | Some "provenance" ->
                require (viewerDependencies) (body bodyAttributes [ProvenanceApp.view m |> UI.map ProvenanceMessage])
            | Some "projectedimages" ->
                require (viewerDependencies) (
                    body bodyAttributes
                         [GisApp.viewProjectedImages m.scene.gisApp m.scene.surfacesModel
                            |> UI.map GisAppMessage
                            |> UI.map ViewerMessage]
                )
            | Some "gis" ->
                require (viewerDependencies) (
                    body bodyAttributes 
                         [GisApp.view m.scene.gisApp
                                      m.scene.referenceSystem.planet
                                      m.scene.surfacesModel
                                      m.scene.sequencedBookmarks
                            |> UI.map GisAppMessage
                            |> UI.map ViewerMessage]
                )
            | None ->
                require (viewerDependencies) (
                    onBoot (sprintf "document.title = '%s'" Config.title) (
                        body [ ctrlShortcut ] [
                            TopMenu.getTopMenu m
                            |> UI.map ViewerMessage
                            div [clazz "dockingMainDings"] [
                                GoldenLayout.view
                                    [ style "width:100%; height:100%"
                                      onLayoutChangedRaw (LayoutAction.Changed >> LayoutMessage >> ViewerMessage) ]
                                    m.layout.golden
                            ]
                            // Overlay window; absent from the DOM while closed,
                            // so there is no JS modal state to keep in sync.
                            AnnotationExport.exportWindow m
                            |> UI.map ViewerMessage
                            PolygonImportApp.view m.polygonImport |> UI.map PolygonImportMessage
                            |> UI.map ViewerMessage
                            // the image catalog's sign-in: over the whole window, since the
                            // GIS tab may be hidden when the Image Search tool connects
                            PRo3D.ImageMapping.ProjectedImageListApp.signInDialog m.scene.gisApp.projectedImageList
                            |> UI.map Gis.GisAppAction.ProjectedImageListMessage
                            |> UI.map GisAppMessage
                            |> UI.map ViewerMessage
                            // the STAC trash icon's confirmation
                            PRo3D.ImageMapping.ProjectedImageListApp.clearCacheDialog m.scene.gisApp.projectedImageList
                            |> UI.map Gis.GisAppAction.ProjectedImageListMessage
                            |> UI.map GisAppMessage
                            |> UI.map ViewerMessage
                            LayoutApp.UI.dialogs m.layout
                            |> UI.map (LayoutMessage >> ViewerMessage)
                            // Outermost page, so this one pill covers every docked panel.
                            busyOverlay ()
                        ]
                    )
                )
            | _ -> body [] []
