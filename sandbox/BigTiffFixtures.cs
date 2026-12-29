using System.Net;
using System.Net.Http.Headers;

namespace RhinoSpatial.Sandbox;

/// <summary>
/// Hand-crafted sparse TIFF/BigTIFF fixtures served over virtual HTTP ranges.
/// Tile data and directories can sit above 4 GiB without allocating or
/// transferring a multi-gigabyte file; only the crafted segments exist.
/// </summary>
internal sealed class SparseTiffFixture
{
    internal sealed record Tag(ushort Id, ushort Type, byte[] Data);

    internal sealed class Page
    {
        public int Flags;
        public int Width = 16;
        public int Height = 16;
        public int Channels = 1;
        public int Bits = 32;
        public int SampleFormat = 3; // IEEEFP
        public int Photometric = 1; // BlackIsZero
        public int TileWidth = 16;
        public int TileHeight = 16;
        public byte[][] Tiles = Array.Empty<byte[]>();
        public bool Geo = true;
        public string? NoData;
        public long? IfdOverride;
        public long? NextOverride;
        public ulong? CountOverride;
        public readonly Dictionary<ushort, ulong> CountOverrides = new();
        public readonly Dictionary<ushort, ulong> LocationOverrides = new();
        public readonly List<Tag> ExtraTags = new();
        public List<Tag> Tags = new();
        public long Ifd;
        public long[] TileOffsets = Array.Empty<long>();
    }

    public bool BigTiff = true;
    public bool LittleEndian = true;
    public long TileBase = 65536;
    public long IfdBase;
    public long? LengthOverride;
    public readonly List<Page> Pages = new();
    public readonly SortedDictionary<long, byte[]> Segments = new();
    public long Length;

    private int CountSize => BigTiff ? 8 : 2;
    private int EntrySize => BigTiff ? 20 : 12;
    private int NextSize => BigTiff ? 8 : 4;
    private int ValueSize => BigTiff ? 8 : 4;
    private int HeaderSize => BigTiff ? 16 : 8;

    private byte[] U16(ushort v) =>
        LittleEndian ? BitConverter.GetBytes(v) : new[] { (byte)(v >> 8), (byte)v };

    private byte[] U32(uint v)
    {
        var b = BitConverter.GetBytes(v);
        if (!LittleEndian) Array.Reverse(b);
        return b;
    }

    private byte[] U64(ulong v)
    {
        var b = BitConverter.GetBytes(v);
        if (!LittleEndian) Array.Reverse(b);
        return b;
    }

    private byte[] Doubles(params double[] values)
    {
        var b = values.SelectMany(BitConverter.GetBytes).ToArray();
        if (!LittleEndian)
            for (var i = 0; i < b.Length; i += 8)
                Array.Reverse(b, i, 8);
        return b;
    }

    private byte[] Shorts(params ushort[] values)
    {
        var b = values.SelectMany(BitConverter.GetBytes).ToArray();
        if (!LittleEndian)
            for (var i = 0; i < b.Length; i += 2)
                Array.Reverse(b, i, 2);
        return b;
    }

    private byte[] Floats(params float[] values)
    {
        var b = values.SelectMany(BitConverter.GetBytes).ToArray();
        if (!LittleEndian)
            for (var i = 0; i < b.Length; i += 4)
                Array.Reverse(b, i, 4);
        return b;
    }

    private static int TypeSize(ushort type) =>
        type switch
        {
            1 or 2 or 6 or 7 => 1,
            3 or 8 => 2,
            4 or 9 or 11 or 13 => 4,
            _ => 8,
        };

    private void AddTag(Page page, ushort id, ushort type, byte[] data) =>
        page.Tags.Add(new Tag(id, type, data));

