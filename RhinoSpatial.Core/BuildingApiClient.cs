using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace RhinoSpatial.Core;

public sealed record BuildingApiCollection(string Id, string Title, string ItemsUrl, string Format);
public sealed record BuildingApiResult(List<Lod2Building> Buildings, int Pages, int CachedPages, string CollectionId, string Status)
{ public long PayloadBytes { get; init; } }

/// <summary>Area-filtered building representations advertised by OGC API collections.</summary>
public sealed class BuildingApiClient
{
    private static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient _http;
    private readonly PageCache _cache;
    private static readonly PageCache SharedCache = new();
    private const int PageBytes = 16 * 1024 * 1024;
    private const int TotalBytes = 64 * 1024 * 1024;
    private const int MaximumPages = 64;
    private static readonly ServiceRequestPolicy Policy = new() { RequestTimeout = TimeSpan.FromSeconds(30) };
    private sealed record Page(string Text, Uri Url, string MediaType, string[] HeaderLinks, string Crs, long Bytes);
    private sealed class PageCache
    {
        private readonly Dictionary<string, (Page Page, DateTime Until)> _entries = new(StringComparer.Ordinal);
        private long _weight;
        internal Page? Get(string key)
        {
            lock (_entries)
                return _entries.TryGetValue(key, out var value) && value.Until > DateTime.UtcNow ? value.Page : null;
        }
        internal void Store(string key, Page page)
        {
            lock (_entries)
            {
                if (_entries.Remove(key, out var previous)) _weight -= previous.Page.Text.Length * 2L;
                var size = page.Text.Length * 2L;
                if (size > TotalBytes) return;
                while (_entries.Count > 0 && (_entries.Count >= 64 || _weight + size > TotalBytes))
                {
                    var first = _entries.MinBy(v => v.Value.Until);
                    _entries.Remove(first.Key); _weight -= first.Value.Page.Text.Length * 2L;
                }
                _entries[key] = (page, DateTime.UtcNow.AddMinutes(5)); _weight += size;
            }
        }
    }

    public BuildingApiClient(HttpClient? http = null) { _http = http ?? SharedHttp; _cache = http is null ? SharedCache : new(); }

    public Task<IReadOnlyList<BuildingApiCollection>?> TryDiscoverAsync(string sourceUrl, CancellationToken token = default) =>
        ServiceRequests.RunAsync<IReadOnlyList<BuildingApiCollection>?>(Policy, token, ct => TryDiscoverCoreAsync(sourceUrl, ct));

