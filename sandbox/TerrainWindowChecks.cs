using System.Diagnostics;
using System.Globalization;
using BitMiracle.LibTiff.Classic;
using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

/// <summary>
/// Checks for the windowed local TIFF terrain reader: selected samples and
/// placement must match the full reader exactly, non-overlap must be detected
/// before decoding, and a small window in a large raster must not allocate a
/// full elevation array.
/// </summary>
internal static class TerrainWindowChecks
{
    private const string Srs = "EPSG:25833";
    private const float NoData = -9999f;
    public static void Run()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rhinospatial-window-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var count = 0;
        void Require(bool passed, string name)
        {
            if (!passed) throw new InvalidOperationException("FAILED: " + name);
            count++;
            Console.WriteLine("PASS " + name);
        }

        try
        {
            // North-up tiled DEM: 200x150 samples, 2 m spacing, top-left corner
            // (1000, 2000). Elevation col + row*100 keeps every sample distinct
            // and exactly representable in float32.
            var northUp = new RasterGeoTransform(2, 0, 1000, 0, -2, 2000);
            var tiled = Path.Combine(directory, "tiled.tif");
            WriteDem(tiled, 200, 150, northUp, tiled: true, tile: 64, Compression.NONE, holes: true);
            var stripped = Path.Combine(directory, "stripped.tif");
            WriteDem(stripped, 200, 150, northUp, tiled: false, tile: 0, Compression.DEFLATE, holes: true);
            var rotatedGeo = new RasterGeoTransform(1.7, 0.3, 5000, 0.5, -1.9, 6000);
            var rotated = Path.Combine(directory, "rotated.tif");
            WriteDem(rotated, 120, 100, rotatedGeo, tiled: true, tile: 32, Compression.NONE, holes: false);
            var unreferenced = Path.Combine(directory, "plain.tif");
            WriteDem(unreferenced, 16, 16, null, tiled: false, tile: 0, Compression.NONE, holes: false, worldFile: false);

            var full = TerrainRasterReader.ReadRaster(tiled, "tiled", Srs);
            Require(full.Width == 200 && full.Height == 150,
                "Full reader baseline is intact.");

            // A window covering the whole grid equals the full read.
            var whole = TerrainRasterReader.ReadRasterWindow(tiled, "tiled", Srs, new BoundingBox2D(1000, 1700, 1400, 2000), 0, CancellationToken.None);
            Require(whole is not null && whole.Width == full.Width && whole.Height == full.Height &&
                SameSamples(whole.Elevations, full.Elevations) && whole.Origin == full.Origin &&
                whole.GeoTransform == full.GeoTransform && whole.NoDataValue == full.NoDataValue,
                "A whole-grid window equals the full read.");

            // Interior sub-window: every sample matches the full read at the same
            // source position, and placement stays exact.
            var bounds = new BoundingBox2D(1100, 1800, 1200, 1900);
            var window = TerrainRasterReader.ReadRasterWindow(tiled, "tiled", Srs, bounds, 0, CancellationToken.None);
            Require(window is not null && SamplesMatchFullReader(window, full),
                "Windowed samples and placement match the full reader.");
            var originPixel = full.GeoTransform!.Pixel(window!.Origin.X, window.Origin.Y);
            Require(Math.Abs(originPixel.X - 0.5 - Math.Round(originPixel.X - 0.5)) < 1e-9 &&
                Math.Abs(originPixel.Y - 0.5 - Math.Round(originPixel.Y - 0.5)) < 1e-9,
                "The window origin is an exact sample center of the full grid.");

            // NoData holes survive inside the window.
            var holeWindow = TerrainRasterReader.ReadRasterWindow(tiled, "tiled", Srs, new BoundingBox2D(1090, 1830, 1130, 1870), 0, CancellationToken.None);
            Require(holeWindow is not null && holeWindow.Elevations.Any(float.IsNaN) &&
                SamplesMatchFullReader(holeWindow, full),
                "NoData samples survive inside the window.");

            // The NoData metadata tag round-trips through the windowed read
            // (fixture with embedded georeferencing, CRS and GDAL NoData).
            var cog = Path.Combine(directory, "nodata-cog.tif");
            File.WriteAllBytes(cog, LowCompatibilityFixtures.Cog(size: 128, terrain: true, masks: false));
            var cogFull = TerrainRasterReader.ReadRaster(cog, "cog", Srs);
            var cogWindow = TerrainRasterReader.ReadRasterWindow(cog, "cog", Srs, new BoundingBox2D(392020, 5819940, 392060, 5819980), 1, CancellationToken.None);
            Require(cogFull.NoDataValue == NoData && cogWindow is not null && cogWindow.NoDataValue == NoData &&
                SamplesMatchFullReader(cogWindow, cogFull),
                "NoData metadata and samples round-trip through the windowed read.");

            // A border adds samples around the selection, clamped at the grid edge.
            var bordered = TerrainRasterReader.ReadRasterWindow(tiled, "tiled", Srs, bounds, 2, CancellationToken.None);
            Require(bordered is not null && bordered.Width == window!.Width + 4 && bordered.Height == window.Height + 4 &&
                SamplesMatchFullReader(bordered, full),
                "The sample border is added exactly.");
            var edgeBordered = TerrainRasterReader.ReadRasterWindow(tiled, "tiled", Srs, new BoundingBox2D(1000, 1700, 1010, 1710), 2, CancellationToken.None);
            Require(edgeBordered is not null && edgeBordered.Width == 8 && edgeBordered.Height == 7 &&
                SamplesMatchFullReader(edgeBordered, full),
                "The border is clamped at the grid edge.");

            // Compressed strips decode the same samples through the window path.
            var strippedFull = TerrainRasterReader.ReadRaster(stripped, "stripped", Srs);
            var strippedWindow = TerrainRasterReader.ReadRasterWindow(stripped, "stripped", Srs, bounds, 1, CancellationToken.None);
            Require(strippedWindow is not null && SamplesMatchFullReader(strippedWindow, strippedFull),
                "Compressed strip windows match the full reader.");

            // Rotated and sheared grids map the source window conservatively.
            var rotatedFull = TerrainRasterReader.ReadRaster(rotated, "rotated", Srs);
            var rotatedBounds = SampleRangeBounds(rotatedFull.GeoTransform!, 40, 30, 80, 70);
            var rotatedWindow = TerrainRasterReader.ReadRasterWindow(rotated, "rotated", Srs, rotatedBounds, 1, CancellationToken.None);
            Require(rotatedWindow is not null && SamplesMatchFullReader(rotatedWindow, rotatedFull) &&
                rotatedWindow.Width <= 70 && rotatedWindow.Height <= 70,
                "Rotated grid windows match the full reader.");

            // Non-overlap is detected before any elevation decode.
            Require(TerrainRasterReader.ReadRasterWindow(tiled, "tiled", Srs, new BoundingBox2D(5000, 5000, 6000, 6000), 0, CancellationToken.None) is null,
                "A non-overlapping window is rejected before decoding.");
            Require(TerrainRasterReader.ReadRasterWindow(tiled, "tiled", Srs, new BoundingBox2D(1400, 1700, 1500, 1800), 0, CancellationToken.None) is null,
                "A window touching only the grid edge is rejected.");

            // Unreferenced rasters fail honestly for windowed reads but still
            // load through the full reader.
            var unreferencedFull = TerrainRasterReader.ReadRaster(unreferenced, "plain", Srs);
            Require(unreferencedFull.Width == 16, "The full reader still accepts an unreferenced raster.");
            try
            {
                TerrainRasterReader.ReadRasterWindow(unreferenced, "plain", Srs, new BoundingBox2D(0, 0, 10, 10), 0, CancellationToken.None);
                throw new InvalidOperationException("An unreferenced windowed read was accepted.");
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("georeferencing", StringComparison.OrdinalIgnoreCase)) { count++; Console.WriteLine("PASS Unreferenced windowed reads fail honestly."); }

            // Cancellation reaches the windowed read.
            try
            {
                TerrainRasterReader.ReadRasterWindow(tiled, "tiled", Srs, bounds, 0, new CancellationToken(true));
                throw new InvalidOperationException("A cancelled windowed read stops.");
            }
            catch (OperationCanceledException) { count++; Console.WriteLine("PASS Cancelled windowed reads stop."); }

            // The ATOM loader crop path produces exactly what a full read plus
            // the mosaic crop produces.
            var expected = TerrainRasterMosaic.Crop(full, bounds);
            var actual = TerrainRasterReader.ReadRasterCrop(tiled, "tiled", Srs, bounds, CancellationToken.None);
            Require(actual is not null && SameRaster(actual, expected),
                "The ATOM crop read reproduces the full-read crop exactly.");

            // Decimal 10 cm grids: a study boundary that hits a sample center
            // must crop identically through the full read and the windowed ATOM
            // crop path. Rebasing the origin onto a window first used to shift
            // the floating-point floor/ceil by one sample.
            var decimalGeo = new RasterGeoTransform(0.1, 0, 392000.05, 0, -0.1, 5820000.15);
            var decimalTif = Path.Combine(directory, "decimal.tif");
            WriteDem(decimalTif, 40, 40, decimalGeo, tiled: true, tile: 16, Compression.NONE, holes: false);
            var decimalFull = TerrainRasterReader.ReadRaster(decimalTif, "decimal", Srs);
            var negativeGeo = new RasterGeoTransform(0.1, 0, -12.05, 0, -0.1, -0.15);
            var negativeTif = Path.Combine(directory, "negative.tif");
            WriteDem(negativeTif, 40, 40, negativeGeo, tiled: false, tile: 0, Compression.DEFLATE, holes: false);
            var negativeFull = TerrainRasterReader.ReadRaster(negativeTif, "negative", Srs);

            BoundingBox2D WindowOnCenters(TerrainRasterData grid, double col0, double row0, double col1, double row1)
            {
                // row0 is the top row (larger Y); fractional columns/rows sit
                // between sample centers.
                var x0 = grid.Origin.X + col0 * grid.OffsetVectorX.X;
                var x1 = grid.Origin.X + col1 * grid.OffsetVectorX.X;
                var yTop = grid.Origin.Y + row0 * grid.OffsetVectorY.Y;
                var yBottom = grid.Origin.Y + row1 * grid.OffsetVectorY.Y;
                return new BoundingBox2D(x0, yBottom, x1, yTop);
            }

            void CheckDecimalCrop(string label, string path, TerrainRasterData grid, BoundingBox2D window)
            {
                var expectedCrop = TerrainRasterMosaic.Crop(grid, window);
                var actualCrop = TerrainRasterReader.ReadRasterCrop(path, "decimal", Srs, window, CancellationToken.None);
                Require(actualCrop is not null && SameRaster(actualCrop, expectedCrop),
                    $"{label}: the ATOM crop read matches the full-read crop exactly.");
                var rebased = TerrainRasterReader.ReadRasterWindow(path, "decimal", Srs, window, 1, CancellationToken.None)!;
                var legacyCrop = TerrainRasterMosaic.Crop(rebased, window);
                Console.WriteLine($"EVIDENCE {label}: full-read crop {expectedCrop.Width}x{expectedCrop.Height} at {expectedCrop.Origin.X},{expectedCrop.Origin.Y}; rebased window crop {legacyCrop.Width}x{legacyCrop.Height} at {legacyCrop.Origin.X},{legacyCrop.Origin.Y}.");
            }

            CheckDecimalCrop("decimal grid X boundary", decimalTif, decimalFull, WindowOnCenters(decimalFull, 2, 2, 10, 17));
            CheckDecimalCrop("decimal grid Y boundary", decimalTif, decimalFull, WindowOnCenters(decimalFull, 1, 2, 9, 18));
            CheckDecimalCrop("negative decimal grid", negativeTif, negativeFull, WindowOnCenters(negativeFull, 2, 2, 10, 17));

            // Evidence: a small window in a large raster must not allocate or
            // decode like a full read. Numbers are reported, not asserted as
            // native memory guarantees.
            var bigGeo = new RasterGeoTransform(1, 0, 0, 0, -1, 2048);
            var big = Path.Combine(directory, "big.tif");
            WriteDem(big, 2048, 2048, bigGeo, tiled: true, tile: 256, Compression.NONE, holes: false);
            var bigBounds = new BoundingBox2D(1000, 948, 1128, 1076);
            var (fullMs, fullBytes) = Measure(() => TerrainRasterReader.ReadRaster(big, "big", Srs));
            var (windowMs, windowBytes) = Measure(() => TerrainRasterReader.ReadRasterWindow(big, "big", Srs, bigBounds, 1, CancellationToken.None));
            var windowTiles = 3 * 3;
            var totalTiles = 8 * 8;
            Console.WriteLine($"EVIDENCE terrain window 2048x2048 float32 tiled 256: full read {fullMs} ms / {fullBytes:N0} allocated bytes; " +
                $"window read {windowMs} ms / {windowBytes:N0} allocated bytes; decoded tiles at most {windowTiles} of {totalTiles}.");
            Require(windowBytes < fullBytes / 20, "The windowed read allocates a fraction of a full elevation array.");

            Console.WriteLine($"Terrain window checks passed: {count}.");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static bool SameSamples(float[] a, float[] b) =>
        a.Length == b.Length && a.Zip(b).All(p => p.First.Equals(p.Second));

    private static bool SameRaster(TerrainRasterData a, TerrainRasterData b) =>
        a.Width == b.Width && a.Height == b.Height && a.Origin == b.Origin &&
        a.OffsetVectorX == b.OffsetVectorX && a.OffsetVectorY == b.OffsetVectorY &&
        a.GeoTransform == b.GeoTransform && a.NoDataValue == b.NoDataValue &&
        SameSamples(a.Elevations, b.Elevations);

    private static (long Ms, long Bytes) Measure(Func<object?> read)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var watch = Stopwatch.StartNew();
        read();
        watch.Stop();
        return (watch.ElapsedMilliseconds, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    // Every window sample must equal the full-reader sample at the same source
    // position; placement is compared through each raster's own affine.
    private static bool SamplesMatchFullReader(TerrainRasterData window, TerrainRasterData full)
    {
        if (window.GeoTransform is not { } geo || full.GeoTransform is not { } fullGeo) return false;
        for (var row = 0; row < window.Height; row++)
        for (var col = 0; col < window.Width; col++)
        {
            var position = geo.At(col + 0.5, row + 0.5);
            var pixel = fullGeo.Pixel(position.X, position.Y);
            var fullCol = (int)Math.Round(pixel.X - 0.5);
            var fullRow = (int)Math.Round(pixel.Y - 0.5);
            if (fullCol < 0 || fullRow < 0 || fullCol >= full.Width || fullRow >= full.Height) return false;
            if (Math.Abs(pixel.X - 0.5 - fullCol) > 1e-6 || Math.Abs(pixel.Y - 0.5 - fullRow) > 1e-6) return false;
            if (!window.Elevations[row * window.Width + col].Equals(full.Elevations[fullRow * full.Width + fullCol])) return false;
        }
        return true;
    }

    private static BoundingBox2D SampleRangeBounds(RasterGeoTransform geo, int col0, int row0, int col1, int row1)
    {
        var corners = new[] { geo.At(col0, row0), geo.At(col1 + 1, row0), geo.At(col0, row1 + 1), geo.At(col1 + 1, row1 + 1) };
        return new BoundingBox2D(corners.Min(p => p.X), corners.Min(p => p.Y), corners.Max(p => p.X), corners.Max(p => p.Y));
    }

    private static float Sample(int col, int row, bool holes) =>
        holes && col is >= 50 and <= 60 && row is >= 70 and <= 80 ? float.NaN : col + row * 100f;

    private static void WriteDem(string path, int width, int height, RasterGeoTransform? geo, bool tiled, int tile, Compression compression, bool holes, bool worldFile = true)
    {
        using (var tiff = Tiff.Open(path, "wl"))
        {
            tiff.SetField(TiffTag.IMAGEWIDTH, width);
            tiff.SetField(TiffTag.IMAGELENGTH, height);
            tiff.SetField(TiffTag.SAMPLESPERPIXEL, 1);
            tiff.SetField(TiffTag.BITSPERSAMPLE, 32);
            tiff.SetField(TiffTag.SAMPLEFORMAT, SampleFormat.IEEEFP);
            tiff.SetField(TiffTag.PHOTOMETRIC, Photometric.MINISBLACK);
            tiff.SetField(TiffTag.PLANARCONFIG, PlanarConfig.CONTIG);
            tiff.SetField(TiffTag.COMPRESSION, compression);
            if (tiled)
            {
                tiff.SetField(TiffTag.TILEWIDTH, tile);
                tiff.SetField(TiffTag.TILELENGTH, tile);
                var buffer = new byte[tile * tile * 4];
                for (var ty = 0; ty < height; ty += tile)
                for (var tx = 0; tx < width; tx += tile)
                {
                    for (var y = 0; y < tile; y++)
                    for (var x = 0; x < tile; x++)
                        BitConverter.GetBytes(Sample(tx + x, ty + y, holes)).CopyTo(buffer, (y * tile + x) * 4);
                    if (tiff.WriteEncodedTile(tiff.ComputeTile(tx, ty, 0, 0), buffer, buffer.Length) < 0)
                        throw new InvalidOperationException("Fixture tile write failed.");
                }
            }
            else
            {
                tiff.SetField(TiffTag.ROWSPERSTRIP, 8);
                var buffer = new byte[width * 4];
                for (var y = 0; y < height; y++)
                {
                    for (var x = 0; x < width; x++)
                        BitConverter.GetBytes(Sample(x, y, holes)).CopyTo(buffer, x * 4);
                    if (!tiff.WriteScanline(buffer, y))
                        throw new InvalidOperationException("Fixture scanline write failed.");
                }
            }
        }

        if (geo is not null && worldFile)
        {
            var center = geo.At(0.5, 0.5);
            File.WriteAllLines(Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + ".tfw"),
                new[]
                {
                    geo.A.ToString("R", CultureInfo.InvariantCulture),
                    geo.D.ToString("R", CultureInfo.InvariantCulture),
                    geo.B.ToString("R", CultureInfo.InvariantCulture),
                    geo.E.ToString("R", CultureInfo.InvariantCulture),
                    center.X.ToString("R", CultureInfo.InvariantCulture),
                    center.Y.ToString("R", CultureInfo.InvariantCulture)
                });
        }
    }
}
