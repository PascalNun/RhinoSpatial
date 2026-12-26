using System.Diagnostics;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.Geometries.Prepared;
using NtsRing = NetTopologySuite.Geometries.LinearRing;
using NetTopologySuite.Operation.Buffer;
using NetTopologySuite.Operation.Union;

namespace RhinoSpatial.Core;

/// <summary>Limits individual topology calls as well as a complete OSM conversion.</summary>
public sealed record OsmGeometryPolicy
{
    public int MaximumGeometries { get; init; } = 50000;
    public int MaximumInputCoordinates { get; init; } = 2000000;
    public int MaximumComponentCoordinates { get; init; } = 65536;
    public int MaximumOperationCoordinates { get; init; } = 131072;
    public int MaximumOutputCoordinates { get; init; } = 262144;
    public int UnionChunkCoordinates { get; init; } = 4096;
    public int MaximumEnvelopeComparisons { get; init; } = 2000000;

    internal void Validate()
    {
        if (MaximumGeometries <= 0 || MaximumInputCoordinates <= 0 || MaximumComponentCoordinates <= 0 ||
            MaximumOperationCoordinates <= 0 || MaximumOutputCoordinates <= 0 || UnionChunkCoordinates <= 0 ||
            MaximumEnvelopeComparisons <= 0 || MaximumComponentCoordinates > MaximumOperationCoordinates ||
            UnionChunkCoordinates > MaximumOperationCoordinates)
            throw new ArgumentOutOfRangeException(nameof(OsmGeometryPolicy), "OSM geometry budgets must be positive, with component/chunk sizes no larger than the operation budget.");
    }
}

public sealed class OsmGeometryStatistics
{
    public int Groups { get; internal set; }
    public long InputCoordinates { get; internal set; }
    public int RoadBlocks { get; internal set; }
    public int ReusedLayers { get; internal set; }
    public long EnvelopeComparisons { get; internal set; }
    public int UnionOperations { get; internal set; }
    public int BufferOperations { get; internal set; }
    public int DifferenceOperations { get; internal set; }
    public int IntersectionOperations { get; internal set; }
    public long PeakOperationInputCoordinates { get; internal set; }
    public int PeakOperationOutputCoordinates { get; internal set; }
    public double PartitionMilliseconds { get; internal set; }
    public double TopologyMilliseconds { get; internal set; }
}

/// <summary>
/// Per-conversion topology processor. It keeps spatially independent groups separate,
/// checks complexity before/after each NTS operation and checks cancellation between calls.
/// A topology-library call already in progress cannot be interrupted.
/// </summary>
public sealed class OsmGeometryProcessor
{
    public OsmGeometryPolicy Policy { get; }
    public OsmGeometryStatistics Statistics { get; } = new();
    private readonly Action<string>? _progress;

    public OsmGeometryProcessor(OsmGeometryPolicy? policy = null, Action<string>? progress = null)
    {
        Policy = policy ?? new(); Policy.Validate(); _progress = progress;
    }

    public void AccountReusedLayer(long coordinates)
    {
        if (coordinates < 0) throw new ArgumentOutOfRangeException(nameof(coordinates));
        CheckTotalCoordinates(Statistics.InputCoordinates + coordinates);
        Statistics.InputCoordinates += coordinates;
        Statistics.ReusedLayers++;
    }

    /// <summary>Can also be called while accumulating buffered source geometry.</summary>
    public void CheckTotalCoordinates(long count)
    {
        if (count < 0 || count > Policy.MaximumInputCoordinates)
            throw new ServiceLimitException("OSM geometry exceeds its total coordinate budget. Select a smaller area or fewer categories.");
    }

