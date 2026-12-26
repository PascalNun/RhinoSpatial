"""Run in Rhino 8's Python editor after loading Grasshopper and a development build.

Checks OSM footprints and extrusions without baking or editing model objects.
"""
import clr
clr.AddReference('Grasshopper')
clr.AddReference('RhinoSpatial')
clr.AddReference('RhinoSpatial.Core')
import Rhino, System
from System import Array, Object, Action, String
from System.Collections.Generic import List, Dictionary
from System.Reflection import BindingFlags
import RhinoSpatial as RS
from RhinoSpatial.Core import SpatialReferenceTransform, SpatialContext2D, BoundingBox2D, Coordinate2D, LinearRing, OsmAreaFeature

bounds = BoundingBox2D(400000, 5640000, 400100, 5640100)
context = SpatialContext2D('EPSG:25832', bounds, bounds, None,
                           Coordinate2D(bounds.MinX, bounds.MinY), False,
                           Dictionary[String, BoundingBox2D]())
helper = clr.GetClrType(RS.LoadOsmComponent).Assembly.GetType('RhinoSpatial.RhinoSpatialOsmOutputBuilder')
flags = BindingFlags.Public | BindingFlags.Static
reports = []

def need(condition, message):
    if not condition:
        raise Exception(message)

def ring(x, y, width, reverse=False):
    points = [(x,y),(x+width,y),(x+width,y+width),(x,y+width),(x,y)]
    if reverse:
        points.reverse()
    result = List[Coordinate2D]()
    for px, py in points:
        ok, lon, lat = SpatialReferenceTransform.TryTransformXY('EPSG:25832','EPSG:4326',400000+px,5640000+py)
        need(ok, 'Fixture coordinate conversion failed')
        result.Add(Coordinate2D(lon,lat))
    return LinearRing(result)

def area(outer, inner, tags=None):
    values = Dictionary[String,String]()
    for key,value in (tags or {'height':'4'}).items():
        values[key] = value
    return OsmAreaFeature(17, List[LinearRing](outer), List[LinearRing](inner), values)

def build(kind, feature):
    warnings = []
    remarks = []
    method = helper.GetMethod('BuildBuildingTree' if kind=='building' else 'BuildGreenTree', flags)
    callback = Action[String](lambda text: warnings.append(str(text)))
    remark_callback = Action[String](lambda text: remarks.append(str(text)))
    tree = method.Invoke(None, Array[Object]([List[OsmAreaFeature]([feature]), context, getattr(System.Threading.CancellationToken,'None'), callback, remark_callback]))
    return [value.Value for value in tree.AllData(True)], warnings, remarks

def measure(kind, feature, expected, count=1):
    geometry, warnings, remarks = build(kind,feature)
    need(not warnings, str(warnings))
    need(not remarks, 'Unexpected repair remarks: '+str(remarks))
    need(len(geometry)==count, 'Unexpected geometry count')
    need(all(g.IsValid for g in geometry), 'Invalid geometry')
    if kind=='building':
        need(all(g.IsSolid and g.SolidOrientation==Rhino.Geometry.BrepSolidOrientation.Outward for g in geometry), 'Open or inward building volume')
        total=sum(Rhino.Geometry.VolumeMassProperties.Compute(g).Volume for g in geometry)
    else:
        total=sum(Rhino.Geometry.AreaMassProperties.Compute(g).Area for g in geometry)
    need(abs(total-expected)<0.02, 'Expected '+str(expected)+', received '+str(total))
    return geometry, total

def check(name, run):
    run()
    reports.append(name)
    print('PASS '+name)

outer = ring(0,0,20)
hole = ring(5,5,10)
check('Building courtyard retains its volume', lambda: measure('building',area([outer],[hole]),1200))
check('Green area retains its hole', lambda: measure('green',area([outer],[hole]),300))
check('Plain building retains its volume', lambda: measure('building',area([outer],[]),1600))
check('Plain green area retains its area', lambda: measure('green',area([outer],[]),400))
check('Reversed boundaries retain courtyard volume', lambda: measure('building',area([ring(0,0,20,True)],[ring(5,5,10,True)]),1200))
complex_area = area([outer,ring(30,0,10),ring(8,8,4)],[hole,ring(33,3,4)])
check('Disjoint footprints and nested island retain their holes', lambda: measure('building',complex_area,1600,3))
check('Landscape islands retain their area', lambda: measure('green',complex_area,400,3))

def heights():
    geometry,total=measure('building',area([outer],[hole],{'height':'12','min_height':'2'}),3000)
    bbox=geometry[0].GetBoundingBox(True)
    need(abs(bbox.Min.Z-2)<0.0001 and abs(bbox.Max.Z-12)<0.0001,'Building height placement changed')
check('Minimum height and courtyard extrusion agree',heights)

def invalid(kind):
    geometry,warnings,remarks=build(kind,area([outer],[ring(40,40,4)]))
    need(not geometry and len(warnings)==1 and '/17' in warnings[0] and not remarks,'Invalid hole was filled, silently omitted, or reported as repaired')
check('Invalid building hole reports a skipped feature',lambda:invalid('building'))
check('Invalid green hole reports a skipped feature',lambda:invalid('green'))
RESULT={'passed':len(reports),'checks':reports,'rhino':str(Rhino.RhinoApp.Version),
        'assembly':str(clr.GetClrType(RS.LoadOsmComponent).Assembly.Location),
        'mvid':str(clr.GetClrType(RS.LoadOsmComponent).Assembly.ManifestModule.ModuleVersionId)}
print('OSM native geometry checks passed: '+str(len(reports)))
