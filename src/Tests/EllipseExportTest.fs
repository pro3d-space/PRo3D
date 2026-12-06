module EllipseExportTest

open System

open FSharp.Data.Adaptive
open Chiron

open Aardvark.Base
open Aardvark.UI.Primitives

open PRo3D.Base
open PRo3D.Base.Annotation
open PRo3D.Core
open PRo3D.Core.Drawing

// last, so nothing opened above shadows `test`
open Expecto

// Ellipses carry their shape (centre, semi-axes, long-axis azimuth) from the
// moment they are constructed; the Boulders export and colour by category only
// read it back. Issue #644.

let private up    = V3d.OOI
let private north = V3d.OIO

/// Finishes a working ellipse the way the drawing tool does, on a flat frame
/// (up +Z, north +Y). The "surface" is the construction plane itself, so no OPC
/// and no GL is needed.
let private drawEllipse (geometry : Geometry) (clicked : list<V3d>) =
    let working =
        { Annotation.initial with
            key        = Guid.NewGuid()
            geometry   = geometry
            projection = Projection.Viewpoint
            points     = IndexList.ofList clicked }
    let model = { DrawingModel.initialdrawing with working = Some working }
    DrawingApp.getFinishedAnnotation
        up north Planet.None None (Some (fun p -> Some p)) FreeFlyController.initial.view model

let private stored (a : Option<Annotation>) =
    match a |> Option.bind (fun a -> a.ellipticResults) with
    | Some e -> e
    | None   -> failtest "the finished ellipse must carry its stored shape"

/// A boulder with a known shape: centre (100, 50, 5), 6 m by 2 m, long axis
/// toward north-east.
let private boulder () =
    let center = V3d(100.0, 50.0, 5.0)
    let major  = V3d(1.0, 1.0, 0.0).Normalized * 3.0
    let minor  = V3d(1.0, -1.0, 0.0).Normalized
    let outline =
        [ for i in 0 .. 11 do
            let t = Constant.PiTimesTwo * float i / 12.0
            // lifted off the plane on one side, as a draped outline would be
            yield center + major * cos t + minor * sin t + V3d(0.0, 0.0, max 0.0 (sin t) * 4.0) ]
    { Annotation.initial with
        key             = Guid.NewGuid()
        text            = "b1"
        surfaceName     = "Dimorphos"
        geometry        = Geometry.AxisEllipse
        points          = IndexList.ofList outline
        ellipticResults = Some (EllipticAnnotations.Measures.ofAxes up north center major minor) }

let private line () =
    { Annotation.initial with
        key      = Guid.NewGuid()
        geometry = Geometry.Polyline
        points   = IndexList.ofList [ V3d.Zero; V3d(10.0, 0.0, 0.0) ] }

let private cell (column : string) (record : ExportRecord) =
    record.fields |> List.tryFind (fst >> (=) column) |> Option.map snd

let private number (column : string) (record : ExportRecord) =
    match cell column record with
    | Some (VNum v) -> Some v
    | _ -> None

let private roundTrip (a : Annotation) : Annotation =
    a
    |> Json.serialize
    |> Json.formatWith JsonFormattingOptions.Pretty
    |> Json.parse
    |> Json.deserialize

