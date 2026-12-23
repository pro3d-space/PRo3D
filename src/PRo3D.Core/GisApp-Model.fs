namespace PRo3D.Core.Gis


open System
open FSharp.Data.Adaptive
open Adaptify
open PRo3D.Base
open PRo3D.Core
open PRo3D.ImageMapping

open PRo3D.Core.Surface
open PRo3D.Base.Gis
open Chiron
open Aardvark.UI.Primitives

open Aardvark.Base


/// One saved instrument (GisApp "instrumentFovs"): only the instruments a scene changed
/// from the kernel default (field of view, or flipped rows) are written, so a scene that
/// never touched them looks as before and picks up corrected kernel values in later
/// releases. `flipRows` is always written; absent (older scenes) = the instrument's
/// default (InstrumentProjection.defaultFlipRows), and older releases ignore it.
type InstrumentFovJson =
    {
        instrument : string
        horizontal : float
        vertical   : float
        flipRows   : bool
    }
    static member ToJson (x : InstrumentFovJson) =
        json {
            do! Json.write      "instrument" x.instrument
            do! Json.writeFloat "horizontal" x.horizontal
            do! Json.writeFloat "vertical"   x.vertical
            do! Json.write      "flipRows"   x.flipRows
        }
    static member FromJson (_ : InstrumentFovJson) =
        json {
            let! instrument = Json.read      "instrument"
            let! horizontal = Json.readFloat "horizontal"
            let! vertical   = Json.readFloat "vertical"
            let! (flipRows : Option<bool>) = Json.tryRead "flipRows"
            return { instrument = instrument; horizontal = horizontal; vertical = vertical
                     flipRows = flipRows |> Option.defaultValue (PRo3D.SPICE.InstrumentProjection.defaultFlipRows instrument) }
        }

module InstrumentFovJson =
    let private valid (v : float) = Double.IsFinite v && v > 0.0 && v < 180.0

    let ofModel (f : InstrumentFov) : InstrumentFovJson =
        { instrument = f.instrument; horizontal = f.horizontal.value; vertical = f.vertical.value; flipRows = f.flipRows }

    /// An unusable angle falls back to the kernel default (an instrument without one is
    /// dropped); the row flip is kept either way.
    let toOverride (x : InstrumentFovJson) : Option<string * PRo3D.SPICE.InstrumentProjection.InstrumentSetup> =
        if String.IsNullOrWhiteSpace x.instrument then None
        else
            let fov =
                if valid x.horizontal && valid x.vertical then
                    let f : PRo3D.SPICE.InstrumentProjection.Fov = { horizontal = x.horizontal; vertical = x.vertical }
                    Some f
                else InstrumentFov.kernelDefault x.instrument
            fov |> Option.map (fun fov ->
                let s : PRo3D.SPICE.InstrumentProjection.InstrumentSetup = { fov = fov; flipRows = x.flipRows }
                x.instrument, s)

type GisSurface = {
    surfaceId       : SurfaceId
    entity          : option<EntitySpiceName>
    referenceFrame  : option<FrameSpiceName>
} with
    static member FromJson(_ : GisSurface) = 
        json {
            let! surfaceId          = Json.read    "surfaceId"        
            let! entity             = Json.tryRead "entity"             
            let! referenceFrame     = Json.tryRead "referenceFrame"
         
            return {
                surfaceId      = surfaceId     
                entity         = entity          
                referenceFrame = referenceFrame                   
            }
        }
    static member ToJson (x : GisSurface) =
        json {              
            do! Json.write      "surfaceId"           x.surfaceId     
            do! Json.write      "entity"              x.entity         
            do! Json.write      "referenceFrame"      x.referenceFrame
        }


