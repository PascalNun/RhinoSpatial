using System.Text.Json;

namespace RhinoSpatial.Core;

public sealed record OsmLoadMetrics
{
    public int HttpRequestsStarted { get; init; }
    public long ResponseBytes { get; init; }
    public int RelationsFetched { get; init; }
    public int RelationsReused { get; init; }
    public long ParseMilliseconds { get; init; }
}

internal sealed class OsmElementResponse : IDisposable
{
    private readonly JsonDocument _document;
    internal IReadOnlyList<JsonElement> Elements { get; }
    internal OsmElementResponse(JsonDocument document, IReadOnlyList<JsonElement> elements) { _document = document; Elements = elements; }
    public void Dispose() => _document.Dispose();
}

/// <summary>Completed, fully decoded relations only; independent of selected categories or tile boundaries.</summary>
internal sealed class OsmRelationCache
{
    private sealed record Entry(OsmDataSet Data, long Weight, long Coordinates, DateTime Until);
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private long _weight, _coordinates;
    internal bool TryGet(string key, out OsmDataSet data)
    {
        lock (_entries)
        {
            if (_entries.TryGetValue(key, out var entry) && entry.Until > DateTime.UtcNow) { data = entry.Data; return true; }
            data = null!; return false;
        }
    }
    internal void Store(string key, OsmDataSet data)
    {
        var points = OsmDataAccumulator.Coordinates(data); var tags = data.Buildings.Concat(data.WaterAreas).Concat(data.GreenAreas).Select(f => f.Tags);
        var weight = points * 40 + tags.Sum(t => 128L + t.Sum(p => (p.Key.Length + (p.Value?.Length ?? 0)) * 2L + 64));
        if (weight > 32L * 1024 * 1024 || points > 2000000) return;
        lock (_entries)
        {
            if (_entries.Remove(key, out var previous)) { _weight -= previous.Weight; _coordinates -= previous.Coordinates; }
            while (_entries.Count > 0 && (_entries.Count >= 256 || _weight + weight > 32L * 1024 * 1024 || _coordinates + points > 2000000))
            {
                var oldest = _entries.MinBy(v => v.Value.Until); _entries.Remove(oldest.Key); _weight -= oldest.Value.Weight; _coordinates -= oldest.Value.Coordinates;
            }
            _entries[key] = new(data, weight, points, DateTime.UtcNow.AddMinutes(5)); _weight += weight; _coordinates += points;
        }
    }
}

