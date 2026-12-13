using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace RhinoSpatial.Core
{
    public class OsmClient
    {
        private static readonly string[] DefaultOverpassUrls =
        {
            "https://overpass-api.de/api/interpreter",
            "https://overpass.private.coffee/api/interpreter"
        };

        private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);
        private static readonly OsmCache SharedCache = new();
        private readonly OsmCache _cache;
        private readonly HttpClient _http;
        private readonly ServiceRequestPolicy _policy;
        private static readonly OsmRelationCache SharedRelations = new();
        private static readonly OsmRequestCoordinator SharedCoordinator = new();
        private readonly OsmRelationCache _relations;
        private readonly OsmRequestCoordinator _coordinator;
        private sealed record Payload(string Text, long Bytes);
        private sealed class NonJsonResponseException : IOException
        {
            public NonJsonResponseException() : base("The OSM server did not return JSON data. Retry later or use a smaller area.") { }
        }
        private sealed class LoadState
        {
            internal readonly HashSet<string> NonJsonEndpoints = new(StringComparer.OrdinalIgnoreCase);
            internal int Requests;
            internal long Bytes;
            internal readonly System.Diagnostics.Stopwatch Parsing = new();
            internal readonly OsmRelationResolver Relations;
            internal LoadState(OsmRelationCache cache) => Relations = new(cache);
            internal OsmLoadMetrics Metrics => new() { HttpRequestsStarted = Requests, ResponseBytes = Bytes, ParseMilliseconds = Parsing.ElapsedMilliseconds, RelationsFetched = Relations.Fetched, RelationsReused = Relations.Reused };
        }

        public OsmClient() : this(null) { }
        public OsmClient(HttpClient? http, ServiceRequestPolicy? policy = null)
        {
            _http = http ?? SharedHttpClient;
            _policy = policy ?? new ServiceRequestPolicy();
            _policy.Validate();
            _cache = http is null && policy is null ? SharedCache : new();
            _relations = http is null && policy is null ? SharedRelations : new();
            _coordinator = http is null && policy is null ? SharedCoordinator : new();
        }

        private static readonly HttpClient SharedHttpClient = new()
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        private sealed record CacheEntry(OsmDataSet DataSet, DateTimeOffset StoredAtUtc, long Coordinates, long EstimatedBytes);
        private sealed class OsmCache
        {
            internal readonly ConcurrentDictionary<OsmRequestOptions, CacheEntry> Entries = new();
            private readonly object _sync = new();
            private long _coordinates;
            private long _estimatedBytes;
            internal void Store(OsmRequestOptions key, OsmDataSet data, DateTimeOffset storedAt, CancellationToken token)
            {
                var weight = OsmDataAccumulator.Coordinates(data);
                var tags = data.Buildings.Concat(data.WaterAreas).Concat(data.GreenAreas).Select(a => a.Tags)
                    .Concat(data.Roads.Concat(data.Rails).Select(l => l.Tags));
                var estimatedBytes = weight * 40 + tags.Sum(t => 128L + t.Sum(p => 64L + (p.Key.Length + (p.Value?.Length ?? 0)) * 2L));
                token.ThrowIfCancellationRequested();
                lock (_sync)
                {
                    if (Entries.TryRemove(key, out var old)) { _coordinates -= old.Coordinates; _estimatedBytes -= old.EstimatedBytes; }
                    while (Entries.Count > 0 && (Entries.Count >= 64 || _coordinates + weight > 4000000 || _estimatedBytes + estimatedBytes > 128L * 1024 * 1024))
                    {
                        var oldest = Entries.MinBy(p => p.Value.StoredAtUtc);
                        if (Entries.TryRemove(oldest.Key, out var removed)) { _coordinates -= removed.Coordinates; _estimatedBytes -= removed.EstimatedBytes; }
                    }
                    if (weight <= 4000000 && estimatedBytes <= 128L * 1024 * 1024)
                    {
                        Entries[key] = new CacheEntry(data, storedAt, weight, estimatedBytes);
                        _coordinates += weight;
                        _estimatedBytes += estimatedBytes;
                    }
                }
            }
        }
        private sealed record QueryBatch(OsmRequestOptions Options, string CategoryLabel, string Label);

        static OsmClient()
        {
            SharedHttpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RhinoSpatial", "1.0"));
            SharedHttpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }

        public Task<OsmDataSet> LoadDataAsync(OsmRequestOptions options) => LoadDataAsync(options, CancellationToken.None);
        public Task<OsmDataSet> LoadDataAsync(OsmRequestOptions options, CancellationToken token) => LoadDataAsync(options, null, token);
        public Task<OsmDataSet> LoadDataAsync(OsmRequestOptions options, Action<string>? progress, CancellationToken token = default) =>
            ServiceRequests.RunAsync(_policy, token, async ct =>
            {
                var state = new LoadState(_relations);
                var result = await LoadDataCoreAsync(options, progress, state, ct).ConfigureAwait(false);
                return result with { Metrics = state.Metrics };
            });

        private async Task<OsmDataSet> LoadDataCoreAsync(OsmRequestOptions options, Action<string>? progress, LoadState state, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!options.IncludeBuildings &&
                !options.IncludeRoads &&
                !options.IncludeWater &&
                !options.IncludeGreen &&
                !options.IncludeRail)
            {
                return CreateEmptyDataSet();
            }

            var cacheKey = BuildCacheKey(options);
            if (TryGetCachedDataSet(cacheKey, allowStale: false, out var freshCachedDataSet))
            {
                progress?.Invoke("OSM: reused recent data");
                return freshCachedDataSet with { StatusNote = "Reused recent OSM data for the unchanged area and categories." };
            }

            var started = DateTimeOffset.UtcNow;
            var oldest = started;
            var accumulator = new OsmDataAccumulator();
            string? statusNote = null;
            var failureMessages = new List<string>();
            var unavailableCategories = new List<string>();
            var cachedCategories = new List<string>();
            var successfulBatches = 0;
            var unavailableEndpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var batchIndex = 0;

            try
            {
                // Only complete responses are stored. A requested layer is covered
                // even if its list is empty. Never extend its lifetime on reuse.
                var remaining = options;
                foreach (var pair in _cache.Entries
                    .Where(e => e.Key.BaseUrl == cacheKey.BaseUrl && e.Key.BoundingBox4326 == cacheKey.BoundingBox4326 &&
                                started - e.Value.StoredAtUtc <= CacheLifetime)
                    .OrderByDescending(e => e.Value.StoredAtUtc))
                {
                    token.ThrowIfCancellationRequested();
                    var covered = pair.Key;
                    var missing = remaining with
                    {
                        IncludeBuildings = remaining.IncludeBuildings && !covered.IncludeBuildings,
                        IncludeRoads = remaining.IncludeRoads && !covered.IncludeRoads,
                        IncludeWater = remaining.IncludeWater && !covered.IncludeWater,
                        IncludeGreen = remaining.IncludeGreen && !covered.IncludeGreen,
                        IncludeRail = remaining.IncludeRail && !covered.IncludeRail
                    };
                    if (missing == remaining) continue;
                    if (successfulBatches == 0 && CountRequestedCategories(missing) == 0)
                    {
                        progress?.Invoke("OSM: reused recent data for selected layers");
                        return Filter(pair.Value.DataSet, remaining) with { StatusNote = "Reused recent OSM data for the selected layers." };
                    }
                    Add(Filter(pair.Value.DataSet, remaining));
                    successfulBatches++;
                    if (pair.Value.StoredAtUtc < oldest) oldest = pair.Value.StoredAtUtc;
                    remaining = missing;
                    if (CountRequestedCategories(remaining) == 0) break;
                }
                if (successfulBatches > 0)
                {
                    progress?.Invoke("OSM: reused recent data for selected layers");
                    statusNote = "Reused recent OSM data for unchanged layers.";
                }
                var queryBatches = BuildQueryBatches(remaining);
                foreach (var queryBatch in queryBatches)
                {
                    token.ThrowIfCancellationRequested();
                    var batchCacheKey = BuildCacheKey(queryBatch.Options);
                    progress?.Invoke($"OSM: {queryBatch.Label} ({++batchIndex}/{queryBatches.Count})");

                    try
                    {
                        if (_cache.Entries.TryGetValue(batchCacheKey, out var freshBatch) && DateTimeOffset.UtcNow - freshBatch.StoredAtUtc <= CacheLifetime)
                        {
                            Add(freshBatch.DataSet);
                            if (freshBatch.StoredAtUtc < oldest) oldest = freshBatch.StoredAtUtc;
                            successfulBatches++;
                            continue;
                        }
                        var batchResult = await LoadBatchAsync(queryBatch, failureMessages, unavailableEndpoints, progress, state, token).ConfigureAwait(false);
                        successfulBatches++;
                        Add(batchResult.DataSet);
                        if (batchCacheKey != cacheKey)
                            _cache.Store(batchCacheKey, batchResult.DataSet, DateTimeOffset.UtcNow, token);

                        if (!string.IsNullOrWhiteSpace(batchResult.StatusNote) &&
                            (statusNote is null || !statusNote.Contains(batchResult.StatusNote, StringComparison.Ordinal)))
                            statusNote = statusNote is null ? batchResult.StatusNote : $"{statusNote} {batchResult.StatusNote}";
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException && !token.IsCancellationRequested && (
                        TryGetCachedDataSet(batchCacheKey, allowStale: true, out var cachedBatchDataSet) ||
                        TryGetCachedCategoryDataSet(cacheKey, queryBatch.CategoryLabel, out cachedBatchDataSet)))
                    {
                        Add(cachedBatchDataSet);
                        cachedCategories.Add(queryBatch.CategoryLabel);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException && !token.IsCancellationRequested)
                    {
                        unavailableCategories.Add(queryBatch.CategoryLabel);
                    }
                }

                var combinedDataSet = accumulator.Build();
                if (combinedDataSet.Buildings.Count == 0 &&
                    combinedDataSet.Roads.Count == 0 &&
                    combinedDataSet.WaterAreas.Count == 0 &&
                    combinedDataSet.GreenAreas.Count == 0 &&
                    combinedDataSet.Rails.Count == 0 && successfulBatches == 0)
                {
                    throw new InvalidOperationException(BuildFailureMessage(failureMessages));
                }

                if (unavailableCategories.Count > 0)
                {
                    var distinctUnavailableCategories = unavailableCategories
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    var unavailableNote =
                        $"OSM data is incomplete for {string.Join(", ", distinctUnavailableCategories)}.";
                    if (failureMessages.Count > 0) unavailableNote += " " + failureMessages[^1];
                    statusNote = string.IsNullOrWhiteSpace(statusNote)
                        ? unavailableNote
                        : $"{statusNote} {unavailableNote}";
                    unavailableCategories = distinctUnavailableCategories;
                }

                if (cachedCategories.Count > 0)
                {
                    cachedCategories = cachedCategories
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    var cachedNote =
                        $"Using cached OSM data for: {string.Join(", ", cachedCategories)}.";
                    statusNote = string.IsNullOrWhiteSpace(statusNote)
                        ? cachedNote
                        : $"{statusNote} {cachedNote}";
                }

                var cleanCachedDataSet = combinedDataSet with
                {
                    StatusNote = string.Empty,
                    UnavailableCategories = new List<string>(),
                    CachedCategories = new List<string>()
                };
                token.ThrowIfCancellationRequested();
                if (unavailableCategories.Count == 0 && cachedCategories.Count == 0)
                    _cache.Store(cacheKey, cleanCachedDataSet, oldest, token);

                if (!string.IsNullOrWhiteSpace(statusNote))
                {
                    return combinedDataSet with
                    {
                        StatusNote = statusNote,
                        UnavailableCategories = unavailableCategories,
                        CachedCategories = cachedCategories
                    };
                }

                return combinedDataSet with
                {
                    UnavailableCategories = unavailableCategories,
                    CachedCategories = cachedCategories
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException && !token.IsCancellationRequested && TryGetCachedDataSet(cacheKey, allowStale: true, out var staleCachedDataSet))
            {
                return staleCachedDataSet with
                {
                    StatusNote = "Using cached OSM result because the live OSM service was temporarily unavailable.",
                    CachedCategories = new[] { options.IncludeBuildings ? "Buildings" : "", options.IncludeRoads ? "Roads" : "", options.IncludeWater ? "Water" : "", options.IncludeGreen ? "Green" : "", options.IncludeRail ? "Rail" : "" }.Where(v => v.Length > 0).ToList()
                };
            }

            throw new InvalidOperationException(BuildFailureMessage(failureMessages));
            void Add(OsmDataSet data)
            {
                accumulator.Add(data);
                if (accumulator.PointCount > _policy.MaximumOsmCoordinates || accumulator.FeatureCount > _policy.MaximumOsmElements)
                    throw new ServiceLimitException("The combined OSM study exceeds its geometry limit. Reduce the study area.");
            }
        }

        private async Task<(OsmDataSet DataSet, string StatusNote)> LoadBatchAsync(QueryBatch queryBatch, List<string> failureMessages, HashSet<string> unavailableEndpoints, Action<string>? progress, LoadState state, CancellationToken token)
        {
            var query = BuildOverpassQuery(queryBatch.Options);
            var candidateBaseUrls = ResolveCandidateBaseUrls(queryBatch.Options.BaseUrl);

            foreach (var candidateBaseUrl in candidateBaseUrls)
            {
                if (unavailableEndpoints.Contains(candidateBaseUrl)) continue;
                var backoff = _coordinator.GetRemainingBackoff(candidateBaseUrl);
                if (backoff > TimeSpan.Zero) { failureMessages.Add($"{queryBatch.Label}: server backoff; retry in {Math.Ceiling(backoff.TotalSeconds)} seconds."); continue; }
                var maxAttempts = ShouldRetryEndpoints(queryBatch.Options.BaseUrl) ? 2 : 1;
                progress?.Invoke($"OSM: {queryBatch.Label} via {new Uri(candidateBaseUrl).Host}");

                for (var attempt = 0; attempt < maxAttempts; attempt++)
                {
                    try
                    {
                        var response = await PostQueryAsync(candidateBaseUrl, query, state, progress, token).ConfigureAwait(false);
                        using var selector = ReadResponseElements(response.Text, state, token);
                        var elements = selector.Elements;
                        var dataSet = ParseTimed(elements.Where(e => ElementType(e) != "relation").ToArray(), queryBatch.Options);
                        var all = queryBatch.Options with { IncludeBuildings = true, IncludeRoads = true, IncludeWater = true, IncludeGreen = true, IncludeRail = true };
                        var relations = await state.Relations.ResolveAsync(candidateBaseUrl, elements, async (relationQuery, ct) =>
                        {
                            progress?.Invoke("OSM: completing relation boundaries");
                            var body = await PostQueryAsync(candidateBaseUrl, relationQuery, state, progress, ct).ConfigureAwait(false);
                            return ReadResponseElements(body.Text, state, ct);
                        }, values => ParseTimed(values, all), queryBatch.Options.TimeoutSeconds, token).ConfigureAwait(false);
                        var batch = new OsmDataAccumulator(); batch.Add(dataSet);
                        foreach (var relation in relations) batch.Add(Filter(relation, queryBatch.Options));
                        dataSet = batch.Build(); CheckDataBudget(dataSet);
                        OsmDataSet ParseTimed(IReadOnlyList<JsonElement> values, OsmRequestOptions options)
                        {
                            state.Parsing.Start();
                            try { return ParseElements(values, options, token); }
                            finally { state.Parsing.Stop(); }
                        }
                        state.NonJsonEndpoints.Remove(candidateBaseUrl);
                        return (dataSet, BuildEndpointStatusNote(candidateBaseUrl, queryBatch.Options.BaseUrl));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not ServiceLimitException && !token.IsCancellationRequested)
                    {
                        failureMessages.Add($"{queryBatch.Label}: {ex.Message}");

                        // One error page can be specific to a tile. Stop after a second one in this load.
                        if (ex is NonJsonResponseException && !state.NonJsonEndpoints.Add(candidateBaseUrl))
                        { unavailableEndpoints.Add(candidateBaseUrl); break; }

                        // Rate limiting requires backoff, not an immediate duplicate request.
                        if (ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests } ||
                            _coordinator.GetRemainingBackoff(candidateBaseUrl) > TimeSpan.Zero)
                        { unavailableEndpoints.Add(candidateBaseUrl); break; }
                        if (attempt + 1 < maxAttempts && IsTransientFailure(ex))
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)), token).ConfigureAwait(false);
                            continue;
                        }

                        if (ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.BadGateway or System.Net.HttpStatusCode.ServiceUnavailable })
                            unavailableEndpoints.Add(candidateBaseUrl);
                        break;
                    }
                }
            }

            throw new InvalidOperationException(BuildFailureMessage(failureMessages));
        }

        private async Task<Payload> PostQueryAsync(string baseUrl, string query, LoadState state, Action<string>? progress, CancellationToken token)
        {
            var payload = await _coordinator.RunAsync(query, baseUrl, async ct =>
            {
                Interlocked.Increment(ref state.Requests);
                using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["data"] = query });
                using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl) { Content = content };
                return await ServiceRequests.SendAsync(_http, request, _policy, ct, async (response, transferToken) =>
                {
                    if (response.StatusCode is System.Net.HttpStatusCode.TooManyRequests or System.Net.HttpStatusCode.ServiceUnavailable)
                    {
                        var retry = response.Headers.RetryAfter;
                        var delay = retry?.Delta ?? (retry?.Date is { } date ? date - DateTimeOffset.UtcNow : TimeSpan.Zero);
                        if (delay > TimeSpan.Zero) _coordinator.ReportBackoff(baseUrl, delay);
                    }
                    await ServiceRequests.EnsureSuccessAsync(response, transferToken).ConfigureAwait(false);
                    var body = await ServiceRequests.TextWithLengthAsync(response, _policy.MaximumOsmBytes, transferToken).ConfigureAwait(false);
                    return new Payload(body.Text, body.Bytes);
                }).ConfigureAwait(false);
            }, token, progress).ConfigureAwait(false);
            state.Bytes += payload.Bytes;
            if (state.Bytes > 128L * 1024 * 1024) throw new ServiceLimitException("The OSM study exceeded 128 MiB of response data. No partial study was returned.");
            return payload;
        }

        private static string ElementType(JsonElement element) => element.TryGetProperty("type", out var type) ? type.GetString() ?? "" : "";
        private static OsmDataSet Filter(OsmDataSet data, OsmRequestOptions options) => new(
            options.IncludeBuildings ? data.Buildings : new(), options.IncludeRoads ? data.Roads : new(),
            options.IncludeWater ? data.WaterAreas : new(), options.IncludeGreen ? data.GreenAreas : new(), options.IncludeRail ? data.Rails : new());

        private static string BuildOverpassQuery(OsmRequestOptions options)
        {
            var bbox = FormatOverpassBoundingBox(options.BoundingBox4326);
            var builder = new StringBuilder();
            var relations = new StringBuilder();

            builder.Append("[out:json][timeout:");
            builder.Append(Math.Max(10, options.TimeoutSeconds));
            builder.Append("];(");

            if (options.IncludeBuildings)
            {
                AppendAreaQuery(builder, "way", "\"building\"", bbox);
                AppendAreaQuery(relations, "relation", "\"building\"", bbox);
                AppendAreaQuery(builder, "way", "\"building:part\"", bbox);
                AppendAreaQuery(relations, "relation", "\"building:part\"", bbox);
            }

            if (options.IncludeRoads)
            {
                builder.Append("way[\"highway\"~\"^(motorway|trunk|primary|secondary|tertiary|motorway_link|trunk_link|primary_link|secondary_link|tertiary_link|residential|service|unclassified)$\"]");
                builder.Append(bbox);
                builder.Append(';');
            }

            if (options.IncludeWater)
            {
                AppendAreaQuery(builder, "way", "\"natural\"=\"water\"", bbox);
                AppendAreaQuery(relations, "relation", "\"natural\"=\"water\"", bbox);
                AppendAreaQuery(builder, "way", "\"water\"~\"^(river|canal|lake|pond|reservoir)$\"", bbox);
                AppendAreaQuery(relations, "relation", "\"water\"~\"^(river|canal|lake|pond|reservoir)$\"", bbox);
                AppendAreaQuery(builder, "way", "\"landuse\"=\"reservoir\"", bbox);
                AppendAreaQuery(relations, "relation", "\"landuse\"=\"reservoir\"", bbox);
                AppendAreaQuery(builder, "way", "\"waterway\"=\"riverbank\"", bbox);
                AppendAreaQuery(relations, "relation", "\"waterway\"=\"riverbank\"", bbox);
            }

            if (options.IncludeGreen)
            {
                AppendAreaQuery(builder, "way", "\"landuse\"~\"^(grass|meadow)$\"", bbox);
                AppendAreaQuery(relations, "relation", "\"landuse\"~\"^(grass|meadow)$\"", bbox);
                AppendAreaQuery(builder, "way", "\"leisure\"=\"park\"", bbox);
                AppendAreaQuery(relations, "relation", "\"leisure\"=\"park\"", bbox);
                AppendAreaQuery(builder, "way", "\"natural\"~\"^(wood|grassland)$\"", bbox);
                AppendAreaQuery(relations, "relation", "\"natural\"~\"^(wood|grassland)$\"", bbox);
            }

            if (options.IncludeRail)
            {
                builder.Append("way[\"railway\"~\"^(rail|light_rail|tram|subway|narrow_gauge)$\"]");
                builder.Append(bbox);
                builder.Append(';');
            }

            builder.Append(");out geom;");
            if (relations.Length > 0) builder.Append('(').Append(relations).Append(");out tags;");
            return builder.ToString();
        }

        private static void AppendAreaQuery(StringBuilder builder, string elementType, string filter, string bbox)
        {
            builder.Append(elementType);
            builder.Append('[');
            builder.Append(filter);
            builder.Append(']');
            builder.Append(bbox);
            builder.Append(';');
        }

        private static string FormatOverpassBoundingBox(BoundingBox2D boundingBox)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"({boundingBox.MinY},{boundingBox.MinX},{boundingBox.MaxY},{boundingBox.MaxX})");
        }

        private OsmElementResponse ReadResponseElements(string responseText, LoadState state, CancellationToken token)
        {
            if (!responseText.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal))
                throw new NonJsonResponseException();

            token.ThrowIfCancellationRequested();
            state.Parsing.Start();
            JsonDocument? document = null;
            try
            {
                document = JsonDocument.Parse(responseText);
                if (document.RootElement.TryGetProperty("remark", out var remark) && !string.IsNullOrWhiteSpace(remark.ToString()))
                    throw new InvalidDataException("The OSM service reported an incomplete query: " + remark.ToString()[..Math.Min(512, remark.ToString().Length)]);

                if (!document.RootElement.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("The OSM response has no valid elements array.");
                if (elements.GetArrayLength() > _policy.MaximumOsmElements)
                    throw new ServiceLimitException("The OSM response exceeds its element limit.");

                long coordinates = 0;
                var values = new List<JsonElement>(elements.GetArrayLength());
                foreach (var element in elements.EnumerateArray())
                {
                    CountInputCoordinates(element, ref coordinates, token);
                    values.Add(element);
                }
                token.ThrowIfCancellationRequested();
                return new OsmElementResponse(document, values);
            }
            catch { document?.Dispose(); throw; }
            finally { state.Parsing.Stop(); }
        }

        private static OsmDataSet ParseElements(IReadOnlyList<JsonElement> elementsElement, OsmRequestOptions options, CancellationToken token)
        {
            var buildings = new List<OsmAreaFeature>();
            var roads = new List<OsmLinearFeature>();
            var waterAreas = new List<OsmAreaFeature>();
            var greenAreas = new List<OsmAreaFeature>();
            var rails = new List<OsmLinearFeature>();

            foreach (var element in elementsElement)
            {
                token.ThrowIfCancellationRequested();
                var tags = ReadTags(element);
                if (tags.Count == 0)
                {
                    continue;
                }

                var type = element.TryGetProperty("type", out var typeElement)
                    ? typeElement.GetString() ?? string.Empty
                    : string.Empty;
                var id = element.TryGetProperty("id", out var idElement) && idElement.TryGetInt64(out var parsedId)
                    ? parsedId
                    : 0L;

                (List<LinearRing> OuterRings, List<LinearRing> InnerRings)? decodedArea = null;
                (List<LinearRing> OuterRings, List<LinearRing> InnerRings) Area() => decodedArea ??= ReadAreaGeometry(element, type, token);

                if (options.IncludeBuildings && IsBuilding(tags))
                {
                    var area = Area();
                    if (area.OuterRings.Count > 0)
                        buildings.Add(new OsmAreaFeature(id, area.OuterRings, area.InnerRings, tags) { SourceType = type });
                }

                if (options.IncludeRoads &&
                    tags.TryGetValue("highway", out var highwayValue) &&
                    IsRoad(highwayValue) &&
                    TryReadLineString(element, out var roadCenterLine, token))
                {
                    roads.Add(new OsmLinearFeature(id, roadCenterLine, tags) { SourceType = type });
                }

                if (options.IncludeWater)
                {
                    if (IsWaterArea(tags))
                    {
                        var areaGeometry = Area();
                        if (areaGeometry.OuterRings.Count > 0)
                        {
                            waterAreas.Add(new OsmAreaFeature(id, areaGeometry.OuterRings, areaGeometry.InnerRings, tags) { SourceType = type });
                        }
                    }

                }

                if (options.IncludeGreen && IsGreen(tags))
                {
                    var areaGeometry = Area();
                    if (areaGeometry.OuterRings.Count > 0)
                    {
                        greenAreas.Add(new OsmAreaFeature(id, areaGeometry.OuterRings, areaGeometry.InnerRings, tags) { SourceType = type });
                    }
                }

                if (options.IncludeRail &&
                    IsRail(tags) &&
                    TryReadLineString(element, out var railCenterLine, token))
                {
                    rails.Add(new OsmLinearFeature(id, railCenterLine, tags) { SourceType = type });
                }
            }

            return new OsmDataSet(buildings, roads, waterAreas, greenAreas, rails)
            {
                UnavailableCategories = new List<string>()
            };
        }

        private void CountInputCoordinates(JsonElement element, ref long count, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (element.TryGetProperty("geometry", out var geometry) && geometry.ValueKind == JsonValueKind.Array)
                count += geometry.GetArrayLength();
            if (count > _policy.MaximumOsmCoordinates) throw new ServiceLimitException("The OSM response exceeds its coordinate limit. Reduce the study area.");
            if (element.TryGetProperty("members", out var members) && members.ValueKind == JsonValueKind.Array)
                foreach (var member in members.EnumerateArray()) CountInputCoordinates(member, ref count, token);
        }

        private void CheckDataBudget(OsmDataSet data)
        {
            if (OsmDataAccumulator.Coordinates(data) > _policy.MaximumOsmCoordinates ||
                (long)data.Buildings.Count + data.Roads.Count + data.WaterAreas.Count + data.GreenAreas.Count + data.Rails.Count > _policy.MaximumOsmElements)
                throw new ServiceLimitException("The combined OSM study exceeds its geometry limit. Reduce the study area.");
        }

        private static OsmDataSet CreateEmptyDataSet()
        {
            return new OsmDataSet(
                new List<OsmAreaFeature>(),
                new List<OsmLinearFeature>(),
                new List<OsmAreaFeature>(),
                new List<OsmAreaFeature>(),
                new List<OsmLinearFeature>())
            {
                UnavailableCategories = new List<string>()
            };
        }

        private static List<QueryBatch> BuildQueryBatches(OsmRequestOptions options)
        {
            if (ShouldUseCombinedBatch(options))
            {
                return new List<QueryBatch>
                {
                    new(options, "Combined", "Combined")
                };
            }

            var batches = new List<QueryBatch>();

            if (options.IncludeBuildings)
            {
                AddCategoryBatches(
                    batches,
                    "Buildings",
                    options with
                    {
                        IncludeBuildings = true,
                        IncludeRoads = false,
                        IncludeWater = false,
                        IncludeGreen = false,
                        IncludeRail = false
                    });
            }

            if (options.IncludeRoads)
            {
                AddCategoryBatches(
                    batches,
                    "Roads",
                    options with
                    {
                        IncludeBuildings = false,
                        IncludeRoads = true,
                        IncludeWater = false,
                        IncludeGreen = false,
                        IncludeRail = false
                    });
            }

            if (options.IncludeWater)
            {
                AddCategoryBatches(
                    batches,
                    "Water",
                    options with
                    {
                        IncludeBuildings = false,
                        IncludeRoads = false,
                        IncludeWater = true,
                        IncludeGreen = false,
                        IncludeRail = false
                    });
            }

            if (options.IncludeGreen)
            {
                AddCategoryBatches(
                    batches,
                    "Green",
                    options with
                    {
                        IncludeBuildings = false,
                        IncludeRoads = false,
                        IncludeWater = false,
                        IncludeGreen = true,
                        IncludeRail = false
                    });
            }

            if (options.IncludeRail)
            {
                AddCategoryBatches(
                    batches,
                    "Rail",
                    options with
                    {
                        IncludeBuildings = false,
                        IncludeRoads = false,
                        IncludeWater = false,
                        IncludeGreen = false,
                        IncludeRail = true
                    });
            }

            return batches;
        }

        private static bool ShouldUseCombinedBatch(OsmRequestOptions options)
        {
            if (options.IncludeWater)
            {
                return false;
            }

            var requestedCategoryCount = CountRequestedCategories(options);
            if (requestedCategoryCount <= 1)
            {
                return false;
            }

            var width = Math.Max(0.0, options.BoundingBox4326.MaxX - options.BoundingBox4326.MinX);
            var height = Math.Max(0.0, options.BoundingBox4326.MaxY - options.BoundingBox4326.MinY);

            // Typical site-scale contexts are faster and usually stable as one
            // combined Overpass query. Larger areas still use the safer split
            // category batching and tiling path.
            return width <= 0.0045 && height <= 0.0045;
        }

        private static int CountRequestedCategories(OsmRequestOptions options)
        {
            var count = 0;

            if (options.IncludeBuildings)
            {
                count++;
            }

            if (options.IncludeRoads)
            {
                count++;
            }

            if (options.IncludeWater)
            {
                count++;
            }

            if (options.IncludeGreen)
            {
                count++;
            }

            if (options.IncludeRail)
            {
                count++;
            }

            return count;
        }

        private static void AddCategoryBatches(List<QueryBatch> target, string categoryLabel, OsmRequestOptions options)
        {
            var tileBoundingBoxes = BuildTileBoundingBoxes(categoryLabel, options.BoundingBox4326);
            if (tileBoundingBoxes.Count == 1)
            {
                target.Add(new QueryBatch(options, categoryLabel, categoryLabel));
                return;
            }

            for (var index = 0; index < tileBoundingBoxes.Count; index++)
            {
                target.Add(new QueryBatch(
                    options with { BoundingBox4326 = tileBoundingBoxes[index] },
                    categoryLabel,
                    $"{categoryLabel} tile {index + 1}/{tileBoundingBoxes.Count}"));
            }
        }

        private static List<BoundingBox2D> BuildTileBoundingBoxes(string categoryLabel, BoundingBox2D boundingBox)
        {
            var width = Math.Max(0.0, boundingBox.MaxX - boundingBox.MinX);
            var height = Math.Max(0.0, boundingBox.MaxY - boundingBox.MinY);
            var maxTileEdge = ResolveTileEdgeLimit(categoryLabel);
            if (width <= maxTileEdge && height <= maxTileEdge)
            {
                return new List<BoundingBox2D> { boundingBox };
            }

            var splitX = Math.Max(1, (int)Math.Ceiling(width / maxTileEdge));
            var splitY = Math.Max(1, (int)Math.Ceiling(height / maxTileEdge));
            splitX = Math.Min(splitX, 4);
            splitY = Math.Min(splitY, 4);

            var tileWidth = width / splitX;
            var tileHeight = height / splitY;
            var tiles = new List<BoundingBox2D>(splitX * splitY);

            for (var y = 0; y < splitY; y++)
            {
                for (var x = 0; x < splitX; x++)
                {
                    var minX = boundingBox.MinX + (tileWidth * x);
                    var minY = boundingBox.MinY + (tileHeight * y);
                    var maxX = x == splitX - 1 ? boundingBox.MaxX : minX + tileWidth;
                    var maxY = y == splitY - 1 ? boundingBox.MaxY : minY + tileHeight;
                    tiles.Add(new BoundingBox2D(minX, minY, maxX, maxY));
                }
            }

            return tiles;
        }

        private static double ResolveTileEdgeLimit(string categoryLabel)
        {
            return categoryLabel switch
            {
                "Green" => 0.0025,
                "Buildings" => 0.0045,
                "Roads" => 0.0045,
                "Water" => 0.0035,
                "Rail" => 0.0060,
                _ => 0.0060
            };
        }

        private static OsmRequestOptions BuildCacheKey(OsmRequestOptions options) =>
            options with { BaseUrl = NormalizeBaseUrlForCache(options.BaseUrl), TimeoutSeconds = 0 };

        private static string NormalizeBaseUrlForCache(string? baseUrl)
        {
            return UsesBuiltInDefaultEndpoints(baseUrl)
                ? "default-overpass"
                : baseUrl!.Trim();
        }

        private bool TryGetCachedDataSet(OsmRequestOptions cacheKey, bool allowStale, out OsmDataSet dataSet)
        {
            dataSet = default!;

            if (!_cache.Entries.TryGetValue(cacheKey, out var entry))
            {
                return false;
            }

            if (!allowStale && DateTimeOffset.UtcNow - entry.StoredAtUtc > CacheLifetime)
            {
                return false;
            }

            dataSet = entry.DataSet;
            return true;
        }

        private bool TryGetCachedCategoryDataSet(OsmRequestOptions cacheKey, string label, out OsmDataSet dataSet)
        {
            dataSet = default!;

            if (!TryGetCachedDataSet(cacheKey, allowStale: true, out var cachedDataSet))
            {
                return false;
            }

            dataSet = label switch
            {
                "Buildings" when cachedDataSet.Buildings.Count > 0 => CreateEmptyDataSet() with
                {
                    Buildings = cachedDataSet.Buildings
                },
                "Roads" when cachedDataSet.Roads.Count > 0 => CreateEmptyDataSet() with
                {
                    Roads = cachedDataSet.Roads
                },
                "Water" when cachedDataSet.WaterAreas.Count > 0 => CreateEmptyDataSet() with
                {
                    WaterAreas = cachedDataSet.WaterAreas
                },
                "Green" when cachedDataSet.GreenAreas.Count > 0 => CreateEmptyDataSet() with
                {
                    GreenAreas = cachedDataSet.GreenAreas
                },
                "Rail" when cachedDataSet.Rails.Count > 0 => CreateEmptyDataSet() with
                {
                    Rails = cachedDataSet.Rails
                },
                _ => default!
            };

            return dataSet is not null;
        }

        private static IReadOnlyList<string> ResolveCandidateBaseUrls(string? baseUrl)
        {
            if (UsesBuiltInDefaultEndpoints(baseUrl))
            {
                return DefaultOverpassUrls;
            }

            if (!string.IsNullOrWhiteSpace(baseUrl) &&
                Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri) &&
                (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            {
                return new[] { baseUrl.Trim() };
            }

            return DefaultOverpassUrls;
        }

        private static bool ShouldRetryEndpoints(string? baseUrl)
        {
            return UsesBuiltInDefaultEndpoints(baseUrl);
        }

        private static bool IsTransientFailure(Exception ex)
        {
            return ex switch
            {
                TaskCanceledException => true,
                TimeoutException => true,
                HttpRequestException httpRequestException => IsTransientHttpFailure(httpRequestException.Message),
                _ => false
            };
        }

        private static bool IsTransientHttpFailure(string message)
        {
            return message.Contains(" 408 ", StringComparison.Ordinal) ||
                   message.Contains(" 429 ", StringComparison.Ordinal) ||
                   message.Contains(" 500 ", StringComparison.Ordinal) ||
                   message.Contains(" 502 ", StringComparison.Ordinal) ||
                   message.Contains(" 503 ", StringComparison.Ordinal) ||
                   message.Contains(" 504 ", StringComparison.Ordinal) ||
                   message.Contains("timeout", StringComparison.OrdinalIgnoreCase);
        }

        private static string BuildEndpointStatusNote(string resolvedBaseUrl, string? requestedBaseUrl)
        {
            if (!UsesBuiltInDefaultEndpoints(requestedBaseUrl))
            {
                return string.Empty;
            }

            if (string.Equals(resolvedBaseUrl, DefaultOverpassUrls[0], StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            return TryGetHostLabel(resolvedBaseUrl, out var hostLabel)
                ? $"Loaded OSM context from fallback public OSM service: {hostLabel}."
                : "Loaded OSM context from a fallback public OSM service.";
        }

        private static bool TryGetHostLabel(string url, out string hostLabel)
        {
            hostLabel = string.Empty;

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return false;
            }

            hostLabel = uri.Host;
            return !string.IsNullOrWhiteSpace(hostLabel);
        }

        private static bool UsesBuiltInDefaultEndpoints(string? baseUrl)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                return true;
            }

            var trimmedBaseUrl = baseUrl.Trim();
            foreach (var defaultOverpassUrl in DefaultOverpassUrls)
            {
                if (string.Equals(trimmedBaseUrl, defaultOverpassUrl, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static string BuildFailureMessage(IReadOnlyList<string> failureMessages)
        {
            var lastMessage = failureMessages.Count > 0
                ? failureMessages[^1]
                : "The OSM service did not return data.";

            return $"Could not load OSM data. {lastMessage}";
        }

        private static Dictionary<string, string?> ReadTags(JsonElement element)
        {
            var tags = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            if (!element.TryGetProperty("tags", out var tagsElement) || tagsElement.ValueKind != JsonValueKind.Object)
            {
                return tags;
            }

            foreach (var property in tagsElement.EnumerateObject())
            {
                tags[property.Name] = property.Value.GetString();
            }

            return tags;
        }

        private static bool TryReadLineString(JsonElement element, out LineString lineString, CancellationToken token)
        {
            lineString = new LineString(new List<Coordinate2D>());

            if (!element.TryGetProperty("geometry", out var geometryElement) || geometryElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var points = ReadCoordinates(geometryElement, closeRing: false, token);
            if (points.Count < 2)
            {
                return false;
            }

            lineString = new LineString(points);
            return true;
        }

        private static (List<LinearRing> OuterRings, List<LinearRing> InnerRings) ReadAreaGeometry(JsonElement element, string type, CancellationToken token)
        {
            var outerRings = ReadAreaRings(element, type, includeInnerRings: false, token);
            var innerRings = ReadAreaRings(element, type, includeInnerRings: true, token);
            return (outerRings, innerRings);
        }

        private static List<LinearRing> ReadAreaRings(JsonElement element, string type, bool includeInnerRings = false, CancellationToken token = default)
        {
            var rings = new List<LinearRing>();

            if (string.Equals(type, "way", StringComparison.OrdinalIgnoreCase))
            {
                if (includeInnerRings)
                {
                    return rings;
                }

                if (element.TryGetProperty("geometry", out var geometryElement) && geometryElement.ValueKind == JsonValueKind.Array)
                {
                    var points = ReadCoordinates(geometryElement, closeRing: true, token);
                    if (points.Count >= 4)
                    {
                        rings.Add(new LinearRing(points));
                    }
                }

                return rings;
            }

            if (!string.Equals(type, "relation", StringComparison.OrdinalIgnoreCase) ||
                !element.TryGetProperty("members", out var membersElement) ||
                membersElement.ValueKind != JsonValueKind.Array)
            {
                return rings;
            }

            var relationSegments = new List<List<Coordinate2D>>();

            foreach (var member in membersElement.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (!member.TryGetProperty("type", out var memberTypeElement) ||
                    !string.Equals(memberTypeElement.GetString(), "way", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var isInnerRing = member.TryGetProperty("role", out var roleElement) &&
                    string.Equals(roleElement.GetString(), "inner", StringComparison.OrdinalIgnoreCase);
                if (isInnerRing != includeInnerRings)
                {
                    continue;
                }

                if (!member.TryGetProperty("geometry", out var memberGeometry) || memberGeometry.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var points = ReadCoordinates(memberGeometry, closeRing: false, token);
                if (points.Count >= 2)
                {
                    relationSegments.Add(points);
                }
            }

            return AssembleRelationRings(relationSegments, token);
        }

        private static List<LinearRing> AssembleRelationRings(List<List<Coordinate2D>> segments, CancellationToken token)
        {
            const long maximumComparisons = 2000000;
            var assembledRings = new List<LinearRing>();
            var endpoints = new Dictionary<(long X, long Y), SortedSet<int>>();
            var used = new bool[segments.Count];
            long comparisons = 0;
            for (var index = 0; index < segments.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                AddEndpoint(segments[index][0], index);
                AddEndpoint(segments[index][^1], index);
            }

            for (var start = 0; start < segments.Count; start++)
            {
                token.ThrowIfCancellationRequested();
                if (used[start]) continue;
                Remove(start);
                var current = new LinkedList<Coordinate2D>(segments[start]);
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (CoordinatesMatch(current.First!.Value, current.Last!.Value))
                    {
                        if (current.Count < 4)
                            throw new InvalidDataException("An OSM relation has incomplete or degenerate ring geometry. No incomplete area was cached.");
                        break;
                    }
                    var next = int.MaxValue;
                    FindCandidate(current.First.Value, ref next);
                    FindCandidate(current.Last!.Value, ref next);
                    if (next == int.MaxValue) break;
                    Remove(next);
                    var candidate = segments[next];
                    if (CoordinatesMatch(current.Last.Value, candidate[0]))
                    {
                        for (var i = 1; i < candidate.Count; i++)
                        { token.ThrowIfCancellationRequested(); current.AddLast(candidate[i]); }
                    }
                    else if (CoordinatesMatch(current.Last.Value, candidate[^1]))
                    {
                        for (var i = candidate.Count - 2; i >= 0; i--)
                        { token.ThrowIfCancellationRequested(); current.AddLast(candidate[i]); }
                    }
                    else if (CoordinatesMatch(current.First.Value, candidate[^1]))
                    {
                        for (var i = candidate.Count - 2; i >= 0; i--)
                        { token.ThrowIfCancellationRequested(); current.AddFirst(candidate[i]); }
                    }
                    else
                    {
                        for (var i = 1; i < candidate.Count; i++)
                        { token.ThrowIfCancellationRequested(); current.AddFirst(candidate[i]); }
                    }
                }

                if (current.Count < 4 || !CoordinatesMatch(current.First!.Value, current.Last!.Value))
                    throw new InvalidDataException("An OSM relation has incomplete or degenerate ring geometry. No incomplete area was cached.");
                assembledRings.Add(new LinearRing(current.ToList()));
            }
            return assembledRings;

            static (long X, long Y) Bucket(Coordinate2D coordinate) =>
                ((long)Math.Floor(coordinate.X / (2 * RingEndpointTolerance)), (long)Math.Floor(coordinate.Y / (2 * RingEndpointTolerance)));
            void AddEndpoint(Coordinate2D point, int index)
            {
                var key = Bucket(point);
                if (!endpoints.TryGetValue(key, out var values)) endpoints[key] = values = new();
                values.Add(index);
            }
            void Remove(int index)
            {
                used[index] = true;
                RemoveEndpoint(segments[index][0], index);
                RemoveEndpoint(segments[index][^1], index);
            }
            void RemoveEndpoint(Coordinate2D point, int index)
            {
                var key = Bucket(point);
                if (endpoints.TryGetValue(key, out var values))
                { values.Remove(index); if (values.Count == 0) endpoints.Remove(key); }
            }
            void FindCandidate(Coordinate2D point, ref int best)
            {
                var key = Bucket(point);
                // Neighboring buckets preserve the existing coordinate tolerance at cell edges.
                for (var dx = -1; dx <= 1; dx++)
                for (var dy = -1; dy <= 1; dy++)
                {
                    token.ThrowIfCancellationRequested();
                    if (!endpoints.TryGetValue((key.X + dx, key.Y + dy), out var values)) continue;
                    foreach (var index in values)
                    {
                        token.ThrowIfCancellationRequested();
                        if (index >= best) break;
                        if (++comparisons > maximumComparisons)
                            throw new ServiceLimitException("OSM relation assembly exceeds its endpoint comparison budget. Select a smaller area.");
                        var candidate = segments[index];
                        if (CoordinatesMatch(point, candidate[0]) || CoordinatesMatch(point, candidate[^1]))
                        { best = index; break; }
                    }
                }
            }
        }

        private const double RingEndpointTolerance = 1e-8;

        private static bool CoordinatesMatch(Coordinate2D left, Coordinate2D right)
        {
            return Math.Abs(left.X - right.X) <= RingEndpointTolerance &&
                   Math.Abs(left.Y - right.Y) <= RingEndpointTolerance;
        }

        private static List<Coordinate2D> ReadCoordinates(JsonElement geometryElement, bool closeRing, CancellationToken token)
        {
            var points = new List<Coordinate2D>();

            foreach (var coordinateElement in geometryElement.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (coordinateElement.ValueKind != JsonValueKind.Object ||
                    !coordinateElement.TryGetProperty("lon", out var lonElement) ||
                    !coordinateElement.TryGetProperty("lat", out var latElement) ||
                    lonElement.ValueKind != JsonValueKind.Number || latElement.ValueKind != JsonValueKind.Number ||
                    !lonElement.TryGetDouble(out var lon) || !latElement.TryGetDouble(out var lat) ||
                    !double.IsFinite(lon) || !double.IsFinite(lat) || lon < -180 || lon > 180 || lat < -90 || lat > 90)
                    throw new InvalidDataException("OSM geometry contains a missing or invalid longitude/latitude. No incomplete boundary was returned.");

                points.Add(new Coordinate2D(lon, lat));
            }

            if (closeRing && points.Count >= 3)
            {
                var first = points[0];
                var last = points[^1];
                if (Math.Abs(first.X - last.X) > 1e-9 || Math.Abs(first.Y - last.Y) > 1e-9)
                {
                    points.Add(first);
                }
            }

            return points;
        }

        private static bool IsBuilding(IReadOnlyDictionary<string, string?> tags)
        {
            return HasNonEmptyTag(tags, "building") || HasNonEmptyTag(tags, "building:part");
        }

        private static bool IsRoad(string? highwayValue)
        {
            if (string.IsNullOrWhiteSpace(highwayValue))
            {
                return false;
            }

            return highwayValue switch
            {
                "motorway" => true,
                "trunk" => true,
                "primary" => true,
                "secondary" => true,
                "tertiary" => true,
                "motorway_link" => true,
                "trunk_link" => true,
                "primary_link" => true,
                "secondary_link" => true,
                "tertiary_link" => true,
                "residential" => true,
                "service" => true,
                "unclassified" => true,
                _ => false
            };
        }

        private static bool IsWaterArea(IReadOnlyDictionary<string, string?> tags)
        {
            if (IsHiddenOrIntermittentWater(tags))
            {
                return false;
            }

            if (HasTagValue(tags, "natural", "water") ||
                HasTagValue(tags, "waterway", "riverbank"))
            {
                return true;
            }

            if (tags.TryGetValue("water", out var waterValue) && IsSupportedWaterValue(waterValue))
            {
                return true;
            }

            return HasTagValue(tags, "landuse", "reservoir");
        }

        private static bool IsHiddenOrIntermittentWater(IReadOnlyDictionary<string, string?> tags)
        {
            if (HasTagValue(tags, "intermittent", "yes") ||
                HasTagValue(tags, "seasonal", "yes") ||
                HasTagValue(tags, "covered", "yes") ||
                HasTagValue(tags, "location", "underground") ||
                HasTagValue(tags, "location", "underwater"))
            {
                return true;
            }

            if (tags.TryGetValue("tunnel", out var tunnelValue) && !string.IsNullOrWhiteSpace(tunnelValue) && !HasTagValue(tags, "tunnel", "no"))
            {
                return true;
            }

            return HasTagValue(tags, "waterway", "ditch") ||
                   HasTagValue(tags, "waterway", "drain") ||
                   HasTagValue(tags, "waterway", "culvert");
        }

        private static bool IsSupportedWaterValue(string? waterValue)
        {
            return waterValue switch
            {
                "river" => true,
                "canal" => true,
                "lake" => true,
                "pond" => true,
                "reservoir" => true,
                _ => false
            };
        }

        private static bool IsGreen(IReadOnlyDictionary<string, string?> tags)
        {
            if (tags.TryGetValue("landuse", out var landuseValue))
            {
                switch (landuseValue)
                {
                    case "grass":
                    case "meadow":
                        return true;
                }
            }

            if (HasTagValue(tags, "leisure", "park"))
            {
                return true;
            }

            if (tags.TryGetValue("natural", out var naturalValue))
            {
                switch (naturalValue)
                {
                    case "wood":
                    case "grassland":
                        return true;
                }
            }

            return false;
        }

        private static bool IsRail(IReadOnlyDictionary<string, string?> tags)
        {
            if (!tags.TryGetValue("railway", out var railwayValue) || string.IsNullOrWhiteSpace(railwayValue))
            {
                return false;
            }

            if (HasTagValue(tags, "location", "underground") ||
                HasTagValue(tags, "location", "underwater") ||
                HasTagValue(tags, "covered", "yes"))
            {
                return false;
            }

            if (tags.TryGetValue("tunnel", out var tunnelValue) &&
                !string.IsNullOrWhiteSpace(tunnelValue) &&
                !HasTagValue(tags, "tunnel", "no"))
            {
                return false;
            }

            return railwayValue switch
            {
                "rail" => true,
                "light_rail" => true,
                "tram" => true,
                "narrow_gauge" => true,
                _ => false
            };
        }

        private static bool HasTagValue(IReadOnlyDictionary<string, string?> tags, string key, string expectedValue)
        {
            return tags.TryGetValue(key, out var rawValue) &&
                   string.Equals(rawValue, expectedValue, StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasNonEmptyTag(IReadOnlyDictionary<string, string?> tags, string key)
        {
            return tags.TryGetValue(key, out var rawValue) && !string.IsNullOrWhiteSpace(rawValue);
        }
    }
}
