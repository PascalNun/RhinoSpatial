using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static RhinoSpatial.Core.BuildingServiceSupport;

namespace RhinoSpatial.Core;

/// <summary>Native-CRS APIs that wrap CityJSON headers and CityJSONFeature records, including 3DBAG.</summary>
public sealed class CityJsonFeatureApiClient
{
    private readonly HttpClient _http;
    private readonly ServiceMetadataCache<Decoded> _cache;
    private static readonly ServiceMetadataCache<Decoded> SharedCache = new();
    private sealed record Collection(string Id, Uri Items, string Srs, bool ObjectTotals);
    private sealed record Decoded(Page Page, List<Lod2Building> Buildings, string Srs, string Original, string[] Ids, string[] ObjectIds, Uri? Next, long? Matched);
    public CityJsonFeatureApiClient(HttpClient? http = null) { _http = http ?? Http; _cache = http is null ? SharedCache : new(); }

    public Task<BuildingApiResult?> TryLoadAsync(string source, string? collectionId, SpatialContext2D context, Action<string>? progress = null, CancellationToken token = default) =>
        ServiceRequests.RunAsync<BuildingApiResult?>(Policy, token, ct => LoadAsync(source, collectionId, context, progress, ct));

    private async Task<BuildingApiResult?> LoadAsync(string source, string? collectionId, SpatialContext2D context, Action<string>? progress, CancellationToken token)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var initial) || initial.Scheme is not ("http" or "https")) return null;
        if (initial.AbsolutePath.TrimEnd('/').EndsWith("/items", StringComparison.OrdinalIgnoreCase))
            initial = new UriBuilder(initial) { Path = initial.AbsolutePath.TrimEnd('/')[..^6], Query = "" }.Uri;
        var queue = new Queue<Uri>(); queue.Enqueue(initial); var seen = new HashSet<string>(); var collections = new Dictionary<string, Collection>(); long discoveryBytes = 0;
        while (queue.TryDequeue(out var address))
        {
            token.ThrowIfCancellationRequested(); if (!seen.Add(address.AbsoluteUri)) continue;
            if (seen.Count > 16) throw new ServiceLimitException("CityJSON API discovery exceeded 16 documents. Use a collection URL.");
            Page page;
            try { page = await ReadAsync(_http, address, 4 * 1024 * 1024, token).ConfigureAwait(false); }
            catch (HttpRequestException) when (seen.Count == 1) { return null; }
            if ((discoveryBytes += page.Bytes) > 32L * 1024 * 1024) throw new ServiceLimitException("CityJSON API metadata exceeded 32 MiB.");
            if (!page.Text.TrimStart().StartsWith('{')) return null;
            using var doc = JsonDocument.Parse(page.Text); var root = doc.RootElement;
            if (root.TryGetProperty("stac_version", out _)) return null;
            if (root.TryGetProperty("collections", out var entries) && entries.ValueKind == JsonValueKind.Array)
                foreach (var c in entries.EnumerateArray()) Add(c);
            else if (Text(root, "id").Length > 0) Add(root);
            else foreach (var link in Links(root, "data")) queue.Enqueue(Url(page.Url, Text(link, "href")));
            foreach (var link in Links(root, "next")) queue.Enqueue(Url(page.Url, Text(link, "href")));
            if (collections.Count > 128) throw new ServiceLimitException("CityJSON API has too many collections. Use a collection URL.");
            void Add(JsonElement c)
            {
                var srs = Text(c, "storageCrs");
                if (srs.Length == 0 && c.TryGetProperty("extent", out var extent) && extent.TryGetProperty("spatial", out var spatial)) srs = Text(spatial, "crs");
                var normalized = SpatialReferenceTransform.NormalizeSrs(srs);
                // Compound/3D storage metadata is a discovery hint, never proof that
                // a GeoJSON collection contains building surfaces. Payload shape is checked below.
                if (normalized is "EPSG:7415" or "EPSG:7423" or "EPSG:4979" or "EPSG:5554" or "EPSG:5555" or "EPSG:5556")
                {
                    var items = Links(c, "items").FirstOrDefault(); var id = Text(c, "id");
                    if (items.ValueKind != JsonValueKind.Undefined && id.Length > 0)
                    {
                        var objectTotals = normalized == "EPSG:7415" && c.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.Object && Text(version, "api") == "0.1" && Text(version, "collection").Length > 0;
                        var candidate = new Collection(id, Url(page.Url, Text(items, "href")), normalized, objectTotals);
                        if (collections.TryGetValue(id, out var old) && old != candidate) throw new InvalidDataException("CityJSON API advertises conflicting collection metadata.");
                        collections[id] = candidate; return;
                    }
                }
                foreach (var link in Links(c, "self")) if (!seen.Contains(Url(page.Url, Text(link, "href")).AbsoluteUri)) queue.Enqueue(Url(page.Url, Text(link, "href")));
            }
        }
        if (collections.Count == 0) return null;
        var chosen = string.IsNullOrWhiteSpace(collectionId) && collections.Count == 1 ? collections.Values.Single() : collections.GetValueOrDefault(collectionId ?? "");
        if (chosen is null) throw new InvalidDataException("Select a CityJSON API collection in Layer: " + string.Join(", ", collections.Keys));
        var native = Lod2AtomFeedReader.TransformBounds(new AtomSpatialExtent(context.ResolvedSrs, context.RequestBoundingBox), chosen.Srs);
        var bbox = Bbox(native);
        Uri? url = Query(chosen.Items, ("bbox", bbox), ("limit", "100"), ("offset", null), ("crs", null), ("bbox-crs", null));
        var visited = new HashSet<string>(); var payloads = new HashSet<string>(); var features = new HashSet<string>();
        var objectIds = new HashSet<string>();
        var buildings = new Dictionary<string, Lod2Building>(); var geometryHashes = new Dictionary<string, string>();
        int pages = 0, cached = 0; long bytes = 0, points = 0; long? matched = null;
        while (url is not null)
        {
            token.ThrowIfCancellationRequested();
            if (++pages > 64 || !visited.Add(url.AbsoluteUri)) throw new ServiceLimitException("CityJSON API repeated or exceeded 64 pages. Select a smaller area.");
            progress?.Invoke($"Buildings: CityJSON feature page {pages}"); var downloaded = false;
            Decoded page;
            try
            {
                page = await _cache.GetAsync(url.AbsoluteUri + "|" + chosen.Srs + "|" + chosen.Id, token, async ct =>
                {
                    downloaded = true; var body = await ReadAsync(_http, url, 16 * 1024 * 1024, ct).ConfigureAwait(false);
                    var value = Decode(body, chosen.Id, chosen.Srs, chosen.ObjectTotals, ct);
                    var coordinates = value.Buildings.Sum(b => b.Surfaces.Sum(s => (long)s.OuterPoints.Count + s.InnerRings.Sum(r => r.Count)));
                    return (value, checked((int)Math.Min(int.MaxValue, body.Text.Length * 2L + coordinates * 32L)));
                }).ConfigureAwait(false);
            }
            catch (NotWrappedException) when (pages == 1) { return null; }
            catch (NotWrappedException) { throw new InvalidDataException("CityJSON API changed response format during paging."); }
            if (!downloaded) cached++;
            if ((bytes += page.Page.Bytes) > 64L * 1024 * 1024) throw new ServiceLimitException("CityJSON API exceeded 64 MiB of data.");
            if (!payloads.Add(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(page.Page.Text))))) throw new InvalidDataException("CityJSON API repeated a payload.");
            if (page.Matched.HasValue)
            { if (matched.HasValue && matched != page.Matched) throw new InvalidDataException("CityJSON API total changed during paging."); matched = page.Matched; }
            foreach (var id in page.Ids) features.Add(id);
            foreach (var id in page.ObjectIds) objectIds.Add(id);
            if (!SpatialReferenceTransform.TryCreateXYTransform(page.Srs, context.ResolvedSrs, out var transform)) throw new InvalidDataException("Unsupported building API coordinate transformation.");
            foreach (var building in page.Buildings)
            {
                token.ThrowIfCancellationRequested();
                Coordinate3D Point(Coordinate3D p)
                {
                    if (++points > 4000000) throw new ServiceLimitException("CityJSON API exceeded four million coordinates.");
                    if (!double.IsFinite(p.Z) || !transform(p.X, p.Y, out var x, out var y)) throw new InvalidDataException("Invalid building API coordinates.");
                    return new(x, y, p.Z);
                }
                var placed = building with { Surfaces = building.Surfaces.Select(s => new SurfacePolygon3D(s.OuterPoints.Select(Point).ToList(), s.InnerRings.Select(r => r.Select(Point).ToList()).ToList())).ToList(), Attributes = new(building.Attributes) { ["source_crs"] = page.Original, ["height_reference"] = "Source heights retained; no vertical-datum conversion" } };
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(placed.Surfaces))));
                if (geometryHashes.TryGetValue(placed.Id, out var old)) { if (old != hash) throw new InvalidDataException("Conflicting duplicate building id: " + placed.Id); continue; }
                if (buildings.Count >= 100000) throw new ServiceLimitException("CityJSON API exceeded 100,000 building/part sets.");
                geometryHashes.Add(placed.Id, hash); buildings.Add(placed.Id, placed);
            }
            url = page.Next is null ? null : Query(page.Next, ("bbox", bbox));
        }
        if (matched.HasValue && (chosen.ObjectTotals ? objectIds.Count : features.Count) < matched) throw new InvalidDataException("CityJSON API omitted required buildings before its advertised total.");
        token.ThrowIfCancellationRequested();
        return new(buildings.Values.ToList(), pages, cached, chosen.Id, $"Loaded {buildings.Count} building/part set(s) from {pages} wrapped CityJSON page(s); reused {cached}. Source heights retained; no vertical-datum conversion." + (chosen.ObjectTotals ? " Provider totals count CityObjects." : "")) { PayloadBytes = bytes };
    }

    private sealed class NotWrappedException : Exception { }
    private static Decoded Decode(Page page, string layer, string expectedSrs, bool objectTotals, CancellationToken token)
    {
        using var doc = JsonDocument.Parse(page.Text); var root = doc.RootElement;
        var records = new List<JsonElement>();
        if (root.TryGetProperty("features", out var list) && list.ValueKind == JsonValueKind.Array) records.AddRange(list.EnumerateArray());
        else if (root.TryGetProperty("feature", out var feature) && feature.ValueKind == JsonValueKind.Object) records.Add(feature);
        if (!root.TryGetProperty("metadata", out var header) || header.ValueKind != JsonValueKind.Object) throw new NotWrappedException();
        // 3DBAG 0.1 paginates CityObject rows, including child rows. A page
        // containing only child rows has no top-level records and an empty header.
        var emptyObjectPage = objectTotals && records.Count == 0 && !header.EnumerateObject().Any() && root.TryGetProperty("numberReturned", out var nr) && nr.ValueKind == JsonValueKind.Number && nr.GetInt64() == 0;
        if (!emptyObjectPage && Text(header, "type") != "CityJSON") throw new NotWrappedException();
        var original = emptyObjectPage ? expectedSrs : header.TryGetProperty("metadata", out var metadata) ? Text(metadata, "referenceSystem") : "";
        var srs = SpatialReferenceTransform.NormalizeSrs(original);
        if (srs.Length == 0 || srs != expectedSrs || !SpatialReferenceTransform.IsSupportedSrs(srs)) throw new InvalidDataException("CityJSON header and advertised native CRS disagree or are unsupported.");
        if (!root.TryGetProperty("features", out _) && !root.TryGetProperty("feature", out _)) throw new InvalidDataException("CityJSON API wrapper has no feature records.");
        var objectIds = new HashSet<string>();
        var ids = new HashSet<string>(); var sequence = new StringBuilder(header.GetRawText());
        foreach (var record in records)
        {
            token.ThrowIfCancellationRequested();
            if (Text(record, "type") != "CityJSONFeature" || !ids.Add(Text(record, "id")) || Text(record, "id").Length == 0) throw new InvalidDataException("Invalid or duplicate CityJSONFeature record.");
            if (record.TryGetProperty("CityObjects", out var cityObjects) && cityObjects.ValueKind == JsonValueKind.Object)
                foreach (var obj in cityObjects.EnumerateObject()) if (!objectIds.Add(obj.Name)) throw new InvalidDataException("Duplicate CityObject across feature records.");
            sequence.Append('\n').Append(record.GetRawText());
        }
        if (root.TryGetProperty("numberReturned", out var returned) && returned.ValueKind == JsonValueKind.Number && returned.GetInt64() != records.Count) throw new InvalidDataException("CityJSON API numberReturned disagrees with its records.");
        long? total = null;
        if (root.TryGetProperty("numberMatched", out var matched) && matched.ValueKind == JsonValueKind.Number) { total = matched.GetInt64(); if (total < 0) throw new InvalidDataException("Invalid CityJSON API total."); }
        var next = Links(root, "next").Select(link =>
        {
            if (Text(link, "method") is { Length: > 0 } method && method != "GET") throw new InvalidDataException("CityJSON API requires unsupported POST paging.");
            return Url(page.Url, Text(link, "href"));
        }).Distinct().ToList();
        if (next.Count > 1 || (next.Count > 0 && records.Count == 0 && !objectTotals)) throw new InvalidDataException("Conflicting or non-advancing CityJSON API next page.");
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sequence.ToString()));
        var buildings = emptyObjectPage ? new List<Lod2Building>() : CityJsonReader.ReadBuildings(stream, layer, cancellationToken: token);
        return new(page, buildings, srs, original, ids.ToArray(), objectIds.ToArray(), next.FirstOrDefault(), total);
    }
}
