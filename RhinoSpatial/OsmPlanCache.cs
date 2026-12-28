using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;
using RhinoSpatial.Core;

namespace RhinoSpatial;

// One layer per component. Neither Grasshopper nor the document owns these copies.
internal sealed class OsmPlanCache
{
    internal sealed record Key(string Srs, Coordinate2D Origin, bool Absolute, double Tolerance,
        OsmGeometryPolicy Policy, double[] Shape);

    private readonly object _sync = new();
    private Key? _key;
    private Brep[] _surfaces = Array.Empty<Brep>();
    private double _z;
    private long _coordinates;
    private int _roadBlocks;
    private int _roadTiledGroups;
    private int _unionRetries;

    // Latest admission outcome, surfaced by the component so a rebuild has an explained cause.
    internal string? LastDiagnostic { get; private set; }

    // Per layer. A large urban road plan measured 86.7 MiB; caching it replaces a ~40 s
    // unchanged rebuild with a copy, and a reuse temporarily holds a second copy for output.
    internal const long MaximumCachedBrepMemory = 128L * 1024 * 1024;

    internal Key? Describe(SpatialContext2D context, double tolerance, OsmGeometryPolicy policy,
        IEnumerable<double> shape, CancellationToken token)
    {
        const int limit = 200000;
        var values = new List<double>();
        foreach (var value in shape)
        {
            if ((values.Count & 1023) == 0) token.ThrowIfCancellationRequested();
            if (values.Count == limit)
            {
                LastDiagnostic = FormattableString.Invariant($"key suppressed: more than {limit} shape values");
                return null;
            }
            values.Add(value);
        }
        LastDiagnostic = FormattableString.Invariant($"key: {values.Count} shape values");
        return new(context.ResolvedSrs, context.PlacementOrigin, context.UseAbsoluteCoordinates,
            tolerance, policy, values.ToArray());
    }

    internal void Invalidate(string reason) => LastDiagnostic = $"not stored: {reason}";

    internal bool TryCopy(Key key, double z, OsmGeometryProcessor processor,
        GH_Structure<IGH_GeometricGoo> tree, CancellationToken token)
    {
        lock (_sync)
        {
            if (_key is null || _key.Srs != key.Srs || _key.Origin != key.Origin ||
                _key.Absolute != key.Absolute || _key.Tolerance != key.Tolerance || _key.Policy != key.Policy ||
                !_key.Shape.AsSpan().SequenceEqual(key.Shape))
            {
                LastDiagnostic = _key is null ? "empty" : "no matching stored plan";
                return false;
            }

            processor.AccountReusedLayer(_coordinates);
            processor.AccountRecovery(_roadBlocks, _roadTiledGroups, _unionRetries);
            for (int i = 0; i < _surfaces.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var copy = _surfaces[i].DuplicateBrep();
                if (z != _z && !copy.Translate(0, 0, z - _z))
                    throw new InvalidOperationException("The OSM surface could not be moved to the current terrain elevation.");
                tree.Append(new GH_Brep(copy), new GH_Path(i));
            }
            LastDiagnostic = FormattableString.Invariant($"reused {_surfaces.Length} surface(s)");
            return true;
        }
    }

    internal void Store(Key key, double z, long coordinates, GH_Structure<IGH_GeometricGoo> tree,
        int roadBlocks, int roadTiledGroups, int unionRetries, CancellationToken token)
    {
        // Only complete plans with one surface per consecutive branch are eligible.
        if (tree.DataCount is 0 or > 4096 || tree.DataCount != tree.PathCount)
        {
            LastDiagnostic = FormattableString.Invariant($"not stored: {tree.DataCount} item(s) on {tree.PathCount} branch(es)");
            return;
        }
        var surfaces = tree.AllData(true).Cast<GH_Brep>().Select(b => b.Value).ToArray();
        var memory = surfaces.Sum(b => (long)b.MemoryEstimate());
        if (memory > MaximumCachedBrepMemory)
        {
            LastDiagnostic = FormattableString.Invariant($"not stored: Brep memory {memory / 1048576.0:0.0} MiB exceeds the {MaximumCachedBrepMemory / 1048576} MiB budget");
            return;
        }

        var copies = new List<Brep>(surfaces.Length);
        try
        {
            foreach (var surface in surfaces)
            {
                token.ThrowIfCancellationRequested();
                copies.Add(surface.DuplicateBrep());
            }
            lock (_sync)
            {
                token.ThrowIfCancellationRequested();
                foreach (var surface in _surfaces) surface.Dispose();
                _surfaces = copies.ToArray();
                copies.Clear();
                _key = key;
                _coordinates = coordinates;
                _z = z;
                _roadBlocks = roadBlocks;
                _roadTiledGroups = roadTiledGroups;
                _unionRetries = unionRetries;
                LastDiagnostic = FormattableString.Invariant($"stored {_surfaces.Length} surface(s), {memory / 1048576.0:0.0} MiB");
            }
        }
        finally
        {
            foreach (var copy in copies) copy.Dispose();
        }
    }
}
