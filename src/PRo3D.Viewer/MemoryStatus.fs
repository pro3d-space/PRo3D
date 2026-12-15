namespace PRo3D.Viewer

open System
open System.Globalization
open PRo3D.Core.Surface

/// The memory readout's source: what the picking caches hold and how big the process is,
/// read from *outside* `app.lock`, like `Busy` (docs/MemoryStatus.md).
///
/// The caches are process-wide mutable stores, not model state, and the readout should keep
/// counting while a cold KdTree load blocks the update thread - so this is an HTTP route the
/// page polls, not an adaptive value.
module MemoryStatus =

    /// `{"kdtree":{"loaded":3,"loading":0,"bytes":123,"budget":2147483648},"heap":…,"process":…}`.
    /// Hand-written like `Busy.toJson`: numbers only, nothing to escape. Invariant culture so a
    /// German locale cannot turn a number into "1,5".
    let toJson () =
        let kd = DebugKdTreesX.stats ()
        let heap = GC.GetTotalMemory false
        let proc = Environment.WorkingSet
        String.Format(
            CultureInfo.InvariantCulture,
            "{{\"kdtree\":{{\"loaded\":{0},\"loading\":{1},\"bytes\":{2},\"budget\":{3}}},\"heap\":{4},\"process\":{5}}}",
            kd.loaded, kd.loading, kd.bytes, kd.budgetBytes, heap, proc)
