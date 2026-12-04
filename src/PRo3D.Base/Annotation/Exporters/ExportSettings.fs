namespace PRo3D.Base.Annotation

open System

open Aardvark.Base
open FSharp.Data.Adaptive

open PRo3D.Base

type ExportFormat =
    | Csv     = 0
    | GeoJson = 1
    /// fixed schema dictated by the external structural-geology tool
    | Attitude = 2
    /// Line-delimited GeoJSON, rewritten automatically whenever the annotations
    /// change. Picking it arms the background export rather than writing once;
    /// its schema is fixed because downstream tools poll the file.
    | ContinuousGeoJson = 3

/// How many records one annotation produces.
type ExportGranularity =
    /// one row / feature per annotation. Carries a single coordinate — the
    /// bounding-box centre — so the individual vertices are NOT in the output.
    | PerAnnotation = 0
    /// one row / feature per point of every exported annotation
    | PerPoint      = 1
    /// one row per segment (clicked point to clicked point) of every exported
    /// line or polygon, with fixed segment columns. CSV only.
    | PerSegment    = 2

type ExportScope =
    | All      = 0
    | Visible  = 1
    | Selected = 2

/// Which annotation geometries an export includes, applied after the scope.
/// A visible setting in the window, so a preset that narrows it never hides
/// annotations silently.
type ExportTypeFilter =
    | All          = 0
    /// `AxisEllipse`, `Axis4PEllipse` and `Ellipse`
    | EllipsesOnly = 1
    /// `Line` and `Polyline`, except generated profiles (which are lines too): the
    /// lineaments the Lineaments preset exports, #833
    | LinesOnly    = 2

type CoordinateMode =
    | Cartesian  = 0
    | Geographic = 1
    | Both       = 2

/// Longitude handling. The bodies PRo3D deals with do not agree on a single
/// convention — planetographic longitude is west-positive for prograde bodies
/// while most basemaps are east-positive, and prime meridians differ — and the
/// exporters this replaces each picked a different one silently. So it is an
/// explicit choice, and the result is always wrapped into [0, 360) before the
/// separate range setting decides the notation.
type LongitudeConvention =
    /// exactly what CooTransformation returns for the body
    | Native         = 0
    /// 360 - longitude: mirrors east against west.
    /// What the CSV and plain GeoJSON exports did.
    | Flipped        = 1
    /// longitude + 180: same direction, prime meridian moved to the antimeridian
    | Shifted        = 2
    /// 180 - longitude: mirrored *and* shifted
    | FlippedShifted = 3

/// Where the exported lat/lon/alt come from. Note the three of them travel
/// together: the source decides what the *altitude* means as much as the
/// latitude and longitude, which is why this is one setting and not two.
type LatLonAltSource =
    /// convention-aware SPICE transform of the point's cartesian position.
    /// `CooTransformation.tryGetLatLonAlt` picks planetographic or planetocentric
    /// per body, so this covers both routines.
    | Spice    = 0
    /// the patch's per-vertex LonLatRad.aara grid, barycentrically interpolated at
    /// the point. Values produced by the pipeline that built the terrain, rather
    /// than re-derived from the position.
    | AaraFile = 1

type ExportPreset =
    | Custom            = 0
    | QgisFeatures      = 1
    | AnnotationTable   = 2
    | Profile           = 3
    | AttitudePlanes    = 4
    | ContinuousGeoJson = 5
    /// one row per ellipse: semi-axes, long-axis azimuth, centre
    | Boulders          = 6
    /// one row per segment of every line: lengths, endpoints, azimuth
    | Fractures         = 7
    /// Boulders rows for the ellipses, plus a second file with the profiles generated
    /// from them, one row per point (#833)
    | Craters           = 8
    /// one row per polyline, plus a second file with the profiles generated from them,
    /// one row per point (#833)
    | Lineaments        = 9
    /// one file, one row per point of every annotation: the polylines (along track) and their
    /// profiles (cross track) side by side, tied together by the profile columns (#833)
    | LineamentPoints   = 10

