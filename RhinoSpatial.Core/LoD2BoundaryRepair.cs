namespace RhinoSpatial.Core
{
    /// <summary>
    /// Exact, conservative repairs for LoD2 boundary rings. Nothing is moved,
    /// added or invented: only zero-area artifacts that immediately retrace the
    /// same segment are removed, and every repair is reported by the caller.
    /// </summary>
    public static class LoD2BoundaryRepair
    {
        private sealed class Node
        {
            public Node(Coordinate3D value) { Value = value; }
            public Coordinate3D Value { get; }
            public Node Prev { get; set; } = null!;
            public Node Next { get; set; } = null!;
        }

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
        //
        // Spurs are removed leftmost-first in cyclic scan order, exactly like
        // rescanning the ring from its first point after every removal: a
        // removal can only create new spurs at the junction it changes, so the
        // scan resumes there instead of restarting. Each removal invalidates at
        // most three already-checked triples, which keeps the total work linear
        // in the ring size even when every other point is a spur.
        public static bool TryRemoveRetracedSpurs(
            IReadOnlyList<Coordinate3D> ring,
            out List<Coordinate3D> cleaned,
            out int removedSpurs,
            CancellationToken cancellationToken = default)
        {
            var count = ring.Count;
            if (count > 1 && ring[0] == ring[count - 1])
            {
                count--;
            }

            cleaned = new List<Coordinate3D>(count);
            removedSpurs = 0;
            if (count < 3)
            {
                for (var i = 0; i < count; i++)
                {
                    cleaned.Add(ring[i]);
                }

                return false;
            }

            var nodes = new Node[count];
            for (var i = 0; i < count; i++)
            {
                nodes[i] = new Node(ring[i]);
            }

            for (var i = 0; i < count; i++)
            {
                nodes[i].Next = nodes[(i + 1) % count];
                nodes[i].Prev = nodes[(i + count - 1) % count];
            }

            var head = nodes[0];
            var scan = head;
            var verified = 0; // triples starting at the first `verified` nodes are known spur-free
            var remaining = count; // triples left to check before the ring is known spur-free
            var steps = 0;

            while (remaining > 0)
            {
                if ((steps++ & 4095) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var first = scan;
                var second = scan.Next;
                var third = second.Next;
                if (second.Value == first.Value || third.Value != first.Value)
                {
                    verified++;
                    remaining--;
                    scan = second;
                    continue;
                }

                // Spur (a, b, a): remove the tip and the repeated point, keep
                // the first occurrence exactly where it was.
                removedSpurs++;
                var after = third.Next;
                first.Next = after;
                after.Prev = first;
                count -= 2;

                var seamMoved = second == head || third == head;
                if (seamMoved)
                {
                    head = after;
                }

                if (count < 3)
                {
                    break;
                }

                if (seamMoved)
                {
                    // The list start moved past the removed pair; only the two
                    // triples across the new seam can be new spurs.
                    scan = first.Prev;
                    verified = count - 2;
                }
                else if (first == head)
                {
                    scan = first;
                    verified = 0;
                }
                else
                {
                    scan = first.Prev;
                    verified--;
                }

                remaining = count - verified;
            }

            var node = head;
            for (var i = 0; i < count; i++)
            {
                cleaned.Add(node.Value);
                node = node.Next;
            }

            return removedSpurs > 0;
        }
    }
}
