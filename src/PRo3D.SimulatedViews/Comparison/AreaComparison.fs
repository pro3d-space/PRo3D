namespace PRo3D.Comparison

open System
open Aardvark.UI.Operators
open Adaptify.FSharp.Core
open Aardvark.Base
open Aardvark.Rendering
open Aardvark.UI
open MBrace.FsPickler
open Aardvark.Geometry
open OpcViewer.Base
open FSharp.Data.Adaptive
open OpcViewer.Base.Picking
open Aardvark.SceneGraph
open Aardvark.Data.Opc

open PRo3D.Base
open PRo3D.Core
open PRo3D.Core.Surface
open PRo3D.Comparison.ComparisonUtils
open Aardvark.Geometry
open OpcViewer.Base.KdTrees

//open System.Collections.Generic

module AreaComparison =

    /// The triangle positions of a level-0 tree, in world space, that lie inside `sphere`.
    /// Hierarchical kd-trees nest sub-trees that carry their own `Trafo` (sub-tree local ->
    /// parent); both those and the surface trafo have to be applied, or the positions land
    /// in some sub-tree's local frame. Filtered while walking, into one array: a leaf holds
    /// millions of triangles, and collecting all of them (as lists, before filtering) took
    /// the viewer past 10 GB for one area.
    let getPositions (level0Tree : Level0KdTree) (areaBox : Box3d) (sphere : Sphere3d) (surfaceTrafo : Trafo3d) =
        let result = System.Collections.Generic.List<V3d>()
        let r2 = sphere.Radius * sphere.Radius
        let addAll (m : M44d) (positions : seq<V3d>) =
            for p in positions do
                let w = m.TransformPos p
                if Vec.distanceSquared w sphere.Center < r2 then result.Add w
        let rec walk (toWorld : Trafo3d) (objectSet : IIntersectableObjectSet) =
            match objectSet with
            | :? Aardvark.Geometry.TriangleSet as triangleSet ->
                addAll toWorld.Forward triangleSet.Position3dList
            | :? Aardvark.Geometry.KdTreeSet as kdTreeSet ->
                for t in kdTreeSet.ConcreteKdTreeList do
                    let childToWorld = t.Trafo * toWorld
                    if t.KdIntersectionTree.BoundingBox3d.Transformed(childToWorld).Intersects areaBox then
                        walk childToWorld t.KdIntersectionTree.ObjectSet
            | _ ->
                Log.warn "[Comparison] Unknown Object Set Type"

        match level0Tree with
        | Aardvark.VRVis.Opc.KdTrees.InCoreKdTree kd ->
            walk (kd.kdTree.Trafo * surfaceTrafo) kd.kdTree.KdIntersectionTree.ObjectSet
        | Aardvark.VRVis.Opc.KdTrees.LazyKdTree kd ->
            match kd.kdTree with
            | Some tree -> walk (tree.Trafo * surfaceTrafo) tree.KdIntersectionTree.ObjectSet
            | None ->
                let triangles = DebugKdTreesX.loadTriangles kd
                addAll surfaceTrafo.Forward triangles.Position3dList
        result.ToArray()

    /// The surface's vertices inside the area's sphere, in world space.
    let getSurfaceVerticesIn  (kdTree : HashMap<Box3d,KdTrees.Level0KdTree>)
                              (surfaceTrafo : Trafo3d)
                              (area : AreaSelection) : array<V3d> =
        let areaBox = Box3d.FromCenterAndSize (area.location, V3d(area.radius))
        let sphere = Sphere3d(area.location, area.radius)
        kdTree
        |> HashMap.toArray
        |> Array.collect (fun (box, tree) ->
            if box.Transformed(surfaceTrafo).Intersects areaBox then getPositions tree areaBox sphere surfaceTrafo
            else [||])

    /// At most `n` of `xs`, evenly spread: the distance statistics of an area need a
    /// sample, not every vertex -- each one costs two to four ray casts. One random element
    /// of each of `n` equal stretches (stratified): a fixed stride could line up with the
    /// rows of a patch's vertex grid and sample a few columns only. Seeded, so the same
    /// area gives the same statistics.
    let thinTo (n : int) (xs : array<'a>) =
        if xs.Length <= n then xs
        else
            let rnd = System.Random(xs.Length)
            let len = int64 xs.Length
            Array.init n (fun i ->
                let lo = int64 i * len / int64 n
                let hi = int64 (i + 1) * len / int64 n   // > lo, as len > n
                xs.[int (lo + int64 (rnd.NextDouble() * float (hi - lo)))])

    let calculateVertices (surface : Surface) (sgSurface : SgSurface)
                          (referenceSystem : ReferenceSystem) (placement : SurfacePlacement) (area : AreaSelection) =
        let picking = sgSurface.picking
        let kdTrees =
            match picking with
            | NoPicking -> None
            | PickMesh mesh -> None
            | KdTree   tree -> 
                if tree.IsEmpty then None 
                else Some tree
        // the trafo the surface is drawn and picked with (preTransform included): the
        // area is picked on screen, so the vertices must be placed the same way
        let trafo = SurfacePlacement.trafo placement surface referenceSystem
        let vertices = kdTrees |> Option.map (fun trees -> getSurfaceVerticesIn trees trafo area)
        vertices |> Option.defaultValue [||]
        
    module Instancing = 
      //let cylinder = IndexedGeometryPrimitives.Cylinder.solidCylinder V3d.OOO V3d.OOI 1.0 1.0 1.0 16 C4b.White
      let sphere = Sphere3d.FromCenterAndRadius (V3d(0.0), 1.0)
      let indexedSphere = IndexedGeometryPrimitives.Sphere.solidSubdivisionSphere sphere 6 C4b.White
      let normals = indexedSphere.IndexedAttributes.Item(Aardvark.Rendering.DefaultSemantic.Normals) |> AVal.constant

      let distToColor (dist : float) (maxDist : float) =
        let r = clamp 0.0 1.0 (dist / maxDist)
        C4b(r,1.0 - r,0.1 , 1.0)

      /// Positions are made relative to `origin` (the area centre): instance trafos and
      /// line vertices reach the GPU as float32, which cannot hold planetary coordinates.
      let statisticsToGeometry (stats : AdaptiveVertexStatistics) (radius : float) (origin : V3d) =
        let scaleTrafo = Trafo3d.Scale radius

        let colors = 
            adaptive {
                let! distances = stats.distances 
                let! maxDistance = stats.maxDistance
                return (distances |> List.map (fun x -> distToColor x maxDistance))
            }

        let lines =
              AVal.map2 (fun p1 p2 -> (Array.zip p1 p2) 
                                        |> Array.map (fun (a,b) -> Line3d(a - origin, b - origin))) 
                        stats.diffPoints1 stats.diffPoints2

        let colors = 
           colors |> AVal.map (fun colors -> colors@colors |> Array.ofSeq :> System.Array)

        let multTrafos (translation : V3d) (trafo : Trafo3d) =
            trafo * (Trafo3d.Translation (translation - origin))
       
        let trafos1 = 
          AVal.map2 (fun p (t : Trafo3d) -> p |> Array.map (fun (p : V3d) -> multTrafos p t))
                    stats.diffPoints1 stats.trafo1

        let trafos2 = 
          AVal.map2 (fun p (t : Trafo3d) -> p |> Array.map (fun (p : V3d) -> multTrafos p t))
                    stats.diffPoints2 stats.trafo2

        let trafos = 
          AVal.map2 (fun t1 t2 -> Array.append t1 t2
                                      :> System.Array) trafos1 trafos2
            //AVal.map2 (fun p1 p2 -> 
            //              ((p1 |> Array.map (fun x -> (Trafo3d.Translation x) *  ))
            //                (p2 |> Array.map (fun x -> scaleTrafo * Trafo3d.Translation x)))
            //                  :> System.Array) stats.diffPoints1 stats.diffPoints2
        let instancedAttributes =
            Map.ofList [
                string Aardvark.Rendering.DefaultSemantic.Colors, (typeof<C4b>, colors ) 
                "ModelTrafo", (typeof<Trafo3d>, trafos) 
            ]
        instancedAttributes, lines



    let sgDifference (area : AdaptiveAreaSelection) =
        adaptive {
            let! stats   = area.statistics
            let! visible = area.visible
            let! radius  = area.radius
            let! origin  = area.location
            match stats, visible with
            | AdaptiveSome stats, true ->
                let attributes, lines = Instancing.statisticsToGeometry stats (radius * 0.05) origin
                return
                    Instancing.indexedSphere
                        |> Sg.ofIndexedGeometry
                        |> Sg.instanced' attributes
                        |> Sg.andAlso (Sg.lines (C4b.Grey |> AVal.constant) lines)
                        |> Sg.trafo (AVal.constant (Trafo3d.Translation origin))
            | _,_ -> return Sg.empty
        }

    let sgAllDifferences (areas : amap<System.Guid, AdaptiveAreaSelection>) =
        areas |> AMap.toASet
              |> ASet.map (fun (g,x) -> (sgDifference x) |> Sg.dynamic)
              |> Sg.set
              |> Sg.effect [     
                  Aardvark.UI.Trafos.Shader.stableTrafo |> toEffect 
                  DefaultSurfaces.vertexColor |> toEffect
              ] 
              |> Sg.noEvents 
        
    let calculateStatistics (surface1 : Surface) (sgSurface1 : SgSurface) 
                            (surface2 : Surface) (sgSurface2 : SgSurface) 
                            (surfaceModel : SurfaceModel) (geometryType : DistanceMode)
                            (pointSizeFactor : float)
                            (referenceSystem : ReferenceSystem) (placement : SurfacePlacement) (area : AreaSelection) =
        let phase = System.Diagnostics.Stopwatch.StartNew()
        // the surfaces' vertices inside the area, world space: millions on a fine model,
        // so only for this computation (not kept in the model)
        let vertices1 = calculateVertices surface1 sgSurface1 referenceSystem placement area
        Log.line "[Comparison] %s: %d vertices of %s in %.1f s" area.label vertices1.Length surface1.name phase.Elapsed.TotalSeconds
        phase.Restart()
        let vertices2 = calculateVertices surface2 sgSurface2 referenceSystem placement area
        Log.line "[Comparison] %s: %d vertices of %s in %.1f s" area.label vertices2.Length surface2.name phase.Elapsed.TotalSeconds
        phase.Restart()
        
        match Array.isEmpty vertices1, Array.isEmpty vertices2 with
        | false, false ->
            // the vertices that get rays: every vertex of a large area is hours of ray casting
            let maxRays = 4000

            let biggerList, smallerList = 
                if vertices1.Length > vertices2.Length then 
                  vertices1, vertices2
                else 
                  vertices2, vertices1



            let surfaceFilter1 (id : Guid) (l : Leaf) (s : SgSurface) = 
                id = surface1.guid

            let surfaceFilter2 (id : Guid) (l : Leaf) (s : SgSurface) = 
                id = surface2.guid

            let mutable points = []

            let sendRay ray surfFilter =
                let hitInfo, c = SurfaceIntersection.doKdTreeIntersection surfaceModel 
                                                                           referenceSystem 
                                                                           placement.observed
                                                                           placement.observer
                                                                           (FastRay3d(ray)) 
                                                                           surfFilter 
                                                                           cache
                                                                           false
                cache <- c
                hitInfo |> Option.map (fun info -> (info.hit.RayHit.T, info.surface))

            // Rays start at the centre of both surfaces together: for a local patch compared
            // against a global model, the patch's own centre lies on the surface and every ray
            // would run tangentially.
            // (globalBB is in surface space: placed like the vertices)
            let sphericalRayOrigin =
                Box3d(sgSurface1.globalBB.Transformed(SurfacePlacement.trafo placement surface1 referenceSystem),
                      sgSurface2.globalBB.Transformed(SurfacePlacement.trafo placement surface2 referenceSystem)).Center

            let calcDistanceRound (localPoint : V3d) =
                let raysFrom : V3d = sphericalRayOrigin
                let direction : V3d = (localPoint - raysFrom) //((localPoint - fromPoint).Normalized)
                let direction = direction.Normalized
                let ray = new Ray3d (raysFrom, direction)
                let hitInfo1 = sendRay ray surfaceFilter1
                let hitInfo2 = sendRay ray surfaceFilter2
                
                match hitInfo1, hitInfo2 with
                | Some (t1,surf1), Some (t2,surf2) ->       
                    let hit1 = ray.GetPointOnRay(t1)                         
                    let hit2 = ray.GetPointOnRay(t2)     
                    let dist = hit1.Distance hit2 
                    points <- (hit1, hit2) :: points
                    Some (dist)
                |  _, _ ->
                    Log.line "[RayCastSurface] no hit in direction %s" (direction.ToString ())
                    None

            // One plane per area (fitting it per vertex made this quadratic), on the denser
            // surface: a coarse model has only a few vertices in a small area, and a plane
            // through 3-4 points can come out nearly tangent to the terrain.
            let fittedPlane = lazy (PlaneFitting.planeFit (biggerList |> thinTo 20000 |> Array.toList))

            let calcDistanceFlat (localPoint : V3d) =
                let direction = fittedPlane.Value.Normal
                // offset by the area radius, not one model unit (1 km on a km-scale model)
                let fromPoint = localPoint + direction * area.radius
                let rayPosDir = new Ray3d (fromPoint, direction)
                let hitInfo1Pos = sendRay rayPosDir surfaceFilter1
                let hitInfo2Pos = sendRay rayPosDir surfaceFilter2
                let rayNegDir = new Ray3d (fromPoint, -direction)
                let hitInfo1Neg = sendRay rayNegDir surfaceFilter1
                let hitInfo2Neg = sendRay rayNegDir surfaceFilter2

                let chooseHit hitInfoPos hitInfoNeg =
               // let hit1, ray1 =
                    match hitInfoPos, hitInfoNeg with
                    | Some (v1, surf1), Some (v2, surf2) -> 
                        if localPoint.Distance(rayPosDir.GetPointOnRay(v1))
                            < localPoint.Distance(rayNegDir.GetPointOnRay(v2))
                        then hitInfoPos, rayPosDir
                        else hitInfoNeg, rayNegDir
                    | Some h1, None -> hitInfoPos, rayPosDir
                    | None, Some h2 -> hitInfoNeg, rayNegDir
                    | None, None -> None, rayPosDir

                let hit1, ray1 = chooseHit hitInfo1Pos hitInfo1Neg

                let hit2, ray2 = chooseHit hitInfo2Pos hitInfo2Neg
                    //if hitInfo2Pos.IsSome then hitInfo2Pos, rayPosDir else
                    //  if hitInfo2Neg.IsSome then hitInfo2Neg, rayNegDir else None, rayPosDir

    
                match hit1, hit2 with
                | Some (t1,surf1), Some (t2,surf2) ->       
                    let hit1 = ray1.GetPointOnRay(t1)                         
                    let hit2 = ray2.GetPointOnRay(t2)     
                    let dist = hit1.Distance hit2 
                    points <- (hit1, hit2) :: points
                    Some (dist)
                |  _, _ ->
                    Log.line "[RayCastSurface] no hit in direction %s" (direction.ToString ())
                    None

            Log.line "[Comparison] %s: %d / %d vertices (%s / %s), plane normal %s, spherical origin %s"
                area.label vertices1.Length vertices2.Length surface1.name surface2.name
                (fittedPlane.Value.Normal.ToString()) (sphericalRayOrigin.ToString())

            let calcDistance localPoint = 
                match geometryType with
                | DistanceMode.Spherical -> 
                    calcDistanceRound localPoint
                | _ ->
                    calcDistanceFlat localPoint

            Log.line "[Comparison] %s: plane in %.1f s" area.label phase.Elapsed.TotalSeconds
            phase.Restart()
            let indexedDistances =
                match area.highResolution with
                | false ->
                    let smallerList = smallerList |> thinTo maxRays |> Array.toList
                    smallerList 
                      |> List.map calcDistance
                      |> List.zip [0..(smallerList.Length - 1)]
                      |> List.filter (fun (i, x) -> x.IsSome)
                      |> List.map (fun (i,x) -> (i, x.Value))
                | true -> 
                    let biggerList = biggerList |> thinTo (4 * maxRays) |> Array.toList
                    biggerList 
                      |> List.map calcDistance
                      |> List.zip [0..(biggerList.Length - 1)]
                      |> List.filter (fun (i, x) -> x.IsSome)
                      |> List.map (fun (i,x) -> (i, x.Value))

            //let distances =
            //    indexedDistances |> List.map snd

            Log.line "[Comparison] %s: %d distances in %.1f s" area.label (List.length indexedDistances) phase.Elapsed.TotalSeconds
            if indexedDistances.IsEmptyOrNull () then 
                Log.warn "[Comparison] Could not calculate any distances."
                area
            else

                let maxDistance = indexedDistances |> List.maxBy (fun (i,x) -> x) |> snd
                let minDistance = indexedDistances |> List.minBy (fun (i,x) -> x) |> snd
                let avgDistance = indexedDistances |> List.averageBy (fun (i,x) -> x)

                //To deal with holes in meshes we remove outliers
                // it would be better to let the user choose whether to apply this, because it could remove relevant data
                let thresh = 8.0 * avgDistance
                let noOutliersDistances =
                    indexedDistances |> List.filter (fun (i, d) -> d <= thresh)
                let noOutliersPoints =
                    List.rev points |> List.zip (indexedDistances |> List.map snd)
                           |> List.filter (fun (d, _) -> d <= thresh)
                           |> List.map snd

                let maxDistance = noOutliersDistances |> List.maxBy (fun (i,x) -> x) |> snd
                let minDistance = noOutliersDistances |> List.minBy (fun (i,x) -> x) |> snd
                let avgDistance = noOutliersDistances |> List.averageBy (fun (i,x) -> x)

                let floatRange = (maxDistance - minDistance)
                let legendRange = Range1d.FromMinAndSize (minDistance, floatRange)
                let fromColor = C4b(0.0, 1.0, 0.1)
                let toColor   = C4b(1.0, 0.0, 0.1)
                // a legend closed in the legend dock stays closed when the statistics are recomputed
                let legendVisible =
                    area.statistics
                    |> Option.map (fun s -> s.colorLegend.useFalseColors)
                    |> Option.defaultValue true
                let legend = {FalseColorsModel.initDefinedScalarsLegend 
                                legendRange with useFalseColors = legendVisible}
                let legend = {legend with interval = {legend.interval with value = (floatRange * 0.1)}
                                          lowerColor      = {legend.lowerColor with c = fromColor}
                                          upperColor      = {legend.upperColor with c = toColor}}
                let diffPoints1 = 
                    if vertices1.Length > vertices2.Length then 
                        noOutliersPoints |> List.map fst else noOutliersPoints |> List.map snd 
                let diffPoints2 = 
                    if vertices1.Length > vertices2.Length then 
                        noOutliersPoints |> List.map snd else noOutliersPoints |> List.map fst 
                                        
                let scaleTrafo = Trafo3d.Scale (area.radius * pointSizeFactor)
                let trafo1 = scaleTrafo //* (surface1.preTransform * trafo1)
                let trafo2 = scaleTrafo //* (surface2.preTransform * trafo2)


                let statistics =
                    match noOutliersDistances with
                    | [] -> None
                    | _ -> 
                        {
                            avgDistance = avgDistance
                            maxDistance = maxDistance
                            minDistance = minDistance
                            distances   = noOutliersDistances |> List.map snd
                            diffPoints1 = diffPoints1 |> Array.ofList
                            diffPoints2 = diffPoints2 |> Array.ofList
                            trafo1      = trafo1
                            trafo2      = trafo2
                            colorLegend = legend
                        } |> Some

                {area with statistics           = statistics}
        | _, _ -> 
            Log.warn "One surface has no vertices is the selected area."
            area
