/// Opt-in: the whole STAC check (search -> sidecar download -> sidecar
/// parse -> SPICE pointing) against a live catalog, for a time window and a handful
/// of points on Didymos and Dimorphos. It answers "why does nothing project?" with
/// counts per instrument and per failure reason instead of one log line per image.
///
/// Its output contains catalog data (item times, counts, the kernel's file name):
/// do not paste it into public issues or pull requests.
///
/// Runs only with --stac-live; without it every case skips. Each setting is an
/// argument, else its environment variable, else asked on the console (a script,
/// without a console, fails instead).
///
///     --stac-url <api root>          PRO3D_STAC_URL
///     --stac-user <user>             PRO3D_STAC_USER      (neither: no sign-in)
///     --stac-password <password>     PRO3D_STAC_PASSWORD  (prefer the variable: a
///                                                          command line is visible
///                                                          to other processes)
///     --stac-kernel <meta-kernel.tm> PRO3D_STAC_KERNEL
///     --stac-from <YYYY-MM-DD>       PRO3D_STAC_FROM      (default 2026-11-01)
///     --stac-until <YYYY-MM-DD>      PRO3D_STAC_UNTIL     (default today, inclusive)
///
///     dotnet bin/Debug/net9.0/Tests.dll --stac-live --stac-url ... --stac-kernel ... --filter-test-list "STAC live projection"
///
/// See docs/StacImageSearch.md, Testing.
module StacProjectionLiveTest

open System
open System.IO
open System.Text.RegularExpressions
open System.Collections.Generic

open Expecto
open Aardvark.Base

open PRo3D.GIS
open PRo3D.ImageMapping
open PRo3D.Core

[<Literal>]
let flag = "--stac-live"

/// The default time window, UTC, both days inclusive.
let defaultFrom  = "2026-11-01"
let defaultUntil = DateTime.UtcNow.ToString("yyyy-MM-dd")

/// Arbitrary but spread out: the equator every 90 degrees, mid latitudes, the poles'
/// neighbourhood. Planetocentric east lon, lat, degrees.
let lonLats =
    [ 0.0, 0.0; 90.0, 0.0; 180.0, 0.0; -90.0, 0.0
      45.0, 45.0; -135.0, 45.0; 135.0, -45.0; -45.0, -45.0
      0.0, 80.0; 180.0, -80.0 ]

/// (SPICE body, body-fixed frame, mean radius in metres). A sphere stands in for
/// the shape model: the check asks only "is this point in the frame, above the
/// horizon", which a sphere of the right size answers well enough.
let bodies =
    [ "DIDYMOS",   "DIDYMOS_FIXED",   390.0
      "DIMORPHOS", "DIMORPHOS_FIXED",  75.0 ]

/// What the console session gave. In memory only; the password is never printed.
type Session =
    {
        url    : string
        header : Option<Net.Http.Headers.AuthenticationHeaderValue>
        kernel : string
        from   : DateTime
        until  : DateTime
    }

let mutable private session : Option<Session> = None

/// The options --stac-live takes a value for (Program.main strips them, with their
/// values, before Expecto sees the arguments).
let options =
    [ "--stac-url", "PRO3D_STAC_URL"
      "--stac-user", "PRO3D_STAC_USER"
      "--stac-password", "PRO3D_STAC_PASSWORD"
      "--stac-kernel", "PRO3D_STAC_KERNEL"
      "--stac-from", "PRO3D_STAC_FROM"
      "--stac-until", "PRO3D_STAC_UNTIL" ]

/// The arguments without --stac-live and the options above (and their values).
let withoutOwnArgs (args : array<string>) : array<string> =
    let isOption a = options |> List.exists (fun (o, _) -> o = a)
    let rec go (acc : list<string>) (rest : list<string>) =
        match rest with
        | [] -> List.rev acc
        | a :: v :: rest when isOption a && not (v.StartsWith "--") -> go acc rest
        | a :: rest when a = flag || isOption a -> go acc rest
        | a :: rest -> go (a :: acc) rest
    go [] (Array.toList args) |> Array.ofList

