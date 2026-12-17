/// Surface comparison on a real scene, for timing and memory (docs/SurfaceComparison.md).
/// Opt-in: it runs only when PRO3D_COMPARE_SCENE names a scene with at least two surfaces.
///
///   PRO3D_COMPARE_SCENE    the .pro3d scene
///   PRO3D_COMPARE_SURFACES "first;second" -- surface names (default: the scene's first two)
///   PRO3D_COMPARE_CENTRE   "x y z", the area centre in scene coordinates
///   PRO3D_COMPARE_RADIUS   metres (default 50)
///   PRO3D_COMPARE_MODE     "normal" (default) or "spherical"
///
/// Prints time, peak working set and distance statistics (vertex counts: the log); asserts only that
/// the comparison produced distances.
module PRo3D.Tests.SurfaceComparisonBenchmark

open System

open Aardvark.Base
open Aardvark.UI.Primitives
open FSharp.Data.Adaptive

open PRo3D
open PRo3D.Core
open PRo3D.Core.Surface
open PRo3D.Comparison
open PRo3D.Viewer

open PRo3D.Tests

// last, so nothing opened above shadows `test`
open Expecto

let private env (name : string) =
    match Environment.GetEnvironmentVariable name with
    | v when String.IsNullOrWhiteSpace v -> None
    | v -> Some v

let private workingSetMb () =
    float (Diagnostics.Process.GetCurrentProcess().WorkingSet64) / 1048576.0

let tests () =
    testList "surface comparison benchmark" [
        testCase "a scene's area, timed (opt-in: PRO3D_COMPARE_SCENE)" (fun () ->
            match env "PRO3D_COMPARE_SCENE", env "PRO3D_COMPARE_CENTRE", Render.context.Value with
            | None, _, _ | _, None, _ -> skiptest "PRO3D_COMPARE_SCENE / PRO3D_COMPARE_CENTRE not set"
            | _, _, None -> skiptest "no OpenGL runtime in this environment"
            | Some scene, Some centreText, Some _ ->
                let centre =
                    match centreText.Split([| ' '; ',' |], StringSplitOptions.RemoveEmptyEntries) |> Array.map float with
                    | [| x; y; z |] -> V3d(x, y, z)
                    | _ -> failtestf "PRO3D_COMPARE_CENTRE: expected \"x y z\", got %s" centreText
                let radius = env "PRO3D_COMPARE_RADIUS" |> Option.map float |> Option.defaultValue 50.0
                let mode =
                    match env "PRO3D_COMPARE_MODE" with
                    | Some "spherical" -> DistanceMode.Spherical
                    | _ -> DistanceMode.SurfaceNormal
                Startup.init ()
                let freshModel, update = Render.makeViewer ()
                let sw = Diagnostics.Stopwatch.StartNew()
                let m = update (freshModel ()) (ViewerAction.LoadScene scene)
                let names =
                    m.scene.surfacesModel.surfaces.flat
                    |> HashMap.toValueList
                    |> List.map (fun l -> (Leaf.toSurface l).name)
                printfn "[benchmark] scene loaded in %.1f s, %.0f MB, %d surfaces" sw.Elapsed.TotalSeconds (workingSetMb ()) names.Length
                let first, second =
                    match env "PRO3D_COMPARE_SURFACES" |> Option.map (fun s -> s.Split ';'), names with
                    | Some [| a; b |], _ -> a, b
                    | _, a :: b :: _ -> a, b
                    | _ -> failtest "the scene needs two surfaces"
                // written by the timer's thread, read here: a ref cell, updated under a lock
                let peak = ref (workingSetMb ())
                let sample _ = lock peak (fun () -> peak.Value <- max peak.Value (workingSetMb ()))
                use sampler = new Threading.Timer(sample, null, 0, 200)
                sw.Restart()
                let c msg = ViewerAction.ComparisonMessage msg
                let m =
                    [ c (SelectSurface1 first)
                      c (SelectSurface2 second)
                      c (SetDistanceMode mode)
                      c (UpdateDefaultAreaSize (Numeric.SetValue radius))
                      c (AddSelectionArea centre)
                      c UpdateAreaMeasurements ]
                    |> List.fold update m
                printfn "[benchmark] %A, radius %.1f: %.1f s, peak %.0f MB" mode radius sw.Elapsed.TotalSeconds peak.Value
                match m.scene.comparisonApp.areas |> HashMap.toValueList with
                | [ area ] ->
                    match area.statistics with
                    | Some s ->
                        let ds = s.distances |> List.toArray |> Array.sort
                        let q (p : float) = ds.[min (ds.Length - 1) (int (p * float ds.Length))]
                        printfn "[benchmark] distances: n %d, avg %.3f, min %.3f, p50 %.3f, p90 %.3f, max %.3f"
                            ds.Length s.avgDistance s.minDistance (q 0.5) (q 0.9) s.maxDistance
                        Expect.isNonEmpty ds "the area has distances"
                    | None -> failtest "no statistics: no ray hit both surfaces"
                | areas -> failtestf "expected one area, found %d" areas.Length)
    ]
