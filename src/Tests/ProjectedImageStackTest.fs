module ProjectedImageStackTest

open System
open Expecto
open Aardvark.Base
open Aardvark.Rendering
open FSharp.Data.Adaptive

open PRo3D.ImageMapping
open PRo3D.Core

// Pure model tests for the multi-image projection stack (see
// plans/multiImageProjection.md): effectiveStack composition, the stack
// actions, sorting-vs-stack independence, and the COP sidecar fallbacks
// (per-image time from the file name, metres-vs-km auto-detection).

let private mkImage (name : string) (distance : float) (time : DateTime) : ProjectedImageModel =
    { ProjectedImageApp.initial with
        id = Guid.NewGuid()
        texture = name
        distance = distance
        time = time }

let private mkModel (images : ProjectedImageModel list) : ProjectedImageListModel =
    { ProjectedImageListModel.initial with images = IndexList.ofList images }

let private stackIds (m : ProjectedImageListModel) =
    m.stack |> IndexList.toList

let tests () =
    testList "projectedImageStack" [

        testList "effectiveStack" [
            test "hovering a library image previews it on top" {
                let a = mkImage "a" 1.0 DateTime.MinValue
                let b = mkImage "b" 2.0 DateTime.MinValue
                let m = { mkModel [a; b] with stack = IndexList.ofList [a.id]; hoveredImage = Some b.id }
                let eff = ProjectedImageListModel.effectiveStack m |> IndexList.toList
                Expect.equal eff [a.id; b.id] "hovered image must be appended as the TOP layer"
            }

            test "hovering an image already in the stack adds no duplicate layer" {
                let a = mkImage "a" 1.0 DateTime.MinValue
                let b = mkImage "b" 2.0 DateTime.MinValue
                let m = { mkModel [a; b] with stack = IndexList.ofList [a.id; b.id]; hoveredImage = Some a.id }
                let eff = ProjectedImageListModel.effectiveStack m |> IndexList.toList
                Expect.equal eff [a.id; b.id] "the stack must be unchanged"
            }

            test "no hover means the plain stack" {
                let a = mkImage "a" 1.0 DateTime.MinValue
                let m = { mkModel [a] with stack = IndexList.ofList [a.id] }
                let eff = ProjectedImageListModel.effectiveStack m |> IndexList.toList
                Expect.equal eff [a.id] "stack passes through"
            }

            test "a full stack plus hover preview drops the BOTTOM layer, not the preview" {
                let images = List.init (ProjectedImages.maxCount + 1) (fun i -> mkImage (string i) (float i) DateTime.MinValue)
                let inStack = images |> List.take ProjectedImages.maxCount
                let hovered = images |> List.last
                let m =
                    { mkModel images with
                        stack = inStack |> List.map (fun i -> i.id) |> IndexList.ofList
                        hoveredImage = Some hovered.id }
                let eff = ProjectedImageListModel.effectiveStack m |> IndexList.toList
                Expect.equal eff.Length ProjectedImages.maxCount "capped at maxCount"
                Expect.equal (List.last eff) hovered.id "the preview must be the visible top layer"
                Expect.isFalse (List.contains (inStack.Head.id) eff) "the bottom stack layer gives way"
            }
        ]

        testList "projectionMode" [
            let a = mkImage "a" 1.0 DateTime.MinValue
            let b = mkImage "b" 2.0 DateTime.MinValue
            let c = mkImage "c" 3.0 DateTime.MinValue
            let m = { mkModel [a; b; c] with stack = IndexList.ofList [a.id; b.id]; selectedImage = Some c.id }
            let eff (m : ProjectedImageListModel) = ProjectedImageListModel.effectiveStack m |> IndexList.toList

            test "FullStack: the stack, the hover on top" {
                Expect.equal (eff m) [a.id; b.id] "the whole stack"
                Expect.equal (eff { m with hoveredImage = Some c.id }) [a.id; b.id; c.id] "hover previewed on top"
            }
            test "Selected: the selected image only, the hovered one instead while hovered" {
                let m = { m with projectionMode = ProjectionStackMode.Selected }
                Expect.equal (eff m) [c.id] "the selected image, though not on the stack"
                Expect.equal (eff { m with hoveredImage = Some a.id }) [a.id] "the hovered image alone"
                Expect.isEmpty (eff { m with selectedImage = None }) "nothing selected: nothing projected"
            }
            test "FirstInStack: the top of the stack only, the hovered one instead while hovered" {
                let m = { m with projectionMode = ProjectionStackMode.FirstInStack }
                Expect.equal (eff m) [b.id] "the top layer"
                Expect.equal (eff { m with hoveredImage = Some c.id }) [c.id] "the hovered image alone"
                Expect.isEmpty (eff { m with stack = IndexList.empty }) "an empty stack: nothing projected"
            }
            test "FirstInStack: a drag shows the top the drop would give" {
                let m = { m with projectionMode = ProjectionStackMode.FirstInStack; hoveredImage = Some a.id; stackDrag = Some { image = a.id; target = Some 1 } }
                Expect.equal (eff m) [a.id] "a dragged to the top"
                let m = { m with stackDrag = Some { image = b.id; target = Some 0 }; hoveredImage = Some b.id }
                Expect.equal (eff m) [a.id] "b dragged to the bottom leaves a on top"
            }
        ]

        testList "stacImages" [
            let assets = { mbi = "http://127.0.0.1/x.mbi.json"; image = "http://127.0.0.1/x.png"; imageMetadata = None; overview = None }
            let candidate (id : string) =
                { itemId = id; collection = "c"; title = id; time = DateTime(2027, 3, 21); instrument = "AFC1"
                  assets = assets; check = StacCheck.Checking; values = None; otherTarget = None }
            let connected =
                { mkModel [] with
                    stacSearch =
                        { StacSearchModel.initial with
                            connection = Connected None
                            candidates = IndexList.ofList [candidate "x"; candidate "y"] } }
            let stac msg m = ProjectedImageListApp.update m (StacMessage msg)
            // a download finished for a file already previewed: no loadFile, no disk
            let withPreview (m : ProjectedImageListModel) =
                let img = mkImage "C:/cache/x/x.png" 1.0 DateTime.MinValue
                { m with stacImages = HashMap.single img.id img }, img

            test "a preview is found by tryFind, so it renders like a library image" {
                let m, img = withPreview connected
                Expect.equal (ProjectedImageListModel.tryFind img.id m |> Option.map (fun i -> i.id)) (Some img.id) "found"
            }

            test "resting on a row downloads it; the finished download is a hover preview" {
                let m = connected |> stac (HoverCandidate (Some "x"))
                Expect.isNone m.hoveredImage "nothing to preview yet"
                let m = m |> stac (PreviewDue "x")
                Expect.isTrue (HashSet.contains "x" m.stacSearch.downloading) "downloading"
                let m, img = withPreview m
                let m = m |> stac (FetchFinished ("x", Ok img.texture))
                Expect.isEmpty (m.images |> IndexList.toList) "not in the library"
                Expect.isEmpty (stackIds m) "not on the stack"
                Expect.equal m.hoveredImage (Some img.id) "previewed while hovered"
                Expect.equal (ProjectedImageListModel.effectiveStack m |> IndexList.toList) [img.id] "projected"
                let m = m |> stac (HoverCandidate None)
                Expect.isEmpty (ProjectedImageListModel.effectiveStack m |> IndexList.toList) "gone when the mouse leaves"
            }

            test "PreviewDue for a row no longer hovered downloads nothing" {
                let m = connected |> stac (HoverCandidate (Some "x")) |> stac (HoverCandidate None) |> stac (PreviewDue "x")
                Expect.isEmpty (m.stacSearch.downloading |> HashSet.toList) "no download"
            }

            test "+ on a previewed row puts it on the stack, selected, not into the library, no download" {
                let m, img = withPreview connected
                let m = { m with stacSearch = { m.stacSearch with fetched = HashMap.single "x" img.id } }
                let m = m |> stac (Fetch "x")
                Expect.isEmpty (m.stacSearch.downloading |> HashSet.toList) "nothing downloaded"
                Expect.isEmpty (m.images |> IndexList.toList) "not in the library"
                Expect.isTrue (HashMap.containsKey img.id m.stacImages) "kept as a STAC image, same id"
                Expect.equal (stackIds m) [img.id] "on the stack"
                Expect.equal m.selectedImage (Some img.id) "selected"
            }

            test "+ while downloading: library and stack when it finishes" {
                let m = connected |> stac (Fetch "x")
                Expect.isTrue (HashSet.contains "x" m.stacSearch.downloading) "downloading"
                let m, img = withPreview m
                let m = m |> stac (FetchFinished ("x", Ok img.texture))
                Expect.equal (stackIds m) [img.id] "on the stack"
                Expect.equal m.selectedImage (Some img.id) "selected"
                Expect.isEmpty (m.images |> IndexList.toList) "not in the library"
                Expect.isEmpty (m.stacSearch.addWhenFetched |> HashSet.toList) "request done"
            }

            test "a click on the name selects (not library, not stack); again deselects" {
                let m = connected |> stac (SelectCandidate "x")
                let m, img = withPreview m
                let m = m |> stac (FetchFinished ("x", Ok img.texture))
                Expect.equal m.selectedImage (Some img.id) "selected"
                Expect.isEmpty (m.images |> IndexList.toList) "not in the library"
                Expect.equal (ProjectedImageListModel.tryFind img.id m |> Option.map (fun i -> i.id)) (Some img.id) "found for the Selected Image panel"
                Expect.isEmpty (stackIds m) "not on the stack"
                let m = m |> stac (SelectCandidate "x")
                Expect.isNone m.selectedImage "deselected"
            }

            test "a failed preview download sets no error status" {
                let m = connected |> stac (HoverCandidate (Some "x")) |> stac (PreviewDue "x")
                let m = m |> stac (FetchFinished ("x", Result.Error "timeout"))
                Expect.equal m.stacSearch.status StacSearchStatus.Idle "status untouched"
            }

            test "the bin removes downloaded images from library and stack" {
                // a folder PRo3D made: named like one, with its marker
                let folder = PRo3D.GIS.StacSearch.itemDirectory ("item-" + Guid.NewGuid().ToString "N")
                IO.Directory.CreateDirectory folder |> ignore
                PRo3D.GIS.StacSearch.markItemFolder folder
                try
                    let cached = mkImage (IO.Path.Combine(folder, "x.png")) 1.0 DateTime.MinValue
                    let local = mkImage "C:/data/a.png" 1.0 DateTime.MinValue
                    let m =
                        { mkModel [local; cached] with
                            stack = IndexList.ofList [local.id; cached.id]
                            selectedImage = Some cached.id
                            hoveredImage = Some cached.id }
                    // the bin asks first; its Delete drops them
                    let m = m |> stac ClearCache |> stac ConfirmClearCache
                    Expect.equal (m.images |> IndexList.toList |> List.map (fun i -> i.id)) [local.id] "only the local image stays"
                    Expect.equal (stackIds m) [local.id] "stack likewise"
                    Expect.isNone m.selectedImage "selection gone"
                    Expect.isNone m.hoveredImage "hover gone"
                finally
                    try IO.Directory.Delete(folder, true) with _ -> ()
            }

            test "the bin removes downloaded images that are only on the stack" {
                let m, img = withPreview connected
                let m = { m with stacSearch = { m.stacSearch with fetched = HashMap.single "x" img.id } }
                let m = m |> stac (Fetch "x")
                Expect.equal (stackIds m) [img.id] "on the stack"
                let m = m |> stac ClearCache |> stac ConfirmClearCache
                Expect.isEmpty (stackIds m) "off the stack"
                Expect.isNone m.selectedImage "selection gone"
                Expect.isTrue (HashMap.isEmpty m.stacImages) "no STAC image left"
            }

            test "clearing the results keeps the images on the stack or selected, drops the rest" {
                let m, img = withPreview connected
                let other = mkImage "C:/cache/y/y.png" 1.0 DateTime.MinValue
                let m =
                    { m with
                        stacImages = m.stacImages |> HashMap.add other.id other
                        stacSearch = { m.stacSearch with fetched = HashMap.ofList ["x", img.id; "y", other.id] } }
                let m = m |> stac (Fetch "x") |> stac ClearResults
                Expect.equal (stackIds m) [img.id] "still on the stack"
                Expect.equal m.selectedImage (Some img.id) "still selected"
                Expect.isTrue (HashMap.containsKey img.id m.stacImages) "kept"
                Expect.isFalse (HashMap.containsKey other.id m.stacImages) "the unheld preview goes"
            }

            test "a STAC image whose result is gone goes once the stack and the selection let go" {
                let m, img = withPreview connected
                let m = { m with stacSearch = { m.stacSearch with fetched = HashMap.single "x" img.id } }
                let m = m |> stac (Fetch "x") |> stac ClearResults
                let m = ProjectedImageListApp.update m (RemoveFromStack img.id)
                Expect.isTrue (HashMap.containsKey img.id m.stacImages) "still selected: kept"
                let m = ProjectedImageListApp.update m (SelectImage img.id)
                Expect.isNone m.selectedImage "deselected"
                Expect.isTrue (HashMap.isEmpty m.stacImages) "nothing holds it: gone"
                Expect.isTrue (HashMap.isEmpty m.stacSearch.fetched) "and forgotten"
            }

            test "the Selected Image panel's edits apply to a STAC image" {
                let m, img = withPreview connected
                let m = ProjectedImageListApp.update m (ImageMessage (img.id, SetColorMap ColorMap.Viridis))
                Expect.equal (HashMap.tryFind img.id m.stacImages |> Option.map (fun i -> i.colorMap)) (Some ColorMap.Viridis) "colour map changed"
            }

            test "a preview download that finishes after its result left the list is not kept" {
                let m = connected |> stac (HoverCandidate (Some "x")) |> stac (PreviewDue "x")
                let m = { m with stacSearch = { m.stacSearch with candidates = IndexList.ofList [candidate "y"] } }
                let m, img = withPreview m
                let m = { m with stacImages = HashMap.empty }
                // no loadFile for a missing file: seed it as a library-free existing preview
                let m = { m with stacImages = HashMap.single img.id img }
                let m = m |> stac (FetchFinished ("x", Ok img.texture))
                Expect.isTrue (HashMap.isEmpty m.stacImages) "orphan preview dropped"
                Expect.isFalse (HashMap.containsKey "x" m.stacSearch.fetched) "and forgotten"
                Expect.isNone m.hoveredImage "nothing previewed"
            }

            test "clearing the results ends a hovered row's preview" {
                let m, img = withPreview connected
                let m = { m with stacSearch = { m.stacSearch with fetched = HashMap.single "x" img.id } }
                let m = m |> stac (HoverCandidate (Some "x"))
                Expect.equal (ProjectedImageListModel.effectiveStack m |> IndexList.toList) [img.id] "previewed"
                let m = m |> stac ClearResults
                Expect.isNone m.hoveredImage "hover gone with its row"
                Expect.isEmpty (ProjectedImageListModel.effectiveStack m |> IndexList.toList) "nothing projected"
            }
        ]

        testList "stack actions" [
            test "selecting a stack row selects that image, shared with the library and the Image Search" {
                let a = mkImage "a" 1.0 DateTime.MinValue
                let b = mkImage "b" 2.0 DateTime.MinValue
                // b downloaded from the catalog: on the stack, not in the library
                let m =
                    { mkModel [a] with
                        stacImages = HashMap.single b.id b
                        stack = IndexList.ofList [a.id; b.id]
                        stacSearch = { StacSearchModel.initial with fetched = HashMap.single "item-b" b.id } }
                let m = ProjectedImageListApp.update m (SelectImage b.id)
                Expect.equal m.selectedImage (Some b.id) "selected from the stack"
                Expect.equal (ProjectedImageListApp.stacImage "item-b" m |> Option.map (fun i -> i.id)) m.selectedImage "the Image Search row's image is the selected one"
                let m = ProjectedImageListApp.update m (SelectImage a.id)
                Expect.equal m.selectedImage (Some a.id) "a library image selected from the stack"
                Expect.isTrue (HashMap.containsKey b.id m.stacImages) "still on the stack: kept"
                let m = ProjectedImageListApp.update m (SelectImage a.id)
                Expect.isNone m.selectedImage "again: deselected"
            }

            test "AddToStack appends on top, ignores duplicates and unknown ids" {
                let a = mkImage "a" 1.0 DateTime.MinValue
                let b = mkImage "b" 2.0 DateTime.MinValue
                let m = mkModel [a; b]
                let m = ProjectedImageListApp.update m (AddToStack a.id)
                let m = ProjectedImageListApp.update m (AddToStack b.id)
                Expect.equal (stackIds m) [a.id; b.id] "bottom -> top order of addition"
                let m = ProjectedImageListApp.update m (AddToStack a.id)
                Expect.equal (stackIds m) [a.id; b.id] "adding again must not duplicate"
                let m = ProjectedImageListApp.update m (AddToStack (Guid.NewGuid()))
                Expect.equal (stackIds m) [a.id; b.id] "ids without a library image are ignored"
            }

            test "AddToStack stops at the cap" {
                let images = List.init (ProjectedImages.maxCount + 3) (fun i -> mkImage (string i) (float i) DateTime.MinValue)
                let m =
                    images
                    |> List.fold (fun m img -> ProjectedImageListApp.update m (AddToStack img.id)) (mkModel images)
                Expect.equal m.stack.Count ProjectedImages.maxCount "the stack never exceeds maxCount"
            }

            test "MoveInStack clamps at both ends" {
                let a = mkImage "a" 1.0 DateTime.MinValue
                let b = mkImage "b" 2.0 DateTime.MinValue
                let c = mkImage "c" 3.0 DateTime.MinValue
                let m = { mkModel [a; b; c] with stack = IndexList.ofList [a.id; b.id; c.id] }
                let m1 = ProjectedImageListApp.update m (MoveInStack (b.id, 99))
                Expect.equal (stackIds m1) [a.id; c.id; b.id] "over-the-top moves clamp to the top"
                let m2 = ProjectedImageListApp.update m (MoveInStack (b.id, -5))
                Expect.equal (stackIds m2) [b.id; a.id; c.id] "below-the-bottom moves clamp to the bottom"
                let m3 = ProjectedImageListApp.update m (MoveInStack (Guid.NewGuid(), 1))
                Expect.equal (stackIds m3) (stackIds m) "unknown ids are a no-op"
            }

            test "RemoveFromStack removes exactly the given layer" {
                let a = mkImage "a" 1.0 DateTime.MinValue
                let b = mkImage "b" 2.0 DateTime.MinValue
                let m = { mkModel [a; b] with stack = IndexList.ofList [a.id; b.id] }
                let m = ProjectedImageListApp.update m (RemoveFromStack a.id)
                Expect.equal (stackIds m) [b.id] "only the removed id goes"
            }

            // the colleague's report: removing the last stack image left it projected,
            // through every search and OPC reload. The stack row's ✕ removes the row
            // under the mouse, which never gets its mouseleave.
            test "RemoveFromStack of the hovered image projects nothing more" {
                let a = mkImage "a" 1.0 DateTime.MinValue
                let m = { mkModel [a] with stack = IndexList.ofList [a.id]; hoveredImage = Some a.id }
                let m = ProjectedImageListApp.update m (RemoveFromStack a.id)
                Expect.isEmpty (stackIds m) "the stack is empty"
                Expect.isNone m.hoveredImage "its hover ended with it"
                Expect.isEmpty (ProjectedImageListModel.effectiveStack m |> IndexList.toList) "nothing projected"
            }

            test "RemoveFromStack keeps another row's hover" {
                let a = mkImage "a" 1.0 DateTime.MinValue
                let b = mkImage "b" 2.0 DateTime.MinValue
                let m = { mkModel [a; b] with stack = IndexList.ofList [a.id]; hoveredImage = Some b.id }
                let m = ProjectedImageListApp.update m (RemoveFromStack a.id)
                Expect.equal m.hoveredImage (Some b.id) "b is still hovered"
            }

            test "ClearHover (mouse left the panel) ends every hover, not a drag" {
                let a = mkImage "a" 1.0 DateTime.MinValue
                let m = { mkModel [a] with hoveredImage = Some a.id; stacSearch = { StacSearchModel.initial with hovered = Some "x" } }
                let cleared = ProjectedImageListApp.update m ClearHover
                Expect.isNone cleared.hoveredImage "no image hovered"
                Expect.isNone cleared.stacSearch.hovered "no result row hovered"
                let dragging = { m with stack = IndexList.ofList [a.id]; stackDrag = Some { image = a.id; target = None } }
                Expect.equal (ProjectedImageListApp.update dragging ClearHover).hoveredImage (Some a.id) "the dragged row stays held"
            }

            test "sorting the library touches neither stack nor selection" {
                let a = mkImage "a" 3.0 (DateTime(2027, 3, 1))
                let b = mkImage "b" 1.0 (DateTime(2027, 2, 1))
                let c = mkImage "c" 2.0 (DateTime(2027, 4, 1))
                let m =
                    { mkModel [a; b; c] with
                        stack = IndexList.ofList [c.id; a.id]
                        selectedImage = Some a.id }
                let sorted = ProjectedImageListApp.update m SortEntriesByDistance
                Expect.equal (sorted.images |> IndexList.toList |> List.map (fun i -> i.texture)) ["b"; "c"; "a"] "library sorted by distance"
                Expect.equal (stackIds sorted) [c.id; a.id] "the stack must not move"
                Expect.equal sorted.selectedImage (Some a.id) "selection must survive"
                let sorted2 = ProjectedImageListApp.update sorted SortEntriesByDate
                Expect.equal (sorted2.images |> IndexList.toList |> List.map (fun i -> i.texture)) ["b"; "a"; "c"] "library sorted by date"
                Expect.equal (stackIds sorted2) [c.id; a.id] "the stack must still not move"
            }
        ]

        // docs/ProjectedImageVisibility.md
        testList "visibility" [
            let a = mkImage "a" 1.0 DateTime.MinValue
            let b = mkImage "b" 2.0 DateTime.MinValue
            let c = mkImage "c" 3.0 DateTime.MinValue
            let m = { mkModel [a; b; c] with stack = IndexList.ofList [a.id; b.id]; selectedImage = Some c.id }
            let eff (m : ProjectedImageListModel) = ProjectedImageListModel.effectiveStack m |> IndexList.toList

            test "a hidden stack image keeps its place but is not projected" {
                let m = ProjectedImageListApp.update m (ToggleHiddenInStack a.id)
                Expect.equal (stackIds m) [a.id; b.id] "still on the stack"
                Expect.equal (eff m) [b.id] "not projected"
                let m = ProjectedImageListApp.update m (ToggleHiddenInStack a.id)
                Expect.equal (eff m) [a.id; b.id] "shown again"
            }

            test "only stack images can be hidden" {
                let m = ProjectedImageListApp.update m (ToggleHiddenInStack c.id)
                Expect.isEmpty m.hiddenInStack "c is not on the stack"
            }

            test "hovering a hidden stack row does not project it, nor fade the others" {
                let m = { ProjectedImageListApp.update m (ToggleHiddenInStack a.id) with hoveredImage = Some a.id }
                Expect.equal (eff m) [b.id] "still hidden"
                Expect.isNone (ProjectedImageListModel.stackFocus m) "no focus on a hidden layer"
                // the one-image modes show a hovered row alone: not a hidden one
                Expect.equal (eff { m with projectionMode = ProjectionStackMode.FirstInStack }) [b.id] "FirstInStack: the top visible image"
                Expect.equal (eff { m with projectionMode = ProjectionStackMode.Selected }) [c.id] "Selected: the selected image"
            }

            test "FirstInStack shows the topmost visible image; Selected ignores per-image hiding" {
                let m = ProjectedImageListApp.update m (ToggleHiddenInStack b.id)
                Expect.equal (eff { m with projectionMode = ProjectionStackMode.FirstInStack }) [a.id] "b hidden: a"
                let m = { m with selectedImage = Some b.id; projectionMode = ProjectionStackMode.Selected }
                Expect.equal (eff m) [b.id] "picked explicitly"
            }

            test "hiding all projects nothing, in every mode and on hover" {
                let m = ProjectedImageListApp.update { m with hoveredImage = Some c.id } ToggleProjectionsHidden
                for mode in [ ProjectionStackMode.FullStack; ProjectionStackMode.Selected; ProjectionStackMode.FirstInStack ] do
                    Expect.isEmpty (eff { m with projectionMode = mode }) $"{mode}: nothing"
                let m = ProjectedImageListApp.update m ToggleProjectionsHidden
                Expect.equal (eff m) [a.id; b.id; c.id] "back, with the hover preview"
            }

            test "removing a hidden image from the stack forgets that it was hidden" {
                let m = ProjectedImageListApp.update m (ToggleHiddenInStack a.id)
                let m = ProjectedImageListApp.update m (RemoveFromStack a.id)
                Expect.isEmpty m.hiddenInStack "gone with it"
                let m = ProjectedImageListApp.update m (AddToStack a.id)
                Expect.equal (eff m) [b.id; a.id] "added again: shown"
            }
        ]

        testList "copSidecarFallbacks" [
            // the COP delivery's defects, distilled (docs/COP-sidecar-issues.md)
            let copSidecar = """{
                "instrument": "AFC1",
                "fits_hdu_headers": [ {
                    "INSTRUME": { "value": "AFC1", "comment": "" },
                    "DATE":     { "value": "2027-02-05T01:00:00.000", "comment": "constant across the delivery" },
                    "DATE-OBS": { "value": "AFC1-Synthetic", "comment": "not a date" },
                    "SPICE_MK": { "value": "", "comment": "name only in the comment" },
                    "TARGET":   { "value": "Didymos", "comment": "" },
                    "SUN_POSX": { "value": -67289534067.9055, "comment": "metres despite [km]" },
                    "SUN_POSY": { "value": -132073164991.70976, "comment": "" },
                    "SUN_POSZ": { "value": -55805082163.72677, "comment": "" },
                    "EARTPOSX": { "value": 0.0, "comment": "" },
                    "EARTPOSY": { "value": 0.0, "comment": "" },
                    "EARTPOSZ": { "value": 0.0, "comment": "" },
                    "TRG_POSX": { "value": -11082.237154245377, "comment": "" },
                    "TRG_POSY": { "value": -6034.208193421364, "comment": "" },
                    "TRG_POSZ": { "value": -7821.941547095776, "comment": "" },
                    "SC_QUAT0": { "value": 0.7028475895867948, "comment": "" },
                    "SC_QUAT1": { "value": 0.4412388066043912, "comment": "" },
                    "SC_QUAT2": { "value": -0.2038905891274264, "comment": "" },
                    "SC_QUAT3": { "value": 0.5193671235490709, "comment": "" }
                } ],
                "bands": [ { "label": "", "file_path": "" } ]
            }"""

            test "file-name timestamp beats the delivery-constant DATE" {
                match InstrumentMetadata.Tiff_Mbi_Json.tryParseJsonForFile (Some "HERA_AFC_2317_20270301_040000_COP.png") copSidecar with
                | Result.Ok mbi ->
                    Expect.equal (mbi.obs_date.ToUniversalTime()) (DateTime(2027, 3, 1, 4, 0, 0, DateTimeKind.Utc)) "obs time must come from the file name (UTC)"
                | Result.Error e -> failtestf "parse failed: %A" e
            }

            test "without a file name, DATE remains the last resort" {
                match InstrumentMetadata.Tiff_Mbi_Json.tryParseJson copSidecar with
                | Result.Ok mbi ->
                    Expect.equal (mbi.obs_date.ToUniversalTime()) (DateTime(2027, 2, 5, 1, 0, 0, DateTimeKind.Utc)) "falls back to DATE (UTC)"
                | Result.Error e -> failtestf "parse failed: %A" e
            }

            test "metre positions are detected via the sun distance and normalized to km" {
                match InstrumentMetadata.Tiff_Mbi_Json.tryParseJson copSidecar with
                | Result.Ok mbi ->
                    let au = 1.495978707e8
                    let sunAu = mbi.sunPos.Length / au
                    Expect.isTrue (sunAu > 0.9 && sunAu < 1.3) (sprintf "sun distance must land near 1 AU in km (got %.3f AU)" sunAu)
                    Expect.floatClose Accuracy.low mbi.targetPos.Length 14.846 "target position scales with the same factor (km)"
                | Result.Error e -> failtestf "parse failed: %A" e
            }

            test "empty SPICE_MK and filled TARGET are read as intended" {
                match InstrumentMetadata.Tiff_Mbi_Json.tryParseJson copSidecar with
                | Result.Ok mbi ->
                    Expect.isNone mbi.spiceMk "empty string must not count as a kernel name"
                    Expect.equal mbi.target (Some "Didymos") "TARGET is the projection body"
                | Result.Error e -> failtestf "parse failed: %A" e
            }

            test "km positions stay untouched" {
                // a Mars-era sidecar: sun at ~1.5 AU in km
                let marsish = copSidecar.Replace("-67289534067.9055", "-224000000.0")
                                        .Replace("-132073164991.70976", "0.0")
                                        .Replace("-55805082163.72677", "0.0")
                match InstrumentMetadata.Tiff_Mbi_Json.tryParseJson marsish with
                | Result.Ok mbi ->
                    Expect.floatClose Accuracy.medium mbi.sunPos.Length 2.24e8 "km values must not be rescaled"
                | Result.Error e -> failtestf "parse failed: %A" e
            }

            test "obs_date is held as UTC, whichever fallback produced it" {
                // DateTime equality ignores the kind: a Local obs_date compared against
                // a UTC scene time is off by the machine's UTC offset (#741)
                match InstrumentMetadata.Tiff_Mbi_Json.tryParseJsonForFile (Some "HERA_AFC_2317_20270301_040000_COP.png") copSidecar,
                      InstrumentMetadata.Tiff_Mbi_Json.tryParseJson copSidecar with
                | Result.Ok fromName, Result.Ok fromDate ->
                    Expect.equal fromName.obs_date.Kind DateTimeKind.Utc "file-name timestamp: UTC kind"
                    Expect.equal fromName.obs_date (DateTime(2027, 3, 1, 4, 0, 0, DateTimeKind.Utc)) "file-name timestamp: 04:00 UTC without conversion"
                    Expect.equal fromDate.obs_date.Kind DateTimeKind.Utc "DATE: UTC kind"
                    Expect.equal fromDate.obs_date (DateTime(2027, 2, 5, 1, 0, 0, DateTimeKind.Utc)) "DATE: 01:00 UTC without conversion"
                | r -> failtestf "parse failed: %A" r
            }

            test "file names without a timestamp yield no time" {
                Expect.isNone
                    (InstrumentMetadata.Tiff_Mbi_Json.tryParseTimestampFromFileName "HSH_0CR7B2_250312T062000_1B_Stacked.tif")
                    "the yyMMddTHHmmss convention must not be misparsed"
                Expect.equal
                    (InstrumentMetadata.Tiff_Mbi_Json.tryParseTimestampFromFileName "HERA_AFC_2317_20270301_040000_COP.png"
                     |> Option.map (fun d -> d.ToUniversalTime()))
                    (Some (DateTime(2027, 3, 1, 4, 0, 0, DateTimeKind.Utc)))
                    "the _yyyyMMdd_HHmmss_ convention parses"
            }
        ]

        testList "windingCorrection" [
            // A projector somewhere off the body looking at a patch whose Local2Global
            // is a plain translation; the numbers only need to be generic.
            let vp =
                (CameraView.lookAt (V3d(0.0, -50.0, 20.0)) V3d.Zero V3d.OOI |> CameraView.viewTrafo)
                * (Frustum.perspective 30.0 1.0 1000.0 1.0 |> Frustum.projTrafo)
            let l2g = Trafo3d.Translation(1.5, -2.0, 0.5)
            let notForced = lazy (failwith "the winding vote must not be taken")

            test "off: the vote is never taken, the matrix is vp * Local2Global" {
                let m = ImageProjectionOpcExtensions.toProjector notForced false l2g vp
                Expect.equal m (vp.Forward * l2g.Forward) "plain composition"
            }

            test "on, outward-wound: unchanged" {
                let m = ImageProjectionOpcExtensions.toProjector (lazy false) true l2g vp
                Expect.equal m (vp.Forward * l2g.Forward) "no correction for an outward-wound hierarchy"
            }

            test "on, inward-wound: the footprint stays, the facing test flips" {
                let plain = vp.Forward * l2g.Forward
                let corrected = ImageProjectionOpcExtensions.toProjector (lazy true) true l2g vp
                // what the shaders compute: position -> NDC, normal -> projector-space z
                let ndc (m : M44d) (p : V3d) = let h = m * V4d(p, 1.0) in h.XYZ / h.W
                let facingZ (m : M44d) (n : V3d) = (m * V4d(n, 0.0)).Z
                for p in [ V3d.Zero; V3d(0.3, 0.1, -0.2); V3d(-1.0, 2.0, 0.5) ] do
                    Expect.isLessThan (ndc corrected p - ndc plain p).Length 1e-12
                        (sprintf "NDC of %A must not move" p)
                for n in [ V3d.OOI; V3d.OIO; V3d(0.2, -0.7, 0.4).Normalized ] do
                    Expect.equal (sign (facingZ corrected n)) (-(sign (facingZ plain n)))
                        (sprintf "the facing test for %A must flip" n)
            }
        ]

        testList "projectionPreconditions" [
            // #741: what makes the viewer refuse to project onto a surface
            test "an untransformed surface is projectable" {
                Expect.isNone (ProjectionPreconditions.refusal Trafo3d.Identity false false) "identity, no axis swap"
            }

            test "a pre-transformation, Flip Z or SketchFab refuses the projection" {
                Expect.isSome (ProjectionPreconditions.refusal (Trafo3d.Translation(0.0, 0.0, 1.0)) false false) "pre-transformation"
                Expect.isSome (ProjectionPreconditions.refusal Trafo3d.Identity true false) "Flip Z"
                Expect.isSome (ProjectionPreconditions.refusal Trafo3d.Identity false true) "SketchFab"
            }

            test "a refused surface loses the projection but keeps its sun lighting" {
                let p : Sg.ProjectedImages =
                    {
                        imageProjection = AVal.constant (Some Trafo3d.Identity)
                        stackProjections =
                            AVal.constant [| ({ trafo = Some Trafo3d.Identity; minMax = V2f.OI; texturePath = "a"; channel = 0; brightnessContrast = V2f.OI; falseColor = true; colorMap = 0; dataType = 2 } : Sg.ProjectedStackLayer) |]
                        stackCoverageEnabled = AVal.constant true
                        hoveredProjection = AVal.constant (Some Trafo3d.Identity)
                        stackFocus = AVal.constant (-1, 1.0f)
                        windingCorrection = AVal.constant false
                        sunDirection = AVal.constant (Some V3d.OOI)
                        sunLightEnabled = AVal.constant true
                        lightViewProj = AVal.constant None
                    }
                let refused = cval true
                let gated = ProjectionPreconditions.withoutProjection refused p
                Expect.isEmpty (AVal.force gated.stackProjections) "no stack layer"
                Expect.isNone (AVal.force gated.hoveredProjection) "no hover footprint"
                Expect.isNone (AVal.force gated.imageProjection) "no single-image projector"
                Expect.isFalse (AVal.force gated.stackCoverageEnabled) "no coverage tint"
                Expect.isTrue (AVal.force gated.sunLightEnabled) "sun lighting untouched"
                transact (fun () -> refused.Value <- false)
                Expect.equal (AVal.force gated.stackProjections).Length 1 "the projection returns with the surface's transformation"
            }
        ]
    ]