    private async Task<IReadOnlyList<BuildingApiCollection>?> TryDiscoverCoreAsync(string sourceUrl, CancellationToken token)
    {
        if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var source) || source.Scheme is not ("http" or "https")) return null;
        if (Regex.IsMatch(sourceUrl, @"[?&]service=(?:wfs|wms|wcs)(?:&|$)", RegexOptions.IgnoreCase)) return null;
        if (source.AbsolutePath.TrimEnd('/').EndsWith("/items", StringComparison.OrdinalIgnoreCase))
        {
            var parent = new UriBuilder(source) { Path = source.AbsolutePath.TrimEnd('/')[..^6], Query = "" };
            source = parent.Uri;
        }
        var queue = new Queue<Uri>(); queue.Enqueue(source);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new Dictionary<string, BuildingApiCollection>(StringComparer.Ordinal);
        var recognized = false;
        long bytes = 0;
        while (queue.TryDequeue(out var url))
        {
            token.ThrowIfCancellationRequested();
            if (!seen.Add(url.AbsoluteUri)) continue;
            if (seen.Count > 16) throw new ServiceLimitException("Building API discovery exceeded 16 metadata documents. Use a collection URL.");
            Page page;
            try { page = await ReadAsync(SetQuery(url, new() { ["f"] = "json" }), 4 * 1024 * 1024, "application/json", token).ConfigureAwait(false); }
            catch (HttpRequestException) when (!recognized) { return null; }
            bytes += page.Bytes;
            if (bytes > TotalBytes) throw new ServiceLimitException("Building API metadata exceeded its byte limit.");
            if (!page.Text.TrimStart().StartsWith('{')) { if (recognized) throw new InvalidDataException("Building API metadata did not return JSON."); return null; }
            using var doc = JsonDocument.Parse(page.Text);
            var root = doc.RootElement;
            if (root.TryGetProperty("collections", out var entries) && entries.ValueKind == JsonValueKind.Array)
            {
                recognized = true;
                foreach (var c in entries.EnumerateArray()) Add(c);
                foreach (var link in Links(root, page.Url).Where(l => l.Rel == "next")) queue.Enqueue(link.Url);
            }
            else if (root.TryGetProperty("id", out _)) { recognized = true; Add(root); }
            else
                foreach (var link in Links(root, page.Url).Where(l => l.Rel == "data" || l.Rel.EndsWith("/data", StringComparison.Ordinal)))
                { recognized = true; queue.Enqueue(link.Url); }
            if (result.Count > 128) throw new ServiceLimitException("Building API has too many collections. Use a collection URL.");

            void Add(JsonElement collection)
            {
                if (!collection.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String) return;
                var links = Links(collection, page.Url).ToList();
                var format = links.Where(l => l.Rel == "items").Select(l => (Link: l, Rank: Rank(l.Type, l.Url)))
                    .Where(v => v.Rank > 0).OrderByDescending(v => v.Rank).FirstOrDefault();
                if (format.Rank > 0)
                    result[id.GetString()!] = new(id.GetString()!, collection.TryGetProperty("title", out var title) ? title.GetString() ?? id.GetString()! : id.GetString()!, format.Link.Url.AbsoluteUri, Format(format.Link.Type, format.Link.Url));
                else
                    foreach (var self in links.Where(l => l.Rel == "self" && !seen.Contains(l.Url.AbsoluteUri))) queue.Enqueue(self.Url);
            }
        }
        return recognized ? result.Values.ToList() : null;
    }

    public Task<BuildingApiResult> LoadAsync(string source, string? collectionId, SpatialContext2D context,
        Action<string>? progress = null, CancellationToken cancellationToken = default, IReadOnlyList<BuildingApiCollection>? discoveredCollections = null) =>
        ServiceRequests.RunAsync<BuildingApiResult>(Policy, cancellationToken, async token =>
        {
            var collections = discoveredCollections ?? await TryDiscoverAsync(source, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("This API does not advertise CityJSON or CityGML building collections.");
            if (collections.Count == 0) throw new InvalidDataException("This API does not advertise CityJSON or CityGML building collections.");
            var collection = collections.FirstOrDefault(c => c.Id == collectionId) ??
                (string.IsNullOrWhiteSpace(collectionId) && collections.Count == 1 ? collections[0] :
                throw new InvalidDataException("Select one building API collection in Layer: " + string.Join(", ", collections.Select(c => c.Id))));
            var bounds = context.Wgs84BoundingBox;
            if (bounds is null)
            {
                if (!ReferenceSourceMetadataReader.TryTransformBoundsToWgs84(context.ResolvedSrs, context.RequestBoundingBox, out bounds))
                    throw new InvalidDataException("The selected area cannot be converted to longitude/latitude for the building API.");
            }
            if (bounds.MinX >= bounds.MaxX || bounds.MinY >= bounds.MaxY || bounds.MinX < -180 || bounds.MaxX > 180 || bounds.MinY < -90 || bounds.MaxY > 90 ||
                new[] { bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY }.Any(v => !double.IsFinite(v)))
                throw new InvalidDataException("Select a finite, non-wrapping area for the building API.");
            var bbox = string.Join(",", new[] { bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY }.Select(v => v.ToString("G17", CultureInfo.InvariantCulture)));
            var url = SetQuery(new Uri(collection.ItemsUrl), new() { ["bbox"] = bbox, ["bbox-crs"] = null, ["crs"] = null, ["offset"] = null, ["f"] = collection.Format, ["limit"] = "250" });
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var payloads = new HashSet<string>(StringComparer.Ordinal);
            var buildings = new Dictionary<string, Lod2Building>(StringComparer.Ordinal);
            var fingerprints = new Dictionary<string, string>(StringComparer.Ordinal);
            long bytes = 0, coordinates = 0;
            int pages = 0, cached = 0;
            long? matched = null; long reported = 0; var countsKnown = true;
            while (url is not null)
            {
                token.ThrowIfCancellationRequested();
                if (++pages > MaximumPages || !visited.Add(url.AbsoluteUri)) throw new ServiceLimitException("Building API paging repeated or exceeded 64 pages. Select a smaller area.");
                progress?.Invoke($"Buildings: page {pages}");
                var key = url.AbsoluteUri;
                var page = _cache.Get(key);
                var fromCache = page is not null;
                page ??= await ReadAsync(url, PageBytes, collection.Format == "citygml" ? "application/gml+xml" : "application/city+json, application/city+json-seq", token).ConfigureAwait(false);
                bytes += page.Bytes;
                if (bytes > TotalBytes) throw new ServiceLimitException("Building API exceeded 64 MiB of page data. Select a smaller area.");
                if (!payloads.Add(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(page.Text)))))
                    throw new InvalidDataException("Building API repeated a page instead of advancing.");
                if (page.MediaType != "application/city+json-seq" && page.Text.TrimStart().StartsWith('{'))
                {
                    using var counts = JsonDocument.Parse(page.Text);
                    var root = counts.RootElement;
                    if (root.TryGetProperty("numberMatched", out var total) && total.ValueKind == JsonValueKind.Number && total.TryGetInt64(out var n) && n >= 0)
                    {
                        if (matched.HasValue && matched.Value != n) throw new InvalidDataException("Building API total changed during paging. Retry the study.");
                        matched = n;
                    }
                    if (root.TryGetProperty("numberReturned", out var returned) && returned.ValueKind == JsonValueKind.Number && returned.TryGetInt64(out var r) && r >= 0) reported += r;
                    else countsKnown = false;
                }
                else countsKnown = false;
                var parsed = Parse(page, collection.Id, token);
                if (!SpatialReferenceTransform.TryCreateXYTransform(parsed.Srs, context.ResolvedSrs, out var transform))
                    throw new InvalidDataException("Building API returned unsupported coordinates: " + parsed.Srs);
                foreach (var building in parsed.Buildings)
                {
                    token.ThrowIfCancellationRequested();
                    Coordinate3D Point(Coordinate3D point)
                    {
                        if (++coordinates > 4000000) throw new ServiceLimitException("Building API exceeded four million coordinates. Select a smaller area.");
                        if (!double.IsFinite(point.Z) || !transform(point.X, point.Y, out var x, out var y)) throw new InvalidDataException("Building API coordinate transformation failed.");
                        return new(x, y, point.Z);
                    }
                    var placed = building with
                    {
                        Surfaces = building.Surfaces.Select(s => new SurfacePolygon3D(s.OuterPoints.Select(Point).ToList(), s.InnerRings.Select(r => r.Select(Point).ToList()).ToList())).ToList(),
                        Attributes = new(building.Attributes) { ["source_crs"] = parsed.OriginalSrs, ["height_reference"] = "Source heights retained; no vertical-datum conversion" }
                    };
                    var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(placed.Surfaces))));
                    if (fingerprints.TryGetValue(placed.Id, out var old))
                    {
                        if (old != fingerprint) throw new InvalidDataException("Building API returned conflicting geometry for duplicate id: " + placed.Id);
                        continue;
                    }
                    fingerprints[placed.Id] = fingerprint;
                    if (buildings.Count >= 100000) throw new ServiceLimitException("Building API exceeded 100,000 building parts. Select a smaller area.");
                    buildings.Add(placed.Id, placed);
                }
                // Promote only a fully parsed and transformable page. An interrupted or
                // failed aggregate is never cached as a complete study.
                token.ThrowIfCancellationRequested();
                if (fromCache) cached++; else _cache.Store(key, page);
                url = Next(page);
                if (url is not null) url = SetQuery(url, new() { ["bbox"] = bbox });
            }
            token.ThrowIfCancellationRequested();
            if (matched.HasValue && countsKnown && reported < matched.Value)
                throw new InvalidDataException("Building API omitted a required page before its advertised total was reached.");
            return new(buildings.Values.ToList(), pages, cached, collection.Id,
                $"Loaded {buildings.Count} building/part set(s) from {pages} API page(s); reused {cached} page(s). Source heights retained; vertical datums were not converted.") { PayloadBytes = bytes };
        });

    private async Task<Page> ReadAsync(Uri url, int maximumBytes, string accept, CancellationToken token)
    {
        CheckUrl(url);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", accept);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("RhinoSpatial", "0.4.0"));
        return await ServiceRequests.SendAsync(_http, request, Policy, token, async (response, ct) =>
        {
            await ServiceRequests.EnsureSuccessAsync(response, ct).ConfigureAwait(false);
            var content = await ServiceRequests.TextWithLengthAsync(response, maximumBytes, ct).ConfigureAwait(false);
            var final = response.RequestMessage?.RequestUri ?? url; CheckUrl(final);
            var links = response.Headers.TryGetValues("Link", out var values) ? values.ToArray() : Array.Empty<string>();
            if (links.Sum(v => v.Length) > 65536) throw new ServiceLimitException("Building API paging headers exceeded 64 KiB.");
            return new Page(content.Text, final, response.Content.Headers.ContentType?.MediaType ?? "", links,
                response.Headers.TryGetValues("Content-Crs", out var crs) ? crs.First().Trim().Trim('<', '>') : "", content.Bytes);
        }).ConfigureAwait(false);
    }

    private static (List<Lod2Building> Buildings, string Srs, string OriginalSrs) Parse(Page page, string layer, CancellationToken token)
    {
        string declared;
        List<Lod2Building> buildings;
        var text = page.Text.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        if (text.StartsWith('{'))
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(page.Text));
            var meta = CityJsonReader.ReadSourceMetadata(stream, token);
            declared = string.IsNullOrWhiteSpace(meta.OriginalSrs) ? meta.SrsName : meta.OriginalSrs;
            // Sequence metadata comes from its header; the reader validates each record.
            stream.Position = 0; buildings = CityJsonReader.ReadBuildings(stream, layer, cancellationToken: token);
        }
        else if (text.StartsWith('<'))
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(page.Text));
            using (var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = PageBytes }))
            {
                reader.MoveToContent();
                if (reader.LocalName is not ("CityModel" or "FeatureCollection")) throw new InvalidDataException("Building API XML is not a building collection.");
                while (reader.Read()) token.ThrowIfCancellationRequested();
            }
            declared = Lod2GmlReader.ReadSourceSrsName(page.Text);
            buildings = Lod2GmlReader.ReadBuildings(page.Text, layer);
        }
        else throw new InvalidDataException("Building API returned neither CityJSON nor CityGML.");
        var srs = SpatialReferenceTransform.NormalizeSrs(string.IsNullOrWhiteSpace(declared) ? page.Crs : declared);
        if (!SpatialReferenceTransform.IsSupportedSrs(srs)) throw new InvalidDataException("Building API has missing or unsupported CRS metadata: " + srs);
        if (!string.IsNullOrWhiteSpace(page.Crs) && SpatialReferenceTransform.NormalizeSrs(page.Crs) != srs)
            throw new InvalidDataException("Building API payload and Content-Crs header disagree.");
        return (buildings, srs, string.IsNullOrWhiteSpace(declared) ? page.Crs : declared);
    }

    private static Uri? Next(Page page)
    {
        var next = new List<Uri>();
        foreach (var header in page.HeaderLinks)
            foreach (Match m in Regex.Matches(header, "<(?<url>[^>]+)>(?<parameters>.*?)(?=,\\s*<|$)"))
                if (Regex.IsMatch(m.Groups["parameters"].Value, "(?:^|;)\\s*rel\\s*=\\s*(?:\"(?:[^\"]* )?next(?: [^\"]*)?\"|next)(?:\\s*;|\\s*$)", RegexOptions.IgnoreCase))
                    next.Add(Resolve(page.Url, m.Groups["url"].Value));
        if (page.Text.TrimStart().StartsWith('{'))
        {
            // Ordinary CityJSON pages may carry links; sequences use HTTP Link headers.
            try { using var doc = JsonDocument.Parse(page.Text); next.AddRange(Links(doc.RootElement, page.Url).Where(l => l.Rel == "next").Select(l => l.Url)); }
            catch (JsonException) when (page.MediaType == "application/city+json-seq") { }
        }
        var distinct = next.Distinct().ToArray();
        if (distinct.Length > 1) throw new InvalidDataException("Building API advertises conflicting next pages.");
        return distinct.FirstOrDefault();
    }

    private sealed record ApiLink(string Rel, string Type, Uri Url);
    private static IEnumerable<ApiLink> Links(JsonElement owner, Uri source)
    {
        if (!owner.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array) yield break;
        foreach (var link in links.EnumerateArray())
            if (link.TryGetProperty("rel", out var rel) && rel.ValueKind == JsonValueKind.String && link.TryGetProperty("href", out var href) && href.ValueKind == JsonValueKind.String)
            {
                var relation = rel.GetString()!;
                if (relation is not ("items" or "self" or "next" or "data") && !relation.EndsWith("/data", StringComparison.Ordinal)) continue;
                yield return new(relation, link.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "", Resolve(source, href.GetString()!));
            }
    }
    private static Uri Resolve(Uri source, string relative) { var result = new Uri(source, relative); CheckUrl(result); return result; }
    private static void CheckUrl(Uri url)
    {
        if (!url.IsAbsoluteUri || url.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(url.UserInfo)) throw new InvalidDataException("Unsupported building API link URL.");
    }
    private static string Format(string mediaType, Uri url)
    {
        if (mediaType.Contains("city+json-seq", StringComparison.OrdinalIgnoreCase)) return "cityjsonseq";
        if (mediaType.Contains("city+json", StringComparison.OrdinalIgnoreCase)) return "cityjson";
        if (mediaType.Contains("gml", StringComparison.OrdinalIgnoreCase)) return "citygml";
        return "";
    }
    private static int Rank(string mediaType, Uri url) => Format(mediaType, url) switch { "cityjson" => 3, "citygml" => 2, "cityjsonseq" => 1, _ => 0 };
    private static Uri SetQuery(Uri source, Dictionary<string, string?> values)
    {
        var builder = new UriBuilder(source);
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in builder.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        { var p = part.Split('=', 2); query[Uri.UnescapeDataString(p[0])] = p.Length == 1 ? "" : Uri.UnescapeDataString(p[1]); }
        foreach (var pair in values) if (pair.Value is null) query.Remove(pair.Key); else query[pair.Key] = pair.Value;
        builder.Query = string.Join("&", query.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
        return builder.Uri;
    }
}
