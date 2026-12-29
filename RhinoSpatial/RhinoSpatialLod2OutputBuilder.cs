using System.Collections.Generic;
using System;
using System.Threading;
using System.Threading.Tasks;
using Nts = NetTopologySuite.Geometries;
using NetTopologySuite.Triangulate.Polygon;
using System.Linq;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;
using RhinoSpatial.Core;

namespace RhinoSpatial
{
    internal static class RhinoSpatialLod2OutputBuilder
    {
        // A single native join cannot be interrupted. Larger shells keep their faces.
        private const int MaxJoinFaces = 2048;
        private const int MaxJoinEdges = 16384;

        internal sealed class BuildReport
        {
            public int ParsedBuildingCount { get; set; }

            public int UnresolvedReferences { get; set; }

            public int ParsedSurfaceCount { get; set; }

            public int BuildingsWithOutputCount { get; set; }

            public int BuildingsWithoutOutputCount { get; set; }

            public int ConstructedSurfaceCount { get; set; }

            public int OutputBrepCount { get; set; }

            public int MalformedLoopSurfaceCount { get; set; }

            public int DuplicateSurfaceCount { get; set; }

            public int FailedSurfaceBrepCount { get; set; }

            public int JoinsWithMovedVertices { get; set; }
            public List<string> FailedFaceExamples { get; } = new();
            public int RepairedBoundaryCount { get; set; }
            public List<string> RepairedBoundaryExamples { get; } = new();
            public int ClosedParts { get; set; }
            public int OpenParts { get; set; }
            public List<string> OpenExamples { get; } = new();

            public BoundingBox? TransformedSurfaceBounds { get; set; }

            public BoundingBox? OutputBrepBounds { get; set; }

            public List<string> BuildingsWithoutOutputIds { get; } = new();

            internal void Include(BuildReport building)
            {
                UnresolvedReferences += building.UnresolvedReferences;
                ConstructedSurfaceCount += building.ConstructedSurfaceCount;
                MalformedLoopSurfaceCount += building.MalformedLoopSurfaceCount;
                DuplicateSurfaceCount += building.DuplicateSurfaceCount;
                FailedSurfaceBrepCount += building.FailedSurfaceBrepCount;
                JoinsWithMovedVertices += building.JoinsWithMovedVertices;
                if (FailedFaceExamples.Count < 5)
                    FailedFaceExamples.AddRange(building.FailedFaceExamples.Take(5 - FailedFaceExamples.Count));
                RepairedBoundaryCount += building.RepairedBoundaryCount;
                if (RepairedBoundaryExamples.Count < 5)
                    RepairedBoundaryExamples.AddRange(building.RepairedBoundaryExamples.Take(5 - RepairedBoundaryExamples.Count));
                ClosedParts += building.ClosedParts;
                OpenParts += building.OpenParts;
                if (OpenExamples.Count < 5) OpenExamples.AddRange(building.OpenExamples.Take(5 - OpenExamples.Count));
                if (building.TransformedSurfaceBounds is { } bounds)
                    TransformedSurfaceBounds = AccumulateBoundingBox(TransformedSurfaceBounds, bounds);
            }
        }

        public static GH_Structure<GH_Brep> BuildBrepTree(
            IReadOnlyList<Lod2Building> buildings,
            IReadOnlyList<string> layerOrder,
            string sourceSrs,
            string targetSrs,
            Point3d placementOrigin,
            bool useAbsoluteCoordinates,
            double elevationBase,
            out BuildReport report,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!SpatialReferenceTransform.TryCreateXYTransform(sourceSrs, targetSrs, out var transform))
                throw new InvalidOperationException($"Cannot place buildings from {sourceSrs} in {targetSrs}. Choose a supported project CRS.");
            var metric = SpatialReferenceTransform.TryGetMetresPerUnit(targetSrs, out var metres) && metres == 1;
            // Joining precedes the output conversion to Rhino document units.
            var tolerance = metric ? 0.001 : 1e-9;
            report = new BuildReport
            {
                ParsedBuildingCount = buildings.Count,
                ParsedSurfaceCount = buildings.Sum(static building => building.Surfaces.Count)
            };
            var brepTree = new GH_Structure<GH_Brep>();
            var buildingsByLayer = buildings
                .GroupBy(building => building.SourceLayerName, System.StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.ToList(), System.StringComparer.OrdinalIgnoreCase);

            var offsetX = useAbsoluteCoordinates ? 0.0 : placementOrigin.X;
            var offsetY = useAbsoluteCoordinates ? 0.0 : placementOrigin.Y;

