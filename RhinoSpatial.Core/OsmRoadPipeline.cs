using System.Globalization;
using System.Text.RegularExpressions;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Buffer;
using NtsLineString = NetTopologySuite.Geometries.LineString;

namespace RhinoSpatial.Core;

/// <summary>Platform-specific centerline projection used by the shared road pipeline.</summary>
public delegate bool OsmCenterLineProjector(
    OsmLinearFeature road,
    SpatialContext2D spatialContext,
    SpatialReferenceTransform.XYTransform transform,
    out IReadOnlyList<Coordinate2D> points);

public sealed record OsmProjectedRoad(
    OsmLinearFeature Feature,
    IReadOnlyList<Coordinate2D> Points,
    double Width);

public sealed record OsmRoadParameters(
    double RepresentativeWidth,
    double Cleanup,
    double Smoothing,
    double HoleAreaThreshold);

public sealed record OsmRoadPreparation(
    IReadOnlyList<OsmProjectedRoad> ProjectedRoads,
    List<Geometry> Regions,
    IReadOnlyList<double> Widths,
    OsmRoadParameters Parameters);

/// <summary>
/// Shared OSM road preparation. Rhino supplies its native-cleaned centerlines;
/// managed hosts can supply the Rhino-free projector below. All subsequent
/// width, buffering and accounting steps are identical for both hosts.
/// </summary>
public static class OsmRoadPipeline
{
    public const double VertexTolerance = 0.001;
    private const double DefaultRoadLaneWidth = 3.25;

    public static double ResolveWidth(IReadOnlyDictionary<string, string?> tags)
    {
        if (OsmTagParsing.TryGetLength(tags, "width", out var widthMeters))
            return Math.Max(widthMeters, 4.0);

        if (OsmTagParsing.TryGetDouble(tags, "lanes", out var lanes))
            return Math.Max(lanes * DefaultRoadLaneWidth, 6.0);

        if (!tags.TryGetValue("highway", out var highwayType) || string.IsNullOrWhiteSpace(highwayType))
            return 8.0;

        return highwayType switch
        {
            "motorway" => 18.0,
            "trunk" => 16.0,
            "primary" => 14.0,
            "secondary" => 12.0,
            "tertiary" => 10.0,
            "motorway_link" => 10.0,
            "trunk_link" => 9.0,
            "primary_link" => 8.0,
            "secondary_link" => 7.0,
            "tertiary_link" => 6.0,
            "residential" => 7.0,
            "service" => 5.0,
            "unclassified" => 6.5,
            _ => 8.0
        };
    }

    public static OsmRoadParameters ResolveParameters(IReadOnlyList<double> widths, double tolerance)
    {
        var sortedWidths = widths.Where(width => width > tolerance).OrderBy(width => width).ToArray();
        var representativeWidth = sortedWidths.Length == 0
            ? Math.Max(6.0, tolerance * 10.0)
            : sortedWidths[sortedWidths.Length / 2];
        var cleanup = Math.Max(0.9, Math.Max(tolerance * 6.0, Math.Min(representativeWidth * 0.24, 6.0)));
        var smoothing = Math.Max(2.0, Math.Max(tolerance * 4.0, Math.Min(representativeWidth * 0.35, 10.0)));
        var holeAreaThreshold = Math.Max(20.0, Math.Max(tolerance * tolerance * 100.0,
            Math.Min(representativeWidth * representativeWidth * 1.5, 180.0)));
        return new OsmRoadParameters(representativeWidth, cleanup, smoothing, holeAreaThreshold);
    }

