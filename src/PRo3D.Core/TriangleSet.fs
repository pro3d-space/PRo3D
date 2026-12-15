namespace PRo3D.Core.Surface

open System.Collections.Generic
open Aardvark.Base
open Aardvark.Geometry

module TriangleSet =

    /// Builds triangle indices for a 2D grid of the given size, skipping
    /// any quad where at least one vertex position is NaN.
    /// Each grid cell (x,y) produces two triangles (6 indices).
    /// Replaces the combination of getInvalidIndices3f + ComputeIndexArray.
    let computeGridIndices (size : V2i) (positions : V3f[]) =
        let w = size.X
        let h = size.Y
        let maxQuads = (w - 1) * (h - 1)
        let result = List<int>(maxQuads * 6)

        for y in 0 .. h - 2 do
            for x in 0 .. w - 2 do
                let a = y * w + x
                let b = (y + 1) * w + x
                let c = y * w + x + 1
                let d = (y + 1) * w + x + 1

                if not (positions.[a].AnyNaN || positions.[b].AnyNaN ||
                        positions.[c].AnyNaN || positions.[d].AnyNaN) then
                    result.Add(a); result.Add(b); result.Add(c)
                    result.Add(c); result.Add(b); result.Add(d)

        result.ToArray()

    /// Top-left grid index of the quad each *picked* triangle belongs to - triangle `i`
    /// belongs to entry `i / 2` - or -1 where a triangle carries no grid position.
    ///
    /// This is the compact form of the triangle-to-grid mapping needed to look up per-vertex
    /// data at a picked triangle: one int per quad instead of six, and no jagged
    /// per-triangle arrays. For a 1032x1032 patch that is 4 MB rather than the ~100 MB an
    /// `int[3]` per triangle costs, which matters because the mapping is cached per patch and
    /// rebuilt whenever the 3D cursor moves onto a new patch.
    ///
    /// The order must match the object set the KdTree was built from, which is produced by
    /// `DebugKdTreesX.loadTriangles'` = `PRo3DCSharp.ComputeIndexArray` followed by
    /// `getTriangleSet`. That path does **not** compact: an invalid quad leaves six zero
    /// indices, so it degenerates to `(positions[0], positions[0], positions[0])` and is only
    /// dropped by the NaN filter when `positions[0]` is itself NaN. So:
    ///
    ///   * `positions[0]` NaN  - the fillers are dropped, only valid quads are numbered.
    ///   * `positions[0]` valid - the fillers survive and occupy triangle slots, so every quad
    ///     is numbered and invalid ones are marked -1.
    ///
    /// Getting this wrong does not fail loudly: it displaces every lookup by the number of
    /// invalid quads before the hit and returns plausible values from the wrong vertices.
    let computeTriangleQuadStarts (size : V2i) (positions : V3f[]) =
        let w = size.X
        let h = size.Y
        let quadCount = max 0 ((w - 1) * (h - 1))
        let result = List<int>(quadCount)

        // does a degenerate filler triangle survive getTriangleSet's NaN filter?
        let fillersSurvive = positions.Length > 0 && not positions.[0].AnyNaN

        for y in 0 .. h - 2 do
            for x in 0 .. w - 2 do
                let a = y * w + x
                let b = a + w

                if not (positions.[a].AnyNaN || positions.[b].AnyNaN ||
                        positions.[a + 1].AnyNaN || positions.[b + 1].AnyNaN) then
                    result.Add a
                elif fillersSurvive then
                    result.Add -1

        result.ToArray()

    /// A list of `count` default corners whose buffer can be written through
    /// `CollectionsMarshal.AsSpan`: the object set's storage, allocated once.
    let private cornerList (count : int) =
        let corners = List<V3d>(count)
        System.Runtime.InteropServices.CollectionsMarshal.SetCount(corners, count)
        corners

    /// A `TriangleSet` holding `corners` (three per triangle) as its storage, without a copy.
    /// `TriangleSet(IEnumerable<Triangle3d>)` adds every corner to a fresh list one by one -
    /// for a 1M-point patch that took longer than reading and triangulating it together.
    let ofCorners (corners : List<V3d>) =
        let set = TriangleSet()
        set.Position3dList <- corners
        set

    /// The triangles of a patch grid, in object-set order, for `DebugKdTreesX.loadTriangles'`:
    /// exactly what `PRo3DCSharp.ComputeIndexArray` followed by `getTriangleSet` on the
    /// transformed positions gives, in one pass, without the index array.
    ///
    /// A KdTree stores triangle numbers into this set, so the order is fixed by the trees on
    /// disk. Per quad, in row order, two triangles `(a, b, c)` and `(c, b, d)`. A quad with a NaN
    /// corner keeps two degenerate fillers `(v0, v0, v0)` (`ComputeIndexArray` leaves its six
    /// indices at 0), which survive unless `v0` is NaN - see `computeTriangleQuadStarts`.
    /// Triangles with a NaN corner after `affine` are dropped, as `getTriangleSet` does.
    ///
    /// The corners are written straight into the set's storage, sized by a counting pass:
    /// one allocation of the final size, no `Triangle3d` array in between.
    let ofGrid (affine : Trafo3d) (size : V2i) (positions : V3f[]) : TriangleSet =
        let w = size.X
        let h = size.Y
        let fwd = affine.Forward
        let vertices = Array.zeroCreate<V3d> positions.Length
        for i in 0 .. positions.Length - 1 do
            vertices.[i] <- fwd.TransformPos(positions.[i].ToV3d())

        let filler = if vertices.Length > 0 then vertices.[0] else V3d.NaN
        let fillerSurvives = not filler.AnyNaN

        let inline quadInvalid a b c d =
            positions.[a].AnyNaN || positions.[b].AnyNaN || positions.[c].AnyNaN || positions.[d].AnyNaN
        let inline keep (p0 : V3d) (p1 : V3d) (p2 : V3d) =
            not (p0.AnyNaN || p1.AnyNaN || p2.AnyNaN)

        let mutable count = 0
        for y in 0 .. h - 2 do
            for x in 0 .. w - 2 do
                let a = y * w + x
                let b = a + w
                let c = a + 1
                let d = b + 1
                if quadInvalid a b c d then
                    if fillerSurvives then count <- count + 2
                else
                    if keep vertices.[a] vertices.[b] vertices.[c] then count <- count + 1
                    if keep vertices.[c] vertices.[b] vertices.[d] then count <- count + 1

        let corners = cornerList (count * 3)
        let out = System.Runtime.InteropServices.CollectionsMarshal.AsSpan corners
        let mutable n = 0
        for y in 0 .. h - 2 do
            for x in 0 .. w - 2 do
                let a = y * w + x
                let b = a + w
                let c = a + 1
                let d = b + 1
                if quadInvalid a b c d then
                    if fillerSurvives then
                        for k in 0 .. 5 do out.[n + k] <- filler
                        n <- n + 6
                else
                    let pa = vertices.[a]
                    let pb = vertices.[b]
                    let pc = vertices.[c]
                    let pd = vertices.[d]
                    if keep pa pb pc then
                        out.[n] <- pa
                        out.[n + 1] <- pb
                        out.[n + 2] <- pc
                        n <- n + 3
                    if keep pc pb pd then
                        out.[n] <- pc
                        out.[n + 1] <- pb
                        out.[n + 2] <- pd
                        n <- n + 3
        ofCorners corners

    /// Indices of the positions with a NaN component, ascending.
    let getInvalidIndices3f (positions : V3f[]) =
        let result = List<int>(64)
        for i in 0 .. positions.Length - 1 do
            if positions.[i].AnyNaN then
                result.Add(i)
        result.ToArray()

    /// Index triples into `vertices` as triangles; an incomplete trailing triple and triangles
    /// with a NaN corner are dropped.
    let getTriangleSet (indices : int[]) (vertices : V3d[]) =
        let triangles = indices.Length / 3
        let mutable count = 0
        for t in 0 .. triangles - 1 do
            let i = t * 3
            if not (vertices.[indices.[i]].AnyNaN || vertices.[indices.[i + 1]].AnyNaN || vertices.[indices.[i + 2]].AnyNaN) then
                count <- count + 1
        let corners = cornerList (count * 3)
        let out = System.Runtime.InteropServices.CollectionsMarshal.AsSpan corners
        let mutable n = 0
        for t in 0 .. triangles - 1 do
            let i = t * 3
            let p0 = vertices.[indices.[i]]
            let p1 = vertices.[indices.[i + 1]]
            let p2 = vertices.[indices.[i + 2]]
            if not (p0.AnyNaN || p1.AnyNaN || p2.AnyNaN) then
                out.[n] <- p0
                out.[n + 1] <- p1
                out.[n + 2] <- p2
                n <- n + 3
        ofCorners corners

    /// Consecutive vertex triples as triangles; an incomplete trailing triple and triangles
    /// with a NaN corner are dropped.
    let getTriangleSet3f (vertices : V3f[]) =
        let triangles = vertices.Length / 3
        let mutable count = 0
        for t in 0 .. triangles - 1 do
            let i = t * 3
            if not (vertices.[i].AnyNaN || vertices.[i + 1].AnyNaN || vertices.[i + 2].AnyNaN) then
                count <- count + 1
        let corners = cornerList (count * 3)
        let out = System.Runtime.InteropServices.CollectionsMarshal.AsSpan corners
        let mutable n = 0
        for t in 0 .. triangles - 1 do
            let i = t * 3
            if not (vertices.[i].AnyNaN || vertices.[i + 1].AnyNaN || vertices.[i + 2].AnyNaN) then
                out.[n] <- vertices.[i].ToV3d()
                out.[n + 1] <- vertices.[i + 1].ToV3d()
                out.[n + 2] <- vertices.[i + 2].ToV3d()
                n <- n + 3
        ofCorners corners
