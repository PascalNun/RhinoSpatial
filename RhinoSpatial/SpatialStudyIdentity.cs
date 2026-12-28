using System;
using System.Runtime.CompilerServices;
using Grasshopper.Kernel;

namespace RhinoSpatial
{
    /// <summary>
    /// Gives each open Grasshopper document one runtime study identity. Context
    /// caches scope their entries by this identity so two definitions covering
    /// the same site stay independent, and releases the entries when the
    /// document closes.
    /// </summary>
    internal static class SpatialStudyIdentity
    {
        private sealed class StudyHolder
        {
            public string Id { get; } = Guid.NewGuid().ToString("N");
        }

        private static readonly ConditionalWeakTable<GH_Document, StudyHolder> Holders = new();
        private static readonly object SubscribeLock = new();
        private static bool _subscribed;

        public static string? ForDocument(GH_Document? document)
        {
            if (document is null)
            {
                return null;
            }

            SubscribeOnce();
            var id = Holders.GetValue(document, _ => new StudyHolder()).Id;
            SpatialStudyLifetime.OpenStudy(id);
            return id;
        }

        private static void SubscribeOnce()
        {
            lock (SubscribeLock)
            {
                if (_subscribed)
                {
                    return;
                }

                Grasshopper.Instances.DocumentServer.DocumentRemoved += OnDocumentRemoved;
                _subscribed = true;
            }
        }

        private static void OnDocumentRemoved(GH_DocumentServer sender, GH_Document document)
        {
            if (!Holders.TryGetValue(document, out var holder))
            {
                return;
            }

            Holders.Remove(document);
            SpatialStudyLifetime.CloseStudy(holder.Id);
        }
    }
}
