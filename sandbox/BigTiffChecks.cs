using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

/// <summary>
/// Bounded remote BigTIFF checks: sparse virtual fixtures with directories and
/// tiles above 4 GiB, both byte orders, masks and overviews, malicious counts,
/// truncation, mutation, cancellation and range refusal. Classic-TIFF coverage
/// is retained as controls.
/// </summary>
internal static class BigTiffChecks
{
    private const long GiB = 1L << 30;
    private static int _count;

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
        _count++;
    }

    private static async Task Check(string name, Func<Task> run)
    {
        await run();
        Console.WriteLine("PASS " + name);
    }

    private static Task Sync(Action action)
    {
        action();
        return Task.CompletedTask;
    }

    private static async Task Fails(Func<Task> action, string text = "")
    {
        try
        {
            await action();
        }
        catch (Exception ex)
            when (ex is InvalidDataException or InvalidOperationException or OperationCanceledException)
        {
            if (text.Length > 0)
                Require(
                    ex.Message.Contains(text, StringComparison.OrdinalIgnoreCase),
                    "Unexpected error: " + ex.Message
                );
            return;
        }

        throw new Exception("Invalid source was accepted.");
    }

    private static SparseTiffFixture.Page DemPage(int size, int flags = 0, bool geo = true)
    {
        var tiles = new List<byte[]>();
        for (var ty = 0; ty < size / 16; ty++)
        for (var tx = 0; tx < size / 16; tx++)
        {
            var values = new float[256];
            for (var ly = 0; ly < 16; ly++)
            for (var lx = 0; lx < 16; lx++)
            {
                var px = tx * 16 + lx;
                var py = ty * 16 + ly;
                values[ly * 16 + lx] = px == 3 && py == 3 ? -9999f : 100f + py * size + px;
            }

            tiles.Add(values.SelectMany(BitConverter.GetBytes).ToArray());
        }

        return new SparseTiffFixture.Page
        {
            Flags = flags,
            Width = size,
            Height = size,
            Channels = 1,
            Bits = 32,
            SampleFormat = 3,
            Photometric = 1,
            Tiles = tiles.ToArray(),
            Geo = geo,
            NoData = geo ? "-9999" : null,
        };
    }

    private static SparseTiffFixture.Page ImagePage(int size)
    {
        var tiles = new List<byte[]>();
        for (var ty = 0; ty < size / 16; ty++)
        for (var tx = 0; tx < size / 16; tx++)
        {
            var data = new byte[16 * 16 * 3];
            for (var ly = 0; ly < 16; ly++)
            for (var lx = 0; lx < 16; lx++)
            {
                var px = tx * 16 + lx;
                var py = ty * 16 + ly;
                var i = (ly * 16 + lx) * 3;
                data[i] = (byte)(px == 0 && py == 0 ? 10 : px == 10 && py == 10 ? 200 : px % 256);
                data[i + 1] = (byte)(px == 0 && py == 0 ? 20 : px == 10 && py == 10 ? 100 : py % 256);
                data[i + 2] = (byte)(px == 0 && py == 0 ? 30 : px == 10 && py == 10 ? 50 : (px + py) % 256);
            }

            tiles.Add(data);
        }

        return new SparseTiffFixture.Page
        {
            Width = size,
            Height = size,
            Channels = 3,
            Bits = 8,
            SampleFormat = 1,
            Photometric = 2,
            Tiles = tiles.ToArray(),
        };
    }

    private static SparseTiffFixture.Page MaskPage(int size)
    {
        var tiles = new List<byte[]>();
        for (var ty = 0; ty < size / 16; ty++)
        for (var tx = 0; tx < size / 16; tx++)
        {
            var data = new byte[256];
            for (var ly = 0; ly < 16; ly++)
            for (var lx = 0; lx < 16; lx++)
            {
                var px = tx * 16 + lx;
                var py = ty * 16 + ly;
                data[ly * 16 + lx] = (px == 10 && py == 10) || (px == 3 && py == 3) ? (byte)0 : (byte)255;
            }

            tiles.Add(data);
        }

        return new SparseTiffFixture.Page
        {
            Flags = 4,
            Width = size,
            Height = size,
            Channels = 1,
            Bits = 8,
            SampleFormat = 1,
            Photometric = 4,
            Tiles = tiles.ToArray(),
            Geo = false,
        };
    }

    public static async Task RunAsync()
    {
        _count = 0;
        var context = Lod2AtomChecks.Context(
            "EPSG:25833",
            new BoundingBox2D(392000, 5819968, 392032, 5820000)
        );
        var smallContext = Lod2AtomChecks.Context(
            "EPSG:25833",
            new BoundingBox2D(392000, 5819984, 392016, 5820000)
        );
        var url = $"https://fixture.test/bigtiff-{Guid.NewGuid():N}.tif";

        await Check(
            "BigTIFF DEM directories and tiles above 4 GiB read bounded ranges",
            async () =>
            {
                var overview = DemPage(16, flags: 1, geo: false);
                overview.IfdOverride = 4 * GiB + 8192;
                var fixture = new SparseTiffFixture
                {
                    BigTiff = true,
                    TileBase = 4 * GiB + 65536,
                    Pages = { DemPage(32), overview },
                }.Build();
                var rangeHandler = new SparseRangeHandler(fixture);
                using var client = new HttpClient(rangeHandler);
                var result = await new CogReader(client).ReadTerrainAsync(url, context);
                Require(
                    result.Raster.Width == 32 && result.Raster.Height == 32,
                    "BigTIFF DEM window not selected."
                );
                Require(result.Raster.SrsName == "EPSG:25833", "BigTIFF DEM CRS changed.");
                Require(
                    Math.Abs(result.Raster.Elevations[0] - 100f) < 1e-6,
                    "BigTIFF DEM first elevation changed."
                );
                Require(
                    Math.Abs(result.Raster.Elevations[3 * 32 + 3] - -9999f) < 1e-6
                        && result.Raster.NoDataValue == -9999,
                    "BigTIFF DEM NoData changed."
                );
                Require(
                    rangeHandler.Ranges.Any(r => r.Start >= 4 * GiB),
                    "BigTIFF read never touched offsets above 4 GiB."
                );
                Require(
                    rangeHandler.Ranges.Any(r => r.Start == 4 * GiB),
                    "BigTIFF overview directory above 4 GiB was not visited."
                );
                Require(
                    result.TransferredBytes < 1024 * 1024 && rangeHandler.Requests <= 32,
                    $"BigTIFF read was not bounded: {result.TransferredBytes} bytes, {rangeHandler.Requests} requests."
                );
            }
        );

        await Check(
            "BigTIFF imagery and internal mask above 4 GiB keep pixels and alpha",
            async () =>
            {
                var fixture = new SparseTiffFixture
                {
                    BigTiff = true,
                    TileBase = 4 * GiB + 131072,
                    Pages = { ImagePage(32), MaskPage(32) },
                }.Build();
                var rangeHandler = new SparseRangeHandler(fixture);
                using var client = new HttpClient(rangeHandler);
                var result = await new CogReader(client).ReadImageAsync(
                    $"https://fixture.test/bigtiff-image-{Guid.NewGuid():N}.tif",
                    context
                );
                var image = result.Image;
                Require(image.Width == 32 && image.Height == 32, "BigTIFF image window changed.");
                var decoded = RasterImageCodec.DecodeRgba(
                    File.ReadAllBytes(image.LocalFilePath),
                    image.Width,
                    image.Height
                );
                Require(
                    decoded[0] == 10 && decoded[1] == 20 && decoded[2] == 30,
                    "BigTIFF image pixel orientation changed."
                );
                Require(
                    decoded[(10 * 32 + 10) * 4] == 200
                        && decoded[(10 * 32 + 10) * 4 + 1] == 100
                        && decoded[(10 * 32 + 10) * 4 + 2] == 50,
                    "BigTIFF image pixel values changed."
                );
                Require(
                    decoded[(10 * 32 + 10) * 4 + 3] == 0 && decoded[(20 * 32 + 20) * 4 + 3] == 255,
                    "BigTIFF internal mask lost."
                );
                Require(
                    rangeHandler.Ranges.Any(r => r.Start >= 4 * GiB),
                    "BigTIFF image read never touched offsets above 4 GiB."
                );
            }
        );

        await Check(
            "BigTIFF terrain mask above 4 GiB leaves missing elevations open",
            async () =>
            {
                var fixture = new SparseTiffFixture
                {
                    BigTiff = true,
                    TileBase = 4 * GiB + 196608,
                    Pages = { DemPage(16), MaskPage(16) },
                }.Build();
                using var client = new HttpClient(new SparseRangeHandler(fixture));
                var result = await new CogReader(client).ReadTerrainAsync(url, smallContext);
                Require(
                    float.IsNaN(result.Raster.Elevations[10 * 16 + 10]),
                    "BigTIFF terrain mask did not open the masked elevation."
                );
                Require(
                    Math.Abs(result.Raster.Elevations[0] - 100f) < 1e-6,
                    "BigTIFF terrain mask changed visible elevations."
                );
            }
        );

        await Check(
            "Big-endian BigTIFF is rejected with a named diagnostic",
            () =>
                Fails(
                    () =>
                    {
                        var fixture = new SparseTiffFixture
                        {
                            BigTiff = true,
                            LittleEndian = false,
                            Pages = { DemPage(16) },
                        }.Build();
                        using var client = new HttpClient(new SparseRangeHandler(fixture));
                        return new CogReader(client).ReadMetadataAsync(url);
                    },
                    "Big-endian BigTIFF"
                )
        );

        await Check(
            "Big-endian classic TIFF control still reads metadata",
            async () =>
            {
                var fixture = new SparseTiffFixture
                {
                    BigTiff = false,
                    LittleEndian = false,
                    Pages = { DemPage(16) },
                }.Build();
                using var client = new HttpClient(new SparseRangeHandler(fixture));
                var metadata = await new CogReader(client).ReadMetadataAsync(url);
                Require(
                    metadata.SrsName == "EPSG:25833" && metadata.Width == 16,
                    "Big-endian classic control changed."
                );
            }
        );

        await Check(
            "Little-endian classic TIFF control still reads terrain",
            async () =>
            {
                var fixture = new SparseTiffFixture
                {
                    BigTiff = false,
                    Pages = { DemPage(16) },
                }.Build();
                using var client = new HttpClient(new SparseRangeHandler(fixture));
                var result = await new CogReader(client).ReadTerrainAsync(url, smallContext);
                Require(
                    result.Raster.Width == 16
                        && Math.Abs(result.Raster.Elevations[0] - 100f) < 1e-6
                        && Math.Abs(result.Raster.Elevations[3 * 16 + 3] - -9999f) < 1e-6,
                    "Little-endian classic control changed."
                );
            }
        );

        await Check(
            "BigTIFF malicious directory and field counts fail before allocation",
            async () =>
            {
                var hugeCount = new SparseTiffFixture
                {
                    BigTiff = true,
                    Pages = { new SparseTiffFixture.Page { CountOverride = 1UL << 40 } },
                }.Build();
                using (var client = new HttpClient(new SparseRangeHandler(hugeCount)))
                    await Fails(
                        () => new CogReader(client).ReadMetadataAsync(url),
                        "1024 tags"
                    );

                var hugeField = DemPage(16);
                hugeField.CountOverrides[324] = 1UL << 40;
                var fieldFixture = new SparseTiffFixture
                {
                    BigTiff = true,
                    Pages = { hugeField },
                }.Build();
                using (var client = new HttpClient(new SparseRangeHandler(fieldFixture)))
                    await Fails(
                        () => new CogReader(client).ReadMetadataAsync(url),
                        "field allocation budget"
                    );

                var outsideField = DemPage(16);
                outsideField.LocationOverrides[33550] = 1UL << 40;
                var outsideFixture = new SparseTiffFixture
                {
                    BigTiff = true,
                    Pages = { outsideField },
                }.Build();
                using (var client = new HttpClient(new SparseRangeHandler(outsideFixture)))
                    await Fails(
                        () => new CogReader(client).ReadMetadataAsync(url),
                        "outside the remote file"
                    );
            }
        );

        await Check(
            "BigTIFF directory cycles, truncation, mutation, cancellation and range refusal fail honestly",
            async () =>
            {
                var cycle = DemPage(16);
                cycle.NextOverride = 16;
                var cycleFixture = new SparseTiffFixture
                {
                    BigTiff = true,
                    Pages = { cycle },
                }.Build();
                using (var client = new HttpClient(new SparseRangeHandler(cycleFixture)))
                    await Fails(
                        () => new CogReader(client).ReadTerrainAsync(url, smallContext),
                        "Cyclic"
                    );

                var truncated = new SparseTiffFixture
                {
                    BigTiff = true,
                    LengthOverride = 24,
                    Pages = { DemPage(16) },
                }.Build();
                using (var client = new HttpClient(new SparseRangeHandler(truncated)))
                    await Fails(() => new CogReader(client).ReadMetadataAsync(url), "Truncated");

                var mutated = new SparseTiffFixture
                {
                    BigTiff = true,
                    TileBase = 4 * GiB + 65536,
                    Pages = { DemPage(32) },
                }.Build();
                using (var client = new HttpClient(new SparseRangeHandler(mutated, "changed")))
                    await Fails(
                        () => new CogReader(client).ReadTerrainAsync(url, context),
                        "changed during reading"
                    );

                var refused = new SparseTiffFixture
                {
                    BigTiff = true,
                    Pages = { DemPage(16) },
                }.Build();
                using (var client = new HttpClient(new SparseRangeHandler(refused, "refuse")))
                    await Fails(() => new CogReader(client).ReadMetadataAsync(url), "206");

                var cancellable = new SparseTiffFixture
                {
                    BigTiff = true,
                    TileBase = 4 * GiB + 65536,
                    Pages = { DemPage(32) },
                }.Build();
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                using (var client = new HttpClient(new SparseRangeHandler(cancellable)))
                {
                    var cancelled = false;
                    try
                    {
                        await new CogReader(client).ReadTerrainAsync(url, context, cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled = true;
                    }

                    Require(cancelled, "BigTIFF read ignored cancellation.");
                }
            }
        );

        await Check(
            "BigTIFF header-only reference reads no tile ranges",
            async () =>
            {
                var fixture = new SparseTiffFixture
                {
                    BigTiff = true,
                    TileBase = 4 * GiB + 65536,
                    Pages = { DemPage(32) },
                }.Build();
                var rangeHandler = new SparseRangeHandler(fixture);
                using var client = new HttpClient(rangeHandler);
                var metadata = await new CogReader(client).ReadMetadataAsync(url);
                Require(
                    metadata.SrsName == "EPSG:25833"
                        && metadata.BoundingBox
                            == new BoundingBox2D(392000, 5819968, 392032, 5820000),
                    "BigTIFF reference extent changed."
                );
                var tileRanges = fixture.Pages.SelectMany(p => p.TileOffsets).ToArray();
                Require(
                    rangeHandler.Ranges.All(r =>
                        tileRanges.All(t => r.End < t || r.Start >= t + 65536)
                    ),
                    "BigTIFF reference fetched tile ranges."
                );
            }
        );

        Console.WriteLine($"Remote BigTIFF checks passed: {_count}.");
    }
}
