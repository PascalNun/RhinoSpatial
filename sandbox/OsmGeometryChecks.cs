using System.Diagnostics;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NetTopologySuite.Operation.Buffer;
using NetTopologySuite.Operation.Union;
using RhinoSpatial.Core;
using System.Reflection;

namespace RhinoSpatial.Sandbox;

internal static class OsmGeometryChecks
{
    private static readonly GeometryFactory Factory = new();
    private static Polygon Box(double x, double y, double width = 2, double height = 2) => Factory.CreatePolygon(new[]
    {
        new Coordinate(x,y),new Coordinate(x+width,y),new Coordinate(x+width,y+height),new Coordinate(x,y+height),new Coordinate(x,y)
    });
    private static Polygon Courtyard(double x = 0, double y = 0) => Factory.CreatePolygon(
        Factory.CreateLinearRing(Box(x,y,10,10).ExteriorRing.Coordinates),
        new[] { Factory.CreateLinearRing(Box(x+3,y+3,4,4).ExteriorRing.Coordinates) });
    private static void Need(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Limit(Action run)
    { try { run(); } catch (ServiceLimitException) { return; } throw new Exception("Geometry limit was bypassed"); }
    private static void Canceled(Action run)
    { try { run(); } catch (OperationCanceledException) { return; } throw new Exception("Geometry cancellation was ignored"); }
    private static void CoverageFallback(Action run)
    {
        try { run(); }
        catch (Exception ex) when (ex.GetType().Name == "RoadCoverageFallbackException") { return; }
        throw new Exception("Ambiguous road coverage did not use the guarded fallback");
    }
    private static void CoverageResource(Action run)
    {
        try { run(); }
        catch (Exception ex) when (ex.GetType().Name == "RoadCoverageResourceException") { return; }
        throw new Exception("Road coverage resource exhaustion did not use the guarded fallback");
    }

    // Exercise the private assembly boundary without a million-point fixture.
    private static Geometry InvokeAssembly(OsmGeometryProcessor processor, Geometry region,
        IReadOnlyList<Geometry> outputs, CancellationToken token = default)
    {
        var method = typeof(OsmGeometryProcessor).GetMethod("AssembleRoadTiles", BindingFlags.NonPublic | BindingFlags.Instance)!;
        try { return (Geometry)method.Invoke(processor, new object[] { region, outputs, token })!; }
        catch (TargetInvocationException ex) when (ex.InnerException is not null) { throw ex.InnerException; }
    }

    private static ServiceLimitException AssemblyError(OsmGeometryProcessor processor, Geometry region,
        IReadOnlyList<Geometry> outputs)
    {
        try { InvokeAssembly(processor, region, outputs); }
        catch (ServiceLimitException ex) { return ex; }
        throw new Exception("The road tile assembly limit was bypassed");
    }

    private static Geometry InvokeRoadBatchAssembly(OsmGeometryProcessor processor, IReadOnlyList<Geometry> outputs)
    {
        var method = typeof(OsmGeometryProcessor).GetMethod("AssembleDefaultRoadBatches", BindingFlags.NonPublic | BindingFlags.Instance)!;
        try { return (Geometry)method.Invoke(processor, new object[] { outputs, CancellationToken.None })!; }
        catch (TargetInvocationException ex) when (ex.InnerException is not null) { throw ex.InnerException; }
    }

    private static Geometry InvokeRoadCoverage(OsmGeometryProcessor processor, IReadOnlyList<Geometry> outputs,
        long outputLimit, CancellationToken token = default)
    {
        var method = typeof(OsmGeometryProcessor).GetMethod("AssembleDefaultRoadCoverage", BindingFlags.NonPublic | BindingFlags.Instance)!;
        try
        {
            return (Geometry)method.Invoke(processor, new object[] { outputs, outputs.Sum(geometry => geometry.Area), outputLimit, token })!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null) { throw ex.InnerException; }
    }

    private static Geometry InvokeRoadPlanValidation(OsmGeometryProcessor processor, Geometry geometry)
    {
        var method = typeof(OsmGeometryProcessor).GetMethod("ValidateRoadPlanResult", BindingFlags.NonPublic | BindingFlags.Instance)!;
        try { return (Geometry)method.Invoke(processor, new object[] { geometry, CancellationToken.None })!; }
        catch (TargetInvocationException ex) when (ex.InnerException is not null) { throw ex.InnerException; }
    }

    private static Geometry InvokeEarlyRoadTiling(OsmGeometryProcessor processor, IReadOnlyList<Geometry> group,
        double cleanup, double smoothing)
    {
        var method = typeof(OsmGeometryProcessor).GetMethod("ShapeRoadTiled", BindingFlags.NonPublic | BindingFlags.Instance)!;
        try { return (Geometry)method.Invoke(processor, new object[] { group[0], cleanup, smoothing, CancellationToken.None, group })!; }
        catch (TargetInvocationException ex) when (ex.InnerException is not null) { throw ex.InnerException; }
    }

    private static Geometry SampleGeometry(Geometry geometry, int maximum)
    {
        var coordinates = geometry.Coordinates;
        var stride = Math.Max(1, (int)Math.Ceiling(coordinates.Length / (double)maximum));
        return Factory.CreateMultiPoint(coordinates.Where((_, index) => index % stride == 0)
            .Select(coordinate => Factory.CreatePoint(coordinate)).ToArray());
    }

    private static (int Polygons, int Holes) Topology(Geometry geometry)
    {
        if (geometry is Polygon polygon) return (1, polygon.NumInteriorRings);
        if (geometry is not GeometryCollection collection) return (0, 0);
        var parts = 0; var holes = 0;
        for (var index = 0; index < collection.NumGeometries; index++)
        {
            var child = Topology(collection.GetGeometryN(index));
            parts += child.Polygons; holes += child.Holes;
        }
        return (parts, holes);
    }

    private static void Equal(Geometry actual, Geometry expected)
    {
        Need(actual.IsValid && expected.IsValid, "Invalid comparison geometry");
        Need(actual.SymmetricDifference(expected).Area < 1e-8 && actual.Distance(expected) < 1e-8, "Grouped operations changed geometry");
    }
    private static Geometry MergeGroups(OsmGeometryProcessor processor, IReadOnlyList<Geometry> input, double influence = 0, CancellationToken token = default)
    {
        var output = processor.Partition(input,influence,token).Select(group => processor.Union(group,token)).ToList();
        return output.Count == 0 ? Factory.CreateGeometryCollection() : UnaryUnionOp.Union(output);
    }

    private static List<Geometry> Grid(int size, OsmGeometryProcessor processor)
    {
        var roads = new List<Geometry>(2 * size * size);
        var width = new BufferParameters { EndCapStyle = EndCapStyle.Flat, QuadrantSegments = 18, MitreLimit = 2 };
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            var start = new Coordinate(60 * x, 60 * y);
            foreach (var end in new[] { new Coordinate(start.X + 60, start.Y), new Coordinate(start.X, start.Y + 60) })
                roads.Add(processor.Buffer(Factory.CreateLineString(new[] { start, end }), 3.5, width));
        }
        return roads;
    }

