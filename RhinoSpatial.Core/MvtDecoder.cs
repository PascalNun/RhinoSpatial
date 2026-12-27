using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;

namespace RhinoSpatial.Core;

public enum MvtGeometryType
{
    Unknown = 0,
    Point = 1,
    Line = 2,
    Polygon = 3
}

public sealed record MvtPolygon(List<Coordinate2D> Exterior, List<List<Coordinate2D>> Interiors);

public sealed class MvtFeature
{
    public ulong Id { get; set; }
    public bool HasId { get; set; }
    public MvtGeometryType Type { get; set; }
    public List<Coordinate2D> Points { get; } = new();
    public List<List<Coordinate2D>> Lines { get; } = new();
    public List<MvtPolygon> Polygons { get; } = new();
    public Dictionary<string, object?> Tags { get; } = new(StringComparer.Ordinal);
}

public sealed class MvtLayer
{
    public string Name { get; set; } = string.Empty;
    public int Extent { get; set; } = 4096;
    public List<MvtFeature> Features { get; } = new();
}

/// <summary>
/// Minimal Mapbox Vector Tile 2.1 decoder. Input is the raw protobuf payload
/// (transport decompression is the caller's concern). Coordinates stay in
/// tile-local extent units; TileMath converts them to longitude/latitude.
/// Polygon rings are classified by nesting depth (even depth is an exterior,
/// odd depth an interior), so an island inside a hole stays a separate
/// polygon, matching how the OSM output builder treats rings.
/// </summary>
public static class MvtDecoder
{
    // Provider batches can contain thousands of disjoint footprints. The
    // spatial index keeps ordinary classification near-linear; the comparison
    // budget still bounds pathological nesting and malformed input.
    private const int MaximumRingsPerFeature = 65536;
    private const int MaximumPointsPerFeature = 1000000;
    private const int MaximumRingComparisons = 1000000;
    private const int ExhaustiveRingClassificationLimit = 32;

    /// <summary>
    /// Decodes all layers, or only the layers named in layerFilter. Skipped
    /// layers are not copied or decoded beyond their name and extent.
    /// </summary>
    public static List<MvtLayer> Decode(byte[] tile, ISet<string>? layerFilter = null)
    {
        ArgumentNullException.ThrowIfNull(tile);
        var layers = new List<MvtLayer>();
        var reader = new Reader(tile);
        while (!reader.Done)
        {
            var (field, wire) = reader.Tag();
            if (field != 3 || wire != 2) { reader.Skip(wire); continue; }
            var layer = ReadLayer(reader.Bytes(), layerFilter);
            if (layer is not null) layers.Add(layer);
        }
        return layers;
    }

    private static MvtLayer? ReadLayer(byte[] buffer, ISet<string>? layerFilter)
    {
        // First pass reads only name and extent so filtered-out layers cost
        // nothing beyond this header scan.
        string name = string.Empty;
        var extent = 4096;
        var header = new Reader(buffer);
        while (!header.Done)
        {
            var (field, wire) = header.Tag();
            switch ((field, wire))
            {
                case (1, 2): name = System.Text.Encoding.UTF8.GetString(header.Bytes()); break;
                case (5, 0): extent = checked((int)header.Varint()); break;
                default: header.Skip(wire); break;
            }
        }
        if (name.Length == 0) throw new InvalidDataException("An MVT layer has no name.");
        if (extent <= 0) throw new InvalidDataException("An MVT layer has no valid extent.");
        if (layerFilter is not null && !layerFilter.Contains(name)) return null;

        var reader = new Reader(buffer);
        var layer = new MvtLayer { Name = name, Extent = extent };
        var keys = new List<string>();
        var values = new List<object?>();
        var featureBuffers = new List<byte[]>();
        while (!reader.Done)
        {
            var (field, wire) = reader.Tag();
            switch ((field, wire))
            {
                case (2, 2): featureBuffers.Add(reader.Bytes()); break;
                case (3, 2): keys.Add(System.Text.Encoding.UTF8.GetString(reader.Bytes())); break;
                case (4, 2): values.Add(ReadValue(reader.Bytes())); break;
                default: reader.Skip(wire); break;
            }
        }
        foreach (var featureBuffer in featureBuffers)
            layer.Features.Add(ReadFeature(featureBuffer, keys, values));
        return layer;
    }

