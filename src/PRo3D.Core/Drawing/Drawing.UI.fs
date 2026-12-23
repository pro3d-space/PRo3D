namespace PRo3D.Core.Drawing

open System

open FSharp.Data.Adaptive

open Aardvark.Base
open Aardvark.Application
open Aardvark.UI
open Aardvark.UI.Primitives    

open PRo3D.Base
open PRo3D.Base.Annotation
open PRo3D.Core
open PRo3D.Core.Drawing
open FSharp.Data.Adaptive

module UI =

    /// Enum dropdown with two independent filters:
    ///  - `exclude`  : values omitted from the list entirely
    ///  - `disabled` : values shown but greyed out and unselectable; `disabledNote`,
    ///                 when non-empty, is appended to the option's tooltip explaining why
    ///                 (the visible label is left alone so it cannot widen the <select>)
    /// (An <option> may only contain text, so browsers ignore strike-through/styling
    /// inside it; the reliable "not selectable" signal is the `disabled` attribute.)
    let dropDownDisabled<'a, 'msg when 'a : enum<int> and 'a : equality> (exclude : HashSet<'a>) (disabled : HashSet<'a>) (disabledNote : string) (selected : aval<'a>) (change : 'a -> 'msg) (getTooltip : 'a -> string) =
        let names  = Enum.GetNames(typeof<'a>)
        let values = Enum.GetValues(typeof<'a>) |> unbox<'a[]>
        let nv     = Array.zip names values

        let attributes (name : string) (value : 'a) =
            AttributeMap.ofListCond (
                [
                    always (attribute "value" name)
                    onlyWhen (AVal.map ((=) value) selected) (attribute "selected" "selected")
                ]
                @ (if HashSet.contains value disabled then [ always (attribute "disabled" "disabled") ] else [])
            )

        select [onChange (fun str -> Enum.Parse(typeof<'a>, str) |> unbox<'a> |> change); style "color:black"] [
            for (name, value) in nv do
                if exclude |> HashSet.contains value |> not then
                    let isDisabled = HashSet.contains value disabled
                    let att = attributes name value
                    // the label stays the bare name - a greyed, unselectable option is signal
                    // enough, and a suffix here would stretch the <select> to its width
                    let label = name
                    let tooltip =
                        let t = getTooltip value
                        if isDisabled && disabledNote <> "" then
                            if t <> "" then sprintf "%s - %s" t disabledNote else disabledNote
                        else t
                    if tooltip <> "" then
                        yield Incremental.option att (AList.ofList [text label]) |> UI.wrapToolTip DataPosition.Bottom tooltip
                    else
                        yield Incremental.option att (AList.ofList [text label])
        ]

    let dropDown<'a, 'msg when 'a : enum<int> and 'a : equality> (exclude : HashSet<'a>) (selected : aval<'a>) (change : 'a -> 'msg) (getTooltip : 'a -> string) =
        dropDownDisabled exclude HashSet.empty "" selected change getTooltip

    // shared by the toolbar and Properties -> Supporting Profiles
    let private profilePlacementTooltip  = "BySpacing: one profile every n metres. ByCount: n profiles, equally spaced over the whole polyline"
    let private profileSpacingTooltip    = "Profile spacing (m) along the polyline"
    let private profileCountTooltip      = "Number of profiles on the polyline, equally spaced"
    let private profileAtStartTooltip    = "A profile at the polyline's first point"
    let private profileAtEndTooltip      = "A profile at the polyline's last point"
    let private profileLengthTooltip     = "Profile length (m), centred on the polyline"
    let private profileDirectionsTooltip = "Compass: N-S, NE-SW, E-W, NW-SE (needs a reference body). MajorAxis: major, +45°, minor, +135°"
    let private profileGroupTooltip      = "Put the annotation and its profiles into a group of their own, named after the annotation"

    let viewAnnotationToolsHorizontal (paletteFile : string) (planet : aval<Planet>) (model:AdaptiveDrawingModel) =
        let geometryTooltip (i : Geometry) : string =
            match i with 
            | Geometry.Point        -> "A single point measurement on the surface."
            | Geometry.Line         -> "Pick two points on the surface to create a line connecting them. The line depends on the projection mode."
            | Geometry.Polyline     -> "Pick an arbitrary number of points on the surface to create a polyline connecting them. The polyline depends on the projection mode."
            | Geometry.Polygon      -> "Pick an arbitrary number of points on the surface to create a closed region connecting them. The polygon depends on the projection mode."
            | Geometry.DnS          -> "Pick an arbitrary number of points on the surface to draw a polyline that is used to draw an intersecting plane using least squares computation. The vectors strike (red) and dip (green) represent the directions of least and highest inclination."
            | Geometry.AxisEllipse  -> "Pick two points to create an axis and a radius from there to draw an ellipse"
            | Geometry.Axis4PEllipse -> "Pick two points to create an axis and two more for a radius in two directions away from this axis"
            | _                     -> ""

        let projectionTooltip (i: Projection) : string =
            match i with
            | Projection.Linear     -> "Produces straight line segments as point-to-point connections with linear interpolation between them, no actual projection is performed."
            | Projection.Viewpoint  -> "Between two points the space is sampled by shooting additional rays to intersect with the surface."
            | Projection.Sky        -> "Between two points the space is sampled by shooting additional rays to intersect with the surface along the scene's up-vector."
            | _                     -> ""

        let thicknessTooltip = "Thickness of annotation"
        let samplingAmountTooltip = "Sampling amount used for annotations rendered with viewpoint or sky projection"
        let samplingUnitTooltip = "Sampling unit used for annotations rendered with viewpoint or sky projection"
        let fillTooltip = "Fill new annotations. Closed geometries only; uses the group colour"
        let fillAlphaTooltip = "Fill opacity for new annotations, 0 to 1"

        // Sampling amount/unit only drive the ray casting done for viewpoint and sky projection;
        // they are meaningless for linear projection, so the whole group is hidden there.
        let projectionUsesSampling (p : Projection) =
            match p with
            | Projection.Viewpoint | Projection.Sky -> true
            | _ -> false

        // Fill/alpha only affects closed geometries whose interior can be filled
        // (matches PackedRendering.isFillable); hidden for points, lines, polylines and DnS.
        let geometryIsFillable (g : Geometry) =
            match g with
            | Geometry.Polygon | Geometry.Ellipse | Geometry.AxisEllipse | Geometry.Axis4PEllipse -> true
            | _ -> false

        let samplingCells =
            [
                Html.Layout.boxH [ div [style "font-weight:bold"] [text "Sampling:"] ]
                Html.Layout.boxH [ Numeric.view' [InputBox] model.samplingAmount |> UI.map ChangeSamplingAmount ] |> UI.wrapToolTip DataPosition.Bottom samplingAmountTooltip
                Html.Layout.boxH [ Html.SemUi.dropDown model.samplingUnit SetSamplingUnit ] |> UI.wrapToolTip DataPosition.Bottom samplingUnitTooltip
            ]

        // no fill colour here on purpose - it follows the active group's default colour, the
        // same single source the outline colour uses (see the note above)
        let fillCells =
            [
                Html.Layout.boxH [ div [style "font-weight:bold"] [text "Fill/Alpha:"] ]
                Html.Layout.boxH [ GuiEx.iconCheckBoxSet model.fillNewAnnotations SetFillNewAnnotations ] |> UI.wrapToolTip DataPosition.Bottom fillTooltip
                Html.Layout.boxH [ Numeric.view' [InputBox] model.defaultFillAlpha |> UI.map ChangeDefaultFillAlpha ] |> UI.wrapToolTip DataPosition.Bottom fillAlphaTooltip
            ]

        let cells =
            alist {
                let! geometry = model.geometry
                let! currentPlanet = planet

                yield Html.Layout.boxH [ div [style "font-weight:bold"] [text "Annotation:"] ]
                // Axis4PEllipse is hidden from the selector for now — the geometry itself and its
                // update/rendering path stay intact, so existing annotations still load and draw.
                // With Planet.None as the reference system, geometries whose measurements need a
                // real body (DnS/TT azimuths, the ellipse surface-drape) are greyed out; the
                // SetPlanet handler resets an active one back to Line.
                let disabledGeometries =
                    if currentPlanet = Planet.None then
                        Enum.GetValues(typeof<Geometry>)
                        |> unbox<Geometry[]>
                        |> Array.filter Geometry.needsReferenceBody
                        |> HashSet.ofArray
                    else
                        HashSet.empty
                yield Html.Layout.boxH [ dropDownDisabled ( [ Geometry.Ellipse; Geometry.Axis4PEllipse ] |> HashSet.ofList ) disabledGeometries "needs a reference body" model.geometry SetGeometry geometryTooltip ]

                // grey out the projection modes this geometry cannot use (ellipses are Sky-only);
                // the options stay readable so the user sees why. SetGeometry / SetProjection keep
                // the model in the allowed set.
                let disabledProjections =
                    let allowed = Geometry.allowedProjections geometry
                    Enum.GetValues(typeof<Projection>)
                    |> unbox<Projection[]>
                    |> Array.filter (fun p -> not (List.contains p allowed))
                    |> HashSet.ofArray
                yield Html.Layout.boxH [ dropDownDisabled HashSet.empty disabledProjections "not available for this annotation type" model.projection SetProjection projectionTooltip ]

                // annotation color now comes from the active group's default color, so the tool-level color picker was removed
                yield Html.Layout.boxH [ Numeric.view' [InputBox] model.thickness |> UI.map ChangeThickness ] |> UI.wrapToolTip DataPosition.Bottom thicknessTooltip

                let! projection = model.projection
                if projectionUsesSampling projection then
                    yield! AList.ofList samplingCells

                if geometryIsFillable geometry then
                    yield! AList.ofList fillCells

                // supporting profiles (#833): generated as soon as the annotation is finished,
                // with the same settings as Properties -> Supporting Profiles
                let profiles = model.supportingProfiles
                match geometry with
                | Geometry.Polyline ->
                    let! on = profiles.autoLineament
                    yield Html.Layout.boxH [ div [style "font-weight:bold"] [text "Lineament profiles:"] ]
                    yield Html.Layout.boxH [ GuiEx.iconCheckBoxSet profiles.autoLineament SetAutoLineamentProfiles ]
                          |> UI.wrapToolTip DataPosition.Bottom "Generate perpendicular profiles when the polyline is finished"
                    if on then
                        let! mode = profiles.lineamentMode
                        yield Html.Layout.boxH [ Html.SemUi.dropDown profiles.lineamentMode SetLineamentMode ]
                              |> UI.wrapToolTip DataPosition.Bottom profilePlacementTooltip
                        match mode with
                        | LineamentProfileMode.ByCount ->
                            yield Html.Layout.boxH [ Numeric.view' [InputBox] profiles.count |> UI.map SetProfileCount ]
                                  |> UI.wrapToolTip DataPosition.Bottom profileCountTooltip
                        | _ ->
                            yield Html.Layout.boxH [ Numeric.view' [InputBox] profiles.spacing |> UI.map SetProfileSpacing ]
                                  |> UI.wrapToolTip DataPosition.Bottom profileSpacingTooltip
                        yield Html.Layout.boxH [ Numeric.view' [InputBox] profiles.length |> UI.map SetProfileLength ]
                              |> UI.wrapToolTip DataPosition.Bottom profileLengthTooltip
                        yield Html.Layout.boxH [ GuiEx.iconCheckBoxSet profiles.atStart SetProfileAtStart; text "start" ]
                              |> UI.wrapToolTip DataPosition.Bottom profileAtStartTooltip
                        yield Html.Layout.boxH [ GuiEx.iconCheckBoxSet profiles.atEnd SetProfileAtEnd; text "end" ]
                              |> UI.wrapToolTip DataPosition.Bottom profileAtEndTooltip
                        yield Html.Layout.boxH [ GuiEx.iconCheckBoxSet profiles.groupWithParent SetProfileGroupWithParent; text "group" ]
                              |> UI.wrapToolTip DataPosition.Bottom profileGroupTooltip
                | Geometry.AxisEllipse | Geometry.Axis4PEllipse | Geometry.Ellipse ->
                    let! on = profiles.autoCrater
                    yield Html.Layout.boxH [ div [style "font-weight:bold"] [text "Crater profiles:"] ]
                    yield Html.Layout.boxH [ GuiEx.iconCheckBoxSet profiles.autoCrater SetAutoCraterProfiles ]
                          |> UI.wrapToolTip DataPosition.Bottom "Generate 4 profiles through the centre, rim to rim, when the ellipse is finished"
                    if on then
                        yield Html.Layout.boxH [ Html.SemUi.dropDown profiles.ellipseMode SetProfileEllipseMode ]
                              |> UI.wrapToolTip DataPosition.Bottom profileDirectionsTooltip
                        yield Html.Layout.boxH [ GuiEx.iconCheckBoxSet profiles.groupWithParent SetProfileGroupWithParent; text "group" ]
                              |> UI.wrapToolTip DataPosition.Bottom profileGroupTooltip
                | _ -> ()
            //  yield Html.Layout.boxH [ Html.SemUi.dropDown model.semantic SetSemantic ]
            }

        table [clazz "ui table inverted segment"; style "backgroundColor: transparent"] [
            tbody [] [ Incremental.tr AttributeMap.empty cells ]
        ]
                    
    /// Selection still wins over the category color, which in turn overrides the
    /// annotation's own color while the Color by Category panel is enabled.
    let mkColor (cbc : AdaptiveColorByCategoryModel) (model : AdaptiveGroupsModel) (a : AdaptiveAnnotation) =
        model.selectedLeaves.Content
            |> AVal.bind (fun selected ->
                if HashSet.exists (fun x -> x.id = a.key) selected then
                    AVal.constant C4b.VRVisGreen
                else
                    cbc.enabled
                    |> AVal.bind (function
                        | true  -> ColorByCategory.resolveAdaptive cbc a
                        | false -> a.color.c)
            )
    
    let isSingleSelect (model : AdaptiveGroupsModel) (a : AdaptiveAnnotation) =
        model.singleSelectLeaf |> AVal.map( fun x -> 
            match x with 
            | Some selected -> selected = a.key
            | None -> false )
    
               
    
    let viewAnnotations (annotations : alist<AdaptiveAnnotation>) : alist<DomNode<Action>> =      
        annotations 
        |> AList.map(fun a ->
            div [clazz "item"] [
                i [clazz "large Sticky Note middle aligned icon"] []
                div [clazz "content"] [
                    div [clazz "header"] [Incremental.text (a.geometry |> AVal.map(string))]
                    div [clazz "description"] [Incremental.text (a.points |> AList.count |> AVal.map(string))]
                ]
            ]
        )
                     
    /// A click that tells whether Shift was held (range selection in the annotation list).
    let onClickShift (f : bool -> 'msg) =
        onEvent "onclick" [ "event.shiftKey" ] (fun args ->
            match args with
            | shift :: _ -> f (shift.Trim().Trim('"') = "true")
            | []         -> f false)

    /// height of one annotation row in the list; rows are windowed (#900) and must not vary
    let annotationRowHeight = 42.0

    let viewAnnotationItem
        (cbc          : AdaptiveColorByCategoryModel)
        (path         : list<Index>)
        (model        : AdaptiveGroupsModel)
        (singleSelect : AdaptiveAnnotation*list<Index> -> DrawingAction)
        (multiSelect  : AdaptiveAnnotation*list<Index> -> DrawingAction)
        (lift         : GroupsAppAction -> DrawingAction) 
        (a            : AdaptiveAnnotation) 
        : DomNode<DrawingAction> =
            
            // Shift+click on the name or the icon selects the range from the last clicked row
            let rangeSelect () = lift (GroupsAppAction.SelectLeafRange (path, a.key))
            let singleSelect = fun shift -> if shift then rangeSelect () else singleSelect(a,path)
            let multiSelect  = fun shift -> if shift then rangeSelect () else multiSelect(a,path)
            
            let ac = sprintf "color: %s" (Html.color C4b.White)
            
            let visibleIcon = 
                amap {
                    yield onMouseClick (fun _ -> lift <| GroupsAppAction.ToggleChildVisibility (a.key,path))
                    let! visible = a.visible
                    if visible then 
                        yield clazz "unhide icon" 
                    else 
                        yield clazz "hide icon"
                } |> AttributeMap.ofAMap

            let iconAttributes =
                amap {                  
                    yield clazz "cube middle aligned icon"
                    yield onClickShift multiSelect

                    let! guh = model.selectedLeaves.Content
                    let! c = mkColor cbc model a
                    let s = style (sprintf "color: %s" (Html.color c))
                    yield s
                } |> AttributeMap.ofAMap
            
            let headerColor = 
                (isSingleSelect model a) 
                |> AVal.map(fun x -> 
                    if x then 
                        C4b.VRVisGreen
                    else
                        C4b.Gray
                    |> Html.color 
                    |> sprintf "color: %s"
                ) 

            let headerAttributes =
                amap {
                    yield onClickShift singleSelect
                    //let! selected = isSingleSelect model a
                    //yield if selected then style ("text-transform:uppercase") else style "text-transform:none"
                } |> AttributeMap.ofAMap

            let headerText = 
                adaptive {
                    let! geometry = a.geometry
                    let! semantic = a.semanticId
                    let! semanticType = a.semanticType
                    let! text = a.text

                    return 
                        match semanticType with
                        | SemanticType.Undefined ->
                            match text with
                            | "" ->  
                                geometry  |> sprintf "%A"
                            | _ -> 
                                sprintf "%s (%A)" text geometry
                        | _ -> 
                            let (SemanticId s) = semantic
                            s
            
                }
            
            // Shift+click must not highlight the text between the two rows; cancelling only the
            // shift-mousedown keeps names and descriptions selectable for copying
            div [clazz "item"; style (VirtualList.rowStyle annotationRowHeight)
                 clientEvent "onmousedown" "if (event.shiftKey) event.preventDefault();"] [
                Incremental.i iconAttributes AList.empty
                div [clazz "content"] [                  
                
                    //header
                    yield Incremental.div (AttributeMap.ofList [style ac]) (
                        alist {                          
                            //yield div[][
                            let! hc = headerColor
                            // inline, so the icons share its line and the row keeps its fixed height (#900)
                            yield div [clazz "header"; style (hc + "; display: inline-block; margin-right: 4px")] [
                                Incremental.span headerAttributes ([Incremental.text headerText] |> AList.ofList)
                            ]
                            yield Incremental.i visibleIcon AList.empty 
                                |> UI.wrapToolTip DataPosition.Bottom "Toggle Visible"
                            yield 
                                i [clazz "home icon"; onClick (fun _ -> FlyToAnnotation a.key)] [] 
                                    |> UI.wrapToolTip DataPosition.Bottom "FlyTo" 
                        } 
                    )

                    //description
                    let desc = AVal.map2 (fun x y -> sprintf "#Points: %A | taken on: %A" x y) (a.points |> AList.count) a.surfaceName
                    yield div [clazz "description";style ac ] [Incremental.text desc]
                ]
            ]                            

    let staticClickIcon (icon : string) (toolTipText : string) (onClickAction : 'a) : DomNode<'a> =
        if toolTipText.IsEmptyOrNull() then
            i [clazz icon; onClick (fun _ -> onClickAction)] []
        else
            i [clazz icon; onClick (fun _ -> onClickAction)] [] |> UI.wrapToolTip DataPosition.Bottom toolTipText
                
    let rec viewTree (cbc : AdaptiveColorByCategoryModel) path (group : AdaptiveNode) (model : AdaptiveGroupsModel) (lookup : amap<Guid, AdaptiveAnnotation>) : DomNode<DrawingAction> =
                                                  
        let setActiveAttributes = GroupsApp.setActiveGroupAttributeMap path model group GroupsMessage
                       
        let colorAttributes = GroupsApp.treeItemColorAttributes ""
        let desc =
            Incremental.div colorAttributes <| AList.ofList [
                Incremental.text group.name
                Incremental.i setActiveAttributes AList.empty 
                |> UI.wrapToolTip DataPosition.Bottom "Set active"
                  
                i [clazz "plus icon"; onMouseClick (fun _ -> GroupsMessage(GroupsAppAction.AddGroup path))] [] 
                |> UI.wrapToolTip DataPosition.Bottom "Add Group"

                staticClickIcon "unhide icon" "Show All" (GroupsMessage(GroupsAppAction.SetVisibility(path,true)))
                staticClickIcon "hide icon"   "Hide All" (GroupsMessage(GroupsAppAction.SetVisibility(path,false)))

                staticClickIcon "bookmark icon"         "Select All"   (GroupsMessage(GroupsAppAction.SetSelection(path,true)))
                staticClickIcon "bookmark outline icon" "Deselect All" (GroupsMessage(GroupsAppAction.SetSelection(path,false)))

                staticClickIcon "calculator icon"       "Recalculate selected Polygon Measurements" (RecalculateMeasurements)

                ColorPicker.view group.defaultColor
                |> UI.map (fun a -> GroupsMessage(GroupsAppAction.SetGroupDefaultColor(path, a)))
                |> UI.wrapToolTip DataPosition.Bottom "Default color for new annotations in this group"
            ]
           
        let itemAttributes =
            amap {
                yield onMouseClick (fun _ -> DrawingAction.GroupsMessage(GroupsAppAction.ToggleExpand path))
                let! expanded = group.expanded
                if expanded then
                    yield clazz "icon outline open folder"
                else
                    yield clazz "icon outline folder"
                // the icon is a sibling of the (white) description div and would
                // otherwise inherit semantic ui's default (black) on our dark background
                yield style ("overflow-y : visible; " + GroupsApp.treeItemColorStyle)
            } |> AttributeMap.ofAMap
          
        let childrenAttribs =
            amap {
                yield clazz "list"
                let! isExpanded = group.expanded
                if (not isExpanded) then 
                    yield style "display:none"                             
            }         

        let singleSelect = 
            fun (a:AdaptiveAnnotation,path:list<Index>) -> 
                DrawingAction.GroupsMessage(GroupsAppAction.PlainSelectLeaf (path, a.key))

        let multiSelect = 
            fun (a:AdaptiveAnnotation,path:list<Index>) -> 
                DrawingAction.GroupsMessage(GroupsAppAction.AddLeafToSelection (path, a.key, ""))

        let lift = fun (a:GroupsAppAction) -> (GroupsMessage a)

        let subNodes = 
            group.subNodes 
            |> AList.mapi (fun i v -> viewTree cbc (i::path) v model lookup)
                    
        // leaves whose annotation exists, in leaf order; one O(n) pass per change instead of
        // an adaptive lookup per leaf. IndexList.choose keeps the leaves' indices, so an edit
        // stays a one-row delta.
        let annos =
            AVal.map2 (fun (leaves : IndexList<Guid>) (flat : HashMap<Guid, AdaptiveAnnotation>) ->
                leaves |> IndexList.choose (fun id -> HashMap.tryFind id flat)
            ) group.leaves.Content lookup.Content
            |> AList.ofAVal

        // only the rows in view reach the DOM (#900): thousands of annotations used to take
        // the browser minutes to lay out
        let annoList =
            annos
            |> VirtualList.view "list" "60vh" annotationRowHeight
                (fun a -> a.key) model.singleSelectLeaf // follows a selection made in 3D
                (viewAnnotationItem cbc path model singleSelect multiSelect lift)

        div [ clazz "item"] [
            Incremental.i itemAttributes AList.empty
            div [ clazz "content" ] [
                div [ clazz "description noselect"] [desc]
                Incremental.div (AttributeMap.ofAMap childrenAttribs) <|
                    alist {
                        let! expanded = group.expanded
                        if expanded then yield! subNodes
                        else ()
                    }
                Incremental.div AttributeMap.empty <|
                    alist {
                        let! expanded = group.expanded
                        if expanded then yield annoList
                        else ()
                    }
            ]
        ]
          
    let toAdaptiveAnnotation (leaf : AdaptiveLeafCase) =
        match leaf with 
        | AdaptiveAnnotations a -> a
        | _ -> leaf |> sprintf "wrong type %A; expected AdaptiveAnnotations'" |> failwith

    let viewAnnotationGroups (model:AdaptiveDrawingModel) =
        let a =
          model.annotations.flat
            |> AMap.map(fun _ v -> v |> toAdaptiveAnnotation)

        require GuiEx.semui (
            let tree = viewTree model.colorByCategory [] model.annotations.rootGroup model.annotations a
            //Incremental.div (AttributeMap.ofList [clazz "ui list"]) ([])
            div [clazz "ui list"] [tree]
        )

    /// Supporting profiles (#833): generates profiles from the single-selected polyline, line
    /// or ellipse. The settings shown follow its type; the outcome of the last run is listed
    /// below the button, because a refused generation creates nothing else to look at.
    let viewSupportingProfiles (model : AdaptiveDrawingModel) : DomNode<DrawingAction> =
        let s = model.supportingProfiles

        let selectedGeometry =
            adaptive {
                match! model.annotations.singleSelectLeaf with
                | None -> return None
                | Some id ->
                    match! AMap.tryFind id model.annotations.flat with
                    | Some (AdaptiveAnnotations a) ->
                        let! g = a.geometry
                        return Some g
                    | _ -> return None
            }

        let generate =
            div [style "padding-top: 5px"] [
                button [clazz "ui tiny button pro3d-generate-profiles"; onClick (fun _ -> GenerateSupportingProfiles None)] [
                    text "Generate profiles"
                ]
                |> UI.wrapToolTip DataPosition.Bottom "Adds Sky lines, grouped with the annotation (or to the active group with Group off); all or none, one undo step"
            ]

        let content =
            alist {
                let! geometry = selectedGeometry
                match geometry with
                | Some (Geometry.Polyline | Geometry.Line) ->
                    let! mode = s.lineamentMode
                    yield Html.table [
                        Html.row "Placement:" [ Html.SemUi.dropDown s.lineamentMode SetLineamentMode
                                                |> UI.wrapToolTip DataPosition.Bottom profilePlacementTooltip ]
                        match mode with
                        | LineamentProfileMode.ByCount ->
                            Html.row "Count:" [ Numeric.view' [InputBox] s.count |> UI.map SetProfileCount
                                                |> UI.wrapToolTip DataPosition.Bottom profileCountTooltip ]
                        | _ ->
                            Html.row "Spacing (m):" [ Numeric.view' [InputBox] s.spacing |> UI.map SetProfileSpacing
                                                      |> UI.wrapToolTip DataPosition.Bottom profileSpacingTooltip ]
                        Html.row "Length (m):"  [ Numeric.view' [InputBox] s.length  |> UI.map SetProfileLength
                                                  |> UI.wrapToolTip DataPosition.Bottom profileLengthTooltip ]
                        Html.row "At start:" [ GuiEx.iconCheckBoxSet s.atStart SetProfileAtStart
                                               |> UI.wrapToolTip DataPosition.Bottom profileAtStartTooltip ]
                        Html.row "At end:"   [ GuiEx.iconCheckBoxSet s.atEnd SetProfileAtEnd
                                               |> UI.wrapToolTip DataPosition.Bottom profileAtEndTooltip ]
                        Html.row "Group:"    [ GuiEx.iconCheckBoxSet s.groupWithParent SetProfileGroupWithParent
                                               |> UI.wrapToolTip DataPosition.Bottom profileGroupTooltip ]
                    ]
                    yield generate
                | Some (Geometry.AxisEllipse | Geometry.Axis4PEllipse | Geometry.Ellipse) ->
                    yield Html.table [
                        Html.row "Directions:" [ Html.SemUi.dropDown s.ellipseMode SetProfileEllipseMode
                                                 |> UI.wrapToolTip DataPosition.Bottom profileDirectionsTooltip ]
                        Html.row "Group:"      [ GuiEx.iconCheckBoxSet s.groupWithParent SetProfileGroupWithParent
                                                 |> UI.wrapToolTip DataPosition.Bottom profileGroupTooltip ]
                    ]
                    yield generate
                | _ ->
                    yield div [style "font-style:italic"] [
                        text "Select a polyline, a line or an ellipse to generate profiles from it."
                    ]

                let! message = s.message
                match message with
                | Some m -> yield div [clazz "pro3d-profiles-message"; style "padding-top: 5px"] [ text m ]
                | None   -> ()
            }

        require GuiEx.semui (
            Incremental.div (AttributeMap.ofList [clazz "pro3d-supporting-profiles"]) content
        )