    private static List<Geometry> DenseCenteredRoadGrid(int segments, OsmGeometryProcessor processor)
    {
        var roads = new List<Geometry>(6);
        var parameters = new BufferParameters { EndCapStyle = EndCapStyle.Flat, QuadrantSegments = 18, MitreLimit = 2, SimplifyFactor = 0 };
        var widths = new[] { 3.5, 5.0, 7.0 };
        for (var index = -1; index <= 1; index++)
        {
            var offset = 60 * index;
            var width = widths[index + 1] / 2;
            foreach (var (start, end) in new[]
                     {
                         (new Coordinate(-100, offset), new Coordinate(100, offset)),
                         (new Coordinate(offset, -100), new Coordinate(offset, 100))
                     })
            {
                var points = Enumerable.Range(0, segments + 1).Select(i =>
                {
                    var t = i / (double)segments;
                    // Zero at endpoints and every grid intersection; non-collinear
                    // samples survive the initial buffer instead of being collapsed.
                    var wave = 0.05 * Math.Sin(2 * Math.PI * t) * Math.Sin(20 * Math.PI * t);
                    return new Coordinate(
                        start.X + (end.X - start.X) * t + (start.Y == end.Y ? 0 : wave),
                        start.Y + (end.Y - start.Y) * t + (start.Y == end.Y ? wave : 0));
                }).ToArray();
                roads.Add(processor.Buffer(Factory.CreateLineString(points), width, parameters));
            }
        }
        return roads;
    }

    private static NetTopologySuite.Geometries.LinearRing DenseBox(double x, double y, double width, double height, int segments)
    {
        var points = new List<Coordinate>();
        void Edge(Coordinate start, Coordinate end)
        {
            for (var i = 0; i < segments; i++)
            {
                var t = (double)i / segments;
                points.Add(new Coordinate(start.X + (end.X - start.X) * t, start.Y + (end.Y - start.Y) * t));
            }
        }
        var lowerLeft = new Coordinate(x, y);
        var lowerRight = new Coordinate(x + width, y);
        var upperRight = new Coordinate(x + width, y + height);
        var upperLeft = new Coordinate(x, y + height);
        Edge(lowerLeft, lowerRight); Edge(lowerRight, upperRight);
        Edge(upperRight, upperLeft); Edge(upperLeft, lowerLeft);
        points.Add(points[0]);
        return Factory.CreateLinearRing(points.ToArray());
    }

    private static Polygon DenseRoadRegion(double offsetX = 0, double offsetY = 0)
    {
        var shell = DenseBox(offsetX, offsetY, 400, 400, 1100);
        var holes = Enumerable.Range(0, 64)
            .Select(i => DenseBox(offsetX + 20 + i % 8 * 45, offsetY + 20 + i / 8 * 45, 12, 12, 50))
            .ToArray();
        return Factory.CreatePolygon(shell, holes);
    }

    private static bool ComparePlans(Geometry a, Geometry b) =>
        a.IsValid && b.IsValid && a.Normalized().EqualsExact(b.Normalized(), 1e-8);

    private static Geometry ContinuousRoad(Geometry input, double cleanup, double smoothing)
    {
        var clean = new BufferParameters { QuadrantSegments = 16, MitreLimit = 2 };
        var smooth = new BufferParameters { QuadrantSegments = 36, MitreLimit = 2 };
        var expanded = BufferOp.Buffer(input, cleanup, clean);
        var contracted = BufferOp.Buffer(expanded, -cleanup, clean);
        var eroded = BufferOp.Buffer(contracted, -smoothing, smooth);
        return eroded.IsEmpty ? contracted : BufferOp.Buffer(eroded, smoothing, smooth);
    }