    private static object? ReadValue(byte[] buffer)
    {
        var reader = new Reader(buffer);
        object? result = null;
        while (!reader.Done)
        {
            var (field, wire) = reader.Tag();
            switch ((field, wire))
            {
                case (1, 2): result = System.Text.Encoding.UTF8.GetString(reader.Bytes()); break;
                case (2, 5): result = BitConverter.ToSingle(reader.Raw(4), 0); break;
                case (3, 1): result = BitConverter.ToDouble(reader.Raw(8), 0); break;
                case (4, 0): result = checked((long)reader.Varint()); break;
                case (5, 0): result = reader.Varint(); break;
                case (6, 0): result = UnZigZag(reader.Varint()); break;
                case (7, 0): result = reader.Varint() != 0; break;
                default: reader.Skip(wire); break;
            }
        }
        return result;
    }

    private static MvtFeature ReadFeature(byte[] buffer, List<string> keys, List<object?> values)
    {
        var reader = new Reader(buffer);
        var feature = new MvtFeature();
        var tagIndices = new List<ulong>();
        var geometry = new List<ulong>();
        var type = 0;
        while (!reader.Done)
        {
            var (field, wire) = reader.Tag();
            switch ((field, wire))
            {
                case (1, 0): feature.Id = reader.Varint(); feature.HasId = true; break;
                case (2, 2): ReadPackedVarints(reader.Bytes(), tagIndices); break;
                case (2, 0): tagIndices.Add(reader.Varint()); break;
                case (3, 0): type = checked((int)reader.Varint()); break;
                case (4, 2): ReadPackedVarints(reader.Bytes(), geometry); break;
                case (4, 0): geometry.Add(reader.Varint()); break;
                default: reader.Skip(wire); break;
            }
        }
        feature.Type = type is >= 1 and <= 3 ? (MvtGeometryType)type : MvtGeometryType.Unknown;
        if (tagIndices.Count % 2 != 0) throw new InvalidDataException("An MVT feature has an odd tag index count.");
        for (var i = 0; i < tagIndices.Count; i += 2)
        {
            if (tagIndices[i] >= (ulong)keys.Count || tagIndices[i + 1] >= (ulong)values.Count)
                throw new InvalidDataException("An MVT feature references a missing key or value.");
            var keyIndex = (int)tagIndices[i];
            var valueIndex = (int)tagIndices[i + 1];
            feature.Tags[keys[keyIndex]] = values[valueIndex];
        }
        ReadGeometry(feature, geometry);
        return feature;
    }

    private static void ReadPackedVarints(byte[] buffer, List<ulong> target)
    {
        var reader = new Reader(buffer);
        while (!reader.Done) target.Add(reader.Varint());
    }

    private static void ReadGeometry(MvtFeature feature, List<ulong> geometry)
    {
        var x = 0L;
        var y = 0L;
        var points = 0;
        List<Coordinate2D>? current = null;
        var rings = new List<List<Coordinate2D>>();
        var index = 0;
        while (index < geometry.Count)
        {
            var command = geometry[index++];
            var commandId = (int)(command & 0x7);
            var count = (int)(command >> 3);
            if (count <= 0) throw new InvalidDataException("An MVT geometry command has no parameter count.");
            switch (commandId)
            {
                case 1: // MoveTo
                    for (var c = 0; c < count; c++)
                    {
                        (x, y) = ReadPoint(geometry, ref index, x, y);
                        if (++points > MaximumPointsPerFeature) throw new InvalidDataException("An MVT feature exceeds the point limit.");
                        if (feature.Type == MvtGeometryType.Point)
                        {
                            feature.Points.Add(new Coordinate2D(x, y));
                        }
                        else
                        {
                            current = new List<Coordinate2D> { new(x, y) };
                            if (feature.Type == MvtGeometryType.Polygon) rings.Add(current);
                            else feature.Lines.Add(current);
                        }
                    }
                    break;
                case 2: // LineTo
                    if (current is null) throw new InvalidDataException("An MVT LineTo command has no preceding MoveTo.");
                    for (var c = 0; c < count; c++)
                    {
                        (x, y) = ReadPoint(geometry, ref index, x, y);
                        current.Add(new Coordinate2D(x, y));
                        if (++points > MaximumPointsPerFeature) throw new InvalidDataException("An MVT feature exceeds the point limit.");
                    }
                    break;
                case 7: // ClosePath
                    if (feature.Type != MvtGeometryType.Polygon || current is null)
                        throw new InvalidDataException("An MVT ClosePath command appears outside a polygon ring.");
                    if (current.Count < 3) throw new InvalidDataException("An MVT polygon ring has fewer than three points.");
                    if (current[0] != current[^1]) current.Add(current[0]);
                    current = null;
                    break;
                default:
                    throw new InvalidDataException($"An MVT geometry uses unknown command {commandId}.");
            }
        }
        if (feature.Type != MvtGeometryType.Polygon) return;
        if (rings.Count > MaximumRingsPerFeature) throw new InvalidDataException("An MVT feature exceeds the ring limit.");
        foreach (var polygon in ClassifyRings(rings)) feature.Polygons.Add(polygon);
    }

