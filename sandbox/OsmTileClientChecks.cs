using System.Net;
using System.Text;
using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

/// <summary>
/// Offline checks for OsmTileClient against the recorded OpenFreeMap fixtures,
/// served by a fake HTTP handler. No public service is contacted.
/// </summary>
internal static class OsmTileClientChecks
{
    private const string Host = "http://provider.test";
    private const string TileJsonUrl = Host + "/planet";
    private const string TemplateUrl = Host + "/planet/{z}/{x}/{y}.pbf";
    private static readonly BoundingBox2D Study = new(13.400, 52.520, 13.405, 52.525);
    private static readonly HashSet<string> NeededLayers = new(StringComparer.Ordinal)
        { "building", "transportation", "water", "waterway", "landcover", "landuse", "park" };

    private sealed class Handler : HttpMessageHandler
    {
        internal int TileJsonCalls;
        internal int TileCalls;
        internal string? FailTilePrefix;
        internal bool BadTileJson;
        internal int OversizedBytes;
        private readonly string _tileJson;
        private readonly Dictionary<string, byte[]> _tiles = new(StringComparer.Ordinal);

        internal Handler(string tileJson, Dictionary<string, byte[]> tiles) { _tileJson = tileJson; _tiles = tiles; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!.ToString();
            if (url == TileJsonUrl)
            {
                Interlocked.Increment(ref TileJsonCalls);
                return Task.FromResult(BadTileJson ? Text("this is not json") : Text(_tileJson));
            }
            if (url.StartsWith(Host + "/planet/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref TileCalls);
                var key = url[(Host + "/planet/").Length..];
                if (FailTilePrefix is not null && key.StartsWith(FailTilePrefix, StringComparison.Ordinal))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
                if (!_tiles.TryGetValue(key, out var bytes))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                if (OversizedBytes > 0) bytes = new byte[OversizedBytes];
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage Text(string text) =>
            new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    }

    private static void Need(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static async Task RunAsync()
    {
        var checks = 0;
        async Task Check(string name, Func<Task> run) { await run(); checks++; Console.WriteLine("PASS " + name); }

        var fixtureDirectory = Path.Combine("sandbox", "fixtures", "osm-tiles");
        var tileJsonRaw = File.ReadAllText(Path.Combine(fixtureDirectory, "tilejson.json"));
        const string originalStamp = "https://tiles.openfreemap.org/planet/20261220_080001_pt";
        Need(tileJsonRaw.Contains(originalStamp, StringComparison.Ordinal), "Recorded TileJSON lost its build stamp.");
        var tileJson = tileJsonRaw.Replace(originalStamp, Host + "/planet", StringComparison.Ordinal);
        var tiles = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(fixtureDirectory, "z14-*.pbf"))
        {
            var parts = Path.GetFileNameWithoutExtension(file).Split('-');
            tiles[$"14/{parts[1]}/{parts[2]}.pbf"] = File.ReadAllBytes(file);
        }
        Need(tiles.Count == 4, "Expected 4 recorded tiles.");

        var cacheDirectory = Path.Combine(Path.GetTempPath(), "rhinospatial-tileclient-" + Guid.NewGuid().ToString("N"));
        try
        {
            var handler = new Handler(tileJson, tiles);
            using var http = new HttpClient(handler);
            var client = new OsmTileClient(http, cacheDirectory: cacheDirectory);
            var options = new OsmTileRequestOptions { SourceUrl = TileJsonUrl, BoundingBox4326 = Study };

            await Check("Discovery, parallel fetch and decode produce the four recorded tiles", async () =>
            {
                var result = await client.LoadTilesAsync(options, NeededLayers);
                Need(result.Zoom == 14, $"Expected z14, got z{result.Zoom}.");
                Need(result.TemplateUrl == TemplateUrl, "Template URL was not resolved from TileJSON.");
                Need(result.Tiles.Count == 4, $"Expected 4 tiles, got {result.Tiles.Count}.");
                Need(handler.TileJsonCalls == 1 && handler.TileCalls == 4,
                    $"Unexpected request counts: tilejson {handler.TileJsonCalls}, tiles {handler.TileCalls}.");
                var buildings = result.Tiles.Sum(t => t.Layers.First(l => l.Name == "building").Features.Count);
                Need(buildings == 657, $"Expected 657 building features, got {buildings}.");
                Need(result.Tiles.All(t => t.Layers.All(l => NeededLayers.Contains(l.Name))),
                    "Layer filter leaked an unneeded layer.");
                Need(result.Metrics.HttpRequestsStarted == 5,
                    $"Discovery and four tiles should report five requests, got {result.Metrics.HttpRequestsStarted}.");
                Need(result.Metrics.ResponseBytes == Encoding.UTF8.GetByteCount(tileJson) + tiles.Values.Sum(tile => tile.Length),
                    "TileJSON or tile response bytes were omitted from metrics.");
                Need(Directory.GetFiles(cacheDirectory, "*.pbf").Length == 4, "Disk cache did not store 4 tiles.");
            });

            await Check("Second load reuses TileJSON and memory cache without HTTP", async () =>
            {
                var result = await client.LoadTilesAsync(options, NeededLayers);
                Need(result.Tiles.Count == 4, "Second load lost tiles.");
                Need(handler.TileJsonCalls == 1 && handler.TileCalls == 4,
                    $"Second load hit HTTP: tilejson {handler.TileJsonCalls}, tiles {handler.TileCalls}.");
                Need(result.Metrics.HttpRequestsStarted == 0 && result.Metrics.ResponseBytes == 0,
                    "A memory-cached load reported new network work.");
            });

            await Check("A category toggle re-decodes instead of reusing wrongly filtered layers", async () =>
            {
                var handler3 = new Handler(tileJson, tiles);
                using var http3 = new HttpClient(handler3);
                var dir3 = Path.Combine(Path.GetTempPath(), "rhinospatial-tileclient-" + Guid.NewGuid().ToString("N"));
                var client3 = new OsmTileClient(http3, cacheDirectory: dir3);
                var buildingsOnly = new HashSet<string>(StringComparer.Ordinal) { "building" };
                var first = await client3.LoadTilesAsync(options, buildingsOnly);
                Need(first.Tiles.All(t => t.Layers.All(l => l.Name == "building")), "First load leaked layers.");
                var second = await client3.LoadTilesAsync(options, NeededLayers);
                Need(second.Tiles.All(t => t.Layers.Any(l => l.Name == "transportation")),
                    "Category toggle reused layers decoded with the previous filter.");
                var third = await client3.LoadTilesAsync(options, buildingsOnly);
                Need(third.Tiles.All(t => t.Layers.All(l => l.Name == "building")),
                    "Narrowing the filter reused layers decoded with a wider filter.");
            });

            await Check("A fresh client reuses the disk cache without tile HTTP", async () =>
            {
                using var http2 = new HttpClient(handler);
                var client2 = new OsmTileClient(http2, cacheDirectory: cacheDirectory);
                var result = await client2.LoadTilesAsync(options, NeededLayers);
                Need(result.Tiles.Count == 4, "Disk-cached load lost tiles.");
                Need(handler.TileJsonCalls == 2, $"Expected one TileJSON re-fetch for the new client, got {handler.TileJsonCalls}.");
                Need(handler.TileCalls == 4, $"Disk cache was bypassed: {handler.TileCalls} tile requests.");
                var buildings = result.Tiles.Sum(t => t.Layers.First(l => l.Name == "building").Features.Count);
                Need(buildings == 657, "Disk-cached decode changed building count.");
            });

            await Check("Custom tile expiration survives disk-to-memory promotion", async () =>
            {
                var directory = Path.Combine(Path.GetTempPath(), "rhinospatial-tileclient-" + Guid.NewGuid().ToString("N"));
                try
                {
                    var handler4 = new Handler(tileJson, tiles);
                    var now = DateTimeOffset.UtcNow;
                    var options4 = new OsmTileRequestOptions
                    {
                        SourceUrl = TemplateUrl,
                        BoundingBox4326 = Study,
                        CacheLifetime = TimeSpan.FromHours(2)
                    };
                    var firstClient = new OsmTileClient(new HttpClient(handler4), cacheDirectory: directory,
                        utcNow: () => now);
                    await firstClient.LoadTilesAsync(options4, NeededLayers);
                    Need(handler4.TileCalls == 4, $"Initial custom-tile load made {handler4.TileCalls} requests.");
                    now = now.AddHours(1);
                    var promotingClient = new OsmTileClient(new HttpClient(handler4), cacheDirectory: directory,
                        utcNow: () => now);
                    await promotingClient.LoadTilesAsync(options4, NeededLayers);
                    Need(handler4.TileCalls == 4, "The unexpired disk entry was not promoted into memory.");
                    now = now.AddMinutes(90);
                    await promotingClient.LoadTilesAsync(options4, NeededLayers);
                    Need(handler4.TileCalls == 8,
                        $"Disk promotion reset the original expiration: {handler4.TileCalls} tile requests.");
                }
                finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
            });

            await Check("A direct template URL skips TileJSON discovery", async () =>
            {
                var direct = new OsmTileRequestOptions { SourceUrl = TemplateUrl, BoundingBox4326 = Study };
                var before = handler.TileJsonCalls;
                var result = await client.LoadTilesAsync(direct, NeededLayers);
                Need(result.Tiles.Count == 4 && handler.TileJsonCalls == before, "Template input triggered discovery.");
            });

            await Check("Pre-cancellation stops the load", async () =>
            {
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                var threw = false;
                try { await client.LoadTilesAsync(options, NeededLayers, token: cts.Token); }
                catch (OperationCanceledException) { threw = true; }
                Need(threw, "Pre-canceled load did not throw OperationCanceledException.");
            });

            await Check("The per-tile byte limit is a distinct resource limit", async () =>
            {
                handler.OversizedBytes = 1024;
                using var http2 = new HttpClient(handler);
                var fresh = new OsmTileClient(http2, cacheDirectory: Path.Combine(cacheDirectory, "limited"));
                var limited = new OsmTileRequestOptions { SourceUrl = TemplateUrl, BoundingBox4326 = Study, MaxTileBytes = 100 };
                var threw = false;
                try { await fresh.LoadTilesAsync(limited, NeededLayers); }
                catch (ServiceLimitException) { threw = true; }
                finally { handler.OversizedBytes = 0; }
                Need(threw, "Oversized tile did not throw ServiceLimitException.");
            });

            await Check("Warm memory entries obey a reduced byte limit", async () =>
            {
                var warmHandler = new Handler(tileJson, tiles);
                var directory = Path.Combine(cacheDirectory, "warm-limit");
                var warmClient = new OsmTileClient(new HttpClient(warmHandler), cacheDirectory: directory);
                var normal = new OsmTileRequestOptions { SourceUrl = TemplateUrl, BoundingBox4326 = Study };
                await warmClient.LoadTilesAsync(normal, NeededLayers);
                Need(warmHandler.TileCalls == 4, "The warm-cache fixture did not load four tiles.");
                var threw = false;
                try
                {
                    await warmClient.LoadTilesAsync(normal with { MaxTileBytes = 100 }, NeededLayers);
                }
                catch (ServiceLimitException) { threw = true; }
                Need(threw, "A warm memory entry bypassed the reduced per-tile byte limit.");
                Need(warmHandler.TileCalls == 4, "The reduced-limit memory rejection performed new tile HTTP.");
            });

            await Check("Corrupt disk tiles are deleted and refreshed", async () =>
            {
                var corruptHandler = new Handler(tileJson, tiles);
                var directory = Path.Combine(cacheDirectory, "corrupt");
                var options5 = new OsmTileRequestOptions { SourceUrl = TemplateUrl, BoundingBox4326 = Study };
                var firstClient = new OsmTileClient(new HttpClient(corruptHandler), cacheDirectory: directory);
                await firstClient.LoadTilesAsync(options5, NeededLayers);
                var payloads = new[]
                {
                    new byte[] { 0x1A, 0x05, 0x01, 0x02 },
                    new byte[] { 0x1A, 0xFF, 0xFF, 0xFF, 0xFF, 0x07 }
                };
                var payloadIndex = 0;
                foreach (var file in Directory.GetFiles(directory, "*.pbf"))
                    File.WriteAllBytes(file, payloads[payloadIndex++ % payloads.Length]);
                var coldClient = new OsmTileClient(new HttpClient(corruptHandler), cacheDirectory: directory);
                var refreshed = await coldClient.LoadTilesAsync(options5, NeededLayers);
                Need(refreshed.Tiles.Count == 4 && corruptHandler.TileCalls == 8,
                    $"Corrupt disk entries were not refreshed: tiles {refreshed.Tiles.Count}, calls {corruptHandler.TileCalls}");
                foreach (var file in Directory.GetFiles(directory, "*.pbf"))
                    Need(MvtDecoder.Decode(File.ReadAllBytes(file), NeededLayers).Count > 0,
                        "A corrupt disk entry remained after the refresh.");
            });

            await Check("A failing tile names the tile in the error", async () =>
            {
                handler.FailTilePrefix = "14/8802/";
                using var http2 = new HttpClient(handler);
                var fresh = new OsmTileClient(http2, cacheDirectory: Path.Combine(cacheDirectory, "failing"));
                var threw = false;
                try { await fresh.LoadTilesAsync(new OsmTileRequestOptions { SourceUrl = TemplateUrl, BoundingBox4326 = Study }, NeededLayers); }
                catch (InvalidOperationException ex) { threw = ex.Message.Contains("z14/8802", StringComparison.Ordinal); }
                finally { handler.FailTilePrefix = null; }
                Need(threw, "Failing tile did not produce an error naming z14/8802.");
            });

            await Check("The zoom budget throws a clear limit for huge areas", async () =>
            {
                var huge = new OsmTileRequestOptions
                {
                    SourceUrl = TileJsonUrl,
                    BoundingBox4326 = new BoundingBox2D(-180, -85, 180, 85),
                    MaxTiles = 1
                };
                var hugeClient = new OsmTileClient(new HttpClient(handler),
                    cacheDirectory: Path.Combine(cacheDirectory, "huge"));
                var threw = false;
                var tileCallsBefore = handler.TileCalls;
                var discoveryCallsBefore = handler.TileJsonCalls;
                try { await hugeClient.LoadTilesAsync(huge, NeededLayers); }
                catch (ServiceLimitException) { threw = true; }
                Need(threw, "Huge area with one-tile budget did not throw ServiceLimitException.");
                Need(handler.TileCalls == tileCallsBefore && handler.TileJsonCalls == discoveryCallsBefore,
                    "A rejected huge selection performed HTTP work before enforcing its tile budget.");
            });

            await Check("Inverted latitude bounds fail before discovery", async () =>
            {
                var invertedClient = new OsmTileClient(new HttpClient(handler),
                    cacheDirectory: Path.Combine(cacheDirectory, "inverted"));
                var inverted = new OsmTileRequestOptions
                {
                    SourceUrl = TileJsonUrl,
                    BoundingBox4326 = new BoundingBox2D(13.400, 52.525, 13.405, 52.520)
                };
                var tileCallsBefore = handler.TileCalls;
                var discoveryCallsBefore = handler.TileJsonCalls;
                var threw = false;
                try { await invertedClient.LoadTilesAsync(inverted, NeededLayers); }
                catch (InvalidDataException) { threw = true; }
                Need(threw, "Inverted latitude bounds returned a tile result instead of an error.");
                Need(handler.TileCalls == tileCallsBefore && handler.TileJsonCalls == discoveryCallsBefore,
                    "Inverted latitude bounds performed HTTP before validation.");
            });

            await Check("Malformed TileJSON fails honestly", async () =>
            {
                handler.BadTileJson = true;
                using var http2 = new HttpClient(handler);
                var client2 = new OsmTileClient(http2, cacheDirectory: Path.Combine(cacheDirectory, "other"));
                var threw = false;
                try { await client2.LoadTilesAsync(options, NeededLayers); }
                catch (InvalidDataException) { threw = true; }
                finally { handler.BadTileJson = false; }
                Need(threw, "Malformed TileJSON did not throw InvalidDataException.");
            });

            await Check("A reported world-copy context requests its equivalent real tiles", async () =>
            {
                var reported = new BoundingBox2D(-216.531386, -5.509288, -216.488299, -5.479215);
                var worldTiles = new Dictionary<string, byte[]>(tiles, StringComparer.Ordinal);
                var payload = tiles.Values.First();
                var expected = new HashSet<(int X, int Y)>();
                for (var y = 8441; y <= 8443; y++)
                for (var x = 14721; x <= 14723; x++)
                {
                    worldTiles[$"14/{x}/{y}.pbf"] = payload;
                    expected.Add((x, y));
                }
                var worldHandler = new Handler(tileJson, worldTiles);
                using var worldHttp = new HttpClient(worldHandler);
                var worldClient = new OsmTileClient(worldHttp, cacheDirectory: Path.Combine(cacheDirectory, "world-copy"));
                var result = await worldClient.LoadTilesAsync(new OsmTileRequestOptions
                {
                    SourceUrl = TemplateUrl,
                    BoundingBox4326 = reported
                }, NeededLayers);
                Need(result.Tiles.Count == expected.Count && result.Tiles.All(tile => expected.Contains((tile.X, tile.Y))),
                    $"The world-copy context requested the wrong tiles: {string.Join(";", result.Tiles.Select(tile => $"{tile.X}/{tile.Y}"))}.");
                Need(worldHandler.TileCalls == expected.Count,
                    $"Expected {expected.Count} real tile requests, got {worldHandler.TileCalls}.");
            });

            Console.WriteLine($"OSM tile client checks passed ({checks} cases).");
        }
        finally
        {
            if (Directory.Exists(cacheDirectory)) Directory.Delete(cacheDirectory, true);
        }
    }
}