let private azimuthTests =
    testList "azimuth" [
        test "axial azimuth is clockwise from north and folded into [0, 180)" {
            let azimuth v = EllipticAnnotations.Measures.axialAzimuth up north v
            for v, expected in [ V3d.OIO, 0.0; V3d.IOO, 90.0; -V3d.OIO, 0.0; -V3d.IOO, 90.0
                                 V3d(1.0, 1.0, 0.0), 45.0; V3d(-1.0, -1.0, 0.0), 45.0
                                 V3d(-1.0, 1.0, 0.0), 135.0; V3d(1.0, -1.0, 0.0), 135.0 ] do
                Expect.floatClose Accuracy.high (azimuth v) expected (sprintf "azimuth of %A" v)
        }

        test "an axis a hair west of north is 0, not 180" {
            let azimuth = EllipticAnnotations.Measures.axialAzimuth up north (V3d(-1e-10, 1.0, 0.0))
            Expect.equal azimuth 0.0 "north is written as 0"
        }

        test "only the horizontal part of a tilted axis counts" {
            let azimuth = EllipticAnnotations.Measures.axialAzimuth up north (V3d(1.0, 0.0, 5.0))
            Expect.floatClose Accuracy.high azimuth 90.0 "steep, but pointing east"
        }

        test "a circle has no long axis, so no azimuth" {
            let e = EllipticAnnotations.Measures.ofAxes up north V3d.Zero (V3d(3.0, 0.0, 0.0)) (V3d(0.0, 3.0 - 1e-12, 0.0))
            Expect.isTrue (Double.IsNaN e.majorAxisAzimuth) "no direction to report"
            Expect.floatClose Accuracy.high e.semiMajorAxis.Length 3.0 "the axes are still stored"
        }

        test "a vertical axis has no azimuth" {
            Expect.isTrue (Double.IsNaN (EllipticAnnotations.Measures.axialAzimuth up north (V3d(0.0, 0.0, 2.0))))
                "straight up has no horizontal direction"
        }

        test "on a body the frame is re-derived at the ellipse centre" {
            // a flat frame keeps the reference system's own vectors ...
            let flatUp, flatNorth = EllipticAnnotations.Measures.localFrame Planet.None up north (V3d(1e6, 0.0, 0.0))
            Expect.equal (flatUp, flatNorth) (up, north) "flat frames are left alone"
            // ... a body does not: at lon 0 on the equator north is the pole axis
            let bodyUp, bodyNorth = EllipticAnnotations.Measures.localFrame Planet.Mars up north (V3d(3396190.0, 0.0, 0.0))
            Expect.isGreaterThan (Vec.dot bodyUp V3d.IOO) 0.99 "up points away from the body"
            Expect.isGreaterThan (Vec.dot bodyNorth V3d.OOI) 0.99 "north points toward the pole"
        }
    ]

let private drawingTests =
    testList "drawing" [
        test "a drawn axis ellipse stores the ellipse its clicks define" {
            // clicked axis 4 m long, third click 3 m off it: the *third* click
            // sets the long axis here, so the stored major must not be Axis0
            let e =
                drawEllipse Geometry.AxisEllipse [ V3d(-2.0, 0.0, 5.0); V3d(2.0, 0.0, 5.0); V3d(1.0, 3.0, 5.0) ]
                |> stored
            Expect.isLessThan (e.center - V3d(0.0, 0.0, 5.0)).Length 1e-9 "centre on the clicked axis"
            Expect.floatClose Accuracy.high e.semiMajorAxis.Length 3.0 "semi-major is the longer one"
            Expect.floatClose Accuracy.high e.semiMinorAxis.Length 2.0 "semi-minor is the clicked half axis"
            Expect.floatClose Accuracy.high (abs (Vec.dot e.semiMajorAxis.Normalized V3d.OIO)) 1.0 "long axis runs north"
            Expect.floatClose Accuracy.high e.majorAxisAzimuth 0.0 "azimuth of the long axis"
            Expect.isTrue e.geographicalEllipse.IsNone "no lon/lat ellipse: the GeoJSON output stays as it was"
        }

        test "a four-point ellipse is stored as the symmetric ellipse of the same extent" {
            // clicked axis along east, 8 m; 2 m on one side, 1 m on the other
            let e =
                drawEllipse Geometry.Axis4PEllipse
                    [ V3d(-4.0, 0.0, 5.0); V3d(4.0, 0.0, 5.0); V3d(0.0, 2.0, 5.0); V3d(0.0, -1.0, 5.0) ]
                |> stored
            Expect.floatClose Accuracy.high e.semiMajorAxis.Length 4.0 "semi-major"
            Expect.floatClose Accuracy.high e.semiMinorAxis.Length 1.5 "half the full 3 m width"
            Expect.isLessThan (e.center - V3d(0.0, 0.5, 5.0)).Length 1e-9 "centre in the middle of the width"
            Expect.floatClose Accuracy.high e.majorAxisAzimuth 90.0 "long axis runs east"
        }
    ]

