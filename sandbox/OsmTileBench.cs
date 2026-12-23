using System.Diagnostics;
using NetTopologySuite.Geometries;
using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

/// <summary>
/// Measures the OSM tile pipeline stages against the live built-in provider:
/// cold fetch, disk-warm and memory-warm loads, category mapping, isolated
/// decode and a source-coordinate topology proxy. A development measurement
/// tool, not a pass/fail suite; timings vary with network and machine.
/// </summary>
internal static class OsmTileBench
{
    private static readonly HashSet<string> AllLayers = new(StringComparer.Ordinal)
        { "building", "transportation", "water", "waterway", "landcover", "landuse", "park" };

    public static async Task RunAsync()
    {
        await Measure("dense Berlin Mitte (fixture box)", new BoundingBox2D(13.400, 52.520, 13.405, 52.525));
        await Measure("dense Berlin wide", new BoundingBox2D(13.360, 52.490, 13.440, 52.550));
        await Measure("sparse countryside", new BoundingBox2D(13.800, 52.100, 13.850, 52.150));
        DecodeIsolated();
    }

    private static async Task Measure(string label, BoundingBox2D box)
    {
        var directory = Path.Combine(Path.GetTempPath(), "rhinospatial-tilebench-" + Guid.NewGuid().ToString("N"));
        var options = new OsmTileRequestOptions { BoundingBox4326 = box };
        var client = new OsmTileClient(cacheDirectory: directory);
        try
        {
            var swap = Stopwatch.StartNew();
            var cold = await client.LoadTilesAsync(options, AllLayers);
            var coldMs = swap.ElapsedMilliseconds;
            swap.Restart();
            await client.LoadTilesAsync(options, AllLayers);
            var memoryMs = swap.ElapsedMilliseconds;
            var diskClient = new OsmTileClient(cacheDirectory: directory);
            swap.Restart();
            await diskClient.LoadTilesAsync(options, AllLayers);
            var diskMs = swap.ElapsedMilliseconds;
            swap.Restart();
            var data = OsmTileMapping.Map(cold, new OsmTileMapOptions
            {
                BoundingBox4326 = box,
                IncludeBuildings = true, IncludeRoads = true,
                IncludeWater = true, IncludeGreen = true, IncludeRail = true
            });
            var mapMs = swap.ElapsedMilliseconds;
            var features = data.Buildings.Count + data.Roads.Count + data.WaterAreas.Count + data.GreenAreas.Count + data.Rails.Count;
            Console.WriteLine($"{label}: z{cold.Zoom}, {cold.Tiles.Count} tiles, {cold.Metrics.ResponseBytes / 1024} KiB, " +
                $"{cold.Metrics.HttpRequestsStarted} requests; cold {coldMs} ms, disk-warm {diskMs} ms, memory-warm {memoryMs} ms; " +
                $"map {mapMs} ms -> {features} features " +
                $"(b{data.Buildings.Count} r{data.Roads.Count}/{data.Roads.Select(r => r.Id).Distinct().Count()}ids " +
                $"w{data.WaterAreas.Count} g{data.GreenAreas.Count} rail{data.Rails.Count}/{data.Rails.Select(r => r.Id).Distinct().Count()}ids), " +
                $"parse {data.Metrics.ParseMilliseconds} ms" +
                (string.IsNullOrEmpty(data.StatusNote) ? "" : $"; note: {data.StatusNote}"));
            TopologyProxy(label, data);
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// Grouping and union cost on mapped features in source coordinates. A
    /// proxy for the geometry stage: the component projects to a metric CRS
    /// and buffers roads before the same processor runs, which this tool
    /// cannot reproduce outside Rhino.
    /// </summary>
    private static void TopologyProxy(string label, OsmDataSet data)
    {
        var factory = new GeometryFactory();
        var roads = data.Roads.Select(r => factory.CreateLineString(
            r.CenterLine.Points.Select(p => new Coordinate(p.X, p.Y)).ToArray())).Cast<Geometry>().ToList();
        var water = data.WaterAreas.SelectMany(w => w.OuterRings.Select(ring =>
            (Geometry)factory.CreatePolygon(ring.Points.Select(p => new Coordinate(p.X, p.Y)).ToArray()))).ToList();
        var processor = new OsmGeometryProcessor();
        var swap = Stopwatch.StartNew();
        var roadGroups = processor.Partition(roads);
        var partitionMs = swap.ElapsedMilliseconds;
        swap.Restart();
        foreach (var group in processor.Partition(water))
            processor.Union(group);
        var unionMs = swap.ElapsedMilliseconds;
        Console.WriteLine($"  topology proxy: {roads.Count} roads in {roadGroups.Count} groups (partition {partitionMs} ms), " +
            $"{water.Count} water rings unioned in {unionMs} ms, topology {processor.Statistics.TopologyMilliseconds:0} ms");
    }

    private static void DecodeIsolated()
    {
        var directory = Path.Combine("sandbox", "fixtures", "osm-tiles");
        var tiles = Directory.GetFiles(directory, "z14-*.pbf").Select(File.ReadAllBytes).ToList();
        const int iterations = 20;
        foreach (var (name, filter) in new (string, ISet<string>?)[]
        {
            ("all layers", null),
            ("building only", new HashSet<string>(StringComparer.Ordinal) { "building" })
        })
        {
            var swap = Stopwatch.StartNew();
            for (var i = 0; i < iterations; i++)
                foreach (var tile in tiles)
                    MvtDecoder.Decode(tile, filter);
            var perTile = swap.ElapsedMilliseconds / (double)(iterations * tiles.Count);
            Console.WriteLine($"decode isolated ({name}): {perTile:0.##} ms/tile over {tiles.Count} fixture tiles x {iterations}");
        }
    }
}
