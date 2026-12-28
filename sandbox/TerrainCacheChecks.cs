using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

/// <summary>
/// Regression checks for the shared terrain raster and elevation baseline
/// caches. Two open definitions can cover the same site with different terrain
/// sources; their cache entries must stay independent in both load orders, a
/// failed survey replacement must not leave the old raster sampleable, and
/// closing a study must release its entries.
/// </summary>
internal static class TerrainCacheChecks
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

        SpatialContext2D Context(string? studyId, bool absolute = false, double originX = 1000.0, double originY = 5000.0)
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
                new Dictionary<string, BoundingBox2D> { [Srs] = bounds })
            { StudyId = studyId };
        }

        TerrainRasterData Raster(float elevation) => new(
            "test",
            Srs,
            2,
            2,
            new Coordinate2D(bounds.MinX, bounds.MinY),
            new Coordinate2D(1.0, 0.0),
            new Coordinate2D(0.0, 1.0),
            null,
            new[] { elevation, elevation, elevation, elevation });

        bool Sample(SpatialContext2D context, out double elevation) =>
            SpatialTerrainCache.TrySamplePlacedElevation(context, Srs, 1050.0, 5050.0, out elevation);

        // Two studies covering the same site with different surveys, both load orders.
        foreach (var firstIsA in new[] { true, false })
        {
            var studyA = Context("order-" + firstIsA + "-a");
            var studyB = Context("order-" + firstIsA + "-b");
            SpatialTerrainCache.RemoveStudy(studyA.StudyId!);
            SpatialTerrainCache.RemoveStudy(studyB.StudyId!);
            if (firstIsA)
            {
                SpatialTerrainCache.Store(studyA, Srs, bounds, Raster(100f), 40.0);
                SpatialTerrainCache.Store(studyB, Srs, bounds, Raster(200f), 70.0);
            }
            else
            {
                SpatialTerrainCache.Store(studyB, Srs, bounds, Raster(200f), 70.0);
                SpatialTerrainCache.Store(studyA, Srs, bounds, Raster(100f), 40.0);
            }
            Require(Sample(studyA, out var elevationA) && Math.Abs(elevationA - 60.0) < 1e-9,
                $"Study A samples its own survey (load order A-first={firstIsA}).");
            Require(Sample(studyB, out var elevationB) && Math.Abs(elevationB - 130.0) < 1e-9,
                $"Study B samples its own survey (load order A-first={firstIsA}).");
            SpatialTerrainCache.RemoveStudy(studyA.StudyId!);
            SpatialTerrainCache.RemoveStudy(studyB.StudyId!);
        }

        // Elevation baselines are per study, in both establishment orders.
        foreach (var firstIsA in new[] { true, false })
        {
            var studyA = Context("base-" + firstIsA + "-a");
            var studyB = Context("base-" + firstIsA + "-b");
            SpatialElevationBaselineCache.RemoveStudy(studyA.StudyId!);
            SpatialElevationBaselineCache.RemoveStudy(studyB.StudyId!);
            double baselineA, baselineB;
            bool storedA, storedB;
            if (firstIsA)
            {
                baselineA = SpatialElevationBaselineCache.ResolveOrStore(studyA, 100.0, out storedA);
                baselineB = SpatialElevationBaselineCache.ResolveOrStore(studyB, 50.0, out storedB);
            }
            else
            {
                baselineB = SpatialElevationBaselineCache.ResolveOrStore(studyB, 50.0, out storedB);
                baselineA = SpatialElevationBaselineCache.ResolveOrStore(studyA, 100.0, out storedA);
            }
            Require(storedA && storedB && Math.Abs(baselineA - 100.0) < 1e-9 && Math.Abs(baselineB - 50.0) < 1e-9,
                $"Each study keeps its own baseline (A-first={firstIsA}).");
            Require(SpatialElevationBaselineCache.TryGet(studyA, out var readA) && Math.Abs(readA - 100.0) < 1e-9 &&
                SpatialElevationBaselineCache.TryGet(studyB, out var readB) && Math.Abs(readB - 50.0) < 1e-9,
                $"Baselines stay readable per study (A-first={firstIsA}).");
            SpatialElevationBaselineCache.RemoveStudy(studyA.StudyId!);
            SpatialElevationBaselineCache.RemoveStudy(studyB.StudyId!);
        }

        // A failed survey replacement leaves nothing stale to sample, and the
        // established baseline keeps local Z stable.
        {
            var study = Context("retry-study");
            SpatialTerrainCache.RemoveStudy(study.StudyId!);
            SpatialElevationBaselineCache.RemoveStudy(study.StudyId!);
            SpatialTerrainCache.Store(study, Srs, bounds, Raster(100f), 40.0);
            SpatialElevationBaselineCache.ResolveOrStore(study, 40.0);
            SpatialTerrainCache.Remove(study);
            Require(!Sample(study, out _), "After a failed survey change the old raster is no longer sampled.");
            Require(SpatialElevationBaselineCache.TryGet(study, out var baseline) && Math.Abs(baseline - 40.0) < 1e-9,
                "The established baseline survives a failed survey change.");
            SpatialTerrainCache.Store(study, Srs, bounds, Raster(250f), 40.0);
            Require(Sample(study, out var elevation) && Math.Abs(elevation - 210.0) < 1e-9,
                "The replacement survey is sampled after a successful retry.");
            SpatialTerrainCache.RemoveStudy(study.StudyId!);
            SpatialElevationBaselineCache.RemoveStudy(study.StudyId!);
        }

        // Closing a study releases its entries; a reopened study starts fresh.
        {
            var closed = Context("close-study");
            var other = Context("other-study");
            SpatialTerrainCache.RemoveStudy(closed.StudyId!);
            SpatialTerrainCache.RemoveStudy(other.StudyId!);
            SpatialElevationBaselineCache.RemoveStudy(closed.StudyId!);
            SpatialElevationBaselineCache.RemoveStudy(other.StudyId!);
            SpatialTerrainCache.Store(closed, Srs, bounds, Raster(100f), 40.0);
            SpatialTerrainCache.Store(other, Srs, bounds, Raster(200f), 70.0);
            SpatialElevationBaselineCache.ResolveOrStore(closed, 40.0);
            SpatialElevationBaselineCache.ResolveOrStore(other, 70.0);
            var terrainBefore = SpatialTerrainCache.StoredEntryCount;
            var baselinesBefore = SpatialElevationBaselineCache.StoredEntryCount;
            SpatialTerrainCache.RemoveStudy(closed.StudyId!);
            SpatialElevationBaselineCache.RemoveStudy(closed.StudyId!);
            Require(SpatialTerrainCache.StoredEntryCount == terrainBefore - 1 &&
                SpatialElevationBaselineCache.StoredEntryCount == baselinesBefore - 1,
                "Closing a study releases exactly its own cache entries.");
            Require(!Sample(closed, out _) && !SpatialElevationBaselineCache.TryGet(closed, out _),
                "A closed study leaves no terrain or baseline behind.");
            Require(Sample(other, out var otherElevation) && Math.Abs(otherElevation - 130.0) < 1e-9 &&
                SpatialElevationBaselineCache.TryGet(other, out var otherBaseline) && Math.Abs(otherBaseline - 70.0) < 1e-9,
                "Closing one study leaves the other study untouched.");
            var reopened = Context("reopened-study");
            Require(!Sample(reopened, out _) && !SpatialElevationBaselineCache.TryGet(reopened, out _),
                "A reopened study with the same selection starts with fresh cache state.");
            SpatialTerrainCache.RemoveStudy(other.StudyId!);
            SpatialElevationBaselineCache.RemoveStudy(other.StudyId!);
        }

        // Absolute and local placement coexist; sampled values stay in source units.
        {
            var local = Context("units-study");
            var absolute = Context("units-study", absolute: true);
            var shifted = Context("units-study", originX: 2000.0, originY: 6000.0);
            SpatialTerrainCache.RemoveStudy(local.StudyId!);
            SpatialTerrainCache.Store(local, Srs, bounds, Raster(100f), 40.0);
            SpatialTerrainCache.Store(absolute, Srs, bounds, Raster(100f), 0.0);
            SpatialTerrainCache.Store(shifted, Srs, bounds, Raster(300f), 10.0);
            Require(Sample(local, out var localElevation) && Math.Abs(localElevation - 60.0) < 1e-9,
                "Local placement samples source metres minus the baseline.");
            Require(Sample(absolute, out var absoluteElevation) && Math.Abs(absoluteElevation - 100.0) < 1e-9,
                "Absolute placement samples the raw source elevation.");
            Require(Sample(shifted, out var shiftedElevation) && Math.Abs(shiftedElevation - 290.0) < 1e-9,
                "A different placement origin keeps a separate cache entry.");
            Require(SpatialContextIdentity.CreateKey(local) != SpatialContextIdentity.CreateKey(absolute) &&
                SpatialContextIdentity.CreateKey(local) != SpatialContextIdentity.CreateKey(shifted),
                "Absolute, local and shifted placements produce distinct context keys.");
            SpatialTerrainCache.RemoveStudy(local.StudyId!);
        }

        // Contexts without a study identity keep the legacy shared scope.
        {
            var legacyA = Context(null);
            var legacyB = Context(null);
            SpatialTerrainCache.Remove(legacyA);
            SpatialTerrainCache.Store(legacyA, Srs, bounds, Raster(100f), 40.0);
            Require(Sample(legacyB, out var legacyElevation) && Math.Abs(legacyElevation - 60.0) < 1e-9,
                "Contexts without a study identity still share the legacy scope.");
            SpatialTerrainCache.Remove(legacyA);
            Require(!Sample(legacyB, out _), "Removing a legacy entry clears it for the whole legacy scope.");
        }

        // Within one study the previous last-writer-wins behavior is preserved.
        {
            var study = Context("shared-study");
            var otherContext = Context("shared-study", originX: 2000.0, originY: 6000.0);
            SpatialTerrainCache.RemoveStudy(study.StudyId!);
            SpatialTerrainCache.Store(study, Srs, bounds, Raster(100f), 40.0);
            SpatialTerrainCache.Store(study, Srs, bounds, Raster(150f), 40.0);
            Require(Sample(study, out var elevation) && Math.Abs(elevation - 110.0) < 1e-9,
                "Within one study the latest store still wins for the same context.");
            SpatialTerrainCache.Store(otherContext, Srs, bounds, Raster(300f), 10.0);
            Require(Sample(study, out var firstElevation) && Math.Abs(firstElevation - 110.0) < 1e-9 &&
                Sample(otherContext, out var secondElevation) && Math.Abs(secondElevation - 290.0) < 1e-9,
                "Different selections in one study keep separate entries.");
            SpatialTerrainCache.RemoveStudy(study.StudyId!);
        }

        // A superseded solve cannot publish into the shared cache.
        {
            var gate = new SpatialSolveGate();
            var stale = gate.BeginSolve();
            var current = gate.BeginSolve();
            Require(!gate.IsCurrent(stale) && gate.IsCurrent(current) && gate.CurrentGeneration == current,
                "A superseded solve generation is no longer current.");
        }

        Console.WriteLine($"Terrain cache checks passed: {count}.");
    }
}
