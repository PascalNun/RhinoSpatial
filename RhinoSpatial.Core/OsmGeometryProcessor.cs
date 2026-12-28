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
    public int RoadTiledGroups { get; internal set; }
    public int UnionRetries { get; internal set; }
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
    public double RoadUnionMilliseconds { get; internal set; }
    public double RoadClipMilliseconds { get; internal set; }
    public double RoadCleanupMilliseconds { get; internal set; }
    public double RoadSmoothingMilliseconds { get; internal set; }
    public double RoadAssemblyMilliseconds { get; internal set; }
    public int RoadEarlySubdivisionGroups { get; internal set; }
    public int RoadCoverageAssemblies { get; internal set; }
    public int RoadCoverageFallbacks { get; internal set; }
    public long RoadApproximationRemovedCoordinates { get; internal set; }
    public double RoadApproximationAreaUsed { get; internal set; }
    public double RoadApproximationMaxVertexDeviation { get; internal set; }
    public double RoadCoverageSnapMaxVertexDeviation { get; internal set; }
    public double RoadCoverageBoundaryMilliseconds { get; internal set; }
    public double RoadCoverageNestingMilliseconds { get; internal set; }
    public double RoadApproximationMilliseconds { get; internal set; }
    public long RoadCleanupInputCoordinates { get; internal set; }
    public long RoadSmoothingInputCoordinates { get; internal set; }
    public long RoadSmoothingOutputCoordinates { get; internal set; }
    public long PeakValidationCoordinates { get; internal set; }
    public long PeakManagedIndexEntries { get; internal set; }
}

/// <summary>
/// Per-conversion topology processor. It keeps spatially independent groups separate,
/// checks complexity before/after each NTS operation and checks cancellation between calls.
/// A topology-library call already in progress cannot be interrupted.
/// </summary>
public sealed partial class OsmGeometryProcessor
{
    public OsmGeometryPolicy Policy { get; }
    public OsmGeometryStatistics Statistics { get; } = new();
    private readonly Action<string>? _progress;
    private enum RoadShapeStage { Cleanup, Smoothing }
    private sealed class RoadSubdivisionRequired : Exception { }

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

