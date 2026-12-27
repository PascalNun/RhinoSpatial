using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Buffer;
using RhinoSpatial.Core;

namespace RhinoSpatial.RoadBench;

/// <summary>
/// Measures the shared projected OSM road pipeline. This is a development
/// benchmark, not a pass/fail suite. One shared processor preserves production-wide
/// budgets; group timers and operation counts are deltas, while peak coordinates
/// are cumulative. Road-stage wall timers are mutually exclusive; topology and
/// coverage substeps are inclusive and are never added to those stages.
/// Rhino's native projector and planar Brep construction are
/// separate from the managed measurements reported here.
/// </summary>
internal static class OsmRoadBench
{
    private const int DefaultIterations = 2;
    private const int MaximumSamples = 2000;
    private const int MaximumReferenceInputPoints = 20000;
    private const int MaximumSymmetricDifferencePoints = 10000;
    private const int MaximumComparisonTargetPoints = 2000000;
    private const double Tolerance = 0.01;
    private const string Usage = "Usage: osm-road-bench [minX minY maxX maxY [iterations]] (WGS84 longitude/latitude; iterations >= 1).";

    private static readonly HashSet<string> RoadLayers = new(StringComparer.Ordinal) { "transportation" };
    private static readonly (string Label, BoundingBox2D Box)[] DefaultScenarios =
    {
        ("small", new BoundingBox2D(13.400, 52.520, 13.405, 52.525)),
        ("medium", new BoundingBox2D(13.389, 52.511, 13.411, 52.525)),
        ("large", new BoundingBox2D(13.360, 52.490, 13.440, 52.550)),
        ("countryside", new BoundingBox2D(13.800, 52.100, 13.850, 52.150))
    };

    public static async Task RunAsync(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
        var (scenarios, iterations) = Parse(args);
        PrintRuntime();
        var failures = 0;
        var incomplete = 0;
        foreach (var (label, box) in scenarios)
        {
            try
            {
                var result = await MeasureScenario(label, box, iterations);
                failures += result.Failures;
                incomplete += result.IncompleteComparisons;
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine($"FAIL scenario={label} stage=unhandled {ex.GetType().Name}: {ex.Message}");
            }
        }
        Console.WriteLine($"road benchmark failures: {failures}; incomplete comparisons: {incomplete}");
        if (failures > 0) Environment.ExitCode = 1;
    }

