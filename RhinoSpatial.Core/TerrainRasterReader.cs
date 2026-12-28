using System;
using BitMiracle.LibTiff.Classic;

namespace RhinoSpatial.Core
{
    public static class TerrainRasterReader
    {
        private const long MaxDecodedElevationBytes = 256L * 1024 * 1024;
        private const int MaxDecodeBufferBytes = 32 * 1024 * 1024;
        private readonly record struct DecodeLayout(bool Tiled, int Width, int Height, int BufferSize);

        // Shared by the full and windowed reads so placement, NoData and
        // validation policy cannot diverge between the two paths.
        private sealed record SourceMetadata(
            int Width,
            int Height,
            int BitsPerSample,
            SampleFormat SampleFormat,
            DecodeLayout Layout,
            double? NoData,
            GeoReferencedRasterInfo? Geo);

        private static SourceMetadata ReadSourceMetadata(Tiff tiff, string filePath, string srsName, bool enforceFullRasterBudget = true)
        {
            var width = tiff.GetField(TiffTag.IMAGEWIDTH)[0].ToInt();
            var height = tiff.GetField(TiffTag.IMAGELENGTH)[0].ToInt();
            var samplesPerPixel = tiff.GetFieldDefaulted(TiffTag.SAMPLESPERPIXEL)[0].ToInt();
            var bitsPerSample = tiff.GetFieldDefaulted(TiffTag.BITSPERSAMPLE)[0].ToInt();
            var sampleFormatField = tiff.GetField(TiffTag.SAMPLEFORMAT);
            var sampleFormat = sampleFormatField is null || sampleFormatField.Length == 0
                ? SampleFormat.UINT
                : (SampleFormat)sampleFormatField[0].ToInt();

            if (samplesPerPixel != 1)
            {
                throw new InvalidOperationException("Terrain raster must have a single sample per pixel.");
            }

            if (width <= 0 || height <= 0)
                throw new InvalidDataException("Invalid terrain raster dimensions.");
            var sampleCount = (long)width * height;
            if (enforceFullRasterBudget && sampleCount > MaxDecodedElevationBytes / sizeof(float))
                throw new InvalidDataException("Terrain raster exceeds the 256 MiB elevation memory budget. Crop the source raster or request a smaller WCS/COG subset.");
            if (!((bitsPerSample is 8 or 16 or 32 && sampleFormat is SampleFormat.UINT or SampleFormat.INT) ||
                  (bitsPerSample is 32 or 64 && sampleFormat == SampleFormat.IEEEFP)))
                throw new InvalidDataException($"Unsupported terrain raster sample format: {bitsPerSample}-bit {sampleFormat}.");
            var layout = ReadDecodeLayout(tiff, width, bitsPerSample / 8);
            var noData = ReadNoDataValue(tiff);

            GeoReferencedRasterInfo? geo = null;
            try { geo = GeoTiffReader.ReadImageInfo(tiff, filePath, new FileInfo(filePath).Length, srsName, true); }
            catch (InvalidDataException) when (tiff.GetField(TiffTag.GEOTIFF_MODELPIXELSCALETAG) is null && tiff.GetField(TiffTag.GEOTIFF_MODELTRANSFORMATIONTAG) is null) { }

            return new SourceMetadata(width, height, bitsPerSample, sampleFormat, layout, noData, geo);
        }

        public static TerrainRasterData ReadRaster(string filePath, string coverageId, string srsName) =>
            ReadRaster(filePath, coverageId, srsName, CancellationToken.None);