internal sealed class OsmRelationResolver
{
    private readonly OsmRelationCache _cache;
    private readonly Dictionary<string, OsmDataSet> _resolved = new();
    internal int Fetched { get; private set; }
    internal int Reused { get; private set; }
    internal OsmRelationResolver(OsmRelationCache cache) => _cache = cache;
    internal async Task<IReadOnlyList<OsmDataSet>> ResolveAsync(string endpoint, IReadOnlyList<JsonElement> elements,
        Func<string, CancellationToken, Task<OsmElementResponse>> fetch,
        Func<IReadOnlyList<JsonElement>, OsmDataSet> parse, int timeout, CancellationToken token)
    {
        var result = new List<OsmDataSet>(); var missing = new SortedSet<long>();
        var selected = new HashSet<long>();
        string Key(long id) => endpoint + "|" + id;
        foreach (var relation in elements.Where(e => Type(e) == "relation"))
        {
            token.ThrowIfCancellationRequested();
            if (!relation.TryGetProperty("id", out var number) || !number.TryGetInt64(out var id) || id <= 0) throw new InvalidDataException("OSM relation has no valid ID.");
            if (!selected.Add(id)) continue;
            var key = Key(id);
            if (!_resolved.ContainsKey(key) && _resolved.Count + missing.Count >= 4096)
                throw new ServiceLimitException("OSM selected more than 4,096 relations. Reduce the study area.");
            if (_resolved.TryGetValue(key, out var data) || _cache.TryGet(key, out data))
            { _resolved[key] = data; result.Add(data); Reused++; continue; }
            // Some compatible endpoints already return geometry in the selector.
            if (relation.TryGetProperty("members", out _))
            {
                Validate(relation, token); data = parse(new[] { relation }); token.ThrowIfCancellationRequested();
                _resolved[key] = data; _cache.Store(key, data); result.Add(data); Fetched++;
            }
            else missing.Add(id);
        }
        foreach (var ids in missing.Chunk(64))
        {
            token.ThrowIfCancellationRequested();
            var query = $"[out:json][timeout:{Math.Max(10, timeout)}];relation(id:{string.Join(",", ids)});out geom;";
            using var response = await fetch(query, token).ConfigureAwait(false); var wanted = ids.ToHashSet();
            var decoded = new Dictionary<long, OsmDataSet>();
            foreach (var relation in response.Elements)
            {
                token.ThrowIfCancellationRequested();
                if (Type(relation) != "relation" || !relation.TryGetProperty("id", out var value) || !value.TryGetInt64(out var id) || !wanted.Contains(id) || decoded.ContainsKey(id))
                    throw new InvalidDataException("OSM relation geometry returned unexpected or duplicate IDs.");
                Validate(relation, token); decoded.Add(id, parse(new[] { relation }));
            }
            if (decoded.Count != ids.Length) throw new InvalidDataException("OSM omitted a required relation boundary. Retry the study.");
            token.ThrowIfCancellationRequested();
            foreach (var (id, data) in decoded)
            { var key = Key(id); _resolved[key] = data; _cache.Store(key, data); result.Add(data); Fetched++; }
        }
        return result;
    }
    private static string Type(JsonElement e) => e.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
    private static void Validate(JsonElement relation, CancellationToken token)
    {
        if (!relation.TryGetProperty("members", out var members) || members.ValueKind != JsonValueKind.Array || members.GetArrayLength() == 0)
            throw new InvalidDataException("OSM relation has no complete boundary members.");
        if (!relation.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object || !tags.EnumerateObject().Any())
            throw new InvalidDataException("OSM omitted the tags of a selected relation.");
        var hasOuter = false;
        foreach (var member in members.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (Type(member) == "node") continue;
            if (Type(member) == "relation") throw new InvalidDataException("Nested OSM relation boundaries are not supported; no partial area was returned.");
            if (Type(member) != "way") throw new InvalidDataException("OSM returned an unknown boundary member type.");
            if (!member.TryGetProperty("role", out var role) || !string.Equals(role.GetString(), "inner", StringComparison.OrdinalIgnoreCase))
                hasOuter = true;
            if (!member.TryGetProperty("geometry", out var geometry) || geometry.ValueKind != JsonValueKind.Array || geometry.GetArrayLength() < 2)
                throw new InvalidDataException("OSM relation is missing member geometry; no partial area was returned.");
        }
        if (!hasOuter) throw new InvalidDataException("OSM relation has no outer boundary.");
    }
}

/// <summary>Incremental typed-ID merging without copying the complete study after each tile.</summary>
internal sealed class OsmDataAccumulator
{
    private readonly Dictionary<(string, long), OsmAreaFeature> _buildings = new(), _water = new(), _green = new();
    private readonly Dictionary<(string, long), OsmLinearFeature> _roads = new(), _rails = new();
    internal long PointCount { get; private set; }
    internal int FeatureCount => _buildings.Count + _water.Count + _green.Count + _roads.Count + _rails.Count;
    internal static long Coordinates(OsmDataSet data) => data.Buildings.Concat(data.WaterAreas).Concat(data.GreenAreas).Sum(Count) + data.Roads.Concat(data.Rails).Sum(f => (long)f.CenterLine.Points.Count);
    private static long Count(OsmAreaFeature f) => f.OuterRings.Concat(f.InnerRings).Sum(r => (long)r.Points.Count);
    internal void Add(OsmDataSet data)
    {
        Areas(_buildings, data.Buildings); Areas(_water, data.WaterAreas); Areas(_green, data.GreenAreas); Lines(_roads, data.Roads); Lines(_rails, data.Rails);
    }
    private void Areas(Dictionary<(string, long), OsmAreaFeature> target, IEnumerable<OsmAreaFeature> source)
    { foreach (var f in source) { var key = (f.SourceType, f.Id); if (target.TryGetValue(key, out var old)) PointCount -= Count(old); target[key] = f; PointCount += Count(f); } }
    private void Lines(Dictionary<(string, long), OsmLinearFeature> target, IEnumerable<OsmLinearFeature> source)
    { foreach (var f in source) { var key = (f.SourceType, f.Id); if (target.TryGetValue(key, out var old)) PointCount -= old.CenterLine.Points.Count; target[key] = f; PointCount += f.CenterLine.Points.Count; } }
    internal OsmDataSet Build() => new(_buildings.Values.ToList(), _roads.Values.ToList(), _water.Values.ToList(), _green.Values.ToList(), _rails.Values.ToList());
}