/// The option's value, else its environment variable's; None when neither is set.
let private setting (args : array<string>) (option : string) : Option<string> =
    let fromArgs =
        match Array.tryFindIndex ((=) option) args with
        // not the next option: `--stac-user --stac-kernel x` gives no user
        | Some i -> Array.tryItem (i + 1) args |> Option.filter (fun v -> not (v.StartsWith "--"))
        | None -> None
    let variable = options |> List.tryPick (fun (o, v) -> if o = option then Some v else None)
    match fromArgs, variable with
    | Some v, _ -> Some v
    | None, Some name -> Environment.GetEnvironmentVariable name |> Option.ofObj
    | None, None -> None
    |> Option.map (fun v -> v.Trim())
    |> Option.filter (fun v -> v <> "")

/// Asked on the console only for what no argument/variable gives (the password
/// masked); without a console (a script) a missing one fails instead.
let private ask (prompt : string) (masked : bool) : Option<string> =
    if Console.IsInputRedirected then None
    else
        printf "%s: " prompt
        let line =
            if not masked then Console.ReadLine()
            else
                let sb = Text.StringBuilder()
                let mutable fin = false
                while not fin do
                    let k = Console.ReadKey(true)
                    match k.Key with
                    | ConsoleKey.Enter -> fin <- true
                    | ConsoleKey.Backspace -> if sb.Length > 0 then sb.Length <- sb.Length - 1
                    | _ when not (Char.IsControl k.KeyChar) -> sb.Append k.KeyChar |> ignore
                    | _ -> ()
                printfn ""
                sb.ToString()
        line |> Option.ofObj |> Option.map (fun v -> v.Trim()) |> Option.filter (fun v -> v <> "")

/// Called by Program.main with --stac-live, before Expecto starts.
let configure (args : array<string>) =
    let required option =
        match setting args option |> Option.orElse (ask option (option = "--stac-password")) with
        | Some v -> v
        | None -> failwithf "%s is missing (or set %s)" option (options |> List.tryPick (fun (o, v) -> if o = option then Some v else None) |> Option.defaultValue "its variable")
    let url = required "--stac-url"
    let header =
        match setting args "--stac-user" with
        | None -> None
        | Some user ->
            if not (StacSearch.allowsCredentials url) then
                failwithf "refusing to send credentials to %s: https only (or a local catalog)" url
            Some (StacSearch.basicAuth user (Secret.create (required "--stac-password")))
    let kernel = required "--stac-kernel"
    let from, until =
        match StacSearch.parseTimeRange (setting args "--stac-from" |> Option.defaultValue defaultFrom)
                                        (setting args "--stac-until" |> Option.defaultValue defaultUntil) with
        | Ok (Some f, Some u) -> f, u
        | Ok _ -> failwith "--stac-from / --stac-until: give both days"
        | Result.Error e -> failwithf "--stac-from / --stac-until: %s" e
    printfn "== STAC live projection check: %s .. %s, kernel %s, %s ==" (from.ToString "yyyy-MM-dd") (until.ToString "yyyy-MM-dd")
        (Path.GetFileName kernel) (if header.IsSome then "signed in" else "no sign-in")
    session <- Some { url = url; header = header; kernel = kernel; from = from; until = until }

let private connect () : Session =
    match session with
    | None -> skiptestf "live only: run with %s" flag
    | Some s ->
        match (StacSearch.probe s.url s.header).Result with
        | ProbeOk -> s.header |> Option.iter (StacSearch.signIn s.url)
        | ProbeNeedsSignIn -> failtest "the catalog asks to sign in: give a user"
        | ProbeRejected -> failtest "the catalog refused the user / password"
        | ProbeFailed e -> failtestf "catalog not usable: %s" e
        if not (File.Exists s.kernel) then failtestf "meta-kernel not found: %s" s.kernel
        HeraSpiceTests.ensureKernelAt [ s.kernel ]
        s

/// Error texts carry times and ids; without them the same cause groups together.
let private reasonKey (e : string) =
    let e = Regex.Replace(e, @"\d{4}-\d{2}-\d{2}[T ][0-9:.]+Z?", "<time>")
    Regex.Replace(e, @"\d{5,}", "<n>")