/// Immutable snapshot handed to the record builder and the writers. Contains no
/// adaptive types and no reference to the surface model, so it can live in
/// PRo3D.Base alongside the writers.
type AnnotationExportSettings = {
    format            : ExportFormat
    granularity       : ExportGranularity
    scope             : ExportScope
    /// applied after `scope`; see `ExportTypeFilter.admits`
    typeFilter        : ExportTypeFilter
    coordinates       : CoordinateMode
    longitude         : LongitudeConvention
    /// write longitudes as (-180, 180] instead of [0, 360)
    signedLongitude   : bool
    /// where lat, lon and alt are taken from. Only applies to a per-point export
    /// that writes geographic coordinates at all; ignored otherwise.
    latLonAltSource   : LatLonAltSource
    /// export the densely sampled, surface-following polyline
    /// (Annotation.retrievePoints) instead of only the picked control points
    useSampledPoints  : bool
    /// sample the surface properties — the OPC scalar / texture layers — under
    /// every exported point and add one column per layer. Per-point exports
    /// only. Costly (a ray cast plus a texture lookup per point), which is why
    /// it is off by default and no preset switches it on.
    sampleSurfaceProperties : bool
    /// integrate the surface inside every ellipse and add the statistics columns
    /// (EllipseStatistics) to its per-annotation row. Reads the OPC meshes, so it
    /// is off by default; only the Boulders preset switches it on.
    ellipseStatistics : bool
    /// also write `<file>_profiles.csv`: the profiles generated from the exported
    /// annotations, one row per point (the Craters preset, #833)
    withProfiles      : bool
    annotationFields  : list<AnnotationField>
    pointFields       : list<PointField>
}

module ExportPreset =

    let all =
        [ ExportPreset.Custom; ExportPreset.QgisFeatures; ExportPreset.AnnotationTable
          ExportPreset.Profile; ExportPreset.Boulders; ExportPreset.Craters; ExportPreset.Lineaments
          ExportPreset.LineamentPoints; ExportPreset.Fractures; ExportPreset.AttitudePlanes; ExportPreset.ContinuousGeoJson ]

    let label (preset : ExportPreset) =
        match preset with
        | ExportPreset.Custom            -> "Custom"
        | ExportPreset.QgisFeatures      -> "GIS / QGIS"
        | ExportPreset.AnnotationTable   -> "Annotation table"
        | ExportPreset.Profile           -> "Profile"
        | ExportPreset.AttitudePlanes    -> "Attitude planes"
        | ExportPreset.ContinuousGeoJson -> "Continuous GeoJSON"
        | ExportPreset.Boulders          -> "Boulders (ellipses)"
        | ExportPreset.Fractures         -> "Fractures (segments)"
        | ExportPreset.Craters           -> "Craters (ellipses + profiles)"
        | ExportPreset.Lineaments        -> "Lineaments (polylines + profiles)"
        | ExportPreset.LineamentPoints   -> "Lineaments, per point (along + cross track)"
        | _                              -> string preset

module ExportTypeFilter =

    let all = [ ExportTypeFilter.All; ExportTypeFilter.EllipsesOnly; ExportTypeFilter.LinesOnly ]

    let label (filter : ExportTypeFilter) =
        match filter with
        | ExportTypeFilter.EllipsesOnly -> "ellipses only"
        | ExportTypeFilter.LinesOnly    -> "lines only (no generated profiles)"
        | _                             -> "all"

    let isEllipse (g : Geometry) =
        match g with
        | Geometry.AxisEllipse | Geometry.Axis4PEllipse | Geometry.Ellipse -> true
        | _ -> false

    /// Whether an annotation passes the filter.
    let admits (filter : ExportTypeFilter) (a : Annotation) =
        match filter with
        | ExportTypeFilter.EllipsesOnly -> isEllipse a.geometry
        | ExportTypeFilter.LinesOnly    ->
            (a.geometry = Geometry.Line || a.geometry = Geometry.Polyline) && a.profileOf.IsNone
        | _                             -> true

