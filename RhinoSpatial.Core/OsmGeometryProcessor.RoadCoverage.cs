using System.Diagnostics;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;
using NtsRing = NetTopologySuite.Geometries.LinearRing;

namespace RhinoSpatial.Core;

public sealed partial class OsmGeometryProcessor
{
    private const double RoadCoverageSnapScale = 1000000;
    private const double RoadCoverageNodeEpsilon = 1e-9;
    private const double RoadCoverageAreaBudgetFraction = 0.5;

    private sealed class RoadCoverageFallbackException : Exception
    {
        public RoadCoverageFallbackException(string message) : base(message) { }
    }

    private sealed class RoadCoverageResourceException : Exception
    {
        public RoadCoverageResourceException(string message) : base(message) { }
    }

    private void CheckRoadCoverageTotalCoordinates(long count)
    {
        if (count < 0 || count > Policy.MaximumInputCoordinates)
            throw new RoadCoverageResourceException($"Road coverage exceeds its total coordinate budget ({count} > {Policy.MaximumInputCoordinates}). Select a smaller area.");
    }

    private void TrackRoadCoverageIndex(int count)
    {
        CheckRoadCoverageTotalCoordinates(count);
        Statistics.PeakManagedIndexEntries = Math.Max(Statistics.PeakManagedIndexEntries, count);
    }

    private void AccountRoadCoverageComparison()
    {
        if (++Statistics.EnvelopeComparisons > Policy.MaximumEnvelopeComparisons)
            throw new RoadCoverageResourceException("OSM road coverage exceeds its intersection budget. Select a smaller area.");
    }

    private readonly record struct RoadSegment(Coordinate A, Coordinate B);
    private readonly record struct RoadSplit(double T, Coordinate Point);
    private readonly record struct RoadClearanceSegment(int Ring, int Index, Coordinate A, Coordinate B);

    private readonly struct RoadEdgeKey : IEquatable<RoadEdgeKey>
    {
        public RoadEdgeKey(Coordinate a, Coordinate b)
        {
            AX = a.X; AY = a.Y; BX = b.X; BY = b.Y;
        }
        public double AX { get; }
        public double AY { get; }
        public double BX { get; }
        public double BY { get; }
        public Coordinate A => new(AX, AY);
        public Coordinate B => new(BX, BY);
        public bool Equals(RoadEdgeKey other) => AX == other.AX && AY == other.AY && BX == other.BX && BY == other.BY;
        public override bool Equals(object? obj) => obj is RoadEdgeKey other && Equals(other);
        public override int GetHashCode()
        {
            unchecked
            {
                var hash = AX.GetHashCode();
                hash = (hash * 397) ^ AY.GetHashCode();
                hash = (hash * 397) ^ BX.GetHashCode();
                return (hash * 397) ^ BY.GetHashCode();
            }
        }
    }

    private struct RoadEdgeUse { public int Forward; public int Reverse; }
    private readonly record struct RoadDirectedEdge(Coordinate Start, Coordinate End);
    private readonly record struct RoadCoverageCandidate(RoadRingState Ring, int Index, int Version);

    private sealed class RoadRingState
    {
        public RoadRingState(NtsRing ring)
        {
            Count = ring.NumPoints - 1;
            Coordinates = ring.Coordinates.Take(Count).ToArray();
            Previous = new int[Count]; Next = new int[Count]; Version = new int[Count];
            Alive = new bool[Count]; Locked = new bool[Count]; OriginalIndex = Enumerable.Range(0, Count).ToArray();
            AliveCount = Count;
            for (var index = 0; index < Count; index++)
            {
                Previous[index] = (index + Count - 1) % Count;
                Next[index] = (index + 1) % Count;
                Alive[index] = true;
            }
        }
        public Coordinate[] Coordinates { get; }
        public int[] Previous { get; }
        public int[] Next { get; }
        public int[] Version { get; }
        public bool[] Alive { get; }
        public bool[] Locked { get; }
        public int[] OriginalIndex { get; }
        public int Count { get; }
        public int AliveCount { get; set; }

