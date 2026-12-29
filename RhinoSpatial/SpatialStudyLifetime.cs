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
    /// The open-study registry is the single record of study lifetime: the caches
    /// keep no closed-study state of their own, so a closed identity is forgotten
    /// instead of retained.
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
        // never grows beyond the open documents. Registry removal happens before
        // the purge, both under the boundary, so a writer either completes before
        // the purge (and is purged) or sees the closed study and refuses.
        public static void CloseStudy(string studyId)
        {
            lock (Boundary)
            {
                OpenStudies.Remove(studyId);
                SpatialTerrainCache.RemoveStudy(studyId);
                SpatialElevationBaselineCache.RemoveStudy(studyId);
            }
        }

        // True when publications for this study are accepted. Contexts without a
        // study identity keep the legacy shared scope and are always open.
        // The registry is a plain HashSet: call only with Sync held.
        public static bool IsOpen(string? studyId)
        {
            return string.IsNullOrEmpty(studyId) || OpenStudies.Contains(studyId);
        }

        internal static int OpenStudyCount
        {
            get
            {
                lock (Boundary)
                {
                    return OpenStudies.Count;
                }
            }
        }
    }
}