    /// <summary>
    /// Groups intersecting expanded envelopes. Expand each input by the full possible
    /// outward influence of subsequent operations; false-positive grouping is conservative.
    /// Groups and their members retain input order.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<Geometry>> Partition(IReadOnlyList<Geometry> geometries, double influenceDistance = 0, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!double.IsFinite(influenceDistance) || influenceDistance < 0) throw new ArgumentOutOfRangeException(nameof(influenceDistance));
        if (geometries.Count > Policy.MaximumGeometries) throw new ServiceLimitException("OSM geometry exceeds its shape budget. Select a smaller area.");
        var timer = Stopwatch.StartNew();
        var envelopes = new Envelope[geometries.Count]; var parents = new int[geometries.Count];
        var index = new STRtree<int>(); long count = 0;
        for (var i = 0; i < geometries.Count; i++)
        {
            token.ThrowIfCancellationRequested(); var geometry = geometries[i];
            ValidateInput(geometry, token); count += geometry.NumPoints; CheckTotalCoordinates(Statistics.InputCoordinates + count);
            var envelope = new Envelope(geometry.EnvelopeInternal); envelope.ExpandBy(influenceDistance);
            if (!envelope.IsNull && (!double.IsFinite(envelope.MinX) || !double.IsFinite(envelope.MinY) || !double.IsFinite(envelope.MaxX) || !double.IsFinite(envelope.MaxY)))
                throw new InvalidDataException("OSM geometry influence produced non-finite bounds.");
            envelopes[i] = envelope; parents[i] = i;
            if (!envelope.IsNull) index.Insert(envelope, i);
        }
        index.Build();
        int Find(int value)
        {
            while (parents[value] != value) { parents[value] = parents[parents[value]]; value = parents[value]; }
            return value;
        }
        for (var i = 0; i < geometries.Count; i++)
        {
            token.ThrowIfCancellationRequested(); if (envelopes[i].IsNull) continue;
            foreach (var other in index.Query(envelopes[i]))
            {
                token.ThrowIfCancellationRequested(); if (other <= i) continue;
                if (++Statistics.EnvelopeComparisons > Policy.MaximumEnvelopeComparisons)
                    throw new ServiceLimitException("OSM geometry grouping exceeds its intersection budget. Select a smaller area.");
                var left = Find(i); var right = Find(other);
                if (left != right) parents[Math.Max(left, right)] = Math.Min(left, right);
            }
        }
        var groups = new SortedDictionary<int, List<Geometry>>();
        for (var i = 0; i < geometries.Count; i++)
        {
            token.ThrowIfCancellationRequested(); var root = Find(i);
            if (!groups.TryGetValue(root, out var group)) groups[root] = group = new();
            group.Add(geometries[i]);
        }
        Statistics.InputCoordinates += count;
        Statistics.Groups += groups.Count; Statistics.PartitionMilliseconds += timer.Elapsed.TotalMilliseconds;
        _progress?.Invoke($"OSM geometry: {groups.Count} spatial group(s)"); token.ThrowIfCancellationRequested();
        return groups.Values.Select(g => (IReadOnlyList<Geometry>)g).ToList();
    }

    /// <summary>Balanced chunked union for one bounded component. No input geometry is modified.</summary>
    public Geometry Union(IReadOnlyList<Geometry> geometries, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (geometries.Count > Policy.MaximumGeometries) throw new ServiceLimitException("OSM union exceeds its shape budget. Select a smaller area.");
        long coordinates = 0;
        foreach (var geometry in geometries)
        {
            token.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(geometry);
            coordinates += geometry.NumPoints;
            if (coordinates > Policy.MaximumComponentCoordinates)
                throw new ServiceLimitException("A connected OSM geometry group exceeds its coordinate budget. Select a smaller area.");
        }
        if (geometries.Count == 0) return new GeometryFactory().CreateGeometryCollection();
        var level = new List<Geometry>(); var chunk = new List<Geometry>(); long chunkCount = 0;
        void Flush()
        {
            if (chunk.Count == 0) return;
            var input = chunk.ToArray(); level.Add(Call("union", input, () => UnaryUnionOp.Union(input), token));
            chunk.Clear(); chunkCount = 0;
        }
        foreach (var geometry in geometries)
        {
            token.ThrowIfCancellationRequested();
            if (chunk.Count > 0 && chunkCount + geometry.NumPoints > Policy.UnionChunkCoordinates) Flush();
            chunk.Add(geometry); chunkCount += geometry.NumPoints;
        }
        Flush();
        return MergeBatches(level, token);
    }

    private Geometry MergeBatches(List<Geometry> level, CancellationToken token)
    {
        while (level.Count > 1)
        {
            var next = new List<Geometry>((level.Count + 1) / 2);
            for (var i = 0; i < level.Count; i += 2)
            {
                token.ThrowIfCancellationRequested();
                if (i + 1 == level.Count) next.Add(level[i]);
                else
                {
                    var left = level[i]; var right = level[i + 1];
                    next.Add(Call("union", new[] { left, right }, () => left.Union(right), token, validated: true));
                }
            }
            level = next;
        }
        return level[0];
    }

    /// <summary>Merge complete road shapes before smoothing, without introducing tile edges.</summary>
    public Geometry BuildRoadPlan(IReadOnlyList<Geometry> group, double cleanup, double smoothing, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!double.IsFinite(cleanup) || cleanup < 0 || !double.IsFinite(smoothing) || smoothing < 0)
            throw new ArgumentOutOfRangeException(nameof(cleanup), "Road distances must be finite and non-negative.");
        if (group.Count > Policy.MaximumGeometries)
            throw new ServiceLimitException("OSM roads exceed the shape budget. Select a smaller area.");

        // Reduce large inputs in bounded batches. Only their merged boundaries
        // enter the final union, which still has the normal operation limits.
        long total = 0, count = 0;
        var batch = new List<Geometry>();
        var parts = new List<Geometry>();
        foreach (var shape in group)
        {
            token.ThrowIfCancellationRequested();
            total += shape.NumPoints;
            CheckTotalCoordinates(total);
            if (count + shape.NumPoints > Policy.MaximumComponentCoordinates && batch.Count > 0)
            {
                parts.Add(Union(batch, token));
                count = 0;
                batch.Clear();
            }
            batch.Add(shape);
            count += shape.NumPoints;
        }
        parts.Add(Union(batch, token));
        var merged = MergeBatches(parts, token);
        if (cleanup == 0 && smoothing == 0) return merged;

        if (merged is Polygon { NumInteriorRings: >= 64 } polygon &&
            TryShapeBlocks(polygon, cleanup, smoothing, token) is { } shaped)
        {
            Statistics.RoadBlocks += polygon.NumInteriorRings;
            return shaped;
        }
        return ShapeRoad(merged, cleanup, smoothing, token);
    }

    private static readonly BufferParameters CleanupParameters = new() { QuadrantSegments = 16, MitreLimit = 2 };
    private static readonly BufferParameters SmoothingParameters = new() { QuadrantSegments = 36, MitreLimit = 2 };

    private Geometry ShapeRoad(Geometry region, double cleanup, double smoothing, CancellationToken token)
    {
        Geometry Pair(Geometry source, double distance, BufferParameters parameters)
        {
            if (distance == 0 || source.IsEmpty) return source;
            var first = Offset(source, distance, parameters, token);
            if (first.IsEmpty) return source;
            var second = Offset(first, -distance, parameters, token);
            return second.IsEmpty ? source : second;
        }
        var cleaned = Pair(region, cleanup, CleanupParameters);
        return Pair(cleaned, -smoothing, SmoothingParameters);
    }

    // An offset of a polygon shrinks its holes when the outside expands.
    // The rings can be processed independently only while they stay disjoint
    // and nested at every step. Otherwise use the continuous operation.
    private Polygon? TryShapeBlocks(Polygon roads, double cleanup, double smoothing, CancellationToken token)
    {
        var shell = roads.Factory.CreatePolygon(roads.Shell);
        if (roads.NumInteriorRings > Policy.MaximumGeometries) return null;
        var blocks = roads.Holes.Select(r => roads.Factory.CreatePolygon(r)).ToArray();
        foreach (var (distance, parameters) in new[] { (cleanup, CleanupParameters), (-cleanup, CleanupParameters),
                     (-smoothing, SmoothingParameters), (smoothing, SmoothingParameters) })
        {
            if (distance == 0) continue;
            if (Offset(shell, distance, parameters, token) is not Polygon { IsEmpty: false, NumInteriorRings: 0 } outer)
                return null;
            shell = outer;
            var boundary = PreparedGeometryFactory.Prepare(shell);
            var index = new STRtree<int>();
            long points = shell.NumPoints;
            for (int i = 0; i < blocks.Length; i++)
            {
                if (Offset(blocks[i], -distance, parameters, token) is not Polygon { IsEmpty: false, NumInteriorRings: 0 } block)
                    return null;
                points += block.NumPoints;
                CheckTotalCoordinates(points);
                if (!boundary.ContainsProperly(block)) return null;
                blocks[i] = block;
                index.Insert(block.EnvelopeInternal, i);
            }
            index.Build();
            for (int i = 0; i < blocks.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                foreach (var j in index.Query(blocks[i].EnvelopeInternal))
                {
                    if (j <= i) continue;
                    token.ThrowIfCancellationRequested();
                    if (++Statistics.EnvelopeComparisons > Policy.MaximumEnvelopeComparisons)
                        throw new ServiceLimitException("OSM road blocks exceed the intersection budget. Select a smaller area.");
                    if (blocks[i].Intersects(blocks[j])) return null;
                }
            }
        }
        token.ThrowIfCancellationRequested();
        var holes = new NtsRing[blocks.Length];
        for (int i = 0; i < blocks.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            holes[i] = (NtsRing)blocks[i].Shell.Reverse();
        }
        return roads.Factory.CreatePolygon(shell.Shell, holes);
    }

    // Only the validated union and subsequent checked offset results reach here.
    private Geometry Offset(Geometry input, double distance, BufferParameters parameters, CancellationToken token) =>
        Call("buffer", new[] { input }, () => BufferOp.Buffer(input, distance, parameters), token, validated: true, category: "road");

    public Geometry Buffer(Geometry geometry, double distance, BufferParameters parameters, CancellationToken token = default,
        string? category = null)
    {
        if (!double.IsFinite(distance)) throw new ArgumentOutOfRangeException(nameof(distance));
        ArgumentNullException.ThrowIfNull(parameters);
        return Call("buffer", new[] { geometry }, () => BufferOp.Buffer(geometry, distance, parameters), token, category: category);
    }

    public Geometry Difference(Geometry left, Geometry right, CancellationToken token = default) =>
        Call("difference", new[] { left, right }, () => left.Difference(right), token);

    public Geometry Intersection(Geometry left, Geometry right, CancellationToken token = default) =>
        Call("intersection", new[] { left, right }, () => left.Intersection(right), token);

    private Geometry Call(string operation, IReadOnlyList<Geometry> input, Func<Geometry> run, CancellationToken token,
        bool validated = false, string? category = null)
    {
        token.ThrowIfCancellationRequested(); long coordinates = 0;
        var label = category is null ? $"OSM {operation}" : $"OSM {category} {operation}";
        foreach (var geometry in input)
        {
            if (!validated) ValidateInput(geometry, token, label: label);
            coordinates += geometry.NumPoints;
            if (coordinates > Policy.MaximumOperationCoordinates)
                throw new ServiceLimitException($"{label} exceeds its per-operation coordinate budget ({coordinates} > {Policy.MaximumOperationCoordinates} points). " +
                    (category == "road" ? "Reduce the connected road group or select a smaller area." : "Select a smaller area."));
        }
        _progress?.Invoke($"OSM geometry: {operation}"); token.ThrowIfCancellationRequested();
        Statistics.PeakOperationInputCoordinates = Math.Max(Statistics.PeakOperationInputCoordinates, coordinates);
        if (operation == "union") Statistics.UnionOperations++;
        else if (operation == "buffer") Statistics.BufferOperations++;
        else if (operation == "intersection") Statistics.IntersectionOperations++;
        else Statistics.DifferenceOperations++;
        Geometry result; var timer = Stopwatch.StartNew();
        try { result = run(); }
        catch (Exception ex) when (ex is TopologyException or ArgumentException)
        { throw new InvalidDataException($"OSM {operation} could not preserve valid geometry: {ex.Message}", ex); }
        finally { Statistics.TopologyMilliseconds += timer.Elapsed.TotalMilliseconds; }
        token.ThrowIfCancellationRequested();
        if (result is null || result.NumPoints > Policy.MaximumOutputCoordinates)
            throw new ServiceLimitException($"{label} exceeded its output coordinate budget ({result?.NumPoints ?? 0} > {Policy.MaximumOutputCoordinates} points). No truncated geometry was returned.");
        ValidateInput(result, token, Policy.MaximumOutputCoordinates, label);
        token.ThrowIfCancellationRequested();
        Statistics.PeakOperationOutputCoordinates = Math.Max(Statistics.PeakOperationOutputCoordinates, result.NumPoints);
        return result;
    }

    private void ValidateInput(Geometry geometry, CancellationToken token, int? maximum = null, string? label = null)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        var limit = maximum ?? Policy.MaximumOperationCoordinates;
        if (geometry.NumPoints < 0 || geometry.NumPoints > limit)
            throw new ServiceLimitException($"{label ?? "An OSM geometry"} exceeds the per-operation coordinate budget ({geometry.NumPoints} > {limit} points). " +
                (label == "OSM road buffer" ? "Reduce the connected road group or select a smaller area." : "Select a smaller area."));
        var filter = new FiniteCoordinates(token); geometry.Apply(filter);
        token.ThrowIfCancellationRequested();
        if (!geometry.IsValid) throw new InvalidDataException("OSM topology operations require valid input geometry.");
        token.ThrowIfCancellationRequested();
    }

    private sealed class FiniteCoordinates : ICoordinateSequenceFilter
    {
        private readonly CancellationToken _token;
        public FiniteCoordinates(CancellationToken token) { _token = token; }
        public bool Done => false;
        public bool GeometryChanged => false;
        public void Filter(CoordinateSequence sequence, int i)
        {
            if ((i & 1023) == 0) _token.ThrowIfCancellationRequested();
            if (!double.IsFinite(sequence.GetX(i)) || !double.IsFinite(sequence.GetY(i)))
                throw new InvalidDataException("OSM geometry contains non-finite coordinates.");
        }
    }
}
