"""Run in Rhino 8 after loading Grasshopper and the development plug-in.

Checks solids, unit conversion and branch order without baking geometry.
"""
import json
import clr
import Rhino
import System
from System import Array, Object, String


def check_solids(plugin, core):
    builder = plugin.GetType('RhinoSpatial.RhinoSpatialLod2OutputBuilder').GetMethod('BuildBrepTree')
    reader = core.GetType('RhinoSpatial.Core.CityJsonReader')
    read = next(m for m in reader.GetMethods() if m.Name == 'ReadBuildings'
                and m.GetParameters()[0].ParameterType == clr.GetClrType(String))
    units = plugin.GetType('RhinoSpatial.RhinoSpatialModelUnits').GetMethod('Tree')
    # CancellationToken(False) works in both the IronPython and the Python 3
    # host; the None static property is not reachable through getattr there.
    token = System.Threading.CancellationToken(False)

    def square(a, b, z):
        return [[a, a, z], [b, a, z], [b, b, z], [a, b, z]]

    def sides(base):
        return [[[base+i, base+(i+1)%4, base+(i+1)%4+4, base+i+4]] for i in range(4)]

    vertices = square(0, 10, 0) + square(0, 10, 5) + square(3, 7, 0) + square(3, 7, 5)
    box = [[[0, 3, 2, 1]], [[4, 5, 6, 7]]] + sides(0)
    court = [[[0, 3, 2, 1], [8, 9, 10, 11]], [[4, 5, 6, 7], [12, 15, 14, 13]]]
    court += sides(0) + [[list(reversed(face[0]))] for face in sides(8)]

    bridged = [[[0, 3, 2, 1, 0, 8, 9, 10, 11, 8]],
               [[4, 5, 6, 7, 4, 12, 15, 14, 13, 12]]] + court[2:]

    def build(points, objects):
        model = {'type': 'CityJSON', 'version': '2.0', 'vertices': points, 'CityObjects': objects}
        buildings = read.Invoke(None, Array[Object]([json.dumps(model, sort_keys=True), 'site', None]))
        args = Array[Object]([buildings, Array[String](['site']), 'EPSG:25832', 'EPSG:25832',
                              Rhino.Geometry.Point3d.Origin, False, 0.0, None, token])
        tree = builder.Invoke(None, args)
        return tree, args[7]

    def house(faces, kind='Solid'):
        geometry = {'type': kind, 'lod': '2.2', 'boundaries': [faces] if kind == 'Solid' else faces}
        return {'type': 'Building', 'geometry': [geometry]}

    for name, faces, volume in [('Box', box, 500), ('Courtyard', court, 420),
                                ('Bridged courtyard', bridged, 420), ('Missing roof', box[:1]+box[2:], None)]:
        tree, report = build(vertices, {'house': house(faces)})
        if volume is None:
            if tree.DataCount != 5 or report.GetType().GetProperty('OpenParts').GetValue(report) != 1 or any(g.Value.IsSolid for g in tree.AllData(True)):
                raise Exception('An incomplete shell must retain its five faces and report the gap.')
        else:
            scale_tree = units.MakeGenericMethod(tree.GetType().GetGenericArguments())
            for scale in [1000.0, 1.0 / 0.3048, 1.0]:
                output = scale_tree.Invoke(None, Array[Object]([tree, scale]))
                if output.DataCount != 1 or report.GetType().GetProperty('ClosedParts').GetValue(report) != 1:
                    raise Exception(name + ' did not form one closed part.')
                solid = list(output.AllData(True))[0].Value
                if not (solid.IsValid and solid.IsSolid and solid.IsManifold and
                        solid.SolidOrientation == Rhino.Geometry.BrepSolidOrientation.Outward):
                    raise Exception(name + ' has invalid topology or orientation.')
                if abs(solid.GetVolume() / scale**3 - volume) > 0.0001:
                    raise Exception(name + ' changed volume during unit conversion.')
                if volume == 420 and (solid.Loops.Count != 12 or solid.Vertices.Count != 16):
                    raise Exception(name + ' lost an opening or corner.')
        print('PASS ' + name)

    def check_corners(points, tree):
        corners = [v.Location for item in tree.AllData(True) for v in item.Value.Vertices]
        for xyz in points:
            if not any(p.DistanceTo(Rhino.Geometry.Point3d(*xyz)) < 1e-7 for p in corners):
                raise Exception('Lost source vertex ' + str(xyz))

    # Joining across this gap can average the wall and roof corners.
    gap = vertices[:8] + square(0, 10, 5.0005)
    tree, report = build(gap, {'house': house([box[0], [[8, 9, 10, 11]]] + sides(0))})
    if tree.DataCount != 6 or report.GetType().GetProperty('OpenParts').GetValue(report) != 1:
        raise Exception('The offset roof must remain separate from the walls.')
    check_corners(gap, tree)

    def check_split(points):
        face = [list(range(len(points)))]
        tree, report = build(points, {'house': house([face], 'MultiSurface')})
        if tree.DataCount != len(points) - 2 or any(not item.Value.IsValid for item in tree.AllData(True)):
            raise Exception('Incomplete triangulation of a warped face.')
        check_corners(points, tree)
        edges = [edge for item in tree.AllData(True) for edge in item.Value.Edges]
        for i, xyz in enumerate(points):
            a, b = Rhino.Geometry.Point3d(*points[i-1]), Rhino.Geometry.Point3d(*xyz)
            if not any((e.PointAtStart.DistanceTo(a) < 1e-7 and e.PointAtEnd.DistanceTo(b) < 1e-7) or
                       (e.PointAtEnd.DistanceTo(a) < 1e-7 and e.PointAtStart.DistanceTo(b) < 1e-7) for e in edges):
                raise Exception('Missing boundary segment at ' + str(xyz))

    check_split([[0, 0, 0], [0.001, 0, 0], [4.152, -0.414, 0], [4.152, -0.414, 13.581], [0.001, 0, 13.581]])
    # Three consecutive collinear corners can give one triangulation a flat triangle.
    check_split([[882.984, 147.498, 76.516], [885.028, 147.581, 75.022], [889.567, 147.772, 71.705],
                 [889.438, 153.515, 71.705], [889.380, 156.078, 71.705], [889.322, 158.641, 71.705],
                 [889.265, 161.188, 71.705], [889.233, 162.629, 71.705], [883.221, 162.422, 76.006],
                 [882.846, 162.410, 76.274], [882.508, 162.398, 76.516]])
    print('PASS Original corners and short edges')

    # Keep the valid floor alongside a crossing, a spike and a falsely wound
    # opening. The spike is an exact out-and-back spur: it is repaired without
    # moving a corner, so the floor and the repaired roof both survive.
    invalid = [box[0], [[4, 6, 5, 7]], [[4, 5, 13, 5, 6, 7]], [[4, 5, 6, 7, 4, 12, 13, 14, 15, 12]]]
    tree, report = build(vertices, {'house': house(invalid, 'MultiSurface')})
    examples = report.GetType().GetProperty('FailedFaceExamples').GetValue(report)
    repairs = report.GetType().GetProperty('RepairedBoundaryExamples').GetValue(report)
    repair_count = report.GetType().GetProperty('RepairedBoundaryCount').GetValue(report)
    shapes = [item.Value for item in tree.AllData(True)]
    if (tree.DataCount != 2 or any(not shape.IsValid for shape in shapes)
            or any(abs(shape.GetArea() - 100) > 1e-7 for shape in shapes)
            or examples.Count != 2
            or 'house (part 1, shell 1, face 2' not in examples[0]
            or 'house (part 1, shell 1, face 4' not in examples[1]
            or repair_count != 1 or repairs.Count != 1
            or 'house (part 1, shell 1, face 3' not in repairs[0]):
        raise Exception('Ambiguous faces must be identified without losing adjacent geometry.')
    # The repair removes only the retraced spur: the floor stays at Z 0 below
    # the roof at Z 5, and every output corner is an exact source vertex.
    heights = sorted(shape.GetBoundingBox(True).Min.Z for shape in shapes)
    if any(abs(height - expected) > 1e-7 for height, expected in zip(heights, [0.0, 5.0])):
        raise Exception('The spur repair moved a corner or dropped a face.')
    for shape in shapes:
        for vertex in shape.Vertices:
            if not any(vertex.Location.DistanceTo(Rhino.Geometry.Point3d(*xyz)) < 1e-7 for xyz in vertices):
                raise Exception('The spur repair moved a corner.')
    print('PASS Invalid boundaries')

    # Cross the 16-building batch boundary with a mix of closed and open parts.
    cases = [(box, 500), (court, 420), (box[:1]+box[2:], None)]
    objects = {}
    for i in range(19):
        faces, volume = cases[i % len(cases)]
        objects['house-{0:02d}'.format(i)] = house(faces)
    tree, report = build(vertices, objects)
    if (tree.PathCount != 19 or report.GetType().GetProperty('ClosedParts').GetValue(report) != 13
            or report.GetType().GetProperty('OpenParts').GetValue(report) != 6):
        raise Exception('Part counts changed across batches.')
    for i, branch in enumerate(tree.Branches):
        volume = cases[i % len(cases)][1]
        if list(tree.Paths[i].Indices) != [0, i] or any(not item.Value.IsValid for item in branch):
            raise Exception('Invalid geometry or path in branch ' + str(i))
        if volume is None:
            if branch.Count != 5 or any(item.Value.IsSolid for item in branch):
                raise Exception('Missing roof changed in branch ' + str(i))
        elif branch.Count != 1 or not branch[0].Value.IsSolid or abs(branch[0].Value.GetVolume() - volume) > 0.0001:
            raise Exception('Unexpected solid in branch ' + str(i))
    print('PASS Ordered building batches')


if __name__ == '__main__':
    clr.AddReference('Grasshopper')
    clr.AddReference('RhinoSpatial')
    clr.AddReference('RhinoSpatial.Core')
    import RhinoSpatial
    from RhinoSpatial.Core import CityJsonReader
    check_solids(clr.GetClrType(RhinoSpatial.Lod2LoadComponent).Assembly, clr.GetClrType(CityJsonReader).Assembly)
