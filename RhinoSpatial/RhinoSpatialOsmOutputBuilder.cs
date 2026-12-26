using System.Threading;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Buffer;
using NetTopologySuite.Index.Strtree;
using Rhino;
using Rhino.Geometry;
using RhinoSpatial.Core;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using NtsGeometryCollection = NetTopologySuite.Geometries.GeometryCollection;
using NtsLineString = NetTopologySuite.Geometries.LineString;
using NtsLinearRing = NetTopologySuite.Geometries.LinearRing;
using NtsMultiPolygon = NetTopologySuite.Geometries.MultiPolygon;
using NtsPolygon = NetTopologySuite.Geometries.Polygon;

namespace RhinoSpatial
{
    internal static class RhinoSpatialOsmOutputBuilder
    {
        private const double VertexTolerance = 0.001;
        private const double DefaultBuildingHeight = 4.0;
        private const double DefaultRoadLaneWidth = 3.25;

        public static GH_Structure<GH_Brep> BuildBuildingTree(IReadOnlyList<OsmAreaFeature> buildings, SpatialContext2D spatialContext, CancellationToken token = default, Action<string>? report = null, Action<string>? remark = null)
        {
            var tree = new GH_Structure<GH_Brep>();
            var tolerance = RhinoDoc.ActiveDoc?.ModelAbsoluteTolerance ?? 0.01;
            for (var index = 0; index < buildings.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var building = buildings[index];
                try
                {
                    var minimum = ResolveBuildingMinHeight(building.Tags);
                    var height = Math.Max(tolerance, ResolveBuildingHeight(building.Tags) - minimum);
                    var footprints = CreateAreaFootprints(building, spatialContext, minimum, tolerance, token,
                        remark is null ? null : message => remark($"building {building.SourceType}/{building.Id}: {message}"));
                    var output = new List<Brep>();
                    foreach (var footprint in footprints)
                    {
                        token.ThrowIfCancellationRequested();
                        var start = footprint.GetBoundingBox(true).Center;
                        using var path = new LineCurve(start, start + new Vector3d(0, 0, height));
                        var solid = footprint.Faces[0].CreateExtrusion(path, true);
                        if (solid is null || !solid.IsValid || !solid.IsSolid)
                            throw new InvalidDataException("The footprint could not form a closed building volume.");
                        if (solid.SolidOrientation == BrepSolidOrientation.Inward) solid.Flip();
                        output.Add(solid);
                    }
                    var branch = new GH_Path(index);
                    foreach (var solid in output) tree.Append(new GH_Brep(solid), branch);
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException)
                {
                    // Provider ids are batch labels shared by many footprints, so the
                    // location identifies the actual footprint behind a skip message.
                    // Degenerate rings can have no points; the report must never throw.
                    var location = "unknown location";
                    if (building.OuterRings.Count > 0 && building.OuterRings[0].Points.Count > 0)
                    {
                        var point = building.OuterRings[0].Points[0];
                        location = string.Create(CultureInfo.InvariantCulture, $"{point.X:0.#####},{point.Y:0.#####}");
                    }
                    report?.Invoke($"building {building.SourceType}/{building.Id} at {location}: {ex.Message}");
                }
            }
            return tree;
        }

        // Record the ordered boundaries and effective widths, including all ring
        // breaks. Source lists and tags can change in place between solutions.
        private static IEnumerable<double> RoadShape(IReadOnlyList<OsmLinearFeature> roads)
        {
            foreach (var road in roads)
            {
                yield return ResolveRoadWidth(road.Tags);
                yield return road.CenterLine.Points.Count;
                foreach (var point in road.CenterLine.Points)
                {
                    yield return point.X;
                    yield return point.Y;
                }
            }
        }

        private static IEnumerable<double> WaterShape(IReadOnlyList<OsmAreaFeature> areas)
        {
            foreach (var area in areas)
            {
                yield return area.OuterRings.Count;
                yield return area.InnerRings.Count;
                foreach (var ring in area.OuterRings.Concat(area.InnerRings))
                {
                    yield return ring.Points.Count;
                    foreach (var point in ring.Points)
                    {
                        yield return point.X;
                        yield return point.Y;
                    }
                }
            }
        }

        public static GH_Structure<IGH_GeometricGoo> BuildRoadTree(IReadOnlyList<OsmLinearFeature> roads, SpatialContext2D spatialContext, CancellationToken token = default)
            => BuildRoadTreePrepared(roads, spatialContext, token, null, new OsmGeometryProcessor());