[<ModelType>]
type ObservationInfo = {
    target         : option<EntitySpiceName>
    observer       : option<EntitySpiceName>
    time           : Calendar
    referenceFrame : option<FrameSpiceName>
} with
    /// returns target, observer and referenceFrame if they are all Some
    member this.valuesIfComplete =
        match this.observer, this.target, this.referenceFrame with
        | Some o, Some t, Some r ->
            Some (t, o, r)
        | _ -> // TODO rno extend to provide nice log messages
            None
    static member FromJson(_ : ObservationInfo) = 
        json {
            let! target         = Json.read    "target"        
            let! observer       = Json.read    "observer"      
            // written as UTC with a "Z" (Chiron's DateTime codec), read back as
            // DateTimeKind.Utc -- the same instant as before, only no longer local
            let! time           = Json.read    "time"
            let time =
                match Calendar.tryParseUtc time with
                | Some time -> Calendar.fromDate time
                | None -> Calendar.fromDate DateTime.UtcNow
            let! referenceFrame = Json.tryRead "referenceFrame"
            
            return {
                target         = target        
                observer       = observer      
                time           = time          
                referenceFrame = referenceFrame
            }
        }
    static member ToJson (x : ObservationInfo) =
        json {              
            do! Json.write      "target"          x.target
            do! Json.write      "observer"        x.observer      
            do! Json.write      "time"            x.time.date
            do! Json.write      "referenceFrame"  x.referenceFrame  
        }

type ObservationInfoAction = 
    | CalendarMessage   of Calendar.CalendarAction
    | SetTarget         of option<EntitySpiceName>
    | SetObserver       of option<EntitySpiceName>
    | SetTime           of DateTime
    | SetReferenceFrame of option<FrameSpiceName>
    | Reset

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module GisSurface =
    let fromBody surfaceId entity =
        {
            surfaceId = surfaceId
            entity    = entity
            referenceFrame = None
        }
    let fromFrame surfaceId frame =
        {
            surfaceId = surfaceId
            entity    = None
            referenceFrame = frame
        }

[<ModelType>]
type MissionTimeEntry = {
    [<NonAdaptive>]
    minDate : DateTime
    [<NonAdaptive>]
    maxDate : DateTime
    [<NonAdaptive>]
    name    : string

    value : NumericInput
}


[<ModelType>]
type GisApp = 
    {
        version                : int
        defaultObservationInfo : ObservationInfo
        entities               : HashMap<EntitySpiceName, Entity>
        newEntity              : Option<Entity>
        newFrame               : Option<ReferenceFrame>
        referenceFrames        : HashMap<FrameSpiceName, ReferenceFrame>
        gisSurfaces            : HashMap<SurfaceId, GisSurface>
        spiceKernel            : Option<CooTransformation.SPICEKernel>
        spiceKernelLoadSuccess : bool
        /// Time changes (calendar, mission time table) re-aim the camera from the camera
        /// source body. Off: only the time moves; the view stays where the user put it.
        cameraFollowsSource    : bool
        projectedImageList     : ProjectedImageListModel
        showMarkers            : bool // whether line + text markers are displayed (for known planets)

        selectedMissionTimeRow : Option<Index>
        missionTimesEntries    : Option<IndexList<MissionTimeEntry>>
    } 
with
    static member current = 0

