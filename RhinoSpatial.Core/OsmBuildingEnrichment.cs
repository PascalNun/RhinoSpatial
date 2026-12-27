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
    private static readonly string[] AppliedTagKeys =
        { "height", "min_height", "building:levels", "roof:levels", "layer", "level" };
    private static readonly string[] UndergroundTagKeys = { "layer", "level" };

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
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The enrichment response is not a JSON object.");
        if (document.RootElement.TryGetProperty("remark", out var remarkElement))
        {
            var remark = remarkElement.ValueKind == JsonValueKind.String
                ? remarkElement.GetString()
                : remarkElement.GetRawText();
            if (!string.IsNullOrWhiteSpace(remark))
                throw new InvalidDataException($"The enrichment service returned an error: {remark}");
        }
        if (!document.RootElement.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The enrichment response has no elements array.");
        foreach (var element in elements.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The enrichment response contains a non-object element.");
            if (!element.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                type.GetString() != "way") continue;
            if (!element.TryGetProperty("geometry", out var geometry)) continue;
            if (geometry.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("The enrichment response contains a non-array way geometry.");
            var points = new List<Coordinate2D>();
            foreach (var point in geometry.EnumerateArray())
            {
                if (point.ValueKind != JsonValueKind.Object ||
                    !point.TryGetProperty("lon", out var lon) || lon.ValueKind != JsonValueKind.Number ||
                    !point.TryGetProperty("lat", out var lat) || lat.ValueKind != JsonValueKind.Number)
                    throw new InvalidDataException("The enrichment response contains an invalid geometry point.");
                double longitude, latitude;
                try { longitude = lon.GetDouble(); latitude = lat.GetDouble(); }
                catch (Exception ex) when (ex is FormatException or OverflowException)
                {
                    throw new InvalidDataException("The enrichment response contains an invalid coordinate number.", ex);
                }
                if (!double.IsFinite(longitude) || !double.IsFinite(latitude) ||
                    longitude < -180.0 || longitude > 180.0 || latitude < -90.0 || latitude > 90.0)
                    throw new InvalidDataException("The enrichment response contains an out-of-range coordinate.");
                points.Add(new Coordinate2D(longitude, latitude));
            }
            if (points.Count < 4) continue;
            var tags = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (element.TryGetProperty("tags", out var tagsElement))
            {
                if (tagsElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("The enrichment response contains invalid way tags.");
                foreach (var tag in tagsElement.EnumerateObject())
                {
                    if (tag.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array or
                        JsonValueKind.Null or JsonValueKind.Undefined)
                        throw new InvalidDataException("The enrichment response contains a structured tag value.");
                    tags[tag.Name] = tag.Value.ValueKind == JsonValueKind.String ? tag.Value.GetString() : tag.Value.GetRawText();
                }
            }
            if (!element.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.Number ||
                !idElement.TryGetInt64(out var parsedId) || parsedId <= 0)
                throw new InvalidDataException("The enrichment response contains a way without a valid id.");
            ways.Add(new OsmEnrichmentWay(parsedId, points, tags));
        }
        return ways;
    }

    /// <summary>
    /// One match entry per footprint (null when no reliable match exists).
    /// Ordinary matches must cover both geometries above the requested fraction.
    /// A footprint clipped by the study boundary can instead match the covered
    /// portion of its full OSM way. Equally ranked candidates with conflicting
    /// applied attributes are ambiguous and leave the original footprint intact.
    /// Underground deletion additionally requires near-complete mutual coverage
    /// and no significant above-ground alternative.
    /// </summary>
    public static List<OsmEnrichmentMatch?> MatchFootprints(IReadOnlyList<OsmAreaFeature> footprints,
        IReadOnlyList<OsmEnrichmentWay> ways, CancellationToken token = default, double minCoverage = 0.5,
        BoundingBox2D? studyBox = null)
    {
        if (double.IsNaN(minCoverage) || minCoverage < 0 || minCoverage >= 1)
            throw new ArgumentOutOfRangeException(nameof(minCoverage));
        var matches = new List<OsmEnrichmentMatch?>(footprints.Count);
        if (footprints.Count == 0) return matches;
        var factory = new GeometryFactory();
        var normalizedStudyBox = studyBox is null ? null : OsmLongitudeInterval.Normalize(studyBox);
        var clipEnvelope = normalizedStudyBox is null ? null : new Envelope(
            normalizedStudyBox.MinX, normalizedStudyBox.MaxX,
            normalizedStudyBox.MinY, normalizedStudyBox.MaxY);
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
            var candidates = new List<(OsmEnrichmentWay Way, double Score, double AreaSimilarity)>();
            var aboveGroundAlternative = false;
            var polygon = FootprintPolygon(factory, footprint);
            if (polygon is not null && polygon.Area > 0)
            {
                foreach (var index in tree.Query(polygon.EnvelopeInternal))
                {
                    token.ThrowIfCancellationRequested();
                    var (way, wayPolygon, wayArea) = wayPolygons[index];
                    double intersection;
                    try { intersection = polygon.Intersection(wayPolygon).Area; }
                    catch (Exception ex) when (ex is TopologyException or ArgumentException) { continue; }
                    if (intersection <= 0) continue;
                    var footprintCoverage = intersection / polygon.Area;
                    if (footprintCoverage <= minCoverage) continue;
                    var underground = IsUnderground(way.Tags);
                    if (!underground) aboveGroundAlternative = true;
                    var wayCoverage = intersection / wayArea;
                    var clippedWay = AllowsClippedWay(polygon.EnvelopeInternal, wayPolygon.EnvelopeInternal, clipEnvelope);
                    if (wayCoverage <= minCoverage && !clippedWay) continue;
                    // Deletion requires near-complete coverage in both
                    // directions. Above-ground attributes can use a clipped
                    // parent, but a small fraction of an underground way cannot
                    // prove that the whole tile footprint is underground.
                    if (underground && (footprintCoverage <= 0.9 || wayCoverage <= 0.9)) continue;
                    var score = clippedWay ? footprintCoverage : Math.Min(footprintCoverage, wayCoverage);
                    var areaSimilarity = Math.Min(polygon.Area, wayArea) / Math.Max(polygon.Area, wayArea);
                    candidates.Add((way, score, areaSimilarity));
                }
            }
            if (candidates.Count == 0) { matches.Add(null); continue; }
            var bestScore = candidates.Max(candidate => candidate.Score);
            var contenders = candidates.Where(candidate => bestScore - candidate.Score <= 1e-9).ToList();
            var firstTags = contenders[0].Way.Tags;
            if (contenders.Any(candidate => !AppliedTagsEqual(firstTags, candidate.Way.Tags)))
            {
                matches.Add(null);
                continue;
            }
            var best = contenders
                .OrderByDescending(candidate => candidate.Score)
                .ThenByDescending(candidate => candidate.AreaSimilarity)
                .ThenByDescending(candidate => IsBuildingParent(candidate.Way.Tags))
                .ThenBy(candidate => candidate.Way.Id)
                .First();
            if (IsUnderground(best.Way.Tags) && aboveGroundAlternative)
            {
                // Destructive filtering requires every significant alternative
                // to agree, including parents rejected by the ordinary score.
                matches.Add(null);
                continue;
            }
            matches.Add(new OsmEnrichmentMatch(best.Way.Id, best.Score, best.Way.Tags));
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
        out int filteredUnderground, out int overriddenHeights, out int roofRaised, string? enrichmentLabel = null,
        bool allowUndergroundFilter = true)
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
        var preservedUnderground = 0;
        for (var i = 0; i < data.Buildings.Count; i++)
        {
            var feature = data.Buildings[i];
            var match = matches[i];
            if (match is null) { buildings.Add(feature); continue; }
            if (IsUnderground(match.Tags))
            {
                if (allowUndergroundFilter)
                {
                    filteredUnderground++;
                    continue;
                }
                preservedUnderground++;
                buildings.Add(feature);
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

            Dictionary<string, string?>? tags = null;
            if (height > 0)
            {
                tags ??= new Dictionary<string, string?>(feature.Tags, StringComparer.Ordinal);
                tags["height"] = height.ToString(CultureInfo.InvariantCulture);
                overriddenHeights++;
            }
            if (minHeight > 0)
            {
                tags ??= new Dictionary<string, string?>(feature.Tags, StringComparer.Ordinal);
                tags["min_height"] = minHeight.ToString(CultureInfo.InvariantCulture);
                if (height <= 0) overriddenHeights++;
            }
            if (roofRaise > 0)
            {
                var baseHeight = TagNumbers(feature.Tags, "height");
                if (baseHeight.Length == 1 && baseHeight[0] > 0)
                {
                    tags ??= new Dictionary<string, string?>(feature.Tags, StringComparer.Ordinal);
                    tags["height"] = (baseHeight[0] + roofRaise).ToString(CultureInfo.InvariantCulture);
                    roofRaised++;
                }
            }
            buildings.Add(tags is null ? feature : feature with { Tags = tags });
        }

        var notes = new List<string>();
        if (filteredUnderground > 0) notes.Add($"filtered {filteredUnderground} underground building(s)");
        if (preservedUnderground > 0) notes.Add($"left {preservedUnderground} underground match(es) unchanged because cached enrichment is incomplete");
        if (overriddenHeights > 0) notes.Add($"overrode {overriddenHeights} height value(s) from explicit OSM tags");
        if (roofRaised > 0) notes.Add($"raised {roofRaised} building(s) by their mapped roof levels");
        var label = string.IsNullOrWhiteSpace(enrichmentLabel) ? "OSM attribute enrichment" : enrichmentLabel;
        var enrichmentNote = notes.Count == 0 ? "" : $"{label}: {string.Join(", ", notes)}.";
        var statusNote = string.IsNullOrWhiteSpace(enrichmentNote) ? data.StatusNote
            : string.IsNullOrWhiteSpace(data.StatusNote) ? enrichmentNote
            : $"{data.StatusNote} {enrichmentNote}";
        return data with { Buildings = buildings, StatusNote = statusNote };
    }

    private static bool AllowsClippedWay(Envelope footprint, Envelope way, Envelope? clip)
    {
        if (clip is null) return false;
        const double tolerance = 1e-9;
        bool Near(double left, double right) => Math.Abs(left - right) <= tolerance;
        return (Near(footprint.MinX, clip.MinX) && way.MinX < clip.MinX - tolerance) ||
            (Near(footprint.MaxX, clip.MaxX) && way.MaxX > clip.MaxX + tolerance) ||
            (Near(footprint.MinY, clip.MinY) && way.MinY < clip.MinY - tolerance) ||
            (Near(footprint.MaxY, clip.MaxY) && way.MaxY > clip.MaxY + tolerance);
    }

    private static bool AppliedTagsEqual(IReadOnlyDictionary<string, string?> left,
        IReadOnlyDictionary<string, string?> right)
    {
        foreach (var key in AppliedTagKeys)
        {
            var hasLeft = left.TryGetValue(key, out var leftValue);
            var hasRight = right.TryGetValue(key, out var rightValue);
            if (hasLeft != hasRight || hasLeft && !string.Equals(leftValue, rightValue, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static bool IsBuildingParent(IReadOnlyDictionary<string, string?> tags) =>
        tags.TryGetValue("building", out var value) && !string.IsNullOrWhiteSpace(value) &&
        !value.Equals("no", StringComparison.OrdinalIgnoreCase);

    /// <summary>Below grade only when every supplied layer/level value is explicitly negative.</summary>
    public static bool IsUnderground(IReadOnlyDictionary<string, string?> tags)
    {
        var found = false;
        foreach (var key in UndergroundTagKeys)
        {
            if (!tags.TryGetValue(key, out var text) || string.IsNullOrWhiteSpace(text)) continue;
            foreach (var part in text.Split(';'))
            {
                if (!double.TryParse(part.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                    !double.IsFinite(value) || value >= 0)
                    return false;
                found = true;
            }
        }
        return found;
    }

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
        catch (Exception ex) when (ex is ArgumentException or TopologyException) { return null; }
    }

    private static Geometry? FootprintPolygon(GeometryFactory factory, OsmAreaFeature feature)
    {
        try
        {
            var shells = feature.OuterRings.Select(ring => factory.CreatePolygon(
                factory.CreateLinearRing(ring.Points.Select(p => new Coordinate(p.X, p.Y)).ToArray()))).ToList();
            if (shells.Count == 0 || shells.Any(shell => !shell.IsValid || shell.Area <= 0)) return null;
            var owned = shells.Select(_ => new List<NetTopologySuite.Geometries.LinearRing>()).ToArray();
            foreach (var ring in feature.InnerRings)
            {
                var hole = factory.CreatePolygon(factory.CreateLinearRing(
                    ring.Points.Select(p => new Coordinate(p.X, p.Y)).ToArray()));
                if (!hole.IsValid || hole.Area <= 0) return null;
                var owner = -1;
                for (var i = 0; i < shells.Count; i++)
                    if (shells[i].Covers(hole) && (owner < 0 || shells[i].Area < shells[owner].Area)) owner = i;
                if (owner < 0) return null;
                owned[owner].Add((NetTopologySuite.Geometries.LinearRing)hole.ExteriorRing);
            }
            var complete = new Polygon[shells.Count];
            for (var i = 0; i < shells.Count; i++)
            {
                complete[i] = owned[i].Count == 0 ? shells[i] : factory.CreatePolygon(
                    (NetTopologySuite.Geometries.LinearRing)shells[i].ExteriorRing, owned[i].ToArray());
                if (!complete[i].IsValid) return null;
            }
            if (complete.Length == 1) return complete[0];
            var multi = factory.CreateMultiPolygon(complete);
            return multi.IsValid ? multi : null;
        }
        catch (Exception ex) when (ex is ArgumentException or TopologyException) { return null; }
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