    private void PrepareTags(Page page)
    {
        page.Tags.Clear();
        void S(ushort id, ushort v) => AddTag(page, id, 3, Shorts(v));
        void L(ushort id, uint v) => AddTag(page, id, 4, U32(v));
        L(254, (uint)page.Flags);
        L(256, (uint)page.Width);
        L(257, (uint)page.Height);
        AddTag(page, 258, 3, Shorts(Enumerable.Repeat((ushort)page.Bits, page.Channels).ToArray()));
        S(259, 1); // no compression: tiles are raw sample data
        S(262, (ushort)page.Photometric);
        S(266, 1); // FILLORDER MSB-first
        S(277, (ushort)page.Channels);
        S(284, 1);
        L(322, (uint)page.TileWidth);
        L(323, (uint)page.TileHeight);
        var offsetType = BigTiff ? (ushort)16 : (ushort)4;
        AddTag(page, 324, offsetType, new byte[page.Tiles.Length * (BigTiff ? 8 : 4)]);
        AddTag(
            page,
            325,
            offsetType,
            page.Tiles.SelectMany(t => BigTiff ? U64((ulong)t.Length) : U32((uint)t.Length)).ToArray()
        );
        S(339, (ushort)page.SampleFormat);
        if (page.Geo)
        {
            var factor = 1.0;
            AddTag(page, 33550, 12, Doubles(factor, factor, 0));
            AddTag(page, 33922, 12, Doubles(0, 0, 0, 392000, 5820000, 0));
            AddTag(page, 34735, 3, Shorts(1, 1, 0, 3, 1024, 0, 1, 1, 1025, 0, 1, 1, 3072, 0, 1, 25833));
            if (page.NoData is not null)
                AddTag(page, 42113, 2, System.Text.Encoding.ASCII.GetBytes(page.NoData + "\0"));
        }

        foreach (var tag in page.ExtraTags)
            page.Tags.Add(tag);
        page.Tags = page.Tags.OrderBy(t => t.Id).ToList();
    }

    public SparseTiffFixture Build()
    {
        Segments.Clear();
        foreach (var page in Pages)
            PrepareTags(page);

        // Tile offsets are known before layout so tag 324 resolves like any tag.
        var cursor = TileBase;
        foreach (var page in Pages)
        {
            page.TileOffsets = new long[page.Tiles.Length];
            for (var i = 0; i < page.Tiles.Length; i++)
            {
                page.TileOffsets[i] = cursor;
                cursor += page.Tiles[i].Length;
            }
        }

        var tagData = new Dictionary<(Page, ushort), byte[]>();
        foreach (var page in Pages)
        foreach (var tag in page.Tags)
            tagData[(page, tag.Id)] =
                tag.Id == 324
                    ? page.TileOffsets.SelectMany(o => BigTiff ? U64((ulong)o) : U32((uint)o)).ToArray()
                    : tag.Data;

        // Directory locations.
        cursor = IfdBase != 0 ? IfdBase : HeaderSize;
        foreach (var page in Pages)
        {
            var size = CountSize + page.Tags.Count * EntrySize + NextSize;
            page.Ifd = page.IfdOverride ?? cursor;
            cursor = Math.Max(cursor, page.Ifd) + size;
        }

        // External tag data follows the directories.
        var external = new Dictionary<(Page, ushort), long>();
        foreach (var page in Pages)
        foreach (var tag in page.Tags)
        {
            var data = tagData[(page, tag.Id)];
            if (data.Length > ValueSize)
            {
                external[(page, tag.Id)] = cursor;
                cursor += data.Length;
                if (cursor % 2 != 0)
                    cursor++;
            }
        }

        // Header.
        var header = new List<byte>();
        header.AddRange(LittleEndian ? new byte[] { 73, 73 } : new byte[] { 77, 77 });
        header.AddRange(U16(BigTiff ? (ushort)43 : (ushort)42));
        if (BigTiff)
        {
            header.AddRange(U16(8));
            header.AddRange(U16(0));
            header.AddRange(U64((ulong)Pages[0].Ifd));
        }
        else
        {
            header.AddRange(U32((uint)Pages[0].Ifd));
        }

        Segments[0] = header.ToArray();

        // Directories and their external data.
        for (var pageIndex = 0; pageIndex < Pages.Count; pageIndex++)
        {
            var page = Pages[pageIndex];
            var ifd = new List<byte>();
            var count = page.CountOverride ?? (ulong)page.Tags.Count;
            ifd.AddRange(BigTiff ? U64(count) : U16((ushort)count));
            foreach (var tag in page.Tags)
            {
                var data = tagData[(page, tag.Id)];
                ifd.AddRange(U16(tag.Id));
                ifd.AddRange(U16(tag.Type));
                var tagCount = page.CountOverrides.TryGetValue(tag.Id, out var overridden)
                    ? overridden
                    : (ulong)(data.Length / TypeSize(tag.Type));
                ifd.AddRange(BigTiff ? U64(tagCount) : U32((uint)tagCount));
                if (data.Length <= ValueSize)
                {
                    ifd.AddRange(data);
                    ifd.AddRange(new byte[ValueSize - data.Length]);
                }
                else
                {
                    var location = page.LocationOverrides.TryGetValue(tag.Id, out var overriddenLocation)
                        ? overriddenLocation
                        : (ulong)external[(page, tag.Id)];
                    ifd.AddRange(BigTiff ? U64(location) : U32((uint)location));
                }
            }

            var next = page.NextOverride
                ?? (pageIndex + 1 < Pages.Count ? Pages[pageIndex + 1].Ifd : 0);
            ifd.AddRange(BigTiff ? U64((ulong)next) : U32((uint)next));
            Segments[page.Ifd] = ifd.ToArray();
            foreach (var tag in page.Tags)
            {
                var data = tagData[(page, tag.Id)];
                if (data.Length > ValueSize)
                    Segments[external[(page, tag.Id)]] = data;
            }
        }

        // Tiles.
        foreach (var page in Pages)
            for (var i = 0; i < page.Tiles.Length; i++)
                Segments[page.TileOffsets[i]] = page.Tiles[i];

        Length = LengthOverride ?? Segments.Max(kv => kv.Key + kv.Value.Length) + 64;
        return this;
    }

