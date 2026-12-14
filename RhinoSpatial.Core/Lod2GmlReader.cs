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
            using var reader = XmlReader.Create(stream, ReaderSettings());
            reader.MoveToContent();
            return reader.LocalName == "CityModel" && reader.NamespaceURI.StartsWith("http://www.opengis.net/citygml", StringComparison.Ordinal);
        }

        public static List<Lod2Building> ReadBuildings(string gmlText, string sourceLayerName)
        {
            return ReadBuildings(gmlText, sourceLayerName, null);
        }

        public static List<Lod2Building> ReadBuildings(string gmlText, string sourceLayerName, BoundingBox2D? filterBounds) =>
            ReadBuildings(gmlText, sourceLayerName, filterBounds, CancellationToken.None);

        public static List<Lod2Building> ReadBuildings(string gmlText, string sourceLayerName, BoundingBox2D? filterBounds, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var input = new StringReader(gmlText);
            using var reader = XmlReader.Create(input, ReaderSettings());
            return ReadBuildings(reader, sourceLayerName, filterBounds, token);
        }

        public static List<Lod2Building> ReadBuildings(Stream stream, string sourceLayerName, BoundingBox2D? filterBounds, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            using var reader = XmlReader.Create(stream, ReaderSettings());
            return ReadBuildings(reader, sourceLayerName, filterBounds, token);
        }

        private static XmlReaderSettings ReaderSettings() => new()
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreWhitespace = true
        };

        internal static List<Lod2Building> ReadBuildings(XmlReader reader, string layer, BoundingBox2D? bounds, CancellationToken token)
        {
            reader.MoveToContent();
            if (IsExceptionReport(reader.LocalName))
                throw new InvalidOperationException(ReadExceptionMessage((XElement)XNode.ReadFrom(reader)));

            var buildings = new List<Lod2Building>();
            bool collection = reader.LocalName.Equals("FeatureCollection", StringComparison.OrdinalIgnoreCase);
            bool foundBuilding = false;
            var ancestors = new Stack<(int Depth, string Srs, string Dimension)>();
            while (!reader.EOF)
            {
                token.ThrowIfCancellationRequested();
                if (reader.NodeType != XmlNodeType.Element)
                {
                    reader.Read();
                    continue;
                }

                while (ancestors.Count > 0 && ancestors.Peek().Depth >= reader.Depth) ancestors.Pop();
                var inherited = ancestors.Count == 0 ? (Depth: -1, Srs: "", Dimension: "") : ancestors.Peek();
                bool member = collection && reader.Depth == 1 && IsFeatureMemberElement(reader.LocalName);
                bool building = !collection && reader.LocalName.Equals("Building", StringComparison.OrdinalIgnoreCase);
                bool part = !collection && reader.LocalName.Equals("BuildingPart", StringComparison.OrdinalIgnoreCase);
                if (!member && !building && !part)
                {
                    var srs = ReadAttribute(reader, "srsName");
                    var dimension = ReadAttribute(reader, "srsDimension");
                    if (srs.Length > 0 || dimension.Length > 0)
                        ancestors.Push((reader.Depth, srs.Length > 0 ? srs : inherited.Srs,
                            dimension.Length > 0 ? dimension : inherited.Dimension));
                    reader.Read();
                    continue;
                }

                // Keep all siblings within a building together for forward links and shared walls.
                // ReadFrom already advances to the next node, including an adjacent sibling.
                var element = (XElement)XNode.ReadFrom(reader);
                // Keep inherited coordinate attributes in scope without retaining earlier siblings.
                if (inherited.Srs.Length > 0 || inherited.Dimension.Length > 0)
                {
                    var parent = new XElement("context", new XAttribute("srsName", inherited.Srs),
                        new XAttribute("srsDimension", inherited.Dimension));
                    parent.Add(element);
                }
                if (member)
                {
                    if (element.Elements().FirstOrDefault() is { } feature) Add(feature);
                }
                else if (building)
                {
                    // Standalone parts are the fallback only for documents without Buildings.
                    if (!foundBuilding) buildings.Clear();
                    foundBuilding = true;
                    Add(element);
                }
                else if (!foundBuilding) Add(element);
            }
            token.ThrowIfCancellationRequested();
            return buildings;

            void Add(XElement feature)
            {
                token.ThrowIfCancellationRequested();
                if (bounds is not null && !FeatureElementIntersectsBounds(feature, bounds)) return;
                var building = ReadBuilding(feature, layer, bounds);
                if (building.Surfaces.Count > 0) buildings.Add(building);
            }
        }

        public static string ReadSourceSrsName(string gmlText)
        {
            using var text = new StringReader(gmlText);
            using var reader = XmlReader.Create(text, ReaderSettings());
            return ReadSourceSrsName(reader, CancellationToken.None);
        }

        internal static string ReadSourceSrsName(XmlReader reader, CancellationToken token)
        {
            do
            {
                token.ThrowIfCancellationRequested();
                if (reader.NodeType == XmlNodeType.Element && ReadAttribute(reader, "srsName") is { Length: > 0 } srs)
                    return srs;
            } while (reader.Read());
            return string.Empty;
        }

        public static CityGmlSourceMetadata ReadSourceMetadata(Stream stream) =>
            ReadSourceMetadata(stream, CancellationToken.None);

        public static CityGmlSourceMetadata ReadSourceMetadata(Stream stream, CancellationToken token)
        {
            using var reader = XmlReader.Create(stream, ReaderSettings());
            return ReadMetadata(reader, token);
        }

        public static BoundingBox2D? ReadSourceBoundingBox(string gmlText)
        {
            using var text = new StringReader(gmlText);
            using var reader = XmlReader.Create(text, ReaderSettings());
            return ReadMetadata(reader, CancellationToken.None).BoundingBox;
        }

        private static CityGmlSourceMetadata ReadMetadata(XmlReader reader, CancellationToken token)
        {
            string srs = "";
            bool boundedBy = false;
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (srs.Length == 0) srs = ReadAttribute(reader, "srsName");
                // An envelope on a member or nested part cannot exclude the entire file.
                if (reader.Depth == 1)
                    boundedBy = reader.LocalName.Equals("boundedBy", StringComparison.OrdinalIgnoreCase);
                if (reader.LocalName.Equals("Envelope", StringComparison.OrdinalIgnoreCase) &&
                    (reader.Depth <= 1 || reader.Depth == 2 && boundedBy))
                {
                    var declared = ReadAttribute(reader, "srsName");
                    if (declared.Length > 0) srs = declared;
                    if (TryReadEnvelopeFromReader(reader, srs, out var bounds))
                    {
                        if (srs.Length == 0) srs = ReadSourceSrsName(reader, token);
                        return new(srs, bounds);
                    }
                }
            }
            return new(srs, null);
        }

        private static string ReadAttribute(XmlReader reader, string name)
        {
            if (!reader.HasAttributes) return "";
            while (reader.MoveToNextAttribute())
            {
                if (!reader.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                var value = reader.Value.Trim();
                reader.MoveToElement();
                return value;
            }
            reader.MoveToElement();
            return "";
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

        private static bool FeatureElementIntersectsBounds(XElement element, BoundingBox2D bounds)
        {
            // Only reject a feature when every coordinate is known to lie on the
            // same side of the selection. Ambiguous rings use the full part reader.
            bool left = true, right = true, below = true, above = true, any = false;
            foreach (var list in element.Descendants())
            {
                if (list.Name.LocalName.Equals("pos", StringComparison.OrdinalIgnoreCase)) return true;
                if (!list.Name.LocalName.Equals("posList", StringComparison.OrdinalIgnoreCase)) continue;
                if (list.Attribute("srsDimension")?.Value != "3" || list.Parent is not { } ring) return true;
                var srs = FindSrsName(ring);
                var text = list.Value.AsSpan().Trim();
                while (!text.IsEmpty)
                {
                    if (!ReadTriple(ref text, srs, out var x, out var y, out _)) return true;
                    any = true;
                    left &= x < bounds.MinX;
                    right &= x > bounds.MaxX;
                    below &= y < bounds.MinY;
                    above &= y > bounds.MaxY;
                    if (!(left || right || below || above)) return true;
                }
            }
            return !any;
        }

        private static bool ReadTriple(ref ReadOnlySpan<char> text, string srs, out double x, out double y, out double z)
        {
            y = z = 0;
            if (!ReadNumber(ref text, out x) || !ReadNumber(ref text, out y) || !ReadNumber(ref text, out z)) return false;
            if (ShouldSwapAxisOrder(x, y, srs)) (x, y) = (y, x);
            return true;
        }

        private static bool ReadNumber(ref ReadOnlySpan<char> text, out double number)
        {
            int end = text.IndexOfAny(" \t\n\r");
            if (end < 0) end = text.Length;
            bool valid = double.TryParse(text[..end], NumberStyles.Float, CultureInfo.InvariantCulture, out number)
                && double.IsFinite(number);
            text = text[end..].TrimStart();
            return valid;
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
                    // A malformed member must still prevent acceptance of a closed solid.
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
            static bool IsRing(XElement e) => e.Name.LocalName.Equals("LinearRing", StringComparison.OrdinalIgnoreCase);
            var exterior = polygonElement.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("exterior", StringComparison.OrdinalIgnoreCase));
            var interiors = polygonElement.Descendants().Where(e => e.Name.LocalName.Equals("interior", StringComparison.OrdinalIgnoreCase)).ToList();
            if (exterior is null && interiors.Count == 0)
            {
                var rings = polygonElement.Descendants().Where(IsRing).Select(ReadRing).ToList();
                return new(rings.FirstOrDefault() ?? new(), rings.Skip(1).ToList());
            }

            // Preserve a missing or invalid ring as a conversion failure. Dropping
            // just that ring would fill an opening or turn a hole into the shell.
            static List<Coordinate3D> Boundary(XElement? element)
            {
                var ring = element?.Descendants().FirstOrDefault(IsRing);
                return ring is null ? new() : ReadRing(ring);
            }
            return new(Boundary(exterior), interiors.Select(Boundary).ToList());
        }

        private static List<Coordinate3D> ReadRing(XElement linearRingElement)
        {
            var srsName = FindSrsName(linearRingElement);
            var posListElement = linearRingElement
                .Elements()
                .FirstOrDefault(element => string.Equals(element.Name.LocalName, "posList", StringComparison.OrdinalIgnoreCase));

            var points = posListElement is not null
                ? ReadRingFromPosList(posListElement, srsName)
                : ReadRingFromPosElements(linearRingElement.Elements()
                    .Where(e => e.Name.LocalName.Equals("pos", StringComparison.OrdinalIgnoreCase)).ToList(), srsName);
            return points.Count >= 4 && points[0] == points[^1] ? points : new();
        }

        private static List<Coordinate3D> ReadRingFromPosList(XElement posListElement, string srsName)
        {
            if (posListElement.Attribute("srsDimension")?.Value == "3")
            {
                var text = posListElement.Value.AsSpan().Trim();
                var points = new List<Coordinate3D>();
                while (!text.IsEmpty)
                {
                    if (!ReadTriple(ref text, srsName, out var x, out var y, out var z)) return new();
                    points.Add(new(x, y, z));
                }
                return points;
            }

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
                if (!TryReadPoint(rawValues, 0, rawValues.Length, srsName, out var point)) return new();
                points.Add(point);
            }
            return points;
        }

        private static bool TryReadPoint(IReadOnlyList<string> values, int start, int dimension, string srsName, out Coordinate3D point)
        {
            static bool Number(string value, out double result) =>
                double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result) && double.IsFinite(result);

            point = default!;
            double z = 0;
            if (dimension < 2 || !Number(values[start], out var x) || !Number(values[start + 1], out var y) ||
                dimension >= 3 && !Number(values[start + 2], out z)) return false;
            point = CreateCoordinate(x, y, z, srsName);
            return true;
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
            if (rawValues.Count % dimension != 0) return new();
            var points = new List<Coordinate3D>(rawValues.Count / dimension);
            for (int i = 0; i < rawValues.Count; i += dimension)
            {
                if (!TryReadPoint(rawValues, i, dimension, srsName, out var point)) return new();
                points.Add(point);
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

        private static bool IsFeatureMemberElement(string name)
        {
            return string.Equals(name, "member", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "featureMember", StringComparison.OrdinalIgnoreCase);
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

        private static bool IsExceptionReport(string name)
        {
            return string.Equals(name, "ExceptionReport", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "ServiceExceptionReport", StringComparison.OrdinalIgnoreCase);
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