let private persistenceTests =
    testList "persistence" [
        test "the stored shape survives a save and load" {
            let a = boulder ()
            let e = stored (Some a)
            let back = stored (Some (roundTrip a))
            Expect.isLessThan (back.center - e.center).Length 1e-9 "centre"
            Expect.isLessThan (back.semiMajorAxis - e.semiMajorAxis).Length 1e-9 "semi-major"
            Expect.isLessThan (back.semiMinorAxis - e.semiMinorAxis).Length 1e-9 "semi-minor"
            Expect.floatClose Accuracy.high back.majorAxisAzimuth e.majorAxisAzimuth "azimuth"
            Expect.isTrue back.geographicalEllipse.IsNone "no lon/lat ellipse appears"
        }

        // Older releases read "ellipseResults" with a reader that requires center, major
        // and minor, and fail to load the whole scene when they are missing. This build
        // must never write anything under that key that such a reader rejects; the new
        // metric shape goes under "ellipseShape", which older releases skip.
        test "older releases can still read every ellipse this build saves" {
            let text (a : Annotation) = a |> Json.serialize |> Json.formatWith JsonFormattingOptions.Compact
            let geographical = Ellipse2d(V2d(10.0, 20.0), V2d(0.1, 0.0), V2d(0.0, 0.05))
            let planeFitted = boulder ()
            let withBoth =
                { planeFitted with
                    ellipticResults =
                        planeFitted.ellipticResults
                        |> Option.map (fun e -> { e with geographicalEllipse = Some geographical }) }

            let planeText = text planeFitted
            Expect.isFalse (planeText.Contains "\"ellipseResults\"") "a plane-fitted ellipse writes no ellipseResults at all, as before"
            Expect.isTrue (planeText.Contains "\"ellipseShape\"") "its metric shape goes under the new key"

            // where there is a lon/lat ellipse, "ellipseResults" is exactly the old schema:
            // GeographicalEllipseJson is the reader every release uses, unchanged
            let bothText = text withBoth
            Expect.isTrue (bothText.Contains "\"ellipseResults\"") "the lon/lat ellipse is still written"
            let reread : Annotation = bothText |> Json.parse |> Json.deserialize
            match reread.ellipticResults with
            | Some e ->
                Expect.equal e.geographicalEllipse (Some geographical) "the old reader gets its ellipse back"
                Expect.isFalse e.center.AnyNaN "and the new key its shape"
            | None -> failtest "both parts must load"
        }

        test "a file from before the metric shape loads, and exports empty cells" {
            // an annotation as an older release saves it: lon/lat ellipse only
            let geographical =
                { geographicalEllipse = Ellipse2d(V2d(10.0, 20.0), V2d(0.1, 0.0), V2d(0.0, 0.05)); geographicalEllipseAssym = None }
            let old = { boulder () with ellipticResults = EllipticAnnotationResult.ofJson (Some geographical) None }
            let reloaded = roundTrip old
            let e = stored (Some reloaded)
            Expect.isTrue e.geographicalEllipse.IsSome "the lon/lat ellipse is kept for GeoJSON"
            Expect.isTrue e.center.AnyNaN "no metric centre"
            Expect.isTrue (Double.IsNaN e.majorAxisAzimuth) "no azimuth"

            let settings =
                AnnotationExportSettings.initial |> AnnotationExportSettings.applyPreset ExportPreset.Boulders
            match AnnotationExport.buildRecords settings None HashMap.empty Planet.None up [ reloaded ] with
            | [ row ] ->
                for column in [ "semiMajorAxis"; "semiMinorAxis"; "majorAxisAzimuth" ] do
                    Expect.equal (cell column row) (Some VMissing) (sprintf "%s is empty" column)
            | rows -> failtestf "expected one row, got %d" rows.Length
        }
    ]