    private static ((string Label, BoundingBox2D Box)[] Scenarios, int Iterations) Parse(string[] args)
    {
        if (args.Length == 0) return (DefaultScenarios, DefaultIterations);
        if (args.Length != 4 && args.Length != 5) throw new ArgumentException(Usage);
        var values = new double[4];
        for (var i = 0; i < values.Length; i++)
            if (!double.TryParse(args[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) || !double.IsFinite(values[i]))
                throw new ArgumentException(Usage);
        if (values[0] >= values[2] || values[1] >= values[3] ||
            values[0] < -180 || values[2] > 180 || values[1] < -90 || values[3] > 90)
            throw new ArgumentException("Bounding box must have min < max, longitude within [-180, 180], and latitude within [-90, 90].");
        var iterations = DefaultIterations;
        if (args.Length == 5 && (!int.TryParse(args[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out iterations) || iterations < 1))
            throw new ArgumentException("Iterations must be a positive integer. " + Usage);
        var label = $"custom [{string.Join(", ", args[..4])}]";
        return (new[] { (label, new BoundingBox2D(values[0], values[1], values[2], values[3])) }, iterations);
    }

    private static void PrintRuntime()
    {
        var host = Assembly.GetEntryAssembly();
        var nts = typeof(Geometry).Assembly;
        var core = typeof(OsmGeometryProcessor).Assembly;
        Console.WriteLine($"road benchmark host={host?.GetName().Name} runtime={Environment.Version}");
        Console.WriteLine($"road benchmark NTS assembly={nts.GetName().Version} informational={InformationalVersion(nts)} MVID={nts.ManifestModule.ModuleVersionId}");
        Console.WriteLine($"road benchmark Core assembly={core.GetName().Version} informational={InformationalVersion(core)} MVID={core.ManifestModule.ModuleVersionId}");
        Console.WriteLine("road benchmark context=EPSG:3857 localized; tolerance=0.01; projection=managed Rhino-free (plugin uses its native Rhino projector); Brep output=not measured");
    }

    private static string InformationalVersion(Assembly assembly) =>
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    private static async Task<ScenarioResult> MeasureScenario(string label, BoundingBox2D box, int iterations)
    {
        var directory = Path.Combine(Path.GetTempPath(), "rhinospatial-roadbench-" + Guid.NewGuid().ToString("N"));
        var options = new OsmTileRequestOptions { BoundingBox4326 = box, MinZoom = 14, MaxZoom = 14 };
        var client = new OsmTileClient(cacheDirectory: directory);
        try
        {
            var watch = Stopwatch.StartNew();
            var load = await client.LoadTilesAsync(options, RoadLayers);
            var coldMs = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            await client.LoadTilesAsync(options, RoadLayers);
            var memoryMs = watch.Elapsed.TotalMilliseconds;
            var diskClient = new OsmTileClient(cacheDirectory: directory);
            watch.Restart();
            await diskClient.LoadTilesAsync(options, RoadLayers);
            var diskMs = watch.Elapsed.TotalMilliseconds;

            var expectedTiles = TileMath.TilesCovering(box, load.Zoom, options.MaxTiles);
            var actualTiles = load.Tiles.Select(tile => (tile.X, tile.Y)).ToHashSet();
            if (expectedTiles.Any(tile => !actualTiles.Contains(tile)) || actualTiles.Count != expectedTiles.Count)
                throw new InvalidDataException($"Tile preflight failed: expected {expectedTiles.Count}, loaded {actualTiles.Count}.");

            var mapWatch = Stopwatch.StartNew();
            var allocatedBefore = GC.GetTotalAllocatedBytes(true);
            var data = OsmTileMapping.Map(load, new OsmTileMapOptions
            {
                BoundingBox4326 = box,
                IncludeBuildings = false,
                IncludeRoads = true,
                IncludeWater = false,
                IncludeGreen = false,
                IncludeRail = false
            });
            var mapMs = mapWatch.Elapsed.TotalMilliseconds;
            var mapAllocated = GC.GetTotalAllocatedBytes(true) - allocatedBefore;
            var context = CreateContext(box);
            Console.WriteLine($"SCENARIO {label} box={box} tiles={load.Tiles.Count} roads={data.Roads.Count} z={load.Zoom} cold={coldMs:0.##}ms disk={diskMs:0.##}ms memory={memoryMs:0.##}ms map={mapMs:0.##}ms mapAllocated={MiB(mapAllocated):0.##}MiB");
            Console.WriteLine($"  context SRS={context.ResolvedSrs} origin={context.PlacementOrigin.X:R},{context.PlacementOrigin.Y:R} absolute={context.UseAbsoluteCoordinates} template={load.TemplateUrl}");
            if (!string.IsNullOrWhiteSpace(data.StatusNote)) Console.WriteLine($"  mapping note: {data.StatusNote}");

            var failures = 0;
            var incomplete = 0;
            IReadOnlyList<Geometry>? baselinePlans = null;
            for (var iteration = 0; iteration < iterations; iteration++)
            {
                var result = RunIteration(label, iteration, data, context);
                failures += result.CalculationFailures + result.ComparisonFailures;
                incomplete += result.IncompleteComparisons;
                if (result.Plans is null) continue;
                if (baselinePlans is null) baselinePlans = result.Plans;
                else
                {
                    var comparison = CompareRepeatPlans(label, iteration, result.Plans, baselinePlans);
                    if (comparison.IsFailure) failures++;
                    if (!comparison.IsComplete) incomplete++;
                }
            }
            CollectGarbage();
            Console.WriteLine($"  retained process managed total after forced GC: {MiB(GC.GetTotalMemory(false)):0.##} MiB (not road-only)");
            return new ScenarioResult(failures, incomplete);
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch (IOException) { }
        }
    }

    private static IterationResult RunIteration(string label, int iteration, OsmDataSet data, SpatialContext2D context)
    {
        var reports = new List<StageReport>();
        var skips = new List<string>();
        var processor = new OsmGeometryProcessor();
        var calculationFailures = 0;
        var comparisonFailures = 0;
        var incompleteComparisons = 0;
        Console.WriteLine($"  ITERATION {iteration}");
        try
        {
            var projected = Stage("projection", () => OsmRoadPipeline.ProjectRoads(
                data.Roads, context, processor, OsmRoadPipeline.TryProjectCenterLineManaged, skips.Add), reports);
            if (projected is null) return new IterationResult(null, calculationFailures + 1 + skips.Count, comparisonFailures, incompleteComparisons);
            Console.WriteLine($"    projected roads={projected.Count} reported skips={skips.Count}");

            var preparation = Stage("initial buffer", () => OsmRoadPipeline.BufferRoads(
                projected, Tolerance, processor, skips.Add), reports);
            if (preparation is null) return new IterationResult(null, calculationFailures + 1 + skips.Count, comparisonFailures, incompleteComparisons);
            var parameters = preparation.Parameters;
            Console.WriteLine($"    regions={preparation.Regions.Count} widths={preparation.Widths.Count} representative={parameters.RepresentativeWidth:R} cleanup={parameters.Cleanup:R} smoothing={parameters.Smoothing:R} holeThreshold={parameters.HoleAreaThreshold:R}");

            var groups = Stage("partition", () => processor.Partition(
                preparation.Regions, parameters.Cleanup + parameters.Smoothing), reports);
            if (groups is null) return new IterationResult(null, calculationFailures + 1 + skips.Count, comparisonFailures, incompleteComparisons);
            Console.WriteLine($"    groups={groups.Count}");
            var referenceGroup = groups.Count == 0 ? -1 : groups.Select((group, index) => (group, index))
                .OrderByDescending(item => item.group.Sum(geometry => (long)geometry.NumPoints)).First().index;
            var plans = new List<Geometry>();
            for (var index = 0; index < groups.Count; index++)
            {
                var group = groups[index];
                var before = StatisticsSnapshot.Capture(processor.Statistics);
                var inputPoints = group.Sum(geometry => (long)geometry.NumPoints);
                var plan = Stage($"BuildRoadPlan group={index}", () => processor.BuildRoadPlan(
                    group, parameters.Cleanup, parameters.Smoothing), reports);
                var delta = StatisticsSnapshot.Capture(processor.Statistics) - before;
                Console.WriteLine($"    group={index} shapes={group.Count} inputPoints={inputPoints} {delta}");
                if (delta.HasDetails) Console.WriteLine($"    {delta.Details()}");
                if (plan is null)
                {
                    calculationFailures++;
                    continue;
                }
                plans.Add(plan);
                if (index != referenceGroup) continue;
                if (inputPoints > MaximumReferenceInputPoints)
                {
                    incompleteComparisons++;
                    Console.WriteLine($"    continuous reference skipped: group input {inputPoints} > {MaximumReferenceInputPoints} points");
                    continue;
                }
                var reference = Stage("continuous reference", () =>
                {
                    var referenceProcessor = new OsmGeometryProcessor();
                    var merged = referenceProcessor.MergeRoadGroup(group);
                    return ContinuousReference(merged, parameters.Cleanup, parameters.Smoothing);
                }, reports, comparison: true);
                if (reference is null)
                {
                    comparisonFailures++;
                    Console.WriteLine("    continuous reference failed; actual plan is retained but not certified by that comparison");
                    continue;
                }
                var comparison = Compare($"continuous group={index}", plan, reference, label, iteration);
                if (comparison.IsFailure) comparisonFailures++;
                if (!comparison.IsComplete) incompleteComparisons++;
            }
            calculationFailures += skips.Count;
            if (calculationFailures > 0)
            {
                Console.WriteLine($"    iteration has {calculationFailures} failed or skipped calculation(s), {comparisonFailures} failed comparison(s) and {incompleteComparisons} incomplete comparison(s); partial groups are not published as a complete result");
                return new IterationResult(null, calculationFailures, comparisonFailures, incompleteComparisons);
            }
            // Retain the per-group plans so later iterations compare corresponding groups
            // individually; overlay operations reject an aggregate GeometryCollection, so
            // aggregate metrics are summed from the per-group plans instead of overlaid.
            var metrics = GeometryMetrics.Aggregate(plans);
            Console.WriteLine($"    complete managed result {metrics}");
            if (comparisonFailures > 0 || incompleteComparisons > 0)
                Console.WriteLine($"    iteration completed with {comparisonFailures} failed and {incompleteComparisons} incomplete comparison(s); failed or skipped metrics are not passes");
            return new IterationResult(plans, calculationFailures, comparisonFailures, incompleteComparisons);
        }
        finally
        {
            PrintReports(reports);
            foreach (var skip in skips.Take(4)) Console.WriteLine($"    reported skip: {skip}");
        }
    }

    private static Geometry ContinuousReference(Geometry merged, double cleanup, double smoothing)
    {
        var clean = new BufferParameters { QuadrantSegments = 16, MitreLimit = 2 };
        var smooth = new BufferParameters { QuadrantSegments = 36, MitreLimit = 2 };
        Geometry Pair(Geometry source, double distance, BufferParameters parameters)
        {
            if (distance == 0 || source.IsEmpty) return source;
            var first = BufferOp.Buffer(source, distance, parameters);
            if (first.IsEmpty) return source;
            var second = BufferOp.Buffer(first, -distance, parameters);
            return second.IsEmpty ? source : second;
        }
        return Pair(Pair(merged, cleanup, clean), -smoothing, smooth);
    }

    private static ComparisonReport Compare(string name, Geometry actual, Geometry expected, string label, int iteration)
    {
        var watch = Stopwatch.StartNew();
        var allocatedBefore = GC.GetTotalAllocatedBytes(true);
        var actualMetrics = GeometryMetrics.Capture(actual);
        var expectedMetrics = GeometryMetrics.Capture(expected);
        var areaScale = Math.Max(actual.Area, expected.Area);
        var areaResidual = areaScale == 0 ? Math.Abs(actual.Area - expected.Area) : Math.Abs(actual.Area - expected.Area) / areaScale;
        var forward = SampleDeviation(actual, expected);
        var reverse = SampleDeviation(expected, actual);
        double? symmetric = null;
        var symmetricFailed = false;
        var symmetricNote = $"skipped: max points {Math.Max(actual.NumPoints, expected.NumPoints)} > {MaximumSymmetricDifferencePoints}";
        if (Math.Max(actual.NumPoints, expected.NumPoints) <= MaximumSymmetricDifferencePoints)
        {
            try { symmetric = OsmGeometryTolerance.RelativeAreaResidual(actual, expected); symmetricNote = "full symmetric difference"; }
            catch (Exception ex) { symmetricFailed = true; symmetricNote = $"failed: {ex.GetType().Name}: {ex.Message}"; }
        }
        var within = areaResidual <= OsmGeometryTolerance.MaximumRelativeAreaResidual &&
            DeviationWithin(forward) && DeviationWithin(reverse) && !symmetricFailed &&
            (symmetric is null || symmetric <= OsmGeometryTolerance.MaximumRelativeAreaResidual);
        var topologyMatches = actualMetrics.Valid && expectedMetrics.Valid &&
            actualMetrics.Parts == expectedMetrics.Parts && actualMetrics.Holes == expectedMetrics.Holes;
        var failed = !within || !topologyMatches;
        var complete = forward.Value is not null && reverse.Value is not null && symmetric is not null &&
            !forward.Failed && !reverse.Failed && !symmetricFailed;
        var outcome = failed ? "failed" : complete ? "passed" : "incomplete";
        Console.WriteLine($"    COMPARISON {name} scenario={label} iteration={iteration} areaRelative={areaResidual:R} valid={actualMetrics.Valid}/{expectedMetrics.Valid} parts={actualMetrics.Parts}/{expectedMetrics.Parts} holes={actualMetrics.Holes}/{expectedMetrics.Holes} forward={Format(forward.Value)} reverse={Format(reverse.Value)} symmetric={Format(symmetric)} evaluatedWithin={within} complete={complete} topologyMatch={topologyMatches} outcome={outcome}");
        Console.WriteLine($"      comparison scope: {forward.Note}; {reverse.Note}; symmetric={symmetricNote}; elapsed={watch.Elapsed.TotalMilliseconds:0.##}ms allocated={MiB(GC.GetTotalAllocatedBytes(true) - allocatedBefore):0.##}MiB");
        return new ComparisonReport(failed, complete);
    }

    /// <summary>
    /// Compares one iteration's per-group plans against the retained baseline plans.
    /// Corresponding groups are compared individually because overlay operations do not
    /// support an aggregate GeometryCollection. A differing group count or any failed
    /// per-group comparison is a failure; skipped metrics stay incomplete, never passes.
    /// Aggregate metrics are reported separately as per-group sums, without overlaying
    /// an aggregate GeometryCollection.
    /// </summary>
    private static ComparisonReport CompareRepeatPlans(string label, int iteration, IReadOnlyList<Geometry> actual, IReadOnlyList<Geometry> baseline)
    {
        var actualMetrics = GeometryMetrics.Aggregate(actual);
        var baselineMetrics = GeometryMetrics.Aggregate(baseline);
        Console.WriteLine($"    AGGREGATE repeat scenario={label} iteration={iteration} groups={actual.Count}/{baseline.Count} actual [{actualMetrics}] baseline [{baselineMetrics}] metrics=per-group sums, no aggregate overlay");
        if (actual.Count != baseline.Count)
        {
            Console.WriteLine($"    COMPARISON repeat scenario={label} iteration={iteration} outcome=failed: group count {actual.Count} differs from baseline group count {baseline.Count}; corresponding per-group plans cannot be paired");
            return new ComparisonReport(true, false);
        }
        if (actual.Count == 0)
        {
            Console.WriteLine($"    COMPARISON repeat scenario={label} iteration={iteration} outcome=incomplete: no per-group plans were produced, so every repeat metric is skipped");
            return new ComparisonReport(false, false);
        }
        var failed = false;
        var complete = true;
        for (var index = 0; index < actual.Count; index++)
        {
            var comparison = Compare($"repeat group={index}", actual[index], baseline[index], label, iteration);
            if (comparison.IsFailure) failed = true;
            if (!comparison.IsComplete) complete = false;
        }
        return new ComparisonReport(failed, complete);
    }

    private static bool DeviationWithin(DeviationReport report) =>
        !report.Failed && (report.Value is null || report.Value <= OsmGeometryTolerance.MaximumVertexDeviationMapUnits);

    private static DeviationReport SampleDeviation(Geometry source, Geometry target)
    {
        if (target.NumPoints > MaximumComparisonTargetPoints)
            return new DeviationReport(null, false, $"vertex comparison skipped: target {target.NumPoints} > {MaximumComparisonTargetPoints} points");
        if (source.IsEmpty || target.IsEmpty)
            return new DeviationReport(source.IsEmpty && target.IsEmpty ? 0 : null, false,
                source.IsEmpty && target.IsEmpty ? "both geometries are empty" : "vertex comparison skipped: exactly one geometry is empty");
        try
        {
            var sample = Sample(source, MaximumSamples);
            var deviation = OsmGeometryTolerance.MeasureVertexDeviation(sample, target);
            return new DeviationReport(deviation, false,
                $"sampled {sample.NumPoints}/{source.NumPoints} vertices against {target.NumPoints} target points (discrete vertex-to-edge measure)");
        }
        catch (Exception ex)
        {
            return new DeviationReport(null, true, $"vertex comparison failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static Geometry Sample(Geometry geometry, int maximum)
    {
        var stride = Math.Max(1, (int)Math.Ceiling(geometry.NumPoints / (double)maximum));
        var filter = new SampleFilter(stride);
        geometry.Apply(filter);
        return geometry.Factory.CreateMultiPoint(filter.Points.ToArray());
    }

    private static string Format(double? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? "not-evaluated";
    private static double MiB(long bytes) => bytes / 1024.0 / 1024.0;

    private static T? Stage<T>(string name, Func<T> action, List<StageReport> reports, bool comparison = false) where T : class
    {
        var watch = Stopwatch.StartNew();
        var allocatedBefore = GC.GetTotalAllocatedBytes(true);
        T? value = null;
        Exception? error = null;
        try { value = action(); }
        catch (Exception ex) { error = ex; }
        finally
        {
            watch.Stop();
            var report = new StageReport(name, watch.Elapsed.TotalMilliseconds,
                GC.GetTotalAllocatedBytes(true) - allocatedBefore, error, comparison);
            reports.Add(report);
            Console.WriteLine($"    STAGE {name} elapsed={report.ElapsedMilliseconds:0.##}ms allocated={MiB(report.AllocatedBytes):0.##}MiB status={(error is null ? "ok" : $"FAIL {error.GetType().Name}: {error.Message}")}");
        }
        return value;
    }

    private static void PrintReports(List<StageReport> reports)
    {
        var failed = reports.Where(report => report.Error is not null).ToArray();
        if (failed.Length > 0)
            foreach (var report in failed)
                Console.WriteLine($"    {(report.Comparison ? "FAILED COMPARISON REFERENCE" : "FAILED CALCULATION")} {report.Name}: {report.Error!.GetType().Name}: {report.Error.Message} elapsed={report.ElapsedMilliseconds:0.##}ms allocated={MiB(report.AllocatedBytes):0.##}MiB");
    }

    private static SpatialContext2D CreateContext(BoundingBox2D box)
    {
        var xs = new List<double>(4);
        var ys = new List<double>(4);
        foreach (var (x, y) in new[] { (box.MinX, box.MinY), (box.MinX, box.MaxY), (box.MaxX, box.MinY), (box.MaxX, box.MaxY) })
        {
            if (!SpatialReferenceTransform.TryTransformXY("EPSG:4326", "EPSG:3857", x, y, out var projectedX, out var projectedY))
                throw new InvalidDataException("The benchmark context could not be projected.");
            xs.Add(projectedX); ys.Add(projectedY);
        }
        var projected = new BoundingBox2D(xs.Min(), ys.Min(), xs.Max(), ys.Max());
        var boxes = new Dictionary<string, BoundingBox2D> { ["EPSG:4326"] = box, ["EPSG:3857"] = projected };
        return new SpatialContext2D("EPSG:3857", projected, projected, box,
            new Coordinate2D(projected.MinX, projected.MinY), false, boxes);
    }

    private static void CollectGarbage()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private sealed record StageReport(string Name, double ElapsedMilliseconds, long AllocatedBytes, Exception? Error, bool Comparison);
    private sealed record ScenarioResult(int Failures, int IncompleteComparisons);
    private sealed record IterationResult(IReadOnlyList<Geometry>? Plans, int CalculationFailures, int ComparisonFailures, int IncompleteComparisons);
    private sealed record ComparisonReport(bool IsFailure, bool IsComplete);
    private sealed record DeviationReport(double? Value, bool Failed, string Note);

    private sealed record GeometryMetrics(bool Valid, int Parts, int Holes, int Points, int MaxPartPoints, double Area)
    {
        public static GeometryMetrics Capture(Geometry geometry)
        {
            var parts = 0; var holes = 0; var maxPart = 0;
            void Visit(Geometry current)
            {
                if (current is Polygon polygon)
                {
                    parts++; holes += polygon.NumInteriorRings; maxPart = Math.Max(maxPart, polygon.NumPoints);
                }
                else if (current is GeometryCollection collection)
                    for (var i = 0; i < collection.NumGeometries; i++) Visit(collection.GetGeometryN(i));
            }
            Visit(geometry);
            return new GeometryMetrics(geometry.IsValid, parts, holes, geometry.NumPoints, maxPart, geometry.Area);
        }
        /// <summary>Sums per-group metrics into aggregate repeat metrics without building or overlaying an aggregate GeometryCollection.</summary>
        public static GeometryMetrics Aggregate(IReadOnlyList<Geometry> plans)
        {
            var valid = true; var parts = 0; var holes = 0; var points = 0; var maxPart = 0; var area = 0.0;
            foreach (var plan in plans)
            {
                var metrics = Capture(plan);
                valid &= metrics.Valid;
                parts += metrics.Parts;
                holes += metrics.Holes;
                points += metrics.Points;
                maxPart = Math.Max(maxPart, metrics.MaxPartPoints);
                area += metrics.Area;
            }
            return new GeometryMetrics(valid, parts, holes, points, maxPart, area);
        }
        public override string ToString() => FormattableString.Invariant($"valid={Valid} parts={Parts} holes={Holes} points={Points} maxPartPoints={MaxPartPoints} area={Area:R}");
    }

    private sealed record StatisticsSnapshot(
        double Union, double Clip, double Cleanup, double Smoothing, double Assembly, double Topology,
        double CoverageBoundary, double CoverageNesting, double ApproximationMilliseconds,
        int UnionOperations, int BufferOperations, int IntersectionOperations,
        int CoverageAssemblies, int CoverageFallbacks, int EarlyGroups, int TiledGroups,
        long PeakInput, long PeakOutput, long EnvelopeComparisons,
        long CleanupInput, long CleanupOutput, long SmoothingInput, long SmoothingOutput,
        long ApproximationRemoved, double ApproximationAreaUsed, double ApproximationMaxDeviation,
        long PeakValidation, long PeakManagedIndex, double SnapDeviation)
    {
        public static StatisticsSnapshot Capture(OsmGeometryStatistics statistics) => new(
            statistics.RoadUnionMilliseconds, statistics.RoadClipMilliseconds,
            statistics.RoadCleanupMilliseconds, statistics.RoadSmoothingMilliseconds,
            statistics.RoadAssemblyMilliseconds, statistics.TopologyMilliseconds,
            statistics.RoadCoverageBoundaryMilliseconds, statistics.RoadCoverageNestingMilliseconds,
            statistics.RoadApproximationMilliseconds,
            statistics.UnionOperations, statistics.BufferOperations, statistics.IntersectionOperations,
            statistics.RoadCoverageAssemblies, statistics.RoadCoverageFallbacks,
            statistics.RoadEarlySubdivisionGroups, statistics.RoadTiledGroups,
            statistics.PeakOperationInputCoordinates, statistics.PeakOperationOutputCoordinates,
            statistics.EnvelopeComparisons,
            statistics.RoadCleanupInputCoordinates, statistics.RoadCleanupOutputCoordinates,
            statistics.RoadSmoothingInputCoordinates, statistics.RoadSmoothingOutputCoordinates,
            statistics.RoadApproximationRemovedCoordinates, statistics.RoadApproximationAreaUsed,
            statistics.RoadApproximationMaxVertexDeviation, statistics.PeakValidationCoordinates,
            statistics.PeakManagedIndexEntries, statistics.RoadCoverageSnapMaxVertexDeviation);
        public static StatisticsSnapshot operator -(StatisticsSnapshot left, StatisticsSnapshot right) => new(
            left.Union - right.Union, left.Clip - right.Clip, left.Cleanup - right.Cleanup,
            left.Smoothing - right.Smoothing, left.Assembly - right.Assembly, left.Topology - right.Topology,
            left.CoverageBoundary - right.CoverageBoundary, left.CoverageNesting - right.CoverageNesting,
            left.ApproximationMilliseconds - right.ApproximationMilliseconds,
            left.UnionOperations - right.UnionOperations, left.BufferOperations - right.BufferOperations,
            left.IntersectionOperations - right.IntersectionOperations,
            left.CoverageAssemblies - right.CoverageAssemblies, left.CoverageFallbacks - right.CoverageFallbacks,
            left.EarlyGroups - right.EarlyGroups, left.TiledGroups - right.TiledGroups,
            Math.Max(left.PeakInput, right.PeakInput), Math.Max(left.PeakOutput, right.PeakOutput),
            left.EnvelopeComparisons - right.EnvelopeComparisons,
            left.CleanupInput - right.CleanupInput, left.CleanupOutput - right.CleanupOutput,
            left.SmoothingInput - right.SmoothingInput, left.SmoothingOutput - right.SmoothingOutput,
            left.ApproximationRemoved - right.ApproximationRemoved,
            left.ApproximationAreaUsed - right.ApproximationAreaUsed,
            Math.Max(left.ApproximationMaxDeviation, right.ApproximationMaxDeviation),
            Math.Max(left.PeakValidation, right.PeakValidation), Math.Max(left.PeakManagedIndex, right.PeakManagedIndex),
            Math.Max(left.SnapDeviation, right.SnapDeviation));
        public override string ToString() => FormattableString.Invariant(
            $"stageWall union={Union:0.##}ms clip={Clip:0.##}ms cleanup={Cleanup:0.##}ms smoothing={Smoothing:0.##}ms assembly={Assembly:0.##}ms topologyTotal(inclusive; never added to stages)={Topology:0.##}ms operations=u{UnionOperations}/b{BufferOperations}/i{IntersectionOperations} peakOperationSoFar={PeakInput}/{PeakOutput} early={EarlyGroups} tiled={TiledGroups}");
        public string Details() => FormattableString.Invariant(
            $"coverage=ok{CoverageAssemblies}/fallback{CoverageFallbacks} assemblySubsteps(inclusive; nesting includes InteriorPoint topology) boundary={CoverageBoundary:0.##}ms nesting={CoverageNesting:0.##}ms approximation={ApproximationMilliseconds:0.##}ms coordinates=cleanup:{CleanupInput}/{CleanupOutput},smoothing:{SmoothingInput}/{SmoothingOutput} removed={ApproximationRemoved} areaUsed={ApproximationAreaUsed:R} maxDeviationSoFar={ApproximationMaxDeviation:R} snapDeviationSoFar={SnapDeviation:R} validationSoFar={PeakValidation} indexEntriesSoFar={PeakManagedIndex} envelope={EnvelopeComparisons}");
        public bool HasDetails => CoverageAssemblies != 0 || CoverageFallbacks != 0 || CleanupInput != 0 || SmoothingInput != 0;
    }

    private sealed class SampleFilter : ICoordinateSequenceFilter
    {
        private readonly long _stride;
        private long _index;
        internal List<NetTopologySuite.Geometries.Point> Points { get; } = new();
        internal SampleFilter(long stride) { _stride = stride; }
        public bool Done => false;
        public bool GeometryChanged => false;
        public void Filter(CoordinateSequence sequence, int i)
        {
            if (_index++ % _stride == 0) Points.Add(new NetTopologySuite.Geometries.Point(sequence.GetCoordinate(i)));
        }
    }
}
