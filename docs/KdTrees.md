### General concept

PRo3D has two mechanisms for picking:
 1. geometry based picking on surfaces via KdTrees. This is implemented via [aardvark.geometry.intersection](https://github.com/aardvark-platform/aardvark.algodat/tree/3b225ef80e87c24177fcd1230c1e368408c52e6b/src/Aardvark.Geometry.Intersection). 
 2. rendering driven picking via pixel-readback. This one is used for picking existing annotations in a scene. Starting point is [here](https://github.com/pro3d-space/PRo3D/blob/1c8601d9fc88f81a03dae12965af1fb72fe61bcd/src/PRo3D.Core/Drawing/PackedRendering.fs#L519).

Here we describe the current state of KdTree picking (notes by harald: Parts of this seems to have no official documentation, thus i reconstruted it from my "rework" efforts for KdTrees, at least it makes sense and matches current data available and the current source code).
One could create a single kdtree for a whole OPC hierarchy (1). Another option is to create "smaller" KdTrees for leaf nodes of OPC hierarchies (2).
PRo3D generally supported both, but especially for huge scenes (1) is problematic.
The plan is to fade-out (1) in favor of (2).
 1. Master KdTree files:  
 ![alt text](./images/masterKdTree.png). Usage/Loading can be seen [here](https://github.com/aardvark-platform/OpcViewer/blob/7fdf368e1e59a2c33c0cc7e5ca3e20b8c18a42a0/src/OPCViewer.Base/KdTrees.fs). Packing a complete hierarchy into a single file has several drawbacks: firstly it takes a long loading time, secondly it is not out-of-core and thirdly it might have issues with floating-point precision for huge scenes (all files i have seen have double precision though). Recently [`ignoreMasterKdTree`](https://github.com/aardvark-platform/OpcViewer/blob/7fdf368e1e59a2c33c0cc7e5ca3e20b8c18a42a0/src/OPCViewer.Base/KdTrees.fs#L212) flag was introduced to provide a transition scheme for master KdTrees.
 2. Per-Patch KdTree files. Typically they are placed just in the "top-level" patch directory. 
![alt text](./images/patchKdTrees.png). (note by harald: i have seen hierarchies where those are placed in the respective patch directory. This seems to have changed over time though)


### Loading of Per-Patch KdTree files

Loading takes place [here](https://github.com/aardvark-platform/OpcViewer/blob/7fdf368e1e59a2c33c0cc7e5ca3e20b8c18a42a0/src/OPCViewer.Base/KdTrees.fs#L210). A validation step makes sure that all KdTrees are here. If not, in-place KdTree creation can be [triggered via appropriate flags](https://github.com/aardvark-platform/OpcViewer/blob/7fdf368e1e59a2c33c0cc7e5ca3e20b8c18a42a0/src/OPCViewer.Base/KdTrees.fs#L262):
```
 9: there are missing Kd0Paths. The first one has the following path: K:\gardencity\MSL_Mastcam_Sol_925_id_48420\OPC_000_000\patches\03-Patch-00001~0035\00-Patch-00016~0005-0.aakd
 9: in total there are 24/24 of Kd0Paths missing
```

### Lazy KdTree caches

To support lazy loading of particular KdTrees, the loading can be delayed via [LazyKdTrees](https://github.com/aardvark-platform/OpcViewer/blob/7fdf368e1e59a2c33c0cc7e5ca3e20b8c18a42a0/src/OPCViewer.Base/KdTrees.fs#L277).
To build a list of lazy kdtrees, unfortunately the original kdtree needs to be loaded once to extract the bounding box currently (partly reading of kdtrees could get rid of this of course).
The bounding box, kdtree tuples are stored in .cache files to prevent this step when loading a surface, [see here.](https://github.com/aardvark-platform/OpcViewer/blob/7fdf368e1e59a2c33c0cc7e5ca3e20b8c18a42a0/src/OPCViewer.Base/KdTrees.fs#L305)

Recently i tried to make this quite robust, if however the cache file cannot be loaded or is invalid, the loading code can be used to create a new cache file. If the surface is loaded from a readonly file system or another problem appears this fails and is ignored (see [here](https://github.com/aardvark-platform/OpcViewer/blob/7fdf368e1e59a2c33c0cc7e5ca3e20b8c18a42a0/src/OPCViewer.Base/KdTrees.fs#L307)).

Once a lazy KdTree has been loaded (the tree plus its triangles), PRo3D keeps it and every pick uses that copy: the hover pick, a click, Sky sampling and the exporters share it, and a patch is read from disk once ([#874](https://github.com/pro3d-space/PRo3D/issues/874)). Before, the same patch could be loaded again and again, seconds each, and clicks arriving during such a load were lost. Removing a surface or rebuilding its KdTrees drops the loaded trees; the next pick loads them again.

Loaded trees are also dropped so that memory stays bounded; a dropped tree is loaded again by the next pick that needs it:

| rule | default | environment variable |
|---|---|---|
| unused for this long | 10 minutes | `PRO3D_KDTREE_IDLE_MINUTES` |
| all loaded trees together over this (estimated: triangles plus the tree file's size); the least recently used go first | 2048 MB | `PRO3D_KDTREE_BUDGET_MB` |

The tree just loaded is always kept, even if it alone is over the budget. The log says when trees are dropped (`[KdTree] dropped …`). The memory chip in the top bar shows the loaded trees and their size against the budget live, on hover ([MemoryStatus.md](MemoryStatus.md)).

### What a load costs

Loading a lazy tree reads its `.aakd` file and builds its object set: the triangles of its own leaf patch's positions grid (`patches/<leaf>/<positions>.aara`; the `.aakd` files of all leaves sit together in the root patch's folder, but each reads a different grid). The tree stores triangle numbers into that set, so the triangles must come out in exactly the order the tree was built with: per quad, in row order, `(a, b, c)` and `(c, b, d)`, and two degenerate filler triangles for a quad with a NaN corner (`TriangleSet.ofGrid`, tested against the original pipeline in `TriangleSetTests`).

The log line `loading kd tree: <file> 0.150 s (tree file 0.020 s, triangles 0.130 s)` times the whole load. For a 1032 x 1032 patch of the test data (2.09M triangles) the triangles take about 0.1 s; they used to take 1-2.5 s, mostly in copying them one by one into the `TriangleSet`. The triangles of such a patch take about 150 MB (three `V3d` corners per triangle), which is what the budget above counts.

## Create KdTrees for an OPC hierarchy.

KdTrees can be constructed:
 - directly from within PRo3D. This is now available via the UI
 ![alt text](./images/createKdTree.png)
 - the [library](https://www.nuget.org/packages/OPCViewer.Base) and in [particular](https://github.com/aardvark-platform/OpcViewer/blob/7fdf368e1e59a2c33c0cc7e5ca3e20b8c18a42a0/src/OPCViewer.Base/KdTrees.fs#L307).
 - the command-line tool, `pro3d-tool kdtree`. see [here](./Pro3DTool.md).

## Behavior as of June 2024 (version 4.24.0)


## Loading behavior 

| OPC | KdTree Kind | Loads as-is | Recommendation | Remark for PRo3D developers |
| --- | ----------- | ----------- | -------------- | ----- |
| OPC_JezeroTest1m_nokdtree | No kd Tree | Yes, no picking, prints `WARNING: [KdTrees] Kdtree not available, please build it manually using opc-tool or pro3d.` | Create KdTree using PRo3D or opc-tool ![alt text](images/createKdTree2.png) and reload the hierarchy. | - |
| OPC_JezeroTest1m_v2021 | OPC created using per patch kd trees | Yes, picking available fast loading, low memory | None | - |
| OPC_JezeroTest1m | OPC created without per patch kdTrees, but with master kd tree file (mostly late 2023) | Yes loads, but takes lot of memory since kdtree for whole opc is loaded. Also PRo3D reports this line in stdout `WARNING: Found master kdtree - loading incore. THIS NEEDS A LOT OF MEMORY. CONSIDER CREATING PER-PATCH KD TREES..` | Delete `*.aakd` and create new kd trees using PRo3D or opc-tool. Note that PRo3D never deletes the master kdtree file as whis would be cumbersome. Users confronted with this situation currently really need to delete unwanted huge kd tree files. | This beharior could be changed to [ignore the master kd tree](https://github.com/aardvark-platform/OpcViewer/blob/7fdf368e1e59a2c33c0cc7e5ca3e20b8c18a42a0/src/OPCViewer.Base/KdTrees.fs#L212) |
| MSL Sol 1275 (from pro3d.space page) | both, single and master kdtrees, [in september 2025](https://github.com/pro3d-space/PRo3D/issues/534) i added another tweak (see issue & PR) | Yes | Regenerate KdTrees if feasible | [here](https://github.com/pro3d-space/PRo3D/issues/534) |

## File system behavior

Since OPCs with inconsistent `Patches` vs `patches` and `images` vs `Images` are in the wild, we introduced a mechanism to deal with those transparent to the user. This was a bad decision since it is overly complex. 
Relevant parts are:
 - [Probing paths](https://github.com/aardvark-platform/aardvark.rendering/blob/3a3044847739d07bf57eadae02923868357c3b4f/src/Aardvark.SceneGraph.Opc/OpcPaths.fs#L53)
 - And several repair paths, [here](https://github.com/aardvark-platform/OpcViewer/blob/e401124e7636133a2e2ac26b5316d1662a0a1d0c/src/OPCViewer.Base/KdTrees.fs#L51), [here](https://github.com/aardvark-platform/OpcViewer/blob/e401124e7636133a2e2ac26b5316d1662a0a1d0c/src/OPCViewer.Base/KdTrees.fs#L66), and [here](https://github.com/aardvark-platform/OpcViewer/blob/e401124e7636133a2e2ac26b5316d1662a0a1d0c/src/OPCViewer.Base/KdTrees.fs#L80)

There are some dead-ends, of this approach, which happens concerned with .cache files. While wrong paths in .cache files can be fixed using [this](https://github.com/aardvark-platform/OpcViewer/blob/e401124e7636133a2e2ac26b5316d1662a0a1d0c/src/OPCViewer.Base/KdTrees.fs#L108), this might fail (especially when also path separators change and capitalization is completely messed up on case-sensitive systems with case insensitive external disks). Then the caches get rebuilt. Currently PRo3D tries to write the caches, even if the file system is readonly (like sometimes when mounting NTFS on mac). See relevant code [here](https://github.com/aardvark-platform/OpcViewer/blob/e401124e7636133a2e2ac26b5316d1662a0a1d0c/src/OPCViewer.Base/KdTrees.fs#L337).


## Partially currupt/deleted kd trees

Generally by using the `validateKdTrees` flag all sub-kdtrees would be verified and rebuilt if needed. For WSYWYG however this validation/repair does not take place automatically. Another reason for not repairing broken OPC directories is that it disables a fast path when cache files are broken. Generally we could change this. Relevant parts are [here](https://github.com/aardvark-platform/OpcViewer/blob/fb94d0c74f9759a3ab07a71dcccac82f8186e776/src/OPCViewer.Base/KdTrees.fs#L297).

## Small triangles: ray direction scaling

Aardvark.Base's ray-triangle test (`Ray3d.HitsTriangle`) rejects a hit when
`det = edge01 · (direction × edge02)` is within an absolute ±1e-7. With a unit ray, `det` is
about edge², so triangles with edges below ~3.2e-4 *file units* are never hit, whatever the
angle. A shape model in kilometres with facets finer than ~30 cm (e.g. the 5 cm DART Dimorphos
patch) could not be picked at all.

`det` also scales with the length of the ray direction, so every kd-tree query in PRo3D goes
through `PRo3D.Core.KdIntersection.intersect`. It lengthens the direction by 1e6 and scales
the hit parameter back, so callers still get `t` along their own ray. Hittable edges then go
down to ~3.2e-7 file units. Use it instead of calling `KdIntersectionTree.Intersect` directly.
Remove it once aardvark.base compares `det` against a bound relative to the triangle size
([aardvark.base#169](https://github.com/aardvark-platform/aardvark.base/issues/169); removal is tracked in
[#828](https://github.com/pro3d-space/PRo3D/issues/828)).
