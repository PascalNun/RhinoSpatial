using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;
using NtsLineString = NetTopologySuite.Geometries.LineString;

namespace RhinoSpatial.Core;

/// <summary>Acceptance limits and measurements for numerical road tiling.</summary>
public static class OsmGeometryTolerance
{
    public const double MaximumVertexDeviationMapUnits = 0.01;
    public const double MaximumRelativeAreaResidual = 1e-5;

    /// <summary>
    /// Maximum distance from a source vertex to the target edges. This is a
    /// discrete vertex measure, not a proof for every point along every edge.
    /// </summary>
    public static double MeasureVertexDeviation(Geometry source, Geometry target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        var (index, targetSegments) = BuildIndex(target);
        var maximum = 0.0;
        var any = false;
        foreach (var point in Vertices(source))
        {
            any = true;
            if (targetSegments == 0) return double.PositiveInfinity;
            maximum = Math.Max(maximum, Nearest(index, point));
        }
        return any ? maximum : 0;
    }

    public static double RelativeAreaResidual(Geometry actual, Geometry expected)
    {
        ArgumentNullException.ThrowIfNull(actual);
        ArgumentNullException.ThrowIfNull(expected);
        var difference = actual.SymmetricDifference(expected).Area;
        var scale = Math.Max(actual.Area, expected.Area);
        return scale == 0 ? (difference == 0 ? 0 : double.PositiveInfinity) : difference / scale;
    }

    private sealed class IndexedSegment
    {
        private readonly Coordinate _start;
        private readonly Coordinate _end;
        public IndexedSegment(Coordinate start, Coordinate end) { _start = start; _end = end; }
        public double Distance(Coordinate point)
        {
            var dx = _end.X - _start.X; var dy = _end.Y - _start.Y;
            var lengthSquared = dx * dx + dy * dy;
            if (lengthSquared == 0) return Distance(point, _start);
            var t = ((point.X - _start.X) * dx + (point.Y - _start.Y) * dy) / lengthSquared;
            t = Math.Max(0, Math.Min(1, t));
            return Distance(point, new Coordinate(_start.X + t * dx, _start.Y + t * dy));
        }
        private static double Distance(Coordinate left, Coordinate right) =>
            Math.Sqrt((left.X - right.X) * (left.X - right.X) + (left.Y - right.Y) * (left.Y - right.Y));
    }

    private static (STRtree<IndexedSegment> Index, int Count) BuildIndex(Geometry geometry)
    {
        var index = new STRtree<IndexedSegment>();
        var count = 0;
        void Line(NtsLineString line)
        {
            var points = line.Coordinates;
            for (var i = 1; i < points.Length; i++)
            {
                index.Insert(new Envelope(points[i - 1], points[i]), new IndexedSegment(points[i - 1], points[i]));
                count++;
            }
        }
        void Visit(Geometry current)
        {
            if (current is Polygon polygon)
            {
                Line(polygon.Shell);
                foreach (var ring in polygon.Holes) Line(ring);
            }
            else if (current is NtsLineString line) Line(line);
            else if (current is GeometryCollection collection)
                for (var i = 0; i < collection.NumGeometries; i++) Visit(collection.GetGeometryN(i));
        }
        Visit(geometry);
        index.Build();
        return (index, count);
    }

    private static IEnumerable<Coordinate> Vertices(Geometry geometry)
    {
        IEnumerable<Coordinate> Line(NtsLineString line)
        {
            foreach (var point in line.Coordinates) yield return point;
        }
        IEnumerable<Coordinate> Visit(Geometry current)
        {
            if (current is Polygon polygon)
            {
                foreach (var point in Line(polygon.Shell)) yield return point;
                foreach (var ring in polygon.Holes)
                    foreach (var point in Line(ring)) yield return point;
            }
            else if (current is NtsLineString line)
                foreach (var point in Line(line)) yield return point;
            else if (current is NetTopologySuite.Geometries.Point pointGeometry) yield return pointGeometry.Coordinate;
            else if (current is GeometryCollection collection)
                for (var i = 0; i < collection.NumGeometries; i++)
                    foreach (var point in Visit(collection.GetGeometryN(i))) yield return point;
        }
        return Visit(geometry);
    }

    private static double Nearest(STRtree<IndexedSegment> index, Coordinate point)
    {
        var radius = 1e-9;
        while (radius <= 1e12)
        {
            var candidates = index.Query(new Envelope(point.X - radius, point.X + radius, point.Y - radius, point.Y + radius));
            if (candidates.Count > 0)
            {
                var best = double.MaxValue;
                foreach (var segment in candidates) best = Math.Min(best, segment.Distance(point));
                if (best <= radius) return best;
            }
            radius *= 2;
        }
        return double.PositiveInfinity;
    }
}
