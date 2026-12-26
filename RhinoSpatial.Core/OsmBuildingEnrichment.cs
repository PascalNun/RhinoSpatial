using System.Globalization;
using System.Text.Json;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;

namespace RhinoSpatial.Core;

/// <summary>One OSM way returned by the attribute enrichment query.</summary>
public sealed record OsmEnrichmentWay(long Id, IReadOnlyList<Coordinate2D> Geometry, Dictionary<string, string?> Tags);

/// <summary>Best geometric match between a tile footprint and an OSM way.</summary>
public sealed record OsmEnrichmentMatch(long WayId, double Coverage, Dictionary<string, string?> Tags);

/// <summary>
/// Matches tile footprints to full-tag OSM ways and applies the attributes the
/// tile schema drops. Pure functions; the HTTP query lives in OsmEnrichmentClient.
/// Matching is geometric because tile feature ids are provider batch labels,
/// not OSM ids (measured 2026-12-23: 893 of 895 ways in the Frankfurter probe
/// box matched a footprint, 892 at coverage above 0.9).
/// </summary>
public static class OsmBuildingEnrichment
{
    public const string DefaultEndpoint = "https://overpass-api.de/api/interpreter";

    /// <summary>Hard budget for the optional enrichment request.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);

    internal const int MaxResponseBytes = 32 * 1024 * 1024;

    /// <summary>
    /// Overpass QL for the building ways of the box, with full tags and
    /// geometry. building:part ways are included because underground structures
    /// (station concourses) often carry only building:part, no building tag.
    /// </summary>
    public static string BuildQuery(BoundingBox2D box)
    {
        box = OsmLongitudeInterval.Normalize(box);
        string F(double value) => value.ToString("R", CultureInfo.InvariantCulture);
        // Overpass bbox order is south,west,north,east.
        var bbox = string.Join(",", F(box.MinY), F(box.MinX), F(box.MaxY), F(box.MaxX));
        return $"[out:json][timeout:25];(way[\"building\"]({bbox});way[\"building:part\"]({bbox}););out tags geom;";
    }