module AnnotationExportSettings =

    /// Everything except the identity fields, which would bloat a first-time
    /// export; the user can switch them on.
    let private measurementFields =
        AnnotationFields.all
        |> List.filter (fun f ->
            match AnnotationFields.groupOf f with
            | Identity | Profile -> false
            | _                  -> true)

    let initial = {
        format            = ExportFormat.Csv
        granularity       = ExportGranularity.PerAnnotation
        scope             = ExportScope.Visible
        typeFilter        = ExportTypeFilter.All
        coordinates       = CoordinateMode.Both
        longitude         = LongitudeConvention.Flipped
        signedLongitude   = true
        latLonAltSource   = LatLonAltSource.Spice
        useSampledPoints  = true
        sampleSurfaceProperties = false
        ellipseStatistics = false
        withProfiles      = false
        annotationFields  =
            [ AnnotationField.Key; AnnotationField.Text; AnnotationField.GroupName
              AnnotationField.GroupPath; AnnotationField.SurfaceName
              AnnotationField.Geometry; AnnotationField.Semantic
              AnnotationField.Confidence; AnnotationField.Comment
              AnnotationField.ShapeModel; AnnotationField.ShapeModelVersion
              AnnotationField.ShapeModelCredit; AnnotationField.ProjectedImages ]
            @ measurementFields
        pointFields       = AnnotationFields.allPointFields
    }

    /// The columns of a profile row: identity, then where a generated profile came from
    /// (empty for a hand-drawn line). Shared by *Profile* and the profiles file of *Craters*.
    /// Who rated and commented the annotation and what it was drawn from (#887), appended
    /// to the Boulders, Craters, Lineaments and Fractures columns. In enum order, which is
    /// the order the export window writes them in.
    let metadataFields =
        [ AnnotationField.Confidence; AnnotationField.Comment
          AnnotationField.ShapeModel; AnnotationField.ShapeModelVersion
          AnnotationField.ProjectedImages; AnnotationField.ShapeModelCredit ]

    /// Where a generated profile came from: every field of the window's *Generated profile*
    /// section, empty for any other annotation.
    let profileLinkFields =
        [ AnnotationField.ParentKey; AnnotationField.ProfileIndex; AnnotationField.ProfileDirection
          AnnotationField.ProfileAzimuth; AnnotationField.ProfileStation ]

    let profileFields =
        [ AnnotationField.Key; AnnotationField.Text; AnnotationField.SurfaceName ]
        @ profileLinkFields

    /// A preset only pre-fills the settings; every individual control stays
    /// editable afterwards (which flips the preset back to `Custom`).
    let rec applyPreset (preset : ExportPreset) (settings : AnnotationExportSettings) =
        // Defaults every preset shares. `Custom` is not really a preset —
        // selecting it must leave the settings exactly as they are.
        //
        // - the signed (-180, 180] range: GeoJSON requires it by spec and GIS
        //   tools expect it, so the unsigned [0, 360) notation is only ever a
        //   deliberate manual choice.
        // - SPICE lat/lon/alt: it computes the coordinates from the position,
        //   whereas the per-vertex path interpolates between the layer's values,
        //   which is the less accurate of the two wherever a kernel is available.
        //   Selecting `File (.aara)` is a deliberate manual choice, and the
        //   export window warns when it is made.
        // - every annotation type: only *Boulders* narrows the filter, so moving
        //   on to any other preset must not leave it narrowed by surprise.
        let settings =
            match preset with
            | ExportPreset.Custom -> settings
            | _                   ->
                { settings with
                    signedLongitude = true
                    latLonAltSource = LatLonAltSource.Spice
                    typeFilter      = ExportTypeFilter.All
                    ellipseStatistics = false
                    withProfiles    = false }

        match preset with
        | ExportPreset.QgisFeatures ->
            { settings with
                format           = ExportFormat.GeoJson
                granularity      = ExportGranularity.PerAnnotation
                coordinates      = CoordinateMode.Geographic
                // The body's own convention, as SPICE returns it — the neutral
                // choice, and the one that matches a product built on the same
                // body-fixed frame. No convention is right for every scene: the
                // prime meridian of the *product* being matched need not be the
                // body's, and a draped texture whose UV origin sits 180 deg from
                // the body-fixed +X axis needs `Shifted` instead. Override per
                // export when the target says otherwise.
                longitude        = LongitudeConvention.Native
                annotationFields =
                    // colorHex so QGIS can bind it to the symbol colour, groupPath
                    // so the group tree survives as a categorisable attribute
                    [ AnnotationField.Key; AnnotationField.Text; AnnotationField.GroupName
                      AnnotationField.GroupPath; AnnotationField.SurfaceName
                      AnnotationField.Geometry; AnnotationField.Semantic
                      AnnotationField.ColorHex; AnnotationField.Length; AnnotationField.WayLength
                      AnnotationField.Area; AnnotationField.DipAngle; AnnotationField.DipAzimuth
                      AnnotationField.StrikeAzimuth ] }
        | ExportPreset.AnnotationTable ->
            { settings with
                format           = ExportFormat.Csv
                granularity      = ExportGranularity.PerAnnotation
                coordinates      = CoordinateMode.Both
                annotationFields = initial.annotationFields }
        | ExportPreset.Profile ->
            { settings with
                format           = ExportFormat.Csv
                granularity      = ExportGranularity.PerPoint
                scope            = ExportScope.Selected
                // geographic so `alt` is present — that column is what the old
                // profile export called `elevation`, and ground distance is what
                // it called `distance`
                coordinates      = CoordinateMode.Both
                useSampledPoints = true
                annotationFields = profileFields
                pointFields      = AnnotationFields.allPointFields }
        | ExportPreset.Boulders ->
            // One row per ellipse. The row's coordinates are the stored ellipse
            // centre; the body's own longitudes, like the GIS preset.
            { settings with
                format           = ExportFormat.Csv
                granularity      = ExportGranularity.PerAnnotation
                scope            = ExportScope.All
                typeFilter       = ExportTypeFilter.EllipsesOnly
                ellipseStatistics = true
                coordinates      = CoordinateMode.Both
                longitude        = LongitudeConvention.Native
                // in enum order, which is the order the export window writes them in
                annotationFields =
                    [ AnnotationField.Key; AnnotationField.Text; AnnotationField.SurfaceName
                      AnnotationField.GroupPath; AnnotationField.SemiMajorAxis
                      AnnotationField.SemiMinorAxis; AnnotationField.MajorAxisAzimuth ]
                    @ metadataFields }
        | ExportPreset.Craters ->
            // the Boulders file, and the profiles generated from its ellipses beside it
            { applyPreset ExportPreset.Boulders settings with withProfiles = true }
        | ExportPreset.Lineaments ->
            // one row per polyline, and the profiles generated from it beside it; the
            // polyline counterpart of Craters
            { settings with
                format           = ExportFormat.Csv
                granularity      = ExportGranularity.PerAnnotation
                scope            = ExportScope.All
                typeFilter       = ExportTypeFilter.LinesOnly
                withProfiles     = true
                coordinates      = CoordinateMode.Both
                longitude        = LongitudeConvention.Native
                // in enum order, which is the order the export window writes them in
                annotationFields =
                    [ AnnotationField.Key; AnnotationField.Text; AnnotationField.SurfaceName
                      AnnotationField.Length; AnnotationField.WayLength; AnnotationField.Bearing
                      AnnotationField.GroupPath ]
                    @ metadataFields }
        | ExportPreset.LineamentPoints ->
            // Every annotation, one row per point, in one file: the polylines give the
            // along-track rows, their profiles the cross-track ones, and parentKey /
            // profileStation tie each profile row to its polyline (empty on the polyline's
            // own rows). No second file: it is a per-annotation feature.
            { settings with
                format           = ExportFormat.Csv
                granularity      = ExportGranularity.PerPoint
                scope            = ExportScope.All
                typeFilter       = ExportTypeFilter.All
                coordinates      = CoordinateMode.Both
                longitude        = LongitudeConvention.Native
                useSampledPoints = true
                // in enum order, which is the order the export window writes them in
                annotationFields =
                    [ AnnotationField.Key; AnnotationField.Text; AnnotationField.SurfaceName
                      AnnotationField.Geometry; AnnotationField.Length; AnnotationField.WayLength
                      AnnotationField.Bearing; AnnotationField.GroupPath ]
                    @ profileLinkFields
                    @ metadataFields
                pointFields      = AnnotationFields.allPointFields }
        | ExportPreset.Fractures ->
            // One row per segment. Ellipses have no clicked-to-clicked segments and
            // produce no rows, so no type filter is needed.
            { settings with
                format           = ExportFormat.Csv
                granularity      = ExportGranularity.PerSegment
                scope            = ExportScope.All
                coordinates      = CoordinateMode.Both
                longitude        = LongitudeConvention.Native
                // in enum order, which is the order the export window writes them in
                annotationFields =
                    [ AnnotationField.Key; AnnotationField.Text; AnnotationField.SurfaceName
                      AnnotationField.WayLength; AnnotationField.GroupPath ]
                    @ metadataFields }
        | ExportPreset.AttitudePlanes ->
            { settings with format = ExportFormat.Attitude }
        | ExportPreset.ContinuousGeoJson ->
            { settings with format = ExportFormat.ContinuousGeoJson }
        | _ -> settings

    let fileExtension (format : ExportFormat) =
        match format with
        | ExportFormat.Csv -> "csv"
        | _                -> "json"

    let formatLabel (format : ExportFormat) =
        match format with
        | ExportFormat.Csv              -> "CSV table (*.csv)"
        | ExportFormat.GeoJson          -> "GeoJSON (*.json)"
        | ExportFormat.Attitude         -> "Attitude planes (*.json)"
        | ExportFormat.ContinuousGeoJson -> "Continuous GeoJSON (*.json)"
        | _                             -> string format

    let allFormats =
        [ ExportFormat.Csv; ExportFormat.GeoJson
          ExportFormat.Attitude; ExportFormat.ContinuousGeoJson ]

    /// True when picking the format arms a background export instead of writing
    /// a file once.
    let isContinuous (format : ExportFormat) =
        format = ExportFormat.ContinuousGeoJson

    let granularityLabel (granularity : ExportGranularity) =
        match granularity with
        | ExportGranularity.PerAnnotation -> "one record per annotation"
        | ExportGranularity.PerSegment    -> "one record per segment"
        | _                               -> "one record per point"

    /// Per segment is a CSV table only: a GeoJSON feature per segment would need a
    /// geometry model of its own, and nobody asked for one.
    let granularitiesFor (format : ExportFormat) =
        match format with
        | ExportFormat.Csv -> [ ExportGranularity.PerAnnotation; ExportGranularity.PerPoint; ExportGranularity.PerSegment ]
        | _                -> [ ExportGranularity.PerAnnotation; ExportGranularity.PerPoint ]

    let scopeLabel (scope : ExportScope) =
        match scope with
        | ExportScope.All      -> "All annotations"
        | ExportScope.Visible  -> "Visible annotations only"
        | _                    -> "Selected annotations only"

    /// A GeoJSON geometry is written in one coordinate system, never two, so
    /// offering "Both" there suggests a choice the format cannot express. CSV
    /// has no geometry and just emits both sets of columns, so it keeps it.
    ///
    /// A UI constraint only: the record builder still honours whatever it is
    /// given, so a programmatic caller setting `Both` is unaffected.
    let coordinateModesFor (format : ExportFormat) =
        match format with
        | ExportFormat.GeoJson -> [ CoordinateMode.Cartesian; CoordinateMode.Geographic ]
        | _                    -> [ CoordinateMode.Cartesian; CoordinateMode.Geographic; CoordinateMode.Both ]

    let coordinateLabel (mode : CoordinateMode) =
        match mode with
        | CoordinateMode.Cartesian  -> "Cartesian (x, y, z)"
        | CoordinateMode.Geographic -> "Geographic (lat, lon, alt)"
        | _                         -> "Both"

    let longitudeLabel (convention : LongitudeConvention) =
        match convention with
        | LongitudeConvention.Native         -> "Native (as returned for the body)"
        | LongitudeConvention.Flipped        -> "Flipped (360 - lon)"
        | LongitudeConvention.Shifted        -> "Shifted by 180 deg (lon + 180)"
        | LongitudeConvention.FlippedShifted -> "Flipped and shifted (180 - lon)"
        | _                                  -> string convention

    let allLongitudeConventions =
        [ LongitudeConvention.Native; LongitudeConvention.Flipped
          LongitudeConvention.Shifted; LongitudeConvention.FlippedShifted ]

    let latLonAltSourceLabel (source : LatLonAltSource) =
        match source with
        | LatLonAltSource.AaraFile -> "File (.aara)"
        | _                        -> "SPICE"

    let allLatLonAltSources =
        [ LatLonAltSource.Spice; LatLonAltSource.AaraFile ]

    /// True when the format ignores every setting below the format dropdown.
    let hasFixedSchema (format : ExportFormat) =
        format = ExportFormat.Attitude || format = ExportFormat.ContinuousGeoJson
