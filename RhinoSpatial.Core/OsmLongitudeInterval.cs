namespace RhinoSpatial.Core;

/// <summary>
/// Keeps OSM query, clipping and enrichment bounds on one longitude branch.
/// Map helpers can report a selection on an adjacent world copy, such as
/// -216° instead of 143°. Endpoints must be shifted together by whole turns;
/// clamping them independently changes the selected place.
/// </summary>
public static class OsmLongitudeInterval
{
    private const double FullCircle = 360.0;

    public static double NormalizeLongitude(double longitude)
    {
        if (!double.IsFinite(longitude)) throw new ArgumentOutOfRangeException(nameof(longitude));
        var normalized = longitude % FullCircle;
        if (normalized < -180.0) normalized += FullCircle;
        else if (normalized > 180.0) normalized -= FullCircle;
        return normalized;
    }

    /// <summary>
    /// Returns an equivalent ordinary interval when one exists. A selection
    /// that really crosses the antimeridian needs two tile/clipping ranges and
    /// is rejected explicitly until that support is implemented.
    /// </summary>
    public static BoundingBox2D Normalize(BoundingBox2D box)
    {
        ArgumentNullException.ThrowIfNull(box);
        if (!double.IsFinite(box.MinX) || !double.IsFinite(box.MinY) ||
            !double.IsFinite(box.MaxX) || !double.IsFinite(box.MaxY))
            throw new InvalidDataException("The OSM selection contains non-finite coordinates.");
        if (box.MinX > box.MaxX) throw WrappedSelection();
        if (box.MinY > box.MaxY)
            throw new InvalidDataException("The OSM selection has inverted latitude bounds; minY must not exceed maxY.");

        var width = box.MaxX - box.MinX;
        if (!double.IsFinite(width) || width > FullCircle)
            throw new ServiceLimitException("The OSM selection spans more than 360 degrees of longitude. Select a smaller area.");
        // Every full-circle interval covers the same world. This also keeps
        // the existing world-budget diagnostic independent of its world copy.
        if (width == FullCircle)
            return new BoundingBox2D(-180.0, box.MinY, 180.0, box.MaxY);
        if (FitsOrdinaryRange(box)) return box;

        var shift = NormalizeLongitude(box.MinX) - box.MinX;
        foreach (var candidateShift in new[] { shift, shift - FullCircle, shift + FullCircle })
        {
            var candidate = Shift(box, candidateShift);
            if (FitsOrdinaryRange(candidate)) return candidate;
        }
        throw WrappedSelection();
    }

    /// <summary>
    /// Finds the whole-turn output shift that best agrees with the context's
    /// resolved bounds. Zero is retained unless another branch is a substantially
    /// better match, so ordinary contexts never move their output placement.
    /// </summary>
    public static double ResolveOutputShift(SpatialContext2D context, BoundingBox2D sourceBox,
        BoundingBox2D normalizedBox)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(sourceBox);
        ArgumentNullException.ThrowIfNull(normalizedBox);
        if (!SpatialReferenceTransform.TryCreateXYTransform("EPSG:4326", context.ResolvedSrs, out var transform))
            return 0.0;

        double Error(double longitudeShift)
        {
            var candidate = Shift(normalizedBox, longitudeShift);
            var corners = new[]
            {
                new Coordinate2D(candidate.MinX, candidate.MinY),
                new Coordinate2D(candidate.MinX, candidate.MaxY),
                new Coordinate2D(candidate.MaxX, candidate.MinY),
                new Coordinate2D(candidate.MaxX, candidate.MaxY)
            };
            var projected = new List<Coordinate2D>(corners.Length);
            foreach (var corner in corners)
            {
                if (!transform(corner.X, corner.Y, out var x, out var y) || !double.IsFinite(x) || !double.IsFinite(y))
                    return double.PositiveInfinity;
                projected.Add(new Coordinate2D(x, y));
            }
            var target = context.RequestBoundingBox;
            var error = Math.Max(
                Math.Abs(projected.Min(point => point.X) - target.MinX),
                Math.Abs(projected.Min(point => point.Y) - target.MinY));
            error = Math.Max(error, Math.Abs(projected.Max(point => point.X) - target.MaxX));
            error = Math.Max(error, Math.Abs(projected.Max(point => point.Y) - target.MaxY));
            return double.IsFinite(error) ? error : double.PositiveInfinity;
        }

        var zeroError = Error(0.0);
        var bestShift = 0.0;
        var bestError = zeroError;
        var baseTurns = Math.Round((sourceBox.MinX - normalizedBox.MinX) / FullCircle);
        for (var offset = -2; offset <= 2; offset++)
        {
            var longitudeShift = (baseTurns + offset) * FullCircle;
            if (longitudeShift == 0.0 || !double.IsFinite(longitudeShift)) continue;
            var error = Error(longitudeShift);
            if (error < bestError)
            {
                bestError = error;
                bestShift = longitudeShift;
            }
        }
        return bestShift != 0.0 && bestError < zeroError * 0.5 ? bestShift : 0.0;
    }

    /// <summary>Shifts mapped source geometry onto the context's longitude branch.</summary>
    public static OsmDataSet ShiftGeometry(OsmDataSet data, double longitudeShift)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!double.IsFinite(longitudeShift)) throw new ArgumentOutOfRangeException(nameof(longitudeShift));
        if (longitudeShift == 0.0) return data;

        Coordinate2D Point(Coordinate2D point) => new(point.X + longitudeShift, point.Y);
        LinearRing Ring(LinearRing ring) => new(ring.Points.Select(Point).ToList());
        OsmAreaFeature Area(OsmAreaFeature area) => area with
        {
            OuterRings = area.OuterRings.Select(Ring).ToList(),
            InnerRings = area.InnerRings.Select(Ring).ToList()
        };
        OsmLinearFeature Line(OsmLinearFeature line) => line with
        {
            CenterLine = new LineString(line.CenterLine.Points.Select(Point).ToList())
        };
        return data with
        {
            Buildings = data.Buildings.Select(Area).ToList(),
            Roads = data.Roads.Select(Line).ToList(),
            WaterAreas = data.WaterAreas.Select(Area).ToList(),
            GreenAreas = data.GreenAreas.Select(Area).ToList(),
            Rails = data.Rails.Select(Line).ToList()
        };
    }

    private static bool FitsOrdinaryRange(BoundingBox2D box) =>
        box.MinX >= -180.0 && box.MaxX <= 180.0 && box.MinX <= box.MaxX;

    private static BoundingBox2D Shift(BoundingBox2D box, double longitudeShift) =>
        new(box.MinX + longitudeShift, box.MinY, box.MaxX + longitudeShift, box.MaxY);

    private static ServiceLimitException WrappedSelection() => new(
        "The OSM selection crosses the antimeridian or has no ordinary longitude interval. " +
        "Select a non-wrapped area; wrapped tile and clipping ranges are not supported yet.");
}
