module SurfacePickingTrafoTests

open System
open Expecto
open Aardvark.Base
open Aardvark.Geometry
open Aardvark.UI
open Aardvark.UI.Trafos
open FSharp.Data.Adaptive
open OpcViewer.Base
open PRo3D.Base
open PRo3D.Core
open PRo3D.Core.Surface

/// Picking must find a surface where it is drawn. The viewer draws a surface with
/// `Scale(1, 1, -1) * (fullTrafo * preTransform)` when Flip Z is on (`Trafo3d`'s `a * b` applies
/// `a` first) - spelled out here independently of `SurfaceTransformations.compose`, as the
/// ground truth. Picking used to compose its own trafos for Flip Z, placing the patch boxes
/// elsewhere than the surface, so rays aimed at the drawn surface missed it or skipped patches.
let private rendered (surface : Surface) (refSys : ReferenceSystem) =
    let fullTrafo = TransformationApp.fullTrafo' surface.transformation refSys None None
    if surface.transformation.flipZ then Trafo3d.Scale(1.0, 1.0, -1.0) * (fullTrafo * surface.preTransform)
    else fullTrafo * surface.preTransform

let private noData =
    "OPC test data not available: set PRO3D_TEST_DATA to a PRo3D.Resources.TestData checkout"

/// A surface model holding the test-data Dimorphos OPC, placed by `transformation`, with its
/// lazy KdTrees as the picking structure - what an import produces, without a GL context.
let private modelOf (root : string) (edit : Transformations -> Transformations) =
    let hierarchies = HeadlessPicking.loadHierarchies root
    let kdTrees = HeadlessPicking.loadKdTreeMap hierarchies
    let surface =
        let s = SurfaceUtils.mk SurfaceType.SurfaceOPC MeshLoaderType.Unkown 1000.0 root
        { s with transformation = edit s.transformation }
    let sgSurface : SgSurface =
        {
            surface      = surface.guid
            trafo        = TrafoController.initial
            globalBB     = kdTrees |> HashMap.toSeq |> Seq.map fst |> Box3d
            sceneGraph   = Aardvark.SceneGraph.SgFSharp.Sg.empty
            picking      = Picking.KdTree kdTrees
            opcScene     = None
            dataSource   = DataSource.OpcHierarchy hierarchies
            isObj        = false
            sgImportPath = surface.importPath
        }
    let flat = HashMap.single surface.guid (Leaf.Surfaces surface)
    let model =
        SurfaceModel.initSurfaceModel GroupsModel.initial.rootGroup flat None
        |> SurfaceModel.withSgSurfaces (HashMap.single surface.guid sgSurface)
    surface, kdTrees, model

/// Aims a ray at the drawn position of a few triangles of every patch and returns how many
/// picks land on the aimed point, of how many aimed.
let private pickDrawnTriangles (root : string) (edit : Transformations -> Transformations) =
    let refSys = ReferenceSystem.initial
    let surface, kdTrees, model = modelOf root edit
    let toWorld = rendered surface refSys
    let accept = fun (_ : Guid) (l : Leaf) (_ : SgSurface) -> l.active
    let mutable aimed = 0
    let mutable landed = 0
    for (_, level0) in HashMap.toSeq kdTrees do
        let tree, _ = DebugKdTreesX.loadObjectSet HashMap.empty level0
        let set = tree.KdIntersectionTree.ObjectSet :?> TriangleSet
        let count = set.Position3dList.Count / 3
        for s in 0 .. 4 do
            let t = DebugKdTreesX.getTriangle set (int (int64 (2 * s + 1) * int64 count / 10L))
            if t.Area > 0.0 then
                aimed <- aimed + 1
                let target = toWorld.Forward.TransformPos((t.P0 + t.P1 + t.P2) / 3.0)
                let normal = toWorld.Forward.TransformDir(t.Normal).Normalized
                let size = Vec.distance t.P0 t.P1
                let ray = FastRay3d(Ray3d(target + normal * (size * 0.01), -normal))
                match SurfaceIntersection.doKdTreeIntersection model refSys (fun _ -> None) None ray accept HashMap.empty false with
                | Some hit, _ when Vec.distance (ray.Ray.GetPointOnRay hit.hit.RayHit.T) target < size * 1e-3 ->
                    landed <- landed + 1
                | _ -> ()
    aimed, landed

let tests () =
    testList "Surface picking trafo" [
        for flipZ in [ false; true ] do
            test (sprintf "a pick lands where the surface is drawn (flip Z %b, moved and rotated)" flipZ) {
                let root =
                    match TestUtils.Roots.dimorphosOpc None with
                    | Some r -> r
                    | None -> skiptest noData
                HeadlessPicking.init ()
                let edit (t : Transformations) =
                    { t with
                        flipZ       = flipZ
                        translation = { t.translation with value = V3d(40.0, -25.0, 60.0) }
                        yaw         = { t.yaw with value = 25.0 } }
                let aimed, landed = pickDrawnTriangles root edit
                Expect.isGreaterThan aimed 10 "enough triangles aimed at"
                Expect.equal landed aimed "every pick lands on the drawn triangle it was aimed at"
            }
    ]
