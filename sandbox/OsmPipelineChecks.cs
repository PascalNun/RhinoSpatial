using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

internal static class OsmPipelineChecks
{
    private const string Selector = """
        {"elements":[{"type":"relation","id":91,"tags":{"natural":"water","landuse":"grass"}}]}
        """;
    private const string Complete = """
        {"elements":[{"type":"relation","id":91,"tags":{"natural":"water","landuse":"grass"},"members":[
          {"type":"way","ref":1,"role":"outer","geometry":[{"lon":7.002,"lat":51.002},{"lon":7.002,"lat":51}]},
          {"type":"way","ref":2,"role":"outer","geometry":[{"lon":7,"lat":51},{"lon":7,"lat":51.002}]},
          {"type":"way","ref":3,"role":"outer","geometry":[{"lon":7,"lat":51.002},{"lon":7.002,"lat":51.002}]},
          {"type":"way","ref":4,"role":"outer","geometry":[{"lon":7.002,"lat":51},{"lon":7,"lat":51}]},
          {"type":"way","ref":5,"role":"inner","geometry":[{"lon":7.0005,"lat":51.0005},{"lon":7.0015,"lat":51.0005},{"lon":7.0015,"lat":51.0015},{"lon":7.0005,"lat":51.0015},{"lon":7.0005,"lat":51.0005}]}
        ]}]}
        """;
    private static OsmRequestOptions Options => new()
    {
        BaseUrl = "https://provider.test/osm",
        BoundingBox4326 = new(7, 51, 7.0004, 51.0004),
        IncludeBuildings = false, IncludeRoads = false, IncludeWater = true,
        IncludeGreen = false, IncludeRail = false
    };
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static HttpResponseMessage Reply(string body) => new(HttpStatusCode.OK)
    { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Busy(HttpStatusCode status, bool retryAfter)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent("Busy") };
        if (retryAfter) response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(30));
        return response;
    }
    private static bool IsHydration(string query) => query.Contains("relation(id:", StringComparison.Ordinal);
    private static void Need(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static async Task MustFail(Func<Task> run)
    {
        try { await run(); }
        catch (InvalidOperationException) { return; }
        throw new Exception("Incomplete relation geometry was accepted.");
    }
    private static void CompleteArea(OsmAreaFeature feature)
    {
        Need(feature.Id == 91 && feature.SourceType == "relation", "Relation identity changed.");
        Need(feature.OuterRings.Count == 1 && feature.InnerRings.Count == 1, "A ring or hole was lost.");
        var outer = feature.OuterRings[0].Points; var inner = feature.InnerRings[0].Points;
        Need(outer.Count == 5 && inner.Count == 5 && outer[0] == outer[^1] && inner[0] == inner[^1], "Shuffled/reversed fragments did not close completely.");
        Need(outer.Min(p => p.X) == 7 && outer.Max(p => p.X) == 7.002 && outer.Max(p => p.Y) == 51.002,
            "A relation was clipped to the selector's small study area.");
    }
    private sealed class Handler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> _reply;
        internal readonly ConcurrentQueue<string> Queries = new();
        internal int Calls;
        internal Handler(Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> reply) => _reply = reply;
        internal Handler(Func<HttpRequestMessage, string, HttpResponseMessage> reply)
            : this((request, query, _) => Task.FromResult(reply(request, query))) { }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            var form = await request.Content!.ReadAsStringAsync(token);
            Need(form.StartsWith("data=", StringComparison.Ordinal), "OSM query was not posted as form data.");
            var query = Uri.UnescapeDataString(form[5..].Replace("+", " ", StringComparison.Ordinal));
            Queries.Enqueue(query);
            return await _reply(request, query, token);
        }
    }

    public static async Task RunAsync()
    {
        var count = 0;
        async Task Check(string name, Func<Task> run)
        { await run().WaitAsync(TimeSpan.FromSeconds(15)); count++; Console.WriteLine("PASS " + name); }

        await Check("Tiled water and green selectors hydrate each complete relation once", async () =>
        {
            var selectors = 0; var hydrations = 0;
            using var handler = new Handler((_, query) =>
            {
                if (IsHydration(query))
                {
                    hydrations++;
                    Need(query.Contains("relation(id:91);out geom;", StringComparison.Ordinal), "Hydration did not request the complete relation by ID.");
                    return Reply(Complete);
                }
                selectors++;
                Need(query.EndsWith("out tags;", StringComparison.Ordinal) && query.Contains(");out geom;(", StringComparison.Ordinal),
                    "Selectors must request way geometry and relation tags separately.");
                return Reply(Selector);
            });
            using var http = new HttpClient(handler); var client = new OsmClient(http);
            var options = Options with { IncludeGreen = true, BoundingBox4326 = new(7, 51, 7.004, 51.002) };
            var data = await client.LoadDataAsync(options);
            Need(selectors > 2 && hydrations == 1, "Relation geometry was downloaded again for each category or tile.");
            Need(data.WaterAreas.Count == 1 && data.GreenAreas.Count == 1, "Repeated relation selection created duplicates or lost a category.");
            CompleteArea(data.WaterAreas[0]); CompleteArea(data.GreenAreas[0]);
            Need(data.Metrics.HttpRequestsStarted == selectors + 1 && data.Metrics.RelationsFetched == 1 && data.Metrics.RelationsReused == selectors - 1,
                "Cold-load metrics do not describe selector and relation work.");
            Need(data.Metrics.ResponseBytes == selectors * Encoding.UTF8.GetByteCount(Selector) + Encoding.UTF8.GetByteCount(Complete),
                "Cold-load response byte metrics changed.");
            var warm = await client.LoadDataAsync(options);
            Need(handler.Calls == selectors + 1 && warm.Metrics.HttpRequestsStarted == 0 && warm.Metrics.ResponseBytes == 0 &&
                warm.Metrics.RelationsFetched == 0 && warm.Metrics.RelationsReused == 0, "A completed study was downloaded or carried old work metrics.");
        });

        await Check("Decoded relations are reused across study areas and selected categories", async () =>
        {
            var hydrations = 0;
            using var handler = new Handler((_, query) =>
            { if (IsHydration(query)) hydrations++; return Reply(IsHydration(query) ? Complete : Selector); });
            using var http = new HttpClient(handler); var client = new OsmClient(http);
            var water = await client.LoadDataAsync(Options); CompleteArea(water.WaterAreas.Single());
            var greenOptions = Options with { IncludeWater = false, IncludeGreen = true, BoundingBox4326 = new(7.0001, 51, 7.0005, 51.0004) };
            var green = await client.LoadDataAsync(greenOptions); CompleteArea(green.GreenAreas.Single());
            Need(green.WaterAreas.Count == 0 && water.GreenAreas.Count == 0, "Relation cache ignored category selection.");
            Need(hydrations == 1 && handler.Calls == 3 && green.Metrics.HttpRequestsStarted == 1 && green.Metrics.RelationsFetched == 0 && green.Metrics.RelationsReused == 1,
                "Changing area or category downloaded an already completed relation.");
            await client.LoadDataAsync(greenOptions); Need(handler.Calls == 3, "The second study did not become a completed cache entry.");
        });

        await Check("Concurrent identical real-client loads share selector and hydration transfers", async () =>
        {
            var selectorEntered = Signal(); var selectorRelease = Signal(); var selectorJoined = Signal();
            var hydrationEntered = Signal(); var hydrationRelease = Signal(); var hydrationJoined = Signal();
            var selectors = 0; var hydrations = 0; var joins = 0;
            using var handler = new Handler(async (_, query, token) =>
            {
                if (IsHydration(query))
                {
                    Interlocked.Increment(ref hydrations); hydrationEntered.TrySetResult();
                    await hydrationRelease.Task.WaitAsync(token); return Reply(Complete);
                }
                Interlocked.Increment(ref selectors); selectorEntered.TrySetResult();
                await selectorRelease.Task.WaitAsync(token); return Reply(Selector);
            });
            using var http = new HttpClient(handler); var client = new OsmClient(http);
            void Progress(string message)
            {
                if (!message.Contains("waiting for matching request", StringComparison.Ordinal)) return;
                // A follower can join the registered flight before the HTTP handler starts.
                if (Interlocked.Increment(ref joins) == 1) selectorJoined.TrySetResult(); else hydrationJoined.TrySetResult();
            }
            var first = client.LoadDataAsync(Options, Progress);
            await selectorEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)); var second = client.LoadDataAsync(Options, Progress);
            await selectorJoined.Task.WaitAsync(TimeSpan.FromSeconds(5)); selectorRelease.TrySetResult();
            await hydrationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)); await hydrationJoined.Task.WaitAsync(TimeSpan.FromSeconds(5)); hydrationRelease.TrySetResult();
            var results = await Task.WhenAll(first, second);
            Need(selectors == 1 && hydrations == 1 && handler.Calls == 2, "Matching real-client HTTP work was duplicated.");
            foreach (var data in results) CompleteArea(data.WaterAreas.Single());
            Need(results.Sum(d => d.Metrics.HttpRequestsStarted) == 2, "Shared HTTP requests were counted for every waiting caller.");
            var consumedBytes = Encoding.UTF8.GetByteCount(Selector) + Encoding.UTF8.GetByteCount(Complete);
            Need(results.All(d => d.Metrics.ResponseBytes == consumedBytes), "Shared payloads bypassed a caller's response-data accounting.");
        });

        var failures = new (string Name, string Body)[]
        {
            ("missing relation tags", Complete.Replace("\"tags\"", "\"omitted\"")),
            ("label without an outer boundary", RelationWithMembers("{\"type\":\"node\",\"ref\":42,\"role\":\"label\"}")),
            ("inner boundary only", Complete.Replace("\"outer\"", "\"inner\"")),
            ("missing relation", "{\"elements\":[]}"),
            ("nested relation member", RelationWithMembers("{\"type\":\"relation\",\"ref\":92,\"role\":\"outer\"}")),
            ("missing member geometry", RelationWithMembers("{\"type\":\"way\",\"ref\":1,\"role\":\"outer\"}")),
            ("open boundary fragments", RelationWithMembers(Member("outer", "[{\"lon\":7,\"lat\":51},{\"lon\":7.002,\"lat\":51},{\"lon\":7.002,\"lat\":51.002}]"))),
            ("missing coordinate", Complete.Replace("{\"lon\":7.002,\"lat\":51.002}", "{\"lat\":51.002}", StringComparison.Ordinal)),
            ("out-of-range coordinate", Complete.Replace("\"lon\":7.002", "\"lon\":181", StringComparison.Ordinal)),
            ("orphan fragment alongside a closed outer ring", RelationWithMembers(
                Member("outer", "[{\"lon\":7,\"lat\":51},{\"lon\":7.002,\"lat\":51},{\"lon\":7.002,\"lat\":51.002},{\"lon\":7,\"lat\":51}]") + "," +
                Member("outer", "[{\"lon\":7.01,\"lat\":51},{\"lon\":7.02,\"lat\":51}]")))
        };
        foreach (var failure in failures)
        {
            await Check("Failed " + failure.Name + " is rejected and recovers without a poisoned cache", async () =>
            {
                var valid = false; var hydrations = 0;
                using var handler = new Handler((_, query) =>
                {
                    if (!IsHydration(query)) return Reply(Selector);
                    hydrations++; return Reply(valid ? Complete : failure.Body);
                });
                using var http = new HttpClient(handler); var client = new OsmClient(http);
                await MustFail(() => client.LoadDataAsync(Options));
                Need(handler.Calls == 2, "A malformed custom-provider response was retried or accepted.");
                valid = true; var recovered = await client.LoadDataAsync(Options); CompleteArea(recovered.WaterAreas.Single());
                Need(hydrations == 2 && handler.Calls == 4 && recovered.Metrics.RelationsFetched == 1, "Failed relation geometry became a completed cache entry.");
                await client.LoadDataAsync(Options); Need(handler.Calls == 4, "Recovered data was not cached.");
            });
        }

        await Check("An incomplete relation-ID batch does not cache its valid subset", async () =>
        {
            var selectBoth = true; var hydrations = 0;
            using var handler = new Handler((_, query) =>
            {
                if (IsHydration(query)) { hydrations++; return Reply(Complete); }
                return Reply(selectBoth ? Selector.Replace("]}", ",{\"type\":\"relation\",\"id\":92,\"tags\":{\"natural\":\"water\"}}]}", StringComparison.Ordinal) : Selector);
            });
            using var http = new HttpClient(handler); var client = new OsmClient(http);
            await MustFail(() => client.LoadDataAsync(Options));
            selectBoth = false; CompleteArea((await client.LoadDataAsync(Options)).WaterAreas.Single());
            Need(hydrations == 2, "A partially returned relation-ID batch entered the completed cache.");
        });

        foreach (var status in new[] { HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable })
        {
            await Check(status + " Retry-After immediately uses fallback and skips the cooling endpoint next time", async () =>
            {
                var primary = 0; var fallback = 0; var hydrations = 0;
                using var handler = new Handler((request, query) =>
                {
                    if (request.RequestUri!.Host == "overpass-api.de") { primary++; return Busy(status, true); }
                    fallback++; if (IsHydration(query)) hydrations++;
                    return Reply(IsHydration(query) ? Complete : Selector);
                });
                using var http = new HttpClient(handler);
                var client = new OsmClient(http, new ServiceRequestPolicy { OperationTimeout = TimeSpan.FromSeconds(2) });
                var options = Options with { BaseUrl = "" };
                CompleteArea((await client.LoadDataAsync(options)).WaterAreas.Single());
                var second = await client.LoadDataAsync(options with { BoundingBox4326 = new(7.0001, 51, 7.0005, 51.0004) });
                CompleteArea(second.WaterAreas.Single());
                Need(primary == 1 && fallback == 3 && hydrations == 1 && second.Metrics.HttpRequestsStarted == 1,
                    "An advertised cooldown was ignored, retried immediately, or blocked the fallback.");
            });
        }

        await Check("Rate limiting without Retry-After does not suppress recovery on the next study", async () =>
        {
            var primary = 0; var fallback = 0;
            using var handler = new Handler((request, query) =>
            {
                if (request.RequestUri!.Host == "overpass-api.de")
                { primary++; if (primary == 1) return Busy(HttpStatusCode.TooManyRequests, false); }
                else fallback++;
                return Reply(IsHydration(query) ? Complete : Selector);
            });
            using var http = new HttpClient(handler); var client = new OsmClient(http);
            var options = Options with { BaseUrl = "" };
            CompleteArea((await client.LoadDataAsync(options)).WaterAreas.Single());
            var recovered = await client.LoadDataAsync(options with { BoundingBox4326 = new(7.0001, 51, 7.0005, 51.0004) });
            CompleteArea(recovered.WaterAreas.Single());
            Need(primary == 3 && fallback == 2 && recovered.Metrics.RelationsFetched == 1,
                "A missing Retry-After created a cross-study cooldown or reused another provider's relation data.");
        });
        Console.WriteLine($"OSM pipeline checks passed: {count}");
    }

    private static string Member(string role, string geometry) =>
        "{\"type\":\"way\",\"ref\":1,\"role\":\"" + role + "\",\"geometry\":" + geometry + "}";
    private static string RelationWithMembers(string members) =>
        "{\"elements\":[{\"type\":\"relation\",\"id\":91,\"tags\":{\"natural\":\"water\",\"landuse\":\"grass\"},\"members\":[" + members + "]}]}";
}
