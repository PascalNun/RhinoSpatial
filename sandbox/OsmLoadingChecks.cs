using System.Net;
using System.Text;
using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

internal static class OsmLoadingChecks
{
    private const string Road = "{\"elements\":[{\"type\":\"way\",\"id\":1,\"tags\":{\"highway\":\"residential\",\"railway\":\"tram\"},\"geometry\":[{\"lon\":7,\"lat\":51},{\"lon\":7.001,\"lat\":51.001}]}]}";
    private const string AreaWay = "{\"type\":\"way\",\"id\":1,\"tags\":{\"natural\":\"water\"},\"geometry\":[{\"lon\":7,\"lat\":51},{\"lon\":7.001,\"lat\":51},{\"lon\":7.001,\"lat\":51.001},{\"lon\":7,\"lat\":51}]}";
    private const string AreaRelation = "{\"type\":\"relation\",\"id\":1,\"tags\":{\"natural\":\"water\"},\"members\":[{\"type\":\"way\",\"role\":\"outer\",\"geometry\":[{\"lon\":7.002,\"lat\":51},{\"lon\":7.003,\"lat\":51},{\"lon\":7.003,\"lat\":51.001},{\"lon\":7.002,\"lat\":51}]}]}";
    private sealed class Handler(Func<string,HttpResponseMessage> send) : HttpMessageHandler
    {
        public int Calls;
        public Func<HttpRequestMessage,string,HttpResponseMessage>? Route;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        { Calls++;var query=await request.Content!.ReadAsStringAsync(token);return Route is null?send(query):Route(request,query); }
    }
    private static HttpResponseMessage Reply(string body)=>new(HttpStatusCode.OK){Content=new StringContent(body,Encoding.UTF8,"application/json")};
    private static OsmRequestOptions Options=>new(){BaseUrl="https://provider.test/osm",BoundingBox4326=new(7,51,7.001,51.001),IncludeBuildings=false,IncludeRoads=true};
    private static void Need(bool condition,string message){if(!condition)throw new Exception(message);}
    public static async Task ProbeAsync(string[] args)
    {
        if(args.Length<2)throw new ArgumentException("osm-probe <WGS84 minX,minY,maxX,maxY> [endpoint]");
        var b=args[1].Split(',').Select(v=>double.Parse(v,System.Globalization.CultureInfo.InvariantCulture)).ToArray();if(b.Length!=4)throw new ArgumentException("Four bounding-box coordinates required.");
        var options=Options with{BaseUrl=args.Length>2?args[2]:"",BoundingBox4326=new(b[0],b[1],b[2],b[3]),IncludeBuildings=true,IncludeRoads=true,TimeoutSeconds=10};
        var client=new OsmClient(null,new(){RequestTimeout=TimeSpan.FromSeconds(15),OperationTimeout=TimeSpan.FromSeconds(35)});
        var timer=System.Diagnostics.Stopwatch.StartNew();var result=await client.LoadDataAsync(options);var cold=timer.ElapsedMilliseconds;timer.Restart();var warm=await client.LoadDataAsync(options);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new{buildings=result.Buildings.Count,roads=result.Roads.Count,result.StatusNote,result.UnavailableCategories,coldMilliseconds=cold,warmMilliseconds=timer.ElapsedMilliseconds,coldMetrics=result.Metrics,warmMetrics=warm.Metrics,warmStatus=warm.StatusNote},new System.Text.Json.JsonSerializerOptions{WriteIndented=true}));
    }

    public static async Task RunAsync()
    {
        int count=0;
        async Task Check(string name,Func<Task> run){await run();count++;Console.WriteLine("PASS "+name);}
        await Check("Buildings and roads need only one more request for water", async () =>
        {
            var building = AreaWay.Replace("natural", "building").Replace("water", "yes");
            var combined = Road.Insert(Road.IndexOf('[') + 1, building.Replace("\"id\":1", "\"id\":2") + ",");
            using var handler = new Handler(query => Reply(query.Contains("water") ? "{\"elements\":[" + AreaWay + "]}" : combined));
            using var http = new HttpClient(handler);
            var client = new OsmClient(http);
            var site = Options with { IncludeBuildings = true };
            var first = await client.LoadDataAsync(site);
            var second = await client.LoadDataAsync(site with { IncludeWater = true });
            var water = await client.LoadDataAsync(site with { IncludeBuildings = false, IncludeRoads = false, IncludeWater = true });
            Need(first.Metrics.HttpRequestsStarted == 1 && second.Metrics.HttpRequestsStarted == 1 &&
                water.Metrics.HttpRequestsStarted == 0 && handler.Calls == 2, "Unexpected layer request count");
            Need(first.Buildings.Count == 1 && first.Roads.Count == 1 && second.WaterAreas.Count == 1 &&
                second.Buildings.Count == 1 && second.Roads.Count == 1 && water.Buildings.Count == 0 &&
                water.Roads.Count == 0 && water.WaterAreas.Count == 1, "Wrong layer contents after toggle");
        });
        await Check("Changing layers reuses complete combined results, including empty layers", async () =>
        {
            var queries = new List<string>();
            using var handler = new Handler(query =>
            {
                queries.Add(Uri.UnescapeDataString(query));
                return Reply(query.Contains("water") ? "{\"elements\":[" + AreaWay + "]}" : Road);
            });
            using var http = new HttpClient(handler);
            var client = new OsmClient(http);
            var options = Options with { IncludeBuildings = true, IncludeRail = true };
            await client.LoadDataAsync(options);
            var added = await client.LoadDataAsync(options with { IncludeWater = true });
            Need(queries.Count == 2 && queries[1].Contains("water") && !queries[1].Contains("building") &&
                !queries[1].Contains("highway") && !queries[1].Contains("railway"), "Requested a completed layer again");
            Need(added.Roads.Count == 1 && added.Rails.Count == 1 && added.WaterAreas.Count == 1, "Multi-use feature lost");
            var subset = await client.LoadDataAsync(options with { IncludeRoads = false });
            Need(queries.Count == 2 && subset.Roads.Count == 0 && subset.Rails.Count == 1 && subset.WaterAreas.Count == 0, "Subset leaked categories or fetched empty coverage again");
            await client.LoadDataAsync(Options with { BaseUrl = "https://another.test/osm" });
            Need(queries.Count == 3, "Changed provider inherited a previous result");
        });
        await Check("New combined layers retry without reloading successful layers", async () =>
        {
            using var handler = new Handler(q => q.Contains("railway") ? new(HttpStatusCode.BadRequest) : Reply(Road));
            using var http = new HttpClient(handler);
            var client = new OsmClient(http);
            await client.LoadDataAsync(Options);
            var more = Options with { IncludeRail = true };
            var partial = await client.LoadDataAsync(more);
            Need(partial.Roads.Count == 1 && partial.UnavailableCategories.SequenceEqual(new[]{"Rail"}), "Missing rail hidden");
            await client.LoadDataAsync(more);
            Need(handler.Calls == 3, "Partial study promoted to complete cache");
        });
        await Check("Partial retry only requests the missing category",async()=>
        {
            bool fail=true;int roads=0,water=0;
            using var h=new Handler(q=>
            {
                if(q.Contains("water")){water++;return fail?new(HttpStatusCode.BadRequest){Content=new StringContent("Unavailable")}:Reply("{\"elements\":["+AreaWay+"]}");}
                roads++;return Reply(Road);
            });
            using var http=new HttpClient(h);var client=new OsmClient(http);var options=Options with{IncludeWater=true};
            var first=await client.LoadDataAsync(options);Need(first.Roads.Count==1&&first.UnavailableCategories.Contains("Water"),"Partial result was hidden");
            fail=false;var second=await client.LoadDataAsync(options);Need(second.Roads.Count==1&&second.WaterAreas.Count==1&&roads==1&&water==2,"Successful category fetched again or incomplete cache reused");
            await client.LoadDataAsync(options);Need(h.Calls==3,"Complete result was not reused");
        });
        await Check("Valid empty coverage is cached without a provider error",async()=>
        {
            using var h=new Handler(_=>Reply("{\"elements\":[]}"));using var http=new HttpClient(h);var c=new OsmClient(http);
            Need((await c.LoadDataAsync(Options)).Roads.Count==0,"Unexpected empty result");await c.LoadDataAsync(Options);Need(h.Calls==1,"Empty coverage fetched twice");
        });
        await Check("Way and relation numeric IDs do not collide",async()=>
        {
            using var h=new Handler(_=>Reply("{\"elements\":["+AreaWay+","+AreaRelation+"]}"));using var http=new HttpClient(h);
            var data=await new OsmClient(http).LoadDataAsync(Options with{IncludeRoads=false,IncludeWater=true});Need(data.WaterAreas.Count==2&&data.WaterAreas.Select(v=>v.SourceType).Distinct().Count()==2,"Way/relation overwrote another feature");
        });
        await Check("A shared road/tram way reaches both requested outputs",async()=>
        {
            using var h=new Handler(_=>Reply(Road));using var http=new HttpClient(h);var data=await new OsmClient(http).LoadDataAsync(Options with{IncludeRail=true});Need(data.Roads.Count==1&&data.Rails.Count==1,"First category suppressed another selected category");
        });
        await Check("Nearby study areas do not alias through rounded cache bounds",async()=>
        {
            using var h=new Handler(_=>Reply(Road));using var http=new HttpClient(h);var c=new OsmClient(http);
            await c.LoadDataAsync(Options with{BoundingBox4326=new(7.00000001,51,7.001,51.001)});await c.LoadDataAsync(Options with{BoundingBox4326=new(7.00000002,51,7.001,51.001)});Need(h.Calls==2,"Different selections shared a rounded cache key");
        });
        await Check("Malformed payload is not accepted as empty coverage",async()=>
        {
            using var h=new Handler(_=>Reply("{}"));using var http=new HttpClient(h);
            try{await new OsmClient(http).LoadDataAsync(Options);throw new Exception("Malformed response accepted");}catch(InvalidOperationException){}
        });
        await Check("Open relation fragments cannot become invented closed areas",async()=>
        {
            var incomplete=AreaRelation.Replace(",{\"lon\":7.002,\"lat\":51}]", "]");
            using var h=new Handler(_=>Reply("{\"elements\":["+incomplete+"]}"));using var http=new HttpClient(h);
            try{await new OsmClient(http).LoadDataAsync(Options with{IncludeRoads=false,IncludeWater=true});throw new Exception("Incomplete ring accepted");}catch(InvalidOperationException){}
        });
        foreach(var status in new[]{HttpStatusCode.TooManyRequests,HttpStatusCode.BadGateway})
        await Check("Do not repeat unavailable endpoints across categories: "+status,async()=>
        {
            int primary=0,backup=0;bool recover=false;
            using var h=new Handler(_=>throw new Exception("Unexpected route"));
            h.Route=(request,query)=>
            {
                if(request.RequestUri!.Host=="overpass-api.de")
                {primary++;if(!recover)return new(status){Content=new StringContent("Unavailable")};}
                else backup++;
                return Reply(query.Contains("water")?"{\"elements\":["+AreaWay+"]}":Road);
            };
            using var http=new HttpClient(h);var c=new OsmClient(http);var options=Options with{BaseUrl="",IncludeWater=true};
            var result=await c.LoadDataAsync(options);
            Need(result.Roads.Count==1&&result.WaterAreas.Count==1&&backup==2,"Fallback lost a category");
            var failures=status==HttpStatusCode.TooManyRequests?1:2;Need(primary==failures,"Unavailable primary retried for another category");
            recover=true;await c.LoadDataAsync(options with{BoundingBox4326=new(7,51,7.002,51.002)});
            Need(primary>failures,"Endpoint failure leaked into a later load");
        });
        await Check("Repeated error pages stop a tiled load and only missing tiles retry", async () =>
        {
            int calls = 0;
            bool recovered = false;
            using var handler = new Handler(_ => Reply(++calls == 1 || recovered ? Road : "<html>Unavailable</html>"));
            using var http = new HttpClient(handler);
            var client = new OsmClient(http);
            var options = Options with { BoundingBox4326 = new(7, 51, 7.016, 51.001) };
            var partial = await client.LoadDataAsync(options);
            Need(calls == 3 && partial.Roads.Count == 1 && partial.UnavailableCategories.Contains("Roads"), "Error pages repeated or partial tile lost");
            recovered = true;
            var retry = await client.LoadDataAsync(options);
            Need(calls == 6 && retry.UnavailableCategories.Count == 0, "Incomplete tiles did not recover");
            await client.LoadDataAsync(options);
            Need(calls == 6, "Recovered load was not reused");
        });
        await Check("A successful tile clears a previous error page", async () =>
        {
            int calls = 0;
            using var handler = new Handler(_ => Reply(++calls % 2 == 0 ? Road : "<html>Unavailable</html>"));
            using var http = new HttpClient(handler);
            var result = await new OsmClient(http).LoadDataAsync(Options with { BoundingBox4326 = new(7, 51, 7.016, 51.001) });
            Need(calls == 4 && result.Roads.Count == 1 && result.UnavailableCategories.Contains("Roads"), "Isolated failures stopped the load");
        });
        await Check("Progress identifies request units and cached results",async()=>
        {
            using var h=new Handler(q=>Reply(q.Contains("water")?"{\"elements\":["+AreaWay+"]}":Road));
            using var http=new HttpClient(h);var c=new OsmClient(http);var notes=new List<string>();var options=Options with{IncludeWater=true};
            await c.LoadDataAsync(options,notes.Add);Need(notes.Any(n=>n.Contains("Roads (1/2)"))&&notes.Any(n=>n.Contains("Water (2/2)")),"Request progress missing");
            notes.Clear();await c.LoadDataAsync(options,notes.Add);Need(h.Calls==2&&notes.Any(n=>n.Contains("reused recent data")),"Cache progress missing");
        });
        Console.WriteLine($"OSM loading checks passed: {count}.");
    }
}
