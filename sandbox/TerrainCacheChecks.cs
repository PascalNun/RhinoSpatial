using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

/// <summary>
/// Regression checks for the shared terrain raster and elevation baseline
/// caches. Two open definitions can cover the same site with different terrain
/// sources; their cache entries must stay independent in both load orders, a
/// failed survey replacement must not leave the old raster sampleable, and
/// closing a study must release its entries without retaining the closed
/// identity. Solve ordering checks cover cancel, supersede, close, reopen and
/// source changes at the same or an earlier area.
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
            SpatialStudyLifetime.OpenStudy(studyA.StudyId!);
            SpatialStudyLifetime.OpenStudy(studyB.StudyId!);
            if (firstIsA)
            {
                SpatialTerrainCache.Store(studyA, "test", Srs, bounds, Raster(100f), 40.0);
                SpatialTerrainCache.Store(studyB, "test", Srs, bounds, Raster(200f), 70.0);
            }
            else
            {
                SpatialTerrainCache.Store(studyB, "test", Srs, bounds, Raster(200f), 70.0);
                SpatialTerrainCache.Store(studyA, "test", Srs, bounds, Raster(100f), 40.0);
            }
            Require(Sample(studyA, out var elevationA) && Math.Abs(elevationA - 60.0) < 1e-9,
                $"Study A samples its own survey (load order A-first={firstIsA}).");
            Require(Sample(studyB, out var elevationB) && Math.Abs(elevationB - 130.0) < 1e-9,
                $"Study B samples its own survey (load order A-first={firstIsA}).");
            SpatialStudyLifetime.CloseStudy(studyA.StudyId!);
            SpatialStudyLifetime.CloseStudy(studyB.StudyId!);
        }

        // Elevation baselines are per study, in both establishment orders.
        foreach (var firstIsA in new[] { true, false })
        {
            var studyA = Context("base-" + firstIsA + "-a");
            var studyB = Context("base-" + firstIsA + "-b");
            SpatialStudyLifetime.OpenStudy(studyA.StudyId!);
            SpatialStudyLifetime.OpenStudy(studyB.StudyId!);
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
            SpatialStudyLifetime.CloseStudy(studyA.StudyId!);
            SpatialStudyLifetime.CloseStudy(studyB.StudyId!);
        }

        // A failed survey replacement leaves nothing stale to sample, and the
        // established baseline keeps local Z stable.
        {
            var study = Context("retry-study");
            SpatialStudyLifetime.OpenStudy(study.StudyId!);
            SpatialTerrainCache.Store(study, "test", Srs, bounds, Raster(100f), 40.0);
            SpatialElevationBaselineCache.ResolveOrStore(study, 40.0);
            SpatialTerrainCache.Remove(study);
            Require(!Sample(study, out _), "After a failed survey change the old raster is no longer sampled.");
            Require(SpatialElevationBaselineCache.TryGet(study, out var baseline) && Math.Abs(baseline - 40.0) < 1e-9,
                "The established baseline survives a failed survey change.");
            SpatialTerrainCache.Store(study, "test", Srs, bounds, Raster(250f), 40.0);
            Require(Sample(study, out var elevation) && Math.Abs(elevation - 210.0) < 1e-9,
                "The replacement survey is sampled after a successful retry.");
            SpatialStudyLifetime.CloseStudy(study.StudyId!);
        }

        // Closing a study releases its entries; a reopened study starts fresh.
        {
            var closed = Context("close-study");
            var other = Context("other-study");
            SpatialStudyLifetime.OpenStudy(closed.StudyId!);
            SpatialStudyLifetime.OpenStudy(other.StudyId!);
            SpatialTerrainCache.Store(closed, "test", Srs, bounds, Raster(100f), 40.0);
            SpatialTerrainCache.Store(other, "test", Srs, bounds, Raster(200f), 70.0);
            SpatialElevationBaselineCache.ResolveOrStore(closed, 40.0);
            SpatialElevationBaselineCache.ResolveOrStore(other, 70.0);
            var terrainBefore = SpatialTerrainCache.StoredEntryCount;
            var baselinesBefore = SpatialElevationBaselineCache.StoredEntryCount;
            SpatialStudyLifetime.CloseStudy(closed.StudyId!);
            Require(SpatialTerrainCache.StoredEntryCount == terrainBefore - 1 &&
                SpatialElevationBaselineCache.StoredEntryCount == baselinesBefore - 1,
                "Closing a study releases exactly its own cache entries.");
            Require(!Sample(closed, out _) && !SpatialElevationBaselineCache.TryGet(closed, out _),
                "A closed study leaves no terrain or baseline behind.");
            Require(Sample(other, out var otherElevation) && Math.Abs(otherElevation - 130.0) < 1e-9 &&
                SpatialElevationBaselineCache.TryGet(other, out var otherBaseline) && Math.Abs(otherBaseline - 70.0) < 1e-9,
                "Closing one study leaves the other study untouched.");
            SpatialStudyLifetime.OpenStudy(closed.StudyId!);
            Require(!Sample(closed, out _) && !SpatialElevationBaselineCache.TryGet(closed, out _),
                "A reopened study with the same selection starts with fresh cache state.");
            SpatialStudyLifetime.CloseStudy(closed.StudyId!);
            SpatialStudyLifetime.CloseStudy(other.StudyId!);
        }

        // Absolute and local placement coexist; sampled values stay in source units.
        {
            var local = Context("units-study");
            var absolute = Context("units-study", absolute: true);
            var shifted = Context("units-study", originX: 2000.0, originY: 6000.0);
            SpatialStudyLifetime.OpenStudy(local.StudyId!);
            SpatialTerrainCache.Store(local, "test", Srs, bounds, Raster(100f), 40.0);
            SpatialTerrainCache.Store(absolute, "test", Srs, bounds, Raster(100f), 0.0);
            SpatialTerrainCache.Store(shifted, "test", Srs, bounds, Raster(300f), 10.0);
            Require(Sample(local, out var localElevation) && Math.Abs(localElevation - 60.0) < 1e-9,
                "Local placement samples source metres minus the baseline.");
            Require(Sample(absolute, out var absoluteElevation) && Math.Abs(absoluteElevation - 100.0) < 1e-9,
                "Absolute placement samples the raw source elevation.");
            Require(Sample(shifted, out var shiftedElevation) && Math.Abs(shiftedElevation - 290.0) < 1e-9,
                "A different placement origin keeps a separate cache entry.");
            Require(SpatialContextIdentity.CreateKey(local) != SpatialContextIdentity.CreateKey(absolute) &&
                SpatialContextIdentity.CreateKey(local) != SpatialContextIdentity.CreateKey(shifted),
                "Absolute, local and shifted placements produce distinct context keys.");
            SpatialStudyLifetime.CloseStudy(local.StudyId!);
        }

        // Contexts without a study identity keep the legacy shared scope.
        {
            var legacyA = Context(null);
            var legacyB = Context(null);
            SpatialTerrainCache.Remove(legacyA);
            SpatialTerrainCache.Store(legacyA, "test", Srs, bounds, Raster(100f), 40.0);
            Require(Sample(legacyB, out var legacyElevation) && Math.Abs(legacyElevation - 60.0) < 1e-9,
                "Contexts without a study identity still share the legacy scope.");
            var legacyBaseline = SpatialElevationBaselineCache.ResolveOrStore(legacyA, 40.0, out var legacyStored);
            Require(legacyStored && Math.Abs(legacyBaseline - 40.0) < 1e-9,
                "Direct baseline writers keep working for legacy contexts.");
            SpatialTerrainCache.Remove(legacyA);
            SpatialElevationBaselineCache.Remove(legacyA);
            Require(!Sample(legacyB, out _), "Removing a legacy entry clears it for the whole legacy scope.");
        }

        // A study identity that was never opened cannot publish (fail-closed).
        {
            var unknown = Context("never-opened");
            SpatialTerrainCache.Store(unknown, "test", Srs, bounds, Raster(100f), 40.0);
            SpatialElevationBaselineCache.ResolveOrStore(unknown, 40.0);
            Require(!Sample(unknown, out _) && !SpatialElevationBaselineCache.TryGet(unknown, out _),
                "An unregistered study identity cannot publish into the caches.");
        }

        // Within one study the previous last-writer-wins behavior is preserved.
        {
            var study = Context("shared-study");
            var otherContext = Context("shared-study", originX: 2000.0, originY: 6000.0);
            SpatialStudyLifetime.OpenStudy(study.StudyId!);
            SpatialTerrainCache.Store(study, "test", Srs, bounds, Raster(100f), 40.0);
            SpatialTerrainCache.Store(study, "test", Srs, bounds, Raster(150f), 40.0);
            Require(Sample(study, out var elevation) && Math.Abs(elevation - 110.0) < 1e-9,
                "Within one study the latest store still wins for the same context.");
            SpatialTerrainCache.Store(otherContext, "test", Srs, bounds, Raster(300f), 10.0);
            Require(Sample(study, out var firstElevation) && Math.Abs(firstElevation - 110.0) < 1e-9 &&
                Sample(otherContext, out var secondElevation) && Math.Abs(secondElevation - 290.0) < 1e-9,
                "Different selections in one study keep separate entries.");
            SpatialStudyLifetime.CloseStudy(study.StudyId!);
        }

        // A superseded solve generation is no longer current.
        {
            var gate = new SpatialSolveGate();
            var stale = gate.BeginSolve();
            var current = gate.BeginSolve();
            Require(!gate.IsCurrent(stale) && gate.IsCurrent(current) && gate.CurrentGeneration == current,
                "A superseded solve generation is no longer current.");
        }

        // Cancel ordering: a cancelled commit publishes nothing, and a later
        // current commit succeeds.
        {
            var gate = new SpatialSolveGate();
            var study = Context("cancel-ordering");
            SpatialStudyLifetime.OpenStudy(study.StudyId!);
            var generation = gate.BeginSolve();
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var threw = false;
            try
            {
                gate.CommitTerrain(study, generation, "S1", Srs, bounds, Raster(100f), 40.0, cancelled.Token);
            }
            catch (OperationCanceledException)
            {
                threw = true;
            }
            Require(threw, "A cancelled commit reports cancellation.");
            Require(!Sample(study, out _) && !SpatialElevationBaselineCache.TryGet(study, out _),
                "A cancelled commit stores neither raster nor baseline.");
            var baseline = gate.CommitTerrain(study, generation, "S1", Srs, bounds, Raster(100f), 40.0, CancellationToken.None);
            Require(Math.Abs(baseline - 40.0) < 1e-9 && Sample(study, out var elevation) && Math.Abs(elevation - 60.0) < 1e-9,
                "A current commit after the cancelled one publishes normally.");
            SpatialStudyLifetime.CloseStudy(study.StudyId!);
        }

        // Supersede ordering: the stale solve completes last and still cannot
        // publish; it reads the established baseline without writing.
        {
            var gate = new SpatialSolveGate();
            var study = Context("supersede-ordering");
            SpatialStudyLifetime.OpenStudy(study.StudyId!);
            var stale = gate.BeginSolve();
            var current = gate.BeginSolve();

            var staleBaseline = gate.CommitTerrain(study, stale, "S1", Srs, bounds, Raster(100f), 40.0, CancellationToken.None);
            Require(Math.Abs(staleBaseline - 40.0) < 1e-9 && !Sample(study, out _) && !SpatialElevationBaselineCache.TryGet(study, out _),
                "A superseded solve publishes nothing and establishes no baseline.");

            var currentBaseline = gate.CommitTerrain(study, current, "S2", Srs, bounds, Raster(200f), 70.0, CancellationToken.None);
            Require(Math.Abs(currentBaseline - 70.0) < 1e-9 && Sample(study, out var elevation) && Math.Abs(elevation - 130.0) < 1e-9,
                "The current solve publishes its raster and baseline.");

            var lateBaseline = gate.CommitTerrain(study, stale, "S1", Srs, bounds, Raster(100f), 40.0, CancellationToken.None);
            Require(Math.Abs(lateBaseline - 70.0) < 1e-9 && Sample(study, out var afterLate) && Math.Abs(afterLate - 130.0) < 1e-9,
                "A late superseded commit reads the established baseline and cannot overwrite the current raster.");
            SpatialStudyLifetime.CloseStudy(study.StudyId!);
        }

        // Close ordering: a solve in flight when the document closes cannot
        // repopulate the released caches; reopening re-arms publication.
        {
            var gate = new SpatialSolveGate();
            var study = Context("close-ordering");
            SpatialStudyLifetime.OpenStudy(study.StudyId!);
            var generation = gate.BeginSolve();
            gate.CommitTerrain(study, generation, "S1", Srs, bounds, Raster(100f), 40.0, CancellationToken.None);
            Require(Sample(study, out _), "Setup: raster is sampleable before close.");

            SpatialStudyLifetime.CloseStudy(study.StudyId!);
            var terrainAfterClose = SpatialTerrainCache.StoredEntryCount;
            var baselinesAfterClose = SpatialElevationBaselineCache.StoredEntryCount;

            var refusedBaseline = gate.CommitTerrain(study, generation, "S1", Srs, bounds, Raster(200f), 70.0, CancellationToken.None);
            Require(Math.Abs(refusedBaseline - 70.0) < 1e-9,
                "A solve finishing after close reads its candidate without an established baseline.");
            Require(!Sample(study, out _) && !SpatialElevationBaselineCache.TryGet(study, out _) &&
                SpatialTerrainCache.StoredEntryCount == terrainAfterClose &&
                SpatialElevationBaselineCache.StoredEntryCount == baselinesAfterClose,
                "A solve finishing after close cannot repopulate the released caches.");

            SpatialStudyLifetime.OpenStudy(study.StudyId!);
            var reopenedBaseline = gate.CommitTerrain(study, generation, "S2", Srs, bounds, Raster(200f), 70.0, CancellationToken.None);
            Require(Math.Abs(reopenedBaseline - 70.0) < 1e-9 && Sample(study, out var elevation) && Math.Abs(elevation - 130.0) < 1e-9,
                "Reopening the study re-arms publication with fresh state.");
            SpatialStudyLifetime.CloseStudy(study.StudyId!);
        }

        // Direct baseline writers (LoD2, Google reference placement) stay safe
        // for closed studies and keep working for open and legacy contexts.
        {
            var study = Context("direct-writer");
            SpatialStudyLifetime.OpenStudy(study.StudyId!);
            SpatialStudyLifetime.CloseStudy(study.StudyId!);
            var closedBaseline = SpatialElevationBaselineCache.ResolveOrStore(study, 70.0, out var closedStored);
            Require(!closedStored && Math.Abs(closedBaseline - 70.0) < 1e-9 && !SpatialElevationBaselineCache.TryGet(study, out _),
                "A direct writer gets its candidate back for a closed study without storing it.");
            SpatialTerrainCache.Store(study, "test", Srs, bounds, Raster(100f), 40.0);
            Require(!Sample(study, out _), "A direct raster store cannot repopulate a closed study.");
        }

        // Two definitions over one site commit through their own gates in both
        // orders; each keeps its own survey and baseline.
        foreach (var firstIsA in new[] { true, false })
        {
            var gateA = new SpatialSolveGate();
            var gateB = new SpatialSolveGate();
            var studyA = Context("two-defs-" + firstIsA + "-a");
            var studyB = Context("two-defs-" + firstIsA + "-b");
            SpatialStudyLifetime.OpenStudy(studyA.StudyId!);
            SpatialStudyLifetime.OpenStudy(studyB.StudyId!);
            var genA = gateA.BeginSolve();
            var genB = gateB.BeginSolve();
            if (firstIsA)
            {
                gateA.CommitTerrain(studyA, genA, "SA", Srs, bounds, Raster(100f), 40.0, CancellationToken.None);
                gateB.CommitTerrain(studyB, genB, "SB", Srs, bounds, Raster(200f), 70.0, CancellationToken.None);
            }
            else
            {
                gateB.CommitTerrain(studyB, genB, "SB", Srs, bounds, Raster(200f), 70.0, CancellationToken.None);
                gateA.CommitTerrain(studyA, genA, "SA", Srs, bounds, Raster(100f), 40.0, CancellationToken.None);
            }
            Require(Sample(studyA, out var elevationA) && Math.Abs(elevationA - 60.0) < 1e-9 &&
                Sample(studyB, out var elevationB) && Math.Abs(elevationB - 130.0) < 1e-9,
                $"Two definitions over one site keep independent rasters (A-first={firstIsA}).");
            Require(SpatialElevationBaselineCache.TryGet(studyA, out var baselineA) && Math.Abs(baselineA - 40.0) < 1e-9 &&
                SpatialElevationBaselineCache.TryGet(studyB, out var baselineB) && Math.Abs(baselineB - 70.0) < 1e-9,
                $"Two definitions over one site keep independent baselines (A-first={firstIsA}).");
            SpatialStudyLifetime.CloseStudy(studyA.StudyId!);
            SpatialStudyLifetime.CloseStudy(studyB.StudyId!);
        }

        // Source change at the same area: the old raster is evicted before the
        // replacement commits, the established baseline keeps local Z stable,
        // and a late solve from the old survey cannot revive its raster.
        {
            var gate = new SpatialSolveGate();
            var study = Context("survey-switch");
            SpatialStudyLifetime.OpenStudy(study.StudyId!);

            var genA = gate.BeginSolve();
            SpatialTerrainCache.RemoveIfSourceChanged(study, "SA");
            gate.CommitTerrain(study, genA, "SA", Srs, bounds, Raster(100f), 40.0, CancellationToken.None);
            Require(Sample(study, out var elevationA) && Math.Abs(elevationA - 60.0) < 1e-9,
                "Survey A raster is sampleable.");

            var genB = gate.BeginSolve();
            SpatialTerrainCache.RemoveIfSourceChanged(study, "SB");
            Require(!Sample(study, out _), "Switching surveys evicts the old raster before the replacement commits.");
            var baselineB = gate.CommitTerrain(study, genB, "SB", Srs, bounds, Raster(200f), 55.0, CancellationToken.None);
            Require(Math.Abs(baselineB - 40.0) < 1e-9 && Sample(study, out var elevationB) && Math.Abs(elevationB - 160.0) < 1e-9,
                "The replacement survey commits against the established baseline, keeping local Z stable.");

            gate.CommitTerrain(study, genA, "SA", Srs, bounds, Raster(100f), 40.0, CancellationToken.None);
            Require(Sample(study, out var afterStale) && Math.Abs(afterStale - 160.0) < 1e-9,
                "A late solve from the old survey cannot revive its raster.");
            SpatialStudyLifetime.CloseStudy(study.StudyId!);
        }

        // Source change at an earlier area: revisiting area A after switching
        // surveys in area B evicts by the stored entry signature, so a failed
        // replacement cannot revive the old raster.
        {
            var gate = new SpatialSolveGate();
            var areaA = Context("revisit");
            var areaB = Context("revisit", originX: 2000.0, originY: 6000.0);
            SpatialStudyLifetime.OpenStudy(areaA.StudyId!);
            int Begin(string signature, SpatialContext2D area)
            {
                lock (SpatialStudyLifetime.Sync)
                {
                    var generation = gate.BeginSolve();
                    SpatialTerrainCache.RemoveIfSourceChanged(area, signature);
                    return generation;
                }
            }
            var gen = Begin("S1", areaA);
            gate.CommitTerrain(areaA, gen, "S1", Srs, bounds, Raster(100f), 40.0, CancellationToken.None);
            gen = Begin("S1", areaB);
            gate.CommitTerrain(areaB, gen, "S1", Srs, bounds, Raster(100f), 40.0, CancellationToken.None);
            // Switch to survey S2 while in area B, then revisit area A with S2.
            gen = Begin("S2", areaB);
            gate.CommitTerrain(areaB, gen, "S2", Srs, bounds, Raster(200f), 70.0, CancellationToken.None);
            gen = Begin("S2", areaA);
            // The survey S2 solve for area A fails: nothing may be stored.
            Require(!Sample(areaA, out _), "Revisiting an earlier area does not revive the old survey raster.");
            Require(Sample(areaB, out var elevationB) && Math.Abs(elevationB - 160.0) < 1e-9,
                "The current area keeps its own survey raster against the established baseline.");
            Require(SpatialElevationBaselineCache.TryGet(areaB, out var baselineB) && Math.Abs(baselineB - 40.0) < 1e-9,
                "The current area keeps local Z stable across the survey switch.");
            Require(SpatialElevationBaselineCache.TryGet(areaA, out var baseline) && Math.Abs(baseline - 40.0) < 1e-9,
                "Local Z baseline survives the survey switch.");
            SpatialStudyLifetime.CloseStudy(areaA.StudyId!);
        }

        // The open-study registry and the caches retain no closed identities:
        // repeated open/close cycles leave no growing state behind.
        {
            var registryBefore = SpatialStudyLifetime.OpenStudyCount;
            var terrainBefore = SpatialTerrainCache.StoredEntryCount;
            var baselinesBefore = SpatialElevationBaselineCache.StoredEntryCount;
            for (var index = 0; index < 200; index++)
            {
                var study = Context("cycle-" + index);
                SpatialStudyLifetime.OpenStudy(study.StudyId!);
                SpatialTerrainCache.Store(study, "test", Srs, bounds, Raster(100f), 40.0);
                SpatialElevationBaselineCache.ResolveOrStore(study, 40.0);
                SpatialStudyLifetime.CloseStudy(study.StudyId!);
            }
            Require(SpatialStudyLifetime.OpenStudyCount == registryBefore,
                "Closed study identities are forgotten instead of retained.");
            Require(SpatialTerrainCache.StoredEntryCount == terrainBefore &&
                SpatialElevationBaselineCache.StoredEntryCount == baselinesBefore,
                "Closed studies leave no cache entries behind.");
        }

        Console.WriteLine($"Terrain cache checks passed: {count}.");
    }
}
