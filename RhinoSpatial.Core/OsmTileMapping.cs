using System.Globalization;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.Operation.Linemerge;
using NetTopologySuite.Operation.Union;

namespace RhinoSpatial.Core;

public sealed record OsmTileMapOptions
{
    public BoundingBox2D BoundingBox4326 { get; init; } = new(0.0, 0.0, 0.0, 0.0);
    public bool IncludeBuildings { get; init; } = true;
    public bool IncludeRoads { get; init; } = true;
    public bool IncludeWater { get; init; }
    public bool IncludeGreen { get; init; }
    public bool IncludeRail { get; init; }
}

/// <summary>
/// Maps decoded vector tiles onto the OsmDataSet contract the OSM output
/// builder consumes. The provider merges thousands of distinct buildings with
/// identical attributes into one tile feature, so provider ids identify
/// attribute batches, not real-world features. Every polygon part is therefore
/// treated as an individual footprint candidate: candidates are clipped to the
/// study box (decision: everything is cut to the selected area), copies of the
/// same footprint are reunited geometrically (across tiles on any positive
/// area overlap; within one tile only near-complete copies above half mutual
/// coverage, so distinct neighbours stay separate; identical tags throughout),
/// and each resulting footprint is emitted as its own feature so one invalid
/// ring can only ever hide one building. Line parts stay grouped per provider
/// id and are merged with LineMerger. Category decisions follow
/// docs/technical/OSM_VECTOR_TILES.md.
/// </summary>
public static class OsmTileMapping
{
    private static readonly HashSet<string> RoadClasses = new(StringComparer.Ordinal)
        { "motorway", "trunk", "primary", "secondary", "tertiary", "minor", "service" };
    private static readonly HashSet<string> LinkClasses = new(StringComparer.Ordinal)
        { "motorway", "trunk", "primary", "secondary", "tertiary" };
    private static readonly HashSet<string> RailSubclasses = new(StringComparer.Ordinal)
        { "rail", "light_rail", "tram", "narrow_gauge" };
    private static readonly HashSet<string> WaterClasses = new(StringComparer.Ordinal)
        { "lake", "pond", "river", "canal", "reservoir" };
    // OsmAreaFeature requires a numeric id. Zero is only an internal sentinel
    // for merged ocean parts; metadata omits ProviderId for tile-stitched source.
    private const long NoProviderId = 0L;

    private readonly record struct ContributorKey(int Zoom, int TileX, int TileY, string Layer, int FeatureOrdinal);

    private sealed class PolygonCandidate
    {
        internal PolygonCandidate(string category, long id, Dictionary<string, string?> tags,
            ContributorKey contributor, MvtPolygon polygon)
        {
            Category = category;
            Id = id;
            Tags = tags;
            Contributor = contributor;
            Polygon = polygon;
        }

        internal string Category { get; }
        internal long Id { get; }
        internal Dictionary<string, string?> Tags { get; }
        internal ContributorKey Contributor { get; }
        internal int TileX => Contributor.TileX;
        internal int TileY => Contributor.TileY;
        internal MvtPolygon Polygon { get; }
    }

    private sealed record OceanMapResult(long Coordinates, int Features, List<OsmAreaFeature> Areas);

    private sealed class LineGroup
    {
        internal long Id;
        internal bool AnyHit;
        internal readonly Dictionary<string, string?> Tags = new(StringComparer.Ordinal);
        internal readonly List<List<Coordinate2D>> Parts = new();
        internal readonly List<(int X, int Y)> PartTiles = new();
    }

    public static OsmDataSet Map(OsmTileLoadResult load, OsmTileMapOptions options,
        ServiceRequestPolicy? policy = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(load);
        ArgumentNullException.ThrowIfNull(options);
        options = options with { BoundingBox4326 = OsmLongitudeInterval.Normalize(options.BoundingBox4326) };
        policy ??= new ServiceRequestPolicy();
        var parseTimer = System.Diagnostics.Stopwatch.StartNew();
        var notes = new List<string>();
        var unavailableCategories = new HashSet<string>(StringComparer.Ordinal);
        var repairedFeatures = 0;
        var undergroundRoads = 0;
        var candidates = new List<PolygonCandidate>();
        var oceanCandidates = new List<PolygonCandidate>();
        var lineGroups = new Dictionary<(string Category, long Id), LineGroup>();
        var syntheticId = long.MinValue;

        foreach (var tile in load.Tiles)
        foreach (var layer in tile.Layers)
        for (var featureOrdinal = 0; featureOrdinal < layer.Features.Count; featureOrdinal++)
        {
            var feature = layer.Features[featureOrdinal];
            token.ThrowIfCancellationRequested();
            var id = feature.HasId ? checked((long)feature.Id) : syntheticId--;
            var cls = Tag(feature.Tags, "class");
            var subclass = Tag(feature.Tags, "subclass");

            if (layer.Name == "building" && options.IncludeBuildings && feature.Type == MvtGeometryType.Polygon)
            {
                if (Truthy(feature.Tags, "hide_3d")) continue;
                var tags = new Dictionary<string, string?>(StringComparer.Ordinal);
                var height = Number(feature.Tags, "render_height");
                var minHeight = Number(feature.Tags, "render_min_height");
                if (height > 0) tags["height"] = height.ToString(CultureInfo.InvariantCulture);
                if (minHeight > 0) tags["min_height"] = minHeight.ToString(CultureInfo.InvariantCulture);
                AddPolygonCandidates(candidates, "building", id, tags, tile, layer, feature, featureOrdinal, token);
            }
            else if (layer.Name == "transportation" && feature.Type == MvtGeometryType.Line)
            {
                var highway = MapHighway(cls, Truthy(feature.Tags, "ramp"));
                if (highway is not null && options.IncludeRoads)
                {
                    // Below-grade roads stay out of the above-ground context,
                    // like rail tunnels. Roads otherwise share one plane;
                    // OSM bridges carry no absolute height to elevate them by.
                    var layerValue = Number(feature.Tags, "layer");
                    if (Tag(feature.Tags, "brunnel") == "tunnel" || layerValue < 0)
                    {
                        if (LineIntersectsBox(feature, tile, layer, options.BoundingBox4326)) undergroundRoads++;
                        continue;
                    }
                    var tags = new Dictionary<string, string?>(StringComparer.Ordinal) { ["highway"] = highway };
                    AddLine(lineGroups, ("road", id), id, tags, tile, layer, feature, options.BoundingBox4326,
                        notes, unavailableCategories, token);
                }
                else
                {
                    // Rail tunnels are excluded; road tunnels were filtered above.
                    var railway = MapRailway(cls, subclass);
                    if (railway is not null && options.IncludeRail && Tag(feature.Tags, "brunnel") != "tunnel")
                    {
                        var tags = new Dictionary<string, string?>(StringComparer.Ordinal) { ["railway"] = railway };
                        AddLine(lineGroups, ("rail", id), id, tags, tile, layer, feature, options.BoundingBox4326,
                            notes, unavailableCategories, token);
                    }
                }
            }
            else if (layer.Name == "water" && options.IncludeWater && feature.Type == MvtGeometryType.Polygon)
            {
                if (cls is null || !WaterClasses.Contains(cls) && cls != "ocean") continue;
                if (Truthy(feature.Tags, "intermittent") || Tag(feature.Tags, "brunnel") == "tunnel") continue;
                var tags = new Dictionary<string, string?>(StringComparer.Ordinal)
                    { ["natural"] = "water", ["water"] = cls };
                // Ocean is stitched in a separate bounded pass. Building-style
                // orphan-hole promotion could turn a land hole into seawater.
                AddPolygonCandidates(cls == "ocean" ? oceanCandidates : candidates, "water", id, tags, tile, layer, feature, featureOrdinal, token);
            }
            else if (layer.Name == "landcover" && options.IncludeGreen && feature.Type == MvtGeometryType.Polygon)
            {
                // All grass subclasses count as green (decision); wood likewise.
                if (cls is not ("grass" or "wood")) continue;
                var tags = new Dictionary<string, string?>(StringComparer.Ordinal);
                if (cls == "grass") tags["landuse"] = "grass"; else tags["natural"] = "wood";
                AddPolygonCandidates(candidates, "green", id, tags, tile, layer, feature, featureOrdinal, token);
            }
        }

        // Line parts stay grouped per provider id; fragments of one road that
        // overlapping tiles deliver under different batch ids are reunited
        // geometrically (positive length overlap, identical tags, different
        // tiles). Groups whose parts never intersect the study box are dropped.
        if (undergroundRoads > 0)
            notes.Add($"Excluded {undergroundRoads} road feature(s) below grade (tunnel or negative layer).");
        var lineList = MergeCrossTileLineGroups(lineGroups, notes);
        lineList.RemoveAll(p => !p.Group.AnyHit);

        var buildings = new List<OsmAreaFeature>();
        var water = new List<OsmAreaFeature>();
        var green = new List<OsmAreaFeature>();
        var roads = new List<OsmLinearFeature>();
        var rails = new List<OsmLinearFeature>();
        long coordinates = 0;
        var features = 0;

        // Clip every footprint candidate to the study box, then reunite the
        // copies that overlapping tiles deliver of the same real-world
        // footprint. Clipping first is exact: box intersection distributes
        // over the union of the copies.
        var clippedCandidates = new List<PolygonCandidate>();
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            foreach (var polygon in ClipPolygonsToBox(new List<MvtPolygon> { candidate.Polygon }, options.BoundingBox4326, notes))
                clippedCandidates.Add(new PolygonCandidate(candidate.Category, candidate.Id, candidate.Tags,
                    candidate.Contributor, polygon));
        }