        public NtsRing ToRing(GeometryFactory factory, CancellationToken token)
        {
            var start = Array.IndexOf(Alive, true);
            if (start < 0) throw new RoadCoverageFallbackException("Road approximation removed a complete ring.");
            var points = new List<Coordinate>();
            var index = start;
            do
            {
                if ((points.Count & 1023) == 0) token.ThrowIfCancellationRequested();
                points.Add(Coordinates[index]);
                index = Next[index];
                if (points.Count > Count) throw new RoadCoverageFallbackException("Road approximation produced an open ring.");
            } while (index != start);
            points.Add(points[0]);
            return factory.CreateLinearRing(points.ToArray());
        }
    }

    private Geometry AssembleDefaultRoadCoverage(IReadOnlyList<Geometry> outputs, double inputArea,
        long outputLimit, CancellationToken token)
    {
        var inputLimit = RoadTileAssemblyInputLimit;
        var stageWatch = Stopwatch.StartNew();
        var segments = new List<RoadSegment>();
        var vertices = new HashSet<Coordinate>();
        long inputCoordinates = 0;
        var snapDeviation = 0.0;
        Coordinate Snap(Coordinate coordinate)
        {
            var snapped = new Coordinate(Math.Round(coordinate.X * RoadCoverageSnapScale) / RoadCoverageSnapScale,
                Math.Round(coordinate.Y * RoadCoverageSnapScale) / RoadCoverageSnapScale);
            snapDeviation = Math.Max(snapDeviation, coordinate.Distance(snapped));
            return snapped;
        }
        foreach (var output in outputs.OrderBy(geometry => geometry.EnvelopeInternal.MinX).ThenBy(geometry => geometry.EnvelopeInternal.MinY))
        {
            token.ThrowIfCancellationRequested();
            ValidateInput(output, token, (int)Math.Min(int.MaxValue, inputLimit), "OSM road coverage assembly input");
            inputCoordinates += output.NumPoints;
            CheckRoadCoverageTotalCoordinates(inputCoordinates);
            foreach (var polygon in RoadCoveragePolygons(output))
            foreach (var ring in new[] { polygon.Shell }.Concat(polygon.Holes))
            {
                if (ring.NumPoints > Policy.MaximumOperationCoordinates)
                    throw new RoadCoverageFallbackException("A coverage ring exceeds the normal operation budget.");
                var coordinates = ring.Coordinates.Select(Snap).ToArray();
                for (var index = 1; index < coordinates.Length; index++)
                {
                    var a = coordinates[index - 1];
                    var b = coordinates[index];
                    if (a.Equals2D(b)) continue;
                    segments.Add(new RoadSegment(a, b));
                    vertices.Add(a); vertices.Add(b);
                }
            }
        }
        Statistics.RoadCoverageSnapMaxVertexDeviation = Math.Max(Statistics.RoadCoverageSnapMaxVertexDeviation, snapDeviation);
        if (segments.Count == 0) throw new RoadCoverageFallbackException("Road coverage contains no boundary segments.");
        TrackRoadCoverageIndex(segments.Count);
        TrackRoadCoverageIndex(vertices.Count);

        var segmentIndex = new STRtree<int>();
        for (var index = 0; index < segments.Count; index++)
            segmentIndex.Insert(new Envelope(segments[index].A, segments[index].B), index);
        segmentIndex.Build();
        for (var index = 0; index < segments.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var segment = segments[index];
            var envelope = new Envelope(segment.A, segment.B);
            envelope.ExpandBy(2 / RoadCoverageSnapScale);
            foreach (var otherIndex in segmentIndex.Query(envelope))
            {
                if (otherIndex <= index) continue;
                var other = segments[otherIndex];
                if (segment.A.Equals2D(other.A) || segment.A.Equals2D(other.B) ||
                    segment.B.Equals2D(other.A) || segment.B.Equals2D(other.B)) continue;
                AccountRoadCoverageComparison();
                var first = RoadOrientation(segment.A, segment.B, other.A);
                var second = RoadOrientation(segment.A, segment.B, other.B);
                var third = RoadOrientation(other.A, other.B, segment.A);
                var fourth = RoadOrientation(other.A, other.B, segment.B);
                if (((first > 0 && second < 0) || (first < 0 && second > 0)) &&
                    ((third > 0 && fourth < 0) || (third < 0 && fourth > 0)))
                    throw new RoadCoverageFallbackException("Road coverage contains crossing boundaries.");
            }
        }
        var splits = new Dictionary<int, List<RoadSplit>>();
        foreach (var point in vertices)
        {
            token.ThrowIfCancellationRequested();
            var envelope = new Envelope(point); envelope.ExpandBy(RoadCoverageNodeEpsilon);
            foreach (var index in segmentIndex.Query(envelope))
            {
                var segment = segments[index];
                if (point.Equals2D(segment.A) || point.Equals2D(segment.B)) continue;
                AccountRoadCoverageComparison();
                var dx = segment.B.X - segment.A.X; var dy = segment.B.Y - segment.A.Y;
                var lengthSquared = dx * dx + dy * dy;
                if (lengthSquared == 0) continue;
                var px = point.X - segment.A.X; var py = point.Y - segment.A.Y;
                if (Math.Abs(dx * py - dy * px) > RoadCoverageNodeEpsilon * Math.Sqrt(lengthSquared)) continue;
                var t = (px * dx + py * dy) / lengthSquared;
                if (t <= RoadCoverageNodeEpsilon || t >= 1 - RoadCoverageNodeEpsilon) continue;
                if (!splits.TryGetValue(index, out var list)) splits[index] = list = new();
                list.Add(new RoadSplit(t, point));
            }
        }
        TrackRoadCoverageIndex(splits.Count);
        TrackRoadCoverageIndex(splits.Sum(list => list.Value.Count));

        var edges = new Dictionary<RoadEdgeKey, RoadEdgeUse>();
        long nodedSegments = 0;
        void AddEdge(Coordinate a, Coordinate b)
        {
            if (a.Equals2D(b)) return;
            CheckRoadCoverageTotalCoordinates(++nodedSegments);
            var forward = RoadCoordinateCompare(a, b) <= 0;
            var key = new RoadEdgeKey(forward ? a : b, forward ? b : a);
            var use = edges.TryGetValue(key, out var existing) ? existing : new RoadEdgeUse();
            if (forward) use.Forward++; else use.Reverse++;
            if (use.Forward > 1 || use.Reverse > 1)
                throw new RoadCoverageFallbackException("Road coverage contains duplicate or overlapping directed edges.");
            edges[key] = use;
        }
        for (var index = 0; index < segments.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var segment = segments[index];
            if (!splits.TryGetValue(index, out var list))
            {
                AddEdge(segment.A, segment.B);
                continue;
            }
            var points = new List<RoadSplit> { new(0, segment.A), new(1, segment.B) };
            points.AddRange(list);
            points.Sort((left, right) =>
            {
                var comparison = left.T.CompareTo(right.T);
                if (comparison != 0) return comparison;
                comparison = left.Point.X.CompareTo(right.Point.X);
                return comparison != 0 ? comparison : left.Point.Y.CompareTo(right.Point.Y);
            });
            var unique = new List<RoadSplit>();
            foreach (var point in points)
                if (unique.Count == 0 || Math.Abs(point.T - unique[^1].T) > 1e-12) unique.Add(point);
            for (var part = 1; part < unique.Count; part++)
                AddEdge(unique[part - 1].Point, unique[part].Point);
        }

        TrackRoadCoverageIndex(edges.Count);
        var directed = new List<RoadDirectedEdge>();
        foreach (var pair in edges)
        {
            var use = pair.Value;
            if (use.Forward == use.Reverse) continue;
            if (use.Forward + use.Reverse != 1)
                throw new RoadCoverageFallbackException("Road coverage contains an ambiguous shared edge.");
            var forward = use.Forward == 1;
            directed.Add(new RoadDirectedEdge(forward ? pair.Key.A : pair.Key.B, forward ? pair.Key.B : pair.Key.A));
        }
        var nextByStart = new Dictionary<Coordinate, int>();
        var ends = new HashSet<Coordinate>();
        for (var index = 0; index < directed.Count; index++)
        {
            if (!nextByStart.TryAdd(directed[index].Start, index) || !ends.Add(directed[index].End))
                throw new RoadCoverageFallbackException("Road coverage contains an ambiguous boundary junction.");
        }
        TrackRoadCoverageIndex(directed.Count);
        TrackRoadCoverageIndex(nextByStart.Count);
        TrackRoadCoverageIndex(ends.Count);
        var cycles = new List<Coordinate[]>();
        long cycleCoordinates = 0;
        var used = new bool[directed.Count];
        for (var seed = 0; seed < directed.Count; seed++)
        {
            token.ThrowIfCancellationRequested();
            if (used[seed]) continue;
            var start = directed[seed].Start;
            var current = seed;
            var points = new List<Coordinate>();
            while (true)
            {
                if ((points.Count & 1023) == 0) token.ThrowIfCancellationRequested();
                if (used[current]) throw new RoadCoverageFallbackException("Road coverage boundaries did not form simple rings.");
                used[current] = true;
                var edge = directed[current];
                points.Add(edge.Start);
                if (edge.End.Equals2D(start)) { points.Add(start); break; }
                if (!nextByStart.TryGetValue(edge.End, out current))
                    throw new RoadCoverageFallbackException("Road coverage contains an open boundary.");
            }
            if (points.Count < 4) throw new RoadCoverageFallbackException("Road coverage produced a degenerate ring.");
            cycleCoordinates += points.Count;
            CheckRoadCoverageTotalCoordinates(cycleCoordinates);
            cycles.Add(NormalizeRoadCycle(points.ToArray()));
        }
        cycles.Sort(RoadCycleCompare);

        TrackRoadCoverageIndex(cycles.Count);
        Statistics.RoadCoverageBoundaryMilliseconds += stageWatch.Elapsed.TotalMilliseconds;
        stageWatch.Restart();
        var assembled = AssembleRoadCoverageCycles(cycles, outputs[0].Factory, token);
        CheckRoadCoverageTotalCoordinates(assembled.NumPoints);
        if (assembled.NumPoints <= outputLimit)
        {
            Statistics.PeakValidationCoordinates = Math.Max(Statistics.PeakValidationCoordinates, assembled.NumPoints);
            if (!assembled.IsValid) throw new RoadCoverageFallbackException("Road coverage produced invalid multipart geometry.");
        }
        var areaResidual = Math.Abs(assembled.Area - inputArea);
        if (!double.IsFinite(areaResidual) || areaResidual > Math.Max(1e-7, Math.Abs(inputArea) * 1e-7))
            throw new RoadCoverageFallbackException("Road coverage snapping changed area beyond its numerical tolerance.");
        Statistics.RoadCoverageNestingMilliseconds += stageWatch.Elapsed.TotalMilliseconds;
        stageWatch.Restart();
        if (assembled.NumPoints <= outputLimit)
        {
            Statistics.RoadCoverageAssemblies++;
            return assembled;
        }

        var simplified = SimplifyRoadCoverage(assembled, snapDeviation, outputLimit, token);
        Statistics.RoadApproximationMilliseconds += stageWatch.Elapsed.TotalMilliseconds;
        Statistics.RoadCoverageAssemblies++;
        return simplified;
    }

