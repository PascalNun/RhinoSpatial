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
    token = getattr(System.Threading.CancellationToken, 'None')

    def square(a, b, z):
        return [[a, a, z], [b, a, z], [b, b, z], [a, b, z]]

    def sides(base):
        return [[[base+i, base+(i+1)%4, base+(i+1)%4+4, base+i+4]] for i in range(4)]

    vertices = square(0, 10, 0) + square(0, 10, 5) + square(3, 7, 0) + square(3, 7, 5)
    box = [[[0, 3, 2, 1]], [[4, 5, 6, 7]]] + sides(0)
    court = [[[0, 3, 2, 1], [8, 9, 10, 11]], [[4, 5, 6, 7], [12, 15, 14, 13]]]
    court += sides(0) + [[list(reversed(face[0]))] for face in sides(8)]

    for name, faces, volume in [('Box', box, 500), ('Courtyard', court, 420), ('Missing roof', box[:1]+box[2:], None)]:
        geometry = {'type': 'Solid', 'lod': '2.2', 'boundaries': [faces]}
        model = {'type': 'CityJSON', 'version': '2.0', 'vertices': vertices,
                 'CityObjects': {'house': {'type': 'Building', 'geometry': [geometry]}}}
        buildings = read.Invoke(None, Array[Object]([json.dumps(model), 'site', None]))
        args = Array[Object]([buildings, Array[String](['site']), 'EPSG:25832', 'EPSG:25832',
                              Rhino.Geometry.Point3d.Origin, False, 0.0, None, token])
        tree = builder.Invoke(None, args)
        report = args[7]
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
        print('PASS ' + name)

    # Cross the 16-building batch boundary with a mix of closed and open parts.
    cases = [(box, 500), (court, 420), (box[:1]+box[2:], None)]
    objects = {}
    for i in range(19):
        faces, volume = cases[i % len(cases)]
        geometry = {'type': 'Solid', 'lod': '2.2', 'boundaries': [faces]}
        objects['house-{0:02d}'.format(i)] = {'type': 'Building', 'geometry': [geometry]}
    model = {'type': 'CityJSON', 'version': '2.0', 'vertices': vertices, 'CityObjects': objects}
    buildings = read.Invoke(None, Array[Object]([json.dumps(model, sort_keys=True), 'site', None]))
    args = Array[Object]([buildings, Array[String](['site']), 'EPSG:25832', 'EPSG:25832',
                          Rhino.Geometry.Point3d.Origin, False, 0.0, None, token])
    tree = builder.Invoke(None, args)
    report = args[7]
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
