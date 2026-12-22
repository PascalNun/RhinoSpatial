using System.Globalization;
using NetTopologySuite.Geometries;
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
/// builder consumes. Tile features are clipped per tile, so fragments of one
/// source feature arrive once per intersecting tile: polygon fragments are
/// unioned back into full footprints, line fragments and parts are merged with
/// LineMerger. Features are included whole when any fragment intersects the
/// study box (no clipping), matching the Overpass path. Category decisions
/// follow docs/technical/OSM_VECTOR_TILES.md.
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

    private sealed class PolygonGroup
    {
        internal long Id;
        internal bool AnyHit;
        internal readonly Dictionary<string, string?> Tags = new(StringComparer.Ordinal);
        internal readonly List<List<MvtPolygon>> Fragments = new();
    }

    private sealed class LineGroup
    {
        internal long Id;
        internal bool AnyHit;
        internal readonly Dictionary<string, string?> Tags = new(StringComparer.Ordinal);
        internal readonly List<List<Coordinate2D>> Parts = new();
    }

    public static OsmDataSet Map(OsmTileLoadResult load, OsmTileMapOptions options,
        ServiceRequestPolicy? policy = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(load);
        ArgumentNullException.ThrowIfNull(options);
        policy ??= new ServiceRequestPolicy();
        var parseTimer = System.Diagnostics.Stopwatch.StartNew();
        var polygonGroups = new Dictionary<(string Category, long Id), PolygonGroup>();
        var lineGroups = new Dictionary<(string Category, long Id), LineGroup>();
        var syntheticId = long.MinValue;

        foreach (var tile in load.Tiles)
        foreach (var layer in tile.Layers)
        foreach (var feature in layer.Features)
        {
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
                AddPolygon(polygonGroups, ("building", id), id, tags, tile, layer, feature, options.BoundingBox4326, token);
            }
            else if (layer.Name == "transportation" && feature.Type == MvtGeometryType.Line)
            {
                var highway = MapHighway(cls, Truthy(feature.Tags, "ramp"));
                if (highway is not null && options.IncludeRoads)
                {
                    var tags = new Dictionary<string, string?>(StringComparer.Ordinal) { ["highway"] = highway };
                    AddLine(lineGroups, ("road", id), id, tags, tile, layer, feature, options.BoundingBox4326, token);
                }
                else
                {
                    // Road tunnels stay included (decision); rail tunnels are excluded like today.
                    var railway = MapRailway(cls, subclass);
                    if (railway is not null && options.IncludeRail && Tag(feature.Tags, "brunnel") != "tunnel")
                    {
                        var tags = new Dictionary<string, string?>(StringComparer.Ordinal) { ["railway"] = railway };
                        AddLine(lineGroups, ("rail", id), id, tags, tile, layer, feature, options.BoundingBox4326, token);
                    }
                }
            }
            else if (layer.Name == "water" && options.IncludeWater && feature.Type == MvtGeometryType.Polygon)
            {
                if (cls is null || !WaterClasses.Contains(cls)) continue;
                if (Truthy(feature.Tags, "intermittent") || Tag(feature.Tags, "brunnel") == "tunnel") continue;
                var tags = new Dictionary<string, string?>(StringComparer.Ordinal)
                    { ["natural"] = "water", ["water"] = cls };
                AddPolygon(polygonGroups, ("water", id), id, tags, tile, layer, feature, options.BoundingBox4326, token);
            }
            else if (layer.Name == "landcover" && options.IncludeGreen && feature.Type == MvtGeometryType.Polygon)
            {
                // All grass subclasses count as green (decision); wood likewise.
                if (cls is not ("grass" or "wood")) continue;
                var tags = new Dictionary<string, string?>(StringComparer.Ordinal);
                if (cls == "grass") tags["landuse"] = "grass"; else tags["natural"] = "wood";
                AddPolygon(polygonGroups, ("green", id), id, tags, tile, layer, feature, options.BoundingBox4326, token);
            }
        }

        // Groups whose fragments never intersect the study box are dropped;
        // kept groups contribute ALL their fragments, so border features are
        // reconstructed whole instead of truncated to the hitting fragments.
        foreach (var key in polygonGroups.Where(p => !p.Value.AnyHit).Select(p => p.Key).ToList())
            polygonGroups.Remove(key);
        foreach (var key in lineGroups.Where(p => !p.Value.AnyHit).Select(p => p.Key).ToList())
            lineGroups.Remove(key);

        var buildings = new List<OsmAreaFeature>();
        var water = new List<OsmAreaFeature>();
        var green = new List<OsmAreaFeature>();
        var roads = new List<OsmLinearFeature>();
        var rails = new List<OsmLinearFeature>();
        long coordinates = 0;
        var features = 0;

        foreach (var (key, group) in polygonGroups)
        {
            token.ThrowIfCancellationRequested();
            var polygons = group.Fragments.Count == 1
                ? group.Fragments[0]
                : UnionFragments(group.Fragments);
            // One feature per source id, with flat outer/inner ring lists like
            // the Overpass path; the output builder assigns holes to the
            // smallest containing shell itself.
            var outerRings = polygons.Select(p => new LinearRing(p.Exterior)).ToList();
            var innerRings = polygons.SelectMany(p => p.Interiors).Select(r => new LinearRing(r)).ToList();
            coordinates += outerRings.Sum(r => r.Points.Count) + innerRings.Sum(r => r.Points.Count);
            var area = new OsmAreaFeature(group.Id, outerRings, innerRings, group.Tags) { SourceType = "tile" };
            switch (key.Category)
            {
                case "building": buildings.Add(area); break;
                case "water": water.Add(area); break;
                case "green": green.Add(area); break;
            }
            features++;
        }

        foreach (var (key, group) in lineGroups)
        {
            token.ThrowIfCancellationRequested();
            foreach (var points in MergeLines(group.Parts))
            {
                coordinates += points.Count;
                var line = new OsmLinearFeature(group.Id, new LineString(points), group.Tags) { SourceType = "tile" };
                if (key.Category == "road") roads.Add(line); else rails.Add(line);
                features++;
            }
        }

        if (coordinates > policy.MaximumOsmCoordinates || features > policy.MaximumOsmElements)
            throw new ServiceLimitException("The combined OSM study exceeds its geometry limit. Reduce the study area.");

        return new OsmDataSet(buildings, roads, water, green, rails)
        {
            UnavailableCategories = new List<string>(),
            CachedCategories = new List<string>(),
            Metrics = load.Metrics with { ParseMilliseconds = parseTimer.ElapsedMilliseconds }
        };
    }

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

    private static void AddPolygon(Dictionary<(string, long), PolygonGroup> groups, (string, long) key, long id,
        Dictionary<string, string?> tags, OsmTileData tile, MvtLayer layer, MvtFeature feature,
        BoundingBox2D studyBox, CancellationToken token)
    {
        var converted = new List<MvtPolygon>();
        var minX = double.MaxValue; var minY = double.MaxValue;
        var maxX = double.MinValue; var maxY = double.MinValue;
        foreach (var polygon in feature.Polygons)
        {
            token.ThrowIfCancellationRequested();
            var exterior = ConvertRing(tile, layer, polygon.Exterior, ref minX, ref minY, ref maxX, ref maxY);
            var interiors = polygon.Interiors
                .Select(r => ConvertRing(tile, layer, r, ref minX, ref minY, ref maxX, ref maxY)).ToList();
            converted.Add(new MvtPolygon(exterior, interiors));
        }
        if (converted.Count == 0) return;
        if (!groups.TryGetValue(key, out var group))
            groups[key] = group = new PolygonGroup { Id = id };
        if (group.Fragments.Count == 0) foreach (var (k, v) in tags) group.Tags[k] = v;
        group.AnyHit |= Intersects(minX, minY, maxX, maxY, studyBox);
        group.Fragments.Add(converted);
    }

    private static void AddLine(Dictionary<(string, long), LineGroup> groups, (string, long) key, long id,
        Dictionary<string, string?> tags, OsmTileData tile, MvtLayer layer, MvtFeature feature,
        BoundingBox2D studyBox, CancellationToken token)
    {
        var parts = new List<List<Coordinate2D>>();
        var minX = double.MaxValue; var minY = double.MaxValue;
        var maxX = double.MinValue; var maxY = double.MinValue;
        foreach (var part in feature.Lines)
        {
            token.ThrowIfCancellationRequested();
            parts.Add(ConvertRing(tile, layer, part, ref minX, ref minY, ref maxX, ref maxY));
        }
        if (parts.Count == 0) return;
        if (!groups.TryGetValue(key, out var group))
            groups[key] = group = new LineGroup { Id = id };
        if (group.Parts.Count == 0) foreach (var (k, v) in tags) group.Tags[k] = v;
        group.AnyHit |= Intersects(minX, minY, maxX, maxY, studyBox);
        group.Parts.AddRange(parts);
    }

    private static List<Coordinate2D> ConvertRing(OsmTileData tile, MvtLayer layer, List<Coordinate2D> ring,
        ref double minX, ref double minY, ref double maxX, ref double maxY)
    {
        var converted = new List<Coordinate2D>(ring.Count);
        foreach (var point in ring)
        {
            var lonLat = TileMath.TileToLonLat(tile.X, tile.Y, tile.Zoom, point.X, point.Y, layer.Extent);
            converted.Add(lonLat);
            minX = Math.Min(minX, lonLat.X); maxX = Math.Max(maxX, lonLat.X);
            minY = Math.Min(minY, lonLat.Y); maxY = Math.Max(maxY, lonLat.Y);
        }
        return converted;
    }

    private static bool Intersects(double minX, double minY, double maxX, double maxY, BoundingBox2D box) =>
        maxX >= box.MinX && minX <= box.MaxX && maxY >= box.MinY && minY <= box.MaxY;

    private static readonly GeometryFactory Factory = new();

    private static List<MvtPolygon> UnionFragments(List<List<MvtPolygon>> fragments)
    {
        var polygons = new List<Polygon>();
        foreach (var fragment in fragments)
        foreach (var polygon in fragment)
            polygons.Add(ToNtsPolygon(polygon));
        if (polygons.Count == 0) return new List<MvtPolygon>();
        var union = UnaryUnionOp.Union(polygons);
        return ExtractPolygons(union).ToList();
    }

    private static Polygon ToNtsPolygon(MvtPolygon polygon)
    {
        var shell = Factory.CreateLinearRing(polygon.Exterior.Select(p => new Coordinate(p.X, p.Y)).ToArray());
        var holes = polygon.Interiors
            .Select(r => Factory.CreateLinearRing(r.Select(p => new Coordinate(p.X, p.Y)).ToArray()))
            .ToArray();
        return Factory.CreatePolygon(shell, holes);
    }

    private static IEnumerable<MvtPolygon> ExtractPolygons(Geometry geometry)
    {
        if (geometry is Polygon poly)
        {
            var exterior = poly.ExteriorRing.Coordinates.Select(c => new Coordinate2D(c.X, c.Y)).ToList();
            var interiors = Enumerable.Range(0, poly.NumInteriorRings)
                .Select(i => poly.GetInteriorRingN(i).Coordinates.Select(c => new Coordinate2D(c.X, c.Y)).ToList())
                .ToList();
            yield return new MvtPolygon(exterior, interiors);
        }
        else if (geometry is GeometryCollection collection)
        {
            for (var i = 0; i < collection.NumGeometries; i++)
                foreach (var p in ExtractPolygons(collection.GetGeometryN(i)))
                    yield return p;
        }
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
