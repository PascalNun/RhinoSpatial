using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;
using RhinoSpatial.Core;

namespace RhinoSpatial
{
    internal sealed record OsmMetadataRecord(int OutputIndex, GH_Path Path, int ItemOrdinal,
        IReadOnlyList<KeyValuePair<string, string>> Values);

    /// <summary>Curated OSM provenance shared by geometry user strings and GH text.</summary>
    internal static class RhinoSpatialOsmMetadata
    {
        internal const string KeyPrefix = "RhinoSpatial.OSM.";

        public static IReadOnlyList<OsmMetadataRecord> CreateRecords(OsmDataSet dataSet,
            GH_Structure<GH_Brep> buildings, GH_Structure<IGH_GeometricGoo> roads,
            GH_Structure<IGH_GeometricGoo> water, GH_Structure<IGH_GeometricGoo> green,
            GH_Structure<IGH_GeometricGoo> rail, GH_Structure<GH_Curve> planCurves)
        {
            var records = new List<OsmMetadataRecord>();
            void AddTree<T>(int outputIndex, GH_Structure<T> tree,
                Func<GH_Path, int, IReadOnlyList<KeyValuePair<string, string>>> values) where T : IGH_GeometricGoo
            {
                for (var branch = 0; branch < tree.PathCount; branch++)
                {
                    var path = tree.Paths[branch];
                    var items = tree.Branches[branch];
                    for (var item = 0; item < items.Count; item++)
                        records.Add(new OsmMetadataRecord(outputIndex, new GH_Path(path), item, values(path, item)));
                }
            }

            AddTree(0, buildings, (path, _) => AreaValues(dataSet.Buildings, "building", path, false, "source-feature"));
            AddTree(1, roads, (path, _) => RegionValues("road", path));
            AddTree(2, water, (path, _) => RegionValues("water", path));
            AddTree(3, green, (path, _) => AreaValues(dataSet.GreenAreas, "green", path, false, "source-feature"));
            AddTree(4, rail, (path, _) => LineValues(dataSet.Rails, "rail", path, false, "source-feature"));
            AddTree(6, planCurves, (path, _) => PlanValues(dataSet, path));
            return records;
        }

        public static GH_Structure<GH_String> BuildAttributeTree(IReadOnlyList<OsmMetadataRecord> records)
        {
            var tree = new GH_Structure<GH_String>();
            foreach (var record in records)
            {
                var path = new GH_Path(record.Path).PrependElement(record.OutputIndex).AppendElement(record.ItemOrdinal);
                foreach (var value in record.Values.OrderBy(value => value.Key, StringComparer.Ordinal))
                    tree.Append(new GH_String($"{value.Key}={value.Value}"), path);
            }
            return tree;
        }

        /// <summary>Attach after unit conversion, when the final geometry copies exist.</summary>
        public static void Attach(IReadOnlyList<OsmMetadataRecord> records,
            GH_Structure<GH_Brep> buildings, GH_Structure<IGH_GeometricGoo> roads,
            GH_Structure<IGH_GeometricGoo> water, GH_Structure<IGH_GeometricGoo> green,
            GH_Structure<IGH_GeometricGoo> rail, GH_Structure<GH_Curve> planCurves)
        {
            AttachTree(0, buildings, records);
            AttachTree(1, roads, records);
            AttachTree(2, water, records);
            AttachTree(3, green, records);
            AttachTree(4, rail, records);
            AttachTree(6, planCurves, records);
        }

        private static void AttachTree<T>(int outputIndex, GH_Structure<T> tree,
            IReadOnlyList<OsmMetadataRecord> records) where T : IGH_GeometricGoo
        {
            var branches = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < tree.PathCount; i++) branches[PathKey(tree.Paths[i])] = i;
            foreach (var record in records)
            {
                if (record.OutputIndex != outputIndex) continue;
                if (!branches.TryGetValue(PathKey(record.Path), out var branch) ||
                    record.ItemOrdinal < 0 || record.ItemOrdinal >= tree.Branches[branch].Count)
                    throw new InvalidOperationException("OSM metadata no longer matches its geometry branch.");
                var geometry = GeometryOf(tree.Branches[branch][record.ItemOrdinal]);
                if (geometry is null)
                    throw new InvalidOperationException("OSM metadata requires a Brep or curve geometry output.");
                foreach (var value in record.Values)
                    if (!geometry.SetUserString(KeyPrefix + value.Key, value.Value))
                        throw new InvalidOperationException($"OSM metadata '{value.Key}' could not be attached to the geometry.");
            }
        }