    public void AccountRecovery(int roadBlocks, int roadTiledGroups, int unionRetries)
    {
        if (roadBlocks < 0) throw new ArgumentOutOfRangeException(nameof(roadBlocks));
        if (roadTiledGroups < 0) throw new ArgumentOutOfRangeException(nameof(roadTiledGroups));
        if (unionRetries < 0) throw new ArgumentOutOfRangeException(nameof(unionRetries));
        Statistics.RoadBlocks += roadBlocks;
        Statistics.RoadTiledGroups += roadTiledGroups;
        Statistics.UnionRetries += unionRetries;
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
                    next.Add(UnionPair(left, right, token));
                }
            }
            level = next;
        }
        return level[0];
    }

    private Geometry UnionPair(Geometry left, Geometry right, CancellationToken token)
    {
        var input = new[] { left, right };
        try
        {
            return Call("union", input, () => left.Union(right), token, validated: true);
        }
        catch (InvalidDataException ex) when (ex.InnerException is TopologyException)
        {
            // The legacy binary overlay can reject nearly coincident nodes.
            // Unary union nodes the pair together without changing the budget checks.
            Statistics.UnionRetries++;
            return Call("union", input, () => UnaryUnionOp.Union(input), token, validated: true);
        }
    }

    /// <summary>Build one bounded planar road plan without publishing partial geometry.</summary>
    public Geometry BuildRoadPlan(IReadOnlyList<Geometry> group, double cleanup, double smoothing, CancellationToken token = default)
    {
        var result = BuildRoadPlanCore(group, cleanup, smoothing, token);
        return ValidateRoadPlanResult(result, token);
    }

    private Geometry BuildRoadPlanCore(IReadOnlyList<Geometry> group, double cleanup, double smoothing, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!double.IsFinite(cleanup) || cleanup < 0 || !double.IsFinite(smoothing) || smoothing < 0)
            throw new ArgumentOutOfRangeException(nameof(cleanup), "Road distances must be finite and non-negative.");
        if (group.Count > Policy.MaximumGeometries)
            throw new ServiceLimitException("OSM roads exceed the shape budget. Select a smaller area.");

        // Detect an over-budget connected group before doing its first union.
        // The ordinary path below remains unchanged for smaller studies.
        long groupCoordinates = 0;
        foreach (var shape in group)
        {
            token.ThrowIfCancellationRequested();
            groupCoordinates += shape.NumPoints;
        }
        if (RoadTilingAllowed && (cleanup > 0 || smoothing > 0) && groupCoordinates > Policy.MaximumOperationCoordinates)
            return ShapeRoadGroupTiled(group, cleanup, smoothing, token);

        Geometry merged;
        try
        {
            merged = MergeRoadGroupCore(group, token);
        }
        catch (ServiceLimitException ex) when (RoadTilingAllowed && (cleanup > 0 || smoothing > 0) && IsOperationLimit(ex))
        {
            // The old recovery started only after a complete merged region existed.
            // Retry from the original buffered polygons when the merge itself was bounded out.
            return ShapeRoadGroupTiled(group, cleanup, smoothing, token);
        }
        if (cleanup == 0 && smoothing == 0) return merged;

        if (ShouldTileRoad(merged, token))
            return ShapeRoadTiled(merged, cleanup, smoothing, token);
        try
        {
            if (merged is Polygon { NumInteriorRings: >= 64 } polygon &&
                TryShapeBlocks(polygon, cleanup, smoothing, token) is { } shaped)
            {
                Statistics.RoadBlocks += polygon.NumInteriorRings;
                return shaped;
            }
            return ShapeRoad(merged, cleanup, smoothing, token);
        }
        catch (ServiceLimitException ex) when (CanTileRoad(merged, ex))
        {
            return ShapeRoadTiled(merged, cleanup, smoothing, token);
        }
    }

    private Geometry ValidateRoadPlanResult(Geometry result, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var outputLimit = RoadTileAssemblyOutputLimit;
        if (result.NumPoints > outputLimit)
            throw new ServiceLimitException($"OSM road plan exceeds its aggregate output coordinate budget ({result.NumPoints} > {outputLimit} points). No partial or partitioned geometry was returned. Select a smaller area.");
        if (result.IsEmpty) return result;
        if (result.GetType() == typeof(GeometryCollection))
            throw new InvalidDataException("OSM road plan did not resolve to one valid planar geometry. No unmerged collection was returned.");
        var parts = 0;
        foreach (var polygon in Polygons(result))
        {
            token.ThrowIfCancellationRequested();
            if (++parts > Policy.MaximumGeometries)
                throw new ServiceLimitException($"OSM road plan exceeds its shape budget ({parts} > {Policy.MaximumGeometries} parts). Select a smaller area.");
        }
        if (parts == 0) throw new InvalidDataException("OSM road plan contains no planar road geometry.");
        ValidateInput(result, token, (int)Math.Min(int.MaxValue, outputLimit), "OSM road plan");
        token.ThrowIfCancellationRequested();
        return result;
    }

    /// <summary>Merge and validate one road group with the same bounded batches used by BuildRoadPlan.</summary>
    public Geometry MergeRoadGroup(IReadOnlyList<Geometry> group, CancellationToken token = default)
    {
        var result = MergeRoadGroupCore(group, token);
        return ValidateRoadPlanResult(result, token);
    }

    private Geometry MergeRoadGroupCore(IReadOnlyList<Geometry> group, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (group.Count > Policy.MaximumGeometries)
            throw new ServiceLimitException("OSM roads exceed the shape budget. Select a smaller area.");
        long groupCoordinates = 0;
        foreach (var shape in group)
        {
            token.ThrowIfCancellationRequested();
            groupCoordinates += shape.NumPoints;
        }
        var processingGroup = RoadTilingAllowed && groupCoordinates > Policy.MaximumOperationCoordinates
            ? SpatialRoadOrder(group)
            : group;

        // Reduce large inputs in bounded batches. Only their merged boundaries
        // enter the final union under the applicable operation or assembly limits.
        long total = 0, count = 0;
        var batch = new List<Geometry>();
        var parts = new List<Geometry>();
        foreach (var shape in processingGroup)
        {
            token.ThrowIfCancellationRequested();
            total += shape.NumPoints;
            CheckTotalCoordinates(total);
            if (count + shape.NumPoints > Policy.MaximumComponentCoordinates && batch.Count > 0)
            {
                parts.Add(UnionRoad(batch, token));
                count = 0;
                batch.Clear();
            }
            batch.Add(shape);
            count += shape.NumPoints;
        }
        parts.Add(UnionRoad(batch, token));
        if (RoadTilingAllowed && groupCoordinates > Policy.MaximumOperationCoordinates)
        {
            var timer = Stopwatch.StartNew();
            try { return AssembleDefaultRoadBatches(parts, token); }
            finally { Statistics.RoadUnionMilliseconds += timer.Elapsed.TotalMilliseconds; }
        }
        return MergeRoadBatches(parts, token);
    }

    private static IReadOnlyList<Geometry> SpatialRoadOrder(IReadOnlyList<Geometry> group) =>
        group.OrderBy(shape => (shape.EnvelopeInternal.MinX + shape.EnvelopeInternal.MaxX) / 2)
            .ThenBy(shape => (shape.EnvelopeInternal.MinY + shape.EnvelopeInternal.MaxY) / 2)
            .ToArray();

    private Geometry ShapeRoadGroupTiled(IReadOnlyList<Geometry> group, double cleanup, double smoothing, CancellationToken token)
    {
        if (group.Count == 0) return new GeometryFactory().CreateGeometryCollection();
        long total = 0;
        foreach (var shape in group)
        {
            token.ThrowIfCancellationRequested();
            ValidateInput(shape, token, label: "OSM road union");
            total += shape.NumPoints;
            CheckTotalCoordinates(total);
        }
        Statistics.RoadEarlySubdivisionGroups++;
        return ShapeRoadTiled(group[0], cleanup, smoothing, token, group);
    }

    private Geometry UnionRoad(IReadOnlyList<Geometry> geometries, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        try { return Union(geometries, token); }
        finally { Statistics.RoadUnionMilliseconds += timer.Elapsed.TotalMilliseconds; }
    }

    private Geometry MergeRoadBatches(List<Geometry> parts, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        try { return MergeBatches(parts, token); }
        finally { Statistics.RoadUnionMilliseconds += timer.Elapsed.TotalMilliseconds; }
    }

    private static readonly OsmGeometryPolicy TiledRoadMinimumPolicy = new();
    private const int MaximumTiledRoadDepth = 6;
    private const int MaximumTiledRoadTiles = 256;

    private bool RoadTilingAllowed =>
        Policy.MaximumGeometries >= TiledRoadMinimumPolicy.MaximumGeometries &&
        Policy.MaximumOperationCoordinates >= TiledRoadMinimumPolicy.MaximumOperationCoordinates &&
        Policy.MaximumComponentCoordinates >= TiledRoadMinimumPolicy.MaximumComponentCoordinates &&
        Policy.MaximumOutputCoordinates >= TiledRoadMinimumPolicy.MaximumOutputCoordinates &&
        Policy.MaximumInputCoordinates >= TiledRoadMinimumPolicy.MaximumInputCoordinates &&
        Policy.UnionChunkCoordinates >= TiledRoadMinimumPolicy.UnionChunkCoordinates &&
        Policy.MaximumEnvelopeComparisons >= TiledRoadMinimumPolicy.MaximumEnvelopeComparisons;

    private bool ShouldTileRoad(Geometry geometry, CancellationToken token)
    {
        if (!RoadTilingAllowed || geometry.NumPoints > Policy.MaximumOperationCoordinates)
            return false;
        foreach (var polygon in Polygons(geometry))
        {
            token.ThrowIfCancellationRequested();
            // Offsetting a large hole-rich shell multiplies every ring on each pass.
            if (polygon.NumInteriorRings >= 64 &&
                polygon.NumPoints > Policy.MaximumComponentCoordinates / 4 &&
                polygon.ExteriorRing.NumPoints > Policy.MaximumComponentCoordinates / 16)
                return true;
        }
        return false;
    }

    private bool UseDefaultRoadTileAssemblyBudget =>
        Policy.MaximumGeometries == TiledRoadMinimumPolicy.MaximumGeometries &&
        Policy.MaximumOperationCoordinates == TiledRoadMinimumPolicy.MaximumOperationCoordinates &&
        Policy.MaximumComponentCoordinates == TiledRoadMinimumPolicy.MaximumComponentCoordinates &&
        Policy.MaximumOutputCoordinates == TiledRoadMinimumPolicy.MaximumOutputCoordinates &&
        Policy.MaximumInputCoordinates == TiledRoadMinimumPolicy.MaximumInputCoordinates &&
        Policy.UnionChunkCoordinates == TiledRoadMinimumPolicy.UnionChunkCoordinates &&
        Policy.MaximumEnvelopeComparisons == TiledRoadMinimumPolicy.MaximumEnvelopeComparisons;

    private long RoadTileAssemblyInputLimit => UseDefaultRoadTileAssemblyBudget
        ? 4L * Policy.MaximumOperationCoordinates
        : Policy.MaximumOperationCoordinates;

    private long RoadTileAssemblyOutputLimit => UseDefaultRoadTileAssemblyBudget
        ? 4L * Policy.MaximumOutputCoordinates
        : Policy.MaximumOutputCoordinates;

    private bool CanTileRoad(Geometry geometry, ServiceLimitException error) =>
        RoadTilingAllowed && IsOperationLimit(error) &&
        error.Message.StartsWith("OSM road buffer", StringComparison.Ordinal) &&
        geometry.NumPoints <= Policy.MaximumOperationCoordinates;

    private static bool IsOutputLimit(ServiceLimitException error) =>
        error.Message.Contains("output coordinate budget", StringComparison.Ordinal);

    private static bool IsOperationLimit(ServiceLimitException error) =>
        error.Message.Contains("per-operation coordinate budget", StringComparison.Ordinal) ||
        IsOutputLimit(error);

    private static void ValidateTileBounds(Envelope bounds)
    {
        if (!double.IsFinite(bounds.MinX) || !double.IsFinite(bounds.MinY) ||
            !double.IsFinite(bounds.MaxX) || !double.IsFinite(bounds.MaxY) ||
            !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height))
            throw new InvalidDataException("OSM road tiling produced non-finite tile bounds.");
        if (bounds.IsNull || bounds.Width <= 0 || bounds.Height <= 0)
            throw new InvalidDataException("OSM road tiling produced degenerate tile bounds.");
    }

    private Geometry ShapeRoadTiled(Geometry region, double cleanup, double smoothing, CancellationToken token,
        IReadOnlyList<Geometry>? sourceGroup = null)
    {
        if (sourceGroup is null && region.IsEmpty) return region;
        if (sourceGroup is { Count: 0 }) return region;
        var envelope = sourceGroup is null ? region.EnvelopeInternal : RoadEnvelope(sourceGroup);
        if (envelope.IsNull || !double.IsFinite(envelope.MinX) || !double.IsFinite(envelope.MinY) ||
            !double.IsFinite(envelope.MaxX) || !double.IsFinite(envelope.MaxY) ||
            !double.IsFinite(envelope.Width) || !double.IsFinite(envelope.Height) ||
            envelope.Width <= 0 || envelope.Height <= 0)
            throw new ServiceLimitException("The connected road region cannot be divided into bounded tiles. Select a smaller area.");
        // Four mitred passes can each propagate twice their buffer distance.
        var halo = 4 * (cleanup + smoothing) + 0.01;
        if (!double.IsFinite(halo) || halo <= 0)
            throw new ArgumentOutOfRangeException(nameof(cleanup), "Road tiling requires finite positive cleanup and smoothing distances.");
        long cleanedCoordinates = 0;
        var hasCleanedCoverage = false;
        var smoothedOutputs = new List<Geometry>();
        var ambiguousEmpty = false;
        var tileCount = 0;
        long clippingInputCoordinates = 0;
        var sourceIndex = sourceGroup is null ? null : RoadSourceIndex(sourceGroup);

        Polygon Box(Envelope bounds)
        {
            ValidateTileBounds(bounds);
            return region.Factory.CreatePolygon(new[]
            {
                new Coordinate(bounds.MinX, bounds.MinY), new Coordinate(bounds.MaxX, bounds.MinY),
                new Coordinate(bounds.MaxX, bounds.MaxY), new Coordinate(bounds.MinX, bounds.MaxY),
                new Coordinate(bounds.MinX, bounds.MinY)
            });
        }

        void AddOutput(List<Geometry> outputs, Geometry? geometry)
        {
            if (geometry is null || geometry.IsEmpty) return;
            if (geometry is GeometryCollection collection)
            {
                for (var index = 0; index < collection.NumGeometries; index++)
                    AddOutput(outputs, collection.GetGeometryN(index));
                return;
            }
            outputs.Add(geometry);
        }

        void AddCleanedOutput(Geometry? geometry)
        {
            if (geometry is null || geometry.IsEmpty) return;
            if (geometry is GeometryCollection collection)
            {
                for (var index = 0; index < collection.NumGeometries; index++)
                    AddCleanedOutput(collection.GetGeometryN(index));
                return;
            }
            hasCleanedCoverage = true;
            cleanedCoordinates += geometry.NumPoints;
        }

        Geometry CompleteFallback()
        {
            if (sourceGroup is not null)
                throw new InvalidDataException("Road tiling could not preserve complete cleaned and smoothed coverage. No partial or unshaped geometry was returned.");
            // Only the complete merged region can prove the existing whole-pair
            // fallback. A nonempty subset of tile outputs is never a fallback.
            var fallback = ShapeRoad(region, cleanup, smoothing, token);
            Statistics.RoadTiledGroups++;
            return fallback;
        }

        Geometry ClipSource(Envelope expanded, Polygon clip)
        {
            if (sourceGroup is null)
            {
                var clipInput = (long)region.NumPoints + clip.NumPoints;
                if (clippingInputCoordinates + clipInput > Policy.MaximumInputCoordinates)
                    throw new ServiceLimitException("Road tiling exceeds its cumulative clipping-input budget. Select a smaller area.");
                clippingInputCoordinates += clipInput;
                return IntersectionKnownValid(region, clip, token);
            }

            var clippedParts = new List<Geometry>();
            long clippedCoordinates = 0;
            foreach (var index in sourceIndex!.Query(expanded).OrderBy(index => index))
            {
                token.ThrowIfCancellationRequested();
                if (++Statistics.EnvelopeComparisons > Policy.MaximumEnvelopeComparisons)
                    throw new ServiceLimitException("OSM road tiling exceeds its intersection budget. Select a smaller area.");
                var shape = sourceGroup[index];
                if (shape.IsEmpty) continue;
                var clipInput = (long)shape.NumPoints + clip.NumPoints;
                if (clippingInputCoordinates + clipInput > Policy.MaximumInputCoordinates)
                    throw new ServiceLimitException("Road tiling exceeds its cumulative clipping-input budget. Select a smaller area.");
                clippingInputCoordinates += clipInput;
                var part = IntersectionKnownValid(shape, clip, token);
                if (part.IsEmpty) continue;
                clippedParts.Add(part);
                clippedCoordinates += part.NumPoints;
                if (clippedCoordinates > Policy.MaximumComponentCoordinates)
                    throw new RoadSubdivisionRequired();
            }
            return clippedParts.Count == 0
                ? region.Factory.CreateGeometryCollection()
                : UnionRoad(clippedParts, token);
        }

        Geometry TileChildren(Envelope core, int depth)
        {
            var middleX = (core.MinX + core.MaxX) / 2;
            var middleY = (core.MinY + core.MaxY) / 2;
            var children = new[]
            {
                new Envelope(core.MinX, middleX, core.MinY, middleY),
                new Envelope(middleX, core.MaxX, core.MinY, middleY),
                new Envelope(core.MinX, middleX, middleY, core.MaxY),
                new Envelope(middleX, core.MaxX, middleY, core.MaxY)
            };
            var geometries = children.Select(child => Tile(child, depth + 1))
                .Where(geometry => geometry is { IsEmpty: false }).Cast<Geometry>().ToArray();
            if (sourceGroup is null)
                return region.Factory.CreateGeometryCollection(geometries);

            // The root assembler nodes shared frontiers once. Intermediate unions
            // repeat that work; its resource fallback still bounds larger inputs.
            return geometries.Length == 0
                ? region.Factory.CreateGeometryCollection()
                : geometries.Length == 1
                    ? geometries[0]
                    : region.Factory.CreateGeometryCollection(geometries);
        }

        Geometry? Tile(Envelope core, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (++tileCount > MaximumTiledRoadTiles)
                throw new ServiceLimitException($"Road tiling exceeded its {MaximumTiledRoadTiles}-tile budget. Select a smaller area.");
            var expanded = new Envelope(core);
            expanded.ExpandBy(halo);
            var clip = Box(expanded);
            Geometry? clipped = null;
            var subdivide = false;
            var unionMillisecondsBefore = Statistics.RoadUnionMilliseconds;
            var clipTimer = Stopwatch.StartNew();
            try { clipped = ClipSource(expanded, clip); }
            catch (RoadSubdivisionRequired)
            {
                if (depth >= MaximumTiledRoadDepth)
                    throw new ServiceLimitException("Road tiling could not bound a source tile within its coordinate budget. Select a smaller area.");
                subdivide = true;
            }
            catch (ServiceLimitException ex) when ((sourceGroup is null ? IsOutputLimit(ex) : IsOperationLimit(ex)) && depth < MaximumTiledRoadDepth)
            {
                subdivide = true;
            }
            finally
            {
                var nestedUnion = Statistics.RoadUnionMilliseconds - unionMillisecondsBefore;
                Statistics.RoadClipMilliseconds += Math.Max(0, clipTimer.Elapsed.TotalMilliseconds - nestedUnion);
            }
            if (subdivide) return TileChildren(core, depth);
            if (clipped is null || clipped.IsEmpty) return null;
            if (clipped.NumPoints > Policy.MaximumOperationCoordinates && depth < MaximumTiledRoadDepth)
                return TileChildren(core, depth);

            Geometry? smoothedCore = null;
            subdivide = false;
            try
            {
                var cleaned = ShapeRoadPairStrict(clipped, cleanup, CleanupParameters, RoadShapeStage.Cleanup, token);
                if (cleaned.NumPoints > Policy.MaximumOperationCoordinates && depth < MaximumTiledRoadDepth)
                {
                    subdivide = true;
                }
                else
                {
                    var cleanedCore = cleaned.IsEmpty ? null : IntersectionKnownValid(cleaned, Box(core), token);
                    var smoothed = ShapeRoadPairStrict(cleaned, -smoothing, SmoothingParameters, RoadShapeStage.Smoothing, token);
                    if (smoothed.NumPoints > Policy.MaximumOperationCoordinates && depth < MaximumTiledRoadDepth)
                    {
                        subdivide = true;
                    }
                    else
                    {
                        // A survivor beside an empty tile does not prove complete coverage.
                        if (cleaned.IsEmpty || smoothed.IsEmpty) ambiguousEmpty = true;
                        smoothedCore = smoothed.IsEmpty ? null : IntersectionKnownValid(smoothed, Box(core), token);
                        AddCleanedOutput(cleanedCore);
                    }
                }
            }
            catch (ServiceLimitException ex) when (IsOperationLimit(ex) && depth < MaximumTiledRoadDepth)
            {
                subdivide = true;
            }
            // Subdivision is deliberately outside both try blocks. A child
            // failure must not re-enter this tile and duplicate its outputs.
            return subdivide ? TileChildren(core, depth) : smoothedCore;
        }

        for (var row = 0; row < 4; row++)
        for (var column = 0; column < 4; column++)
        {
            var core = new Envelope(
                envelope.MinX + envelope.Width * column / 4,
                envelope.MinX + envelope.Width * (column + 1) / 4,
                envelope.MinY + envelope.Height * row / 4,
                envelope.MinY + envelope.Height * (row + 1) / 4);
            AddOutput(smoothedOutputs, Tile(core, 0));
            token.ThrowIfCancellationRequested();
        }

        if (ambiguousEmpty) return CompleteFallback();

        Statistics.RoadCleanupInputCoordinates += cleanedCoordinates;
        // Cleaned cores only guard the empty-tile fallback. Their union is not
        // returned or used for smoothing, so assembling it would be dead work.
        if (hasCleanedCoverage)
        {
            Statistics.RoadSmoothingInputCoordinates += smoothedOutputs.Sum(geometry => (long)geometry.NumPoints);
            var smoothed = AssembleRoadTiles(region, smoothedOutputs, token);
            Statistics.RoadSmoothingOutputCoordinates += smoothed.NumPoints;
            if (!smoothed.IsEmpty)
            {
                Statistics.RoadTiledGroups++;
                return smoothed;
            }
        }
        return CompleteFallback();
    }

    private static Envelope RoadEnvelope(IReadOnlyList<Geometry> group)
    {
        var envelope = new Envelope();
        foreach (var shape in group)
            if (!shape.IsEmpty) envelope.ExpandToInclude(shape.EnvelopeInternal);
        return envelope;
    }

    private static STRtree<int> RoadSourceIndex(IReadOnlyList<Geometry> group)
    {
        var index = new STRtree<int>();
        for (var i = 0; i < group.Count; i++)
            if (!group[i].IsEmpty) index.Insert(group[i].EnvelopeInternal, i);
        index.Build();
        return index;
    }

    // The left input is a checked operation output. The right input is a small
    // constructed tile box, validated here to retain finite/degenerate-ring
    // checks. Public Intersection still validates arbitrary caller geometry.
    private Geometry IntersectionKnownValid(Geometry left, Geometry right, CancellationToken token)
    {
        ValidateInput(right, token);
        return Call("intersection", new[] { left, right }, () => left.Intersection(right), token, validated: true);
    }

    private Geometry ShapeRoadPairStrict(Geometry source, double distance, BufferParameters parameters,
        RoadShapeStage stage, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        try
        {
            if (distance == 0 || source.IsEmpty) return source;
            var first = Offset(source, distance, parameters, token);
            if (first.IsEmpty) return first;
            return Offset(first, -distance, parameters, token);
        }
        finally { AddRoadShapeMilliseconds(stage, timer.Elapsed.TotalMilliseconds); }
    }

    private void AddRoadShapeMilliseconds(RoadShapeStage stage, double milliseconds)
    {
        if (stage == RoadShapeStage.Cleanup) Statistics.RoadCleanupMilliseconds += milliseconds;
        else Statistics.RoadSmoothingMilliseconds += milliseconds;
    }

    private Geometry AssembleRoadTiles(Geometry region, IReadOnlyList<Geometry> outputs, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        try { return AssembleRoadTilesCore(region, outputs, token); }
        finally { Statistics.RoadAssemblyMilliseconds += timer.Elapsed.TotalMilliseconds; }
    }

    private Geometry AssembleRoadTilesCore(Geometry region, IReadOnlyList<Geometry> outputs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (outputs.Count == 0) return region.Factory.CreateGeometryCollection();
        var leafCount = outputs.Sum(geometry => AssemblyParts(geometry).Count());
        if (leafCount > Policy.MaximumGeometries)
            throw new ServiceLimitException($"Road tile assembly exceeds its shape budget ({leafCount} > {Policy.MaximumGeometries} parts). Select a smaller area.");
        // Only the untouched production coordinate policy receives a separate
        // whole-assembly allowance. Custom policies retain their literal caps.
        var inputLimit = RoadTileAssemblyInputLimit;
        var outputLimit = RoadTileAssemblyOutputLimit;
        var inputCoordinates = outputs.Sum(geometry => (long)geometry.NumPoints);
        var hierarchical = UseDefaultRoadTileAssemblyBudget && inputCoordinates > inputLimit;
        if (inputCoordinates > inputLimit && !hierarchical)
            throw new ServiceLimitException($"Road tile assembly exceeds its input coordinate budget ({inputCoordinates} > {inputLimit} points). Select a smaller area.");
        var inputArea = outputs.Sum(geometry => geometry.Area);
        token.ThrowIfCancellationRequested();
        Geometry assembled;
        var areaValidated = false;
        if (hierarchical)
        {
            try
            {
                assembled = AssembleDefaultRoadCoverage(outputs, inputArea, outputLimit, token);
                areaValidated = true;
            }
            catch (Exception ex) when (ex is RoadCoverageFallbackException or RoadCoverageResourceException)
            {
                Statistics.RoadCoverageFallbacks++;
                assembled = AssembleDefaultRoadBatches(outputs, token);
            }
        }
        else
        {
            foreach (var geometry in outputs)
                ValidateInput(geometry, token, (int)Math.Min(int.MaxValue, inputLimit), "OSM road tile assembly input");
            var watch = Stopwatch.StartNew();
            try { assembled = UnaryUnionOp.Union(outputs); }
            catch (Exception ex) when (ex is TopologyException or ArgumentException)
            {
                throw new InvalidDataException("Road tile assembly could not preserve valid geometry.", ex);
            }
            finally { Statistics.TopologyMilliseconds += watch.Elapsed.TotalMilliseconds; }
            token.ThrowIfCancellationRequested();
            Statistics.UnionOperations++;
            Statistics.PeakOperationInputCoordinates = Math.Max(Statistics.PeakOperationInputCoordinates, inputCoordinates);
        }
        if (assembled.NumPoints > outputLimit)
            throw new ServiceLimitException($"Road tile assembly exceeds its aggregate output coordinate budget ({assembled.NumPoints} > {outputLimit} points). No partial or partitioned geometry was returned. Select a smaller area.");
        if (!assembled.IsEmpty && assembled.GetType() == typeof(GeometryCollection))
            throw new InvalidDataException("Road tile assembly did not resolve to one valid planar geometry. No unmerged collection was returned.");
        if (!areaValidated)
            ValidateInput(assembled, token, (int)Math.Min(int.MaxValue, outputLimit), "OSM road tile assembly");
        else
            token.ThrowIfCancellationRequested();
        Statistics.PeakOperationOutputCoordinates = Math.Max(Statistics.PeakOperationOutputCoordinates, assembled.NumPoints);
        if (!areaValidated)
        {
            var areaResidual = Math.Abs(assembled.Area - inputArea);
            if (!double.IsFinite(areaResidual) || areaResidual > Math.Max(1e-7, Math.Abs(inputArea) * 1e-7))
                throw new InvalidDataException("Road tile assembly changed the total road area beyond its numerical tolerance.");
        }
        token.ThrowIfCancellationRequested();
        return assembled;
    }

    private Geometry AssembleDefaultRoadBatches(IReadOnlyList<Geometry> outputs, CancellationToken token)
    {
        // This is the existing default assembly allowance, not a raised policy
        // limit. Source unions and shaping still use MaximumOperationCoordinates.
        var inputLimit = RoadTileAssemblyInputLimit;
        var outputLimit = RoadTileAssemblyOutputLimit;
        var level = outputs.OrderBy(geometry => (geometry.EnvelopeInternal.MinX + geometry.EnvelopeInternal.MaxX) / 2)
            .ThenBy(geometry => (geometry.EnvelopeInternal.MinY + geometry.EnvelopeInternal.MaxY) / 2)
            .ToList();
        foreach (var geometry in level)
        {
            token.ThrowIfCancellationRequested();
            if (geometry.NumPoints > inputLimit)
                throw new ServiceLimitException($"Road tile assembly exceeds its input coordinate budget ({geometry.NumPoints} > {inputLimit} points). Select a smaller area.");
            if (geometry.NumPoints > outputLimit)
                throw new ServiceLimitException($"Road tile assembly exceeds its aggregate output coordinate budget ({geometry.NumPoints} > {outputLimit} points). Select a smaller area.");
            ValidateInput(geometry, token, (int)Math.Min(int.MaxValue, inputLimit), "OSM road tile assembly");
        }
        while (level.Count > 1)
        {
            var next = new List<Geometry>();
            var batch = new List<Geometry>();
            long batchCoordinates = 0;
            void Flush()
            {
                if (batch.Count == 0) return;
                next.Add(batch.Count == 1 ? batch[0] : UnionAssemblyBatch(batch, token));
                batch.Clear();
                batchCoordinates = 0;
            }
            foreach (var geometry in level)
            {
                token.ThrowIfCancellationRequested();
                if (geometry.NumPoints > inputLimit)
                    throw new ServiceLimitException("Road tile assembly cannot merge an over-budget intermediate within its assembly input budget. Select a smaller area.");
                if (batch.Count > 0 && batchCoordinates + geometry.NumPoints > inputLimit)
                    Flush();
                batch.Add(geometry);
                batchCoordinates += geometry.NumPoints;
            }
            Flush();
            if (next.Count == level.Count)
            {
                var remaining = level.Sum(geometry => (long)geometry.NumPoints);
                throw new ServiceLimitException($"Road tile assembly cannot reduce the remaining inputs within its assembly input budget ({remaining} points in {level.Count} parts). No unmerged collection was returned. Select a smaller area.");
            }
            level = next;
        }
        return level[0];
    }

    private Geometry UnionAssemblyBatch(IReadOnlyList<Geometry> inputs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var inputLimit = RoadTileAssemblyInputLimit;
        long coordinates = 0;
        foreach (var geometry in inputs)
        {
            token.ThrowIfCancellationRequested();
            ValidateInput(geometry, token, (int)Math.Min(int.MaxValue, inputLimit), "OSM road tile assembly");
            coordinates += geometry.NumPoints;
            if (coordinates > inputLimit)
                throw new ServiceLimitException($"Road tile assembly exceeds its input coordinate budget ({coordinates} > {inputLimit} points). Select a smaller area.");
        }
        var watch = Stopwatch.StartNew();
        Geometry assembled;
        try { assembled = UnaryUnionOp.Union(inputs); }
        catch (Exception ex) when (ex is TopologyException or ArgumentException)
        {
            throw new InvalidDataException("Road tile assembly could not preserve valid geometry.", ex);
        }
        finally { Statistics.TopologyMilliseconds += watch.Elapsed.TotalMilliseconds; }
        token.ThrowIfCancellationRequested();
        Statistics.UnionOperations++;
        Statistics.PeakOperationInputCoordinates = Math.Max(Statistics.PeakOperationInputCoordinates, coordinates);
        var outputLimit = RoadTileAssemblyOutputLimit;
        if (assembled.NumPoints > outputLimit)
            throw new ServiceLimitException($"Road tile assembly exceeds its output coordinate budget ({assembled.NumPoints} > {outputLimit} points). Select a smaller area.");
        ValidateInput(assembled, token, (int)Math.Min(int.MaxValue, outputLimit), "OSM road tile assembly");
        Statistics.PeakOperationOutputCoordinates = Math.Max(Statistics.PeakOperationOutputCoordinates, assembled.NumPoints);
        return assembled;
    }

    private static IEnumerable<Geometry> AssemblyParts(Geometry geometry)
    {
        if (geometry is not GeometryCollection collection)
        {
            yield return geometry;
            yield break;
        }
        for (var index = 0; index < collection.NumGeometries; index++)
            foreach (var part in AssemblyParts(collection.GetGeometryN(index))) yield return part;
    }

    private static IEnumerable<Polygon> Polygons(Geometry geometry)
    {
        if (geometry is Polygon polygon && !polygon.IsEmpty) yield return polygon;
        else if (geometry is GeometryCollection collection)
            for (var index = 0; index < collection.NumGeometries; index++)
                foreach (var child in Polygons(collection.GetGeometryN(index))) yield return child;
    }

    private static readonly BufferParameters CleanupParameters = new() { QuadrantSegments = 16, MitreLimit = 2 };
    private static readonly BufferParameters SmoothingParameters = new() { QuadrantSegments = 36, MitreLimit = 2 };

    private Geometry ShapeRoad(Geometry region, double cleanup, double smoothing, CancellationToken token)
    {
        Geometry Pair(Geometry source, double distance, BufferParameters parameters, RoadShapeStage stage)
        {
            var timer = Stopwatch.StartNew();
            try
            {
                if (distance == 0 || source.IsEmpty) return source;
                var first = Offset(source, distance, parameters, token);
                if (first.IsEmpty) return source;
                var second = Offset(first, -distance, parameters, token);
                return second.IsEmpty ? source : second;
            }
            finally { AddRoadShapeMilliseconds(stage, timer.Elapsed.TotalMilliseconds); }
        }
        var cleaned = Pair(region, cleanup, CleanupParameters, RoadShapeStage.Cleanup);
        return Pair(cleaned, -smoothing, SmoothingParameters, RoadShapeStage.Smoothing);
    }

    // An offset of a polygon shrinks its holes when the outside expands.
    // The rings can be processed independently only while they stay disjoint
    // and nested at every step. Otherwise use the continuous operation.
    private Polygon? TryShapeBlocks(Polygon roads, double cleanup, double smoothing, CancellationToken token)
    {
        var shell = roads.Factory.CreatePolygon(roads.Shell);
        if (roads.NumInteriorRings > Policy.MaximumGeometries) return null;
        var blocks = roads.Holes.Select(r => roads.Factory.CreatePolygon(r)).ToArray();
        foreach (var (distance, parameters, stage) in new[]
                 {
                     (cleanup, CleanupParameters, RoadShapeStage.Cleanup),
                     (-cleanup, CleanupParameters, RoadShapeStage.Cleanup),
                     (-smoothing, SmoothingParameters, RoadShapeStage.Smoothing),
                     (smoothing, SmoothingParameters, RoadShapeStage.Smoothing)
                 })
        {
            if (distance == 0) continue;
            if (OffsetRoadStage(shell, distance, parameters, stage, token) is not Polygon { IsEmpty: false, NumInteriorRings: 0 } outer)
                return null;
            shell = outer;
            var boundary = PreparedGeometryFactory.Prepare(shell);
            var index = new STRtree<int>();
            long points = shell.NumPoints;
            for (int i = 0; i < blocks.Length; i++)
            {
                if (OffsetRoadStage(blocks[i], -distance, parameters, stage, token) is not Polygon { IsEmpty: false, NumInteriorRings: 0 } block)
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

    private Geometry OffsetRoadStage(Geometry input, double distance, BufferParameters parameters,
        RoadShapeStage stage, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        try { return Offset(input, distance, parameters, token); }
        finally { AddRoadShapeMilliseconds(stage, timer.Elapsed.TotalMilliseconds); }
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
        Statistics.PeakValidationCoordinates = Math.Max(Statistics.PeakValidationCoordinates, geometry.NumPoints);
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
