module TriangleSetTests

open System.IO
open Expecto
open Aardvark.Base
open Aardvark.Geometry
open Aardvark.Data.Opc
open Aardvark.VRVis.Opc
open FSharp.Data.Adaptive
open OpcViewer.Base
open PRo3DCompability
open PRo3D.Core.Surface

/// The real-world cases below read one patch of the Dimorphos OPC from a
/// PRo3D.Resources.TestData checkout (PRO3D_TEST_DATA).
let private noOpcData =
    "OPC test data not available: set PRO3D_TEST_DATA to a PRo3D.Resources.TestData checkout (HERA/Dimorphos_opc/Dimorphos_DRACO1_DRACO2_Earth/Dimorphos)"

let private dimorphosPatch (patch : string) =
    let below (root : string) =
        Path.Combine(root, "g_01960mm_spc_dtm_dimo_0000n00000_v003_0_0", "Patches", patch,
                     "XYZ_Local.aara")
    TestUtils.Roots.dimorphosOpc None
    |> Option.map below
    |> Option.filter File.Exists

let private triangleCount (ts : TriangleSet) = ts.Position3dList.Count / 3

let private extractTriangles (ts : TriangleSet) =
    [| for i in 0 .. triangleCount ts - 1 do
        let pi = i * 3
        yield Triangle3d(ts.Position3dList.[pi], ts.Position3dList.[pi+1], ts.Position3dList.[pi+2]) |]

/// The List/Seq implementations `DebugKdTreesX` had before the array rewrite, kept verbatim
/// as the reference the array versions must reproduce: KdTrees on disk store triangle
/// numbers into the object set `loadTriangles` builds, so its order may never change.
module private Legacy =
    let getInvalidIndices3f (positions : V3f[]) =
        positions |> List.ofArray |> List.mapi (fun i x -> if x.AnyNaN then Some i else None) |> List.choose id

    let getTriangleSet3f (vertices : V3f[]) =
        vertices
        |> Seq.map(fun x -> x.ToV3d())
        |> Seq.chunkBySize 3
        |> Seq.filter(fun x -> x.Length = 3)
        |> Seq.map(fun x -> Triangle3d x)
        |> Seq.filter(fun x -> (OpcViewer.Base.Picking.IntersectionController.triangleIsNan x |> not))
        |> Seq.toArray
        |> TriangleSet

    let getTriangleSet (indices : int[]) (vertices : V3d[]) =
        indices
        |> Seq.map(fun x -> vertices.[x])
        |> Seq.chunkBySize 3
        |> Seq.map(fun x -> Triangle3d(x))
        |> Seq.filter(fun x -> (OpcViewer.Base.Picking.IntersectionController.triangleIsNan x |> not))
        |> Seq.toArray
        |> TriangleSet

    /// `loadTriangles'` without the file read.
    let trianglesOfGrid (affine : Trafo3d) (size : V2i) (positions : V3f[]) =
        let invalidIndices = getInvalidIndices3f positions |> List.toArray
        let indices = PRo3DCSharp.ComputeIndexArray(size, invalidIndices)
        positions
        |> Array.map (fun x -> x.ToV3d() |> affine.Forward.TransformPos)
        |> getTriangleSet indices

/// A w x h grid on a wavy surface with NaN holes: a disc, a full row, a full column and a
/// scatter of single points. `nanFirst` makes vertex 0 NaN, which decides whether the
/// degenerate fillers of invalid quads survive.
let private holeyGrid (w : int) (h : int) (nanFirst : bool) =
    let positions =
        Array.init (w * h) (fun i ->
            let x = i % w
            let y = i / w
            let dx = float (x - w / 3)
            let dy = float (y - h / 2)
            let inDisc = dx * dx + dy * dy < float (min w h * min w h) / 64.0
            let inRow = y = h / 4
            let inColumn = x = (3 * w) / 4
            let scattered = (i * 7919) % 997 = 0
            if inDisc || inRow || inColumn || scattered then V3f.NaN
            else V3f(float32 x * 0.5f, float32 y * 0.5f, float32 (sin (float x * 0.1) * cos (float y * 0.07))))
    if nanFirst then positions.[0] <- V3f.NaN
    else positions.[0] <- V3f(0.0f, 0.0f, 0.0f)
    positions

