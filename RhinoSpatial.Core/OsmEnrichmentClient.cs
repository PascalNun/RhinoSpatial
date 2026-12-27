using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace RhinoSpatial.Core;

/// <summary>
/// Runs the optional OSM attribute enrichment query (Overpass POST) with a hard
/// request budget, a disk cache keyed by the query text, and failover to a
/// mirror endpoint on capacity errors (the public instances report 502/503 when
/// busy). Any failure is honest: callers treat an exception as "enrichment
/// unavailable" and keep the tile-only data, so the fast tile path never
/// depends on this query. LoadWaysWithFallbackAsync additionally offers a
/// bounded, explicitly reported cached fallback after a timeout.
/// </summary>
public sealed class OsmEnrichmentClient
{
    /// <summary>Maximum age of cached successful responses, including timeout fallback.</summary>
    public TimeSpan CacheLifetime { get; init; } = TimeSpan.FromDays(7);

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    // Public Overpass instances contend for capacity; a busy primary fails over
    // to the mirror within the same request budget.
    private static readonly string[] Endpoints =
    {
        OsmBuildingEnrichment.DefaultEndpoint,
        "https://overpass.kumi.systems/api/interpreter"
    };

    // A failed query is remembered briefly so repeat solves of the same area do
    // not re-pay the failure cost against an already-contended public server.
    private static readonly TimeSpan FailureCacheLifetime = TimeSpan.FromMinutes(2);
    private readonly ConcurrentDictionary<string, (DateTimeOffset Utc, Exception Error)> _failures = new(StringComparer.Ordinal);

    // Large areas are queried in cells: the public instances scan the bbox
    // spatially, so one large query scales badly while small cells stay fast
    // when the server has capacity (measured 2026-12-24: 46-52 s for a 4-tile
    // box vs 0.3 s for a small box at the same moment). Cells are cached
    // individually, so repeat loads stay instant. Parallelism stays low because
    // the public instances rate-limit aggressive concurrency (HTTP 429).
    private const int MaxParallelCells = 3;
    private const int MaxCells = 64;
    private const double MaxCellLatDegrees = 0.0075; // ~800 m
    private static readonly TimeSpan MaxTotalBudget = TimeSpan.FromSeconds(60);

    // A timeout can still use earlier responses without another network wait.
    // Bound the offline scan because the cache is shared by all studied areas.
    private const int MaxCachedFallbackFiles = 16;
    private const long MaxCachedFallbackBytes = 16 * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly ServiceRequestPolicy _policy;
    private readonly TimeSpan _requestTimeout;
    private readonly TileDiskCache _disk;
    private readonly string _cacheDirectory;
    private readonly Func<DateTimeOffset> _utcNow;

    public OsmEnrichmentClient(HttpClient? http = null, ServiceRequestPolicy? policy = null,
        string? cacheDirectory = null, TimeSpan? requestTimeout = null, Func<DateTimeOffset>? utcNow = null)
    {
        _http = http ?? SharedHttp;
        _policy = policy ?? new ServiceRequestPolicy();
        _policy.Validate();
        _requestTimeout = requestTimeout ?? OsmBuildingEnrichment.DefaultTimeout;
        if (_requestTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        _cacheDirectory = cacheDirectory ?? DefaultCacheDirectory();
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _disk = new TileDiskCache(_cacheDirectory, ".json", _utcNow);
    }

    public sealed record Result(IReadOnlyList<OsmEnrichmentWay> Ways, int HttpRequests, long ResponseBytes,
        bool UsedCachedFallback = false, int CachedFiles = 0);

    private static string DefaultCacheDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RhinoSpatial", "OsmEnrichmentCache");

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RhinoSpatial", "1.0"));
        return client;
    }

