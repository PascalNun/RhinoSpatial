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

    internal static Key? Describe(SpatialContext2D context, double tolerance, OsmGeometryPolicy policy,
        IEnumerable<double> shape, CancellationToken token)
    {
        const int limit = 200000;
        var values = new List<double>();
        foreach (var value in shape)
        {
            if ((values.Count & 1023) == 0) token.ThrowIfCancellationRequested();
            if (values.Count == limit) return null;
            values.Add(value);
        }
        return new(context.ResolvedSrs, context.PlacementOrigin, context.UseAbsoluteCoordinates,
            tolerance, policy, values.ToArray());
    }

    internal bool TryCopy(Key key, double z, OsmGeometryProcessor processor,
        GH_Structure<IGH_GeometricGoo> tree, CancellationToken token)
    {
        lock (_sync)
        {
            if (_key is null || _key.Srs != key.Srs || _key.Origin != key.Origin ||
                _key.Absolute != key.Absolute || _key.Tolerance != key.Tolerance || _key.Policy != key.Policy ||
                !_key.Shape.AsSpan().SequenceEqual(key.Shape)) return false;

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
            return true;
        }
    }

    internal void Store(Key key, double z, long coordinates, GH_Structure<IGH_GeometricGoo> tree,
        int roadBlocks, int roadTiledGroups, int unionRetries, CancellationToken token)
    {
        // Only complete plans with one surface per consecutive branch are eligible.
        if (tree.DataCount is 0 or > 4096 || tree.DataCount != tree.PathCount) return;
        var surfaces = tree.AllData(true).Cast<GH_Brep>().Select(b => b.Value).ToArray();
        if (surfaces.Sum(b => (long)b.MemoryEstimate()) > 32L * 1024 * 1024) return;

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
            }
        }
        finally
        {
            foreach (var copy in copies) copy.Dispose();
        }
    }
}