let private exportTests =
    testList "export" [
        test "the Boulders columns are exactly the documented ones" {
            let settings =
                AnnotationExportSettings.initial |> AnnotationExportSettings.applyPreset ExportPreset.Boulders
            Expect.equal (AnnotationExport.schemaOf settings)
                [ "key"; "text"; "surfaceName"; "groupPath"; "semiMajorAxis"; "semiMinorAxis"; "majorAxisAzimuth"
                  "confidence"; "comment"; "shapeModel"; "shapeModelVersion"; "projectedImages"; "shapeModelCredit"
                  "x"; "y"; "z"; "lat"; "lon"; "alt"; "body"; "latLonAltSource" ]
                "docs/AnnotationExport-CSV.md, Boulders"

            // the window re-sorts the fields; the order must survive that
            let throughWindow =
                AnnotationExportApp.update AnnotationExportModel.initial (SetPreset ExportPreset.Boulders)
                |> AnnotationExportModel.toSettings
            Expect.equal (AnnotationExport.schemaOf throughWindow) (AnnotationExport.schemaOf settings)
                "the window writes the same columns in the same order"
        }

        test "Boulders, Craters, both Lineaments and Fractures carry the annotation metadata columns" {
            let meta = [ "confidence"; "comment"; "shapeModel"; "shapeModelVersion"; "projectedImages"; "shapeModelCredit" ]
            for preset in [ ExportPreset.Boulders; ExportPreset.Craters; ExportPreset.Lineaments; ExportPreset.LineamentPoints; ExportPreset.Fractures ] do
                let schema =
                    AnnotationExportApp.update AnnotationExportModel.initial (SetPreset preset)
                    |> AnnotationExportModel.toSettings
                    |> AnnotationExport.schemaOf
                for column in meta do
                    Expect.contains schema column (sprintf "%A has %s (#887)" preset column)
        }

        test "a boulder row carries the stored axes, azimuth and centre" {
            let settings =
                { AnnotationExportSettings.applyPreset ExportPreset.Boulders AnnotationExportSettings.initial with
                    coordinates = CoordinateMode.Cartesian }
            match AnnotationExport.buildRecords settings None HashMap.empty Planet.None up [ boulder () ] with
            | [ row ] ->
                Expect.floatClose Accuracy.high (number "semiMajorAxis" row |> Option.defaultValue nan) 3.0 "semi-major, m"
                Expect.floatClose Accuracy.high (number "semiMinorAxis" row |> Option.defaultValue nan) 1.0 "semi-minor, m"
                Expect.floatClose Accuracy.high (number "majorAxisAzimuth" row |> Option.defaultValue nan) 45.0 "north-east"
                // the draped outline's box centre would sit 2 m higher
                Expect.equal (number "x" row) (Some 100.0) "centre x"
                Expect.equal (number "y" row) (Some 50.0) "centre y"
                Expect.equal (number "z" row) (Some 5.0) "centre z is the ellipse's, not the outline box's"
            | rows -> failtestf "expected one row, got %d" rows.Length
        }

        test "the diameter columns are gone" {
            let names = AnnotationFields.all |> List.map AnnotationFields.columnName
            Expect.isFalse (names |> List.contains "majorDiameter") "majorDiameter retired"
            Expect.isFalse (names |> List.contains "minorDiameter") "minorDiameter retired"
            for f in [ AnnotationField.SemiMajorAxis; AnnotationField.SemiMinorAxis; AnnotationField.MajorAxisAzimuth ] do
                Expect.equal (AnnotationFields.groupOf f) AnnotationFieldGroup.Ellipse (sprintf "%A is an ellipse field" f)
        }

        test "ellipses only keeps the three ellipse geometries" {
            let ofGeometry g = { Annotation.initial with key = Guid.NewGuid(); geometry = g }
            let all =
                [ Geometry.Point; Geometry.Line; Geometry.Polyline; Geometry.Polygon; Geometry.DnS
                  Geometry.TT; Geometry.AxisEllipse; Geometry.Axis4PEllipse; Geometry.Ellipse ]
                |> List.map ofGeometry
            let kept =
                all |> List.filter (ExportTypeFilter.admits ExportTypeFilter.EllipsesOnly) |> List.map (fun a -> a.geometry)
            Expect.equal kept [ Geometry.AxisEllipse; Geometry.Axis4PEllipse; Geometry.Ellipse ] "ellipses only"
            Expect.equal (all |> List.filter (ExportTypeFilter.admits ExportTypeFilter.All)).Length all.Length "all keeps all"
        }

        test "only Boulders, Craters and Lineaments narrow the type filter, and every other preset widens it again" {
            let boulders =
                AnnotationExportSettings.initial |> AnnotationExportSettings.applyPreset ExportPreset.Boulders
            Expect.equal boulders.typeFilter ExportTypeFilter.EllipsesOnly "Boulders: ellipses only"
            Expect.equal boulders.scope ExportScope.All "Boulders: all annotations"
            Expect.equal boulders.longitude LongitudeConvention.Native "Boulders: native longitudes"
            Expect.equal boulders.granularity ExportGranularity.PerAnnotation "Boulders: one row per ellipse"
            Expect.equal boulders.format ExportFormat.Csv "Boulders: CSV"

            Expect.isTrue boulders.ellipseStatistics "Boulders: statistics inside the ellipses"
            Expect.isFalse AnnotationExportSettings.initial.ellipseStatistics "off by default"

            for preset in ExportPreset.all |> List.filter (fun p -> p <> ExportPreset.Custom && p <> ExportPreset.Boulders && p <> ExportPreset.Craters && p <> ExportPreset.Lineaments) do
                let applied = boulders |> AnnotationExportSettings.applyPreset preset
                Expect.equal applied.typeFilter ExportTypeFilter.All (sprintf "%A resets the type filter" preset)
                Expect.isFalse applied.ellipseStatistics (sprintf "%A writes no ellipse statistics" preset)

            let custom = boulders |> AnnotationExportSettings.applyPreset ExportPreset.Custom
            Expect.equal custom.typeFilter ExportTypeFilter.EllipsesOnly "Custom changes nothing"

            // the window: the filter is a control of its own, and touching it makes the preset Custom
            let window = AnnotationExportApp.update AnnotationExportModel.initial (SetPreset ExportPreset.Boulders)
            Expect.equal window.typeFilter ExportTypeFilter.EllipsesOnly "the window shows the filter"
            let edited = AnnotationExportApp.update window (SetTypeFilter ExportTypeFilter.All)
            Expect.equal edited.typeFilter ExportTypeFilter.All "overridable"
            Expect.equal edited.preset ExportPreset.Custom "an edit makes it Custom"
        }
    ]