    private static IEnumerable<Polygon> RoadCoveragePolygons(Geometry geometry)
    {
        if (geometry is Polygon polygon) { yield return polygon; yield break; }
        if (geometry is MultiPolygon multi)
        {
            for (var index = 0; index < multi.NumGeometries; index++) yield return (Polygon)multi.GetGeometryN(index);
            yield break;
        }
        throw new RoadCoverageFallbackException("Road coverage requires polygonal inputs.");
    }

    private static Coordinate[] NormalizeRoadCycle(Coordinate[] cycle)
    {
        var minimum = 0;
        for (var index = 1; index < cycle.Length - 1; index++)
        {
            var comparison = RoadCoordinateCompare(cycle[index], cycle[minimum]);
            if (comparison == 0) throw new RoadCoverageFallbackException("Road coverage contains a repeated ring vertex.");
            if (comparison < 0) minimum = index;
        }
        var normalized = new Coordinate[cycle.Length];
        for (var index = 0; index < cycle.Length - 1; index++)
            normalized[index] = cycle[(minimum + index) % (cycle.Length - 1)];
        normalized[^1] = normalized[0];
        return normalized;
    }

    private static int RoadCycleCompare(Coordinate[] left, Coordinate[] right)
    {
        var shared = Math.Min(left.Length, right.Length);
        for (var index = 0; index < shared; index++)
        {
            var comparison = RoadCoordinateCompare(left[index], right[index]);
            if (comparison != 0) return comparison;
        }
        return left.Length.CompareTo(right.Length);
    }

