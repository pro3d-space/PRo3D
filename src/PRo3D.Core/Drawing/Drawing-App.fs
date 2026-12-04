#nowarn "44" 
namespace PRo3D.Core.Drawing

open System
open System.IO

open PRo3D.Base

//open System.Windows.Forms
open System.Text
open System.Net.WebSockets
open System.Threading
open System.Collections.Concurrent    

open Aardvark.Base
open Aardvark.Application
open Aardvark.UI
open Aardvark.UI.Primitives

open FSharp.Data.Adaptive
open FSharp.Data.Adaptive.Operators


open Aardvark.Rendering
open Aardvark.Application
open Aardvark.SceneGraph
open Aardvark.Data.Opc
open Aardvark.Rendering.Text

open Aardvark.UI

open Aardvark.UI    

open PRo3D

open PRo3D.Base
open PRo3D.Base.Gis
open PRo3D.Base.Annotation
open PRo3D.Core

open Chiron

module DrawingApp =


    let mutable usePackedAnnotationRendering = true

   // open Newtonsoft.Json

    /// Walks the straight line from `a` to `b` in `samplingDistance` steps and projects each step
    /// onto the surface with `samplePoint`, dropping the steps that miss.
    ///
    /// The resulting Segment carries only the *interior* samples in `points`; `getPolylinePoints`
    /// puts `startPoint` and `endPoint` around them when it flattens the annotation.
    ///
    /// Shared by `addPoint` (a freshly drawn segment) and `MoveVertex` (re-sampling the segments
    /// either side of a moved control point) so the two cannot drift apart.
    let resampleSegment (samplingDistance : float) (samplePoint : V3d -> Option<V3d>) (a : V3d) (b : V3d) : Segment =
        let vec    = b - a
        let length = vec.Length
        // A zero-length segment has no direction to walk along, and a non-positive sampling
        // distance would ask for infinitely many steps. Both collapse to a bare start/end pair.
        // The first case is reachable from vertex editing: dropping a point onto its neighbour.
        if length <= 0.0 || samplingDistance <= 0.0 then
            { startPoint = a; endPoint = b; points = IndexList.empty }
        else
            let dir          = vec / length
            let numOfSamples = (length / samplingDistance) |> floor |> int
            let points =
                [ for s in 1 .. numOfSamples do
                    let p = a + dir * (float s) * samplingDistance // world space
                    match samplePoint p with
                    | None -> ()
                    | Some projectedPoint -> yield projectedPoint ]
            { startPoint = a; endPoint = b; points = IndexList.ofList points }

    /// Whether an annotation's segments form a closed ring (Annotation.hasClosingSegment).
    let private hasClosingSegment (pointCount : int) (segmentCount : int) =
        Annotation.hasClosingSegment pointCount segmentCount

    /// The segments invalidated by moving control point `pointIndex`.
    ///
    /// Segment j runs points[j] -> points[j+1], so an interior point sits between segments j-1 and
    /// j. On a ring the first and last points additionally bound the trailing closing segment.
    let touchedSegments (pointCount : int) (segmentCount : int) (pointIndex : int) : list<int> =
        if segmentCount <= 0 || pointIndex < 0 || pointIndex >= pointCount then
            []
        else
            let isClosed = hasClosingSegment pointCount segmentCount
            let closing  = segmentCount - 1
            let before =
                if pointIndex > 0 then Some (pointIndex - 1)
                elif isClosed then Some closing
                else None
            let after =
                if pointIndex < pointCount - 1 then Some pointIndex
                elif isClosed then Some closing
                else None
            [ before; after ]
            |> List.choose id
            |> List.distinct
            |> List.filter (fun i -> i >= 0 && i < segmentCount)

    /// The two control points segment `segmentIndex` spans, or None if the index is out of range.
    /// The closing segment of a ring runs first -> last, matching how `closePolyline` builds it.
    let segmentEndpoints (points : IndexList<V3d>) (segmentCount : int) (segmentIndex : int) : Option<V3d * V3d> =
        let pointCount = IndexList.count points
        if hasClosingSegment pointCount segmentCount && segmentIndex = segmentCount - 1 then
            match IndexList.tryFirst points, IndexList.tryLast points with
            | Some first, Some last -> Some (first, last)
            | _ -> None
        else
            match IndexList.tryAt segmentIndex points, IndexList.tryAt (segmentIndex + 1) points with
            | Some a, Some b -> Some (a, b)
            | _ -> None

    /// Recomputes what an annotation derives from its points: dip and strike, and the results
    /// (length, area, height, ...). After every edit of the points.
    let private withMeasurements (up : V3d) (north : V3d) (planet : Planet) (a : Annotation) =
        let a = { a with dnsResults = a.points |> DipAndStrike.calculateDipAndStrikeResults up north }
        { a with results = Some (Calculations.calculateAnnotationResults a up north planet) }

    /// Moves control point `pointIndex` to `position` and brings the annotation back into a
    /// consistent state: the segments either side of the point are re-sampled onto the surface, and
    /// the derived measurements are recomputed.
    ///
    /// Annotations drawn with `Projection.Linear` - which `SetGeometry` selects for every tool
    /// except the two ellipse ones - carry no segments at all, and none are invented here: the
    /// annotation keeps the shape it was drawn with.
    ///
    /// `modelTrafo` is deliberately left alone. It is the precision anchor the packed renderer
    /// works in, and re-anchoring it on every edit would be churn for no gain.
    let moveVertex
        (up : V3d) (north : V3d) (planet : Planet)
        (samplingDistance : float) (samplePoint : V3d -> Option<V3d>)
        (pointIndex : int) (position : V3d)
        (a : Annotation) : Annotation =

        if pointIndex < 0 || pointIndex >= IndexList.count a.points then
            a
        else
            let points = a.points |> IndexList.setAt pointIndex position

            let segmentCount = IndexList.count a.segments
            let segments =
                if segmentCount = 0 then
                    a.segments
                else
                    touchedSegments (IndexList.count points) segmentCount pointIndex
                    |> List.fold (fun (segs : IndexList<Segment>) i ->
                        match segmentEndpoints points segmentCount i with
                        | Some (s, e) -> segs |> IndexList.setAt i (resampleSegment samplingDistance samplePoint s e)
                        | None        -> segs
                    ) a.segments

            { a with points = points; segments = segments }
            |> withMeasurements up north planet

    // ---- adding points (#639, docs/AnnotationVertexEditing.md "Adding points") ----------------

    let private geometryAfterInsert (geometry : Geometry) =
        if geometry = Geometry.Line then Geometry.Polyline else geometry

    /// The largest index a new point can be inserted at: before the last point of an open chain,
    /// or after it on a ring whose closing segment is stored (a Linear polygon has no segments
    /// and repeats its first point at the end instead, so it inserts like an open chain).
    let private maxInsertIndex (pointCount : int) (segmentCount : int) =
        if segmentCount > 0 && hasClosingSegment pointCount segmentCount then pointCount else pointCount - 1

    /// Whether the segments are the ones the point indices describe - one per pair of points,
    /// plus a closing one on a ring - or there are none (Projection.Linear).
    let private segmentsConsistent (pointCount : int) (segmentCount : int) =
        segmentCount = 0 || segmentCount = pointCount - 1 || segmentCount = pointCount

    /// Inserts a new control point at `pointIndex`, splitting the segment between
    /// points[pointIndex - 1] and points[pointIndex] (on a ring, `pointIndex` = point count splits
    /// the closing segment). Both halves are re-sampled onto the surface like a moved point's
    /// segments, and the measurements recomputed. Annotations without segments stay without.
    ///
    /// Returns `a` itself when the insert does not apply, so the caller can tell "no change".
    let insertVertex
        (up : V3d) (north : V3d) (planet : Planet)
        (samplingDistance : float) (samplePoint : V3d -> Option<V3d>)
        (pointIndex : int) (position : V3d)
        (a : Annotation) : Annotation =

        let pointCount   = IndexList.count a.points
        let segmentCount = IndexList.count a.segments
        if not (Geometry.canInsertVertex a.geometry)
           || not (segmentsConsistent pointCount segmentCount)
           || pointIndex < 1 || pointIndex > maxInsertIndex pointCount segmentCount then
            a
        else
            let points = a.points |> IndexList.insertAt pointIndex position
            let segments =
                if segmentCount = 0 then
                    a.segments
                else
                    // segment pointIndex - 1 keeps its slot and becomes the first half; the second
                    // half is new. Both are re-sampled below, so the placeholder's content is moot.
                    let placeholder = { startPoint = position; endPoint = position; points = IndexList.empty }
                    let segments = a.segments |> IndexList.insertAt pointIndex placeholder
                    let newCount = segmentCount + 1
                    touchedSegments (IndexList.count points) newCount pointIndex
                    |> List.fold (fun (segs : IndexList<Segment>) i ->
                        match segmentEndpoints points newCount i with
                        | Some (s, e) -> segs |> IndexList.setAt i (resampleSegment samplingDistance samplePoint s e)
                        | None        -> segs
                    ) segments

            { a with points = points; segments = segments; geometry = geometryAfterInsert a.geometry }
            |> withMeasurements up north planet

    /// Turns terrain sample `sampleIndex` of segment `segmentIndex` into a control point where it
    /// is: the segment is split at the sample, and the samples either side are kept exactly - no
    /// re-sampling, so the drawn line does not move by a pixel.
    ///
    /// Returns `a` itself when there is no such sample.
    let promoteSample
        (up : V3d) (north : V3d) (planet : Planet)
        (segmentIndex : int) (sampleIndex : int)
        (a : Annotation) : Annotation =

        let pointCount   = IndexList.count a.points
        let segmentCount = IndexList.count a.segments
        let split =
            if not (Geometry.canInsertVertex a.geometry) || not (segmentsConsistent pointCount segmentCount) then None
            else
                match IndexList.tryAt segmentIndex a.segments with
                | Some seg ->
                    let samples = IndexList.toArray seg.points
                    if sampleIndex < 0 || sampleIndex >= samples.Length then None
                    else
                        let s = samples.[sampleIndex]
                        // seg.startPoint -> s and s -> seg.endPoint, in stored order
                        let toS   = { startPoint = seg.startPoint; endPoint = s; points = IndexList.ofArray samples.[.. sampleIndex - 1] }
                        let fromS = { startPoint = s; endPoint = seg.endPoint; points = IndexList.ofArray samples.[sampleIndex + 1 ..] }
                        Some (seg, s, toS, fromS)
                | None -> None

        match split with
        | None -> a
        | Some (seg, s, toS, fromS) ->
            let isClosing = hasClosingSegment pointCount segmentCount && segmentIndex = segmentCount - 1
            let edited =
                if not isClosing then
                    // segment j runs points[j] -> points[j+1]; the sample goes between them
                    Some (a.points |> IndexList.insertAt (segmentIndex + 1) s,
                          a.segments |> IndexList.setAt segmentIndex toS |> IndexList.insertAt (segmentIndex + 1) fromS)
                else
                    // The ring runs ... last -> first over the closing segment, so the sample is
                    // appended as the new last point. The closing segment keeps the orientation it
                    // was stored in: first -> last as closePolyline writes it (#821), or the legacy
                    // last -> first, which retrievePoints reads as it is.
                    let first = IndexList.tryFirst a.points
                    let last  = IndexList.tryLast a.points
                    let reverse (x : Segment) =
                        { startPoint = x.endPoint; endPoint = x.startPoint; points = x.points |> IndexList.toArray |> Array.rev |> IndexList.ofArray }
                    let pieces =
                        if Some seg.startPoint = first && Some seg.endPoint = last then
                            // first -> s -> last: the old last point reaches s backwards along fromS
                            Some (reverse fromS, toS)
                        elif Some seg.startPoint = last && Some seg.endPoint = first then
                            // last -> s -> first
                            Some (toS, fromS)
                        else None
                    pieces |> Option.map (fun (lastToS, closing) ->
                        a.points |> IndexList.add s,
                        a.segments |> IndexList.setAt segmentIndex lastToS |> IndexList.add closing)

            match edited with
            | Some (points, segments) ->
                { a with points = points; segments = segments; geometry = geometryAfterInsert a.geometry }
                |> withMeasurements up north planet
            | None -> a

    /// Whether the vertex-editing gestures apply to `a`: a polyline-like annotation by its
    /// control points, or a three-point ellipse by its axis ends (`EllipseEdit`).
    let isEditable (a : Annotation) =
        Geometry.isVertexEditable a.geometry
        || EllipseEdit.isEditable a.geometry a.projection a.ellipticResults

    /// The positions the handles of `a` are drawn and grabbed at, in handle-index order.
    let editHandles (a : Annotation) : V3d[] =
        if Geometry.isVertexEditable a.geometry then IndexList.toArray a.points
        else
            match a.ellipticResults with
            | Some r when EllipseEdit.isEditable a.geometry a.projection a.ellipticResults ->
                EllipseEdit.handlesOnOutline r (IndexList.toArray a.points)
            | _ -> [||]

    /// Drops axis-end handle `index` of a three-point ellipse at `drop` and rebuilds the
    /// ellipse on its stored construction plane, exactly as `getFinishedAnnotation` built it:
    /// the outline is re-sampled and draped with `samplePoint` (the Sky projection), the
    /// stored shape, dip and strike and the results are recomputed.
    ///
    /// `Error` with the reason when the edit is refused: a drop that would collapse an axis, a
    /// moved ellipse whose axis ends miss the surface or span no plane, an outline that cannot
    /// be draped - a half-built ellipse is worse than a refused edit. `Ok a` itself (the same
    /// object, so no undo entry) for a centre dropped where it already is.
    let moveEllipseHandle
        (up : V3d) (north : V3d) (planet : Planet)
        (samplePoint : V3d -> Option<V3d>)
        (index : int) (drop : V3d)
        (a : Annotation) : Result<Annotation, string> =

        match a.ellipticResults with
        | None -> Result.Error "the ellipse has no stored shape"
        | Some r ->
            let outline = IndexList.toArray a.points
            let moved = EllipseEdit.tryMoveHandle r outline index drop
            // A drop less than a hundredth of the minor semi-axis from where the handle is (both
            // projected onto the plane) is a drop in place: every edit re-fits the plane (below),
            // and a grab-and-release must not tilt the ellipse.
            let inPlace =
                match EllipseEdit.tryPlane r, EllipseEdit.handlesOnOutline r outline |> Array.tryItem index with
                | Some plane, Some handle ->
                    let toPlane (p : V3d) = p - plane.Normal * plane.Height p
                    (toPlane drop - toPlane handle).Length < 0.01 * r.semiMinorAxis.Length
                | _ -> false
            // Every edit fits the plane to the terrain under the ellipse's new points, as the tool
            // fits a drawn one through its clicks: the orientation always matches the points.
            let planeAndConstruction =
                match EllipseEdit.tryPlane r, moved with
                | _, None -> Result.Error "that would collapse an axis"
                | None, _ -> Result.Error "the ellipse has no stored shape"
                | Some _, Some construction ->
                    match construction |> Array.map samplePoint with
                    | [| Some p0; Some p1; Some p2 |] ->
                        let skyUp, _ = Calculations.localFrame planet up north ((construction.[0] + construction.[1]) * 0.5)
                        match EllipseEdit.tryRefit r skyUp construction [| p0; p1; p2 |] with
                        | Some fitted -> Result.Ok fitted
                        | None -> Result.Error "the terrain there gives no plane for it"
                    | _ -> Result.Error "its axis ends would miss the surface"
            if inPlace then Result.Ok a
            else
                match planeAndConstruction with
                | Result.Error why ->
                    Log.warn "[Drawing] ellipse handle %d: %s; edit discarded" index why
                    Result.Error why
                | Result.Ok (plane, construction) ->
                    match EllipticAnnotations.constructAndSampleFromPlane plane construction samplePoint with
                    | Some c when c.surfaceProjectedEllipsePoints.Length >= 3 ->
                        let a =
                            { a with
                                points          = IndexList.ofArray c.surfaceProjectedEllipsePoints
                                ellipticResults = Some (EllipticAnnotations.Measures.ofConstructed planet up north c)
                                // the construction points lie on the plane, so this is that plane again
                                dnsResults      = IndexList.ofArray construction |> DipAndStrike.calculateDipAndStrikeResults up north }
                        Result.Ok { a with results = Some (Calculations.calculateAnnotationResults a up north planet) }
                    | Some c ->
                        Log.warn "[Drawing] edited ellipse outline could not be projected onto the surface (%d sampled points); edit discarded" c.surfaceProjectedEllipsePoints.Length
                        Result.Error "its outline would miss the surface"
                    | None -> Result.Error "it could not be constructed"

    /// Lays the supporting profiles of an edited ellipse (#833) across it again, so its craters
    /// export still matches it. Its profiles are found by their link, and each keeps its key,
    /// group, colour, thickness and label: only the line, its measurements and the stored
    /// azimuth are replaced. The set keeps its directions: a compass set stays compass, an axis
    /// set follows the axes - whatever the Supporting Profiles panel is set to now.
    ///
    /// All or nothing, like generating them: `Error` (and nothing changed) when one cannot be
    /// rebuilt. `Ok` with the count regenerated, 0 for an ellipse without profiles.
    let regenerateEllipseProfiles
        (up : V3d) (north : V3d) (planet : Planet)
        (samplingDistance : float) (samplePoint : V3d -> Option<V3d>)
        (parent : Annotation) (groups : GroupsModel) : Result<GroupsModel * int, string> =

        let profiles =
            SupportingProfiles.profilesOf parent.key groups
            |> HashSet.toArray
            |> Array.choose (fun id ->
                match groups.flat |> HashMap.tryFind id with
                | Some (Leaf.Annotations a) -> a.profileOf |> Option.map (fun link -> id, a, link)
                | _ -> None)

        if profiles.Length = 0 then Result.Ok (groups, 0)
        else
            let axisLabels = SupportingProfiles.majorAxis |> Array.map fst
            let mode =
                if profiles |> Array.exists (fun (_, _, l) -> Array.contains l.direction axisLabels)
                then EllipseProfileMode.MajorAxis
                else EllipseProfileMode.Compass
            match SupportingProfiles.forEllipse planet up north mode parent with
            | Result.Error why -> Result.Error why
            | Result.Ok specs ->
                let rebuilt =
                    profiles |> Array.choose (fun (id, a, link) ->
                        specs
                        |> List.tryFind (fun spec -> spec.link.direction = link.direction)
                        |> Option.map (fun spec ->
                            let a =
                                { a with
                                    points     = IndexList.ofList [ spec.start; spec.stop ]
                                    segments   = IndexList.single (resampleSegment samplingDistance samplePoint spec.start spec.stop)
                                    modelTrafo = Trafo3d.Translation spec.start
                                    // the index it was generated with names it (p<label>_<index>)
                                    profileOf  = Some { spec.link with index = link.index } }
                            let a = { a with dnsResults = a.points |> DipAndStrike.calculateDipAndStrikeResults up north }
                            id, { a with results = Some (Calculations.calculateAnnotationResults a up north planet) }))
                // all or nothing: a profile whose direction is not in the new set (a link edited
                // by hand, a renamed label) must not stay behind while the ellipse moves
                if rebuilt.Length <> profiles.Length then
                    Result.Error (sprintf "%d of its %d profiles have a direction that cannot be rebuilt" (profiles.Length - rebuilt.Length) profiles.Length)
                else
                    let groups =
                        rebuilt |> Array.fold (fun g (id, a) -> g |> Groups.updateLeaf id (fun _ -> Leaf.Annotations a)) groups
                    Result.Ok (groups, rebuilt.Length)

    /// The surface sampler of the working annotation's last click, keyed by its annotation. A
    /// polygon is finished by Enter (`Finish`), which carries no sampler, yet its closing edge
    /// must be draped with the same projection, surface and frame as its other edges. Not model
    /// state: a function has no equality and is never persisted. Cleared when the annotation is
    /// finished or dropped, so it keeps nothing alive (the viewer's hit function holds the model
    /// it was built from) beyond the drawing.
    let mutable private workingSampler : Option<Guid * (V3d -> Option<V3d>)> = None

    /// Closes a polygon. Sky/Viewpoint: one more segment, sampled onto the surface like the
    /// others (with `samplePoint`; straight without one). It is stored first -> last, as it
    /// always was (#821): older releases and `segmentEndpoints` read it that way.
    let closePolyline (samplingDistance : float) (samplePoint : Option<V3d -> Option<V3d>>) (a:Annotation) =
        let firstP = a.points.[0]
        let lastP = a.points.[(a.points.Count-1)]
        match a.projection with
        | Projection.Viewpoint | Projection.Sky ->
            let newSegment =
                match samplePoint with
                | Some samplePoint -> resampleSegment samplingDistance samplePoint firstP lastP
                | None ->
                    let dir = lastP - firstP
                    let points = [
                            for s in 0 .. PRo3D.Config.sampleCount do
                                yield firstP + dir * (float s / float PRo3D.Config.sampleCount) // world space
                        ]
                    { startPoint = firstP; endPoint = lastP; points = IndexList.ofList points }
            { a with segments = IndexList.add newSegment a.segments }
        | _ ->
            { a with points = a.points |> IndexList.add firstP }
    
    let getFinishedAnnotation up north planet (referenceSystem : Option<SpiceReferenceSystem>) (sampleSurface : Option<V3d -> Option<V3d>>)  (view:CameraView) (model : DrawingModel) =
        match model.working with
        | Some w ->  
            let w = 
                match w.geometry with
                | Geometry.Polygon ->
                    let sampler =
                        match sampleSurface, workingSampler with
                        | Some s, _ -> Some s
                        | None, Some (key, s) when key = w.key -> Some s
                        | None, _ -> None
                    closePolyline model.samplingDistance sampler w
                | Geometry.TT -> 
                    { 
                        w with 
                            manualDipAngle   = { w.manualDipAngle   with value = 0.0 }
                            manualDipAzimuth = { w.manualDipAzimuth with value = 0.0 }
                    }
                | _ -> w 
        
            let dns = 
                match w.geometry with 
                | Geometry.TT -> 
                    DipAndStrike.calculateManualDipAndStrikeResults up north w
                | _ ->
                    w.points 
                    |> DipAndStrike.calculateDipAndStrikeResults (up) (north)                        

            let w = { w with dnsResults = dns }

            let wOpt =
                match w.geometry, sampleSurface with
                | Geometry.AxisEllipse, Some sampleSurface
                | Geometry.Axis4PEllipse, Some sampleSurface ->
                    let geo = false
                    if geo then
                        match EllipticAnnotations.constructAndSampleGeographical planet referenceSystem (IndexList.toArray w.points) sampleSurface with
                        | Some (ellipses, sampledPoints) ->
                            let points = IndexList.ofArray sampledPoints
                            let result =
                                ellipses |> List.tryHead |> Option.map (fun e ->
                                    {
                                        geographicalEllipse      = Some e
                                        geographicalEllipseAssym = None
                                        center                   = V3d.NaN
                                        semiMajorAxis            = V3d.NaN
                                        semiMinorAxis            = V3d.NaN
                                        majorAxisAzimuth         = Double.NaN
                                    })
                            Some { w with points = points; ellipticResults = result }
                        | _ ->
                            Some w
                    else
                        match dns with
                        | None -> Some w
                        | Some dns ->
                            match EllipticAnnotations.constructAndSampleFromPlane dns.plane (IndexList.toArray w.points) sampleSurface with
                            | Some r when r.surfaceProjectedEllipsePoints.Length >= 3 ->
                                let points = IndexList.ofArray r.surfaceProjectedEllipsePoints
                                // the plane ellipse itself, in metres, with its long-axis azimuth at
                                // the centre; the export and colour by category read it back
                                let result = EllipticAnnotations.Measures.ofConstructed planet up north r
                                Some { w with points = points; ellipticResults = Some result }
                            | Some r ->
                                // the ellipse outline could not be draped onto the surface (e.g. the
                                // reference system has no body, so the Sky projection has no valid
                                // scale). An annotation built from < 3 points is degenerate and would
                                // crash result calculation, so drop it with a warning.
                                Log.warn "[Drawing] ellipse outline could not be projected onto the surface (%d sampled points); annotation discarded" r.surfaceProjectedEllipsePoints.Length
                                None
                            | None ->
                                Some w

                | _ ->
                    Some w

            match wOpt with
            | None -> None
            | Some w ->
                let results = Calculations.calculateAnnotationResults w up north planet
                Some { w with results = Some results; view = view; }
        | None -> None

    /// Closes the working annotation and adds it to the active group; also returns the
    /// annotation it added, if any.
    let finishAndAppend up north planet (referenceSystem : Option<SpiceReferenceSystem>) (sampleSurface : Option<V3d -> Option<V3d>>) (view:CameraView) (model : DrawingModel) : DrawingModel * Option<Annotation> =

        let finished = getFinishedAnnotation up north planet referenceSystem sampleSurface view model
        // the sampler (it holds the viewer model) is not kept past the annotation it drew
        workingSampler <- None
        match finished with
        | Some a ->
            // a point drawn into the active geological map's group, with a legend unit
            // active, is that unit's label point (#843)
            let a =
                match a.geometry, GeologicalMapApp.activeUnitFor model.annotations.activeGroup.id model.geologicalMaps with
                | Geometry.Point, Some u -> { a with geoUnit = Some u.code }
                | _ -> a
            let groups = model.annotations |> GroupsApp.addLeafToActiveGroup (Leaf.Annotations a) true
            { model with working = None; annotations = groups }, Some a
        | None ->
            { model with working = None }, None

    //adds new point to working state, if certain conditions are met the annotation finishes itself
    //(then also returns the finished annotation)
    let addPoint up north planet (referenceSystem : Option<SpiceReferenceSystem>) (samplePoint : V3d -> Option<V3d>) (p : V3d) view model surfaceName bc bookmarkId =
      
        let working =
            match model.working with
            | Some w ->
                let annotation = { w with points = w.points |> IndexList.add p }
                Log.line "working contains %d points" annotation.points.Count

                // do not generate segments for ellipses as they are sampled when the ellipse is fully constructed (after having the ellipse we know its outline).
                let allowSegmentGeneration = w.geometry <> Geometry.Ellipse && w.geometry <> Geometry.AxisEllipse && w.geometry <> Geometry.Axis4PEllipse

                //sample the current drawing segment (projected, polyline or polygon) onto the surface
                match w.projection with
                | Projection.Viewpoint | Projection.Sky when allowSegmentGeneration ->
                    match IndexList.tryAt (IndexList.count w.points-1) w.points with
                    | None ->
                        annotation
                    | Some a ->
                        let newSegment = resampleSegment model.samplingDistance samplePoint a p
                        { annotation with segments = IndexList.add newSegment annotation.segments }
                | Projection.Linear ->
                    annotation
                | Projection.Sky when ((w.geometry = Geometry.AxisEllipse) || (w.geometry = Geometry.Axis4PEllipse)) ->
                    annotation
                | _ -> failwith "case does not exist"
            | None ->  //no working state, start new working annotation
                // use the active group's default color for newly created annotations
                let groupColor =
                    GroupsApp.getNode model.annotations.activeGroup.path model.annotations.rootGroup
                    |> fun node -> node.defaultColor
                {
                    //annotation states should be immutable after creation
                    //(Annotation.make model.projection model.geometry model.semantic surfaceName)
                    //    with points = IndexList.ofList [p]; modelTrafo = Trafo3d.Translation p
                    (Annotation.make model.projection None model.geometry referenceSystem groupColor model.thickness surfaceName)
                        with points = IndexList.ofList [p]
                             modelTrafo = Trafo3d.Translation p
                             // fillColor is left as make set it: the active group's default colour
                             showFill = model.fillNewAnnotations
                             fillAlpha = model.defaultFillAlpha
                }
      
        //let text = 
        //      match model.geometry with
        //          | Geometry.Point -> "x:" + p.X.ToString() + ", y:" + p.Y.ToString() + ", z:" + p.Z.ToString()
        //          | _ -> ""
        //let working' = { working with text = text }
        let model = { model with working = Some working }
        workingSampler <- Some (working.key, samplePoint)

        match (working.geometry, (working.points |> IndexList.count)) with
        | Geometry.Point, 1 -> 
            Log.line "Picked single point at: %A" (working.points |> IndexList.tryFirst).Value
            finishAndAppend up north planet referenceSystem (Some samplePoint) view model
        | Geometry.TT, 2 | Geometry.Line, 2 -> 
            finishAndAppend up north planet referenceSystem (Some samplePoint) view model
        | Geometry.Ellipse, 3 -> 
            finishAndAppend up north planet referenceSystem (Some samplePoint) view model
        | Geometry.AxisEllipse, 3 -> 
            finishAndAppend up north planet referenceSystem (Some samplePoint) view model
        | Geometry.Axis4PEllipse, 4 ->  
            finishAndAppend up north planet referenceSystem (Some samplePoint) view model
        | _ ->
            model, None


    let pickler = MBrace.FsPickler.Json.JsonSerializer(indent=true)

    let pushUndo (delta : AnnotationsDelta) (model : DrawingModel) =
        { model with undoStack = delta :: model.undoStack; redoStack = [] }

    // Apply a delta in reverse (Undo): restore the annotations to the state before the action.
    let applyUndoDelta (groups : GroupsModel) (delta : AnnotationsDelta) : GroupsModel =
        match delta with
        | LeafAdded (leaf, groupPath) ->
            GroupsApp.removeLeaf groups leaf.id groupPath true
        | LeafRemoved (leaf, groupPath) ->
            let flat' = groups.flat |> HashMap.add leaf.id leaf
            let func  = fun (x : Node) -> { x with leaves = x.leaves |> IndexList.prepend leaf.id }
            let root' = GroupsApp.updateNodeAt groupPath func groups.rootGroup
            { groups with flat = flat'; rootGroup = root' }
        | SnapshotDelta (before, _) ->
            before

    // Apply a delta in the forward direction (Redo): re-apply the action.
    let applyRedoDelta (groups : GroupsModel) (delta : AnnotationsDelta) : GroupsModel =
        match delta with
        | LeafAdded (leaf, groupPath) ->
            let flat' = groups.flat |> HashMap.add leaf.id leaf
            let func  = fun (x : Node) -> { x with leaves = x.leaves |> IndexList.prepend leaf.id }
            let root' = GroupsApp.updateNodeAt groupPath func groups.rootGroup
            { groups with flat = flat'; rootGroup = root' }
        | LeafRemoved (leaf, groupPath) ->
            GroupsApp.removeLeaf groups leaf.id groupPath true
        | SnapshotDelta (_, after) ->
            after

    type SmallConfig<'a> =
        {
            up     : Lens<'a,V3d>
            north  : Lens<'a,V3d>
            planet : Lens<'a,Planet>
        }

    type MSmallConfig<'ma> =
        {            
            getNearPlane        : 'ma -> aval<float>
            getHfov             : 'ma -> aval<float>            
            getArrowThickness   : 'ma -> aval<float>
            getArrowLength      : 'ma -> aval<float>
            getDnsPlaneSize     : 'ma -> aval<float>
            getOffset           : 'ma -> aval<float>
            getPickingTolerance : 'ma -> aval<float>
            getFillReach        : 'ma -> aval<FillReach>
        }
   
    let cylinders width positions = 
        positions 
        |> Array.pairwise 
        |> Array.map(fun (a,b) -> 
            Line3d(a,b)) 
            |> Array.map (fun x -> Cylinder3d(x, width))

    let intersectAnnotation (hit : SceneHit) id (flat : HashMap<Guid,Leaf>) =
        match (flat.TryFind id) with
        | Some (Leaf.Annotations ann) ->                            
            let mutable hit2 = RayHit3d.MaxRange
            let r = hit.globalRay.Ray.Ray
            
            ann.points 
            |> IndexList.toArray 
            |> cylinders 0.05
            |> Array.tryFind(fun x -> 
                r.HitsCylinder(x.P0, x.P1, x.Radius, &hit2))
            |> Option.map(fun x ->
                let hitPoint = hit2.Point
                let p = Plane3d(x.Axis.Direction, hitPoint)
                let mutable projPoint = V3d.NaN
                p.IntersectsLine(x.Axis.P0,x.Axis.P1, Double.Epsilon, &projPoint) |> ignore

                (ann, projPoint))
        | _ -> None

    let extractVisibleAnnotations (model : DrawingModel) : Annotation list =
        model.annotations.flat
        |> Leaf.toAnnotations
        |> HashMap.toList 
        |> List.map snd
        |> List.filter (fun (a : Annotation) -> a.visible)

    let isSelected (model : DrawingModel) =
        let multiSelected =
            model.annotations.selectedLeaves
            |> HashSet.map (fun s -> s.id)
        match model.annotations.singleSelectLeaf with
        | None -> fun (a : Annotation) -> multiSelected |> HashSet.contains a.key
        | Some s -> fun (a : Annotation) -> a.key = s || multiSelected |> HashSet.contains a.key

    // ---- selection hit tests (docs/AnnotationBoxSelection.md) ---------------------------------
    // All on the CPU in double: annotation points are planetary-scale world coordinates.

    /// clip-space w below which a point counts as behind the camera
    let private behindEps = 1e-9

    /// Ray casts the box selection spends at most on one annotation before deciding it is
    /// hidden, so a box over many fully occluded annotations stays bounded.
    let maxVisibilityRaysPerAnnotation = 32

    /// screen distance (pixels) between the samples taken along a segment inside the box
    let private samplePixelSpacing = 8.0

    /// The world points of the path an annotation is drawn along: draped segments where there
    /// are any, otherwise the points (point annotations, ellipses - whose points are the sampled
    /// outline - and annotations not draped yet).
    let private drawnPath (a : Annotation) : V3d[] =
        if a.segments.IsEmpty then a.points |> IndexList.toArray
        else
            a.segments
            |> IndexList.toArray
            |> Array.collect (fun s ->
                Array.concat [ [| s.startPoint |]; s.points |> IndexList.toArray; [| s.endPoint |] ])

    let private toNdc (c : V4d) = V2d(c.X / c.W, c.Y / c.W)

    /// A world segment clipped against w > 0, so geometry behind the camera cannot wrap onto
    /// the screen: its world end points and their clip-space images, or None if fully behind.
    let private clipToFront (p0 : V3d) (p1 : V3d) (c0 : V4d) (c1 : V4d) =
        if c0.W <= behindEps && c1.W <= behindEps then None
        elif c0.W > behindEps && c1.W > behindEps then Some (p0, p1, c0, c1)
        else
            // clip space is linear in world space, so the cut is the same parameter in both
            let t     = (behindEps - c0.W) / (c1.W - c0.W)
            let pCut  = p0 + (p1 - p0) * t
            let cCut  = c0 + (c1 - c0) * t
            if c0.W > behindEps then Some (p0, pCut, c0, cCut) else Some (pCut, p1, cCut, c1)

    /// Perspective-correct mapping: parameter t along the *projected* segment -> parameter s
    /// along the world (and clip) segment, for end points with clip w0 and w1.
    let private screenToSegmentParam (w0 : float) (w1 : float) (t : float) =
        let den = t * w0 + (1.0 - t) * w1
        if abs den < 1e-300 then t else t * w0 / den

    /// Liang-Barsky: the parameter interval of the 2D segment a-b inside `rect`, if any.
    let private clipToRect (rect : Box2d) (a : V2d) (b : V2d) : Option<float * float> =
        let d = b - a
        let rec clip t0 t1 (constraints : list<float * float>) =
            match constraints with
            | [] -> if t0 <= t1 then Some (t0, t1) else None
            | (p, q) :: rest ->
                if p = 0.0 then
                    if q < 0.0 then None else clip t0 t1 rest
                else
                    let r = q / p
                    if p < 0.0 then
                        if r > t1 then None else clip (max t0 r) t1 rest
                    else
                        if r < t0 then None else clip t0 (min t1 r) rest
        clip 0.0 1.0 [
            (-d.X, a.X - rect.Min.X)
            ( d.X, rect.Max.X - a.X)
            (-d.Y, a.Y - rect.Min.Y)
            ( d.Y, rect.Max.Y - a.Y)
        ]

    /// Whether the world point `p` is visible from the camera, i.e. not hidden by the surface -
    /// the CPU twin of the depth test that hides annotations on screen.
    ///
    /// `castRay` returns the distance to the first surface hit along a ray with normalized
    /// direction, or None. The ray starts where `p` unprojects onto the near plane, so this works
    /// for any projection. A hit before `p` occludes it only if the annotation's depth, offset
    /// exactly like depthOffsetFS does on the GPU (`depthOffsetClip` subtracted from clip z
    /// before the divide), is behind the surface's: an annotation lying on the terrain stays
    /// visible, as it does on screen.
    let pointVisible (viewProj : Trafo3d) (depthOffsetClip : float) (castRay : Ray3d -> Option<float>) (p : V3d) : bool =
        let c = viewProj.Forward * V4d(p, 1.0)
        if c.W <= behindEps then false
        else
            let ndc    = toNdc c
            let origin = viewProj.Backward.TransformPosProj(V3d(ndc.X, ndc.Y, -1.0))
            let toP    = p - origin
            let dist   = toP.Length
            if dist <= 0.0 then true
            else
                let dir = toP / dist
                match castRay (Ray3d(origin, dir)) with
                | None -> true
                | Some t when t >= dist -> true
                | Some t ->
                    let s = viewProj.Forward * V4d(origin + dir * t, 1.0)
                    let annotationDepth = (c.Z - depthOffsetClip) / c.W
                    let surfaceDepth    = s.Z / s.W
                    // no extra slack: depthOffsetClip already keeps an annotation on the terrain
                    // in front, and a fixed NDC slack grows with distance squared (metres at range)
                    annotationDepth <= surfaceDepth

    /// Box selection hit test: the visible annotations that a screen rectangle touches - a part
    /// of them inside it (a vertex, or a stretch of a segment crossing it) that `isVisible`
    /// accepts. `ndcRect` is in normalized device coordinates (-1..1, y up), `viewProj` the
    /// camera's view * projection, `viewportSize` the view in pixels (for the sample spacing).
    ///
    /// The first visible sample decides. At most maxVisibilityRaysPerAnnotation are tested,
    /// spread evenly over the samples in path order. `fun _ -> true` ignores occlusion.
    let annotationsTouchingRect
        (viewProj     : Trafo3d)
        (viewportSize : V2d)
        (ndcRect      : Box2d)
        (isVisible    : V3d -> bool)
        (annotations  : seq<Annotation>) : list<Guid> =

        let m = viewProj.Forward
        let toPixels (v : V2d) = V2d(v.X * viewportSize.X * 0.5, v.Y * viewportSize.Y * 0.5)

        let vertexInside (c : V4d) = c.W > behindEps && ndcRect.Contains (toNdc c)

        // world points of the stretch of a segment inside the rectangle, about samplePixelSpacing
        // apart, appended to `out`
        let segmentSamples (out : ResizeArray<V3d>) (p0 : V3d) (p1 : V3d) (c0 : V4d) (c1 : V4d) =
            match clipToFront p0 p1 c0 c1 with
            | None -> ()
            | Some (p0, p1, c0, c1) ->
                let a, b = toNdc c0, toNdc c1
                match clipToRect ndcRect a b with
                | None -> ()
                | Some (t0, t1) ->
                    let pixels = (toPixels ((b - a) * (t1 - t0))).Length
                    let n = int (ceil (pixels / samplePixelSpacing)) + 1 |> min maxVisibilityRaysPerAnnotation
                    for i in 0 .. n - 1 do
                        let t = if n = 1 then 0.5 * (t0 + t1) else t0 + (t1 - t0) * float i / float (n - 1)
                        let s = screenToSegmentParam c0.W c1.W t
                        out.Add(p0 + (p1 - p0) * s)

        // one buffer for all annotations, refilled per annotation
        let buffer = ResizeArray<V3d>()

        // the samples of an annotation inside the rectangle, in path order, into `buffer`
        let samples (a : Annotation) =
            buffer.Clear()
            let path    = drawnPath a
            let clipped = Array.zeroCreate<V4d> path.Length
            for i in 0 .. path.Length - 1 do clipped.[i] <- m * V4d(path.[i], 1.0)
            if path.Length = 1 then
                if vertexInside clipped.[0] then buffer.Add path.[0]
            elif path.Length > 1 then
                for i in 0 .. path.Length - 2 do
                    if vertexInside clipped.[i] then buffer.Add path.[i]
                    segmentSamples buffer path.[i] path.[i + 1] clipped.[i] clipped.[i + 1]
                if vertexInside clipped.[path.Length - 1] then buffer.Add path.[path.Length - 1]

        // every k-th sample, so the ray budget covers the whole part inside the box rather than
        // running out on its first, possibly hidden, stretch
        // - spread from the first to the last sample, so a visible end is never skipped
        let anyVisible () =
            let n = buffer.Count
            let budget = maxVisibilityRaysPerAnnotation
            let sampleAt j =
                if n <= budget then j
                else int (round (float j * float (n - 1) / float (budget - 1)))
            let count = min n budget
            let mutable j = 0
            let mutable found = false
            while not found && j < count do
                found <- isVisible buffer.[sampleAt j]
                j <- j + 1
            found

        let mutable result = []
        for a in annotations do
            if a.visible then
                samples a
                if anyVisible () then result <- a.key :: result
        List.rev result

    /// The point of an annotation drawn nearest to a screen position (`ndc`, normalized device
    /// coordinates): the part of it a click there lands on, so a click on the visible part of a
    /// partly hidden annotation can be told from a click on its hidden part. None if nothing of
    /// it is in front of the camera.
    let annotationPointUnderCursor (viewProj : Trafo3d) (viewportSize : V2d) (ndc : V2d) (a : Annotation) : Option<V3d> =
        let m        = viewProj.Forward
        let toPixels (v : V2d) = V2d(v.X * viewportSize.X * 0.5, v.Y * viewportSize.Y * 0.5)
        let cursor   = toPixels ndc
        let path     = drawnPath a
        let clipped  = path |> Array.map (fun p -> m * V4d(p, 1.0))

        // (pixel distance, world point) of the nearest point on each piece
        let candidates =
            if path.Length = 1 then
                if clipped.[0].W > behindEps then [| (toPixels (toNdc clipped.[0]) - cursor).Length, path.[0] |] else [||]
            else
                Array.init (max 0 (path.Length - 1)) id
                |> Array.choose (fun i ->
                    clipToFront path.[i] path.[i + 1] clipped.[i] clipped.[i + 1]
                    |> Option.map (fun (p0, p1, c0, c1) ->
                        let a, b = toPixels (toNdc c0), toPixels (toNdc c1)
                        let d    = b - a
                        let len2 = d.LengthSquared
                        let t    = if len2 <= 0.0 then 0.0 else clamp 0.0 1.0 (Vec.dot (cursor - a) d / len2)
                        let s    = screenToSegmentParam c0.W c1.W t
                        (a + d * t - cursor).Length, p0 + (p1 - p0) * s))

        if candidates.Length = 0 then None
        else candidates |> Array.minBy fst |> snd |> Some

    /// Pixels from a terrain sample within which a click on the line turns that sample into a
    /// control point instead of adding a new point (#639). VertexHandleShader draws the sample
    /// blue inside the same radius, so what lights up is what a click converts.
    let sampleSnapPixels = 8.0

    /// Pixels from the cursor within which the terrain samples of the edited annotation are shown
    /// at all - a finely sampled line would otherwise be buried under hundreds of dots.
    let sampleShowPixels = 80.0

    /// Pixels a terrain sample has to be from both its neighbours on the line to be shown and
    /// snapped to. Closer, the dots run together into the line - at the default 1 m sampling
    /// that is most views - and a click there adds a point instead.
    let sampleMinSpacingPixels = 2.0 * sampleSnapPixels

    /// Pixels from the drawn line within which a click adds a point. A filled polygon is picked
    /// by its fill too, with the same id; a click inside it is not a click on an edge.
    let segmentClickPixels = 12.0

    /// What a click on the line of an annotation being edited lands on (#639).
    [<RequireQualifiedAccess>]
    type SegmentClick =
        /// within sampleSnapPixels of terrain sample `sample` of segment `segment`
        | Sample  of segment : int * sample : int
        /// elsewhere on segment `segment`, at this world point on the drawn line
        | Segment of segment : int * position : V3d

    /// Where on a drawn line a click at `ndc` lands, as SegmentClick. `paths` are the segments as
    /// start, draped samples, end; without segments the pieces are the straight edges between
    /// `points` (edge i is "segment" i, so the insert index is i + 1 in both cases). Plain arrays,
    /// so the hover preview can feed it from the adaptive annotation.
    let segmentUnderCursorOn (viewProj : Trafo3d) (viewportSize : V2d) (ndc : V2d) (points : V3d[]) (paths : V3d[][]) : Option<SegmentClick> =
        let m        = viewProj.Forward
        let toPixels (v : V2d) = V2d(v.X * viewportSize.X * 0.5, v.Y * viewportSize.Y * 0.5)
        let cursor   = toPixels ndc

        let mutable bestSample  = None   // (pixel distance, segment, sample)
        let mutable bestSegment = None   // (pixel distance, segment, world point)

        let consider (segment : int) (p0 : V3d) (p1 : V3d) =
            match clipToFront p0 p1 (m * V4d(p0, 1.0)) (m * V4d(p1, 1.0)) with
            | Some (q0, q1, c0, c1) ->
                let a, b = toPixels (toNdc c0), toPixels (toNdc c1)
                let d    = b - a
                let len2 = d.LengthSquared
                let t    = if len2 <= 0.0 then 0.0 else clamp 0.0 1.0 (Vec.dot (cursor - a) d / len2)
                let dist = (a + d * t - cursor).Length
                match bestSegment with
                | Some (best, _, _) when best <= dist -> ()
                | _ ->
                    let s = screenToSegmentParam c0.W c1.W t
                    bestSegment <- Some (dist, segment, q0 + (q1 - q0) * s)
            | None -> ()

        if paths.Length = 0 then
            for i in 0 .. points.Length - 2 do
                consider i points.[i] points.[i + 1]
        else
            let mutable i = 0
            for path in paths do
                let sampleCount = path.Length - 2
                for k in 0 .. path.Length - 2 do
                    consider i path.[k] path.[k + 1]
                // path.[k + 1] is sample k; path.[k] and path.[k + 2] are its neighbours
                let screen = path |> Array.map (fun p -> let c = m * V4d(p, 1.0) in if c.W > behindEps then Some (toPixels (toNdc c)) else None)
                for k in 0 .. sampleCount - 1 do
                    match screen.[k], screen.[k + 1], screen.[k + 2] with
                    | Some prev, Some here, Some next
                        when (prev - here).Length >= sampleMinSpacingPixels && (next - here).Length >= sampleMinSpacingPixels ->
                        let dist = (here - cursor).Length
                        match bestSample with
                        | Some (best, _, _) when best <= dist -> ()
                        | _ -> bestSample <- Some (dist, i, k)
                    | _ -> ()
                i <- i + 1

        match bestSample, bestSegment with
        | Some (dist, segment, sample), _ when dist <= sampleSnapPixels -> Some (SegmentClick.Sample(segment, sample))
        | _, Some (dist, segment, position) when dist <= segmentClickPixels -> Some (SegmentClick.Segment(segment, position))
        | _ -> None

    /// segmentUnderCursorOn for an annotation: where on `a`'s drawn line a click at `ndc` lands.
    let segmentUnderCursor (viewProj : Trafo3d) (viewportSize : V2d) (ndc : V2d) (a : Annotation) : Option<SegmentClick> =
        let paths =
            a.segments
            |> IndexList.map (fun seg -> Array.concat [ [| seg.startPoint |]; IndexList.toArray seg.points; [| seg.endPoint |] ])
            |> IndexList.toArray
        segmentUnderCursorOn viewProj viewportSize ndc (IndexList.toArray a.points) paths

    /// Combine `ids` with the multi-selection (SelectionMode). Works by id: a leaf selected
    /// earlier from the viewport carries the root path, so it is dropped and re-added under its
    /// real group path rather than ending up in the set twice. Unknown ids are ignored.
    let selectAnnotations (mode : SelectionMode) (ids : list<Guid>) (groups : GroupsModel) : GroupsModel =
        let paths = GroupsApp.leafPaths groups.rootGroup
        let touched =
            ids
            |> List.choose (fun id ->
                paths |> HashMap.tryFind id |> Option.map (fun p -> id, { id = id; path = p; name = "" }))
            |> HashMap.ofList
        let isTouched (ts : TreeSelection) = HashMap.containsKey ts.id touched
        let touchedSet = touched |> HashMap.toValueList |> HashSet.ofList

        match mode with
        | SelectionMode.Replace ->
            { groups with selectedLeaves = touchedSet; singleSelectLeaf = None }
        | SelectionMode.Add ->
            let kept = groups.selectedLeaves |> HashSet.filter (isTouched >> not)
            { groups with selectedLeaves = HashSet.union kept touchedSet }
        | SelectionMode.Toggle ->
            // "selected" is the effective selection, multi plus the single (green) leaf - the set
            // isSelected and DeleteSelectedAnnotations use - so toggling the green leaf deselects it
            let wasSelected =
                let multi = groups.selectedLeaves |> HashSet.map (fun ts -> ts.id)
                match groups.singleSelectLeaf with
                | Some s -> multi |> HashSet.add s
                | None   -> multi
            let kept     = groups.selectedLeaves |> HashSet.filter (isTouched >> not)
            let switchOn = touchedSet |> HashSet.filter (fun ts -> not (HashSet.contains ts.id wasSelected))
            let single =
                match groups.singleSelectLeaf with
                | Some s when HashMap.containsKey s touched -> None
                | s -> s
            { groups with selectedLeaves = HashSet.union kept switchOn; singleSelectLeaf = single }

    /// Shift+click on an annotation in the viewport: toggle it in the *effective* selection -
    /// the multi-selection plus the single (green) leaf, as SelectionMode.Toggle sees it.
    ///
    /// The green leaf joins the multi-selection first, so a plain click followed by a
    /// Shift+click selects both. (GroupsApp.AddLeafToSelection made the new leaf green and left
    /// the old green one out of the multi-selection, so it looked deselected.) Matching is by id;
    /// entries carry the real group path, like the box selection's.
    let shiftPickAnnotation (id : Guid) (groups : GroupsModel) : GroupsModel =
        let paths = GroupsApp.leafPaths groups.rootGroup
        let entry (leaf : Guid) = paths |> HashMap.tryFind leaf |> Option.map (fun p -> { id = leaf; path = p; name = "" })
        let contains (leaf : Guid) (set : HashSet<TreeSelection>) = set |> HashSet.exists (fun ts -> ts.id = leaf)
        let effective =
            match groups.singleSelectLeaf with
            | Some single when not (contains single groups.selectedLeaves) ->
                match entry single with
                | Some e -> HashSet.add e groups.selectedLeaves
                | None   -> groups.selectedLeaves
            | _ -> groups.selectedLeaves
        if contains id effective then
            { groups with
                selectedLeaves   = effective |> HashSet.filter (fun ts -> ts.id <> id)
                singleSelectLeaf = groups.singleSelectLeaf |> Option.filter (fun s -> s <> id) }
        else
            match entry id with
            | Some e ->
                { groups with
                    selectedLeaves   = HashSet.add e effective
                    singleSelectLeaf = Some id
                    activeChild      = e
                    lastSelectedItem = SelectedItem.Child }
            | None -> groups

    /// Plain click (no Shift) on an annotation in the viewport. With a multi-selection it starts
    /// fresh: the multi-selection is cleared and only the clicked leaf is selected, as anywhere
    /// else (and Delete, which removes multi plus green, then removes only what is visible as
    /// selected). Without one it is the old single select, which toggles the green leaf.
    let plainPickAnnotation (id : Guid) (groups : GroupsModel) : GroupsModel =
        if groups.selectedLeaves.IsEmpty then
            GroupsApp.update groups (GroupsAppAction.SingleSelectLeaf(List.empty, id, String.Empty))
        else
            let paths = GroupsApp.leafPaths groups.rootGroup
            let path  = paths |> HashMap.tryFind id |> Option.defaultValue List.empty
            { groups with
                selectedLeaves   = HashSet.empty
                singleSelectLeaf = Some id
                activeChild      = { id = id; path = path; name = "" }
                lastSelectedItem = SelectedItem.Child }

    // specifies which drawing actions trigger re-export of geo-json files.
    // the idea behind this is to keep out high-frequency updates (mouse move)
    // but blacklist those
    let automaticallyReExportGeoJson (action : DrawingAction) =
        match action with
        | DrawingAction.Move p  -> false
        // picking a control point up and putting it back down again change no geometry; only the
        // drop (MoveVertex) does, and that one falls through to true below
        | GrabVertex _          -> false
        | ArmVertexGrab         -> false
        | CancelVertexEdit      -> false
        | ExportAsAnnotations _ -> false
        | LegacySaveVersioned   -> false
        | _ -> true

    /// Arms the automatic GeoJSON export: remembers the path and switches the
    /// feature on. Nothing is written here — the file is rewritten at the end of
    /// every `update` that changed something worth re-exporting.
    let armAutomaticGeoJsonExport (path : string) (model : DrawingModel) =
        if path.IsNullOrEmpty() then model
        else
            { model with
                automaticGeoJsonExport =
                    { model.automaticGeoJsonExport with lastGeoJsonPathXyz = Some path; enabled = true } }

    /// Disarms the automatic GeoJSON export. Clears the path as well as the flag
    /// so a later re-arm cannot silently resume writing to a forgotten file.
    let disarmAutomaticGeoJsonExport (model : DrawingModel) =
        { model with
            automaticGeoJsonExport =
                { model.automaticGeoJsonExport with enabled = false; lastGeoJsonPathXyz = None } }

    // exports geojson, optionally using XYZ format
    let exportGeoJsonStream
        (model       : DrawingModel) 
        (path        : string) =

        let annotations = extractVisibleAnnotations model

        GeoJSONExport.writeStreamGeoJSON_XYZ (isSelected model) path annotations

    /// Pushes the undo step for an annotation that drawing input just finished.
    let private recordFinished groupPath (model : DrawingModel, finished : Option<Annotation>) =
        match finished with
        | Some a -> model |> pushUndo (LeafAdded(Leaf.Annotations a, groupPath)), finished
        | None   -> model, None

    let finish (bigConfig  : 'a) (smallConfig : SmallConfig<'a> ) (model : DrawingModel) (view : CameraView) : DrawingModel * Option<Annotation> =
        let up     = smallConfig.up.Get(bigConfig)
        let north  = smallConfig.north.Get(bigConfig)
        let planet = smallConfig.planet.Get(bigConfig)
        finishAndAppend up north planet None None view model
        |> recordFinished model.annotations.activeGroup.path

    /// Whether the toolbar's *Lineament profiles* / *Crater profiles* wants profiles for an
    /// annotation drawing input just finished (#833).
    let autoProfileParent (s : SupportingProfileSettings) (finished : Option<Annotation>) : Option<Annotation> =
        match finished with
        | Some a when a.profileOf.IsNone
                      && ((a.geometry = Geometry.Polyline && s.autoLineament)
                          || (SupportingProfiles.isEllipse a.geometry && s.autoCrater)) -> Some a
        | _ -> None

    /// `update`, also returning the annotation the action finished, if any: a pick that completes
    /// a Line/Point/ellipse, or Finish. The toolbar's auto profiles hang off this (#833).
    let updateFinishing<'a>
        (bigConfig       : 'a) 
        (smallConfig     : SmallConfig<'a> ) 
        (referenceSystem : Option<SpiceReferenceSystem>)
        (webSocket   : BlockingCollection<string>) 
        (view        : CameraView) 
        (shiftFlag   : bool)
        (model       : DrawingModel) 
        (act         : DrawingAction) : DrawingModel * Option<Annotation> =

        let other () =
            // Whether the drawing/picking tool is "armed" is decided at the event source now
            // (ViewerApp.toolArmed + the active interaction gate the scene-event handlers and
            // allowAnnotationPicking), so the update no longer matches on draw/pick flags.
            match act with
            // legacy no-ops: arming is no longer a DrawingModel concern. StopDrawing still
            // clears the (currently unused) hover preview. Kept because the test harness and
            // older call sites still send them.
            | StartDrawing | StartPicking | StopPicking ->
                model
            | StopDrawing ->
                { model with hoverPosition = None }
            | DrawingAction.Move p ->
                { model with hoverPosition = Some (Trafo3d.Translation p) }
            | RemoveLastPoint ->
              //let annotation = { w with points = w.points |> IndexList.append p }
              // { annotation with segments = IndexList.append newSegment annotation.segments }
          
                match model.working with
                | Some w when w.points.Count > 0->
                  { model with working = Some { w with points = w.points |> IndexList.removeAt (w.points.Count - 1); 
                                                    segments = w.segments |> IndexList.removeAt (w.segments.Count - 1)}}
                | Some _ -> { model with working = None }
                | None -> model
            | Exit ->
                { model with hoverPosition = None }
            | SetSemantic mode ->
                let model =
                    match mode with
                    | Semantic.GrainSize -> { model with geometry = Geometry.Line }
                    | _ -> model

                {model with semantic = mode }
            | SetGeometry mode ->
                // keep the current projection if the new geometry supports it, otherwise
                // fall back to that geometry's first allowed projection.
                let allowed = Geometry.allowedProjections mode
                let projection =
                    if allowed |> List.contains model.projection then model.projection
                    else
                        match allowed with
                        | p :: _ -> p
                        | []     -> model.projection

                { model with geometry = mode; projection = projection; }
            | SetProjection mode ->
                // the dropdown greys out projections the current geometry cannot use;
                // ignore them here too in case the message arrives another way.
                if Geometry.allowedProjections model.geometry |> List.contains mode then
                    { model with projection = mode }
                else
                    model

            | ChangeThickness th ->
                { model with thickness = Numeric.update model.thickness th }
            | SetFillNewAnnotations b ->
                { model with fillNewAnnotations = b }
            | ChangeDefaultFillAlpha a ->
                { model with defaultFillAlpha = Numeric.update model.defaultFillAlpha a }
            | ChangeSamplingAmount k ->
                let samplingAmount = Numeric.update model.samplingAmount k
                { model with samplingAmount = samplingAmount ; samplingDistance = DrawingModel.calculateSamplingDistance samplingAmount model.samplingUnit }
            | SetSamplingUnit k ->
                { model with samplingUnit = k; samplingDistance = DrawingModel.calculateSamplingDistance model.samplingAmount k }
            | SetExportPath s ->
                { model with exportPath = Some s }        
            | Send ->                                                      
                model
            | ClearWorking ->
                workingSampler <- None
                { model with working = None }
            | DrawingAction.Clear ->
                let before = model.annotations
                let after  = GroupsModel.initial
                { model with annotations = after } |> pushUndo (SnapshotDelta(before, after))
            | DeleteSelectedAnnotations ->
                // same selection as isSelected: the multi-selection plus the single-selected leaf
                let before = model.annotations
                let ids =
                    let multi = before.selectedLeaves |> HashSet.map (fun ts -> ts.id)
                    match before.singleSelectLeaf with
                    | Some id -> multi |> HashSet.add id
                    | None    -> multi
                // only ids that still exist: a stale selection must not record an empty undo step
                let ids = ids |> HashSet.filter (fun id -> HashMap.containsKey id before.flat)
                if ids.IsEmpty then model
                else
                    // by id, not by path: viewport picks carry the root path whatever the leaf's group;
                    // one walk of the tree for the whole batch (a box selection can be thousands)
                    let after = GroupsApp.removeLeavesById ids before
                    let grab  = model.vertexGrab |> Option.filter (fun g -> not (HashSet.contains g.annotation ids))
                    // one snapshot for the whole batch, so a single undo restores all of them
                    { model with annotations = after; vertexGrab = grab }
                    |> pushUndo (SnapshotDelta(before, after))
            | SelectAnnotations (mode, ids) ->
                // like a pick, changing the selection abandons any control point being moved
                { model with annotations = selectAnnotations mode ids model.annotations; vertexGrab = None }
            | DrawingAction.Nop -> model
            | Undo ->
                match model.undoStack with
                | [] -> model
                | delta :: rest ->
                    let annotations = applyUndoDelta model.annotations delta
                    { model with annotations = annotations; undoStack = rest; redoStack = delta :: model.redoStack }
            | Redo ->
                match model.redoStack with
                | [] -> model
                | delta :: rest ->
                    let annotations = applyRedoDelta model.annotations delta
                    { model with annotations = annotations; undoStack = delta :: model.undoStack; redoStack = rest }
            | GroupsMessage msg ->
                let annotations = GroupsApp.update model.annotations msg
                let model' = { model with annotations = annotations }
                match msg with
                | GroupsAppAction.RemoveLeaf (id, path) ->
                    match model.annotations.flat.TryFind id with
                    | Some leaf -> model' |> pushUndo (LeafRemoved(leaf, path))
                    | None      -> model'
                | GroupsAppAction.RemoveGroup _ | GroupsAppAction.ClearGroup _ ->
                    model' |> pushUndo (SnapshotDelta(model.annotations, annotations))
                | _ -> model'
            | RecalculateMeasurements -> 
                let up    = smallConfig.up.Get(bigConfig)
                let north = smallConfig.north.Get(bigConfig)
                let planet = smallConfig.planet.Get(bigConfig)
                
                let selected = 
                    model.annotations.selectedLeaves
                    |> HashSet.map(fun selection -> selection.id)                    

                let selected = 
                    if selected.IsEmpty then
                        model.annotations.singleSelectLeaf
                        |> Option.map(fun leafGuid -> 
                            HashSet.empty |> HashSet.add leafGuid)
                        |> Option.defaultValue selected
                    else
                        selected

                let annotationsFlat = 
                    selected
                    |> HashSet.fold(fun annotations guid -> 
                        let a = 
                            model.annotations.flat.TryFind guid
                            |> Option.map (fun anno -> anno |> Leaf.toAnnotation)
                            
                        match a with 
                        | Some annotation -> 
                            let results = Calculations.calculateAnnotationResults annotation up north planet
                            let annotation = { annotation with results = Some(results) }
                            annotations |> HashMap.add guid (Leaf.Annotations annotation)
                        | None -> annotations
                        ) model.annotations.flat
                
                { model with annotations = { model.annotations with flat = annotationsFlat }}
            | AddCutStrokePoint p ->
                match GroupsModel.tryGetSelectedAnnotation model.annotations with
                | None ->
                    Log.warn "[Drawing] select the annotation to cut before drawing the stroke"
                    model
                | Some target ->
                    let points =
                        match model.cutStroke with
                        | Some s -> s.points |> IndexList.add p
                        | None   -> IndexList.single p
                    // dry-run feedback: the ends-outside precondition is invisible on terrain,
                    // so the stroke itself answers "would this cut" by colour
                    let wouldCut =
                        points.Count >= 2 &&
                        (match PRo3D.Base.Geometry.AnnotationRegionOps.cut (fun _ -> None) target (points |> IndexList.toArray) with
                         | Result.Ok _ -> true
                         | Result.Error _ -> false)
                    let color = if wouldCut then C4b(60uy, 200uy, 90uy) else C4b(230uy, 70uy, 60uy)
                    let stroke =
                        { Annotation.make Projection.Linear None Geometry.Line None { c = color } model.thickness "" with
                            points = points }
                    { model with cutStroke = Some stroke }

            | RemoveLastCutPoint ->
                match model.cutStroke with
                | Some s when s.points.Count > 1 ->
                    { model with cutStroke = Some { s with points = s.points |> IndexList.removeAt (s.points.Count - 1) } }
                | Some _ -> { model with cutStroke = None }
                | None -> model

            | ClearCutStroke ->
                { model with cutStroke = None }

            | ApplyCutStroke projectToSurface ->
                match model.cutStroke, GroupsModel.tryGetSelectedAnnotation model.annotations with
                | Some stroke, Some target when stroke.points.Count >= 2 ->
                    let projectToSurface = projectToSurface |> Option.defaultValue (fun _ -> None)
                    match PRo3D.Base.Geometry.AnnotationRegionOps.cut projectToSurface target (stroke.points |> IndexList.toArray) with
                    | Result.Ok rings ->
                        let up     = smallConfig.up.Get(bigConfig)
                        let north  = smallConfig.north.Get(bigConfig)
                        let planet = smallConfig.planet.Get(bigConfig)

                        let before  = model.annotations
                        let removed = GroupsApp.removeLeafById target.key model.annotations

                        // metadata copied to every piece (the decided design); rings stored
                        // closed like drawn polygons, results recomputed
                        let makePiece (ring : V3d[]) =
                            let closed =
                                if ring.Length > 2 then Array.append ring [| ring.[0] |] else ring
                            let a =
                                { target with
                                    key             = Guid.NewGuid()
                                    geometry        = Geometry.Polygon
                                    points          = IndexList.ofArray closed
                                    segments        = IndexList.empty
                                    dnsResults      = None
                                    ellipticResults = None }
                            { a with results = Some (Calculations.calculateAnnotationResults a up north planet) }

                        let after =
                            rings
                            |> List.fold (fun g ring ->
                                GroupsApp.addLeafToActiveGroup (Leaf.Annotations (makePiece ring)) false g) removed

                        { model with annotations = after; cutStroke = None }
                        |> pushUndo (SnapshotDelta(before, after))
                    | Result.Error refusal ->
                        // the stroke stays on screen so it can be corrected
                        Log.warn "[Drawing] cut refused: %A" refusal
                        model
                | _ ->
                    Log.warn "[Drawing] cutting needs a selected annotation and a stroke of at least two points"
                    model

            | SetProfileSpacing a ->
                let s = model.supportingProfiles
                { model with supportingProfiles = { s with spacing = Numeric.update s.spacing a } }
            | SetLineamentMode mode ->
                { model with supportingProfiles = { model.supportingProfiles with lineamentMode = mode } }
            | SetProfileCount a ->
                let s = model.supportingProfiles
                // a count is whole; the input's step is 1 but typing 2.5 must not reach the generator
                let count = Numeric.update s.count a
                { model with supportingProfiles = { s with count = { count with value = round count.value } } }
            | SetProfileAtStart on ->
                { model with supportingProfiles = { model.supportingProfiles with atStart = on } }
            | SetProfileAtEnd on ->
                { model with supportingProfiles = { model.supportingProfiles with atEnd = on } }
            | SetProfileLength a ->
                let s = model.supportingProfiles
                { model with supportingProfiles = { s with length = Numeric.update s.length a } }
            | SetProfileEllipseMode mode ->
                { model with supportingProfiles = { model.supportingProfiles with ellipseMode = mode } }
            | SetAutoLineamentProfiles on ->
                { model with supportingProfiles = { model.supportingProfiles with autoLineament = on } }
            | SetAutoCraterProfiles on ->
                { model with supportingProfiles = { model.supportingProfiles with autoCrater = on } }
            | SetProfileGroupWithParent on ->
                { model with supportingProfiles = { model.supportingProfiles with groupWithParent = on } }

            | GenerateSupportingProfiles projectToSurface ->
                let project = projectToSurface |> Option.defaultValue (fun _ -> None)
                let up     = smallConfig.up.Get(bigConfig)
                let north  = smallConfig.north.Get(bigConfig)
                let planet = smallConfig.planet.Get(bigConfig)
                let settings = model.supportingProfiles
                let report (message : string) =
                    { model with supportingProfiles = { settings with message = Some message } }

                let parent =
                    model.annotations.singleSelectLeaf
                    |> Option.bind (fun id -> model.annotations.flat |> HashMap.tryFind id)
                    |> Option.bind (function Leaf.Annotations a -> Some a | _ -> None)

                let specs =
                    match parent with
                    | Some a when SupportingProfiles.isPolyline a.geometry ->
                        let placement =
                            match settings.lineamentMode with
                            | LineamentProfileMode.ByCount -> SupportingProfiles.Count (int settings.count.value)
                            | _                            -> SupportingProfiles.Spacing settings.spacing.value
                        SupportingProfiles.forPolyline planet up north project
                            placement settings.atStart settings.atEnd settings.length.value a
                    | Some a when SupportingProfiles.isEllipse a.geometry ->
                        SupportingProfiles.forEllipse planet up north settings.ellipseMode a
                    | Some _ -> Result.Error "profiles are generated from a polyline, a line or an ellipse"
                    | None   -> Result.Error "select a polyline or an ellipse first"

                match parent, specs with
                | Some parent, Result.Ok specs ->
                    let groupColor =
                        GroupsApp.getNode model.annotations.activeGroup.path model.annotations.rootGroup
                        |> fun node -> node.defaultColor
                    // an ordinary Sky line, as if drawn by hand between the two ends
                    let makeProfile (spec : SupportingProfiles.ProfileSpec) =
                        let a =
                            { (Annotation.make Projection.Sky None Geometry.Line parent.referenceSystem
                                               groupColor model.thickness parent.surfaceName) with
                                points     = IndexList.ofList [ spec.start; spec.stop ]
                                segments   = IndexList.single (resampleSegment model.samplingDistance project spec.start spec.stop)
                                modelTrafo = Trafo3d.Translation spec.start
                                text       = SupportingProfiles.name parent spec.link.index
                                // dozens of labels along a lineament or across a crater are
                                // clutter; the name is still there to switch on per profile
                                showText   = false
                                view       = view
                                profileOf  = Some spec.link }
                        let a = { a with dnsResults = a.points |> DipAndStrike.calculateDipAndStrikeResults up north }
                        { a with results = Some (Calculations.calculateAnnotationResults a up north planet) }

                    // Generating again replaces the parent's earlier profiles: two sets with the
                    // same names, indices and directions would be indistinguishable in the
                    // export. Removed and added in the same undo step.
                    let earlier = SupportingProfiles.profilesOf parent.key model.annotations
                    let before = model.annotations
                    let parentName =
                        if String.IsNullOrWhiteSpace parent.text then
                            sprintf "%A %s" parent.geometry (parent.key.ToString().Substring(0, 8))
                        else parent.text
                    let cleared = GroupsApp.removeLeavesById earlier before
                    let profiles = specs |> List.map (fun spec -> Leaf.Annotations (makeProfile spec))

                    // With *Group* on, the parent and its profiles share a group of their own, so
                    // many lineaments or craters stay readable in the list. A group that holds
                    // nothing but the parent (once its earlier profiles are gone) is the one an
                    // earlier generation made: reused, so generating again never nests deeper.
                    let grouped =
                        if not settings.groupWithParent then None
                        else
                            match GroupsApp.leafPaths cleared.rootGroup |> HashMap.tryFind parent.key with
                            | None -> None
                            | Some path ->
                                let own =
                                    match GroupsApp.tryGetNode path cleared.rootGroup with
                                    | Some n -> not path.IsEmpty && n.leaves.Count = 1 && n.subNodes.IsEmpty
                                    | None   -> false
                                if own then Some (cleared, path)
                                else GroupsApp.groupLeafWith parent.key parentName groupColor cleared

                    let after, groupedIn =
                        match grouped with
                        | Some (g, path) ->
                            let name =
                                GroupsApp.tryGetNode path g.rootGroup
                                |> Option.map (fun n -> n.name) |> Option.defaultValue parentName
                            // after the parent, in generation order (addLeaves would put them first)
                            let ids = profiles |> List.map (fun leaf -> leaf.id) |> IndexList.ofList
                            let root =
                                g.rootGroup |> GroupsApp.updateNodeAt path (fun n -> { n with leaves = IndexList.append n.leaves ids })
                            let flat = profiles |> List.fold (fun f leaf -> HashMap.add leaf.id leaf f) g.flat
                            { g with rootGroup = root; flat = flat }, Some name
                        | None ->
                            profiles |> List.fold (fun g leaf -> GroupsApp.addLeafToActiveGroup leaf false g) cleared,
                            None
                    // adding a leaf unselected clears the single selection; the parent stays
                    // selected, so the panel keeps showing it and can generate again
                    let after = { after with singleSelectLeaf = Some parent.key }
                    // names the parent, so a message left standing after the selection moved on
                    // is not read as being about the newly selected annotation
                    let message =
                        sprintf "%d profiles generated from %s%s%s" specs.Length parentName
                            (if earlier.IsEmpty then "" else sprintf ", replacing the %d from before" earlier.Count)
                            (match groupedIn with Some name -> sprintf ", grouped in %s" name | None -> "")
                    Log.line "[Drawing] %s" message
                    { model with
                        annotations = after
                        supportingProfiles = { settings with message = Some message } }
                    |> pushUndo (SnapshotDelta(before, after))
                | _, Result.Error why ->
                    Log.warn "[Drawing] no profiles generated: %s" why
                    report (sprintf "No profiles generated: %s." why)
                | None, Result.Ok _ ->
                    report "No profiles generated: select a polyline or an ellipse first."

            | UnionSelectedAnnotations projectToSurface ->
                let projectToSurface = projectToSurface |> Option.defaultValue (fun _ -> None)

                // the selection is an unordered set; the depth-first tree walk makes the operand
                // order - and with it the "first wins" metadata policy - deterministic
                let selectedIds =
                    model.annotations.selectedLeaves |> HashSet.map (fun ts -> ts.id)
                let operands =
                    GroupsApp.collectLeaves model.annotations.rootGroup
                    |> IndexList.toList
                    |> List.filter (fun id -> selectedIds |> HashSet.contains id)
                    |> List.choose (fun id ->
                        model.annotations.flat
                        |> HashMap.tryFind id
                        |> Option.bind (fun leaf ->
                            match leaf with
                            | Leaf.Annotations a -> Some a
                            | _ -> None))

                match operands with
                | first :: _ :: _ ->
                    match PRo3D.Base.Geometry.AnnotationRegionOps.union projectToSurface operands with
                    | Result.Ok rings ->
                        let up     = smallConfig.up.Get(bigConfig)
                        let north  = smallConfig.north.Get(bigConfig)
                        let planet = smallConfig.planet.Get(bigConfig)

                        let consumed = operands |> List.map (fun a -> a.key) |> HashSet.ofList
                        let before   = model.annotations

                        let removed =
                            model.annotations.selectedLeaves
                            |> HashSet.toList
                            |> List.filter (fun ts -> consumed |> HashSet.contains ts.id)
                            |> List.fold (fun g ts -> GroupsApp.removeLeaf g ts.id ts.path true) model.annotations

                        // metadata from the first operand in tree order (the decided policy);
                        // geometry becomes Polygon - a union of ellipses is no longer analytic -
                        // and every derived result is recomputed rather than copied
                        let makeAnnotation (ring : V3d[]) =
                            // drawn polygons store their ring *closed* (closePolyline appends the
                            // first point, Drawing-App.fs:68) and a segment-less annotation
                            // renders as an open polyline between consecutive points - an open
                            // ring would lose its closing edge on screen
                            let closed =
                                if ring.Length > 2 then Array.append ring [| ring.[0] |] else ring
                            let a =
                                { first with
                                    key             = Guid.NewGuid()
                                    geometry        = Geometry.Polygon
                                    points          = IndexList.ofArray closed
                                    segments        = IndexList.empty
                                    dnsResults      = None
                                    ellipticResults = None }
                            { a with results = Some (Calculations.calculateAnnotationResults a up north planet) }

                        let after =
                            rings
                            |> List.fold (fun g ring ->
                                GroupsApp.addLeafToActiveGroup (Leaf.Annotations (makeAnnotation ring)) false g) removed

                        { model with annotations = after }
                        |> pushUndo (SnapshotDelta(before, after))
                    | Result.Error refusal ->
                        Log.warn "[Drawing] union refused: %A" refusal
                        model
                | _ ->
                    Log.warn "[Drawing] union needs at least two selected annotations"
                    model

            | DnsColorLegendMessage msg ->
                { model with dnsColorLegend = FalseColorLegendApp.update model.dnsColorLegend msg }
            | ColorByCategoryMessage msg ->
                // the annotations are needed because FitRangeToData - and SetAttribute,
                // which auto-fits - scan them for the attribute's min/max
                let annotations =
                    model.annotations.flat |> Leaf.toAnnotations |> HashMap.toList |> List.map snd
                { model with
                    colorByCategory = ColorByCategory.update annotations model.colorByCategory msg }
            // experimental and closed: a stale panel changes nothing (the one gate)
            | GeologicalMapMessage msg
                when not model.geologicalMaps.enabled && (match msg with GeologicalMapAction.SetEnabled _ -> false | _ -> true) ->
                model
            | GeologicalMapMessage msg ->
                let maps = GeologicalMapApp.update model.geologicalMaps msg
                match msg with
                | GeologicalMapAction.AssignToSelected ->
                    // the active unit of the active map, onto the selected points of that map's group
                    match GeologicalMapApp.activeMapUnit model.geologicalMaps with
                    | Some (map, u) ->
                        let before = model.annotations
                        let inMap = GeologicalMapApp.leafIdsOf before.rootGroup map.sourceGroup |> HashSet.ofArray
                        let selected =
                            let ids = model.annotations.selectedLeaves |> HashSet.map (fun s -> s.id)
                            let ids =
                                match model.annotations.singleSelectLeaf with
                                | Some id -> HashSet.add id ids
                                | None -> ids
                            ids |> HashSet.filter (fun id -> HashSet.contains id inMap)
                        // label points only: a unit on a contact would mean nothing
                        let flat =
                            selected |> HashSet.fold (fun flat id ->
                                match HashMap.tryFind id flat with
                                | Some (Leaf.Annotations a) when a.geometry = Geometry.Point ->
                                    HashMap.add id (Leaf.Annotations (GeologicalMapApp.withUnit u.code a)) flat
                                | _ -> flat) before.flat
                        if flat = before.flat then
                            Log.warn "[GeologicalMap] assign: no point annotation of the active map's group selected"
                            { model with geologicalMaps = maps }
                        else
                            let after = { before with flat = flat }
                            { model with annotations = after; geologicalMaps = maps }
                            |> pushUndo (SnapshotDelta(before, after))
                    | None ->
                        Log.warn "[GeologicalMap] assign: no active unit in the active map"
                        { model with geologicalMaps = maps }
                | GeologicalMapAction.SetUnitCode (mapKey, unitId, code) ->
                    let code = code.Trim()
                    match GeologicalMapApp.tryFindUnit model.geologicalMaps unitId with
                    | Some (map, u) when map.key = mapKey && code <> "" && code <> u.code
                                         && not (GeologicalMapApp.codeInUse map code) ->
                        // the map's label points follow the rename, so their units stay put. Not an
                        // undo step: the legend is not on the undo stack, and undoing only the label
                        // points would leave them with a code the legend no longer has
                        let before = model.annotations
                        let leaves = GeologicalMapApp.leafIdsOf before.rootGroup map.sourceGroup
                        let flat =
                            leaves |> Array.fold (fun flat id ->
                                match HashMap.tryFind id flat with
                                | Some (Leaf.Annotations a) when a.geoUnit = Some u.code ->
                                    let text = if a.text = u.code then code else a.text
                                    HashMap.add id (Leaf.Annotations { a with geoUnit = Some code; text = text }) flat
                                | _ -> flat) before.flat
                        { model with annotations = { before with flat = flat }; geologicalMaps = maps }
                    | Some (map, _) when GeologicalMapApp.codeInUse map code ->
                        Log.warn "[GeologicalMap] code '%s' is already used by another unit of '%s'" code map.name
                        model
                    | _ -> { model with geologicalMaps = maps }
                | GeologicalMapAction.AssignAt (mapKey, labels, position) ->
                    let unit =
                        model.geologicalMaps.activeUnit
                        |> Option.bind (GeologicalMapApp.tryFindUnit model.geologicalMaps)
                        |> Option.filter (fun (map, _) -> map.key = mapKey)
                    match unit with
                    | Some (map, u) ->
                        let before = model.annotations
                        let after =
                            match labels with
                            | [] ->
                                // a unit without a label point gets one where it was clicked
                                match GeologicalMapApp.tryGroupPath before.rootGroup map.sourceGroup with
                                | Some (path, _) ->
                                    let point = GeologicalMapApp.labelPoint u.code position
                                    GroupsApp.addLeaves path (IndexList.single (Leaf.Annotations point)) before
                                | None ->
                                    Log.warn "[GeologicalMap] the map's group is gone"
                                    before
                            | ls ->
                                let flat =
                                    ls |> List.fold (fun flat id ->
                                        match HashMap.tryFind id flat with
                                        | Some (Leaf.Annotations a) when a.geoUnit <> Some u.code ->
                                            HashMap.add id (Leaf.Annotations (GeologicalMapApp.withUnit u.code a)) flat
                                        | _ -> flat) before.flat
                                { before with flat = flat }
                        // painting over a unit that already has it changes nothing
                        if obj.ReferenceEquals(after.flat, before.flat) then
                            { model with geologicalMaps = maps }
                        else
                            { model with annotations = after; geologicalMaps = maps }
                            |> pushUndo (SnapshotDelta(before, after))
                    | None ->
                        Log.warn "[GeologicalMap] assign: no active unit in this map"
                        { model with geologicalMaps = maps }
                | GeologicalMapAction.SetActive _
                | GeologicalMapAction.NewMap _ ->
                    // the active map's group becomes the active annotation group, so what is
                    // drawn next - contacts, label points - lands in the map
                    let groupKey = GeologicalMapsModel.tryActive maps |> Option.map (fun m -> m.sourceGroup)
                    let annotations =
                        match groupKey |> Option.bind (GeologicalMapApp.tryGroupPath model.annotations.rootGroup) with
                        | Some (path, node) ->
                            GroupsApp.update model.annotations (GroupsAppAction.SetActiveGroup(node.key, path, node.name))
                        | None -> model.annotations
                    { model with geologicalMaps = maps; annotations = annotations }
                | _ ->
                    { model with geologicalMaps = maps }
            | FlyToAnnotation msg ->               
                model        

            // method via bvh. Reaches here only when the annotation pick target actually
            // fired, which `allowAnnotationPicking` already gates on (interaction + toolArmed).
            | PickAnnotation (_, id) | PickDirectly id ->
                match (model.annotations.flat.TryFind id) with
                | Some (Leaf.Annotations ann) ->       
                            
                    //Log.error "[DrawingApp] shiftflag is %A" shiftFlag
                    // { model with annotations = Groups.addSingleSelectedLeaf model.annotations list.Empty ann.key "" }              
                    let annotations =
                        if shiftFlag then
                            Log.line "[DrawingApp] multi select"
                            shiftPickAnnotation ann.key model.annotations
                        else
                            Log.line "[DrawingApp] single select"
                            let selected = plainPickAnnotation ann.key model.annotations
                            // open its folder, so the list can scroll to it (#900); not when
                            // the pick toggled it off, or folders the user closed would reopen
                            if selected.singleSelectLeaf = Some ann.key then GroupsApp.expandToLeaf ann.key selected
                            else selected
                    
                    // selecting a different annotation abandons any control point being moved
                    { model with annotations = annotations; vertexGrab = None }

                | _ -> model

            // ---- vertex editing (Interactions.EditAnnotation) ----------------------------------
            // Gated at the source like annotation selection: the readback only emits GrabVertex
            // while `allowAnnotationPicking` (interaction + toolArmed) and `allowVertexEditing`.

            | GrabVertex (id, pointIndex) ->
                match model.annotations.flat.TryFind id with
                | Some (Leaf.Annotations ann) when isEditable ann ->
                    match editHandles ann |> Array.tryItem pointIndex with
                    | Some original ->
                        { model with
                            vertexGrab =
                                Some { annotation = id; pointIndex = pointIndex
                                       original = original; movedSinceGrab = false; inserting = false } }
                    | None -> model
                | _ -> model

            | ArmVertexGrab ->
                // the preview cursor produced a hit after the grab, so the next click is a drop
                match model.vertexGrab with
                | Some g when not g.movedSinceGrab ->
                    { model with vertexGrab = Some { g with movedSinceGrab = true } }
                | _ -> model

            | CancelVertexEdit ->
                // the annotation was never touched while the grab was live, so forgetting the grab
                // is the whole of the undo
                { model with vertexGrab = None }

            | MoveVertex (id, pointIndex, position, samplePoint) ->
                match model.annotations.flat.TryFind id with
                | Some (Leaf.Annotations ann) when isEditable ann ->
                    let up     = smallConfig.up.Get(bigConfig)
                    let north  = smallConfig.north.Get(bigConfig)
                    let planet = smallConfig.planet.Get(bigConfig)

                    let edited =
                        if Geometry.isVertexEditable ann.geometry then
                            Result.Ok (moveVertex up north planet model.samplingDistance samplePoint pointIndex position ann)
                        else
                            moveEllipseHandle up north planet samplePoint pointIndex position ann

                    let label =
                        if String.IsNullOrWhiteSpace ann.text then sprintf "%A %s" ann.geometry (ann.key.ToString().Substring(0, 8))
                        else ann.text
                    // An ellipse edit says what became of it in the panel's message, which the viewer
                    // shows as a notice: refused and why, or how many profiles followed.
                    let say (message : string) (m : DrawingModel) =
                        { m with supportingProfiles = { m.supportingProfiles with message = Some message } }

                    match edited with
                    | Result.Error why ->
                        { model with vertexGrab = None }
                        |> say (sprintf "Edit of %s refused: %s." label why)
                    // the annotation itself back: nothing changed, no undo entry
                    | Result.Ok edited when LanguagePrimitives.PhysicalEquality edited ann ->
                        { model with vertexGrab = None }
                    | Result.Ok edited ->
                        let before = model.annotations
                        let after = before |> Groups.updateLeaf id (fun _ -> Leaf.Annotations edited)

                        // an ellipse takes its supporting profiles along; one that cannot follow
                        // refuses the whole edit, as one that cannot be built refuses a generation
                        let after =
                            if Geometry.isVertexEditable ann.geometry then Result.Ok (after, 0)
                            else regenerateEllipseProfiles up north planet model.samplingDistance samplePoint edited after

                        match after with
                        | Result.Error why ->
                            Log.warn "[Drawing] ellipse edit refused, its supporting profiles cannot follow: %s" why
                            { model with vertexGrab = None }
                            |> say (sprintf "Edit of %s refused: its supporting profiles cannot follow (%s)." label why)
                        | Result.Ok (after, regenerated) ->
                            // one atomic update, and therefore one undo entry, per drop - the
                            // profiles included
                            let model =
                                { model with annotations = after; vertexGrab = None }
                                |> pushUndo (SnapshotDelta(before, after))
                            if Geometry.isVertexEditable ann.geometry then model
                            else
                                // every ellipse edit re-fits its plane: say so, with the dip it
                                // had and has, so a changed orientation is never a surprise
                                let dip (x : Annotation) =
                                    x.dnsResults |> Option.map (fun d -> sprintf "%.1f° towards %.0f°" d.dipAngle d.dipAzimuth)
                                let refitted =
                                    match dip ann, dip edited with
                                    | Some was, Some now -> sprintf "%s re-fitted to the terrain: dip %s (was %s)" label now was
                                    | _ -> sprintf "%s re-fitted to the terrain" label
                                let profiles =
                                    if regenerated = 0 then ""
                                    else sprintf "; %d profiles regenerated" regenerated
                                Log.line "[Drawing] %s%s" refitted profiles
                                model |> say (sprintf "%s%s." refitted profiles)
                | _ ->
                    { model with vertexGrab = None }

            | ClickSegment (id, viewProj, viewport, ndc) ->
                match model.annotations.flat.TryFind id, model.vertexGrab with
                | Some (Leaf.Annotations ann), None when Geometry.canInsertVertex ann.geometry ->
                    match segmentUnderCursor viewProj viewport ndc ann with
                    | Some (SegmentClick.Sample (segment, sample)) ->
                        let up     = smallConfig.up.Get(bigConfig)
                        let north  = smallConfig.north.Get(bigConfig)
                        let planet = smallConfig.planet.Get(bigConfig)
                        let edited = promoteSample up north planet segment sample ann
                        if LanguagePrimitives.PhysicalEquality edited ann then model
                        else
                            let before = model.annotations
                            let after = before |> Groups.updateLeaf id (fun _ -> Leaf.Annotations edited)
                            { model with annotations = after } |> pushUndo (SnapshotDelta(before, after))
                    | Some (SegmentClick.Segment (segment, position)) ->
                        // nothing is written yet: the point exists only in the grab until it is
                        // dropped (InsertVertex), so ESC costs nothing, as for a move
                        { model with
                            vertexGrab =
                                Some { annotation = id; pointIndex = segment + 1; original = position
                                       movedSinceGrab = false; inserting = true } }
                    | None -> model
                | _ -> model

            | InsertVertex (id, pointIndex, position, samplePoint) ->
                match model.annotations.flat.TryFind id with
                | Some (Leaf.Annotations ann) ->
                    let up     = smallConfig.up.Get(bigConfig)
                    let north  = smallConfig.north.Get(bigConfig)
                    let planet = smallConfig.planet.Get(bigConfig)
                    let edited = insertVertex up north planet model.samplingDistance samplePoint pointIndex position ann
                    if LanguagePrimitives.PhysicalEquality edited ann then
                        { model with vertexGrab = None }
                    else
                        let before = model.annotations
                        let after = before |> Groups.updateLeaf id (fun _ -> Leaf.Annotations edited)
                        // one undo entry per added point
                        { model with annotations = after; vertexGrab = None }
                        |> pushUndo (SnapshotDelta(before, after))
                | _ ->
                    { model with vertexGrab = None }

            | AddAnnotations path ->
                match path |> List.tryHead with
                | Some p -> 
                    let annos = DrawingUtilities.IO.loadAnnotationsFromFile p
                    Log.line "[Drawing] Merging annotations"                
                    let merged = GroupsApp.union model.annotations annos.annotations
                    // the file's geological maps come along: their groups were renewed on load
                    // and arrive with the union. Maps and legend entries get new ids: the unit
                    // lookups go by id across all maps (the same file twice, a re-import)
                    let maps =
                        let imported =
                            annos.geologicalMaps.maps |> IndexList.map (fun m ->
                                { m with
                                    key   = Guid.NewGuid()
                                    units = m.units |> IndexList.map (fun u -> { u with id = Guid.NewGuid() }) })
                        { model.geologicalMaps with maps = IndexList.append model.geologicalMaps.maps imported }
                    { model with annotations = merged; geologicalMaps = maps }
                | None ->
                    model
            | ExportAsAnnotations path ->
                if path.IsNullOrEmpty() |> not then
                    Drawing.IO.saveVersioned model path
                else
                    model
            | ExportAsAttitude path ->
                if path.IsNullOrEmpty() |> not then
                    let annotations = extractVisibleAnnotations model
                    AttitudeExport.writeAttitudeJson path (smallConfig.up.Get(bigConfig)) annotations
                model

            | LegacySaveVersioned ->
                let path = "./annotations.json"
                let pathgGrouping = "./annotations.grouping"
            
                Log.line "[Drawing] Writing annotations"
                model.annotations.flat 
                    |> HashMap.toList 
                    |> List.map(fun (_,b) -> b |> Leaf.toAnnotation) // |> Annotation'.convert)
                    |> Json.serialize |> Json.formatWith JsonFormattingOptions.SingleLine |> Serialization.writeToFile path // CHECK-merge IO.
            
                Log.line "[Drawing] Writing grouping"
                let annotations' = 
                    { model.annotations with flat = HashMap.empty } 
                    |> Serialization.save pathgGrouping

                { model with annotations = annotations' }
                //model
            | LegacyLoadVersioned ->
                let path = "./annotations.json"
                let pathgGrouping = "./annotations.grouping"

                Log.line "[Drawing] Reading annotations"
                let (annos : list<Annotation>) = path |> Serialization.readFromFile |> Json.parse |> Json.deserialize // CHECK-merge IO.
                let annos = annos |> List.map(fun x -> (x.key,x |> Leaf.Annotations)) |> HashMap.ofList

                Log.line "[Drawing] Reading grouping"
                let grouping = Serialization.loadAs<GroupsModel> pathgGrouping
                let grouping = { grouping with flat = annos }

                { model with annotations = grouping }

            | _ -> model

        // drawing input can finish an annotation; everything else cannot
        let newModel, finished =
            match act with
            | AddPointAdv (point, projectSurface, referenceFrame, name, bookmarkId) ->
                let up     = smallConfig.up.Get(bigConfig)
                let north  = smallConfig.north.Get(bigConfig)
                let planet = smallConfig.planet.Get(bigConfig)
                // Line, Point and the ellipses finish themselves after N points
                addPoint up north planet referenceFrame projectSurface point view model name webSocket bookmarkId
                |> recordFinished model.annotations.activeGroup.path
            | Finish ->
                finish bigConfig smallConfig model view
            | _ ->
                other (), None

        // optionally also store geojson to disk
        match automaticallyReExportGeoJson act && newModel.automaticGeoJsonExport.enabled with
        | true ->
            match newModel.automaticGeoJsonExport.lastGeoJsonPathXyz with
            | Some path ->
                Log.line "[Drawing] automatically writing geojson.xyz file to %s since the annotations have changed." path
                // virtually finish the annotation (as if closed by interaction) - to let it be part of the exported ones.
                let artificiallyFinishedModel, _ = finish bigConfig smallConfig model view
                exportGeoJsonStream artificiallyFinishedModel path
            | _ -> ()
            newModel, finished
        | false ->
            newModel, finished

    let update<'a>
        (bigConfig       : 'a)
        (smallConfig     : SmallConfig<'a> )
        (referenceSystem : Option<SpiceReferenceSystem>)
        (webSocket   : BlockingCollection<string>)
        (view        : CameraView)
        (shiftFlag   : bool)
        (model       : DrawingModel)
        (act         : DrawingAction) : DrawingModel =
        updateFinishing bigConfig smallConfig referenceSystem webSocket view shiftFlag model act |> fst

    let tryToAnnotation : AdaptiveLeafCase -> Option<AdaptiveAnnotation> = 
        function
        | AdaptiveAnnotations ann -> Some ann
        | _ -> None
       
    /// The label drawn at an annotation: its text when shown, plus its confidence as "[C3]"
    /// when confidence labels are on (#887). Empty when there is nothing to show.
    let private labelText (showConfidence : aval<bool>) (anno : AdaptiveAnnotation) : aval<string> =
        adaptive {
            let! text = anno.text
            let! showText = anno.showText
            let! showConfidence = showConfidence
            let! metadata = anno.metadata
            let text = if showText then text else ""
            let confidence =
                match showConfidence, metadata.confidence with
                | true, Some c -> sprintf "C%d" c
                | _ -> ""
            return
                match String.IsNullOrEmpty text, String.IsNullOrEmpty confidence with
                | _, true    -> text
                | true, false -> confidence
                | false, false -> sprintf "%s [%s]" text confidence
        }

    let viewTextLabels<'ma> 
        (mbigConfig       : 'ma)
        (msmallConfig     : MSmallConfig<'ma>)
        (view             : aval<CameraView>)      
        (showConfidence   : aval<bool>)
        (model            : AdaptiveDrawingModel) =

        let config : Sg.innerViewConfig = 
            {
                nearPlane        = msmallConfig.getNearPlane        mbigConfig
                hfov             = msmallConfig.getHfov             mbigConfig                    
                arrowLength      = msmallConfig.getArrowLength      mbigConfig
                arrowThickness   = msmallConfig.getArrowThickness   mbigConfig
                dnsPlaneSize     = msmallConfig.getDnsPlaneSize     mbigConfig
                offset           = msmallConfig.getOffset           mbigConfig
                pickingTolerance = msmallConfig.getPickingTolerance mbigConfig
            }

        let labels = 
            model.annotations.flat 
            |> AMap.toASetValues
            |> ASet.chooseA (fun anno -> 
                match anno |> tryToAnnotation with
                | None -> AVal.constant None
                | Some v -> 
                    let text = labelText showConfidence v
                    (text, v.visible)
                    ||> AVal.map2 (fun t visible -> visible && not (String.IsNullOrEmpty t))
                    |> AVal.map (function | true -> Some (Sg.drawText' view config text v) | _ -> None)
               ) 
            |> Sg.set

        labels

    let view<'ma> 
        (mbigConfig       : 'ma)
        (msmallConfig     : MSmallConfig<'ma>)
        (observerSystem : aval<Option<ObserverSystem>>)
        /// the scene body: bounds the automatic fill reach (FillReach.maxAuto)
        (planet           : aval<Planet>)
        (view             : aval<CameraView>)
        (frustum          : aval<Frustum>)
        (runtime          : IRuntime)
        (viewport         : aval<V2i>)
        (pickingAllowed   : aval<bool>)
        /// true only in Interactions.EditAnnotation - gates the control point handles, which are
        /// both drawn and pickable only while the user is actually editing.
        (vertexEditingAllowed : aval<bool>)
        /// the Assign unit tool of the geological maps (#843)
        (assignGate       : GeologicalMapApp.AssignGate)
        /// the draw tool and the cursor's surface point, for snapping feedback (#843)
        (drawState        : GeologicalMapApp.DrawState)
        (model            : AdaptiveDrawingModel)
        /// overlay, depth-tested, and the fills - not rendered here: how they are drawn depends on
        /// the view (against its offscreen surface depth, PackedRendering.DeferredFills, which
        /// exists per render client; or PackedRendering.packedFillRender, the stencil renderer) -
        /// and the geological maps, drawn against a render client's surface depth
        : ISg<DrawingAction> * ISg<DrawingAction> * PackedRendering.FillGeometry * (OffscreenSurfaces.SurfaceDepth -> ISg<DrawingAction>) =
        // order is irrelevant for rendering. change list to set,
        // since set provides more degrees of freedom for the compiler           
        let annoSet = 
            model.annotations.flat 
            |> AMap.choose (fun _ y -> 
                    match y |> tryToAnnotation with 
                    | None -> None
                    | Some v -> 
                        let spiceTrafo = 
                            (v.referenceSystem, observerSystem) ||> AVal.map2 (fun observedSystem observerSystem -> 
                                match observedSystem, observerSystem with
                                | Some observedSystem, Some observerSystem -> 
                                    CooTransformation.transformBody observedSystem.body (Some observedSystem.referenceFrame) observerSystem.body observerSystem.referenceFrame observerSystem.time
                                    |> Option.map (fun t -> t.Trafo) 
                                    |> Option.defaultValue Trafo3d.Identity
                                | _ -> Trafo3d.Identity
                            )
                        Some (v, spiceTrafo)
            ) 
            |> AMap.toASet

        let config : Sg.innerViewConfig = 
            {
                nearPlane        = msmallConfig.getNearPlane        mbigConfig
                hfov             = msmallConfig.getHfov             mbigConfig                    
                arrowLength      = msmallConfig.getArrowLength      mbigConfig
                arrowThickness   = msmallConfig.getArrowThickness   mbigConfig
                dnsPlaneSize     = msmallConfig.getDnsPlaneSize     mbigConfig
                offset           = msmallConfig.getOffset           mbigConfig
                pickingTolerance = msmallConfig.getPickingTolerance mbigConfig
            }
       
        if usePackedAnnotationRendering then

            Log.startTimed "[Drawing] creating finished annotation geometry"
            let annotations =              
                annoSet 
                |> ASet.map(fun (_,(a, t)) ->
                    let c = UI.mkColor model.colorByCategory model.annotations a
                    let picked = UI.isSingleSelect model.annotations a
                    let showPoints = 
                        a.geometry 
                        |> AVal.map(function | Geometry.Point | Geometry.DnS -> true | _ -> false)
                
                    let sg = Sg.finishedAnnotation a c config view viewport showPoints picked pickingAllowed
                    sg 
                )
                |> Sg.set               
            Log.stop()

            let hoveredAnnotation = cval -1
            // control point index under the cursor, or -1. Read from the red channel of the same
            // pixel hoveredAnnotation comes from, so one download serves both.
            let hoveredVertex = cval -1
            // VertexGrab is not a ModelType, so adaptify leaves this a plain aval of the option
            // a point being added (#639) has no handle yet, so nothing lights up green for it
            let grabbedVertex = model.vertexGrab |> AVal.map (function Some g when not g.inserting -> g.pointIndex | _ -> -1)
            // the cursor in pixels of the render control, for the terrain samples shown near it.
            // Updated by the hover readback, i.e. while the cursor is over the annotations' bounds.
            let cursorPixel = cval (V2d(-1e6, -1e6))
            // where a click on the edited line would add a point, and that line's thickness:
            // the hover readback runs the click's own hit test, so the preview is exactly the click
            let insertAt = cval (None : Option<V3d * float>)

            let viewMatrix = view |> AVal.map (fun v -> (CameraView.viewTrafo v).Forward)
            // one cached ordering shared by every packed draw that writes an object id, so the
            // ids the pick target reads back agree across lines, fills and handles by construction
            let ordered = PackedRendering.orderedAnnotations (annoSet |> ASet.map ((fun (g, (s,t)) -> g,s)))
            let lines, pickIds, bb = PackedRendering.linesNoIndirect model.colorByCategory config.offset hoveredAnnotation (model.annotations.selectedLeaves |> ASet.map (fun e -> e.id)) ordered viewMatrix
            let fillReach = msmallConfig.getFillReach mbigConfig
            let fillGeometry = PackedRendering.fills model.colorByCategory planet fillReach config.offset ordered viewMatrix

            // handles exist only for the single selected annotation, and only in edit mode
            let handleTarget =
                (vertexEditingAllowed, model.annotations.singleSelectLeaf)
                ||> AVal.map2 (fun editing selected -> if editing then selected else None)
            // terrain samples become clickable dots (#639) only while nothing is in hand
            let showSamples = model.vertexGrab |> AVal.map Option.isNone
            // like the sample dots, the preview goes as soon as something is in hand
            let insertPreview =
                (insertAt, showSamples, handleTarget) |||> AVal.map3 (fun at idle target ->
                    if idle && target.IsSome then at else None)
            let handleGeometry = PackedRendering.vertexHandles config.offset handleTarget showSamples ordered viewMatrix

            let pickRenderTarget = PackedRendering.pickRenderTarget runtime config.pickingTolerance lines fillGeometry.caps handleGeometry view frustum viewport
            pickRenderTarget.Acquire()
            let packedLines = 
                let simple (kind : SceneEventKind) (f : SceneHit -> seq<'msg>) =
                    kind, fun evt -> true, Seq.delay (fun () -> (f evt))
                PackedRendering.packedRender lines 
                |> Sg.noEvents
                |> Sg.pickable' (bb |> AVal.map PickShape.Box)
                |> Sg.withEvents [
                       simple SceneEventKind.Move (fun (evt : SceneHit) -> 
                            try
                                let r = pickRenderTarget.GetValue(AdaptiveToken.Top,RenderToken.Empty)
                                let offset = V2i(clamp 0 (r.Size.X - 1) evt.event.evtPixel.X, clamp 0 (r.Size.Y - 1) evt.event.evtPixel.Y)
                                let box = Box2i.FromMinAndSize(offset, V2i(1,1))
                                let r = runtime.Download(r, 0, 0, box) |> unbox<PixImage<float32>>
                                let m = r.GetMatrix<C4f>()
                                let allowed = pickingAllowed.GetValue()
                                let p = m.[0,0]
                                let id : int = floor p.A |> int //BitConverter.SingleToInt32Bits(p.A)
                                // red carries the control point index for handle fragments and -1
                                // for everything else, so this one pixel says both what was hit
                                // and whether it was a handle
                                let sub : int = floor p.R |> int
                                let ids = pickIds.GetValue()
                                // the cursor feeds the sample dots' uniform: written only while
                                // an annotation is edited, and only when it moved, or every mouse
                                // move would re-render the whole view
                                let px = V2d evt.event.evtPixel
                                let target = handleTarget.GetValue()
                                let moveCursor = target.IsSome && px <> cursorPixel.Value
                                if id >= 0 && id < ids.Length  && allowed then
                                    //Log.line "hoverhit %A" (id, ids.[id])
                                    // over the body of the edited line, not on a handle: where a
                                    // click would add a point (a sample a click would convert is
                                    // already blue, so no preview for that)
                                    let at =
                                        let annos = ordered.GetValue()
                                        let e = evt.event
                                        if sub < 0 && target = Some ids.[id] && id < annos.Length
                                           && e.evtViewport.X > 0 && e.evtViewport.Y > 0 then
                                            let (_, anno) = annos.[id]
                                            if Geometry.canInsertVertex (anno.geometry.GetValue()) then
                                                let size = V2d e.evtViewport
                                                let ndc  = V2d(2.0 * px.X / size.X - 1.0, 1.0 - 2.0 * px.Y / size.Y)
                                                let points = anno.points.Content.GetValue() |> IndexList.toArray
                                                let paths =
                                                    anno.segments.Content.GetValue()
                                                    |> IndexList.map (fun seg ->
                                                        Array.concat [ [| seg.startPoint.GetValue() |]
                                                                       seg.points.Content.GetValue() |> IndexList.toArray
                                                                       [| seg.endPoint.GetValue() |] ])
                                                    |> IndexList.toArray
                                                match segmentUnderCursorOn (e.evtView * e.evtProj) size ndc points paths with
                                                | Some (SegmentClick.Segment(_, pos)) -> Some (pos, anno.thickness.value.GetValue())
                                                | _ -> None
                                            else None
                                        else None
                                    transact (fun _ ->
                                        hoveredAnnotation.Value <- id
                                        hoveredVertex.Value <- sub
                                        if moveCursor then cursorPixel.Value <- px
                                        if at <> insertAt.Value then insertAt.Value <- at)
                                    Seq.empty
                                else
                                    transact (fun _ ->
                                        hoveredAnnotation.Value <- -1
                                        hoveredVertex.Value <- -1
                                        if moveCursor then cursorPixel.Value <- px
                                        if insertAt.Value.IsSome then insertAt.Value <- None)
                                    Seq.empty
                            with e -> Seq.empty
                       )
                       // Move fires only inside the bounding box: leaving it clears the hover,
                       // or the insert preview would stay where the cursor left the box
                       simple SceneEventKind.Leave (fun _ ->
                            transact (fun _ ->
                                hoveredAnnotation.Value <- -1
                                hoveredVertex.Value <- -1
                                insertAt.Value <- None)
                            Seq.empty)
                       // the whole SceneHit rather than Sg.onMouseDown's button and point: a body
                       // click is sent as PickAnnotation with the click's camera and pixel, so the
                       // viewer can reject it when the clicked part is hidden behind the surface
                       simple SceneEventKind.Down (fun (evt : SceneHit) -> Seq.singleton (
                            let id = hoveredAnnotation.GetValue()
                            let ids = pickIds.GetValue()
                            let vertex = hoveredVertex.GetValue()
                            let editing = vertexEditingAllowed.GetValue()
                            // any grab, a point being added included (grabbedVertex is -1 for that)
                            let alreadyGrabbed = (model.vertexGrab.GetValue()).IsSome
                            // selecting and grabbing are left-button gestures; the middle and
                            // right buttons drive the camera in every mouse scheme
                            if evt.buttons <> Aardvark.Application.MouseButtons.Left then
                                DrawingAction.Nop
                            elif alreadyGrabbed then
                                // a grab is live: the drop belongs to the viewer's surface-click
                                // path, which is the only place the live hit point exists
                                DrawingAction.Nop
                            elif id >= 0 && id < ids.Length then
                                if vertex >= 0 && editing then
                                    Log.line "vertexhit %A" (id, ids.[id], vertex)
                                    DrawingAction.GrabVertex(ids.[id], vertex)
                                elif editing && model.annotations.singleSelectLeaf.GetValue() = Some ids.[id] then
                                    // A body click on the annotation being edited must not reach
                                    // PickDirectly: addSingleSelectedLeaf *toggles*, so clicking
                                    // the annotation you are editing would deselect it and take its
                                    // handles away - which is exactly what a slightly missed handle
                                    // click looks like. It adds a point instead (#639): the update
                                    // works out which segment, or which terrain sample, was hit.
                                    let e = evt.event
                                    if e.evtViewport.X > 0 && e.evtViewport.Y > 0 then
                                        let size = V2d e.evtViewport
                                        let px   = V2d e.evtPixel
                                        let ndc  = V2d(2.0 * px.X / size.X - 1.0, 1.0 - 2.0 * px.Y / size.Y)
                                        DrawingAction.ClickSegment(ids.[id], e.evtView * e.evtProj, size, ndc)
                                    else
                                        DrawingAction.Nop
                                else
                                    // a click on the body still re-selects, so you can move
                                    // between annotations without leaving edit mode
                                    Log.line "clickhit %A" (id, ids.[id])
                                    DrawingAction.PickAnnotation(evt, ids.[id])
                            else
                                DrawingAction.Nop
                       ))
                ]
            let packedPoints =
                PackedRendering.points model.colorByCategory (model.annotations.selectedLeaves |> ASet.map (fun l -> l.id)) (annoSet |> ASet.map ((fun (g, (s,t)) -> g,s))) config.offset viewMatrix
                |> Sg.noEvents

            // fillGeometry is returned, not drawn: both fill renderers run in their own passes
            // ahead of the main pass, so outlines draw on top of them wherever the caller adds them.
            //
            // NOTE: the spice trafo (t) is dropped here exactly as linesNoIndirect drops it, so
            // fill and outline stay aligned. The legacy branch below applies it to both for the
            // same reason. See pro3d-space/PRo3D#672.

            // in a pass after the main one (PackedRendering.vertexHandlePass), so a handle is never
            // hidden by the outline running through it - matching the pick pass, where handles are
            // drawn last for the same reason
            let packedVertexHandles =
                [ handleGeometry; PackedRendering.insertPreview insertPreview viewMatrix ]
                |> List.map (PackedRendering.packedVertexHandleRender hoveredVertex grabbedVertex cursorPixel viewport >> Sg.noEvents)
                |> Sg.ofList

            // geological map units (#843): like the fills, drawn by the view against its surface
            // depth - per render client, so a screenshot gets them at its own size
            let geologicalMaps (surfaceDepth : OffscreenSurfaces.SurfaceDepth) =
                GeologicalMapApp.render runtime surfaceDepth planet fillReach assignGate
                    { drawState with drawingLine = (drawState.drawingLine, model.geometry) ||> AVal.map2 (fun on g -> on && GeologicalMapApp.isLineTool g) }
                    // the view's own field of view, in degrees (what invariantScale expects)
                    { camera = view; near = config.nearPlane; hfov = frustum |> AVal.map Frustum.horizontalFieldOfViewInDegrees; viewport = viewport }
                    // the line being drawn, for the split preview
                    (model.working |> AVal.map Adaptify.FSharp.Core.Missing.AdaptiveOption.toOption |> AVal.bind (function
                        | Some (a : AdaptiveAnnotation) ->
                            (a.geometry, a.points.Content) ||> AVal.map2 (fun g ps ->
                                if GeologicalMapApp.isLineTool g then IndexList.toArray ps else [||])
                        | None -> AVal.constant [||]))
                    model.annotations model.geologicalMaps viewMatrix
                |> Sg.map DrawingAction.GeologicalMapMessage

            let overlay =
                Sg.ofList [
                    // brush model.hoverPosition;
                    annotations
                    Sg.ofSeq [packedLines; packedPoints; packedVertexHandles]
                    Sg.drawWorkingAnnotation config.offset (AVal.map Adaptify.FSharp.Core.Missing.AdaptiveOption.toOption model.working) // TODO v5: why need fully qualified
                    Sg.drawWorkingAnnotation config.offset (AVal.map Adaptify.FSharp.Core.Missing.AdaptiveOption.toOption model.cutStroke)
                ]

            //let depthTest = 
            //    annoSet 
            //    |> ASet.map(fun (_,a) -> Sg.finishedAnnotationDiscs a config model.dnsColorLegend view) |> Sg.set

            let depthTest = 
                PackedRendering.fastDns config model.dnsColorLegend (annoSet |> ASet.map ((fun (g, (s,t)) -> g,s))) view
                |> Sg.noEvents

            (overlay, depthTest, fillGeometry, geologicalMaps)

        else
            Log.startTimed "[Drawing] creating finished annotation geometry"
            let viewMatrix = view |> AVal.map (fun v -> (CameraView.viewTrafo v).Forward)
            let annotations =
                annoSet
                |> ASet.map(fun (g,(a,t)) ->
                    let c = UI.mkColor model.colorByCategory model.annotations a
                    let picked = UI.isSingleSelect model.annotations a
                    let showPoints =
                        a.geometry
                        |> AVal.map(function | Geometry.Point | Geometry.DnS -> true | _ -> false)

                    // This branch applies the spice trafo per annotation, unlike the packed one
                    // above which drops it. See pro3d-space/PRo3D#672.
                    // Used by PRo3D.Snapshots, which turns packed rendering off.
                    Sg.finishedAnnotationOld a c config view viewport showPoints picked pickingAllowed
                    |> Sg.trafo t
                 )
                |> Sg.set
            Log.stop()

            // All fills in one draw even here: the stencil colour pass resets what it colours,
            // so a draw per annotation would paint every other fill's pixels in its own colour.
            // Each fill still goes under its annotation's spice trafo - applied on the CPU - so
            // fill and outline stay aligned as before.
            let fills =
                PackedRendering.fillsWithTrafos
                    model.colorByCategory planet (msmallConfig.getFillReach mbigConfig) config.offset
                    (annoSet |> ASet.map snd) viewMatrix

            let overlay =
                Sg.ofList [
                    // brush model.hoverPosition;
                    annotations
                    Sg.drawWorkingAnnotation config.offset (AVal.map Adaptify.FSharp.Core.Missing.AdaptiveOption.toOption model.working) // TODO v5: why need fully qualified
                    Sg.drawWorkingAnnotation config.offset (AVal.map Adaptify.FSharp.Core.Missing.AdaptiveOption.toOption model.cutStroke)
                ]

            let depthTest = 
                annoSet 
                |> ASet.map(fun (_,(a,t)) -> Sg.finishedAnnotationDiscs a config model.dnsColorLegend view |> Sg.trafo t) |> Sg.set

            // no maps here: this branch is PRo3D.Snapshots', which has no surface depth
            (overlay, depthTest, fills, (fun (_ : OffscreenSurfaces.SurfaceDepth) -> Sg.empty))

            
