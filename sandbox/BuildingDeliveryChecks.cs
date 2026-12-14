using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

internal static class BuildingDeliveryChecks
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> route) : HttpMessageHandler
    {
        public List<Uri> Calls = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Calls.Add(request.RequestUri!); var r = route(request); r.RequestMessage = request; return Task.FromResult(r); }
    }
    private static HttpResponseMessage Reply(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    private static void Need(bool value, string error) { if (!value) throw new Exception(error); }
    private static async Task Fails(Func<Task> action)
    { try { await action(); } catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or HttpRequestException) { return; } throw new Exception("Invalid source accepted"); }
    private static SpatialContext2D Context => BuildingApiChecks.Context;
    private const string Collection = "{\"stac_version\":\"1.0.0\",\"type\":\"Collection\",\"id\":\"houses\",\"links\":[{\"rel\":\"items\",\"href\":\"/items\"}]}";
    private static string Item(string id="one", string href="/house.cityjson", string? next=null, bool outside=false) => JsonSerializer.Serialize(new
    {
        type="FeatureCollection", features=new[]{new {type="Feature",stac_version="1.0.0",id,collection="houses",bbox=outside?new[]{10.0,52.0,10.1,52.1}:new[]{7.5,50.8,7.6,50.9},properties=new{updated="2026-12-11T00:00:00Z"},assets=new Dictionary<string,object>{["cityjson"]=new{href,type="application/city+json",roles=new[]{"data"}},["thumbnail"]=new{href="/preview.png",type="image/png",roles=new[]{"thumbnail"}}}}},
        links=next is null?Array.Empty<object>():new object[]{new{rel="next",href=next}}
    });
    public static async Task RunStacAsync()
    {
        int count=0;async Task Check(string name,Func<Task> run){await run();count++;Console.WriteLine("PASS "+name);}
        var root="{\"stac_version\":\"1.0.0\",\"type\":\"Catalog\",\"links\":[{\"rel\":\"data\",\"href\":\"/collections\"}]}";
        await Check("Generic root discovery, collection choice, area filter and assets",async()=>
        {
            using var h=new Handler(r=>Reply(r.RequestUri!.AbsolutePath switch{"/"=>root,"/collections"=>"{\"collections\":["+Collection+"]}",_=>Item()}));using var http=new HttpClient(h);
            var s=await new StacBuildingClient(http).TrySelectAsync("https://other.test/",null,Context);
            Need(s!.Assets.Count==1&&s.CollectionId=="houses"&&h.Calls.Last().Query.Contains("bbox="),"Discovery/selection failed");Need(s.Assets[0].Url.AbsolutePath=="/house.cityjson","Wrong asset selected");
        });
        await Check("Collection/items URL and independently filtered next pages",async()=>
        {
            using var h=new Handler(r=>Reply(r.RequestUri!.AbsolutePath=="/collections/houses"?Collection:r.RequestUri.Query.Contains("page=2")?Item("two","/two.gml").Replace("7.6,50.9","7.59,50.89"):Item(next:"?page=2")));using var http=new HttpClient(h);
            // Different coverage is required: identical competing revisions must not be mixed.
            var s=await new StacBuildingClient(http).TrySelectAsync("https://other.test/collections/houses/items",null,Context);
            Need(s!.Pages==2&&s.Assets.Count==2&&h.Calls.Last().Query.Contains("bbox="),"Paging failed");
        });
        await Check("Outside coverage never downloads or requires an asset",async()=>
        {
            using var h=new Handler(r=>Reply(r.RequestUri!.AbsolutePath=="/c"?Collection:Item(outside:true)));using var http=new HttpClient(h);
            var s=await new StacBuildingClient(http).TrySelectAsync("https://other.test/c",null,Context);Need(s!.Assets.Count==0&&h.Calls.Count==2,"Outside tile selected");
        });
        foreach(var scenario in new[]{"unsafe","unsupported","bbox","repeat","missing-page","ambiguous","post","competing","count","bytes","negative"})
        await Check("Reject STAC "+scenario,async()=>
        {
            using var h=new Handler(r=>
            {
                if(r.RequestUri!.AbsolutePath=="/c")return Reply(Collection);
                var body=scenario switch
                {
                    "count"=>Item().Replace("\"type\":\"FeatureCollection\"","\"numberReturned\":3,\"type\":\"FeatureCollection\""),
                    "negative"=>Item().Replace("\"type\":\"FeatureCollection\"","\"numberMatched\":-1,\"type\":\"FeatureCollection\""),
                    "bytes"=>Item().Replace("\"roles\":[","\"file:size\":999999999,\"roles\":["),
                    "unsafe"=>Item(href:"file:///secret.gml"),"unsupported"=>Item().Replace("cityjson","shapefile").Replace("application/city\\u002Bjson","application/zip"),
                    "bbox"=>Item().Replace("7.5,50.8,7.6,50.9","7.6,50.8,7.5,50.9"),"repeat"=>Item(next:"?page=2"),
                    "missing-page"=>Item().Replace("\"type\":\"FeatureCollection\"","\"numberMatched\":2,\"type\":\"FeatureCollection\""),
                    "ambiguous"=>Item().Replace("\"thumbnail\":", "\"cityjson-copy\":{\"href\":\"/other.cityjson\",\"type\":\"application/city+json\"},\"thumbnail\":"),
                    "post"=>Item(next:"?page=2").Replace("\"rel\":\"next\"","\"method\":\"POST\",\"rel\":\"next\""),
                    "competing" when r.RequestUri.Query.Contains("page=2")=>Item("two","/different.cityjson"),_=>Item(next:"?page=2")
                };return Reply(body);
            });using var http=new HttpClient(h);await Fails(()=>new StacBuildingClient(http).TrySelectAsync("https://other.test/c",null,Context));
        });
        await Check("Ambiguous collections require Layer and cancellation stops discovery",async()=>
        {
            using var h=new Handler(_=>Reply("{\"stac_version\":\"1.0.0\",\"collections\":["+Collection+","+Collection.Replace("houses","public")+"]}"));using var http=new HttpClient(h);await Fails(()=>new StacBuildingClient(http).TrySelectAsync("https://other.test/c",null,Context));
            using var cancel=new CancellationTokenSource();cancel.Cancel();try{await new StacBuildingClient(http).TrySelectAsync("https://other.test/c",null,Context,cancel.Token);throw new Exception("Cancellation ignored");}catch(OperationCanceledException){}
        });
        await Check("Validated downloads are reused and remaining byte budgets apply to cached files",async()=>
        {
            var directory=Path.Combine(Path.GetTempPath(),"stac-check-"+Guid.NewGuid());
            try
            {
                using var h=new Handler(r=>Reply(r.RequestUri!.AbsolutePath=="/c"?Collection:r.RequestUri.AbsolutePath=="/items"?Item():BuildingApiChecks.City()));using var http=new HttpClient(h);
                var client=new StacBuildingClient(http,directory);var first=await client.TryDownloadAsync("https://other.test/c",null,Context);var again=await client.TryDownloadAsync("https://other.test/c",null,Context);
                Need(first!.Files.Count==1&&!first.Files[0].UsedCache&&again!.Files[0].UsedCache&&h.Calls.Count(u=>u.AbsolutePath=="/house.cityjson")==1,"Cache reuse failed");
                await Fails(()=>new SourceDownloadCache(AtomDownloadKind.Buildings,http,directory).DownloadWithinBudgetAsync(first.Selection.Assets[0],12));
            }finally{if(Directory.Exists(directory))Directory.Delete(directory,true);}
        });
        await Check("A failed required asset returns no aggregate and retry reuses validated files",async()=>
        {
            var directory=Path.Combine(Path.GetTempPath(),"stac-retry-"+Guid.NewGuid());bool fail=true;int firstCalls=0;
            try
            {
                using var h=new Handler(r=>
                {
                    var url=r.RequestUri!;
                    if(url.AbsolutePath=="/c")return Reply(Collection);
                    if(url.AbsolutePath=="/items")return Reply(url.Query.Contains("page=2")?Item("two","/two.cityjson").Replace("7.6,50.9","7.59,50.89"):Item(next:"?page=2"));
                    if(url.AbsolutePath=="/house.cityjson")firstCalls++;
                    return Reply(url.AbsolutePath=="/two.cityjson"&&fail?"<html>Error</html>":BuildingApiChecks.City());
                });using var http=new HttpClient(h);var client=new StacBuildingClient(http,directory);
                await Fails(()=>client.TryDownloadAsync("https://other.test/c",null,Context));fail=false;var result=await client.TryDownloadAsync("https://other.test/c",null,Context);
                Need(firstCalls==1&&result!.Files.Count==2&&result.Files[0].UsedCache,"Retry refetched successful asset or returned partial success");
            }finally{if(Directory.Exists(directory))Directory.Delete(directory,true);}
        });
        Console.WriteLine("STAC building checks passed: "+count);
    }

    private const string BagCollection="{\"id\":\"houses\",\"storageCrs\":\"EPSG:7415\",\"links\":[{\"rel\":\"items\",\"href\":\"/items\",\"type\":\"application/geo+json\"}]}";
    private static SpatialContext2D BagContext => new("EPSG:7415",new(85000,446000,85040,446040),new(85000,446000,85040,446040),null,new(85000,446000),false,new());
    private static string Wrapped(string id="a",double x=85000,string? next=null)
    {
        var city=JsonNode.Parse(BuildingApiChecks.City(id,x,"EPSG:7415").Replace("5640000","446000"))!;
        var feature=new JsonObject{["type"]="CityJSONFeature",["id"]=id,["CityObjects"]=city["CityObjects"]!.DeepClone(),["vertices"]=city["vertices"]!.DeepClone()};
        city["CityObjects"]=new JsonObject();city["vertices"]=new JsonArray();city.AsObject().Remove("links");
        return new JsonObject{["type"]="FeatureCollection",["metadata"]=city,["features"]=new JsonArray(feature),["numberReturned"]=1,["links"]=next is null?new JsonArray():new JsonArray(new JsonObject{["rel"]="next",["href"]=next})}.ToJsonString();
    }
    public static async Task RunWrappedAsync()
    {
        int count=0;async Task Check(string name,Func<Task> run){await run();count++;Console.WriteLine("PASS "+name);}
        await Check("Wrapped CityJSON follows links, native bbox and per-page transforms",async()=>
        {
            using var h=new Handler(r=>Reply(r.RequestUri!.AbsolutePath=="/c"?BagCollection:r.RequestUri.Query.Contains("page=2")?Wrapped("b",85020):Wrapped(next:"?page=2")));using var http=new HttpClient(h);var client=new CityJsonFeatureApiClient(http);
            var result=await client.TryLoadAsync("https://another.test/c",null,BagContext);Need(result!.Pages==2&&result.Buildings.Count==2&&result.Buildings[1].Surfaces[0].OuterPoints[0]==new Coordinate3D(85020,446000,40),"Per-page geometry changed");
            Need(result.Buildings[1].Surfaces[0].Part.Id == "b", "Wrapped API placement lost part ownership");
            Need(Uri.UnescapeDataString(h.Calls.Last().Query).Contains("bbox=85000,446000,85040,446040"),"Native bbox was not used");
            Need((await client.TryLoadAsync("https://another.test/c",null,BagContext))!.CachedPages==2&&h.Calls.Count==4,"Validated pages fetched again");
        });
        await Check("Ordinary GeoJSON is not interpreted as CityJSON",async()=>
        {using var h=new Handler(r=>Reply(r.RequestUri!.AbsolutePath=="/c"?BagCollection:"{\"type\":\"FeatureCollection\",\"features\":[]}"));using var http=new HttpClient(h);Need(await new CityJsonFeatureApiClient(http).TryLoadAsync("https://another.test/c",null,BagContext) is null,"2D data treated as buildings");});
        foreach(var scenario in new[]{"crs","repeat","duplicate","total","returned","html","failed","unsafe"})
        await Check("Reject wrapped CityJSON "+scenario,async()=>
        {
            using var h=new Handler(r=>
            {
                if(r.RequestUri!.AbsolutePath=="/c")return Reply(BagCollection);
                var second=r.RequestUri.Query.Contains("page=2");
                if(scenario=="failed"&&second)return new(HttpStatusCode.BadGateway){Content=new StringContent("Failed")};
                var body=scenario switch
                {"crs"=>Wrapped().Replace("EPSG:7415","EPSG:25832"),"total"=>Wrapped().Replace("\"numberReturned\":1","\"numberMatched\":2,\"numberReturned\":1"),"returned"=>Wrapped().Replace("\"numberReturned\":1","\"numberReturned\":3"),"html"=>"<html>Error</html>","unsafe"=>Wrapped(next:"file:///data"),"duplicate" when second=>Wrapped(x:85020),_=>Wrapped(next:"?page=2")};return Reply(body);
            });using var http=new HttpClient(h);try{await Fails(()=>new CityJsonFeatureApiClient(http).TryLoadAsync("https://another.test/c",null,BagContext));}catch(JsonException){}
        });
        await Check("Wrapped valid empty coverage and pre-cancellation",async()=>
        {
            var empty=JsonNode.Parse(Wrapped())!;empty["features"]=new JsonArray();empty["numberReturned"]=0;
            using var h=new Handler(r=>Reply(r.RequestUri!.AbsolutePath=="/c"?BagCollection:empty.ToJsonString()));using var http=new HttpClient(h);Need((await new CityJsonFeatureApiClient(http).TryLoadAsync("https://another.test/c",null,BagContext))!.Buildings.Count==0,"Empty coverage failed");
            using var cancel=new CancellationTokenSource();cancel.Cancel();try{await new CityJsonFeatureApiClient(http).TryLoadAsync("https://another.test/c",null,BagContext,token:cancel.Token);throw new Exception("Cancellation ignored");}catch(OperationCanceledException){}
        });
        await Check("Wrapped coordinates transform to the project CRS without changing Z",async()=>
        {
            var b=Lod2AtomFeedReader.TransformBounds(new("EPSG:7415",BagContext.RequestBoundingBox),"EPSG:3857");var context=new SpatialContext2D("EPSG:3857",b,b,null,new(b.MinX,b.MinY),false,new());
            using var h=new Handler(r=>Reply(r.RequestUri!.AbsolutePath=="/c"?BagCollection:Wrapped()));using var http=new HttpClient(h);
            var result=await new CityJsonFeatureApiClient(http).TryLoadAsync("https://another.test/c",null,context);var point=result!.Buildings[0].Surfaces[0].OuterPoints[0];
            Need(SpatialReferenceTransform.TryTransformXY("EPSG:7415","EPSG:3857",85000,446000,out var x,out var y)&&Math.Abs(point.X-x)<0.0001&&Math.Abs(point.Y-y)<0.0001&&point.Z==40,"Project placement or source height changed");
        });
        await Check("3DBAG profile counts CityObjects and follows empty intermediate pages",async()=>
        {
            var profile=BagCollection.Replace("\"id\":", "\"version\":{\"api\":\"0.1\",\"collection\":\"snapshot\"},\"id\":");
            string Paired(string id,string? next)
            {
                var page=JsonNode.Parse(Wrapped(id,next:next))!;var objects=page["features"]![0]!["CityObjects"]!;objects[id+"-part"]=objects[id]!.DeepClone();page["numberMatched"]=4;return page.ToJsonString();
            }
            var empty="{\"type\":\"FeatureCollection\",\"metadata\":{},\"features\":[],\"numberReturned\":0,\"numberMatched\":4,\"links\":[{\"rel\":\"next\",\"href\":\"?page=3\"}]}";
            using var h=new Handler(r=>Reply(r.RequestUri!.AbsolutePath=="/c"?profile:r.RequestUri.Query.Contains("page=2")?empty:r.RequestUri.Query.Contains("page=3")?Paired("b",null):Paired("a","?page=2")));using var http=new HttpClient(h);
            var result=await new CityJsonFeatureApiClient(http).TryLoadAsync("https://clone.test/c",null,BagContext);
            Need(result!.Pages==3&&result.Buildings.Count==4&&result.Status.Contains("CityObjects"),"Object totals or empty pages lost records");
        });
        Console.WriteLine("CityJSON feature API checks passed: "+count);
    }

    public static async Task ProbeAsync(string[] args)
    {
        if(args.Length<5)throw new ArgumentException("building-delivery <stac|wrapped> <url> <EPSG> <bbox> [collection]");
        var a=args[4].Split(',').Select(v=>double.Parse(v,System.Globalization.CultureInfo.InvariantCulture)).ToArray();if(a.Length!=4)throw new ArgumentException("Four bbox values required");
        var b=new BoundingBox2D(a[0],a[1],a[2],a[3]);var ctx=new SpatialContext2D(args[3],b,b,null,new(b.MinX,b.MinY),false,new());var layer=args.Length>5?args[5]:null;
        if(args[1]=="stac")
        {
            var client=new StacBuildingClient();var result=await client.TryDownloadAsync(args[2],layer,ctx,Console.WriteLine)??throw new Exception("Not STAC");int buildings=0,surfaces=0;
            foreach(var file in result.Files)
            {
                using var header = File.OpenRead(file.FilePath);
                var srs = Lod2GmlReader.ReadSourceMetadata(header).SrsName;
                var filter = Lod2AtomFeedReader.TransformBounds(new(ctx.ResolvedSrs, ctx.RequestBoundingBox), srs);
                using var input = File.OpenRead(file.FilePath);
                var parsed = Lod2GmlReader.ReadBuildings(input, result.Selection.CollectionId, filter);
                buildings += parsed.Count;
                surfaces += parsed.Sum(v => v.Surfaces.Count);
            }
            var warm=await client.TryDownloadAsync(args[2],layer,ctx);Console.WriteLine(JsonSerializer.Serialize(new{result.Selection.CollectionId,result.Selection.Pages,files=result.Files.Count,cached=warm!.Files.Count(f=>f.UsedCache),buildings,surfaces}));
        }
        else
        {
            var client=new CityJsonFeatureApiClient();var result=await client.TryLoadAsync(args[2],layer,ctx,Console.WriteLine)??throw new Exception("Not a wrapped CityJSON API");var warm=await client.TryLoadAsync(args[2],layer,ctx);Console.WriteLine(JsonSerializer.Serialize(new{result.Status,result.Pages,buildings=result.Buildings.Count,surfaces=result.Buildings.Sum(v=>v.Surfaces.Count),cached=warm!.CachedPages}));
        }
    }
}
