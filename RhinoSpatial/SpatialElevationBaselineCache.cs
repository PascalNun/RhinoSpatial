using System.Collections.Concurrent;
using RhinoSpatial.Core;

namespace RhinoSpatial
{
    internal static class SpatialElevationBaselineCache
    {
        // Outer key is the owning study (empty for contexts without one), so
        // identical selections in separate definitions never share a baseline.
        private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, double>> BaselinesByStudy = new();

        // Studies closed by document removal; an in-flight solve must not
        // re-establish their baselines after the caches were released.
        private static readonly ConcurrentDictionary<string, byte> ClosedStudies = new();

        // Serializes baseline writes against study close (same ordering as the
        // terrain cache: solve gate lock first, then this lock).
        private static readonly object SyncRoot = new();

        private static ConcurrentDictionary<string, double> StudyBaselines(SpatialContext2D spatialContext)
        {
            return BaselinesByStudy.GetOrAdd(spatialContext.StudyId ?? string.Empty, _ => new ConcurrentDictionary<string, double>());
        }

        public static double ResolveOrStore(SpatialContext2D spatialContext, double candidateBaseline)
        {
            return ResolveOrStore(spatialContext, candidateBaseline, out _);
        }

        public static double ResolveOrStore(
            SpatialContext2D spatialContext,
            double candidateBaseline,
            out bool storedCandidate)
        {
            storedCandidate = false;
            if (spatialContext.UseAbsoluteCoordinates)
            {
                return 0.0;
            }

            lock (SyncRoot)
            {
                if (ClosedStudies.ContainsKey(spatialContext.StudyId ?? string.Empty))
                {
                    return candidateBaseline;
                }

                var baselines = StudyBaselines(spatialContext);
                var contextKey = SpatialContextIdentity.CreateKey(spatialContext);
                if (baselines.TryGetValue(contextKey, out var existingBaseline))
                {
                    return existingBaseline;
                }

                if (baselines.TryAdd(contextKey, candidateBaseline))
                {
                    storedCandidate = true;
                    return candidateBaseline;
                }

                return baselines[contextKey];
            }
        }

        public static bool TryGet(SpatialContext2D spatialContext, out double elevationBaseline)
        {
            elevationBaseline = 0.0;

            if (spatialContext.UseAbsoluteCoordinates)
            {
                return false;
            }

            return BaselinesByStudy.TryGetValue(spatialContext.StudyId ?? string.Empty, out var baselines) &&
                baselines.TryGetValue(SpatialContextIdentity.CreateKey(spatialContext), out elevationBaseline);
        }

        internal static void Remove(SpatialContext2D spatialContext)
        {
            lock (SyncRoot)
            {
                if (BaselinesByStudy.TryGetValue(spatialContext.StudyId ?? string.Empty, out var baselines))
                {
                    baselines.TryRemove(SpatialContextIdentity.CreateKey(spatialContext), out _);
                }
            }
        }

        internal static void RemoveStudy(string studyId)
        {
            lock (SyncRoot)
            {
                BaselinesByStudy.TryRemove(studyId, out _);
            }
        }

        internal static void CloseStudy(string studyId)
        {
            lock (SyncRoot)
            {
                ClosedStudies[studyId] = 0;
                BaselinesByStudy.TryRemove(studyId, out _);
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
                foreach (var baselines in BaselinesByStudy.Values) count += baselines.Count;
                return count;
            }
        }
    }
}
