using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static RhinoSpatial.Core.BuildingServiceSupport;

namespace RhinoSpatial.Core;

public sealed record StacBuildingSelection(string CollectionId, IReadOnlyList<Lod2AtomLink> Assets, int Pages, int Items);
public sealed record StacBuildingDownloads(StacBuildingSelection Selection, IReadOnlyList<Lod2AtomCachedTile> Files);

/// <summary>Spatial asset selection for STAC APIs, followed by shared validated building downloads.</summary>
public sealed class StacBuildingClient
{
    private readonly HttpClient _http;
    private readonly SourceDownloadCache _downloads;
    public StacBuildingClient(HttpClient? http = null, string? cacheDirectory = null)
    { _http = http ?? Http; _downloads = new SourceDownloadCache(AtomDownloadKind.Buildings, _http, cacheDirectory); }

    public Task<StacBuildingSelection?> TrySelectAsync(string source, string? collectionId, SpatialContext2D context, CancellationToken token = default) =>
        ServiceRequests.RunAsync<StacBuildingSelection?>(Policy, token, ct => SelectAsync(source, collectionId, context, ct));

    private async Task<StacBuildingSelection?> SelectAsync(string source, string? collectionId, SpatialContext2D context, CancellationToken token)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var initial) || initial.Scheme is not ("http" or "https")) return null;
        if (initial.AbsolutePath.TrimEnd('/').EndsWith("/items", StringComparison.OrdinalIgnoreCase))
            initial = new UriBuilder(initial) { Path = initial.AbsolutePath.TrimEnd('/')[..^6], Query = "" }.Uri;
        Page first;
        try { first = await ReadAsync(_http, initial, 4 * 1024 * 1024, token).ConfigureAwait(false); }
        catch (HttpRequestException) { return null; }
        if (!first.Text.TrimStart().StartsWith('{')) return null;
        using var document = JsonDocument.Parse(first.Text);
        var root = document.RootElement;
        var isStac = root.TryGetProperty("stac_version", out _) ||
            (root.TryGetProperty("conformsTo", out var conforms) && conforms.ValueKind == JsonValueKind.Array && conforms.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && v.GetString()!.Contains("stacspec.org/")));
        if (!isStac) return null;
        var collections = new Dictionary<string, Uri>(StringComparer.Ordinal);
        var metadataSeen = new HashSet<string>(); long metadataBytes = first.Bytes;
        var queue = new Queue<Page>(); queue.Enqueue(first);
        while (queue.TryDequeue(out var page))
        {
            token.ThrowIfCancellationRequested();
            if (!metadataSeen.Add(page.Url.AbsoluteUri)) continue;
            if (metadataSeen.Count > 16 || metadataBytes > 32L * 1024 * 1024) throw new ServiceLimitException("STAC discovery exceeded its metadata budget. Use a collection URL.");
            using var doc = JsonDocument.Parse(page.Text); var node = doc.RootElement;
            if (Text(node, "type") == "Collection") Add(node, page.Url);
            else if (node.TryGetProperty("collections", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var collection in list.EnumerateArray()) Add(collection, page.Url);
            else
            {
                var data = Links(node, "data").FirstOrDefault();
                if (data.ValueKind != JsonValueKind.Undefined) await Enqueue(Url(page.Url, Text(data, "href"))).ConfigureAwait(false);
                else
                    foreach (var child in Links(node, "child")) await Enqueue(Url(page.Url, Text(child, "href"))).ConfigureAwait(false);
            }
            foreach (var next in Links(node, "next")) await Enqueue(GetLink(page.Url, next)).ConfigureAwait(false);
        }
        if (collections.Count == 0) throw new InvalidDataException("This STAC catalogue has no advertised collection items endpoint. Use a spatially searchable collection URL.");
        var id = string.IsNullOrWhiteSpace(collectionId) && collections.Count == 1 ? collections.Keys.Single() : collectionId;
        if (id is null || !collections.TryGetValue(id, out var items))
            throw new InvalidDataException("Select a STAC collection in Layer: " + string.Join(", ", collections.Keys));
        var bounds = WgsBounds(context); var bbox = Bbox(bounds);
        Uri? url = Query(items, ("bbox", bbox), ("limit", "100"), ("offset", null), ("bbox-crs", null), ("crs", null));
        var visited = new HashSet<string>(); var payloads = new HashSet<string>();
        var identities = new Dictionary<string, string>(); var coverage = new Dictionary<string, string>();
        var selected = new Dictionary<string, Lod2AtomLink>(); long bytes = 0, declaredBytes = 0; int pages = 0, count = 0; long? matched = null;
        while (url is not null)
        {
            token.ThrowIfCancellationRequested();
            if (++pages > 64 || !visited.Add(url.AbsoluteUri)) throw new ServiceLimitException("STAC repeated or exceeded 64 item pages. Select a smaller area.");
            var page = await ReadAsync(_http, url, 4 * 1024 * 1024, token).ConfigureAwait(false); bytes += page.Bytes;
            if (bytes > 32L * 1024 * 1024 || !payloads.Add(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(page.Text)))))
                throw new ServiceLimitException("STAC repeated item data or exceeded 32 MiB of metadata.");
            using var doc = JsonDocument.Parse(page.Text); var node = doc.RootElement;
            if (Text(node, "type") != "FeatureCollection" || !node.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("STAC did not return an item FeatureCollection.");
            if (node.TryGetProperty("numberMatched", out var total) && total.TryGetInt64(out var n))
            { if (n < 0 || (matched.HasValue && matched != n)) throw new InvalidDataException("STAC item totals are invalid or changed during loading."); matched = n; }
            if (node.TryGetProperty("numberReturned", out var returned) && returned.ValueKind == JsonValueKind.Number && returned.GetInt64() != features.GetArrayLength())
                throw new InvalidDataException("STAC numberReturned disagrees with its item records.");
            foreach (var item in features.EnumerateArray())
            {
                token.ThrowIfCancellationRequested(); if (++count > 4096) throw new ServiceLimitException("STAC exceeded 4,096 items. Select a smaller area.");
                if (Text(item, "type") != "Feature" || !item.TryGetProperty("stac_version", out _) || Text(item, "id").Length == 0)
                    throw new InvalidDataException("STAC returned an invalid item.");
                if (Text(item, "collection") is { Length: > 0 } c && c != id) throw new InvalidDataException("STAC returned an item from a different collection.");
                var extent = Bounds(item);
                if (!Lod2AtomFeedReader.Intersects(extent, bounds)) continue;
                if (!item.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Object) throw new InvalidDataException("STAC item has no assets.");
                var candidates = assets.EnumerateObject().Select(a => (Asset: a, Rank: Rank(a))).Where(a => a.Rank > 0).OrderByDescending(a => a.Rank).ToList();
                if (candidates.Count == 0) throw new InvalidDataException("STAC item '" + Text(item, "id") + "' has no supported CityGML/CityJSON asset.");
                if (candidates.Count > 1 && candidates[0].Rank == candidates[1].Rank) throw new InvalidDataException("STAC item has ambiguous building assets. Use a collection with one representation per format.");
                var asset = candidates[0].Asset.Value; var assetUrl = Url(page.Url, Text(asset, "href"));
                var properties = item.TryGetProperty("properties", out var prop) ? prop : default;
                var revision = properties.ValueKind == JsonValueKind.Object ? Text(properties, "updated") + "|" + Text(properties, "datetime") : "";
                revision += "|" + Text(asset, "file:checksum"); if (revision.Trim('|').Length == 0) revision = "";
                var signature = assetUrl.AbsoluteUri + "|" + revision + "|" + Bbox(extent); var itemId = Text(item, "id");
                if (identities.TryGetValue(itemId, out var previous))
                { if (previous != signature) throw new InvalidDataException("STAC changed an item during paging."); continue; }
                identities.Add(itemId, signature);
                if (coverage.TryGetValue(Bbox(extent), out var old) && old != signature)
                    throw new InvalidDataException("STAC returns competing items for identical coverage. Select a collection restricted to one revision.");
                coverage[Bbox(extent)] = signature;
                if (selected.TryGetValue(assetUrl.AbsoluteUri, out var existing))
                { if (existing.Revision != revision) throw new InvalidDataException("STAC returned conflicting revisions for the same asset."); continue; }
                if (selected.Count >= 32) throw new ServiceLimitException("STAC selected more than 32 files. Select a smaller area.");
                if (asset.TryGetProperty("file:size", out var size) && size.TryGetInt64(out var length))
                { if (length < 0 || (declaredBytes += length) > 512L * 1024 * 1024) throw new ServiceLimitException("STAC selected more than 512 MiB of declared data."); }
                selected.Add(assetUrl.AbsoluteUri, new(assetUrl, itemId, revision, new AtomSpatialExtent("EPSG:4326", extent)));
            }
            var nextLinks = Links(node, "next").Select(link => GetLink(page.Url, link)).Distinct().ToList();
            if (nextLinks.Count > 1) throw new InvalidDataException("STAC returned conflicting next pages.");
            url = nextLinks.Count == 0 ? null : Query(nextLinks[0], ("bbox", bbox));
        }
        if (matched.HasValue && count < matched) throw new InvalidDataException("STAC omitted a required item page before its advertised total.");
        return new(id, selected.Values.ToList(), pages, count);

        void Add(JsonElement collection, Uri sourceUrl)
        {
            var name = Text(collection, "id"); var endpoint = Links(collection, "items").FirstOrDefault();
            if (name.Length == 0 || endpoint.ValueKind == JsonValueKind.Undefined) return;
            var href = GetLink(sourceUrl, endpoint);
            if (collections.TryGetValue(name, out var previous) && previous != href) throw new InvalidDataException("STAC advertises conflicting collection identifiers.");
            collections[name] = href;
            if (collections.Count > 128) throw new ServiceLimitException("STAC has too many collections. Use a collection URL.");
        }
        async Task Enqueue(Uri address)
        {
            if (metadataSeen.Contains(address.AbsoluteUri) || queue.Any(p => p.Url == address)) return;
            if (metadataSeen.Count + queue.Count >= 16) throw new ServiceLimitException("STAC discovery exceeded 16 documents. Use a collection URL.");
            var loaded = await ReadAsync(_http, address, 4 * 1024 * 1024, token).ConfigureAwait(false); metadataBytes += loaded.Bytes; if (metadataBytes > 32L * 1024 * 1024) throw new ServiceLimitException("STAC discovery exceeded 32 MiB of metadata."); queue.Enqueue(loaded);
        }
    }

    public async Task<StacBuildingDownloads?> TryDownloadAsync(string source, string? collectionId, SpatialContext2D context, Action<string>? progress = null, CancellationToken token = default)
    {
        var selection = await TrySelectAsync(source, collectionId, context, token).ConfigureAwait(false);
        if (selection is null) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            var files = new List<Lod2AtomCachedTile>(); long bytes = 0;
            foreach (var asset in selection.Assets)
            {
                deadline.Token.ThrowIfCancellationRequested(); progress?.Invoke($"STAC: file {files.Count + 1}/{selection.Assets.Count}");
                var file = await _downloads.DownloadWithinBudgetAsync(asset, 512L * 1024 * 1024 - bytes, progress, deadline.Token).ConfigureAwait(false);
                bytes += new FileInfo(file.FilePath).Length;
                if (bytes > 512L * 1024 * 1024) throw new ServiceLimitException("STAC downloads exceeded 512 MiB. No partial source result was returned.");
                files.Add(file);
            }
            deadline.Token.ThrowIfCancellationRequested(); return new(selection, files);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException("STAC downloads exceeded five minutes. Completed files remain cached."); }
    }

    private static Uri GetLink(Uri source, JsonElement link)
    {
        if (Text(link, "method") is { Length: > 0 } method && !method.Equals("GET", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("This STAC endpoint requires POST paging; GET collection items are required.");
        return Url(source, Text(link, "href"));
    }
    private static BoundingBox2D Bounds(JsonElement item)
    {
        if (!item.TryGetProperty("bbox", out var box) || box.ValueKind != JsonValueKind.Array) throw new InvalidDataException("STAC item has no usable WGS84 bbox.");
        var a = box.EnumerateArray().Select(v => v.GetDouble()).ToArray();
        if (a.Length is not (4 or 6)) throw new InvalidDataException("STAC bbox requires four or six coordinates.");
        var b = new BoundingBox2D(a[0], a[1], a[a.Length / 2], a[a.Length / 2 + 1]); ValidateBounds(b); return b;
    }
    private static int Rank(JsonProperty asset)
    {
        var a = asset.Value;
        if (a.ValueKind != JsonValueKind.Object || Text(a, "href").Length == 0) return 0;
        if (a.TryGetProperty("roles", out var roles) && roles.ValueKind == JsonValueKind.Array && roles.EnumerateArray().Any(r => r.GetString() is "thumbnail" or "overview" or "metadata") && !roles.EnumerateArray().Any(r => r.GetString() == "data")) return 0;
        var hint = (asset.Name + " " + Text(a, "title") + " " + Text(a, "type")).ToLowerInvariant();
        var path = new Uri(new Uri("https://asset.invalid/"), Text(a, "href")).AbsolutePath.ToLowerInvariant();
        if (hint.Contains("cityjson") || hint.Contains("city+json") || path.EndsWith(".cityjson") || path.EndsWith(".jsonl")) return 3;
        if (hint.Contains("citygml") || hint.Contains("gml+xml") || path.EndsWith(".gml") || path.EndsWith(".citygml")) return 2;
        return 0;
    }
}