module GisAppJson =
    let read0 =
        json {
            let! defaultObservationInfo = Json.read "defaultObservationInfo"
            let! entities  = Json.read "entities"         
            let entities =
                entities 
                |> List.map (fun (x : Entity) -> x.spiceName, x)
            let! referenceFrames = Json.read "referenceFrames"       
            let referenceFrames =
                referenceFrames 
                |> List.map (fun (x : ReferenceFrame) -> x.spiceName, x)     
            let! gisSurfaces = Json.tryRead "gisSurfaces"     
            let gisSurfaces =
                match gisSurfaces with
                | Some gisSurfaces ->
                    gisSurfaces
                    |> List.map (fun (x : GisSurface) -> x.surfaceId, x)                     
                | None -> List.empty
            let! (spiceKernel : option<string>) = Json.tryRead "spiceKernel"

            // additive, default on; the unused "cameraInObserver" before it was never written
            let! cameraFollowsSource = Json.tryRead "cameraFollowsSource"

            let! showMarkers = Json.tryRead "showMarkers"

            // Additive field (tryRead + default), so scenes from before it existed load
            // unchanged. Of the image list only the mode, the winding switch and the
            // import folder are persisted (projectedImagesDirectory, below).
            let! (lightingMode : Option<int>) = Json.tryRead "lightingMode"
            let lightingMode =
                // a scene without the field predates it: it had the camera light (Headlight)
                lightingMode |> Option.map enum<LightingMode> |> Option.defaultValue LightingMode.Headlight
            let! (windingCorrection : Option<bool>) = Json.tryRead "windingCorrection"
            // additive: what is projected (whole stack, selected, top of stack); absent = FullStack
            let! (projectionStackMode : Option<int>) = Json.tryRead "projectionStackMode"
            // additive: only the folder is stored; the images themselves are
            // re-imported from it when the scene is applied (SceneLoader.updateGisApp)
            let! (imageDirectory : Option<string>) = Json.tryRead "projectedImagesDirectory"
            // additive: stack file names bottom -> top, mapped back to the re-imported images
            let! (stackFiles : Option<list<string>>) = Json.tryRead "projectedImagesStack"
            // additive: the stack images switched off with their eye icon (file names)
            let! (hiddenFiles : Option<list<string>>) = Json.tryRead "projectedImagesHidden"
            // additive: the instruments whose field of view the scene changed
            let! (fovs : Option<list<InstrumentFovJson>>) = Json.tryRead "instrumentFovs"
            let fovs = fovs |> Option.defaultValue [] |> List.choose InstrumentFovJson.toOverride

            return {
                version                = GisApp.current
                defaultObservationInfo = defaultObservationInfo
                referenceFrames        = HashMap.ofList referenceFrames
                entities               = HashMap.ofList entities
                newEntity              = None
                newFrame               = None
                gisSurfaces            = HashMap.ofList gisSurfaces
                spiceKernel            = Option.map CooTransformation.SPICEKernel.ofPath spiceKernel
                cameraFollowsSource    = Option.defaultValue true cameraFollowsSource
                spiceKernelLoadSuccess = false
                projectedImageList        =
                    { ProjectedImageListModel.create () with
                        lightingMode = lightingMode
                        windingCorrection = Option.defaultValue false windingCorrection
                        // a value this release does not know (a newer scene): the full stack
                        projectionMode =
                            projectionStackMode
                            |> Option.map enum<ProjectionStackMode>
                            |> Option.filter (fun m -> Enum.IsDefined(typeof<ProjectionStackMode>, m))
                            |> Option.defaultValue ProjectionStackMode.FullStack
                        imageDirectory = imageDirectory
                        pendingStack = Option.defaultValue [] stackFiles
                        pendingHidden = Option.defaultValue [] hiddenFiles
                        instrumentFovs = InstrumentFov.withOverrides fovs }
                showMarkers            = Option.defaultValue false showMarkers

                selectedMissionTimeRow = None
                missionTimesEntries    = None
            }
        }
    
