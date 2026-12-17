# Surface Comparison

Compares two surfaces (for example two reconstructions of the same scene) by measuring the
distance between them inside small areas you place on the terrain.

Open it with the **Surface Comparison** dashboard mode; it adds the **Comparison** panel.

## Workflow

1. In the Comparison panel pick **Surface1** and **Surface2** (they need distinct names).
   With the **Comparison area** tool active, **T** flips between them, one visible at a time.
2. Select the **Comparison area** tool (crop icon in the tool strip) and click the terrain
   (Ctrl+click unless [Direct Tool Mode](DirectToolMode.md) is on) to place an area. The new
   area is shown as a sphere with the **Default Area Radius**.
3. While it is selected, press **+** / **-** to resize it and **Enter** to finish.
4. Press **Update Measurements**. For every area, PRo3D samples the vertices of both surfaces
   inside it and computes their distances (**Distance Calculation Mode**: `SurfaceNormal`
   or `Spherical`). The sphere is replaced by the sampled points, coloured green
   (close) to red (far), with grey lines connecting each pair. Select an area to see its
   colour legend and statistics. Clicking the **Area Comparison** header recomputes only
   the areas. The legend is a tile of the [color legend dock](ColorLegends.md); the paint
   brush icon in the area's row shows/hides it, as does the tile's close button. The icon
   is greyed out and takes no clicks until the area's statistics are computed.

**Update Measurements** also compares the two surfaces' coordinate systems (size along the
axes and their rotation; the **Origin** drop-down picks the centre). **Export** writes everything
to JSON in the PRo3D home directory.

*Annotation Length Comparison* is not functional: it needs the "Bookmark" annotation projection,
which was removed (see `Projection.ofInt` in `Annotation-Model.fs`).

The full illustrated walkthrough is in the user manual,
[`PRo3D_ShortUserManual/SurfaceComparison.tex`](PRo3D_ShortUserManual/SurfaceComparison.tex);
the test protocol covers it as tc:45–48.

There is no full-surface difference map: distances are computed only inside the areas you place.

## Notes

- The calculation makes both surfaces visible and active. It runs on the update thread (the
  "background" thread of `ComparisonApp` only posts the actions back), so the window waits
  for it; the busy indicator shows *comparing surfaces* meanwhile.
- The difference points are rendered relative to the area centre so they stay stable at
  planetary distances.
- Comparison state, areas included, is saved with the scene under `comparisonApp`.
- Each area logs the vertex count on each surface, the fitted plane normal and the ray origin
  of the Spherical mode, and the time of each step (`[Comparison] <area>: <n> vertices of
  <surface> in … s`, `plane in … s`, `<n> distances in … s`).
- Both surfaces are compared where they are drawn: with their **surface transformation**
  (translation, rotation, scale, flip Z), the pre-transform from import and, for surfaces
  bound to a SPICE body in the GIS settings, the SPICE placement at the observation time:
  the same placement rendering and picking use (`SurfaceIntersection.surfaceTrafo`). Before,
  the comparison placed the vertices with a different composition that ignored the
  pre-transform and the SPICE binding, so two surfaces registered with a transformation
  were compared unregistered. The coordinate system measurements (rotation, origin, sizes)
  are of that placement too, so they now include the pre-transform.
- Cost is bounded however large the area: the vertices are filtered into the sphere
  while the KdTree leaves are walked (no copy of a whole leaf), and at most 4000 distances
  are cast from a sample spread over the area (of the sparser vertex set; with *high
  resolution* 16 000, of the denser one); the plane fit uses at most 20 000 vertices. A
  large area on a fine model took minutes and around 10 GB before, about half a minute
  now. The colour points and statistics are of the rays cast. The vertices are kept only
  while computing.
- Benchmark: `src/Tests/SurfaceComparisonBenchmark.fs`, opt-in. Set `PRO3D_COMPARE_SCENE`
  (a `.pro3d` with the two surfaces), `PRO3D_COMPARE_CENTRE` (`"x y z"`, world),
  `PRO3D_COMPARE_RADIUS` (m), optionally `PRO3D_COMPARE_SURFACES` and `PRO3D_COMPARE_MODE`,
  then run the test list `surface comparison benchmark`; it prints time, peak memory and
  distance quantiles (the vertex counts are in the log). Its output describes the models
  it ran on: keep it out of issues and PRs when they are not public.
- Spherical mode casts from the centre of both surfaces together, so a local patch can be
  compared against a global model. SurfaceNormal fits its plane on the denser of the two
  vertex sets.
- Fine meshes in kilometre units (facets below ~30 cm) are hittable through the ray-direction
  scaling described in [KdTrees.md](KdTrees.md#small-triangles-ray-direction-scaling).
- Tests: `src/Tests/SurfaceComparisonTest.fs`. The DART Dimorphos v003 OBJs are downloaded from
  the PDS Small Bodies Node on first use (`$PRO3D_TEST_DOWNLOADS`, else
  `%LOCALAPPDATA%\PRo3D\test-downloads`). Those cases skip offline.
