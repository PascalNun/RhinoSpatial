using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Strtree;
using NtsLinearRing = NetTopologySuite.Geometries.LinearRing;

namespace RhinoSpatial.Core;

/// <summary>
/// Repairs a complete projected polygon without discarding its shell or holes.
/// Projection can make a previously valid hole touch its shell by a few
/// floating-point ulps. Shrinking only those contacting holes is preferred to
/// a zero-buffer, which can turn a hole into part of the exterior ring.
/// </summary>
public static class OsmPolygonRepair
{
    private const double RelativeAreaTolerance = 1e-5;
    private const double RelativeResidualTolerance = 1e-8;
    private const double MaximumHoleLossRelative = 0.02;

    /// <summary>
    /// Returns the source when it is valid, otherwise a conservative repair.
    /// When <paramref name="force"/> is true, a valid source is repaired only
    /// if a changed, valid result passes the same guards; null means no safe
    /// repair was found.
    /// </summary>
    public static Polygon? RepairComplete(Polygon source, double tolerance, bool force = false,
        OsmGeometryPolicy? policy = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        policy ??= new OsmGeometryPolicy();
        token.ThrowIfCancellationRequested();
        if (source.IsEmpty || source.NumPoints > policy.MaximumOperationCoordinates) return null;
        if (source.IsValid && !force) return source;

        var budget = new RepairBudget(policy, token);
        var shell = source.Factory.CreatePolygon((NtsLinearRing)source.ExteriorRing);
        if (shell.IsValid && source.NumInteriorRings > 0)
        {
            var holes = Enumerable.Range(0, source.NumInteriorRings)
                .Select(i => source.Factory.CreatePolygon((NtsLinearRing)source.GetInteriorRingN(i)))
                .ToArray();
            // Invalid rings and substantial outside/overlap residuals are not
            // numerical contacts. Do not erode them into a different footprint.
            var holesValid = true;
            foreach (var hole in holes)
            {
                budget.CheckToken();
                if (!hole.IsValid) { holesValid = false; break; }
            }
            if (!holesValid || !HoleResidualsAcceptable(shell, holes, budget)) return null;
            var contacting = ContactingHoles(shell, holes, budget);
            if (contacting.Any(value => value))
            {
                foreach (var distance in RepairDistances(source, tolerance))
                {
                    budget.CheckToken();
                    var candidate = ShrinkContactingHoles(source, holes, contacting, distance, policy, budget);
                    if (candidate is not null && AcceptShrink(source, candidate, holes, distance, budget))
                        return candidate;
                }
            }
        }

        // A zero-buffer is a last resort for an invalid shell or another
        // complete-region failure. Never accept a multipart result, a changed
        // hole count, substantial hole/area changes, or an oversized result.
        try
        {
            budget.CheckToken();
            if (source.Buffer(0) is not Polygon repaired || !repaired.IsValid || repaired.IsEmpty ||
                repaired.NumPoints > policy.MaximumOutputCoordinates ||
                repaired.NumInteriorRings != source.NumInteriorRings ||
                !AreaPreserved(source, repaired) || !HoleAreasPreserved(source, repaired, budget) ||
                force && repaired.EqualsExact(source))
                return null;
            budget.CheckToken();
            return repaired;
        }
        catch (ServiceLimitException) { throw; }
        catch (Exception ex) when (ex is TopologyException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool HoleResidualsAcceptable(Polygon shell, IReadOnlyList<Polygon> holes, RepairBudget budget)
    {
        try
        {
            var index = BuildHoleIndex(holes, budget);
            for (var i = 0; i < holes.Count; i++)
            {
                budget.CheckPair(holes[i], shell);
                budget.CheckComparison();
                var outside = holes[i].Difference(shell).Area;
                if (!double.IsFinite(outside) || outside > ResidualTolerance(holes[i].Area)) return false;
                foreach (var j in index.Query(holes[i].EnvelopeInternal))
                {
                    if (j >= i) continue;
                    budget.CheckPair(holes[i], holes[j]);
                    budget.CheckComparison();
                    var overlap = holes[i].Intersection(holes[j]).Area;
                    if (!double.IsFinite(overlap) || overlap > ResidualTolerance(Math.Min(holes[i].Area, holes[j].Area)))
                        return false;
                }
            }
            return true;
        }
        catch (ServiceLimitException) { throw; }
        catch (Exception ex) when (ex is TopologyException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool[] ContactingHoles(Polygon shell, IReadOnlyList<Polygon> holes, RepairBudget budget)
    {
        var contacting = new bool[holes.Count];
        var index = BuildHoleIndex(holes, budget);
        for (var i = 0; i < holes.Count; i++)
        {
            budget.CheckPair(shell, holes[i]);
            budget.CheckComparison();
            var covered = shell.Covers(holes[i]);
            contacting[i] = !covered;
            if (covered)
            {
                budget.CheckPair(shell.ExteriorRing, holes[i].ExteriorRing);
                budget.CheckComparison();
                contacting[i] = shell.ExteriorRing.Intersects(holes[i].ExteriorRing);
            }
            foreach (var j in index.Query(holes[i].EnvelopeInternal))
            {
                if (j >= i) continue;
                budget.CheckPair(holes[i], holes[j]);
                budget.CheckComparison();
                if (holes[i].Intersects(holes[j])) contacting[i] = contacting[j] = true;
            }
        }
        return contacting;
    }

    private static STRtree<int> BuildHoleIndex(IReadOnlyList<Polygon> holes, RepairBudget budget)
    {
        var index = new STRtree<int>();
        for (var i = 0; i < holes.Count; i++)
        {
            budget.CheckToken();
            index.Insert(holes[i].EnvelopeInternal, i);
        }
        index.Build();
        budget.CheckToken();
        return index;
    }

    private static IEnumerable<double> RepairDistances(Polygon source, double tolerance)
    {
        var envelope = source.EnvelopeInternal;
        var width = envelope.MaxX - envelope.MinX;
        var height = envelope.MaxY - envelope.MinY;
        var diagonal = Math.Sqrt(width * width + height * height);
        if (!double.IsFinite(diagonal) || diagonal <= 0) yield break;
        var initial = Math.Max(1e-12, diagonal * 1e-10);
        var requested = double.IsFinite(tolerance) && tolerance > 0 ? tolerance * 2 : 0;
        var maximum = Math.Min(diagonal * 1e-3, Math.Max(diagonal * 1e-5, requested));
        if (maximum < initial) maximum = initial;
        for (var distance = initial; distance <= maximum; distance *= 2)
            yield return distance;
    }

    private static Polygon? ShrinkContactingHoles(Polygon source, IReadOnlyList<Polygon> holes,
        IReadOnlyList<bool> contacting, double distance, OsmGeometryPolicy policy, RepairBudget budget)
    {
        try
        {
            var rings = new NtsLinearRing[holes.Count];
            for (var i = 0; i < holes.Count; i++)
            {
                budget.CheckToken();
                if (!contacting[i])
                {
                    rings[i] = (NtsLinearRing)source.GetInteriorRingN(i);
                    continue;
                }
                if (holes[i].Buffer(-distance) is not Polygon shrunk || shrunk.IsEmpty || !shrunk.IsValid ||
                    shrunk.NumInteriorRings != 0 || shrunk.NumPoints > policy.MaximumOutputCoordinates)
                    return null;
                rings[i] = (NtsLinearRing)shrunk.ExteriorRing;
            }
            budget.CheckToken();
            var candidate = source.Factory.CreatePolygon((NtsLinearRing)source.ExteriorRing, rings);
            return candidate.IsValid && candidate.NumPoints <= policy.MaximumOutputCoordinates ? candidate : null;
        }
        catch (ServiceLimitException) { throw; }
        catch (Exception ex) when (ex is TopologyException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool AcceptShrink(Polygon source, Polygon candidate, IReadOnlyList<Polygon> originalHoles,
        double distance, RepairBudget budget)
    {
        if (!candidate.ExteriorRing.EqualsExact(source.ExteriorRing) ||
            candidate.NumInteriorRings != source.NumInteriorRings || !AreaPreserved(source, candidate))
            return false;
        for (var i = 0; i < originalHoles.Count; i++)
        {
            budget.CheckToken();
            var original = originalHoles[i];
            var repaired = candidate.Factory.CreatePolygon((NtsLinearRing)candidate.GetInteriorRingN(i));
            if (original.ExteriorRing.EqualsExact(candidate.GetInteriorRingN(i))) continue;
            // The allowance comes from this hole and the actual offset, not
            // from a potentially much larger shell. No courtyard may lose more
            // than two percent even when the total-shell area guard would pass.
            var distanceAllowance = original.Length * distance * 2 + Math.PI * distance * distance;
            var allowedLoss = Math.Min(original.Area * MaximumHoleLossRelative,
                Math.Max(AreaTolerance(original.Area), distanceAllowance));
            budget.CheckPair(original, repaired);
            budget.CheckComparison();
            if (!original.Covers(repaired) || repaired.Area > original.Area ||
                original.Area - repaired.Area > allowedLoss)
                return false;
        }
        return true;
    }

    private static bool HoleAreasPreserved(Polygon source, Polygon repaired, RepairBudget budget)
    {
        if (source.NumInteriorRings == 0) return true;
        var original = Enumerable.Range(0, source.NumInteriorRings)
            .Select(i => source.Factory.CreatePolygon((NtsLinearRing)source.GetInteriorRingN(i))).ToArray();
        var candidates = Enumerable.Range(0, repaired.NumInteriorRings)
            .Select(i => repaired.Factory.CreatePolygon((NtsLinearRing)repaired.GetInteriorRingN(i))).ToArray();
        var used = new bool[candidates.Length];
        try
        {
            var index = BuildHoleIndex(candidates, budget);
            foreach (var hole in original)
            {
                budget.CheckToken();
                var intersecting = new HashSet<int>(index.Query(hole.EnvelopeInternal));
                var match = -1;
                for (var i = 0; i < candidates.Length; i++)
                {
                    if (used[i]) continue;
                    budget.CheckComparison();
                    var allowed = Math.Max(AreaTolerance(hole.Area), hole.Area * MaximumHoleLossRelative);
                    if (!intersecting.Contains(i))
                    {
                        // Disjoint envelopes make the symmetric-difference area
                        // exactly the sum of the areas. Avoid an overlay when
                        // the decision is clear; retain the original overlay at
                        // the numerical decision boundary.
                        var disjointResidual = hole.Area + candidates[i].Area;
                        if (disjointResidual > allowed * (1 + 1e-12)) continue;
                        if (disjointResidual < allowed * (1 - 1e-12))
                        {
                            match = i;
                            break;
                        }
                    }
                    budget.CheckPair(hole, candidates[i]);
                    var residual = hole.SymmetricDifference(candidates[i]).Area;
                    if (!double.IsFinite(residual) || residual > allowed) continue;
                    match = i;
                    break;
                }
                if (match < 0) return false;
                used[match] = true;
            }
            return HoleResidualsAcceptable(repaired.Factory.CreatePolygon((NtsLinearRing)repaired.ExteriorRing), candidates, budget);
        }
        catch (ServiceLimitException) { throw; }
        catch (Exception ex) when (ex is TopologyException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool AreaPreserved(Polygon source, Polygon candidate)
    {
        var sourceArea = Math.Abs(source.Area);
        var candidateArea = Math.Abs(candidate.Area);
        return double.IsFinite(sourceArea) && double.IsFinite(candidateArea) &&
               Math.Abs(candidateArea - sourceArea) <= AreaTolerance(sourceArea);
    }

    private static double AreaTolerance(double area) => Math.Max(1e-18, Math.Abs(area) * RelativeAreaTolerance);
    private static double ResidualTolerance(double area) => Math.Max(1e-18, Math.Abs(area) * RelativeResidualTolerance);

    private sealed class RepairBudget
    {
        private readonly OsmGeometryPolicy _policy;
        private readonly CancellationToken _token;
        private long _comparisons;

        internal RepairBudget(OsmGeometryPolicy policy, CancellationToken token)
        {
            _policy = policy;
            _token = token;
        }

        internal void CheckToken() => _token.ThrowIfCancellationRequested();

        internal void CheckComparison()
        {
            CheckToken();
            if (++_comparisons > _policy.MaximumEnvelopeComparisons)
                throw new ServiceLimitException($"OSM boundary repair exceeds its envelope-comparison budget ({_comparisons} > {_policy.MaximumEnvelopeComparisons}). Select a smaller area.");
        }

        internal void CheckPair(Geometry left, Geometry right)
        {
            CheckToken();
            var coordinates = (long)left.NumPoints + right.NumPoints;
            if (coordinates > _policy.MaximumOperationCoordinates)
                throw new ServiceLimitException($"OSM boundary repair exceeds its per-operation coordinate budget ({coordinates} > {_policy.MaximumOperationCoordinates} points). Select a smaller area.");
        }
    }
}