/// A local-to-global patch trafo at planetary scale, like an OPC's `Local2Global`.
let private patchAffine =
    Trafo3d.RotationZInDegrees 33.0 * Trafo3d.RotationXInDegrees 12.0 * Trafo3d.Translation(3.39e6, -1.2e5, 7.7e4)

let private expectSameTriangles (actual : Triangle3d[]) (expected : TriangleSet) (label : string) =
    let expected = extractTriangles expected
    Expect.equal actual.Length expected.Length $"{label}: triangle count"
    let mutable firstDiff = -1
    let mutable i = 0
    while firstDiff < 0 && i < expected.Length do
        if actual.[i] <> expected.[i] then firstDiff <- i
        i <- i + 1
    Expect.equal firstDiff -1 $"{label}: first differing triangle (-1 = none)"

let tests () =
    Aardvark.Init()
    testList "TriangleSet" [

        test "getInvalidIndices3f matches legacy" {
            let positions = [|
                V3f(1.0f, 2.0f, 3.0f)
                V3f.NaN
                V3f(4.0f, 5.0f, 6.0f)
                V3f(System.Single.NaN, 0.0f, 0.0f)
                V3f(7.0f, 8.0f, 9.0f)
            |]

            let legacy = Legacy.getInvalidIndices3f positions
            let optimized = TriangleSet.getInvalidIndices3f positions

            Expect.equal (Array.ofList legacy) optimized "should produce same invalid indices"
        }

        test "getInvalidIndices3f empty on clean data" {
            let positions = [| V3f(1.0f, 2.0f, 3.0f); V3f(4.0f, 5.0f, 6.0f) |]
            let result = TriangleSet.getInvalidIndices3f positions
            Expect.equal result [||] "no invalid indices expected"
        }

        test "getInvalidIndices3f all NaN" {
            let positions = [| V3f.NaN; V3f.NaN; V3f.NaN |]
            let legacy = Legacy.getInvalidIndices3f positions
            let optimized = TriangleSet.getInvalidIndices3f positions
            Expect.equal (Array.ofList legacy) optimized "all should be invalid"
        }

        test "getTriangleSet matches legacy" {
            let vertices = [|
                V3d(0.0, 0.0, 0.0)
                V3d(1.0, 0.0, 0.0)
                V3d(0.0, 1.0, 0.0)
                V3d(2.0, 0.0, 0.0)
                V3d(3.0, 0.0, 0.0)
                V3d(2.0, 1.0, 0.0)
            |]
            let indices = [| 0; 1; 2; 3; 4; 5 |]

            let legacy = Legacy.getTriangleSet indices vertices
            let optimized = TriangleSet.getTriangleSet indices vertices

            let legacyTris = extractTriangles legacy
            let optimizedTris = extractTriangles optimized
            Expect.equal optimizedTris.Length legacyTris.Length "same triangle count"
            for i in 0 .. legacyTris.Length - 1 do
                Expect.equal optimizedTris.[i] legacyTris.[i] (sprintf "triangle %d should match" i)
        }

        test "getTriangleSet filters NaN triangles" {
            let vertices = [|
                V3d(0.0, 0.0, 0.0); V3d(1.0, 0.0, 0.0); V3d(0.0, 1.0, 0.0) // valid
                V3d.NaN;             V3d(1.0, 0.0, 0.0); V3d(0.0, 1.0, 0.0) // invalid
                V3d(2.0, 0.0, 0.0); V3d(3.0, 0.0, 0.0); V3d(2.0, 1.0, 0.0) // valid
            |]
            let indices = [| 0; 1; 2; 3; 4; 5; 6; 7; 8 |]

            let legacy = Legacy.getTriangleSet indices vertices
            let optimized = TriangleSet.getTriangleSet indices vertices

            let legacyTris = extractTriangles legacy
            let optimizedTris = extractTriangles optimized
            Expect.equal optimizedTris.Length 2 "should have 2 valid triangles"
            Expect.equal optimizedTris.Length legacyTris.Length "same count as legacy"
        }

        test "getTriangleSet3f matches legacy" {
            let vertices = [|
                V3f(0.0f, 0.0f, 0.0f); V3f(1.0f, 0.0f, 0.0f); V3f(0.0f, 1.0f, 0.0f)
                V3f.NaN;               V3f(1.0f, 0.0f, 0.0f); V3f(0.0f, 1.0f, 0.0f)
                V3f(2.0f, 0.0f, 0.0f); V3f(3.0f, 0.0f, 0.0f); V3f(2.0f, 1.0f, 0.0f)
            |]

            let legacy = Legacy.getTriangleSet3f vertices
            let optimized = TriangleSet.getTriangleSet3f vertices

            let legacyTris = extractTriangles legacy
            let optimizedTris = extractTriangles optimized
            Expect.equal optimizedTris.Length legacyTris.Length "same triangle count"
            for i in 0 .. legacyTris.Length - 1 do
                Expect.equal optimizedTris.[i] legacyTris.[i] (sprintf "triangle %d should match" i)
        }

        // Real-world test: loads XYZ_Local.aara from a patch and runs both legacy
        // and optimized paths through the full pipeline:
        //   Aara.fromFile<V3f> → getInvalidIndices3f → ComputeIndexArray → map V3f→V3d → getTriangleSet
        // This was the hot path in DebugKdTreesX.loadTriangles' before TriangleSet.ofGrid.
        // Patch 0_0_1 has ~2M triangles — a meaningful size for correctness and perf comparison.
        test "real-world loadTriangles pipeline matches legacy" {
            let araPath =
                match dimorphosPatch "0_0_1" with
                | Some path -> path
                | None -> skiptest noOpcData

            let positions = araPath |> Aara.fromFile<V3f>
            let size = positions.Size.XY.ToV2i()
            let affine = Trafo3d.Identity
            let sw = System.Diagnostics.Stopwatch()

            // legacy path
            sw.Restart()
            let legacyInvalids = Legacy.getInvalidIndices3f positions.Data |> List.toArray
            let legacyInvalidsMs = sw.Elapsed.TotalMilliseconds

            let legacyIndices = PRo3DCSharp.ComputeIndexArray(size, legacyInvalids)
            let vertices = positions.Data |> Array.map (fun x -> x.ToV3d() |> affine.Forward.TransformPos)

            sw.Restart()
            let legacySet = Legacy.getTriangleSet legacyIndices vertices
            let legacyTriSetMs = sw.Elapsed.TotalMilliseconds

            // optimized path
            sw.Restart()
            let optInvalids = TriangleSet.getInvalidIndices3f positions.Data
            let optInvalidsMs = sw.Elapsed.TotalMilliseconds

            let optIndices = PRo3DCSharp.ComputeIndexArray(size, optInvalids)

            sw.Restart()
            let optSet = TriangleSet.getTriangleSet optIndices vertices
            let optTriSetMs = sw.Elapsed.TotalMilliseconds

            Log.line "[Test] getInvalidIndices3f: legacy=%.2fms optimized=%.2fms (%.1fx)" legacyInvalidsMs optInvalidsMs (legacyInvalidsMs / optInvalidsMs)
            Log.line "[Test] getTriangleSet:      legacy=%.2fms optimized=%.2fms (%.1fx)" legacyTriSetMs optTriSetMs (legacyTriSetMs / optTriSetMs)

            Expect.equal optInvalids.Length legacyInvalids.Length "same number of invalid indices"
            Expect.equal optInvalids legacyInvalids "invalid indices should match"
            Expect.equal (triangleCount optSet) (triangleCount legacySet) "same triangle count"

            // spot check first, middle, last triangles
            let checkTriangle label i =
                let pi = i * 3
                let lt = Triangle3d(legacySet.Position3dList.[pi], legacySet.Position3dList.[pi+1], legacySet.Position3dList.[pi+2])
                let ot = Triangle3d(optSet.Position3dList.[pi], optSet.Position3dList.[pi+1], optSet.Position3dList.[pi+2])
                Expect.equal ot lt (sprintf "%s triangle %d should match" label i)

            checkTriangle "first" 0
            checkTriangle "middle" (triangleCount optSet / 2)
            checkTriangle "last" (triangleCount optSet - 1)

            Log.line "[Test] real-world: %d positions, %d invalids, %d triangles" positions.Data.Length optInvalids.Length (triangleCount optSet)
        }

        test "computeGridIndices skips quads with NaN vertices" {
            // 3x3 grid with one NaN vertex at position 4 (center)
            //  0--1--2
            //  |  |  |
            //  3--4--5    (4 = NaN)
            //  |  |  |
            //  6--7--8
            let positions = [|
                V3f(0.0f, 0.0f, 0.0f); V3f(1.0f, 0.0f, 0.0f); V3f(2.0f, 0.0f, 0.0f)
                V3f(0.0f, 1.0f, 0.0f); V3f.NaN;                V3f(2.0f, 1.0f, 0.0f)
                V3f(0.0f, 2.0f, 0.0f); V3f(1.0f, 2.0f, 0.0f); V3f(2.0f, 2.0f, 0.0f)
            |]
            let size = V2i(3, 3)

            let indices = TriangleSet.computeGridIndices size positions

            // all 4 quads touch center NaN vertex → 0 indices emitted
            Expect.equal indices.Length 0 "all quads touch NaN center, no indices"
        }

        test "computeGridIndices correct on partially invalid grid" {
            // 4x2 grid, vertex 1 is NaN
            //  0--1--2--3
            //  |  |  |  |
            //  4--5--6--7
            let positions = [|
                V3f(0.0f, 0.0f, 0.0f); V3f.NaN;                V3f(2.0f, 0.0f, 0.0f); V3f(3.0f, 0.0f, 0.0f)
                V3f(0.0f, 1.0f, 0.0f); V3f(1.0f, 1.0f, 0.0f); V3f(2.0f, 1.0f, 0.0f); V3f(3.0f, 1.0f, 0.0f)
            |]
            let size = V2i(4, 2)

            let indices = TriangleSet.computeGridIndices size positions

            // quad(0,0): 0,4,1,5 → touches 1 (NaN) → skip
            // quad(1,0): 1,5,2,6 → touches 1 (NaN) → skip
            // quad(2,0): 2,6,3,7 → all valid → 6 indices
            Expect.equal indices.Length 6 "only 1 valid quad"
            // check the indices: tri1 = 2,6,3  tri2 = 3,6,7
            Expect.equal indices.[0] 2 "a"
            Expect.equal indices.[1] 6 "b"
            Expect.equal indices.[2] 3 "c"
            Expect.equal indices.[3] 3 "d"
            Expect.equal indices.[4] 6 "e"
            Expect.equal indices.[5] 7 "f"
        }

        test "quad mapping matches the kd-tree triangle order when vertex 0 is valid" {
            // The kd-tree object set that hit.SetObject.Index refers to is built by
            // DebugKdTreesX.loadTriangles' = ComputeIndexArray + getTriangleSet. That path
            // does NOT compact: an invalid quad leaves six zero indices, so it becomes the
            // degenerate triangle (v0, v0, v0) - which survives the NaN filter whenever v0
            // itself is valid. So the mapping used to look up per-vertex attributes must
            // follow that numbering, not a compacted one.
            //
            // 4x2 grid, vertex 1 NaN, vertex 0 VALID:
            //  0--X--2--3        quad(0,0) and quad(1,0) touch the NaN,
            //  |  |  |  |        quad(2,0) is valid
            //  4--5--6--7
            let positions = [|
                V3f(0.0f, 0.0f, 0.0f); V3f.NaN;                V3f(2.0f, 0.0f, 0.0f); V3f(3.0f, 0.0f, 0.0f)
                V3f(0.0f, 1.0f, 0.0f); V3f(1.0f, 1.0f, 0.0f); V3f(2.0f, 1.0f, 0.0f); V3f(3.0f, 1.0f, 0.0f)
            |]
            let size = V2i(4, 2)
            let vertices = positions |> Array.map (fun p -> p.ToV3d())

            let invalids = Legacy.getInvalidIndices3f positions |> List.toArray
            let kdTriangles = Legacy.getTriangleSet (PRo3DCSharp.ComputeIndexArray(size, invalids)) vertices
            let kdCount = triangleCount kdTriangles
            Expect.equal kdCount 6 "the two degenerate quads survive because vertex 0 is valid"

            let mapping : PatchTriangleGrid =
                { gridSize = size; quadStart = TriangleSet.computeTriangleQuadStarts size positions }

            Expect.equal mapping.TriangleCount kdCount
                "mapping must cover exactly the triangles the kd-tree holds"

            // every non-degenerate kd-tree triangle must map back to its own three corners
            let tris = extractTriangles kdTriangles
            let mutable realTriangles = 0
            for i in 0 .. kdCount - 1 do
                let t = tris.[i]
                let degenerate = t.P0 = t.P1 && t.P1 = t.P2
                match mapping.TryGetTriangleIndices i, degenerate with
                | None, true -> ()   // degenerate filler carries no grid position
                | Some g, false ->
                    realTriangles <- realTriangles + 1
                    Expect.equal vertices.[g.[0]] t.P0 $"triangle {i} P0"
                    Expect.equal vertices.[g.[1]] t.P1 $"triangle {i} P1"
                    Expect.equal vertices.[g.[2]] t.P2 $"triangle {i} P2"
                | None, false -> failtest $"no grid indices for real triangle {i}"
                | Some _, true -> failtest $"degenerate filler triangle {i} was given grid indices"
            Expect.equal realTriangles 2 "one valid quad = two real triangles"
        }

        test "quad mapping skips invalid quads when vertex 0 is NaN" {
            // Mirror case: with vertex 0 NaN the degenerate fillers are NaN too and get
            // filtered, so the kd-tree holds only the valid quads' triangles.
            let positions = [|
                V3f.NaN;               V3f(1.0f, 0.0f, 0.0f); V3f(2.0f, 0.0f, 0.0f); V3f(3.0f, 0.0f, 0.0f)
                V3f(0.0f, 1.0f, 0.0f); V3f(1.0f, 1.0f, 0.0f); V3f(2.0f, 1.0f, 0.0f); V3f(3.0f, 1.0f, 0.0f)
            |]
            let size = V2i(4, 2)
            let vertices = positions |> Array.map (fun p -> p.ToV3d())

            let invalids = Legacy.getInvalidIndices3f positions |> List.toArray
            let kdTriangles = Legacy.getTriangleSet (PRo3DCSharp.ComputeIndexArray(size, invalids)) vertices
            let kdCount = triangleCount kdTriangles
            Expect.equal kdCount 4 "quad(0,0) drops; quad(1,0) and quad(2,0) survive"

            let mapping : PatchTriangleGrid =
                { gridSize = size; quadStart = TriangleSet.computeTriangleQuadStarts size positions }
            Expect.equal mapping.TriangleCount kdCount "mapping must match the compacted order"

            let tris = extractTriangles kdTriangles
            for i in 0 .. kdCount - 1 do
                match mapping.TryGetTriangleIndices i with
                | None -> failtest $"no grid indices for triangle {i}"
                | Some g ->
                    Expect.equal vertices.[g.[0]] tris.[i].P0 $"triangle {i} P0"
                    Expect.equal vertices.[g.[1]] tris.[i].P1 $"triangle {i} P1"
                    Expect.equal vertices.[g.[2]] tris.[i].P2 $"triangle {i} P2"
        }

        test "computeGridIndices matches legacy on clean grid" {
            // 3x2 grid, no NaN → 2 quads → 4 triangles
            let positions = [|
                V3f(0.0f, 0.0f, 0.0f); V3f(1.0f, 0.0f, 0.0f); V3f(2.0f, 0.0f, 0.0f)
                V3f(0.0f, 1.0f, 0.0f); V3f(1.0f, 1.0f, 0.0f); V3f(2.0f, 1.0f, 0.0f)
            |]
            let size = V2i(3, 2)

            let legacyInvalids = Legacy.getInvalidIndices3f positions |> List.toArray
            let legacyIndices = PRo3DCSharp.ComputeIndexArray(size, legacyInvalids)

            let newIndices = TriangleSet.computeGridIndices size positions

            // legacy pads with zeros for the full allocation, new only emits valid
            // but the actual index values for valid quads should match
            Expect.equal newIndices.Length 12 "2 quads * 6 indices"
            // compare index-by-index
            for i in 0 .. newIndices.Length - 1 do
                Expect.equal newIndices.[i] legacyIndices.[i] (sprintf "index %d should match" i)
        }

        test "real-world computeGridIndices vs legacy pipeline" {
            let araPath =
                match dimorphosPatch "0_0_1" with
                | Some path -> path
                | None -> skiptest noOpcData

            let positions = araPath |> Aara.fromFile<V3f>
            let size = positions.Size.XY.ToV2i()
            let affine = Trafo3d.Identity
            let sw = System.Diagnostics.Stopwatch()

            // legacy pipeline: getInvalidIndices3f → ComputeIndexArray → getTriangleSet
            sw.Restart()
            let legacyInvalids = Legacy.getInvalidIndices3f positions.Data |> List.toArray
            let legacyIndices = PRo3DCSharp.ComputeIndexArray(size, legacyInvalids)
            let legacyPipelineMs = sw.Elapsed.TotalMilliseconds

            let vertices = positions.Data |> Array.map (fun x -> x.ToV3d() |> affine.Forward.TransformPos)

            sw.Restart()
            let legacySet = Legacy.getTriangleSet legacyIndices vertices
            let legacyTriSetMs = sw.Elapsed.TotalMilliseconds

            // new pipeline: computeGridIndices → getTriangleSet
            sw.Restart()
            let newIndices = TriangleSet.computeGridIndices size positions.Data
            let newPipelineMs = sw.Elapsed.TotalMilliseconds

            sw.Restart()
            let newSet = TriangleSet.getTriangleSet newIndices vertices
            let newTriSetMs = sw.Elapsed.TotalMilliseconds

            Log.line "[Test] index computation:  legacy=%.2fms (invalids+ComputeIndexArray) new=%.2fms (computeGridIndices) (%.1fx)" legacyPipelineMs newPipelineMs (legacyPipelineMs / newPipelineMs)
            Log.line "[Test] triangle building:  legacy=%.2fms new=%.2fms (%.1fx)" legacyTriSetMs newTriSetMs (legacyTriSetMs / newTriSetMs)
            Log.line "[Test] total:              legacy=%.2fms new=%.2fms (%.1fx)" (legacyPipelineMs + legacyTriSetMs) (newPipelineMs + newTriSetMs) ((legacyPipelineMs + legacyTriSetMs) / (newPipelineMs + newTriSetMs))
            Log.line "[Test] legacy indices: %d (padded), new indices: %d (compact)" legacyIndices.Length newIndices.Length

            Expect.equal (triangleCount newSet) (triangleCount legacySet) "same triangle count"

            // spot check triangles
            let legacyTris = extractTriangles legacySet
            let newTris = extractTriangles newSet
            Expect.equal newTris.[0] legacyTris.[0] "first triangle"
            Expect.equal newTris.[newTris.Length / 2] legacyTris.[legacyTris.Length / 2] "middle triangle"
            Expect.equal newTris.[newTris.Length - 1] legacyTris.[legacyTris.Length - 1] "last triangle"

            Log.line "[Test] %d triangles match across legacy and new pipeline" (triangleCount newSet)
        }

        test "getTriangleSet handles incomplete trailing chunk" {
            let vertices = [|
                V3d(0.0, 0.0, 0.0); V3d(1.0, 0.0, 0.0); V3d(0.0, 1.0, 0.0)
                V3d(2.0, 0.0, 0.0); V3d(3.0, 0.0, 0.0) // only 2 vertices - incomplete
            |]
            let indices = [| 0; 1; 2; 3; 4 |]

            let optimized = TriangleSet.getTriangleSet indices vertices
            let tris = extractTriangles optimized
            Expect.equal tris.Length 1 "incomplete chunk should be dropped"
        }

        // ofGrid is what loadTriangles' builds a KdTree's object set with. A KdTree on disk
        // stores triangle numbers into that set, so ofGrid must give the legacy triangles in
        // the legacy order - including the degenerate fillers of invalid quads.
        test "ofGrid matches the legacy loadTriangles pipeline on a grid with NaN holes" {
            for (w, h) in [ (2, 2); (3, 5); (17, 11); (64, 48) ] do
                for nanFirst in [ false; true ] do
                    for affine in [ Trafo3d.Identity; patchAffine ] do
                        let positions = holeyGrid w h nanFirst
                        let size = V2i(w, h)
                        expectSameTriangles
                            (TriangleSet.ofGrid affine size positions |> extractTriangles)
                            (Legacy.trianglesOfGrid affine size positions)
                            $"{w}x{h} nanFirst={nanFirst} identity={affine = Trafo3d.Identity}"
        }

        test "ofGrid keeps fillers only when vertex 0 is valid" {
            // 3x2 grid, vertex 4 NaN: both quads are invalid
            let positions = [|
                V3f(1.0f, 2.0f, 3.0f); V3f(1.0f, 0.0f, 0.0f); V3f(2.0f, 0.0f, 0.0f)
                V3f(0.0f, 1.0f, 0.0f); V3f.NaN;               V3f(2.0f, 1.0f, 0.0f)
            |]
            let filler = V3d(1.0, 2.0, 3.0)
            let kept = TriangleSet.ofGrid Trafo3d.Identity (V2i(3, 2)) positions |> extractTriangles
            Expect.equal kept (Array.replicate 4 (Triangle3d(filler, filler, filler))) "two fillers per invalid quad"
            positions.[0] <- V3f.NaN
            Expect.isEmpty (TriangleSet.ofGrid Trafo3d.Identity (V2i(3, 2)) positions |> extractTriangles) "fillers are NaN themselves"
        }

        test "ofGrid of a grid without quads is empty" {
            Expect.isEmpty (TriangleSet.ofGrid Trafo3d.Identity (V2i(1, 4)) (Array.replicate 4 V3f.Zero) |> extractTriangles) "one column"
            Expect.isEmpty (TriangleSet.ofGrid Trafo3d.Identity (V2i(0, 0)) [||] |> extractTriangles) "empty"
        }

        // A patch-sized grid (1024 x 1024 = about 1M points, the size of one OPC patch) through
        // both pipelines: equality on the full set, and the timing of each.
        test "ofGrid matches and outpaces the legacy pipeline on a patch-sized grid" {
            let w, h = 1024, 1024
            let positions = holeyGrid w h false
            let size = V2i(w, h)
            let sw = System.Diagnostics.Stopwatch.StartNew()
            let legacy = Legacy.trianglesOfGrid patchAffine size positions
            let legacyMs = sw.Elapsed.TotalMilliseconds
            sw.Restart()
            let set = TriangleSet.ofGrid patchAffine size positions
            let ofGridMs = sw.Elapsed.TotalMilliseconds
            Log.line "[Test] %dx%d grid, %d triangles: legacy %.0f ms, ofGrid %.0f ms (%.1fx)"
                w h (triangleCount set) legacyMs ofGridMs (legacyMs / ofGridMs)
            expectSameTriangles (extractTriangles set) legacy "1024x1024"
            Expect.equal set.ObjectCount (triangleCount set) "ObjectCount sees every triangle"
        }

        // The KdTrees on disk number triangles of their own leaf patch's grid, in ofGrid's
        // order: a ray aimed at triangle i of the object set loadTriangles' builds hits
        // triangle i. Also pins that the lazy trees of an OPC, although their files share the
        // root patch's folder, each read a different positions file - so there is no triangle
        // set to share between them.
        test "lazy KdTrees on disk hit the ofGrid triangle they are aimed at" {
            let root =
                match TestUtils.Roots.dimorphosOpc None with
                | Some r -> r
                | None -> skiptest noOpcData
            let serializer = PRo3D.Base.Serialization.binarySerializer
            let lazyTrees =
                Directory.GetDirectories root
                |> Array.collect (fun dir ->
                    let h = PatchHierarchy.load serializer.Pickle serializer.UnPickle (OpcPaths.OpcPaths dir)
                    KdTrees.loadKdTrees h Trafo3d.Identity ViewerModality.XYZ serializer false true DebugKdTreesX.loadTriangles' false
                    |> HashMap.toArray
                    |> Array.choose (fun (_, l) ->
                        match l with
                        | Aardvark.VRVis.Opc.KdTrees.LazyKdTree kd -> Some (l, kd)
                        | _ -> None))
            Expect.isGreaterThan lazyTrees.Length 1 "the OPC has several lazy KdTrees"

            let distinctPositions =
                lazyTrees |> Array.map (fun (_, kd) -> Path.GetFullPath kd.objectSetPath) |> Array.distinct
            Log.line "[Test] %d lazy KdTrees, %d distinct positions files" lazyTrees.Length distinctPositions.Length
            Expect.equal distinctPositions.Length lazyTrees.Length "every lazy KdTree reads its own positions file"

            let noFilter = System.Func<IIntersectableObjectSet, int, int, RayHit3d, bool>(fun _ _ _ _ -> false)
            for (level0, kd) in lazyTrees do
                let tree, _ = DebugKdTreesX.loadObjectSet HashMap.empty level0
                let set = tree.KdIntersectionTree.ObjectSet :?> TriangleSet
                let count = triangleCount set
                let samples = 200
                let mutable aimed = 0
                let mutable hitAimed = 0
                for s in 0 .. samples - 1 do
                    let i = int (int64 s * int64 count / int64 samples)
                    let pi = i * 3
                    let t = Triangle3d(set.Position3dList.[pi], set.Position3dList.[pi + 1], set.Position3dList.[pi + 2])
                    let edge = max (Vec.distance t.P0 t.P1) (Vec.distance t.P0 t.P2)
                    if t.Area > 1e-12 * edge * edge && edge > 0.0 then
                        aimed <- aimed + 1
                        let n = t.Normal
                        let centroid = (t.P0 + t.P1 + t.P2) / 3.0
                        let ray = FastRay3d(Ray3d(centroid + n * (edge * 1e-3), -n))
                        let mutable hit = ObjectRayHit.MaxRange
                        if tree.KdIntersectionTree.Intersect(ray, null, noFilter, 0.0, System.Double.MaxValue, &hit)
                           && hit.SetObject.Index = i then
                            hitAimed <- hitAimed + 1
                Expect.isGreaterThan aimed (samples / 2) $"{kd.kdtreePath}: enough real triangles sampled"
                Expect.isGreaterThanOrEqual (float hitAimed) (0.98 * float aimed)
                    $"{kd.kdtreePath}: rays hit the triangle number they were aimed at ({hitAimed}/{aimed})"
        }
    ]
