using System.Net;
using System.Text;
using System.Reflection;
using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

/// <summary>
/// Offline checks for the OSM attribute enrichment: query text, response
/// parsing, geometric matching, attribute application, and the client's POST,
/// cache and timeout behavior against a fake HTTP handler. No public service
/// is contacted.
/// </summary>
internal static class OsmEnrichmentChecks
{
    private static void Need(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static List<Coordinate2D> Ring(double minX, double minY, double maxX, double maxY) => new()
    {
        new Coordinate2D(minX, minY), new Coordinate2D(maxX, minY),
        new Coordinate2D(maxX, maxY), new Coordinate2D(minX, maxY),
        new Coordinate2D(minX, minY)
    };

    private static OsmAreaFeature Footprint(long id, double minX, double minY, double maxX, double maxY) =>
        new(id, new List<LinearRing> { new(Ring(minX, minY, maxX, maxY)) }, new List<LinearRing>(),
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["height"] = "5" }) { SourceType = "tile" };

    private static OsmEnrichmentWay Way(long id, double minX, double minY, double maxX, double maxY,
        params (string Key, string Value)[] tags)
    {
        var tagDict = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in tags) tagDict[key] = value;
        return new OsmEnrichmentWay(id, Ring(minX, minY, maxX, maxY), tagDict);
    }

    private const string SampleResponse = """
        {"elements":[
          {"type":"way","id":11,"tags":{"building":"yes","height":"12"},"geometry":[
            {"lat":50.0,"lon":8.0},{"lat":50.0,"lon":8.001},{"lat":50.001,"lon":8.001},
            {"lat":50.001,"lon":8.0},{"lat":50.0,"lon":8.0}]},
          {"type":"node","id":12,"lat":50.0,"lon":8.0},
          {"type":"way","id":13,"tags":{"building":"yes"}},
          {"type":"way","id":14,"geometry":[{"lat":50.0,"lon":8.0},{"lat":50.0,"lon":8.001},{"lat":50.001,"lon":8.001}]}
        ]}
        """;

    private const string UndergroundResponse = """
        {"elements":[
          {"type":"way","id":42,"tags":{"building:part":"yes","layer":"-1"},"geometry":[
            {"lat":50.099,"lon":8.676},{"lat":50.099,"lon":8.677},{"lat":50.100,"lon":8.677},
            {"lat":50.100,"lon":8.676},{"lat":50.099,"lon":8.676}]},
          {"type":"way","id":43,"tags":{"building":"yes"},"geometry":[
            {"lat":51.0,"lon":9.0},{"lat":51.0,"lon":9.001},{"lat":51.001,"lon":9.001},
            {"lat":51.001,"lon":9.0},{"lat":51.0,"lon":9.0}]}
        ]}
        """;

    private sealed class Handler : HttpMessageHandler
    {
        internal int Calls;
        internal string? LastBody;
        internal HttpStatusCode Status = HttpStatusCode.OK;
        internal string ResponseJson = SampleResponse;
        internal bool Hang;
        internal string? FailHost;
        internal int FailAfterCalls = -1;
        internal Func<int, string, CancellationToken, Task<HttpResponseMessage>>? CustomResponse;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var call = Interlocked.Increment(ref Calls);
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(token);
            LastBody = body;
            if (CustomResponse is not null)
                return await CustomResponse(call, body ?? "", token);
            if (FailHost is not null && request.RequestUri!.Host.Contains(FailHost, StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("busy") };
            if (FailAfterCalls >= 0 && Calls > FailAfterCalls)
                return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("busy") };
            if (Hang) await Task.Delay(10000, token);
            return new HttpResponseMessage(Status)
            {
                Content = new StringContent(ResponseJson, Encoding.UTF8, "application/json")
            };
        }
    }

    public static async Task RunAsync()
    {
        var checks = 0;
        void Check(string name, Action run) { run(); checks++; Console.WriteLine("PASS " + name); }
        async Task CheckAsync(string name, Func<Task> run) { await run(); checks++; Console.WriteLine("PASS " + name); }

        Check("Query targets building and building:part ways in Overpass bbox order", () =>
        {
            var query = OsmBuildingEnrichment.BuildQuery(new BoundingBox2D(8.676, 50.099, 8.685, 50.105));
            Need(query.Contains("way[\"building\"](50.099,8.676,50.105,8.685)", StringComparison.Ordinal),
                $"Building selector or bbox order wrong: {query}");
            Need(query.Contains("way[\"building:part\"](50.099,8.676,50.105,8.685)", StringComparison.Ordinal),
                $"building:part selector missing: {query}");
            Need(query.Contains("out tags geom", StringComparison.Ordinal), $"Geometry output missing: {query}");
        });

        Check("World-copy bounds use the same normalized Overpass interval", () =>
        {
            var reported = new BoundingBox2D(-216.531386, -5.509288, -216.488299, -5.479215);
            var query = OsmBuildingEnrichment.BuildQuery(reported);
            Need(query.Contains("(-5.509288,143.468614,-5.479215,143.511701)", StringComparison.Ordinal),
                $"The enrichment query retained the world-copy longitude: {query}");
            Need(!query.Contains("-216.", StringComparison.Ordinal), "The enrichment query retained a wrapped longitude.");
            var cells = OsmEnrichmentClient.CellGrid(reported);
            Need(cells.Count > 0 && cells.All(cell => cell.MinX >= 143.468614 - 1e-9 && cell.MaxX <= 143.511701 + 1e-9),
                "Enrichment cells escaped the normalized longitude interval.");
        });

        Check("Response parsing keeps ways with tags and geometry only", () =>
        {
            var ways = OsmBuildingEnrichment.ParseResponse(SampleResponse);
            Need(ways.Count == 1, $"Expected 1 usable way, got {ways.Count}.");
            Need(ways[0].Id == 11 && ways[0].Geometry.Count == 5, "Way id or geometry wrong.");
            Need(ways[0].Tags.TryGetValue("height", out var h) && h == "12", "Tags not parsed.");
            try
            {
                OsmBuildingEnrichment.ParseResponse("{\"nope\":true}");
                throw new Exception("Malformed response was accepted.");
            }
            catch (InvalidDataException) { }
        });

        Check("Overpass error remarks are rejected while valid empty responses remain valid", () =>
        {
            try
            {
                OsmBuildingEnrichment.ParseResponse("{\"elements\":[],\"remark\":\"runtime error: Query timed out\"}");
                throw new Exception("An Overpass error remark was accepted as an empty success.");
            }
            catch (InvalidDataException ex)
            {
                Need(ex.Message.Contains("Query timed out", StringComparison.Ordinal),
                    $"The Overpass error detail was lost: {ex.Message}");
            }
            Need(OsmBuildingEnrichment.ParseResponse("{\"elements\":[]}").Count == 0,
                "A valid empty Overpass response was rejected.");
        });

        Check("Malformed enrichment structures are rejected", () =>
        {
            var malformed = new[]
            {
                "{\"elements\":[null]}",
                "{\"elements\":[{\"type\":\"way\",\"id\":1,\"geometry\":[null]}]}",
                "{\"elements\":[{\"type\":\"way\",\"id\":1,\"tags\":[],\"geometry\":[{\"lon\":0,\"lat\":0},{\"lon\":1,\"lat\":0},{\"lon\":1,\"lat\":1},{\"lon\":0,\"lat\":0}]}]}",
                "{\"elements\":[{\"type\":\"way\",\"id\":0,\"geometry\":[{\"lon\":0,\"lat\":0},{\"lon\":1,\"lat\":0},{\"lon\":1,\"lat\":1},{\"lon\":0,\"lat\":0}]}]}",
                "{\"elements\":[{\"type\":\"way\",\"id\":1,\"tags\":{\"height\":{\"value\":12}},\"geometry\":[{\"lon\":0,\"lat\":0},{\"lon\":1,\"lat\":0},{\"lon\":1,\"lat\":1},{\"lon\":0,\"lat\":0}]}]}",
                "{\"elements\":[{\"type\":\"way\",\"id\":1,\"geometry\":[{\"lon\":181,\"lat\":0},{\"lon\":182,\"lat\":0},{\"lon\":182,\"lat\":1},{\"lon\":181,\"lat\":0}]}]}"
            };
            foreach (var json in malformed)
            {
                var threw = false;
                try { OsmBuildingEnrichment.ParseResponse(json); }
                catch (InvalidDataException) { threw = true; }
                Need(threw, $"Malformed enrichment structure was accepted: {json}");
            }
        });

        Check("Matching pairs a footprint with the exact way", () =>
        {
            var footprints = new[] { Footprint(1, 0, 0, 1, 1) };
            var ways = new[] { Way(42, 0, 0, 1, 1, ("building", "yes")) };
            var matches = OsmBuildingEnrichment.MatchFootprints(footprints, ways);
            Need(matches.Count == 1 && matches[0] is not null, "Exact way did not match.");
            Need(matches[0]!.WayId == 42 && Math.Abs(matches[0]!.Coverage - 1.0) < 1e-9,
                $"Unexpected match: {matches[0]}");
        });

        Check("Matching rejects overlaps at or below half coverage", () =>
        {
            var footprints = new[] { Footprint(1, 0, 0, 1, 1) };
            var ways = new[] { Way(42, 0.6, 0, 1.6, 1, ("building", "yes")) };
            var matches = OsmBuildingEnrichment.MatchFootprints(footprints, ways);
            Need(matches[0] is null, $"A 0.4-coverage way matched: {matches[0]}");
        });

        Check("Matching accepts a stricter coverage threshold for cached fallback", () =>
        {
            var footprints = new[] { Footprint(1, 0, 0, 1, 1) };
            var ways = new[] { Way(42, 0.2, 0, 1.2, 1, ("building", "yes")) }; // 0.8 coverage
            var matches = OsmBuildingEnrichment.MatchFootprints(footprints, ways, default, 0.9);
            Need(matches[0] is null, $"A 0.8-coverage way passed the cached threshold: {matches[0]}");
            var threw = false;
            try { OsmBuildingEnrichment.MatchFootprints(footprints, ways, default, 1.0); }
            catch (ArgumentOutOfRangeException) { threw = true; }
            Need(threw, "A strict-greater-than threshold of 1.0 was accepted despite being unusable.");
        });

        Check("Matching prefers the best coverage", () =>
        {
            var footprints = new[] { Footprint(1, 0, 0, 1, 1) };
            var ways = new[]
            {
                Way(1, 0.2, 0, 1.2, 1, ("building", "yes")), // coverage 0.8
                Way(2, 0, 0, 1, 1, ("building", "yes"))     // coverage 1.0
            };
            var matches = OsmBuildingEnrichment.MatchFootprints(footprints, ways);
            Need(matches[0] is not null && matches[0]!.WayId == 2, $"Best coverage did not win: {matches[0]}");
        });

        Check("Matching applies mutual coverage and deterministic duplicate ids", () =>
        {
            var footprints = new[] { Footprint(1, 0, 0, 1, 1) };
            var ways = new[]
            {
                Way(1, 0, 0, 2, 2, ("building", "yes")),
                Way(2, 0, 0, 1, 1, ("building", "yes"))
            };
            var matches = OsmBuildingEnrichment.MatchFootprints(footprints, ways);
            Need(matches[0] is not null && matches[0]!.WayId == 2,
                $"A larger containing way beat the mutual-coverage match: {matches[0]}");
            var duplicates = new[]
            {
                Way(7, 0, 0, 1, 1, ("building", "yes")),
                Way(3, 0, 0, 1, 1, ("building", "yes"))
            };
            matches = OsmBuildingEnrichment.MatchFootprints(footprints, duplicates);
            Need(matches[0] is not null && matches[0]!.WayId == 3, $"Lower id did not win the duplicate tie: {matches[0]}");
        });

        Check("A contained underground part cannot replace its above-ground building", () =>
        {
            foreach (var threshold in new[] { 0.5, 0.9 })
            foreach (var reversed in new[] { false, true })
            {
                var parent = Way(50, 0, 0, 10, 10, ("building", "yes"), ("height", "12"));
                var underground = Way(2, 1, 1, 2, 2,
                    ("building:part", "yes"), ("layer", "-1"), ("height", "3"));
                var ways = reversed ? new[] { parent, underground } : new[] { underground, parent };
                var footprints = new[] { Footprint(1, 0, 0, 10, 10) };
                var matches = OsmBuildingEnrichment.MatchFootprints(footprints, ways, default, threshold);
                Need(matches[0] is not null && matches[0]!.WayId == 50,
                    $"The contained part won at threshold {threshold}, reversed {reversed}: {matches[0]}");
                var data = new OsmDataSet(footprints.ToList(), new List<OsmLinearFeature>(),
                    new List<OsmAreaFeature>(), new List<OsmAreaFeature>(), new List<OsmLinearFeature>());
                var applied = OsmBuildingEnrichment.Apply(data, matches, out var filtered, out _, out _);
                Need(filtered == 0 && applied.Buildings.Count == 1 && applied.Buildings[0].Tags["height"] == "12",
                    "The above-ground building was filtered or given the child height.");
            }
            var onlyPart = new[]
            {
                Way(2, 1, 1, 2, 2, ("building:part", "yes"), ("layer", "-1"))
            };
            var unmatched = OsmBuildingEnrichment.MatchFootprints(
                new[] { Footprint(1, 0, 0, 10, 10) }, onlyPart);
            Need(unmatched[0] is null, "A tiny contained part matched the whole parent footprint.");
            var standalone = OsmBuildingEnrichment.MatchFootprints(
                new[] { Footprint(2, 1, 1, 2, 2) }, onlyPart);
            Need(standalone[0] is not null && standalone[0]!.WayId == 2,
                "An exact standalone underground part was no longer matchable.");
            var standaloneData = new OsmDataSet(new[] { Footprint(2, 1, 1, 2, 2) }.ToList(),
                new List<OsmLinearFeature>(), new List<OsmAreaFeature>(),
                new List<OsmAreaFeature>(), new List<OsmLinearFeature>());
            var filteredStandalone = OsmBuildingEnrichment.Apply(standaloneData, standalone,
                out var filteredCount, out _, out _);
            Need(filteredCount == 1 && filteredStandalone.Buildings.Count == 0,
                "A unique exact underground match from a complete response was not filterable.");
        });

        Check("Any significant above-ground alternative prevents underground deletion", () =>
        {
            var footprints = new[] { Footprint(1, 0, 0, 10, 10) };
            var part = Way(2, 0, 0, 6, 10,
                ("building:part", "yes"), ("layer", "-1")); // 60% of the footprint
            var parent = Way(50, 0, 0, 10, 30, ("building", "yes"), ("height", "12"));
            var studyBox = new BoundingBox2D(-1, -1, 11, 31);
            foreach (var ways in new[] { new[] { part, parent }, new[] { parent, part } })
            {
                var matches = OsmBuildingEnrichment.MatchFootprints(footprints, ways, default, 0.5, studyBox);
                Need(matches[0] is null,
                    $"A lower-scored above-ground parent did not create ambiguity: {matches[0]}");
                var data = new OsmDataSet(footprints.ToList(), new List<OsmLinearFeature>(),
                    new List<OsmAreaFeature>(), new List<OsmAreaFeature>(), new List<OsmLinearFeature>());
                var applied = OsmBuildingEnrichment.Apply(data, matches, out var filtered, out _, out _);
                Need(filtered == 0 && applied.Buildings.Count == 1 && applied.Buildings[0].Tags["height"] == "5",
                    "The competing underground part deleted or changed the footprint.");
            }
            var partOnly = OsmBuildingEnrichment.MatchFootprints(footprints, new[] { part }, default, 0.5, studyBox);
            Need(partOnly[0] is null, "A part covering only 60% of the footprint authorized deletion on its own.");
        });

        Check("Clipped underground deletion requires near-complete mutual coverage", () =>
        {
            var footprints = new[] { Footprint(1, 0, 0, 1, 1) };
            var hugeUnderground = Way(2, -100, -100, 100, 100,
                ("building:part", "yes"), ("layer", "-1"));
            var studyBox = new BoundingBox2D(0, 0, 10, 10);
            var matches = OsmBuildingEnrichment.MatchFootprints(
                footprints, new[] { hugeUnderground }, default, 0.5, studyBox);
            Need(matches[0] is null, $"A tiny clipped fraction authorized underground deletion: {matches[0]}");
            var data = new OsmDataSet(footprints.ToList(), new List<OsmLinearFeature>(),
                new List<OsmAreaFeature>(), new List<OsmAreaFeature>(), new List<OsmLinearFeature>());
            var applied = OsmBuildingEnrichment.Apply(data, matches, out var filtered, out _, out _);
            Need(filtered == 0 && applied.Buildings.Count == 1,
                "The clipped underground way filtered the footprint.");

            var nearFootprints = new[] { Footprint(3, 0, 0, 10, 10) };
            var nearComplete = Way(4, -0.5, 0, 10, 10,
                ("building", "yes"), ("layer", "-1"));
            var nearMatches = OsmBuildingEnrichment.MatchFootprints(
                nearFootprints, new[] { nearComplete }, default, 0.5, studyBox);
            Need(nearMatches[0] is not null && nearMatches[0]!.WayId == 4,
                "A near-complete clipped underground match was rejected unnecessarily.");
            var nearData = new OsmDataSet(nearFootprints.ToList(), new List<OsmLinearFeature>(),
                new List<OsmAreaFeature>(), new List<OsmAreaFeature>(), new List<OsmLinearFeature>());
            var nearApplied = OsmBuildingEnrichment.Apply(nearData, nearMatches, out var nearFiltered, out _, out _);
            Need(nearFiltered == 1 && nearApplied.Buildings.Count == 0,
                "A near-complete clipped underground match was not filterable.");
        });

        Check("A study-boundary clip can match its full parent way", () =>
        {
            var footprints = new[] { Footprint(1, 0, 0, 4, 10) }; // 40 of the parent's 100 square units
            var ways = new[]
            {
                Way(2, 1, 1, 2, 2, ("building:part", "yes"), ("layer", "-1")),
                Way(50, 0, 0, 10, 10, ("building", "yes"), ("height", "12"))
            };
            var studyBox = new BoundingBox2D(0, 0, 4, 10);
            foreach (var threshold in new[] { 0.5, 0.9 })
            {
                var matches = OsmBuildingEnrichment.MatchFootprints(footprints, ways, default, threshold, studyBox);
                Need(matches[0] is not null && matches[0]!.WayId == 50,
                    $"The clipped parent did not match at threshold {threshold}: {matches[0]}");
            }
            var worldCopyBox = new BoundingBox2D(studyBox.MinX - 360, studyBox.MinY,
                studyBox.MaxX - 360, studyBox.MaxY);
            var worldCopyMatches = OsmBuildingEnrichment.MatchFootprints(
                footprints, ways, default, 0.5, worldCopyBox);
            Need(worldCopyMatches[0] is not null && worldCopyMatches[0]!.WayId == 50,
                "A world-copy study box changed the clipped parent match.");
        });

        Check("Conflicting equal matches stay unmatched and compatible hierarchy prefers the parent", () =>
        {
            var footprints = new[] { Footprint(1, 0, 0, 1, 1) };
            var conflicting = new[]
            {
                Way(1, 0, 0, 1, 1, ("building", "yes"), ("height", "12")),
                Way(2, 0, 0, 1, 1, ("building:part", "yes"), ("layer", "-1"), ("height", "12"))
            };
            var ambiguous = OsmBuildingEnrichment.MatchFootprints(footprints, conflicting);
            Need(ambiguous[0] is null, $"Conflicting equal candidates produced a destructive match: {ambiguous[0]}");
            var compatible = new[]
            {
                Way(1, 0, 0, 1, 1, ("building:part", "yes"), ("height", "12")),
                Way(2, 0, 0, 1, 1, ("building", "yes"), ("height", "12"))
            };
            var parent = OsmBuildingEnrichment.MatchFootprints(footprints, compatible);
            Need(parent[0] is not null && parent[0]!.WayId == 2,
                $"The building parent did not win a compatible hierarchy tie: {parent[0]}");
        });

        Check("Mixed or unparseable underground levels preserve the building", () =>
        {
            foreach (var level in new[] { "-1;0;1", "-1;ground" })
            {
                var buildings = new List<OsmAreaFeature> { Footprint(1, 0, 0, 1, 1) };
                var data = new OsmDataSet(buildings, new List<OsmLinearFeature>(),
                    new List<OsmAreaFeature>(), new List<OsmAreaFeature>(), new List<OsmLinearFeature>());
                var matches = new List<OsmEnrichmentMatch?>
                {
                    new(11, 1.0, new Dictionary<string, string?>(StringComparer.Ordinal) { ["level"] = level })
                };
                var applied = OsmBuildingEnrichment.Apply(data, matches, out var filtered, out _, out _);
                Need(filtered == 0 && applied.Buildings.Count == 1,
                    $"Mixed level '{level}' filtered the building.");
            }
        });

        Check("Multi-shell footprints are matched as complete features", () =>
        {
            var feature = Footprint(1, 0, 0, 1, 1);
            feature.OuterRings.Add(new LinearRing(Ring(10, 0, 20, 10)));
            var underground = Way(2, 0, 0, 1, 1,
                ("building:part", "yes"), ("layer", "-1"));
            var parent = Way(50, 10, 0, 20, 10, ("building", "yes"), ("height", "12"));
            var matches = OsmBuildingEnrichment.MatchFootprints(
                new[] { feature }, new[] { underground, parent });
            Need(matches[0] is not null && matches[0]!.WayId == 50,
                $"The complete multi-shell area did not select its dominant parent: {matches[0]}");
            var data = new OsmDataSet(new List<OsmAreaFeature> { feature }, new List<OsmLinearFeature>(),
                new List<OsmAreaFeature>(), new List<OsmAreaFeature>(), new List<OsmLinearFeature>());
            var applied = OsmBuildingEnrichment.Apply(data, matches, out var filtered, out _, out _);
            Need(filtered == 0 && applied.Buildings.Count == 1 && applied.Buildings[0].OuterRings.Count == 2 &&
                applied.Buildings[0].Tags["height"] == "12",
                "Multi-shell matching deleted a shell or applied the underground part.");
            var undergroundOnly = OsmBuildingEnrichment.MatchFootprints(
                new[] { feature }, new[] { underground });
            Need(undergroundOnly[0] is null,
                "A one-shell underground part matched a disjoint multi-shell feature.");
        });

        Check("Degenerate way rings are skipped without crashing the match", () =>
        {
            var footprints = new[] { Footprint(1, 0, 0, 1, 1) };
            var degenerate = new OsmEnrichmentWay(9,
                new List<Coordinate2D> { new(0, 0), new(0, 0), new(0, 0), new(0, 0) },
                new Dictionary<string, string?>(StringComparer.Ordinal));
            var matches = OsmBuildingEnrichment.MatchFootprints(footprints, new[] { degenerate });
            Need(matches[0] is null, "A degenerate way produced a match.");
        });

        Check("Apply filters underground footprints and overrides explicit heights", () =>
        {
            var buildings = new List<OsmAreaFeature>
            {
                Footprint(1, 0, 0, 1, 1),
                Footprint(2, 2, 0, 3, 1),
                Footprint(3, 4, 0, 5, 1),
                Footprint(4, 6, 0, 7, 1),
                Footprint(5, 8, 0, 9, 1),
                Footprint(6, 10, 0, 11, 1)
            };
            var data = new OsmDataSet(buildings, new List<OsmLinearFeature>(), new List<OsmAreaFeature>(),
                new List<OsmAreaFeature>(), new List<OsmLinearFeature>()) { StatusNote = "Existing note." };
            Dictionary<string, string?> Tags(params (string Key, string Value)[] pairs)
            {
                var d = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var (k, v) in pairs) d[k] = v;
                return d;
            }
            var matches = new List<OsmEnrichmentMatch?>
            {
                new OsmEnrichmentMatch(11, 1.0, Tags(("layer", "-1"))),
                new OsmEnrichmentMatch(12, 1.0, Tags(("level", "-2"))),
                new OsmEnrichmentMatch(13, 1.0, Tags(("height", "12"))),
                null,
                new OsmEnrichmentMatch(15, 1.0, Tags(("min_height", "3"))),
                new OsmEnrichmentMatch(16, 1.0, Tags(("level", "-2;-1")))
            };
            var result = OsmBuildingEnrichment.Apply(data, matches, out var filtered, out var overridden, out var roofRaised);
            Need(roofRaised == 0, $"No roof levels in this fixture, expected 0 raises, got {roofRaised}.");
            Need(filtered == 3, $"Expected 3 underground filters (including the level list), got {filtered}.");
            Need(overridden == 2, $"Expected 2 height overrides, got {overridden}.");
            Need(result.Buildings.Count == 3, $"Expected 3 surviving buildings, got {result.Buildings.Count}.");
            Need(result.Buildings.Select(b => b.Id).SequenceEqual(new long[] { 3, 4, 5 }), "Wrong buildings survived.");
            var overridden1 = result.Buildings[0];
            Need(overridden1.Tags.TryGetValue("height", out var h) && h == "12", "Explicit height did not override.");
            Need(overridden1.SourceType == "tile", "SourceType was lost in the override.");
            var overridden2 = result.Buildings[2];
            Need(overridden2.Tags.TryGetValue("min_height", out var mh) && mh == "3", "min_height did not override.");
            Need(result.Buildings[1].Tags.TryGetValue("height", out var untouched) && untouched == "5",
                "An unmatched building was modified.");
            Need(result.StatusNote.Contains("Existing note.", StringComparison.Ordinal) &&
                 result.StatusNote.Contains("filtered 3 underground building(s)", StringComparison.Ordinal) &&
                 result.StatusNote.Contains("overrode 2 height value(s)", StringComparison.Ordinal),
                $"Status note wrong: {result.StatusNote}");
        });

        Check("Apply ignores unparseable heights and leaves the note alone", () =>
        {
            var buildings = new List<OsmAreaFeature> { Footprint(1, 0, 0, 1, 1), Footprint(2, 2, 0, 3, 1) };
            var data = new OsmDataSet(buildings, new List<OsmLinearFeature>(), new List<OsmAreaFeature>(),
                new List<OsmAreaFeature>(), new List<OsmLinearFeature>());
            var matches = new List<OsmEnrichmentMatch?>
            {
                new OsmEnrichmentMatch(11, 1.0, new Dictionary<string, string?>(StringComparer.Ordinal) { ["height"] = "tall" }),
                new OsmEnrichmentMatch(12, 1.0, new Dictionary<string, string?>(StringComparer.Ordinal) { ["height"] = "12;15" })
            };
            var result = OsmBuildingEnrichment.Apply(data, matches, out var filtered, out var overridden, out var roofRaised);
            Need(roofRaised == 0, $"Unparseable fixtures raised roofs: {roofRaised}.");
            Need(filtered == 0 && overridden == 0, "Unparseable or listed heights caused a change.");
            Need(result.Buildings[0].Tags["height"] == "5" && result.Buildings[1].Tags["height"] == "5",
                "An unparseable or listed height overrode the tile value.");
            Need(result.StatusNote == data.StatusNote, "A note appeared without changes.");
        });

        Check("Apply validates its inputs", () =>
        {
            var buildings = new List<OsmAreaFeature> { Footprint(1, 0, 0, 1, 1) };
            var data = new OsmDataSet(buildings, new List<OsmLinearFeature>(), new List<OsmAreaFeature>(),
                new List<OsmAreaFeature>(), new List<OsmLinearFeature>());
            try
            {
                OsmBuildingEnrichment.Apply(data, new List<OsmEnrichmentMatch?>(), out _, out _, out _);
                throw new Exception("Mismatched match count was accepted.");
            }
            catch (ArgumentException) { }
            var empty = new OsmDataSet(new List<OsmAreaFeature>(), new List<OsmLinearFeature>(), new List<OsmAreaFeature>(),
                new List<OsmAreaFeature>(), new List<OsmLinearFeature>());
            var result = OsmBuildingEnrichment.Apply(empty, new List<OsmEnrichmentMatch?>(), out var filtered, out var overridden, out _);
            Need(filtered == 0 && overridden == 0 && result.Buildings.Count == 0, "Empty dataset changed.");
        });

        await CheckAsync("Client posts the query and serves repeat loads from disk", async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "rhino-enrichment-check-" + Guid.NewGuid().ToString("N"));
            try
            {
                var handler = new Handler();
                var client = new OsmEnrichmentClient(http: new HttpClient(handler), cacheDirectory: directory);
                var box = new BoundingBox2D(8.676, 50.099, 8.685, 50.105);
                var first = await client.LoadWaysAsync(box);
                Need(handler.Calls == 1 && first.HttpRequests == 1, "First load did not hit the handler once.");
                Need(first.Ways.Count == 1 && first.Ways[0].Id == 11, "Response was not parsed.");
                Need(handler.LastBody is not null &&
                     Uri.UnescapeDataString(handler.LastBody).Contains("way[\"building\"]", StringComparison.Ordinal),
                    $"POST body did not carry the query: {handler.LastBody}");
                var second = await client.LoadWaysAsync(box);
                Need(handler.Calls == 1 && second.HttpRequests == 0, "Repeat load did not come from the disk cache.");
                Need(second.Ways.Count == 1, "Cached response was not parsed.");
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        });

        await CheckAsync("Client never stores an Overpass error as an empty success", async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "rhino-enrichment-check-" + Guid.NewGuid().ToString("N"));
            try
            {
                var handler = new Handler
                {
                    ResponseJson = "{\"elements\":[],\"remark\":\"runtime error: Query timed out\"}"
                };
                var box = new BoundingBox2D(8.676, 50.099, 8.685, 50.105);
                var client = new OsmEnrichmentClient(http: new HttpClient(handler), cacheDirectory: directory);
                try
                {
                    await client.LoadWaysAsync(box);
                    throw new Exception("An HTTP-200 Overpass error was accepted.");
                }
                catch (InvalidDataException) { }
                Need(handler.Calls == 2, $"The malformed primary response did not fail over once: {handler.Calls}");
                Need(!Directory.Exists(directory) || Directory.GetFiles(directory, "*.json").Length == 0,
                    "The error response was written to the successful-response cache.");
                handler.ResponseJson = "{\"elements\":[]}";
                var refreshed = new OsmEnrichmentClient(http: new HttpClient(handler), cacheDirectory: directory);
                var empty = await refreshed.LoadWaysAsync(box);
                Need(empty.Ways.Count == 0 && Directory.GetFiles(directory, "*.json").Length == 1,
                    "A valid empty response could not be cached after the error.");
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        });

        await CheckAsync("Client bypasses a poisoned legacy cache entry", async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "rhino-enrichment-check-" + Guid.NewGuid().ToString("N"));
            try
            {
                var handler = new Handler();
                var client = new OsmEnrichmentClient(http: new HttpClient(handler), cacheDirectory: directory);
                var box = new BoundingBox2D(8.676, 50.099, 8.685, 50.105);
                await client.LoadWaysAsync(box);
                var cacheFile = Directory.GetFiles(directory, "*.json").Single();
                File.WriteAllText(cacheFile, "{\"elements\":[],\"remark\":\"runtime error: old poisoned entry\"}");
                var refreshed = await client.LoadWaysAsync(box);
                Need(handler.Calls == 2 && refreshed.Ways.Count == 1 && refreshed.Ways[0].Id == 11,
                    $"The poisoned entry was not refreshed: calls {handler.Calls}, ways {refreshed.Ways.Count}");
                Need(OsmBuildingEnrichment.ParseResponse(File.ReadAllText(cacheFile)).Count == 1,
                    "The refreshed response did not replace the poisoned cache entry.");
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        });

        await CheckAsync("Client expires normal and fallback enrichment caches", async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "rhino-enrichment-check-" + Guid.NewGuid().ToString("N"));
            try
            {
                var handler = new Handler();
                var now = DateTimeOffset.UtcNow;
                var client = new OsmEnrichmentClient(http: new HttpClient(handler), cacheDirectory: directory,
                    requestTimeout: TimeSpan.FromMilliseconds(100), utcNow: () => now);
                var box = new BoundingBox2D(8.676, 50.099, 8.685, 50.105);
                await client.LoadWaysAsync(box);
                now = now.AddDays(8);
                await client.LoadWaysAsync(box);
                Need(handler.Calls == 2, $"The expired response was reused: {handler.Calls} calls");
                now = now.AddDays(8);
                handler.Hang = true;
                try
                {
                    await client.LoadWaysWithFallbackAsync(box);
                    throw new Exception("An expired response was used as timeout fallback.");
                }
                catch (TimeoutException) { }
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        });

        await CheckAsync("Client honors its request budget with a TimeoutException when no cache exists", async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "rhino-enrichment-check-" + Guid.NewGuid().ToString("N"));
            try
            {
                var handler = new Handler { Hang = true };
                var client = new OsmEnrichmentClient(http: new HttpClient(handler), cacheDirectory: directory,
                    requestTimeout: TimeSpan.FromMilliseconds(100));
                try
                {
                    await client.LoadWaysWithFallbackAsync(new BoundingBox2D(8.676, 50.099, 8.685, 50.105));
                    throw new Exception("A hanging server did not time out.");
                }
                catch (TimeoutException) { }
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        });

        await CheckAsync("Client preserves underground matches from partial cached responses", async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "rhino-enrichment-check-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, "seed.json"), UndergroundResponse);
                var handler = new Handler { Hang = true };
                var client = new OsmEnrichmentClient(http: new HttpClient(handler), cacheDirectory: directory,
                    requestTimeout: TimeSpan.FromMilliseconds(100));
                var queryBox = new BoundingBox2D(8.676, 50.099, 8.685, 50.105);
                var result = await client.LoadWaysWithFallbackAsync(queryBox);
                Need(result.UsedCachedFallback && result.CachedFiles == 1,
                    $"The timeout did not use the cached response: {result}");
                Need(result.Ways.Count == 1 && result.Ways[0].Id == 42 && handler.Calls >= 1,
                    "The fallback retained an out-of-box way or did not exercise the timeout path.");
                var data = new OsmDataSet(
                    new List<OsmAreaFeature> { Footprint(1, 8.676, 50.099, 8.677, 50.100) },
                    new List<OsmLinearFeature>(), new List<OsmAreaFeature>(),
                    new List<OsmAreaFeature>(), new List<OsmLinearFeature>());
                var matches = OsmBuildingEnrichment.MatchFootprints(data.Buildings, result.Ways, default, 0.9, queryBox);
                var usableMatched = matches.Count(match => match is not null &&
                    !OsmBuildingEnrichment.IsUnderground(match.Tags));
                Need(matches.Count(match => match is not null) == 1 && usableMatched == 0,
                    "A preserved underground match was counted as usable enrichment.");
                var applied = OsmBuildingEnrichment.Apply(data, matches, out var filtered, out _, out _,
                    "Cached OSM attribute enrichment", allowUndergroundFilter: false);
                Need(filtered == 0 && applied.Buildings.Count == 1 && applied.Buildings[0].Tags["height"] == "5",
                    $"Partial cached enrichment deleted or changed the footprint: {filtered}");
                Need(applied.StatusNote.Contains("left 1 underground match(es) unchanged because cached enrichment is incomplete", StringComparison.Ordinal),
                    $"The partial-cache preservation was not named in the note: {applied.StatusNote}");
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        });

        await CheckAsync("Client preserves cached fallback across multi-cell timeouts", async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "rhino-enrichment-check-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, "seed.json"), UndergroundResponse);
                var handler = new Handler { Hang = true };
                var client = new OsmEnrichmentClient(http: new HttpClient(handler), cacheDirectory: directory,
                    requestTimeout: TimeSpan.FromMilliseconds(100));
                var box = new BoundingBox2D(8.676, 50.099, 8.685, 50.107);
                Need(OsmEnrichmentClient.CellGrid(box).Count > 1, "The timeout fixture must span multiple cells.");
                var result = await client.LoadWaysWithFallbackAsync(box);
                Need(result.UsedCachedFallback && result.CachedFiles == 1 && result.Ways.Count == 1 &&
                    result.Ways[0].Id == 42, $"Multi-cell timeout fallback changed: {result}");
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        });

        await CheckAsync("Client fails over to the mirror after a capacity error", async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "rhino-enrichment-check-" + Guid.NewGuid().ToString("N"));
            try
            {
                var handler = new Handler { FailHost = "overpass-api.de" };
                var client = new OsmEnrichmentClient(http: new HttpClient(handler), cacheDirectory: directory);
                var result = await client.LoadWaysAsync(new BoundingBox2D(8.676, 50.099, 8.685, 50.105));
                Need(handler.Calls == 2, $"Expected 2 endpoint attempts, got {handler.Calls}.");
                Need(result.HttpRequests == 2, $"Failover reported {result.HttpRequests} requests instead of two attempts.");
                Need(result.Ways.Count == 1 && result.Ways[0].Id == 11, "Failover response was not parsed.");
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        });

        await CheckAsync("Client fails over after a malformed HTTP-200 response", async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "rhino-enrichment-check-" + Guid.NewGuid().ToString("N"));
            try
            {
                const string malformed = "{\"elements\":[{\"type\":\"way\",\"id\":1,\"geometry\":[null]}]}";
                var handler = new Handler();
                handler.CustomResponse = (call, body, token) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(call == 1 ? malformed : SampleResponse, Encoding.UTF8, "application/json")
                });
                var client = new OsmEnrichmentClient(http: new HttpClient(handler), cacheDirectory: directory);
                var result = await client.LoadWaysAsync(new BoundingBox2D(8.676, 50.099, 8.685, 50.105));
                Need(handler.Calls == 2 && result.HttpRequests == 2 && result.Ways.Count == 1,
                    $"Malformed success did not fail over correctly: calls {handler.Calls}, reported {result.HttpRequests}");
                Need(result.ResponseBytes == Encoding.UTF8.GetByteCount(malformed) + Encoding.UTF8.GetByteCount(SampleResponse),
                    $"Failover omitted a transferred response body: {result.ResponseBytes} bytes");
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        });

        await CheckAsync("Client remembers a recent failure without re-requesting", async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "rhino-enrichment-check-" + Guid.NewGuid().ToString("N"));
            try
            {
                var handler = new Handler { Status = HttpStatusCode.InternalServerError };
                var client = new OsmEnrichmentClient(http: new HttpClient(handler), cacheDirectory: directory);
                var box = new BoundingBox2D(8.676, 50.099, 8.685, 50.105);
                try { await client.LoadWaysAsync(box); throw new Exception("Expected the first call to fail."); }
                catch (HttpRequestException) { }
                var callsAfterFirst = handler.Calls;
                try { await client.LoadWaysAsync(box); throw new Exception("Expected the cached failure."); }
                catch (HttpRequestException) { }
                Need(handler.Calls == callsAfterFirst,
                    $"A recent failure was not remembered: {handler.Calls} calls after the repeat.");
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        });

        await CheckAsync("Client surfaces server errors honestly", async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "rhino-enrichment-check-" + Guid.NewGuid().ToString("N"));
            try
            {
                var handler = new Handler { Status = HttpStatusCode.InternalServerError };
                var client = new OsmEnrichmentClient(http: new HttpClient(handler), cacheDirectory: directory);
                try
                {
                    await client.LoadWaysAsync(new BoundingBox2D(8.676, 50.099, 8.685, 50.105));
                    throw new Exception("A server error was accepted.");
                }
                catch (HttpRequestException) { }
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        });

        Check("Apply raises buildings by their mapped roof levels", () =>
        {
            var noHeightTags = new Dictionary<string, string?>(StringComparer.Ordinal);
            var buildings = new List<OsmAreaFeature>
            {
                Footprint(1, 0, 0, 1, 1),   // levels 4 + roof 1 -> 5 + 3 = 8
                Footprint(2, 2, 0, 3, 1),   // levels 4 + roof 2 -> 5 + 6 = 11
                Footprint(3, 4, 0, 5, 1),   // roof without building levels -> no raise
                Footprint(4, 6, 0, 7, 1),   // explicit height wins over roof
                Footprint(5, 8, 0, 9, 1),   // roof level list -> ignored
                new OsmAreaFeature(6, new List<LinearRing> { new(Ring(10, 0, 11, 1)) }, new List<LinearRing>(), noHeightTags)
            };
            var data = new OsmDataSet(buildings, new List<OsmLinearFeature>(), new List<OsmAreaFeature>(),
                new List<OsmAreaFeature>(), new List<OsmLinearFeature>());
            Dictionary<string, string?> Tags(params (string Key, string Value)[] pairs)
            {
                var d = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var (k, v) in pairs) d[k] = v;
                return d;
            }
            var matches = new List<OsmEnrichmentMatch?>
            {
                new OsmEnrichmentMatch(11, 1.0, Tags(("building:levels", "4"), ("roof:levels", "1"))),
                new OsmEnrichmentMatch(12, 1.0, Tags(("building:levels", "4"), ("roof:levels", "2"))),
                new OsmEnrichmentMatch(13, 1.0, Tags(("roof:levels", "1"))),
                new OsmEnrichmentMatch(14, 1.0, Tags(("building:levels", "4"), ("roof:levels", "1"), ("height", "20"))),
                new OsmEnrichmentMatch(15, 1.0, Tags(("building:levels", "4"), ("roof:levels", "1;2"))),
                new OsmEnrichmentMatch(16, 1.0, Tags(("building:levels", "4"), ("roof:levels", "1")))
            };
            var result = OsmBuildingEnrichment.Apply(data, matches, out var filtered, out var overridden, out var roofRaised);
            Need(filtered == 0, $"No underground ways here, got {filtered} filters.");
            Need(roofRaised == 2, $"Expected 2 roof raises (levels+roof only), got {roofRaised}.");
            Need(overridden == 1, $"Expected 1 explicit height override, got {overridden}.");
            Need(result.Buildings[0].Tags["height"] == "8", $"Roof 1 should raise 5 to 8, got {result.Buildings[0].Tags["height"]}.");
            Need(result.Buildings[1].Tags["height"] == "11", $"Roof 2 should raise 5 to 11, got {result.Buildings[1].Tags["height"]}.");
            Need(result.Buildings[2].Tags["height"] == "5", "Roof without building levels must not raise.");
            Need(result.Buildings[3].Tags["height"] == "20", "Explicit height must win over the roof raise.");
            Need(result.Buildings[4].Tags["height"] == "5", "A roof level list must be ignored.");
            Need(result.Buildings[5].Tags.ContainsKey("height") == false, "A feature without tile height must not gain one.");
            Need(result.StatusNote.Contains("raised 2 building(s) by their mapped roof levels", StringComparison.Ordinal),
                $"Roof raise missing from the note: {result.StatusNote}");
        });

        Check("CellGrid keeps small areas single and tiles large areas exactly", () =>
        {
            var small = new BoundingBox2D(8.676, 50.099, 8.685, 50.105);
            var smallCells = OsmEnrichmentClient.CellGrid(small);
            Need(smallCells.Count == 1 && smallCells[0] == small, "A small area must stay one cell.");

            var medium = new BoundingBox2D(8.65, 50.08, 8.72, 50.12);
            var cells = OsmEnrichmentClient.CellGrid(medium);
            Need(cells.Count > 1 && cells.Count <= 64, $"Medium area should split into 2-64 cells, got {cells.Count}.");
            Need(cells[0].MinX == medium.MinX && cells[0].MinY == medium.MinY, "Grid must start at the box corner.");
            Need(cells[^1].MaxX == medium.MaxX && cells[^1].MaxY == medium.MaxY, "Grid must end at the box corner.");
            var covered = cells.Sum(c => (c.MaxX - c.MinX) * (c.MaxY - c.MinY));
            var area = (medium.MaxX - medium.MinX) * (medium.MaxY - medium.MinY);
            Need(Math.Abs(covered - area) < 1e-12, "Cells must tile the box exactly without gaps or overlap.");

            var huge = new BoundingBox2D(0, 40, 20, 60);
            var hugeCells = OsmEnrichmentClient.CellGrid(huge);
            Need(hugeCells.Count == 1 && hugeCells[0] == huge, "An area beyond the cell cap must fall back to one query.");
        });

        await CheckAsync("Client queries large areas in cells and dedupes border ways", async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "rhino-enrichment-check-" + Guid.NewGuid().ToString("N"));
            try
            {
                var box = new BoundingBox2D(8.65, 50.08, 8.72, 50.12);
                var cells = OsmEnrichmentClient.CellGrid(box);
                Need(cells.Count > 1, "Test box must split into cells.");
                var handler = new Handler(); // same way id 11 in every cell response
                var client = new OsmEnrichmentClient(http: new HttpClient(handler), cacheDirectory: directory);
                var result = await client.LoadWaysAsync(box);
                Need(handler.Calls == cells.Count, $"Expected {cells.Count} cell requests, got {handler.Calls}.");
                Need(result.HttpRequests == cells.Count, "Request count should sum the cells.");
                Need(result.Ways.Count == 1 && result.Ways[0].Id == 11,
                    $"Border-crossing ways must dedupe by id, got {result.Ways.Count} ways.");
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        });

        await CheckAsync("Client fails the whole load when one cell fails", async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "rhino-enrichment-check-" + Guid.NewGuid().ToString("N"));
            try
            {
                var box = new BoundingBox2D(8.65, 50.08, 8.72, 50.12);
                var handler = new Handler { FailAfterCalls = 2 }; // third request onward fails, both endpoints
                var client = new OsmEnrichmentClient(http: new HttpClient(handler), cacheDirectory: directory);
                try
                {
                    await client.LoadWaysAsync(box);
                    throw new Exception("A failing cell must fail the whole load.");
                }
                catch (HttpRequestException) { }
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        });

        await CheckAsync("Client stops sibling cells after a non-timeout cell failure", async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "rhino-enrichment-check-" + Guid.NewGuid().ToString("N"));
            var siblingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var failureSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSibling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var failingCalls = 0;
            var siblingBlocked = 0;
            try
            {
                var box = new BoundingBox2D(8.65, 50.08, 8.72, 50.12);
                var cells = OsmEnrichmentClient.CellGrid(box);
                var failingQuery = OsmBuildingEnrichment.BuildQuery(cells[0]);
                var handler = new Handler();
                handler.CustomResponse = async (call, body, token) =>
                {
                    var query = System.Net.WebUtility.UrlDecode(body);
                    if (query.Contains(failingQuery, StringComparison.Ordinal))
                    {
                        var failingCall = Interlocked.Increment(ref failingCalls);
                        if (failingCall == 1) await siblingStarted.Task;
                        if (failingCall == 2) failureSent.TrySetResult();
                        return new HttpResponseMessage(HttpStatusCode.GatewayTimeout)
                        {
                            Content = new StringContent("busy", Encoding.UTF8, "text/plain")
                        };
                    }
                    if (Interlocked.Exchange(ref siblingBlocked, 1) == 0)
                    {
                        siblingStarted.TrySetResult();
                        await releaseSibling.Task.WaitAsync(token);
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(SampleResponse, Encoding.UTF8, "application/json")
                    };
                };
                var client = new OsmEnrichmentClient(http: new HttpClient(handler), cacheDirectory: directory,
                    requestTimeout: TimeSpan.FromSeconds(5));
                var load = client.LoadWaysAsync(box);
                Exception? error = null;
                try
                {
                    await siblingStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    await failureSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    var completed = await Task.WhenAny(load, Task.Delay(1000));
                    Need(completed == load, "A 504 cell waited for an unrelated blocked sibling.");
                    try { await load; }
                    catch (Exception ex) { error = ex; }
                }
                finally
                {
                    releaseSibling.TrySetResult();
                    try { await load; } catch (Exception) { }
                }
                Need(error is HttpRequestException http && http.StatusCode == HttpStatusCode.GatewayTimeout,
                    $"The original 504 was not preserved: {error}");
                Need(failingCalls == 2, $"The mirror was not tried exactly once: {failingCalls} calls.");
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        });

        await CheckAsync("Client prioritizes a published cell error over a sibling timeout", async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "rhino-enrichment-check-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(Path.Combine(directory, "seed.json"), UndergroundResponse);
                var box = new BoundingBox2D(8.676, 50.099, 8.685, 50.107);
                var cells = OsmEnrichmentClient.CellGrid(box);
                Need(cells.Count == 2, $"The mixed-completion fixture requires two cells, got {cells.Count}.");
                var client = new OsmEnrichmentClient(http: new HttpClient(new Handler()), cacheDirectory: directory);
                var failures = typeof(OsmEnrichmentClient).GetField("_failures", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .GetValue(client)!;
                var tryAdd = failures.GetType().GetMethod("TryAdd")!;
                void CacheFailure(BoundingBox2D cell, Exception error)
                {
                    var key = "enrich|" + OsmBuildingEnrichment.BuildQuery(cell);
                    Need((bool)tryAdd.Invoke(failures, new object[] { key, (DateTimeOffset.UtcNow, error) })!,
                        "The controlled failure could not be cached.");
                }
                // Both cached failures complete without network waits. The
                // timeout is first so a WhenAll-only coordinator selects it.
                CacheFailure(cells[0], new TimeoutException("slow cell"));
                CacheFailure(cells[1], new HttpRequestException("busy cell", null, HttpStatusCode.GatewayTimeout));
                try
                {
                    await client.LoadWaysWithFallbackAsync(box);
                    throw new Exception("A sibling timeout hid the published 504 and used cached fallback.");
                }
                catch (HttpRequestException ex)
                {
                    Need(ex.StatusCode == HttpStatusCode.GatewayTimeout,
                        $"The original 504 was not preserved: {ex.StatusCode}");
                }
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        });

        Console.WriteLine($"OSM enrichment checks passed ({checks} cases).");
    }
}
