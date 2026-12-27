using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace RhinoSpatial.Core;

public sealed record OsmTileRequestOptions
{
    /// <summary>TileJSON URL or a {z}/{x}/{y} tile URL template. Empty uses the built-in provider.</summary>
    public string SourceUrl { get; init; } = string.Empty;
    public BoundingBox2D BoundingBox4326 { get; init; } = new(0.0, 0.0, 0.0, 0.0);
    public int MinZoom { get; init; } = 13;
    public int MaxZoom { get; init; } = 14;
    public int MaxTiles { get; init; } = 64;
    public int MaxTileBytes { get; init; } = 16 * 1024 * 1024;
    /// <summary>Null uses seven days for explicit sources and no expiry for the built-in immutable tiles.</summary>
    public TimeSpan? CacheLifetime { get; init; }
}

public sealed record OsmTileData(int Zoom, int X, int Y, IReadOnlyList<MvtLayer> Layers);

public sealed record OsmTileLoadResult(IReadOnlyList<OsmTileData> Tiles, string TemplateUrl, int Zoom)
{
    public OsmLoadMetrics Metrics { get; init; } = new();
}

/// <summary>
/// Loads vector tiles for a study box: TileJSON discovery with a bounded
/// refresh interval, bounded-parallel fetching, a disk cache keyed by the
/// build-stamped (immutable) tile URL, and a bounded memory cache of decoded
/// layers. Tile URLs are immutable per provider build, so a cached file is
/// valid by presence and length; no content revalidation is needed. Decoded
/// layers depend on the layer filter, so the memory cache key includes the
/// filter signature; the disk cache stores raw bytes and stays filter-independent.
/// </summary>
public sealed class OsmTileClient
{
    public const string DefaultTileJsonUrl = "https://tiles.openfreemap.org/planet";
    private static readonly TimeSpan TileJsonLifetime = TimeSpan.FromHours(12);
    private static readonly TimeSpan CustomTileLifetime = TimeSpan.FromDays(7);
    private const int MaxTileJsonBytes = 1024 * 1024;
    private const int MaxParallelFetches = 6;

    private static readonly HttpClient SharedHttp = CreateHttpClient();
    private static readonly TileMemoryCache SharedMemory = new();
    private static readonly ConcurrentDictionary<string, TileJsonEntry> SharedTileJson = new();

    private readonly HttpClient _http;
    private readonly ServiceRequestPolicy _policy;
    private readonly TileMemoryCache _memory;
    private readonly ConcurrentDictionary<string, TileJsonEntry> _tileJson;
    private readonly TileDiskCache _disk;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly SemaphoreSlim _fetchGate = new(MaxParallelFetches, MaxParallelFetches);

    private sealed record TileJsonEntry(string TemplateUrl, DateTimeOffset FetchedUtc);

    private sealed class FetchCounter
    {
        internal int Requests;
        internal long Bytes;
    }

    public OsmTileClient(HttpClient? http = null, ServiceRequestPolicy? policy = null, string? cacheDirectory = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        var shared = http is null && policy is null && cacheDirectory is null && utcNow is null;
        _http = http ?? SharedHttp;
        _policy = policy ?? new ServiceRequestPolicy();
        _policy.Validate();
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _memory = shared ? SharedMemory : new TileMemoryCache(_utcNow);
        _tileJson = shared ? SharedTileJson : new ConcurrentDictionary<string, TileJsonEntry>();
        _disk = new TileDiskCache(cacheDirectory ?? DefaultCacheDirectory(), utcNow: _utcNow);
    }