        public static TerrainRasterData ReadRaster(string filePath, string coverageId, string srsName, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            TiffWarningSuppression.EnsureInstalled();
            using var tiff = Tiff.Open(filePath, "r");
            if (tiff is null)
            {
                throw new InvalidOperationException($"Failed to open GeoTIFF: {filePath}");
            }

            var metadata = ReadSourceMetadata(tiff, filePath, srsName);
            var width = metadata.Width;
            var height = metadata.Height;
            var bitsPerSample = metadata.BitsPerSample;
            var sampleFormat = metadata.SampleFormat;
            var layout = metadata.Layout;
            var geo = metadata.Geo;

            var elevations = new float[(int)((long)width * height)];
            var buffer = new byte[layout.BufferSize];
            if (layout.Tiled)
            {
                ReadTiledRaster(tiff, width, height, bitsPerSample, sampleFormat, layout, buffer, elevations, token);
            }
            else
            {
                ReadScanlineRaster(tiff, width, height, bitsPerSample, sampleFormat, buffer, elevations, token);
            }

            var origin = geo?.GeoTransform?.At(0.5, 0.5) ?? new Coordinate2D(0, 0);
            var offsetX = geo?.GeoTransform is { } gx ? new Coordinate2D(gx.A, gx.D) : new Coordinate2D(1, 0);
            var offsetY = geo?.GeoTransform is { } gy ? new Coordinate2D(gy.B, gy.E) : new Coordinate2D(0, -1);

            token.ThrowIfCancellationRequested();
            return new TerrainRasterData(
                coverageId,
                geo?.SrsName ?? srsName,
                width,
                height,
                origin,
                offsetX,
                offsetY,
                metadata.NoData,
                elevations)
            { GeoTransform = geo?.GeoTransform };
        }

        // Reads only the samples intersecting a source-coordinate window, plus
        // an optional border of samples around it for height sampling and
        // adjacent meshes. Returns null when the window does not overlap the
        // raster. Sample positions, spacing, NoData and the affine placement
        // match the full reader exactly for the same source positions.
        public static TerrainRasterData? ReadRasterWindow(
            string filePath,
            string coverageId,
            string srsName,
            BoundingBox2D window,
            int borderSamples,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            TiffWarningSuppression.EnsureInstalled();
            using var tiff = Tiff.Open(filePath, "r");
            if (tiff is null)
            {
                throw new InvalidOperationException($"Failed to open GeoTIFF: {filePath}");
            }

            var metadata = ReadSourceMetadata(tiff, filePath, srsName, enforceFullRasterBudget: false);
            var geo = metadata.Geo?.GeoTransform
                ?? throw new InvalidDataException("Windowed terrain reads require embedded georeferencing or a world file.");
            geo.Validate();
            if (borderSamples < 0)
                throw new ArgumentOutOfRangeException(nameof(borderSamples));

            // Pixel coordinates are corner-based; sample centers sit at +0.5.
            // Map all four window corners so rotated and sheared grids stay conservative.
            var corners = new[]
            {
                geo.Pixel(window.MinX, window.MinY), geo.Pixel(window.MinX, window.MaxY),
                geo.Pixel(window.MaxX, window.MinY), geo.Pixel(window.MaxX, window.MaxY)
            };
            var minPixelX = corners.Min(p => p.X);
            var maxPixelX = corners.Max(p => p.X);
            var minPixelY = corners.Min(p => p.Y);
            var maxPixelY = corners.Max(p => p.Y);
            if (maxPixelX <= 0 || minPixelX >= metadata.Width || maxPixelY <= 0 || minPixelY >= metadata.Height)
            {
                return null;
            }

            var x0 = Math.Clamp((int)Math.Floor(minPixelX) - borderSamples, 0, metadata.Width - 1);
            var x1 = Math.Clamp((int)Math.Ceiling(maxPixelX) + borderSamples, 0, metadata.Width - 1);
            var y0 = Math.Clamp((int)Math.Floor(minPixelY) - borderSamples, 0, metadata.Height - 1);
            var y1 = Math.Clamp((int)Math.Ceiling(maxPixelY) + borderSamples, 0, metadata.Height - 1);
            var windowWidth = x1 - x0 + 1;
            var windowHeight = y1 - y0 + 1;
            if ((long)windowWidth * windowHeight > MaxDecodedElevationBytes / sizeof(float))
                throw new InvalidDataException("Terrain window exceeds the 256 MiB elevation memory budget. Select a smaller area.");

            var elevations = new float[windowWidth * windowHeight];
            var buffer = new byte[metadata.Layout.BufferSize];
            if (metadata.Layout.Tiled)
            {
                ReadTiledWindow(tiff, metadata, x0, y0, x1, y1, buffer, elevations, windowWidth, token);
            }
            else
            {
                ReadScanlineWindow(tiff, metadata, x0, y0, x1, y1, buffer, elevations, windowWidth, token);
            }

            var corner = geo.At(x0, y0);
            token.ThrowIfCancellationRequested();
            return new TerrainRasterData(
                coverageId,
                metadata.Geo?.SrsName ?? srsName,
                windowWidth,
                windowHeight,
                geo.At(x0 + 0.5, y0 + 0.5),
                new Coordinate2D(geo.A, geo.D),
                new Coordinate2D(geo.B, geo.E),
                metadata.NoData,
                elevations)
            { GeoTransform = geo with { C = corner.X, F = corner.Y } };
        }

