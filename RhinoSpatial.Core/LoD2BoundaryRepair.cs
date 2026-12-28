namespace RhinoSpatial.Core
{
    /// <summary>
    /// Exact, conservative repairs for LoD2 boundary rings. Nothing is moved,
    /// added or invented: only zero-area artifacts that immediately retrace the
    /// same segment are removed, and every repair is reported by the caller.
    /// </summary>
    public static class LoD2BoundaryRepair
    {
        // Name the actual defect so a failed face can be found and judged in
        // the source, instead of a generic conversion failure.
        public static string DescribeInvalidBoundary(NetTopologySuite.Geometries.Polygon polygon)
        {
            var error = new NetTopologySuite.Operation.Valid.IsValidOp(polygon).ValidationError;
            return error?.ErrorType switch
            {
                // NTS reports shell self-crossings and intersecting openings
                // under the same error type, so the wording covers both.
                NetTopologySuite.Operation.Valid.TopologyValidationErrors.SelfIntersection => "boundary or openings intersect",
                NetTopologySuite.Operation.Valid.TopologyValidationErrors.RingSelfIntersection => "boundary or openings intersect",
                NetTopologySuite.Operation.Valid.TopologyValidationErrors.HoleOutsideShell => "opening lies outside the boundary",
                NetTopologySuite.Operation.Valid.TopologyValidationErrors.NestedHoles => "openings are nested inside each other",
                NetTopologySuite.Operation.Valid.TopologyValidationErrors.DisconnectedInteriors => "opening splits the boundary",
                NetTopologySuite.Operation.Valid.TopologyValidationErrors.TooFewPoints => "boundary has too few corners",
                NetTopologySuite.Operation.Valid.TopologyValidationErrors.InvalidCoordinate => "boundary has a non-finite corner",
                NetTopologySuite.Operation.Valid.TopologyValidationErrors.RingNotClosed => "boundary is not closed",
                _ => "invalid boundary or opening"
            };
        }

        // An immediate out-and-back (A -> B -> A) encloses no area. Removing the
        // tip and the repeated point keeps every remaining corner exactly as
        // sourced. Only exact coordinate equality qualifies; near misses stay
        // untouched so ambiguous boundaries still fail honestly downstream.
        // The returned list never repeats its closing point; callers re-close.
        public static bool TryRemoveRetracedSpurs(
            IReadOnlyList<Coordinate3D> ring,
            out List<Coordinate3D> cleaned,
            out int removedSpurs)
        {
            cleaned = new List<Coordinate3D>(ring);
            removedSpurs = 0;
            if (cleaned.Count > 1 && cleaned[0] == cleaned[^1])
            {
                cleaned.RemoveAt(cleaned.Count - 1);
            }

            var changed = true;
            while (changed && cleaned.Count >= 3)
            {
                changed = false;
                for (var i = 0; i < cleaned.Count; i++)
                {
                    var a = cleaned[i];
                    var b = cleaned[(i + 1) % cleaned.Count];
                    var c = cleaned[(i + 2) % cleaned.Count];
                    if (b == a || c != a)
                    {
                        continue;
                    }

                    var first = (i + 1) % cleaned.Count;
                    var second = (i + 2) % cleaned.Count;
                    if (first > second)
                    {
                        (first, second) = (second, first);
                    }

                    cleaned.RemoveAt(second);
                    cleaned.RemoveAt(first);
                    removedSpurs++;
                    changed = true;
                    break;
                }
            }

            return removedSpurs > 0;
        }
    }
}