    private static (long X, long Y) ReadPoint(List<ulong> geometry, ref int index, long x, long y)
    {
        if (index + 1 >= geometry.Count) throw new InvalidDataException("An MVT geometry command is missing parameters.");
        x += UnZigZag(geometry[index++]);
        y += UnZigZag(geometry[index++]);
        return (x, y);
    }

    private static long UnZigZag(ulong value) => (long)((value >> 1) ^ (ulong)-(long)(value & 1));

    /// <summary>
    /// Groups rings into polygons by nesting depth: a ring contained in an even
    /// number of other rings is an exterior, otherwise an interior of its
    /// smallest containing exterior. Containment uses an envelope precheck plus
    /// ray casting, so no winding-order assumption is needed. The STRtree only
    /// supplies envelope candidates; the original predicate remains decisive.
    /// </summary>
    private static List<MvtPolygon> ClassifyRings(List<List<Coordinate2D>> rings)
    {
        var count = rings.Count;
        var envelopes = rings.Select(EnvelopeOf).ToArray();
        var containers = new List<int>[count];
        var useIndex = count > ExhaustiveRingClassificationLimit;
        var tree = useIndex ? new STRtree<int>() : null;
        var indexEnvelopes = useIndex ? new Envelope[count] : null;
        if (tree is not null && indexEnvelopes is not null)
        {
            for (var i = 0; i < count; i++)
            {
                var envelope = envelopes[i];
                var indexEnvelope = new Envelope(envelope.MinX, envelope.MaxX, envelope.MinY, envelope.MaxY);
                indexEnvelopes[i] = indexEnvelope;
                tree.Insert(indexEnvelope, i);
            }
            tree.Build();
        }

        long comparisons = 0;
        for (var j = 0; j < count; j++)
        {
            var found = new List<int>();
            if (tree is not null && indexEnvelopes is not null)
            {
                foreach (var i in tree.Query(indexEnvelopes[j]))
                {
                    if (i == j) continue;
                    if (++comparisons > MaximumRingComparisons)
                        throw new InvalidDataException("An MVT feature exceeds the ring classification budget.");
                    if (Contains(envelopes[i], envelopes[j]) && PointInRing(rings[j][0], rings[i])) found.Add(i);
                }
            }
            else
            {
                // Tiny inputs retain the exhaustive path, including degenerate
                // envelopes whose intersection semantics are easy to get wrong.
                for (var i = 0; i < count; i++)
                {
                    if (i == j) continue;
                    if (++comparisons > MaximumRingComparisons)
                        throw new InvalidDataException("An MVT feature exceeds the ring classification budget.");
                    if (Contains(envelopes[i], envelopes[j]) && PointInRing(rings[j][0], rings[i])) found.Add(i);
                }
            }
            found.Sort();
            containers[j] = found;
        }

        var depth = containers.Select(found => found.Count).ToArray();
        var interiors = Enumerable.Range(0, count).Select(_ => new List<List<Coordinate2D>>()).ToArray();
        for (var j = 0; j < count; j++)
        {
            var parentDepth = depth[j] - 1;
            if (parentDepth < 0 || parentDepth % 2 != 0) continue;
            // The immediate container is the smallest ring containing j;
            // sorted candidates make equal-area ties choose the lower index.
            var owner = -1;
            foreach (var k in containers[j])
            {
                if (depth[k] != parentDepth) continue;
                if (owner < 0 || Area(envelopes[k]) < Area(envelopes[owner])) owner = k;
            }
            if (owner >= 0) interiors[owner].Add(rings[j]);
        }

        var polygons = new List<MvtPolygon>();
        for (var i = 0; i < count; i++)
            if (depth[i] % 2 == 0) polygons.Add(new MvtPolygon(rings[i], interiors[i]));
        return polygons;
    }

