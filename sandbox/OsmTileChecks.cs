using System.Globalization;
using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

/// <summary>
/// Verifies the MVT decoder and tile math against the recorded OpenFreeMap
/// z14 fixtures (Berlin Mitte, build 20261220_080001_pt). Expected numbers
/// come from the independent spike probe, not from this decoder.
/// </summary>
internal static class OsmTileChecks
{
    private static readonly BoundingBox2D Study = new(13.400, 52.520, 13.405, 52.525);

    private static readonly Dictionary<string, int> ExpectedLayerFeatures = new()
    {
        ["poi"] = 25830, ["transportation"] = 2383, ["housenumber"] = 1640,
        ["landcover"] = 1223, ["building"] = 657, ["transportation_name"] = 587,
        ["landuse"] = 531, ["place"] = 128, ["water_name"] = 45, ["waterway"] = 32,
        ["water"] = 30, ["park"] = 24, ["boundary"] = 4, ["mountain_peak"] = 1
    };

    private static void Need(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static void Run()
    {
        var checks = 0;
        void Check(string name, Action run) { run(); checks++; Console.WriteLine("PASS " + name); }

        var directory = Path.Combine("sandbox", "fixtures", "osm-tiles");
        var files = Directory.GetFiles(directory, "z14-*.pbf").OrderBy(f => f, StringComparer.Ordinal).ToArray();
        Need(files.Length == 4, $"Expected 4 recorded tiles, found {files.Length}.");

        var perLayer = new Dictionary<string, int>(StringComparer.Ordinal);
        var seen = new HashSet<(string Layer, ulong Id)>();
        var duplicates = 0;
        var decoded = new List<(int X, int Y, List<MvtLayer> Layers)>();
        foreach (var file in files)
        {
            var parts = Path.GetFileNameWithoutExtension(file).Split('-');
            var x = int.Parse(parts[1], CultureInfo.InvariantCulture);
            var y = int.Parse(parts[2], CultureInfo.InvariantCulture);
            var layers = MvtDecoder.Decode(File.ReadAllBytes(file));
            decoded.Add((x, y, layers));
            foreach (var layer in layers)
            {
                perLayer[layer.Name] = perLayer.GetValueOrDefault(layer.Name) + layer.Features.Count;
                foreach (var feature in layer.Features)
                {
                    Need(feature.HasId, $"Feature without id in layer {layer.Name}.");
                    if (!seen.Add((layer.Name, feature.Id))) duplicates++;
                }
            }
        }

        Check("Recorded layer feature totals match the spike probe", () =>
        {
            foreach (var (name, expected) in ExpectedLayerFeatures)
                Need(perLayer.GetValueOrDefault(name) == expected,
                    $"Layer {name}: expected {expected} features, decoded {perLayer.GetValueOrDefault(name)}.");
            Need(perLayer.Count == ExpectedLayerFeatures.Count, "Unexpected extra layers decoded.");
        });

        Check("Cross-tile duplicates match the spike probe", () =>
            Need(duplicates == 9328, $"Expected 9328 duplicate (layer,id) pairs, found {duplicates}."));

        Check("TilesCovering returns the four recorded tiles for the study box", () =>
        {
            var tiles = TileMath.TilesCovering(Study, 14);
            Need(tiles.Count == 4, $"Expected 4 tiles, got {tiles.Count}.");
            foreach (var (x, y, _) in decoded)
                Need(tiles.Contains((x, y)), $"Tile {x}/{y} missing from TilesCovering.");
        });

        Check("Building bbox hits, heights and hide_3d match the spike probe", () =>
        {
            var hits = 0;
            var withPositiveHeight = 0;
            var hidden = 0;
            foreach (var (x, y, layers) in decoded)
            {
                var buildings = layers.FirstOrDefault(l => l.Name == "building");
                if (buildings is null) continue;
                foreach (var feature in buildings.Features)
                {
                    if (feature.Polygons.Count == 0) throw new Exception("Building feature without polygons.");
                    var minX = double.MaxValue; var minY = double.MaxValue;
                    var maxX = double.MinValue; var maxY = double.MinValue;
                    foreach (var polygon in feature.Polygons)
                    foreach (var ring in polygon.Interiors.Prepend(polygon.Exterior))
                    foreach (var point in ring)
                    {
                        var lonLat = TileMath.TileToLonLat(x, y, 14, point.X, point.Y, buildings.Extent);
                        minX = Math.Min(minX, lonLat.X); maxX = Math.Max(maxX, lonLat.X);
                        minY = Math.Min(minY, lonLat.Y); maxY = Math.Max(maxY, lonLat.Y);
                    }
                    if (maxX < Study.MinX || minX > Study.MaxX || maxY < Study.MinY || minY > Study.MaxY) continue;
                    hits++;
                    if (feature.Tags.TryGetValue("render_height", out var height) && height is not null &&
                        Convert.ToDouble(height, CultureInfo.InvariantCulture) > 0) withPositiveHeight++;
                    if (feature.Tags.TryGetValue("hide_3d", out var hide) && hide is not null &&
                        (hide is bool b ? b : Convert.ToDouble(hide, CultureInfo.InvariantCulture) != 0)) hidden++;
                }
            }
            Need(hits == 84, $"Expected 84 building bbox hits, got {hits}.");
            Need(withPositiveHeight == 84, $"Expected all 84 hits with positive render_height, got {withPositiveHeight}.");
            Need(hidden == 11, $"Expected 11 hide_3d hits, got {hidden}.");
        });

        Check("Polygon interiors sit inside their exterior envelope", () =>
        {
            foreach (var (_, _, layers) in decoded)
            foreach (var layer in layers)
            foreach (var feature in layer.Features)
            foreach (var polygon in feature.Polygons)
            {
                var exterior = Envelope(polygon.Exterior);
                foreach (var interior in polygon.Interiors)
                {
                    var hole = Envelope(interior);
                    Need(exterior.MinX <= hole.MinX && exterior.MinY <= hole.MinY &&
                         exterior.MaxX >= hole.MaxX && exterior.MaxY >= hole.MaxY,
                        $"Interior ring escapes its exterior in layer {layer.Name} feature {feature.Id}.");
                }
            }
        });

        Check("TileMath round-trips and zoom selection behave", () =>
        {
            var bounds = TileMath.TileBounds(8801, 5372, 14);
            var center = TileMath.TileToLonLat(8801, 5372, 14, 2048, 2048, 4096);
            Need(bounds.MinX < center.X && center.X < bounds.MaxX && bounds.MinY < center.Y && center.Y < bounds.MaxY,
                "Tile center falls outside its own bounds.");
            Need(TileMath.SelectZoom(Study, 13, 14, 64) == 14, "Study box should select z14.");
            var huge = new BoundingBox2D(-180, -85, 180, 85);
            var threw = false;
            try { TileMath.SelectZoom(huge, 13, 14, 1); } catch (ServiceLimitException) { threw = true; }
            Need(threw, "A world box with a one-tile budget should hit the limit.");
        });

        Check("Layer filter skips unneeded layers without changing needed ones", () =>
        {
            var filter = new HashSet<string>(StringComparer.Ordinal) { "building", "transportation", "water", "landcover", "waterway", "park", "landuse" };
            foreach (var file in files)
            {
                var all = MvtDecoder.Decode(File.ReadAllBytes(file));
                var filtered = MvtDecoder.Decode(File.ReadAllBytes(file), filter);
                Need(filtered.Count == filter.Count, $"Filtered decode returned {filtered.Count} layers.");
                Need(filtered.All(l => filter.Contains(l.Name)), "Filtered decode returned an unrequested layer.");
                foreach (var layer in filtered)
                {
                    var unfiltered = all.First(l => l.Name == layer.Name);
                    Need(layer.Features.Count == unfiltered.Features.Count,
                        $"Layer {layer.Name} feature count changed under filter.");
                }
            }
        });

        Check("Truncated and malformed payloads fail honestly", () =>
        {
            var valid = File.ReadAllBytes(files[0]);
            var threw = false;
            try { MvtDecoder.Decode(valid[..(valid.Length / 2)]); } catch (InvalidDataException) { threw = true; }
            Need(threw, "A truncated tile should throw InvalidDataException.");
            threw = false;
            try { MvtDecoder.Decode(new byte[] { 0x1A, 0x05, 0x01, 0x02 }); } catch (InvalidDataException) { threw = true; }
            Need(threw, "A malformed tile should throw InvalidDataException.");
        });

        Console.WriteLine($"OSM tile checks passed ({checks} cases).");
    }

    private static (double MinX, double MinY, double MaxX, double MaxY) Envelope(List<Coordinate2D> ring)
    {
        var minX = double.MaxValue; var minY = double.MaxValue;
        var maxX = double.MinValue; var maxY = double.MinValue;
        foreach (var point in ring)
        {
            minX = Math.Min(minX, point.X); maxX = Math.Max(maxX, point.X);
            minY = Math.Min(minY, point.Y); maxY = Math.Max(maxY, point.Y);
        }
        return (minX, minY, maxX, maxY);
    }
}
