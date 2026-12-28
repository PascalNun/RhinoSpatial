using System;
using System.Collections.Generic;

namespace RhinoSpatial
{
    /// <summary>
    /// One synchronization boundary for study lifecycle and cache publication.
    /// Study registration, cache mutations and solve generation changes all pass
    /// through this lock, so a superseded solve or a closed document cannot
    /// mutate the shared caches after its authority ended. Sampling reads stay
    /// lock-free; only mutations take the boundary, and never across a mesh build.
    /// </summary>
    internal static class SpatialStudyLifetime
    {
        private static readonly object Boundary = new();
        private static readonly HashSet<string> OpenStudies = new(StringComparer.Ordinal);

        internal static object Sync => Boundary;

        // The owning document received this study identity; its caches accept publications.
        public static void OpenStudy(string studyId)
        {
            lock (Boundary)
            {
                OpenStudies.Add(studyId);
            }
        }

        // The owning document was removed. Late publications are rejected and the
        // study's entries are released; the identity is forgotten, so the registry
        // never grows beyond the open documents.
        public static void CloseStudy(string studyId)
        {
            lock (Boundary)
            {
                OpenStudies.Remove(studyId);
                SpatialTerrainCache.CloseStudy(studyId);
                SpatialElevationBaselineCache.CloseStudy(studyId);
            }
        }

        // True when publications for this study are accepted. Contexts without a
        // study identity keep the legacy shared scope and are always open.
        // Call with Sync held when the result guards a mutation.
        public static bool IsOpen(string? studyId)
        {
            return string.IsNullOrEmpty(studyId) || OpenStudies.Contains(studyId);
        }
    }
}