    public static IReadOnlyList<OsmProjectedRoad> ProjectRoads(
        IReadOnlyList<OsmLinearFeature> roads,
        SpatialContext2D spatialContext,
        OsmGeometryProcessor processor,
        OsmCenterLineProjector projector,
        Action<string>? report,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(projector);
        if (roads.Count > processor.Policy.MaximumGeometries)
            throw new ServiceLimitException("OSM roads exceed the shape budget. Select a smaller area.");
        if (!SpatialReferenceTransform.TryCreateXYTransform("EPSG:4326", spatialContext.ResolvedSrs, out var transform))
            throw new InvalidOperationException("OSM roads require a supported project coordinate system.");

        var projected = new List<OsmProjectedRoad>(roads.Count);
        foreach (var road in roads)
        {
            token.ThrowIfCancellationRequested();
            if (road.CenterLine.Points.Count > processor.Policy.MaximumOperationCoordinates)
                throw new ServiceLimitException($"An OSM road centerline exceeds the coordinate budget ({road.CenterLine.Points.Count} > {processor.Policy.MaximumOperationCoordinates} points). Reduce the connected road group or select a smaller area.");
            if (!projector(road, spatialContext, transform, out var points))
            {
                report?.Invoke($"road {road.SourceType}/{road.Id}: the centerline could not be placed.");
                continue;
            }
            projected.Add(new OsmProjectedRoad(road, points, ResolveWidth(road.Tags)));
        }
        return projected;
    }

