using RhinoSpatial.Core;

namespace RhinoSpatial.Sandbox;

internal static class Lod2SelectionChecks
{
    private sealed class CancelDuringRead(byte[] data, CancellationTokenSource cancellation) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, Math.Min(count, 1024));
            if (Position >= 4096) cancellation.Cancel();
            return read;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string Wall(string id, int x) => $"""
        <Polygon id="{id}"><exterior><LinearRing><posList srsDimension="3">
          {x} 0 0  {x} 10 0  {x} 10 5  {x} 0 5  {x} 0 0
        </posList></LinearRing></exterior></Polygon>
        """;

    private static string Solid(string id, string left, string right) => $"""
        <Solid id="{id}"><exterior><CompositeSurface>
          <surfaceMember xlink:href="#{left}"/><surfaceMember xlink:href="#{right}"/>
        </CompositeSurface></exterior></Solid>
        """;

    internal static void Run(Action<string, Action> check)
    {
        var inside = new BoundingBox2D(3, 3, 4, 4);
        var shared = new BoundingBox2D(10, 3, 11, 4);
        var gml = $"""
            <Building id="pair" xmlns:xlink="http://www.w3.org/1999/xlink">
              {Solid("west", "a", "b")}{Solid("east", "b", "c")}
              {Wall("a", 0)}{Wall("b", 10)}{Wall("c", 20)}
            </Building>
            """;
        check("CityGML selects whole solids even between walls", () =>
        {
            var building = Lod2GmlReader.ReadBuildings(gml, "site", inside).Single();
            Require(building.Id == "pair" && building.Surfaces.Count == 2, "Wrong parent or face count.");
            Require(building.Surfaces.All(f => f.Part.Id == "west" && f.Part.IsSolid), "Unrelated solid included.");
            var cached = Lod2GmlReader.ReadBuildings(gml, "site");
            var selected = Lod2Selection.Select(cached, inside).Single();
            Require(selected.Surfaces.Count == 2 && cached.Single().Surfaces.Count == 4, "Selection changed cached data.");
            Require(Lod2Selection.Select(cached, new(21, 0, 22, 1)).Count == 0, "Outside building included.");
        });
        check("CityGML keeps one shared wall per owner and accepts boundary contact", () =>
        {
            var faces = Lod2GmlReader.ReadBuildings(gml, "site", shared).Single().Surfaces;
            var wall = faces.Where(f => f.OuterPoints[0].X == 10).ToList();
            Require(faces.Count == 4 && wall.Count == 2 && wall[0].Part != wall[1].Part, "Shared reference lost or counted twice.");
        });
        check("CityGML reports missing links and keeps available faces", () =>
        {
            var faces = Lod2GmlReader.ReadBuildings(gml.Replace("#a", "#missing"), "site").Single().Surfaces;
            Require(faces.Single(f => f.Part.Id == "west").Part.UnresolvedReferences == 1, "Missing reference lost.");
            var missing = Lod2GmlReader.ReadBuildings(gml.Replace("#a", "#unknown").Replace("#b", "#unknown"), "site").Single();
            Require(missing.UnassignedReferences == 2 && missing.Surfaces.Count == 3, "Missing solid hid usable polygons.");
            Require(faces.Any(f => !f.Part.IsSolid && f.OuterPoints[0].X == 0), "Unreferenced polygon lost.");
        });
        check("Malformed CityGML members and openings stay visible to conversion", () =>
        {
            var invalid = gml.Replace(Wall("a", 0), Wall("a", 0).Replace("0 10 5", "0 10 broken"))
                .Replace("</exterior></Polygon>", "</exterior><interior/></Polygon>");
            var west = Lod2GmlReader.ReadBuildings(invalid, "site").Single().Surfaces.Where(f => f.Part.Id == "west").ToList();
            Require(west.Count == 2 && west.Count(f => f.OuterPoints.Count == 0) == 1, "Invalid wall silently disappeared.");
            Require(west.All(f => f.InnerRings.Single().Count == 0), "Invalid opening was filled.");
            var open = gml.Replace("0 0 5  0 0 0", "0 0 5  0 1 0");
            Require(Lod2GmlReader.ReadBuildings(open, "site").Single().Surfaces.Any(f => f.OuterPoints.Count == 0),
                "Open LinearRing was silently closed.");
        });
        check("CityGML streams adjacent buildings from a ZIP entry with shared walls in order", () =>
        {
            var xml = "<CityModel>" + gml + gml.Replace("pair", "second") + "</CityModel>";
            using var buffer = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, true))
            using (var writer = new StreamWriter(zip.CreateEntry("tile.gml").Open()))
                writer.Write(xml);
            buffer.Position = 0;
            using var archive = new System.IO.Compression.ZipArchive(buffer);
            using var input = archive.Entries.Single().Open();
            var buildings = Lod2GmlReader.ReadBuildings(input, "site", shared);
            Require(input.CanRead && buildings.Select(b => b.Id).SequenceEqual(new[] { "pair", "second" }), "Stream closed or adjacent building lost.");
            Require(buildings.All(b => b.Surfaces.Count == 4 && b.Surfaces.All(f => f.Part.IsSolid)), "A linked wall was lost.");
        });
        check("CityGML inherited dimensions and axes stay inside their original scope", () =>
        {
            var wall = Wall("a", 50).Replace(" srsDimension=\"3\"", "");
            var xml = $"""
                <CityModel srsDimension="3"><group srsName="EPSG:4326"><Building id="geo">{wall}</Building></group><Building id="xy">{wall}</Building></CityModel>
                """;
            var buildings = Lod2GmlReader.ReadBuildings(xml, "site");
            Require(buildings.Count == 2 && buildings[0].Surfaces[0].OuterPoints[2] == new Coordinate3D(10, 50, 5)
                && buildings[1].Surfaces[0].OuterPoints[2] == new Coordinate3D(50, 10, 5), "Inherited CRS changed between siblings.");
        });
        check("CityGML file selection ignores a nested member envelope", () =>
        {
            var xml = $"""
                <CityModel><cityObjectMember><Building><boundedBy><Envelope srsName="EPSG:25832">
                <lowerCorner>40 0</lowerCorner><upperCorner>50 10</upperCorner></Envelope></boundedBy>
                {Wall("a", 45)}</Building></cityObjectMember><cityObjectMember>{gml}</cityObjectMember></CityModel>
                """;
            using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml));
            var meta = Lod2GmlReader.ReadSourceMetadata(input);
            Require(meta.SrsName == "EPSG:25832" && meta.BoundingBox is null && Lod2GmlReader.ReadSourceBoundingBox(xml) is null,
                "A member envelope was treated as the file extent.");
            Require(Lod2GmlReader.ReadBuildings(xml, "site", inside).Single().Id == "pair", "Later building omitted.");
        });
        check("CityGML standalone parts and WFS members keep their source order", () =>
        {
            var parts = $"<BuildingPart id='first'>{Wall("a", 1)}</BuildingPart><BuildingPart id='next'>{Wall("b", 2)}</BuildingPart>";
            Require(Lod2GmlReader.ReadBuildings($"<CityModel>{parts}</CityModel>", "site").Count == 2, "Standalone part lost.");
            Require(Lod2GmlReader.ReadBuildings($"<CityModel>{parts}{gml}</CityModel>", "site").Single().Id == "pair", "Fallback parts duplicated.");
            var collection = $"<FeatureCollection><member>{gml}</member><featureMember>{gml.Replace("pair", "next")}</featureMember></FeatureCollection>";
            Require(Lod2GmlReader.ReadBuildings(collection, "site").Select(b => b.Id).SequenceEqual(new[] { "pair", "next" }), "Adjacent WFS member lost.");
        });
        check("CityGML rejects malformed tails and document types without returning a partial tile", () =>
        {
            foreach (var invalid in new[] { $"<CityModel>{gml}<truncated>", $"<!DOCTYPE CityModel><CityModel>{gml}</CityModel>" })
            {
                using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(invalid));
                try { Lod2GmlReader.ReadBuildings(input, "site", inside); }
                catch (System.Xml.XmlException) { continue; }
                throw new InvalidOperationException("Invalid document accepted.");
            }
        });
        check("Canceled CityGML load stops before parsing", () =>
        {
            try { Lod2GmlReader.ReadBuildings("not XML", "site", null, new CancellationToken(true)); }
            catch (OperationCanceledException) { return; }
            throw new InvalidOperationException("Canceled request parsed a document.");
        });
        check("Canceling a streamed tile leaves later buildings unread and allows a full retry", () =>
        {
            var xml = "<CityModel>" + string.Concat(Enumerable.Repeat(gml, 40)) + "</CityModel>";
            using var cancel = new CancellationTokenSource();
            using var input = new CancelDuringRead(System.Text.Encoding.UTF8.GetBytes(xml), cancel);
            try
            {
                Lod2GmlReader.ReadBuildings(input, "site", shared, cancel.Token);
                throw new InvalidOperationException("Canceled tile returned a partial result.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            Require(input.Position < input.Length, "The reader consumed the full tile after cancellation.");
            input.Position = 0;
            var retry = Lod2GmlReader.ReadBuildings(input, "site", shared);
            Require(retry.Count == 40 && retry.All(b => b.Surfaces.Count == 4), "Retry lost buildings or shared walls.");
        });
        check("CityGML nested part bounds do not hide later parts", () =>
        {
            var parts = $"""
                <FeatureCollection><member><Building id="all">
                  <BuildingPart id="away"><boundedBy><Envelope><lowerCorner>40 0</lowerCorner>
                    <upperCorner>50 10</upperCorner></Envelope></boundedBy>{Wall("far", 45)}</BuildingPart>
                  <BuildingPart id="here">{Wall("front", 0)}{Wall("back", 10)}</BuildingPart>
                </Building></member></FeatureCollection>
                """;
            var faces = Lod2GmlReader.ReadBuildings(parts, "site", inside).Single().Surfaces;
            Require(faces.Count == 2 && faces.All(f => f.Part.Id == "here"), "Wrong nested building part.");
        });
        check("Inline CityGML shell keeps its inner boundary", () =>
        {
            var inline = $"<Building><Solid><exterior>{Wall("a", 0)}</exterior><interior>{Wall("b", 2)}</interior></Solid></Building>";
            var faces = Lod2GmlReader.ReadBuildings(inline, "site", new(0,0,1,1)).Single().Surfaces;
            Require(faces.Select(f => f.ShellIndex).SequenceEqual(new[] { 0, 1 }) && faces[0].Part == faces[1].Part, "Interior shell lost.");
        });

        const string city = """
            {"type":"CityJSON","version":"2.0","CityObjects":{"pair":{"type":"BuildingPart","geometry":[
             {"type":"MultiSolid","lod":"2.2","boundaries":[
               [[[[0,1,2]],[[3,4,5]]],[[[6,7,8]]]],
               [[[[3,4,5]],[[9,10,11]]]]
             ]}]}},"vertices":[[0,0,0],[0,10,0],[0,0,5],[10,0,0],[10,10,0],[10,0,5],
               [2,0,0],[2,10,0],[2,0,5],[20,0,0],[20,10,0],[20,0,5]]}
            """;
        foreach (var type in new[] { "MultiSolid", "CompositeSolid" })
            check($"CityJSON {type} retains interior shells and excludes unselected solids", () =>
            {
                var model = city.Replace("MultiSolid", type);
                var faces = CityJsonReader.ReadBuildings(model, "site", inside).Single().Surfaces;
                Require(faces.Select(f => f.ShellIndex).SequenceEqual(new[] { 0, 0, 1 }), "Solid clipped or another solid included.");
                var both = CityJsonReader.ReadBuildings(model, "site", shared).Single().Surfaces;
                Require(both.Count == 5 && both.Select(f => f.Part.Index).Distinct().Count() == 2, "Solid membership lost.");
            });
        check("CityJSON MultiSurface retains an entire geometry with holes", () =>
        {
            const string model = """
                {"type":"CityJSON","version":"2.0","CityObjects":{"roof":{"type":"Building","geometry":[
                  {"type":"MultiSurface","lod":"2","boundaries":[[[0,1,2,3],[4,5,6]],[[7,8,9]]]}
                ]}},"vertices":[[0,0,5],[10,0,5],[10,10,5],[0,10,5],[1,1,5],[1,2,5],[2,1,5],
                  [10,0,5],[10,0,0],[10,10,5]]}
                """;
            var faces = CityJsonReader.ReadBuildings(model, "site", inside).Single().Surfaces;
            Require(faces.Count == 2 && faces[0].InnerRings.Count == 1 && !faces[0].Part.IsSolid, "Surface group or hole lost.");
        });
    }
}