    private static double RoadOrientation(Coordinate a, Coordinate b, Coordinate c) =>
        (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    private static int RoadCoordinateCompare(Coordinate left, Coordinate right)
    {
        var x = left.X.CompareTo(right.X);
        return x != 0 ? x : left.Y.CompareTo(right.Y);
    }

    private Geometry AssembleRoadCoverageCycles(List<Coordinate[]> cycles, GeometryFactory factory, CancellationToken token)
    {
        var rings = cycles.Select(coordinates =>
        {
            var signedArea = RoadSignedArea(coordinates);
            return (Coordinates: coordinates, SignedArea: signedArea, Area: Math.Abs(signedArea));
        }).ToArray();
        var polygons = rings.Select(ring => factory.CreatePolygon(factory.CreateLinearRing(ring.Coordinates))).ToArray();
        for (var index = 0; index < polygons.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            if (polygons[index].NumPoints > Policy.MaximumOperationCoordinates)
                throw new RoadCoverageFallbackException("A stitched coverage ring exceeds the operation budget.");
            Statistics.PeakValidationCoordinates = Math.Max(Statistics.PeakValidationCoordinates, polygons[index].NumPoints);
            if (!polygons[index].IsValid)
                throw new RoadCoverageFallbackException("A stitched coverage ring is invalid.");
        }
        var ringIndex = new STRtree<int>();
        for (var index = 0; index < polygons.Length; index++) ringIndex.Insert(polygons[index].EnvelopeInternal, index);
        ringIndex.Build();
        TrackRoadCoverageIndex(rings.Length);
        var parents = new int[rings.Length]; Array.Fill(parents, -1);
        for (var index = 0; index < rings.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var interior = RoadCoverageInteriorPoint(polygons[index], token);
            var candidates = ringIndex.Query(interior.EnvelopeInternal)
                .Where(other => other != index && rings[other].Area > rings[index].Area)
                .OrderBy(other => rings[other].Area).ThenBy(other => other);
            foreach (var other in candidates)
            {
                AccountRoadCoverageComparison();
                if (RoadCoverageCovers(polygons[other], interior, token)) { parents[index] = other; break; }
            }
        }
        var depths = new int[rings.Length]; Array.Fill(depths, -1);
        for (var index = 0; index < rings.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var chain = new List<int>(); var current = index;
            while (depths[current] < 0 && parents[current] >= 0)
            {
                if ((chain.Count & 1023) == 0) token.ThrowIfCancellationRequested();
                chain.Add(current); current = parents[current];
            }
            if (depths[current] < 0) depths[current] = 0;
            var depth = depths[current];
            for (var item = chain.Count - 1; item >= 0; item--) depths[chain[item]] = ++depth;
        }
        // NTS validity does not prescribe winding; containment depth determines each ring's role.
        var normalized = rings.Select((ring, index) =>
        {
            token.ThrowIfCancellationRequested();
            var expectedSign = depths[index] % 2 == 0 ? -1 : 1;
            return Math.Sign(ring.SignedArea) == expectedSign ? ring.Coordinates : ring.Coordinates.Reverse().ToArray();
        }).ToArray();
        var shellIds = Enumerable.Range(0, rings.Length).Where(index => depths[index] % 2 == 0).ToArray();
        var shellRows = shellIds.Select((id, row) => (id, row)).ToDictionary(pair => pair.id, pair => pair.row);
        var assigned = new List<NtsRing>[shellIds.Length];
        for (var index = 0; index < assigned.Length; index++) assigned[index] = new();
        for (var index = 0; index < rings.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            if (depths[index] % 2 == 0) continue;
            var parent = parents[index];
            if (parent < 0 || depths[parent] % 2 != 0 || !shellRows.TryGetValue(parent, out var row))
                throw new RoadCoverageFallbackException("A stitched hole has no immediate shell parent.");
            assigned[row].Add(factory.CreateLinearRing(normalized[index]));
        }
        var result = new Polygon[shellIds.Length];
        for (var row = 0; row < result.Length; row++)
        {
            token.ThrowIfCancellationRequested();
            var id = shellIds[row];
            result[row] = factory.CreatePolygon(factory.CreateLinearRing(normalized[id]), assigned[row].ToArray());
        }
        return factory.CreateMultiPolygon(result);
    }

    private Point RoadCoverageInteriorPoint(Polygon polygon, CancellationToken token)
    {
        if (polygon.NumPoints > Policy.MaximumOperationCoordinates)
            throw new RoadCoverageFallbackException("A coverage ring exceeds the operation budget.");
        Statistics.PeakOperationInputCoordinates = Math.Max(Statistics.PeakOperationInputCoordinates, polygon.NumPoints);
        var watch = Stopwatch.StartNew();
        try { return polygon.InteriorPoint; }
        finally { Statistics.TopologyMilliseconds += watch.Elapsed.TotalMilliseconds; }
    }

    private bool RoadCoverageCovers(Polygon polygon, Point point, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var coordinates = (long)polygon.NumPoints + point.NumPoints;
        if (coordinates > Policy.MaximumOperationCoordinates)
            throw new RoadCoverageFallbackException("A coverage containment check exceeds the operation budget.");
        var ring = polygon.Shell.Coordinates;
        var x = point.X; var y = point.Y; var inside = false;
        for (var index = 1; index < ring.Length; index++)
        {
            var a = ring[index - 1]; var b = ring[index];
            if (x >= Math.Min(a.X, b.X) - RoadCoverageNodeEpsilon && x <= Math.Max(a.X, b.X) + RoadCoverageNodeEpsilon &&
                y >= Math.Min(a.Y, b.Y) - RoadCoverageNodeEpsilon && y <= Math.Max(a.Y, b.Y) + RoadCoverageNodeEpsilon &&
                RoadPointDistance(point.Coordinate, a, b) <= RoadCoverageNodeEpsilon)
                return true;
            if ((a.Y > y) == (b.Y > y)) continue;
            var intersectionX = a.X + (y - a.Y) * (b.X - a.X) / (b.Y - a.Y);
            if (intersectionX > x) inside = !inside;
        }
        return inside;
    }

    private Geometry SimplifyRoadCoverage(Geometry assembled, double snapDeviation, long outputLimit, CancellationToken token)
    {
        var rings = new List<RoadRingState>();
        CollectRoadCoverageRings(assembled, rings, token);
        var maximumDeviation = OsmGeometryTolerance.MaximumVertexDeviationMapUnits - snapDeviation;
        if (maximumDeviation <= 0) throw new RoadCoverageFallbackException("Road coverage snapping consumed the vertex tolerance.");
        var clearance = 2 * maximumDeviation;
        var segmentIndex = new STRtree<RoadClearanceSegment>();
        for (var ringIndex = 0; ringIndex < rings.Count; ringIndex++)
        {
            token.ThrowIfCancellationRequested();
            var ring = rings[ringIndex];
            for (var index = 0; index < ring.Count; index++)
            {
                if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
                segmentIndex.Insert(new Envelope(ring.Coordinates[index], ring.Coordinates[ring.Next[index]]),
                    new RoadClearanceSegment(ringIndex, index, ring.Coordinates[index], ring.Coordinates[ring.Next[index]]));
            }
        }
        segmentIndex.Build();
        TrackRoadCoverageIndex(rings.Sum(ring => ring.Count));
        for (var ringIndex = 0; ringIndex < rings.Count; ringIndex++)
        {
            var ring = rings[ringIndex];
            for (var index = 0; index < ring.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var point = ring.Coordinates[index]; var envelope = new Envelope(point); envelope.ExpandBy(clearance);
                foreach (var segment in segmentIndex.Query(envelope))
                {
                    if (segment.Ring == ringIndex && (segment.Index == index || segment.Index == (index + ring.Count - 1) % ring.Count)) continue;
                    AccountRoadCoverageComparison();
                    if (RoadPointDistance(point, segment.A, segment.B) <= clearance) { ring.Locked[index] = true; break; }
                }
            }
        }
        var totalPoints = rings.Sum(ring => (long)ring.Count + 1);
        var areaBudget = Math.Abs(assembled.Area) * OsmGeometryTolerance.MaximumRelativeAreaResidual * RoadCoverageAreaBudgetFraction;
        var batches = new List<List<RoadRingState>>();
        var batch = new List<RoadRingState>(); long batchPoints = 0;
        foreach (var ring in rings)
        {
            if (ring.Count + 1 > Policy.MaximumOperationCoordinates)
                throw new RoadCoverageFallbackException("A road approximation ring exceeds the operation budget.");
            if (batch.Count > 0 && batchPoints + ring.Count + 1 > Policy.MaximumOperationCoordinates)
            {
                batches.Add(batch); batch = new(); batchPoints = 0;
            }
            batch.Add(ring); batchPoints += ring.Count + 1;
        }
        if (batch.Count > 0) batches.Add(batch);
        var usedArea = 0.0;
        foreach (var ringsInBatch in batches)
        {
            token.ThrowIfCancellationRequested();
            var pointsInBatch = ringsInBatch.Sum(ring => (long)ring.Count + 1);
            var batchBudget = areaBudget * pointsInBatch / totalPoints;
            var batchUsed = 0.0;
            var queue = new PriorityQueue<RoadCoverageCandidate, (double Area, long Sequence)>();
            var peakQueue = 0;
            long sequence = 0;
            void Push(RoadRingState ring, int index)
            {
                if (!ring.Alive[index] || ring.Locked[index] || ring.AliveCount <= 3) return;
                var area = RoadTriangleArea(ring.Coordinates[ring.Previous[index]], ring.Coordinates[index], ring.Coordinates[ring.Next[index]]);
                queue.Enqueue(new RoadCoverageCandidate(ring, index, ring.Version[index]), (area, sequence++));
                peakQueue = Math.Max(peakQueue, queue.Count);
            }
            foreach (var ring in ringsInBatch) for (var index = 0; index < ring.Count; index++) Push(ring, index);
            long queueIterations = 0;
            while (queue.TryDequeue(out var candidate, out _))
            {
                if ((++queueIterations & 1023) == 0) token.ThrowIfCancellationRequested();
                if ((queueIterations & 65535) == 0) _progress?.Invoke("OSM geometry: road approximation");
                var ring = candidate.Ring; var index = candidate.Index;
                if (!ring.Alive[index] || ring.Locked[index] || ring.Version[index] != candidate.Version || ring.AliveCount <= 3) continue;
                var previous = ring.Previous[index]; var next = ring.Next[index];
                var area = RoadTriangleArea(ring.Coordinates[previous], ring.Coordinates[index], ring.Coordinates[next]);
                if (batchUsed + area > batchBudget) break;
                if (RoadPointDistance(ring.Coordinates[index], ring.Coordinates[previous], ring.Coordinates[next]) > maximumDeviation) continue;
                ring.Alive[index] = false; ring.AliveCount--;
                ring.Next[previous] = next; ring.Previous[next] = previous;
                ring.Version[previous]++; ring.Version[next]++;
                batchUsed += area; usedArea += area;
                Push(ring, previous); Push(ring, next);
            }
            TrackRoadCoverageIndex(peakQueue);
        }

        var deviation = rings.Max(ring => MeasureRoadRingDeviation(ring, token));
        if (deviation > maximumDeviation)
            throw new RoadCoverageFallbackException($"Road approximation exceeded its vertex tolerance ({deviation:R} > {maximumDeviation:R}).");
        var simplified = RebuildRoadCoverage(assembled, rings, token);
        if (simplified.NumPoints > outputLimit)
            throw new ServiceLimitException($"Road tile assembly exceeds its aggregate output coordinate budget ({simplified.NumPoints} > {outputLimit} points). No partial or partitioned geometry was returned. Select a smaller area.");
        Statistics.PeakValidationCoordinates = Math.Max(Statistics.PeakValidationCoordinates, simplified.NumPoints);
        if (!simplified.IsValid || RoadTopology(simplified) != RoadTopology(assembled))
            throw new RoadCoverageFallbackException("Road approximation changed validity or multipart topology.");
        if (Math.Abs(simplified.Area - assembled.Area) > areaBudget || usedArea > areaBudget)
            throw new RoadCoverageFallbackException("Road approximation exceeded its area budget.");
        Statistics.RoadApproximationRemovedCoordinates += assembled.NumPoints - simplified.NumPoints;
        Statistics.RoadApproximationAreaUsed += usedArea;
        Statistics.RoadApproximationMaxVertexDeviation = Math.Max(Statistics.RoadApproximationMaxVertexDeviation, deviation + snapDeviation);
        return simplified;
    }

    private void CollectRoadCoverageRings(Geometry geometry, List<RoadRingState> rings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (geometry is Polygon polygon)
        {
            rings.Add(new RoadRingState(polygon.Shell));
            foreach (var ring in polygon.Holes) rings.Add(new RoadRingState(ring));
            return;
        }
        if (geometry is MultiPolygon multi)
        {
            for (var index = 0; index < multi.NumGeometries; index++) CollectRoadCoverageRings(multi.GetGeometryN(index), rings, token);
            return;
        }
        throw new RoadCoverageFallbackException("Road approximation requires polygonal geometry.");
    }

    private static Geometry RebuildRoadCoverage(Geometry geometry, List<RoadRingState> rings, CancellationToken token)
    {
        var iterator = 0;
        Geometry Visit(Geometry current)
        {
            token.ThrowIfCancellationRequested();
            if (current is Polygon polygon)
            {
                var shell = rings[iterator++].ToRing(polygon.Factory, token);
                var holes = new NtsRing[polygon.NumInteriorRings];
                for (var index = 0; index < holes.Length; index++) holes[index] = rings[iterator++].ToRing(polygon.Factory, token);
                return polygon.Factory.CreatePolygon(shell, holes);
            }
            if (current is MultiPolygon multi)
            {
                var polygons = new Polygon[multi.NumGeometries];
                for (var index = 0; index < polygons.Length; index++) polygons[index] = (Polygon)Visit(multi.GetGeometryN(index));
                return multi.Factory.CreateMultiPolygon(polygons);
            }
            throw new RoadCoverageFallbackException("Road approximation requires polygonal geometry.");
        }
        return Visit(geometry);
    }

    private static double MeasureRoadRingDeviation(RoadRingState ring, CancellationToken token)
    {
        var start = Array.IndexOf(ring.Alive, true);
        if (start < 0) throw new RoadCoverageFallbackException("Road approximation removed a complete ring.");
        var current = start; var maximum = 0.0; var steps = 0;
        do
        {
            var next = ring.Next[current]; var end = ring.OriginalIndex[next]; var index = ring.OriginalIndex[current];
            while (index != end)
            {
                if ((++steps & 1023) == 0) token.ThrowIfCancellationRequested();
                maximum = Math.Max(maximum, RoadPointDistance(ring.Coordinates[index], ring.Coordinates[current], ring.Coordinates[next]));
                index = (index + 1) % ring.Count;
            }
            current = next;
        } while (current != start);
        return maximum;
    }

    private static (int Parts, int Holes) RoadTopology(Geometry geometry)
    {
        var parts = 0; var holes = 0;
        foreach (var polygon in Polygons(geometry)) { parts++; holes += polygon.NumInteriorRings; }
        return (parts, holes);
    }

    private static double RoadSignedArea(Coordinate[] coordinates)
    {
        double area = 0;
        for (var index = 1; index < coordinates.Length; index++)
            area += coordinates[index - 1].X * coordinates[index].Y - coordinates[index].X * coordinates[index - 1].Y;
        return area * 0.5;
    }

    private static double RoadTriangleArea(Coordinate a, Coordinate b, Coordinate c) =>
        Math.Abs((b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X)) * 0.5;

    private static double RoadPointDistance(Coordinate point, Coordinate a, Coordinate b)
    {
        var dx = b.X - a.X; var dy = b.Y - a.Y; var lengthSquared = dx * dx + dy * dy;
        if (lengthSquared == 0) return point.Distance(a);
        var t = Math.Max(0, Math.Min(1, ((point.X - a.X) * dx + (point.Y - a.Y) * dy) / lengthSquared));
        return point.Distance(new Coordinate(a.X + t * dx, a.Y + t * dy));
    }
}
