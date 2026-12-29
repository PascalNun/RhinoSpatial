using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using RhinoSpatial.Core;

namespace RhinoSpatial
{
    /// <summary>
    /// One bounded repeat-cache slot per component. The caller serializes the
    /// authority checks (open study, current solve generation) under
    /// SpatialStudyLifetime.Sync before calling Store and passes the outcome as
    /// publishAllowed; the slot itself only ever takes its own lock, so the lock
    /// order stays study boundary → slot lock everywhere and long Brep copies
    /// never block process-wide cache users. A refused store leaves the previous
    /// entry untouched, and replaced values are returned so the caller can
    /// release them outside any lock.
    /// </summary>
    internal sealed class RepeatCacheSlot<T> where T : class
    {
        private sealed class Entry
        {
            public Entry(string key, T value)
            {
                Key = key;
                Value = value;
            }

            public string Key { get; }

            public T Value { get; }
        }

        private readonly object _sync;
        private Entry? _entry;

        public RepeatCacheSlot(object sync)
        {
            _sync = sync;
        }

        public bool TryGet(string key, out T? value)
        {
            lock (_sync)
            {
                if (_entry is not null && string.Equals(_entry.Key, key, StringComparison.Ordinal))
                {
                    value = _entry.Value;
                    return true;
                }

                value = null;
                return false;
            }
        }

        public bool Store(string key, T value, bool publishAllowed, CancellationToken token, out T? replaced)
        {
            lock (_sync)
            {
                replaced = null;
                if (!publishAllowed || token.IsCancellationRequested)
                {
                    return false;
                }

                replaced = _entry?.Value;
                _entry = new Entry(key, value);
                return true;
            }
        }

        public T? Clear()
        {
            lock (_sync)
            {
                var removed = _entry?.Value;
                _entry = null;
                return removed;
            }
        }
    }

    /// <summary>
    /// Key parts and admission rules for the LoD2 local-source repeat cache. The
    /// key pins the source revision, the resolved selection and placement, the
    /// effective elevation baseline and every conversion setting that changes
    /// the output, so a hit is served only when a fresh solve would reproduce
    /// the same geometry and diagnostics.
    /// </summary>
    internal static class Lod2RepeatKeys
    {
        // Per entry, like OsmPlanCache. The measured reference tile sums to
        // 103,024,256 bytes (~98.3 MiB) of native Brep memory by MemoryEstimate,
        // so 128 MiB admits it with headroom while capping retention per
        // component. Grasshopper overhead and temporary output copies are
        // excluded from this native Brep memory.
        internal const long MaximumCachedBrepBytes = 128L * 1024 * 1024;

        internal static bool WithinMemoryAdmission(long estimatedBrepBytes)
        {
            return estimatedBrepBytes >= 0 && estimatedBrepBytes <= MaximumCachedBrepBytes;
        }

        // Only complete solves of fully parsed sources are eligible: a parse
        // failure or dropped source file must never be retained. Deterministic
        // conversion diagnostics (failed faces, open parts) on valid sources
        // stay eligible and are reused with their warning details.
        internal static bool IsEligibleForReuse(bool error, int failedFileCount)
        {
            return !error && failedFileCount == 0;
        }

        public static string FileStamp(string path, long length, long lastWriteTimeUtcTicks)
        {
            return $"{path.Length}:{path}|{length}|{lastWriteTimeUtcTicks}";
        }

        // Length and write time pin a local file's content for this cache. The
        // precise limitation: a replacement that preserves the file's exact byte
        // length and its last-write time (to the filesystem's timestamp
        // granularity) is not detected; ordinary edits, downloads and restores
        // change at least one. The component additionally re-stamps the revision
        // after the solve and refuses to store when it changed mid-solve.
        public static string? CreateRevision(IEnumerable<string> filePaths, CancellationToken token)
        {
            try
            {
                var stamps = new List<string>();
                foreach (var path in filePaths)
                {
                    token.ThrowIfCancellationRequested();
                    var info = new FileInfo(path);
                    stamps.Add(FileStamp(path, info.Length, info.LastWriteTimeUtc.Ticks));
                }

                return string.Join(";", stamps);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return null;
            }
        }

        // SpatialContextIdentity covers the resolved selection and placement;
        // the LoD2 selection also resolves request bounds from the source SRS
        // entry, so every SRS box takes part in the key.
        public static string CreateContextKey(SpatialContext2D context)
        {
            string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
            var boxes = context.BoundingBoxesBySrs
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{pair.Key.Length}:{pair.Key}={Number(pair.Value.MinX)},{Number(pair.Value.MinY)},{Number(pair.Value.MaxX)},{Number(pair.Value.MaxY)}");
            return string.Join("|", new[] { SpatialContextIdentity.CreateKey(context) }.Concat(boxes));
        }

        public static string CreateBaseKey(
            string discriminator,
            string sourceKind,
            string? layerName,
            string sourceRevision,
            string contextKey)
        {
            var layer = layerName ?? string.Empty;
            return string.Join("|", "lod2-repeat-v2", discriminator, sourceKind,
                $"{layer.Length}:{layer}", sourceRevision, contextKey);
        }

        public static string WithBaseline(string baseKey, double elevationBaseline)
        {
            return baseKey + "|baseline=" + elevationBaseline.ToString("R", CultureInfo.InvariantCulture);
        }

        // A localized context can only reuse a stored result while its study is
        // open and the shared elevation baseline exists: the first solve must
        // run once to establish that baseline for the other loaders.
        public static bool TryResolveLookupBaseline(SpatialContext2D context, out double elevationBaseline)
        {
            elevationBaseline = 0.0;
            if (context.UseAbsoluteCoordinates)
            {
                return true;
            }

            lock (SpatialStudyLifetime.Sync)
            {
                return SpatialStudyLifetime.IsOpen(context.StudyId) &&
                    SpatialElevationBaselineCache.TryGet(context, out elevationBaseline);
            }
        }
    }
}