            // A reprojection owns mutable state. Only identity transforms can be shared.
            bool canShare = Environment.ProcessorCount > 1 &&
                SpatialReferenceTransform.NormalizeSrs(sourceSrs) == SpatialReferenceTransform.NormalizeSrs(targetSrs);
            var options = new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token };
            for (int layerIndex = 0; layerIndex < layerOrder.Count; layerIndex++)
            {
                if (!buildingsByLayer.TryGetValue(layerOrder[layerIndex], out var layerBuildings))
                {
                    continue;
                }

                bool parallel = canShare && layerBuildings.Count >= 8;
                const int batchSize = 16;
                for (int start = 0; start < layerBuildings.Count; start += batchSize)
                {
                    token.ThrowIfCancellationRequested();
                    int count = Math.Min(batchSize, layerBuildings.Count - start);
                    var batch = new (List<Brep> Pieces, BuildReport Report)[count];
                    void Build(int i)
                    {
                        token.ThrowIfCancellationRequested();
                        var pieces = new List<Brep>();
                        var local = new BuildReport();
                        batch[i] = (pieces, local);
                        BuildBuilding(layerBuildings[start + i], pieces, local, transform, targetSrs,
                            offsetX, offsetY, elevationBase, metric, tolerance, token);
                    }

                    try
                    {
                        if (parallel && count > 1)
                            Parallel.For(0, count, options, Build);
                        else
                            for (int i = 0; i < count; i++) Build(i);
                        token.ThrowIfCancellationRequested();
                    }
                    catch (Exception error)
                    {
                        foreach (var item in batch)
                            if (item.Pieces != null) foreach (var face in item.Pieces) face.Dispose();
                        foreach (GH_Brep prior in brepTree.AllData(true)) prior.Value.Dispose();
                        token.ThrowIfCancellationRequested();
                        if (error is AggregateException aggregate)
                            throw new InvalidOperationException(aggregate.InnerExceptions[0].Message, aggregate);
                        throw;
                    }

                    // Grasshopper branches and warning examples follow source order.
                    for (int i = 0; i < count; i++)
                    {
                        var (pieces, local) = batch[i];
                        report.Include(local);
                        if (pieces.Count == 0)
                        {
                            TrackBuildingWithoutOutput(report, layerBuildings[start + i]);
                            continue;
                        }
                        report.BuildingsWithOutputCount++;
                        var path = new GH_Path(layerIndex, start + i);
                        foreach (var brep in pieces)
                        {
                            brepTree.Append(new GH_Brep(brep), path);
                            report.OutputBrepBounds = AccumulateBoundingBox(report.OutputBrepBounds, brep.GetBoundingBox(true));
                            report.OutputBrepCount++;
                        }
                    }
                }
            }