type GisApp with 
    static member ToJson (x : GisApp) =
        json {              
            do! Json.write "version"                 GisApp.current
            do! Json.write "defaultObservationInfo"  x.defaultObservationInfo               
            do! Json.write "referenceFrames"         (x.referenceFrames |> HashMap.toList |> List.map snd)           
            do! Json.write "entities"                (x.entities |> HashMap.toList |> List.map snd)   
            do! Json.write "gisSurfaces"             (x.gisSurfaces |> HashMap.toList |> List.map snd)
            do! Json.write "spiceKernel"             (Option.map CooTransformation.SPICEKernel.toPath x.spiceKernel)
            do! Json.write "showMarkers"             x.showMarkers
            do! Json.write "cameraFollowsSource"     x.cameraFollowsSource
            // The sun/lighting mode must survive save/load: PRo3D.Snapshots.exe restores
            // the scene through this codec, so an unserialized mode would silently reset
            // to Off in every batch render.
            do! Json.write "lightingMode"            (int x.projectedImageList.lightingMode)
            // a property of the scene's OPCs, so it travels with the scene (and into
            // PRo3D.Snapshots) like the lighting mode
            do! Json.write "windingCorrection"       x.projectedImageList.windingCorrection
            // what is projected; travels with the scene (and into PRo3D.Snapshots) like
            // the lighting mode. Older releases ignore the key.
            do! Json.write "projectionStackMode"     (int x.projectedImageList.projectionMode)
            // new key, written only when set: older releases ignore it
            match x.projectedImageList.imageDirectory with
            | Some dir -> do! Json.write "projectedImagesDirectory" dir
            | None -> ()
            let stackFiles = ProjectedImageListModel.stackFileNames x.projectedImageList
            if not stackFiles.IsEmpty then
                do! Json.write "projectedImagesStack" stackFiles
            // new key, written only when a stack image is hidden: older releases ignore it
            // (and project every stack image). The global switch is not saved.
            let hiddenFiles = ProjectedImageListModel.hiddenFileNames x.projectedImageList
            if not hiddenFiles.IsEmpty then
                do! Json.write "projectedImagesHidden" hiddenFiles
            // new key, written only when an instrument differs from its kernel default or its default row flip
            let fovOverrides =
                x.projectedImageList.instrumentFovs
                |> HashMap.toList
                |> List.choose (fun (_, f) -> if InstrumentFov.isOverride f then Some (InstrumentFovJson.ofModel f) else None)
                |> List.sortBy (fun f -> f.instrument)
            if not fovOverrides.IsEmpty then
                do! Json.write "instrumentFovs" fovOverrides
        }
    static member FromJson (_ : GisApp) =
        json {
            let! v = Json.read "version"
            match v with
            | 0 -> return! GisAppJson.read0
            | _ ->
                return! v 
                |> sprintf "don't know version %A  of Scene" 
                |> Json.error
        }

type EntityAction =
    | SetLabel          of string
    | SetSpiceName      of string
    | SetSpiceNameText  of string
    | ToggleDraw        
    | ToggleTrajectory
    | SetTextureName    of string
    | SetRadius         of float
    | SetTrajectoryLength of float
    | SetReferenceFrame of option<FrameSpiceName>
    | Delete            of EntitySpiceName
    | Edit              of EntitySpiceName
    | Cancel            of EntitySpiceName
    | Save              of EntitySpiceName
    | Close             of EntitySpiceName
    | FlyTo             of EntitySpiceName

type ReferenceFrameAction = 
    | SetLabel          of string
    | SetSpiceName      of string
    | SetSpiceNameText  of string
    | Delete            of FrameSpiceName
    | Cancel
    | Save      

type GisAppAction =
    | Observe
    | AssignBody                of (SurfaceId * option<EntitySpiceName>)
    | AssignReferenceFrame      of (SurfaceId * option<FrameSpiceName>) 
    | SurfacesMessage           of SurfaceAppAction
    | ObservationInfoMessage    of ObservationInfoAction
    | BookmarkObservationInfoMessage of (BookmarkId * ObservationInfoAction)
    | EntityMessage             of (EntitySpiceName * EntityAction)
    | FrameMessage              of (FrameSpiceName * ReferenceFrameAction)
    | SetSpiceKernel            of string
    | ToggleCameraFollowsSource
    | NewEntity
    | NewFrame
    | ProjectedImageListMessage of ProjectedImageListMessage
    | ToggleDrawMarkers
    | SetMissionTimesRowAndSetDate of (MissionTimeEntry * Index)
    | InitializeMissionTimeEntries
    | SetTime                   of (MissionTimeEntry * Index * float)
    | Empty