    public async Task<Result> LoadWaysAsync(BoundingBox2D box, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(box);
        if (CacheLifetime <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(CacheLifetime));
        box = OsmLongitudeInterval.Normalize(box);
        var cells = CellGrid(box);
        if (cells.Count == 1)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(_requestTimeout);
            return await LoadCellAsync(OsmBuildingEnrichment.BuildQuery(box), token, deadline.Token).ConfigureAwait(false);
        }

        using var totalDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        totalDeadline.CancelAfter(BudgetFor(cells.Count));
        using var stop = new CancellationTokenSource();
        using var effectiveDeadline = CancellationTokenSource.CreateLinkedTokenSource(totalDeadline.Token, stop.Token);
        using var gate = new SemaphoreSlim(MaxParallelCells, MaxParallelCells);
        var failureSource = new TaskCompletionSource<(Exception Error, bool DeadlineExpired)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = cells.Select(cell => RunCell(cell)).ToArray();
        var all = Task.WhenAll(tasks);
        await Task.WhenAny(all, failureSource.Task).ConfigureAwait(false);

        if (token.IsCancellationRequested)
        {
            await ObserveWorkers();
            token.ThrowIfCancellationRequested();
        }
        // A published non-timeout failure wins over a sibling timeout, unless
        // the total deadline had already expired when the failure was published.
        if (failureSource.Task.IsCompleted && !failureSource.Task.Result.DeadlineExpired)
        {
            var failure = failureSource.Task.Result.Error;
            stop.Cancel();
            await ObserveWorkers();
            token.ThrowIfCancellationRequested();
            throw failure;
        }

        Result[]? results = null;
        Exception? error = null;
        try { results = await all.ConfigureAwait(false); }
        catch (Exception ex) { error = ex; }

        // Re-check after draining: all and failureSource can complete together.
        if (token.IsCancellationRequested)
            token.ThrowIfCancellationRequested();
        if (failureSource.Task.IsCompleted && !failureSource.Task.Result.DeadlineExpired)
            throw failureSource.Task.Result.Error;
        if (totalDeadline.IsCancellationRequested && !token.IsCancellationRequested)
            throw new TimeoutException("The OSM attribute enrichment exceeded its time limit.");
        if (error is not null)
            throw error;
        if (results is null)
            throw new InvalidOperationException("The enrichment workers returned no result.");
        try { totalDeadline.Token.ThrowIfCancellationRequested(); }
        catch (OperationCanceledException) when (totalDeadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // Cells still waiting on the gate when the budget expires must
            // surface as a timeout, not as a user cancellation.
            throw new TimeoutException("The OSM attribute enrichment exceeded its time limit.");
        }

        async Task ObserveWorkers()
        {
            try { await all.ConfigureAwait(false); }
            catch (Exception)
            {
                // Secondary cancellations and errors are observed so no worker
                // is left running; the prioritized failure is reported below.
            }
        }

        async Task<Result> RunCell(BoundingBox2D cell)
        {
            try
            {
                return await LoadCellGuarded(cell, token, effectiveDeadline.Token, stop.Token, gate)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not TimeoutException)
            {
                failureSource.TrySetResult((ex, totalDeadline.IsCancellationRequested));
                throw;
            }
        }

