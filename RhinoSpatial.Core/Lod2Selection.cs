namespace RhinoSpatial.Core;

// Indices belong to one building. Separate solids can legitimately share the same wall.
public sealed record Lod2Part(int Index, string Id, bool IsSolid, int UnresolvedReferences = 0)
{
    internal static readonly Lod2Part Unspecified = new(0, "", false);
}

public static class Lod2Selection
{
    public static List<Lod2Building> Select(IEnumerable<Lod2Building> buildings, BoundingBox2D bounds)
    {
        var selected = new List<Lod2Building>();
        foreach (var building in buildings)
        {
            var surfaces = SelectParts(building.Surfaces, bounds);
            if (surfaces.Count > 0) selected.Add(building with { Surfaces = surfaces });
        }
        return selected;
    }

    internal static List<SurfacePolygon3D> SelectParts(List<SurfacePolygon3D> surfaces, BoundingBox2D? bounds)
    {
        if (bounds is null || surfaces.Count == 0) return surfaces;

        // Test the whole part, including a selection inside a perimeter of vertical walls.
        var selected = new HashSet<int>();
        foreach (var group in surfaces.GroupBy(s => s.Part.Index))
        {
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            foreach (var face in group)
            {
                foreach (var point in face.OuterPoints)
                {
                    minX = Math.Min(minX, point.X);
                    minY = Math.Min(minY, point.Y);
                    maxX = Math.Max(maxX, point.X);
                    maxY = Math.Max(maxY, point.Y);
                }
                if (minX <= bounds.MaxX && maxX >= bounds.MinX && minY <= bounds.MaxY && maxY >= bounds.MinY)
                {
                    selected.Add(group.Key);
                    break;
                }
            }
        }
        return surfaces.Where(s => selected.Contains(s.Part.Index)).ToList();
    }
}