    public static OsmRoadPreparation BufferRoads(
        IReadOnlyList<OsmProjectedRoad> roads,
        double tolerance,
        OsmGeometryProcessor processor,
        Action<string>? report,
        CancellationToken token = default)
    {
        var regions = new List<Geometry>();
        var widths = new List<double>();
        long coordinates = 0;
        foreach (var projected in roads)
        {
            token.ThrowIfCancellationRequested();
            var road = projected.Feature;
            try
            {
                if (projected.Points.Count > processor.Policy.MaximumOperationCoordinates)
                    throw new ServiceLimitException($"An OSM road centerline exceeds the coordinate budget ({projected.Points.Count} > {processor.Policy.MaximumOperationCoordinates} points). Reduce the connected road group or select a smaller area.");
                var line = CreateLineString(projected.Points);
                if (line is null)
                    throw new InvalidDataException("The centerline could not form a road region.");
                var candidate = processor.Buffer(line, projected.Width * 0.5, CenterLineBufferParameters(), token, category: "road");
                if (candidate is null || candidate.IsEmpty)
                    throw new InvalidDataException("The centerline could not form a road region.");
                foreach (var polygon in Polygons(candidate))
                {
                    coordinates += polygon.NumPoints;
                    processor.CheckTotalCoordinates(processor.Statistics.InputCoordinates + coordinates);
                    if (regions.Count >= processor.Policy.MaximumGeometries)
                        throw new ServiceLimitException("OSM roads exceed the shape budget. Select a smaller area.");
                    regions.Add(polygon);
                }
                widths.Add(projected.Width);
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            {
                report?.Invoke($"road {road.SourceType}/{road.Id}: {ex.Message}");
            }
        }
        return new OsmRoadPreparation(roads, regions, widths, ResolveParameters(widths, tolerance));
    }

    public static OsmRoadPreparation Prepare(
        IReadOnlyList<OsmLinearFeature> roads,
        SpatialContext2D spatialContext,
        double tolerance,
        OsmGeometryProcessor processor,
        OsmCenterLineProjector projector,
        Action<string>? report,
        CancellationToken token = default)
    {
        var projected = ProjectRoads(roads, spatialContext, processor, projector, report, token);
        return BufferRoads(projected, tolerance, processor, report, token);
    }

    /// <summary>
    /// Rhino-free projection for managed benchmarks. Production supplies the
    /// native Rhino projector instead; this method keeps the same transform,
    /// placement origin and two 0.001 cleanup passes for standalone measurements.
    /// </summary>
    public static bool TryProjectCenterLineManaged(
        OsmLinearFeature road,
        SpatialContext2D spatialContext,
        SpatialReferenceTransform.XYTransform transform,
        out IReadOnlyList<Coordinate2D> points)
    {
        points = Array.Empty<Coordinate2D>();
        var sourcePoints = road.CenterLine.Points;
        if (sourcePoints.Count < 2) return false;

        var transformed = new List<Coordinate2D>(sourcePoints.Count);
        var offsetX = spatialContext.UseAbsoluteCoordinates ? 0.0 : spatialContext.PlacementOrigin.X;
        var offsetY = spatialContext.UseAbsoluteCoordinates ? 0.0 : spatialContext.PlacementOrigin.Y;
        foreach (var sourcePoint in sourcePoints)
        {
            if (!transform(sourcePoint.X, sourcePoint.Y, out var x, out var y)) return false;
            transformed.Add(new Coordinate2D(x - offsetX, y - offsetY));
        }

        var cleaned = RemoveNearlyEqualSubsequentPoints(transformed, VertexTolerance);
        cleaned = DeleteShortSegments(cleaned, VertexTolerance);
        if (cleaned.Count < 2) return false;
        points = cleaned;
        return true;
    }

    private static BufferParameters CenterLineBufferParameters() => new()
    {
        EndCapStyle = EndCapStyle.Flat,
        JoinStyle = JoinStyle.Round,
        QuadrantSegments = 18,
        MitreLimit = 2.0
    };

    private static NtsLineString? CreateLineString(IReadOnlyList<Coordinate2D> points)
    {
        if (points.Count < 2) return null;
        var line = new NtsLineString(points.Select(point => new Coordinate(point.X, point.Y)).ToArray());
        return line.IsValid && !line.IsEmpty ? line : null;
    }

    private static IEnumerable<Polygon> Polygons(Geometry geometry)
    {
        if (geometry is Polygon polygon && !polygon.IsEmpty) yield return polygon;
        else if (geometry is GeometryCollection collection)
            for (var index = 0; index < collection.NumGeometries; index++)
                foreach (var child in Polygons(collection.GetGeometryN(index))) yield return child;
    }

    private static List<Coordinate2D> RemoveNearlyEqualSubsequentPoints(IReadOnlyList<Coordinate2D> points, double tolerance)
    {
        if (points.Count < 3) return points.ToList();
        var cleaned = new List<Coordinate2D>(points.Count) { points[0] };
        for (var index = 1; index < points.Count; index++)
        {
            if (Distance(cleaned[^1], points[index]) > tolerance || index == points.Count - 1)
                cleaned.Add(points[index]);
        }
        return cleaned;
    }

    // This is the public Rhino DeleteShortSegments algorithm: internal points
    // are filtered against the last retained point, then against the endpoint.
    private static List<Coordinate2D> DeleteShortSegments(IReadOnlyList<Coordinate2D> points, double tolerance)
    {
        var count = points.Count;
        if (count < 3) return points.ToList();
        var include = new bool[count];
        include[0] = true;
        include[^1] = true;
        var previous = 0;
        for (var index = 1; index < count - 1; index++)
        {
            if (Distance(points[index], points[previous]) <= tolerance) continue;
            previous = index;
            include[index] = true;
        }
        for (var index = count - 2; index > 0; index--)
        {
            if (!include[index]) continue;
            if (Distance(points[index], points[^1]) <= tolerance) include[index] = false;
            else break;
        }
        return points.Where((_, index) => include[index]).ToList();
    }

    private static double Distance(Coordinate2D left, Coordinate2D right)
    {
        var dx = left.X - right.X;
        var dy = left.Y - right.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}

/// <summary>Tag number parsing shared by OSM building and road attributes.</summary>
public static class OsmTagParsing
{
    public static bool TryGetLength(IReadOnlyDictionary<string, string?> tags, string key, out double meters)
    {
        meters = 0.0;
        if (!tags.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value)) return false;
        var normalized = value.Trim().ToLowerInvariant();
        if (normalized.Contains('\''))
        {
            var feetMatch = Regex.Match(normalized, @"(?<feet>\d+(\.\d+)?)\s*'");
            if (feetMatch.Success && double.TryParse(feetMatch.Groups["feet"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var feet))
            {
                meters = feet * 0.3048;
                return true;
            }
        }
        var match = Regex.Match(normalized, @"-?\d+([.,]\d+)?");
        if (!match.Success) return false;
        var numericText = match.Value.Replace(',', '.');
        if (!double.TryParse(numericText, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedValue)) return false;
        if (normalized.Contains("ft"))
        {
            meters = parsedValue * 0.3048;
            return true;
        }
        meters = parsedValue;
        return true;
    }

    public static bool TryGetDouble(IReadOnlyDictionary<string, string?> tags, string key, out double value)
    {
        value = 0.0;
        if (!tags.TryGetValue(key, out var rawValue) || string.IsNullOrWhiteSpace(rawValue)) return false;
        return double.TryParse(rawValue.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
