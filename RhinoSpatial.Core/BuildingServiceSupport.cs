using System.Globalization;
using System.Text.Json;

namespace RhinoSpatial.Core;

internal static class BuildingServiceSupport
{
    internal static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    internal static readonly ServiceRequestPolicy Policy = new() { RequestTimeout = TimeSpan.FromSeconds(30) };
    internal sealed record Page(string Text, Uri Url, long Bytes);

    internal static Uri Url(Uri parent, string href)
    {
        var uri = new Uri(parent, href);
        if (uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0)
            throw new InvalidDataException("Building service links require an HTTP(S) URL without embedded credentials.");
        return uri;
    }

    internal static async Task<Page> ReadAsync(HttpClient http, Uri url, int maximum, CancellationToken token)
    {
        Url(url, "");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", "application/geo+json, application/json");
        return await ServiceRequests.SendAsync(http, request, Policy, token, async (response, ct) =>
        {
            await ServiceRequests.EnsureSuccessAsync(response, ct).ConfigureAwait(false);
            var body = await ServiceRequests.TextWithLengthAsync(response, maximum, ct).ConfigureAwait(false);
            var actual = response.RequestMessage?.RequestUri ?? url;
            return new Page(body.Text, Url(actual, ""), body.Bytes);
        }).ConfigureAwait(false);
    }

    internal static IEnumerable<JsonElement> Links(JsonElement owner, string relation)
    {
        if (owner.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
            foreach (var link in links.EnumerateArray())
                if (Text(link, "rel") == relation && Text(link, "href").Length > 0) yield return link;
    }
    internal static string Text(JsonElement owner, string key) => owner.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    internal static Uri Query(Uri uri, params (string Key, string? Value)[] changes)
    {
        var b = new UriBuilder(uri); var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in b.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        { var pair = part.Split('=', 2); query[Uri.UnescapeDataString(pair[0])] = pair.Length > 1 ? Uri.UnescapeDataString(pair[1]) : ""; }
        foreach (var (key, value) in changes) if (value is null) query.Remove(key); else query[key] = value;
        b.Query = string.Join("&", query.Select(v => Uri.EscapeDataString(v.Key) + "=" + Uri.EscapeDataString(v.Value)));
        return b.Uri;
    }
    internal static BoundingBox2D WgsBounds(SpatialContext2D context)
    {
        var bounds = context.Wgs84BoundingBox;
        if (bounds is null && !ReferenceSourceMetadataReader.TryTransformBoundsToWgs84(context.ResolvedSrs, context.RequestBoundingBox, out bounds))
            throw new InvalidDataException("The building service needs an area that can be transformed to longitude/latitude.");
        ValidateBounds(bounds!); return bounds!;
    }
    internal static void ValidateBounds(BoundingBox2D b)
    {
        if (new[] { b.MinX, b.MinY, b.MaxX, b.MaxY }.Any(v => !double.IsFinite(v)) || b.MinX >= b.MaxX || b.MinY >= b.MaxY || b.MinX < -180 || b.MaxX > 180 || b.MinY < -90 || b.MaxY > 90)
            throw new InvalidDataException("Building service coverage must be a finite, non-wrapping WGS84 bounding box.");
    }
    internal static string Bbox(BoundingBox2D b) => string.Join(",", new[] { b.MinX, b.MinY, b.MaxX, b.MaxY }.Select(v => v.ToString("R", CultureInfo.InvariantCulture)));
}
