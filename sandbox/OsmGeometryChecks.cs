using System.Diagnostics;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Buffer;
using NetTopologySuite.Operation.Union;
using RhinoSpatial.Core;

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
            var nonFinite=Factory.CreatePoint(new Coordinate(double.PositiveInfinity,0));
            try{processor.Union(new Geometry[]{nonFinite});throw new Exception("Non-finite input accepted");}catch(InvalidDataException){}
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