let private statisticsTests =
    testList "statistics columns" [
        test "without statistics only the footprint is filled" {
            let e : PRo3D.Core.Surface.SurfaceEllipse = { center = V3d.Zero; semiMajor = V3d(3.0, 0.0, 0.0); semiMinor = V3d(0.0, 2.0, 0.0) }
            let columns = PRo3D.Core.Surface.EllipseStatisticsColumns.columnsOf e (Result.Error "surface X is not loaded")
            Expect.equal (columns |> List.map fst) [ "surfaceArea"; "footprintArea"; "vertexCount"; "statisticsNote" ] "the fixed columns"
            Expect.equal (columns |> List.tryFind (fst >> (=) "statisticsNote") |> Option.map snd) (Some (VText "surface X is not loaded")) "says why"
            Expect.equal (columns |> List.tryFind (fst >> (=) "surfaceArea") |> Option.map snd) (Some VMissing) "no surface area"
            match columns |> List.tryFind (fst >> (=) "footprintArea") with
            | Some (_, VNum v) -> Expect.floatClose Accuracy.high v (Constant.Pi * 6.0) "pi a b"
            | other -> failtestf "footprint expected, got %A" other
        }

        test "each layer gives coverage, mean, std, min and max; vectors stay in one cell" {
            let e : PRo3D.Core.Surface.SurfaceEllipse = { center = V3d.Zero; semiMajor = V3d(3.0, 0.0, 0.0); semiMinor = V3d(0.0, 2.0, 0.0) }
            let channel m : PRo3D.Core.Surface.ChannelStatistics = { mean = m; std = 1.0; min = m - 2.0; max = m + 2.0 }
            let statistics : PRo3D.Core.Surface.EllipseStatistics =
                { surfaceArea = 20.0; footprintArea = Constant.Pi * 6.0; vertexCount = 42
                  layers = [ { name = "Normal"; area = 19.0; channels = [| channel 0.1; channel 0.2; channel 0.9 |] }
                             { name = "Slope";  area = 20.0; channels = [| channel 12.0 |] } ]
                  notes = [] }
            let columns = PRo3D.Core.Surface.EllipseStatisticsColumns.columnsOf e (Result.Ok statistics)
            Expect.equal (columns |> List.map fst)
                [ "surfaceArea"; "footprintArea"; "vertexCount"; "statisticsNote"
                  "surface_Normal_area"; "surface_Normal_mean"; "surface_Normal_std"; "surface_Normal_min"; "surface_Normal_max"
                  "surface_Slope_area"; "surface_Slope_mean"; "surface_Slope_std"; "surface_Slope_min"; "surface_Slope_max" ]
                "docs/AnnotationExport-CSV.md, Boulders statistics"
            let value name = columns |> List.tryFind (fst >> (=) name) |> Option.map snd
            Expect.equal (value "vertexCount") (Some (VInt 42)) "vertex count"
            Expect.equal (value "surface_Normal_mean") (Some (VNums [| 0.1; 0.2; 0.9 |])) "a vector layer is one x;y;z cell"
            Expect.equal (value "surface_Slope_mean") (Some (VNum 12.0)) "a scalar layer is a number"
            Expect.equal (value "statisticsNote") (Some VMissing) "complete: no note"
            let partial = PRo3D.Core.Surface.EllipseStatisticsColumns.columnsOf e (Result.Ok { statistics with notes = [ "patch 0_1_2 could not be read (x); its part is missing" ] })
            Expect.equal (partial |> List.tryFind (fst >> (=) "surfaceArea") |> Option.map snd) (Some (VNum 20.0)) "partial values are kept"
            Expect.equal (partial |> List.tryFind (fst >> (=) "statisticsNote") |> Option.map snd)
                (Some (VText "patch 0_1_2 could not be read (x); its part is missing")) "and say what is missing"
        }

        test "columns of the caller follow the coordinates, and only on per-annotation rows" {
            let extra (a : Annotation) = [ "surfaceArea", VNum 7.0 ]
            let settings =
                { AnnotationExportSettings.applyPreset ExportPreset.Boulders AnnotationExportSettings.initial with
                    coordinates = CoordinateMode.Cartesian }
            match AnnotationExport.buildRecordsWith settings None extra HashMap.empty Planet.None up north [ boulder () ] with
            | [ row ] ->
                Expect.equal (row.fields |> List.map fst |> List.skip (row.fields.Length - 4)) [ "x"; "y"; "z"; "surfaceArea" ] "after the coordinates"
                Expect.equal (AnnotationExport.schemaFor settings [ row ] |> List.tryLast) (Some "surfaceArea") "and in the header"
            | rows -> failtestf "expected one row, got %d" rows.Length

            let perPoint = { settings with granularity = ExportGranularity.PerPoint }
            let rows = AnnotationExport.buildRecordsWith perPoint None extra HashMap.empty Planet.None up north [ boulder () ]
            Expect.isTrue (rows |> List.forall (fun r -> r.fields |> List.forall (fst >> (<>) "surfaceArea"))) "not on point rows"
        }
    ]