    public static List<OsmEnrichmentWay> ParseResponse(string json)
    {
        var ways = new List<OsmEnrichmentWay>();
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The enrichment response has no elements array.");
        foreach (var element in elements.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object) continue;
            if (!element.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                type.GetString() != "way") continue;
            if (!element.TryGetProperty("geometry", out var geometry) || geometry.ValueKind != JsonValueKind.Array) continue;
            var points = new List<Coordinate2D>();
            var usable = true;
            foreach (var point in geometry.EnumerateArray())
            {
                if (!point.TryGetProperty("lon", out var lon) || lon.ValueKind != JsonValueKind.Number ||
                    !point.TryGetProperty("lat", out var lat) || lat.ValueKind != JsonValueKind.Number)
                { usable = false; break; }
                points.Add(new Coordinate2D(lon.GetDouble(), lat.GetDouble()));
            }
            if (!usable || points.Count < 4) continue;
            var tags = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (element.TryGetProperty("tags", out var tagsElement) && tagsElement.ValueKind == JsonValueKind.Object)
                foreach (var tag in tagsElement.EnumerateObject())
                    tags[tag.Name] = tag.Value.ValueKind == JsonValueKind.String ? tag.Value.GetString() : tag.Value.GetRawText();
            var id = element.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.Number &&
                idElement.TryGetInt64(out var parsedId) ? parsedId : 0;
            ways.Add(new OsmEnrichmentWay(id, points, tags));
        }
        return ways;
    }

    /// <summary>
    /// One match entry per footprint (null when no way covers it). A way matches
    /// when their intersection covers more than the requested fraction of the
    /// smaller of the two; the best coverage wins, ties prefer the more specific
    /// (smaller) way, then the lower way id, so the result is deterministic.
    /// Cached fallback uses a higher fraction to avoid weak geometric guesses.
    /// </summary>
    public static List<OsmEnrichmentMatch?> MatchFootprints(IReadOnlyList<OsmAreaFeature> footprints,
        IReadOnlyList<OsmEnrichmentWay> ways, CancellationToken token = default, double minCoverage = 0.5)
    {
        if (double.IsNaN(minCoverage) || minCoverage < 0 || minCoverage > 1)
            throw new ArgumentOutOfRangeException(nameof(minCoverage));
        var matches = new List<OsmEnrichmentMatch?>(footprints.Count);
        if (footprints.Count == 0) return matches;
        var factory = new GeometryFactory();
        var wayPolygons = new List<(OsmEnrichmentWay Way, Polygon Polygon, double Area)>();
        foreach (var way in ways)
        {
            token.ThrowIfCancellationRequested();
            var polygon = WayPolygon(factory, way);
            if (polygon is null || polygon.Area <= 0) continue;
            wayPolygons.Add((way, polygon, polygon.Area));
        }
        var tree = new STRtree<int>();
        for (var i = 0; i < wayPolygons.Count; i++) tree.Insert(wayPolygons[i].Polygon.EnvelopeInternal, i);
        tree.Build();

        foreach (var footprint in footprints)
        {
            token.ThrowIfCancellationRequested();
            OsmEnrichmentMatch? best = null;
            var bestArea = 0.0;
            var polygon = FootprintPolygon(factory, footprint);
            if (polygon is not null && polygon.Area > 0)
            {
                foreach (var index in tree.Query(polygon.EnvelopeInternal))
                {
                    var (way, wayPolygon, wayArea) = wayPolygons[index];
                    double intersection;
                    try { intersection = polygon.Intersection(wayPolygon).Area; }
                    catch (Exception) { continue; }
                    if (intersection <= 0) continue;
                    var coverage = intersection / Math.Min(polygon.Area, wayArea);
                    if (coverage <= minCoverage) continue;
                    if (best is null || coverage > best.Coverage ||
                        (coverage == best.Coverage && (wayArea < bestArea || (wayArea == bestArea && way.Id < best.WayId))))
                    {
                        best = new OsmEnrichmentMatch(way.Id, coverage, way.Tags);
                        bestArea = wayArea;
                    }
                }
            }
            matches.Add(best);
        }
        return matches;
    }

    /// <summary>
    /// Applies the matched attributes: footprints whose best-matched way lies
    /// below grade (negative layer or level) are filtered out, explicit
    /// height/min_height tags override the tile-rendered values, and mapped roof
    /// levels raise the height on top of the tile value (the provider ignores
    /// roof:levels, measured 2026-12-24). Returns the dataset with the status
    /// note extended; unmatched footprints stay untouched.
    /// </summary>
    public static OsmDataSet Apply(OsmDataSet data, IReadOnlyList<OsmEnrichmentMatch?> matches,
        out int filteredUnderground, out int overriddenHeights, out int roofRaised, string? enrichmentLabel = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(matches);
        filteredUnderground = 0;
        overriddenHeights = 0;
        roofRaised = 0;
        if (data.Buildings.Count == 0) return data;
        if (matches.Count != data.Buildings.Count)
            throw new ArgumentException("One match entry per building is required.", nameof(matches));

        var buildings = new List<OsmAreaFeature>(data.Buildings.Count);
        for (var i = 0; i < data.Buildings.Count; i++)
        {
            var feature = data.Buildings[i];
            var match = matches[i];
            if (match is null) { buildings.Add(feature); continue; }
            if (IsUnderground(match.Tags))
            {
                filteredUnderground++;
                continue;
            }
            // Height overrides take single values only; lists are ambiguous.
            var heights = TagNumbers(match.Tags, "height");
            var minHeights = TagNumbers(match.Tags, "min_height");
            var height = heights.Length == 1 ? heights[0] : 0;
            var minHeight = minHeights.Length == 1 ? minHeights[0] : 0;
            // Roof floors add height on top of the tile-rendered value: 3 m per
            // roof level, the common convention. Explicit height wins (it usually
            // already includes the roof); roofs need mapped building levels, and
            // the feature needs a tile height to raise.
            var levels = TagNumbers(match.Tags, "building:levels");
            var roofLevels = TagNumbers(match.Tags, "roof:levels");
            var roofRaise = height <= 0 && levels.Length == 1 && levels[0] > 0
                && roofLevels.Length == 1 && roofLevels[0] > 0 ? roofLevels[0] * 3.0 : 0;

            var tags = new Dictionary<string, string?>(feature.Tags, StringComparer.Ordinal);
            var changed = false;
            if (height > 0)
            {
                tags["height"] = height.ToString(CultureInfo.InvariantCulture);
                overriddenHeights++;
                changed = true;
            }
            if (minHeight > 0)
            {
                tags["min_height"] = minHeight.ToString(CultureInfo.InvariantCulture);
                if (height <= 0) overriddenHeights++;
                changed = true;
            }
            if (roofRaise > 0)
            {
                var baseHeight = TagNumbers(feature.Tags, "height");
                if (baseHeight.Length == 1 && baseHeight[0] > 0)
                {
                    tags["height"] = (baseHeight[0] + roofRaise).ToString(CultureInfo.InvariantCulture);
                    roofRaised++;
                    changed = true;
                }
            }
            buildings.Add(changed ? feature with { Tags = tags } : feature);
        }

        var notes = new List<string>();
        if (filteredUnderground > 0) notes.Add($"filtered {filteredUnderground} underground building(s)");
        if (overriddenHeights > 0) notes.Add($"overrode {overriddenHeights} height value(s) from explicit OSM tags");
        if (roofRaised > 0) notes.Add($"raised {roofRaised} building(s) by their mapped roof levels");
        var label = string.IsNullOrWhiteSpace(enrichmentLabel) ? "OSM attribute enrichment" : enrichmentLabel;
        var enrichmentNote = notes.Count == 0 ? "" : $"{label}: {string.Join(", ", notes)}.";
        var statusNote = string.IsNullOrWhiteSpace(enrichmentNote) ? data.StatusNote
            : string.IsNullOrWhiteSpace(data.StatusNote) ? enrichmentNote
            : $"{data.StatusNote} {enrichmentNote}";
        return data with { Buildings = buildings, StatusNote = statusNote };
    }

    /// <summary>Below grade when any parseable layer or level number is negative.</summary>
    private static bool IsUnderground(IReadOnlyDictionary<string, string?> tags) =>
        TagNumbers(tags, "layer").Any(v => v < 0) || TagNumbers(tags, "level").Any(v => v < 0);

    // Semicolon lists occur in real tags (level="-2;-1"); every parseable part
    // counts. Units and other values are skipped.
    private static double[] TagNumbers(IReadOnlyDictionary<string, string?> tags, string key)
    {
        if (!tags.TryGetValue(key, out var text) || text is null) return Array.Empty<double>();
        var values = new List<double>();
        foreach (var part in text.Split(';'))
            if (double.TryParse(part.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                values.Add(value);
        return values.ToArray();
    }

    private static Polygon? WayPolygon(GeometryFactory factory, OsmEnrichmentWay way)
    {
        try
        {
            var ring = factory.CreateLinearRing(way.Geometry.Select(p => new Coordinate(p.X, p.Y)).ToArray());
            var polygon = factory.CreatePolygon(ring);
            return polygon.IsValid ? polygon : LargestPolygon(polygon.Buffer(0));
        }
        catch (Exception) { return null; }
    }

    private static Polygon? FootprintPolygon(GeometryFactory factory, OsmAreaFeature feature)
    {
        try
        {
            var shell = factory.CreateLinearRing(feature.OuterRings[0].Points.Select(p => new Coordinate(p.X, p.Y)).ToArray());
            var holes = feature.InnerRings
                .Select(r => factory.CreateLinearRing(r.Points.Select(p => new Coordinate(p.X, p.Y)).ToArray()))
                .ToArray();
            var polygon = factory.CreatePolygon(shell, holes);
            return polygon.IsValid ? polygon : LargestPolygon(polygon.Buffer(0));
        }
        catch (Exception) { return null; }
    }

    // buffer(0) can return a multi-polygon; the largest part carries the match.
    private static Polygon? LargestPolygon(Geometry geometry)
    {
        Polygon? best = null;
        var bestArea = 0.0;
        void Consider(Geometry candidate)
        {
            if (candidate is Polygon polygon)
            {
                if (polygon.Area > bestArea) { best = polygon; bestArea = polygon.Area; }
            }
            else if (candidate is GeometryCollection collection)
            {
                foreach (var part in collection.Geometries) Consider(part);
            }
        }
        Consider(geometry);
        return best;
    }
}