        public static GH_Structure<IGH_GeometricGoo> BuildRoadTreePrepared(IReadOnlyList<OsmLinearFeature> roads, SpatialContext2D spatialContext,
            CancellationToken token, Action<string>? report, OsmGeometryProcessor processor, OsmPlanCache? cache = null)
        {
            var tree = new GH_Structure<IGH_GeometricGoo>();
            var tolerance = RhinoDoc.ActiveDoc?.ModelAbsoluteTolerance ?? 0.01;
            var planZ = ResolveSharedLinearPlanElevation(roads, spatialContext);
            var roadRegions = new List<NtsGeometry>();
            var collectedWidths = new List<double>();
            long coordinates = 0;
            if (roads.Count > processor.Policy.MaximumGeometries)
                throw new ServiceLimitException("OSM roads exceed the shape budget. Select a smaller area.");

            var key = cache is null ? null : OsmPlanCache.Describe(spatialContext, tolerance, processor.Policy, RoadShape(roads), token);
            if (key != null && cache!.TryCopy(key, planZ, processor, tree, token)) return tree;
            var initialCount = processor.Statistics.InputCoordinates;
            var initialRoadBlocks = processor.Statistics.RoadBlocks;
            var initialRoadTiledGroups = processor.Statistics.RoadTiledGroups;
            var initialUnionRetries = processor.Statistics.UnionRetries;
            void Failure(string message)
            {
                key = null;
                report?.Invoke(message);
            }

            if (roads.Count == 0) return tree;
            if (!SpatialReferenceTransform.TryCreateXYTransform("EPSG:4326", spatialContext.ResolvedSrs, out var transform))
                throw new InvalidOperationException("OSM roads require a supported project coordinate system.");

            for (var featureIndex = 0; featureIndex < roads.Count; featureIndex++)
            {
                token.ThrowIfCancellationRequested();
                var road = roads[featureIndex];
                if (road.CenterLine.Points.Count > processor.Policy.MaximumOperationCoordinates)
                    throw new ServiceLimitException($"An OSM road centerline exceeds the coordinate budget ({road.CenterLine.Points.Count} > {processor.Policy.MaximumOperationCoordinates} points). Reduce the connected road group or select a smaller area.");
                if (!RhinoSpatialContextTools.TryTransformPolyline(road.CenterLine.Points, spatialContext, "EPSG:4326", planZ, false, out var centerLine, transform))
                {
                    Failure($"road {road.SourceType}/{road.Id}: the centerline could not be placed.");
                    continue;
                }

                var width = ResolveRoadWidth(road.Tags);
                try
                {
                    if (!TryCreateBufferedLineRegion(centerLine, width, processor, token, out var roadRegion))
                        throw new InvalidDataException("The centerline could not form a road region.");
                    foreach (var polygon in Polygons(roadRegion))
                    {
                        coordinates += polygon.NumPoints;
                        processor.CheckTotalCoordinates(processor.Statistics.InputCoordinates + coordinates);
                        if (roadRegions.Count >= processor.Policy.MaximumGeometries)
                            throw new ServiceLimitException("OSM roads exceed the shape budget. Select a smaller area.");
                        roadRegions.Add(polygon);
                    }
                    collectedWidths.Add(width);
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
                { Failure($"road {road.SourceType}/{road.Id}: {ex.Message}"); }
            }

            if (roadRegions.Count == 0)
            {
                return tree;
            }

            var representativeWidth = ResolveRepresentativeRoadWidth(collectedWidths, tolerance);
            var holeAreaThreshold = ResolveRoadHoleAreaThreshold(representativeWidth, tolerance);
            var cleanup = ResolveRoadCleanupDistance(representativeWidth, tolerance);
            var smoothing = ResolveRoadSmoothingDistance(representativeWidth, tolerance);
            var groups = processor.Partition(roadRegions, cleanup + smoothing, token);
            var pathIndex = 0;
            foreach (var group in groups)
            {
                token.ThrowIfCancellationRequested();
                var merged = processor.BuildRoadPlan(group, cleanup, smoothing, token);
                AppendPlanGeometry(tree, merged, processor.Policy, planZ, tolerance, holeAreaThreshold, ref pathIndex, "road", Failure, token);
            }

            if (key != null) cache!.Store(key, planZ, processor.Statistics.InputCoordinates - initialCount, tree,
                processor.Statistics.RoadBlocks - initialRoadBlocks,
                processor.Statistics.RoadTiledGroups - initialRoadTiledGroups,
                processor.Statistics.UnionRetries - initialUnionRetries, token);
            return tree;
        }

        public static GH_Structure<IGH_GeometricGoo> BuildWaterTree(
            IReadOnlyList<OsmAreaFeature> waterAreas,
            SpatialContext2D spatialContext, CancellationToken token = default)
            => BuildWaterTreePrepared(waterAreas, spatialContext, token, null, new OsmGeometryProcessor());

        public static GH_Structure<IGH_GeometricGoo> BuildWaterTreePrepared(IReadOnlyList<OsmAreaFeature> waterAreas,
            SpatialContext2D spatialContext, CancellationToken token, Action<string>? report, OsmGeometryProcessor processor, OsmPlanCache? cache = null,
            Action<string>? remark = null)
        {
            var tree = new GH_Structure<IGH_GeometricGoo>();
            var tolerance = RhinoDoc.ActiveDoc?.ModelAbsoluteTolerance ?? 0.01;
            var planZ = ResolveSharedWaterPlanElevation(waterAreas, spatialContext);
            var waterRegions = new List<NtsGeometry>();
            long coordinates = 0;
            var comparisons = 0;
            if (waterAreas.Count > processor.Policy.MaximumGeometries)
                throw new ServiceLimitException("OSM water exceeds the shape budget. Select a smaller area.");

            var key = cache is null ? null : OsmPlanCache.Describe(spatialContext, tolerance, processor.Policy, WaterShape(waterAreas), token);
            if (key != null && cache!.TryCopy(key, planZ, processor, tree, token)) return tree;
            var initialCount = processor.Statistics.InputCoordinates;
            var initialRoadBlocks = processor.Statistics.RoadBlocks;
            var initialRoadTiledGroups = processor.Statistics.RoadTiledGroups;
            var initialUnionRetries = processor.Statistics.UnionRetries;
            void Failure(string message)
            {
                key = null;
                report?.Invoke(message);
            }

            for (var areaIndex = 0; areaIndex < waterAreas.Count; areaIndex++)
            {
                token.ThrowIfCancellationRequested();
                var area = waterAreas[areaIndex];
                try
                {
                    var shells = new List<(NtsPolygon Region, List<NtsLinearRing> Holes)>();
                    var index = new STRtree<int>();
                    NtsPolygon Region(RhinoSpatial.Core.LinearRing ring)
                    {
                        token.ThrowIfCancellationRequested();
                        if (ring.Points.Count > processor.Policy.MaximumComponentCoordinates)
                            throw new ServiceLimitException("An OSM water boundary exceeds the coordinate budget. Select a smaller area.");
                        coordinates += ring.Points.Count;
                        processor.CheckTotalCoordinates(processor.Statistics.InputCoordinates + coordinates);
                        if (!RhinoSpatialContextTools.TryTransformPolyline(ring.Points, spatialContext, "EPSG:4326", planZ, true, out var polyline) ||
                            !TryCreatePolygonRegion(polyline, out var region))
                            throw new InvalidDataException("A water boundary is invalid or cannot be placed.");
                        return (NtsPolygon)region;
                    }
                    foreach (var ring in area.OuterRings)
                    {
                        var shell = Region(ring);
                        index.Insert(shell.EnvelopeInternal, shells.Count);
                        shells.Add((shell, new List<NtsLinearRing>()));
                    }
                    index.Build();
                    foreach (var ring in area.InnerRings)
                    {
                        var hole = Region(ring);
                        var owner = -1;
                        foreach (var candidate in index.Query(hole.EnvelopeInternal))
                        {
                            token.ThrowIfCancellationRequested();
                            if (++comparisons > processor.Policy.MaximumEnvelopeComparisons)
                                throw new ServiceLimitException("OSM water hole assignment exceeds its intersection budget. Select a smaller area.");
                            var shell = shells[candidate].Region;
                            if (shell.EnvelopeInternal.Covers(hole.EnvelopeInternal) && shell.Covers(hole) &&
                                (owner < 0 || shell.Area < shells[owner].Region.Area || shell.Area == shells[owner].Region.Area && candidate < owner))
                                owner = candidate;
                            token.ThrowIfCancellationRequested();
                        }
                        if (owner < 0) throw new InvalidDataException("An inner water boundary lies outside every outer boundary.");
                        shells[owner].Holes.Add((NtsLinearRing)hole.ExteriorRing);
                    }
                    if (shells.Count == 0) throw new InvalidDataException("No usable outer water boundary was provided.");
                    // Finish each feature before adding any of it to the study. A hole
                    // belongs to this feature, never to a separate pond inside it.
                    var completed = new List<NtsGeometry>();
                    foreach (var shell in shells)
                    {
                        token.ThrowIfCancellationRequested();
                        var polygon = new NtsPolygon((NtsLinearRing)shell.Region.ExteriorRing, shell.Holes.ToArray());
                        if (polygon.NumPoints > processor.Policy.MaximumComponentCoordinates)
                            throw new ServiceLimitException("An OSM water polygon exceeds the coordinate budget. Select a smaller area.");
                        if (!polygon.IsValid) throw new InvalidDataException("Water boundaries do not form a valid area with its holes.");
                        token.ThrowIfCancellationRequested();
                        completed.Add(polygon);
                    }
                    if (waterRegions.Count + completed.Count > processor.Policy.MaximumGeometries)
                        throw new ServiceLimitException("OSM water exceeds the shape budget. Select a smaller area.");
                    waterRegions.AddRange(completed);
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
                { Failure($"water area {area.SourceType}/{area.Id}: {ex.Message}"); }
            }

            if (waterRegions.Count == 0)
            {
                return tree;
            }

            var pathIndex = 0;
            foreach (var group in processor.Partition(waterRegions, token: token))
            {
                token.ThrowIfCancellationRequested();
                var merged = processor.Union(group, token);
                AppendPlanGeometry(tree, merged, processor.Policy, planZ, tolerance, 0, ref pathIndex, "water", Failure, token, remark);
            }

            if (key != null) cache!.Store(key, planZ, processor.Statistics.InputCoordinates - initialCount, tree,
                processor.Statistics.RoadBlocks - initialRoadBlocks,
                processor.Statistics.RoadTiledGroups - initialRoadTiledGroups,
                processor.Statistics.UnionRetries - initialUnionRetries, token);
            return tree;
        }

        public static GH_Structure<IGH_GeometricGoo> BuildGreenTree(IReadOnlyList<OsmAreaFeature> greenAreas, SpatialContext2D spatialContext, CancellationToken token = default, Action<string>? report = null, Action<string>? remark = null)
        {
            return BuildAreaTree(greenAreas, spatialContext, token, report, remark);
        }

        public static GH_Structure<IGH_GeometricGoo> BuildRailTree(IReadOnlyList<OsmLinearFeature> rails, SpatialContext2D spatialContext, CancellationToken token = default)
        {
            var tree = new GH_Structure<IGH_GeometricGoo>();

            for (var featureIndex = 0; featureIndex < rails.Count; featureIndex++)
            {
                token.ThrowIfCancellationRequested();
                var rail = rails[featureIndex];
                var path = new GH_Path(featureIndex);
                tree.EnsurePath(path);

                if (!TryTransformLine(rail.CenterLine.Points, spatialContext, useTerrainAverage: false, out var centerLine))
                {
                    continue;
                }

                tree.Append(new GH_Curve(new PolylineCurve(centerLine)), path);
            }

            return tree;
        }

        /// <summary>
        /// Builds a true flat 2D view from the mapped source features. Area
        /// boundaries and line centerlines share one plan elevation; this is
        /// intentionally not a terrain-following or plan-surface output.
        /// </summary>
        public static GH_Structure<GH_Curve> BuildPlanCurveTree(OsmDataSet dataSet,
            SpatialContext2D spatialContext, CancellationToken token = default, Action<string>? report = null)
        {
            var tree = new GH_Structure<GH_Curve>();
            if (!SpatialReferenceTransform.TryCreateXYTransform("EPSG:4326", spatialContext.ResolvedSrs, out var transform))
                throw new InvalidOperationException("OSM plan curves require a supported project coordinate system.");
            var planZ = ResolveSharedPlanElevation(dataSet, spatialContext);

            void AddCurve(IReadOnlyList<Coordinate2D> points, GH_Path path, bool closed, string category, long id)
            {
                token.ThrowIfCancellationRequested();
                if (!RhinoSpatialContextTools.TryTransformPolyline(points, spatialContext, "EPSG:4326", planZ,
                    closed, out var polyline, transform) || polyline.Count < (closed ? 4 : 2))
                {
                    report?.Invoke($"{category} {id}: the plan curve could not be placed.");
                    return;
                }
                var curve = new PolylineCurve(polyline);
                if (!curve.IsValid || closed && !curve.IsClosed)
                {
                    curve.Dispose();
                    report?.Invoke($"{category} {id}: the plan curve is not valid.");
                    return;
                }
                tree.Append(new GH_Curve(curve), path);
            }

            void AddAreas(IReadOnlyList<OsmAreaFeature> areas, int outputIndex, string category)
            {
                for (var featureIndex = 0; featureIndex < areas.Count; featureIndex++)
                {
                    var area = areas[featureIndex];
                    for (var ringIndex = 0; ringIndex < area.OuterRings.Count; ringIndex++)
                        AddCurve(area.OuterRings[ringIndex].Points,
                            new GH_Path(new[] { outputIndex, featureIndex, 0, ringIndex }), true, category, area.Id);
                    for (var ringIndex = 0; ringIndex < area.InnerRings.Count; ringIndex++)
                        AddCurve(area.InnerRings[ringIndex].Points,
                            new GH_Path(new[] { outputIndex, featureIndex, 1, ringIndex }), true, category, area.Id);
                }
            }

            void AddLines(IReadOnlyList<OsmLinearFeature> lines, int outputIndex, string category)
            {
                for (var featureIndex = 0; featureIndex < lines.Count; featureIndex++)
                    AddCurve(lines[featureIndex].CenterLine.Points,
                        new GH_Path(new[] { outputIndex, featureIndex, 0 }), false, category, lines[featureIndex].Id);
            }

            AddAreas(dataSet.Buildings, 0, "building");
            AddLines(dataSet.Roads, 1, "road");
            AddAreas(dataSet.WaterAreas, 2, "water");
            AddAreas(dataSet.GreenAreas, 3, "green area");
            AddLines(dataSet.Rails, 4, "rail");
            return tree;
        }

        private static double ResolveSharedPlanElevation(OsmDataSet dataSet, SpatialContext2D spatialContext)
        {
            if (!spatialContext.UseAbsoluteCoordinates) return 0.0;
            IEnumerable<Coordinate2D> Points()
            {
                foreach (var area in dataSet.Buildings.Concat(dataSet.WaterAreas).Concat(dataSet.GreenAreas))
                foreach (var ring in area.OuterRings.Concat(area.InnerRings))
                foreach (var point in ring.Points) yield return point;
                foreach (var line in dataSet.Roads.Concat(dataSet.Rails))
                foreach (var point in line.CenterLine.Points) yield return point;
            }
            return RhinoSpatialContextTools.ResolveAveragePlacedElevation(spatialContext, Points());
        }

        private static GH_Structure<IGH_GeometricGoo> BuildAreaTree(IReadOnlyList<OsmAreaFeature> areas, SpatialContext2D context, CancellationToken token, Action<string>? report, Action<string>? remark)
        {
            var tree = new GH_Structure<IGH_GeometricGoo>();
            var tolerance = RhinoDoc.ActiveDoc?.ModelAbsoluteTolerance ?? 0.01;
            for (var index = 0; index < areas.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var area = areas[index];
                try
                {
                    var footprints = CreateAreaFootprints(area, context, 0, tolerance, token,
                        remark is null ? null : message => remark($"green area {area.SourceType}/{area.Id}: {message}"));
                    foreach (var footprint in footprints) tree.Append(new GH_Brep(footprint), new GH_Path(index));
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException)
                { report?.Invoke($"green area {area.SourceType}/{area.Id}: {ex.Message}"); }
            }
            return tree;
        }

        private static List<Brep> CreateAreaFootprints(OsmAreaFeature area, SpatialContext2D context, double heightOffset, double tolerance, CancellationToken token, Action<string>? remark = null)
        {
            var repairedBoundaries = 0;
            var shells = new List<(Polyline Outer, double Z, NtsGeometry Region, List<Polyline> Holes)>();
            foreach (var ring in area.OuterRings)
            {
                token.ThrowIfCancellationRequested();
                var transformedOuter = TryTransformRing(ring.Points, context, out var outer, out var z, out var projectedOuter);
                if (!transformedOuter || !TryCreatePolygonRegion(outer, out var region))
                {
                    var repairRing = projectedOuter.Count > 0 ? projectedOuter : outer;
                    if (!IsValidSourceRing(ring.Points) || !TryRepairPolygonRegion(repairRing, out region, out var repairedOuter))
                        throw new InvalidDataException("An outer boundary is invalid or cannot be placed.");
                    outer = repairedOuter;
                    repairedBoundaries++;
                }
                shells.Add((outer, z + heightOffset, region, new List<Polyline>()));
            }
            foreach (var ring in area.InnerRings)
            {
                token.ThrowIfCancellationRequested();
                var transformedHole = RhinoSpatialContextTools.TryTransformPolylineWithProjectedPoints(
                    ring.Points, context, "EPSG:4326", 0, true, out var hole, out var projectedHole);
                if (!transformedHole || !TryCreatePolygonRegion(hole, out var region))
                {
                    var repairRing = projectedHole.Count > 0 ? projectedHole : hole;
                    if (!IsValidSourceRing(ring.Points) || !TryRepairPolygonRegion(repairRing, out region, out var repairedHole))
                        throw new InvalidDataException("An inner boundary is invalid or cannot be placed.");
                    hole = repairedHole;
                    repairedBoundaries++;
                }
                // Attach a hole to its smallest containing shell. Disjoint footprints
                // keep their own terrain elevation; nested islands keep their shell.
                var owner = -1;
                for (var index = 0; index < shells.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    if (shells[index].Region.Covers(region) && (owner < 0 || shells[index].Region.Area < shells[owner].Region.Area)) owner = index;
                }
                if (owner < 0) throw new InvalidDataException("An inner boundary lies outside every outer boundary.");
                shells[owner].Holes.Add(hole);
            }
            var result = new List<Brep>();
            foreach (var shell in shells)
            {
                token.ThrowIfCancellationRequested();
                var complete = CreateCompletePolygon(shell.Outer, shell.Holes);
                if (complete is null)
                    throw new InvalidDataException("The boundaries could not form a valid footprint with its holes.");
                var candidate = OsmPolygonRepair.RepairComplete(complete, tolerance, token: token);
                if (candidate is null)
                    throw new InvalidDataException("The boundaries could not form a valid footprint with its holes.");
                var useOriginal = ReferenceEquals(candidate, complete);
                var brep = CreateFootprintBrep(candidate, shell.Z, tolerance,
                    useOriginal ? shell.Outer : null, useOriginal ? shell.Holes : null);
                if (brep is null && ReferenceEquals(candidate, complete))
                {
                    // NTS can accept a ring arrangement that Rhino's planar
                    // solver rejects. Retry once with the same guarded repair,
                    // but never replace a valid footprint with an equal one.
                    var forced = OsmPolygonRepair.RepairComplete(complete, tolerance, force: true, token: token);
                    if (forced is not null && !forced.EqualsExact(complete))
                    {
                        candidate = forced;
                        brep = CreateFootprintBrep(candidate, shell.Z, tolerance);
                    }
                }
                if (brep is null)
                    throw new InvalidDataException("The boundaries could not form a valid footprint with its holes.");
                if (!ReferenceEquals(candidate, complete)) repairedBoundaries++;
                result.Add(brep);
            }
            if (result.Count == 0) throw new InvalidDataException("No usable outer boundary was provided.");
            if (repairedBoundaries > 0)
                remark?.Invoke($"repaired {repairedBoundaries} complete projected {(repairedBoundaries == 1 ? "footprint" : "footprints")} with bounded boundary repair");
            return result;
        }

        private static NtsPolygon? CreateCompletePolygon(Polyline outer, IReadOnlyList<Polyline> holes)
        {
            try
            {
                if (!TryCreatePolygonRegion(outer, out var outerRegion) || outerRegion is not NtsPolygon outerPolygon)
                    return null;
                var holeRings = new List<NtsLinearRing>();
                foreach (var hole in holes)
                {
                    if (!TryCreatePolygonRegion(hole, out var holeRegion) || holeRegion is not NtsPolygon holePolygon)
                        return null;
                    holeRings.Add((NtsLinearRing)holePolygon.ExteriorRing);
                }
                return new NtsPolygon((NtsLinearRing)outerPolygon.ExteriorRing, holeRings.ToArray());
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or TopologyException)
            {
                return null;
            }
        }

        private static Brep? CreateFootprintBrep(NtsPolygon polygon, double z, double tolerance,
            Polyline? originalOuter = null, IReadOnlyList<Polyline>? originalHoles = null)
        {
            var curves = new List<Curve>();
            try
            {
                var exterior = originalOuter is null
                    ? CreatePolylineCurveAtZ(ToXyPolyline(polygon.ExteriorRing), z)
                    : CreatePolylineCurveAtZ(originalOuter, z);
                if (exterior is null) return null;
                curves.Add(exterior);
                for (var i = 0; i < polygon.NumInteriorRings; i++)
                {
                    var hole = originalHoles is null
                        ? CreatePolylineCurveAtZ(ToXyPolyline(polygon.GetInteriorRingN(i)), z)
                        : CreatePolylineCurveAtZ(originalHoles[i], z);
                    if (hole is null) return null;
                    curves.Add(hole);
                }
                var breps = Brep.CreatePlanarBreps(curves, tolerance);
                if (breps is { Length: 1 } && breps[0].IsValid) return breps[0];
                if (breps is not null) foreach (var brep in breps) brep.Dispose();
                return null;
            }
            finally
            {
                foreach (var curve in curves) curve.Dispose();
            }
        }

        private static Polyline ToXyPolyline(NtsLineString ring) =>
            new(ring.Coordinates.Select(point => new Point3d(point.X, point.Y, 0)));

        private static bool TryTransformRing(
            IReadOnlyList<Coordinate2D> sourcePoints,
            SpatialContext2D spatialContext,
            out Polyline polyline,
            out double baseZ)
        {
            return TryTransformRing(sourcePoints, spatialContext, out polyline, out baseZ, out _);
        }

        private static bool TryTransformRing(
            IReadOnlyList<Coordinate2D> sourcePoints,
            SpatialContext2D spatialContext,
            out Polyline polyline,
            out double baseZ,
            out Polyline projectedPolyline)
        {
            baseZ = RhinoSpatialContextTools.ResolveAveragePlacedElevation(spatialContext, sourcePoints);
            return RhinoSpatialContextTools.TryTransformPolylineWithProjectedPoints(
                sourcePoints,
                spatialContext,
                "EPSG:4326",
                baseZ,
                closePolyline: true,
                out polyline,
                out projectedPolyline);
        }

        private static bool TryTransformLine(
            IReadOnlyList<Coordinate2D> sourcePoints,
            SpatialContext2D spatialContext,
            bool useTerrainAverage,
            out Polyline polyline)
        {
            var baseZ = useTerrainAverage
                ? RhinoSpatialContextTools.ResolveAveragePlacedElevation(spatialContext, sourcePoints)
                : 0.0;

            return RhinoSpatialContextTools.TryTransformPolyline(
                sourcePoints,
                spatialContext,
                "EPSG:4326",
                baseZ,
                closePolyline: false,
                out polyline);
        }

        private static double ResolveSharedLinearPlanElevation(IReadOnlyList<OsmLinearFeature> features, SpatialContext2D spatialContext)
        {
            if (!spatialContext.UseAbsoluteCoordinates)
            {
                return 0.0;
            }

            var sourcePoints = features
                .SelectMany(feature => feature.CenterLine.Points);

            return RhinoSpatialContextTools.ResolveAveragePlacedElevation(spatialContext, sourcePoints);
        }

        private static double ResolveSharedWaterPlanElevation(
            IReadOnlyList<OsmAreaFeature> waterAreas,
            SpatialContext2D spatialContext)
        {
            if (!spatialContext.UseAbsoluteCoordinates)
            {
                return 0.0;
            }

            var sourcePoints = waterAreas
                .SelectMany(area => area.OuterRings)
                .SelectMany(ring => ring.Points);

            return RhinoSpatialContextTools.ResolveAveragePlacedElevation(spatialContext, sourcePoints);
        }

        private static List<Brep> CreatePlanarBreps(Polyline polyline, double z, double tolerance)
        {
            var curve = CreatePolylineCurveAtZ(polyline, z);
            if (curve is null)
            {
                return new List<Brep>();
            }

            var planarBreps = Brep.CreatePlanarBreps(curve, tolerance);
            return planarBreps?.Where(brep => brep is not null && brep.IsValid).ToList() ?? new List<Brep>();
        }

        private static List<Brep> CreatePlanarBreps(Curve curve, double tolerance)
        {
            var planarBreps = Brep.CreatePlanarBreps(curve, tolerance);
            return planarBreps?.Where(brep => brep is not null && brep.IsValid).ToList() ?? new List<Brep>();
        }

        private static PolylineCurve? CreatePolylineCurveAtZ(Polyline polyline, double z)
        {
            var translatedPolyline = new Polyline(polyline.Select(point => new Point3d(point.X, point.Y, z)));
            return translatedPolyline.ToPolylineCurve();
        }

        private static bool TryCreateBufferedLineRegion(Polyline centerLine, double width, OsmGeometryProcessor processor, CancellationToken token, out NtsGeometry roadRegion)
        {
            roadRegion = null!;

            if (centerLine.Count > processor.Policy.MaximumOperationCoordinates)
                throw new ServiceLimitException($"An OSM road centerline exceeds the coordinate budget ({centerLine.Count} > {processor.Policy.MaximumOperationCoordinates} points). Reduce the connected road group or select a smaller area.");
            if (!TryCreateLineString(centerLine, out var lineString))
            {
                return false;
            }

            var bufferParameters = new BufferParameters
            {
                EndCapStyle = EndCapStyle.Flat,
                JoinStyle = JoinStyle.Round,
                QuadrantSegments = 18,
                MitreLimit = 2.0
            };

            var candidate = processor.Buffer(lineString, width * 0.5, bufferParameters, token, category: "road");
            if (candidate is null || candidate.IsEmpty)
            {
                return false;
            }

            roadRegion = candidate;
            return true;
        }

        private static bool TryCreatePolygonRegion(Polyline polyline, out NtsGeometry polygonRegion)
        {
            polygonRegion = null!;

            if (polyline.Count < 3)
            {
                return false;
            }

            var coordinates = polyline
                .Select(point => new Coordinate(point.X, point.Y))
                .ToArray();

            if (!coordinates[0].Equals2D(coordinates[^1]))
            {
                Array.Resize(ref coordinates, coordinates.Length + 1);
                coordinates[^1] = new Coordinate(coordinates[0]);
            }

            if (coordinates.Length < 4)
            {
                return false;
            }

            var shell = new NtsLinearRing(coordinates);
            if (!shell.IsValid || shell.IsEmpty)
            {
                return false;
            }

            var polygon = new NtsPolygon(shell);
            if (!polygon.IsValid || polygon.IsEmpty)
            {
                return false;
            }

            polygonRegion = polygon;
            return true;
        }

        private static bool IsValidSourceRing(IReadOnlyList<Coordinate2D> points)
        {
            try
            {
                var polyline = new Polyline(points.Select(point => new Point3d(point.X, point.Y, 0)));
                return TryCreatePolygonRegion(polyline, out _);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or TopologyException)
            {
                return false;
            }
        }

        private static bool TryRepairPolygonRegion(Polyline polyline, out NtsGeometry polygonRegion, out Polyline repairedPolyline)
        {
            polygonRegion = null!;
            repairedPolyline = null!;
            if (polyline.Count < 3) return false;
            var coordinates = polyline.Select(point => new Coordinate(point.X, point.Y)).ToArray();
            if (!coordinates[0].Equals2D(coordinates[^1]))
            {
                Array.Resize(ref coordinates, coordinates.Length + 1);
                coordinates[^1] = new Coordinate(coordinates[0]);
            }
            if (coordinates.Length < 4) return false;
            try
            {
                var polygon = new NtsPolygon(new NtsLinearRing(coordinates));
                if (polygon.IsEmpty) return false;
                // Using one piece of a multi-part repair or flattening new
                // holes could discard area. Leave those cases to the diagnostic.
                if (polygon.Buffer(0) is not NtsPolygon repaired || !repaired.IsValid || repaired.IsEmpty ||
                    !double.IsFinite(repaired.Area) || repaired.Area <= 0 || repaired.NumInteriorRings != 0)
                    return false;
                // Do not exchange a self-intersection for a substantially
                // different footprint; only numerical area drift is accepted.
                var sourceArea = Math.Abs(polygon.Area);
                if (!double.IsFinite(sourceArea) || sourceArea == 0 ||
                    Math.Abs(repaired.Area - sourceArea) > Math.Max(1e-12, sourceArea * 1e-6))
                    return false;
                var repairedCoordinates = repaired.ExteriorRing.Coordinates;
                if (repairedCoordinates.Length < 4) return false;
                repairedPolyline = new Polyline(repairedCoordinates.Select(point => new Point3d(point.X, point.Y, 0)));
                if (!repairedPolyline.IsClosed) return false;
                polygonRegion = repaired;
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or TopologyException)
            {
                return false;
            }
        }

        private static bool TryCreateLineString(Polyline polyline, out NtsLineString lineString)
        {
            lineString = null!;

            if (polyline.Count < 2)
            {
                return false;
            }

            var coordinates = polyline
                .Select(point => new Coordinate(point.X, point.Y))
                .ToArray();

            if (coordinates.Length < 2)
            {
                return false;
            }

            lineString = new NtsLineString(coordinates);
            return lineString.IsValid && !lineString.IsEmpty;
        }

        private static IEnumerable<NtsPolygon> Polygons(NtsGeometry geometry)
        {
            if (geometry is NtsPolygon polygon && !polygon.IsEmpty) yield return polygon;
            else if (geometry is NtsGeometryCollection collection)
                for (var index = 0; index < collection.NumGeometries; index++)
                    foreach (var child in Polygons(collection.GetGeometryN(index))) yield return child;
        }

        private static void AppendPlanGeometry(GH_Structure<IGH_GeometricGoo> tree, NtsGeometry geometry,
            OsmGeometryPolicy policy, double z, double tolerance, double holeAreaThreshold, ref int pathIndex, string category,
            Action<string>? report, CancellationToken token, Action<string>? remark = null)
        {
            foreach (var polygon in Polygons(geometry))
            {
                token.ThrowIfCancellationRequested();
                var index = pathIndex++;
                var appended = TryAppendPlanPolygon(tree, polygon, policy, z, tolerance, holeAreaThreshold, index, token);
                if (!appended && category == "water")
                {
                    var repaired = OsmPolygonRepair.RepairComplete(polygon, tolerance, force: true, policy: policy, token: token);
                    if (repaired is not null && !repaired.EqualsExact(polygon))
                    {
                        appended = TryAppendPlanPolygon(tree, repaired, policy, z, tolerance, holeAreaThreshold, index, token);
                        if (appended)
                            remark?.Invoke($"{category} region {index + 1}: repaired complete planar boundaries with bounded boundary repair");
                    }
                }
                if (!appended)
                    report?.Invoke($"{category} region {index + 1}: the boundaries could not form a valid planar surface.");
                token.ThrowIfCancellationRequested();
            }
        }

        private static bool TryAppendPlanPolygon(GH_Structure<IGH_GeometricGoo> tree,
            NtsPolygon polygon, OsmGeometryPolicy policy, double z, double tolerance, double holeAreaThreshold, int pathIndex, CancellationToken token)
        {
            var curves = new List<Curve>(polygon.NumInteriorRings + 1);
            try
            {
                if (!TryCreateCurveFromLineString(polygon.ExteriorRing, z, out var exterior)) return false;
                curves.Add(exterior);
                for (int i = 0; i < polygon.NumInteriorRings; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var ring = polygon.GetInteriorRingN(i);
                    if (!ShouldKeepRoadHole(ring, holeAreaThreshold)) continue;
                    if (!TryCreateCurveFromLineString(ring, z, out var hole)) return false;
                    curves.Add(hole);
                }

                // The polygon already identifies its shell and holes. Keep each
                // polyline as one trim instead of intersecting every segment again.
                var face = CreateTrimmedPlan(curves, z, token);
                if (face is null)
                {
                    token.ThrowIfCancellationRequested();
                    // Rhino's general planar solver can create one edge per segment.
                    if (polygon.NumPoints > policy.MaximumOperationCoordinates)
                        throw new ServiceLimitException("This OSM boundary is too large to rebuild as individual edges. Select a smaller area.");
                    var faces = Brep.CreatePlanarBreps(curves, tolerance);
                    if (faces is not { Length: 1 } || !faces[0].IsValid || faces[0].Loops.Count != curves.Count)
                    {
                        if (faces != null) foreach (var item in faces) item.Dispose();
                        return false;
                    }
                    face = faces[0];
                }
                tree.Append(new GH_Brep(face), new GH_Path(pathIndex));
                return true;
            }
            finally
            {
                foreach (var curve in curves) curve.Dispose();
            }
        }

        private static Brep? CreateTrimmedPlan(List<Curve> curves, double z, CancellationToken token)
        {
            var bounds = curves[0].GetBoundingBox(false);
            var plane = new Plane(new Point3d(0, 0, z), Vector3d.ZAxis);
            using var surface = new PlaneSurface(plane, new Rhino.Geometry.Interval(bounds.Min.X, bounds.Max.X), new Rhino.Geometry.Interval(bounds.Min.Y, bounds.Max.Y));
            var brep = new Brep();
            try
            {
                var surfaceIndex = brep.AddSurface(surface);
                if (surfaceIndex < 0) return null;
                var face = brep.Faces.Add(surfaceIndex);
                if (face is null) return null;
                for (int i = 0; i < curves.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var curve = curves[i];
                    var orientation = curve.ClosedCurveOrientation(Vector3d.ZAxis);
                    if (orientation == CurveOrientation.Undefined) return null;
                    var expected = i == 0 ? CurveOrientation.CounterClockwise : CurveOrientation.Clockwise;
                    if (orientation != expected && !curve.Reverse()) return null;

                    // The plane's UV coordinates coincide with world XY.
                    using var uv = curve.DuplicateCurve();
                    if (!uv.ChangeDimension(2)) return null;
                    var edgeIndex = brep.Curves3D.Add(curve);
                    var trimIndex = brep.Curves2D.Add(uv);
                    if (edgeIndex < 0 || trimIndex < 0) return null;
                    var vertex = brep.Vertices.Add(curve.PointAtStart, 0);
                    var edge = brep.Edges.Add(vertex, vertex, edgeIndex, 0);
                    var loop = brep.Loops.Add(i == 0 ? BrepLoopType.Outer : BrepLoopType.Inner, face);
                    if (edge is null || loop is null) return null;
                    var trim = brep.Trims.Add(edge, false, loop, trimIndex);
                    if (trim is null) return null;
                    trim.TrimType = BrepTrimType.Boundary;
                    trim.SetTolerances(0, 0);
                }
                brep.SetTolerancesBoxesAndFlags();
                if (brep.Loops.Count != curves.Count || !brep.IsValid) return null;
                var result = brep;
                brep = null;
                return result;
            }
            finally
            {
                brep?.Dispose();
            }
        }

        private static bool TryCreateCurveFromLineString(NtsLineString lineString, double z, out Curve curve)
        {
            curve = null!;

            var points = lineString.CoordinateSequence;
            if (points.Count < 4) return false;
            var polyline = new Polyline(points.Count);
            for (int i = 0; i < points.Count; i++)
                polyline.Add(points.GetX(i), points.GetY(i), z);

            polyline.RemoveNearlyEqualSubsequentPoints(VertexTolerance);
            polyline.DeleteShortSegments(VertexTolerance);

            if (polyline.Count < 4)
            {
                return false;
            }

            if (!polyline[0].EpsilonEquals(polyline[^1], VertexTolerance))
            {
                polyline.Add(polyline[0]);
            }

            curve = polyline.ToPolylineCurve();
            if (curve is not null && curve.IsClosed && curve.IsValid) return true;
            curve?.Dispose();
            return false;
        }

        private static double ResolveRoadCleanupDistance(double representativeWidth, double tolerance)
        {
            var unclampedDistance = representativeWidth * 0.24;
            return Math.Max(0.9, Math.Max(tolerance * 6.0, Math.Min(unclampedDistance, 6.0)));
        }

        private static double ResolveRepresentativeRoadWidth(IReadOnlyList<double> widths, double tolerance)
        {
            if (widths.Count == 0)
            {
                return Math.Max(6.0, tolerance * 10.0);
            }

            var sortedWidths = widths
                .Where(width => width > tolerance)
                .OrderBy(width => width)
                .ToArray();

            if (sortedWidths.Length == 0)
            {
                return Math.Max(6.0, tolerance * 10.0);
            }

            return sortedWidths[sortedWidths.Length / 2];
        }

        private static double ResolveRoadSmoothingDistance(double representativeWidth, double tolerance)
        {
            var unclampedDistance = representativeWidth * 0.35;
            return Math.Max(2.0, Math.Max(tolerance * 4.0, Math.Min(unclampedDistance, 10.0)));
        }

        private static double ResolveRoadHoleAreaThreshold(double representativeWidth, double tolerance)
        {
            var unclampedArea = representativeWidth * representativeWidth * 1.5;
            return Math.Max(20.0, Math.Max(tolerance * tolerance * 100.0, Math.Min(unclampedArea, 180.0)));
        }

        private static bool ShouldKeepRoadHole(NtsLineString interiorRing, double holeAreaThreshold) =>
            holeAreaThreshold <= 0 || NetTopologySuite.Algorithm.Area.OfRing(interiorRing.CoordinateSequence) >= holeAreaThreshold;

        internal static double ResolveBuildingHeight(IReadOnlyDictionary<string, string?> tags)
        {
            if (TryGetTagLength(tags, "height", out var heightMeters))
            {
                return Math.Max(heightMeters, DefaultBuildingHeight);
            }

            if (TryGetTagLength(tags, "building:height", out var buildingHeightMeters))
            {
                return Math.Max(buildingHeightMeters, DefaultBuildingHeight);
            }

            if (TryGetTagDouble(tags, "building:levels", out var levels))
            {
                return Math.Max(levels * 3.0, DefaultBuildingHeight);
            }

            return DefaultBuildingHeight;
        }

        internal static double ResolveBuildingMinHeight(IReadOnlyDictionary<string, string?> tags)
        {
            if (TryGetTagLength(tags, "min_height", out var minHeightMeters))
            {
                return Math.Max(0.0, minHeightMeters);
            }

            if (TryGetTagDouble(tags, "min_level", out var genericMinLevels))
            {
                return Math.Max(0.0, genericMinLevels * 3.0);
            }

            return 0.0;
        }

        internal static double ResolveRoadWidth(IReadOnlyDictionary<string, string?> tags)
        {
            if (TryGetTagLength(tags, "width", out var widthMeters))
            {
                return Math.Max(widthMeters, 4.0);
            }

            if (TryGetTagDouble(tags, "lanes", out var lanes))
            {
                return Math.Max(lanes * DefaultRoadLaneWidth, 6.0);
            }

            if (!tags.TryGetValue("highway", out var highwayType) || string.IsNullOrWhiteSpace(highwayType))
            {
                return 8.0;
            }

            return highwayType switch
            {
                "motorway" => 18.0,
                "trunk" => 16.0,
                "primary" => 14.0,
                "secondary" => 12.0,
                "tertiary" => 10.0,
                "motorway_link" => 10.0,
                "trunk_link" => 9.0,
                "primary_link" => 8.0,
                "secondary_link" => 7.0,
                "tertiary_link" => 6.0,
                "residential" => 7.0,
                "service" => 5.0,
                "unclassified" => 6.5,
                _ => 8.0
            };
        }

        private static bool TryGetTagLength(IReadOnlyDictionary<string, string?> tags, string key, out double meters)
        {
            meters = 0.0;

            if (!tags.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            var normalized = value.Trim().ToLowerInvariant();

            if (normalized.Contains('\''))
            {
                var feetMatch = Regex.Match(normalized, @"(?<feet>\d+(\.\d+)?)\s*'");
                if (feetMatch.Success &&
                    double.TryParse(feetMatch.Groups["feet"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var feet))
                {
                    meters = feet * 0.3048;
                    return true;
                }
            }

            var match = Regex.Match(normalized, @"-?\d+([.,]\d+)?");
            if (!match.Success)
            {
                return false;
            }

            var numericText = match.Value.Replace(',', '.');
            if (!double.TryParse(numericText, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedValue))
            {
                return false;
            }

            if (normalized.Contains("ft"))
            {
                meters = parsedValue * 0.3048;
                return true;
            }

            meters = parsedValue;
            return true;
        }

        private static bool TryGetTagDouble(IReadOnlyDictionary<string, string?> tags, string key, out double value)
        {
            value = 0.0;

            if (!tags.TryGetValue(key, out var rawValue) || string.IsNullOrWhiteSpace(rawValue))
            {
                return false;
            }

            return double.TryParse(rawValue.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }
    }
}
