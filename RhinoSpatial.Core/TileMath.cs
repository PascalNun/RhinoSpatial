namespace RhinoSpatial.Core;

/// <summary>
/// Slippy-map tile math for Web Mercator vector tiles. Longitudes are wrapped
/// to an equivalent [-180, 180] value and latitudes to the Mercator limit.
/// Study boxes that cross the antimeridian are rejected by the shared OSM
/// interval normalization rather than clamped to the wrong tile column.
/// </summary>
public static class TileMath
{
    public const double MaxMercatorLatitude = 85.05112878;

    public static int LongitudeToTileX(double longitude, int zoom)
    {
        var wrapped = OsmLongitudeInterval.NormalizeLongitude(longitude);
        var n = 1 << zoom;
        return Math.Clamp((int)Math.Floor((wrapped + 180.0) / 360.0 * n), 0, n - 1);
    }

    public static int LatitudeToTileY(double latitude, int zoom)
    {
        var clamped = Math.Clamp(latitude, -MaxMercatorLatitude, MaxMercatorLatitude);
        var radians = clamped * Math.PI / 180.0;
        var n = 1 << zoom;
        var y = (int)Math.Floor((1.0 - Math.Log(Math.Tan(radians) + 1.0 / Math.Cos(radians)) / Math.PI) / 2.0 * n);
        return Math.Clamp(y, 0, n - 1);
    }

    /// <summary>Converts tile-local extent units to longitude/latitude.</summary>
    public static Coordinate2D TileToLonLat(int tileX, int tileY, int zoom, double localX, double localY, int extent)
    {
        if (extent <= 0) throw new ArgumentOutOfRangeException(nameof(extent));
        if (zoom is < 0 or > 30) throw new ArgumentOutOfRangeException(nameof(zoom));
        if (!double.IsFinite(localX) || !double.IsFinite(localY))
            throw new InvalidDataException("Tile-local coordinates must be finite.");
        var n = 1 << zoom;
        var longitude = (tileX + localX / extent) / n * 360.0 - 180.0;
        var mercator = Math.PI * (1.0 - 2.0 * (tileY + localY / extent) / n);
        if (!double.IsFinite(longitude) || Math.Abs(longitude) > 360.0 || !double.IsFinite(mercator))
            throw new InvalidDataException("Tile-local coordinates exceed the supported longitude range.");
        var sinh = Math.Sinh(mercator);
        var latitude = Math.Atan(sinh) * 180.0 / Math.PI;
        if (!double.IsFinite(sinh) || !double.IsFinite(latitude) ||
            Math.Abs(latitude) > MaxMercatorLatitude + 1e-7)
            throw new InvalidDataException("Tile-local coordinates exceed the Web Mercator latitude range.");
        return new Coordinate2D(longitude, latitude);
    }

    public static BoundingBox2D TileBounds(int tileX, int tileY, int zoom)
    {
        var northWest = TileToLonLat(tileX, tileY, zoom, 0, 0, 1);
        var southEast = TileToLonLat(tileX, tileY, zoom, 1, 1, 1);
        return new BoundingBox2D(northWest.X, southEast.Y, southEast.X, northWest.Y);
    }

    private readonly record struct TileRange(int X0, int X1, int Y0, int Y1)
    {
        internal long Count => (long)(X1 - X0 + 1) * (Y1 - Y0 + 1);
    }

    private static TileRange RangeCovering(BoundingBox2D box, int zoom)
    {
        ArgumentNullException.ThrowIfNull(box);
        if (zoom is < 0 or > 30) throw new ArgumentOutOfRangeException(nameof(zoom));
        box = OsmLongitudeInterval.Normalize(box);
        var range = new TileRange(
            LongitudeToTileX(box.MinX, zoom), LongitudeToTileX(box.MaxX, zoom),
            LatitudeToTileY(box.MaxY, zoom), LatitudeToTileY(box.MinY, zoom));
        if (range.Count <= 0) throw new InvalidDataException("The OSM selection produced an empty tile range.");
        return range;
    }

    /// <summary>All tiles within a budget, checked before the list is allocated.</summary>
    public static List<(int X, int Y)> TilesCovering(BoundingBox2D box, int zoom, int maxTiles)
    {
        if (maxTiles <= 0) throw new ArgumentOutOfRangeException(nameof(maxTiles));
        var range = RangeCovering(box, zoom);
        if (range.Count > maxTiles)
            throw new ServiceLimitException($"The study area needs {range.Count} tiles at zoom {zoom}, exceeding the {maxTiles}-tile budget. Reduce the study area.");
        var tiles = new List<(int X, int Y)>(checked((int)range.Count));
        for (var y = range.Y0; y <= range.Y1; y++)
            for (var x = range.X0; x <= range.X1; x++)
                tiles.Add((x, y));
        return tiles;
    }

    /// <summary>
    /// Largest zoom in [minZoom, maxZoom] whose tile count stays within
    /// maxTiles. Throws when even minZoom needs more tiles.
    /// </summary>
    public static int SelectZoom(BoundingBox2D box, int minZoom, int maxZoom, int maxTiles)
    {
        if (minZoom < 0 || maxZoom > 30 || minZoom > maxZoom) throw new ArgumentOutOfRangeException(nameof(minZoom));
        if (maxTiles <= 0) throw new ArgumentOutOfRangeException(nameof(maxTiles));
        for (var zoom = maxZoom; zoom >= minZoom; zoom--)
            if (RangeCovering(box, zoom).Count <= maxTiles)
                return zoom;
        throw new ServiceLimitException($"The study area needs more than {maxTiles} tiles at zoom {minZoom}. Reduce the study area.");
    }
}