            return brepTree;
        }

        private static void BuildBuilding(Lod2Building building, List<Brep> pieces, BuildReport report,
            SpatialReferenceTransform.XYTransform transform, string targetSrs, double offsetX, double offsetY,
            double elevationBase, bool metric, double tolerance, CancellationToken token)
        {
            report.UnresolvedReferences += building.UnassignedReferences;
            var vertices = new Dictionary<Coordinate3D, Point3d>();
            Point3d Place(Coordinate3D point)
            {
                if (vertices.TryGetValue(point, out var value)) return value;
                if (!transform(point.X, point.Y, out var x, out var y) || !double.IsFinite(point.Z))
                    throw new InvalidOperationException($"Cannot transform a vertex of building {building.Id} into {targetSrs}.");
                return vertices[point] = new Point3d(x - offsetX, y - offsetY, point.Z - elevationBase);
            }

            foreach (var part in building.Surfaces.GroupBy(s => s.Part))
            {
                report.UnresolvedReferences += part.Key.UnresolvedReferences;
                var faces = new List<Brep>();
                try
                {
                    BuildPart(part, building.Id, Place, metric, tolerance, report, token, faces);
                    pieces.AddRange(faces);
                }
                catch
                {
                    foreach (var face in faces) face.Dispose();
                    throw;
                }
            }
        }

        private static void TrackBuildingWithoutOutput(BuildReport report, Lod2Building building)
        {
            report.BuildingsWithoutOutputCount++;

            if (report.BuildingsWithoutOutputIds.Count >= 5)
            {
                return;
            }

            report.BuildingsWithoutOutputIds.Add(string.IsNullOrWhiteSpace(building.Id) ? "(missing id)" : building.Id);
        }

        private static BoundingBox? AccumulateBoundingBox(BoundingBox? target, BoundingBox bounds)
        {
            if (!bounds.IsValid)
            {
                return target;
            }

            if (target is null || !target.Value.IsValid)
            {
                return bounds;
            }

            var expanded = target.Value;
            expanded.Union(bounds);
            return expanded;
        }

        private static void OrientLooseFaces(List<Brep> pieces, double tolerance, CancellationToken token)
        {
            var bounds = BoundingBox.Unset;
            foreach (var piece in pieces) bounds.Union(piece.GetBoundingBox(false));
            if (!bounds.IsValid) return;
            foreach (var piece in pieces)
            {
                token.ThrowIfCancellationRequested();
                var face = piece.Faces[0];
                var normal = face.NormalAt(face.Domain(0).Mid, face.Domain(1).Mid);
                var direction = face.GetBoundingBox(false).Center - bounds.Center;
                if (!direction.IsTiny(tolerance) && normal * direction < 0) piece.Flip();
            }
        }

        internal static double CalculateElevationBase(IReadOnlyList<Lod2Building> buildings)
        {
            var minZ = double.PositiveInfinity;

            foreach (var point in buildings
                         .SelectMany(building => building.Surfaces)
                         .SelectMany(surface => surface.OuterPoints.Concat(surface.InnerRings.SelectMany(ring => ring))))
            {
                if (point.Z < minZ)
                {
                    minZ = point.Z;
                }
            }

            return double.IsInfinity(minZ) ? 0.0 : minZ;
        }

        private static void BuildPart(IGrouping<Lod2Part, SurfacePolygon3D> part, string buildingId,
            Func<Coordinate3D, Point3d> place, bool metric, double tolerance, BuildReport report,
            CancellationToken token, List<Brep> pieces)
        {
            string? reason = !metric ? "use a projected metre CRS" :
                part.Key.UnresolvedReferences > 0 ? "missing surface references" : null;
            int edgeCount = 0;
            var ids = new Dictionary<Point3d, int>();
            foreach (var shell in part.GroupBy(s => s.ShellIndex))
            {
                if (shell.Key != 0) reason = "separate interior shell";
                var keys = new HashSet<string>(StringComparer.Ordinal);
                ids.Clear();
                int faceIndex = 0;
                foreach (var surface in shell)
                {
                    token.ThrowIfCancellationRequested();
                    faceIndex++;
                    var loops = new List<Polyline>();
                    bool ReadLoop(List<Coordinate3D> source)
                    {
                        var points = source;
                        if (LoD2BoundaryRepair.TryRemoveRetracedSpurs(source, out var cleaned, out _, token))
                        {
                            points = cleaned;
                            report.RepairedBoundaryCount++;
                            if (report.RepairedBoundaryExamples.Count < 5)
                                report.RepairedBoundaryExamples.Add($"{buildingId} (part {part.Key.Index + 1}, shell {shell.Key + 1}, face {faceIndex})");
                        }

                        var ring = new Polyline(points.Count + 1);
                        foreach (var vertex in points)
                        {
                            var point = place(vertex);
                            if (ring.Count == 0 || ring.Last != point) ring.Add(point);
                        }
                        if (ring.Count < 3) return false;
                        if (!ring.IsClosed) ring.Add(ring[0]);
                        if (ring.Count < 4 || !ring.IsValid) return false;
                        loops.Add(ring);
                        return true;
                    }

                    if (!ReadLoop(surface.OuterPoints) || !surface.InnerRings.All(ReadLoop))
                    {
                        report.MalformedLoopSurfaceCount++;
                        reason = "invalid boundary";
                        continue;
                    }
                    report.TransformedSurfaceBounds = AccumulateBoundingBox(report.TransformedSurfaceBounds, loops[0].BoundingBox);
                    if (!keys.Add(SurfaceKey(loops, ids)))
                    {
                        report.DuplicateSurfaceCount++;
                        continue;
                    }

                    void RecordFailure(string issue)
                    {
                        report.FailedSurfaceBrepCount++;
                        reason = issue;
                        if (report.FailedFaceExamples.Count < 5)
                            report.FailedFaceExamples.Add($"{buildingId} (part {part.Key.Index + 1}, shell {shell.Key + 1}, face {faceIndex}, {issue})");
                    }

                    string issue;
                    List<Brep> faces;
                    try
                    {
                        faces = CreateFaces(loops, tolerance, token, out issue);
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Nts.TopologyException)
                    {
                        RecordFailure("face construction failed");
                        continue;
                    }
                    if (faces.Count == 0)
                    {
                        RecordFailure(issue);
                        continue;
                    }
                    edgeCount += faces.Sum(f => f.Edges.Count);
                    pieces.AddRange(faces);
                    report.ConstructedSurfaceCount++;
                }
            }

            if (part.Key.IsSolid)
            {
                token.ThrowIfCancellationRequested();
                if (pieces.Count > MaxJoinFaces || edgeCount > MaxJoinEdges)
                    reason ??= "join size limit";
                if (reason is null && pieces.Count >= 4 && TryJoin(pieces, tolerance, out var solid))
                {
                    if (PreservesVertices(solid, ids))
                    {
                        foreach (var face in pieces) face.Dispose();
                        report.ClosedParts++;
                        pieces.Clear();
                        pieces.Add(solid);
                        return;
                    }
                    solid.Dispose();
                    report.JoinsWithMovedVertices++;
                    reason = "joining would move or merge source vertices";
                }
                report.OpenParts++;
                if (report.OpenExamples.Count < 5)
                {
                    var id = string.IsNullOrEmpty(part.Key.Id) ? buildingId : part.Key.Id;
                    report.OpenExamples.Add($"{id} (part {part.Key.Index + 1}, {reason ?? "edges or volume could not be verified"})");
                }
            }

            OrientLooseFaces(pieces, tolerance, token);
        }

        // A valid manifold can still have corners averaged across a narrow gap.
        // Match distinct corners one-to-one, allowing only numerical roundoff.
        private static bool PreservesVertices(Brep solid, Dictionary<Point3d, int> source)
        {
            if (solid.Vertices.Count != source.Count) return false;
            var unmatched = new List<Point3d>();
            foreach (var vertex in solid.Vertices)
            {
                if (!source.Remove(vertex.Location)) unmatched.Add(vertex.Location);
            }
            if (unmatched.Count == 0) return true;
            foreach (var point in source.Keys)
            {
                int index = unmatched.FindIndex(p => p.DistanceTo(point) <= 1e-7);
                if (index < 0) return false;
                unmatched[index] = unmatched[^1];
                unmatched.RemoveAt(unmatched.Count - 1);
            }
            return true;
        }

        private static bool TryJoin(List<Brep> pieces, double tolerance, out Brep solid)
        {
            solid = null!;
            Brep[] joined;
            try
            {
                joined = Brep.JoinBreps(pieces, tolerance);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return false;
            }
            if (joined is null) return false;
            if (joined.Length == 1)
            {
                var candidate = joined[0];
                if (candidate.IsValid && candidate.IsSolid && candidate.IsManifold &&
                    candidate.Faces.Count == pieces.Count && candidate.Loops.Count == pieces.Sum(p => p.Loops.Count) &&
                    candidate.Edges.All(e => e.Valence == EdgeAdjacency.Interior))
                {
                    if (candidate.SolidOrientation == BrepSolidOrientation.Inward) candidate.Flip();
                    var volume = candidate.GetVolume();
                    if (candidate.SolidOrientation == BrepSolidOrientation.Outward && double.IsFinite(volume) && volume > 0)
                    {
                        solid = candidate;
                        return true;
                    }
                }
            }
            foreach (var item in joined) item.Dispose();
            return false;
        }

        // A valid ring has one minimum vertex ID. Start there and choose the
        // smaller neighbor, avoiding a full string allocation for every rotation.
        private static string SurfaceKey(List<Polyline> loops, Dictionary<Point3d, int> ids)
        {
            string Key(Polyline loop)
            {
                int n = loop.Count - 1, start = 0;
                var indices = new int[n];
                for (int i = 0; i < n; i++)
                {
                    if (!ids.TryGetValue(loop[i], out var id)) ids.Add(loop[i], id = ids.Count);
                    indices[i] = id;
                    if (id < indices[start]) start = i;
                }
                int step = indices[(start + 1) % n] < indices[(start + n - 1) % n] ? 1 : -1;
                var ordered = new int[n];
                for (int i = 0; i < n; i++) ordered[i] = indices[(start + n + step * i) % n];
                return string.Join(",", ordered);
            }
            var key = Key(loops[0]);
            return loops.Count == 1 ? key : key + "|" + string.Join("|", loops.Skip(1).Select(Key).OrderBy(k => k, StringComparer.Ordinal));
        }

        // Rhino may combine consecutive collinear segments. Restore those vertices
        // on the existing edge so the neighboring wall still has a matching seam.
        private static bool RestoreBoundaryVertices(Brep face, List<Polyline> loops, CancellationToken token)
        {
            var expected = loops.Sum(r => r.Count - 1);
            if (face.Edges.Count == expected) return true;
            if (face.Edges.Count > expected || expected > 4096 || expected - face.Edges.Count > 16) return false;

            var existing = face.Vertices.Select(v => v.Location).ToHashSet();
            var missing = loops.SelectMany(r => r.Take(r.Count - 1)).Where(p => !existing.Contains(p)).ToList();
            if (missing.Count != expected - face.Edges.Count) return false;
            var splits = new Dictionary<int, List<double>>();
            foreach (var point in missing)
            {
                token.ThrowIfCancellationRequested();
                double parameter = 0;
                var edge = face.Edges.FirstOrDefault(e => e.ClosestPoint(point, out parameter) &&
                    e.Domain.IncludesParameter(parameter, true) && e.PointAt(parameter).DistanceTo(point) <= 1e-8);
                if (edge is null) return false;
                if (!splits.TryGetValue(edge.EdgeIndex, out var values)) splits[edge.EdgeIndex] = values = new();
                values.Add(parameter);
            }
            foreach (var pair in splits.OrderByDescending(s => s.Key))
            {
                pair.Value.Sort();
                if (face.Edges.SplitEdgeAtParameters(pair.Key, pair.Value) != pair.Value.Count) return false;
            }
            face.Compact();
            face.SetTolerancesBoxesAndFlags();
            return face.Edges.Count == expected && face.IsValid &&
                missing.All(p => face.Vertices.Any(v => v.Location.DistanceTo(p) <= 1e-8));
        }

        // A courtyard can be written as one ring with a connecting edge traced
        // in both directions. Split only an exact return along the same 3D edge.
        private static List<Polyline>? SplitCourtyard(Polyline ring, Plane plane)
        {
            int n = ring.Count - 1;
            var edges = new Dictionary<(Point3d, Point3d), int>();
            int first = -1, second = -1;
            for (int i = 0; i < n; i++)
            {
                if (!edges.TryAdd((ring[i], ring[i + 1]), i)) return null;
                if (!edges.TryGetValue((ring[i + 1], ring[i]), out var reverse)) continue;
                if (first >= 0) return null;
                first = reverse;
                second = i;
            }
            if (first < 0 || second - first < 4 || n - (second - first) < 4) return null;

            Polyline Section(int start, int end)
            {
                var loop = new Polyline(end - start + 1);
                for (int i = start; i <= end; i++) loop.Add(ring[i % n]);
                return loop;
            }
            var a = Section(first + 1, second);
            var b = Section(second + 1, first + n);
            double SignedArea(Polyline loop)
            {
                var sum = Vector3d.Zero;
                for (int i = 1; i < loop.Count - 1; i++)
                    sum += Vector3d.CrossProduct(loop[i] - loop[0], loop[i + 1] - loop[0]);
                return sum * plane.Normal * 0.5;
            }
            var areaA = SignedArea(a);
            var areaB = SignedArea(b);
            if (areaA * areaB >= 0) return null;
            return Math.Abs(areaA) > Math.Abs(areaB) ? new() { a, b } : new() { b, a };
        }

        private static Brep? CreateTriangle(Point3d a, Point3d b, Point3d c, double tolerance)
        {
            var face = Brep.CreateFromCornerPoints(a, b, c, tolerance);
            if (face is { IsValid: true }) return face;
            face?.Dispose();
            // The join tolerance can collapse a millimetre edge during construction.
            // A retry must reproduce all three original corners without snapping.
            const double precise = 1e-8;
            if (tolerance <= precise) return null;
            face = Brep.CreateFromCornerPoints(a, b, c, precise);
            if (face is { IsValid: true } && face.Vertices.Count == 3 &&
                new[] { a, b, c }.All(p => face.Vertices.Any(v => v.Location == p))) return face;
            face?.Dispose();
            return null;
        }

        private static List<Brep> CreateFaces(List<Polyline> loops, double tolerance, CancellationToken token, out string issue)
        {
            issue = "degenerate face";
            var outer = loops[0];
            if (outer.Count == 4 && loops.Count == 1)
            {
                var triangle = CreateTriangle(outer[0], outer[1], outer[2], tolerance);
                return triangle is null ? new() : new() { triangle };
            }

            if (Plane.FitPlaneToPoints(outer, out var plane) != PlaneFitResult.Success) return new();
            var planar = loops.All(r => r.All(p => Math.Abs(plane.DistanceTo(p)) <= Math.Min(1e-8, tolerance)));
            if (planar && loops.Count == 1 && outer.Count == 5 && ConvexQuad(outer, plane.Normal))
            {
                var quad = Brep.CreateFromCornerPoints(outer[0], outer[1], outer[2], outer[3], tolerance);
                if (quad is { IsValid: true }) return new() { quad };
                quad?.Dispose();
            }

            // Validate openings in the face plane before asking Rhino for a region.
            // Triangle construction below uses the original 3D vertices.
            var vertices = new Dictionary<(double, double), Point3d>();
            var rings = new List<Nts.LinearRing>();
            foreach (var ring in loops)
            {
                var coords = new Nts.Coordinate[ring.Count];
                for (int i = 0; i < ring.Count - 1; i++)
                {
                    if (!plane.ClosestParameter(ring[i], out var u, out var v)) return new();
                    if (!vertices.TryAdd((u, v), ring[i]))
                    {
                        if (planar && loops.Count == 1 && SplitCourtyard(ring, plane) is { } split)
                            return CreateFaces(split, tolerance, token, out issue);
                        issue = "repeated boundary vertex";
                        return new();
                    }
                    coords[i] = new Nts.Coordinate(u, v);
                }
                coords[^1] = coords[0];
                rings.Add(new Nts.LinearRing(coords));
            }

            var polygon = new Nts.Polygon(rings[0], rings.Skip(1).ToArray());
            if (polygon.Area <= 0)
            {
                issue = "degenerate boundary";
                return new();
            }
            if (!polygon.IsValid)
            {
                issue = LoD2BoundaryRepair.DescribeInvalidBoundary(polygon);
                return new();
            }
            token.ThrowIfCancellationRequested();
            if (planar)
            {
                var curves = loops.Select(r => new PolylineCurve(r)).ToArray();
                try
                {
                    var faces = Brep.CreatePlanarBreps(curves, Math.Min(tolerance, 1e-8));
                    if (faces is { Length: 1 } && faces[0].IsValid && faces[0].Faces.Count == 1 &&
                        faces[0].Loops.Count == loops.Count && RestoreBoundaryVertices(faces[0], loops, token))
                        return new() { faces[0] };
                    if (faces != null) foreach (var face in faces) face.Dispose();
                }
                finally
                {
                    foreach (var curve in curves) curve.Dispose();
                }
            }

            issue = "triangulation size limit";
            if (vertices.Count > 4096) return new();
            issue = "triangulation failed";
            var result = Triangulate(PolygonTriangulator.Triangulate(polygon));
            if (result.Count > 0) return result;

            // An ear can be flat in 3D even when its projection has a tiny area.
            // Retry with different diagonals and the same constrained boundary.
            token.ThrowIfCancellationRequested();
            return Triangulate(ConstrainedDelaunayTriangulator.Triangulate(polygon));

            List<Brep> Triangulate(Nts.Geometry triangles)
            {
                if (triangles.NumGeometries != vertices.Count + 2 * (loops.Count - 1) - 2 ||
                    Math.Abs(triangles.Area - polygon.Area) > polygon.Area * 1e-8) return new();

                var pieces = new List<Brep>(triangles.NumGeometries);
                try
                {
                    for (int i = 0; i < triangles.NumGeometries; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var points = triangles.GetGeometryN(i).Coordinates;
                        if (!vertices.TryGetValue((points[0].X, points[0].Y), out var a) ||
                            !vertices.TryGetValue((points[1].X, points[1].Y), out var b) ||
                            !vertices.TryGetValue((points[2].X, points[2].Y), out var c)) return new();
                        var face = CreateTriangle(a, b, c, tolerance);
                        if (face is null) return new();
                        pieces.Add(face);
                    }
                    return pieces;
                }
                finally
                {
                    if (pieces.Count != triangles.NumGeometries)
                        foreach (var piece in pieces) piece.Dispose();
                }
            }
        }

        private static bool ConvexQuad(Polyline loop, Vector3d normal)
        {
            double sign = 0;
            for (int i = 0; i < 4; i++)
            {
                var a = loop[(i + 1) % 4] - loop[i];
                var b = loop[(i + 2) % 4] - loop[(i + 1) % 4];
                var turn = Vector3d.CrossProduct(a, b) * normal;
                if (turn == 0 || sign * turn < 0) return false;
                sign = turn;
            }
            return true;
        }
    }
}
