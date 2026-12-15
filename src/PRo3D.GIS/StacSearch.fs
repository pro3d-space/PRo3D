namespace PRo3D.GIS

open System
open System.Globalization
open System.IO
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks

open Aardvark.Base
open PRo3D.Base
open PRo3D.Core
open PRo3D.SPICE
open PRo3D.ImageMapping

/// Live search of a STAC catalog (server from PRO3D_STAC_URL or the GIS tab) for instrument
/// images that contain a surface point, and fetching an item's files so the
/// projected-image library can load it. See docs/StacImageSearch.md.
///
/// The server narrows the catalog by footprint (a lon/lat polygon per item); the
/// footprints are coarse (about a dozen vertices), so every hit is checked locally
/// by projecting the point with the image's own pointing -- the same projector the
/// projection shader uses.
module StacSearch =

    /// What one search asks the server for.
    type Query =
        {
            /// footprint contains this point: planetocentric, east-positive lon/lat,
            /// degrees -- the footprints' convention (measured against the spacecraft
            /// geometry, docs/StacImageSearch.md). None: no spatial filter.
            point  : Option<V2d>
            /// the items' ssys:targets contain this, lower case, e.g. "mars".
            /// None: no target filter.
            target : Option<string>
            /// observation time range, UTC, inclusive; None = open
            from   : Option<DateTime>
            until  : Option<DateTime>
            /// distance to the target, km, inclusive; None = any. Sent as
            /// hera:target_distance (AU), widened by `distanceTolerance`. The Image
            /// Search (listFor) leaves it None: items without that property would never
            /// be listed. The Distance filter is PRo3D's own check after download.
            distanceKm : Option<float * float>
            limit  : int
        }

    /// The most items one catalog page is asked for: STAC servers cap their page
    /// size (often at 1000) and refuse or cut a larger one; `search` pages on.
    let maxPageSize = 1000

    /// The server's hera:target_distance is in astronomical units.
    [<Literal>]
    let kmPerAu = 149597870.7

    /// How far the server-side distance range is widened, relative, on each side: the
    /// catalog's "observation target" and the sidecar's TRG_POS need not be the same
    /// body (Didymos vs Dimorphos), and the exact check after download decides anyway.
    [<Literal>]
    let distanceTolerance = 0.05

    /// What the user narrows every search with: the server and the panel's shared
    /// filters (ImageFilter, the same as the Image Library's). The time range goes to
    /// the server; everything is checked again on the downloaded metadata
    /// (ImageFilter.passesValues), so a catalog image passes exactly when it would
    /// pass in the library.
    type Filter =
        {
            serverUrl : string
            from      : Option<DateTime>
            until     : Option<DateTime>
            bounds    : ImageFilter.Bounds
            /// sun incidence at the picked point, degrees, inclusive
            incidence : Range1d
            /// also check the items listed for other bodies, by pointing
            /// (StacSearchModel.includeOtherTargets)
            otherTargets : bool
        }

    /// Whether an image's sun incidence at the picked point passes the filter. An
    /// unknown incidence (no sun position in the sidecar, no normal) passes: the
    /// filter cannot tell, and hiding the image would hide that it exists.
    let incidencePasses (range : Range1d) (incidenceDeg : Option<float>) =
        match incidenceDeg with
        | Some a -> a >= range.Min && a <= range.Max
        | None -> true

    type Item =
        {
            id           : string
            collection   : string
            title        : string
            time         : DateTime
            instrument   : string
            assets       : StacAssets
            /// the item has a footprint (geometry)
            hasFootprint : bool
            /// ssys:targets, lower case; None when the item names none
            targets      : Option<array<string>>
        }

    /// A typed time, UTC: "YYYY-MM-DD" or an ISO 8601 time. A bare date as the end
    /// of a range means the end of that day. Empty: open.
    let parseTime (isEnd : bool) (s : string) : Result<Option<DateTime>, string> =
        let s = s.Trim()
        if s = "" then Ok None
        else
            let styles = DateTimeStyles.AssumeUniversal ||| DateTimeStyles.AdjustToUniversal
            match DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, styles) with
            | true, d -> Ok (Some (if isEnd then d.AddDays(1.0).AddTicks(-1L) else d))
            | _ ->
                match DateTime.TryParse(s, CultureInfo.InvariantCulture, styles) with
                | true, t -> Ok (Some t)
                | _ -> Result.Error (sprintf "not a time: \"%s\" (YYYY-MM-DD or ISO 8601, UTC)" s)

    let parseTimeRange (from : string) (until : string) : Result<Option<DateTime> * Option<DateTime>, string> =
        match parseTime false from, parseTime true until with
        | Ok (Some f), Ok (Some u) when f > u -> Result.Error "the time range ends before it starts"
        | Ok f, Ok u -> Ok (f, u)
        | Result.Error e, _ | _, Result.Error e -> Result.Error e

    /// The filter for a search: the catalog from the STAC panel, the filters from the
    /// panel's shared Filters section. A Result, so a filter that cannot be used is
    /// reported on the status line (none at the moment: the shared ranges are always
    /// valid).
    let filterOf (s : StacSearchModel) (f : ImageFilter) : Result<Filter, string> =
        let bounds = ImageFilter.bounds f
        // always the selected dates, also while the Date filter is off (its whole range):
        // the range is what the slider shows, and an open search would check the
        // catalog's newest images of any time instead
        let from, until =
            Some (ImageFilter.timeOfKey f.time.lower.value), Some (ImageFilter.timeOfKey f.time.upper.value)
        if s.incidenceMin > s.incidenceMax then Result.Error "the incidence range ends before it starts"
        else Ok { serverUrl = s.serverUrl; from = from; until = until; bounds = bounds
                  incidence = Range1d(s.incidenceMin, s.incidenceMax); otherTargets = s.includeOtherTargets }

    /// The items worth checking by pointing alone when no footprint contains the
    /// point: those without a footprint (one with a footprint would have been found
    /// by it), naming the body or no target at all.
    let isWithoutFootprintFor (body : string) (item : Item) =
        not item.hasFootprint
        && (match item.targets with
            | None -> true
            | Some targets -> Array.contains (body.ToLowerInvariant()) targets)

    /// The items the footprint search for `body` cannot find, and the footprint-less
    /// fallback does not take: those naming other bodies only, and those naming none
    /// but having a footprint (a lon/lat polygon on an unknown body). An image of
    /// another target can still show this body (a moon next to its primary), so with
    /// Filter.otherTargets they are checked by their pointing alone. Disjoint from
    /// the footprint hits (which name the body) and from isWithoutFootprintFor.
    let isOtherTargetFor (body : string) (item : Item) =
        match item.targets with
        | Some targets -> not (Array.contains (body.ToLowerInvariant()) targets)
        | None -> item.hasFootprint

    /// How an other-target item names its targets, for the result's tooltip.
    let otherTargetLabel (item : Item) =
        match item.targets with
        | Some targets when targets.Length > 0 -> String.concat ", " targets
        | _ -> "no target named"

    /// Planetocentric east longitude and latitude, degrees, of a body-fixed position.
    /// Longitude in (-180, 180], as GeoJSON wants it.
    let lonLat (p : V3d) : V2d =
        let r = p.Length
        if r = 0.0 then V2d.Zero
        else V2d(atan2 p.Y p.X |> Conversion.DegreesFromRadians,
                 asin (clamp -1.0 1.0 (p.Z / r)) |> Conversion.DegreesFromRadians)

    module Json =

        let private tryString (e : JsonElement) (name : string) =
            match e.TryGetProperty name with
            | true, v when v.ValueKind = JsonValueKind.String -> Some (v.GetString())
            | _ -> None

        let private tryHref (assets : JsonElement) (key : string) =
            match assets.TryGetProperty key with
            | true, a when a.ValueKind = JsonValueKind.Object -> tryString a "href"
            | _ -> None

        let private tryTime (s : string) =
            match DateTime.TryParse(s, CultureInfo.InvariantCulture,
                                    DateTimeStyles.AssumeUniversal ||| DateTimeStyles.AdjustToUniversal) with
            | true, t -> Some t
            | _ -> None

        /// One feature of a search response. None for items without the two files a
        /// projection needs (a catalog may also list e.g. meshes).
        let tryItem (f : JsonElement) : Option<Item> =
            let props =
                match f.TryGetProperty "properties" with
                | true, p when p.ValueKind = JsonValueKind.Object -> Some p
                | _ -> None
            let assets =
                match f.TryGetProperty "assets" with
                | true, a when a.ValueKind = JsonValueKind.Object -> Some a
                | _ -> None
            match tryString f "id", props, assets with
            | Some id, Some props, Some assets ->
                match tryHref assets "mbi", tryHref assets "image" with
                | Some mbi, Some image ->
                    let instrument =
                        match props.TryGetProperty "instruments" with
                        | true, a when a.ValueKind = JsonValueKind.Array ->
                            let names = ResizeArray()
                            for x in a.EnumerateArray() do
                                if x.ValueKind = JsonValueKind.String then names.Add(x.GetString().ToUpperInvariant())
                            String.Join(", ", names)
                        | _ -> ""
                    let targets =
                        match props.TryGetProperty "ssys:targets" with
                        | true, a when a.ValueKind = JsonValueKind.Array && a.GetArrayLength() > 0 ->
                            let names = ResizeArray()
                            for x in a.EnumerateArray() do
                                if x.ValueKind = JsonValueKind.String then names.Add(x.GetString().ToLowerInvariant())
                            Some (names.ToArray())
                        | _ -> None
                    Some {
                        id         = id
                        collection = tryString f "collection" |> Option.defaultValue ""
                        title      = tryString props "title" |> Option.defaultValue id
                        time       = tryString props "datetime" |> Option.bind tryTime |> Option.defaultValue DateTime.MinValue
                        instrument = instrument
                        assets     =
                            {
                                mbi           = mbi
                                image         = image
                                imageMetadata = tryHref assets "image_metadata"
                                overview      = tryHref assets "overview"
                            }
                        hasFootprint =
                            match f.TryGetProperty "geometry" with
                            | true, g -> g.ValueKind = JsonValueKind.Object
                            | _ -> false
                        targets = targets
                    }
                | _ -> None
            | _ -> None

        /// A search response: the usable items, and how many items the server matched
        /// (numberMatched when it says, else the features returned).
        let parseSearch (json : string) : Result<array<Item> * int, string> =
            try
                use doc = JsonDocument.Parse json
                let root = doc.RootElement
                match root.TryGetProperty "features" with
                | true, features when features.ValueKind = JsonValueKind.Array ->
                    let items = ResizeArray()
                    for f in features.EnumerateArray() do
                        match tryItem f with
                        | Some item -> items.Add item
                        | None -> ()
                    let matched =
                        match root.TryGetProperty "numberMatched" with
                        | true, n when n.ValueKind = JsonValueKind.Number -> n.GetInt32()
                        | _ -> features.GetArrayLength()
                    Ok (items.ToArray(), matched)
                | _ -> Result.Error "the response has no features"
            with e ->
                Result.Error (sprintf "unreadable response: %s" e.Message)

        /// The next page of a search response (STAC API paging): its href, and the
        /// body to POST when the link says so (else a GET). None on the last page.
        let tryNextPage (json : string) : Option<string * Option<string>> =
            try
                use doc = JsonDocument.Parse json
                match doc.RootElement.TryGetProperty "links" with
                | true, links when links.ValueKind = JsonValueKind.Array ->
                    links.EnumerateArray()
                    |> Seq.tryPick (fun l ->
                        match tryString l "rel", tryString l "href" with
                        | Some "next", Some href ->
                            let post = tryString l "method" |> Option.exists (fun m -> m.ToUpperInvariant() = "POST")
                            let body =
                                match l.TryGetProperty "body" with
                                | true, b when post && b.ValueKind = JsonValueKind.Object -> Some (b.GetRawText())
                                | _ -> None
                            if post && body.IsNone then None else Some (href, body)
                        | _ -> None)
                | _ -> None
            with _ -> None

        /// STAC datetime interval, ".." for an open end; None when both are open.
        let datetimeInterval (from : Option<DateTime>) (until : Option<DateTime>) : Option<string> =
            let format (t : Option<DateTime>) =
                match t with
                | Some t -> t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture)
                | None -> ".."
            match from, until with
            | None, None -> None
            | _ -> Some (format from + "/" + format until)

        /// POST /search body: items whose footprint contains the point, whose
        /// targets include the body and that were taken in the time range (each
        /// only when given), newest first.
        let searchBody (q : Query) : string =
            use ms = new MemoryStream()
            (
                use w = new Utf8JsonWriter(ms)
                w.WriteStartObject()
                match q.point with
                | Some p ->
                    w.WriteStartObject "intersects"
                    w.WriteString("type", "Point")
                    w.WriteStartArray "coordinates"
                    w.WriteNumberValue p.X
                    w.WriteNumberValue p.Y
                    w.WriteEndArray()
                    w.WriteEndObject()
                | None -> ()
                match datetimeInterval q.from q.until with
                | Some interval -> w.WriteString("datetime", interval)
                | None -> ()
                // the page size; `search` pages on up to q.limit items
                w.WriteNumber("limit", min q.limit maxPageSize)
                // CQL2 conditions, and-ed: the target, and the distance range when set
                // (in AU, widened by distanceTolerance; listFor does not set it, see Query)
                let targetClause (target : string) () =
                    w.WriteStartObject()
                    w.WriteString("op", "a_contains")
                    w.WriteStartArray "args"
                    w.WriteStartObject()
                    w.WriteString("property", "ssys:targets")
                    w.WriteEndObject()
                    w.WriteStartArray()
                    w.WriteStringValue(target.ToLowerInvariant())
                    w.WriteEndArray()
                    w.WriteEndArray()
                    w.WriteEndObject()
                let comparison (op : string) (property : string) (value : float) () =
                    w.WriteStartObject()
                    w.WriteString("op", op)
                    w.WriteStartArray "args"
                    w.WriteStartObject()
                    w.WriteString("property", property)
                    w.WriteEndObject()
                    w.WriteNumberValue value
                    w.WriteEndArray()
                    w.WriteEndObject()
                let clauses =
                    [
                        match q.target with
                        | Some target -> yield targetClause target
                        | None -> ()
                        match q.distanceKm with
                        | Some (lo, hi) ->
                            yield comparison ">=" "hera:target_distance" (lo * (1.0 - distanceTolerance) / kmPerAu)
                            yield comparison "<=" "hera:target_distance" (hi * (1.0 + distanceTolerance) / kmPerAu)
                        | None -> ()
                    ]
                match clauses with
                | [] -> ()
                | [ single ] ->
                    w.WriteString("filter-lang", "cql2-json")
                    w.WritePropertyName "filter"
                    single ()
                | several ->
                    w.WriteString("filter-lang", "cql2-json")
                    w.WriteStartObject "filter"
                    w.WriteString("op", "and")
                    w.WriteStartArray "args"
                    for clause in several do clause ()
                    w.WriteEndArray()
                    w.WriteEndObject()
                // TODO instruments: send the Instrument filter as
                // {"op":"a_overlaps","args":[{"property":"instruments"},[...]]} once the
                // catalog's instrument spellings are mapped to the sidecars' INSTRUME
                // names; until then PRo3D applies it after download only
                w.WriteStartArray "sortby"
                w.WriteStartObject()
                w.WriteString("field", "properties.datetime")
                w.WriteString("direction", "desc")
                w.WriteEndObject()
                w.WriteEndArray()
                w.WriteEndObject()
            )
            Encoding.UTF8.GetString(ms.ToArray())

    /// One client for the process, as HttpClient is meant to be used. Credentials are
    /// not on the client but added per request (`send`), for the catalog's host only.
    let private http =
        lazy (
            let c = new HttpClient(Timeout = TimeSpan.FromSeconds 60.0)
            c.DefaultRequestHeaders.UserAgent.ParseAdd "PRo3D"
            c)

    /// Sidecar downloads of one search run in parallel, but not a hundred at once.
    let private downloadSlots = new SemaphoreSlim(8)

    /// scheme://host:port, lower case: what credentials are bound to.
    let originOf (url : string) : Option<string> =
        match Uri.TryCreate(url, UriKind.Absolute) with
        | true, uri when uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps ->
            Some (uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant())
        | _ -> None

    /// HTTP Basic: user name and password, as the catalog's sign-in asks for them.
    let basicAuth (user : string) (password : Secret) =
        Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + Secret.reveal password)))

    /// The session's sign-in: the catalog's origin and the header for it. In memory
    /// only; never written anywhere, never logged.
    let mutable private credentials : Option<string * Headers.AuthenticationHeaderValue> = None
    let private credentialsGate = obj()

    let private credentialsFor (url : string) =
        lock credentialsGate (fun () ->
            match credentials, originOf url with
            | Some (origin, header), Some o when o = origin -> Some header
            | _ -> None)

    /// From now on, requests to this catalog's host carry the sign-in. Requests to
    /// any other host (an asset link elsewhere) never do; nor does a redirect, which
    /// HttpClient strips the header from.
    /// Counts the sign-in changes: a listing kept under one sign-in is not
    /// reused under another (listingCache), which may see other items.
    let mutable private signInGeneration = 0

    let signIn (serverUrl : string) (header : Headers.AuthenticationHeaderValue) =
        lock credentialsGate (fun () ->
            signInGeneration <- signInGeneration + 1
            credentials <- originOf serverUrl |> Option.map (fun o -> o, header))

    let signOut () =
        lock credentialsGate (fun () ->
            signInGeneration <- signInGeneration + 1
            credentials <- None)

    let internal currentSignIn () = lock credentialsGate (fun () -> signInGeneration)

    /// Credentials only go over https, or to this computer (a local test catalog).
    let allowsCredentials (url : string) =
        match Uri.TryCreate(url.Trim(), UriKind.Absolute) with
        | true, uri -> uri.Scheme = Uri.UriSchemeHttps || uri.IsLoopback
        | _ -> false

    /// What a 401 turns into: the catalog wants a sign-in, or a new one (the
    /// password changed, the account was closed). The panel reopens the dialog on it.
    [<Literal>]
    let signInNeeded = "the catalog asks to sign in again"

    let isSignInNeeded (error : string) = error = signInNeeded

    /// Send, with the session's credentials when the request goes to the catalog.
    let private send (request : HttpRequestMessage) (completion : HttpCompletionOption) (ct : CancellationToken) =
        match credentialsFor (string request.RequestUri) with
        | Some header -> request.Headers.Authorization <- header
        | None -> ()
        http.Value.SendAsync(request, completion, ct)

    let private errorOf (url : string) (response : HttpResponseMessage) =
        if response.StatusCode = Net.HttpStatusCode.Unauthorized then signInNeeded
        else sprintf "%s answered %d %s" url (int response.StatusCode) response.ReasonPhrase

    /// One page: POST with a body, or GET.
    let private searchPage (url : string) (body : Option<string>) : Task<Result<string, string>> =
        task {
            try
                use request =
                    match body with
                    | Some body ->
                        new HttpRequestMessage(HttpMethod.Post, url, Content = new StringContent(body, Encoding.UTF8, "application/json"))
                    | None -> new HttpRequestMessage(HttpMethod.Get, url)
                use! response = send request HttpCompletionOption.ResponseContentRead CancellationToken.None
                let! text = response.Content.ReadAsStringAsync()
                if response.IsSuccessStatusCode then return Ok text
                else return Result.Error (errorOf url response)
            with e ->
                return Result.Error (sprintf "%s: %s" url e.Message)
        }

    /// Ask the catalog for one item: is it there, is it a STAC catalog, does it
    /// want a sign-in, does it take this one. Sends `header` (or nothing), not the
    /// session's credentials: a wrong password must not replace a working one.
    let probe (serverUrl : string) (header : Option<Headers.AuthenticationHeaderValue>) : Task<StacProbe> =
        task {
            if String.IsNullOrWhiteSpace serverUrl then
                return ProbeFailed "no catalog set (the Catalog field, or the PRO3D_STAC_URL environment variable)"
            else
                match originOf (serverUrl.Trim()) with
                | None -> return ProbeFailed "the catalog must be an http or https URL"
                | Some _ when (match Uri.TryCreate(serverUrl.Trim(), UriKind.Absolute) with | true, u -> u.UserInfo <> "" | _ -> false) ->
                    // it would be stored (stac.json) and logged with the URL: PRo3D asks for them
                    return ProbeFailed "the catalog URL must not contain a user name or password; PRo3D asks for them when the catalog wants a sign-in"
                | Some _ ->
                    let url = serverUrl.Trim().TrimEnd('/') + "/search"
                    try
                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 30.0)
                        use request = new HttpRequestMessage(HttpMethod.Post, url, Content = new StringContent("""{"limit":1}""", Encoding.UTF8, "application/json"))
                        header |> Option.iter (fun h -> request.Headers.Authorization <- h)
                        use! response = http.Value.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token)
                        match response.StatusCode with
                        | Net.HttpStatusCode.Unauthorized ->
                            return (if header.IsSome then ProbeRejected else ProbeNeedsSignIn)
                        | Net.HttpStatusCode.Forbidden ->
                            return ProbeFailed "the catalog refuses access for this user (403)"
                        | Net.HttpStatusCode.MethodNotAllowed | Net.HttpStatusCode.NotFound ->
                            // No POST search here. STAC requires GET /search and makes POST
                            // optional: ask that way too, to tell a GET-only catalog from a
                            // URL that is not the API root (e.g. the website, without /api).
                            let status = int response.StatusCode
                            use get = new HttpRequestMessage(HttpMethod.Get, url + "?limit=1")
                            header |> Option.iter (fun h -> get.Headers.Authorization <- h)
                            use! answer = http.Value.SendAsync(get, HttpCompletionOption.ResponseContentRead, timeout.Token)
                            let! text = answer.Content.ReadAsStringAsync()
                            if answer.IsSuccessStatusCode && (Json.parseSearch text |> Result.isOk) then
                                return ProbeFailed (sprintf "the catalog searches only by GET (POST %s answered %d); PRo3D searches by POST" url status)
                            elif answer.StatusCode = Net.HttpStatusCode.Unauthorized || answer.StatusCode = Net.HttpStatusCode.Forbidden then
                                return ProbeFailed (sprintf "POST %s answered %d, and GET asks to sign in (%d): the catalog may not allow this user to search" url status (int answer.StatusCode))
                            else
                                return ProbeFailed (sprintf "no search at %s (%d): is the catalog URL the API root, usually ending in /api?" url status)
                        | _ when not response.IsSuccessStatusCode ->
                            return ProbeFailed (sprintf "the catalog answered %d %s" (int response.StatusCode) response.ReasonPhrase)
                        | _ ->
                            let! text = response.Content.ReadAsStringAsync()
                            match Json.parseSearch text with
                            | Ok _ -> return ProbeOk
                            | Result.Error _ -> return ProbeFailed "the URL answers, but not like a STAC catalog's /search"
                    with
                    | :? OperationCanceledException -> return ProbeFailed "the catalog did not answer within 30 s"
                    | e -> return ProbeFailed (sprintf "the catalog is not reachable: %s" e.Message)
        }

    /// Search, following the server's next-page links until `q.limit` items: a
    /// server may hand out fewer per page than asked for. The usable items, and how
    /// many the server matched in all.
    /// `search`, telling `onPage` (items so far, matched) after each page and
    /// stopping between pages once `isStale` says so. Ok's flag: the listing ran
    /// to its end -- the last page, the limit or the page cap -- not stopped and not
    /// cut by an error; only such a listing may be kept for the next search
    /// (listingCache).
    let searchWith (onPage : int -> int -> unit) (isStale : unit -> bool) (serverUrl : string) (q : Query)
                       : Task<Result<array<Item> * int * bool, string>> =
        task {
            if String.IsNullOrWhiteSpace serverUrl then
                return Result.Error "no STAC server set (GIS tab, or the PRO3D_STAC_URL environment variable)"
            else
                let url = serverUrl.Trim().TrimEnd('/') + "/search"
                let items = ResizeArray<Item>()
                let mutable matched = 0
                let mutable error = None
                let mutable next = Some (url, Some (Json.searchBody q))
                let mutable pages = 0
                // a page limit too, against a server whose next link never ends; from
                // the first page's size, as a server may send fewer than asked for
                let mutable maxPages = 50
                let mutable stopped = false
                while next.IsSome && error.IsNone && not stopped && items.Count < q.limit && pages < maxPages do
                    if pages > 0 && isStale () then stopped <- true
                    else
                        match next with
                        | Some (pageUrl, body) ->
                            pages <- pages + 1
                            match! searchPage pageUrl body with
                            | Result.Error e -> error <- Some e
                            | Ok text ->
                                match Json.parseSearch text with
                                | Result.Error e -> error <- Some e
                                | Ok (page, m) ->
                                    if pages = 1 then
                                        matched <- m
                                        let perPage = max 1 page.Length
                                        maxPages <- max 50 ((q.limit + perPage - 1) / perPage + 10)
                                    items.AddRange page
                                    onPage items.Count matched
                                    // not by the page's usable items: a page of meshes only
                                    // is empty here and still has a next page
                                    next <- Json.tryNextPage text
                        | None -> ()
                if next.IsSome && error.IsNone && not stopped && items.Count < q.limit then
                    Log.warn "[STAC] paging stopped at the page limit (%d pages, %d items); narrow the time range" pages items.Count
                match error with
                | Some e when items.Count = 0 -> return Result.Error e
                | Some e ->
                    // the pages so far are still worth checking
                    Log.warn "[STAC] paging stopped after %d item(s): %s" items.Count e
                    return Ok (items.ToArray() |> Array.truncate q.limit, matched, false)
                | None -> return Ok (items.ToArray() |> Array.truncate q.limit, matched, not stopped)
        }

    /// All pages of a search, up to q.limit items, and how many the server matched.
    let search (serverUrl : string) (q : Query) : Task<Result<array<Item> * int, string>> =
        task {
            match! searchWith (fun _ _ -> ()) (fun () -> false) serverUrl q with
            | Ok (items, matched, _) -> return Ok (items, matched)
            | Result.Error e -> return Result.Error e
        }

    /// The folder the user chose (the Download Directory row; default %TEMP%\PRo3D\stac):
    /// StacSearchModel.sessionDownloadDirectory, so new panel models show the same one.
    /// Set by the Viewer when it changes (setDownloadRoot).
    let downloadRoot () = StacSearchModel.sessionDownloadDirectory

    /// Where all downloads land: the Download Directory itself, one folder per item
    /// (itemDirectory). No subfolder of PRo3D's own: the user's folder is used as is.
    let cacheDirectory () = downloadRoot ()

    /// Guards the root and `rootChanged` together, so a download's target folder and
    /// the token that cancels it belong to the same root.
    let private rootGate = obj ()

    /// Cancelled when the Download Directory changes: the downloads still running go
    /// into the old folder, so they stop (an image there without its sidecar beside
    /// it, or the other way round, would have no projector). Never disposed: running
    /// downloads may still read its token.
    let mutable private rootChanged = new CancellationTokenSource()

    /// What a download stopped by a new Download Directory answers.
    let directoryChangedError (url : string) =
        sprintf "%s: stopped, the download directory changed" url

    /// Downloads go into this folder from now on. It is created at once if missing (the
    /// default temp folder), so the panel's folder icon has something to open. Another
    /// folder than before stops the downloads still running (rootChanged).
    let setDownloadRoot (root : string) =
        lock rootGate (fun () ->
            if root <> StacSearchModel.sessionDownloadDirectory then
                StacSearchModel.sessionDownloadDirectory <- root
                let old = rootChanged
                rootChanged <- new CancellationTokenSource()
                old.Cancel())
        try Directory.CreateDirectory root |> ignore
        with e -> Log.warn "[STAC] could not create the download directory %s: %s" root e.Message

    /// Where an item's files land: one folder per item, so the folder's mbi index
    /// (InstrumentMetadata.buildMbiIndexCached) sees exactly that item's sidecar.
    /// The id made a valid name, plus a short hash of the id itself: ids that differ
    /// only in case (one folder on Windows) or only in invalid characters, and ids
    /// like "." or "..", still get folders of their own inside the cache. Always
    /// "<name>_<hash>" ("item" when nothing of the id is left), never the bare hash,
    /// so a user's own folder named like a date (20240115) is never taken for one.
    /// The characters replaced are Windows' on every platform, not
    /// Path.GetInvalidFileNameChars: on Linux and macOS that is only '/' and NUL,
    /// so ':' or '*' would stay in the name there, and the same item would get a
    /// different folder name per platform.
    let itemDirectory (itemId : string) =
        let invalid (c : char) =
            c < ' ' || c = '<' || c = '>' || c = ':' || c = '"' || c = '/' || c = '\\' || c = '|' || c = '?' || c = '*'
        let safe =
            String(itemId.ToCharArray() |> Array.map (fun c -> if invalid c then '_' else c))
                .Trim('.', ' ')
        let hash =
            use sha = Security.Cryptography.SHA256.Create()
            sha.ComputeHash(Encoding.UTF8.GetBytes itemId)
            |> Array.take 4
            |> Array.map (fun b -> b.ToString "x2")
            |> String.concat ""
        let name = (if safe = "" then "item" else safe) + "_" + hash
        Path.Combine(cacheDirectory (), name)

    /// The remote file name, kept locally: the mbi sidecar names its band files, so
    /// the image must keep the name the sidecar declares.
    let fileName (url : string) =
        match Uri.TryCreate(url, UriKind.Absolute) with
        | true, uri -> Path.GetFileName(Uri.UnescapeDataString uri.AbsolutePath)
        | _ -> Path.GetFileName url

    /// The local path of an item's image. Its sidecars resolve the pointing on their
    /// own, so this is usable before the image itself has been downloaded.
    let localImagePath (itemId : string) (assets : StacAssets) =
        Path.Combine(itemDirectory itemId, fileName assets.image)

    /// A folder name itemDirectory makes: a name, "_", then 8 lowercase hex digits (the
    /// id's hash). Not enough on its own to tell PRo3D's folders (a user's
    /// "survey_20240115" looks the same): see isItemFolder.
    let isItemFolderName (name : string) =
        let isHex (c : char) = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')
        let n = name.Length
        n > 9
        && name.[n - 9] = '_'
        && (let mutable ok = true
            for i in n - 8 .. n - 1 do
                if not (isHex name.[i]) then ok <- false
            ok)

    /// The file PRo3D puts into every item folder it makes (markItemFolder): only
    /// folders holding it are ever deleted by the trash.
    [<Literal>]
    let itemMarkerName = ".pro3d-stac-item"

    /// Marks a folder as one of PRo3D's item folders, once (fetchTo, before the
    /// first file goes in).
    let markItemFolder (dir : string) =
        let marker = Path.Combine(dir, itemMarkerName)
        if not (File.Exists marker) then
            try
                File.WriteAllText(marker, "Made by PRo3D's Image Search: the trash may delete this folder.")
                try File.SetAttributes(marker, File.GetAttributes marker ||| FileAttributes.Hidden) with _ -> ()
            with e -> Log.warn "[STAC] could not mark %s as a download folder: %s" dir e.Message

    let private trimSeparators (path : string) =
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)

    let private samePath (a : string) (b : string) =
        String.Equals(trimSeparators (Path.GetFullPath a), trimSeparators (Path.GetFullPath b), StringComparison.OrdinalIgnoreCase)

    /// One of PRo3D's item folders: named like one (isItemFolderName) and holding the
    /// marker. Folders without it count only in the default temp folder, which
    /// nothing but PRo3D writes to (downloads of releases before the marker).
    let isItemFolder (dir : string) =
        try
            isItemFolderName (Path.GetFileName(trimSeparators dir))
            && (File.Exists(Path.Combine(dir, itemMarkerName))
                || (match Path.GetDirectoryName(trimSeparators (Path.GetFullPath dir)) with
                    | null -> false
                    | parent -> samePath parent (StacSearchModel.defaultDownloadDirectory ())))
        with _ -> false

    /// The file lies in an item folder directly inside the Download Directory: an
    /// image downloaded from the catalog. Library images that happen to be elsewhere in
    /// the chosen folder are not.
    let isDownloaded (file : string) =
        try
            let item = Path.GetDirectoryName(Path.GetFullPath file)
            match Path.GetDirectoryName item with
            | null -> false
            | parent -> samePath parent (cacheDirectory ()) && isItemFolder item
        with _ -> false

    /// Delete the download cache (the panel's trash, after its confirmation): the
    /// item folders PRo3D made (isItemFolder); other folders and loose files in
    /// the download directory stay. Files in use, e.g. an image projected right
    /// now, stay too.
    let clearCache () =
        let dir = cacheDirectory ()
        if Directory.Exists dir then
            let mutable failed = 0
            let mutable skipped = 0
            for sub in Directory.GetDirectories dir do
                if isItemFolder sub then
                    try Directory.Delete(sub, true) with _ -> failed <- failed + 1
                else skipped <- skipped + 1
            if skipped > 0 then Log.line "[STAC] cache: %d folder(s) not made by PRo3D, kept" skipped
            if failed > 0 then Log.warn "[STAC] cache: %d item folder(s) in use, kept" failed
            else Log.line "[STAC] cache cleared"

    /// A whole download, headers and body, must finish within this. HttpClient's own
    /// timeout covers only the headers when the body is streamed: a stalled transfer
    /// would otherwise hold its download slot for good.
    let mutable downloadTimeout = TimeSpan.FromMinutes 5.0

    /// Downloads running now, by target path: a second request for the same file
    /// joins the running one instead of writing the same file twice.
    let private running =
        System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<Result<string, string>>>>()

    /// `rootToken`: cancelled when the Download Directory changes (rootChanged).
    let private fetchTo (url : string) (target : string) (rootToken : CancellationToken) : Task<Result<string, string>> =
        task {
            let! acquired =
                task {
                    try
                        do! downloadSlots.WaitAsync rootToken
                        return true
                    with :? OperationCanceledException -> return false
                }
            if not acquired then return Result.Error (directoryChangedError url)
            else
                try
                    try
                        use timeout = CancellationTokenSource.CreateLinkedTokenSource rootToken
                        timeout.CancelAfter downloadTimeout
                        let dir = Path.GetDirectoryName target
                        Directory.CreateDirectory dir |> ignore
                        markItemFolder dir
                        // a name of its own, so even a stray second writer cannot collide
                        let partial = sprintf "%s.%s.part" target (Guid.NewGuid().ToString "N")
                        try
                            use request = new HttpRequestMessage(HttpMethod.Get, url)
                            use! response = send request HttpCompletionOption.ResponseHeadersRead timeout.Token
                            if not response.IsSuccessStatusCode then
                                return Result.Error (errorOf url response)
                            else
                                // its own task, so the file is closed before the move
                                do! (task {
                                        use file = File.Create partial
                                        do! response.Content.CopyToAsync(file, timeout.Token)
                                    } : Task)
                                File.Move(partial, target, true)
                                return Ok target
                        finally
                            if File.Exists partial then
                                try File.Delete partial with _ -> ()
                    with
                    | :? OperationCanceledException when rootToken.IsCancellationRequested ->
                        return Result.Error (directoryChangedError url)
                    | :? OperationCanceledException ->
                        return Result.Error (sprintf "%s: no complete answer within %.0f s" url downloadTimeout.TotalSeconds)
                    | e ->
                        return Result.Error (sprintf "%s: %s" url e.Message)
                finally
                    downloadSlots.Release() |> ignore
        }

    /// Download into the item's folder, unless already there. Written to a temporary
    /// name first, so an interrupted download never looks complete; one download per
    /// file at a time, however many searches and clicks ask for it.
    /// A new Download Directory stops it (setDownloadRoot): its file would land
    /// in the old folder.
    let download (itemId : string) (url : string) : Task<Result<string, string>> =
        // the folder and the token of the same root
        let target, rootToken =
            lock rootGate (fun () -> Path.Combine(itemDirectory itemId, fileName url), rootChanged.Token)
        if File.Exists target then Task.FromResult(Ok target)
        else
            let lazyTask = running.GetOrAdd(target, fun _ -> lazy (fetchTo url target rootToken))
            let t = lazyTask.Value
            // forget it once done: a failed download may be tried again later
            t.ContinueWith(fun (_ : Task<Result<string, string>>) -> running.TryRemove(Collections.Generic.KeyValuePair(target, lazyTask)) |> ignore) |> ignore
            t

    /// Thumbnails go through PRo3D's own web server, not straight from the catalog:
    /// an <img> in the GUI would be fetched by the browser, which has no sign-in.
    /// The viewer serves `overviewPath` (Program.fs), downloading the overview with
    /// the session's credentials into the item's cache folder on first request.
    /// Only overviews of listed results are served (registered by candidateOf), so
    /// the route cannot be used to fetch arbitrary URLs.
    let private overviews = System.Collections.Concurrent.ConcurrentDictionary<string, string * string>()

    [<Literal>]
    let overviewRoute = "/stac-overview/"

    let private overviewKey (itemId : string) =
        use sha = Security.Cryptography.SHA256.Create()
        sha.ComputeHash(Encoding.UTF8.GetBytes itemId)
        |> Array.take 12
        |> Array.map (fun b -> b.ToString "x2")
        |> String.concat ""

    /// The GUI's thumbnail URL for an item.
    let overviewPath (itemId : string) = overviewRoute + overviewKey itemId

    let registerOverview (itemId : string) (url : string) =
        overviews.[overviewKey itemId] <- (itemId, url)

    /// The local file for a thumbnail route's key, downloading it first. Blocks: the
    /// web server calls it per request, off the update thread.
    let thumbnailTimeout = TimeSpan.FromSeconds 30.0

    let overviewFile (key : string) : Option<string> =
        match overviews.TryGetValue key with
        | true, (itemId, url) ->
            // a thumbnail is small: not worth holding a web server thread for long
            let t = download itemId url
            if not (t.Wait thumbnailTimeout) then None
            else
                match t.Result with
                | Ok path -> Some path
                | Result.Error e ->
                    Log.warn "[STAC] thumbnail: %s" e
                    None
        | _ -> None

    /// After a Disconnect: the listed thumbnails are no longer served.
    let clearOverviews () = overviews.Clear()

    /// The scene around a picked point, captured when the pick happened.
    type Scene =
        {
            /// the scene's instrument setup (FOV, row flip), as the projection uses it
            instruments      : InstrumentProjection.Instruments
            /// SPICE names: the surface's body-fixed frame and body
            frame            : string
            body             : string
            projectionMethod : ProjectionMethod
            /// the picked point and its surface normal, body-fixed, metres
            point            : V3d
            normal           : Option<V3d>
        }

    /// Tolerance on "the point is in the image", in pixels. The AFC field of view is
    /// known to be about half a percent off (#801); without slack, points at the
    /// image edge would flicker in and out of the list.
    let edgeTolerancePx = 4.0

    /// Why a sidecar cannot give this projection method a pose, if it cannot.
    /// MbiBased places the camera from the sidecar alone: SC_QUAT for the attitude,
    /// TRG_POS for the position. Some sidecars carry zeros there (no attitude, no
    /// target position); the projector built from them points nowhere in particular
    /// or sits in the body's centre, so the point would land far off and the image
    /// silently vanish from the list -- although the footprint rightly contains it.
    /// Spice takes both from the kernels and needs neither.
    let pointingProblem (projectionMethod : ProjectionMethod) (scQuat : QuaternionD) (targetPosKm : V3d) : Option<string> =
        let q = scQuat
        let noAttitude = q.W * q.W + q.X * q.X + q.Y * q.Y + q.Z * q.Z < 1e-12
        let noTarget = targetPosKm.Length < 1e-9
        match projectionMethod with
        | ProjectionMethod.MbiBased when noAttitude ->
            Some "the sidecar carries no attitude (SC_QUAT is zero); try Orientation Source = SPICE, aimed at target"
        | ProjectionMethod.MbiBased when noTarget ->
            Some "the sidecar carries no target position (TRG_POS is zero); try Orientation Source = MBI attitude, SPICE range"
        // attitude from the sidecar, range from SPICE: TRG_POS not needed
        | ProjectionMethod.MbiAttitudeSpiceRange when noAttitude ->
            Some "the sidecar carries no attitude (SC_QUAT is zero); try Orientation Source = SPICE, aimed at target"
        | _ -> None

    /// Target -> sun, J2000, from the sidecar's SUN_POS and TRG_POS (both measured
    /// from the spacecraft). None without a sun position (read as zero): -TRG_POS
    /// alone would point at the camera, and the "incidence" would be the emission
    /// angle. With TRG_POS = 0 this is spacecraft -> sun: off by the spacecraft's
    /// distance to the target, far below a degree.
    let sunFromTarget (sunPos : V3d) (targetPos : V3d) : Option<V3d> =
        let v = sunPos - targetPos
        if sunPos.Length = 0.0 || v.Length = 0.0 then None else Some v

    let private angleDeg (a : V3d) (b : V3d) =
        let c = Vec.dot (Vec.normalize a) (Vec.normalize b)
        acos (clamp -1.0 1.0 c) |> Conversion.DegreesFromRadians

    /// Observation geometry of one image at the scene's picked point.
    ///
    /// Ok None: the image's pointing puts the point outside the image (the server's
    /// footprint is coarser than the image), or the surface hides it from the camera.
    /// Error: the pointing did not resolve --
    /// no sidecar, no size, an instrument without a frustum, or no SPICE coverage,
    /// in which case the image would not project either.
    ///
    /// `requireTarget`: an error, too, when SPICE cannot place the image's target
    /// relative to the scene body. The projection then assumes the image is of the
    /// scene body (a warning), which is close enough for a barycentre, but places
    /// the camera of an image of another body wrongly -- for an other-target item
    /// (isOtherTargetFor) the check would then say nothing.
    /// metricsWith on a sidecar already read -- or on a stand-in for one
    /// (catalogMbi) -- and the image's size in pixels.
    let metricsOfLogged (logWarnings : bool) (requireTarget : bool) (scene : Scene) (imagePath : string)
                  (metadata : InstrumentMetadata.ParsedMetadata) (mbi : InstrumentMetadata.Tiff_Mbi_Json.Mbi) (size : V2i)
                  : Result<Option<StacMetrics>, string> =
            match InstrumentProjection.instrument2SpiceName mbi.instrument,
                  pointingProblem scene.projectionMethod mbi.sc_quat mbi.targetPos with
            | None, _ -> Result.Error (sprintf "no SPICE frame known for instrument %s" mbi.instrument)
            | Some _, Some problem -> Result.Error problem
            | Some spiceName, None ->
                let resolved : ResolvedImage =
                    { path = imagePath; metadata = metadata; mbi = mbi; spiceName = spiceName; size = Some size }
                // the target the projection was asked for (resolveProjectorWith)
                let wanted = mbi.target |> Option.defaultValue scene.body
                let sameBody (a : string) (b : string) = String.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase)
                match InstrumentObservation.projectorCameraLogged logWarnings scene.instruments None scene.frame scene.body scene.projectionMethod resolved with
                | Result.Error e -> Result.Error e
                // without TARGET the projection takes the image to be of the scene body,
                // while the catalog says it is of another: its TRG_POS would be read from
                // the wrong body
                | Ok _ when requireTarget && mbi.target.IsNone ->
                    Result.Error "the sidecar names no TARGET, so an image of another body cannot be placed"
                | Ok cam when requireTarget && not (sameBody cam.target wanted) ->
                    Result.Error (sprintf "SPICE cannot place the image's target %s relative to %s at %s"
                                      wanted scene.body (mbi.obs_date.ToString "o"))
                | Ok cam ->
                    let inside (p : V2d) =
                        p.X >= -0.5 - edgeTolerancePx && p.Y >= -0.5 - edgeTolerancePx
                        && p.X <= float size.X - 0.5 + edgeTolerancePx && p.Y <= float size.Y - 0.5 + edgeTolerancePx
                    let eye = cam.view.Backward.TransformPos V3d.Zero
                    // one pixel's angle at the centre of a symmetric frustum,
                    // (2 / width) * tan(fov / 2) with M00 = 1 / tan(fov / 2)
                    let pixelAngle = 2.0 / (cam.proj.Forward.M00 * float size.X)
                    // Inside the frame is not enough: the far side of the body projects
                    // into a full-disc image too. Hidden when the camera is below the
                    // point's horizon: the radial direction (from the body's centre, the
                    // frame's origin) against the direction to the camera. Not the
                    // picked triangle's normal: on rough terrain a facet tilted away from
                    // an oblique camera would drop an image that shows the point.
                    // No ray cast: casting per image loaded KdTree patches all over the
                    // body and thrashed the KdTree budget on large OPCs. Terrain that
                    // hides a point above the horizon is not detected.
                    let aboveHorizon = Vec.dot scene.point (eye - scene.point) > 0.0
                    match InstrumentObservation.projectToPixel cam size InstrumentObservation.PixelConvention.Image scene.point with
                    | Some pixel when inside pixel && aboveHorizon ->
                        let range = Vec.length (scene.point - eye)
                        let pixelSize = range * pixelAngle
                        // the sun direction in the body-fixed frame (sunFromTarget)
                        let toSun =
                            sunFromTarget mbi.sunPos mbi.targetPos
                            |> Option.bind (fun toSunJ2000 ->
                                InstrumentProjection.withSpiceLock (fun () ->
                                    CooTransformation.getRotationTrafo "J2000" scene.frame mbi.obs_date)
                                |> Option.map (fun rot -> rot.Forward.TransformDir toSunJ2000))
                        let incidenceAt (p : V3d) (normal : Option<V3d>) =
                            match normal, toSun with
                            | Some n, Some toSun ->
                                // face the normal to the camera: OPC winding is not
                                // reliably outward (see Winding Correction)
                                let n = if Vec.dot n (eye - p) < 0.0 then -n else n
                                Some (angleDeg n toSun)
                            | _ -> None
                        Ok (Some {
                            rangeM            = range
                            pixelSizeM        = pixelSize
                            pointIncidenceDeg = incidenceAt scene.point scene.normal
                            pixel             = pixel
                        })
                    | _ -> Ok None

    /// metricsOfLogged, the projector's warnings logged.
    let metricsOf requireTarget scene imagePath metadata mbi size =
        metricsOfLogged true requireTarget scene imagePath metadata mbi size

    let metricsWith (requireTarget : bool) (scene : Scene) (imagePath : string) : Result<Option<StacMetrics>, string> =
        let metadata = InstrumentMetadata.tryParseMetadataForImagePath imagePath
        match metadata with
        | None, _ -> Result.Error "no usable mbi sidecar"
        | _, None -> Result.Error "no image statistics sidecar (image size unknown)"
        | Some mbi, Some tif -> metricsOf requireTarget scene imagePath metadata mbi (V2i(tif.image_width, tif.image_height))

    /// Projection methods that take the whole pose from SPICE: from the sidecar they
    /// use only the time, the instrument and the target, which the catalog item
    /// carries too. Their images can be checked before anything is downloaded.
    let isSpicePose (m : ProjectionMethod) =
        m = ProjectionMethod.Spice || m = ProjectionMethod.SpiceAimed

    /// A stand-in sidecar from the catalog item alone, for the methods of
    /// isSpicePose: time (the item's datetime), instrument and, for an item of
    /// another target, that target (an item of the scene body leaves it to the
    /// scene, as a sidecar without TARGET would). The pose fields stay zero: these
    /// methods do not read them. None when the item names no time or not exactly
    /// one instrument, or, for another target, not exactly one target: then only
    /// the sidecar's TARGET can say which.
    let catalogMbi (otherTarget : bool) (item : Item) : Option<InstrumentMetadata.Tiff_Mbi_Json.Mbi> =
        let singleTarget = match item.targets with | Some [| t |] -> Some t | _ -> None
        if item.time = DateTime.MinValue || String.IsNullOrWhiteSpace item.instrument || item.instrument.Contains ","
           || (otherTarget && singleTarget.IsNone) then None
        else
            Some {
                obs_date   = item.time
                sunPos     = V3d.Zero
                earthPos   = V3d.Zero
                sc_quat    = QuaternionD(0.0, 0.0, 0.0, 0.0)
                targetPos  = V3d.Zero
                instrument = item.instrument
                spiceMk    = None
                target     = if otherTarget then singleTarget else None
            }

    /// An image size with the instrument's aspect ratio, for a check before the
    /// statistics sidecar is there: "is the point in the image" is a test in the
    /// image's own coordinates, so only the shape matters (and the edge tolerance,
    /// 4 of 1000 pixels here, stays small).
    let nominalSize (scene : Scene) (instrument : string) : V2i =
        let fov =
            InstrumentProjection.instrument2SpiceName instrument
            |> Option.bind (fun spiceName ->
                match Map.tryFind spiceName scene.instruments with
                | Some setup -> Some setup.fov
                | None -> Map.tryFind spiceName InstrumentProjection.defaultFovs)
        match fov with
        | Some fov when fov.horizontal > 0.0 && fov.vertical > 0.0 ->
            let half (deg : float) = tan (Conversion.RadiansFromDegrees(deg / 2.0))
            V2i(1000, max 1 (int (round (1000.0 * half fov.vertical / half fov.horizontal))))
        | _ -> V2i(1000, 1000)

    /// The pointing check of an item from its catalog entry alone (isSpicePose
    /// methods), before any download. None when the method needs the sidecar or the
    /// item lacks what the stand-in needs; then the sidecar decides, as before.
    /// Exact values (range, pixel size, incidence) come from the check on the
    /// downloaded sidecar afterwards; this one only decides whether to download.
    /// SpiceAimed turns the boresight to the target, so its pointing depends on
    /// the sidecar's TARGET: judged only when the catalog names exactly one target,
    /// taken as the image's.
    let precheck (requireTarget : bool) (scene : Scene) (item : Item) : Option<Result<Option<StacMetrics>, string>> =
        if not (isSpicePose scene.projectionMethod) then None
        else
            let aimed = scene.projectionMethod = ProjectionMethod.SpiceAimed
            let singleTarget = match item.targets with | Some [| t |] -> Some t | _ -> None
            if aimed && singleTarget.IsNone then None
            else
                catalogMbi requireTarget item
                |> Option.map (fun mbi ->
                    let mbi =
                        match singleTarget with
                        | Some t when aimed && not (String.Equals(t.Trim(), scene.body.Trim(), StringComparison.OrdinalIgnoreCase)) ->
                            { mbi with target = Some t }
                        | _ -> mbi
                    // the path is not read (no sidecar yet); thousands of items each
                    // logging the projector's warnings would flood the log
                    metricsOfLogged false requireTarget scene "" (Some mbi, None) mbi (nominalSize scene mbi.instrument))

    /// metricsWith for an item listed for the scene body: an image of a target SPICE
    /// cannot place is taken to be of the scene body (see metricsWith).
    let metrics (scene : Scene) (imagePath : string) = metricsWith false scene imagePath

    let private candidateOf (otherTarget : Option<string>) (item : Item) (check : StacCheck) : StacCandidate =
        item.assets.overview |> Option.iter (registerOverview item.id)
        {
            itemId     = item.id
            collection = item.collection
            title      = item.title
            time       = item.time
            instrument = item.instrument
            assets     = item.assets
            check      = check
            values     = None
            otherTarget = otherTarget
        }

    /// Resolved images first, finest pixels first; then unresolved ones and the ones
    /// not checked yet, newest first.
    let sortCandidates (candidates : array<StacCandidate>) =
        candidates
        |> Array.sortBy (fun c ->
            match c.check with
            | Resolved m -> 0, m.pixelSizeM, 0L
            | Unresolved _ -> 1, 0.0, -c.time.Ticks
            | StacCheck.Checking -> 2, 0.0, -c.time.Ticks)

    /// Sort by a column, ascending or not; rows without the value (not checked yet,
    /// no metadata) go last either way. Stable, so equal rows keep their order.
    let sortByOptional (ascending : bool) (key : 'a -> Option<'k>) (rows : array<'a>) : array<'a> when 'k : comparison =
        let keyed = rows |> Array.choose (fun r -> key r |> Option.map (fun k -> k, r)) |> Array.sortBy fst |> Array.map snd
        let without = rows |> Array.filter (fun r -> (key r).IsNone)
        Array.append (if ascending then keyed else Array.rev keyed) without

    /// The results sorted by a column of the image list (ImageSortKey).
    let sortCandidatesBy ((key, ascending) : ImageSortKey * bool) (candidates : array<StacCandidate>) =
        let checkedValues (c : StacCandidate) =
            match c.check with
            | StacCheck.Checking -> None
            | _ -> c.values
        match key with
        | SortInstrument ->
            candidates |> sortByOptional ascending (fun c ->
                match c.check with
                | StacCheck.Checking -> None
                | _ -> Some (c.values |> Option.map (fun v -> v.instrument) |> Option.defaultValue c.instrument))
        | SortDistance -> candidates |> sortByOptional ascending (checkedValues >> Option.map (fun v -> v.distanceKm))
        | SortDate -> candidates |> sortByOptional ascending (fun c -> match c.check with StacCheck.Checking -> None | _ -> Some c.time)
        | SortResolution -> candidates |> sortByOptional ascending (checkedValues >> Option.bind (fun v -> v.resolution))

    /// The next sort for a click on a column's header: ascending, or the other way
    /// round when that column is the current sort.
    let nextSort (current : Option<ImageSortKey * bool>) (key : ImageSortKey) =
        match current with
        | Some (k, ascending) when k = key -> key, not ascending
        | _ -> key, true

    /// How a search is getting on, reported as it goes.
    type Progress =
        /// the server's answer: every candidate still Checking (those the pre-check
        /// kept), how many items were listed for the point, whether the footprints
        /// found them, and how many of the listed are of other targets
        /// (Listing.others, last in the list)
        | Listed  of array<StacCandidate> * matched : int * StacListing * otherTargets : int
        /// before the checks: the catalog's pages, then the pre-check; progress, total
        | Preparing of StacPreparation * int * int
        /// one candidate checked; None when the point is not (visibly) in the image.
        /// With the metadata values the image lists show, once the sidecars are there.
        | Checked of itemId : string * Option<StacCheck> * Option<StacImageValues>

    /// The sidecars one check needs: the mbi, and the statistics sidecar for the
    /// image size.
    let private sidecars (item : Item) : Task<Result<unit, string>> =
        task {
            let! mbi = download item.id item.assets.mbi
            let! _ =
                match item.assets.imageMetadata with
                | Some url -> download item.id url
                | None -> Task.FromResult(Ok "")
            match mbi with
            | Ok _ -> return Ok ()
            | Result.Error e -> return Result.Error e
        }

    /// A check that failed because SPICE could not place or turn something at the
    /// image's time: the loaded kernel does not cover it (InstrumentProjection's
    /// "SPICE has no position ..." / "SPICE cannot rotate ..."). A kernel that covers
    /// the time fixes these, unlike a sidecar without attitude.
    let isSpiceCoverage (error : string) =
        error.Contains "SPICE has no position" || error.Contains "SPICE cannot rotate"
        // metricsWith: an other target that SPICE cannot place relative to the body
        || error.Contains "SPICE cannot place"

    /// isSpiceCoverage without "cannot place": the kernel misses the spacecraft or
    /// its attitude at the image's time, whatever the image's target -- the only
    /// errors of a pre-check that hold for the real image too.
    let isKernelCoverage (error : string) =
        error.Contains "SPICE has no position" || error.Contains "SPICE cannot rotate"

    /// Said before searching when no kernel is loaded: every check would fail.
    [<Literal>]
    let noSpiceKernel = "no SPICE kernel loaded: checking an image's pointing needs one that covers its time. Load it in the top bar: Load SPICE kernel, next to Reference System"

    /// Runs one check (SPICE lookups): the viewer sets it to its background busy
    /// indicator, so a long check shows up there (CLAUDE.md, busy indicator).
    let mutable checkScope : (unit -> unit) -> unit = fun f -> f ()

    /// How many items' sidecars one search downloads and checks at most, newest
    /// first. With a SPICE projection method only the items the pre-check keeps
    /// count (see `run`); with the Mbi methods every listed one does. A narrower
    /// time range gets the older ones in.
    let checkLimit = 1000

    /// How many catalog items one search lists at most: the whole time range,
    /// whose items the pre-check sorts out without downloading (see `run`).
    let listLimit = 50000

    /// How many sidecar downloads run ahead of the checks. A search abandoned for a
    /// newer point leaves at most these behind (they finish into the cache).
    let downloadAhead = 16

    /// How long the mouse rests on a result row before its image is downloaded for
    /// the hover preview (docs/StacImageSearch.md).
    let previewDwellMs = 300

    /// The server's items for a point (listFor).
    type Listing =
        {
            /// listed for the scene body: the footprint hits, or the footprint-less ones
            items   : array<Item>
            /// listed for other bodies (isOtherTargetFor), checked by pointing alone;
            /// empty unless Filter.otherTargets
            others  : array<Item>
            /// how `items` came about
            listing : StacListing
        }

    /// How long a time range's listing is reused: the catalog may grow, but not
    /// within the minutes of looking at one area.
    let listingLifetime = TimeSpan.FromMinutes 10.0

    /// The time range's listing (the query without point and target), per catalog,
    /// range, limit and sign-in: it does not depend on the picked point, and listing a range
    /// of thousands of items takes many pages. Only complete listings are kept.
    let private listingCache =
        System.Collections.Concurrent.ConcurrentDictionary<string * Option<DateTime> * Option<DateTime> * int * int, DateTime * array<Item> * int>()

    /// Forget every kept listing (e.g. the catalog's content changed, or another
    /// sign-in may see other items).
    let clearListings () = listingCache.Clear()

    let private keepListing key (items : array<Item>) (matched : int) =
        let now = DateTime.UtcNow
        // each range's listing holds up to listLimit items: drop the expired ones
        for KeyValue (k, (at, _, _)) in listingCache.ToArray() do
            if now - at >= listingLifetime then listingCache.TryRemove k |> ignore
        listingCache.[key] <- (now, items, matched)

    /// The server's items for the point: those whose footprint contains it; when
    /// there are none, the ones without any footprint (catalogs that have not
    /// computed footprints yet, e.g. for a newly visited body). With
    /// Filter.otherTargets also the items listed for other bodies
    /// (isOtherTargetFor), checked by pointing after the others.
    /// `onPage` hears the time range's listing come in (items, matched); it stops
    /// between pages once `isStale` says so.
    let listForWith (onPage : int -> int -> unit) (isStale : unit -> bool)
                        (filter : Filter) (limit : int) (scene : Scene) : Task<Result<Listing, string>> =
        task {
            let ll = lonLat scene.point
            // The Distance filter is not sent: a catalog without hera:target_distance on
            // its items (as for sidecars without TRG_POS) then lists nothing at all,
            // whatever the range. PRo3D checks the distance itself (ImageFilter.valuesOfWith:
            // TRG_POS, else SPICE).
            let q = { point = Some ll; target = Some scene.body; from = filter.from; until = filter.until
                      distanceKm = None; limit = limit }
            let warnMore (matched : int) (listed : int) =
                if listed >= limit && matched > listed then
                    Log.warn "[STAC] the catalog matched %d items, only the newest %d are checked; narrow the time range" matched listed
            // the time range alone, without point and target: the footprint-less
            // fallback (such items often name no target either) and the other targets
            // are both in it, so one query serves both
            let everything () =
                task {
                    let key = filter.serverUrl.Trim(), filter.from, filter.until, limit, currentSignIn ()
                    match listingCache.TryGetValue key with
                    | true, (at, items, _) when DateTime.UtcNow - at < listingLifetime ->
                        return Ok items
                    | _ ->
                        let sw = Diagnostics.Stopwatch.StartNew()
                        match! searchWith onPage isStale filter.serverUrl { q with point = None; target = None } with
                        | Result.Error e -> return Result.Error e
                        | Ok (items, matched, complete) ->
                            Log.line "[STAC] listed %d of %d items of the time range in %.1f s" items.Length matched sw.Elapsed.TotalSeconds
                            // cut by the limit (not: items without image or sidecar, e.g.
                            // meshes, which the listing skips and the count includes)
                            if items.Length >= limit then
                                Log.warn "[STAC] the catalog has %d items in the time range, only the newest %d are looked at for images without footprint or of other targets; narrow the time range" matched items.Length
                            if complete then keepListing key items matched
                            return Ok items
                }
            // not those listed already: a server that ignores the target filter would
            // otherwise have an item in both lists, checked and counted twice
            let othersOf (listed : array<Item>) (all : array<Item>) =
                if not filter.otherTargets then [||]
                else
                    let ids = System.Collections.Generic.HashSet<string>(listed |> Array.map (fun i -> i.id))
                    all |> Array.filter (fun i -> isOtherTargetFor scene.body i && not (ids.Contains i.id))
            match! searchWith onPage isStale filter.serverUrl q with
            | Result.Error e -> return Result.Error e
            | Ok _ when isStale () -> return Ok { items = [||]; others = [||]; listing = ByFootprint }
            | Ok (items, matched, _) when items.Length > 0 ->
                warnMore matched items.Length
                if not filter.otherTargets then
                    return Ok { items = items; others = [||]; listing = ByFootprint }
                else
                    match! everything () with
                    | Result.Error e ->
                        // the footprint hits are still worth showing
                        Log.warn "[STAC] listing the items of other targets failed: %s" e
                        return Ok { items = items; others = [||]; listing = ByFootprint }
                    | Ok all -> return Ok { items = items; others = othersOf items all; listing = ByFootprint }
            | Ok _ ->
                match! everything () with
                | Result.Error e -> return Result.Error e
                | Ok all ->
                    let items = all |> Array.filter (isWithoutFootprintFor scene.body)
                    return Ok { items = items; others = othersOf items all; listing = WithoutFootprint }
        }

    /// listForWith without progress, to the end.
    let listFor (filter : Filter) (limit : int) (scene : Scene) : Task<Result<Listing, string>> =
        listForWith (fun _ _ -> ()) (fun () -> false) filter limit scene

    /// Search one point: ask the server, then check its hits against the images'
    /// own pointing, reporting each step. Ok (Some dropped): all hits checked;
    /// Ok None: abandoned because `isStale` said a newer point is waiting.
    ///
    /// Footprint hits whose pointing does not resolve are listed (in red): the
    /// footprint says they show the point. Footprint-less items and those of other
    /// targets are only listed when their pointing shows the point; unresolvable
    /// ones are just counted.
    ///
    /// The sidecars download in parallel, the checks run one at a time, in the
    /// server's order, the other targets last. A check casts no rays (see
    /// `metrics`), so it loads no KdTrees.
    let run (filter : Filter) (limit : int) (scene : Scene)
            (isStale : unit -> bool) (report : Progress -> unit) : Task<Result<Option<StacDropped>, string>> =
        task {
            // a server that does not say how many it matched: the first page's count
            match! listForWith (fun n total -> report (Preparing (Listing, n, max n total))) isStale filter limit scene with
            | Result.Error e -> return Result.Error e
            | Ok _ when isStale () -> return Ok None
            | Ok l ->
                let listing = l.listing
                let listed = Array.append l.items l.others
                let isOtherListed (i : int) = i >= l.items.Length
                // footprint hits are listed even when their pointing does not resolve
                // (in red); the others only when it shows the point
                let byPointingListed (i : int) = isOtherListed i || listing = WithoutFootprint
                // Pre-check (isSpicePose methods): every listed item's pointing from its
                // catalog entry, without a download. Only what it cannot rule out goes
                // on to the sidecars: the items that see the point, the footprint hits
                // (their own check says why one fails), and the ones it cannot judge.
                // An image outside the kernel's coverage costs a SPICE lookup here, not
                // a download -- so the whole time range can be listed, not only its
                // newest checkLimit.
                let predropped = ref StacDropped.none
                let stale = ref false
                let keptIdx = ResizeArray<int>()
                let sw = Diagnostics.Stopwatch.StartNew()
                checkScope (fun () ->
                    let mutable j = 0
                    while not stale.Value && j < listed.Length do
                        if j % 256 = 0 && isStale () then stale.Value <- true
                        else
                            if j % 256 = 0 && isSpicePose scene.projectionMethod then
                                report (Preparing (Prechecking, j, listed.Length))
                            // Only what holds for the real image drops it: not in the
                            // frame, or the kernel misses the spacecraft at its time.
                            // Any other error may be the stand-in's (an instrument
                            // spelled differently in the catalog, a target SPICE cannot
                            // place that the sidecar names otherwise): the sidecar decides.
                            match precheck (isOtherListed j) scene listed.[j] with
                            | Some (Ok None) -> ()
                            | Some (Result.Error e) when byPointingListed j && isKernelCoverage e ->
                                predropped.Value <- { predropped.Value with noSpiceCoverage = predropped.Value.noSpiceCoverage + 1 }
                            | _ -> keptIdx.Add j
                            j <- j + 1)
                if isSpicePose scene.projectionMethod then
                    Log.line "[STAC] pre-checked %d items in %.1f s: %d to download" listed.Length sw.Elapsed.TotalSeconds keptIdx.Count
                if stale.Value || isStale () then
                    return Ok None
                else
                    // the downloads are what costs: at most checkLimit, newest first
                    if keptIdx.Count > checkLimit then
                        Log.warn "[STAC] %d of %d listed items need their sidecars, only the newest %d are downloaded; narrow the time range" keptIdx.Count listed.Length checkLimit
                    let keptIdx = Array.init (min keptIdx.Count checkLimit) (fun k -> keptIdx.[k])
                    let items = keptIdx |> Array.map (fun j -> listed.[j])
                    let isOther (i : int) = isOtherListed keptIdx.[i]
                    let candidates =
                        items |> Array.mapi (fun i item ->
                            candidateOf (if isOther i then Some (otherTargetLabel item) else None) item StacCheck.Checking)
                    report (Listed (candidates, listed.Length, listing, l.others.Length))
                    // the sidecars of the next `downloadAhead` items download while
                    // the current one is checked
                    let downloads : array<Option<Task<Result<unit, string>>>> = Array.create items.Length None
                    let start (j : int) =
                        if j < items.Length && downloads.[j].IsNone then downloads.[j] <- Some (sidecars items.[j])
                    for j in 0 .. downloadAhead - 1 do start j
                    let mutable abandoned = false
                    let mutable dropped = predropped.Value
                    let mutable i = 0
                    while not abandoned && i < items.Length do
                        if isStale () then
                            abandoned <- true
                        else
                            let item = items.[i]
                            // nothing but the pointing says it shows the point: an
                            // unresolved one is counted, not listed (in red)
                            let byPointing = isOther i || listing = WithoutFootprint
                            start i
                            start (i + downloadAhead)
                            let! files =
                                match downloads.[i] with
                                | Some t -> t
                                | None -> sidecars item
                            // the shared filters, on the downloaded metadata by the library's
                            // own rules -- before the (costly) pointing check
                            let values =
                                match files with
                                | Ok () ->
                                    localImagePath item.id item.assets
                                    |> InstrumentMetadata.tryParseMetadataForImagePath
                                    |> ImageFilter.valuesOfWith (Some scene.body)
                                    |> Some
                                | Result.Error _ -> None
                            let passesFilters =
                                values |> Option.forall (ImageFilter.passesValues filter.bounds)
                            // what the image lists show: the same values as a library image's
                            let shown =
                                values |> Option.map (fun v ->
                                    { instrument = v.instrument; distanceKm = v.distance; resolution = v.resolution })
                            let check =
                                let resolved =
                                    match files with
                                    | Result.Error e -> Result.Error e
                                    | Ok () when not passesFilters -> Ok None
                                    | Ok () ->
                                        let r = ref (Ok None)
                                        checkScope (fun () -> r.Value <- metricsWith (isOther i) scene (localImagePath item.id item.assets))
                                        r.Value
                                match resolved, byPointing with
                                | _ when not passesFilters ->
                                    dropped <- { dropped with outsideFilters = dropped.outsideFilters + 1 }
                                    None
                                | Ok (Some m), _ when not (incidencePasses filter.incidence m.pointIncidenceDeg) ->
                                    dropped <- { dropped with outsideIncidence = dropped.outsideIncidence + 1 }
                                    None
                                | Ok (Some m), _ -> Some (Resolved m)
                                | Ok None, _ -> None
                                | Result.Error e, false -> Some (Unresolved e)
                                | Result.Error e, true when isSpiceCoverage e ->
                                    dropped <- { dropped with noSpiceCoverage = dropped.noSpiceCoverage + 1 }
                                    None
                                | Result.Error e, true ->
                                    dropped <- { dropped with count = dropped.count + 1; reason = dropped.reason |> Option.orElse (Some e) }
                                    None
                            report (Checked (item.id, check, shown))
                            i <- i + 1
                    return Ok (if abandoned then None else Some dropped)
        }

    /// `run` to the end, collected: the kept candidates, sorted, the server's
    /// match count, and how the list came about.
    let runToEnd (filter : Filter) (limit : int) (scene : Scene) : Task<Result<array<StacCandidate> * int * StacListing, string>> =
        task {
            let listed = ref ([||], 0, ByFootprint)
            let checks = System.Collections.Generic.Dictionary<string, Option<StacCheck> * Option<StacImageValues>>()
            let report = function
                | Preparing _ -> ()
                | Listed (candidates, matched, listing, _) -> listed.Value <- (candidates, matched, listing)
                | Checked (id, check, values) -> checks.[id] <- (check, values)
            match! run filter limit scene (fun () -> false) report with
            | Result.Error e -> return Result.Error e
            | Ok _ ->
                let candidates, matched, listing = listed.Value
                let kept =
                    candidates
                    |> Array.choose (fun c ->
                        match checks.TryGetValue c.itemId with
                        | true, (Some check, values) -> Some { c with check = check; values = values }
                        | _ -> None)
                    |> sortCandidates
                return Ok (kept, matched, listing)
        }

    /// Download all files of an item. Returns the local image path. All into one
    /// folder: when the Download Directory changed in between (a file finished in
    /// the old folder, the next went into the new one), it fails, so the image is
    /// never used without its sidecar.
    let fetch (itemId : string) (assets : StacAssets) : Task<Result<string, string>> =
        task {
            let! mbi = download itemId assets.mbi
            let! metadata =
                match assets.imageMetadata with
                | Some url -> download itemId url
                | None -> Task.FromResult(Ok "")
            let! image = download itemId assets.image
            let sameFolder (a : string) (b : string) =
                a = "" || String.Equals(Path.GetDirectoryName a, Path.GetDirectoryName b, StringComparison.OrdinalIgnoreCase)
            match mbi, metadata, image with
            | Ok mbi, Ok metadata, Ok image when not (sameFolder mbi image && sameFolder metadata image) ->
                return Result.Error (directoryChangedError assets.image)
            | Ok _, Ok _, Ok image -> return Ok image
            | Result.Error e, _, _ | _, Result.Error e, _ | _, _, Result.Error e -> return Result.Error e
        }

    /// The search a Worker runs: filter, scene, isStale, report.
    type SearchFunction = Filter -> Scene -> (unit -> bool) -> (Progress -> unit) -> Task<Result<Option<StacDropped>, string>>

    /// Runs searches off the UI thread, newest point wins: while one search runs,
    /// a different point replaces the pending one -- and makes the running search
    /// stop at its next candidate. A short settle delay lets a moving cursor come to
    /// rest before the server is asked. The point being searched, or the last one
    /// searched to the end, is not searched again unless forced (a click, a changed
    /// filter): a cursor jittering on the spot must not restart a long search.
    /// Remembers the last point, so a changed filter searches it again (Rerun).
    ///
    /// All mutable state is under `gate`; `post` runs outside it.
    type Worker(post : StacSearchMessage -> unit, runSearch : SearchFunction, settleMs : int) =
        let gate = obj()
        let mutable pending : Option<Filter * Scene> = None
        let mutable searches = 0
        /// the point being searched now
        let mutable current : Option<Filter * V2d * string> = None
        /// the last point searched to the end
        let mutable last : Option<Filter * V2d * string> = None
        let mutable lastScene : Option<Scene> = None
        let mutable cancelled = false
        /// counts Connect and Disconnect calls: an attempt that is no longer the
        /// latest when it returns is dropped
        let mutable connections = 0
        let wake = new SemaphoreSlim(0)

        /// Points closer than this (degrees) count as the same point: the result
        /// would not change, and every mouse move is a pick.
        let samePointDeg = 1e-5

        let key (filter : Filter) (scene : Scene) = filter, lonLat scene.point, scene.body

        let same (a : Option<Filter * V2d * string>) (filter : Filter, ll : V2d, body : string) =
            match a with
            | Some (f, l, b) ->
                f = filter && b = body
                && abs (l.X - ll.X) < samePointDeg && abs (l.Y - ll.Y) < samePointDeg
            | None -> false

        let take () =
            lock gate (fun () ->
                let p = pending
                pending <- None
                match p with
                | Some (filter, scene) ->
                    current <- Some (key filter scene)
                    cancelled <- false
                    searches <- searches + 1
                    Some (filter, scene, searches)
                | None -> None)

        let finish (completed : bool) =
            lock gate (fun () ->
                // abandoned: forget the point, so returning to it searches again
                last <- if completed then current else None
                current <- None)

        let loop =
            Task.Run(fun () ->
                task {
                    while true do
                        do! wake.WaitAsync()
                        if settleMs > 0 then do! Task.Delay settleMs
                        // absorb the wake-ups that piled up while settling
                        while wake.CurrentCount > 0 do wake.Wait 0 |> ignore
                        match take () with
                        | Some (filter, scene, s) ->
                            try
                                let ll = lonLat scene.point
                                post (QueryStarted { seq = s; body = scene.body; lon = ll.X; lat = ll.Y })
                                // a newer point waiting, or a cancel, makes this search stale
                                let isStale () = lock gate (fun () -> Option.isSome pending || cancelled)
                                let report = function
                                    | Preparing (phase, n, total) -> post (QueryProgress (s, phase, n, total))
                                    | Listed (candidates, matched, listing, others) -> post (QueryListed (s, candidates, matched, listing, others))
                                    | Checked (id, check, values) -> post (QueryChecked (s, id, check, values))
                                match! runSearch filter scene isStale report with
                                | Ok (Some dropped) ->
                                    finish true
                                    post (QueryFinished (s, Ok dropped))
                                | Ok None -> finish false
                                | Result.Error e ->
                                    finish false
                                    post (QueryFinished (s, Result.Error e))
                            with e ->
                                finish false
                                Log.warn "[STAC] search failed: %s" e.Message
                                post (QueryFinished (s, Result.Error e.Message))
                        | None -> ()
                } :> Task)

        new(post : StacSearchMessage -> unit) =
            // the whole time range where the pre-check spares the downloads, else
            // only what is checked
            Worker(post, (fun filter scene isStale report ->
                run filter (if isSpicePose scene.projectionMethod then listLimit else checkLimit) scene isStale report), 250)

        /// Search this point, unless it is being searched or was the last one searched
        /// to the end (with the same filter), and `force` is not set.
        member _.Search(filter : Filter, scene : Scene, force : bool) =
            let queued =
                lock gate (fun () ->
                    let k = key filter scene
                    if not force && (same current k || (same last k && Option.isNone pending)) then false
                    else
                        if force then last <- None
                        pending <- Some (filter, scene)
                        lastScene <- Some scene
                        true)
            if queued then wake.Release() |> ignore

        /// A preview pick: searched once the cursor rests, skipped when unchanged.
        member x.Search(filter : Filter, scene : Scene) = x.Search(filter, scene, false)

        /// Search the last point again although it has not moved, with a changed
        /// filter (server, time range, incidence). Nothing when no point was searched yet.
        member x.Rerun(filter : Filter) =
            match lock gate (fun () -> lastScene) with
            | Some scene -> x.Search(filter, scene, true)
            | None -> ()

        /// Search this point even if it was the last one (a click).
        member x.SearchNow(filter : Filter, scene : Scene) = x.Search(filter, scene, true)

        /// Stop the running search at its next candidate and drop a pending one
        /// (the results were cleared).
        member _.Cancel() =
            lock gate (fun () ->
                pending <- None
                cancelled <- true
                last <- None)

        member _.Fetch(itemId : string, assets : StacAssets) =
            Task.Run(fun () ->
                task {
                    let! result =
                        task {
                            try return! fetch itemId assets
                            with e -> return Result.Error e.Message
                        }
                    post (FetchFinished (itemId, result))
                } :> Task) |> ignore

        /// The mouse entered a result row whose image is not downloaded: after a short
        /// rest, PreviewDue asks for it (the model drops it if the row is no longer
        /// hovered), so sweeping over the list downloads nothing.
        member _.PreviewAfter(itemId : string) =
            Task.Run(fun () ->
                task {
                    do! Task.Delay previewDwellMs
                    post (PreviewDue itemId)
                } :> Task) |> ignore

        /// Ask the catalog, with this sign-in or none, off the update thread. On
        /// success the sign-in becomes the session's (signIn); a refused one changes
        /// nothing. Posts ConnectFinished either way.
        member _.Connect(serverUrl : string, user : Option<string * Secret>) =
            let generation = lock gate (fun () -> connections <- connections + 1; connections)
            Task.Run(fun () ->
                task {
                    let header = user |> Option.map (fun (name, password) -> basicAuth name password)
                    let! result =
                        task {
                            match header with
                            // Basic auth is the password in clear text: not over plain http
                            | Some _ when not (allowsCredentials serverUrl) ->
                                return ProbeFailed "signing in needs an https catalog URL: over http the password would travel unencrypted"
                            | _ ->
                                try return! probe serverUrl header
                                with e -> return ProbeFailed e.Message
                        }
                    // a Disconnect (or a newer attempt) since: install nothing. The check
                    // and the install in one step under `gate`, as Disconnect's signOut: a
                    // Disconnect cannot slip in between and be overwritten.
                    let current =
                        lock gate (fun () ->
                            if connections = generation then
                                match result, header with
                                | ProbeOk, Some h -> signIn serverUrl h
                                | ProbeOk, None -> signOut ()
                                | _ -> ()
                                true
                            else false)
                    if current then post (ConnectFinished (user |> Option.map fst, result))
                } :> Task) |> ignore

        /// Forget the sign-in and stop searching. An attempt still running is ignored
        /// when it comes back. The listed thumbnails are no longer served either.
        member x.Disconnect() =
            lock gate (fun () ->
                connections <- connections + 1
                signOut ())
            clearOverviews ()
            x.Cancel()
