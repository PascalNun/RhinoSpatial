using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using System.Xml;

namespace RhinoSpatial.Core
{
    public record CityGmlSourceMetadata(string SrsName, BoundingBox2D? BoundingBox);

    public static class Lod2GmlReader
    {
        public static bool IsCityGmlDocument(Stream stream)
        {
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            reader.MoveToContent();
            return reader.LocalName == "CityModel" && reader.NamespaceURI.StartsWith("http://www.opengis.net/citygml", StringComparison.Ordinal);
        }

        public static List<Lod2Building> ReadBuildings(string gmlText, string sourceLayerName)
        {
            return ReadBuildings(gmlText, sourceLayerName, null);
        }

        public static List<Lod2Building> ReadBuildings(string gmlText, string sourceLayerName, BoundingBox2D? filterBounds)
        {
            var document = XDocument.Parse(gmlText);
            var root = document.Root;

            if (root is null)
            {
                throw new InvalidOperationException("The XML response is empty.");
            }

            if (IsExceptionReport(root))
            {
                throw new InvalidOperationException(ReadExceptionMessage(root));
            }

            var buildings = new List<Lod2Building>();

            var features = string.Equals(root.Name.LocalName, "FeatureCollection", StringComparison.OrdinalIgnoreCase)
                ? root.Elements().Where(IsFeatureMemberElement).Select(m => m.Elements().FirstOrDefault()).OfType<XElement>()
                : EnumerateCityGmlBuildingElements(root);

            foreach (var featureElement in features)
            {
                if (!FeatureElementIntersectsBounds(featureElement, filterBounds))
                {
                    continue;
                }

                var building = ReadBuilding(featureElement, sourceLayerName, filterBounds);
                if (building.Surfaces.Count == 0)
                {
                    continue;
                }

                buildings.Add(building);
            }

            return buildings;
        }

        private static bool FeatureElementIntersectsBounds(XElement featureElement, BoundingBox2D? filterBounds)
        {
            if (filterBounds is null)
            {
                return true;
            }

            var featureBounds = ReadElementBoundingBox(featureElement);
            return featureBounds is null || DoBoundingBoxesIntersect(featureBounds, filterBounds);
        }