/// A fracture traced with two segments on a flat frame (up +Z, north +Y): 10 m east,
/// then 6 m north, each draped over a bump 1 m high at its middle.
let private fracture () =
    let p0 = V3d(0.0, 0.0, 0.0)
    let p1 = V3d(10.0, 0.0, 0.0)
    let p2 = V3d(10.0, 6.0, 0.0)
    let segment (a : V3d) (b : V3d) =
        { startPoint = a; endPoint = b; points = IndexList.ofList [ (a + b) * 0.5 + V3d(0.0, 0.0, 1.0) ] }
    { Annotation.initial with
        key      = Guid.NewGuid()
        text     = "F-01"
        geometry = Geometry.Polyline
        points   = IndexList.ofList [ p0; p1; p2 ]
        segments = IndexList.ofList [ segment p0 p1; segment p1 p2 ] }

let private fractureSettings () =
    { AnnotationExportSettings.applyPreset ExportPreset.Fractures AnnotationExportSettings.initial with
        coordinates = CoordinateMode.Cartesian }

let private segmentRows settings annotations =
    AnnotationExport.buildRecordsWith settings None AnnotationExport.noColumns HashMap.empty Planet.None up north annotations

let private fractureTests =
    testList "fractures" [
        test "the Fractures columns are exactly the documented ones" {
            let settings = AnnotationExportSettings.initial |> AnnotationExportSettings.applyPreset ExportPreset.Fractures
            Expect.equal (AnnotationExport.schemaOf settings)
                [ "key"; "text"; "surfaceName"; "wayLength"; "groupPath"
                  "confidence"; "comment"; "shapeModel"; "shapeModelVersion"; "projectedImages"; "shapeModelCredit"
                  "segmentIndex"
                  "startX"; "startY"; "startZ"; "startLat"; "startLon"; "startAlt"
                  "endX"; "endY"; "endZ"; "endLat"; "endLon"; "endAlt"; "body"; "latLonAltSource"
                  "segmentLength"; "segmentChord"; "segmentAzimuth" ]
                "docs/AnnotationExport-CSV.md, Fractures"
            let throughWindow =
                AnnotationExportApp.update AnnotationExportModel.initial (SetPreset ExportPreset.Fractures)
                |> AnnotationExportModel.toSettings
            Expect.equal (AnnotationExport.schemaOf throughWindow) (AnnotationExport.schemaOf settings)
                "the window writes the same columns in the same order"
            Expect.equal settings.granularity ExportGranularity.PerSegment "one record per segment"
            Expect.equal settings.typeFilter ExportTypeFilter.All "no type filter: ellipses give no rows anyway"
            Expect.equal settings.longitude LongitudeConvention.Native "native longitudes"
            Expect.equal settings.scope ExportScope.All "all annotations"
        }

        test "a two-segment line gives two rows whose lengths add up to the draped total" {
            let a = fracture ()
            let rows = segmentRows (fractureSettings ()) [ a ]
            Expect.hasLength rows 2 "one row per segment"
            let number column (r : ExportRecord) =
                match r.fields |> List.tryFind (fst >> (=) column) with
                | Some (_, VNum v) -> v
                | Some (_, VInt i) -> float i
                | _ -> nan
            let draped (run : float) = 2.0 * sqrt ((run / 2.0) ** 2.0 + 1.0)
            match rows with
            | [ first; second ] ->
                Expect.equal (number "segmentIndex" first, number "segmentIndex" second) (0.0, 1.0) "drawing order"
                Expect.floatClose Accuracy.high (number "segmentLength" first) (draped 10.0) "draped over the bump"
                Expect.floatClose Accuracy.high (number "segmentLength" second) (draped 6.0) "draped over the bump"
                Expect.floatClose Accuracy.high (number "segmentChord" first) 10.0 "straight start to end"
                Expect.isLessThanOrEqual (number "segmentChord" second) (number "segmentLength" second) "chord never exceeds the draped length"
                let total = a.segments |> IndexList.toList |> List.sumBy Calculations.getSegmentDistance
                Expect.floatClose Accuracy.high (number "segmentLength" first + number "segmentLength" second) total "sum = total"
                Expect.floatClose Accuracy.high (number "segmentAzimuth" first) 90.0 "first segment runs east"
                Expect.floatClose Accuracy.high (number "segmentAzimuth" second) 0.0 "second runs north"
                Expect.equal (number "startX" second, number "startY" second) (10.0, 0.0) "the second starts where the first ends"
                Expect.equal (number "endX" second, number "endY" second) (10.0, 6.0) "and ends at the last click"
            | _ -> ()
        }

        test "a line drawn with the Linear projection uses its clicked points" {
            let a = { fracture () with segments = IndexList.empty; projection = Projection.Linear }
            let rows = segmentRows (fractureSettings ()) [ a ]
            Expect.hasLength rows 2 "clicked point i to i+1"
            for r in rows do
                let cell c = r.fields |> List.tryFind (fst >> (=) c) |> Option.map snd
                Expect.equal (cell "segmentLength") (cell "segmentChord") "no drape: length = chord"
        }

        test "ellipses give no rows, polygon edges do, and nothing else is on a segment row" {
            let ellipse = { boulder () with segments = IndexList.empty }
            let square =
                { Annotation.initial with
                    key      = Guid.NewGuid()
                    geometry = Geometry.Polygon
                    // closed like a drawn polygon: the first point repeats
                    points   = IndexList.ofList [ V3d.Zero; V3d(1.0, 0.0, 0.0); V3d(1.0, 1.0, 0.0); V3d(0.0, 1.0, 0.0); V3d.Zero ] }
            Expect.isEmpty (segmentRows (fractureSettings ()) [ ellipse ]) "an ellipse's outline is not segments"
            Expect.hasLength (segmentRows (fractureSettings ()) [ square ]) 4 "four edges"
            let extra (a : Annotation) = [ "surfaceArea", VNum 7.0 ]
            let rows = AnnotationExport.buildRecordsWith (fractureSettings ()) None extra HashMap.empty Planet.None up north [ fracture () ]
            Expect.isTrue (rows |> List.forall (fun r -> r.fields |> List.forall (fst >> (<>) "surfaceArea"))) "no per-annotation columns"
        }

        test "per segment is offered for CSV only, and leaving CSV falls back to per annotation" {
            Expect.contains (AnnotationExportSettings.granularitiesFor ExportFormat.Csv) ExportGranularity.PerSegment "CSV offers it"
            Expect.isFalse (AnnotationExportSettings.granularitiesFor ExportFormat.GeoJson |> List.contains ExportGranularity.PerSegment) "GeoJSON does not"
            let window = AnnotationExportApp.update AnnotationExportModel.initial (SetPreset ExportPreset.Fractures)
            let geoJson = AnnotationExportApp.update window (SetFormat ExportFormat.GeoJson)
            Expect.equal geoJson.granularity ExportGranularity.PerAnnotation "falls back"
            let perPoint = AnnotationExportApp.update { window with granularity = ExportGranularity.PerPoint } (SetFormat ExportFormat.GeoJson)
            Expect.equal perPoint.granularity ExportGranularity.PerPoint "an offered granularity is left alone"
        }
    ]