    private static Geometry ContinuousRoadWithFallback(Geometry input, double cleanup, double smoothing)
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
        return Pair(Pair(input, cleanup, clean), -smoothing, smooth);
    }

    public static void ProbeRoads()
    {
        var processor = new OsmGeometryProcessor();
        var timer = Stopwatch.StartNew();
        var input = Grid(100, processor);
        var group = processor.Partition(input, 4.13).Single();
        var result = (Polygon)processor.BuildRoadPlan(group, 1.68, 2.45);
        timer.Stop();
        Need(result.IsValid && result.NumInteriorRings == 9801, "The grid lost one or more blocks");
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            segments = input.Count, result.NumInteriorRings, result.NumPoints, result.Area,
            elapsedMilliseconds = timer.ElapsedMilliseconds, processor.Statistics
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    public static void Run()
    {
        int count=0;
        void Check(string name, Action run) { run(); count++; Console.WriteLine("PASS "+name); }
        Check("Reused layers count toward the shared input limit", () =>
        {
            var processor = new OsmGeometryProcessor(new() { MaximumInputCoordinates = 9 });
            processor.AccountReusedLayer(5);
            Limit(() => processor.Partition(new Geometry[] { Box(0, 0) }));
            Limit(() => processor.AccountReusedLayer(5));
            Need(processor.Statistics.InputCoordinates == 5 && processor.Statistics.ReusedLayers == 1, "Wrong reuse count");
        });
        Check("Recovery counts restore into a fresh processor", () =>
        {
            var cached = new OsmGeometryProcessor();
            cached.AccountRecovery(2, 3, 4);
            var restored = new OsmGeometryProcessor();
            restored.AccountRecovery(cached.Statistics.RoadBlocks, cached.Statistics.RoadTiledGroups,
                cached.Statistics.UnionRetries);
            Need(restored.Statistics.RoadBlocks == 2 && restored.Statistics.RoadTiledGroups == 3 &&
                restored.Statistics.UnionRetries == 4, "Recovery counts were not restored");
            restored.AccountRecovery(1, 1, 1);
            Need(restored.Statistics.RoadBlocks == 3 && restored.Statistics.RoadTiledGroups == 4 &&
                restored.Statistics.UnionRetries == 5, "Recovery counts did not accumulate");
            var rejected = false;
            try { restored.AccountRecovery(-1, 0, 0); }
            catch (ArgumentOutOfRangeException) { rejected = true; }
            Need(rejected, "Negative recovery counts were accepted");
        });
        Check("Overlapping, touching and disjoint regions match global union",()=>
        {
            Geometry[] input={Box(0,0),Box(1,0),Box(3,0),Box(20,0),Box(20,1),Box(-20,5)};
            var processor=new OsmGeometryProcessor();Equal(MergeGroups(processor,input),UnaryUnionOp.Union(input));Need(processor.Statistics.Groups==3,"Wrong spatial groups");
        });
        Check("Courtyard and nested island topology survive grouped union",()=>
        {
            Geometry[] input={Courtyard(),Box(4,4,2,2),Courtyard(30,0)};
            var processor=new OsmGeometryProcessor();var result=MergeGroups(processor,input);
            Equal(result,UnaryUnionOp.Union(input));Need(Math.Abs(result.Area-172)<1e-8,"Courtyard or island area changed");
            Need(!result.Contains(Factory.CreatePoint(new Coordinate(3.5,3.5)))&&result.Contains(Factory.CreatePoint(new Coordinate(5,5))),"Hole/island containment changed");
        });
        Check("Expanded envelopes retain neighbors that can join during cleanup",()=>
        {
            Geometry[] input={Box(0,0),Box(3,0),Box(20,0)};var processor=new OsmGeometryProcessor();var groups=processor.Partition(input,.6);
            Need(groups.Count==2&&groups[0].Count==2,"Cleanup neighbors partitioned apart");
            var parameters=new BufferParameters{QuadrantSegments=8};
            var actual=UnaryUnionOp.Union(groups.Select(g=>processor.Buffer(processor.Union(g),.6,parameters)).ToList());
            Equal(actual,BufferOp.Buffer(UnaryUnionOp.Union(input),.6,parameters));
        });
        Check("Grouping order is stable and inputs remain unchanged",()=>
        {
            Geometry[] input={Box(20,0),Box(0,0),Box(21,0),Box(1,0)};var originals=input.Select(g=>g.AsText()).ToArray();var processor=new OsmGeometryProcessor();
            for(var pass=0;pass<2;pass++)
            {
                var groups=processor.Partition(input);Need(groups.Count==2&&ReferenceEquals(groups[0][0],input[0])&&ReferenceEquals(groups[0][1],input[2])&&ReferenceEquals(groups[1][0],input[1]),"Partition order changed");
                foreach(var group in groups)processor.Union(group);
            }
            Need(input.Select(g=>g.AsText()).SequenceEqual(originals),"Input geometry mutated");
        });
        Check("A connected road grid retains its blocks, widths and continuous boundaries", () =>
        {
            var processor = new OsmGeometryProcessor(new() { MaximumComponentCoordinates = 250, UnionChunkCoordinates = 125 });
            var roads = Grid(9, processor);
            var group = processor.Partition(roads, 4.13).Single();
            var result = processor.BuildRoadPlan(group, 1.68, 2.45);
            var reference = ContinuousRoad(UnaryUnionOp.Union(roads), 1.68, 2.45);
            Need(result is Polygon { NumInteriorRings: 64 } && processor.Statistics.RoadBlocks == 64, "Block path not exercised");
            Need(result.IsValid && ComparePlans(result, reference), "Seams or changed coordinates in the road grid");
            Need(result.Covers(Factory.CreatePoint(new Coordinate(30, 63.49))) &&
                !result.Covers(Factory.CreatePoint(new Coordinate(30, 63.51))), "Straight road width changed");
        });
        Check("Variable block shapes match the continuous road outline", () =>
        {
            var blocks = Enumerable.Range(0, 64).Select(i =>
                Box(10 + i % 8 * 30, 10 + i / 8 * 30, 10 + i % 5, 12 + i % 3).Shell).ToArray();
            blocks[0] = Factory.CreateLinearRing(new Coordinate[]
            {
                new(10, 10), new(21, 10), new(24, 21), new(17, 18), new(12, 24), new(10, 10)
            });
            var region = Factory.CreatePolygon(Box(0, 0, 250, 250).Shell, blocks);
            var processor = new OsmGeometryProcessor();
            var result = processor.BuildRoadPlan(new Geometry[] { region }, 1.68, 2.45);
            var expected = ContinuousRoad(region, 1.68, 2.45);
            Need(processor.Statistics.RoadBlocks == 64 && ComparePlans(result, expected), "Block geometry changed");
        });
        Check("Interacting road boundaries use the continuous result", () =>
        {
            var blocks = Enumerable.Range(0, 64).Select(i =>
                Box(10 + i % 8 * 20, 10 + i / 8 * 20, i == 0 ? 17 : 10, 10).Shell).ToArray();
            var region = Factory.CreatePolygon(Box(0, 0, 180, 180).Shell, blocks);
            var processor = new OsmGeometryProcessor();
            var actual = processor.BuildRoadPlan(new Geometry[] { region }, 1.68, 2.45);
            Need(processor.Statistics.RoadBlocks == 0 && ComparePlans(actual, ContinuousRoad(region, 1.68, 2.45)),
                "Overlapping blocks were treated as separate holes");
        });
        Check("Multipart roads retain continuous interactions", () =>
        {
            Geometry[] roads = { Box(0, 0, 10, 10), Box(11, 0, 10, 10) };
            var processor = new OsmGeometryProcessor();
            var actual = processor.BuildRoadPlan(roads, 1.68, 2.45);
            var expected = ContinuousRoad(UnaryUnionOp.Union(roads), 1.68, 2.45);
            Equal(actual, expected);
        });
        Check("Large road tiles match the continuous outline", () =>
        {
            var region = DenseRoadRegion();
            var processor = new OsmGeometryProcessor();
            var actual = processor.BuildRoadPlan(new Geometry[] { region }, .5, .75);
            var expected = ContinuousRoad(region, .5, .75);
            Need(processor.Statistics.IntersectionOperations >= 16 && processor.Statistics.RoadBlocks == 0 &&
                processor.Statistics.RoadTiledGroups == 1, "The large road region did not exercise bounded tiling");
            Equal(actual, expected);
        });
        Check("Multipart road tiling matches the continuous outline", () =>
        {
            Geometry[] roads = { DenseRoadRegion(), DenseRoadRegion(405, 0) };
            var processor = new OsmGeometryProcessor();
            var actual = processor.BuildRoadPlan(roads, .5, .75);
            var expected = ContinuousRoad(UnaryUnionOp.Union(roads), .5, .75);
            Need(processor.Statistics.IntersectionOperations >= 32 && processor.Statistics.RoadTiledGroups == 1,
                "The multipart road region did not exercise tiling");
            Need(actual.IsValid && expected.IsValid, "Invalid multipart tiling comparison geometry");
            var difference = actual.SymmetricDifference(expected);
            Need(difference.Area <= Math.Max(1e-8, expected.Area * 1e-7),
                $"Multipart tiling changed the continuous outline by {difference.Area:R} square units");
        });
        Check("Tiling applies empty-buffer fallback to the whole geometry", () =>
        {
            Geometry[] roads = { DenseRoadRegion(), Box(10000, 10000, .01, .01) };
            var merged = UnaryUnionOp.Union(roads);
            var processor = new OsmGeometryProcessor();
            var actual = processor.BuildRoadPlan(roads, .5, .75);
            var expected = ContinuousRoadWithFallback(merged, .5, .75);
            Need(processor.Statistics.RoadTiledGroups == 1, "The fallback counterexample did not exercise tiling");
            Need(Topology(actual) == Topology(expected) && actual.NumGeometries == 1,
                "A tile-local empty buffer retained a part that the whole operation dropped");
            Equal(actual, expected);
        });
        Check("Road assembly rejects unmerged collections and singleton budget bypasses", () =>
        {
            var processor = new OsmGeometryProcessor(new()
            {
                MaximumComponentCoordinates = 10, MaximumOperationCoordinates = 10,
                MaximumOutputCoordinates = 100, MaximumInputCoordinates = 1000,
                UnionChunkCoordinates = 5
            });
            var left = Factory.CreatePolygon(new[]
            {
                new Coordinate(0, 0), new Coordinate(1, 0), new Coordinate(2, 0),
                new Coordinate(2, 2), new Coordinate(0, 2), new Coordinate(0, 0)
            });
            var right = (Geometry)left.Copy();
            try
            {
                InvokeRoadBatchAssembly(processor, new[] { left, right });
                throw new Exception("An unmerged overlapping collection was returned");
            }
            catch (ServiceLimitException ex)
            {
                Need(ex.Message.Contains("cannot reduce", StringComparison.Ordinal) &&
                    ex.Message.Contains("No unmerged collection", StringComparison.Ordinal),
                    "The no-progress assembly failure was not explicit");
            }
            var nested = Factory.CreateGeometryCollection(new[] { left, right });
            try
            {
                InvokeRoadBatchAssembly(processor, new Geometry[] { nested });
                throw new Exception("A singleton exceeded its aggregate input budget");
            }
            catch (ServiceLimitException ex)
            {
                Need(ex.Message.Contains("input coordinate budget", StringComparison.Ordinal) &&
                    ex.Message.Contains("12 > 10", StringComparison.Ordinal),
                    "The singleton input cap was not enforced");
            }
            try
            {
                InvokeRoadPlanValidation(new OsmGeometryProcessor(), nested);
                throw new Exception("An unmerged road-plan collection was accepted");
            }
            catch (InvalidDataException ex)
            {
                Need(ex.Message.Contains("No unmerged collection", StringComparison.Ordinal),
                    "The road-plan collection rejection was not explicit");
            }
            var invalid = Factory.CreatePolygon(new[]
            {
                new Coordinate(0, 0), new Coordinate(2, 2), new Coordinate(0, 2),
                new Coordinate(2, 0), new Coordinate(0, 0)
            });
            var invalidProcessor = new OsmGeometryProcessor();
            try
            {
                InvokeAssembly(invalidProcessor, Box(0, 0), new Geometry[] { invalid });
                throw new Exception("Invalid assembly input reached topology");
            }
            catch (InvalidDataException)
            {
                Need(invalidProcessor.Statistics.UnionOperations == 0,
                    "Invalid assembly input was not rejected before union");
            }
        });
        Check("Road plan aggregate cap covers block-wise assembly", () =>
        {
            var baseline = new OsmGeometryProcessor();
            var roads = Grid(9, baseline);
            var group = baseline.Partition(roads, 4.13).Single();
            var complete = baseline.BuildRoadPlan(group, 1.68, 2.45);
            var merged = baseline.MergeRoadGroup(group);
            Need(complete.NumPoints > merged.NumPoints, "The block fixture did not amplify its output coordinates");
            var limited = new OsmGeometryProcessor(new() { MaximumOutputCoordinates = complete.NumPoints - 1 });
            try
            {
                limited.BuildRoadPlan(group, 1.68, 2.45);
                throw new Exception("The block-wise path bypassed the aggregate output cap");
            }
            catch (ServiceLimitException ex)
            {
                Need(ex.Message.Contains("aggregate output coordinate budget", StringComparison.Ordinal) &&
                    limited.Statistics.RoadBlocks == 64,
                    "The aggregate cap did not guard the completed block-wise plan");
            }
        });
        Check("Early road tiling rejects ambiguous and mixed empty-pair fallbacks", () =>
        {
            void Reject(Geometry[] group)
            {
                try
                {
                    InvokeEarlyRoadTiling(new OsmGeometryProcessor(), group, .1, 2);
                    throw new Exception("Early tiling returned an incomplete or unshaped fallback");
                }
                catch (InvalidDataException ex)
                {
                    Need(ex.Message.Contains("No partial or unshaped geometry", StringComparison.Ordinal),
                        "The early fallback failure was not explicit");
                }
            }
            Reject(new Geometry[] { Box(0, 0, 1, 1), Box(100, 100, 1, 1) });
            Reject(new Geometry[] { Box(0, 0, 10, 10), Box(100, 100, .01, .01) });
        });
        Check("Early road subdivision preserves crossings, openings and zero-distance exactness", () =>
        {
            var preparation = new OsmGeometryProcessor();
            var roads = DenseCenteredRoadGrid(12000, preparation);
            Need(roads.Sum(road => (long)road.NumPoints) > new OsmGeometryPolicy().MaximumOperationCoordinates,
                "The early-subdivision fixture did not exceed the operation budget");
            using var cancel = new CancellationTokenSource();
            var intersections = 0;
            var canceled = new OsmGeometryProcessor(progress: text =>
            {
                if (text.Contains("intersection", StringComparison.Ordinal) && ++intersections == 3)
                    cancel.Cancel();
            });
            Canceled(() => canceled.BuildRoadPlan(roads, 1.68, 2.45, cancel.Token));

            var processor = new OsmGeometryProcessor();
            var actual = processor.BuildRoadPlan(roads, 1.68, 2.45);
            Need(processor.Statistics.RoadEarlySubdivisionGroups == 1,
                "The connected dense grid did not use early subdivision");
            var merged = UnaryUnionOp.Union(roads);
            var expected = ContinuousRoadWithFallback(merged, 1.68, 2.45);
            Need(actual.IsValid && expected.IsValid && Topology(actual) == Topology(expected),
                "Early subdivision changed road parts or openings");
            var areaResidual = Math.Abs(actual.Area - expected.Area) / Math.Max(actual.Area, expected.Area);
            var forward = OsmGeometryTolerance.MeasureVertexDeviation(SampleGeometry(actual, 256), expected);
            var reverse = OsmGeometryTolerance.MeasureVertexDeviation(SampleGeometry(expected, 256), actual);
            Need(areaResidual <= OsmGeometryTolerance.MaximumRelativeAreaResidual &&
                forward <= OsmGeometryTolerance.MaximumVertexDeviationMapUnits &&
                reverse <= OsmGeometryTolerance.MaximumVertexDeviationMapUnits,
                $"Early subdivision exceeded its geometry tolerance: area={areaResidual:R}, vertices={forward:R}/{reverse:R}");

            var zero = new OsmGeometryProcessor().BuildRoadPlan(roads, 0, 0);
            var zeroAreaResidual = Math.Abs(zero.Area - merged.Area) / Math.Max(zero.Area, merged.Area);
            Need(zero.IsValid && Topology(zero) == Topology(merged) && zeroAreaResidual <= 1e-7 &&
                OsmGeometryTolerance.MeasureVertexDeviation(SampleGeometry(zero, 256), merged) <= 1e-8 &&
                OsmGeometryTolerance.MeasureVertexDeviation(SampleGeometry(merged, 256), zero) <= 1e-8,
                "Zero-distance processing did not retain the exact merged road geometry");
        });
        Check("Recorded road tiling stays within accepted numerical tolerance", () =>
        {
            var reader = new WKTReader();
            var actual = reader.Read(File.ReadAllText(Path.Combine("sandbox", "fixtures", "osm-road-tolerance-left.wkt")));
            var expected = reader.Read(File.ReadAllText(Path.Combine("sandbox", "fixtures", "osm-road-tolerance-right.wkt")));
            Need(actual.IsValid && expected.IsValid && Topology(actual) == Topology(expected),
                "The recorded tolerance crop changed validity or topology");
            var forward = OsmGeometryTolerance.MeasureVertexDeviation(actual, expected);
            var reverse = OsmGeometryTolerance.MeasureVertexDeviation(expected, actual);
            Need(forward <= OsmGeometryTolerance.MaximumVertexDeviationMapUnits &&
                reverse <= OsmGeometryTolerance.MaximumVertexDeviationMapUnits,
                $"Road tiling exceeded its vertex tolerance: {forward:R}/{reverse:R}");
            var residual = OsmGeometryTolerance.RelativeAreaResidual(actual, expected);
            Need(residual <= OsmGeometryTolerance.MaximumRelativeAreaResidual,
                $"Road tiling exceeded its area tolerance: {residual:R}");
        });
        Check("Cancellation stops road tiling without returning partial tiles", () =>
        {
            using var cancel = new CancellationTokenSource();
            var intersections = 0;
            var processor = new OsmGeometryProcessor(progress: text =>
            {
                if (text.Contains("intersection", StringComparison.Ordinal) && ++intersections == 3)
                    cancel.Cancel();
            });
            var region = DenseRoadRegion();
            Canceled(() => processor.BuildRoadPlan(new Geometry[] { region }, .5, .75, cancel.Token));
            Need(processor.Statistics.IntersectionOperations == 2 && region.IsValid,
                "Cancellation did not stop the tile sequence cleanly");
        });
        Check("Road tiling cannot bypass reduced custom budgets", () =>
        {
            var processor = new OsmGeometryProcessor(new() { MaximumComponentCoordinates = 16000 });
            Limit(() => processor.BuildRoadPlan(new Geometry[] { DenseRoadRegion() }, .5, .75));
            var comparison = new OsmGeometryProcessor(new() { MaximumEnvelopeComparisons = 1 });
            var comparisonResult = comparison.BuildRoadPlan(new Geometry[] { DenseRoadRegion() }, .5, .75);
            Need(comparisonResult.IsValid && comparison.Statistics.RoadTiledGroups == 0,
                "A reduced comparison budget enabled tiling");
            var shapes = new OsmGeometryProcessor(new() { MaximumGeometries = 3 });
            Limit(() => shapes.BuildRoadPlan(new Geometry[] { Box(0, 0), Box(3, 0), Box(6, 0), Box(9, 0) }, 1, 2));
            Need(shapes.Statistics.RoadTiledGroups == 0, "A reduced shape budget enabled tiling");
        });
        Check("Road tiling rejects invalid tile bounds", () =>
        {
            var method = typeof(OsmGeometryProcessor).GetMethod("ValidateTileBounds", BindingFlags.NonPublic | BindingFlags.Static)!;
            void Reject(Envelope bounds, string diagnostic)
            {
                try
                {
                    method.Invoke(null, new object[] { bounds });
                    throw new Exception($"Invalid tile bounds were accepted: {bounds}");
                }
                catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException)
                {
                    Need(ex.InnerException!.Message == $"OSM road tiling produced {diagnostic} tile bounds.",
                        $"Wrong tile-bounds diagnostic: {ex.InnerException.Message}");
                }
            }
            Reject(new Envelope(0, 1, 0, double.PositiveInfinity), "non-finite");
            Reject(new Envelope(-double.MaxValue, double.MaxValue, 0, 1), "non-finite");
            var minimum = 1e16;
            var width = 6.0;
            Reject(new Envelope(minimum + width * 2 / 4, minimum + width * 3 / 4, 0, 1), "degenerate");
        });
        Check("Road tile assembly enforces custom caps and single-root safeguards", () =>
        {
            var region = Box(0, 0, 30, 30);
            var shapeError = AssemblyError(new OsmGeometryProcessor(new() { MaximumGeometries = 1 }),
                region, new Geometry[] { Box(0, 0), Box(10, 0) });
            Need(shapeError.Message.Contains("shape budget", StringComparison.Ordinal),
                "The assembly shape cap was not enforced");
            var inputError = AssemblyError(new OsmGeometryProcessor(new()
            {
                MaximumComponentCoordinates = 10, MaximumOperationCoordinates = 10,
                MaximumOutputCoordinates = 100, MaximumInputCoordinates = 1000,
                UnionChunkCoordinates = 5
            }), region, new Geometry[] { Box(0, 0), Box(10, 0), Box(20, 0) });
            Need(inputError.Message.Contains("input coordinate budget", StringComparison.Ordinal) &&
                inputError.Message.Contains("15 > 10", StringComparison.Ordinal), "The assembly input cap was not enforced");
            var outputError = AssemblyError(new OsmGeometryProcessor(new()
            {
                MaximumComponentCoordinates = 100, MaximumOperationCoordinates = 100,
                MaximumOutputCoordinates = 8, MaximumInputCoordinates = 1000,
                UnionChunkCoordinates = 5
            }), region, new Geometry[] { Box(0, 0), Box(10, 0) });
            Need(outputError.Message.Contains("output coordinate budget", StringComparison.Ordinal) &&
                outputError.Message.Contains("10 > 8", StringComparison.Ordinal), "The assembly output cap was not enforced");

            var nested = Factory.CreateGeometryCollection(new Geometry[] { Box(0, 0), Box(10, 0) });
            var processor = new OsmGeometryProcessor();
            var assembled = InvokeAssembly(processor, region, new Geometry[] { nested });
            Equal(assembled, UnaryUnionOp.Union(new Geometry[] { nested }));
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            Canceled(() => InvokeAssembly(processor, region, new Geometry[] { nested }, cancel.Token));
        });
        Check("Cancel during a road block and retry from unchanged input", () =>
        {
            using var cancel = new CancellationTokenSource();
            var roads = Grid(9, new OsmGeometryProcessor());
            var buffers = 0;
            var processor = new OsmGeometryProcessor(progress: text =>
            {
                if (text.Contains("buffer") && ++buffers == 12) cancel.Cancel();
            });
            Canceled(() => processor.BuildRoadPlan(roads, 1.68, 2.45, cancel.Token));
            Need(processor.Statistics.BufferOperations == 11 && processor.Statistics.RoadBlocks == 0, "Cancellation ignored");
            Need(new OsmGeometryProcessor().BuildRoadPlan(roads, 1.68, 2.45) is Polygon { NumInteriorRings: 64 },
                "Canceled work corrupted the next solve");
        });
        Check("Large road batches still enforce operation and study limits", () =>
        {
            Geometry[] shapes = { Box(0, 0), Box(1, 0), Box(2, 0) };
            var processor = new OsmGeometryProcessor(new() { MaximumComponentCoordinates = 5, MaximumOperationCoordinates = 9, UnionChunkCoordinates = 5 });
            Limit(() => processor.BuildRoadPlan(shapes, 1, 2));
            Limit(() => new OsmGeometryProcessor(new() { MaximumInputCoordinates = 1000 })
                .BuildRoadPlan(Grid(9, new OsmGeometryProcessor()), 1.68, 2.45));
        });
        Check("Nearly coincident union nodes use the guarded unary retry", () =>
        {
            var reader = new WKTReader();
            var left = reader.Read(File.ReadAllText(Path.Combine("sandbox", "fixtures", "osm-union-left.wkt")));
            var right = reader.Read(File.ReadAllText(Path.Combine("sandbox", "fixtures", "osm-union-right.wkt")));
            try { left.Union(right); throw new Exception("The recorded binary union no longer reproduces its topology failure"); }
            catch (TopologyException) { }
            var expected = UnaryUnionOp.Union(new[] { left, right });
            var processor = new OsmGeometryProcessor(new() { UnionChunkCoordinates = 600 });
            var result = processor.Union(new[] { left, right });
            Need(result.IsValid && result.NumPoints == 1240 && Math.Abs(result.Area - 63764.5147260807) < 1e-6,
                "The unary union retry changed the recorded geometry");
            Need(Topology(result) == Topology(expected), "The unary retry changed component or hole counts");
            Equal(result, expected);
            Need(processor.Statistics.UnionOperations == 4 && processor.Statistics.UnionRetries == 1,
                "The binary topology retry was not exercised");
            var limited = new OsmGeometryProcessor(new()
            {
                MaximumComponentCoordinates = 1300, MaximumOperationCoordinates = 1300,
                MaximumOutputCoordinates = 1000, UnionChunkCoordinates = 600
            });
            Limit(() => limited.Union(new[] { left, right }));
            var invalid = Factory.CreatePolygon(new[]
            {
                new Coordinate(0, 0), new Coordinate(2, 2), new Coordinate(0, 2),
                new Coordinate(2, 0), new Coordinate(0, 0)
            });
            var invalidProcessor = new OsmGeometryProcessor(new() { UnionChunkCoordinates = 600 });
            try { invalidProcessor.Union(new Geometry[] { invalid, right }); throw new Exception("Invalid union input was accepted"); }
            catch (InvalidDataException) { }
            Need(invalidProcessor.Statistics.UnionRetries == 0, "A non-topology input error triggered the unary retry");
        });
        Check("Balanced chunks preserve a connected union",()=>
        {
            var input=Enumerable.Range(0,96).Select(i=>(Geometry)Box(i,0)).ToArray();var processor=new OsmGeometryProcessor(new(){UnionChunkCoordinates=15});
            Equal(processor.Union(input),UnaryUnionOp.Union(input));Need(processor.Statistics.UnionOperations>2,"Union was not chunked");
        });
        Check("Cancellation stops between union units without returning partial geometry",()=>
        {
            using var cancel=new CancellationTokenSource();var progress=0;
            var processor=new OsmGeometryProcessor(new(){UnionChunkCoordinates=10},note=>{if(note.Contains("union")&&++progress==2)cancel.Cancel();});
            var input=Enumerable.Range(0,20).Select(i=>(Geometry)Box(i,0)).ToArray();Canceled(()=>processor.Union(input,cancel.Token));
            Need(processor.Statistics.UnionOperations==1,"Topology continued after cancellation");
        });
        Check("Pre-canceled partition and operations do no topology work",()=>
        {
            using var cancel=new CancellationTokenSource();cancel.Cancel();var processor=new OsmGeometryProcessor();var input=new Geometry[]{Box(0,0)};
            Canceled(()=>processor.Partition(input,token:cancel.Token));Canceled(()=>processor.Union(input,cancel.Token));Canceled(()=>processor.Buffer(input[0],1,new(),cancel.Token));Canceled(()=>processor.Difference(input[0],input[0],cancel.Token));
            Need(processor.Statistics.UnionOperations+processor.Statistics.BufferOperations+processor.Statistics.DifferenceOperations==0,"Canceled operation ran");
        });
        Check("Total, connected-component and operation input limits stop before topology",()=>
        {
            Geometry[] input={Box(0,0),Box(1,0)};
            var total=new OsmGeometryProcessor(new(){MaximumInputCoordinates=9});Limit(()=>total.Partition(input));
            var component=new OsmGeometryProcessor(new(){MaximumComponentCoordinates=9});Limit(()=>component.Union(input));
            var operation=new OsmGeometryProcessor(new(){MaximumComponentCoordinates=9,MaximumOperationCoordinates=9,UnionChunkCoordinates=5});Limit(()=>operation.Difference(input[0],input[1]));
            Need(component.Statistics.UnionOperations==0&&operation.Statistics.DifferenceOperations==0,"Over-budget operation ran");
        });
        Check("Output limit rejects complete oversized geometry instead of truncating",()=>
        {
            var processor=new OsmGeometryProcessor(new(){MaximumOutputCoordinates=8});Limit(()=>processor.Buffer(Factory.CreatePoint(new Coordinate(0,0)),1,new(){QuadrantSegments=16}));
            Need(processor.Statistics.BufferOperations==1,"Output-budget case did not exercise topology");
        });
        Check("Envelope comparison and shape budgets bound dense grouping",()=>
        {
            Geometry[] input={Box(0,0),Box(.1,0),Box(.2,0),Box(.3,0)};
            Limit(()=>new OsmGeometryProcessor(new(){MaximumEnvelopeComparisons=2}).Partition(input));
            Limit(()=>new OsmGeometryProcessor(new(){MaximumGeometries=3}).Partition(input));
        });
        Check("Buffer and difference preserve holes and match direct operations",()=>
        {
            var processor=new OsmGeometryProcessor();var source=Courtyard();var parameters=new BufferParameters{QuadrantSegments=8};
            Equal(processor.Buffer(source,.2,parameters),BufferOp.Buffer(source,.2,parameters));
            Equal(processor.Difference(Box(-1,-1,12,12),source),Box(-1,-1,12,12).Difference(source));
        });
        Check("Invalid and non-finite geometry is rejected without repair",()=>
        {
            var invalid=Factory.CreatePolygon(new[]{new Coordinate(0,0),new Coordinate(2,2),new Coordinate(0,2),new Coordinate(2,0),new Coordinate(0,0)});
            var processor=new OsmGeometryProcessor();
            try{processor.Buffer(invalid,1,new());throw new Exception("Invalid input repaired");}catch(InvalidDataException){}
            try{processor.Intersection(invalid,Box(0,0));throw new Exception("Invalid intersection input repaired");}catch(InvalidDataException){}
            var nonFinite=Factory.CreatePoint(new Coordinate(double.PositiveInfinity,0));
            try{processor.Union(new Geometry[]{nonFinite});throw new Exception("Non-finite input accepted");}catch(InvalidDataException){}
            try{processor.Intersection(nonFinite,Box(0,0));throw new Exception("Non-finite intersection input accepted");}catch(InvalidDataException){}
        });
        Check("Thousands of disconnected shapes keep each call small",()=>
        {
            var input=Enumerable.Range(0,2500).Select(i=>(Geometry)Box((i%50)*10,(i/50)*10)).ToArray();var processor=new OsmGeometryProcessor();var groups=processor.Partition(input);
            Need(groups.Count==input.Length&&processor.Statistics.EnvelopeComparisons==0,"Independent shapes unnecessarily grouped");
            foreach(var group in groups)processor.Union(group);
            Need(processor.Statistics.PeakOperationInputCoordinates==5,"Independent geometry entered a large topology call");
        });
        Check("Empty inputs and invalid policies have explicit behavior",()=>
        {
            var processor=new OsmGeometryProcessor();Need(processor.Partition(Array.Empty<Geometry>()).Count==0&&processor.Union(Array.Empty<Geometry>()).IsEmpty,"Empty input changed");
            try{new OsmGeometryProcessor(new(){UnionChunkCoordinates=0});throw new Exception("Invalid policy accepted");}catch(ArgumentOutOfRangeException){}
            try{processor.Partition(new Geometry[]{Box(0,0)},double.NaN);throw new Exception("Invalid influence accepted");}catch(ArgumentOutOfRangeException){}
        });
        Check("Road buffer limits report the operation and actual counts", () =>
        {
            var processor = new OsmGeometryProcessor(new() { MaximumOperationCoordinates = 4, MaximumComponentCoordinates = 4, UnionChunkCoordinates = 4 });
            var line = Factory.CreateLineString(Enumerable.Range(0, 5).Select(i => new Coordinate(i, 0)).ToArray());
            try
            {
                processor.Buffer(line, 1, new BufferParameters(), category: "road");
                throw new Exception("The road buffer limit was bypassed.");
            }
            catch (ServiceLimitException ex)
            {
                Need(ex.Message.Contains("OSM road buffer", StringComparison.Ordinal) &&
                     ex.Message.Contains("5 > 4", StringComparison.Ordinal) &&
                     ex.Message.Contains("connected road group", StringComparison.Ordinal),
                    $"The road budget diagnostic lost its context: {ex.Message}");
            }
        });
        Check("Complete projected shell and contacting holes retain their topology", () =>
        {
            // Captured from the Tampere tile/2068696860 footprint after
            // EPSG:32635 projection. The source shell and both holes are
            // individually valid, but the complete polygon self-intersects at
            // a numerical hole/shell contact.
            const string wkt = "POLYGON ((327230.2868295972 6823096.6108339168, 327229.55749811244 6823104.9285078952, 327255.43249950995 6823107.6364888651, 327256.16189157555 6823099.3188307276, 327254.43453894905 6823099.1380456537, 327254.43594246835 6823099.1193014486, 327251.26933520864 6823098.7060241522, 327251.25777739612 6823098.8055674518, 327230.2868295972 6823096.6108339168), (327242.70929573214 6823104.8439822169, 327243.22436716361 6823097.964808831, 327246.67626826873 6823098.3638573717, 327245.86169907451 6823104.9723965116, 327242.70929573214 6823104.8439822169), (327231.198240009 6823103.4188988088, 327232.01278210088 6823096.8103515143, 327235.17939449521 6823097.2236117469, 327234.65013789013 6823103.8179345215, 327231.198240009 6823103.4188988088))";
            var source = (Polygon)new WKTReader().Read(wkt);
            Need(!source.IsValid, "The projected fixture should exercise the complete-polygon failure.");
            var repaired = OsmPolygonRepair.RepairComplete(source, 0.001);
            Need(repaired is not null && repaired.IsValid, "The complete projected footprint was not repaired.");
            Need(repaired!.NumInteriorRings == 2, "The repair dropped or added a hole.");
            Need(repaired.ExteriorRing.EqualsExact(source.ExteriorRing), "The repair changed the outer shell.");
            Need(Math.Abs(repaired.Area - source.Area) <= Math.Max(1e-18, source.Area * 1e-5),
                "The repair changed the footprint area beyond its guard.");
            var valid = Courtyard();
            Need(ReferenceEquals(OsmPolygonRepair.RepairComplete(valid, 0.001), valid),
                "A valid complete polygon was unnecessarily changed.");
            var capped = OsmPolygonRepair.RepairComplete(source, 0.001,
                policy: new OsmGeometryPolicy { MaximumOutputCoordinates = 18 });
            Need(capped is null, "The complete repair bypassed its output coordinate cap.");
        });
        Check("Complete repair rejects a substantially outside hole", () =>
        {
            var source = (Polygon)new WKTReader().Read(
                "POLYGON ((0 0, 10 0, 10 10, 0 10, 0 0), (5 5, 15 5, 15 6, 5 6, 5 5))");
            Need(!source.IsValid, "The outside-hole fixture should be invalid.");
            Need(OsmPolygonRepair.RepairComplete(source, 0.001) is null,
                "A substantially outside hole was eroded into a different footprint.");
        });
        Check("Complete repair allows a guarded invalid-shell fallback with a hole", () =>
        {
            var source = (Polygon)new WKTReader().Read(
                "POLYGON ((0 0, 10 0, 10 10, 0 10, 0 0, 5 0, 0 0), (2 2, 4 2, 4 4, 2 4, 2 2))");
            Need(!source.IsValid, "The shell-spike fixture should be invalid.");
            var repaired = OsmPolygonRepair.RepairComplete(source, 0.001);
            Need(repaired is not null && repaired.IsValid && repaired.NumInteriorRings == 1,
                "The guarded zero-buffer fallback rejected a repairable shell spike with a hole.");
            Need(Math.Abs(repaired!.Area - source.Area) <= Math.Max(1e-18, source.Area * 1e-5),
                "The shell-spike fallback changed the area beyond its guard.");
        });
        Check("Complete repair enforces comparison budgets and cancellation", () =>
        {
            var source = Factory.CreatePolygon(
                Factory.CreateLinearRing(Box(0, 0, 10, 10).ExteriorRing.Coordinates),
                new[]
                {
                    Factory.CreateLinearRing(Box(1, 1, 1, 1).ExteriorRing.Coordinates),
                    Factory.CreateLinearRing(Box(4, 4, 1, 1).ExteriorRing.Coordinates)
                });
            var limited = false;
            try
            {
                OsmPolygonRepair.RepairComplete(source, 0.001, force: true,
                    policy: new OsmGeometryPolicy { MaximumEnvelopeComparisons = 1 });
            }
            catch (ServiceLimitException ex)
            {
                limited = ex.Message.Contains("comparison budget", StringComparison.Ordinal);
            }
            Need(limited, "The complete repair bypassed its envelope-comparison budget.");
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            var canceled = false;
            try { OsmPolygonRepair.RepairComplete(source, 0.001, token: cancel.Token); }
            catch (OperationCanceledException) { canceled = true; }
            Need(canceled, "The complete repair ignored cancellation.");
        });
        Check("Road coverage dissolves segmented shared edges and preserves nested islands", () =>
        {
            var left = Factory.CreatePolygon(new[]
            {
                new Coordinate(0, 0), new Coordinate(2, 0), new Coordinate(2, 2),
                new Coordinate(0, 2), new Coordinate(0, 0)
            });
            var right = Factory.CreatePolygon(new[]
            {
                new Coordinate(2, 0), new Coordinate(4, 0), new Coordinate(4, 2),
                new Coordinate(2, 2), new Coordinate(2, 1), new Coordinate(2, 0)
            });
            Geometry[] outputs = { left, right, Courtyard(10, 0), Box(14, 4, 2, 2) };
            var reference = UnaryUnionOp.Union(outputs);
            var actual = InvokeRoadCoverage(new OsmGeometryProcessor(), outputs, 1000000);
            Need(actual.IsValid && Topology(actual) == Topology(reference) &&
                actual.SymmetricDifference(reference).Area < 1e-8,
                "Segmented coverage seams or nested island ownership changed");
        });
        Check("Road approximation preserves former shared edges and narrow openings", () =>
        {
            Geometry[] adjacent =
            {
                Factory.CreatePolygon(DenseBox(0, 0, 10, 10, 100)),
                Factory.CreatePolygon(DenseBox(10, 0, 10, 10, 50))
            };
            var reference = UnaryUnionOp.Union(adjacent);
            var assembled = InvokeRoadCoverage(new OsmGeometryProcessor(), adjacent, 80);
            Need(assembled.IsValid && assembled.NumPoints <= 80 && Topology(assembled) == Topology(reference) &&
                assembled.SymmetricDifference(reference).Area < 1e-8,
                "Approximation opened a former shared edge or exceeded its output cap");

            Geometry[] separated =
            {
                Factory.CreatePolygon(DenseBox(0, 0, 10, 10, 50)),
                Factory.CreatePolygon(DenseBox(10.005, 0, 10, 10, 50))
            };
            var narrow = InvokeRoadCoverage(new OsmGeometryProcessor(), separated, 200);
            Need(narrow.IsValid && Topology(narrow) == (2, 0) && narrow.NumPoints <= 200,
                "Approximation changed the narrow-opening topology");
            var first = (Polygon)narrow.GetGeometryN(0); var second = (Polygon)narrow.GetGeometryN(1);
            Need(Math.Abs(first.Distance(second) - 0.005) < 1e-8,
                "Approximation closed or widened the narrow opening");
        });
        Check("Road coverage rejects ambiguous overlaps and impossible output caps", () =>
        {
            Geometry[] overlapping = { Box(0, 0, 2, 2), Box(1, 0, 2, 2) };
            CoverageFallback(() => InvokeRoadCoverage(new OsmGeometryProcessor(), overlapping, 1000000));
            Geometry[] crossing = { Box(-2, -.5, 4, 1), Box(-.5, -2, 1, 4) };
            CoverageFallback(() => InvokeRoadCoverage(new OsmGeometryProcessor(), crossing, 1000000));
            CoverageResource(() => InvokeRoadCoverage(new OsmGeometryProcessor(new() { MaximumInputCoordinates = 10 }),
                new Geometry[] { Factory.CreatePolygon(DenseBox(0, 0, 10, 10, 10)) }, 1000000));
            Limit(() => InvokeRoadCoverage(new OsmGeometryProcessor(), new Geometry[] { DenseRoadRegion() }, 3));
            using var cancel = new CancellationTokenSource(); cancel.Cancel();
            Canceled(() => InvokeRoadCoverage(new OsmGeometryProcessor(), new Geometry[] { Box(0, 0) }, 1000000, cancel.Token));
        });
        Check("Road coverage repeats retain geometry and accounting", () =>
        {
            Geometry[] outputs = { Factory.CreatePolygon(DenseBox(0, 0, 10, 10, 40)), Box(20, 0, 2, 2) };
            var processor = new OsmGeometryProcessor();
            var first = InvokeRoadCoverage(processor, outputs, 100);
            var firstPoints = first.NumPoints; var firstArea = first.Area;
            var second = InvokeRoadCoverage(processor, outputs, 100);
            Need(firstPoints == second.NumPoints && firstArea == second.Area &&
                first.EqualsExact(second, 1e-12) &&
                processor.Statistics.RoadCoverageAssemblies == 2 && processor.Statistics.RoadCoverageFallbacks == 0,
                "Road coverage repeats changed geometry or accounting");
        });
        Check("Default hierarchical routing declares managed indexes and validation peaks", () =>
        {
            var outputs = Enumerable.Range(0, 120)
                .Select(index => (Geometry)Factory.CreatePolygon(DenseBox(index * 20, 0, 10, 10, 1100)))
                .ToArray();
            var inputPoints = outputs.Sum(geometry => (long)geometry.NumPoints);
            Need(inputPoints > 524288 && inputPoints <= 2000000, "The hierarchical fixture missed its input band");
            var processor = new OsmGeometryProcessor();
            var actual = InvokeAssembly(processor, Box(-10, -10, 3000, 30), outputs);
            Need(actual.IsValid && Topology(actual) == (120, 0) && Math.Abs(actual.Area - 12000) < 1e-7,
                "Hierarchical coverage changed disjoint road geometry");
            Need(processor.Statistics.RoadCoverageAssemblies == 1 && processor.Statistics.RoadCoverageFallbacks == 0 &&
                processor.Statistics.PeakManagedIndexEntries > 524288 &&
                processor.Statistics.PeakManagedIndexEntries <= 2000000 &&
                processor.Statistics.PeakOperationInputCoordinates <= 524288 &&
                processor.Statistics.PeakValidationCoordinates <= 1048576,
                "Hierarchical routing lost its call, index or validation accounting");
        });
        Check("Snap-rounding seams stay inside their disclosed deviation bound", () =>
        {
            var edge = 0.0000005;
            var shifted = Math.BitIncrement(edge);
            Geometry[] outputs =
            {
                Factory.CreatePolygon(new[] { new Coordinate(-1, 0), new Coordinate(edge, 0), new Coordinate(edge, 1), new Coordinate(-1, 1), new Coordinate(-1, 0) }),
                Factory.CreatePolygon(new[] { new Coordinate(shifted, 0), new Coordinate(1, 0), new Coordinate(1, 1), new Coordinate(shifted, 1), new Coordinate(shifted, .5), new Coordinate(shifted, 0) })
            };
            var processor = new OsmGeometryProcessor();
            var fallback = false;
            try
            {
                var actual = InvokeRoadCoverage(processor, outputs, 1000000);
                var reference = UnaryUnionOp.Union(outputs);
                Need(actual.IsValid && processor.Statistics.RoadCoverageSnapMaxVertexDeviation <= 0.000001 &&
                    OsmGeometryTolerance.MeasureVertexDeviation(actual, reference) <= OsmGeometryTolerance.MaximumVertexDeviationMapUnits &&
                    OsmGeometryTolerance.MeasureVertexDeviation(reference, actual) <= OsmGeometryTolerance.MaximumVertexDeviationMapUnits &&
                    OsmGeometryTolerance.RelativeAreaResidual(actual, reference) <= OsmGeometryTolerance.MaximumRelativeAreaResidual,
                    "A snap-rounding seam exceeded its disclosed geometry bound");
            }
            catch (Exception ex) when (ex.GetType().Name == "RoadCoverageFallbackException") { fallback = true; }
            Need(fallback || processor.Statistics.RoadCoverageAssemblies == 1,
                "A snap-rounding seam neither assembled within tolerance nor used the fallback");
        });
        Check("Cancellation stops inside the road approximation queue", () =>
        {
            var dense = Factory.CreatePolygon(DenseBox(0, 0, 10000, 10000, 25000));
            using var cancel = new CancellationTokenSource();
            var processor = new OsmGeometryProcessor(progress: text =>
            {
                if (text.Contains("road approximation", StringComparison.Ordinal)) cancel.Cancel();
            });
            Canceled(() => InvokeRoadCoverage(processor, new Geometry[] { dense }, 1000, cancel.Token));
        });
        Console.WriteLine("OSM geometry checks passed: "+count+".");
    }

    public static Task RunAsync() { Run(); return Task.CompletedTask; }
    public static void Probe()
    {
        var input=Enumerable.Range(0,2500).Select(i=>(Geometry)Box((i%50)*10,(i/50)*10)).ToArray();var processor=new OsmGeometryProcessor();var timer=Stopwatch.StartNew();
        var groups=processor.Partition(input);foreach(var group in groups)processor.Union(group);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new{shapes=input.Length,elapsedMilliseconds=timer.Elapsed.TotalMilliseconds,processor.Statistics},new System.Text.Json.JsonSerializerOptions{WriteIndented=true}));
    }
}