        public static string ReadSourceSrsName(string gmlText)
        {
            var document = XDocument.Parse(gmlText);
            var root = document.Root;

            if (root is null)
            {
                return string.Empty;
            }

            return root
                .DescendantsAndSelf()
                .Select(element => element
                    .Attributes()
                    .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "srsName", StringComparison.OrdinalIgnoreCase))
                    ?.Value
                    ?.Trim() ?? string.Empty)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
        }

        public static CityGmlSourceMetadata ReadSourceMetadata(Stream stream)
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                IgnoreComments = true,
                IgnoreWhitespace = true
            };

            using var reader = XmlReader.Create(stream, settings);
            var srsName = string.Empty;
            BoundingBox2D? sourceBoundingBox = null;

            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(srsName))
                {
                    srsName = ReadSrsNameAttribute(reader);
                }

                if (sourceBoundingBox is null &&
                    string.Equals(reader.LocalName, "Envelope", StringComparison.OrdinalIgnoreCase))
                {
                    var envelopeSrsName = ReadSrsNameAttribute(reader);
                    if (!string.IsNullOrWhiteSpace(envelopeSrsName))
                    {
                        srsName = envelopeSrsName;
                    }

                    if (TryReadEnvelopeFromReader(reader, string.IsNullOrWhiteSpace(envelopeSrsName) ? srsName : envelopeSrsName, out var bounds))
                    {
                        sourceBoundingBox = bounds;
                    }
                }

                if (!string.IsNullOrWhiteSpace(srsName) && sourceBoundingBox is not null)
                {
                    break;
                }
            }

            return new CityGmlSourceMetadata(srsName, sourceBoundingBox);
        }

        public static BoundingBox2D? ReadSourceBoundingBox(string gmlText)
        {
            var document = XDocument.Parse(gmlText);
            var root = document.Root;

            if (root is null)
            {
                return null;
            }

            var envelopeElement = root
                .DescendantsAndSelf()
                .FirstOrDefault(element => string.Equals(element.Name.LocalName, "Envelope", StringComparison.OrdinalIgnoreCase));

            if (envelopeElement is null)
            {
                return null;
            }

            var srsName = FindSrsName(envelopeElement);
            var lowerCorner = envelopeElement
                .Elements()
                .FirstOrDefault(element => string.Equals(element.Name.LocalName, "lowerCorner", StringComparison.OrdinalIgnoreCase));
            var upperCorner = envelopeElement
                .Elements()
                .FirstOrDefault(element => string.Equals(element.Name.LocalName, "upperCorner", StringComparison.OrdinalIgnoreCase));

            if (lowerCorner is null || upperCorner is null ||
                !TryReadEnvelopeCorner(lowerCorner.Value, srsName, out var lower) ||
                !TryReadEnvelopeCorner(upperCorner.Value, srsName, out var upper))
            {
                return null;
            }

            return new BoundingBox2D(
                Math.Min(lower.X, upper.X),
                Math.Min(lower.Y, upper.Y),
                Math.Max(lower.X, upper.X),
                Math.Max(lower.Y, upper.Y));
        }

        private static string ReadSrsNameAttribute(XmlReader reader)
        {
            for (var attributeIndex = 0; attributeIndex < reader.AttributeCount; attributeIndex++)
            {
                reader.MoveToAttribute(attributeIndex);
                if (string.Equals(reader.LocalName, "srsName", StringComparison.OrdinalIgnoreCase))
                {
                    var value = reader.Value?.Trim() ?? string.Empty;
                    reader.MoveToElement();
                    return value;
                }
            }

            reader.MoveToElement();
            return string.Empty;
        }

        private static bool TryReadEnvelopeFromReader(XmlReader reader, string srsName, out BoundingBox2D bounds)
        {
            bounds = new BoundingBox2D(0.0, 0.0, 0.0, 0.0);
            if (XNode.ReadFrom(reader) is not XElement envelopeElement)
            {
                return false;
            }

            var lowerCornerText = envelopeElement
                .Elements()
                .FirstOrDefault(element => string.Equals(element.Name.LocalName, "lowerCorner", StringComparison.OrdinalIgnoreCase))
                ?.Value;
            var upperCornerText = envelopeElement
                .Elements()
                .FirstOrDefault(element => string.Equals(element.Name.LocalName, "upperCorner", StringComparison.OrdinalIgnoreCase))
                ?.Value;

            if (string.IsNullOrWhiteSpace(lowerCornerText) ||
                string.IsNullOrWhiteSpace(upperCornerText) ||
                !TryReadEnvelopeCorner(lowerCornerText, srsName, out var lower) ||
                !TryReadEnvelopeCorner(upperCornerText, srsName, out var upper))
            {
                return false;
            }

            bounds = new BoundingBox2D(
                Math.Min(lower.X, upper.X),
                Math.Min(lower.Y, upper.Y),
                Math.Max(lower.X, upper.X),
                Math.Max(lower.Y, upper.Y));
            return true;
        }

        private static BoundingBox2D? ReadElementBoundingBox(XElement element)
        {
            // The first nested part's envelope may exclude the rest of the building.
            var envelopeElement = element.Elements().Where(e => e.Name.LocalName == "boundedBy")
                .SelectMany(e => e.Elements()).FirstOrDefault(e => e.Name.LocalName == "Envelope");

            if (envelopeElement is not null)
            {
                var srsName = FindSrsName(envelopeElement);
                var lowerCorner = envelopeElement
                    .Elements()
                    .FirstOrDefault(candidate => string.Equals(candidate.Name.LocalName, "lowerCorner", StringComparison.OrdinalIgnoreCase));
                var upperCorner = envelopeElement
                    .Elements()
                    .FirstOrDefault(candidate => string.Equals(candidate.Name.LocalName, "upperCorner", StringComparison.OrdinalIgnoreCase));

                if (lowerCorner is not null &&
                    upperCorner is not null &&
                    TryReadEnvelopeCorner(lowerCorner.Value, srsName, out var lower) &&
                    TryReadEnvelopeCorner(upperCorner.Value, srsName, out var upper))
                {
                    return new BoundingBox2D(
                        Math.Min(lower.X, upper.X),
                        Math.Min(lower.Y, upper.Y),
                        Math.Max(lower.X, upper.X),
                        Math.Max(lower.Y, upper.Y));
                }
            }

            BoundingBox2D? bounds = null;

            foreach (var posListElement in element
                         .Descendants()
                         .Where(candidate => string.Equals(candidate.Name.LocalName, "posList", StringComparison.OrdinalIgnoreCase)))
            {
                var srsName = FindSrsName(posListElement);
                var rawValues = posListElement.Value.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                var dimension = GetCoordinateDimension(posListElement, srsName, rawValues);
                bounds = AccumulateCoordinateBounds(bounds, rawValues, dimension, srsName);
            }

            foreach (var posElement in element
                         .Descendants()
                         .Where(candidate => string.Equals(candidate.Name.LocalName, "pos", StringComparison.OrdinalIgnoreCase)))
            {
                var srsName = FindSrsName(posElement);
                var rawValues = posElement.Value.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                bounds = AccumulateCoordinateBounds(bounds, rawValues, rawValues.Length >= 3 ? 3 : 2, srsName);
            }

            return bounds;
        }

        private static BoundingBox2D? AccumulateCoordinateBounds(BoundingBox2D? bounds, IReadOnlyList<string> rawValues, int dimension, string srsName)
        {
            for (int valueIndex = 0; valueIndex + 1 < rawValues.Count; valueIndex += dimension)
            {
                if (!double.TryParse(rawValues[valueIndex], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var firstValue) ||
                    !double.TryParse(rawValues[valueIndex + 1], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var secondValue))
                {
                    continue;
                }

                var point = CreateCoordinate(firstValue, secondValue, 0.0, srsName);
                bounds = bounds is null
                    ? new BoundingBox2D(point.X, point.Y, point.X, point.Y)
                    : new BoundingBox2D(
                        Math.Min(bounds.MinX, point.X),
                        Math.Min(bounds.MinY, point.Y),
                        Math.Max(bounds.MaxX, point.X),
                        Math.Max(bounds.MaxY, point.Y));
            }

            return bounds;
        }

        private static bool DoBoundingBoxesIntersect(BoundingBox2D left, BoundingBox2D? right)
        {
            return right is null ||
                   left.MinX <= right.MaxX &&
                   left.MaxX >= right.MinX &&
                   left.MinY <= right.MaxY &&
                   left.MaxY >= right.MinY;
        }

        private static bool TryReadEnvelopeCorner(string text, string srsName, out Coordinate3D corner)
        {
            corner = new Coordinate3D(0.0, 0.0, 0.0);

            var rawValues = text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (rawValues.Length < 2)
            {
                return false;
            }

            if (!double.TryParse(rawValues[0], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var firstValue) ||
                !double.TryParse(rawValues[1], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var secondValue))
            {
                return false;
            }

            var thirdValue = 0.0;
            if (rawValues.Length >= 3)
            {
                double.TryParse(rawValues[2], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out thirdValue);
            }

            corner = CreateCoordinate(firstValue, secondValue, thirdValue, srsName);
            return true;
        }

        private static IEnumerable<XElement> EnumerateCityGmlBuildingElements(XElement root)
        {
            var buildingElements = root
                .DescendantsAndSelf()
                .Where(element => string.Equals(element.Name.LocalName, "Building", StringComparison.OrdinalIgnoreCase))
                .Where(element => !element.Ancestors().Any(ancestor => string.Equals(ancestor.Name.LocalName, "Building", StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (buildingElements.Count > 0)
            {
                return buildingElements;
            }

            return root
                .DescendantsAndSelf()
                .Where(element => string.Equals(element.Name.LocalName, "BuildingPart", StringComparison.OrdinalIgnoreCase))
                .Where(element => !element.Ancestors().Any(ancestor => string.Equals(ancestor.Name.LocalName, "BuildingPart", StringComparison.OrdinalIgnoreCase)));
        }

        private static Lod2Building ReadBuilding(XElement featureElement, string sourceLayerName, BoundingBox2D? bounds)
        {
            var featureId = featureElement.Attributes()
                .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "id", StringComparison.OrdinalIgnoreCase))
                ?.Value ?? string.Empty;

            var attributes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            TryAddAttribute(attributes, "Identifier", featureElement.Descendants().FirstOrDefault(element => string.Equals(element.Name.LocalName, "identifier", StringComparison.OrdinalIgnoreCase))?.Value);
            TryAddAttribute(attributes, "LocalId", featureElement.Descendants().FirstOrDefault(element => string.Equals(element.Name.LocalName, "localId", StringComparison.OrdinalIgnoreCase))?.Value);
            TryAddAttribute(attributes, "HeightAboveGround", ReadHeightAboveGround(featureElement));

            var surfaces = ReadSurfaces(featureElement, out var unassignedReferences);
            return new Lod2Building(
                Id: featureId,
                SourceLayerName: sourceLayerName,
                Surfaces: Lod2Selection.SelectParts(surfaces, bounds),
                Attributes: attributes) { UnassignedReferences = unassignedReferences };
        }

        private static List<SurfacePolygon3D> ReadSurfaces(XElement featureElement, out int unassignedReferences)
        {
            unassignedReferences = 0;
            var surfaces = new List<SurfacePolygon3D>();

            var lod2GeometryContainers = featureElement
                .Descendants()
                .Where(element => string.Equals(element.Name.LocalName, "geometryMultiSurface", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (lod2GeometryContainers.Count == 0)
            {
                lod2GeometryContainers = featureElement
                    .Descendants()
                    .Where(element => string.Equals(element.Name.LocalName, "geometry3DLoD2", StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            if (lod2GeometryContainers.Count == 0)
            {
                lod2GeometryContainers = new List<XElement> { featureElement };
            }

            var polygons = lod2GeometryContainers.SelectMany(EnumerateSupportedPolygonElements)
                .Distinct().ToDictionary(p => p, ReadSurface);
            var byId = new Dictionary<string, XElement?>(StringComparer.Ordinal);
            foreach (var polygon in polygons.Keys)
            {
                var id = ElementId(polygon);
                if (id.Length > 0 && !byId.TryAdd(id, polygon)) byId[id] = null;
            }

            // Resolve only direct polygon references inside this feature. A shared
            // polygon belongs once to each owning shell, never an extra loose face.
            var assigned = new HashSet<XElement>();
            int index = 0;
            foreach (var solid in featureElement.Descendants().Where(e => e.Name.LocalName == "Solid"))
            {
                var members = new List<(XElement Polygon, int Shell)>();
                int missing = 0, interiorIndex = 0;
                foreach (var shell in solid.Elements().Where(e => e.Name.LocalName is "exterior" or "interior"))
                {
                    int shellIndex = shell.Name.LocalName == "exterior" ? 0 : ++interiorIndex;
                    foreach (var polygon in EnumerateSupportedPolygonElements(shell))
                        if (polygons.ContainsKey(polygon)) members.Add((polygon, shellIndex));

                    foreach (var member in shell.Descendants().Where(e => e.Name.LocalName == "surfaceMember"))
                    {
                        var href = member.Attribute(XName.Get("href", "http://www.w3.org/1999/xlink"))?.Value;
                        if (href is null) continue;
                        if (href.StartsWith('#') && byId.TryGetValue(href[1..], out var polygon) && polygon is not null)
                            members.Add((polygon, shellIndex));
                        else
                            missing++;
                    }
                }
                var owner = PartOwner(solid, featureElement);
                var id = ElementId(solid);
                if (!members.Any(m => polygons[m.Polygon].OuterPoints.Count >= 4))
                {
                    unassignedReferences += missing;
                    continue;
                }

                var part = new Lod2Part(index++, id.Length > 0 ? id : ElementId(owner), true, missing);
                foreach (var (polygon, shellIndex) in members.Distinct())
                {
                    assigned.Add(polygon);
                    var face = polygons[polygon];
                    if (face.OuterPoints.Count >= 4)
                        surfaces.Add(face with { Part = part, ShellIndex = shellIndex });
                }
            }

            var looseParts = new Dictionary<XElement, Lod2Part>();
            foreach (var (polygon, face) in polygons)
            {
                if (assigned.Contains(polygon) || face.OuterPoints.Count < 4) continue;
                var owner = PartOwner(polygon, featureElement);
                if (!looseParts.TryGetValue(owner, out var part))
                    looseParts[owner] = part = new Lod2Part(index++, ElementId(owner), false);
                surfaces.Add(face with { Part = part });
            }
            return surfaces;
        }

        private static XElement PartOwner(XElement element, XElement feature) =>
            element.Ancestors().FirstOrDefault(e => e.Name.LocalName == "BuildingPart") ?? feature;

        private static string ElementId(XElement element) =>
            element.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value ?? string.Empty;

        private static IEnumerable<XElement> EnumerateSupportedPolygonElements(XElement container)
        {
            foreach (var element in container.Descendants())
            {
                if (!IsSupportedPolygonElement(element))
                {
                    continue;
                }

                if (string.Equals(element.Name.LocalName, "Surface", StringComparison.OrdinalIgnoreCase) &&
                    ContainsNestedPolygonGeometry(element))
                {
                    continue;
                }

                yield return element;
            }
        }

        private static SurfacePolygon3D ReadSurface(XElement polygonElement)
        {
            var outerRingElement = polygonElement
                .Descendants()
                .FirstOrDefault(element =>
                    string.Equals(element.Name.LocalName, "exterior", StringComparison.OrdinalIgnoreCase))
                ?.Descendants()
                .FirstOrDefault(element => string.Equals(element.Name.LocalName, "LinearRing", StringComparison.OrdinalIgnoreCase));

            var innerRingElements = polygonElement
                .Descendants()
                .Where(element => string.Equals(element.Name.LocalName, "interior", StringComparison.OrdinalIgnoreCase))
                .SelectMany(element => element.Descendants()
                    .Where(candidate => string.Equals(candidate.Name.LocalName, "LinearRing", StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (outerRingElement is null)
            {
                var allLinearRings = polygonElement
                    .Descendants()
                    .Where(element => string.Equals(element.Name.LocalName, "LinearRing", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                outerRingElement = allLinearRings.FirstOrDefault();
                innerRingElements = allLinearRings.Skip(1).ToList();
            }

            if (outerRingElement is null)
            {
                return new SurfacePolygon3D(new List<Coordinate3D>(), new List<List<Coordinate3D>>());
            }

            var outerPoints = ReadRing(outerRingElement);
            var innerRings = innerRingElements
                .Select(ReadRing)
                .Where(points => points.Count >= 4)
                .ToList();

            return new SurfacePolygon3D(outerPoints, innerRings);
        }

        private static List<Coordinate3D> ReadRing(XElement linearRingElement)
        {
            var srsName = FindSrsName(linearRingElement);
            var posListElement = linearRingElement
                .Elements()
                .FirstOrDefault(element => string.Equals(element.Name.LocalName, "posList", StringComparison.OrdinalIgnoreCase));

            if (posListElement is not null)
            {
                return ReadRingFromPosList(posListElement, srsName);
            }

            var posElements = linearRingElement
                .Elements()
                .Where(element => string.Equals(element.Name.LocalName, "pos", StringComparison.OrdinalIgnoreCase))
                .ToList();

            return ReadRingFromPosElements(posElements, srsName);
        }

        private static List<Coordinate3D> ReadRingFromPosList(XElement posListElement, string srsName)
        {
            var rawValues = posListElement.Value.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var dimension = GetCoordinateDimension(posListElement, srsName, rawValues);
            return ReadCoordinates(rawValues, dimension, srsName);
        }

        private static List<Coordinate3D> ReadRingFromPosElements(List<XElement> posElements, string srsName)
        {
            var points = new List<Coordinate3D>();

            foreach (var posElement in posElements)
            {
                var rawValues = posElement.Value.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (rawValues.Length < 2)
                {
                    continue;
                }

                if (!double.TryParse(rawValues[0], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var firstValue) ||
                    !double.TryParse(rawValues[1], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var secondValue))
                {
                    continue;
                }

                var thirdValue = 0.0;
                if (rawValues.Length >= 3)
                {
                    double.TryParse(rawValues[2], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out thirdValue);
                }

                points.Add(CreateCoordinate(firstValue, secondValue, thirdValue, srsName));
            }

            return points;
        }

        private static Coordinate3D CreateCoordinate(double firstValue, double secondValue, double thirdValue, string srsName)
        {
            if (ShouldSwapAxisOrder(firstValue, secondValue, srsName))
            {
                return new Coordinate3D(secondValue, firstValue, thirdValue);
            }

            return new Coordinate3D(firstValue, secondValue, thirdValue);
        }

        private static bool ShouldSwapAxisOrder(double firstValue, double secondValue, string srsName)
        {
            if (!string.IsNullOrWhiteSpace(srsName) &&
                !SpatialReferenceIdentifier.IsCrs84(srsName) &&
                (SpatialReferenceTransform.NormalizeSrs(srsName) is "EPSG:4979" or "EPSG:4326" or "EPSG:4258" or "EPSG:7423" or "EPSG:4283" or "EPSG:7844"))
            {
                var firstLooksLikeLatitude = Math.Abs(firstValue) <= 90;
                var secondLooksLikeLatitude = Math.Abs(secondValue) <= 90;
                var firstLooksLikeLongitude = Math.Abs(firstValue) <= 180;
                var secondLooksLikeLongitude = Math.Abs(secondValue) <= 180;

                if (firstLooksLikeLatitude && secondLooksLikeLongitude && !secondLooksLikeLatitude)
                {
                    return true;
                }

                if (firstLooksLikeLongitude && !firstLooksLikeLatitude && secondLooksLikeLatitude)
                {
                    return false;
                }

                if (firstLooksLikeLatitude && secondLooksLikeLatitude)
                {
                    return Math.Abs(firstValue) > Math.Abs(secondValue);
                }
            }

            if (!string.IsNullOrWhiteSpace(srsName) &&
                srsName.Contains("EPSG", StringComparison.OrdinalIgnoreCase) &&
                Math.Abs(firstValue) >= 1_000_000 &&
                Math.Abs(secondValue) < 1_000_000)
            {
                return true;
            }

            return false;
        }

        private static int GetCoordinateDimension(XElement posListElement, string srsName, IReadOnlyList<string> rawValues)
        {
            var srsDimensionValue = posListElement
                .AncestorsAndSelf()
                .Select(element => element
                    .Attributes()
                    .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "srsDimension", StringComparison.OrdinalIgnoreCase))
                    ?.Value)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

            if (int.TryParse(srsDimensionValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedDimension) &&
                parsedDimension >= 2)
            {
                return parsedDimension;
            }

            var twoDimensionalCandidate = EvaluateCoordinateDimension(rawValues, 2, srsName);
            var threeDimensionalCandidate = EvaluateCoordinateDimension(rawValues, 3, srsName);

            if (!threeDimensionalCandidate.IsValid)
            {
                return 2;
            }

            if (!twoDimensionalCandidate.IsValid)
            {
                return 3;
            }

            if (CoordinateReferenceSystemImpliesThreeDimensions(srsName))
            {
                return 3;
            }

            if (LooksLikeProjectedThreeDimensionalPositionList(rawValues) &&
                ThreeDimensionalCandidateIsClearlyBetter(threeDimensionalCandidate, twoDimensionalCandidate))
            {
                return 3;
            }

            return 2;
        }

        private static List<Coordinate3D> ReadCoordinates(IReadOnlyList<string> rawValues, int dimension, string srsName)
        {
            var points = new List<Coordinate3D>();

            for (int valueIndex = 0; valueIndex + 1 < rawValues.Count; valueIndex += dimension)
            {
                if (!double.TryParse(rawValues[valueIndex], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var firstValue) ||
                    !double.TryParse(rawValues[valueIndex + 1], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var secondValue))
                {
                    continue;
                }

                var thirdValue = 0.0;
                if (dimension >= 3 && valueIndex + 2 < rawValues.Count)
                {
                    double.TryParse(rawValues[valueIndex + 2], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out thirdValue);
                }

                points.Add(CreateCoordinate(firstValue, secondValue, thirdValue, srsName));
            }

            return points;
        }

        private static CoordinateDimensionCandidate EvaluateCoordinateDimension(IReadOnlyList<string> rawValues, int dimension, string srsName)
        {
            if (rawValues.Count < dimension * 4 || rawValues.Count % dimension != 0)
            {
                return CoordinateDimensionCandidate.Invalid(dimension);
            }

            var points = ReadCoordinates(rawValues, dimension, srsName);
            if (points.Count < 4)
            {
                return CoordinateDimensionCandidate.Invalid(dimension);
            }

            var closureDistance = CalculateDistance(points[0], points[^1]);
            return new CoordinateDimensionCandidate(dimension, true, points.Count, closureDistance);
        }

        private static bool CoordinateReferenceSystemImpliesThreeDimensions(string srsName)
        {
            return !string.IsNullOrWhiteSpace(srsName) &&
                   (srsName.Contains("7415", StringComparison.OrdinalIgnoreCase) ||
                    srsName.Contains("7423", StringComparison.OrdinalIgnoreCase) ||
                    srsName.Contains("4979", StringComparison.OrdinalIgnoreCase));
        }

        private static bool ThreeDimensionalCandidateIsClearlyBetter(
            CoordinateDimensionCandidate threeDimensionalCandidate,
            CoordinateDimensionCandidate twoDimensionalCandidate)
        {
            return threeDimensionalCandidate.IsClosed && !twoDimensionalCandidate.IsClosed ||
                   threeDimensionalCandidate.ClosureDistance * 1_000.0 < twoDimensionalCandidate.ClosureDistance;
        }

        private static double CalculateDistance(Coordinate3D first, Coordinate3D second)
        {
            var dx = first.X - second.X;
            var dy = first.Y - second.Y;
            var dz = first.Z - second.Z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        private static bool LooksLikeProjectedThreeDimensionalPositionList(IReadOnlyList<string> rawValues)
        {
            var sampleTripleCount = Math.Min(4, rawValues.Count / 3);
            if (sampleTripleCount == 0)
            {
                return false;
            }

            var plausibleTripleCount = 0;
            for (var index = 0; index < sampleTripleCount; index++)
            {
                var valueIndex = index * 3;
                if (!double.TryParse(rawValues[valueIndex], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var x) ||
                    !double.TryParse(rawValues[valueIndex + 1], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var y) ||
                    !double.TryParse(rawValues[valueIndex + 2], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var z))
                {
                    continue;
                }

                var xyLooksProjected = Math.Abs(x) > 1_000.0 || Math.Abs(y) > 1_000.0;
                var zLooksLikeHeight = Math.Abs(z) < 20_000.0;
                if (xyLooksProjected && zLooksLikeHeight)
                {
                    plausibleTripleCount++;
                }
            }

            return plausibleTripleCount >= Math.Max(1, sampleTripleCount - 1);
        }

        private readonly struct CoordinateDimensionCandidate
        {
            public CoordinateDimensionCandidate(int dimension, bool isValid, int pointCount, double closureDistance)
            {
                Dimension = dimension;
                IsValid = isValid;
                PointCount = pointCount;
                ClosureDistance = closureDistance;
            }

            public int Dimension { get; }

            public bool IsValid { get; }

            public int PointCount { get; }

            public double ClosureDistance { get; }

            public bool IsClosed => ClosureDistance <= 1e-7;

            public static CoordinateDimensionCandidate Invalid(int dimension)
            {
                return new CoordinateDimensionCandidate(dimension, false, 0, double.PositiveInfinity);
            }
        }

        private static string ReadHeightAboveGround(XElement featureElement)
        {
            var heightElement = featureElement
                .Descendants()
                .FirstOrDefault(element =>
                    string.Equals(element.Name.LocalName, "value", StringComparison.OrdinalIgnoreCase) &&
                    element.Ancestors().Any(ancestor => string.Equals(ancestor.Name.LocalName, "HeightAboveGround", StringComparison.OrdinalIgnoreCase)));

            return heightElement?.Value?.Trim() ?? string.Empty;
        }

        private static void TryAddAttribute(Dictionary<string, string?> attributes, string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                attributes[key] = value.Trim();
            }
        }

        private static string FindSrsName(XElement element)
        {
            var currentElement = element;

            while (currentElement is not null)
            {
                var srsName = currentElement
                    .Attributes()
                    .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "srsName", StringComparison.OrdinalIgnoreCase))
                    ?.Value;

                if (!string.IsNullOrWhiteSpace(srsName))
                {
                    return srsName;
                }

                currentElement = currentElement.Parent;
            }

            return string.Empty;
        }

        private static bool IsFeatureMemberElement(XElement element)
        {
            return string.Equals(element.Name.LocalName, "member", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(element.Name.LocalName, "featureMember", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSupportedPolygonElement(XElement element)
        {
            var localName = element.Name.LocalName;
            return string.Equals(localName, "Polygon", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(localName, "Surface", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(localName, "PolygonPatch", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ContainsNestedPolygonGeometry(XElement element)
        {
            return element
                .Descendants()
                .Any(child =>
                    string.Equals(child.Name.LocalName, "Polygon", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(child.Name.LocalName, "PolygonPatch", StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsExceptionReport(XElement root)
        {
            return string.Equals(root.Name.LocalName, "ExceptionReport", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(root.Name.LocalName, "ServiceExceptionReport", StringComparison.OrdinalIgnoreCase);
        }

        private static string ReadExceptionMessage(XElement root)
        {
            var exceptionText = root
                .Descendants()
                .FirstOrDefault(element =>
                    string.Equals(element.Name.LocalName, "ExceptionText", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(element.Name.LocalName, "ServiceException", StringComparison.OrdinalIgnoreCase))
                ?.Value
                ?.Trim();

            return string.IsNullOrWhiteSpace(exceptionText)
                ? "The LoD2 WFS service returned an XML exception instead of feature data."
                : exceptionText;
        }
    }
}
