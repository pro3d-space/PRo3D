namespace PRo3D

open System
open System.Collections.Concurrent
open System.IO
open System.Diagnostics

open Adaptify.FSharp.Core

open Aardvark.Base
open Aardvark.Base.Geometry
open FSharp.Data.Adaptive
open FSharp.Data.Adaptive.Operators
open Aardvark.Rendering
open Aardvark.SceneGraph
open Aardvark.Rendering.Text
open Aardvark.UI
open Aardvark.UI.Operators
open Aardvark.UI.Primitives
open Aardvark.UI.Trafos
open Aardvark.UI.Animation
open Aardvark.Application

open Aardvark.Data.Opc
open Aardvark.SceneGraph.SgPrimitives.Sg
open Aardvark.VRVis

open PRo3D
open PRo3D.Base
open PRo3D.Base.Gis
open PRo3D.Base.Annotation
open PRo3D.Core
open PRo3D.Core.SequencedBookmarks
open PRo3D.Core.Drawing
open PRo3D.Navigation2
open PRo3D.Bookmarkings

open PRo3D.Core.Surface
open PRo3D.Viewer

open PRo3D.SimulatedViews
//open PRo3D.Minerva
//open PRo3D.Linking
open PRo3D.ViewerLenses

open Aardvark.UI.Primitives.Golden

open Aether
open Aether.Operators
open Chiron 
open PRo3D.Core.Surface
open Aardvark.UI.Animation.Deprecated
open PRo3D.SimulatedViews.SnapshotApp
open MapViewCameraController

type UserFeedback<'a> = {
    id      : string
    text    : string
    timeout : int
    msg     : 'a
}

module UserFeedback =

    let create duration text =
        {
            id      = System.Guid.NewGuid().ToString()
            text    = text
            timeout = duration
            msg     = ViewerAction.NoAction ""
        }

    let createWorker (feedback: UserFeedback<ViewerAction>) =
        proclist {
            yield UpdateUserFeedback ""
            yield UpdateUserFeedback feedback.text
            yield feedback.msg
      
            do! Proc.Sleep feedback.timeout
            yield ThreadsDone feedback.id
        }

    let queueFeedback fb m =
        { m with scene = { m.scene with feedbackThreads = ThreadPool.add fb.id (fb |> createWorker) m.scene.feedbackThreads }}

    /// As queueFeedback, shown `delayMs` later: for a message raised while another worker's
    /// text may still be on its way, e.g. the import's "Importing OPCs..." (#898). The newest
    /// text wins, so the later one has to arrive last.
    let queueFeedbackAfter (delayMs : int) fb m =
        let worker =
            proclist {
                do! Proc.Sleep delayMs
                yield UpdateUserFeedback fb.text
                do! Proc.Sleep fb.timeout
                yield ThreadsDone fb.id
            }
        { m with scene = { m.scene with feedbackThreads = ThreadPool.add fb.id worker m.scene.feedbackThreads }}