let private colorTests =
    testList "colour by category" [
        test "the ellipse attributes read the stored shape, and nothing else has them" {
            let b = boulder ()
            Expect.floatClose Accuracy.high (ColorByCategory.valueOf ColorCategoryAttribute.SemiMajorAxis b) 3.0 "semi-major"
            Expect.floatClose Accuracy.high (ColorByCategory.valueOf ColorCategoryAttribute.SemiMinorAxis b) 1.0 "semi-minor"
            Expect.floatClose Accuracy.high (ColorByCategory.valueOf ColorCategoryAttribute.MajorAxisAzimuth b) 45.0 "azimuth"
            for attr in [ ColorCategoryAttribute.SemiMajorAxis; ColorCategoryAttribute.SemiMinorAxis
                          ColorCategoryAttribute.MajorAxisAzimuth ] do
                Expect.isTrue (Double.IsNaN (ColorByCategory.valueOf attr (line ()))) (sprintf "a line has no %A" attr)
        }

        test "the long-axis azimuth is axial, like strike" {
            Expect.equal (ColorByCategory.cyclicPeriod ColorCategoryAttribute.MajorAxisAzimuth) (Some 180.0) "0-180 hue wheel"
            Expect.equal (ColorByCategory.unitOf ColorCategoryAttribute.MajorAxisAzimuth) "°" "degrees"
            Expect.equal (ColorByCategory.unitOf ColorCategoryAttribute.SemiMajorAxis) "m" "metres"
        }
    ]

let tests () =
    testList "ellipse export" [
        azimuthTests
        drawingTests
        persistenceTests
        exportTests
        colorTests
        statisticsTests
        fractureTests
    ]