type private Outcome =
    | Sees
    | NotVisible
    | Failed of string

/// Per (method, instrument, outcome): how many checks, and the item times seen.
type private Tally() =
    let counts = Dictionary<string * string * string, int * DateTime * DateTime>()
    member _.Add(methodName : string, instrument : string, outcome : string, time : DateTime) =
        let key = methodName, instrument, outcome
        match counts.TryGetValue key with
        | true, (n, lo, hi) -> counts.[key] <- (n + 1, min lo time, max hi time)
        | _ -> counts.[key] <- (1, time, time)
    member _.Count(predicate : string * string * string -> bool) =
        let mutable n = 0
        for KeyValue (k, (c, _, _)) in counts do
            if predicate k then n <- n + c
        n
    member _.Print() =
        let rows = counts |> Seq.sortBy (fun (KeyValue ((m, i, o), _)) -> m, i, o) |> Seq.toArray
        for KeyValue ((m, i, o), (n, lo, hi)) in rows do
            printfn "  %-22s %-12s %5d  [%s .. %s]  %s" m i n (lo.ToString "MM-dd HH:mm") (hi.ToString "MM-dd HH:mm") o

let private methods =
    [ ProjectionMethod.Spice; ProjectionMethod.SpiceAimed; ProjectionMethod.MbiAttitudeSpiceRange; ProjectionMethod.MbiBased ]