        // One feature per footprint: the output builder skips a whole feature
        // when one ring fails, so fine granularity keeps one bad ring from
        // hiding hundreds of buildings batched under the same provider id.
        foreach (var (category, id, tags, polygons) in DedupPolygonCandidates(clippedCandidates, notes))
        {
            token.ThrowIfCancellationRequested();
            List<MvtPolygon> repaired;
            try
            {
                repaired = RepairInnerRings(polygons, notes, out var wasRepaired);
                if (wasRepaired) repairedFeatures++;
            }
            catch (ArgumentException)
            {
                // Degenerate rings that even the repair cannot build: emit the
                // raw rings and let the output builder report the feature.
                repaired = polygons;
            }
            foreach (var polygon in repaired)
            {
                var outerRings = new List<LinearRing> { new(polygon.Exterior) };
                var innerRings = polygon.Interiors.Select(r => new LinearRing(r)).ToList();
                coordinates += outerRings.Sum(r => r.Points.Count) + innerRings.Sum(r => r.Points.Count);
                var area = new OsmAreaFeature(id, outerRings, innerRings, tags) { SourceType = "tile" };
                switch (category)
                {
                    case "building": buildings.Add(area); break;
                    case "water": water.Add(area); break;
                    case "green": green.Add(area); break;
                }
                features++;
            }
        }

        if (repairedFeatures > 0)
            notes.Add($"Repaired {repairedFeatures} feature(s) whose inner boundaries were outside, touching, or degenerate.");

        foreach (var (category, group) in lineList)
        {
            token.ThrowIfCancellationRequested();
            foreach (var points in MergeLines(group.Parts))
            foreach (var clipped in ClipLineToBox(points, options.BoundingBox4326, notes,
                unavailableCategories, category, group.Id))
            {
                coordinates += clipped.Count;
                var line = new OsmLinearFeature(group.Id, new LineString(clipped), group.Tags) { SourceType = "tile" };
                if (category == "road") roads.Add(line); else rails.Add(line);
                features++;
            }
        }

        if (oceanCandidates.Count > 0)
        {
            var ocean = MapOcean(oceanCandidates, options.BoundingBox4326, policy, coordinates, features, notes, token);
            coordinates += ocean.Coordinates;
            features += ocean.Features;
            water.AddRange(ocean.Areas);
        }

        if (coordinates > policy.MaximumOsmCoordinates || features > policy.MaximumOsmElements)
            throw new ServiceLimitException("The combined OSM study exceeds its geometry limit. Reduce the study area.");

