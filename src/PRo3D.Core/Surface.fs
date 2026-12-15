namespace PRo3D.Core.Surface

open System
open Aardvark.Base
open Aardvark.Geometry
open OpcViewer.Base
open FSharp.Data.Adaptive
open OpcViewer.Base.Picking
open Aardvark.Data.Opc

open PRo3D.Base
open PRo3D.Core
open PRo3D.Base.Gis
open PRo3D.Extensions
open PRo3D.Core.Surface
open PRo3DCompability
open OpcViewer.Base.KdTrees

module SurfaceTransformations = 
    //let computeSolRotation (sol : Sol) (referenceSystem : ReferenceSystem) : Trafo3d =
    //    let north = referenceSystem.northO
    //    let up = referenceSystem.up.value
    //    let east = Vec.cross up north
        
    //    let yawRotation    = Trafo3d.RotationInDegrees(up, -sol.yaw)
    //    let pitchRotation  = Trafo3d.RotationInDegrees(east, sol.pitch)
    //    let rollRotation   = Trafo3d.RotationInDegrees(north, sol.roll)

    //    yawRotation * pitchRotation * rollRotation

    /// TODO Refactor : This is not actually the complete trafo!! TODO rename this
    let fullTrafo' (surf : Surface) (observedSystem : Option<SpiceReferenceSystem>) (observerSystem : Option<ObserverSystem>) (refsys : ReferenceSystem) = 
    
        let north = refsys.northO.Normalized        
        let up    = refsys.up.value.Normalized
        let east  = north.Cross(up).Normalized
              
        let refSysRotation = 
            Trafo3d.FromOrthoNormalBasis(north, east, up)
            
        //translation along north, east, up            
        let trans = surf.transformation.translation.value |> Trafo3d.Translation //        

        let yawRotation    = Trafo3d.RotationInDegrees(up,   -surf.transformation.yaw.value)
        let pitchRotation  = Trafo3d.RotationInDegrees(east,  surf.transformation.pitch.value)
        let rollRotation   = Trafo3d.RotationInDegrees(north, surf.transformation.roll.value)
        
        let rot = yawRotation * pitchRotation * rollRotation
        
        let originTrafo = -surf.transformation.pivot.value |> Trafo3d.Translation

        let spiceTrafo = 
            match observedSystem, observerSystem with
            | Some observedSystem, Some observerSystem ->
                CooTransformation.transformBody observedSystem.body (Some observedSystem.referenceFrame) observerSystem.body observerSystem.referenceFrame observerSystem.time
                |> Option.map (fun t -> t.Trafo) 
                |> Option.defaultValue Trafo3d.Identity
            | _ -> Trafo3d.Identity
        
        originTrafo * rot * originTrafo.Inverse * refSysRotation.Inverse * trans * refSysRotation * spiceTrafo
    
    /// A surface's OPC (global) space to world space, as the surface is rendered. `Trafo3d`'s
    /// `a * b` applies `a` first: with flip Z the mirror comes first, then `fullTrafo`, then
    /// `preTransform`. Rendering, the shadow pass and picking (boxes placed with `.Forward`,
    /// the ray taken into the KdTree's space with `.Backward`) all go through this, so what is
    /// picked is what is drawn. Picking used to compose its own forward and backward by hand,
    /// and with flip Z they were not inverse to each other nor equal to the rendered one.
    let compose (flipZ : bool) (isSketchFab : bool) (fullTrafo : Trafo3d) (preTransform : Trafo3d) =
        if flipZ then
            Trafo3d.Scale(1.0, 1.0, -1.0) * (fullTrafo * preTransform)
        elif isSketchFab then
            // TODO https://github.com/pro3d-space/PRo3D/issues/117 - whether switchYZTrafo is
            // the right trafo here is open; it ignores fullTrafo and preTransform
            Sg.switchYZTrafo
        else
            fullTrafo * preTransform

    let fullTrafo (surf : aval<AdaptiveSurface>) (observedSystem : aval<SpiceReferenceSystem>) (observerSystem: aval<ObserverSystem>) (refsys : AdaptiveReferenceSystem) = 
        adaptive {
            let! s = surf
            let! s = s.Current
            let! rSys = refsys.Current
            let! observedSytem = observedSystem
            let! observerSystem = observerSystem
            
            return fullTrafo' s (Some observedSytem) (Some observerSystem) rSys
        }
    
    let fullTrafoForSurface (surf : AdaptiveSurface) (observedSystem : aval<SpiceReferenceSystem>) (observerSystem: aval<ObserverSystem>) (refsys : AdaptiveReferenceSystem) = 
        adaptive {
            let s = surf
            let! s = s.Current
            let! rSys = refsys.Current
            let! observedSystem = observedSystem
            let! observerSystem = observerSystem
            
            return fullTrafo' s (Some observedSystem) (Some observerSystem) rSys
        }
