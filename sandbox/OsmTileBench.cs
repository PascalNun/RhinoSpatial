using System.Diagnostics;
using System.Globalization;
using NetTopologySuite.Geometries;
using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

/// <summary>
/// Measures the OSM tile pipeline stages against the live built-in provider:
/// cold fetch, disk-warm and memory-warm loads, repeated category mapping,
/// isolated decode and a source-coordinate topology proxy. A development
/// measurement tool, not a pass/fail suite; timings vary with network and machine.
/// Rhino output conversion and viewport drawing are not included.
/// </summary>
internal static class OsmTileBench
{
    private const int DefaultIterations = 5;
    private const int DecodeIterations = 20;
    private const string Usage = "Usage: osm-tile-bench [minX minY maxX maxY [iterations]] (WGS84 longitude/latitude; iterations >= 1).";

    private static readonly HashSet<string> AllLayers = new(StringComparer.Ordinal)
        { "building", "transportation", "water", "waterway", "landcover", "landuse", "park" };

    private static readonly (string Label, BoundingBox2D Box)[] DefaultScenarios =
    {
        ("dense Berlin Mitte (fixture box)", new BoundingBox2D(13.400, 52.520, 13.405, 52.525)),
        ("dense Berlin wide", new BoundingBox2D(13.360, 52.490, 13.440, 52.550)),
        ("sparse countryside", new BoundingBox2D(13.800, 52.100, 13.850, 52.150))
    };