        // Reads exactly the samples a full read followed by
        // TerrainRasterMosaic.Crop would keep for the window. The crop indices
        // are computed from the original sample origin and dimensions with the
        // same arithmetic as the mosaic crop, and the returned origin and
        // affine coefficients are derived from those original indices, so the
        // result matches the full-read crop bit for bit. Returns null when the
        // window does not overlap the raster.
        public static TerrainRasterData? ReadRasterCrop(
            string filePath,
            string coverageId,
            string srsName,
            BoundingBox2D window,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            TiffWarningSuppression.EnsureInstalled();
            using var tiff = Tiff.Open(filePath, "r");
            if (tiff is null)
            {
                throw new InvalidOperationException($"Failed to open GeoTIFF: {filePath}");
            }

            var metadata = ReadSourceMetadata(tiff, filePath, srsName, enforceFullRasterBudget: false);
            var geo = metadata.Geo?.GeoTransform
                ?? throw new InvalidDataException("Windowed terrain reads require embedded georeferencing or a world file.");
            geo.Validate();

            // Full-read placement, identical to ReadRaster.
            var origin = geo.At(0.5, 0.5);
            var offsetX = new Coordinate2D(geo.A, geo.D);
            var offsetY = new Coordinate2D(geo.B, geo.E);
            TerrainRasterMosaic.ValidateGrid(metadata.Width, metadata.Height, offsetX, offsetY);

            // Non-overlap is rejected before any elevation decode, like the
            // general window reader; pixel coordinates are corner-based.
            var corners = new[]
            {
                geo.Pixel(window.MinX, window.MinY), geo.Pixel(window.MinX, window.MaxY),
                geo.Pixel(window.MaxX, window.MinY), geo.Pixel(window.MaxX, window.MaxY)
            };
            var minPixelX = corners.Min(p => p.X);
            var maxPixelX = corners.Max(p => p.X);
            var minPixelY = corners.Min(p => p.Y);
            var maxPixelY = corners.Max(p => p.Y);
            if (maxPixelX <= 0 || minPixelX >= metadata.Width || maxPixelY <= 0 || minPixelY >= metadata.Height)
            {
                return null;
            }

            var (x0, y0, x1, y1) = TerrainRasterMosaic.CropIndices(origin, offsetX.X, -offsetY.Y, metadata.Width, metadata.Height, window);
            var width = x1 - x0 + 1;
            var height = y1 - y0 + 1;
            TerrainRasterMosaic.ValidateCropSize(width, height);

            var elevations = new float[width * height];
            var buffer = new byte[metadata.Layout.BufferSize];
            if (metadata.Layout.Tiled)
            {
                ReadTiledWindow(tiff, metadata, x0, y0, x1, y1, buffer, elevations, width, token);
            }
            else
            {
                ReadScanlineWindow(tiff, metadata, x0, y0, x1, y1, buffer, elevations, width, token);
            }

            // Origin and affine coefficients come from the original indices with
            // the same expressions as the mosaic crop.
            var corner = geo.At(x0, y0);
            token.ThrowIfCancellationRequested();
            return new TerrainRasterData(
                coverageId,
                metadata.Geo?.SrsName ?? srsName,
                width,
                height,
                new Coordinate2D(origin.X + x0 * offsetX.X, origin.Y + y0 * offsetY.Y),
                offsetX,
                offsetY,
                metadata.NoData,
                elevations)
            { GeoTransform = geo with { C = corner.X, F = corner.Y } };
        }