        // Ways crossing cell borders arrive once per cell; ids are stable, so
        // the union dedupes exactly. Order by id keeps the result deterministic.
        var ways = new Dictionary<long, OsmEnrichmentWay>();
        foreach (var result in results)
        foreach (var way in result.Ways)
            ways.TryAdd(way.Id, way);
        return new Result(ways.Values.OrderBy(way => way.Id).ToList(),
            results.Sum(result => result.HttpRequests), results.Sum(result => result.ResponseBytes));
    }

    /// <summary>
    /// Loads ways normally, but after a timeout makes one bounded offline pass
    /// over recent cached responses. The fallback makes no network request;
    /// callers must still match ways to footprints and report partial coverage.
    /// </summary>
    public async Task<Result> LoadWaysWithFallbackAsync(BoundingBox2D box, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(box);
        box = OsmLongitudeInterval.Normalize(box);
        try
        {
            return await LoadWaysAsync(box, token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            var cached = ReadCachedWays(box, token);
            if (cached.Ways.Count == 0) throw;
            return new Result(cached.Ways, 0, 0, true, cached.FilesRead);
        }
    }

    private sealed record CachedWays(IReadOnlyList<OsmEnrichmentWay> Ways, int FilesRead);

    private CachedWays ReadCachedWays(BoundingBox2D box, CancellationToken token)
    {
        var ways = new Dictionary<long, OsmEnrichmentWay>();
        var filesRead = 0;
        long bytesRead = 0;
        List<FileInfo> files;
        try
        {
            // Newest responses win when the same way occurs in several cells.
            files = Directory.EnumerateFiles(_cacheDirectory, "*.json")
                .Select(path => new FileInfo(path))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Take(MaxCachedFallbackFiles)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CachedWays(Array.Empty<OsmEnrichmentWay>(), 0);
        }

        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (file.Length <= 0 || file.Length > MaxCachedFallbackBytes ||
                    bytesRead + file.Length > MaxCachedFallbackBytes ||
                    _utcNow() - file.LastWriteTimeUtc > CacheLifetime) continue;
                var bytes = File.ReadAllBytes(file.FullName);
                bytesRead += bytes.Length;
                var parsed = OsmBuildingEnrichment.ParseResponse(Encoding.UTF8.GetString(bytes));
                filesRead++;
                foreach (var way in parsed)
                    if (Intersects(box, way.Geometry)) ways.TryAdd(way.Id, way);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                InvalidDataException or System.Text.Json.JsonException)
            {
                // A damaged or concurrently replaced entry must not hide the
                // original timeout or prevent older entries being used.
            }
        }
        return new CachedWays(ways.Values.OrderBy(way => way.Id).ToList(), filesRead);
    }

    private static bool Intersects(BoundingBox2D box, IReadOnlyList<Coordinate2D> points)
    {
        if (points.Count == 0) return false;
        var minX = points[0].X;
        var maxX = points[0].X;
        var minY = points[0].Y;
        var maxY = points[0].Y;
        foreach (var point in points)
        {
            minX = Math.Min(minX, point.X);
            maxX = Math.Max(maxX, point.X);
            minY = Math.Min(minY, point.Y);
            maxY = Math.Max(maxY, point.Y);
        }
        return maxX >= box.MinX && minX <= box.MaxX && maxY >= box.MinY && minY <= box.MaxY;
    }

    private async Task<Result> LoadCellGuarded(BoundingBox2D cell, CancellationToken userToken,
        CancellationToken effectiveToken, CancellationToken stopToken, SemaphoreSlim gate)
    {
        await gate.WaitAsync(effectiveToken).ConfigureAwait(false);
        try
        {
            return await LoadCellAsync(OsmBuildingEnrichment.BuildQuery(cell), userToken, effectiveToken, stopToken)
                .ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private async Task<Result> LoadCellAsync(string query, CancellationToken userToken, CancellationToken effectiveToken,
        CancellationToken stopToken = default)
    {
        var cacheKey = "enrich|" + query;
        if (_disk.TryRead(cacheKey, OsmBuildingEnrichment.MaxResponseBytes, out var cached, out _, CacheLifetime))
        {
            try { return new Result(OsmBuildingEnrichment.ParseResponse(Encoding.UTF8.GetString(cached)), 0, 0); }
            catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException)
            {
                _disk.Delete(cacheKey);
            }
        }
        if (_failures.TryGetValue(cacheKey, out var failure) && _utcNow() - failure.Utc < FailureCacheLifetime)
            throw failure.Error;

        Exception? lastError = null;
        var attempts = 0;
        long responseBytes = 0;
        foreach (var endpoint in Endpoints)
        {
            userToken.ThrowIfCancellationRequested();
            attempts++;
            try
            {
                var bytes = await SendOnce(endpoint, query, effectiveToken).ConfigureAwait(false);
                responseBytes += bytes.Length;
                effectiveToken.ThrowIfCancellationRequested();
                var ways = OsmBuildingEnrichment.ParseResponse(Encoding.UTF8.GetString(bytes));
                _disk.Store(cacheKey, bytes);
                return new Result(ways, attempts, responseBytes);
            }
            catch (OperationCanceledException) when (effectiveToken.IsCancellationRequested &&
                !userToken.IsCancellationRequested && !stopToken.IsCancellationRequested)
            {
                var timeout = new TimeoutException("The OSM attribute enrichment exceeded its time limit.");
                _failures[cacheKey] = (_utcNow(), timeout);
                throw timeout;
            }
            catch (Exception ex) when (IsRetryable(ex))
            { lastError = ex; }
        }
        if (lastError is not null) _failures[cacheKey] = (_utcNow(), lastError);
        throw lastError ?? new InvalidOperationException("The OSM attribute enrichment failed.");
    }

    // Cells of at most ~800 m latitude; the longitude span is widened by
    // 1/cos(latitude) so cells stay roughly square on the ground. Areas needing
    // more than MaxCells cells fall back to one query (which will usually
    // exceed its budget and degrade honestly).
    public static List<BoundingBox2D> CellGrid(BoundingBox2D box)
    {
        ArgumentNullException.ThrowIfNull(box);
        box = OsmLongitudeInterval.Normalize(box);
        var midLat = (box.MinY + box.MaxY) / 2.0;
        var maxCellLonDegrees = MaxCellLatDegrees / Math.Max(0.2, Math.Cos(midLat * Math.PI / 180.0));
        var rows = Math.Max(1, (int)Math.Ceiling((box.MaxY - box.MinY) / MaxCellLatDegrees));
        var cols = Math.Max(1, (int)Math.Ceiling((box.MaxX - box.MinX) / maxCellLonDegrees));
        if ((long)rows * cols > MaxCells)
            return new List<BoundingBox2D> { box };
        var cells = new List<BoundingBox2D>(rows * cols);
        var cellLat = (box.MaxY - box.MinY) / rows;
        var cellLon = (box.MaxX - box.MinX) / cols;
        for (var row = 0; row < rows; row++)
        for (var col = 0; col < cols; col++)
            cells.Add(new BoundingBox2D(
                box.MinX + col * cellLon, box.MinY + row * cellLat,
                box.MinX + (col + 1) * cellLon, box.MinY + (row + 1) * cellLat));
        return cells;
    }

    // Small areas keep the single-query budget; larger grids get more time,
    // capped, because their first load may legitimately need several rounds.
    private TimeSpan BudgetFor(int cells) => cells <= 4
        ? _requestTimeout
        : TimeSpan.FromTicks(Math.Min(MaxTotalBudget.Ticks, _requestTimeout.Ticks + (cells - 4) * TimeSpan.FromSeconds(5).Ticks));

    private async Task<byte[]> SendOnce(string endpoint, string query, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("data", query) })
        };
        // The optional query gets its own budget instead of the policy default,
        // so a slow enrichment cannot stall the tile load behind it.
        var policy = _policy with { RequestTimeout = _requestTimeout };
        return await ServiceRequests.SendAsync(_http, request, policy, token, async (response, ct) =>
        {
            await ServiceRequests.EnsureSuccessAsync(response, ct).ConfigureAwait(false);
            using var output = new MemoryStream();
            await ServiceRequests.CopyAsync(response.Content, output, OsmBuildingEnrichment.MaxResponseBytes, ct).ConfigureAwait(false);
            return output.ToArray();
        }).ConfigureAwait(false);
    }

    private static bool IsRetryable(Exception ex) => ex switch
    {
        TimeoutException => true,
        InvalidDataException => true,
        System.Text.Json.JsonException => true,
        HttpRequestException http => http.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout,
        _ => false
    };
}