        private static GeometryBase? GeometryOf<T>(T item) where T : IGH_GeometricGoo => item switch
        {
            GH_Brep brep => brep.Value,
            GH_Curve curve => curve.Value,
            _ => null
        };

        private static IReadOnlyList<KeyValuePair<string, string>> PlanValues(OsmDataSet dataSet, GH_Path path)
        {
            if (path.Indices.Length < 2) return RegionValues("unknown", path);
            return path.Indices[0] switch
            {
                0 => AreaValues(dataSet.Buildings, "building", path, true, "source-boundary"),
                1 => LineValues(dataSet.Roads, "road", path, true, "source-centerline"),
                2 => AreaValues(dataSet.WaterAreas, "water", path, true, "source-boundary"),
                3 => AreaValues(dataSet.GreenAreas, "green", path, true, "source-boundary"),
                4 => LineValues(dataSet.Rails, "rail", path, true, "source-centerline"),
                _ => RegionValues("unknown", path)
            };
        }

        private static IReadOnlyList<KeyValuePair<string, string>> AreaValues(
            IReadOnlyList<OsmAreaFeature> features, string category, GH_Path path, bool planPath, string role)
        {
            var index = FeatureIndex(path, planPath);
            if (index < 0 || index >= features.Count) return RegionValues(category, path);
            var feature = features[index];
            var merged = feature.SourceType == "tile-stitched";
            var values = BaseValues(category, feature.SourceType, feature.Id,
                merged ? "merged-stitched" : role, includeProviderId: !merged);
            if (category == "building")
            {
                values["Height"] = Format(RhinoSpatialOsmOutputBuilder.ResolveBuildingHeight(feature.Tags));
                var minimum = RhinoSpatialOsmOutputBuilder.ResolveBuildingMinHeight(feature.Tags);
                if (minimum > 0) values["MinHeight"] = Format(minimum);
            }
            AddTags(values, feature.Tags);
            return values.ToArray();
        }

        private static IReadOnlyList<KeyValuePair<string, string>> LineValues(
            IReadOnlyList<OsmLinearFeature> features, string category, GH_Path path, bool planPath, string role)
        {
            var index = FeatureIndex(path, planPath);
            if (index < 0 || index >= features.Count) return RegionValues(category, path);
            var feature = features[index];
            var values = BaseValues(category, feature.SourceType, feature.Id, role);
            if (category == "road") values["Width"] = Format(RhinoSpatialOsmOutputBuilder.ResolveRoadWidth(feature.Tags));
            AddTags(values, feature.Tags);
            return values.ToArray();
        }

        private static SortedDictionary<string, string> BaseValues(string category, string sourceType, long providerId,
            string role, bool includeProviderId = true)
        {
            var values = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["Category"] = category,
                ["SourceType"] = sourceType,
                ["GeometryRole"] = role
            };
            if (includeProviderId)
                values["ProviderId"] = providerId.ToString(CultureInfo.InvariantCulture);
            return values;
        }

        private static IReadOnlyList<KeyValuePair<string, string>> RegionValues(string category, GH_Path path)
        {
            var values = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["Category"] = category,
                ["GeometryRole"] = "merged-region"
            };
            if (path.Indices.Length > 0)
                values["RegionIndex"] = path.Indices[0].ToString(CultureInfo.InvariantCulture);
            return values.ToArray();
        }

        private static int FeatureIndex(GH_Path path, bool planPath)
        {
            var index = planPath ? 1 : 0;
            return path.Indices.Length > index ? path.Indices[index] : -1;
        }

        private static void AddTags(SortedDictionary<string, string> values, IReadOnlyDictionary<string, string?> tags)
        {
            AddTag(values, tags, "highway", "Highway");
            AddTag(values, tags, "railway", "Railway");
            AddTag(values, tags, "natural", "Natural");
            AddTag(values, tags, "water", "Water");
            AddTag(values, tags, "landuse", "Landuse");
            AddTag(values, tags, "leisure", "Leisure");
            AddTag(values, tags, "building:levels", "BuildingLevels");
            AddTag(values, tags, "roof:levels", "RoofLevels");
            AddTag(values, tags, "lanes", "Lanes");
        }

        private static void AddTag(SortedDictionary<string, string> values, IReadOnlyDictionary<string, string?> tags,
            string sourceKey, string targetKey)
        {
            if (tags.TryGetValue(sourceKey, out var value) && !string.IsNullOrWhiteSpace(value))
                values[targetKey] = value;
        }

        private static string Format(double value) => value.ToString("R", CultureInfo.InvariantCulture);
        private static string PathKey(GH_Path path) => string.Join(";", path.Indices);
    }
}
