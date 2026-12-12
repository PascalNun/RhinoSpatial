using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

internal static class OsmRingAssemblyChecks
{
    private static readonly OsmRequestOptions Options = new()
    {
        BaseUrl = "https://provider.test/osm",
        BoundingBox4326 = new(7, 51, 7.001, 51.001),
        IncludeBuildings = false, IncludeRoads = false, IncludeWater = true,
        IncludeGreen = false, IncludeRail = false
    };
    private sealed class Handler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
    private static Coordinate2D P(double x, double y) => new(x, y);
    private static List<Coordinate2D> Segment(params Coordinate2D[] points) => points.ToList();
    private static List<Coordinate2D> Box(double x, double y, double edge = 0.001) =>
        Segment(P(x,y), P(x+edge,y), P(x+edge,y+edge), P(x,y+edge), P(x,y));
    private static string Payload(IEnumerable<List<Coordinate2D>> segments) => JsonSerializer.Serialize(new
    {
        elements = new[] { new { type = "relation", id = 99L, tags = new { natural = "water" },
            members = segments.Select((points, index) => new { type = "way", @ref = index + 1, role = "outer", geometry = points.Select(p => new { lon = p.X, lat = p.Y }) }) } }
    });
    private static async Task<OsmDataSet> Load(string payload)
    {
        using var handler = new Handler(payload);
        using var http = new HttpClient(handler);
        return await new OsmClient(http).LoadDataAsync(Options);
    }
    private static void Need(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static async Task Reject(string payload, string diagnostic)
    {
        Exception? failure = null;
        try { await Load(payload); } catch (InvalidOperationException ex) { failure = ex; }
        Need(failure is not null && failure.Message.Contains(diagnostic, StringComparison.OrdinalIgnoreCase), "Expected boundary rejection: " + diagnostic);
    }
    private static List<LinearRing> Assemble(List<List<Coordinate2D>> segments, CancellationToken token = default)
    {
        var method = typeof(OsmClient).GetMethod("AssembleRelationRings", BindingFlags.NonPublic | BindingFlags.Static)!;
        try { return (List<LinearRing>)method.Invoke(null, new object[] { segments, token })!; }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        { ExceptionDispatchInfo.Capture(ex.InnerException).Throw(); throw; }
    }

    public static async Task RunAsync()
    {
        var count = 0;
        async Task Check(string name, Func<Task> run) { await run(); count++; Console.WriteLine("PASS " + name); }
        await Check("Shuffled and reversed member ways form one complete ring", async () =>
        {
            var a=P(7,51); var b=P(7.001,51); var c=P(7.001,51.001); var d=P(7,51.001);
            var data = await Load(Payload(new[] { Segment(c,b), Segment(a,d), Segment(a,b), Segment(d,c) }));
            var rings = data.WaterAreas.Single().OuterRings;
            Need(rings.Count == 1 && rings[0].Points.Count == 5 && rings[0].Points[0] == rings[0].Points[^1], "Complete boundary was not reconstructed");
        });
        await Check("Disjoint member rings retain their separate boundaries", async () =>
        {
            var data = await Load(Payload(new[] { Box(7,51), Box(7.01,51.01) }));
            Need(data.WaterAreas.Single().OuterRings.Count == 2, "Disjoint shell lost");
        });
        await Check("Closed rings touching at one point retain two shells", async () =>
        {
            var data=await Load(Payload(new[] { Box(7,51), Box(7.001,51.001) }));
            Need(data.WaterAreas.Single().OuterRings.Count==2,"Touching shells became a figure-eight ring");
        });
        await Check("Endpoint tolerance still joins across index cell boundaries", async () =>
        {
            var a=P(7,51); var b=P(7.000000019,51); var c=P(7.001,51.001);
            var data = await Load(Payload(new[] { Segment(a,b), Segment(P(b.X+0.000000009,b.Y),c), Segment(c,a) }));
            Need(data.WaterAreas.Single().OuterRings.Single().Points.Count == 4, "Existing endpoint tolerance changed");
        });
        await Check("Endpoint gaps beyond the tolerance remain incomplete", async () =>
        {
            var a=P(7,51); var b=P(7.001,51); var c=P(7.001,51.001);
            await Reject(Payload(new[] { Segment(a,b), Segment(P(b.X+0.000000011,b.Y),c), Segment(c,a) }), "incomplete");
        });
        await Check("A two-point orphan cannot disappear beside a valid shell", () =>
            Reject(Payload(new[] { Box(7,51), Segment(P(7.01,51.01), P(7.011,51.011)) }), "incomplete"));
        await Check("A closed two-point degenerate boundary is rejected", () =>
            Reject(Payload(new[] { Segment(P(7,51),P(7,51)) }), "degenerate"));
        foreach (var invalid in new[] { "{}", "null", "{\"lon\":181,\"lat\":51}", "{\"lon\":7,\"lat\":91}", "{\"lon\":1e999,\"lat\":51}", "{\"lon\":\"7\",\"lat\":51}" })
        await Check("Invalid coordinate is not omitted: " + invalid, async () =>
        {
            var payload=Payload(new[] { Box(7,51) });
            const string point="{\"lon\":7.001,\"lat\":51}";
            Need(payload.Contains(point), "Invalid coordinate fixture did not match a point");
            await Reject(payload.Replace(point,invalid), "invalid longitude/latitude");
        });
        await Check("Three thousand shuffled segments retain every boundary vertex", async () =>
        {
            const int size=3000;
            var points=Enumerable.Range(0,size).Select(i=>P(7+Math.Cos(2*Math.PI*i/size)*0.001,51+Math.Sin(2*Math.PI*i/size)*0.001)).ToArray();
            var random=new Random(42);
            var segments=Enumerable.Range(0,size).Select(i=>random.Next(2)==0?Segment(points[i],points[(i+1)%size]):Segment(points[(i+1)%size],points[i])).OrderBy(_=>random.Next()).ToList();
            var watch=Stopwatch.StartNew();
            var data=await Load(Payload(segments));
            var ring=data.WaterAreas.Single().OuterRings.Single();
            Need(ring.Points.Count==size+1&&ring.Points.Distinct().Count()==size,"Boundary vertices were simplified or lost");
            Console.WriteLine($"  3,000-segment fixture: {watch.ElapsedMilliseconds} ms (local parser fixture).");
        });
        await Check("Canceled ring assembly stops before indexing its members", () =>
        {
            using var cancel=new CancellationTokenSource(); cancel.Cancel();
            var rejected=false;
            try { Assemble(new(){Box(7,51)},cancel.Token); } catch (OperationCanceledException) { rejected=true; }
            Need(rejected,"Canceled assembly continued");
            return Task.CompletedTask;
        });
        await Check("Adversarial endpoint clusters stop at the comparison budget", () =>
        {
            // The first endpoint stays next to many nonmatching candidates as the
            // other end of the chain grows. Stop before repeated scans dominate.
            var segments = new List<List<Coordinate2D>> { Segment(P(7,51), P(7.01,51)) };
            for (var i = 0; i < 2100; i++)
                segments.Add(Segment(P(7.000000015,51), P(8,51 + i * .00001)));
            for (var i = 0; i < 1100; i++)
                segments.Add(Segment(P(7.01 + i * .00001,51), P(7.01 + (i + 1) * .00001,51)));
            var rejected=false;
            try { Assemble(segments); } catch (ServiceLimitException ex) { rejected=ex.Message.Contains("comparison budget"); }
            Need(rejected,"Pathological endpoint matching was not bounded");
            return Task.CompletedTask;
        });
        Console.WriteLine($"OSM ring assembly checks passed: {count}.");
    }
}
