using System.Globalization;
using NetTopologySuite.Geometries;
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
            // Counts probe features whose geometry truly intersects the study
            // box (positive in-box area/length), computed from the raw decode
            // with NTS directly. Clipping drops envelope-only straddlers that
            // the old whole-feature inclusion emitted entirely outside the box.
            var data = OsmTileMapping.Map(load, all);
            Need(data.Buildings.Count == 56, $"Expected 56 buildings, got {data.Buildings.Count}.");
            Need(data.WaterAreas.Count == 2, $"Expected 2 water areas, got {data.WaterAreas.Count}.");
            Need(data.GreenAreas.Count == 24, $"Expected 24 green areas, got {data.GreenAreas.Count}.");
            Need(data.Roads.Select(r => r.Id).Distinct().Count() == 68,
                $"Expected 68 unique road ids, got {data.Roads.Select(r => r.Id).Distinct().Count()}.");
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
            // Independent fragment evidence from the raw decode: per building
            // id, the in-box area of each fragment (one feature in one tile),
            // computed with NTS directly. Union semantics under clipping: the
            // mapped area must cover the largest fragment and cannot exceed
            // the fragment sum (orphan repair can add a little area).
            var factory = new GeometryFactory();
            var clip = factory.CreatePolygon(new[]
            {
                new Coordinate(Study.MinX, Study.MinY), new Coordinate(Study.MaxX, Study.MinY),
                new Coordinate(Study.MaxX, Study.MaxY), new Coordinate(Study.MinX, Study.MaxY),
                new Coordinate(Study.MinX, Study.MinY)
            });
            var fragmentAreas = new Dictionary<long, List<double>>();
            foreach (var tile in load.Tiles)
            foreach (var layer in tile.Layers)
            {
                if (layer.Name != "building") continue;
                foreach (var feature in layer.Features)
                {
                    if (feature.Type != MvtGeometryType.Polygon || !feature.HasId) continue;
                    if (feature.Tags.TryGetValue("hide_3d", out var hide) && hide is not null &&
                        (hide is bool b ? b : Convert.ToDouble(hide, CultureInfo.InvariantCulture) != 0))
                        continue; // mapping skips hide_3d (decision), evidence must too
                    double area = 0;
                    foreach (var polygon in feature.Polygons)
                    {
                        Coordinate Conv(Coordinate2D p)
                        {
                            var ll = TileMath.TileToLonLat(tile.X, tile.Y, tile.Zoom, p.X, p.Y, layer.Extent);
                            return new Coordinate(ll.X, ll.Y);
                        }
                        var shell = factory.CreateLinearRing(polygon.Exterior.Select(Conv).ToArray());
                        var holes = polygon.Interiors.Select(r => factory.CreateLinearRing(r.Select(Conv).ToArray())).ToArray();
                        try { area += factory.CreatePolygon(shell, holes).Intersection(clip).Area; }
                        catch (TopologyException) { /* invalid fragment: no reliable area evidence */ }
                    }
                    if (area <= 0) continue;
                    var id = (long)feature.Id;
                    if (!fragmentAreas.TryGetValue(id, out var list)) fragmentAreas[id] = list = new List<double>();
                    list.Add(area);
                }
            }
            var duplicated = fragmentAreas.Where(p => p.Value.Count > 1).Select(p => p.Key).ToList();
            Need(duplicated.Count > 0, "No duplicated in-box building ids found; check is vacuous.");
            foreach (var id in duplicated)
            {
                var mapped = data.Buildings.FirstOrDefault(b => b.Id == id);
                Need(mapped is not null, $"Duplicated building {id} is missing from the mapped output.");
                var mappedArea = mapped!.OuterRings.Sum(r => RingArea(r.Points)) - mapped.InnerRings.Sum(r => RingArea(r.Points));
                var areas = fragmentAreas[id];
                Need(mappedArea >= areas.Max() * 0.99,
                    $"Building {id}: mapped area {mappedArea:0.##########} < largest fragment {areas.Max():0.##########}.");
                Need(mappedArea <= areas.Sum() * 1.5,
                    $"Building {id}: mapped area {mappedArea:0.##########} > fragment sum {areas.Sum():0.##########}.");
            }
            Need(data.Buildings.Count == fragmentAreas.Count,
                $"Mapped {data.Buildings.Count} buildings but {fragmentAreas.Count} ids have in-box area.");
            Need(data.Buildings.Count < fragmentAreas.Sum(p => p.Value.Count),
                "Fragments were not deduplicated.");
        });

        Check("Road and rail tags stay within today's value sets", () =>
        {
            var data = OsmTileMapping.Map(load, all);
            Need(data.Roads.Select(r => r.Id).Distinct().Count() == 68,
                $"Expected 68 unique road ids after merging and clipping, got {data.Roads.Select(r => r.Id).Distinct().Count()}.");
            Need(data.Roads.All(r => r.Tags.TryGetValue("highway", out var h) && h is not null && TodayRoadValues.Contains(h)),
                "A road carries a highway value outside today's set.");
            Need(data.Roads.All(r => r.CenterLine.Points.Count >= 2), "A road line has fewer than two points.");
            Need(data.Rails.Select(r => r.Id).Distinct().Count() == 7,
                $"Expected 7 unique rail ids, got {data.Rails.Select(r => r.Id).Distinct().Count()}.");
            Need(data.Rails.All(r => r.Tags.TryGetValue("railway", out var v) && v is not null && TodayRailValues.Contains(v)),
                "A rail line carries a railway value outside today's effective set (subway must stay dropped).");
        });

        Check("Every emitted feature is clipped to the study box", () =>
        {
            var data = OsmTileMapping.Map(load, all);
            const double eps = 1e-9;
            bool Inside(Coordinate2D p) =>
                p.X >= Study.MinX - eps && p.X <= Study.MaxX + eps && p.Y >= Study.MinY - eps && p.Y <= Study.MaxY + eps;
            foreach (var area in data.Buildings.Concat(data.WaterAreas).Concat(data.GreenAreas))
            {
                Need(area.OuterRings.Count > 0, "An area feature has no outer ring.");
                foreach (var ring in area.OuterRings.Concat(area.InnerRings))
                    Need(ring.Points.All(Inside), "An area ring has points outside the study box.");
            }
            foreach (var line in data.Roads.Concat(data.Rails))
            {
                Need(line.CenterLine.Points.Count >= 2, "A clipped line has fewer than two points.");
                Need(line.CenterLine.Points.All(Inside), $"Line feature {line.Id} has points outside the study box.");
            }
        });

        Check("Include flags restrict the mapped categories", () =>
        {
            var buildingsOnly = OsmTileMapping.Map(load, new OsmTileMapOptions
            {
                BoundingBox4326 = Study, IncludeBuildings = true, IncludeRoads = false,
                IncludeWater = false, IncludeGreen = false, IncludeRail = false
            });
            Need(buildingsOnly.Buildings.Count == 56, "Buildings missing with buildings-only mapping.");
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

        Check("Invalid tile fragments cannot crash the fragment union", () =>
        {
            // Rings captured from a live OpenFreeMap building group whose hole
            // lies on the shell boundary; the classic overlay engine threw
            // "side location conflict" unioning these two fragments. Tile-local
            // coordinates round-trip through TileMath.TileToLonLat.
            const int tileX = 8802, tileY = 5371, zoom = 14, extent = 4096;
            Coordinate2D Local(double lon, double lat)
            {
                var n = 1 << zoom;
                var localX = ((lon + 180.0) / 360.0 * n - tileX) * extent;
                var mercator = Math.Asinh(Math.Tan(lat * Math.PI / 180.0));
                var localY = ((1.0 - mercator / Math.PI) / 2.0 * n - tileY) * extent;
                var back = TileMath.TileToLonLat(tileX, tileY, zoom, localX, localY, extent);
                Need(Math.Abs(back.X - lon) < 1e-12 && Math.Abs(back.Y - lat) < 1e-12,
                    "Tile-local round-trip drifted.");
                return new Coordinate2D(localX, localY);
            }
            List<Coordinate2D> Ring(params (double, double)[] points) =>
                points.Select(p => Local(p.Item1, p.Item2)).ToList();

            var layer = new MvtLayer { Name = "building", Extent = extent };
            var first = new MvtFeature { Id = 152170, HasId = true, Type = MvtGeometryType.Polygon };
            first.Tags["render_height"] = 10.0;
            first.Polygons.Add(new MvtPolygon(Ring(
                (13.40331495, 52.54892170), (13.40335250, 52.54875860), (13.40299308, 52.54872272),
                (13.40297699, 52.54879448), (13.40297699, 52.54889234), (13.40301991, 52.54889560),
                (13.40303063, 52.54885320), (13.40305209, 52.54884667), (13.40323985, 52.54886624),
                (13.40326130, 52.54887603), (13.40325058, 52.54891517), (13.40331495, 52.54892170)),
                new List<List<Coordinate2D>>
                {
                    Ring((13.40297699, 52.54879448), (13.40299308, 52.54872272),
                        (13.40297699, 52.54872272), (13.40297699, 52.54879448))
                }));
            var second = new MvtFeature { Id = 152170, HasId = true, Type = MvtGeometryType.Polygon };
            second.Tags["render_height"] = 10.0;
            second.Polygons.Add(new MvtPolygon(Ring(
                (13.40367973, 52.54895106), (13.40371728, 52.54878796), (13.40335250, 52.54875860),
                (13.40331495, 52.54892170), (13.40339005, 52.54892822), (13.40339541, 52.54889886),
                (13.40339005, 52.54889886), (13.40338469, 52.54887603), (13.40363145, 52.54889560),
                (13.40361536, 52.54891844), (13.40360999, 52.54894779), (13.40367973, 52.54895106)),
                new List<List<Coordinate2D>>()));
            layer.Features.Add(first);
            layer.Features.Add(second);
            var synthetic = new OsmTileLoadResult(
                new[] { new OsmTileData(zoom, tileX, tileY, new[] { layer }) }, "test", zoom);
            var box = new BoundingBox2D(13.4029, 52.5487, 13.4038, 52.5490);
            var data = OsmTileMapping.Map(synthetic, new OsmTileMapOptions
            {
                BoundingBox4326 = box, IncludeBuildings = true
            });
            Need(data.Buildings.Count == 1, $"Expected one unioned building, got {data.Buildings.Count}.");
            Need(data.Buildings[0].OuterRings.Count > 0 &&
                data.Buildings[0].OuterRings.Sum(r => r.Points.Count) > 0,
                "The repaired union produced no footprint.");
        });

        Check("An inner ring outside every outer ring is repaired instead of skipping the feature", () =>
        {
            // A clipped ring whose first point lies inside its shell but which
            // bulges outside it: the decoder classifies it as an inner ring,
            // and the output builder would skip the whole feature. The mapping
            // must repair it so no inner ring is left outside every outer ring.
            const int tileX = 8802, tileY = 5371, zoom = 14, extent = 4096;
            Coordinate2D Local(double lon, double lat)
            {
                var n = 1 << zoom;
                var localX = ((lon + 180.0) / 360.0 * n - tileX) * extent;
                var mercator = Math.Asinh(Math.Tan(lat * Math.PI / 180.0));
                var localY = ((1.0 - mercator / Math.PI) / 2.0 * n - tileY) * extent;
                return new Coordinate2D(localX, localY);
            }
            List<Coordinate2D> Ring(params (double, double)[] points) =>
                points.Select(p => Local(p.Item1, p.Item2)).ToList();

            var layer = new MvtLayer { Name = "building", Extent = extent };
            var feature = new MvtFeature { Id = 999, HasId = true, Type = MvtGeometryType.Polygon };
            feature.Tags["render_height"] = 8.0;
            feature.Polygons.Add(new MvtPolygon(Ring(
                (13.4030, 52.5480), (13.4040, 52.5480), (13.4040, 52.5490),
                (13.4030, 52.5490), (13.4030, 52.5480)),
                new List<List<Coordinate2D>>
                {
                    Ring((13.4035, 52.5485), (13.4050, 52.5485), (13.4050, 52.5475),
                        (13.4035, 52.5475), (13.4035, 52.5485))
                }));
            layer.Features.Add(feature);
            var synthetic = new OsmTileLoadResult(
                new[] { new OsmTileData(zoom, tileX, tileY, new[] { layer }) }, "test", zoom);
            var data = OsmTileMapping.Map(synthetic, new OsmTileMapOptions
            {
                BoundingBox4326 = new BoundingBox2D(13.4020, 52.5470, 13.4060, 52.5500),
                IncludeBuildings = true
            });
            Need(data.Buildings.Count == 1, $"Expected the feature to survive repair, got {data.Buildings.Count}.");
            Need(data.StatusNote.Contains("Repaired", StringComparison.Ordinal),
                "The repair was not reported in the status note.");
            var factory = new NetTopologySuite.Geometries.GeometryFactory();
            var shells = data.Buildings[0].OuterRings.Select(r => factory.CreatePolygon(
                r.Points.Select(p => new NetTopologySuite.Geometries.Coordinate(p.X, p.Y)).ToArray())).ToList();
            foreach (var inner in data.Buildings[0].InnerRings)
            {
                var hole = factory.CreatePolygon(inner.Points.Select(p =>
                    new NetTopologySuite.Geometries.Coordinate(p.X, p.Y)).ToArray());
                Need(shells.Any(s => s.Covers(hole)), "An inner ring is still outside every outer ring after repair.");
            }
        });

        Console.WriteLine($"OSM tile mapping checks passed ({checks} cases).");
    }

    private static double RingArea(List<Coordinate2D> ring)
    {
        double area = 0;
        for (var i = 0; i < ring.Count - 1; i++)
            area += ring[i].X * ring[i + 1].Y - ring[i + 1].X * ring[i].Y;
        return Math.Abs(area) / 2;
    }
}
