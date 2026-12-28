using System;
using System.Collections.Concurrent;
using RhinoSpatial.Core;

namespace RhinoSpatial
{
    internal static class SpatialTerrainCache
    {
        private sealed record Entry(
            string SourceSignature,
            string TerrainSrs,
            BoundingBox2D BoundingBox,
            TerrainRasterData Raster,
            double ElevationBase);

        // Outer key is the owning study (empty for contexts without one), so
        // identical selections in separate definitions never share a raster.
        private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, Entry>> EntriesByStudy = new();

        // Studies closed by document removal; an in-flight solve must not
        // repopulate their entries after the caches were released.
        private static readonly ConcurrentDictionary<string, byte> ClosedStudies = new();

        // Serializes store/evict against study close so a closing document
        // cannot be repopulated between the closed-check and the write.
        private static readonly object SyncRoot = new();

        private static ConcurrentDictionary<string, Entry> StudyEntries(SpatialContext2D spatialContext)
        {
            return EntriesByStudy.GetOrAdd(spatialContext.StudyId ?? string.Empty, _ => new ConcurrentDictionary<string, Entry>());
        }

        public static void Store(
            SpatialContext2D spatialContext,
            string sourceSignature,
            string terrainSrs,
            BoundingBox2D boundingBox,
            TerrainRasterData raster,
            double elevationBase)
        {
            lock (SyncRoot)
            {
                if (ClosedStudies.ContainsKey(spatialContext.StudyId ?? string.Empty)) return;
                var key = SpatialContextIdentity.CreateKey(spatialContext);
                StudyEntries(spatialContext)[key] = new Entry(sourceSignature, raster.GeoTransform is null ? terrainSrs : raster.SrsName, raster.GeoTransform?.Bounds(raster.Width,raster.Height) ?? boundingBox, raster, elevationBase);
            }
        }

        // Drops the entry when it was stored for a different source than the
        // current request. Comparing per entry (not per component) means
        // revisiting an earlier area after a survey switch cannot revive the
        // old survey's raster.
        public static void RemoveIfSourceChanged(SpatialContext2D spatialContext, string sourceSignature)
        {
            lock (SyncRoot)
            {
                if (EntriesByStudy.TryGetValue(spatialContext.StudyId ?? string.Empty, out var entries) &&
                    entries.TryGetValue(SpatialContextIdentity.CreateKey(spatialContext), out var entry) &&
                    !string.Equals(entry.SourceSignature, sourceSignature, StringComparison.Ordinal))
                {
                    entries.TryRemove(SpatialContextIdentity.CreateKey(spatialContext), out _);
                }
            }
        }

        public static void Remove(SpatialContext2D spatialContext)
        {
            lock (SyncRoot)
            {
                if (EntriesByStudy.TryGetValue(spatialContext.StudyId ?? string.Empty, out var entries))
                {
                    entries.TryRemove(SpatialContextIdentity.CreateKey(spatialContext), out _);
                }
            }
        }

        public static void RemoveStudy(string studyId)
        {
            lock (SyncRoot)
            {
                EntriesByStudy.TryRemove(studyId, out _);
            }
        }

        public static void CloseStudy(string studyId)
        {
            lock (SyncRoot)
            {
                ClosedStudies[studyId] = 0;
                EntriesByStudy.TryRemove(studyId, out _);
            }
        }

        internal static void ReopenStudy(string studyId)
        {
            lock (SyncRoot)
            {
                ClosedStudies.TryRemove(studyId, out _);
            }
        }

        internal static int StoredEntryCount
        {
            get
            {
                var count = 0;
                foreach (var entries in EntriesByStudy.Values) count += entries.Count;
                return count;
            }
        }

        internal delegate bool ElevationSampler(double x, double y, out double elevation);

        internal static ElevationSampler? CreatePlacedElevationSampler(SpatialContext2D context, string sourceSrs)
        {
            if (!EntriesByStudy.TryGetValue(context.StudyId ?? string.Empty, out var entries) ||
                !entries.TryGetValue(SpatialContextIdentity.CreateKey(context), out var entry) ||
                !SpatialReferenceTransform.TryCreateXYTransform(sourceSrs, entry.TerrainSrs, out var transform)) return null;
            return (double x, double y, out double elevation) =>
            {
                elevation = 0;
                if (!transform(x, y, out var terrainX, out var terrainY) || !TrySampleRaster(entry, terrainX, terrainY, out var raw)) return false;
                elevation = context.UseAbsoluteCoordinates ? raw : raw - entry.ElevationBase;
                return true;
            };
        }

        public static bool TrySamplePlacedElevation(SpatialContext2D context, string sourceSrs, double x, double y, out double elevation)
        {
            elevation = 0;
            var sample = CreatePlacedElevationSampler(context, sourceSrs);
            return sample is not null && sample(x, y, out elevation);
        }

        private static bool TrySampleRaster(Entry entry, double x, double y, out double elevation)
        {
            elevation = 0.0;

            var raster = entry.Raster;
            if (raster.Width < 2 || raster.Height < 2)
            {
                return false;
            }

            if (x < entry.BoundingBox.MinX || x > entry.BoundingBox.MaxX || y < entry.BoundingBox.MinY || y > entry.BoundingBox.MaxY)
            {
                return false;
            }

            var spanX = entry.BoundingBox.MaxX - entry.BoundingBox.MinX;
            var spanY = entry.BoundingBox.MaxY - entry.BoundingBox.MinY;
            if (spanX <= 0.0 || spanY <= 0.0)
            {
                return false;
            }

            var gridX = (x - entry.BoundingBox.MinX) / spanX * (raster.Width - 1);
            var gridY = (entry.BoundingBox.MaxY - y) / spanY * (raster.Height - 1);

            if (raster.GeoTransform is { } geo)
            {
                var pixel=geo.Pixel(x,y); gridX=pixel.X-0.5; gridY=pixel.Y-0.5;
                if(gridX<0 || gridY<0 || gridX>raster.Width-1 || gridY>raster.Height-1) return false;
            }

            var x0 = Math.Clamp((int)Math.Floor(gridX), 0, raster.Width - 1);
            var y0 = Math.Clamp((int)Math.Floor(gridY), 0, raster.Height - 1);
            var x1 = Math.Min(x0 + 1, raster.Width - 1);
            var y1 = Math.Min(y0 + 1, raster.Height - 1);

            var fx = Math.Clamp(gridX - x0, 0.0, 1.0);
            var fy = Math.Clamp(gridY - y0, 0.0, 1.0);

            var z00 = ReadRasterElevation(raster, x0, y0);
            var z10 = ReadRasterElevation(raster, x1, y0);
            var z01 = ReadRasterElevation(raster, x0, y1);
            var z11 = ReadRasterElevation(raster, x1, y1);

            if (!z00.HasValue || !z10.HasValue || !z01.HasValue || !z11.HasValue)
            {
                return false;
            }

            var top = Lerp(z00.Value, z10.Value, fx);
            var bottom = Lerp(z01.Value, z11.Value, fx);
            elevation = Lerp(top, bottom, fy);
            return true;
        }

        private static double? ReadRasterElevation(TerrainRasterData raster, int x, int y)
        {
            var index = y * raster.Width + x;
            if (index < 0 || index >= raster.Elevations.Length)
            {
                return null;
            }

            var elevation = raster.Elevations[index];
            if (TerrainMeshBuilder.IsNoData(raster, elevation))
            {
                return null;
            }

            return elevation;
        }

        private static double Lerp(double a, double b, double t)
        {
            return a + (b - a) * t;
        }
    }
}