        private static void ReadScanlineWindow(
            Tiff tiff,
            SourceMetadata metadata,
            int x0,
            int y0,
            int x1,
            int y1,
            byte[] buffer,
            float[] elevations,
            int windowWidth,
            CancellationToken token)
        {
            // Stripped codecs do not all support random row access, so rows are
            // decoded sequentially from the start like the full reader; only
            // the window rows are copied out. Tiled rasters skip whole blocks.
            for (var row = 0; row <= y1; row++)
            {
                token.ThrowIfCancellationRequested();
                if (!tiff.ReadScanline(buffer, row))
                    throw new InvalidDataException($"Incomplete terrain raster: failed to decode row {row + 1}. No terrain was returned.");
                if (row < y0)
                {
                    continue;
                }

                for (var col = x0; col <= x1; col++)
                {
                    if (col % 4096 == 0) token.ThrowIfCancellationRequested();
                    elevations[(row - y0) * windowWidth + (col - x0)] = ReadSample(buffer, col, metadata.BitsPerSample, metadata.SampleFormat);
                }
            }
        }

        private static void ReadTiledWindow(
            Tiff tiff,
            SourceMetadata metadata,
            int x0,
            int y0,
            int x1,
            int y1,
            byte[] buffer,
            float[] elevations,
            int windowWidth,
            CancellationToken token)
        {
            var layout = metadata.Layout;
            var tileWidth = layout.Width;
            var tileHeight = layout.Height;
            var tileSize = layout.BufferSize;
            var firstTileX = x0 / tileWidth * tileWidth;
            var firstTileY = y0 / tileHeight * tileHeight;

            for (var tileY = firstTileY; tileY <= y1; tileY += tileHeight)
            {
                for (var tileX = firstTileX; tileX <= x1; tileX += tileWidth)
                {
                    token.ThrowIfCancellationRequested();
                    var tile = tiff.ComputeTile(tileX, tileY, 0, 0);
                    var bytesRead = tiff.ReadEncodedTile(tile, buffer, 0, tileSize);
                    if (bytesRead != tileSize)
                    {
                        throw new InvalidDataException($"Incomplete terrain raster: tile {tile} decoded {bytesRead} of {tileSize} bytes. No terrain was returned.");
                    }

                    var readWidth = Math.Min(tileWidth, metadata.Width - tileX);
                    var readHeight = Math.Min(tileHeight, metadata.Height - tileY);
                    var copyX0 = Math.Max(x0, tileX);
                    var copyX1 = Math.Min(x1, tileX + readWidth - 1);
                    var copyY0 = Math.Max(y0, tileY);
                    var copyY1 = Math.Min(y1, tileY + readHeight - 1);
                    for (var row = copyY0; row <= copyY1; row++)
                    {
                        token.ThrowIfCancellationRequested();
                        var rowOffset = (row - tileY) * tileWidth;
                        for (var col = copyX0; col <= copyX1; col++)
                        {
                            elevations[(row - y0) * windowWidth + (col - x0)] = ReadSample(
                                buffer,
                                rowOffset + (col - tileX),
                                metadata.BitsPerSample,
                                metadata.SampleFormat);
                        }
                    }
                }
            }
        }

        private static DecodeLayout ReadDecodeLayout(Tiff tiff, int width, int bytesPerSample)
        {
            var tiled = tiff.IsTiled();
            var bufferWidth = tiled ? tiff.GetField(TiffTag.TILEWIDTH)[0].ToInt() : width;
            var bufferHeight = tiled ? tiff.GetField(TiffTag.TILELENGTH)[0].ToInt() : 1;
            if (bufferWidth <= 0 || bufferHeight <= 0)
                throw new InvalidDataException("Invalid terrain raster tile dimensions.");
            var samples = (long)bufferWidth * bufferHeight;
            if (samples > MaxDecodeBufferBytes / bytesPerSample)
                throw new InvalidDataException("Terrain raster row or tile exceeds the 32 MiB decode buffer budget.");
            var size = tiled ? tiff.TileSize() : tiff.ScanlineSize();
            if (size != samples * bytesPerSample)
                throw new InvalidDataException("Terrain raster decoded row or tile size disagrees with its sample layout.");
            return new DecodeLayout(tiled, bufferWidth, bufferHeight, size);
        }