module ViewerApp =         
    let dataSamples = 4

    let lookAtData (m: Model) =         
        let bb = m |> Optic.get _sgSurfaces |> HashMap.toSeq |> Seq.map(fun (_,x) -> x.globalBB) |> Box3d
        let view = CameraView.lookAt bb.Max bb.Center m.scene.referenceSystem.up.value             

        Optic.set _view view m

    let lookAtBoundingBox (bb: Box3d) (m: Model) =
        let view = ReferenceSystem.bodyAwareLookAt m.scene.referenceSystem bb.Max bb.Center
        m |> Optic.set _view view
    
    let lookAtSurface (m: Model) id =
        let surf = m |> Optic.get _sgSurfaces |> HashMap.tryFind id
        match surf with
        | Some s ->
            let bb = s.globalBB
            m |> lookAtBoundingBox s.globalBB
        | None -> m

    let logScreen timeout text m = 
        let feedback = {
            id      = System.Guid.NewGuid().ToString()
            text    = text
            timeout = timeout
            msg     = ViewerAction.NoAction ""
        }
        m |> UserFeedback.queueFeedback feedback

    let logScreenOption timeout text m = 
        text 
        |> Option.map (fun t -> logScreen timeout t m)
        |> Option.defaultValue m


    let stash (model : Model) =
        { model with past = Some model.drawing; future = None }

    /// Samples the chosen surface scalar layer at every annotation control point, for Color by
    /// Category's "surface attribute" mode. Reuses `ProfileAttributeExtraction.sampleAt` (ray
    /// straight down at each point, KdTree intersection, barycentric interpolation over the
    /// `.aara` grid) — the same primitive the annotation export and the 3D cursor use, and the
    /// same shared `Picking.cache`. Runs on the UI thread: O(total control points) ray casts, and
    /// the first hit on a cold patch pulls its ~4 MB position grid, so it is manual (a button) and
    /// not automatic. Only the chosen per-vertex layer is read; a layer that exists only as an
    /// attribute texture is not sampled and shows as "no value".
    ///
    /// The sampled values depend only on the control points, the surfaces and the planet — never
    /// on the camera. `sampleAt` derives its own body-local up per point for exactly that reason,
    /// which is also why the store's stamp hashes the planet rather than `refSys.up`.
    let sampleSurfaceForCbc (m : Model) (layer : string) : SurfaceSampleStore =
        if layer = "" then SurfaceSampleStore.empty
        else
            let refSys   = m.scene.referenceSystem
            let surfaces = m.scene.surfacesModel
            let observerSystem     = Gis.GisApp.getObserverSystem m.scene.gisApp
            let observedSystem (v : SurfaceId) = Gis.GisApp.getSpiceReferenceSystem m.scene.gisApp v
            let mutable cache = PRo3D.Picking.cache
            let wanted (name : string) = String.Equals(name, layer, StringComparison.OrdinalIgnoreCase)

            let annos = m.drawing.annotations.flat |> Leaf.toAnnotations |> HashMap.toList

            let entries =
                annos
                |> List.map (fun (key, a) ->
                    let pts = a.points |> IndexList.toArray
                    let values =
                        pts |> Array.map (fun p ->
                            let hit, c =
                                ProfileAttributeExtraction.sampleAt
                                    surfaces refSys observedSystem observerSystem wanted cache p
                            cache <- c
                            match hit with
                            | Some h ->
                                h.attributes
                                |> List.tryFind (fun sa -> String.Equals(sa.name, layer, StringComparison.OrdinalIgnoreCase))
                                |> Option.bind (fun sa -> Array.tryHead sa.values)
                                |> Option.defaultValue nan
                            | None -> nan)
                    let finite = values |> Array.filter (fun v -> not (Double.IsNaN v))
                    key, { values = values
                           mean   = if finite.Length = 0 then nan else Array.average finite })
                |> HashMap.ofList

            PRo3D.Picking.cache <- cache
            let stampAnnos = annos |> List.map (fun (k, a) -> k, a.points |> IndexList.toArray)
            { layer   = layer
              stamp   = ColorByCategory.stampOf layer refSys.planet stampAnnos
              entries = entries }


    let mrefConfig : MInnerConfig<AdaptiveViewConfigModel> =
        {
            getArrowLength    = fun (x:AdaptiveViewConfigModel) -> x.arrowLength.value
            getArrowThickness = fun (x:AdaptiveViewConfigModel) -> x.arrowThickness.value
            getNearDistance   = fun (x:AdaptiveViewConfigModel) -> x.nearPlane.value
            getHorizontalFieldOfView = fun (x:AdaptiveViewConfigModel) -> 
                                            x.frustumModel.frustum 
                                            |> AVal.map Frustum.horizontalFieldOfViewInDegrees
        }
    
    let drawingConfig : DrawingApp.SmallConfig<ReferenceSystem> =
        { 
            up     = (ReferenceSystem.up_     >-> V3dInput.value_) |> Aether.toBase
            north  = (ReferenceSystem.northO_ |> Aether.toBase) //  |. V3dInput.Lens.value)
            planet = (ReferenceSystem.planet_ |> Aether.toBase)
        }

    let mdrawingConfig : DrawingApp.MSmallConfig<AdaptiveViewConfigModel> =
        {            
            getNearPlane        = fun x -> x.nearPlane.value
            getHfov             = fun (x:AdaptiveViewConfigModel) -> x.frustumModel.frustum 
                                                                     |> AVal.map Frustum.horizontalFieldOfViewInDegrees //((AVal.init 60.0) :> aval<float>)
            getArrowThickness   = fun (x:AdaptiveViewConfigModel) -> x.arrowThickness.value
            getArrowLength      = fun (x:AdaptiveViewConfigModel) -> x.arrowLength.value
            getDnsPlaneSize     = fun (x:AdaptiveViewConfigModel) -> x.dnsPlaneSize.value
            // shared with the CPU occlusion test of annotation selection (DrawingApp.pointVisible)
            getOffset           = fun (x:AdaptiveViewConfigModel) -> AVal.constant PRo3D.Base.Shader.DepthOffset.annotationWorld //x.offset.value
            getPickingTolerance = fun (x:AdaptiveViewConfigModel) -> x.pickingTolerance.value
            getFillReach        = fun (x:AdaptiveViewConfigModel) ->
                                      (x.fillReachAuto, x.fillReach.value) ||> AVal.map2 (fun auto metres ->
                                          if auto then FillReach.Auto else FillReach.Metres metres)
        }

    let navConf : Navigation.smallConfig<ViewConfigModel, ReferenceSystem> =
        {
            navigationSensitivity = ViewConfigModel.navigationSensitivity_ >-> NumericInput.value_ |> Aether.toBase
            up                    = ReferenceSystem.up_ >-> V3dInput.value_  |> Aether.toBase
            north                 = ReferenceSystem.north_ >-> V3dInput.value_ |> Aether.toBase
            northO                = ReferenceSystem.northO_ |> Aether.toBase
            frustum               = ViewConfigModel.frustumModel_ >-> FrustumModel.frustum_ |> Aether.toBase
            windowSize            = ViewConfigModel.frustumModel_ >-> FrustumModel.windowSize_ |> Aether.toBase
            planet                = (ReferenceSystem.planet_ |> Aether.toBase)
        }

    /// Which mouse buttons the camera listens to right now. In Direct Tool Mode the
    /// left button belongs to the active tool, so `Navigation.update` drops its
    /// presses and moves its look gesture onto the right button; Ctrl hands the left
    /// button back to the camera. See docs/DirectToolMode.md.
    let mouseScheme (m : Model) : Navigation.MouseScheme =
        { directToolMode = m.directToolMode; ctrlFlag = m.ctrlFlag }

    /// True when the active drawing/picking tool owns the left mouse button right now.
    /// The classic scheme arms the tool while Ctrl is held; Direct Tool Mode inverts that,
    /// so the tool is armed *unless* Ctrl is held. This - together with the active
    /// interaction - is the whole arming decision: the scene-event handlers, the surface-pick
    /// gate (`ViewerUtils.toolArmed`) and `allowAnnotationPicking` all consult it, and
    /// `DrawingModel` no longer carries draw/pick flags. See docs/DirectToolMode.md.
    let toolArmed (m : Model) : bool = m.ctrlFlag <> m.directToolMode

    /// The box rectangle needs the tool gate for its whole drag: when a Ctrl key event takes
    /// the left button back for the camera, drop it at once instead of on the next move.
    let dropBoxIfDisarmed (m : Model) : Model =
        if m.multiSelectBox.IsSome && not (toolArmed m) then { m with multiSelectBox = None }
        else m

    let mutable cache = HashMap.Empty

    /// When the scene body became a small body (Phobos, Deimos, Didymos, Dimorphos), the main
    /// view switches to MapView, the top-down north-up view these bodies are navigated in
    /// (#898, docs/MapView.md). Only on a change of body and only from another mode; scene load
    /// and bookmarks restore their saved mode without coming here. Returns whether it switched.
    ///
    /// `overview`: also move the camera out to an overview of the body -- same direction from
    /// the centre, 3.5 body radii out -- for a freshly imported OPC, whose import framing puts
    /// the camera at a corner of its bounding box, tens of metres above a small body.
    let private withMapViewForSmallBody (overview : bool) (planetBefore : Planet) (m : Model) : Model * bool =
        let planet = m.scene.referenceSystem.planet
        if planet <> planetBefore
           && CooTransformation.isSmallBody planet
           && m.navigation.navigationMode <> NavigationMode.MapView then
            let navigation =
                let location = m.navigation.camera.view.Location
                match overview, CooTransformation.tryGetBodyRadius planet location with
                | true, Some radius when location.Length > 0.0 && location.Length < 3.5 * radius ->
                    let view = CameraView.lookAt (location.Normalized * (3.5 * radius)) V3d.Zero m.navigation.camera.view.Up
                    { m.navigation with camera = { m.navigation.camera with view = view } }
                | _ -> m.navigation
            let nav, _ =
                Navigation.update m.scene.config m.scene.referenceSystem navConf m.userPreferences true None
                    navigation (Navigation.Action.SetNavigationMode NavigationMode.MapView) (mouseScheme m)
            Log.line "[SceneBody] %A is a small body: MapView" planet
            ({ m with navigation = nav } |> Optic.set _animationView nav.camera.view), true
        else m, false

    /// A scene body change by the user (top bar, GIS view): MapView for a small body, said in
    /// the top-right notice (#898).
    let private afterSceneBodyChange (planetBefore : Planet) (m : Model) : Model =
        match withMapViewForSmallBody false planetBefore m with
        | m, true -> m |> logScreen 5000 (sprintf "Scene body %A: switched to MapView" m.scene.referenceSystem.planet)
        | m, false -> m

    /// On the first import into a scene that observes no body: the body the imported OPCs'
    /// metadata names for sure (OpcMetadata.bodyOf), if PRo3D knows it, becomes the scene body
    /// -- the planet and the GIS observing it in its fixed frame, as picking the planet does
    /// (#894, docs/SceneBody.md). Nothing is set when no OPC names a body, or when two name
    /// different ones. Returns what to tell the user.
    let private withBodyFromOpcMetadata (m : Model) : Model * Option<string> =
        let bodies =
            m.scene.surfacesModel.surfaces.flat
            |> HashMap.toList
            |> List.choose (fun (_, leaf) ->
                match leaf with
                | Leaf.Surfaces s ->
                    s.opcxPath
                    |> Option.bind (fun opcx -> OpcMetadata.bodyOf opcx (OpcMetadata.tryReadForOpcxCached opcx))
                    |> Option.bind (fun (name, source) ->
                        PRo3D.Base.Gis.SceneBody.tryPlanet (EntitySpiceName name)
                        |> Option.filter (fun p -> (PRo3D.Base.Gis.SceneBody.trySpice p).IsSome)
                        |> Option.map (fun planet -> planet, source))
                | _ -> None)
        match bodies |> List.map fst |> List.distinct with
        | [ planet ] ->
            let source = bodies |> List.tryHead |> Option.map snd |> Option.defaultValue ""
            Log.line "[SceneBody] first import: %A from %s" planet source
            SceneBodySync.setPlanet planet m, Some (sprintf "Scene body set to %A, from %s" planet source)
        | [] -> m, None
        | several ->
            Log.warn "[SceneBody] first import: the OPCs name different bodies %A, none set" several
            m, None

    let updateSceneWithNewSurface (m: Model) =
        let sgSurfaces = 
            m.scene.surfacesModel.sgSurfaces 
            |> HashMap.toList 
            |> List.map snd
        
        match sgSurfaces |> List.tryHead with
        | Some v ->
            let fullBb = 
                sgSurfaces 
                |> List.map(fun x -> x.globalBB) 
                |> Box3d
                |> Box3d.extendBy(v.globalBB)                            

            // useful default viewpoint after 2nd import
            match m.scene.firstImport with                  
            | true -> 
                // an empty scene takes the body its first OPCs name for sure (#894)
                let planetBefore = m.scene.referenceSystem.planet
                let m, bodyMessage =
                    match m.scene.gisApp.defaultObservationInfo.observer with
                    | None -> withBodyFromOpcMetadata m
                    | Some _ -> m, None
                // A scene body the GIS already observes was declared, not guessed: do not
                // second-guess it from the data's radius, only place the cross (#758).
                let refAction =
                    match m.scene.gisApp.defaultObservationInfo.observer with
                    | Some _ -> ReferenceSystemAction.UpdateUpNorth(fullBb.Center)
                    | None   -> ReferenceSystemAction.InferCoordSystem(fullBb.Center)
                let (refSystem',_)= 
                    ReferenceSystemApp.update 
                        m.scene.config 
                        LenseConfigs.referenceSystemConfig 
                        (m.scene.referenceSystem) 
                        refAction

                let navigation' =  { m.navigation with exploreCenter = fullBb.Center} 
                { m with 
                    navigation = navigation'
                    scene = { m.scene with referenceSystem = refSystem'; firstImport = false }
                } 
                |> SceneLoader.updateCameraUp
                |> lookAtBoundingBox v.globalBB
                // a small body found above: MapView, after the camera is placed on the data (#898)
                |> fun m ->
                    let m, mapView =
                        match bodyMessage with
                        | Some _ -> withMapViewForSmallBody true planetBefore m
                        | None -> m, false
                    // shown after the import's own "Importing OPCs..." notice, which it would
                    // otherwise race with
                    let say text = m |> UserFeedback.queueFeedbackAfter 500 (UserFeedback.create 6000 text)
                    match bodyMessage, mapView with
                    | Some text, true -> say (text + " - switched to MapView")
                    | Some text, false -> say text
                    | None, _ -> m
            | _-> m          
        | None -> m

    let isGrabbed (model: Model) =
        let sel = Optic.get _selectedSurface model |> Option.bind(fun x -> Optic.get _sgSurfaces model |> HashMap.tryFind x)
        match sel with
        | Some s -> s.trafo.grabbed.IsSome
        | None -> false       

    let private createAnimation (pos: V3d) (forward: V3d) (up : V3d) (animationsOld: AnimationModel) : AnimationModel =                                    
        CameraAnimations.animateForwardAndLocation pos forward up 3.5 "ForwardAndLocation2s"
        |> AnimationAction.PushAnimation 
        |> AnimationApp.update animationsOld


    let private updateReferenceSystemAt (action : V3d -> ReferenceSystemAction) (pos : V3d) (m : Model) =
        let (refSystem',_) =
            pos
            |> action
            |> ReferenceSystemApp.update
                m.scene.config
                LenseConfigs.referenceSystemConfig
                m.scene.referenceSystem

        { m with scene = { m.scene with referenceSystem = refSystem' }}

    /// places the reference system at pos - moves the coordinate cross there
    let private updateUpNorthForPosition (pos : V3d) (m : Model) =
        updateReferenceSystemAt ReferenceSystemAction.UpdateUpNorth pos m

    let private createMultiSelectBox (startPoint: V2i) (viewPortSize: V2i) (currentPoint: V2i) =
        let clippingBox = Box2i.FromSize viewPortSize
        let newRenderBox = Box2i.FromPoints(clippingBox.Clamped(startPoint), clippingBox.Clamped(currentPoint)) // limited to rendercontrol-size!
                
        let ndc (v:V2i) = (((V2d v) / V2d viewPortSize) - V2d 0.5) * V2d(2.0, -2.0) // range [-1.0,1.0]
        let min = ndc newRenderBox.Min
        let max = ndc newRenderBox.Max
        let viewBox = Box3d.FromPoints(V3d(min, 0.0), V3d(max, 1.0))
        //Log.line "viewBox - min: %A\nviewBox - max:%A" viewBox.Min viewBox.Max

        (newRenderBox, viewBox)

    /// Surface comparison (PRo3D.SimulatedViews/Comparison). It may also change surfaces:
    /// computing statistics makes the two compared surfaces visible and active.
    let private updateComparison (msg : Comparison.ComparisonAction) (m : Model) =
        let bookmarks =
            m.scene.bookmarks.flat
            |> HashMap.choose (fun _ x -> match x with Leaf.Bookmarks b -> Some b | _ -> None)
        let comparisonApp, surfacesModel =
            ComparisonApp.update
                m.scene.comparisonApp
                m.scene.surfacesModel
                m.scene.referenceSystem
                // the SPICE placement the surfaces are drawn and picked with
                { observed = Gis.GisApp.getSpiceReferenceSystem m.scene.gisApp
                  observer = Gis.GisApp.getObserverSystem m.scene.gisApp }
                (m.drawing.annotations.flat |> Leaf.toAnnotations)
                bookmarks
                msg
        { m with scene = { m.scene with surfacesModel = surfacesModel; comparisonApp = comparisonApp } }

    /// Imported annotations get fresh keys, so they cannot collide with the scene's. Generated
    /// profiles point at their parent by key (#833), so their links move along with it.
    let rekeyImported (groups : GroupsModel) : GroupsModel =
        let renamed = System.Collections.Generic.Dictionary<Guid, Guid>()
        let fresh (old : Guid) =
            let key = Guid.NewGuid()
            renamed.[old] <- key
            key
        groups
        |> GroupsModel.patchNames fresh
        |> SupportingProfiles.relinkProfiles (fun old ->
            match renamed.TryGetValue old with
            | true, key -> Some key
            | _         -> None)

    /// Drops a point onto the active surfaces along its local up: the sky ray of the drawing
    /// tools, for operations that place vertices of their own (union, cut, supporting profiles).
    let private skyProjection (m : Model) : V3d -> Option<V3d> =
        let observerSystem = Gis.GisApp.getObserverSystem m.scene.gisApp
        let observedSystem (v : SurfaceId) = Gis.GisApp.getSpiceReferenceSystem m.scene.gisApp v
        let onlyActive (_ : Guid) (l : Leaf) (_ : SgSurface) = l.active
        let planet = m.scene.referenceSystem.planet

        fun (p : V3d) ->
            let up = CooTransformation.getUpVector p planet
            let reprojectionDistance =
                match planet with
                | Planet.Mars -> 1000000.0
                | _ -> 100.0
            let ray = FastRay3d(p + (up * reprojectionDistance), -up)
            match SurfaceIntersection.doKdTreeIntersection (Optic.get _surfacesModel m) m.scene.referenceSystem observedSystem observerSystem ray onlyActive Picking.cache Config.diagnosticTimings with
            | Some hitInfo, c -> Picking.cache <- c; ray.Ray.GetPointOnRay hitInfo.hit.RayHit.T |> Some
            | None, c -> Picking.cache <- c; None

    /// Toolbar *Lineament profiles* / *Crater profiles* (#833): the profiles of the annotation
    /// drawing input just finished (from `DrawingApp.updateFinishing`), generated right away.
    /// The outcome goes to a short notice, since the Properties panel showing the message is
    /// usually closed while drawing.
    let private withAutoProfiles
        (bc : BlockingCollection<string>) (view : CameraView) (finished : Option<Annotation>) (m : Model) : Model =
        match DrawingApp.autoProfileParent m.drawing.supportingProfiles finished with
        | None -> m
        | Some parent ->
            // Generate works on the single selection. Finishing selects the new annotation
            // today; selecting it here keeps that from being an accident someone can break.
            let selected =
                { m.drawing with
                    annotations = { m.drawing.annotations with singleSelectLeaf = Some parent.key } }
            let drawing =
                DrawingApp.update m.scene.referenceSystem drawingConfig None bc view m.shiftFlag selected
                    (DrawingAction.GenerateSupportingProfiles (Some (skyProjection m)))
            let feedback = {
                id      = System.Guid.NewGuid().ToString()
                text    = drawing.supportingProfiles.message |> Option.defaultValue ""
                timeout = 3000
                msg     = ViewerAction.NoAction ""
            }
            { m with drawing = drawing } |> UserFeedback.queueFeedback feedback

    /// Shape model and projected images of the annotation drawing input just finished (#887).
    let private withAnnotationMetadata (finished : Option<Annotation>) (m : Model) : Model =
        match finished with
        | None -> m
        | Some _ ->
            let drawing, cache =
                AnnotationMetadataApp.captureFinished
                    m.scene.gisApp m.scene.surfacesModel m.scene.referenceSystem Picking.cache finished m.drawing
            Picking.cache <- cache
            { m with drawing = drawing }

    /// Confidence, comment and label toggle (#887): the app's update plus its short message.
    let private updateAnnotationMetadata (msg : AnnotationMetadataAction) (m : Model) : Model =
        let drawing, metadataModel, feedback = AnnotationMetadataApp.update m.drawing m.annotationMetadata msg
        let m = { m with drawing = drawing; annotationMetadata = metadataModel }
        match feedback with
        | Some text -> m |> logScreen 2000 text
        | None -> m

    /// Keys 1-4 and C while annotations are selected and none is being drawn (#887), with any
    /// tool: finishing an annotation selects it, so with the draw tool still active they rate
    /// and comment the annotation just drawn -- the workflow is draw, rate, draw the next. The
    /// digits set the semantic while an annotation is being drawn, or with nothing selected.
    /// Esc in the 3D view closes an open comment dialog.
    let private metadataKeyAction (m : Model) (k : Aardvark.Application.Keys) : Option<AnnotationMetadataAction> =
        match m.annotationMetadata.comment, k with
        | Some _, Aardvark.Application.Keys.Escape -> Some CancelComment
        | Some _, _ -> None
        | None, _ when m.ctrlFlag || not (AnnotationMetadataApp.takesKeys m.drawing) -> None
        | None, _ ->
            match k with
            | Aardvark.Application.Keys.D1 | Aardvark.Application.Keys.NumPad1 -> Some (SetConfidence 1)
            | Aardvark.Application.Keys.D2 | Aardvark.Application.Keys.NumPad2 -> Some (SetConfidence 2)
            | Aardvark.Application.Keys.D3 | Aardvark.Application.Keys.NumPad3 -> Some (SetConfidence 3)
            | Aardvark.Application.Keys.D4 | Aardvark.Application.Keys.NumPad4 -> Some (SetConfidence 4)
            | Aardvark.Application.Keys.C -> Some OpenComment
            | _ -> None

    let private matchPickingInteraction (bc: BlockingCollection<string>) (p: V3d) (referenceSystem : Option<SpiceReferenceSystem>) (hitFunction:(V3d -> V3d option)) (surf: Surface) (m: Model) = 
        match m.interaction, m.viewerMode with
        | Interactions.DrawAnnotation, _ ->
            // the projection the user chose, before a Mesh surface forces Linear below
            let linearContact = GeologicalMapApp.startsLinearContact m.drawing
            let m =
                match surf.surfaceType with
                | SurfaceType.Mesh -> { m with drawing = { m.drawing with projection = Projection.Linear } } //TODO LF ... why is this happening?
                | _ -> m
            
            let view = 
                match m.viewerMode with 
                | ViewerMode.Standard -> m.navigation.camera.view
                | ViewerMode.Instrument -> m.scene.viewPlans.instrumentCam 

            // drawing a contact of the active geological map: a click near another contact
            // lands exactly on it, so the two meet in the map (#843)
            let p =
                let width = m.viewPortSizes |> HashMap.toSeq |> Seq.tryHead |> Option.map (fun (_, s) -> s.X) |> Option.defaultValue 1000
                let hfov = 2.0 * atan ((m.frustum.right - m.frustum.left) / (2.0 * m.frustum.near))
                GeologicalMapApp.snap m.drawing view.Location hfov width p

            let msg = DrawingAction.AddPointAdv(p, hitFunction, referenceSystem, surf.name, None)
            let drawing, finished = DrawingApp.updateFinishing m.scene.referenceSystem drawingConfig referenceSystem bc view m.shiftFlag m.drawing msg
            //Log.stop()
            let m = { m with drawing = drawing } |> withAnnotationMetadata finished |> withAutoProfiles bc view finished |> stash
            if linearContact then
                m |> logScreen 6000 "Contact drawn with Linear projection: its straight segments leave the terrain, so it will not follow the units' edges. Choose Sky projection for contacts."
            else m
        | Interactions.CutAnnotation, _ ->
            // the cut stroke is a plain picked polyline: no segment sampling, so the hit
            // function is not needed - straight preview lines suffice and the boolean op
            // works on the control points alone
            let view =
                match m.viewerMode with
                | ViewerMode.Standard -> m.navigation.camera.view
                | ViewerMode.Instrument -> m.scene.viewPlans.instrumentCam

            let drawing = DrawingApp.update m.scene.referenceSystem drawingConfig referenceSystem bc view m.shiftFlag m.drawing (DrawingAction.AddCutStrokePoint p)
            { m with drawing = drawing } |> stash
        | Interactions.EditAnnotation, _ ->
            // Grabbing a handle is emitted by the annotation scene graph itself, which is the only
            // place that knows *which* control point is under the cursor. Dropping lands here,
            // because a vertex is normally dropped away from the annotation, on bare surface.
            match m.drawing.vertexGrab with
            | Some grab when grab.movedSinceGrab ->
                let view =
                    match m.viewerMode with
                    | ViewerMode.Standard -> m.navigation.camera.view
                    | ViewerMode.Instrument -> m.scene.viewPlans.instrumentCam

                // an ellipse is always draped with the Sky projection (Geometry.allowedProjections),
                // whatever the drawing toolbar is set to now
                let isEllipse =
                    match m.drawing.annotations.flat.TryFind grab.annotation with
                    | Some (Leaf.Annotations a) -> not (Geometry.isVertexEditable a.geometry)
                    | _ -> false
                let sampler = if isEllipse then skyProjection m else hitFunction
                // An ellipse drop reports what became of it (re-fitted, profiles regenerated, or
                // refused) in the panel's message; cleared first, so the same outcome twice is
                // reported twice.
                let start =
                    if isEllipse then { m.drawing with supportingProfiles = { m.drawing.supportingProfiles with message = None } }
                    else m.drawing
                let msg =
                    if grab.inserting then DrawingAction.InsertVertex(grab.annotation, grab.pointIndex, p, sampler)
                    else DrawingAction.MoveVertex(grab.annotation, grab.pointIndex, p, sampler)
                let drawing = DrawingApp.update m.scene.referenceSystem drawingConfig referenceSystem bc view m.shiftFlag start msg

                // surfaceName is only ever advisory and nothing re-validates it, so a vertex may
                // legitimately end up on a different surface than the annotation was drawn on -
                // but silently is not the way to do it
                let movedAcrossSurfaces =
                    match m.drawing.annotations.flat.TryFind grab.annotation with
                    | Some (Leaf.Annotations a) -> a.surfaceName <> surf.name
                    | _ -> false

                // an ellipse edit says what became of its supporting profiles: regenerated, or
                // the edit refused because they could not follow. The Properties panel showing
                // that message is usually closed while editing.
                let profileMessage = if isEllipse then drawing.supportingProfiles.message else None

                let m = { m with drawing = drawing } |> stash
                // same 3 s transient top-right overlay "Importing OPCs..." and "scene saved" use
                match profileMessage with
                | Some message -> m |> logScreen 4000 message
                | None when movedAcrossSurfaces ->
                    let what = if grab.inserting then "vertex added on" else "vertex moved onto"
                    m |> logScreen 3000 (sprintf "%s surface \"%s\"" what surf.name)
                | None -> m
            | _ ->
                // Either nothing is grabbed, or this is the very click that grabbed and the cursor
                // has not moved yet. Both mean "not a drop".
                m
        | Interactions.PlaceCoordinateSystem, ViewerMode.Standard ->
            let m = updateUpNorthForPosition p m
            
            //update camera upvector
            SceneLoader.updateCameraUp m
        | Interactions.PickExploreCenter, ViewerMode.Standard ->
            let c   = m.scene.config
            let ref = m.scene.referenceSystem
            let navigation', feedback = 
                Navigation.update c ref navConf m.userPreferences true None m.navigation (Navigation.Action.ArcBallAction(ArcBallController.Message.Pick p)) (mouseScheme m)
            { m with navigation = navigation' }
            |> logScreenOption 10000 feedback
        | Interactions.PlaceRover, ViewerMode.Standard ->
            let ref = m.scene.referenceSystem 

            let addPointMsg = ViewPlanApp.Action.AddPoint(p, ref, cache, (Optic.get _surfacesModel m))

            let outerModel, viewPlans = 
                ViewPlanApp.update m.scene.viewPlans addPointMsg _navigation _footprint m.scene.scenePath ref m

            let m' = 
                { m with 
                    scene = { m.scene with viewPlans = viewPlans}  // CHECK-merge
                    footPrint = outerModel.footPrint 
                }
            match m.scene.viewPlans.working with
            | [] -> m'
            | _  -> { m' with tabMenu = TabMenu.Viewplanner }
        | Interactions.PlaceSurface, ViewerMode.Standard -> 
            let action = (SurfaceAppAction.PlaceSurface(p)) 
            let surfaceModel =
                SurfaceApp.update 
                    m.scene.surfacesModel action m.scene.scenePath m.navigation.camera.view m.scene.referenceSystem
            { m with scene = { m.scene with surfacesModel = surfaceModel } }
        | Interactions.PickSurface, ViewerMode.Standard -> 
            let action = SurfaceAppAction.GroupsMessage(GroupsAppAction.SingleSelectLeaf(list.Empty, surf.guid, ""))
            let surfaceModel' = 
                SurfaceApp.update
                   m.scene.surfacesModel action m.scene.scenePath m.navigation.camera.view m.scene.referenceSystem
            { m with scene = { m.scene with surfacesModel = surfaceModel' } }
        //| Interactions.PickMinervaFilter, ViewerMode.Standard ->
        //    let action = PRo3D.Minerva.QueryAction.SetFilterLocation p |> PRo3D.Minerva.MinervaAction.QueryMessage
        //    let minerva = MinervaApp.update m.navigation.camera.view m.frustum m.minervaModel action
        //    { m with minervaModel = minerva }
        //| Interactions.PickLinking, ViewerMode.Standard ->
        //    Log.startTimed "Pick Linking - filter"
        //    let filtered = m.minervaModel.session.filteredFeatures |> IndexList.map (fun f -> f.id) |> IndexList.toList |> HashSet.ofList
        //    Log.stop()

        //    Log.startTimed "Pick Linking - checkPoint"
        //    let linkingAction, minervaAction = LinkingApp.checkPoint p filtered m.linkingModel
        //    Log.stop()

        //    Log.startTimed "Pick Linking - update minerva"
        //    let minerva' = MinervaApp.update m.navigation.camera.view m.frustum m.minervaModel minervaAction
        //    Log.stop()

        //    Log.startTimed "Pick Linking - update linking"
        //    let linking' = LinkingApp.update m.linkingModel linkingAction
        //    Log.stop()

        //    { m with linkingModel = linking'; minervaModel = minerva' }
        | Interactions.TrueThickness, ViewerMode.Standard -> m
        //    let msg = PlaneExtrude.App.Action.PointsMsg(Utils.Picking.Action.AddPoint p)
        //    let pe = PlaneExtrude.App.update m.scene.referenceSystem m.scaleTools.planeExtrude msg
        //    { m with scaleTools = { m.scaleTools with planeExtrude = pe  } }
        | Interactions.PlaceValidator, ViewerMode.Standard -> 
            let heightVal = 
                HeightValidatorApp.update 
                    m.heighValidation 
                    m.scene.referenceSystem.up.value 
                    m.scene.referenceSystem.north.value
                    (HeightValidatorAction.PlaceValidator p)

            { m with heighValidation = heightVal }
        | Interactions.SelectArea, ViewerMode.Standard ->
            updateComparison (Comparison.ComparisonAction.AddSelectionArea p) m
        | Interactions.PlaceScaleBar, _ ->
            let msg = ScaleBarsAction.AddScaleBar(p, m.scaleBarsDrawing, m.navigation.camera.view)
            let scm = ScaleBarsApp.update m.scene.scaleBars msg m.scene.referenceSystem
            { m with scene = { m.scene with scaleBars = scm } }
        | Interactions.PlaceSceneObject, ViewerMode.Standard -> 
            //let action = (SceneObjectAction.PlaceSceneObject(p))
            let action = (SceneObjectAction.TranslationMessage( TransformationApp.Action.SetPickedTranslation(p)))
            let sobjs = SceneObjectsApp.update m.scene.sceneObjectsModel action m.scene.referenceSystem
            { m with scene = { m.scene with sceneObjectsModel = sobjs } }
        | Interactions.PickPivotPoint, ViewerMode.Standard -> 
            match m.pivotType with
            | PickPivot.SurfacePivot     -> 
                let action = (SurfaceAppAction.TranslationMessage( TransformationApp.Action.SetPickedPivotPoint p )) 
                let surfaceModel =
                    SurfaceApp.update m.scene.surfacesModel action m.scene.scenePath m.navigation.camera.view m.scene.referenceSystem
                { m with scene = { m.scene with surfacesModel = surfaceModel } }
            //| PickPivot.ScaleBarPivot    -> 
            //    let action = (ScaleBarsAction.TranslationMessage( TransformationApp.Action.SetPickedPivotPoint p )) 
            //    let scaleBars' =
            //        ScaleBarsApp.update m.scene.scaleBars action 
            //    { m with scene = { m.scene with scaleBars = scaleBars' } }
            | PickPivot.SceneObjectPivot -> 
                let action = (SceneObjectAction.TranslationMessage( TransformationApp.Action.SetPickedPivotPoint p )) 
                let so' =
                    SceneObjectsApp.update m.scene.sceneObjectsModel action m.scene.referenceSystem
                { m with scene = { m.scene with sceneObjectsModel = so' } }
            | _ -> m
        | Interactions.PickSurfaceRefSys, ViewerMode.Standard -> 
            match m.pivotType with
            | PickPivot.SurfacePivot     -> 
                let action = (SurfaceAppAction.TranslationMessage( TransformationApp.Action.SetPickedReferenceSystem p )) 
                let surfaceModel =
                    SurfaceApp.update m.scene.surfacesModel action m.scene.scenePath m.navigation.camera.view m.scene.referenceSystem
                { m with scene = { m.scene with surfacesModel = surfaceModel } }
            | PickPivot.SceneObjectPivot -> m
                //todo
            | _ -> m
        | Interactions.PickDistancePoint, _ ->
            let msg = ViewPlanApp.Action.AddDistancePoint(p)
            let outerModel, viewPlans = ViewPlanApp.update m.scene.viewPlans msg _navigation _footprint m.scene.scenePath m.scene.referenceSystem m
            { m with scene = { m.scene with viewPlans = viewPlans } }
        | _ -> m       

    let mutable lastHash = -1    
    let mutable rememberCam = FreeFlyController.initial.view

    let private shortFeedback (text: string) (m: Model) = 
        let feedback = {
            id      = System.Guid.NewGuid().ToString()
            text    = text
            timeout = 3000
            msg     = ViewerAction.NoAction ""
        }
        m |> UserFeedback.queueFeedback feedback

    /// The camera onto a point of a geological map: looking straight down at it along the body's
    /// radial direction, from the distance it has now - so the zoom stays as the user set it.
    let private flyToMapProblem (p : V3d) (m : Model) =
        let cam = m.navigation.camera.view
        let dir = (p - GeologicalMapApp.center).Normalized
        let distance = max 1.0 (Vec.Distance(cam.Location, p))
        let location = p + dir * distance
        let forward = -dir
        let up =
            let u = cam.Up - forward * Vec.Dot(cam.Up, forward)
            if u.Length > 1e-6 then u.Normalized else (if abs forward.Z < 0.9 then V3d.OOI else V3d.IOO)
        let animation = CameraAnimations.animateForwardAndLocation location forward up 1.5 "FlyToMapProblem"
        { m with animations = AnimationApp.update m.animations (AnimationAction.PushAnimation animation) }

    /// N: the camera to the active map's next problem (GeologicalMapApp.problems order).
    let private nextMapProblem (m : Model) =
        match GeologicalMapsModel.tryActive m.drawing.geologicalMaps with
        | None -> m |> shortFeedback "no active geological map"
        | Some map ->
            match GeologicalMapApp.problemsOf m.drawing.annotations map with
            | [||] -> m |> shortFeedback "the map has no problems"
            | ps ->
                let i = (m.drawing.geologicalMaps.problemCursor + 1) % ps.Length
                let maps = { m.drawing.geologicalMaps with problemCursor = i }
                { m with drawing = { m.drawing with geologicalMaps = maps } }
                |> flyToMapProblem ps.[i].position
                |> shortFeedback (sprintf "%d/%d: %s" (i + 1) ps.Length ps.[i].text)

    /// Saves the scene and writes its window layout beside it. The layout sidecar can
    /// never fail the save; if it could not be written the user is told.
    let private saveScene (path : string) (m : Model) =
        let m, layoutError, unsaved = ViewerIO.saveEverythingWithLayout path m
        let m =
            match layoutError with
            | None -> m
            | Some _ -> m |> shortFeedback "Scene saved, but its window layout could not be stored beside it (see log)."
        match unsaved with
        | [] -> m
        | names ->
            // must not pass by unnoticed: these annotations are not in the file (#834)
            let text =
                sprintf "%d annotation(s) are broken and could NOT be saved: %s. Everything else was saved. Please contact pro3d@vrvis.at and attach the log."
                    names.Length (names |> List.truncate 5 |> String.concat ", ")
            // delayed so it arrives after a "scene saved" queued by the caller: the newest
            // text wins, and that must be this one
            m |> UserFeedback.queueFeedbackAfter 500 (UserFeedback.create 30000 text)

    /// A scene was opened: offer the window layout stored beside it (docs/WindowLayouts.md).
    let sceneOpened (m : Model) =
        match m.scene.scenePath with
        | Some path ->
            let layout, feedback = LayoutApp.sceneOpened (LayoutLibrary.directory ()) path m.layout
            feedback |> List.fold (fun m text -> shortFeedback text m) { m with layout = layout }
        | None -> m

    let getDrawingActionForKey (interaction : Interactions) (k : Aardvark.Application.Keys) =
        match k with
        | Aardvark.Application.Keys.Enter ->
            match interaction with
            | Interactions.CutAnnotation -> DrawingAction.ApplyCutStroke None
            | _ -> DrawingAction.Finish
        | Aardvark.Application.Keys.Back ->
            match interaction with
            | Interactions.CutAnnotation -> DrawingAction.RemoveLastCutPoint
            | _ -> DrawingAction.RemoveLastPoint
        | Aardvark.Application.Keys.Escape ->
            match interaction with
            | Interactions.CutAnnotation -> DrawingAction.ClearCutStroke
            // in edit mode Escape puts a grabbed control point back where it was; there is no
            // working annotation to clear
            | Interactions.EditAnnotation -> DrawingAction.CancelVertexEdit
            | _ -> DrawingAction.ClearWorking
        // Delete (selected annotations, one undo step) is not handled here but by the page
        // body (Gui.annotationShortcut); the render control's keydown bubbles there too
        // Ctrl no longer maps to Start/Stop{Drawing,Picking} here: arming the tool is
        // `toolArmed` (ctrlFlag <> directToolMode), evaluated at the event source.
        //| Aardvark.Application.Keys.LeftShift ->
        //    match m.interaction with                     
        //    | Interactions.PickAnnotation -> DrawingAction.StartPickingMulti
        //    | _ -> DrawingAction.Nop
        // 0-3 (semantic) are handled in the KeyDown update: with annotations selected and none
        // being drawn, 1-4 rate them instead (#887, metadataKeyAction)
        | _  -> DrawingAction.Nop

    // ---- box selection of annotations (docs/AnnotationBoxSelection.md) ------------------------

    /// a release closer than this to the press (pixels, either axis) is a click, not a drag
    let private boxSelectMinDrag = 4.0

    /// Pixels relative to the render control -> normalized device coordinates (y up).
    let private pixelToNdc (size : V2d) (p : V2d) =
        V2d(2.0 * p.X / size.X - 1.0, 1.0 - 2.0 * p.Y / size.Y)

    /// The annotations a pixel rectangle on the main render view touches, with the camera and
    /// frustum that view renders with.
    /// Whether an annotation point is visible from the camera `viewProj`, i.e. not hidden by a
    /// surface - the same decision the depth test makes on screen, with the same depth offset.
    let private annotationPointVisible (m : Model) (viewProj : Trafo3d) =
        DrawingApp.pointVisible
            viewProj
            (PRo3D.Base.Shader.DepthOffset.toClip PRo3D.Base.Shader.DepthOffset.annotationWorld)
            (Picking.castToSurfaces m)

    let private annotationsInPixelBox (m : Model) (viewportSize : V2d) (box : Box2d) =
        if viewportSize.X <= 0.0 || viewportSize.Y <= 0.0 then []
        else
            let frustum  = m.overlayFrustum |> Option.defaultValue m.frustum
            let viewProj = CameraView.viewTrafo m.navigation.camera.view * Frustum.projTrafo frustum
            let ndc      = Box2d.FromPoints(pixelToNdc viewportSize box.Min, pixelToNdc viewportSize box.Max)
            let annotations = m.drawing.annotations.flat |> Leaf.toAnnotations |> HashMap.toValueList
            // rays cast and time spent, logged per box: the cost of occlusion at scale
            let mutable rays = 0
            let visible = annotationPointVisible m viewProj
            let counted p = rays <- rays + 1; visible p
            let sw = Diagnostics.Stopwatch.StartNew()
            let hits = DrawingApp.annotationsTouchingRect viewProj viewportSize ndc counted annotations
            Log.line "[BoxSelection] %d of %d annotations, %d visibility rays, %.1f ms"
                hits.Length annotations.Length rays sw.Elapsed.TotalMilliseconds
            hits

    /// A Ctrl+click on an annotation counts only if the clicked part of it is visible: the
    /// annotation point nearest the click, tested against the surfaces with the click's own
    /// camera. Fails open - an annotation or point that cannot be found keeps the click.
    let private clickedPartVisible (m : Model) (hit : SceneHit) (id : Guid) =
        let e = hit.event
        match m.drawing.annotations.flat |> HashMap.tryFind id with
        | Some (Leaf.Annotations a) when e.evtViewport.X > 0 && e.evtViewport.Y > 0 ->
            let viewProj = e.evtView * e.evtProj
            let size     = V2d e.evtViewport
            let ndc      = pixelToNdc size (V2d e.evtPixel)
            match DrawingApp.annotationPointUnderCursor viewProj size ndc a with
            | Some p -> annotationPointVisible m viewProj p
            | None   -> true
        | _ -> true

    /// What a finished box gesture does to the selection, if anything. A drag selects what the
    /// rectangle touches (Alt toggles, else Shift adds, else it replaces). A click does nothing
    /// here - a click on an annotation is PickDirectly's. It deliberately does not clear the
    /// selection on empty space: telling "empty" from a hit by a second hit test disagreed with
    /// the pick pass's widened lines and points, and undid picks on release.
    let boxSelectionAction (m : Model) (box : MultiSelectionBox) (release : BoxPointer) : Option<DrawingAction> =
        let box    = { box with current = release.position }
        let pixels = MultiSelectionBox.pixelBox box
        if pixels.Size.X >= boxSelectMinDrag || pixels.Size.Y >= boxSelectMinDrag then
            let mode =
                if release.alt then Drawing.SelectionMode.Toggle
                elif release.shift then Drawing.SelectionMode.Add
                else Drawing.SelectionMode.Replace
            Some (DrawingAction.SelectAnnotations(mode, annotationsInPixelBox m box.viewportSize pixels))
        else
            None

    let updateFrustumAspect m (windowSize : V2i) (viewPortSizeId : string) =
            let aspect = float windowSize.X / float windowSize.Y
            let m = 
                { m with frustum = m.frustum 
                                   |> FrustumUtils.withAspect(aspect); 
                         viewPortSizes = HashMap.add viewPortSizeId windowSize m.viewPortSizes 
                         aspect  = aspect}
            let m = // update FurstumModel to keep it consistent with Frustum in Model
                m |> Optic.map _frustumModel (fun fm -> 
                      {fm with frustum = FrustumUtils.withAspect aspect fm.frustum; windowSize = windowSize })
            m


    let addFlyToSurfaceAnimation (m : Model) (id : SurfaceId) =
        let surf = m |> Optic.get _sgSurfaces |> HashMap.tryFind id
        let surface = m.scene.surfacesModel.surfaces.flat |> HashMap.find id |> Leaf.toSurface 
        let observedSystem = Gis.GisApp.getSpiceReferenceSystem m.scene.gisApp id
        let observerSystem = Gis.GisApp.getObserverSystem m.scene.gisApp
        let fullTrafo = TransformationApp.fullTrafo' surface.transformation m.scene.referenceSystem observedSystem observerSystem //SurfaceTransformations.fullTrafo' surface m.scene.referenceSystem
        match surface.homePosition with
        | Some hp ->                        
            let animationMessage = 
                CameraAnimations.animateForwardAndLocation hp.Location hp.Forward hp.Up 2.0 "ForwardAndLocation2s"
            AnimationApp.update m.animations (AnimationAction.PushAnimation(animationMessage))
        | None ->
            match surf with
            | Some s ->
                let bb = s.globalBB.Transformed(fullTrafo.Forward)
                let view = ReferenceSystem.bodyAwareLookAt m.scene.referenceSystem bb.Max bb.Center
                let animationMessage =
                    CameraAnimations.animateForwardAndLocation view.Location view.Forward view.Up 2.0 "ForwardAndLocation2s"
                let a' = AnimationApp.update m.animations (AnimationAction.PushAnimation(animationMessage))
                a'
            | None -> m.animations

    /// Fly the camera onto an image's projector axis (D6): forward = the
    /// instrument boresight, up from the projector, standing off just far
    /// enough to frame the instrument's footprint instead of sitting at the
    /// spacecraft's full range. The pose is computed in the projection
    /// surface's body-fixed frame at the image's own observation time and
    /// carried into render space by the surface's current placement, so the
    /// view lines up with where the projection actually sticks to the terrain.
    /// The camera the fly-to should end at, or None with a warning logged.
    /// The camera framing an image's projector, from the image file's metadata: a
    /// library image's texture, or a catalog result's downloaded sidecars.
    let flyToImagePathCamera (m : Model) (imagePath : string) : Option<CameraView> =
        let gis = m.scene.gisApp
        let projectionSurface =
            let bound =
                gis.gisSurfaces
                |> HashMap.toSeq
                |> Seq.tryPick (fun (sid, gs) ->
                    match gs.entity, gs.referenceFrame with
                    | Some entity, Some frame -> Some (sid, entity, frame)
                    | _ -> None)
            match bound with
            | Some _ -> bound
            | None ->
                // no explicit binding: a surface that inherits the scene body (#758)
                m.scene.surfacesModel.surfaces.flat
                |> HashMap.toSeq
                |> Seq.tryPick (fun (sid, _) ->
                    Gis.GisApp.getSpiceReferenceSystem gis sid
                    |> Option.map (fun r -> sid, r.body, r.referenceFrame))
        let observerSystemOpt = Gis.GisApp.getObserverSystem gis

        match projectionSurface, observerSystemOpt with
        | Some (surfaceId, EntitySpiceName body, frame), Some observerSystem ->
            let (EntitySpiceName observerName) = observerSystem.body
            let metadata = InstrumentMetadata.tryParseMetadataForImagePath imagePath
            let resolved =
                match metadata with
                | Some mbi, _ ->
                    PRo3D.SPICE.InstrumentProjection.instrument2SpiceName mbi.instrument
                    |> Option.map (fun spiceName ->
                        { ResolvedImage.path = imagePath
                          metadata = metadata
                          mbi = mbi
                          spiceName = spiceName
                          size = None })
                | _ -> None
            match resolved with
            | None ->
                Log.warn "[Viewer] fly-to: no usable mbi metadata for %s" imagePath
                None
            | Some resolved ->
                let camera =
                    InstrumentObservation.projectorCameraWith
                        (PRo3D.ImageMapping.InstrumentFov.toInstruments gis.projectedImageList.instrumentFovs)
                        None frame.Value body
                        gis.projectedImageList.projectionMethod resolved
                match camera with
                | Result.Error e ->
                    Log.warn "[Viewer] fly-to: %s" e
                    None
                | Result.Ok pc ->
                    // projector pose in the surface's body-fixed frame
                    let camToBody = pc.view.Backward
                    let projPosB = camToBody.TransformPos V3d.Zero
                    let fwdB = camToBody.TransformDir(-V3d.OOI) |> Vec.normalize
                    let upB = camToBody.TransformDir V3d.OIO |> Vec.normalize
                    // Stand off far enough to frame the instrument's footprint in the
                    // VIEWER's field of view; with the viewer's focal length set to the
                    // instrument's, that is exactly the instrument's own position.
                    let footprint = 2.0 * pc.distance / pc.proj.Forward.M11
                    let standoff = max 1.0 (0.5 * footprint * (Frustum.projTrafo m.frustum).Forward.M11)
                    let posB = projPosB + fwdB * (pc.distance - standoff)
                    // into render space via the surface's current placement
                    let surface = m.scene.surfacesModel.surfaces.flat |> HashMap.tryFind surfaceId |> Option.map Leaf.toSurface
                    match surface with
                    | None ->
                        Log.warn "[Viewer] fly-to: projection surface %A not found" surfaceId
                        None
                    | Some surface ->
                        let observedSystem = Gis.GisApp.getSpiceReferenceSystem gis surfaceId
                        let fullTrafo = TransformationApp.fullTrafo' surface.transformation m.scene.referenceSystem observedSystem observerSystemOpt
                        let t = (fullTrafo * surface.preTransform).Forward
                        let pos = t.TransformPos posB
                        let fwd = t.TransformDir fwdB |> Vec.normalize
                        // `up` is the instrument's own roll, which can leave the view close
                        // to upside down relative to the camera it replaces -- by design.
                        let up = t.TransformDir upB |> Vec.normalize
                        // Land where the sidecar says, even when that looks away from the
                        // body centre (legitimate for close-range or limb frames); only say so,
                        // since an empty view is otherwise indistinguishable from a broken
                        // projection.
                        let toBody = t.TransformPos V3d.Zero - pos |> Vec.normalize
                        if Vec.dot fwd toBody < 0.0 then
                            Log.warn "[Viewer] fly-to: %s looks away from the body centre (boresight . direction-to-body = %.3f)"
                                imagePath (Vec.dot fwd toBody)
                        CameraView.lookAt pos (pos + fwd) up |> Some
        | _ ->
            // name each missing precondition: from an empty PRo3D all three trip in turn
            let missing =
                [ if Option.isNone observerSystemOpt then
                      yield "no observed body is set (GIS tab -> Current Observation Settings -> Observed body)"
                  if Option.isNone projectionSurface then
                      yield "no surface is bound to a SPICE body (set the planet / Observed body, or GIS tab -> Surfaces -> pick an Entity and a Reference Frame)" ]
            Log.warn "[Viewer] fly-to needs: %s" (String.concat "; " missing)
            None

    /// `flyToImagePathCamera` for a library image.
    let flyToImageCamera (m : Model) (imageId : System.Guid) : Option<CameraView> =
        match PRo3D.ImageMapping.ProjectedImageListModel.tryFind imageId m.scene.gisApp.projectedImageList with
        | Some image -> flyToImagePathCamera m image.texture
        | None ->
            Log.warn "[Viewer] fly-to needs: the image is not in the projected-image library"
            None

    /// The STAC search worker (docs/StacImageSearch.md), created on first use: its
    /// answers go through the mailbox, which exists only once the app runs.
    let mutable private stacWorkerInstance : Option<PRo3D.GIS.StacSearch.Worker> = None

    let private stacWorker (mailbox : MessagingMailbox) =
        match stacWorkerInstance with
        | Some w -> w
        | None ->
            let post msg =
                PRo3D.ImageMapping.ProjectedImageListMessage.StacMessage msg
                |> Gis.GisAppAction.ProjectedImageListMessage
                |> ViewerAction.GisAppMessage
                |> MailboxAction.ViewerAction
                |> mailbox.Post
            // a check calls SPICE: the background busy pill
            PRo3D.GIS.StacSearch.checkScope <- fun f -> Busy.scopeBackground "image search" f
            let w = PRo3D.GIS.StacSearch.Worker(post)
            stacWorkerInstance <- Some w
            w

    /// A preview pick as the STAC search sees it: the point and normal in the picked
    /// surface's body-fixed frame -- the frame the images' projectors live in. The
    /// inverse of flyToImageCamera's placement.
    let stacScene (m : Model) (surfaceName : string) (hitPoint : V3d) (normal : Option<V3d>) : Result<PRo3D.GIS.StacSearch.Scene, string> =
        let gis = m.scene.gisApp
        // runs on every preview pick while the tool is active: one pass, no Seq
        let surface =
            let mutable found = None
            for (sid, leaf) in m.scene.surfacesModel.surfaces.flat do
                if found.IsNone then
                    let s = Leaf.toSurface leaf
                    if s.name = surfaceName then found <- Some (sid, s)
            found
        // every check needs SPICE (the body's frame at the image's time, and the range for
        // MbiAttitudeSpiceRange): without a kernel all of them would fail, one by one
        let kernelLoaded = gis.spiceKernel.IsSome && gis.spiceKernelLoadSuccess
        match surface, Gis.GisApp.getObserverSystem gis with
        | _ when not kernelLoaded -> Result.Error PRo3D.GIS.StacSearch.noSpiceKernel
        | None, _ -> Result.Error (sprintf "surface %s not found" surfaceName)
        | _, None -> Result.Error "no observed body is set (GIS tab -> Current Observation Settings)"
        | Some (surfaceId, surface), Some observerSystem ->
            match Gis.GisApp.getSpiceReferenceSystem gis surfaceId with
            | None -> Result.Error "the surface is not bound to a SPICE body (GIS tab -> Surfaces)"
            | Some r ->
                let (EntitySpiceName body) = r.body
                let fullTrafo = TransformationApp.fullTrafo' surface.transformation m.scene.referenceSystem (Some r) (Some observerSystem)
                // body-fixed -> render space
                let t = fullTrafo * surface.preTransform
                // A KdTree hit's normal is already in this frame, not in render space:
                // the trees are intersected with the ray taken back through
                // preTransform and fullTrafo (SurfaceIntersection.hitsPerSurface, the
                // `localRay`). Transforming it again would rotate it by the surface's
                // transformation. Only normalised here.
                let localNormal (n : V3d) = Vec.normalize n
                Result.Ok {
                    instruments      = PRo3D.ImageMapping.InstrumentFov.toInstruments gis.projectedImageList.instrumentFovs
                    frame            = r.referenceFrame.Value
                    body             = body
                    projectionMethod = gis.projectedImageList.projectionMethod
                    point            = t.Backward.TransformPos hitPoint
                    // the pick's KdTree normal: in this frame already (see localNormal)
                    normal           = normal |> Option.map localNormal
                }

    /// Hand a point to the STAC search, when the Image Search tool is active: every
    /// preview pick (Ctrl + move, the worker waits for the cursor to rest), and a click
    /// (`now`: searched even if it is the last point). The search itself runs on the
    /// worker; a point it cannot use only updates the status line.
    let searchStacAt (mailbox : MessagingMailbox) (now : bool) (surfaceName : string) (hitPoint : V3d) (normal : Option<V3d>) (m : Model) =
        let search = m.scene.gisApp.projectedImageList.stacSearch
        // not connected: selecting the tool started connecting, or the user cancelled
        if m.interaction <> Interactions.PickStacPoint || not (PRo3D.ImageMapping.StacSearchModel.isConnected search) then m
        else
            let filter = PRo3D.GIS.StacSearch.filterOf search m.scene.gisApp.projectedImageList.filter
            match filter |> Result.bind (fun filter -> stacScene m surfaceName hitPoint normal |> Result.map (fun scene -> filter, scene)) with
            | Result.Ok (filter, scene) ->
                if now then (stacWorker mailbox).SearchNow(filter, scene)
                else (stacWorker mailbox).Search(filter, scene)
                m
            | Result.Error e ->
                let status = PRo3D.ImageMapping.StacSearchStatus.Failed e
                if search.status = status then m
                else
                    m |> Optic.map _gisApp (fun g ->
                        { g with projectedImageList = { g.projectedImageList with stacSearch = { search with status = status } } })

    let updateViewer
        (runtime   : IRuntime)
        (signature : IFramebufferSignature)
        (sendQueue : BlockingCollection<string>)
        (mailbox   : MessagingMailbox)
        (m         : Model)
        (msg       : ViewerAction) =
        //Log.line "[Viewer_update] %A inter:%A pick:%A" msg m.interaction m.picking
        match msg, m.interaction with
        | NavigationMessage  msg,_ when (isGrabbed m |> not) && (not (AnimationApp.shouldAnimate m.animations)) ->                
            let c   = m.scene.config
            let ref = m.scene.referenceSystem

            let pickRayNdc (ndc : V3d) =
                let v = m.navigation.camera.view
                let trafo = Frustum.projTrafo m.frustum
                let viewDir = trafo.Backward.TransformPosProj ndc |> Vec.Normalized
                let worldDir = v.ViewTrafo.Backward.TransformDir viewDir
                let r = Ray3d(v.Location, Vec.normalize worldDir) |> FastRay3d
                match Picking.pickRay m r None with
                | None -> None
                | Some (o, p) -> Some p

            let pickingFunction () = 
                V3d(0.0, 0.0, 0.0) |> pickRayNdc
                            
            let nav, feedback = Navigation.update c ref navConf m.userPreferences true (Some pickingFunction) m.navigation msg (mouseScheme m)
             
            //m.scene.navigation.camera.view.Location.ToString() |> NoAction |> ViewerAction |> mailbox.Post
             
            // Navigating does not touch the reference system at all. up/north describe the
            // frame at `origin` - where the cross is drawn (Sg.view), what the reference
            // system panel reports and what gets persisted - so refreshing them at the
            // camera drew the cross in one place carrying the orientation of another, and
            // wiped any manual SetUp/SetNorth on the next mouse event. Every action that
            // legitimately sets them (UpdateUpNorth, InferCoordSystem, SetPlanet) already
            // computes them at `origin`.
            // See https://github.com/pro3d-space/PRo3D/issues/662
            m
            |> logScreenOption 10000 feedback
            |> Optic.set _navigation nav
            |> Optic.set _animationView nav.camera.view
        | NavigationMessage msg, _ ->
            m // cases where navigation is blocked by other operations (e.g. animation)
        | AnimationMessage msg,_ -> // belongs to deprecated animation
            let m = 
                match msg with
                | Tick t when AnimationApp.shouldAnimate m.animations -> 
                    match IndexList.tryAt 0 m.animations.animations with
                    | Some anim -> 
                        // initialize animation (if needed)
                        let (anim,localTime,state) = AnimationApp.updateAnimation m.animations t anim
                        match anim.sample(localTime, t) state with 
                        | None -> // animation stops
                            // do updates to model
                            m
                        | Some (s,cameraView) -> 
                            m
                    | None -> m
                | _ -> m
            let a = AnimationApp.update m.animations msg
            { m with animations = a } |> Optic.set _view a.cam
        | SetCamera cv,_ -> Optic.set _view cv m
        | OrientCameraToGizmoAxis axis, _ when not (AnimationApp.shouldAnimate m.animations) ->
            // Navigation gizmo click: look straight along a reference-system axis onto the
            // centre of the multi-selected surfaces' combined bounding box, framed to fit it.
            // The camera is set instantly - no animation (see docs/NavigationGizmo.md).
            let selectedBBs =
                m.scene.surfacesModel.surfaces.selectedLeaves
                |> HashSet.toList
                |> List.choose (fun ts ->
                    m.scene.surfacesModel.sgSurfaces
                    |> HashMap.tryFind ts.id
                    |> Option.map (fun sg -> sg.globalBB))
            match selectedBBs, m.navigation.navigationMode, axis with
            | [], _, _ -> m   // gizmo renders disabled without a multi-selection - nothing to frame
            // MapView locks the camera to a nadir, north-up pose; a vertical snap is its
            // gimbal-lock singularity. The gizmo disables Up/Down there - guard anyway.
            | _, NavigationMode.MapView, (NavigationGizmo.Up | NavigationGizmo.Down) -> m
            | bbs, _, _ ->
                let bb     = bbs |> Box3d
                let center = bb.Center
                let dir    = NavigationGizmo.resolveAxisWorldDir m.scene.referenceSystem axis
                let camUp  = NavigationGizmo.gizmoCameraUp m.scene.referenceSystem axis
                let hfov   = (m.frustum |> Frustum.horizontalFieldOfViewInDegrees) * Constant.RadiansPerDegree
                let aspect = Frustum.aspect m.frustum |> max 1e-3
                let vfov   = 2.0 * atan (tan (hfov * 0.5) / aspect)
                let radius = (bb.Size.Length * 0.5) |> max 1e-3
                let dist   = 1.25 * (max (radius / tan (hfov * 0.5)) (radius / tan (vfov * 0.5)))
                let eye    = center + dir * dist
                // Axis-aligned snap: keep the chosen up exactly (bodyAwareLookAt would
                // override it on small bodies); the viewing direction is radial on purpose.
                // lookAt aims *at* `center`, so forward = -dir and Sky = camUp come out right
                // (this also avoids the animateForwardAndLocation sign bug).
                let newView = CameraView.lookAt eye center camUp
                m
                |> Optic.set _view newView
                |> Optic.set _animationView newView
                |> Optic.set (_navigation >-> NavigationModel.lockedAxis_) None   // circle click clears the lock
        | OrientCameraToGizmoAxis _, _ -> m
        | ToggleNavigationAxisLock axis, _ ->
            // Navigation gizmo edge click: toggle the axis lock. Only ArcBall (any
            // axis) and MapView (vertical only) support it - see docs/NavigationGizmo.md.
            let allowed =
                match m.navigation.navigationMode, axis with
                | NavigationMode.ArcBall, _                     -> true
                | NavigationMode.MapView, NavigationAxis.UpDown -> true
                | _                                            -> false
            if not allowed then m
            else
                let next = if m.navigation.lockedAxis = Some axis then None else Some axis
                m |> Optic.set (_navigation >-> NavigationModel.lockedAxis_) next
        | SetCameraAndFrustum (cv, hfov, _),_ ->
            Log.warn "[Viewer] SetCameraAndFrustum not implemented!"
            m
        | SetCameraAndFrustum2 (cv,frustum),_ ->
            match m.ctrlFlag with
            | true -> m
            | false ->
                let m = Optic.set _view cv m
                { m with frustum = frustum }
        | SetFrustum frustum,_ -> 
            Log.line "[Viewer] Setting Frustum %s" (string frustum)
            let frustumModel = 
                Optic.get _frustumModel m
            let frustumModel =
                {frustumModel with frustum = frustum}
            { m with frustum = frustum}
            |> Optic.set _frustumModel frustumModel 
        | AnnotationGroupsMessageViewer msg,_ ->
            let view =
                match m.viewerMode with
                | ViewerMode.Standard   -> m.navigation.camera.view
                | ViewerMode.Instrument -> m.scene.viewPlans.instrumentCam

            let drawing =
                DrawingApp.update m.scene.referenceSystem drawingConfig None sendQueue view m.shiftFlag m.drawing (DrawingAction.GroupsMessage msg)

            { m with drawing = drawing } |> stash
        | ToggleDirectToolMode, _ ->
            // No draw/pick bookkeeping to do: `toolArmed` reads directToolMode directly at
            // every gate, so flipping it is the whole of the toggle.
            { m with directToolMode = not m.directToolMode }
        | DrawingMessage msg,_ -> //Interactions.DrawAnnotation
            match msg with
            | Drawing.GeologicalMapMessage (GeologicalMapAction.FlyTo p) ->
                flyToMapProblem p m
            | Drawing.GeologicalMapMessage GeologicalMapAction.NextProblem ->
                nextMapProblem m
            | Drawing.FlyToAnnotation id ->
                let _a = m |> Optic.get _flat |> HashMap.tryFind id |> Option.map Leaf.toAnnotation
                match _a with 
                | Some a ->
                    
                    //let animationMessage = 
                    //    animateFowardAndLocation hp.Location hp.Forward hp.Up 2.0 "ForwardAndLocation2s"
                    //AnimationApp.update m.animations (AnimationAction.PushAnimation(animationMessage))

                    let animationMessage = 
                        CameraAnimations.animateForwardAndLocation a.view.Location a.view.Forward a.view.Up 2.0 "ForwardAndLocation2s"
                    let a' = AnimationApp.update m.animations (AnimationAction.PushAnimation(animationMessage))
                    { m with animations = a'}              
                | None -> m
            | Drawing.PickAnnotation (hit,id) when m.interaction = Interactions.DrawLog && toolArmed m ->
                match DrawingApp.intersectAnnotation hit id m.drawing.annotations.flat with
                | Some (anno, point) ->           
                    //let pickingAction, msg =
                    //    match m.correlationPlot.logginMode, m.correlationPlot.correlationPlot.selectedLogNuevo with
                    //    | LoggingMode.PickReferencePlane, None ->
                    //        (CorrelationPanelsMessage.LogPickReferencePlane anno.key), "pick reference plane"
                    //    | LoggingMode.PickLoggingPoints, None ->
                    //        (CorrelationPanelsMessage.LogAddSelectedPoint(anno.key, point)), "add points to log"
                    //    | _, Some _->
                    //        (CorrelationPanelsMessage.LogAddPointToSelected(anno.key, point)), "changed log point"
                    //    | _ -> 
                    //        CorrelationPanelsMessage.Nop, ""
                    //let cp = 
                    //    CorrelationPanelsApp.update
                    //        m.correlationPlot       
                    //        m.scene.referenceSystem
                    //        pickingAction
                                                        
                    //{ m with correlationPlot = cp } |> shortFeedback msg
                    m
                | None -> m

            // a Ctrl+click on an annotation (both renderers send PickAnnotation with the click's
            // SceneHit): selects only if the clicked part is not hidden behind a surface - the
            // pick pass that found the annotation contains no terrain (docs/AnnotationBoxSelection.md)
            | Drawing.PickAnnotation (hit, id) ->
                if clickedPartVisible m hit id then
                    let drawing =
                        DrawingApp.update m.scene.referenceSystem drawingConfig None sendQueue m.navigation.camera.view m.shiftFlag m.drawing (Drawing.PickDirectly id)
                    { m with drawing = drawing } |> stash
                else
                    Log.line "[Viewer] ignoring click on a hidden part of annotation %A" id
                    m

            | Drawing.UnionSelectedAnnotations None
            | Drawing.ApplyCutStroke None
            | Drawing.GenerateSupportingProfiles None ->
                // enrich the payload-less message with the terrain raycast, so vertices the
                // boolean op invents land on the surface - same sky ray as AddPointAdv
                // reprojection
                let projectToSurface = skyProjection m

                let enriched =
                    match msg with
                    | Drawing.ApplyCutStroke None -> Drawing.ApplyCutStroke (Some projectToSurface)
                    | Drawing.GenerateSupportingProfiles None -> Drawing.GenerateSupportingProfiles (Some projectToSurface)
                    | _ -> Drawing.UnionSelectedAnnotations (Some projectToSurface)

                let view =
                    match m.viewerMode with
                    | ViewerMode.Standard -> m.navigation.camera.view
                    | ViewerMode.Instrument -> m.scene.viewPlans.instrumentCam

                let drawing =
                    DrawingApp.update m.scene.referenceSystem drawingConfig None sendQueue view m.shiftFlag m.drawing enriched

                { m with drawing = drawing; } |> stash

            | Drawing.ColorByCategoryMessage ColorByCategoryAction.ResampleSurface ->
                // the expensive surface-attribute sampling pass — needs SurfaceModel, so it
                // lives here rather than in DrawingApp.update. Every other CbC message just
                // flips `colorByCategorySurfaceStale` and repaints the button.
                let drawing =
                    DrawingApp.update m.scene.referenceSystem drawingConfig None sendQueue m.navigation.camera.view m.shiftFlag m.drawing msg
                let m = { m with drawing = drawing }
                if m.drawing.colorByCategory.attributeKind <> ColorAttributeKind.SurfaceAttribute then
                    m |> stash
                else
                    let store = sampleSurfaceForCbc m m.drawing.colorByCategory.surfaceLayer
                    let annos = m.drawing.annotations.flat |> Leaf.toAnnotations |> HashMap.toList |> List.map snd
                    let cbc' =
                        ColorByCategory.update annos m.drawing.colorByCategory (ColorByCategoryAction.SetSurfaceSamples store)
                        |> fun md -> ColorByCategory.update annos md ColorByCategoryAction.FitRangeToData
                    m |> Optic.set _colorByCategory cbc' |> stash

            | _ ->
                let view =
                    match m.viewerMode with
                    | ViewerMode.Standard -> m.navigation.camera.view
                    | ViewerMode.Instrument -> m.scene.viewPlans.instrumentCam

                let drawing, finished =
                    DrawingApp.updateFinishing m.scene.referenceSystem drawingConfig None sendQueue view m.shiftFlag m.drawing msg

                // Enter finishing a polyline: its toolbar profiles
                { m with drawing = drawing; } |> withAnnotationMetadata finished |> withAutoProfiles sendQueue view finished |> stash
        | SurfaceActions msg,_ ->
            
            let view = m.navigation.camera.view
            let s = SurfaceApp.update m.scene.surfacesModel msg m.scene.scenePath view m.scene.referenceSystem
            let animation = 
                match msg with
                | SurfaceAppAction.FlyToSurface id -> 
                    addFlyToSurfaceAnimation m id
                | _-> m.animations
            let model = { m with scene = { m.scene with surfacesModel = s}; animations = animation}

            let model =
                match msg with
                | SurfaceAppAction.ChangeImportDirectories _ 
                | SurfaceAppAction.ChangeOBJImportDirectories _ ->
                    let surfacesModel = 
                        model.scene.surfacesModel 
                        |> SceneLoader.prepareSurfaceModel 
                            runtime signature model.scene.scenePath
                    let model =
                        Optic.set _surfacesModel surfacesModel model
                    let sequencedBookmarks = 
                        match m.scene.sequencedBookmarks.bookmarks.IsEmpty with
                        | true ->
                            m.scene.sequencedBookmarks
                        | false ->                            
                            SequencedBookmarksApp.withSurfaceModel 
                                surfacesModel model.scene.sequencedBookmarks
                    let model =
                        Optic.set _sequencedBookmarks sequencedBookmarks model
                    model
                | _ -> 
                    model
            model
            
        | AnnotationMessage msg,_ ->
            match m.drawing.annotations.singleSelectLeaf with
            | Some selected ->
                let before = m.drawing.annotations
                let f = (fun x ->
                    let a = x |> Leaf.toAnnotation
                    let a = AnnotationProperties.update m.scene.referenceSystem a msg

                    //update true thickness computation on dip angle change
                    let a =
                        if (a.geometry = Geometry.TT) then
                           let up = m.scene.referenceSystem.up.value
                           let north = m.scene.referenceSystem.north.value
                           let planet = m.scene.referenceSystem.planet

                           let results = Calculations.calcResultsLine a up north planet |> Some
                           { a with results = results }
                        else
                            a
                    a |> Leaf.Annotations)

                let a = m.drawing.annotations |> Groups.updateLeaf selected f
                let m = Optic.set _annotations a m

                // record an undo snapshot for the property edit. CreateCrossSection does not
                // mutate the annotation itself (it is handled below at the Viewer level), so it
                // is excluded from the annotation undo history.
                let m =
                    match msg with
                    | AnnotationProperties.CreateCrossSection -> m
                    | _ -> { m with drawing = m.drawing |> DrawingApp.pushUndo (SnapshotDelta(before, a)) }

                // on CreateCrossSection, extract annotation points + camera to build CrossSection
                match msg with
                | AnnotationProperties.CreateCrossSection ->
                    let leafOpt = a.flat |> HashMap.tryFind selected
                    match leafOpt with
                    | Some leaf ->
                        let anno = leaf |> Leaf.toAnnotation
                        let pts = Annotation.retrievePoints anno |> Array.ofList
                        if pts.Length >= 2 then
                            let cs = {
                                geometry = LineOnSurface pts
                                refPoint = m.navigation.camera.view.Location
                            }
                            let csm = CrossSectionApp.update m.scene.crossSectionModel (SetCrossSection cs)
                            { m with scene = { m.scene with crossSectionModel = csm } }
                        else m
                    | None -> m
                | _ -> m
            | None -> m
        | AnnotationBulkMessage msg,_ ->
            // bulk edit: apply the same pure property update to every annotation in the
            // green multi-selection (selectedLeaves). Falls back to the single selection
            // if nothing is multi-selected, so a lone selection still behaves sensibly.
            let selectedIds =
                let multi =
                    m.drawing.annotations.selectedLeaves
                    |> HashSet.toList
                    |> List.map (fun ts -> ts.id)
                match multi with
                | [] ->
                    match m.drawing.annotations.singleSelectLeaf with
                    | Some id -> [ id ]
                    | None    -> []
                | _ -> multi

            match selectedIds with
            | [] -> m
            | ids ->
                let before = m.drawing.annotations
                let f = (fun x ->
                    let a = x |> Leaf.toAnnotation
                    let a = AnnotationProperties.update m.scene.referenceSystem a msg

                    //update true thickness computation on dip angle change
                    let a =
                        if (a.geometry = Geometry.TT) then
                           let up = m.scene.referenceSystem.up.value
                           let north = m.scene.referenceSystem.north.value
                           let planet = m.scene.referenceSystem.planet

                           let results = Calculations.calcResultsLine a up north planet |> Some
                           { a with results = results }
                        else
                            a
                    a |> Leaf.Annotations)

                let a = m.drawing.annotations |> GroupsApp.updateLeaves (ids |> IndexList.ofList) f
                let m = Optic.set _annotations a m
                { m with drawing = m.drawing |> DrawingApp.pushUndo (SnapshotDelta(before, a)) }
        | OutcropTraceMessage msg,_ ->
            { m with outcropTraces = OutcropTraceApp.update m.outcropTraces msg }
        | SetRoseEnabled v,_     -> { m with roseEnabled = v }
        | SetRoseUsePolyline v,_ -> { m with roseUsePolyline = v }
        | SetRoseUseDnS v,_      -> { m with roseUseDnS = v }
        | CrossSectionMessage msg,_ ->
            let csm = CrossSectionApp.update m.scene.crossSectionModel msg
            { m with scene = { m.scene with crossSectionModel = csm } }
        | ImageInspectorMessage (ImageInspectorAction.SetEnabled enabled), _ ->
            ImageInspector.HoverWorker.cancel ()
            if not enabled then ImageInspector.releaseCaches ()
            { m with
                imageInspectorEnabled = enabled
                imageHover = None
                imageView = ImageView.initial
                shadowMeasure = ShadowMeasure.initial }
        // experimental panel switched off: ignore anything a stale page still sends
        | ImageInspectorMessage _, _ when not m.imageInspectorEnabled -> m
        | ImageInspectorMessage msg, _ ->
            // a move reported with a button held but no drag of ours in progress (the press
            // happened elsewhere, or its mousedown never reached us) is a hover
            let msg =
                match msg with
                | ImageInspectorAction.DragMove p when m.imageView.dragFrom.IsNone ->
                    ImageInspectorAction.Hover (Some p)
                | _ -> msg
            let view = ImageInspector.updateView m.imageView msg
            match msg with
            | ImageInspectorAction.Hover None ->
                ImageInspector.HoverWorker.cancel ()
                { m with imageView = view; imageHover = None }
            | ImageInspectorAction.Hover (Some panel) when view.dragFrom.IsNone ->
                match ImageInspector.tryContext m.scene.gisApp m.scene.surfacesModel m.scene.referenceSystem with
                | Result.Error _ -> { m with imageView = view; imageHover = None }
                | Ok ctx ->
                    // picked on the hover worker against this model snapshot; the result comes
                    // back as HoverResult through the mailbox
                    let pick (r : Ray3d) = Picking.pickRay m (FastRay3d r) None |> Option.map snd
                    let ndc = ImageView.toImage view panel
                    ImageInspector.HoverWorker.request
                        (fun () -> ImageInspector.hover pick ctx ndc)
                        (fun (id, h) -> mailbox.Post(MailboxAction.ViewerAction (ImageInspectorMessage (ImageInspectorAction.HoverResult(id, h)))))
                    { m with imageView = view }
            | ImageInspectorAction.HoverResult (id, h) ->
                if id = ImageInspector.HoverWorker.latest () then { m with imageHover = Some h } else m
            | ImageInspectorAction.ToggleMeasure ->
                { m with shadowMeasure = { m.shadowMeasure with active = not m.shadowMeasure.active } }
            | ImageInspectorAction.ToggleShadowKind ->
                let kind = if m.shadowMeasure.kind = ShadowKind.Height then ShadowKind.Depth else ShadowKind.Height
                // the clicks mean something else now: start over
                { m with shadowMeasure = { ShadowMeasure.initial with active = m.shadowMeasure.active; kind = kind; upMode = m.shadowMeasure.upMode; snap = m.shadowMeasure.snap } }
            | ImageInspectorAction.ToggleShadowUp ->
                let s = m.shadowMeasure
                let next =
                    match s.upMode with
                    | ShadowUp.Local -> ShadowUp.Radial
                    | ShadowUp.Radial -> ShadowUp.Plane
                    | _ -> ShadowUp.Local
                let s = { s with upMode = next }
                match ImageInspector.tryContext m.scene.gisApp m.scene.surfacesModel m.scene.referenceSystem with
                | Ok ctx ->
                    let pick (r : Ray3d) = Picking.pickRay m (FastRay3d r) None |> Option.map snd
                    { m with shadowMeasure = ImageInspector.remeasure pick ctx s }
                // no context to re-measure in: drop the result rather than show one for the old up
                | Result.Error _ -> { m with shadowMeasure = { s with result = None } }
            | ImageInspectorAction.ToggleSnap ->
                { m with shadowMeasure = { m.shadowMeasure with snap = not m.shadowMeasure.snap } }
            | ImageInspectorAction.ClearMeasure ->
                { m with shadowMeasure = { ShadowMeasure.initial with active = m.shadowMeasure.active; kind = m.shadowMeasure.kind; upMode = m.shadowMeasure.upMode; snap = m.shadowMeasure.snap } }
            | ImageInspectorAction.Click _ when m.shadowMeasure.active && m.imageView.dragMoved ->
                Log.line "[ImageInspector] click ignored: it ended a drag"
                { m with imageView = view }
            | ImageInspectorAction.Click panel when m.shadowMeasure.active && not m.imageView.dragMoved ->
                match ImageInspector.tryContext m.scene.gisApp m.scene.surfacesModel m.scene.referenceSystem with
                | Result.Error e -> { m with shadowMeasure = { m.shadowMeasure with result = Some (Result.Error e) } }
                | Ok ctx ->
                    let pick (r : Ray3d) = Picking.pickRay m (FastRay3d r) None |> Option.map snd
                    let ndc = ImageView.toImage view panel
                    let sw = System.Diagnostics.Stopwatch.StartNew()
                    let s = ImageInspector.click pick ctx m.shadowMeasure ndc
                    Log.line "[ImageInspector] click %A: anchor %b, second %b, %A (%d ms)"
                        ndc s.anchor.IsSome s.second.IsSome (s.result |> Option.map (Result.map (fun r -> r.value))) sw.ElapsedMilliseconds
                    { m with imageView = view; shadowMeasure = s }
            | ImageInspectorAction.CreateScaleBar ->
                match m.shadowMeasure.result with
                | Some (Ok r) ->
                    match m.shadowMeasure.anchor with
                    | Some (_, anchor) ->
                        // One bar at each end, both spanning the measured interval along the
                        // camera's sky: the lower end's bar points up to the upper end's height,
                        // the upper end's bar (pivot right = it ends at its position) reaches down.
                        let upper, lower = if Vec.distance anchor r.bottom < 1e-9 then r.point, anchor else anchor, r.point
                        let bar (position : V3d) (alignment : PRo3D.Core.Pivot) =
                            let drawing =
                                { m.scaleBarsDrawing with
                                    orientation = PRo3D.Core.Orientation.Sky_cam
                                    alignment = alignment
                                    unit = PRo3D.Core.Unit.m
                                    length = { m.scaleBarsDrawing.length with value = Math.Round(r.value, 2) } }
                            ScaleBarsAction.AddScaleBar(position, drawing, m.navigation.camera.view)
                        let scaleBars =
                            [ bar lower PRo3D.Core.Pivot.Left; bar upper PRo3D.Core.Pivot.Right ]
                            |> List.fold (fun sb msg -> ScaleBarsApp.update sb msg m.scene.referenceSystem) m.scene.scaleBars
                        { m with scene = { m.scene with scaleBars = scaleBars } }
                    | None -> m
                | _ -> m
            | _ ->
                { m with imageView = view }
        | MapProjectionMessage msg,_ ->
            { m with mapProjection = PRo3D.MapProjection.MapProjectionApp.update m.mapProjection msg }
        | AnnotationExportMessage msg,_ ->
            match msg with
            | AnnotationExportAction.Export path ->
                // needs the group tree and the reference system, so it cannot
                // be handled inside AnnotationExportApp.update
                let settings = AnnotationExportModel.toSettings m.annotationExport
                let m, warning =
                    if AnnotationExportSettings.isContinuous settings.format then
                        // arms the background export rather than writing once;
                        // the file is rewritten at the end of every DrawingApp.update
                        { m with drawing = DrawingApp.armAutomaticGeoJsonExport path m.drawing }, None
                    else
                        // the surface model comes along for the per-point
                        // surface-property sampling, which re-picks every
                        // exported point against the KdTrees
                        let surfaces : AnnotationExportViewer.SurfaceSamplingContext = {
                            surfaces       = Optic.get _surfacesModel m
                            observedSystem = fun (v : SurfaceId) -> Gis.GisApp.getSpiceReferenceSystem m.scene.gisApp v
                            observerSystem = Gis.GisApp.getObserverSystem m.scene.gisApp
                        }
                        m, AnnotationExportViewer.export settings path m.drawing m.scene.referenceSystem surfaces
                // nothing exported: keep the window open with the reason, rather
                // than closing it as if the file had been written
                { m with
                    annotationExport =
                        { m.annotationExport with
                            isOpen  = warning |> Option.isSome
                            warning = warning } }
            | AnnotationExportAction.StopContinuous ->
                // the armed state lives on DrawingModel, so it cannot be handled
                // inside AnnotationExportApp.update either
                { m with drawing = DrawingApp.disarmAutomaticGeoJsonExport m.drawing }
            | _ ->
                { m with annotationExport = AnnotationExportApp.update m.annotationExport msg }
        | BookmarkMessage msg,_ ->
            Log.warn "[Viewer] bookmarks animation %A" m.navigation.camera.view.Location

            let m', bm = Bookmarks.update m.scene.bookmarks m.scene.referenceSystem.planet msg _navigation m
            let animation = 
                match msg with
                | BookmarkAction.GroupsMessage k ->
                    match k with 
                    | GroupsAppAction.UpdateCam _->                      
                        createAnimation 
                            m'.navigation.camera.view.Location
                            m'.navigation.camera.view.Forward
                            m'.navigation.camera.view.Up
                            { m.animations with cam = m.navigation.camera.view } 
                    | _ -> m.animations
                | _ -> m.animations
            
            { m with scene = { m.scene with bookmarks = bm }; animations = animation} //; navigation = m'.scene.navigation }} 
        | BookmarkUIMessage msg,_ ->    
            let bm = GroupsApp.update m.scene.bookmarks msg
            { m with scene = { m.scene with bookmarks = bm }} 
        | SequencedBookmarkMessage msg,_ ->
            let m, bm = 
                SequencedBookmarksApp.update 
                    m.scene.sequencedBookmarks
                    msg bookmarkLenses m
            let m = 
                {m with scene = { m.scene with sequencedBookmarks = bm }}
            
            let jsonPathName = SequencedBookmarksApp.outputPath bm
            let generateJson () = 
                let snapshotAnimation = 
                    SnapshotAnimation.fromBookmarks 
                        bm
                        m.scene.cameraView 
                        (m.frustum |> Frustum.horizontalFieldOfViewInDegrees)
                        m.scene.config.nearPlane.value
                        m.scene.config.farPlane.value
                SnapshotAnimation.writeToFile snapshotAnimation jsonPathName   
            let generateSnapshots = 
                SequencedBookmarksApp.generateSnapshots m.scene.sequencedBookmarks
                                                        SnapshotUtils.runProcess
            let generateDepthPanoramaJson () = 
                let jsonDepthPanoramasPathName = Path.combine [bm.outputPathDepthImages;"panoramaInputFormat.json"]
                let parnoamaCollection = 
                    SnapshotAnimation.PanoramaCollection 
                        {
                            fieldOfView             = (m.frustum |> Frustum.horizontalFieldOfViewInDegrees)            
                            nearplane               = m.scene.config.nearPlane.value              
                            farplane                = m.scene.config.farPlane.value               
                            resolution              = V2i(bm.resolutionX.value, bm.resolutionY.value)             
                            panoramaKind            = PanoramaKind.Spherical         
                            renderRgbWithoutOverlay = false
                            renderDepth             = true
                            renderRgbWithOverlay    = true
                            snapshots               = 
                                bm.bookmarks
                                |> HashMap.toList
                                |> List.choose (fun s ->
                                    let id, sbm = s
                                    match sbm with
                                    | SequencedBookmark.LoadedBookmark sb ->
                                        let snapshotCam = 
                                                {   location = sb.cameraView.Location
                                                    forward  = sb.cameraView.Forward
                                                    up       = sb.cameraView.Up
                                                    }                         
                                        Some {
                                            filename = sb.filename
                                            camera   = snapshotCam
                                        }
                                    | SequencedBookmark.NotYetLoaded sb -> 
                                        None
                                )
                        }
                let serialised = 
                    parnoamaCollection
                        |> Json.serialize 
                        |> Json.formatWith JsonFormattingOptions.Pretty 
                try 
                    System.IO.File.WriteAllText(jsonDepthPanoramasPathName , serialised)
                with e ->
                    Log.warn "[JsonChiron] Could not save %s" "panoramaInputFormat.json" 
                    Log.warn "%s" e.Message

                Log.warn "Debug Saved json to %s" (jsonDepthPanoramasPathName)
            let generateDepthPanoramas =
                SequencedBookmarksApp.generateDepthPanoramas m.scene.sequencedBookmarks
                                                        SnapshotUtils.runProcess

            let save m =
                let scenePath = 
                    match m.scene.scenePath with
                    | Some scenePath -> scenePath
                    | _ -> "snapshotScene.pro3d" 
                let m = {m with scene = {m.scene with scenePath = scenePath |> Some}}
                Log.line "[Snapshots] Saving scene as %s." scenePath
                let m = m |> saveScene scenePath
                m, scenePath

            let m =
                Animation.Animator.update (Animation.AnimatorMessage.RealTimeTick) m
                
            match msg with
            | SequencedBookmarksAction.StopRecording -> 
                let m, scenePath = save m
                generateJson ()
                Log.line "[Viewer] Writing snapshot JSON file to %s" jsonPathName
                let m = shortFeedback "Saved snapshot JSON file." m
                match m.scene.sequencedBookmarks.generateOnStop with
                | true -> 
                    let m  = 
                        let bm = generateSnapshots scenePath
                        {m with scene = { m.scene with sequencedBookmarks = bm }}
                    let m = shortFeedback "Snapshot generation started." m
                    m
                | false -> m
                        
            | SequencedBookmarksAction.GenerateSnapshots -> 
                let m, scenePath = save m
                let m = shortFeedback "Snapshot generation started." m
                match m.scene.sequencedBookmarks.updateJsonBeforeRendering with
                | true -> generateJson () | false -> ()
                let bm = generateSnapshots scenePath
                {m with scene = { m.scene with sequencedBookmarks = bm }}
            | SequencedBookmarksAction.UpdateJson ->
                let m, scenePath = save m
                generateJson ()
                let m = shortFeedback "Saved snapshot JSON file." m
                m

            | SequencedBookmarksAction.GeneratePanoramaDepthImages -> 
                let m, scenePath = save m
                generateDepthPanoramaJson()
                let m = shortFeedback "Panorama Depthimages generation started." m
                let bm = generateDepthPanoramas scenePath
                {m with scene = { m.scene with sequencedBookmarks = bm }}
            | _ -> m
                
            
        | RoverMessage msg,_ ->
            let roverModel = RoverApp.update m.scene.viewPlans.roverModel msg
            { m with scene = { m.scene with viewPlans = {m.scene.viewPlans with roverModel = roverModel }}}
        | ViewPlanMessage msg,_ ->
            let model, viewPlanModel = ViewPlanApp.update m.scene.viewPlans msg _navigation _footprint m.scene.scenePath m.scene.referenceSystem m

            let animations = 
                match msg with
                | ViewPlanApp.Action.FlyToViewPlan vp ->

                    //TODO refactor, strange flyto approach
                    let view = model.navigation.camera.view
                    let animationMessage = 
                        CameraAnimations.animateForwardAndLocation view.Location view.Forward view.Up 2.0 "ForwardAndLocation2s"

                    AnimationApp.update m.animations (AnimationAction.PushAnimation(animationMessage))   
                | _ ->
                    m.animations             

            { model with 
                scene = { model.scene with viewPlans = viewPlanModel }
                footPrint = model.footPrint
                animations = animations
            } 
        | DnSColorLegendMessage msg,_ ->
            let cm = FalseColorLegendApp.update m.drawing.dnsColorLegend msg
            { m with drawing = { m.drawing with dnsColorLegend = cm } }
        | SceneObjectsMessage msg,_ -> 
            let sobjs = SceneObjectsApp.update m.scene.sceneObjectsModel msg m.scene.referenceSystem
            let animation = 
                match msg with
                | SceneObjectAction.FlyToSO id -> 
                    let sceneObj = sobjs.sceneObjects |> HashMap.find id
                    let observedSystem = Gis.GisApp.getSpiceReferenceSystem m.scene.gisApp id
                    let observerSystem = Gis.GisApp.getObserverSystem m.scene.gisApp
                    let superTrafo = TransformationApp.fullTrafo' sceneObj.transformation m.scene.referenceSystem observedSystem observerSystem //SceneObjectTransformations.fullTrafo' sceneObj.transformation m.scene.referenceSystem

                    let sgSo = sobjs.sgSceneObjects |> HashMap.find id
                    let bb = sgSo.globalBB.Transformed(sceneObj.preTransform.Forward * superTrafo.Forward)

                    let view = CameraView.lookAt bb.Max bb.Center m.scene.referenceSystem.up.value    
                    let animationMessage = 
                        CameraAnimations.animateForwardAndLocation view.Location view.Forward view.Up 2.0 "ForwardAndLocation2s"

                    AnimationApp.update m.animations (AnimationAction.PushAnimation(animationMessage))                    
                | _-> m.animations
                   
            { m with scene = { m.scene with sceneObjectsModel = sobjs}; animations = animation}
        | FrustumMessage msg,_ ->
            let frustumModel = FrustumProperties.update m.scene.config.frustumModel msg
            match msg with
            | FrustumProperties.Action.ToggleUseFocal ->
                if frustumModel.toggleFocal then
                    let fm = {frustumModel with oldFrustum = m.frustum}
                    let m = Optic.set _frustumModel fm m
                    { m with frustum = frustumModel.frustum}
                else
                    let m = Optic.set _frustumModel frustumModel m
                    { m with frustum = frustumModel.oldFrustum}
            | FrustumProperties.Action.UpdateFocal f ->
                if frustumModel.toggleFocal then
                    let frustum' = 
                        FrustumUtils.calculateFrustum' frustumModel.focal.value 
                                                       m.frustum.near 
                                                       m.frustum.far 
                                                       m.aspect
                    let m = Optic.set _frustumModel {frustumModel with frustum = frustum'} m
                    let m = { m with frustum = frustum'}
                    m
                else
                    Optic.set _frustumModel frustumModel m
            | _ -> 
                Optic.set _frustumModel frustumModel m
        | ImportSurface sl,_ ->                 
            match sl with
            | [] -> m
            | paths ->
                let surfaces = 
                    paths 
                    |> List.filter (fun x -> Files.isSurfaceFolder x || Files.isZippedOpcFolder x)
                    |> List.map (SurfaceUtils.mk SurfaceType.SurfaceOPC MeshLoaderType.Unkown m.scene.config.importTriangleSize.value)
                    |> IndexList.ofList

                let m = SceneLoader.import' runtime signature surfaces m 
                m
                |> ViewerIO.loadLastFootPrint
                |> updateSceneWithNewSurface    
        | DiscoverAndImportOpcs sl,_ -> 
            //"" |> UpdateUserFeedback |> ViewerAction |> mailbox.Post
            match sl with
            | [] -> m
            | paths ->
                //"Import OPCs..." |> UpdateUserFeedback |> ViewerAction |> mailbox.Post
                let selectedPaths = paths |> List.choose Files.tryDirectoryExists
                let surfacePaths = 
                    selectedPaths
                    |> List.map Files.superDiscoveryMultipleSurfaceFolder
                    |> List.concat

                let surfaces = 
                    surfacePaths 
                    |> List.filter (fun x -> Files.isSurfaceFolder x || Files.isZippedOpcFolder x)
                    |> List.map (SurfaceUtils.mk SurfaceType.SurfaceOPC MeshLoaderType.Unkown m.scene.config.importTriangleSize.value)
                    |> IndexList.ofList

                    
                //gale crater hook
                let surfaces = GaleCrater.hack surfaces
                let surfaces = Jezero.hack surfaces

                let m = SceneLoader.import' runtime signature surfaces m 
                //updateSceneWithNewSurface m
                m
                |> ViewerIO.loadLastFootPrint
                |> updateSceneWithNewSurface
        | ImportDiscoveredSurfacesThreads sl,_ -> 
            if sl.Length > 0 then
                let feedback = {
                    id      = System.Guid.NewGuid().ToString()
                    text    = "Importing OPCs..."
                    timeout = 5000
                    msg     = (DiscoverAndImportOpcs sl)
                }
                    
                m |> UserFeedback.queueFeedback feedback
            else 
                let feedback = {
                    id      = System.Guid.NewGuid().ToString()
                    text    = "cancelled"
                    timeout = 3000
                    msg     = ViewerAction.Nop
                }
                    
                m |> UserFeedback.queueFeedback feedback
        | ImportObject (preferredLoader, objPaths), _ -> 
            match objPaths  with
            | [path] ->

                let objects =                   
                    path 
                    |> SurfaceUtils.mk SurfaceType.Mesh preferredLoader m.scene.config.importTriangleSize.value
                    |> IndexList.single                                
                m 
                |> SceneLoader.importObj preferredLoader objects 
                |> ViewerIO.loadLastFootPrint
                |> updateSceneWithNewSurface     
            | _ -> 
                Log.line "[Viewer] can only import exactly one file, given: %d" (List.length objPaths)
                m     
        | ImportSceneObject sl,_ -> 
            match sl |> List.tryHead with
            | Some path ->  
                let sceneObjects =                   
                    path 
                    |> SceneObjectsUtils.mk 
                    |> IndexList.single                                
                m 
                |> SceneLoader.importSceneObj sceneObjects
            | None -> m              
        | ImportPRo3Dv1Annotations sl,_ ->
            match sl |> List.tryHead with
            | Some path -> 
                try 
                    let imported, flat, lookup = 
                        AnnotationGroupsImporter.import path m.scene.referenceSystem

                    let newGroups = 
                        m.drawing.annotations.rootGroup.subNodes
                        |> IndexList.append imported

                    let flat = 
                        flat 
                        |> HashMap.map(fun _ v ->
                            let a = v |> Leaf.toAnnotation
                            
                            (if a.geometry = Geometry.DnS then { a with showDns = true } else a)
                            |> Leaf.Annotations
                        )    
                                          
                    let newflat = m.drawing.annotations.flat |> HashMap.union flat

                    //let inline median input = 
                    //  let sorted = input |> Seq.toArray |> Array.sort
                    //  let m1,m2 = 
                    //      let len = sorted.Length-1 |> float
                    //      len/2. |> floor |> int, len/2. |> ceil |> int 
                    //  (sorted.[m1] + sorted.[m2] |> float)/2.

                    //let stuff = 
                    //  flat 
                    //    |> HashMap.toList 
                    //    |> List.map snd 
                    //    |> List.map Leaf.toAnnotation
                    //    |> List.filter(fun x -> x.geometry = Geometry.DnS)
                    //    |> List.map(fun x -> x.points |> DipAndStrike.calculateDnsErrors)
                    //    |> List.concat
                      
                    //let avg = stuff |> List.average
                    //let med = stuff |> List.toArray |> median
                    //let std = DipAndStrike.computeStandardDeviation avg stuff
                    //Log.line "%f %f %f" std avg med
                      
                    //let result = stuff |> List.map(fun x -> { error = x } )

                    //let csvTable = Csv.Seq.csv ";" true id result
                    //Csv.Seq.write ("./error.csv") csvTable |> ignore

                    m
                    |> Optic.set _groups newGroups
                    |> Optic.set _lookUp lookup
                    |> Optic.set _flat newflat
                with
                | e -> Log.error "[Viewer] %A" e; m
            | None -> m
        | ImportSbmtAnnotations sl,_ ->
            match sl |> List.tryHead with
            | Some path ->
                try
                    // v1: identity trafo (no SHM->FIXED reprojection), default
                    // reference-frame label "DIMORPHOS_SHM". See plans/archive/sbmtImport.md
                    // "Reference-system field storage" TODO before adding a frame modal.
                    let imported, flat, lookup =
                        AnnotationGroupsImporter.importSbmt
                            Trafo3d.Identity path m.scene.referenceSystem "DIMORPHOS_SHM"

                    let newGroups =
                        m.drawing.annotations.rootGroup.subNodes
                        |> IndexList.append imported

                    let flat =
                        flat
                        |> HashMap.map (fun _ v ->
                            let a = v |> Leaf.toAnnotation
                            (if a.geometry = Geometry.DnS then { a with showDns = true } else a)
                            |> Leaf.Annotations)

                    let newflat = m.drawing.annotations.flat |> HashMap.union flat

                    m
                    |> Optic.set _groups newGroups
                    |> Optic.set _lookUp lookup
                    |> Optic.set _flat newflat
                with
                | e -> Log.error "[Viewer] %A" e; m
            | None -> m
        | PolygonImportMessage (PolygonImportAction.ImportFiles paths),_ when not paths.IsEmpty ->
            let scene : PolygonImportApp.SceneContext = {
                surfaces          = m.scene.surfacesModel
                referenceSystem   = m.scene.referenceSystem
                gis               = m.scene.gisApp
                diagnosticTimings = Config.diagnosticTimings
            }
            let drawing, cache, text =
                PolygonImportApp.importFiles scene Picking.cache m.polygonImport.options paths m.drawing
            Picking.cache <- cache
            let m = { m with drawing = drawing; polygonImport = PolygonImportApp.update m.polygonImport (PolygonImportAction.ImportFiles paths) }
            m |> UserFeedback.queueFeedback { id = Guid.NewGuid().ToString(); text = text; timeout = 6000; msg = ViewerAction.NoAction "" }
        | PolygonImportMessage msg,_ ->
            { m with polygonImport = PolygonImportApp.update m.polygonImport msg }
        | ImportSurfaceTrafo sl,_ -> 
            match sl |> List.tryHead with
            | Some path ->
                let imported = 
                    SurfaceTrafoImporter.startImporter path
                    |> IndexList.toList

                let s = 
                    m.scene.surfacesModel 
                    |> SurfaceApp.updateSurfaceTrafos imported                

                m |> Optic.set SceneLoader._surfaceModelLens s  
            | None -> m
        | ImportRoverPlacement sl,_ ->  
            match sl |> List.tryHead with
            | Some path -> 
                let importedData = RoverPlacementImporter.startRPImporter path
                match m.scene.viewPlans.roverModel.selectedRover with
                | Some r -> 
                    let vp = ViewPlanApp.createViewPlanFromFile importedData m.scene.viewPlans r m.scene.referenceSystem m.navigation.camera.view
                    { m with scene = { m.scene with viewPlans = vp }}
                | None -> Log.error "no rover selected"; m
            | None -> m     
        | ImportTraverse traverseFiles,_ -> 
            let t = TraverseApp.update m.scene.traverses (TraverseAction.LoadTraverses traverseFiles)
            { m with scene = { m.scene with traverses = t }}
        | ImportTrafo [trafoFile],_ ->  //m
            match m.scene.surfacesModel.surfaces.singleSelectLeaf with
            | Some s -> 
                let surface = m.scene.surfacesModel.surfaces.flat |> HashMap.find s |> Leaf.toSurface
                let msg = (TransformationApp.Action.ImportTrafoData [trafoFile])
                let sgSurface = m.scene.surfacesModel.sgSurfaces |> HashMap.find s 
                let bbCenter = sgSurface.globalBB.Center
                let transformation' = 
                    (TransformationApp.update surface.transformation msg m.scene.referenceSystem bbCenter) 
                let s' = m.scene.surfacesModel |> SurfaceModel.updateSingleSurface { surface with transformation = transformation' } 
                { m with scene = { m.scene with surfacesModel = s' } }
            | None -> m
        | DeleteLast,_ -> 
            if File.Exists @".\last" then
                File.Delete(@".\last") |> ignore
                m
            else 
                m
        | ViewerAction.PreviewPickSurface (p,name,true),_ ->

            // mutate pickrequest. handled async background function below
            m.pickPreviewRequested.SetValue (m, p, name)

            let p = 
                proclist {
                    Log.line "switchTo thread for picking"
                    do! Async.SwitchToThreadPool()
                    let runPicks () = 
                        async {
                            let ct = Async.DefaultCancellationToken
                            while not ct.IsCancellationRequested do
                                let! (m, sceneHit, name) = Async.AwaitTask <| m.pickPreviewRequested.WaitAsync()
                                // Reported as background work: this does not block the UI,
                                // but the first hover over a cold patch loads its KdTree and
                                // triangle set, and until that returns the 3D cursor and the
                                // Under Cursor read-out are showing the *previous* hit. That
                                // lag is what the indicator names. See docs/BusyIndicator.md.
                                let pick, attributes =
                                    Busy.scopeBackground "picking" (fun () ->
                                        let pick = Picking.pickRayInfo m sceneHit.globalRay.Ray (Some name)
                                        let attributes =
                                            pick
                                            |> Option.bind (fun (hitInfo, _) ->
                                                ProfileAttributeExtraction.extractAttributesFromHit hitInfo sceneHit.globalRay.Ray
                                            )
                                        pick, attributes
                                    )
                                let hit = pick |> Option.map (fun (hitInfo, hitPosOnRay) -> hitInfo.hit, hitPosOnRay)
                                let previewIntersection = PreviewPickSurfaceFinished(p, name, hit, attributes)
                                mailbox.Post(MailboxAction.ViewerAction previewIntersection)
                        }

                    do! runPicks() |> Proc.Await
                    Log.warn "pick thread gone down."
                    yield ViewerAction.Nop
                }
            { m with backgroundPicking = ThreadPool.add "BackgroundPicking" p ThreadPool.empty; }

        | ViewerAction.PreviewPickSurfaceFinished(_, _, None, _), _ ->
            // preview request lead to no hit - drop the read-out rather than leaving the
            // previous point's values on screen as if they were current
            { m with cursorAttributes = None }
        | ViewerAction.PreviewPickSurfaceFinished(_, name, hit, attributes), _ ->
            match hit with
            | Some (p, hitPosOnRay) ->
                let info = p.GetIntersectionRayHitInfo()
                let project p = 
                    let up = m.scene.referenceSystem.up.value
                    let fr = FastRay3d(p + (up * 5000.0), -up)  
                    match Picking.pickRay m fr (Some name) with
                    | Some (p, hitPosOnRay) -> 
                        hitPosOnRay
                    | _ -> 
                        Log.warn "could not project"
                        p
                let normal = if info.HasValidNormal then Some info.Normal else None
                let s = { surfaceName = name; hitPoint = hitPosOnRay; normal = normal }
                // A fresh hit after a grab means the cursor has moved, which is what separates the
                // click that picks a control point up from the click that puts it back down.
                //
                // "Fresh" in screen terms: more than 0.5 deg (~7 px) from where the grab began. The
                // last hover hit before the click can be processed after the grab, and it lies at
                // the click itself - armed by it, the click's own surface hit would drop the point
                // right there, which for a point being added (#639) means adding it unasked.
                let movedAway (g : VertexGrab) =
                    let eye = m.navigation.camera.view.Location
                    let a = (g.original - eye).Normalized
                    let b = (hitPosOnRay - eye).Normalized
                    Vec.dot a b < cos (Conversion.RadiansFromDegrees 0.5)
                let drawing =
                    match m.drawing.vertexGrab with
                    | Some g when not g.movedSinceGrab && movedAway g ->
                        DrawingApp.update m.scene.referenceSystem drawingConfig None sendQueue m.navigation.camera.view m.shiftFlag m.drawing DrawingAction.ArmVertexGrab
                    | _ -> m.drawing
                let m = searchStacAt mailbox false name hitPosOnRay normal m
                { m with
                    surfaceIntersection = Some { surfaceName = name; hitPoint = hitPosOnRay; normal = normal }
                    cursorAttributes = attributes |> Option.map (fun hit -> { surfaceName = name; hit = hit })
                    drawing = drawing
                    ellipseModel = EllipseAnnotations.App.update m.scene.referenceSystem.up.value  project (EllipseAnnotations.SetPreviewPoint s) m.ellipseModel
                }
            | _ -> 
                Log.line "no hit"
                m
            
        | ViewerAction.PickSurface (p,name,true), _ ->
            let fray = p.globalRay.Ray
            let r = fray.Ray
            if m.drawing.geometry = Geometry.Ellipse then
                match Picking.pickRay m fray (Some name) with
                | Some (p, hitPosOnRay) -> 
                    let info = p.GetIntersectionRayHitInfo()
                    let project p = 
                        let up = m.scene.referenceSystem.up.value
                        let fr = FastRay3d(p + (up * 5000.0), -up)  
                        match Picking.pickRay m fr (Some name) with
                        | Some (p, hitPosOnRay) -> 
                            hitPosOnRay
                        | _ -> 
                            Log.warn "could not project"
                            p
                    let normal = if info.HasValidNormal then Some info.Normal else None
                    let s = { surfaceName = name; hitPoint = hitPosOnRay; normal = normal }
                    { m with 
                        ellipseModel = 
                            EllipseAnnotations.App.update m.scene.referenceSystem.up.value project (EllipseAnnotations.PickPoint s) m.ellipseModel 
                    }
                | _ -> 
                    m
            else
                let fray = p.globalRay.Ray
                let r = fray.Ray
                let rayHash = r.GetHashCode()              

                let computeExactPick = true // CHECK-merge

                if computeExactPick then    // CHECK-merge

                    //// hack
                    //let pp = m.navigation.exploreCenter
                    //let navigation' = 
                    //    Navigation.update m.scene.config m.scene.referenceSystem navConf true m.navigation (Navigation.Action.ArcBallAction(ArcBallController.Message.Pick pp))
                    let fray = p.globalRay.Ray
                    let r = fray.Ray
                    let rayHash = r.GetHashCode()

                    let observerSystem = Gis.GisApp.getObserverSystem m.scene.gisApp
                    let observedSystem (v : SurfaceId) = Gis.GisApp.getSpiceReferenceSystem m.scene.gisApp v
                
                    if rayHash = lastHash then
                        Log.line "ray hash took over"
                        m
                    else          
                        Log.startTimed "[PickSurface] try intersect kdtree of %s" name       
                         
                        let onlyActive (id : Guid) (l : Leaf) (s : SgSurface) = l.active
                        let onlyVisible (id : Guid) (l : Leaf) (s : SgSurface) = l.visible
                        let visibleAndActive (id : Guid) (l : Leaf) (s : SgSurface) = l.visible && l.active

                        let surfaceFilter = 
                            match m.interaction with
                            | Interactions.PickSurface -> visibleAndActive
                            | _ -> onlyActive

                        let hitF (surfaceId : SurfaceId) (camLocation : V3d) (p : V3d) = 
                            let sky (planet : Planet) =
                                let up = CooTransformation.getUpVector p planet
                                let reprojectionDistance =
                                    match planet with
                                    | Planet.Mars -> 1000000.0
                                    | _ -> 100.0
                                // Sky projection casts DOWN from above the sample point onto
                                // the surface -- origin p + up*d, direction -up. This used to
                                // be p - up*d, +up (from below, upward), which only appeared to
                                // work while getUpVector returned garbage for small bodies; once
                                // that was fixed the ray unambiguously searched upward (issue
                                // #628). Matches the preview-pick sky rays above (p + up*5000, -up).
                                FastRay3d(p + (up * reprojectionDistance), -up)

                            let ray =
                                match m.drawing.projection with
                                | Projection.Viewpoint -> 
                                    let dir = (p-camLocation).Normalized
                                    FastRay3d(camLocation, dir)  
                                | Projection.Sky -> 
                                    match PRo3D.Core.Gis.GisApp.getSpiceReferenceSystem m.scene.gisApp surfaceId with
                                    | None -> 
                                        sky m.scene.referenceSystem.planet
                                    | Some ob -> 
                                        let (EntitySpiceName n) = ob.body
                                        match CooTransformation.planetFromString n with
                                        | None -> 
                                            sky m.scene.referenceSystem.planet
                                        | Some p -> 
                                            sky p
                                | _ -> Log.error "projection started without proj mode"; FastRay3d()
                   
                            match SurfaceIntersection.doKdTreeIntersection (Optic.get _surfacesModel m) m.scene.referenceSystem observedSystem observerSystem ray surfaceFilter cache Config.diagnosticTimings with
                            | Some hitInfo, c ->
                                cache <- c; ray.Ray.GetPointOnRay hitInfo.hit.RayHit.T |> Some
                            | None, c ->
                                cache <- c; None
                                   
                        let result = 
                            match SurfaceIntersection.doKdTreeIntersection (Optic.get _surfacesModel m) m.scene.referenceSystem observedSystem observerSystem fray surfaceFilter cache Config.diagnosticTimings with
                            | Some hitInfo, c ->
                                cache <- c
                                let surf = hitInfo.surface
                                let hit = r.GetPointOnRay(hitInfo.hit.RayHit.T)

                                Log.line "[PickSurface] surface hit at %A" hit

                                let cameraLocation = m.navigation.camera.view.Location //navigation'.camera.view.Location
                                let hitF = hitF surf.guid cameraLocation

                                lastHash <- rayHash

                                let observedSystem = observedSystem surf.guid
                                let spiceTrafo = 
                                    match observedSystem, observerSystem with
                                    | Some observedSystem, Some observerSystem -> 
                                        CooTransformation.transformBody observedSystem.body (Some observedSystem.referenceFrame) observerSystem.body observerSystem.referenceFrame observerSystem.time
                                        |> Option.map (fun t -> t.Trafo) 
                                        |> Option.defaultValue Trafo3d.Identity
                                    | _ -> Trafo3d.Identity

                                let toLocal (v : V3d) = spiceTrafo.Backward.TransformPos(v)

                                let m = matchPickingInteraction sendQueue hit observedSystem (hitF >> Option.map toLocal) surf m
                                // Image Search tool: a click searches the point at once
                                if m.interaction = Interactions.PickStacPoint then
                                    let normal =
                                        match Picking.pickRay m fray (Some surf.name) with
                                        | Some (h, _) ->
                                            let info = h.GetIntersectionRayHitInfo()
                                            if info.HasValidNormal then Some info.Normal else None
                                        | None -> None
                                    searchStacAt mailbox true surf.name hit normal m
                                else m
                            | None, _ -> 
                                Log.error "[PickSurface] no hit of %s" name
                                m

                        Log.stop()
                        Log.line "[PickSurface] done intersecting"
                     
                        result
                else m

        // PickObject is dead - nothing dispatches it. Handler kept commented alongside the
        // ViewerAction case in Viewer-Model.fs.
        //| PickObject (p,id),_ ->
        //    match m.picking with
        //    | true ->
        //        let hitF _ = None
        //        let observedSystem = Gis.GisApp.getSpiceReferenceSystem m.scene.gisApp id
        //        match (m.scene.surfacesModel.surfaces.flat.TryFind id) with
        //        | Some x -> matchPickingInteraction sendQueue p observedSystem hitF (x |> Leaf.toSurface) m
        //        | None -> m
        //    | false -> m
        | SaveScene s,_ ->
            let target = match m.scene.scenePath with | Some path -> path | None -> s
            m |> saveScene target
        | SaveAs s,_ ->
            saveScene s m
            |> ViewerIO.loadLastFootPrint
        | ViewerAction.SetScenePath s, _ -> 
            let scene = { m.scene with scenePath      = Some s }
            { m with scene = scene }

        | LoadScene path,_ ->                

            match SceneLoading.loadSceneFromFile m runtime signature path with
            | SceneLoading.SceneLoadResult.Loaded(newModel,converted,path) -> 
                Log.line "[PRo3D] loaded scene: %s" path
                newModel |> sceneOpened
            | SceneLoading.SceneLoadResult.Error(msg,exn) -> 
                Log.error "[PRo3D] could not load file: %s, error: %s" path msg
                m

            //|> ViewerIO.loadMinerva SceneLoader.Minerva.defaultDumpFile SceneLoader.Minerva.defaultCacheFile
            |> SceneLoader.addGeologicSurfaces     
            
        | LoadSerializedScene json, _ -> // serialized scene file (content of .pro3d)
            SceneLoading.loadSceneFromJson m runtime signature json
            // like every other scene load (#758); the drawing arrives separately here
            |> SceneLoader.reconcileSceneBody

        | LoadSerializedDrawingModel json, _ -> 
            let annotations = DrawingUtilities.IO.loadAnnotationsFromJson json 
            ViewerIO.replaceAnnotations m annotations
        | ImportSerializedDrawingModel(json, source), _ -> 
            let drawing = DrawingUtilities.IO.loadAnnotationsFromJson json 
            let annotations = drawing.annotations |> rekeyImported
            let importedGroup = { annotations.rootGroup with name = source }

            //let msg = GroupsAppAction.AddAndSelectGroup ([], importedGroup)
            let groups = 
                { m.drawing.annotations with 
                    flat = HashMap.union annotations.flat m.drawing.annotations.flat; 
                    rootGroup = { m.drawing.annotations.rootGroup with subNodes = IndexList.prepend importedGroup m.drawing.annotations.rootGroup.subNodes }}

            let model = { m with drawing = { m.drawing with annotations = groups } }
            model
        | ImportDrawingModel(drawing, source), _ -> 
            let annotations = drawing |> rekeyImported
            let importedGroup = { annotations.rootGroup with name = source }

            //let msg = GroupsAppAction.AddAndSelectGroup ([], importedGroup)
            let groups = 
                { m.drawing.annotations with 
                    flat = HashMap.union annotations.flat m.drawing.annotations.flat; 
                    rootGroup = { m.drawing.annotations.rootGroup with subNodes = IndexList.prepend importedGroup m.drawing.annotations.rootGroup.subNodes }}

            let model = { m with drawing = { m.drawing with annotations = groups } }
            model
         

        | NewScene,_ ->
            let initialModel = 
                Viewer.initial
                    m.messagingMailbox 
                    StartupArgs.initArgs 
                    m.renderingUrl 
                    m.numberOfSamples 
                    m.screenshotDirectory
                    _animator
                    m.viewerVersion

            // the layout belongs to the user, not the scene; a fresh Golden Layout model would also
            // reset the version its browser channel compares against and swallow the next change
            // nor do the render controls on screen belong to it: they do not boot again
            // nor do the loaded SPICE kernels: they are process-wide, a new scene does not unload them
            let gisApp =
                { initialModel.scene.gisApp with
                    spiceKernel            = m.scene.gisApp.spiceKernel
                    spiceKernelLoadSuccess = m.scene.gisApp.spiceKernelLoadSuccess }
            { initialModel with recent = m.recent; layout = m.layout; mainViewScenes = m.mainViewScenes
                                scene = { initialModel.scene with gisApp = gisApp } }
            |> ViewerIO.loadRoverData

        | AnnotationMetadataMessage msg, _ ->
            updateAnnotationMetadata msg m
        | KeyDown k, _ ->
          match metadataKeyAction m k with
          | Some msg -> updateAnnotationMetadata msg m
          | None ->
            // Escape abandons a box selection drag in progress
            let m =
                match k with
                | Aardvark.Application.Keys.Escape -> { m with multiSelectBox = None }
                | _ -> m

            let m =
                match k with
                // 0-3: the semantic of the next annotation drawn (keys 1-4 rate selected
                // annotations instead, see metadataKeyAction)
                | Aardvark.Application.Keys.D0 | Aardvark.Application.Keys.D1
                | Aardvark.Application.Keys.D2 | Aardvark.Application.Keys.D3 ->
                    let semantic, digit =
                        match k with
                        | Aardvark.Application.Keys.D0 -> Semantic.Horizon0, 0
                        | Aardvark.Application.Keys.D1 -> Semantic.Horizon1, 1
                        | Aardvark.Application.Keys.D2 -> Semantic.Horizon2, 2
                        | _ -> Semantic.Horizon3, 3
                    let drawing =
                        DrawingApp.update m.scene.referenceSystem drawingConfig None sendQueue m.navigation.camera.view m.shiftFlag m.drawing (DrawingAction.SetSemantic semantic)
                    // said on screen, as the same digits rate annotations at other times (#887)
                    { m with drawing = drawing }
                    |> logScreen 2500 (AnnotationMetadataApp.semanticMessage (string semantic) digit m.drawing)
                | Aardvark.Application.Keys.LeftShift -> 
                    let m = { m with shiftFlag = true}
                    Log.line "[Viewer] ShiftFlag %A" m.shiftFlag
                    m
                // P: every image projection off / on, like the Projection Stack header's
                // eye icon (docs/ProjectedImageVisibility.md)
                | Aardvark.Application.Keys.P when not m.ctrlFlag ->
                    let gis = m.scene.gisApp
                    let list =
                        PRo3D.ImageMapping.ProjectedImageListApp.update
                            gis.projectedImageList PRo3D.ImageMapping.ProjectedImageListMessage.ToggleProjectionsHidden
                    { m with scene = { m.scene with gisApp = { gis with projectedImageList = list } } }
                    |> logScreen 2000 (if list.projectionsHidden then "projections hidden (P shows them)" else "projections shown")
                | Aardvark.Application.Keys.C ->
                    Log.line "[Viewer] reset orbit to center"
                    let c   = m.scene.config
                    let ref = m.scene.referenceSystem
                    let navigation', _ = 
                        Navigation.update c ref navConf m.userPreferences true None m.navigation (Navigation.Action.ArcBallAction(ArcBallController.Message.Pick V3d.Zero)) (mouseScheme m)
                    { m with navigation = navigation' }
                | _ -> m
          

            let m =
                match k with
                | Keyboard.Modifier -> dropBoxIfDisarmed { m with ctrlFlag = true }
                | _ -> m

            // N: next problem of the active geological map, while working on it
            let m =
                match m.ctrlFlag, k, m.interaction with
                | false, Aardvark.Application.Keys.N, (Interactions.AssignUnit | Interactions.DrawAnnotation)
                    when (GeologicalMapsModel.tryActive m.drawing.geologicalMaps).IsSome ->
                    nextMapProblem m
                | _ -> m

            // Ctrl+Z/Y/S are not handled here but in CtrlShortcut, sent by every page's body

            // comparison areas: resize the area just placed, Enter to finish
            let m =
                match m.interaction, k with
                | Interactions.SelectArea, Aardvark.Application.Keys.Enter ->
                    updateComparison Comparison.ComparisonAction.StopEditingArea m
                | Interactions.SelectArea, Aardvark.Application.Keys.OemMinus ->
                    updateComparison (Comparison.ComparisonAction.UpdateSelectedArea Comparison.AreaSelectionAction.MakeSmaller) m
                | Interactions.SelectArea, Aardvark.Application.Keys.OemPlus ->
                    updateComparison (Comparison.ComparisonAction.UpdateSelectedArea Comparison.AreaSelectionAction.MakeBigger) m
                | _ -> m

            // T flips between the two compared surfaces (one visible at a time). Only with the
            // comparison area tool: the surfaces are saved with the scene, and in any other mode
            // T would silently hide (and make unpickable) one of them.
            let m =
                let cmp = m.scene.comparisonApp
                match m.interaction, k, m.ctrlFlag with
                | Interactions.SelectArea, Aardvark.Application.Keys.T, false when cmp.surface1.IsSome && cmp.surface2.IsSome ->
                    updateComparison Comparison.ComparisonAction.ToggleVisible m
                | _ -> m

            let sensitivity = m.scene.config.navigationSensitivity.value
          
            let configAction = 
                match k with 
                | Aardvark.Application.Keys.PageUp   -> ConfigProperties.Action.SetNavigationSensitivity (Numeric.Action.SetValue (sensitivity + 0.5))
                | Aardvark.Application.Keys.PageDown -> ConfigProperties.Action.SetNavigationSensitivity (Numeric.Action.SetValue (sensitivity - 0.5))
                | _ -> ConfigProperties.Action.SetNavigationSensitivity (Numeric.Action.SetValue (sensitivity))

            let c' = ConfigProperties.update m.scene.config configAction

            let kind = 
                match k with
                | Aardvark.Application.Keys.F1 -> TrafoKind.Translate
                | Aardvark.Application.Keys.F2 -> TrafoKind.Rotate
                | _ -> m.trafoKind

            let m = { m with trafoKind = kind }

            let interaction' = 
                match k with
                | Aardvark.Application.Keys.F1 -> Interactions.PickExploreCenter
                | Aardvark.Application.Keys.F2 -> Interactions.DrawAnnotation
                | Aardvark.Application.Keys.F3 -> Interactions.PickAnnotation
                | Aardvark.Application.Keys.F4 -> Interactions.PlaceCoordinateSystem                
                | _ -> m.interaction

            let m =
                match k with 
                | Aardvark.Application.Keys.F6 ->
                    let waypointPath = 
                        Path.combine [
                            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData); 
                            "Pro3D"
                            "JR"
                            "CooTransformationConfig"
                            "M20_waypoints.json"
                        ]

                    let t = TraverseApp.update m.scene.traverses (TraverseAction.LoadTraverses [waypointPath])
                    { m with scene = { m.scene with traverses = t }}
                | _ -> m

            { m with scene = { m.scene with config = c' }; interaction = interaction'}
        | KeyUp k,_ ->               
            let m =
                match k with
                | Aardvark.Application.Keys.LeftShift -> 
                    let m = { m with shiftFlag = false}
                    Log.line "[Viewer] ShiftFlag %A" m.shiftFlag
                    m                    
                | _ -> m

            match k with
            | Keyboard.Modifier -> dropBoxIfDisarmed { m with ctrlFlag = false }
            | _ -> m
        | CtrlShortcut (k, shift),_ ->
            let view =
                match m.viewerMode with
                | ViewerMode.Standard    -> m.navigation.camera.view
                | ViewerMode.Instrument  -> m.scene.viewPlans.instrumentCam
            match k, m.scene.scenePath with
            | Aardvark.Application.Keys.Z, _ when not shift ->
                let drawing = DrawingApp.update m.scene.referenceSystem drawingConfig None sendQueue view m.shiftFlag m.drawing DrawingAction.Undo
                { m with drawing = drawing }
            // Ctrl+Y, and Ctrl+Shift+Z as on macOS and in many Windows apps
            | Aardvark.Application.Keys.Y, _ | Aardvark.Application.Keys.Z, _ ->
                let drawing = DrawingApp.update m.scene.referenceSystem drawingConfig None sendQueue view m.shiftFlag m.drawing DrawingAction.Redo
                { m with drawing = drawing }
            // ctrlFlag is left alone: Ctrl may still be held, and blur releases it otherwise
            | Aardvark.Application.Keys.S, Some path ->
                saveScene path m |> shortFeedback "scene saved"
            | Aardvark.Application.Keys.S, None ->
                m |> shortFeedback "please use \"save\" in the menu to save the scene"
            | _ -> m
        | SetInteraction t,_ ->
                
            // let feedback = sprintf "pick refrence plane; confirm with ENTER" t |> UserFeedback.create 3000
            //let feedback = "pick refrence plane \n confirm with ENTER" |> UserFeedback.create 3000

            // leaving edit mode abandons whatever control point was in hand
            let drawing =
                match m.drawing.vertexGrab with
                | Some _ when t <> Interactions.EditAnnotation -> { m.drawing with vertexGrab = None }
                | _ -> m.drawing

            let m = { m with interaction = t; drawing = drawing } //|> UserFeedback.queueFeedback feedback

            // the Image Search tool needs the catalog: selecting it connects (and opens
            // the sign-in dialog if the catalog wants one)
            let stac = m.scene.gisApp.projectedImageList.stacSearch
            match t, stac.connection with
            | Interactions.PickStacPoint, (PRo3D.ImageMapping.Disconnected | PRo3D.ImageMapping.ConnectionFailed _) ->
                (stacWorker mailbox).Connect(stac.serverUrl, None)
                m |> Optic.map _gisApp (fun g ->
                    { g with projectedImageList = { g.projectedImageList with stacSearch = { stac with connection = PRo3D.ImageMapping.Connecting } } })
            | _ -> m
        | ReferenceSystemMessage a,_ ->                                
            // the planet is the scene body: picking it also points the GIS at that body (#758)
            let planetBefore = m.scene.referenceSystem.planet
            m |> SceneLoader.withCameraSkyFollowing (fun m ->
                match a with
                | ReferenceSystemAction.SetPlanet planet -> SceneBodySync.setPlanet planet m
                | _ -> SceneBodySync.applyReferenceSystemAction a m)
            // a small body: MapView (#898)
            |> afterSceneBodyChange planetBefore
        | ConfigPropertiesMessage a,_ -> 
            //Log.line "config message %A" a
            let c' = ConfigProperties.update m.scene.config a
            let m = Optic.set (Model.scene_ >-> Scene.config_) c' m
    
            match a with                   
            | ConfigProperties.Action.SetNearPlane _ | ConfigProperties.Action.SetFarPlane _ ->
                let fov = m.frustum |> Frustum.horizontalFieldOfViewInDegrees
                let asp = m.frustum |> Frustum.aspect
                let f' = Frustum.perspective fov c'.nearPlane.value c'.farPlane.value asp                    

                { m with frustum = f' }
            | _ -> m
        | SetMode d,_ -> 
            { m with trafoMode = d }
        | SetKind d,_ -> 
            { m with trafoKind = d }
        | TransforAdaptiveSurface (guid, trafo),_ ->
            //transforAdaptiveSurface m guid trafo //TODO moved function?
            m
        | TransformAllSurfaces surfaceUpdates,_ -> //TODO MarsDL Hera
            match surfaceUpdates.IsEmptyOrNull () with
            | false ->
                let sM' = transformAllSurfaces m.scene.surfacesModel surfaceUpdates
                { m with scene = { m.scene with surfacesModel = sM' }}
            | true ->
                Log.line "[Viewer] No surface updates found."
                m
        //| TransformAllSurfaces (surfaceUpdates,scs),_,_ ->
        //    match surfaceUpdates.IsEmptyOrNull () with
        //    | false ->
        //       //transformAllSurfaces m surfaceUpdates
        //       let ts = m.scene.surfacesModel.surfaces.activeGroup
        //       let action = SurfaceApp.Action.GroupsMessage(Groups.Groups.Action.ClearGroup ts.path)
        //       let surfM = SurfaceApp.update m.scene.surfacesModel action m.scene.scenePath m.scene.navigation.camera.view m.scene.referenceSystem 
        //       let m' = { m with scene = { m.scene with surfacesModel = surfM }}
        //       ViewerUtils.placeMultipleOBJs2 m' scs
        //    | true ->
        //        Log.line "[Viewer] No surface updates found."
        //        m
        | RecalculateNearFarPlane nearFarPlane,_ ->
            let fov = m.frustum |> Frustum.horizontalFieldOfViewInDegrees
            let asp = m.frustum |> Frustum.aspect
            let f' = Frustum.perspective fov nearFarPlane.X nearFarPlane.Y asp                    

            { m with frustum = f' }
        | Translate (_,b),_ ->
            m
            //match _selectedSurface.Get(m) with
            //  | Some selected ->
            //    let sgSurf = m |> Lenses.get _sgSurfaces |> HashMap.find selected.id
            //    let s' = { sgSurf with trafo = TranslateController.updateController sgSurf.trafo b }
                                        
            //    m 
            //    |> Lenses.get _sgSurfaces
            //    |> HashMap.update selected.id (fun x -> 
            //        match x with 
            //            | Some _ -> printfn "%A" s'.trafo.previewTrafo.Forward.C3.XYZ; s'
            //            | None   -> failwith "surface not found")
            //    |> Lenses.set' _sgSurfaces m
                    
            //  | None -> m                               
        | Rotate (_,b),_ -> m
                //match _selectedSurface.Get(m) with
                //  | Some selected ->
                //    let sgSurf = m |> Lenses.get _sgSurfaces |> HashMap.find selected.id
                //    let s' = { sgSurf with trafo = RotationController.updateController sgSurf.trafo b }

                //    m 
                //    |> Lenses.get _sgSurfaces
                //    |> HashMap.update selected.id (fun x -> 
                //         match x with 
                //           | Some _ -> s'
                //           | None   -> failwith "surface not found")
                //    |> Lenses.set' _sgSurfaces m
                //  | None -> m
        | SetTabMenu tab,_ ->
            { m with tabMenu = tab }
        | SwitchViewerMode  vm ,_ -> 
            { m with viewerMode = vm }
        | NoAction s,_ -> 
            if s.IsEmptyOrNull() |> not then 
                Log.line "[Viewer.fs] No Action %A" s
            m                   
        | LayoutMessage msg, _ ->
            let layout, feedback = LayoutApp.update (LayoutLibrary.directory ()) msg m.layout
            feedback |> List.fold (fun m text -> shortFeedback text m) { m with layout = layout }
        | UpdateUserFeedback s,_ ->   { m with scene = { m.scene with userFeedback = s } }
        //| StartImportMessaging sl,_,_ -> 
        //    sl |> ImportDiscoveredSurfaces |> ViewerAction |> mailbox.Post
        //    { m with scene = { m.scene with userFeedback = "Import OPCs..." } }
        | Logging (text,message),_ ->  
            message |> MailboxAction.ViewerAction |> mailbox.Post
            { m with scene = { m.scene with userFeedback = text } }
        | ThreadsDone id,_ ->
            // one text, several timers: a message still pending is the one shown, so an
            // earlier message's timer must not clear it
            let threads = ThreadPool.remove id m.scene.feedbackThreads
            let text = if HashMap.isEmpty threads.store then "" else m.scene.userFeedback
            { m with scene = { m.scene with userFeedback = text; feedbackThreads = threads } }
        //| SnapshotThreadsDone id,_,_ ->  
        //    let _m = 
        //        { m with arnoldSnapshotThreads = ThreadPool.remove id m.arnoldSnapshotThreads }
        //    _m
        //    //  _m.shutdown ()
                
        //| MinervaActions a,_,_ ->
        //    let currentView = m.navigation.camera.view
        //    match a with 
        //    | Minerva.MinervaAction.SelectByIds ids -> // AND fly to its center
        //        let minerva' = MinervaApp.update currentView m.frustum m.minervaModel a                                                                               
        //        // Fly to center of selected prodcuts
        //        let center = Box3d(minerva'.selectedSgFeatures.positions).Center
        //        let newForward = (center - currentView.Location).Normalized             
        //        { m with minervaModel = minerva'; animations = createAnimation center newForward currentView.Up m.animations }   
        //    | Minerva.MinervaAction.FlyToProduct v -> 
        //        let newForward = (v - currentView.Location).Normalized             
        //        { m with animations = createAnimation v newForward currentView.Up m.animations }
        //    | _ ->                
        //        let minerva' = MinervaApp.update currentView m.frustum m.minervaModel a                                                                               
        //        //let linking' = PRo3D.Linking.LinkingApp.update currentView m.frustum injectLinking (PRo3D.Linking.LinkingAction(a))
        //        //MailboxAction.ViewerAction
        //        //ViewerAction.MinervaActions
        //        //a |> ViewerAction.MinervaActions |> MailboxAction.ViewerAction
        //        { m with minervaModel = minerva' }
        //| LinkingActions a,_,_ ->
        //    match a with
        //    | PRo3D.Linking.LinkingAction.MinervaAction d ->
        //        { m with minervaModel = MinervaApp.update m.navigation.camera.view m.frustum m.minervaModel d }
        //    | PRo3D.Linking.LinkingAction.OpenFrustum d ->
        //        let linking' = PRo3D.Linking.LinkingApp.update m.linkingModel a         

        //        let camera' = { m.navigation.camera with view = CameraView.ofTrafo d.f.camTrafo }
        //        { m with navigation = { m.navigation with camera = camera' }; overlayFrustum = Some(d.f.camFrustum); linkingModel = linking' }
        //    | PRo3D.Linking.LinkingAction.CloseFrustum ->
        //        let linking' = PRo3D.Linking.LinkingApp.update m.linkingModel a
        //        //let camera' = { m.navigation.camera with view = rememberCam }
        //        { m with overlayFrustum = None; linkingModel = linking' } //navigation = { m.navigation with camera = camera' }}
        //    | _ -> 
        //        { m with linkingModel = PRo3D.Linking.LinkingApp.update m.linkingModel a }
        | OnResize (a,id),_ ->              
            Log.line "[RenderControl Resized] %A" a
            updateFrustumAspect m a id
        | ResizeMainControl (a,id),_ -> 
            printfn "[main] resize %A" (a,id)
            updateFrustumAspect m a id
        | MainViewBooted sceneName, _ ->
            // a page that closes or reloads never says so: keep the newest few, screenshots skip
            // the ones the render server no longer renders
            let older = m.mainViewScenes |> List.filter (fun s -> s <> sceneName) |> List.truncate 15
            { m with mainViewScenes = sceneName :: older }
        | ResizeInstrumentControl (a,id),_ -> 
            printfn "[instrument] resize %A" (a,id)
            updateFrustumAspect m a id
        //| SetTextureFiltering b,_,_ ->
        //    {m with filterTexture = b}
       // | TestHaltonRayCasting _,_,_->
            //ViewerUtils.placeMultipleOBJs2 m [SnapshotShattercone.TestData] // TODO MarsDL put in own app
        //| UpdateShatterCones shatterCones,_,_ -> // TODO MarsDL put in own app
        //// TODO: LAURA
        //    match shatterCones.IsEmptyOrNull () with
        //    | false ->
        //        let m' = addOrClearSnapshotGroup m
        //        ViewerUtils.placeMultipleOBJs2 m' shatterCones
        //    | true ->
        //        Log.line "[Viewer] No shattercone updates found."
        //        m
        // body-level mouse events. They used to clear multiSelectBox, which now belongs to the box
        // selection: the body's mousedown arrives right after the render control's pointerdown and
        // would wipe the box just started.
        | StartDragging _,_ ->
            m
        | Dragging _,_ ->
            m
        | EndDragging (mousePos, mouseButton),_ ->
            {m with navigation = {m.navigation with camera = {m.navigation.camera with pan = false }}}

        // box selection of annotations (docs/AnnotationBoxSelection.md): left drag with the tool
        // armed in Select Annotation mode - the same gate as allowAnnotationPicking
        | BoxSelectStart p,_ ->
            if p.button = 0 && m.interaction = Interactions.PickAnnotation && toolArmed m then
                { m with multiSelectBox = Some { startPoint = p.position; current = p.position; viewportSize = p.viewportSize } }
            else
                m
        // the gate is held for the whole drag: releasing Ctrl hands the left button back to the
        // camera, so the rectangle would no longer match what is under it - drop it instead
        | BoxSelectMove _,_ when m.multiSelectBox.IsSome && not (toolArmed m) ->
            { m with multiSelectBox = None }
        | BoxSelectMove p,_ ->
            match m.multiSelectBox with
            | Some b -> { m with multiSelectBox = Some { b with current = p } }
            | None   -> m
        | BoxSelectEnd p,_ ->
            match m.multiSelectBox with
            | Some _ when not (toolArmed m) -> { m with multiSelectBox = None }
            | Some b ->
                let m = { m with multiSelectBox = None }
                match boxSelectionAction m b p with
                | Some action ->
                    let drawing =
                        DrawingApp.update m.scene.referenceSystem drawingConfig None sendQueue m.navigation.camera.view m.shiftFlag m.drawing action
                    { m with drawing = drawing } |> stash
                | None -> m
            | None -> m
        | BoxSelectCancel,_ ->
            // also sent after every ordinary release (the pointer capture ends): keep it a no-op then
            match m.multiSelectBox with
            | Some _ -> { m with multiSelectBox = None }
            | None   -> m
        | MouseIn _,_ ->
            {m with navigation = {m.navigation with camera = {m.navigation.camera with pan = true }}}
        | MouseOut _,_ ->
            {m with navigation = {m.navigation with camera = {m.navigation.camera with pan = false }}}

       // | CorrelationPanelMessage a,_,_ ->
            //let blurg =
            //    match a with 
            //    | CorrelationPanelsMessage.SemanticAppMessage _ ->
            //        m |> PRo3D.ViewerIO.colorBySemantic'                    
            //    | _ -> 
            //        m
            //let blurg =
            //    { blurg with correlationPlot = CorrelationPanelsApp.update m.correlationPlot m.scene.referenceSystem a }

            //let blarg = 
            //    match a with
            //    | CorrelationPanelsMessage.CorrPlotMessage 
            //        (CorrelationPlotAction.DiagramMessage
            //            (Svgplus.DA.DiagramAppAction.DiagramItemMessage
            //                (diagramItemId, Svgplus.DiagramItemAction.RectangleStackMessage 
            //                    (_ , Svgplus.RectangleStackAction.RectangleMessage 
            //                        (_, Svgplus.RectangleAction.Select rid)))))
            //            ->          
            //        Log.line "[Viewer] corrplotmessage %A" blurg.correlationPlot.correlationPlot.selectedFacies

            //        let plot = blurg.correlationPlot.correlationPlot

            //        let selectionSet =
            //            match plot.selectedFacies with
            //            | Some selected -> 
            //                let selectedLogId : LogId = 
            //                    diagramItemId 
            //                    |> LogId.fromDiagramItemId

            //                let log = 
            //                    plot.logsNuevo |> HashMap.find selectedLogId


            //                // find facies
            //                match Facies.tryFindFacies selected log.facies with
            //                | Some facies ->


            //                    // find measurements
            //                    Log.line "[Viewer] selected facies has %A measurements" facies.measurements

            //                    // also make for aggregation stuff ... secondary log
                                    

            //                    facies.measurements 
            //                    |> HashSet.map(fun x -> 
            //                        {
            //                            id = ContactId.value x
            //                            path = []
            //                            name = ""
            //                        }
            //                    )
            //                | None ->
            //                    HashSet.empty
            //            | None -> 
            //                HashSet.empty

            //        // m.drawing.annotations.selectedLeaves
            //        { 
            //            blurg with 
            //                drawing = { 
            //                    blurg.drawing with 
            //                        annotations = { 
            //                            blurg.drawing.annotations with 
            //                                selectedLeaves = selectionSet
            //                        }
            //                }
            //        }
            //    | _ -> 
            //        blurg

            //blarg
           // m
        | ViewerAction.PickSurface _,_ ->
            m 
        | ViewerAction.HeightValidation a,_ ->
            { m with heighValidation = HeightValidatorApp.update m.heighValidation m.scene.referenceSystem.up.value m.scene.referenceSystem.north.value a }
        //| _ -> 
        //    Log.warn "[Viewer] don't know message %A. ignoring it." msg
        //    m 
        | ComparisonMessage msg,_ ->
            updateComparison msg m
        | ScaleBarsDrawingMessage msg,_->    
            let scDrawing = ScaleBarsDrawing.update m.scaleBarsDrawing msg
            { m with scaleBarsDrawing = scDrawing }
        | ScaleBarsMessage msg,_->  
            match msg with
            | ScaleBarsAction.FlyToSB id ->
                let _sb = m |> Optic.get _scaleBars |> HashMap.tryFind id
                match _sb with 
                | Some sb ->
                    let translation = (TransformationApp.translationFromReferenceSystemBasis sb.transformation.translation.value m.scene.referenceSystem) 
                    let viewLocation = sb.view.Location + translation
                    let viewForward = sb.position + translation

                    let view = CameraView.lookAt viewLocation viewForward m.scene.referenceSystem.up.value    

                    let animationMessage = 
                        CameraAnimations.animateForwardAndLocation view.Location view.Forward view.Up 2.0 "ForwardAndLocation2s"
                    let a' = AnimationApp.update m.animations (AnimationAction.PushAnimation(animationMessage))
                    { m with  animations = a'}
                | None -> m
            | _ ->
                //let _scaleBarsModel = (Model.scene_ >-> Scene.scaleBars_ )
                let scaleBars' = ScaleBarsApp.update m.scene.scaleBars msg m.scene.referenceSystem
                let m' = m |> Optic.set _scaleBarsModel scaleBars'  
                m'
        | GeologicSurfacesMessage msg,_-> 
            match msg with
            | GeologicSurfaceAction.FlyToGS id ->
                let _gs = m |> Optic.get _geologicSurfaces |> HashMap.tryFind id
                match _gs with 
                | Some gs ->
                    let animationMessage = 
                        CameraAnimations.animateForwardAndLocation gs.view.Location gs.view.Forward gs.view.Up 2.0 "ForwardAndLocation2s"
                    let a' = AnimationApp.update m.animations (AnimationAction.PushAnimation(animationMessage))
                    { m with  animations = a'}
                | None -> m

            | GeologicSurfaceAction.AddGS ->
                let geologicSurfaces' = 
                    GeologicSurfacesUtils.makeGeologicSurfaceFromAnnotations
                        m.drawing.annotations
                        m.scene.geologicSurfacesModel
                
                m |> Optic.set _geologicSurfacesModel geologicSurfaces'
            | _ ->
                let geologicSurfaces' = GeologicSurfacesApp.update m.navigation.camera.view m.scene.geologicSurfacesModel msg
                let m' = m |> Optic.set _geologicSurfacesModel geologicSurfaces'  
                m'
        | ScreenshotMessage msg, _ ->
            let screenshotModel = 
                ScreenshotApp.update 
                    m.renderingUrl 
                    m.numberOfSamples 
                    m.screenshotDirectory 
                    m.mainViewScenes
                    m.scene.screenshotModel
                    msg

            let m = {m with scene = { m.scene with screenshotModel = screenshotModel }}

            match msg with
            | ScreenshotAction.CreateScreenshot -> 
                shortFeedback "Screenshot saved" m
            | _ -> m
        | TraverseMessage msg, _ ->
            let animation =
                match msg with
                | FlyToSol (forward, up, location) ->
                    //let _tr = m |> Optic.get _traverses |> HashMap.tryFind id
                    //match _tr with 
                    //| Some tr ->
                    let animationMessage = 
                        CameraAnimations.animateForwardAndLocation location forward up 2.0 "ForwardAndLocation2s"
                    AnimationApp.update m.animations (AnimationAction.PushAnimation(animationMessage))   
                    //| None -> m.animations
                                 
                | _ ->
                    m.animations

            let m =
                match msg with 
                | PlaceRoverAtSol (name, trafo, location, refSystem) ->
                    let vpMessage = ViewPlanApp.Action.CreateNewViewplan (name, trafo, location, refSystem)
                    let model, viewPlanModel = ViewPlanApp.update m.scene.viewPlans vpMessage _navigation _footprint m.scene.scenePath refSystem m
                    { m with 
                        scene = { m.scene with viewPlans = viewPlanModel }
                        footPrint = model.footPrint
                    } 
                | _ -> m                                        
                
            { m with scene = { m.scene with traverses = TraverseApp.update m.scene.traverses msg }; animations = animation }                        
        | SetSceneState state, _ ->
            Optic.set _sceneState state m
        | LoadPoseDefinitionFile path, _ -> 
            let path = path.Head
            //SimulatedViews.PoseData.writeDummyData path // for debugging
            let poseData : PoseData = SimulatedViews.PoseData.read path
            let sceneState = Optic.get _sceneState m 
            let bookmarks = PoseData.toSequencedBookmarks poseData sceneState m.viewerVersion
                            |> SequencedBookmarksApp.addBookmarks m.scene.sequencedBookmarks
            let bookmarks = {bookmarks with poseDataPath = Some path}
            let m = Optic.set _sequencedBookmarks bookmarks m
            m
        | SBookmarksToPoseDefinition, _ -> //RNO for creating dummy data for testing batch rendering with pose files
            let poseData = PoseData.fromSequencedBookmarks m.scene.sequencedBookmarks
            poseData
            |> Json.serialize
            |> Json.formatWith JsonFormattingOptions.Pretty
            |> Serialization.Chiron.writeToFile poseData.path
            m
        | SetUserPreferences prefs, _ ->
            UserPreferences.save prefs
            { m with userPreferences = prefs }
        | WriteBookmarkMetadata (path, bm) , _ ->
            match bm.metadata with
            | Some md ->
                Log.line "[Viewer] Writing metadata to %s" path
                if m.startupArgs.verbose then
                    let timer = Stopwatch.StartNew()
                    System.IO.File.WriteAllText(path, md)
                    timer.Stop()
                    printfn "Finished writing file after %A milliseconds" timer.ElapsedMilliseconds
                else
                    System.IO.File.WriteAllText(path, md)
                m
            | None ->
                Log.line "[Viewer] No metadata for bookmark %s" bm.name
                m
        | WriteCameraMetadata (path, camera),_ ->
            m
        | GisAppMessage msg, _ ->
            let stacBefore = m.scene.gisApp.projectedImageList.stacSearch
            let downloadingBefore = stacBefore.downloading
            let m, gisApp =
                 Gis.GisApp.update m.scene.gisApp gisLenses m msg
            let stacAfter = gisApp.projectedImageList.stacSearch

            // STAC search: the worker runs the downloads and posts back through the
            // mailbox, which only the Viewer has (docs/StacImageSearch.md)
            match msg with
            // a changed shared filter (Filters section) searches the last point again,
            // like a changed STAC setting
            | Gis.GisAppAction.ProjectedImageListMessage (PRo3D.ImageMapping.ProjectedImageListMessage.FilterMessage _)
                when gisApp.projectedImageList.filter <> m.scene.gisApp.projectedImageList.filter
                     && PRo3D.ImageMapping.StacSearchModel.isConnected stacAfter
                     && stacAfter.query.IsSome ->
                match PRo3D.GIS.StacSearch.filterOf stacAfter gisApp.projectedImageList.filter with
                | Result.Ok filter -> (stacWorker mailbox).Rerun filter
                | Result.Error _ -> ()
            | Gis.GisAppAction.ProjectedImageListMessage (PRo3D.ImageMapping.ProjectedImageListMessage.StacMessage stac) ->
                // a download the model just asked for (+, a click on the name, a hover
                // preview: Fetch, SelectCandidate, PreviewDue) runs on the worker
                let started = HashSet.difference stacAfter.downloading downloadingBefore
                for itemId in started do
                    match stacAfter.candidates |> IndexList.tryFind (fun _ c -> c.itemId = itemId) with
                    | Some c -> (stacWorker mailbox).Fetch(itemId, c.assets)
                    | None -> ()
                match stac with
                // the mouse entered a row whose image is not here yet: preview it after a short rest
                | PRo3D.ImageMapping.StacSearchMessage.HoverCandidate (Some itemId)
                    when stacAfter.hovered = Some itemId
                         && (PRo3D.ImageMapping.ProjectedImageListApp.stacImage itemId gisApp.projectedImageList).IsNone
                         && not (HashSet.contains itemId stacAfter.downloading)
                         && PRo3D.ImageMapping.StacSearchModel.isConnected stacAfter ->
                    (stacWorker mailbox).PreviewAfter itemId
                // the connection: the attempts run on the worker, off this thread
                | PRo3D.ImageMapping.StacSearchMessage.Connect when stacAfter.connection = PRo3D.ImageMapping.Connecting && stacBefore.connection <> PRo3D.ImageMapping.Connecting ->
                    (stacWorker mailbox).Connect(stacAfter.serverUrl, None)
                | PRo3D.ImageMapping.StacSearchMessage.SignIn (user, password) ->
                    (stacWorker mailbox).Connect(stacAfter.serverUrl, Some (user, password))
                // connected: the panel and the dialog start with this catalog and user next time
                | PRo3D.ImageMapping.StacSearchMessage.ConnectFinished (user, PRo3D.ImageMapping.ProbeOk) when PRo3D.ImageMapping.StacSearchModel.isConnected stacAfter ->
                    PRo3D.ImageMapping.StacSearchModel.remember stacAfter.serverUrl user
                | PRo3D.ImageMapping.StacSearchMessage.Disconnect
                | PRo3D.ImageMapping.StacSearchMessage.CancelSignIn ->
                    (stacWorker mailbox).Disconnect()
                // another catalog: the sign-in was for the old one
                | PRo3D.ImageMapping.StacSearchMessage.SetServerUrl _ when stacAfter.serverUrl <> stacBefore.serverUrl ->
                    (stacWorker mailbox).Disconnect()
                | PRo3D.ImageMapping.StacSearchMessage.SetTimeFrom _
                | PRo3D.ImageMapping.StacSearchMessage.SetTimeTo _
                | PRo3D.ImageMapping.StacSearchMessage.SetIncidenceMin _
                | PRo3D.ImageMapping.StacSearchMessage.SetIncidenceMax _
                | PRo3D.ImageMapping.StacSearchMessage.ToggleIncludeOtherTargets ->
                    // a changed filter searches the last point again; a filter that
                    // does not parse waits for the next pick, which reports it
                    match PRo3D.GIS.StacSearch.filterOf stacAfter gisApp.projectedImageList.filter with
                    | Result.Ok filter when PRo3D.ImageMapping.StacSearchModel.isConnected stacAfter -> (stacWorker mailbox).Rerun filter
                    | _ -> ()
                // cleared results: the running search must not refill them
                | PRo3D.ImageMapping.StacSearchMessage.ClearResults ->
                    (stacWorker mailbox).Cancel()
                | PRo3D.ImageMapping.StacSearchMessage.ConfirmClearCache ->
                    // file deletion off the update thread; the next search downloads anew
                    Threading.Tasks.Task.Run(fun () -> PRo3D.GIS.StacSearch.clearCache ()) |> ignore
                // another download folder: new downloads go there, the next session
                // starts with it; a running search would download into the old one
                | PRo3D.ImageMapping.StacSearchMessage.SetDownloadDirectory _ when stacAfter.downloadDirectory <> stacBefore.downloadDirectory ->
                    PRo3D.GIS.StacSearch.setDownloadRoot stacAfter.downloadDirectory
                    PRo3D.ImageMapping.StacSearchModel.rememberDownloadDirectory stacAfter.downloadDirectory
                    (stacWorker mailbox).Cancel()
                | _ -> ()
            | _ -> ()

            // Fly-to onto an image's projector axis. Handled here rather than in
            // ProjectedImageListApp because the camera is the Viewer's (D6).
            //
            // The camera is SET, not animated: the deprecated
            // CameraAnimations.animateForwardAndLocation landed it pointing 180 degrees
            // away from the body. An animated fly-to via the Animator is a TODO.
            let m, gisApp =
                match msg with
                | Gis.GisAppAction.ProjectedImageListMessage (PRo3D.ImageMapping.ProjectedImageListMessage.StacMessage (PRo3D.ImageMapping.StacSearchMessage.FlyToCandidate itemId)) ->
                    // as FlyToImage: GisApp moved the time to the result's epoch; frame
                    // its projector from the sidecars the check downloaded
                    let m = Optic.set _gisApp gisApp m
                    let path =
                        gisApp.projectedImageList.stacSearch.candidates
                        |> IndexList.tryFind (fun _ c -> c.itemId = itemId)
                        |> Option.map (fun c -> PRo3D.GIS.StacSearch.localImagePath c.itemId c.assets)
                    let m =
                        match path |> Option.bind (flyToImagePathCamera m) with
                        | Some view -> Optic.set _view view m
                        | None -> m
                    m, gisApp
                | Gis.GisAppAction.ProjectedImageListMessage (PRo3D.ImageMapping.ProjectedImageListMessage.FlyToImage imageId) ->
                    // GisApp.update has already moved the scene time to the image's
                    // epoch; the camera must be computed from that time, because the
                    // surface's placement that carries it into render space depends on it.
                    let m = Optic.set _gisApp gisApp m
                    let m =
                        match flyToImageCamera m imageId with
                        | Some view -> Optic.set _view view m
                        | None -> m
                    m, gisApp
                | _ -> m, gisApp

            let m =
                if Gis.GisApp.reaimsCamera gisApp msg then
                    match Gis.GisApp.lookAtObserver gisApp with
                    | Some newCamera -> 
                        //let p = 
                        //    m.scene.surfacesModel.surfaces.flat 
                        //    |> HashMap.map (fun k v -> 
                        //        let s = Leaf.toSurface v
                        //        match Gis.GisApp.getSurfaceTrafo gisApp k with
                        //        | Some trafo -> 
                        //            //let pose = { position = pos; rotation = Rot3d.Identity; scale = V3d.III }
                        //            //let trafo = { TrafoController.initial with pose = pose; previewTrafo = Pose.toTrafo pose; mode = TrafoMode.Local }
                        //            Leaf.Surfaces { 
                        //                s with transformation = {
                        //                    s.transformation with
                        //                        translation = s.transformation.translation |> Optic.set V3dInput.value_ trafo.position
                        //                }
                        //            }
                        //        | _ -> v
                        //    )
                        //let m = { m with scene = { m.scene with surfacesModel = { m.scene.surfacesModel with surfaces = { m.scene.surfacesModel.surfaces with flat = p }}}}
                        { m with navigation = { m.navigation with camera = { m.navigation.camera with view = newCamera } }}
                    | _ -> m
                else m

            let animations = 
                match msg with
                //| Gis.GisAppAction.ObservationInfoMessage msg ->
                //    match Gis.GisApp.lookAtObserver gisApp with
                //    | Some newCamera -> 
                //        let addObserverAnimation (m : Model) =
                //            let animationMessage = 
                //                CameraAnimations.animateForwardAndLocation newCamera.Location newCamera.Forward V3d.OOI 2.0 "TransitionCameraToObserver"
                //            let blub =
                //                CameraAnimations.
                //            AnimationApp.update m.animations (AnimationAction.PushAnimation(animationMessage); AnimationAction.PushAnimation blub)
                //        addObserverAnimation m
                //    | _ -> 
                //        m.animations

                | Gis.GisAppAction.SurfacesMessage msg ->
                    match msg with
                    | SurfaceAppAction.FlyToSurface id ->
                        addFlyToSurfaceAnimation m id
                    | _ ->
                        m.animations
                | _ ->
                    m.animations
            let m =
                (Optic.set _gisApp gisApp m)
                |> Optic.set ViewerLenses._animation animations

            // the observed body and frame are the scene body: the planet follows (#758)
            match msg with
            | Gis.GisAppAction.ObservationInfoMessage (Gis.ObservationInfoAction.SetObserver _)
            | Gis.GisAppAction.ObservationInfoMessage (Gis.ObservationInfoAction.SetReferenceFrame _) ->
                let planetBefore = m.scene.referenceSystem.planet
                m |> SceneLoader.withCameraSkyFollowing SceneBodySync.followObservation
                // a small body: MapView (#898)
                |> afterSceneBodyChange planetBefore
            | _ -> m
        | unknownAction, _ ->
            Log.line "[Viewer] Message not handled: %s" (string unknownAction)
            m
                   
   //let mutable lastMillis = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() //DEBUG
    /// The operations worth telling the user about while they block the UI - the stalls
    /// inventoried in plans/stallFeedback.md. `None` for everything else, so an ordinary
    /// message never touches the busy cell at all.
    ///
    /// `NavigationMessage` is in here for the camera-mode switch, which picks the centre ray
    /// against every active surface synchronously (`Navigation.pickOrbitCenter`). It also
    /// fires on every mouse move, which is harmless: the indicator only shows past
    /// `Config.busyIndicatorMilliseconds`, so ordinary navigation never lights it up.
    let busyLabel (msg : ViewerAnimationAction) : Option<string> =
        match msg with
        | ViewerMessage m ->
            match m with
            // fully qualified: several of these names also exist on SurfaceAppAction,
            // which is opened here and would otherwise win
            | ViewerAction.NavigationMessage _               -> Some "camera"
            | ViewerAction.PickSurface _
            | ViewerAction.PreviewPickSurfaceFinished _      -> Some "picking"
            // the click's occlusion check casts a ray, so a cold patch loads its KdTree
            | ViewerAction.DrawingMessage (DrawingAction.PickAnnotation _) -> Some "picking"
            // one ray per sample, up to 32 per annotation, plus cold KdTree loads: seconds
            // with thousands of annotations (docs/AnnotationBoxSelection.md). Sent on every
            // pointerup on the render control, camera drags included; without a box it costs
            // one write of the busy cell and never reaches the pill's threshold.
            | ViewerAction.BoxSelectEnd _                    -> Some "selecting annotations"
            | ViewerAction.ImportSurface _
            | ViewerAction.DiscoverAndImportOpcs _
            | ViewerAction.ImportDiscoveredSurfacesThreads _ -> Some "importing surfaces"
            | ViewerAction.LoadScene _
            | ViewerAction.OpenScene _
            | ViewerAction.SaveScene _
            | ViewerAction.SaveAs _                          -> Some "scene file"
            | ViewerAction.AnnotationExportMessage _         -> Some "exporting annotations"
            // computed in ComparisonApp.update, on this thread: KdTree walks and up to
            // 16 000 rays, seconds to minutes on large models (docs/SurfaceComparison.md)
            | ViewerAction.ComparisonMessage Comparison.ComparisonAction.UpdateAreaMeasurements
            | ViewerAction.ComparisonMessage Comparison.ComparisonAction.UpdateCoordinateSystemMeasurements
            | ViewerAction.ComparisonMessage Comparison.ComparisonAction.UpdateAnnotationMeasurements -> Some "comparing surfaces"
            | ViewerAction.PolygonImportMessage (PolygonImportAction.ImportFiles _) -> Some "importing polygons and points"
            | ViewerAction.DrawingMessage
                (DrawingAction.ColorByCategoryMessage
                    ColorByCategoryAction.ResampleSurface)   -> Some "sampling surface"
            // a downloaded STAC image is read into the library: all its channels
            | ViewerAction.GisAppMessage
                (Gis.GisAppAction.ProjectedImageListMessage
                    (PRo3D.ImageMapping.ProjectedImageListMessage.StacMessage
                        (PRo3D.ImageMapping.StacSearchMessage.FetchFinished (_, Ok _)))) -> Some "loading image"
            | _                                              -> None
        | _ -> None

    /// The kernel state last checked by `withFrameKernelCheck` and its outcome. Process-wide
    /// like the loaded kernels themselves (a new scene does not unload them).
    let mutable private frameKernelChecked : Option<Option<CooTransformation.SPICEKernel> * bool> = None
    let mutable private frameKernelWarningText : Option<string> = None

    /// After a SPICE kernel load (top bar, scene, --scene/--defaultSpiceKernel at start):
    /// does the frames kernel name each instrument's axes like its instrument kernel?
    /// Where it does not, SPICE (instrument frame) falls back to PRo3D's spacecraft-based
    /// axes for it (InstrumentProjection.imageAxes). The user is told once in a notice, and
    /// the Projected Images panel keeps the warning while that kernel stays loaded.
    /// Compared against the last CHECKED state rather than the previous model, so a kernel
    /// loaded with the initial model is caught by the first update.
    let private withFrameKernelCheck (m : Model) : Model =
        let gis = m.scene.gisApp
        let state = gis.spiceKernel, gis.spiceKernelLoadSuccess
        let setWarning w (m : Model) =
            if m.scene.gisApp.projectedImageList.frameKernelWarning = w then m
            else m |> Optic.map _gisApp (fun g -> { g with projectedImageList = { g.projectedImageList with frameKernelWarning = w } })
        if frameKernelChecked = Some state then
            // same kernel; a new scene starts without the panel warning: put it back
            setWarning frameKernelWarningText m
        else
            frameKernelChecked <- Some state
            let warning =
                // a failed load unloads nothing: whatever was loaded before still applies
                if not gis.spiceKernelLoadSuccess then frameKernelWarningText
                else
                    PRo3D.SPICE.InstrumentProjection.resetAxisWarnings ()
                    match PRo3D.SPICE.InstrumentProjection.layoutMismatches DateTime.UtcNow with
                    | [] -> None
                    | ms ->
                        let names = ms |> List.map fst |> String.concat ", "
                        let deg = ms |> List.fold (fun a (_, d) -> max a d) 0.0
                        Some (sprintf "The loaded frames kernel names the axes of %s %.0f deg away from the instrument kernel's pixel layout (frames and instrument kernel of different versions?). SPICE (instrument frame) uses PRo3D's spacecraft-based axes for them instead; load a kernel set whose frames and instrument kernels belong together."
                                  names deg)
            let isNew = warning <> frameKernelWarningText || gis.spiceKernelLoadSuccess
            frameKernelWarningText <- warning
            let m = setWarning warning m
            match warning with
            | Some w when isNew ->
                Log.warn "[SPICE] %s" w
                m |> logScreen 12000 w
            | _ -> m

    let updateInternal
        (runtime   : IRuntime)
        (signature : IFramebufferSignature)
        (sendQueue : BlockingCollection<string>)
        (mailbox   : MessagingMailbox)
        (m         : Model)
        (msg       : ViewerAnimationAction) =

        Busy.scopeOpt (busyLabel msg) (fun () ->
        match msg with
        | ViewerMessage msg ->
            updateViewer runtime signature sendQueue mailbox m msg
            |> withFrameKernelCheck
        | AnewmationMessage msg ->
            //match msg with // Debugging Info
            //| Anewmation.AnimatorMessage.RealTimeTick ->
            //    let millis = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            //    Log.warn "Elapsed: %i" (millis - lastMillis)
            //    lastMillis <- millis
            //    ()
            //| _ -> 
            //    ()
            Animation.Animator.update msg m

        | ProvenanceMessage msg ->
            ProvenanceApp.update msg m
        )

    let updateWithProvenanceTracking 
        (runtime   : IRuntime) 
        (enableProvenance : bool)
        (signature : IFramebufferSignature) 
        (sendQueue : BlockingCollection<string>) 
        (mailbox   : MessagingMailbox) 
        (m         : Model) 
        (msg       : ViewerAnimationAction) =
        // counted for GET /activity; the armed state is what a client waits for before a
        // tool click (docs/Activity.md)
        let newModel =
            Activity.update (fun () ->
                let newModel = updateInternal runtime signature sendQueue mailbox m msg
                Activity.setArmed (toolArmed newModel)
                newModel)
        if enableProvenance then
            ProvenanceApp.track m newModel msg
        else
            newModel

    let mkBrushISg color size trafo : ISg<_> =
      Sg.sphere 5 color size 
        |> Sg.shader {
            do! Shader.stableTrafo
            do! DefaultSurfaces.vertexColor
            do! DefaultSurfaces.simpleLighting
        }
        |> Sg.noEvents
        |> Sg.trafo(trafo)
    
    /// DOM pointer events for the box selection (docs/AnnotationBoxSelection.md). Aardvark's
    /// mouse events report page coordinates and no modifier keys, so these read what they need
    /// straight off the event: the position relative to the render control (the selection
    /// overlay shares its origin), the control's size, the button and Shift/Alt.
    module private BoxSelectEvents =
        let private relX = "(function(){var r=event.currentTarget.getBoundingClientRect(); return event.clientX - r.left;})()"
        let private relY = "(function(){var r=event.currentTarget.getBoundingClientRect(); return event.clientY - r.top;})()"
        // a left press captures the pointer, so a drag that leaves the view keeps reporting
        let private captureAndButton =
            "(function(){ if (event.button === 0) { try { event.currentTarget.setPointerCapture(event.pointerId); } catch (e) {} } return event.button; })()"

        // the values arrive as JSON text; parsed by hand like GeometryLab's relative events,
        // since an integral pixel coordinate is not a float to FsPickler
        let private number (s : string) =
            match Double.TryParse(s.Trim().Trim('"'), Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
            | true, v -> v
            | _ -> 0.0
        let private flag (s : string) = s.Trim().Trim('"') = "true"

        let private pointer (kind : string) (button : string) (cb : BoxPointer -> 'msg) =
            onEvent kind
                [ button; relX; relY; "event.currentTarget.clientWidth"; "event.currentTarget.clientHeight"; "event.shiftKey"; "event.altKey" ]
                (fun args ->
                    match args with
                    | b :: x :: y :: w :: h :: shift :: alt :: _ ->
                        cb { button = int (number b); position = V2d(number x, number y); viewportSize = V2d(number w, number h)
                             shift = flag shift; alt = flag alt }
                    | _ -> cb { button = -1; position = V2d.Zero; viewportSize = V2d.Zero; shift = false; alt = false })

        let onDown cb = pointer "onpointerdown" captureAndButton cb
        let onUp   cb = pointer "onpointerup" "event.button" cb

        let onMove (cb : V2d -> 'msg) =
            onEvent "onpointermove" [ relX; relY ] (fun args ->
                match args with
                | x :: y :: _ -> cb (V2d(number x, number y))
                | _ -> cb V2d.Zero)

        let onCancel (msg : 'msg) =
            [ onEvent "onpointercancel" [] (fun _ -> msg)
              onEvent "onlostpointercapture" [] (fun _ -> msg) ]

    /// Ctrl/Shift held while focus leaves a render control are released elsewhere; that
    /// KeyUp never arrives here, and a stale ctrlFlag/shiftFlag would keep picking armed.
    let private releaseModifiersOnBlur : Attribute<ViewerAction> =
        onEvent' "onblur" [] (fun _ ->
            [KeyUp Aardvark.Application.Keys.LeftCtrl; KeyUp Aardvark.Application.Keys.LeftShift])

    let renderControlAttributes (id : string) (m: AdaptiveModel) =

        // Moves are sent only while a box is being dragged, so an idle view sends no move
        // traffic. Up and cancel stay attached: the handler set changes only once the server has
        // processed BoxSelectStart, and a quick click would otherwise lose its release.
        let boxSelectAtts =
            amap {
                yield BoxSelectEvents.onDown BoxSelectStart
                yield BoxSelectEvents.onUp BoxSelectEnd
                yield! BoxSelectEvents.onCancel BoxSelectCancel
                let! box = m.multiSelectBox
                if box.IsSome then
                    yield BoxSelectEvents.onMove BoxSelectMove
            }
            |> AttributeMap.ofAMap
            |> AttributeMap.mapAttributes (AttributeValue.map ViewerMessage)

        let renderControlAtts (model: AdaptiveNavigationModel) =
            amap {
                let! state = model.navigationMode
                let! directToolMode = m.directToolMode
                let! ctrlFlag = m.ctrlFlag

                // The camera is live whenever *some* mouse button still drives it. In
                // Direct Tool Mode that is middle (pan), right (orbit) and the wheel,
                // even while the tool owns the left button - `Navigation.update` drops
                // the left-button presses rather than unsubscribing the controller, so
                // you can zoom and pan without letting go of the tool.
                // The default mode is unchanged: holding Ctrl to use a tool stops the
                // camera dead, which is what keeps a navigation drag from re-firing a
                // pick (see docs/story-picking-during-navigation.md).
                let cameraLive = directToolMode || not ctrlFlag

                match state, cameraLive with
                | NavigationMode.FreeFly, true ->
                    yield! FreeFlyController.extractAttributes model.camera Navigation.Action.FreeFlyAction
                | NavigationMode.ArcBall, true ->                         
                    yield! ArcBallController.extractAttributes model.camera Navigation.Action.ArcBallAction
                | NavigationMode.MapView, true -> 
                    yield! MapViewController.extractAttributes model.camera Navigation.Action.MapViewControllerAction
                | NavigationMode.FreeFly, false                
                | NavigationMode.ArcBall, false 
                | NavigationMode.MapView, false ->
                    yield! AMap.empty
                
                | _ -> 
                    failwith "Invalid NavigationMode"
            } 
            |> AttributeMap.ofAMap |> AttributeMap.mapAttributes (AttributeValue.map NavigationMessage)   
        
        AttributeMap.unionMany [
            renderControlAtts m.navigation
                |> AttributeMap.mapAttributes (AttributeValue.map ViewerMessage)

            boxSelectAtts

            AttributeMap.ofList [
                attribute "style" "width:100%; height: 100%; float:left; background-color: #222222"
                attribute "data-samples" (sprintf "%i" dataSamples)
                attribute "useMapping" "true"
                // Pull keyboard focus onto the render control as soon as the cursor enters,
                // so modifier keys (ctrlFlag, drawing-key shortcuts) work without a prior click.
                // ... unless the comment dialog floating over the view has it (#887)
                attribute "onmouseenter" "if (!(document.activeElement && document.activeElement.closest && document.activeElement.closest('.annotation-comment-dialog'))) this.focus()"
                //attribute "showFPS" "true"
                //attribute "data-renderalways" "true"
                Aardvark.UI.Events.onKeyDown' (fun k ->
                    let drawingAction = getDrawingActionForKey (m.interaction |> AVal.force) k
                    [KeyDown k; DrawingMessage drawingAction]
                )
                onKeyUp   (KeyUp)
                releaseModifiersOnBlur
                clazz "mainrendercontrol"
                // from the boot script in viewRenderView, carrying the control's own id - its scene
                // name on the render server, which screenshots of the main view ask for
                onEvent "pro3dSceneBooted" [] (
                    fun p ->
                        match p with
                        | [sceneName] -> MainViewBooted (Pickler.json.UnPickleOfString sceneName)
                        | _ -> Nop
                )
                onEvent "resizeControl"  [] (
                    fun p -> 
                        match p with
                        | w::h::[] ->
                            let w : float = Pickler.json.UnPickleOfString w
                            let h : float = Pickler.json.UnPickleOfString h 
                            printfn "%A" (w,h)
                            ResizeMainControl(V2i(w,h),id)
                        | _ -> Nop 
                )] |> AttributeMap.mapAttributes (AttributeValue.map ViewerMessage)
                //onResize  (fun s -> OnResize(s,id))
            AttributeMap.ofList [
                onAfterRender (fun _ -> AnewmationMessage Animation.AnimatorMessage.RealTimeTick)
            ] 
        ]            

    let instrumentControlAttributes (id : string) (m: AdaptiveModel) = 
        AttributeMap.unionMany [
            AttributeMap.ofList [
                attribute "style" "width:100%; height: 100%; float:left; background-color: #222222"
                attribute "data-samples" (string dataSamples)
                attribute "useMapping" "true"
                onKeyDown (KeyDown)
                onKeyUp (KeyUp)
                releaseModifiersOnBlur
                clazz "instrumentrendercontrol"
                onEvent "resizeControl"  [] (
                    fun p -> 
                        match p with
                        | w::h::[] -> 
                            let w : float = Pickler.json.UnPickleOfString w
                            let h : float = Pickler.json.UnPickleOfString h
                            printfn "%A" (w,h)
                            ResizeMainControl(V2i(w,h),id)
                        | _ -> Nop 
                )
            ] |> AttributeMap.mapAttributes (AttributeValue.map ViewerMessage) 
        ]     
        
    let allowAnnotationPicking (m : AdaptiveModel) =
        // Whether the annotation pick target fires at all. Needs a pick-capable interaction
        // *and* the tool armed (Ctrl held, or not held in Direct Tool Mode) - this is the
        // sole arm gate for annotation selection / vertex grab now that DrawingModel carries
        // no draw/pick flags. Handle *visibility* is separate (allowVertexEditing).
        (m.interaction, ViewerUtils.toolArmed m) ||> AVal.map2 (fun interaction armed ->
            armed &&
            match interaction with
            | Interactions.PickAnnotation -> true
            | Interactions.DrawLog -> true
            // editing needs the same pick target: a click on the body re-selects, and the handles
            // ride in the same offscreen pass
            | Interactions.EditAnnotation -> true
            | _ -> false
        )

    /// Whether the control point handles are drawn and pickable. Unlike allowAnnotationPicking,
    /// this is the *only* mode that shows them - handles on every selected annotation everywhere
    /// would be noise, and would put every annotation's vertices in the pick buffer. Kept
    /// interaction-only (no toolArmed) so the handles stay visible while you reach for Ctrl.
    let allowVertexEditing (m : AdaptiveModel) =
        m.interaction |> AVal.map (function
            | Interactions.EditAnnotation -> true
            | _ -> false
        )

    let allowLogPicking (m : AdaptiveModel) =       
        // drawing app needs pickable stuff. however whether logs are pickable depends on 
        // outer application state. we consider annotations to pickable if they are visible
        // and we are in "pick annotation" mode.
        AVal.map3 (fun ctrlPressed directToolMode interaction ->
            match ctrlPressed, directToolMode, interaction with
            | true, false, Interactions.PickLog -> true
            | false, true, Interactions.PickLog -> true
            | _ -> false
        ) m.ctrlFlag m.directToolMode m.interaction

    // overlays that occur in instrumentview + main renderview
    let getOverlayed (m: AdaptiveModel) (view :aval<CameraView>) (frustum : aval<Frustum>) =
        let refSystem =
            Sg.view
                m.scene.config
                mrefConfig
                m.scene.referenceSystem
                view
            |> Sg.map ReferenceSystemMessage  

        let exploreCenter =
            Navigation.Sg.view m.navigation
            |> Sg.onOff m.scene.config.showExplorationPointGui
          
        let homePosition =
            Sg.viewHomePosition m.scene.surfacesModel

        let annotationTexts =
            DrawingApp.viewTextLabels 
                m.scene.config
                mdrawingConfig
                view 
                (m.annotationMetadata |> AVal.map (fun s -> s.showConfidenceLabels))
                m.drawing            
            
        let scaleBarTexts = 
            ScaleBarsApp.Sg.viewTextLabels 
                m.scene.scaleBars 
                view 
                m.scene.config
                mrefConfig
                m.scene.referenceSystem

        //let traverse = 
        //    let text = 
        //        TraverseApp.Sg.viewText 
        //            m.scene.referenceSystem
        //            view
        //            m.scene.config.nearPlane.value 
        //            (frustum |> AVal.map Frustum.horizontalFieldOfViewInDegrees)
        //            m.scene.traverses
        //        |> Sg.map TraverseMessage

        //    let traverse = 
        //        TraverseApp.Sg.view     
        //            m.navigation.camera.view //m.navigation.camera.view
        //            m.scene.referenceSystem
        //            m.scene.traverses   
        //            (AVal.constant None)
        //        |> Sg.map TraverseMessage

        //    Sg.ofList [text; traverse]

        let distancePointsText =
            ViewPlanApp.Sg.viewText
                m.scene.referenceSystem
                m.scene.viewPlans
            |> Sg.map ViewPlanMessage

        // priority-enabled traverses (rover/rimfax/waypoints) whose priority has no matching
        // surface layer are drawn here, on top of all surfaces. This is the depth-cleared overlay
        // layer, so a traverse with priority higher than the surfaces renders above them.
        let priorityTraverses =
            let isThereASurfaceWithPriority (p : int) =
                m.scene.surfacesModel.surfaces.flat
                |> AMap.toASetValues
                |> ASet.existsA (fun e ->
                    match e with
                    | AdaptiveSurfaces s -> s.priority.value |> AVal.map (fun pS -> int pS = p)
                    | _ -> AVal.constant false
                )

            TraverseApp.Sg.view
                view
                m.scene.config.nearPlane.value
                (frustum |> AVal.map Frustum.horizontalFieldOfViewInDegrees)
                m.scene.referenceSystem
                m.scene.traverses
                (AVal.constant None)
                isThereASurfaceWithPriority
                true // priority overlay pass: priority-enabled traverses on top
            |> Sg.map TraverseMessage

        [
            exploreCenter;
            refSystem;
            homePosition;
            annotationTexts |> Sg.noEvents
            scaleBarTexts
            priorityTraverses
            distancePointsText
        ] |> Sg.ofList
                                 
    /// While a control point is grabbed, shows where it would land: straight lines from the live
    /// surface hit to the two neighbouring control points.
    ///
    /// Straight on purpose. The terrain re-sampling happens on drop, so bending these to the
    /// surface here would promise a shape that has not been computed yet. The grabbed handle stays
    /// drawn at its old position, so the pair reads as "from here, to there".
    ///
    /// Drawn with PRo3D.Core.Drawing.Sg.lines, which re-bases the polyline on its first point and
    /// places it with a trafo, so the float32 vertex buffer never sees planetary-scale coordinates.
    let private vertexEditPreview (m : AdaptiveModel) =
        // previous -> live hit -> next, as one polyline. An end point of an open chain has only
        // one neighbour, so this is two points there and three in the middle of a line.
        let polyline =
            AVal.custom (fun t ->
                match m.drawing.vertexGrab.GetValue t, m.surfaceIntersection.GetValue t with
                | Some grab, Some hit ->
                    match m.drawing.annotations.flat.Content.GetValue t |> HashMap.tryFind grab.annotation with
                    | Some (AdaptiveAnnotations ann) when not (Geometry.isVertexEditable (ann.geometry.GetValue t))
                                                         && grab.pointIndex = EllipseEdit.CentreHandle ->
                        // the centre: the whole outline, moved in its plane to the cursor - where
                        // the drop puts it before draping it onto the terrain again
                        match ann.ellipticResults.GetValue t with
                        | Some r ->
                            let outline = ann.points.Content.GetValue t |> IndexList.toArray
                            match EllipseEdit.tryMovedOutline r outline hit.hitPoint with
                            | Some moved when moved.Length > 0 -> Array.append moved [| moved.[0] |]
                            | _ -> [||]
                        | None -> [||]
                    | Some (AdaptiveAnnotations ann) when not (Geometry.isVertexEditable (ann.geometry.GetValue t)) ->
                        // an ellipse axis end: from the end that stays (the opposite one of the same
                        // axis) to the cursor - the axis being dragged out
                        match PackedRendering.editHandles ann t |> Array.tryItem (grab.pointIndex ^^^ 1) with
                        | Some opposite -> [| opposite; hit.hitPoint |]
                        | None -> [||]
                    | Some (AdaptiveAnnotations ann) ->
                        let points = ann.points.Content.GetValue t
                        let count  = IndexList.count points
                        // a ring has as many segments as points, so its ends are neighbours too
                        let isClosed = IndexList.count (ann.segments.Content.GetValue t) >= count

                        let previous =
                            if grab.pointIndex > 0 then IndexList.tryAt (grab.pointIndex - 1) points
                            elif isClosed then IndexList.tryLast points
                            else None
                        // a point being added (#639) is not in `points` yet: it goes in before
                        // points[pointIndex], so that one is its next neighbour, not the one after
                        let nextIndex = if grab.inserting then grab.pointIndex else grab.pointIndex + 1
                        let next =
                            if nextIndex < count then IndexList.tryAt nextIndex points
                            elif isClosed then IndexList.tryFirst points
                            else None

                        [| previous; Some hit.hitPoint; next |] |> Array.choose id
                    | _ -> [||]
                | _ -> [||])

        polyline
        |> AVal.map (fun points ->
            if points.Length < 2 then Sg.empty
            else PRo3D.Core.Drawing.Sg.lines C4b.VRVisGreen 3.0 points)
        |> Sg.dynamic
        // a straight line between surface points runs through the terrain between them; drawn
        // over everything, like the handles it connects
        |> Sg.depthTest (AVal.constant DepthTest.None)
        |> Sg.pass PackedRendering.ellipseAxisGuidePass

    /// While a three-point ellipse is edited, its major and minor axes drawn through it in the
    /// colours of their handles (PackedRendering.EllipseEditColors), so it is plain which handle
    /// does what. Not depth tested, like the handles: the fitted plane runs partly under the
    /// terrain, and a guide that dips in and out says nothing. They show the stored shape and
    /// stay put during a grab, next to the green preview of the axis being dragged.
    let private ellipseAxisGuides (m : AdaptiveModel) =
        // built outside the custom: a node created inside it and read with its token goes stale
        let editingAllowed = allowVertexEditing m
        let axes =
            AVal.custom (fun t ->
                let editing  = editingAllowed.GetValue t
                match (if editing then m.drawing.annotations.singleSelectLeaf.GetValue t else None) with
                | Some id ->
                    match m.drawing.annotations.flat.Content.GetValue t |> HashMap.tryFind id with
                    | Some (AdaptiveAnnotations ann) when not (Geometry.isVertexEditable (ann.geometry.GetValue t)) ->
                        let h = PackedRendering.editHandles ann t
                        if h.Length >= 4 then
                            [| (PackedRendering.EllipseEditColors.major, [| h.[0]; h.[1] |])
                               (PackedRendering.EllipseEditColors.minor, [| h.[2]; h.[3] |]) |]
                        else [||]
                    | _ -> [||]
                | None -> [||])

        axes
        |> AVal.map (fun axes ->
            axes
            |> Array.map (fun (color, points) -> PRo3D.Core.Drawing.Sg.lines color 2.0 points)
            |> Sg.ofArray)
        |> Sg.dynamic
        |> Sg.depthTest (AVal.constant DepthTest.None)
        |> Sg.pass PackedRendering.ellipseAxisGuidePass

    // depthTested that occur in instrumentview + main renderview, and the annotation fills -
    // not drawn yet: the views draw them against their offscreen surfaces
    // (ViewerUtils.offscreenScene), Snapshots with the stencil renderer
    let getDepthTested (frustum: aval<Frustum>) (view :aval<CameraView>) (observer : aval<ObserverSystem option>) (id : string) (runtime : IRuntime) (m: AdaptiveModel) =
        let annotations, discs, fills, maps =
            DrawingApp.view 
                m.scene.config 
                mdrawingConfig
                observer
                m.scene.referenceSystem.planet
                view //m.navigation.camera.view 
                frustum
                runtime
                (m.viewPortSizes |> AMap.tryFind id |> AVal.map (Option.defaultValue V2i.II))
                (allowAnnotationPicking m)
                (allowVertexEditing m)
                { active = m.interaction |> AVal.map (fun i -> i = Interactions.AssignUnit)
                  armed  = ViewerUtils.toolArmed m }
                { drawingLine = m.interaction |> AVal.map (fun i -> i = Interactions.DrawAnnotation)
                  cursor      = m.surfaceIntersection |> AVal.map (Option.map (fun s -> s.hitPoint)) }
                m.drawing
         
        let annotationSg =
            let ds =
                discs
                |> Sg.map DrawingMessage
                |> Sg.fillMode (AVal.constant FillMode.Fill)
                |> Sg.cullMode (AVal.constant CullMode.None)

            let annos = 
                annotations
                |> Sg.map DrawingMessage
                |> Sg.fillMode (AVal.constant FillMode.Fill)
                |> Sg.cullMode (AVal.constant CullMode.None)
                
            Sg.ofList [ds;annos;]

        let scaleBars =
            ScaleBarsApp.Sg.view
                m.scene.scaleBars
                view //m.navigation.camera.view
                m.scene.config
                mrefConfig
                m.scene.referenceSystem
            |> Sg.map ScaleBarsMessage
       
        let traverses =
        
            let isThereASurfaceWithPriority (p : int) = 
                m.scene.surfacesModel.surfaces.flat
                |> AMap.toASetValues
                |> ASet.existsA (fun e -> 
                    match e with
                    | AdaptiveSurfaces s -> s.priority.value |> AVal.map (fun pS -> int pS = p) 
                    | _ -> AVal.constant false
                )


            let traverse =
                TraverseApp.Sg.view
                    view
                    m.scene.config.nearPlane.value
                    (frustum |> AVal.map Frustum.horizontalFieldOfViewInDegrees)
                    m.scene.referenceSystem
                    m.scene.traverses
                    (AVal.constant None)
                    isThereASurfaceWithPriority
                    false // depth-tested overlay pass: priority-disabled traverses
                |> Sg.map TraverseMessage

            traverse

        let distancePoints =
            ViewPlanApp.Sg.viewVPDistancePoints 
                m.scene.referenceSystem
                m.scene.viewPlans 
            |> Sg.map ViewPlanMessage    

        let surfaceIntersection =
            Picking.pickVisualization m
            |> Sg.noEvents

        let vertexEdit =
            Sg.ofList [ vertexEditPreview m; ellipseAxisGuides m ]
            |> Sg.noEvents

        let ellipseDrawing = 
            m.ellipseModel |> AVal.map (function
                | AdaptiveNone -> Sg.empty
                | AdaptiveSome m -> 
                    EllipseAnnotations.App.viewDepthTested m
            )
            |> Sg.dynamic
            
            
        let curtainSg = ViewerUtils.createCurtainSg view m

        // surface comparison: area spheres while placing, per-vertex differences once computed
        let comparisonSg =
            [
                Comparison.AreaSelection.sgAllAreas m.scene.comparisonApp.areas
                Comparison.AreaComparison.sgAllDifferences m.scene.comparisonApp.areas
            ] |> Sg.ofList

        let depthTested =
            [
                comparisonSg
                scaleBars;
                annotationSg
                traverses
                distancePoints
                surfaceIntersection
                vertexEdit
                curtainSg
                // Image Inspector markers: real geometry, depth-tested against the terrain. Built
                // only while the (experimental) panel is open: closed, nothing is in the graph.
                m.imageInspectorEnabled |> AVal.map (fun enabled ->
                    if enabled then
                        Sg.ofList [
                            ImageInspector.hoverSg m.imageHover view
                            ImageInspector.measureSg m.shadowMeasure m.scene.gisApp.projectedImageList.selectedImage view
                        ]
                    else Sg.empty)
                |> Sg.dynamic
            ] |> Sg.ofList

        let heightValidationDiscs =
            HeightValidatorApp.viewDiscs m.heighValidation |> Sg.map HeightValidation

        
        let sceneObjects =
            SceneObjectsApp.Sg.view m.scene.sceneObjectsModel m.scene.referenceSystem |> Sg.map SceneObjectsMessage

        let geologicSurfacesSg = 
            GeologicSurfacesApp.Sg.view m.scene.geologicSurfacesModel 
            |> Sg.map GeologicSurfacesMessage 

        let gisEntities = 
            let camera = (view, frustum) ||> AVal.map2 Camera.create
            Gis.GisApp.viewGisEntities camera m.scene.gisApp |> Sg.noEvents

        let sg =
            [
                depthTested;
                heightValidationDiscs;
                sceneObjects;
                geologicSurfacesSg
                gisEntities
                ellipseDrawing
            ] |> Sg.ofList
        sg, fills, (maps >> Sg.map DrawingMessage)

    let viewInstrumentView (runtime : IRuntime) (id : string) (m: AdaptiveModel) = 
        let frustum = m.scene.viewPlans.instrumentFrustum
        let observer = Gis.GisApp.getObserverSystemAdaptive m.scene.gisApp
        let icam = AVal.map2 Camera.create (m.scene.viewPlans.instrumentCam) m.scene.viewPlans.instrumentFrustum

        let ioverlayed = getOverlayed m m.scene.viewPlans.instrumentCam frustum

        let grouped = ViewerUtils.createGroupedSgs runtime m.scene.surfacesModel.sgGrouped m.scene.viewPlans.instrumentCam false true m
        let depthTested, fills, maps = getDepthTested frustum m.scene.viewPlans.instrumentCam observer id runtime m

        // instrument view control; surfaces offscreen per render client (#841)
        let icmds (values : RenderClientValues) =
            ViewerUtils.offscreenScene dataSamples grouped ioverlayed depthTested fills maps values
            |> Sg.map ViewerMessage

        onBoot "attachResize('__ID__')" (
            DomNode.RenderControl((instrumentControlAttributes id m), icam, icmds) //AttributeMap.Empty
        )

    let createOverlaySg (m: AdaptiveModel) = 
        let frustum = AVal.map2 (fun o f -> o |> Option.defaultValue f) m.overlayFrustum m.frustum // use overlay frustum if Some()
        let near = m.scene.config.nearPlane.value

        let overL = getOverlayed m m.navigation.camera.view frustum

        let leafLabels =
            m.scene.config.showLeafLabels 
            |> AVal.map (fun enabled -> 
                if enabled then
                    Sg.viewLeafLabels ~~0.01 ~~60.0 m.navigation.camera.view m.scene.surfacesModel
                else 
                    Sg.empty
            )
            |> Sg.dynamic
                                 
        let viewPlans =
            ViewPlanApp.Sg.view 
                m.scene.config 
                mrefConfig 
                m.scene.viewPlans 
                m.navigation.camera.view
            |> Sg.map ViewPlanMessage           
           
        let heightValidation =
            HeightValidatorApp.view m.heighValidation |> Sg.map HeightValidation            
            
        let orientationCube = PRo3D.OrientationCube.Sg.view m.navigation.camera.view m.scene.config m.scene.referenceSystem

        let ellipsePreview = 
            m.ellipseModel |> AVal.map (function 
                | AdaptiveNone -> 
                    Sg.empty 
                | AdaptiveSome m -> 
                    EllipseAnnotations.App.viewOverlayed m 
            )
            |> Sg.dynamic

           
        [
            overL;
            viewPlans; 
            leafLabels;
            heightValidation;
            ellipsePreview
        ] |> Sg.ofList 


    let viewRenderView (runtime : IRuntime) (id : string) (m: AdaptiveModel) = 

        let frustum = AVal.map2 (fun o f -> o |> Option.defaultValue f) m.overlayFrustum m.frustum // use overlay frustum if Some()
        let cam     = AVal.map2 Camera.create m.navigation.camera.view frustum

        let observer = Gis.GisApp.getObserverSystemAdaptive m.scene.gisApp

        let overlayed = createOverlaySg m

        let grouped = ViewerUtils.createGroupedSgs runtime m.scene.surfacesModel.sgGrouped m.navigation.camera.view true false m
        let depthTested, fills, maps =
            getDepthTested frustum m.navigation.camera.view observer id runtime m //annotations + scaleBars

        // OPCs in priority groups, offscreen per render client: their depth texture is what
        // the annotation fills are drawn against (#841)
        let cmds (values : RenderClientValues) =
            ViewerUtils.offscreenScene dataSamples grouped overlayed depthTested fills maps values
            |> Sg.map ViewerMessage

        // the control's id is its scene name on the render server; screenshots need it
        onBoot "aardvark.processEvent('__ID__', 'pro3dSceneBooted', '__ID__')" (
            onBoot "attachResize('__ID__')" (
                DomNode.RenderControl((renderControlAttributes id m), cam, cmds)
            )
        )
        
    let view (runtime : IRuntime) (m: AdaptiveModel) = //(localhost: string)

        let viewerDependencies = Html.semui @ [
            { kind = Stylesheet;  name = "semui-overrides"; url = "./resources/semui-overrides.css" }
            { kind = Stylesheet;  name = "fonts";           url = "./resources/fonts.css" }
            { kind = Script;      name = "errorReporting";  url = "./resources/errorReporting.js"  }
            { kind = Script;      name = "resize";  url = "./resources/ResizeSensor.js"  }
            { kind = Script;      name = "resizeElem";  url = "./resources/ElementQueries.js"  }
            { kind = Script;      name = "utilities";  url = "./resources/utilities.js"  }
        ]
        
        let bodyAttributes : list<Attribute<ViewerAnimationAction>> = [
            style "background: #1B1C1E; height:100%; overflow-y:scroll; overflow-x:hidden;" //] //overflow-y : visible
            onMouseUp (fun button pos -> ViewerAnimationAction.ViewerMessage (EndDragging (pos, button)))
        ]

        page (
            fun request -> 
                Gui.Pages.pageRouting viewerDependencies bodyAttributes m viewInstrumentView viewRenderView runtime request
        )
                           
    let threadPool (m: Model) =
        let unionMany xs = List.fold ThreadPool.union ThreadPool.empty xs

        let animation = 
            AnimationApp.ThreadPool.threads m.animations |> ThreadPool.map AnimationMessage

        let nav =
            match m.navigation.navigationMode with
            | NavigationMode.FreeFly -> 
                FreeFlyController.threads m.navigation.camera
                |> ThreadPool.map Navigation.FreeFlyAction |> ThreadPool.map NavigationMessage
            | NavigationMode.ArcBall ->
                ArcBallController.threads m.navigation.camera
                |> ThreadPool.map Navigation.ArcBallAction |> ThreadPool.map NavigationMessage
            | NavigationMode.MapView ->
                MapViewController.threads m.navigation.camera
                |> ThreadPool.map Navigation.MapViewControllerAction |> ThreadPool.map NavigationMessage
            | _ -> failwith "invalid nav mode"
         
      //  let minerva = MinervaApp.threads m.minervaModel |> ThreadPool.map MinervaActions

        let sBookmarks = SequencedBookmarksApp.threads m.scene.sequencedBookmarks |> ThreadPool.map SequencedBookmarkMessage

        let comparison = ComparisonApp.threads m.scene.comparisonApp |> ThreadPool.map ComparisonMessage

        unionMany [animation; nav; m.scene.feedbackThreads; sBookmarks; comparison; m.backgroundPicking]
            |> ThreadPool.map ViewerMessage
            |> ThreadPool.union (
                Animation.Animator.threads m.animator 
                                    |> ThreadPool.map AnewmationMessage)
        
    let loadWaypoints m = 
        match Serialization.fileExists "./waypoints.wps" with
        | Some path -> 
            let wp = Serialization.loadAs<IndexList<WayPoint>> path
            { m with waypoints = wp }
        | None -> m

    type ViewerStartupLoad =
        | Empty
        | LoadLastScene
        | LoadScene of string

    let start 
        (runtime             : IRuntime) 
        (signature           : IFramebufferSignature)
        (startupLoad         : ViewerStartupLoad)
        (messagingMailbox    : MessagingMailbox)
        (sendQueue           : BlockingCollection<string>)
        (dumpFile            : string)
        (cacheFile           : string)
        (renderingUrl        : string)
        (dataSamples         : int)
        (enableProvenance    : bool)
        (screenshotDirectory : string)
        (viewerVersion       : string)
        =

        let viewerInitial =
            PRo3D.Viewer.Viewer.initial 
                messagingMailbox 
                StartupArgs.initArgs 
                renderingUrl
                dataSamples 
                screenshotDirectory 
                _animator 
                viewerVersion
                
        let m = 
            match startupLoad with
            | Empty -> 
                viewerInitial
                |> ProvenanceApp.emptyWithModel enableProvenance
                |> ViewerIO.loadRoverData
            | LoadLastScene ->
                viewerInitial
                |> ProvenanceApp.emptyWithModel enableProvenance
                |> SceneLoader.loadLastScene runtime signature                
                |> SceneLoader.loadLogBrush
                |> ViewerIO.loadRoverData                
                |> ViewerIO.loadAnnotations
                |> ViewerIO.loadCorrelations
                |> ViewerIO.loadLastFootPrint
                |> ViewerIO.loadSequencedBookmarks
                //|> ViewerIO.loadMinerva dumpFile cacheFile
                //|> ViewerIO.loadLinking
                |> SceneLoader.reconcileSceneBody
                |> SceneLoader.addScaleBarSegments
                |> SceneLoader.addGeologicSurfaces
                |> sceneOpened
            | LoadScene path ->
                viewerInitial
                |> ProvenanceApp.emptyWithModel enableProvenance
                |> SceneLoader.loadSceneFromFile runtime signature path
                |> SceneLoader.loadLogBrush
                |> ViewerIO.loadRoverData                
                |> ViewerIO.loadAnnotations
                |> ViewerIO.loadCorrelations
                |> ViewerIO.loadLastFootPrint
                |> ViewerIO.loadSequencedBookmarks
                //|> ViewerIO.loadMinerva dumpFile cacheFile
                //|> ViewerIO.loadLinking
                |> SceneLoader.reconcileSceneBody
                |> SceneLoader.addScaleBarSegments
                |> SceneLoader.addGeologicSurfaces
                |> sceneOpened
                
        let app = {
            unpersist = Unpersist.instance
            threads   = threadPool
            view      = view runtime //localhost
            update    = updateWithProvenanceTracking runtime enableProvenance signature sendQueue messagingMailbox
            initial   = m
        }
        app.start()

