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
/// depends on this query.
/// </summary>
public sealed class OsmEnrichmentClient
{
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

    private readonly HttpClient _http;
    private readonly ServiceRequestPolicy _policy;
    private readonly TimeSpan _requestTimeout;
    private readonly TileDiskCache _disk;

    public OsmEnrichmentClient(HttpClient? http = null, ServiceRequestPolicy? policy = null,
        string? cacheDirectory = null, TimeSpan? requestTimeout = null)
    {
        _http = http ?? SharedHttp;
        _policy = policy ?? new ServiceRequestPolicy();
        _policy.Validate();
        _requestTimeout = requestTimeout ?? OsmBuildingEnrichment.DefaultTimeout;
        if (_requestTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(requestTimeout));
        _disk = new TileDiskCache(cacheDirectory ?? DefaultCacheDirectory(), ".json");
    }

    public sealed record Result(IReadOnlyList<OsmEnrichmentWay> Ways, int HttpRequests, long ResponseBytes);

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
        var query = OsmBuildingEnrichment.BuildQuery(box);
        var cacheKey = "enrich|" + query;
        if (_disk.TryRead(cacheKey, OsmBuildingEnrichment.MaxResponseBytes, out var cached))
            return new Result(OsmBuildingEnrichment.ParseResponse(Encoding.UTF8.GetString(cached)), 0, 0);
        if (_failures.TryGetValue(cacheKey, out var failure) && DateTimeOffset.UtcNow - failure.Utc < FailureCacheLifetime)
            throw failure.Error;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(_requestTimeout);
        Exception? lastError = null;
        foreach (var endpoint in Endpoints)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var bytes = await SendOnce(endpoint, query, deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
                var ways = OsmBuildingEnrichment.ParseResponse(Encoding.UTF8.GetString(bytes));
                _disk.Store(cacheKey, bytes);
                return new Result(ways, 1, bytes.Length);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
            {
                var timeout = new TimeoutException("The OSM attribute enrichment exceeded its time limit.");
                _failures[cacheKey] = (DateTimeOffset.UtcNow, timeout);
                throw timeout;
            }
            catch (Exception ex) when (IsRetryable(ex))
            { lastError = ex; }
        }
        if (lastError is not null) _failures[cacheKey] = (DateTimeOffset.UtcNow, lastError);
        throw lastError ?? new InvalidOperationException("The OSM attribute enrichment failed.");
    }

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
        HttpRequestException http => http.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout,
        _ => false
    };
}