let private checkBody (body : string, frame : string, radius : float) =
    test (sprintf "%s: images in the window project onto it" body) {
        let s = connect ()
        let filter : StacSearch.Filter =
            { serverUrl = s.url; from = Some s.from; until = Some s.until
              // every incidence, only the scene body: the raw pointing check
              bounds = ImageFilter.bounds ImageFilter.initial; incidence = Range1d(0.0, 180.0); otherTargets = false }
        let onSphere (lonDeg : float) (latDeg : float) =
            let lon, lat = Conversion.RadiansFromDegrees lonDeg, Conversion.RadiansFromDegrees latDeg
            V3d(cos lat * cos lon, cos lat * sin lon, sin lat) * radius
        let tally = Tally()
        // a sidecar that does not parse fails every point and method alike: once per item
        let sidecarErrors = Dictionary<string, string * string>()
        let mutable listedTotal = 0
        let byFootprint = HashSet<string>()

        for (lon, lat) in lonLats do
            let p = onSphere lon lat
            let scene (m : ProjectionMethod) : StacSearch.Scene =
                { instruments = Map.empty; frame = frame; body = body; projectionMethod = m
                  point = p; normal = Some (Vec.normalize p) }
            match (StacSearch.listFor filter StacSearch.checkLimit (scene ProjectionMethod.Spice)).Result with
            | Result.Error e -> failtestf "search at (%g, %g) failed: %s" lon lat e
            | Ok l ->
                let items, matched, listing = l.items, l.items.Length, l.listing
                printfn "[%s] (%7.1f, %6.1f): %d listed %s" body lon lat matched (if listing = ByFootprint then "by footprint" else "WITHOUT footprint")
                listedTotal <- listedTotal + items.Length
                for item in items do
                    if listing = ByFootprint then byFootprint.Add item.id |> ignore
                    let mbi = (StacSearch.download item.id item.assets.mbi).Result
                    let _ =
                        match item.assets.imageMetadata with
                        | Some url -> (StacSearch.download item.id url).Result
                        | None -> Ok ""
                    let imagePath = StacSearch.localImagePath item.id item.assets
                    for m in methods do
                        let outcome =
                            match mbi with
                            | Result.Error e -> Failed ("download: " + e)
                            | Ok _ ->
                                match StacSearch.metrics (scene m) imagePath with
                                | Ok (Some _) -> Sees
                                | Ok None -> NotVisible
                                | Result.Error e -> Failed e
                        let outcome =
                            match outcome, mbi with
                            | Failed "no usable mbi sidecar", Ok mbiPath ->
                                // the parser's own reason, which metrics drops
                                let why =
                                    match InstrumentMetadata.Tiff_Mbi_Json.tryParseJsonForFile (Some (Path.GetFileName imagePath)) (File.ReadAllText mbiPath) with
                                    | Result.Error e -> e.Message
                                    | Ok _ -> "parses alone, but is not associated with the image (band file names?)"
                                sidecarErrors.[item.id] <- (item.instrument, why)
                                Failed ("no usable mbi sidecar: " + why)
                            | o, _ -> o
                        let text =
                            match outcome with
                            | Sees -> "SEES the point"
                            | NotVisible -> "point outside the frame / behind the horizon"
                            | Failed e -> "ERROR " + reasonKey e
                        tally.Add(string m, item.instrument, text, item.time)

        printfn ""
        // The search as the viewer runs it (Projection Method = Spice): the whole time
        // range listed, pre-checked from the catalog entries, sidecars only for the
        // hits. Timed, as this is what the user waits for per pick.
        let mutable searchResolved = 0
        for (lon, lat) in lonLats do
            let p = onSphere lon lat
            let scene : StacSearch.Scene =
                { instruments = Map.empty; frame = frame; body = body; projectionMethod = ProjectionMethod.Spice
                  point = p; normal = Some (Vec.normalize p) }
            let sw = Diagnostics.Stopwatch.StartNew()
            let listed = ref 0
            let checkedCount = ref 0
            let dropped = ref StacDropped.none
            let resolved = ref 0
            let report = function
                | StacSearch.Listed (_, matched, _, _) -> listed.Value <- matched
                | StacSearch.Checked (_, Some (Resolved _), _) -> checkedCount.Value <- checkedCount.Value + 1; resolved.Value <- resolved.Value + 1
                | StacSearch.Checked _ -> checkedCount.Value <- checkedCount.Value + 1
                | StacSearch.Preparing _ -> ()
            match (StacSearch.run filter StacSearch.listLimit scene (fun () -> false) report).Result with
            | Ok (Some d) -> dropped.Value <- d
            | Ok None -> ()
            | Result.Error e -> failtestf "search at (%g, %g) failed: %s" lon lat e
            searchResolved <- searchResolved + resolved.Value
            printfn "[%s] search (%7.1f, %6.1f): %5d listed, %4d downloaded+checked, %4d see the point, %5d no SPICE coverage, %4d other failures -- %.1f s"
                body lon lat listed.Value checkedCount.Value resolved.Value dropped.Value.noSpiceCoverage dropped.Value.count sw.Elapsed.TotalSeconds

        printfn ""
        printfn "[%s] %d checks per method over %d points (%d distinct items by footprint):" body listedTotal lonLats.Length byFootprint.Count
        tally.Print()
        if sidecarErrors.Count > 0 then
            printfn "[%s] %d items whose sidecar does not parse, by reason:" body sidecarErrors.Count
            for g in sidecarErrors.Values |> Seq.countBy id |> Seq.sortByDescending snd do
                let (instrument, why), n = g
                printfn "  %-12s %4d  %s" instrument n why
        printfn ""

        let isSpice m = m = string ProjectionMethod.Spice
        let seen = tally.Count(fun (m, _, o) -> isSpice m && o.StartsWith "SEES")
        let noCoverage = tally.Count(fun (m, _, o) -> isSpice m && StacSearch.isSpiceCoverage o)
        Expect.isGreaterThan listedTotal 0 (sprintf "the catalog lists %s images in the window" body)
        Expect.equal sidecarErrors.Count 0 "every listed item's mbi sidecar parses (reasons above)"
        Expect.equal noCoverage 0 (sprintf "no check fails for SPICE coverage with %s (see the times above)" (Path.GetFileName s.kernel))
        Expect.isGreaterThan seen 0 (sprintf "at least one image sees a %s point (Projection Method = Spice)" body)
        Expect.isGreaterThan searchResolved 0 (sprintf "the search (pre-check, Spice) finds images of %s" body)
    }

let tests () =
    testSequenced (testList "STAC live projection (interactive)" [ for b in bodies -> checkBody b ])
