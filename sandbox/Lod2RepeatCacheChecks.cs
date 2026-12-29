using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

/// <summary>
/// Regression checks for the LoD2 local-source repeat cache. Source revisions
/// follow file replacement, the key pins selection, placement, elevation
/// baseline and conversion settings, a localized context can only look up while
/// its shared baseline exists, parse failures and oversized entries are never
/// retained, and a solve without publish authority cannot store over a newer
/// result.
/// </summary>
internal static class Lod2RepeatCacheChecks
{
    private const string Srs = "EPSG:25832";

    public static void Run()
    {
        var count = 0;
        void Require(bool passed, string name)
        {
            if (!passed) throw new InvalidOperationException(name);
            count++;
            Console.WriteLine("PASS " + name);
        }

        var bounds = new BoundingBox2D(1000.0, 5000.0, 1100.0, 5100.0);
        SpatialContext2D Context(string? studyId, bool absolute = false, double originX = 1000.0, double originY = 5000.0,
            Dictionary<string, BoundingBox2D>? boxes = null)
        {
            var placement = absolute
                ? bounds
                : new BoundingBox2D(bounds.MinX - originX, bounds.MinY - originY, bounds.MaxX - originX, bounds.MaxY - originY);
            return new SpatialContext2D(
                Srs,
                bounds,
                placement,
                null,
                new Coordinate2D(originX, originY),
                absolute,
                boxes ?? new Dictionary<string, BoundingBox2D> { [Srs] = bounds })
            { StudyId = studyId };
        }

        var root = Path.Combine(Path.GetTempPath(), "rhinospatial-lod2-repeat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var studyIds = new List<string>();
        try
        {
            // Source revisions follow replacement, not just the path.
            var fileA = Path.Combine(root, "a.gml");
            var fileB = Path.Combine(root, "b.gml");
            File.WriteAllText(fileA, "alpha");
            File.WriteAllText(fileB, "beta");
            var time1 = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            var time2 = time1.AddMinutes(1);
            File.SetLastWriteTimeUtc(fileA, time1);
            File.SetLastWriteTimeUtc(fileB, time1);

            string? Revision(params string[] paths) => Lod2RepeatKeys.CreateRevision(paths, CancellationToken.None);
            var first = Revision(fileA, fileB);
            Require(first == Revision(fileA, fileB), "An unchanged source keeps the same revision.");
            File.SetLastWriteTimeUtc(fileA, time2);
            Require(first != Revision(fileA, fileB), "A new write time changes the revision at equal length.");
            File.SetLastWriteTimeUtc(fileA, time1);
            File.AppendAllText(fileA, "x");
            Require(first != Revision(fileA, fileB), "A new length changes the revision at equal write time.");
            File.WriteAllText(fileA, "alpha");
            File.SetLastWriteTimeUtc(fileA, time1);
            Require(first == Revision(fileA, fileB), "Restoring content and write time restores the revision.");
            var fileC = Path.Combine(root, "c.gml");
            File.WriteAllText(fileC, "gamma");
            Require(first != Revision(fileA, fileB, fileC), "An added source file changes the revision.");
            Require(first == Revision(fileA, fileB), "A removed source file restores the revision.");
            Require(Revision(Path.Combine(root, "missing.gml")) is null, "An unreadable source yields no key instead of a guess.");

            // The key pins every input that changes the output.
            var context = Context("repeat-key-study");
            studyIds.Add(context.StudyId!);
            SpatialStudyLifetime.OpenStudy(context.StudyId!);
            var contextKey = Lod2RepeatKeys.CreateContextKey(context);
            Require(contextKey == Lod2RepeatKeys.CreateContextKey(Context("repeat-key-study")), "An identical context keeps the same key.");
            var otherBoxes = new Dictionary<string, BoundingBox2D> { [Srs] = bounds, ["EPSG:25833"] = new BoundingBox2D(0, 0, 10, 10) };
            var extended = Context("repeat-key-study", boxes: otherBoxes);
            Require(SpatialContextIdentity.CreateKey(extended) == SpatialContextIdentity.CreateKey(context) &&
                Lod2RepeatKeys.CreateContextKey(extended) != contextKey,
                "A bounding box for another SRS changes the repeat key although the study identity is unchanged.");
            Require(Lod2RepeatKeys.CreateContextKey(Context("repeat-key-study", originX: 2000.0)) != contextKey,
                "A changed placement origin changes the repeat key.");

            var revision = Revision(fileA, fileB)!;
            var baseKey = Lod2RepeatKeys.CreateBaseKey("citygml", "File", "layer", revision, contextKey);
            Require(baseKey == Lod2RepeatKeys.CreateBaseKey("citygml", "File", "layer", revision, contextKey),
                "Identical inputs produce the identical base key.");
            Require(baseKey != Lod2RepeatKeys.CreateBaseKey("citygml", "File", "other", revision, contextKey),
                "The layer name takes part in the key.");
            Require(baseKey != Lod2RepeatKeys.CreateBaseKey("cityjson", "File", "layer", revision, contextKey),
                "The source format takes part in the key.");
            Require(Lod2RepeatKeys.WithBaseline(baseKey, 40.0) != Lod2RepeatKeys.WithBaseline(baseKey, 41.0),
                "The effective elevation baseline takes part in the key.");

            // Only complete solves of fully parsed sources are eligible, and the
            // per-entry native Brep memory admission caps retention.
            Require(Lod2RepeatKeys.IsEligibleForReuse(error: false, failedFileCount: 0),
                "A complete solve of a fully parsed source is eligible for reuse.");
            Require(!Lod2RepeatKeys.IsEligibleForReuse(error: false, failedFileCount: 1),
                "A solve with a failed source file is never retained.");
            Require(!Lod2RepeatKeys.IsEligibleForReuse(error: true, failedFileCount: 0),
                "An error result is never retained.");
            Require(Lod2RepeatKeys.WithinMemoryAdmission(103024256),
                "The measured reference tile (103,024,256 bytes by MemoryEstimate) fits the admission limit.");
            Require(Lod2RepeatKeys.WithinMemoryAdmission(Lod2RepeatKeys.MaximumCachedBrepBytes),
                "An entry exactly at the 128 MiB limit is admitted.");
            Require(!Lod2RepeatKeys.WithinMemoryAdmission(Lod2RepeatKeys.MaximumCachedBrepBytes + 1),
                "An entry above the 128 MiB limit is refused.");
            Require(!Lod2RepeatKeys.WithinMemoryAdmission(-1),
                "A negative memory estimate is refused.");

            // A localized context can only look up while its baseline exists.
            var absolute = Context("repeat-abs-study", absolute: true);
            studyIds.Add(absolute.StudyId!);
            SpatialStudyLifetime.OpenStudy(absolute.StudyId!);
            Require(Lod2RepeatKeys.TryResolveLookupBaseline(absolute, out var absoluteBaseline) && absoluteBaseline == 0.0,
                "Absolute mode resolves a zero baseline without shared state.");
            var localized = Context("repeat-base-study");
            studyIds.Add(localized.StudyId!);
            SpatialStudyLifetime.OpenStudy(localized.StudyId!);
            Require(!Lod2RepeatKeys.TryResolveLookupBaseline(localized, out _),
                "A localized context without a stored baseline cannot look up yet.");
            SpatialElevationBaselineCache.ResolveOrStore(localized, 42.0);
            Require(Lod2RepeatKeys.TryResolveLookupBaseline(localized, out var stored) && stored == 42.0,
                "A stored shared baseline completes the lookup key.");
            SpatialStudyLifetime.CloseStudy(localized.StudyId!);
            studyIds.Remove(localized.StudyId!);
            Require(!Lod2RepeatKeys.TryResolveLookupBaseline(localized, out _),
                "A closed study cannot look up even a previously stored baseline.");

            // The slot stores one entry and refuses solves without publish authority.
            var slot = new RepeatCacheSlot<string>(new object());
            Require(slot.Store("k1", "first", publishAllowed: true, CancellationToken.None, out var replaced) && replaced is null,
                "The first store is accepted.");
            Require(slot.TryGet("k1", out var value) && value == "first", "A matching key returns the stored result.");
            Require(!slot.TryGet("k2", out _), "A different key misses.");
            Require(slot.Store("k2", "second", publishAllowed: true, CancellationToken.None, out replaced) && replaced == "first",
                "A newer store replaces the single bounded entry and returns the old value.");
            Require(!slot.TryGet("k1", out _) && slot.TryGet("k2", out value) && value == "second",
                "The replaced entry is gone.");
            Require(!slot.Store("k3", "stale", publishAllowed: false, CancellationToken.None, out _) &&
                slot.TryGet("k2", out value) && value == "second",
                "A solve without publish authority cannot displace the current entry.");
            Require(!slot.Store("k3", "cancelled", publishAllowed: true, new CancellationToken(true), out _) &&
                slot.TryGet("k2", out value) && value == "second",
                "A cancelled solve cannot store.");
            Require(slot.Clear() == "second" && !slot.TryGet("k2", out _), "Clear releases the entry.");

            Console.WriteLine($"LoD2 repeat cache checks passed: {count}.");
        }
        finally
        {
            foreach (var studyId in studyIds)
            {
                SpatialStudyLifetime.CloseStudy(studyId);
            }
            Directory.Delete(root, true);
        }
    }
}