        return new OsmDataSet(buildings, roads, water, green, rails)
        {
            StatusNote = string.Join(" ", notes),
            UnavailableCategories = unavailableCategories.OrderBy(category => category, StringComparer.Ordinal).ToList(),
            CachedCategories = new List<string>(),
            Metrics = load.Metrics with { ParseMilliseconds = parseTimer.ElapsedMilliseconds }
        };
    }

    private static OceanMapResult MapOcean(List<PolygonCandidate> candidates, BoundingBox2D box,
        ServiceRequestPolicy policy, long existingCoordinates, int existingFeatures, List<string> notes,
        CancellationToken token)
    {
        var remainingCoordinates = policy.MaximumOsmCoordinates - existingCoordinates;
        var remainingFeatures = policy.MaximumOsmElements - existingFeatures;
        if (remainingCoordinates <= 0 || remainingFeatures <= 0)
            throw new ServiceLimitException("The combined OSM study exceeds its geometry limit. Reduce the study area.");
        var defaults = new OsmGeometryPolicy();
        var operationCoordinates = (int)Math.Min(defaults.MaximumOperationCoordinates, remainingCoordinates);
        var outputCoordinates = (int)Math.Min(defaults.MaximumOutputCoordinates, remainingCoordinates);
        var geometryPolicy = new OsmGeometryPolicy
        {
            MaximumInputCoordinates = defaults.MaximumInputCoordinates,
            // Input shape processing has its own established cap. The
            // remaining output-feature allowance is checked at emission below;
            // two fragments may legitimately stitch into one output feature.
            MaximumGeometries = defaults.MaximumGeometries,
            MaximumComponentCoordinates = Math.Min(defaults.MaximumComponentCoordinates,
                Math.Min(operationCoordinates, outputCoordinates)),
            MaximumOperationCoordinates = operationCoordinates,
            MaximumOutputCoordinates = outputCoordinates,
            UnionChunkCoordinates = Math.Min(defaults.UnionChunkCoordinates, operationCoordinates)
        };
        var processor = new OsmGeometryProcessor(geometryPolicy);
        var fragments = new List<Polygon>();
        var contributorKeys = new Dictionary<Geometry, ContributorKey>(ReferenceEqualityComparer.Instance);
        var contributorInfo = new Dictionary<ContributorKey, (long Id, Dictionary<string, string?> Tags)>();
        long clippingInputCoordinates = 0;
        long clippedCoordinates = 0;
        var skipped = 0;
        var boxEnvelope = new Envelope(box.MinX, box.MaxX, box.MinY, box.MaxY);
        var clip = BoxPolygon(box);
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            var envelope = RingEnvelope(candidate.Polygon.Exterior);
            if (!Intersects(envelope.MinX, envelope.MinY, envelope.MaxX, envelope.MaxY, box)) continue;
            Polygon source;
            try { source = ToNtsPolygon(candidate.Polygon); }
            catch (Exception ex) when (ex is ArgumentException or TopologyException) { skipped++; continue; }
            if (!source.IsValid || source.IsEmpty || !FiniteCoordinates(source))
            {
                skipped++;
                continue;
            }
            if (source.NumPoints > geometryPolicy.MaximumOperationCoordinates)
                throw new ServiceLimitException($"An ocean fragment exceeds the per-operation coordinate budget ({source.NumPoints} > {geometryPolicy.MaximumOperationCoordinates} points). Select a smaller coastal area.");

            var fullyInside = EnvContains(boxEnvelope, source.EnvelopeInternal);
            var clipInput = source.NumPoints + (fullyInside ? 0 : clip.NumPoints);
            if (clippingInputCoordinates + clipInput > geometryPolicy.MaximumInputCoordinates)
                throw new ServiceLimitException($"Ocean clipping input exceeds its input coordinate budget ({clippingInputCoordinates + clipInput} > {geometryPolicy.MaximumInputCoordinates} points). Select a smaller coastal area.");
            clippingInputCoordinates += clipInput;
            List<Polygon> clipped;
            if (fullyInside)
            {
                clipped = new List<Polygon> { source };
            }
            else
            {
                try { clipped = ExtractNtsPolygons(processor.Intersection(source, clip, token)).ToList(); }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException or TopologyException)
                {
                    skipped++;
                    continue;
                }
            }
            foreach (var fragment in clipped)
            {
                token.ThrowIfCancellationRequested();
                if (!fragment.IsValid || fragment.IsEmpty || !FiniteCoordinates(fragment))
                {
                    skipped++;
                    continue;
                }
                if (fragment.NumPoints > geometryPolicy.MaximumOperationCoordinates)
                    throw new ServiceLimitException($"A clipped ocean fragment exceeds the per-operation coordinate budget ({fragment.NumPoints} > {geometryPolicy.MaximumOperationCoordinates} points). Select a smaller coastal area.");
                if (clippedCoordinates + fragment.NumPoints > remainingCoordinates)
                    throw new ServiceLimitException($"Ocean clipped output exceeds the remaining coordinate budget ({existingCoordinates + clippedCoordinates + fragment.NumPoints} > {policy.MaximumOsmCoordinates} points). Select a smaller coastal area.");
                fragments.Add(fragment);
                contributorKeys[fragment] = candidate.Contributor;
                contributorInfo[candidate.Contributor] = (candidate.Id, candidate.Tags);
                clippedCoordinates += fragment.NumPoints;
            }
        }
        if (fragments.Count == 0)
        {
            if (skipped > 0)
                notes.Add($"Skipped {skipped} invalid ocean fragment(s); no replacement topology was invented.");
            return new OceanMapResult(0, 0, new List<OsmAreaFeature>());
        }

        var fragmentIndex = new STRtree<int>();
        for (var index = 0; index < fragments.Count; index++)
            fragmentIndex.Insert(fragments[index].EnvelopeInternal, index);
        fragmentIndex.Build();
        long attributionComparisons = 0;
        var unattributedParts = 0;

        HashSet<ContributorKey> ContributorsFor(Polygon part)
        {
            var contributors = new HashSet<ContributorKey>();
            foreach (var fragmentIndexValue in fragmentIndex.Query(part.EnvelopeInternal))
            {
                token.ThrowIfCancellationRequested();
                if (++attributionComparisons + processor.Statistics.EnvelopeComparisons > geometryPolicy.MaximumEnvelopeComparisons)
                    throw new ServiceLimitException("Ocean provenance exceeds its envelope-comparison budget. Select a smaller coastal area.");
                var fragment = fragments[fragmentIndexValue];
                var operationInput = (long)part.NumPoints + fragment.NumPoints;
                if (operationInput > geometryPolicy.MaximumOperationCoordinates)
                    throw new ServiceLimitException($"Ocean provenance comparison exceeds its per-operation coordinate budget ({operationInput} > {geometryPolicy.MaximumOperationCoordinates} points). Select a smaller coastal area.");
                bool overlaps;
                try { overlaps = part.Relate(fragment).Matches("2********"); }
                catch (Exception ex) when (ex is TopologyException or ArgumentException)
                {
                    throw new InvalidDataException("Ocean output provenance could not be determined from its source fragments.", ex);
                }
                if (overlaps) contributors.Add(contributorKeys[fragment]);
            }
            return contributors;
        }

        var areas = new List<OsmAreaFeature>();
        long coordinates = 0;
        var features = 0;
        var stitchedGroups = 0;
        var multiFragmentGroups = 0;
        foreach (var group in processor.Partition(fragments, token: token))
        {
            token.ThrowIfCancellationRequested();
            var merged = processor.Union(group, token);
            var parts = ExtractNtsPolygons(merged).ToList();
            if (group.Count > 1)
            {
                multiFragmentGroups++;
                if (parts.Count == 1) stitchedGroups++;
            }
            var groupContributors = group.Select(geometry => contributorKeys[geometry]).Distinct().ToArray();
            foreach (var polygon in parts)
            {
                token.ThrowIfCancellationRequested();
                if (!polygon.IsValid || polygon.IsEmpty)
                {
                    skipped++;
                    continue;
                }
                if (polygon.NumPoints > geometryPolicy.MaximumComponentCoordinates)
                    throw new ServiceLimitException($"Ocean stitching produced a connected water region with {polygon.NumPoints} points (limit {geometryPolicy.MaximumComponentCoordinates}). Select a smaller coastal area.");

                // Provenance belongs to the emitted part, not to the whole
                // envelope group. A nested island can therefore retain its own
                // contributor while a genuine multi-contributor merge has no
                // arbitrary provider id.
                var contributors = groupContributors.Length == 1
                    ? new HashSet<ContributorKey>(groupContributors)
                    : ContributorsFor(polygon);
                var details = contributors.Select(key => contributorInfo[key]).ToArray();
                var singleContributor = details.Length == 1;
                if (details.Length == 0) unattributedParts++;
                var oceanId = singleContributor ? details[0].Id : NoProviderId;
                var oceanTags = details.Length > 0 && details.All(detail => TagsEqual(detail.Tags, details[0].Tags))
                    ? new Dictionary<string, string?>(details[0].Tags, StringComparer.Ordinal)
                    : new Dictionary<string, string?>(StringComparer.Ordinal);
                var sourceType = singleContributor ? "tile" : "tile-stitched";
                var mapped = ToMvtPolygon(polygon);
                var outer = new List<LinearRing> { new(mapped.Exterior) };
                var inner = mapped.Interiors.Select(ring => new LinearRing(ring)).ToList();
                var areaCoordinates = outer.Sum(ring => ring.Points.Count) + inner.Sum(ring => ring.Points.Count);
                if (coordinates + areaCoordinates > remainingCoordinates)
                    throw new ServiceLimitException($"Ocean output exceeds the remaining coordinate budget ({existingCoordinates + coordinates + areaCoordinates} > {policy.MaximumOsmCoordinates} points). Select a smaller coastal area.");
                if (features >= remainingFeatures)
                    throw new ServiceLimitException($"Ocean output exceeds the remaining feature budget ({existingFeatures + features + 1} > {policy.MaximumOsmElements} features). Select a smaller coastal area.");
                coordinates += areaCoordinates;
                areas.Add(new OsmAreaFeature(oceanId, outer, inner, oceanTags) { SourceType = sourceType });
                features++;
            }
        }
        if (stitchedGroups > 0)
            notes.Add($"Stitched {stitchedGroups} ocean fragment group(s) into single connected region(s) with bounded unions.");
        if (multiFragmentGroups > stitchedGroups)
            notes.Add($"Processed {multiFragmentGroups - stitchedGroups} multi-fragment ocean group(s) that remained separate parts.");
        if (unattributedParts > 0)
            notes.Add($"Omitted provider identity for {unattributedParts} ocean output part(s) whose contributors could not be determined.");
        if (skipped > 0 && fragments.Count > 0)
            notes.Add($"Skipped {skipped} invalid ocean fragment(s); no replacement topology was invented.");
        return new OceanMapResult(coordinates, features, areas);
    }

    private static bool FiniteCoordinates(Geometry geometry) =>
        geometry.Coordinates.All(point => double.IsFinite(point.X) && double.IsFinite(point.Y));

    private static string? MapHighway(string? cls, bool ramp)
    {
        if (cls is null || !RoadClasses.Contains(cls)) return null;
        var highway = cls == "minor" ? "residential" : cls;
        if (ramp && LinkClasses.Contains(cls)) highway += "_link";
        return highway;
    }

    private static string? MapRailway(string? cls, string? subclass)
    {
        // Fixtures show rail as class=rail+subclass=rail and light rail/tram/subway
        // as class=transit+subclass. Subway is dropped (decision).
        if (cls == "rail") return subclass is null ? "rail" : RailSubclasses.Contains(subclass) ? subclass : null;
        if (cls == "transit" && subclass is not null && RailSubclasses.Contains(subclass)) return subclass;
        return null;
    }

    private static void AddPolygonCandidates(List<PolygonCandidate> candidates, string category, long id,
        Dictionary<string, string?> tags, OsmTileData tile, MvtLayer layer, MvtFeature feature,
        int featureOrdinal, CancellationToken token)
    {
        var contributor = new ContributorKey(tile.Zoom, tile.X, tile.Y, layer.Name ?? string.Empty, featureOrdinal);
        foreach (var polygon in feature.Polygons)
        {
            token.ThrowIfCancellationRequested();
            var exterior = ConvertRing(tile, layer, polygon.Exterior);
            var interiors = polygon.Interiors.Select(r => ConvertRing(tile, layer, r)).ToList();
            candidates.Add(new PolygonCandidate(category, id, tags, contributor, new MvtPolygon(exterior, interiors)));
        }
    }

    private static void AddLine(Dictionary<(string, long), LineGroup> groups, (string, long) key, long id,
        Dictionary<string, string?> tags, OsmTileData tile, MvtLayer layer, MvtFeature feature,
        BoundingBox2D studyBox, List<string> notes, ISet<string> unavailableCategories, CancellationToken token)
    {
        var parts = new List<List<Coordinate2D>>();
        foreach (var part in feature.Lines)
        {
            token.ThrowIfCancellationRequested();
            List<Coordinate2D> converted;
            try { converted = ConvertRing(tile, layer, part); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or OverflowException)
            {
                NoteLineClipFailure(notes, unavailableCategories, key.Item1, id);
                continue;
            }
            if (converted.Count < 2 || converted.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y)))
            {
                NoteLineClipFailure(notes, unavailableCategories, key.Item1, id);
                continue;
            }
            parts.Add(converted);
        }
        if (parts.Count == 0) return;
        var envelope = new Envelope();
        foreach (var part in parts)
        foreach (var point in part)
            envelope.ExpandToInclude(point.X, point.Y);
        if (!groups.TryGetValue(key, out var group))
            groups[key] = group = new LineGroup { Id = id };
        if (group.Parts.Count == 0) foreach (var (k, v) in tags) group.Tags[k] = v;
        group.AnyHit |= Intersects(envelope.MinX, envelope.MinY, envelope.MaxX, envelope.MaxY, studyBox);
        group.Parts.AddRange(parts);
        for (var i = 0; i < parts.Count; i++) group.PartTiles.Add((tile.X, tile.Y));
    }

    private static List<Coordinate2D> ConvertRing(OsmTileData tile, MvtLayer layer, List<Coordinate2D> ring)
    {
        var converted = new List<Coordinate2D>(ring.Count);
        foreach (var point in ring)
            converted.Add(TileMath.TileToLonLat(tile.X, tile.Y, tile.Zoom, point.X, point.Y, layer.Extent));
        return converted;
    }

    private static bool Intersects(double minX, double minY, double maxX, double maxY, BoundingBox2D box) =>
        maxX >= box.MinX && minX <= box.MaxX && maxY >= box.MinY && minY <= box.MaxY;

    // Envelope test on the raw line parts, same approximation AddLine uses
    // for its any-hit flag; only in-box exclusions are worth reporting.
    private static bool LineIntersectsBox(MvtFeature feature, OsmTileData tile, MvtLayer layer, BoundingBox2D box)
    {
        var envelope = new Envelope();
        foreach (var part in feature.Lines)
        foreach (var point in part)
        {
            var lonLat = TileMath.TileToLonLat(tile.X, tile.Y, tile.Zoom, point.X, point.Y, layer.Extent);
            envelope.ExpandToInclude(lonLat.X, lonLat.Y);
        }
        return !envelope.IsNull && Intersects(envelope.MinX, envelope.MinY, envelope.MaxX, envelope.MaxY, box);
    }

    private static readonly GeometryFactory Factory = new();

    // Degrees, roughly a millimetre: breaks vertex contact between an inner
    // ring and its shell without visibly changing the footprint.
    private const double TouchEpsilon = 1e-8;
    private const double TouchingRepairRelativeTolerance = 0.02;
    private const string TouchingRepairRejectedNote =
        "One or more touching inner boundaries could not be repaired without changing topology or exceeding geometry-preservation limits; " +
        "original geometry was retained for validation.";

    private static void NoteTouchingRepairRejected(List<string> notes)
    {
        if (!notes.Contains(TouchingRepairRejectedNote)) notes.Add(TouchingRepairRejectedNote);
    }

    private static List<Polygon> UnionPolygons(List<Polygon> polygons, List<string> notes)
    {
        // Only polygons whose envelopes interact can change one another in a
        // union; disjoint clusters concatenate exactly. Clustering first keeps
        // large multi-part features out of one big topology call.
        var united = new List<Polygon>();
        foreach (var cluster in ClusterByEnvelope(polygons))
        {
            if (cluster.Count == 1) united.Add(cluster[0]);
            else united.AddRange(UnionCluster(cluster, notes));
        }
        return united;
    }

    /// <summary>
    /// Tile clipping can leave an inner ring outside every outer ring (the
    /// decoder classifies rings by their first point), and provider data can
    /// carry inner rings whose boundary touches the outer ring — degenerate
    /// slivers or courtyards open to the outside. NTS accepts both, but the
    /// output builder's planar Brep formation rejects them, skipping the
    /// feature. Failing features are rebuilt here: each inner ring goes to its
    /// smallest covering shell, rings outside every shell become standalone
    /// parts, and rings touching their shell are shrunk by about a
    /// millimetre: NTS accepts the shared vertices, but the output builder's
    /// planar Brep formation rejects them. Ownership is established before
    /// degenerate-hole omission so a narrow orphan remains a standalone part.
    /// Valid holes that collapse at the same tolerance are omitted as
    /// degenerate slivers; real courtyards keep their area and the outer
    /// footprint survives. Splits and new holes are rejected. Larger area or
    /// perimeter changes must also pass a re-expansion residual check; failures
    /// retain the original geometry for the normal diagnostic.
    /// </summary>
    private static List<MvtPolygon> RepairInnerRings(List<MvtPolygon> polygons, List<string> notes, out bool wasRepaired)
    {
        wasRepaired = false;
        if (polygons.All(p => p.Interiors.Count == 0)) return polygons;
        var shells = polygons.Select(p => Factory.CreatePolygon(
            p.Exterior.Select(c => new Coordinate(c.X, c.Y)).ToArray())).ToList();
        var shellEnvelopes = shells.Select(s => s.EnvelopeInternal).ToList();
        var orphans = new List<Polygon>();
        var degenerateRings = new HashSet<List<Coordinate2D>>();
        var touching = false;
        bool CollapsesAtRepairTolerance(Polygon hole)
        {
            if (hole.IsEmpty) return true;
            // The output transform removes very short segments. Only valid
            // holes that disappear at this scale are safe to omit; invalid
            // holes continue through the established repair/error path.
            if (!hole.IsValid) return false;
            try { return hole.Buffer(-TouchEpsilon).IsEmpty; }
            catch (TopologyException) { return false; }
        }
        for (var p = 0; p < polygons.Count; p++)
        foreach (var ring in polygons[p].Interiors)
        {
            var hole = Factory.CreatePolygon(ring.Select(c => new Coordinate(c.X, c.Y)).ToArray());
            var envelope = hole.EnvelopeInternal;
            // Ownership comes first: a narrow ring outside every shell is a
            // standalone footprint, not a degenerate hole to omit.
            var coveredBy = -1;
            // Well-classified rings are covered by their own shell; only
            // misclassified ones need the full search.
            if (EnvContains(shellEnvelopes[p], envelope) && shells[p].Covers(hole)) coveredBy = p;
            else
            {
                for (var i = 0; i < shells.Count && coveredBy < 0; i++)
                {
                    if (i == p) continue;
                    var e = shellEnvelopes[i];
                    if (e.MinX > envelope.MinX || e.MaxX < envelope.MaxX || e.MinY > envelope.MinY || e.MaxY < envelope.MaxY) continue;
                    if (shells[i].Covers(hole)) coveredBy = i;
                }
            }
            if (coveredBy < 0)
            {
                orphans.Add(hole);
                continue;
            }
            if (CollapsesAtRepairTolerance(hole))
            {
                degenerateRings.Add(ring);
                continue;
            }
            if (shells[coveredBy].ExteriorRing.Intersects(hole.ExteriorRing)) touching = true;
        }
        if (orphans.Count == 0 && !touching && degenerateRings.Count == 0) return polygons;
        // Rebuild with full owner assignment (smallest covering shell).
        var owned = shells.Select(_ => new List<NetTopologySuite.Geometries.LinearRing>()).ToList();
        foreach (var polygon in polygons)
        foreach (var ring in polygon.Interiors)
        {
            if (degenerateRings.Contains(ring)) continue;
            var hole = Factory.CreatePolygon(ring.Select(c => new Coordinate(c.X, c.Y)).ToArray());
            var envelope = hole.EnvelopeInternal;
            var owner = -1;
            for (var i = 0; i < shells.Count; i++)
            {
                var e = shellEnvelopes[i];
                if (e.MinX > envelope.MinX || e.MaxX < envelope.MaxX || e.MinY > envelope.MinY || e.MaxY < envelope.MaxY) continue;
                if (shells[i].Covers(hole) && (owner < 0 || shells[i].Area < shells[owner].Area)) owner = i;
            }
            if (owner < 0) continue;
            var holeRing = (NetTopologySuite.Geometries.LinearRing)hole.ExteriorRing;
            if (shells[owner].ExteriorRing.Intersects(holeRing))
            {
                // NTS accepts inner rings touching the outer ring at a point
                // or edge, but the output builder's planar Brep formation
                // rejects the shared vertices. Shrinking by ~1 mm breaks the
                // contact; degenerate slivers collapse and are dropped, real
                // courtyards keep their area. If erosion splits a ring,
                // creates new holes, or fails the re-expansion check, keep
                // the original feature for the normal diagnostic rather than
                // discarding any of its parts.
                List<Polygon> shrunk;
                try
                {
                    shrunk = ExtractNtsPolygons(hole.Buffer(-TouchEpsilon)).ToList();
                    if (shrunk.Count != 1 || !shrunk[0].IsValid || shrunk[0].IsEmpty ||
                        shrunk[0].NumInteriorRings != 0 || !double.IsFinite(hole.Area) || !double.IsFinite(hole.Length) ||
                        !double.IsFinite(shrunk[0].Area) || !double.IsFinite(shrunk[0].Length))
                    {
                        NoteTouchingRepairRejected(notes);
                        wasRepaired = false;
                        return polygons;
                    }
                    // Large offset changes can be legitimate for acute tiny
                    // courtyards. Re-expanding the result distinguishes those
                    // from a lobe that disappeared: the original must be
                    // restored apart from a small symmetric-difference residual.
                    var areaChange = Math.Abs(hole.Area - shrunk[0].Area) / Math.Max(hole.Area, 1e-30);
                    var perimeterChange = Math.Abs(hole.Length - shrunk[0].Length) / Math.Max(hole.Length, 1e-30);
                    if (areaChange > TouchingRepairRelativeTolerance || perimeterChange > TouchingRepairRelativeTolerance)
                    {
                        var restored = shrunk[0].Buffer(TouchEpsilon);
                        var residual = hole.Difference(restored).Area + restored.Difference(hole).Area;
                        if (!restored.IsValid || !double.IsFinite(residual) ||
                            residual > Math.Max(1e-12, hole.Area * TouchingRepairRelativeTolerance))
                        {
                            NoteTouchingRepairRejected(notes);
                            wasRepaired = false;
                            return polygons;
                        }
                    }
                }
                catch (Exception ex) when (ex is TopologyException or ArgumentException)
                {
                    NoteTouchingRepairRejected(notes);
                    wasRepaired = false;
                    return polygons;
                }
                holeRing = (NetTopologySuite.Geometries.LinearRing)shrunk[0].ExteriorRing;
            }
            owned[owner].Add(holeRing);
        }
        wasRepaired = true;
        var rebuilt = new List<Polygon>();
        for (var i = 0; i < shells.Count; i++)
            rebuilt.Add(owned[i].Count == 0
                ? shells[i]
                : Factory.CreatePolygon((NetTopologySuite.Geometries.LinearRing)shells[i].ExteriorRing, owned[i].ToArray()));
        var orphanSet = new HashSet<Polygon>(orphans);
        rebuilt.AddRange(orphans);
        // Only clusters containing an orphan ring need re-unioning; envelope
        // clustering keeps every shell the repair could touch in the cluster.
        var result = new List<Polygon>();
        foreach (var cluster in ClusterByEnvelope(rebuilt))
        {
            if (cluster.Any(orphanSet.Contains)) result.AddRange(UnionCluster(cluster, notes));
            else result.AddRange(cluster);
        }
        return result.Select(ToMvtPolygon).ToList();
    }

    private static List<List<Polygon>> ClusterByEnvelope(List<Polygon> polygons)
    {
        var parents = Enumerable.Range(0, polygons.Count).ToArray();
        int Find(int value)
        {
            while (parents[value] != value) { parents[value] = parents[parents[value]]; value = parents[value]; }
            return value;
        }
        var index = new STRtree<int>();
        for (var i = 0; i < polygons.Count; i++) index.Insert(polygons[i].EnvelopeInternal, i);
        index.Build();
        for (var i = 0; i < polygons.Count; i++)
            foreach (var other in index.Query(polygons[i].EnvelopeInternal))
                if (other > i) parents[Find(i)] = Find(other);
        return polygons.Select((polygon, i) => (polygon, Root: Find(i)))
            .GroupBy(x => x.Root).Select(g => g.Select(x => x.polygon).ToList()).ToList();
    }

    private static bool EnvContains(Envelope outer, Envelope inner) =>
        outer.MinX <= inner.MinX && outer.MaxX >= inner.MaxX && outer.MinY <= inner.MinY && outer.MaxY >= inner.MaxY;

    private static List<Polygon> UnionCluster(List<Polygon> cluster, List<string> notes)
    {
        try
        {
            return ExtractNtsPolygons(UnaryUnionOp.Union(cluster)).ToList();
        }
        catch (TopologyException)
        {
            // Tile clipping can leave self-intersecting rings that the classic
            // overlay engine rejects. Repair invalid rings with a zero buffer
            // and retry once; if the union still fails, keep the repaired
            // fragments whole instead of failing the load, and say so.
            var repaired = cluster.SelectMany(p => p.IsValid
                ? new[] { p }
                : ExtractNtsPolygons(p.Buffer(0))).ToList();
            try
            {
                return ExtractNtsPolygons(UnaryUnionOp.Union(repaired)).ToList();
            }
            catch (TopologyException)
            {
                notes.Add("Some OSM footprints could not be unioned after invalid tile geometry; their parts may overlap.");
                return repaired;
            }
        }
    }

    private static IEnumerable<Polygon> ExtractNtsPolygons(Geometry geometry)
    {
        if (geometry is Polygon polygon)
        {
            // Clipping can yield empty polygons (a feature that only touches
            // the box boundary); they carry no footprint and would reach the
            // output builder as empty rings.
            if (!polygon.IsEmpty) yield return polygon;
        }
        else if (geometry is GeometryCollection collection)
            for (var i = 0; i < collection.NumGeometries; i++)
                foreach (var p in ExtractNtsPolygons(collection.GetGeometryN(i)))
                    yield return p;
    }

    private static MvtPolygon ToMvtPolygon(Polygon poly)
    {
        var exterior = poly.ExteriorRing.Coordinates.Select(c => new Coordinate2D(c.X, c.Y)).ToList();
        var interiors = Enumerable.Range(0, poly.NumInteriorRings)
            .Select(i => poly.GetInteriorRingN(i).Coordinates.Select(c => new Coordinate2D(c.X, c.Y)).ToList())
            .ToList();
        return new MvtPolygon(exterior, interiors);
    }

    private static Polygon ToNtsPolygon(MvtPolygon polygon)
    {
        var shell = Factory.CreateLinearRing(polygon.Exterior.Select(p => new Coordinate(p.X, p.Y)).ToArray());
        var holes = polygon.Interiors
            .Select(r => Factory.CreateLinearRing(r.Select(p => new Coordinate(p.X, p.Y)).ToArray()))
            .ToArray();
        return Factory.CreatePolygon(shell, holes);
    }

    private static bool TagsEqual(Dictionary<string, string?> a, Dictionary<string, string?> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (k, v) in a)
            if (!b.TryGetValue(k, out var other) || other != v) return false;
        return true;
    }

    private static bool PositiveAreaOverlap(Polygon a, Polygon b)
    {
        // Interior-interior intersection of dimension 2 means the copies share
        // area, not just a boundary touch. Relate avoids building the
        // intersection geometry; invalid rings get one zero-buffer repair.
        try { return a.Relate(b).Matches("2********"); }
        catch (TopologyException)
        {
            try { return a.Buffer(0).Relate(b.Buffer(0)).Matches("2********"); }
            catch (TopologyException) { return false; }
        }
    }

    private static bool PositiveLengthOverlap(
        NetTopologySuite.Geometries.LineString a, NetTopologySuite.Geometries.LineString b)
    {
        // Dimension-1 interior intersection: the parts share a segment, not
        // just a crossing point.
        try { return a.Relate(b).Matches("1********"); }
        catch (TopologyException) { return false; }
    }

    private static long CanonicalRingHash(List<Coordinate2D> points)
    {
        // Rotation- and orientation-invariant 64-bit hash over exact
        // coordinates, so bit-identical rings compare equal regardless of
        // start point or winding. Anchored at every occurrence of the
        // lexicographically smallest point, which keeps it linear for the
        // small rings tiles carry. Cross-tile copies are quantized
        // differently and usually differ; they go through the geometric
        // tests instead.
        var n = points.Count;
        if (n > 1 && points[0].Equals(points[n - 1])) n--;
        if (n == 0) return 0;
        var minX = double.MaxValue; var minY = double.MaxValue;
        for (var i = 0; i < n; i++)
            if (points[i].X < minX || (points[i].X == minX && points[i].Y < minY)) { minX = points[i].X; minY = points[i].Y; }
        ulong best = ulong.MaxValue;
        for (var start = 0; start < n; start++)
        {
            if (points[start].X != minX || points[start].Y != minY) continue;
            for (var orientation = 0; orientation < 2; orientation++)
            {
                ulong hash = 1469598103934665603UL;
                for (var k = 0; k < n; k++)
                {
                    var index = orientation == 0 ? (start + k) % n : (start - k + n * 2) % n;
                    var p = points[index];
                    hash = (hash ^ (ulong)p.X.GetHashCode()) * 1099511628211UL;
                    hash = (hash ^ (ulong)p.Y.GetHashCode()) * 1099511628211UL;
                }
                hash = (hash ^ (ulong)n) * 1099511628211UL;
                if (hash < best) best = hash;
            }
        }
        return best == ulong.MaxValue ? 0 : (long)best;
    }

    private static List<(string Category, long Id, Dictionary<string, string?> Tags, List<MvtPolygon> Polygons)> DedupPolygonCandidates(
        List<PolygonCandidate> candidates, List<string> notes)
    {
        var count = candidates.Count;
        var nts = new Polygon?[count];
        var hashes = new long[count];
        var areas = new double[count];
        var tree = new STRtree<int>();
        for (var i = 0; i < count; i++)
        {
            hashes[i] = CanonicalRingHash(candidates[i].Polygon.Exterior);
            try { nts[i] = ToNtsPolygon(candidates[i].Polygon); }
            catch (ArgumentException) { } // Degenerate ring: emitted raw, never deduplicated.
            if (nts[i] is not null)
            {
                areas[i] = nts[i]!.Area;
                tree.Insert(nts[i]!.EnvelopeInternal, i);
            }
        }
        tree.Build();
        var parent = Enumerable.Range(0, count).ToArray();
        int Find(int v) { while (parent[v] != v) { parent[v] = parent[parent[v]]; v = parent[v]; } return v; }
        var mergedPairs = 0;
        for (var i = 0; i < count; i++)
        {
            if (nts[i] is null) continue;
            foreach (var j in tree.Query(nts[i]!.EnvelopeInternal))
            {
                if (j <= i || nts[j] is null) continue;
                var a = candidates[i]; var b = candidates[j];
                if (a.Category != b.Category) continue;
                if (!TagsEqual(a.Tags, b.Tags)) continue;
                if (Find(i) == Find(j)) continue;
                var overlap = nts[i]!.EnvelopeInternal.Intersection(nts[j]!.EnvelopeInternal);
                if (overlap is null || overlap.Area <= 0) continue;
                if (hashes[i] == hashes[j])
                {
                    // Bit-identical rings are the same footprint by
                    // construction; no topology call needed.
                    parent[Find(i)] = Find(j);
                    mergedPairs++;
                    continue;
                }
                if (a.TileX == b.TileX && a.TileY == b.TileY)
                {
                    // The provider also delivers some footprints two or three
                    // times within one tile. Only near-complete copies may
                    // merge here; distinct neighbours that merely touch or
                    // slightly overlap must stay separate. The shared area
                    // cannot exceed the envelope overlap, so a small envelope
                    // overlap rejects the pair without a topology call.
                    var minArea = Math.Min(areas[i], areas[j]);
                    if (minArea <= 0) continue;
                    if (overlap.Area / minArea <= 0.5) continue;
                    double shared;
                    try { shared = nts[i]!.Intersection(nts[j]!).Area; }
                    catch (TopologyException)
                    {
                        try { shared = nts[i]!.Buffer(0).Intersection(nts[j]!.Buffer(0)).Area; }
                        catch (TopologyException) { continue; }
                    }
                    if (shared <= 0) continue;
                    if (shared / minArea <= 0.5) continue;
                }
                else if (!PositiveAreaOverlap(nts[i]!, nts[j]!)) continue;
                parent[Find(i)] = Find(j);
                mergedPairs++;
            }
        }
        if (mergedPairs > 0)
            notes.Add($"Reunited {mergedPairs} duplicate footprint pair(s) the provider delivered more than once.");
        var byRoot = new Dictionary<int, List<int>>();
        for (var i = 0; i < count; i++)
        {
            var root = Find(i);
            if (!byRoot.TryGetValue(root, out var members)) byRoot[root] = members = new List<int>();
            members.Add(i);
        }
        var result = new List<(string Category, long Id, Dictionary<string, string?> Tags, List<MvtPolygon> Polygons)>();
        foreach (var members in byRoot.Values)
        {
            var first = candidates[members[0]];
            var id = members.Min(m => candidates[m].Id);
            List<MvtPolygon> polygons;
            if (members.Count == 1)
            {
                polygons = new List<MvtPolygon> { first.Polygon };
            }
            else
            {
                // Merged members always carry convertible geometry (degenerate
                // candidates never enter the index), so the union is safe.
                polygons = UnionPolygons(members.Select(m => nts[m]!).ToList(), notes).Select(ToMvtPolygon).ToList();
            }
            result.Add((first.Category, id, first.Tags, polygons));
        }
        return result;
    }

    private static List<(string Category, LineGroup Group)> MergeCrossTileLineGroups(
        Dictionary<(string, long), LineGroup> groups, List<string> notes)
    {
        var keys = groups.Keys.Select(k => (Category: k.Item1, Id: k.Item2)).ToList();
        var parts = new List<(int Group, int X, int Y, Envelope Env, List<Coordinate2D> Points)>();
        for (var g = 0; g < keys.Count; g++)
        {
            var group = groups[keys[g]];
            for (var p = 0; p < group.Parts.Count; p++)
            {
                var envelope = new Envelope();
                foreach (var pt in group.Parts[p]) envelope.ExpandToInclude(pt.X, pt.Y);
                parts.Add((g, group.PartTiles[p].X, group.PartTiles[p].Y, envelope, group.Parts[p]));
            }
        }
        var parent = Enumerable.Range(0, keys.Count).ToArray();
        int Find(int v) { while (parent[v] != v) { parent[v] = parent[parent[v]]; v = parent[v]; } return v; }
        var mergedPairs = 0;
        if (parts.Count > 1)
        {
            var tree = new STRtree<int>();
            for (var i = 0; i < parts.Count; i++) tree.Insert(parts[i].Env, i);
            tree.Build();
            var ntsCache = new Dictionary<int, NetTopologySuite.Geometries.LineString>();
            NetTopologySuite.Geometries.LineString Nts(int index)
            {
                if (!ntsCache.TryGetValue(index, out var line))
                    ntsCache[index] = line = Factory.CreateLineString(
                        parts[index].Points.Select(q => new Coordinate(q.X, q.Y)).ToArray());
                return line;
            }
            for (var i = 0; i < parts.Count; i++)
            foreach (var j in tree.Query(parts[i].Env))
            {
                if (j <= i) continue;
                var a = parts[i]; var b = parts[j];
                if (a.Group == b.Group || (a.X == b.X && a.Y == b.Y)) continue;
                var keyA = keys[a.Group]; var keyB = keys[b.Group];
                if (keyA.Category != keyB.Category) continue;
                if (!TagsEqual(groups[keyA].Tags, groups[keyB].Tags)) continue;
                if (Find(a.Group) == Find(b.Group)) continue;
                var overlap = parts[i].Env.Intersection(parts[j].Env);
                if (overlap is null || (overlap.Width <= 0 && overlap.Height <= 0)) continue;
                if (!PositiveLengthOverlap(Nts(i), Nts(j))) continue;
                parent[Find(a.Group)] = Find(b.Group);
                mergedPairs++;
            }
        }
        if (mergedPairs > 0)
            notes.Add($"Reunited {mergedPairs} cross-tile line fragment pair(s) that arrived under different provider ids.");
        var byRoot = new Dictionary<int, List<int>>();
        for (var g = 0; g < keys.Count; g++)
        {
            var root = Find(g);
            if (!byRoot.TryGetValue(root, out var members)) byRoot[root] = members = new List<int>();
            members.Add(g);
        }
        var result = new List<(string Category, LineGroup Group)>();
        foreach (var members in byRoot.Values)
        {
            var first = groups[keys[members[0]]];
            var merged = new LineGroup
            {
                Id = members.Min(m => groups[keys[m]].Id),
                AnyHit = members.Any(m => groups[keys[m]].AnyHit)
            };
            foreach (var (k, v) in first.Tags) merged.Tags[k] = v;
            foreach (var m in members)
            {
                var g = groups[keys[m]];
                merged.Parts.AddRange(g.Parts);
                merged.PartTiles.AddRange(g.PartTiles);
            }
            result.Add((keys[members[0]].Category, merged));
        }
        return result;
    }

    private static Polygon BoxPolygon(BoundingBox2D box) => Factory.CreatePolygon(new[]
    {
        new Coordinate(box.MinX, box.MinY), new Coordinate(box.MaxX, box.MinY),
        new Coordinate(box.MaxX, box.MaxY), new Coordinate(box.MinX, box.MaxY),
        new Coordinate(box.MinX, box.MinY)
    });

    private static Envelope RingEnvelope(List<Coordinate2D> points)
    {
        var envelope = new Envelope();
        foreach (var p in points) envelope.ExpandToInclude(p.X, p.Y);
        return envelope;
    }

    /// <summary>
    /// Clips area features to the study box (decision: everything is cut to the
    /// selected area). Features fully inside keep their rings untouched;
    /// crossing features pay one overlay intersection, with the same repair
    /// path as the fragment union for invalid input.
    /// </summary>
    private static List<MvtPolygon> ClipPolygonsToBox(List<MvtPolygon> polygons, BoundingBox2D box, List<string> notes)
    {
        var boxEnvelope = new Envelope(box.MinX, box.MaxX, box.MinY, box.MaxY);
        Polygon? clip = null;
        var result = new List<MvtPolygon>();
        foreach (var polygon in polygons)
        {
            var envelope = RingEnvelope(polygon.Exterior);
            if (EnvContains(boxEnvelope, envelope)) { result.Add(polygon); continue; }
            if (!boxEnvelope.Intersects(envelope)) continue;
            clip ??= BoxPolygon(box);
            Polygon nts;
            try { nts = ToNtsPolygon(polygon); }
            catch (ArgumentException)
            {
                // Degenerate rings (fewer than three points) cannot form a
                // polygon; leave them out honestly instead of crashing.
                notes.Add("A feature could not be clipped to the study area and was left out.");
                continue;
            }
            Geometry clipped;
            try { clipped = nts.Intersection(clip); }
            catch (TopologyException)
            {
                var repaired = nts.IsValid ? nts : nts.Buffer(0);
                try { clipped = repaired.Intersection(clip); }
                catch (TopologyException)
                {
                    notes.Add("A feature could not be clipped to the study area and was left out.");
                    continue;
                }
            }
            foreach (var part in ExtractNtsPolygons(clipped)) result.Add(ToMvtPolygon(part));
        }
        return result;
    }

    private static IEnumerable<List<Coordinate2D>> ClipLineToBox(List<Coordinate2D> points, BoundingBox2D box,
        List<string> notes, ISet<string> unavailableCategories, string category, long id)
    {
        if (points.Count < 2 || points.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y)))
        {
            NoteLineClipFailure(notes, unavailableCategories, category, id);
            yield break;
        }
        var envelope = RingEnvelope(points);
        var boxEnvelope = new Envelope(box.MinX, box.MaxX, box.MinY, box.MaxY);
        if (EnvContains(boxEnvelope, envelope)) { yield return points; yield break; }
        if (!boxEnvelope.Intersects(envelope)) yield break;
        Geometry clipped;
        try
        {
            var line = Factory.CreateLineString(points.Select(p => new Coordinate(p.X, p.Y)).ToArray());
            clipped = line.Intersection(BoxPolygon(box));
        }
        catch (Exception ex) when (ex is ArgumentException or TopologyException)
        {
            NoteLineClipFailure(notes, unavailableCategories, category, id);
            yield break;
        }
        foreach (var part in ExtractLines(clipped))
            if (part.Count >= 2) yield return part;
    }

    private static void NoteLineClipFailure(List<string> notes, ISet<string> unavailableCategories,
        string category, long id)
    {
        notes.Add($"Skipped {category} tile/{id}: the centerline was invalid or could not be clipped to the study area.");
        unavailableCategories.Add(category);
    }

    private static IEnumerable<List<Coordinate2D>> ExtractLines(Geometry geometry)
    {
        if (geometry is NetTopologySuite.Geometries.LineString line)
            yield return line.Coordinates.Select(c => new Coordinate2D(c.X, c.Y)).ToList();
        else if (geometry is GeometryCollection collection)
            for (var i = 0; i < collection.NumGeometries; i++)
                foreach (var part in ExtractLines(collection.GetGeometryN(i)))
                    yield return part;
    }

    private static IEnumerable<List<Coordinate2D>> MergeLines(List<List<Coordinate2D>> parts)
    {
        var merger = new LineMerger();
        foreach (var part in parts)
        {
            if (part.Count < 2) continue;
            merger.Add(Factory.CreateLineString(part.Select(p => new Coordinate(p.X, p.Y)).ToArray()));
        }
        foreach (var line in merger.GetMergedLineStrings())
        {
            var points = line.Coordinates.Select(c => new Coordinate2D(c.X, c.Y)).ToList();
            if (points.Count >= 2) yield return points;
        }
    }

    private static string? Tag(Dictionary<string, object?> tags, string key) =>
        tags.TryGetValue(key, out var value) ? value as string : null;

    private static bool Truthy(Dictionary<string, object?> tags, string key)
    {
        if (!tags.TryGetValue(key, out var value) || value is null) return false;
        return value switch
        {
            bool b => b,
            string s => s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1" || s.Equals("yes", StringComparison.OrdinalIgnoreCase),
            IConvertible c => Convert.ToDouble(c, CultureInfo.InvariantCulture) != 0,
            _ => false
        };
    }

    private static double Number(Dictionary<string, object?> tags, string key)
    {
        if (!tags.TryGetValue(key, out var value) || value is null) return 0;
        try { return Convert.ToDouble(value, CultureInfo.InvariantCulture); }
        catch (Exception ex) when (ex is FormatException or InvalidCastException) { return 0; }
    }
}