        private static void ReadScanlineRaster(
            Tiff tiff,
            int width,
            int height,
            int bitsPerSample,
            SampleFormat sampleFormat,
            byte[] buffer,
            float[] elevations,
            CancellationToken token)
        {
            for (var row = 0; row < height; row++)
            {
                token.ThrowIfCancellationRequested();
                if (!tiff.ReadScanline(buffer, row))
                    throw new InvalidDataException($"Incomplete terrain raster: failed to decode row {row + 1}. No terrain was returned.");

                for (var col = 0; col < width; col++)
                {
                    if (col % 4096 == 0) token.ThrowIfCancellationRequested();
                    elevations[row * width + col] = ReadSample(buffer, col, bitsPerSample, sampleFormat);
                }
            }
        }

        private static void ReadTiledRaster(
            Tiff tiff,
            int width,
            int height,
            int bitsPerSample,
            SampleFormat sampleFormat,
            DecodeLayout layout,
            byte[] buffer,
            float[] elevations,
            CancellationToken token)
        {
            var tileWidth = layout.Width;
            var tileHeight = layout.Height;
            var tileSize = layout.BufferSize;

            for (var tileY = 0; tileY < height; tileY += tileHeight)
            {
                for (var tileX = 0; tileX < width; tileX += tileWidth)
                {
                    token.ThrowIfCancellationRequested();
                    var tile = tiff.ComputeTile(tileX, tileY, 0, 0);
                    var bytesRead = tiff.ReadEncodedTile(tile, buffer, 0, tileSize);
                    if (bytesRead != tileSize)
                    {
                        throw new InvalidDataException($"Incomplete terrain raster: tile {tile} decoded {bytesRead} of {tileSize} bytes. No terrain was returned.");
                    }

                    var readWidth = Math.Min(tileWidth, width - tileX);
                    var readHeight = Math.Min(tileHeight, height - tileY);
                    for (var localY = 0; localY < readHeight; localY++)
                    {
                        token.ThrowIfCancellationRequested();
                        var rowOffset = localY * tileWidth;
                        var targetRow = (tileY + localY) * width;
                        for (var localX = 0; localX < readWidth; localX++)
                        {
                            elevations[targetRow + tileX + localX] = ReadSample(
                                buffer,
                                rowOffset + localX,
                                bitsPerSample,
                                sampleFormat);
                        }
                    }
                }
            }
        }

        internal static float ReadSample(byte[] buffer, int sampleIndex, int bitsPerSample, SampleFormat sampleFormat)
        {
            if (bitsPerSample == 64 && sampleFormat == SampleFormat.IEEEFP)
            {
                return (float)BitConverter.ToDouble(buffer, sampleIndex * 8);
            }

            if (bitsPerSample == 32 && sampleFormat == SampleFormat.IEEEFP)
            {
                return BitConverter.ToSingle(buffer, sampleIndex * 4);
            }

            if (bitsPerSample == 32)
            {
                var offset = sampleIndex * 4;
                return sampleFormat == SampleFormat.UINT
                    ? BitConverter.ToUInt32(buffer, offset)
                    : BitConverter.ToInt32(buffer, offset);
            }

            if (bitsPerSample == 16)
            {
                var offset = sampleIndex * 2;
                return sampleFormat == SampleFormat.UINT
                    ? BitConverter.ToUInt16(buffer, offset)
                    : BitConverter.ToInt16(buffer, offset);
            }

            if (bitsPerSample == 8)
            {
                return sampleFormat == SampleFormat.INT
                    ? unchecked((sbyte)buffer[sampleIndex])
                    : buffer[sampleIndex];
            }

            throw new InvalidOperationException($"Unsupported terrain raster sample format: {bitsPerSample}-bit {sampleFormat}.");
        }

        internal static double? ReadNoDataValue(Tiff tiff)
        {
            var noDataField = tiff.GetField(TiffTag.GDAL_NODATA);
            if (noDataField is null || noDataField.Length == 0)
            {
                return null;
            }

            // Unknown ASCII TIFF tags expose a count followed by the value.
            var text = noDataField[^1].ToString().TrimEnd('\0');
            if (double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value))
            {
                return value;
            }

            throw new InvalidDataException("Invalid GeoTIFF NoData value.");
        }
    }
}