    public byte[] Read(long start, int count)
    {
        var output = new byte[count];
        var copied = 0;
        while (copied < count)
        {
            var position = start + copied;
            var segment = Segments.FirstOrDefault(kv =>
                kv.Key <= position && position < kv.Key + kv.Value.Length
            );
            int n;
            if (segment.Value is not null)
            {
                var index = (int)(position - segment.Key);
                n = Math.Min(count - copied, segment.Value.Length - index);
                Buffer.BlockCopy(segment.Value, index, output, copied, n);
            }
            else
            {
                n = Math.Min(count - copied, 4096);
            }

            copied += n;
        }

        return output;
    }
}

/// <summary>Serves a sparse fixture over bounded HTTP byte ranges.</summary>
internal sealed class SparseRangeHandler(SparseTiffFixture fixture, string mode = "") : HttpMessageHandler
{
    public readonly List<(long Start, long End)> Ranges = new();
    public int Requests => Ranges.Count;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken token
    )
    {
        token.ThrowIfCancellationRequested();
        var range =
            request.Headers.Range?.Ranges.Single() ?? throw new Exception("Missing Range header.");
        var start = range.From!.Value;
        var end = Math.Min(range.To!.Value, fixture.Length - 1);
        Ranges.Add((start, end));
        if (
            !request.Headers.AcceptEncoding.Any(e =>
                e.Value.Equals("identity", StringComparison.OrdinalIgnoreCase)
            )
        )
            throw new Exception("Encoded ranges requested.");
        if (mode == "refuse")
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Array.Empty<byte>()),
                }
            );
        if (start >= fixture.Length)
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
            );
        var payload = fixture.Read(start, (int)(end - start + 1));
        if (mode == "truncate")
            payload = payload[..^1];
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(payload),
        };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
            mode == "wrong" ? start + 1 : start,
            end,
            fixture.Length
        );
        response.Headers.ETag = new EntityTagHeaderValue(
            mode == "changed" && Requests > 1 ? "\"changed\"" : "\"fixture-v1\""
        );
        if (Requests > 1)
            Require(request.Headers.IfRange is not null, "Missing representation pin.");
        return Task.FromResult(response);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