    private static (double MinX, double MinY, double MaxX, double MaxY) EnvelopeOf(List<Coordinate2D> ring)
    {
        var minX = double.MaxValue; var minY = double.MaxValue;
        var maxX = double.MinValue; var maxY = double.MinValue;
        foreach (var point in ring)
        {
            minX = Math.Min(minX, point.X); maxX = Math.Max(maxX, point.X);
            minY = Math.Min(minY, point.Y); maxY = Math.Max(maxY, point.Y);
        }
        return (minX, minY, maxX, maxY);
    }

    private static bool Contains((double MinX, double MinY, double MaxX, double MaxY) outer,
        (double MinX, double MinY, double MaxX, double MaxY) inner) =>
        outer.MinX <= inner.MinX && outer.MinY <= inner.MinY && outer.MaxX >= inner.MaxX && outer.MaxY >= inner.MaxY;

    private static double Area((double MinX, double MinY, double MaxX, double MaxY) envelope) =>
        (envelope.MaxX - envelope.MinX) * (envelope.MaxY - envelope.MinY);

    private static bool PointInRing(Coordinate2D point, List<Coordinate2D> ring)
    {
        var inside = false;
        for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
        {
            var a = ring[i];
            var b = ring[j];
            if ((a.Y > point.Y) != (b.Y > point.Y) &&
                point.X < (b.X - a.X) * (point.Y - a.Y) / (b.Y - a.Y) + a.X)
                inside = !inside;
        }
        return inside;
    }

    private sealed class Reader
    {
        private readonly byte[] _buffer;
        private int _position;

        internal Reader(byte[] buffer) => _buffer = buffer;
        internal bool Done => _position >= _buffer.Length;

        internal ulong Varint()
        {
            ulong value = 0;
            var shift = 0;
            while (true)
            {
                if (_position >= _buffer.Length) throw new InvalidDataException("Truncated MVT varint.");
                var b = _buffer[_position++];
                value |= (ulong)(b & 0x7f) << shift;
                if ((b & 0x80) == 0) return value;
                shift += 7;
                if (shift > 63) throw new InvalidDataException("MVT varint is too long.");
            }
        }

        internal (int Field, int Wire) Tag()
        {
            var value = Varint();
            return ((int)(value >> 3), (int)(value & 7));
        }

        internal byte[] Bytes()
        {
            var length = checked((int)Varint());
            if (length < 0 || length > _buffer.Length - _position) throw new InvalidDataException("Truncated MVT length-delimited field.");
            var result = _buffer[_position..(_position + length)];
            _position += length;
            return result;
        }

        internal byte[] Raw(int count)
        {
            if (count < 0 || count > _buffer.Length - _position) throw new InvalidDataException("Truncated MVT fixed-width field.");
            var result = _buffer[_position..(_position + count)];
            _position += count;
            return result;
        }

        internal void Skip(int wire)
        {
            switch (wire)
            {
                case 0: Varint(); break;
                case 1:
                    if (8 > _buffer.Length - _position) throw new InvalidDataException("Truncated MVT fixed-width field.");
                    _position += 8;
                    break;
                case 2:
                    var length = checked((int)Varint());
                    if (length < 0 || length > _buffer.Length - _position) throw new InvalidDataException("Truncated MVT length-delimited field.");
                    _position += length;
                    break;
                case 5:
                    if (4 > _buffer.Length - _position) throw new InvalidDataException("Truncated MVT fixed-width field.");
                    _position += 4;
                    break;
                default: throw new InvalidDataException($"Unsupported MVT wire type {wire}.");
            }
        }
    }
}
