namespace RhinoSpatial.RoadBench;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "osm-road-bench")
        {
            try { await OsmRoadBench.RunAsync(args[1..]); }
            catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 2; }
            return;
        }
        Console.Error.WriteLine("Usage: dotnet run --project road-bench/RhinoSpatial.RoadBench.csproj -- osm-road-bench [minX minY maxX maxY [iterations]]");
        Environment.ExitCode = 2;
    }
}