module DebugKdTreesX = 
   
    /// Indices of the positions with a NaN component, ascending.
    let getInvalidIndices3f (positions : V3f[]) = TriangleSet.getInvalidIndices3f positions

    /// Consecutive vertex triples as triangles; a trailing incomplete triple and triangles with
    /// a NaN corner are dropped.
    let getTriangleSet3f (vertices : V3f[]) = TriangleSet.getTriangleSet3f vertices

    /// Index triples into `vertices` as triangles; triangles with a NaN corner are dropped.
    let getTriangleSet (indices : int[]) (vertices : V3d[]) = TriangleSet.getTriangleSet indices vertices

    /// The object set of a patch's KdTree: its grid's triangles, transformed by `affine`.
    /// One pass over the grid (`TriangleSet.ofGrid`), in the order the KdTrees on disk refer to.
    let loadTriangles' (affine: Trafo3d) (araPath : string) =
        let positions = araPath |> Aara.fromFile<V3f>
        TriangleSet.ofGrid affine (positions.Size.XY.ToV2i()) positions.Data

    let loadTriangles (kd : LazyKdTree) =
        
        loadTriangles' kd.affine kd.objectSetPath

    /// The lazy KdTree store's contents (`stats`).
    type KdTreeStoreStats = {
        /// trees loaded and held
        loaded      : int
        /// trees whose load is in progress
        loading     : int
        /// estimated bytes of the loaded trees (what the budget counts)
        bytes       : int64
        budgetBytes : int64
    }

    /// Lazy KdTrees with their triangles, loaded once per file for the whole process (#874).
    /// The callers' `HashMap` caches are copies threaded through by value: the hover pick
    /// (background thread) and click picks (update thread) each loaded a cold patch into their
    /// own copy, the last write-back dropped the other's, and `Picking` kept a copy only on a
    /// hit - so the same patch was read again and again, seconds each. The `Lazy` makes
    /// concurrent first uses wait for one load instead of starting their own.
    ///
    /// This store is the only place a loaded lazy tree is kept (`loadObjectSet` no longer puts
    /// them into the callers' caches), so dropping an entry frees it. An entry is dropped when it
    /// has not been used for `maxIdle`, and, least recently used first, while the loaded trees
    /// together exceed `budgetBytes`.
    type private LoadedKdTree(tree : Lazy<ConcreteKdIntersectionTree>) =
        member _.Tree = tree
        /// `Stopwatch` timestamp of the last use.
        member val LastUse = 0L with get, set
        /// Estimated size; 0 until loaded.
        member val Bytes = 0L with get, set

    let private envOr (name : string) (fallback : float) =
        match Environment.GetEnvironmentVariable name with
        | null | "" -> fallback
        | s ->
            match Double.TryParse(s, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
            | true, v when v >= 0.0 -> v
            | _ ->
                Log.warn "[KdTree] ignoring %s=%s: not a non-negative number" name s
                fallback

    /// Loaded lazy KdTrees together may hold about this much (triangles plus the tree's file
    /// size). Environment: PRO3D_KDTREE_BUDGET_MB, default 2048.
    let mutable budgetBytes = int64 (envOr "PRO3D_KDTREE_BUDGET_MB" 2048.0 * 1024.0 * 1024.0)
    /// A loaded lazy KdTree unused this long is dropped. Environment: PRO3D_KDTREE_IDLE_MINUTES,
    /// default 10.
    let mutable maxIdle = TimeSpan.FromMinutes (envOr "PRO3D_KDTREE_IDLE_MINUTES" 10.0)

    let private loadedLazyKdTrees =
        System.Collections.Concurrent.ConcurrentDictionary<string, LoadedKdTree>()
    let private evictLock = obj ()

    let private estimateBytes (kdtreePath : string) (tree : ConcreteKdIntersectionTree) =
        let triangles =
            match tree.KdIntersectionTree.ObjectSet with
            | :? TriangleSet as t -> int64 t.Position3dList.Count * 24L // V3d per corner
            | _ -> 0L
        let treeFile = try IO.FileInfo(kdtreePath).Length with _ -> 0L
        triangles + treeFile

    /// Drops loaded trees, oldest use first, while they are idle longer than `maxIdle` or the
    /// loaded ones exceed `budgetBytes`. `keep` (the tree just loaded) stays, even if it alone is
    /// over the budget. Runs on every load and once a minute; O(n log n) in the loaded trees.
    let private evict (keep : string) =
        lock evictLock (fun () ->
            let now = Diagnostics.Stopwatch.GetTimestamp()
            let idleTicks = int64 (maxIdle.TotalSeconds * float Diagnostics.Stopwatch.Frequency)
            let loaded = loadedLazyKdTrees.ToArray() |> Array.filter (fun e -> e.Value.Bytes > 0L)
            Array.sortInPlaceBy (fun (e : Collections.Generic.KeyValuePair<string, LoadedKdTree>) -> e.Value.LastUse) loaded
            let mutable held = 0L
            for e in loaded do held <- held + e.Value.Bytes
            let mutable dropped = 0
            for e in loaded do
                if e.Key <> keep && (now - e.Value.LastUse > idleTicks || held > budgetBytes) then
                    if loadedLazyKdTrees.TryRemove e then
                        held <- held - e.Value.Bytes
                        dropped <- dropped + 1
            if dropped > 0 then
                Log.line "[KdTree] dropped %d loaded KdTrees; %d kept, %.0f MB" dropped (loaded.Length - dropped) (float held / 1048576.0))

    let private idleTimer =
        lazy (
            let tick _ =
                try evict ""
                with e -> Log.warn "[KdTree] dropping idle KdTrees failed: %s" e.Message
            new Threading.Timer(tick, null, TimeSpan.FromMinutes 1.0, TimeSpan.FromMinutes 1.0))

    let private loadLazyKdTree (kd : LazyKdTree) =
        let load () =
            Activity.track "kdtree" (fun () ->
                // the whole load is what a pick waits for: the tree file and the triangles
                let sw = Diagnostics.Stopwatch.StartNew()
                let tree = KdTrees.loadKdtree kd.kdtreePath
                let treeSeconds = sw.Elapsed.TotalSeconds
                let triangles = kd |> loadTriangles
                tree.KdIntersectionTree.ObjectSet <- triangles
                Log.line "loading kd tree: %s %.3f s (tree file %.3f s, triangles %.3f s)"
                    kd.kdtreePath sw.Elapsed.TotalSeconds treeSeconds (sw.Elapsed.TotalSeconds - treeSeconds)
                tree)
        let entry = loadedLazyKdTrees.GetOrAdd(kd.kdtreePath, fun _ -> LoadedKdTree(lazy (load ())))
        let tree =
            try entry.Tree.Value
            with _ ->
                // a failed load is not kept: the next pick tries again
                loadedLazyKdTrees.TryRemove(Collections.Generic.KeyValuePair(kd.kdtreePath, entry)) |> ignore
                reraise ()
        entry.LastUse <- Diagnostics.Stopwatch.GetTimestamp()
        if entry.Bytes = 0L then
            // first use after the load; two racing threads may both get here, which is harmless
            entry.Bytes <- max 1L (estimateBytes kd.kdtreePath tree)
            idleTimer.Force() |> ignore
            evict kd.kdtreePath
        tree

    /// Forgets every loaded lazy KdTree: after a surface is removed, or its KdTrees rebuilt.
    let clearLoaded () = loadedLazyKdTrees.Clear()

    /// Drops what is idle or over the budget now, instead of at the next load or timer tick.
    let evictLoaded () = evict ""

    /// The number of loaded lazy KdTrees in the store.
    let loadedCount () = loadedLazyKdTrees.Count

    /// What the store holds right now, for the memory readout (docs/MemoryStatus.md).
    /// `loading` are entries whose load has not finished yet (their size is still 0).
    /// A snapshot of the concurrent dictionary that never waits for a load or an eviction:
    /// loads run outside any lock and `evict` takes `evictLock`, not the dictionary's;
    /// `ToArray` holds the dictionary's own bucket locks only for the copy. The memory chip
    /// polls this from an HTTP thread while the update thread may be blocked. O(n) in the
    /// loaded trees.
    let stats () : KdTreeStoreStats =
        let mutable loaded = 0
        let mutable loading = 0
        let mutable bytes = 0L
        for e in loadedLazyKdTrees.ToArray() do
            let b = e.Value.Bytes
            if b > 0L then
                loaded <- loaded + 1
                bytes <- bytes + b
            else
                loading <- loading + 1
        { loaded = loaded; loading = loading; bytes = bytes; budgetBytes = budgetBytes }

    /// Lazy trees come from the process-wide store above and are not added to `cache`, so that
    /// dropping them from the store frees them; `cache` is passed through for the callers.
    let loadObjectSet (cache : HashMap<string, ConcreteKdIntersectionTree>) (lvl0Tree : Level0KdTree) =
        match lvl0Tree with
        | Aardvark.VRVis.Opc.KdTrees.InCoreKdTree kd ->
          kd.kdTree, cache
        | Aardvark.VRVis.Opc.KdTrees.LazyKdTree kd ->
            match kd.kdTree with
            | Some k -> k, cache
            | None -> loadLazyKdTree kd, cache

    let getTriangle (set : TriangleSet) (index : int) : Triangle3d =
        let pi = index * 3
        let pl = set.Position3dList
        Triangle3d(pl.[pi], pl.[pi+1], pl.[pi + 2])

    let isNotOversized (size) (triangle:Triangle3d) =      
      ((Vec.Distance(triangle.P0, triangle.P1) < size) && 
       (Vec.Distance(triangle.P0, triangle.P2) < size) &&
       (Vec.Distance(triangle.P1, triangle.P2) < size))

    let intersectKdTrees bb (hitObject : Surface) (cache : HashMap<string, ConcreteKdIntersectionTree>) (ray : FastRay3d) (kdTreeMap: HashMap<Box3d, KdTrees.Level0KdTree>) = 

        let kdtree, c = kdTreeMap |> HashMap.find bb |> loadObjectSet cache
        if isNull kdtree.KdIntersectionTree.ObjectSet then
            Log.warn "object set null"

        let kdi = kdtree.KdIntersectionTree 
        let mutable hit = ObjectRayHit.MaxRange
                        
        try
            let hitFilter = //true means being omitted
                fun (a:IIntersectableObjectSet) (b:int) _ _ -> 
                    let triangles = a :?> TriangleSet //TODO TO crashes if not encountering a triangleset
                    //b |> getTriangle triangles |> isNotOversized hitObject.triangleSize.value |> not // = tooBig       
                    false
            
            if PRo3D.Core.KdIntersection.intersect kdi ray null (Func<IIntersectableObjectSet,int,int, RayHit3d,bool>(hitFilter)) 0.0 Double.MaxValue &hit then              
                let info = hit.GetIntersectionRayHitInfo()
                Some (hit, hitObject),c
            else            
                None,c
        with 
          | e -> 
            Log.error "[DebugKdtrees] error in kdtree intersection" 
            Log.error "%A" e
            None,c

/// Result of a KdTree intersection, including patch identification info
/// needed for attribute extraction.
type KdTreeHitInfo = {
    hit       : ObjectRayHit
    surface   : Surface
    /// Bounding box key identifying which Level0KdTree (patch) was hit
    hitBBox   : Box3d
    /// The SgSurface that was hit (provides access to picking kdtrees and dataSource/PatchHierarchies)
    sgSurface : SgSurface
}

module SurfaceIntersection =

    /// OPC space (the space of the KdTree boxes and of `LazyKdTree.affine`'s output) to
    /// world space, for one surface: the rendered placement (`SurfaceTransformations.compose`).
    /// Picking places its boxes with its forward and takes the ray into the KdTree's space with
    /// its backward, so a query that walks the patch grids directly puts the surface where
    /// picking finds it and where it is drawn.
    let surfaceTrafo
        (surf           : Surface)
        (refSys         : ReferenceSystem)
        (observedSystem : Option<SpiceReferenceSystem>)
        (observerSystem : Option<ObserverSystem>) =

        let observedSystem, observerSystem =
            match observedSystem, observerSystem with
            | Some observed, Some observer -> Some observed, Some observer
            | _ -> None, None

        let fullTrafo = TransformationApp.fullTrafo' surf.transformation refSys observedSystem observerSystem
        SurfaceTransformations.compose surf.transformation.flipZ surf.transformation.isSketchFab fullTrafo surf.preTransform

    /// Ray parameter where the ray enters the box (slab test); negative when the origin is
    /// inside or the box lies behind. Only orders boxes the ray is known to hit.
    let private rayEntryT (ray : Ray3d) (b : Box3d) : float =
        let slab (o : float) (d : float) (lo : float) (hi : float) =
            if d = 0.0 then (if o >= lo && o <= hi then -infinity else infinity)
            else min ((lo - o) / d) ((hi - o) / d)
        let o = ray.Origin
        let d = ray.Direction
        max (slab o.X d.X b.Min.X b.Max.X) (max (slab o.Y d.Y b.Min.Y b.Max.Y) (slab o.Z d.Z b.Min.Z b.Max.Z))

    /// The nearest hit of the ray on each surface `filterSurface` accepts (at most one per
    /// surface), and the updated KdTree cache. Shared by `doKdTreeIntersection` (picking: the
    /// highest priority wins) and `doKdTreeIntersectionNearest` (occlusion: the nearest wins).
    let private hitsPerSurface
        (m             : SurfaceModel)
        (refSys        : ReferenceSystem)
        (observedSystem : SurfaceId -> Option<SpiceReferenceSystem>)
        (observerSystem : Option<ObserverSystem>)
        (r             : FastRay3d) 
        (filterSurface : Guid -> Leaf -> SgSurface -> bool) 
        (loadedKdTrees : HashMap<string, ConcreteKdIntersectionTree>)
        (verboseLogging : bool)
        : list<KdTreeHitInfo> * HashMap<_,_> =

        let mutable loadedKdTrees = loadedKdTrees
        let activeSgSurfaces =
            m.surfaces.flat
            |> HashMap.toList
            |> List.choose (fun (id,leaf) ->
                match m.sgSurfaces |> HashMap.tryFind id with
                | Some s ->
                    if filterSurface id leaf s then Some (s, leaf)
                    else None
                | _ -> None
            )

        let hits =
            activeSgSurfaces
            |> List.map (fun (d, leaf) -> d, d.picking, Leaf.toSurface leaf)
            |> List.choose (fun (sgSurf, p, surf) ->
                match p with
                | Picking.NoPicking -> None
                | Picking.KdTree kd ->
                    if kd.IsEmpty then Log.error "no kdtree loaded for %s" surf.name; None
                    else
                        // once per surface, not per box: the same for every patch. Boxes and ray
                        // come from one trafo - the rendered one - so they are inverse to each
                        // other and to what is drawn (they were composed apart, and with flip Z
                        // the boxes were placed where the surface is not).
                        let surfaceTrafo = surfaceTrafo surf refSys (observedSystem surf.guid) observerSystem
                        let trafo = surfaceTrafo.Forward
                        let localRay = r.Ray.Transformed(surfaceTrafo.Backward) |> FastRay3d

                        // the boxes the ray hits, front to back by where it enters them
                        let hitBoxes =
                            kd
                            |> HashMap.toArray
                            |> Array.choose (fun (key, _) ->
                                let worldBox = key.Transformed(trafo)
                                let mutable t = 0.0
                                if worldBox.Intersects(r.Ray, &t) then Some (rayEntryT r.Ray worldBox, key)
                                else None)
                            |> Array.sortBy fst
                        // Intersect front to back and stop once the nearest hit lies before the
                        // next box's entry: no later box can hold a nearer hit, so its KdTree
                        // need not be loaded. Same result as testing every box, but a ray
                        // through a body no longer loads the patches on its far side, which
                        // thrashed the KdTree budget during Image Search (each lazy load is
                        // a whole patch from disk). Localray and ray share the parameter t.
                        let mutable closestHit : Option<KdTreeHitInfo> = None
                        let mutable i = 0
                        while i < hitBoxes.Length
                              && (match closestHit with
                                  | Some best -> best.hit.RayHit.T >= fst hitBoxes.[i]
                                  | None -> true) do
                            let key = snd hitBoxes.[i]
                            if verboseLogging then Log.startTimed "intersection: %s; pr: %f" surf.name surf.priority.value
                            let hit, c =
                                kd |> DebugKdTreesX.intersectKdTrees key surf loadedKdTrees localRay
                            if verboseLogging then Log.stop()
                            loadedKdTrees <- c
                            match hit, closestHit with
                            | Some (h, _), Some best when best.hit.RayHit.T <= h.RayHit.T -> ()
                            | Some (h, s), _ ->
                                closestHit <- Some { hit = h; surface = s; hitBBox = key; sgSurface = sgSurf }
                            | None, _ -> ()
                            i <- i + 1

                        closestHit
                | Picking.PickMesh pm -> Log.error "no kdtree loaded for %s" surf.name; None
            )

        hits, loadedKdTrees

    /// Picking: the nearest hit among the surfaces of the highest priority that is hit at all.
    let doKdTreeIntersection
        (m             : SurfaceModel)
        (refSys        : ReferenceSystem)
        (observedSystem : SurfaceId -> Option<SpiceReferenceSystem>)
        (observerSystem : Option<ObserverSystem>)
        (r             : FastRay3d) 
        (filterSurface : Guid -> Leaf -> SgSurface -> bool) 
        (loadedKdTrees : HashMap<string, ConcreteKdIntersectionTree>)
        (verboseLogging : bool)
        : option<KdTreeHitInfo> * HashMap<_,_> =

        let hits, loadedKdTrees =
            hitsPerSurface m refSys observedSystem observerSystem r filterSurface loadedKdTrees verboseLogging
        let best =
            hits
            |> List.groupBy(fun info -> info.surface.priority.value) |> List.sortByDescending fst
            |> List.tryHead
            |> Option.bind(fun (_,b) -> b |> List.sortBy (fun info -> info.hit.RayHit.T) |> List.tryHead)
        best, loadedKdTrees

    /// Occlusion: the nearest hit over all accepted surfaces, whatever their priority - a
    /// nearer low-priority surface still hides what is behind it. One pass over the surfaces.
    let doKdTreeIntersectionNearest
        (m             : SurfaceModel)
        (refSys        : ReferenceSystem)
        (observedSystem : SurfaceId -> Option<SpiceReferenceSystem>)
        (observerSystem : Option<ObserverSystem>)
        (r             : FastRay3d) 
        (filterSurface : Guid -> Leaf -> SgSurface -> bool) 
        (loadedKdTrees : HashMap<string, ConcreteKdIntersectionTree>)
        : option<KdTreeHitInfo> * HashMap<_,_> =

        let hits, loadedKdTrees =
            hitsPerSurface m refSys observedSystem observerSystem r filterSurface loadedKdTrees false
        let nearest =
            hits |> List.fold (fun (best : Option<KdTreeHitInfo>) h ->
                match best with
                | Some b when b.hit.RayHit.T <= h.hit.RayHit.T -> best
                | _ -> Some h) None
        nearest, loadedKdTrees