    private static string DefaultCacheDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RhinoSpatial", "OsmTileCache");

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RhinoSpatial", "1.0"));
        return client;
    }

    public Task<OsmTileLoadResult> LoadTilesAsync(OsmTileRequestOptions options, ISet<string>? layerFilter = null,
        Action<string>? progress = null, CancellationToken token = default) =>
        ServiceRequests.RunAsync(_policy, token, ct => LoadTilesCoreAsync(options, layerFilter, progress, ct));

    private async Task<OsmTileLoadResult> LoadTilesCoreAsync(OsmTileRequestOptions options, ISet<string>? layerFilter,
        Action<string>? progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.BoundingBox4326);
        if (options.MaxTileBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options), "MaxTileBytes must be positive.");
        if (options.CacheLifetime is { } configuredLifetime && configuredLifetime <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "CacheLifetime must be positive.");
        var cacheLifetime = options.CacheLifetime ??
            (string.IsNullOrWhiteSpace(options.SourceUrl) ? (TimeSpan?)null : CustomTileLifetime);
        var boundingBox = OsmLongitudeInterval.Normalize(options.BoundingBox4326);
        var zoom = TileMath.SelectZoom(boundingBox, options.MinZoom, options.MaxZoom, options.MaxTiles);
        var tiles = TileMath.TilesCovering(boundingBox, zoom, options.MaxTiles);
        var counter = new FetchCounter();
        var templateUrl = await ResolveTemplateAsync(options.SourceUrl, counter, token).ConfigureAwait(false);
        progress?.Invoke($"OSM tiles: {tiles.Count} tile(s) at z{zoom}");
        // Decoded layers depend on the filter, so memory entries are keyed by
        // filter signature as well as URL. Null (all layers) and an empty
        // filter must not share entries.
        var memoryPrefix = layerFilter is null
            ? "*"
            : string.Join(",", layerFilter.OrderBy(name => name, StringComparer.Ordinal));
        var loaded = await Task.WhenAll(tiles.Select(t => LoadOneAsync(templateUrl, zoom, t.X, t.Y,
            options.MaxTileBytes, cacheLifetime, layerFilter, memoryPrefix, progress, counter, token))).ConfigureAwait(false);
        return new OsmTileLoadResult(loaded, templateUrl, zoom)
        {
            Metrics = new OsmLoadMetrics { HttpRequestsStarted = counter.Requests, ResponseBytes = counter.Bytes }
        };
    }

    private async Task<OsmTileData> LoadOneAsync(string templateUrl, int zoom, int x, int y, int maxTileBytes,
        TimeSpan? cacheLifetime, ISet<string>? layerFilter, string memoryPrefix, Action<string>? progress,
        FetchCounter counter, CancellationToken token)
    {
        var url = templateUrl.Replace("{z}", zoom.ToString()).Replace("{x}", x.ToString()).Replace("{y}", y.ToString());
        var memoryKey = memoryPrefix + "|" + url;
        if (_memory.TryGet(memoryKey, out var cached, cacheLifetime, maxTileBytes))
        {
            progress?.Invoke($"OSM tiles: z{zoom}/{x}/{y} from memory cache");
            return new OsmTileData(zoom, x, y, cached);
        }
        if (_disk.TryRead(url, maxTileBytes, out var diskBytes, out var diskStoredUtc, cacheLifetime))
        {
            try
            {
                var layers = MvtDecoder.Decode(diskBytes, layerFilter);
                _memory.Store(memoryKey, layers, diskBytes.Length, diskStoredUtc);
                progress?.Invoke($"OSM tiles: z{zoom}/{x}/{y} from disk cache");
                return new OsmTileData(zoom, x, y, layers);
            }
            catch (Exception ex) when (ex is InvalidDataException or OverflowException)
            {
                _disk.Delete(url);
            }
        }
        await _fetchGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (_memory.TryGet(memoryKey, out var raced, cacheLifetime, maxTileBytes))
                return new OsmTileData(zoom, x, y, raced);
            progress?.Invoke($"OSM tiles: fetching z{zoom}/{x}/{y}");
            byte[] bytes;
            try
            {
                Interlocked.Increment(ref counter.Requests);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                bytes = await ServiceRequests.SendAsync(_http, request, _policy, token, async (response, ct) =>
                {
                    await ServiceRequests.EnsureSuccessAsync(response, ct).ConfigureAwait(false);
                    using var output = new MemoryStream();
                    await ServiceRequests.CopyAsync(response.Content, output, maxTileBytes, ct).ConfigureAwait(false);
                    return output.ToArray();
                }).ConfigureAwait(false);
                Interlocked.Add(ref counter.Bytes, bytes.Length);
            }
            catch (ServiceLimitException) { throw; }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"OSM tile z{zoom}/{x}/{y} timed out: {ex.Message}", ex);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException($"OSM tile z{zoom}/{x}/{y} could not be loaded: {ex.Message}", ex);
            }
            IReadOnlyList<MvtLayer> decoded;
            try { decoded = MvtDecoder.Decode(bytes, layerFilter); }
            catch (Exception ex) when (ex is InvalidDataException or OverflowException)
            {
                throw new InvalidDataException($"OSM tile z{zoom}/{x}/{y}: {ex.Message}", ex);
            }
            _disk.Store(url, bytes);
            _memory.Store(memoryKey, decoded, bytes.Length);
            return new OsmTileData(zoom, x, y, decoded);
        }
        finally { _fetchGate.Release(); }
    }

    private async Task<string> ResolveTemplateAsync(string sourceUrl, FetchCounter counter, CancellationToken token)
    {
        var source = string.IsNullOrWhiteSpace(sourceUrl) ? DefaultTileJsonUrl : sourceUrl.Trim();
        if (source.Contains("{z}", StringComparison.Ordinal) &&
            source.Contains("{x}", StringComparison.Ordinal) &&
            source.Contains("{y}", StringComparison.Ordinal))
            return source;
        if (_tileJson.TryGetValue(source, out var entry) && _utcNow() - entry.FetchedUtc <= TileJsonLifetime)
            return entry.TemplateUrl;
        string text;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, source);
            Interlocked.Increment(ref counter.Requests);
            text = await ServiceRequests.SendAsync(_http, request, _policy, token, async (response, ct) =>
            {
                await ServiceRequests.EnsureSuccessAsync(response, ct).ConfigureAwait(false);
                var content = await ServiceRequests.TextWithLengthAsync(response, MaxTileJsonBytes, ct).ConfigureAwait(false);
                Interlocked.Add(ref counter.Bytes, content.Bytes);
                return content.Text;
            }).ConfigureAwait(false);
        }
        catch (ServiceLimitException) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"The OSM tile source {source} could not be read: {ex.Message}", ex);
        }
        string template;
        try
        {
            using var document = JsonDocument.Parse(text);
            template = document.RootElement.GetProperty("tiles")[0].GetString() ?? string.Empty;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new InvalidDataException($"The OSM tile source {source} did not return a valid TileJSON document.", ex);
        }
        if (!template.Contains("{z}", StringComparison.Ordinal) ||
            !template.Contains("{x}", StringComparison.Ordinal) ||
            !template.Contains("{y}", StringComparison.Ordinal))
            throw new InvalidDataException($"The OSM tile source {source} advertised no usable {{z}}/{{x}}/{{y}} tile template.");
        _tileJson[source] = new TileJsonEntry(template, _utcNow());
        return template;
    }

    private sealed class TileMemoryCache
    {
        private sealed record Entry(IReadOnlyList<MvtLayer> Layers, long Bytes, DateTimeOffset StoredUtc);
        private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
        private readonly Func<DateTimeOffset> _utcNow;
        private readonly object _sync = new();

        internal TileMemoryCache(Func<DateTimeOffset>? utcNow = null)
        {
            _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        }
        private long _bytes;
        private const int MaxEntries = 256;
        private const long MaxBytes = 256L * 1024 * 1024;

        internal bool TryGet(string url, out IReadOnlyList<MvtLayer> layers, TimeSpan? lifetime, long maxBytes)
        {
            if (_entries.TryGetValue(url, out var entry))
            {
                if (!lifetime.HasValue || _utcNow() - entry.StoredUtc <= lifetime.Value)
                {
                    if (entry.Bytes > maxBytes)
                        throw new ServiceLimitException($"The cached OSM tile exceeds its per-tile byte limit ({entry.Bytes} > {maxBytes} bytes).");
                    layers = entry.Layers;
                    return true;
                }
                lock (_sync)
                {
                    if (_entries.TryGetValue(url, out var current) && ReferenceEquals(current, entry) &&
                        _entries.TryRemove(url, out var removed))
                        _bytes -= removed.Bytes;
                }
            }
            layers = null!;
            return false;
        }

        internal void Store(string url, IReadOnlyList<MvtLayer> layers, long bytes, DateTimeOffset? storedUtc = null)
        {
            lock (_sync)
            {
                if (_entries.TryRemove(url, out var old)) _bytes -= old.Bytes;
                while (_entries.Count > 0 && (_entries.Count >= MaxEntries || _bytes + bytes > MaxBytes))
                {
                    var oldest = _entries.MinBy(p => p.Value.StoredUtc);
                    if (_entries.TryRemove(oldest.Key, out var removed)) _bytes -= removed.Bytes;
                }
                if (bytes <= MaxBytes)
                {
                    _entries[url] = new Entry(layers, bytes, storedUtc ?? _utcNow());
                    _bytes += bytes;
                }
            }
        }
    }
}
