using System.Net;
using System.Text;
using System.Text.Json;
using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

internal static class BuildingApiChecks
{
    private static readonly BoundingBox2D Bounds = new(399990, 5639990, 400100, 5640100);
    internal static SpatialContext2D Context => new("EPSG:25832", Bounds, Bounds, new(7.5, 50.8, 7.6, 50.9), new(Bounds.MinX, Bounds.MinY), false, new());
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { Requests.Add(request.RequestUri!); var response = await send(request, token); response.RequestMessage = request; return response; }
    }
    private static HttpResponseMessage Reply(string text, string type = "application/json", string? next = null, string? crs = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, type) };
        if (next is not null) response.Headers.TryAddWithoutValidation("Link", next);
        if (crs is not null) response.Headers.TryAddWithoutValidation("Content-Crs", "<" + crs + ">");
        return response;
    }
    private const string Root = "https://provider.test/city";
    private static string Collections(string format = "application/city+json", bool multiple = false) => JsonSerializer.Serialize(new { collections = (multiple ? new[] { "houses", "public" } : new[] { "houses" }).Select(id => new { id, title = id, links = new[] { new { rel = "items", type = format, href = "/datasets/" + id + "/items" } } }) });
    internal static string City(string id = "a", double x = 400000, string? crs = "EPSG:25832", string? next = null) => JsonSerializer.Serialize(new
    {
        type = "CityJSON", version = "1.1", metadata = crs is null ? new Dictionary<string, object>() : new Dictionary<string, object> { ["referenceSystem"] = crs },
        transform = new { scale = new[] { 1, 1, 1 }, translate = new[] { x, 5640000, 40 } },
        CityObjects = new Dictionary<string, object> { [id] = new { type = "Building", geometry = new[] { new { type = "MultiSurface", lod = "2.2", boundaries = new[] { new[] { new[] { 0, 1, 2, 3, 0 } } } } } } },
        vertices = new[] { new[] { 0, 0, 0 }, new[] { 10, 0, 0 }, new[] { 10, 10, 0 }, new[] { 0, 10, 0 } },
        links = next is null ? Array.Empty<object>() : new object[] { new { rel = "next", href = next } }
    });
    private static void Need(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task Fails<T>(Func<Task> run) where T : Exception
    { try { await run(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }

    public static async Task ProbeAsync(string[] args)
    {
        if(args.Length<4)throw new ArgumentException("building-api <source-url> <EPSG:code> <minX,minY,maxX,maxY> [collection]");
        var b=args[3].Split(',').Select(v=>double.Parse(v,System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        if(b.Length!=4)throw new ArgumentException("Four bounding-box coordinates required.");
        var bounds=new BoundingBox2D(b[0],b[1],b[2],b[3]);
        if(!ReferenceSourceMetadataReader.TryTransformBoundsToWgs84(args[2],bounds,out var wgs))throw new ArgumentException("Unsupported project CRS.");
        var context=new SpatialContext2D(args[2],bounds,bounds,wgs,new(b[0],b[1]),false,new());
        var client=new BuildingApiClient();var timer=System.Diagnostics.Stopwatch.StartNew();var result=await client.LoadAsync(args[1],args.Length>4?args[4]:null,context,Console.WriteLine);
        var elapsed=timer.ElapsedMilliseconds;timer.Restart();var warm=await client.LoadAsync(args[1],args.Length>4?args[4]:null,context);
        var points=result.Buildings.SelectMany(v=>v.Surfaces).SelectMany(v=>v.OuterPoints).ToList();
        Console.WriteLine(JsonSerializer.Serialize(new{result.Status,result.Pages,result.CachedPages,buildings=result.Buildings.Count,surfaces=result.Buildings.Sum(v=>v.Surfaces.Count),bounds=points.Count==0?null:new[]{points.Min(v=>v.X),points.Min(v=>v.Y),points.Min(v=>v.Z),points.Max(v=>v.X),points.Max(v=>v.Y),points.Max(v=>v.Z)},coldMilliseconds=elapsed,warmMilliseconds=timer.ElapsedMilliseconds,warmPages=warm.CachedPages,ids=result.Buildings.Take(5).Select(v=>v.Id)},new JsonSerializerOptions{WriteIndented=true}));
    }

    public static async Task RunAsync()
    {
        var count = 0;
        async Task Check(string name, Func<Task> run) { await run(); count++; Console.WriteLine("PASS " + name); }
        await Check("Generic landing/collection links, bounded request and XYZ", async () =>
        {
            using var h = new Handler((r, _) => Task.FromResult(Reply(r.RequestUri!.AbsolutePath == "/city" ? "{\"links\":[{\"rel\":\"data\",\"href\":\"/catalog\"}]}" : r.RequestUri.AbsolutePath == "/catalog" ? Collections() : City())));
            using var http = new HttpClient(h); var result = await new BuildingApiClient(http).LoadAsync(Root, null, Context);
            Need(result.Buildings.Count == 1 && result.Buildings[0].Surfaces[0].OuterPoints[0] == new Coordinate3D(400000, 5640000, 40), "3D placement changed");
            Need(result.Buildings[0].Surfaces[0].Part.Id == "a", "API placement lost part ownership");
            Need(h.Requests.Last().Query.Contains("bbox=") && !h.Requests.Last().Query.Contains("crs="), "Area/default CRS request was lost");
        });
        await Check("HTTP next link with several values and independent page transforms", async () =>
        {
            using var h = new Handler((r, _) => Task.FromResult(r.RequestUri!.AbsolutePath == "/city" ? Reply(Collections()) : r.RequestUri.Query.Contains("cursor=") ? Reply(City("b",400020)) : Reply(City(), next:"</help>; rel=\"alternate\"; title=\"Help, info\", <?cursor=two>; type=\"application/city+json\"; rel=\"next\"")));
            using var http = new HttpClient(h); var c = new BuildingApiClient(http); var result = await c.LoadAsync(Root,null,Context);
            Need(result.Pages==2 && result.Buildings.Count==2 && result.Buildings[1].Surfaces[0].OuterPoints[0].X==400020,"Paging/transform mismatch");
            Need(h.Requests.Last().Query.Contains("bbox="),"Cursor lost area constraint");
            var again=await c.LoadAsync(Root,null,Context); Need(again.CachedPages==2 && h.Requests.Count==4,"Validated pages were re-downloaded");
        });
        await Check("JSON next links and collection choice",async()=>
        {
            using var h=new Handler((r,_)=>Task.FromResult(Reply(r.RequestUri!.AbsolutePath=="/city"?Collections(multiple:true):r.RequestUri.Query.Contains("page=2")?City("b"):City(next:"?page=2"))));
            using var http=new HttpClient(h);var c=new BuildingApiClient(http);await Fails<InvalidDataException>(()=>c.LoadAsync(Root,null,Context));
            var result=await c.LoadAsync(Root,"public",Context);Need(result.Buildings.All(b=>b.SourceLayerName=="public")&&result.Pages==2,"Wrong collection/page");
        });
        await Check("Collection and items URLs discover through parent metadata",async()=>
        {
            var collection="{\"id\":\"houses\",\"links\":[{\"rel\":\"items\",\"type\":\"application/city+json\",\"href\":\"/datasets/houses/items\"}]}";
            using var h=new Handler((r,_)=>Task.FromResult(Reply(r.RequestUri!.AbsolutePath.EndsWith("/items")?City():collection)));
            using var http=new HttpClient(h);var c=new BuildingApiClient(http);Need((await c.LoadAsync("https://provider.test/datasets/houses/items",null,Context)).Buildings.Count==1,"Items URL failed");
        });
        await Check("CRS84h and compound CRS preserve height",async()=>
        {
            foreach(var crs in new[]{"http://www.opengis.net/def/crs/OGC/0/CRS84h","EPSG:5555"})
            {
                var body=crs.Contains("CRS84h")?City(crs:crs).Replace("400000","7.58").Replace("5640000","50.9").Replace("[10,0,0]","[0.0001,0,0]").Replace("[10,10,0]","[0.0001,0.0001,0]").Replace("[0,10,0]","[0,0.0001,0]"):City(crs:crs);
                using var h=new Handler((r,_)=>Task.FromResult(Reply(r.RequestUri!.AbsolutePath=="/city"?Collections():body)));
                using var http=new HttpClient(h);var result=await new BuildingApiClient(http).LoadAsync(Root,null,Context);Need(result.Buildings[0].Surfaces[0].OuterPoints.All(p=>p.Z==40),"Source height changed");
            }
        });
        foreach(var scenario in new[]{"unknown-crs","missing-crs","header-conflict","html","failed-page","repeated-url","repeated-body","conflicting-next","unsafe-link","duplicate-conflict"})
        await Check("Reject "+scenario+" without partial success",async()=>
        {
            using var h=new Handler((r,_)=>
            {
                if(r.RequestUri!.AbsolutePath=="/city")return Task.FromResult(Reply(scenario=="unsafe-link"?Collections().Replace("/datasets/houses/items","file:///data.gml"):Collections()));
                var second=r.RequestUri.Query.Contains("page=2");
                var response=scenario switch
                {
                    "unknown-crs"=>Reply(City(crs:"EPSG:9994326")), "missing-crs"=>Reply(City(crs:null)),
                    "header-conflict"=>Reply(City(),crs:"EPSG:25833"),"html"=>Reply("<html>Unavailable</html>","text/html"),
                    "failed-page" when second=>new HttpResponseMessage(HttpStatusCode.BadGateway){Content=new StringContent("Failed")},
                    "repeated-body"=>Reply(City(),next:"<?page=2>; rel=\"next\""),
                    "conflicting-next"=>Reply(City(),next:"<?page=2>; rel=\"next\", <?page=3>; rel=\"next\""),
                    "duplicate-conflict" when second=>Reply(City(x:400020)),
                    "repeated-url" when second=>Reply(City("b"),next:"<?page=2>; rel=\"next\""),
                    _=>Reply(City(),next:"<?page=2>; rel=\"next\"")
                };return Task.FromResult(response);
            });
            using var http=new HttpClient(h);var c=new BuildingApiClient(http);await Fails<Exception>(()=>c.LoadAsync(Root,null,Context));
        });
        await Check("Failed page can retry using only validated prior pages",async()=>
        {
            bool fail=true;int firstCalls=0;
            using var h=new Handler((r,_)=>
            {
                if(r.RequestUri!.AbsolutePath=="/city")return Task.FromResult(Reply(Collections()));
                if(!r.RequestUri.Query.Contains("page=2")){firstCalls++;return Task.FromResult(Reply(City(),next:"<?page=2>; rel=\"next\""));}
                return Task.FromResult(fail?new HttpResponseMessage(HttpStatusCode.BadGateway){Content=new StringContent("Fail")}:Reply(City("b")));
            });
            using var http=new HttpClient(h);var c=new BuildingApiClient(http);await Fails<HttpRequestException>(()=>c.LoadAsync(Root,null,Context));fail=false;var result=await c.LoadAsync(Root,null,Context);Need(firstCalls==1&&result.CachedPages==1&&result.Buildings.Count==2,"Retry lost validated pages");
        });
        await Check("Pre-cancellation makes no request",async()=>
        {
            using var h=new Handler((_,_)=>throw new Exception("Unexpected request"));using var http=new HttpClient(h);using var cancel=new CancellationTokenSource();cancel.Cancel();await Fails<OperationCanceledException>(()=>new BuildingApiClient(http).LoadAsync(Root,null,Context,cancellationToken:cancel.Token));Need(h.Requests.Count==0,"Canceled request sent");
        });
        await Check("Cancellation in a required page cannot publish prior geometry",async()=>
        {
            using var cancel=new CancellationTokenSource();
            using var h=new Handler((r,_)=>{if(r.RequestUri!.AbsolutePath=="/city")return Task.FromResult(Reply(Collections()));cancel.Cancel();return Task.FromResult(Reply(City()));});
            using var http=new HttpClient(h);await Fails<OperationCanceledException>(()=>new BuildingApiClient(http).LoadAsync(Root,null,Context,cancellationToken:cancel.Token));
        });
        await Check("Header CRS can identify otherwise undeclared CityJSON",async()=>
        {
            using var h=new Handler((r,_)=>Task.FromResult(r.RequestUri!.AbsolutePath=="/city"?Reply(Collections()):Reply(City(crs:null),crs:"EPSG:25832")));using var http=new HttpClient(h);Need((await new BuildingApiClient(http).LoadAsync(Root,null,Context)).Buildings.Count==1,"Header CRS ignored");
        });
        await Check("Empty declared CityJSON is valid no coverage",async()=>
        {
            var empty="{\"type\":\"CityJSON\",\"version\":\"1.1\",\"metadata\":{\"referenceSystem\":\"EPSG:25832\"},\"CityObjects\":{},\"vertices\":[]}";
            using var h=new Handler((r,_)=>Task.FromResult(Reply(r.RequestUri!.AbsolutePath=="/city"?Collections():empty)));using var http=new HttpClient(h);Need((await new BuildingApiClient(http).LoadAsync(Root,null,Context)).Buildings.Count==0,"Empty coverage failed");
        });
        await Check("Another provider advertises CityGML without CityJSON",async()=>
        {
            var gml="<core:CityModel xmlns:core='http://www.opengis.net/citygml/2.0' xmlns:b='http://www.opengis.net/citygml/building/2.0' xmlns:g='http://www.opengis.net/gml' g:srsName='EPSG:25832'><core:cityObjectMember><b:Building g:id='house'><b:lod2MultiSurface><g:MultiSurface><g:surfaceMember><g:Polygon><g:exterior><g:LinearRing><g:posList srsDimension='3'>400000 5640000 40 400010 5640000 40 400010 5640010 40 400000 5640010 40 400000 5640000 40</g:posList></g:LinearRing></g:exterior></g:Polygon></g:surfaceMember></g:MultiSurface></b:lod2MultiSurface></b:Building></core:cityObjectMember></core:CityModel>";
            using var h=new Handler((r,_)=>Task.FromResult(r.RequestUri!.AbsolutePath=="/city"?Reply(Collections("application/gml+xml")):Reply(gml,"application/gml+xml")));using var http=new HttpClient(h);var result=await new BuildingApiClient(http).LoadAsync(Root,null,Context);Need(result.Buildings.Count==1&&result.Buildings[0].Surfaces[0].OuterPoints[0].Z==40,"GML provider failed");
        });
        await Check("CityJSON sequences inherit each page's header metadata",async()=>
        {
            using var source=JsonDocument.Parse(City());
            var objects=source.RootElement.GetProperty("CityObjects");var vertices=source.RootElement.GetProperty("vertices");
            var header=JsonSerializer.Serialize(new{type="CityJSON",version="1.1",metadata=new{referenceSystem="EPSG:25832"},transform=new{scale=new[]{1,1,1},translate=new[]{400000,5640000,40}},CityObjects=new Dictionary<string,object>(),vertices=Array.Empty<object>()});
            var feature=JsonSerializer.Serialize(new{type="CityJSONFeature",id="a",CityObjects=objects,vertices});
            using var h=new Handler((r,_)=>Task.FromResult(r.RequestUri!.AbsolutePath=="/city"?Reply(Collections("application/city+json-seq")):Reply(header+"\n"+feature,"application/city+json-seq")));using var http=new HttpClient(h);var result=await new BuildingApiClient(http).LoadAsync(Root,null,Context);Need(result.Buildings.Count==1&&result.Buildings[0].Surfaces[0].OuterPoints[0].X==400000,"Sequence page failed");
        });
        await Check("An advertised total cannot silently omit required pages",async()=>
        {
            var body=City().Replace("\"links\":", "\"numberMatched\":10,\"numberReturned\":1,\"links\":");
            using var h=new Handler((r,_)=>Task.FromResult(Reply(r.RequestUri!.AbsolutePath=="/city"?Collections():body)));using var http=new HttpClient(h);await Fails<InvalidDataException>(()=>new BuildingApiClient(http).LoadAsync(Root,null,Context));
        });
        await Check("Declared response budget is enforced before parsing",async()=>
        {
            using var h=new Handler((r,_)=>{var response=Reply(r.RequestUri!.AbsolutePath=="/city"?Collections():City());if(r.RequestUri.AbsolutePath!="/city")response.Content.Headers.ContentLength=17*1024*1024;return Task.FromResult(response);});using var http=new HttpClient(h);await Fails<ServiceLimitException>(()=>new BuildingApiClient(http).LoadAsync(Root,null,Context));
        });
        await Check("UTF-16 transfer bytes are counted rather than re-encoded UTF-8",async()=>
        {
            var body=City();
            using var h=new Handler((r,_)=>Task.FromResult(r.RequestUri!.AbsolutePath=="/city"?Reply(Collections()):new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(body,Encoding.Unicode,"application/city+json")}));using var http=new HttpClient(h);var result=await new BuildingApiClient(http).LoadAsync(Root,null,Context);Need(result.PayloadBytes==Encoding.Unicode.GetByteCount(body),"Wrong transfer-byte accounting");
        });
        await Check("Unrelated contact links do not prevent collection discovery",async()=>
        {
            var metadata=Collections().Replace("\"links\":[", "\"links\":[{\"rel\":\"author\",\"href\":\"mailto:contact@example.test\"},");
            using var h=new Handler((r,_)=>Task.FromResult(Reply(r.RequestUri!.AbsolutePath=="/city"?metadata:City())));using var http=new HttpClient(h);Need((await new BuildingApiClient(http).LoadAsync(Root,null,Context)).Buildings.Count==1,"Unrelated contact link rejected");
        });
        Console.WriteLine($"Building API checks passed: {count}.");
    }
}