    public static async Task RunAsync(string[] args)
    {
        var scenarios = DefaultScenarios;
        var iterations = DefaultIterations;
        var custom = args.Length > 0;
        if (custom)
        {
            if (args.Length != 4 && args.Length != 5)
                throw new ArgumentException(Usage);

            var values = new double[4];
            for (var i = 0; i < values.Length; i++)
            {
                if (!double.TryParse(args[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) || !double.IsFinite(values[i]))
                    throw new ArgumentException(Usage);
            }
            if (values[0] >= values[2] || values[1] >= values[3] ||
                values[0] < -180 || values[2] > 180 || values[1] < -90 || values[3] > 90)
                throw new ArgumentException("Bounding box must have min < max, longitude within [-180, 180], and latitude within [-90, 90].");

            if (args.Length == 5 && (!int.TryParse(args[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out iterations) || iterations < 1))
                throw new ArgumentException("Iterations must be a positive integer. " + Usage);

            var label = $"custom [{string.Join(", ", args[..4])}]";
            scenarios = new[] { (label, new BoundingBox2D(values[0], values[1], values[2], values[3])) };
        }

        foreach (var (label, box) in scenarios)
            await Measure(label, box, iterations);

        if (!custom)
            DecodeIsolated();
    }

    private static async Task Measure(string label, BoundingBox2D box, int iterations)
    {
        var directory = Path.Combine(Path.GetTempPath(), "rhinospatial-tilebench-" + Guid.NewGuid().ToString("N"));
        var options = new OsmTileRequestOptions { BoundingBox4326 = box };
        var client = new OsmTileClient(cacheDirectory: directory);
        try
        {
            var swap = Stopwatch.StartNew();
            var cold = await client.LoadTilesAsync(options, AllLayers);
            var coldMs = swap.Elapsed.TotalMilliseconds;
            swap.Restart();
            await client.LoadTilesAsync(options, AllLayers);
            var memoryMs = swap.Elapsed.TotalMilliseconds;
            var diskClient = new OsmTileClient(cacheDirectory: directory);
            swap.Restart();
            await diskClient.LoadTilesAsync(options, AllLayers);
            var diskMs = swap.Elapsed.TotalMilliseconds;

            var mapOptions = new OsmTileMapOptions
            {
                BoundingBox4326 = box,
                IncludeBuildings = true,
                IncludeRoads = true,
                IncludeWater = true,
                IncludeGreen = true,
                IncludeRail = true
            };

            CollectGarbage();
            var allocatedBefore = GC.GetTotalAllocatedBytes(true);
            swap.Restart();
            var data = OsmTileMapping.Map(cold, mapOptions);
            swap.Stop();
            var firstMapMs = swap.Elapsed.TotalMilliseconds;
            var mapSamples = new List<double>(iterations);
            for (var i = 0; i < iterations; i++)
            {
                swap.Restart();
                data = OsmTileMapping.Map(cold, mapOptions);
                swap.Stop();
                mapSamples.Add(swap.Elapsed.TotalMilliseconds);
            }
            var allocatedBytes = GC.GetTotalAllocatedBytes(true) - allocatedBefore;
            CollectGarbage();
            var retainedAfter = GC.GetTotalMemory(false);

            var features = data.Buildings.Count + data.Roads.Count + data.WaterAreas.Count + data.GreenAreas.Count + data.Rails.Count;
            Console.WriteLine(
                FormattableString.Invariant($"{label}: z{cold.Zoom}, {cold.Tiles.Count} tiles, {cold.Metrics.ResponseBytes / 1024.0:0.#} KiB, ") +
                FormattableString.Invariant($"{cold.Metrics.HttpRequestsStarted} requests; cold {coldMs:0.##} ms, disk-warm {diskMs:0.##} ms, memory-warm {memoryMs:0.##} ms"));
            Console.WriteLine(
                FormattableString.Invariant($"  {TimingText("map", firstMapMs, mapSamples)} -> {features} features ") +
                FormattableString.Invariant($"(b{data.Buildings.Count} r{data.Roads.Count}/{data.Roads.Select(r => r.Id).Distinct().Count()}ids ") +
                FormattableString.Invariant($"w{data.WaterAreas.Count} g{data.GreenAreas.Count} rail{data.Rails.Count}/{data.Rails.Select(r => r.Id).Distinct().Count()}ids), ") +
                FormattableString.Invariant($"parse {data.Metrics.ParseMilliseconds} ms") +
                (string.IsNullOrEmpty(data.StatusNote) ? "" : $"; note: {data.StatusNote}"));
            Console.WriteLine(
                FormattableString.Invariant($"  map memory: {allocatedBytes / 1024.0 / 1024.0:0.##} MiB cumulative allocations over {iterations + 1} runs; ") +
                FormattableString.Invariant($"{retainedAfter / 1024.0 / 1024.0:0.##} MiB retained process managed total after forced GC (not mapping-only)"));
            TopologyProxy(data, iterations);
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
    private static void TopologyProxy(OsmDataSet data, int iterations)
    {
        var first = MeasureTopology(data);
        var samples = new List<TopologyMeasurement>(iterations);
        for (var i = 0; i < iterations; i++)
            samples.Add(MeasureTopology(data));

        Console.WriteLine(FormattableString.Invariant(
            $"  topology proxy: {first.RoadCount} roads in {first.RoadGroups} groups, {first.WaterRingCount} water rings"));
        Console.WriteLine("    " + TimingText("total", first.TotalMilliseconds, samples.Select(s => s.TotalMilliseconds).ToList()));
        Console.WriteLine("    " + TimingText("partition", first.PartitionMilliseconds, samples.Select(s => s.PartitionMilliseconds).ToList()));
        Console.WriteLine("    " + TimingText("union", first.UnionMilliseconds, samples.Select(s => s.UnionMilliseconds).ToList()) +
            FormattableString.Invariant($"; processor topology first {first.TopologyMilliseconds:0.##} ms"));
    }

    private static TopologyMeasurement MeasureTopology(OsmDataSet data)
    {
        var factory = new GeometryFactory();
        var roads = data.Roads.Select(r => factory.CreateLineString(
            r.CenterLine.Points.Select(p => new Coordinate(p.X, p.Y)).ToArray())).Cast<Geometry>().ToList();
        var water = data.WaterAreas.SelectMany(w => w.OuterRings.Select(ring =>
            (Geometry)factory.CreatePolygon(ring.Points.Select(p => new Coordinate(p.X, p.Y)).ToArray()))).ToList();
        var processor = new OsmGeometryProcessor();
        var total = Stopwatch.StartNew();
        var partition = Stopwatch.StartNew();
        var roadGroups = processor.Partition(roads);
        partition.Stop();
        var union = Stopwatch.StartNew();
        foreach (var group in processor.Partition(water))
            processor.Union(group);
        union.Stop();
        total.Stop();
        return new TopologyMeasurement(
            total.Elapsed.TotalMilliseconds,
            partition.Elapsed.TotalMilliseconds,
            union.Elapsed.TotalMilliseconds,
            processor.Statistics.TopologyMilliseconds,
            roads.Count,
            roadGroups.Count,
            water.Count);
    }

    private static string TimingText(string label, double first, IReadOnlyList<double> repeated)
    {
        var ordered = repeated.OrderBy(sample => sample).ToArray();
        var middle = ordered.Length / 2;
        var median = ordered.Length % 2 == 0
            ? (ordered[middle - 1] + ordered[middle]) / 2
            : ordered[middle];
        return FormattableString.Invariant(
            $"{label} first {first:0.##} ms; repeated min/median/max {ordered[0]:0.##}/{median:0.##}/{ordered[^1]:0.##} ms (n={repeated.Count})");
    }

    private static void CollectGarbage()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static void DecodeIsolated()
    {
        var directory = Path.Combine("sandbox", "fixtures", "osm-tiles");
        var tiles = Directory.GetFiles(directory, "z14-*.pbf").Select(File.ReadAllBytes).ToList();
        foreach (var (name, filter) in new (string, ISet<string>?)[]
        {
            ("all layers", null),
            ("building only", new HashSet<string>(StringComparer.Ordinal) { "building" })
        })
        {
            var swap = Stopwatch.StartNew();
            for (var i = 0; i < DecodeIterations; i++)
                foreach (var tile in tiles)
                    MvtDecoder.Decode(tile, filter);
            var perTile = swap.Elapsed.TotalMilliseconds / (DecodeIterations * tiles.Count);
            Console.WriteLine(FormattableString.Invariant(
                $"decode isolated ({name}): {perTile:0.##} ms/tile over {tiles.Count} fixture tiles x {DecodeIterations}"));
        }
    }

    private sealed record TopologyMeasurement(
        double TotalMilliseconds,
        double PartitionMilliseconds,
        double UnionMilliseconds,
        double TopologyMilliseconds,
        int RoadCount,
        int RoadGroups,
        int WaterRingCount);
}
