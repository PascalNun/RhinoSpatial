using System.Globalization;
using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

/// <summary>
/// Verifies OsmTileMapping against the recorded fixtures. Expected counts come
/// from an independent probe of the same fixtures, not from the mapper.
/// </summary>
internal static class OsmTileMappingChecks
{
    private static readonly BoundingBox2D Study = new(13.400, 52.520, 13.405, 52.525);
    private static readonly HashSet<string> NeededLayers = new(StringComparer.Ordinal)
        { "building", "transportation", "water", "landcover" };
    private static readonly HashSet<string> TodayRoadValues = new(StringComparer.Ordinal)
        { "motorway", "trunk", "primary", "secondary", "tertiary", "motorway_link", "trunk_link",
          "primary_link", "secondary_link", "tertiary_link", "residential", "service", "unclassified" };
    private static readonly HashSet<string> TodayRailValues = new(StringComparer.Ordinal)
        { "rail", "light_rail", "tram", "narrow_gauge" };

    private static void Need(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static OsmTileLoadResult LoadFixtures()
    {
        var directory = Path.Combine("sandbox", "fixtures", "osm-tiles");
        var tiles = new List<OsmTileData>();
        foreach (var file in Directory.GetFiles(directory, "z14-*.pbf").OrderBy(f => f, StringComparer.Ordinal))
        {
            var parts = Path.GetFileNameWithoutExtension(file).Split('-');
            var x = int.Parse(parts[1], CultureInfo.InvariantCulture);
            var y = int.Parse(parts[2], CultureInfo.InvariantCulture);
            var layers = MvtDecoder.Decode(File.ReadAllBytes(file), NeededLayers);
            tiles.Add(new OsmTileData(14, x, y, layers));
        }
        Need(tiles.Count == 4, "Expected 4 fixture tiles.");
        return new OsmTileLoadResult(tiles, "fixture", 14);
    }

    public static void Run()
    {
        var checks = 0;
        void Check(string name, Action run) { run(); checks++; Console.WriteLine("PASS " + name); }
        var load = LoadFixtures();
        var all = new OsmTileMapOptions
        {
            BoundingBox4326 = Study,
            IncludeBuildings = true, IncludeRoads = true,
            IncludeWater = true, IncludeGreen = true, IncludeRail = true
        };

        Check("Category counts match the independent probe", () =>
        {
            var data = OsmTileMapping.Map(load, all);
            Need(data.Buildings.Count == 62, $"Expected 62 buildings, got {data.Buildings.Count}.");
            Need(data.WaterAreas.Count == 2, $"Expected 2 water areas, got {data.WaterAreas.Count}.");
            Need(data.GreenAreas.Count == 24, $"Expected 24 green areas, got {data.GreenAreas.Count}.");
            Need(data.Roads.Select(r => r.Id).Distinct().Count() == 85,
                $"Expected 85 unique road ids, got {data.Roads.Select(r => r.Id).Distinct().Count()}.");
            Need(data.Rails.Select(r => r.Id).Distinct().Count() == 7,
                $"Expected 7 unique rail ids, got {data.Rails.Select(r => r.Id).Distinct().Count()}.");
        });

        Check("Buildings carry height tags and hide_3d stays skipped", () =>
        {
            var data = OsmTileMapping.Map(load, all);
            Need(data.Buildings.All(b => b.Tags.TryGetValue("height", out var h) &&
                double.TryParse(h, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0),
                "A mapped building lost its positive height tag.");
            Need(data.Buildings.All(b => b.SourceType == "tile"), "SourceType should be tile.");
        });

        Check("Polygon fragments are unioned back into whole footprints", () =>
        {
            var data = OsmTileMapping.Map(load, all);
            // Independent fragment evidence from the raw decode: for building ids
            // arriving in more than one tile and intersecting the box, the mapped
            // feature must retain at least the largest fragment's point count.
            var maxFragmentPoints = new Dictionary<long, int>();
            var fragmentCounts = new Dictionary<long, int>();
            foreach (var tile in load.Tiles)
            foreach (var layer in tile.Layers)
            {
                if (layer.Name != "building") continue;
                foreach (var feature in layer.Features)
                {
                    if (feature.Tags.TryGetValue("hide_3d", out var hide) && hide is not null &&
                        (hide is bool b ? b : Convert.ToDouble(hide, CultureInfo.InvariantCulture) != 0))
                        continue; // mapping skips hide_3d (decision), evidence must too
                    var points = feature.Polygons.Sum(p => p.Exterior.Count + p.Interiors.Sum(r => r.Count));
                    var envelope = feature.Polygons.SelectMany(p => p.Exterior)
                        .Select(p => TileMath.TileToLonLat(tile.X, tile.Y, tile.Zoom, p.X, p.Y, layer.Extent))
                        .ToList();
                    if (envelope.Count == 0) continue;
                    var minX = envelope.Min(p => p.X); var maxX = envelope.Max(p => p.X);
                    var minY = envelope.Min(p => p.Y); var maxY = envelope.Max(p => p.Y);
                    if (maxX < Study.MinX || minX > Study.MaxX || maxY < Study.MinY || minY > Study.MaxY) continue;
                    var id = (long)feature.Id;
                    fragmentCounts[id] = fragmentCounts.GetValueOrDefault(id) + 1;
                    maxFragmentPoints[id] = Math.Max(maxFragmentPoints.GetValueOrDefault(id), points);
                }
            }
            var duplicated = fragmentCounts.Where(p => p.Value > 1).Select(p => p.Key).ToList();
            Need(duplicated.Count > 0, "No duplicated in-box building ids found; check is vacuous.");
            foreach (var id in duplicated)
            {
                var mapped = data.Buildings.FirstOrDefault(b => b.Id == id);
                Need(mapped is not null, $"Duplicated building {id} is missing from the mapped output.");
                var mappedPoints = mapped!.OuterRings.Sum(r => r.Points.Count) + mapped.InnerRings.Sum(r => r.Points.Count);
                Need(mappedPoints >= maxFragmentPoints[id],
                    $"Building {id}: mapped {mappedPoints} points < largest fragment {maxFragmentPoints[id]}.");
            }
            Need(data.Buildings.Count < 73, "Fragments were not deduplicated (73 non-hidden fragments hit the box).");
        });

        Check("Road and rail tags stay within today's value sets", () =>
        {
            var data = OsmTileMapping.Map(load, all);
            Need(data.Roads.Count >= 85, $"Expected at least 85 road lines after merging, got {data.Roads.Count}.");
            Need(data.Roads.All(r => r.Tags.TryGetValue("highway", out var h) && h is not null && TodayRoadValues.Contains(h)),
                "A road carries a highway value outside today's set.");
            Need(data.Roads.All(r => r.CenterLine.Points.Count >= 2), "A road line has fewer than two points.");
            Need(data.Rails.Count >= 7, $"Expected at least 7 rail lines, got {data.Rails.Count}.");
            Need(data.Rails.All(r => r.Tags.TryGetValue("railway", out var v) && v is not null && TodayRailValues.Contains(v)),
                "A rail line carries a railway value outside today's effective set (subway must stay dropped).");
        });

        Check("Every emitted feature intersects the study box (no clipping)", () =>
        {
            var data = OsmTileMapping.Map(load, all);
            foreach (var area in data.Buildings.Concat(data.WaterAreas).Concat(data.GreenAreas))
            {
                // Whole-feature inclusion: some rings may lie outside the box,
                // but the feature envelope must intersect it.
                var points = area.OuterRings.Concat(area.InnerRings).SelectMany(r => r.Points).ToList();
                Need(EnvelopeIntersects(points), "An area's feature envelope lies fully outside the study box.");
            }
            // Lines are emitted per merged part; whole-feature inclusion means
            // some parts may lie outside the box. Check at feature (id) level.
            foreach (var group in data.Roads.Concat(data.Rails).GroupBy(l => l.Id))
            {
                var points = group.SelectMany(l => l.CenterLine.Points).ToList();
                Need(EnvelopeIntersects(points), $"Line feature {group.Key} lies fully outside the study box.");
            }
        });

        Check("Include flags restrict the mapped categories", () =>
        {
            var buildingsOnly = OsmTileMapping.Map(load, new OsmTileMapOptions
            {
                BoundingBox4326 = Study, IncludeBuildings = true, IncludeRoads = false,
                IncludeWater = false, IncludeGreen = false, IncludeRail = false
            });
            Need(buildingsOnly.Buildings.Count == 62, "Buildings missing with buildings-only mapping.");
            Need(buildingsOnly.Roads.Count == 0 && buildingsOnly.WaterAreas.Count == 0 &&
                 buildingsOnly.GreenAreas.Count == 0 && buildingsOnly.Rails.Count == 0,
                "Disabled categories were mapped anyway.");
        });

        Check("The coordinate budget is a distinct limit", () =>
        {
            var threw = false;
            try
            {
                OsmTileMapping.Map(load, all, new ServiceRequestPolicy { MaximumOsmCoordinates = 10 });
            }
            catch (ServiceLimitException) { threw = true; }
            Need(threw, "Tiny coordinate budget did not throw ServiceLimitException.");
        });

        Console.WriteLine($"OSM tile mapping checks passed ({checks} cases).");
    }

    private static bool EnvelopeIntersects(List<Coordinate2D> points)
    {
        var minX = points.Min(p => p.X); var maxX = points.Max(p => p.X);
        var minY = points.Min(p => p.Y); var maxY = points.Max(p => p.Y);
        return maxX >= Study.MinX && minX <= Study.MaxX && maxY >= Study.MinY && minY <= Study.MaxY;
    }
}
