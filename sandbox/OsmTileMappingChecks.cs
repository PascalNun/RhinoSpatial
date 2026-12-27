using System.Globalization;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;
using NetTopologySuite.Operation.Union;
using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

/// <summary>
/// Verifies OsmTileMapping against the recorded fixtures. Area coverage comes
/// from an independent NTS probe of the raw decode (union of the in-box parts
/// with invalid rings repaired), not from the mapper; exact counts are
/// regression anchors measured on the fixtures and cross-checked by that
/// coverage probe.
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
    private static readonly HashSet<string> TileRoadClasses = new(StringComparer.Ordinal)
        { "motorway", "trunk", "primary", "secondary", "tertiary", "minor", "service" };
    private static readonly GeometryFactory Factory = new();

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

    private static Polygon BoxPolygon(BoundingBox2D box) => Factory.CreatePolygon(new[]
    {
        new Coordinate(box.MinX, box.MinY), new Coordinate(box.MaxX, box.MinY),
        new Coordinate(box.MaxX, box.MaxY), new Coordinate(box.MinX, box.MaxY),
        new Coordinate(box.MinX, box.MinY)
    });

    private static double RingArea(List<Coordinate2D> ring)
    {
        double area = 0;
        for (var i = 0; i < ring.Count - 1; i++)
            area += ring[i].X * ring[i + 1].Y - ring[i + 1].X * ring[i].Y;
        return Math.Abs(area) / 2;
    }

    private static double MappedArea(IEnumerable<OsmAreaFeature> features) => features.Sum(f =>
        f.OuterRings.Sum(r => RingArea(r.Points)) - f.InnerRings.Sum(r => RingArea(r.Points)));

    private static bool TagsEqual(Dictionary<string, string?> a, Dictionary<string, string?> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (k, v) in a)
            if (!b.TryGetValue(k, out var other) || other != v) return false;
        return true;
    }

    /// <summary>
    /// Independent probe: every raw polygon part of the category whose clip to
    /// the study box has positive area, unioned with NTS directly (invalid
    /// rings repaired with a zero buffer first). Returns (part count, union
    /// area). This is the coverage the mapper must preserve.
    /// </summary>
    private static (int Parts, double UnionArea) ProbeCategory(OsmTileLoadResult load, string category)
    {
        var clip = BoxPolygon(Study);
        var geoms = new List<Geometry>();
        var parts = 0;
        foreach (var tile in load.Tiles)
        foreach (var layer in tile.Layers)
        {
            var layerCategory = layer.Name switch
            {
                "building" => "building",
                "water" => "water",
                "landcover" => "green",
                _ => null
            };
            if (layerCategory != category) continue;
            foreach (var feature in layer.Features)
            {
                if (feature.Type != MvtGeometryType.Polygon) continue;
                if (category == "building" && Truthy(feature.Tags, "hide_3d")) continue;
                if (category == "water")
                {
                    var cls = Tag(feature.Tags, "class");
                    if (cls is null || !new[] { "lake", "pond", "river", "canal", "reservoir", "ocean" }.Contains(cls)) continue;
                    if (Truthy(feature.Tags, "intermittent") || Tag(feature.Tags, "brunnel") == "tunnel") continue;
                }
                if (category == "green")
                {
                    var cls = Tag(feature.Tags, "class");
                    if (cls is not ("grass" or "wood")) continue;
                }
                foreach (var polygon in feature.Polygons)
                {
                    Coordinate Conv(Coordinate2D p)
                    {
                        var ll = TileMath.TileToLonLat(tile.X, tile.Y, tile.Zoom, p.X, p.Y, layer.Extent);
                        return new Coordinate(ll.X, ll.Y);
                    }
                    try
                    {
                        var shell = Factory.CreateLinearRing(polygon.Exterior.Select(Conv).ToArray());
                        var holes = polygon.Interiors.Select(r => Factory.CreateLinearRing(r.Select(Conv).ToArray())).ToArray();
                        var clipped = Factory.CreatePolygon(shell, holes).Intersection(clip);
                        if (clipped.Area <= 0) continue;
                        geoms.Add(clipped);
                        parts++;
                    }
                    catch (Exception) { /* invalid raw ring: no reliable probe evidence */ }
                }
            }
        }
        if (geoms.Count == 0) return (0, 0);
        var repaired = geoms.Select(g => g.IsValid ? g : g.Buffer(0)).ToList();
        return (parts, new UnaryUnionOp(repaired).Union().Area);
    }

    private static string? Tag(Dictionary<string, object?> tags, string key) =>
        tags.TryGetValue(key, out var value) ? value as string : null;

    private static bool Truthy(Dictionary<string, object?> tags, string key)
    {
        if (!tags.TryGetValue(key, out var value) || value is null) return false;
        return value switch
        {
            bool b => b,
            string s => s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1" || s.Equals("yes", StringComparison.OrdinalIgnoreCase),
            IConvertible c => Convert.ToDouble(c, CultureInfo.InvariantCulture) != 0,
            _ => false
        };
    }

    private static double Number(Dictionary<string, object?> tags, string key)
    {
        if (!tags.TryGetValue(key, out var value) || value is null) return 0;
        try { return Convert.ToDouble(value, CultureInfo.InvariantCulture); }
        catch (Exception ex) when (ex is FormatException or InvalidCastException) { return 0; }
    }

    /// <summary>
    /// Independent probe of the raw decode: in-box road line features, how
    /// many lie below grade (tunnel tag or negative layer), and the distinct
    /// in-box (tile, id) groups. The mapper's exclusion note must match the
    /// below-grade count exactly.
    /// </summary>
    private static (int InBox, int BelowGrade, int Groups, int BelowGradeGroups) ProbeRoads(OsmTileLoadResult load)
    {
        var inBox = 0; var below = 0;
        var groups = new HashSet<(int, int, long)>();
        var belowGroups = new HashSet<(int, int, long)>();
        foreach (var tile in load.Tiles)
        foreach (var layer in tile.Layers)
        {
            if (layer.Name != "transportation") continue;
            foreach (var feature in layer.Features)
            {
                if (feature.Type != MvtGeometryType.Line) continue;
                var cls = Tag(feature.Tags, "class");
                if (cls is null || !TileRoadClasses.Contains(cls)) continue;
                double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                foreach (var part in feature.Lines)
                foreach (var point in part)
                {
                    var ll = TileMath.TileToLonLat(tile.X, tile.Y, tile.Zoom, point.X, point.Y, layer.Extent);
                    minX = Math.Min(minX, ll.X); maxX = Math.Max(maxX, ll.X);
                    minY = Math.Min(minY, ll.Y); maxY = Math.Max(maxY, ll.Y);
                }
                if (maxX < Study.MinX || minX > Study.MaxX || maxY < Study.MinY || minY > Study.MaxY) continue;
                inBox++;
                var key = (tile.X, tile.Y, feature.HasId ? (long)feature.Id : -1L);
                groups.Add(key);
                var layerValue = Number(feature.Tags, "layer");
                if (Tag(feature.Tags, "brunnel") == "tunnel" || layerValue < 0) { below++; belowGroups.Add(key); }
            }
        }
        return (inBox, below, groups.Count, belowGroups.Count);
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

        Check("Area coverage matches the independent probe", () =>
        {
            var data = OsmTileMapping.Map(load, all);
            foreach (var (category, features) in new[]
            {
                ("building", (IEnumerable<OsmAreaFeature>)data.Buildings),
                ("water", data.WaterAreas),
                ("green", data.GreenAreas)
            })
            {
                var (parts, unionArea) = ProbeCategory(load, category);
                Need(parts > 0, $"Probe found no in-box {category} parts; check is vacuous.");
                var mapped = MappedArea(features);
                Need(mapped >= unionArea * 0.95,
                    $"{category}: mapped area {mapped:0.##########} below probe coverage {unionArea:0.##########}.");
                Need(mapped <= unionArea * 1.10,
                    $"{category}: mapped area {mapped:0.##########} far above probe coverage {unionArea:0.##########}.");
            }
        });

        Check("Footprint counts match the fixture anchors", () =>
        {
            var data = OsmTileMapping.Map(load, all);
            // Anchors measured on the recorded fixtures; the coverage probe
            // above independently verifies that no footprint area was lost.
            Need(data.Buildings.Count == 164, $"Expected 164 buildings, got {data.Buildings.Count}.");
            // One water body lies inside the box; a second river polygon only
            // touches the box boundary, so clipping yields an empty ring that
            // is left out instead of becoming a feature without geometry.
            Need(data.WaterAreas.Count == 1, $"Expected 1 water area, got {data.WaterAreas.Count}.");
            Need(data.GreenAreas.Count == 15, $"Expected 15 green areas, got {data.GreenAreas.Count}.");
            var (buildingParts, _) = ProbeCategory(load, "building");
            Need(data.Buildings.Count < buildingParts,
                $"Mapped {data.Buildings.Count} buildings from {buildingParts} raw in-box parts; duplicates were not removed.");
            Need(data.StatusNote.Contains("Reunited", StringComparison.Ordinal),
                "The duplicate reunite was not reported in the status note.");
            // The output builder reads the first point of the first outer ring;
            // no emitted feature may carry an empty ring.
            foreach (var feature in data.Buildings.Concat(data.WaterAreas).Concat(data.GreenAreas))
                Need(feature.OuterRings.Count > 0 && feature.OuterRings.All(r => r.Points.Count >= 3),
                    $"Feature {feature.Id} carries an empty outer ring.");
        });

        Check("World-copy bounds clip to the same source geometry", () =>
        {
            var ordinary = OsmTileMapping.Map(load, all);
            var shifted = OsmTileMapping.Map(load, all with
            {
                BoundingBox4326 = new BoundingBox2D(Study.MinX - 360.0, Study.MinY, Study.MaxX - 360.0, Study.MaxY)
            });
            Need(ordinary.Buildings.Count == shifted.Buildings.Count &&
                 ordinary.Roads.Count == shifted.Roads.Count &&
                 ordinary.WaterAreas.Count == shifted.WaterAreas.Count &&
                 ordinary.GreenAreas.Count == shifted.GreenAreas.Count &&
                 ordinary.Rails.Count == shifted.Rails.Count,
                "A world-copy interval changed the mapped feature counts.");
            Need(Math.Abs(MappedArea(ordinary.Buildings) - MappedArea(shifted.Buildings)) < 1e-8 &&
                 Math.Abs(MappedArea(ordinary.WaterAreas) - MappedArea(shifted.WaterAreas)) < 1e-8 &&
                 Math.Abs(MappedArea(ordinary.GreenAreas) - MappedArea(shifted.GreenAreas)) < 1e-8,
                "A world-copy interval changed the clipped area geometry.");
        });

        Check("Every area feature is one footprint with its holes attached", () =>
        {
            var data = OsmTileMapping.Map(load, all);
            foreach (var feature in data.Buildings.Concat(data.WaterAreas).Concat(data.GreenAreas))
            {
                Need(feature.OuterRings.Count == 1,
                    $"Feature {feature.Id} has {feature.OuterRings.Count} outer rings instead of one footprint.");
                var shell = Factory.CreatePolygon(Factory.CreateLinearRing(
                    feature.OuterRings[0].Points.Select(p => new Coordinate(p.X, p.Y)).ToArray()));
                foreach (var inner in feature.InnerRings)
                {
                    var hole = Factory.CreatePolygon(Factory.CreateLinearRing(
                        inner.Points.Select(p => new Coordinate(p.X, p.Y)).ToArray()));
                    Need(shell.Covers(hole), $"Feature {feature.Id} has an inner ring outside its outer ring.");
                }
            }
        });

        Check("No near-duplicate footprints remain", () =>
        {
            var data = OsmTileMapping.Map(load, all);
            foreach (var (category, features) in new[]
            {
                ("building", (IReadOnlyList<OsmAreaFeature>)data.Buildings),
                ("water", data.WaterAreas),
                ("green", data.GreenAreas)
            })
            {
                var geoms = features.Select(f =>
                {
                    try { return Factory.CreatePolygon(Factory.CreateLinearRing(
                        f.OuterRings[0].Points.Select(p => new Coordinate(p.X, p.Y)).ToArray())); }
                    catch { return (Polygon?)null; }
                }).ToList();
                var tree = new STRtree<int>();
                for (var i = 0; i < geoms.Count; i++)
                    if (geoms[i] is not null) tree.Insert(geoms[i]!.EnvelopeInternal, i);
                tree.Build();
                for (var i = 0; i < geoms.Count; i++)
                {
                    if (geoms[i] is null) continue;
                    foreach (var j in tree.Query(geoms[i]!.EnvelopeInternal))
                    {
                        if (j <= i || geoms[j] is null) continue;
                        if (!TagsEqual(features[i].Tags, features[j].Tags)) continue;
                        double shared;
                        try { shared = geoms[i]!.Intersection(geoms[j]!).Area; }
                        catch { continue; }
                        if (shared <= 0) continue;
                        var coverage = shared / Math.Min(geoms[i]!.Area, geoms[j]!.Area);
                        Need(coverage <= 0.9,
                            $"{category} features {features[i].Id}/{features[j].Id} overlap {coverage:0.00} with equal tags.");
                    }
                }
            }
        });

        Check("Buildings carry height tags and hide_3d stays skipped", () =>
        {
            var data = OsmTileMapping.Map(load, all);
            Need(data.Buildings.All(b => b.Tags.TryGetValue("height", out var h) &&
                double.TryParse(h, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0),
                "A mapped building lost its positive height tag.");
            Need(data.Buildings.All(b => b.SourceType == "tile"), "SourceType should be tile.");
        });

        Check("Road and rail output stays within bounds and value sets", () =>
        {
            var data = OsmTileMapping.Map(load, all);
            Need(data.Roads.Count == 83, $"Expected 83 road features, got {data.Roads.Count}.");
            Need(data.Rails.Count == 64, $"Expected 64 rail features, got {data.Rails.Count}.");
            // Independent bound: distinct mapped ids cannot exceed the raw
            // in-box (tile, id) groups minus the below-grade ones; cross-tile
            // reunite only removes.
            Need(data.Roads.Select(r => r.Id).Distinct().Count() == 50,
                $"Expected 50 unique road ids, got {data.Roads.Select(r => r.Id).Distinct().Count()}.");
            Need(data.Rails.Select(r => r.Id).Distinct().Count() == 4,
                $"Expected 4 unique rail ids, got {data.Rails.Select(r => r.Id).Distinct().Count()}.");
            Need(data.Roads.All(r => r.Tags.TryGetValue("highway", out var h) && h is not null && TodayRoadValues.Contains(h)),
                "A road carries a highway value outside today's set.");
            Need(data.Roads.All(r => r.CenterLine.Points.Count >= 2), "A road line has fewer than two points.");
            Need(data.Rails.All(r => r.Tags.TryGetValue("railway", out var v) && v is not null && TodayRailValues.Contains(v)),
                "A rail line carries a railway value outside today's effective set (subway must stay dropped).");
        });

        Check("Below-grade roads are excluded and reported against an independent probe", () =>
        {
            var data = OsmTileMapping.Map(load, all);
            var (inBox, belowGrade, groups, belowGradeGroups) = ProbeRoads(load);
            Need(belowGrade > 0, "Probe found no below-grade roads; check is vacuous.");
            Need(inBox > belowGrade, "Probe found only below-grade roads; check is vacuous.");
            Need(data.StatusNote.Contains($"Excluded {belowGrade} road feature(s) below grade", StringComparison.Ordinal),
                $"The status note does not report the probed {belowGrade} below-grade road(s): {data.StatusNote}");
            Need(data.Roads.Select(r => r.Id).Distinct().Count() <= groups - belowGradeGroups,
                "Distinct mapped road ids exceed the raw in-box groups minus the below-grade groups.");
            Need(data.Roads.All(r => !r.Tags.ContainsKey("layer")),
                "A road carries a layer tag; roads share one plane and keep no layer tags.");
        });

        Check("Road tunnels and negative layers are skipped; positive layers stay at grade", () =>
        {
            // Below-grade roads (tunnel tag or negative layer) stay out of the
            // above-ground context. A positive layer (bridge) changes nothing:
            // roads share one plane because OSM carries no absolute bridge height.
            const int tileX = 8802, tileY = 5371, zoom = 14, extent = 4096;
            Coordinate2D Local(double lon, double lat)
            {
                var n = 1 << zoom;
                var localX = ((lon + 180.0) / 360.0 * n - tileX) * extent;
                var mercator = Math.Asinh(Math.Tan(lat * Math.PI / 180.0));
                var localY = ((1.0 - mercator / Math.PI) / 2.0 * n - tileY) * extent;
                return new Coordinate2D(localX, localY);
            }
            List<Coordinate2D> Line(params (double, double)[] points) =>
                points.Select(p => Local(p.Item1, p.Item2)).ToList();

            var layer = new MvtLayer { Name = "transportation", Extent = extent };
            void Road(long id, string? brunnel, string? layerTag, params (double, double)[] points)
            {
                var feature = new MvtFeature { Id = (ulong)id, HasId = true, Type = MvtGeometryType.Line };
                feature.Tags["class"] = "minor";
                if (brunnel is not null) feature.Tags["brunnel"] = brunnel;
                if (layerTag is not null) feature.Tags["layer"] = layerTag;
                feature.Lines.Add(Line(points));
                layer.Features.Add(feature);
            }
            Road(1, null, null, (13.4030, 52.5475), (13.4040, 52.5480));
            Road(2, "tunnel", null, (13.4030, 52.5480), (13.4040, 52.5485));
            Road(3, null, "-1", (13.4030, 52.5485), (13.4040, 52.5490));
            Road(4, "bridge", "1", (13.4045, 52.5475), (13.4055, 52.5480));
            Road(5, null, "2", (13.4045, 52.5480), (13.4055, 52.5485));
            // Outside the study box: excluded silently, not counted in the note.
            Road(6, "tunnel", null, (13.4070, 52.5480), (13.4080, 52.5485));
            var synthetic = new OsmTileLoadResult(
                new[] { new OsmTileData(zoom, tileX, tileY, new[] { layer }) }, "test", zoom);
            var data = OsmTileMapping.Map(synthetic, new OsmTileMapOptions
            {
                BoundingBox4326 = new BoundingBox2D(13.4020, 52.5470, 13.4060, 52.5500),
                IncludeRoads = true
            });
            Need(data.Roads.Count == 3, $"Expected 3 roads (plain, bridge, layer 2), got {data.Roads.Count}.");
            Need(data.Roads.Select(r => r.Id).OrderBy(id => id).SequenceEqual(new long[] { 1, 4, 5 }),
                "The surviving road ids are not the plain, bridge and layer-2 roads.");
            Need(data.Roads.All(r => !r.Tags.ContainsKey("layer")),
                "A road kept a layer tag; positive layers must stay at grade like any other road.");
            Need(data.StatusNote.Contains("Excluded 2 road feature(s) below grade", StringComparison.Ordinal),
                $"The note should count only the two in-box exclusions: {data.StatusNote}");
        });

        Check("Every emitted feature is clipped to the study box", () =>
        {
            var data = OsmTileMapping.Map(load, all);
            const double eps = 1e-9;
            bool Inside(Coordinate2D p) =>
                p.X >= Study.MinX - eps && p.X <= Study.MaxX + eps && p.Y >= Study.MinY - eps && p.Y <= Study.MaxY + eps;
            foreach (var area in data.Buildings.Concat(data.WaterAreas).Concat(data.GreenAreas))
                foreach (var ring in area.OuterRings.Concat(area.InnerRings))
                    Need(ring.Points.All(Inside), "An area ring has points outside the study box.");
            foreach (var line in data.Roads.Concat(data.Rails))
            {
                Need(line.CenterLine.Points.Count >= 2, "A clipped line has fewer than two points.");
                Need(line.CenterLine.Points.All(Inside), $"Line feature {line.Id} has points outside the study box.");
            }
        });

        Check("Invalid road and rail lines are omitted with explicit category diagnostics", () =>
        {
            foreach (var category in new[] { "road", "rail" })
            {
                var layer = new MvtLayer { Name = "transportation", Extent = 1 };
                var feature = new MvtFeature { Id = 7, HasId = true, Type = MvtGeometryType.Line };
                feature.Tags["class"] = category == "road" ? "minor" : "rail";
                if (category == "rail") feature.Tags["subclass"] = "rail";
                feature.Lines.Add(new List<Coordinate2D>
                {
                    new(0.25, 0.5), new(double.NaN, 0.5), new(0.75, 0.5)
                });
                layer.Features.Add(feature);
                var synthetic = new OsmTileLoadResult(
                    new[] { new OsmTileData(0, 0, 0, new[] { layer }) }, "test", 0);
                var data = OsmTileMapping.Map(synthetic, new OsmTileMapOptions
                {
                    BoundingBox4326 = new BoundingBox2D(-100, -10, 100, 10),
                    IncludeRoads = category == "road",
                    IncludeRail = category == "rail"
                });
                Need(data.Roads.Count == 0 && data.Rails.Count == 0,
                    $"The invalid {category} reached the output dataset.");
                Need(data.UnavailableCategories.Contains(category, StringComparer.Ordinal),
                    $"The partial {category} category was not marked incomplete.");
                Need(data.StatusNote.Contains($"Skipped {category} tile/7", StringComparison.Ordinal),
                    $"The {category} clipping omission was silent: {data.StatusNote}");

                var mixedLayer = new MvtLayer { Name = "transportation", Extent = 1 };
                var mixedFeature = new MvtFeature { Id = 8, HasId = true, Type = MvtGeometryType.Line };
                mixedFeature.Tags["class"] = category == "road" ? "minor" : "rail";
                if (category == "rail") mixedFeature.Tags["subclass"] = "rail";
                mixedFeature.Lines.Add(new List<Coordinate2D> { new(double.NaN, 0.5), new(0.75, 0.5) });
                mixedFeature.Lines.Add(new List<Coordinate2D> { new(0.25, 0.5), new(0.75, 0.5) });
                mixedLayer.Features.Add(mixedFeature);
                var mixedData = OsmTileMapping.Map(new OsmTileLoadResult(
                    new[] { new OsmTileData(0, 0, 0, new[] { mixedLayer }) }, "test", 0),
                    new OsmTileMapOptions
                    {
                        BoundingBox4326 = new BoundingBox2D(-100, -10, 100, 10),
                        IncludeRoads = category == "road",
                        IncludeRail = category == "rail"
                    });
                var lines = mixedData.Roads.Concat(mixedData.Rails).ToList();
                Need(lines.Count == 1 && lines[0].CenterLine.Points.All(point =>
                    double.IsFinite(point.X) && double.IsFinite(point.Y)),
                    $"Valid and invalid {category} parts were not separated before merging.");
                Need(mixedData.UnavailableCategories.Contains(category) &&
                    mixedData.StatusNote.Contains($"Skipped {category} tile/8", StringComparison.Ordinal),
                    $"The partially valid {category} group was treated as complete.");

                foreach (var invalidY in new[] { double.PositiveInfinity, 1000.0 })
                {
                    var saturatedLayer = new MvtLayer { Name = "transportation", Extent = 1 };
                    var saturatedFeature = new MvtFeature { Id = 9, HasId = true, Type = MvtGeometryType.Line };
                    saturatedFeature.Tags["class"] = category == "road" ? "minor" : "rail";
                    if (category == "rail") saturatedFeature.Tags["subclass"] = "rail";
                    saturatedFeature.Lines.Add(new List<Coordinate2D> { new(0.25, invalidY), new(0.75, 0.5) });
                    saturatedLayer.Features.Add(saturatedFeature);
                    var saturatedData = OsmTileMapping.Map(new OsmTileLoadResult(
                        new[] { new OsmTileData(0, 0, 0, new[] { saturatedLayer }) }, "test", 0),
                        new OsmTileMapOptions
                        {
                            BoundingBox4326 = new BoundingBox2D(-100, -85, 100, 85),
                            IncludeRoads = category == "road",
                            IncludeRail = category == "rail"
                        });
                    Need(saturatedData.Roads.Count == 0 && saturatedData.Rails.Count == 0 &&
                        saturatedData.UnavailableCategories.Contains(category) &&
                        saturatedData.StatusNote.Contains($"Skipped {category} tile/9", StringComparison.Ordinal),
                        $"Local Y {invalidY} saturated into valid-looking {category} geometry.");
                }
            }
        });

        Check("Include flags restrict the mapped categories", () =>
        {
            var buildingsOnly = OsmTileMapping.Map(load, new OsmTileMapOptions
            {
                BoundingBox4326 = Study, IncludeBuildings = true, IncludeRoads = false,
                IncludeWater = false, IncludeGreen = false, IncludeRail = false
            });
            Need(buildingsOnly.Buildings.Count == 164, "Buildings missing with buildings-only mapping.");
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

        Check("Copies of one footprint in different tiles reunite into one feature", () =>
        {
            // The provider delivers buffer-zone copies of the same building in
            // adjacent tiles under unrelated batch ids. Two tiles carrying the
            // same ring with the same height must produce one footprint.
            const int zoom = 14, extent = 4096;
            Coordinate2D Local(int tileX, int tileY, double lon, double lat)
            {
                var n = 1 << zoom;
                var localX = ((lon + 180.0) / 360.0 * n - tileX) * extent;
                var mercator = Math.Asinh(Math.Tan(lat * Math.PI / 180.0));
                var localY = ((1.0 - mercator / Math.PI) / 2.0 * n - tileY) * extent;
                return new Coordinate2D(localX, localY);
            }
            List<Coordinate2D> Ring(int tileX, int tileY, params (double, double)[] points) =>
                points.Select(p => Local(tileX, tileY, p.Item1, p.Item2)).ToList();

            MvtLayer BuildingLayer(int tileX, int tileY, ulong id)
            {
                var layer = new MvtLayer { Name = "building", Extent = extent };
                var feature = new MvtFeature { Id = id, HasId = true, Type = MvtGeometryType.Polygon };
                feature.Tags["render_height"] = 12.0;
                feature.Polygons.Add(new MvtPolygon(Ring(tileX, tileY,
                    (13.4010, 52.5210), (13.4020, 52.5210), (13.4020, 52.5220),
                    (13.4010, 52.5220), (13.4010, 52.5210)), new List<List<Coordinate2D>>()));
                layer.Features.Add(feature);
                return layer;
            }
            var synthetic = new OsmTileLoadResult(new[]
            {
                new OsmTileData(zoom, 8802, 5371, new[] { BuildingLayer(8802, 5371, 111) }),
                new OsmTileData(zoom, 8803, 5371, new[] { BuildingLayer(8803, 5371, 999) })
            }, "test", zoom);
            var data = OsmTileMapping.Map(synthetic, new OsmTileMapOptions
            {
                BoundingBox4326 = new BoundingBox2D(13.4005, 52.5205, 13.4025, 52.5225),
                IncludeBuildings = true
            });
            Need(data.Buildings.Count == 1, $"Expected one reunited footprint, got {data.Buildings.Count}.");
            var area = MappedArea(data.Buildings);
            // Source ring is 0.001 x 0.001 degrees; the reunited footprint
            // must keep that area (square degrees, lon/lat space).
            Need(area > 0.0000009 && area < 0.0000011,
                $"Reunited footprint area {area:0.##########} does not match the source ring.");
        });

        Check("Same-tile near-duplicates merge but distinct neighbours stay separate", () =>
        {
            const int zoom = 14, extent = 4096, tileX = 8802, tileY = 5371;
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
            MvtFeature Building(ulong id, List<Coordinate2D> ring)
            {
                var feature = new MvtFeature { Id = id, HasId = true, Type = MvtGeometryType.Polygon };
                feature.Tags["render_height"] = 9.0;
                feature.Polygons.Add(new MvtPolygon(ring, new List<List<Coordinate2D>>()));
                return feature;
            }

            // Near-duplicate: second ring covers >50% of the first.
            var layer = new MvtLayer { Name = "building", Extent = extent };
            layer.Features.Add(Building(1, Ring(
                (13.4010, 52.5210), (13.4020, 52.5210), (13.4020, 52.5220),
                (13.4010, 52.5220), (13.4010, 52.5210))));
            layer.Features.Add(Building(2, Ring(
                (13.4011, 52.5211), (13.4019, 52.5211), (13.4019, 52.5219),
                (13.4011, 52.5219), (13.4011, 52.5211))));
            var synthetic = new OsmTileLoadResult(
                new[] { new OsmTileData(zoom, tileX, tileY, new[] { layer }) }, "test", zoom);
            var box = new BoundingBox2D(13.4005, 52.5205, 13.4025, 52.5225);
            var merged = OsmTileMapping.Map(synthetic, new OsmTileMapOptions { BoundingBox4326 = box, IncludeBuildings = true });
            Need(merged.Buildings.Count == 1, $"Expected the near-duplicate to merge, got {merged.Buildings.Count}.");

            // Distinct neighbours sharing only an edge must not merge.
            var neighbours = new MvtLayer { Name = "building", Extent = extent };
            neighbours.Features.Add(Building(1, Ring(
                (13.4010, 52.5210), (13.4020, 52.5210), (13.4020, 52.5220),
                (13.4010, 52.5220), (13.4010, 52.5210))));
            neighbours.Features.Add(Building(2, Ring(
                (13.4020, 52.5210), (13.4030, 52.5210), (13.4030, 52.5220),
                (13.4020, 52.5220), (13.4020, 52.5210))));
            var synthetic2 = new OsmTileLoadResult(
                new[] { new OsmTileData(zoom, tileX, tileY, new[] { neighbours }) }, "test", zoom);
            var box2 = new BoundingBox2D(13.4005, 52.5205, 13.4035, 52.5225);
            var separate = OsmTileMapping.Map(synthetic2, new OsmTileMapOptions { BoundingBox4326 = box2, IncludeBuildings = true });
            Need(separate.Buildings.Count == 2, $"Expected two distinct neighbours, got {separate.Buildings.Count}.");
        });

        Check("Invalid tile fragments cannot crash the mapping", () =>
        {
            // Rings captured from a live OpenFreeMap building batch whose hole
            // lies on the shell boundary; the classic overlay engine threw
            // "side location conflict" on these. Tile-local coordinates
            // round-trip through TileMath.TileToLonLat.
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
            Need(data.Buildings.Count >= 1, "The invalid fragments produced no footprint at all.");
            Need(data.Buildings.All(b => b.OuterRings.Count == 1 && b.OuterRings[0].Points.Count > 0),
                "A surviving footprint has no usable outer ring.");
        });

        Check("An inner ring outside every outer ring is repaired instead of dropping the footprint", () =>
        {
            // A ring whose first point lies inside its shell but which bulges
            // outside it: the decoder classifies it as an inner ring, and the
            // output builder would skip the feature. The mapping must repair
            // it so no inner ring is left outside its outer ring.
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
            Need(data.Buildings.Count >= 1, $"Expected the footprint to survive repair, got {data.Buildings.Count}.");
            Need(data.StatusNote.Contains("Repaired", StringComparison.Ordinal),
                "The repair was not reported in the status note.");
            foreach (var building in data.Buildings)
            {
                var shell = Factory.CreatePolygon(Factory.CreateLinearRing(
                    building.OuterRings[0].Points.Select(p => new Coordinate(p.X, p.Y)).ToArray()));
                foreach (var inner in building.InnerRings)
                {
                    var hole = Factory.CreatePolygon(Factory.CreateLinearRing(
                        inner.Points.Select(p => new Coordinate(p.X, p.Y)).ToArray()));
                    Need(shell.Covers(hole), "An inner ring is still outside its outer ring after repair.");
                }
            }
        });

        Check("Inner rings touching their shell are repaired instead of skipped", () =>
        {
            // Provider data carries inner rings that share vertices or edge
            // segments with the outer ring (degenerate slivers, courtyards
            // open to the outside). NTS accepts them, but the output builder's
            // planar Brep formation rejects the shared vertices and skips the
            // feature. The mapping must shrink such rings by ~1 mm so no
            // emitted hole touches its shell, preserving the footprint area.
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
            var feature = new MvtFeature { Id = 4242, HasId = true, Type = MvtGeometryType.Polygon };
            feature.Tags["render_height"] = 10.0;
            // Point touch: the hole shares the shell's corner vertex.
            (double, double)[] shell1LL = { (13.4030, 52.5480), (13.4040, 52.5480), (13.4040, 52.5490), (13.4030, 52.5490), (13.4030, 52.5480) };
            (double, double)[] hole1LL = { (13.4040, 52.5490), (13.4035, 52.5485), (13.4038, 52.5486), (13.4040, 52.5490) };
            feature.Polygons.Add(new MvtPolygon(Ring(shell1LL), new List<List<Coordinate2D>> { Ring(hole1LL) }));
            // Edge touch: the hole shares a segment with the shell's east edge.
            (double, double)[] shell2LL = { (13.4050, 52.5480), (13.4060, 52.5480), (13.4060, 52.5490), (13.4050, 52.5490), (13.4050, 52.5480) };
            (double, double)[] hole2LL = { (13.4058, 52.5482), (13.4060, 52.5482), (13.4060, 52.5484), (13.4058, 52.5484), (13.4058, 52.5482) };
            feature.Polygons.Add(new MvtPolygon(Ring(shell2LL), new List<List<Coordinate2D>> { Ring(hole2LL) }));
            layer.Features.Add(feature);
            var synthetic = new OsmTileLoadResult(
                new[] { new OsmTileData(zoom, tileX, tileY, new[] { layer }) }, "test", zoom);
            var data = OsmTileMapping.Map(synthetic, new OsmTileMapOptions
            {
                BoundingBox4326 = new BoundingBox2D(13.4020, 52.5470, 13.4070, 52.5500),
                IncludeBuildings = true
            });
            Need(data.Buildings.Count == 2, $"Expected both footprints to survive, got {data.Buildings.Count}.");
            Need(data.StatusNote.Contains("Repaired", StringComparison.Ordinal),
                "The touching-ring repair was not reported in the status note.");
            var factory = new NetTopologySuite.Geometries.GeometryFactory();
            foreach (var building in data.Buildings)
            {
                var shell = factory.CreatePolygon(factory.CreateLinearRing(
                    building.OuterRings[0].Points.Select(p => new NetTopologySuite.Geometries.Coordinate(p.X, p.Y)).ToArray()));
                foreach (var inner in building.InnerRings)
                {
                    var hole = factory.CreatePolygon(factory.CreateLinearRing(
                        inner.Points.Select(p => new NetTopologySuite.Geometries.Coordinate(p.X, p.Y)).ToArray()));
                    Need(shell.Covers(hole), "A repaired inner ring is outside its outer ring.");
                    Need(!shell.ExteriorRing.Intersects(hole.ExteriorRing),
                        "A repaired inner ring still touches its outer ring.");
                }
            }
            // Area is preserved within the shrink epsilon (degree space).
            double DegArea((double, double)[] pts)
            {
                double a = 0;
                for (var i = 0; i < pts.Length - 1; i++)
                    a += pts[i].Item1 * pts[i + 1].Item2 - pts[i + 1].Item1 * pts[i].Item2;
                return Math.Abs(a) / 2;
            }
            var area = data.Buildings.Sum(b => RingArea(b.OuterRings[0].Points) - b.InnerRings.Sum(r => RingArea(r.Points)));
            var expected = DegArea(shell1LL) - DegArea(hole1LL) + DegArea(shell2LL) - DegArea(hole2LL);
            Need(Math.Abs(area - expected) / expected < 0.02,
                $"Repaired footprint area {area:0.##########} deviates from expected {expected:0.##########}.");
        });

        Check("Inner rings collapsing at the repair tolerance are omitted without losing the shell", () =>
        {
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
            var degenerate = new MvtFeature { Id = 4243, HasId = true, Type = MvtGeometryType.Polygon };
            degenerate.Tags["render_height"] = 10.0;
            // Captured provider sliver: valid in degree space, but its negative
            // buffer at the repair tolerance is empty and Rhino's transform
            // cleanup reduces it to fewer than four points.
            degenerate.Polygons.Add(new MvtPolygon(Ring(
                (13.4030, 52.5480), (13.4040, 52.5480), (13.4040, 52.5490),
                (13.4030, 52.5490), (13.4030, 52.5480)),
                new List<List<Coordinate2D>>
                {
                    Ring((13.4035, 52.5485), (13.40350010201914, 52.54849996110742),
                        (13.4035, 52.548500004330396), (13.4035, 52.5485))
                }));
            var courtyard = new MvtFeature { Id = 4244, HasId = true, Type = MvtGeometryType.Polygon };
            courtyard.Tags["render_height"] = 10.0;
            courtyard.Polygons.Add(new MvtPolygon(Ring(
                (13.4050, 52.5480), (13.4060, 52.5480), (13.4060, 52.5490),
                (13.4050, 52.5490), (13.4050, 52.5480)),
                new List<List<Coordinate2D>>
                {
                    Ring((13.4054, 52.5484), (13.4056, 52.5484), (13.4056, 52.5486),
                        (13.4054, 52.5486), (13.4054, 52.5484))
                }));
            layer.Features.Add(degenerate);
            layer.Features.Add(courtyard);
            var synthetic = new OsmTileLoadResult(
                new[] { new OsmTileData(zoom, tileX, tileY, new[] { layer }) }, "test", zoom);
            var data = OsmTileMapping.Map(synthetic, new OsmTileMapOptions
            {
                BoundingBox4326 = new BoundingBox2D(13.4020, 52.5470, 13.4070, 52.5500),
                IncludeBuildings = true
            });
            Need(data.Buildings.Count == 2, $"Expected both outer footprints to survive, got {data.Buildings.Count}.");
            Need(data.Buildings.Single(b => b.Id == 4243).InnerRings.Count == 0,
                "The collapsible sliver was not omitted.");
            Need(data.Buildings.Single(b => b.Id == 4244).InnerRings.Count == 1,
                "The ordinary courtyard was incorrectly omitted.");
            Need(data.StatusNote.Contains("Repaired", StringComparison.Ordinal),
                "The degenerate-ring repair was not reported in the status note.");
        });

        Check("A narrow orphan ring remains a standalone footprint", () =>
        {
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
            double DegArea((double, double)[] points)
            {
                double area = 0;
                for (var i = 0; i < points.Length - 1; i++)
                    area += points[i].Item1 * points[i + 1].Item2 - points[i + 1].Item1 * points[i].Item2;
                return Math.Abs(area) / 2;
            }

            var shell = new[] { (13.4030, 52.5480), (13.4040, 52.5480), (13.4040, 52.5490), (13.4030, 52.5490), (13.4030, 52.5480) };
            var orphan = new[] { (13.4050, 52.5485), (13.4060, 52.5485), (13.4060, 52.548500005), (13.4050, 52.548500005), (13.4050, 52.5485) };
            var layer = new MvtLayer { Name = "building", Extent = extent };
            var feature = new MvtFeature { Id = 4245, HasId = true, Type = MvtGeometryType.Polygon };
            feature.Tags["render_height"] = 10.0;
            feature.Polygons.Add(new MvtPolygon(Ring(shell), new List<List<Coordinate2D>> { Ring(orphan) }));
            layer.Features.Add(feature);
            var synthetic = new OsmTileLoadResult(
                new[] { new OsmTileData(zoom, tileX, tileY, new[] { layer }) }, "test", zoom);
            var data = OsmTileMapping.Map(synthetic, new OsmTileMapOptions
            {
                BoundingBox4326 = new BoundingBox2D(13.4020, 52.5470, 13.4070, 52.5500),
                IncludeBuildings = true
            });
            Need(data.Buildings.Count == 2, $"Expected the shell and narrow orphan to survive, got {data.Buildings.Count}.");
            Need(data.Buildings.All(b => b.InnerRings.Count == 0), "The orphan was still emitted as an inner ring.");
            var orphanArea = DegArea(orphan);
            Need(data.Buildings.Any(b => Math.Abs(RingArea(b.OuterRings[0].Points) - orphanArea) <= Math.Max(1e-20, orphanArea * 0.02)),
                "The narrow standalone footprint lost its area.");
        });

        Check("Topology-changing touching holes are retained for validation", () =>
        {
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
            double DegArea((double, double)[] points)
            {
                double area = 0;
                for (var i = 0; i < points.Length - 1; i++)
                    area += points[i].Item1 * points[i + 1].Item2 - points[i + 1].Item1 * points[i].Item2;
                return Math.Abs(area) / 2;
            }

            var shell = new[] { (13.4030, 52.5480), (13.4040, 52.5480), (13.4040, 52.5490), (13.4030, 52.5490), (13.4030, 52.5480) };
            var dumbbell = new[]
            {
                (13.4030, 52.5484), (13.4031, 52.5484), (13.4031, 52.548499998),
                (13.4033, 52.548499998), (13.4033, 52.5484), (13.4034, 52.5484),
                (13.4034, 52.5486), (13.4033, 52.5486), (13.4033, 52.548500002),
                (13.4031, 52.548500002), (13.4031, 52.5486), (13.4030, 52.5486),
                (13.4030, 52.5484)
            };
            var secondShell = new[] { (13.4050, 52.5480), (13.4060, 52.5480), (13.4060, 52.5490), (13.4050, 52.5490), (13.4050, 52.5480) };
            var substantialLoss = new[]
            {
                (13.4050, 52.5481), (13.405000005, 52.5481), (13.405000005, 52.548499998),
                (13.4053, 52.548499998), (13.4053, 52.5481), (13.40530003, 52.5481),
                (13.40530003, 52.5489), (13.4053, 52.5489), (13.4053, 52.548500002),
                (13.405000005, 52.548500002), (13.405000005, 52.5489), (13.4050, 52.5489),
                (13.4050, 52.5481)
            };
            var layer = new MvtLayer { Name = "building", Extent = extent };
            var feature = new MvtFeature { Id = 4246, HasId = true, Type = MvtGeometryType.Polygon };
            feature.Tags["render_height"] = 10.0;
            feature.Polygons.Add(new MvtPolygon(Ring(shell), new List<List<Coordinate2D>> { Ring(dumbbell) }));
            layer.Features.Add(feature);
            var lossFeature = new MvtFeature { Id = 4247, HasId = true, Type = MvtGeometryType.Polygon };
            lossFeature.Tags["render_height"] = 10.0;
            lossFeature.Polygons.Add(new MvtPolygon(Ring(secondShell), new List<List<Coordinate2D>> { Ring(substantialLoss) }));
            layer.Features.Add(lossFeature);
            var synthetic = new OsmTileLoadResult(
                new[] { new OsmTileData(zoom, tileX, tileY, new[] { layer }) }, "test", zoom);
            var data = OsmTileMapping.Map(synthetic, new OsmTileMapOptions
            {
                BoundingBox4326 = new BoundingBox2D(13.4020, 52.5470, 13.4070, 52.5500),
                IncludeBuildings = true
            });
            Need(data.Buildings.Count == 2, $"Expected both original features to survive, got {data.Buildings.Count}.");
            void NeedRetained(int id, (double, double)[] points)
            {
                var building = data.Buildings.Single(b => b.Id == id);
                Need(building.InnerRings.Count == 1, $"Feature {id} did not retain its original hole.");
                var expectedArea = DegArea(points);
                var actualArea = RingArea(building.InnerRings[0].Points);
                Need(Math.Abs(actualArea - expectedArea) <= Math.Max(1e-20, expectedArea * 0.02),
                    $"Feature {id} lost hole area: expected {expectedArea:R}, got {actualArea:R}.");
            }
            NeedRetained(4246, dumbbell);
            NeedRetained(4247, substantialLoss);
            Need(data.StatusNote.Contains("original geometry was retained", StringComparison.Ordinal),
                $"The rejected repair was not reported: {data.StatusNote}");
        });

        Check("Degenerate rings are left out with a note instead of crashing the mapping", () =>
        {
            // A two-point exterior crossing the study box cannot form a ring;
            // clipping must report it and continue instead of throwing.
            const int tileX = 8802, tileY = 5371, zoom = 14, extent = 4096;
            Coordinate2D Local(double lon, double lat)
            {
                var n = 1 << zoom;
                var localX = ((lon + 180.0) / 360.0 * n - tileX) * extent;
                var mercator = Math.Asinh(Math.Tan(lat * Math.PI / 180.0));
                var localY = ((1.0 - mercator / Math.PI) / 2.0 * n - tileY) * extent;
                return new Coordinate2D(localX, localY);
            }
            var layer = new MvtLayer { Name = "building", Extent = extent };
            var feature = new MvtFeature { Id = 777, HasId = true, Type = MvtGeometryType.Polygon };
            feature.Tags["render_height"] = 10.0;
            feature.Polygons.Add(new MvtPolygon(
                new List<Coordinate2D> { Local(13.4010, 52.5480), Local(13.4070, 52.5480) },
                new List<List<Coordinate2D>>()));
            layer.Features.Add(feature);
            var synthetic = new OsmTileLoadResult(
                new[] { new OsmTileData(zoom, tileX, tileY, new[] { layer }) }, "test", zoom);
            var data = OsmTileMapping.Map(synthetic, new OsmTileMapOptions
            {
                BoundingBox4326 = new BoundingBox2D(13.4020, 52.5470, 13.4060, 52.5500),
                IncludeBuildings = true
            });
            Need(data.Buildings.Count == 0, $"Degenerate ring produced {data.Buildings.Count} buildings.");
            Need(data.StatusNote.Contains("could not be clipped", StringComparison.Ordinal),
                $"The degenerate ring was not reported: {data.StatusNote}");
        });

        Check("Ocean fragments stitch across adjacent tiles after selection clipping", () =>
        {
            const int zoom = 14, extent = 4096, tileY = 5371, leftX = 8802, rightX = 8803;
            Coordinate2D Local(int tileX, double lon, double lat)
            {
                var n = 1 << zoom;
                var localX = ((lon + 180.0) / 360.0 * n - tileX) * extent;
                var mercator = Math.Asinh(Math.Tan(lat * Math.PI / 180.0));
                var localY = ((1.0 - mercator / Math.PI) / 2.0 * n - tileY) * extent;
                return new Coordinate2D(localX, localY);
            }
            List<Coordinate2D> Ring(int tileX, params (double, double)[] points) =>
                points.Select(point => Local(tileX, point.Item1, point.Item2)).ToList();
            MvtLayer WaterLayer(int tileX, ulong id, List<Coordinate2D> ring)
            {
                var layer = new MvtLayer { Name = "water", Extent = extent };
                var feature = new MvtFeature { Id = id, HasId = true, Type = MvtGeometryType.Polygon };
                feature.Tags["class"] = "ocean";
                feature.Polygons.Add(new MvtPolygon(ring, new List<List<Coordinate2D>>()));
                layer.Features.Add(feature);
                return layer;
            }
            const double boundary = 13.42529296875;
            var leftRing = Ring(leftX, (13.4245, 52.5395), (boundary, 52.5395),
                (boundary, 52.5405), (13.4245, 52.5405), (13.4245, 52.5395));
            var rightRing = Ring(rightX, (boundary, 52.5395), (13.4265, 52.5395),
                (13.4265, 52.5405), (boundary, 52.5405), (boundary, 52.5395));
            var outsideRing = Ring(leftX, (13.4230, 52.5395), (13.4235, 52.5395),
                (13.4235, 52.5405), (13.4230, 52.5405), (13.4230, 52.5395));
            var synthetic = new OsmTileLoadResult(new[]
            {
                new OsmTileData(zoom, leftX, tileY, new[] { WaterLayer(leftX, 101, leftRing), WaterLayer(leftX, 1, outsideRing) }),
                new OsmTileData(zoom, rightX, tileY, new[] { WaterLayer(rightX, 202, rightRing) })
            }, "test", zoom);
            var box = new BoundingBox2D(13.4247, 52.5397, 13.4262, 52.5403);
            var data = OsmTileMapping.Map(synthetic, new OsmTileMapOptions { BoundingBox4326 = box, IncludeWater = true });
            Need(data.WaterAreas.Count == 1, $"Expected one stitched ocean, got {data.WaterAreas.Count}.");
            Need(data.WaterAreas[0].Tags.TryGetValue("water", out var water) && water == "ocean",
                "The stitched feature lost its ocean tag.");
            Need(data.WaterAreas[0].Id == 0 && data.WaterAreas[0].SourceType == "tile-stitched",
                "A genuine merge retained an arbitrary provider identity or included a disjoint outside candidate.");
            Need(data.StatusNote.Contains("Stitched", StringComparison.Ordinal),
                $"The bounded ocean stitch was not reported: {data.StatusNote}");
            var oneOutput = OsmTileMapping.Map(synthetic, new OsmTileMapOptions
            {
                BoundingBox4326 = box, IncludeWater = true
            }, new ServiceRequestPolicy { MaximumOsmElements = 1 });
            Need(oneOutput.WaterAreas.Count == 1,
                "Two input fragments were rejected before they could stitch into one allowed output.");
            var equalIdSynthetic = new OsmTileLoadResult(new[]
            {
                new OsmTileData(zoom, leftX, tileY, new[] { WaterLayer(leftX, 101, leftRing) }),
                new OsmTileData(zoom, rightX, tileY, new[] { WaterLayer(rightX, 101, rightRing) })
            }, "test", zoom);
            var equalIdData = OsmTileMapping.Map(equalIdSynthetic, new OsmTileMapOptions
            {
                BoundingBox4326 = box, IncludeWater = true
            });
            Need(equalIdData.WaterAreas.Count == 1 && equalIdData.WaterAreas[0].Id == 0 &&
                 equalIdData.WaterAreas[0].SourceType == "tile-stitched",
                "Equal provider ids on different tiles were treated as one contributor identity.");
            foreach (var ring in data.WaterAreas[0].OuterRings.Concat(data.WaterAreas[0].InnerRings))
                Need(ring.Points.All(point => point.X >= box.MinX - 1e-9 && point.X <= box.MaxX + 1e-9 &&
                    point.Y >= box.MinY - 1e-9 && point.Y <= box.MaxY + 1e-9),
                    "An ocean fragment escaped the selection clip.");
        });

        Check("Ocean union preserves land holes and nested water islands", () =>
        {
            const int zoom = 14, extent = 4096, tileX = 8802, tileY = 5371;
            Coordinate2D Local(double lon, double lat)
            {
                var n = 1 << zoom;
                var localX = ((lon + 180.0) / 360.0 * n - tileX) * extent;
                var mercator = Math.Asinh(Math.Tan(lat * Math.PI / 180.0));
                var localY = ((1.0 - mercator / Math.PI) / 2.0 * n - tileY) * extent;
                return new Coordinate2D(localX, localY);
            }
            List<Coordinate2D> Ring(params (double, double)[] points) =>
                points.Select(point => Local(point.Item1, point.Item2)).ToList();
            var layer = new MvtLayer { Name = "water", Extent = extent };
            var ocean = new MvtFeature { Id = 301, HasId = true, Type = MvtGeometryType.Polygon };
            ocean.Tags["class"] = "ocean";
            ocean.Polygons.Add(new MvtPolygon(Ring((13.405, 52.541), (13.415, 52.541),
                (13.415, 52.547), (13.405, 52.547), (13.405, 52.541)),
                new List<List<Coordinate2D>>
                {
                    Ring((13.407, 52.543), (13.409, 52.543), (13.409, 52.545),
                        (13.407, 52.545), (13.407, 52.543))
                }));
            var lake = new MvtFeature { Id = 302, HasId = true, Type = MvtGeometryType.Polygon };
            lake.Tags["class"] = "ocean";
            lake.Polygons.Add(new MvtPolygon(Ring((13.4075, 52.5435), (13.4085, 52.5435),
                (13.4085, 52.5445), (13.4075, 52.5445), (13.4075, 52.5435)),
                new List<List<Coordinate2D>>
                {
                    Ring((13.4078, 52.5438), (13.4082, 52.5438), (13.4082, 52.5442),
                        (13.4078, 52.5442), (13.4078, 52.5438))
                }));
            layer.Features.Add(ocean);
            layer.Features.Add(lake);
            var synthetic = new OsmTileLoadResult(new[]
            {
                new OsmTileData(zoom, tileX, tileY, new[] { layer })
            }, "test", zoom);
            var data = OsmTileMapping.Map(synthetic, new OsmTileMapOptions
            {
                BoundingBox4326 = new BoundingBox2D(13.404, 52.540, 13.416, 52.548), IncludeWater = true
            });
            Need(data.WaterAreas.Count == 2, $"Expected ocean and nested lake as two water parts, got {data.WaterAreas.Count}.");
            Need(data.WaterAreas.Sum(area => area.InnerRings.Count) == 2,
                "A land hole or island hole was filled or promoted during ocean stitching.");
            Need(data.WaterAreas.All(area => area.Tags.TryGetValue("water", out var value) && value == "ocean"),
                "A nested water part lost its ocean attribution.");
            Need(data.WaterAreas.All(area => area.SourceType == "tile") &&
                 data.WaterAreas.Select(area => area.Id).OrderBy(id => id).SequenceEqual(new long[] { 301, 302 }),
                "Disjoint output parts did not retain their own single-contributor identities.");
            Need(!data.StatusNote.Contains("Stitched", StringComparison.Ordinal) &&
                 data.StatusNote.Contains("remained separate parts", StringComparison.Ordinal),
                $"A multipart ocean group was reported as a single-region stitch: {data.StatusNote}");
        });

        Check("Full-tile ocean is clipped locally and over-budget stitches fail closed", () =>
        {
            const int zoom = 14, extent = 4096, tileX = 8802, tileY = 5371;
            var layer = new MvtLayer { Name = "water", Extent = extent };
            var feature = new MvtFeature { Id = 350, HasId = true, Type = MvtGeometryType.Polygon };
            feature.Tags["class"] = "ocean";
            feature.Polygons.Add(new MvtPolygon(new List<Coordinate2D>
            {
                new(0, 0), new(extent, 0), new(extent, extent), new(0, extent), new(0, 0)
            }, new List<List<Coordinate2D>>()));
            layer.Features.Add(feature);
            var synthetic = new OsmTileLoadResult(new[]
            {
                new OsmTileData(zoom, tileX, tileY, new[] { layer })
            }, "test", zoom);
            var bounds = TileMath.TileBounds(tileX, tileY, zoom);
            var box = new BoundingBox2D(
                bounds.MinX + (bounds.MaxX - bounds.MinX) * 0.25,
                bounds.MinY + (bounds.MaxY - bounds.MinY) * 0.25,
                bounds.MinX + (bounds.MaxX - bounds.MinX) * 0.75,
                bounds.MinY + (bounds.MaxY - bounds.MinY) * 0.75);
            var data = OsmTileMapping.Map(synthetic, new OsmTileMapOptions { BoundingBox4326 = box, IncludeWater = true });
            Need(data.WaterAreas.Count == 1 && MappedArea(data.WaterAreas) > 0,
                "A full-tile ocean did not produce a clipped local water area.");
            Need(data.WaterAreas[0].SourceType == "tile" && data.WaterAreas[0].Id == 350,
                "A single-fragment ocean lost its contributor attribution.");
            foreach (var ring in data.WaterAreas[0].OuterRings.Concat(data.WaterAreas[0].InnerRings))
                Need(ring.Points.All(point => point.X >= box.MinX - 1e-9 && point.X <= box.MaxX + 1e-9 &&
                    point.Y >= box.MinY - 1e-9 && point.Y <= box.MaxY + 1e-9),
                    "The full-tile ocean was not clipped to the selection.");
            try
            {
                OsmTileMapping.Map(synthetic, new OsmTileMapOptions { BoundingBox4326 = box, IncludeWater = true },
                    new ServiceRequestPolicy { MaximumOsmCoordinates = 4 });
                throw new Exception("The ocean coordinate budget was bypassed.");
            }
            catch (ServiceLimitException) { }
        });

        Check("Ocean clipping budgets are independent of candidate order", () =>
        {
            const int zoom = 0, extent = 4096;
            Coordinate2D Local(double lon, double lat)
            {
                var mercator = Math.Asinh(Math.Tan(lat * Math.PI / 180.0));
                return new Coordinate2D((lon + 180.0) / 360.0 * extent,
                    (1.0 - mercator / Math.PI) / 2.0 * extent);
            }
            List<Coordinate2D> Ring(params (double Lon, double Lat)[] points) =>
                points.Select(point => Local(point.Lon, point.Lat)).ToList();
            MvtFeature Feature(ulong id, List<Coordinate2D> ring)
            {
                var feature = new MvtFeature { Id = id, HasId = true, Type = MvtGeometryType.Polygon };
                feature.Tags["class"] = "ocean";
                feature.Polygons.Add(new MvtPolygon(ring, new List<List<Coordinate2D>>()));
                return feature;
            }
            OsmTileLoadResult Load(bool insideFirst)
            {
                var inside = Feature(601, Ring((1, 1), (2, 1), (2, 2), (1, 2), (1, 1)));
                var clipped = Feature(602, Ring((8, 8), (12, 8), (12, 12), (8, 12), (8, 8)));
                var layer = new MvtLayer { Name = "water", Extent = extent };
                if (insideFirst)
                {
                    layer.Features.Add(inside);
                    layer.Features.Add(clipped);
                }
                else
                {
                    layer.Features.Add(clipped);
                    layer.Features.Add(inside);
                }
                return new OsmTileLoadResult(new[]
                {
                    new OsmTileData(zoom, 0, 0, new[] { layer })
                }, "test", zoom);
            }
            var box = new BoundingBox2D(0, 0, 10, 10);
            var policy = new ServiceRequestPolicy { MaximumOsmCoordinates = 10, MaximumOsmElements = 2 };
            var insideFirst = OsmTileMapping.Map(Load(true), new OsmTileMapOptions
            {
                BoundingBox4326 = box, IncludeWater = true
            }, policy);
            var clippedFirst = OsmTileMapping.Map(Load(false), new OsmTileMapOptions
            {
                BoundingBox4326 = box, IncludeWater = true
            }, policy);
            Need(insideFirst.WaterAreas.Count == 2 && clippedFirst.WaterAreas.Count == 2,
                "Candidate order changed whether the identical ocean outputs fit their budget.");
            Need(insideFirst.WaterAreas.Select(area => area.Id).OrderBy(id => id).SequenceEqual(new long[] { 601, 602 }) &&
                 clippedFirst.WaterAreas.Select(area => area.Id).OrderBy(id => id).SequenceEqual(new long[] { 601, 602 }),
                "Candidate order changed ocean contributor attribution.");
            Need(Math.Abs(MappedArea(insideFirst.WaterAreas) - MappedArea(clippedFirst.WaterAreas)) < 1e-8,
                "Candidate order changed the clipped ocean geometry.");
        });

        Check("Ocean stitching does not invent an antimeridian connection", () =>
        {
            const int zoom = 14, extent = 4096, tileY = 8192;
            Coordinate2D Local(int tileX, double lon, double lat)
            {
                var n = 1 << zoom;
                var localX = ((lon + 180.0) / 360.0 * n - tileX) * extent;
                var mercator = Math.Asinh(Math.Tan(lat * Math.PI / 180.0));
                var localY = ((1.0 - mercator / Math.PI) / 2.0 * n - tileY) * extent;
                return new Coordinate2D(localX, localY);
            }
            MvtLayer Layer(int tileX, ulong id, double west, double east)
            {
                var layer = new MvtLayer { Name = "water", Extent = extent };
                var feature = new MvtFeature { Id = id, HasId = true, Type = MvtGeometryType.Polygon };
                feature.Tags["class"] = "ocean";
                feature.Polygons.Add(new MvtPolygon(new List<Coordinate2D>
                {
                    Local(tileX, west, -0.001), Local(tileX, east, -0.001),
                    Local(tileX, east, 0.001), Local(tileX, west, 0.001), Local(tileX, west, -0.001)
                }, new List<List<Coordinate2D>>()));
                layer.Features.Add(feature);
                return layer;
            }
            var synthetic = new OsmTileLoadResult(new[]
            {
                new OsmTileData(zoom, 0, tileY, new[] { Layer(0, 501, -179.999, -179.998) }),
                new OsmTileData(zoom, (1 << zoom) - 1, tileY, new[] { Layer((1 << zoom) - 1, 502, 179.998, 179.999) })
            }, "test", zoom);
            var data = OsmTileMapping.Map(synthetic, new OsmTileMapOptions
            {
                BoundingBox4326 = new BoundingBox2D(-180, -1, 180, 1), IncludeWater = true
            });
            Need(data.WaterAreas.Count == 2, "Opposite antimeridian edges were stitched without wrapped tile support.");
            Need(!data.StatusNote.Contains("Stitched", StringComparison.Ordinal),
                "The antimeridian limitation was hidden by a stitch note.");
            try
            {
                OsmTileMapping.Map(synthetic, new OsmTileMapOptions
                {
                    BoundingBox4326 = new BoundingBox2D(179, -1, -179, 1), IncludeWater = true
                });
                throw new Exception("A wrapped antimeridian selection was accepted silently.");
            }
            catch (ServiceLimitException ex)
            {
                Need(ex.Message.Contains("antimeridian", StringComparison.Ordinal),
                    $"The wrapped-selection diagnostic was unclear: {ex.Message}");
            }
        });

        Check("Invalid ocean fragments are omitted with an honest diagnostic", () =>
        {
            const int zoom = 14, extent = 4096, tileX = 8802, tileY = 5371;
            Coordinate2D Local(double lon, double lat)
            {
                var n = 1 << zoom;
                var localX = ((lon + 180.0) / 360.0 * n - tileX) * extent;
                var mercator = Math.Asinh(Math.Tan(lat * Math.PI / 180.0));
                var localY = ((1.0 - mercator / Math.PI) / 2.0 * n - tileY) * extent;
                return new Coordinate2D(localX, localY);
            }
            var layer = new MvtLayer { Name = "water", Extent = extent };
            var invalid = new MvtFeature { Id = 401, HasId = true, Type = MvtGeometryType.Polygon };
            invalid.Tags["class"] = "ocean";
            invalid.Polygons.Add(new MvtPolygon(new List<Coordinate2D>
            {
                Local(13.405, 52.541), Local(13.415, 52.541)
            }, new List<List<Coordinate2D>>()));
            var valid = new MvtFeature { Id = 402, HasId = true, Type = MvtGeometryType.Polygon };
            valid.Tags["class"] = "ocean";
            valid.Polygons.Add(new MvtPolygon(new List<Coordinate2D>
            {
                Local(13.405, 52.541), Local(13.415, 52.541), Local(13.415, 52.547),
                Local(13.405, 52.547), Local(13.405, 52.541)
            }, new List<List<Coordinate2D>>()));
            layer.Features.Add(invalid);
            layer.Features.Add(valid);
            var synthetic = new OsmTileLoadResult(new[]
            {
                new OsmTileData(zoom, tileX, tileY, new[] { layer })
            }, "test", zoom);
            var data = OsmTileMapping.Map(synthetic, new OsmTileMapOptions
            {
                BoundingBox4326 = new BoundingBox2D(13.404, 52.540, 13.416, 52.548), IncludeWater = true
            });
            Need(data.WaterAreas.Count == 1, "An invalid ocean fragment produced replacement geometry.");
            Need(data.StatusNote.Contains("Skipped 1 invalid ocean fragment", StringComparison.Ordinal),
                $"The invalid ocean fragment was not reported: {data.StatusNote}");
        });

        Console.WriteLine($"OSM tile mapping checks passed ({checks} cases).");
    }
}
