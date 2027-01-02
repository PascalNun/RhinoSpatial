# Validation Checklist

This is the maintainer checklist for a release. For ordinary use, start with the
[visual workflow](../docs/SHOWCASE.md) or [project-data guide](../docs/WORKING_WITH_PROJECT_DATA.md).
Each result describes what was tested. Automated checks also run on macOS
and Windows. Unchecked native items remain pending and are not implied by a successful
console or CI run. GitHub offers 0.6.0 Beta. Rhino Package Manager currently offers 0.5.0 Beta. Dated OSM entries before
2026-12-20 describe the retired Overpass query path; the current source is
pre-rendered vector tiles (see [OSM context from vector tiles](../docs/technical/OSM_VECTOR_TILES.md)).

## 0.6.0 Beta package checks — 2027-01-02

Rhino 8.16 on macOS loaded the Yak after a clean install and after an upgrade
from the published 0.5.0 Yak. The 0.5.0 reference definition opened without
archive errors. Load OSM kept its original ports and wires. Connecting the
new Plan Curves and attribute ports, saving, and reopening preserved all four
new connections as well.

Load GeoTIFF cleared the mesh, material and image path when the study area
moved off the raster, then restored them when it returned. Load Terrain
returned a valid mesh from a local elevation grid. Load OSM returned valid
building and road geometry from the default tile source on a small study.

The 49.8 MB CityGML tile returned 4,493 valid Breps, including 2,595 solids.
The first solve took 5.10 s. Two unchanged solves took 0.159 and 0.147 s, with
identical geometry and branch order. The published 0.5.0 Yak took 4.55 s on
each repeat. These are local-file solves in Rhino. Native Windows Rhino
testing remains pending.

## 0.5.0 Beta package checks — 2026-12-14

Rhino 8.16 on macOS loaded the local Yak package after a clean installation
and after an upgrade from the published 0.4.0 Yak. All ten components loaded.
The six example definitions opened without archive warnings in both versions.
Component and incoming connection counts matched in each file. The examples
were opened with solving disabled so external services and local file paths
could be tested separately.

A 190 × 200 m study in EPSG:25833 used Berlin terrain and building feeds,
ALKIS vectors and controlled WMS and OSM responses. The upgraded package
produced a terrain mesh, 37 building Breps, 37 vector curves, an image mesh
and a road surface. All were valid. The image covered the selected rectangle
and terrain vertices sat half a metre inside its edges. The five-component
definition reopened without archive warnings. Baking the image into a separate
document and reopening the saved 3DM returned one object.

The installed LoD2 and OSM geometry checks passed after both installations.
The ZIP and Yak contain identical runtime files and guides. The Yak adds
its manifest. Native Rhino installation on Windows and a visual comparison
of a complete live study on both platforms remain pending.

## LoD2 face recovery — 2026-12-14

Use the [full tile and selection below](#first-load-of-a-building-tile--2026-12-14)
to compare building parts with the same placement in Rhino 8.16 on macOS.
The reference build was `9d77114`. Both runs of the updated Release build
kept all 986 building branches and produced 4,473 valid Breps. A joined solid
counts as one Brep even when it contains many faces.

| Full tile | Reference | With face recovery |
| --- | ---: | ---: |
| Source faces converted | 32,759 | 32,790 |
| Conversion failures | 37 | 6 |
| Duplicates | 2 | 2 |
| Closed parts | 2,589 | 2,596 |
| Unjoined parts | 85 | 78 |

Twenty faces contained a courtyard connected to the outside boundary by a
retraced edge. Eleven more needed a tighter triangle tolerance or different
diagonals. Four boundaries still cross in the face plane and two double back
along a short segment. These six faces on four parts remain unconverted.

Fifteen more parts closed. Eight previously closed parts now keep their
separate faces because joining displaced corners by up to 0.75 mm. A
part-by-part comparison found every source vertex within 0.0000001 m of
an output vertex on its own part. None of the 2,674 parts lost area or loops.
Matching vertices alone does not establish that a face was built.

After cancellation and retry, geometry construction took 4.43 and 4.55 s.
These timings exclude parsing, downloading and viewport display. The separate
3DBAG sample retained 2,492 valid Breps and one reported malformed triangle.
Run [check_lod2_geometry.py](check_lod2_geometry.py) in Rhino to check openings,
short edges, offset roofs, ambiguous boundaries, unit changes and branch order.
Native Windows and installed-package checks are still pending.

Update on `main` — 2026-12-28: boundary rings that immediately retrace the same
segment are now repaired exactly (the zero-area spike is removed, no corner is
moved or added) and disclosed in `Status` with the affected building, part and
face. Faces that still fail name the actual defect — intersecting boundary or
openings, an opening outside its boundary, or nested openings — instead of a
generic conversion failure. The repair and the diagnostics are covered by the
`correctness-check` suite (73 cases); re-measuring the tile above in Rhino to
confirm how many of the six previously unconverted faces the spur repair
recovers, and the native-versus-managed comparison, remain pending.

Update on `main` — 2026-12-29: the spur repair now runs in linear time in the
ring size with identical output, verified against the previous scan order on
3,000 random and adversarial rings plus long rings in the `correctness-check`
suite (75 cases). In the Release sandbox a 32,004-vertex ring with 326 spurs
drops from 147 ms to 2 ms and a 128,004-vertex ring with 1,306 spurs from
541 ms to 8 ms; the repair also honors solve cancellation. The Rhino
re-measurement of the tile above is still pending and unchanged by this
sandbox result.

Update on `main` — 2026-12-29: the pending Rhino re-measurement ran in an
isolated Rhino 8.16 session on macOS (metre model, 1 mm tolerance, the same
49,838,412-byte tile and full bounds) against `df5c5b7`, the same repair with
the old scan (`1cf524d`) and the pre-repair build (`6570f89`). The current
build returns 986 branches and 4,493 valid Breps: 2,595 closed solids, 79
unjoined parts, 2 skipped duplicates and 4 conversion failures, down from 6
before the repair. The recovered faces are DENILD4300009VT3 part 3 faces 14
and 26; the repair moved no corner and closed no additional part. Per-branch
ordered Brep DataCRC and face/loop/edge/vertex counts are identical before and
after the linear algorithm change, on unchanged recomputes and after returning
from a small area. The four remaining conversion failures are known and
unchanged; this update does not fix them. Full-tile solve times were 5.74 s
first, 5.21 s and 7.32 s on repeats (parsing 459–540 ms, Brep output
4.75–6.85 s); the variability precludes claiming a speedup from the linear
repair. A 13-building selection solved in 0.365 s and the same bounds shifted
10 m east in 0.505 s, matching a fresh document at the shifted bounds.

The same session ran [check_lod2_geometry.py](check_lod2_geometry.py) with two
test-only corrections, after which the full synthetic suite passed natively.
Its ambiguous-face case now expects the observed behavior: the exact spur is
repaired rather than failed, so the case keeps two valid area-100 Breps (floor
and repaired roof), exactly two failures (faces 2 and 4) and one repair
(face 3, no corner moved). The Python 3 host constructs
`System.Threading.CancellationToken(False)` because the `None` static property
is not reachable through `getattr` there; the constructor form is valid in both
scripting modes, and the recorded native pass ran in the Python 3 host. No test
was weakened and no production behavior changed.

## LoD2 repeat solve reuse — 2026-12-29

Development build: an unchanged solve of a normal local CityGML file reuses one
bounded, verified repeat result per component; the behavior, key and limits are
described in the [component reference](../docs/COMPONENT_REFERENCE.md#filtering-and-performance).
The `lod2-repeat-check` suite passes 33 cases covering source-revision keys
(replacement, add, remove, unreadable file), context, baseline and settings key
parts, the parse-failure and memory-admission gates, and the single-entry slot
(solves without publish authority and cancelled solves cannot store). All 24
console suites pass and the Release build completes with zero warnings.

In an isolated Rhino 8.16 session on macOS, the full Niedersachsen tile took
5.64 s on the first Grasshopper solve and 0.16 s and 0.20 s on unchanged
repeats. All three produced 986 branches and the same 4,493 valid Breps.
Ordered geometry signatures and `Status` diagnostics matched after excluding
timings and the cache-use notice. The test used a metre model, a 1 mm tolerance
and a working copy of the 49,838,412-byte reference tile. The updated
[geometry checks](check_lod2_geometry.py) also passed in the same session.

Moving the small study area 10 m east took 0.36 s and returned the same 31
valid Breps as a fresh import. Repeating that selection took 3 ms. Returning
to the full area rebuilt the original geometry. Switching to absolute
coordinates, raising the source elevations by 10 m, and restoring the
original file each triggered a fresh solve. The next unchanged solve reused
the restored geometry in 0.21 s.

An earlier measurement put the full tile at about 98 MiB of estimated Brep
memory. It fits within the 128 MiB budget for each component's cached result.
The budget excludes Grasshopper overhead and temporary copies. One earlier
repeat took 3.8 s, so report timings alongside the machine and study area.
These measurements exclude viewport redraw. Native Windows and Rhino 9 checks
remain pending.

## First load of a building tile — 2026-12-14

For maintainers comparing builds, use the same local copy of the
[CityGML test tile](../docs/technical/BUILDING_DOWNLOAD_PROVIDERS.md#niedersachsen-one-intersecting-citygml-tile)
and the same selection in source coordinates. The file used here was
49,838,412 bytes. The first rectangle selects 13 buildings. The second
includes all 986 buildings, including parts extending past the tile boundary.

```bash
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- lod2file LoD2_32_550_5802_1_ni.gml 550039.613,5802446.166,550108.825,5802558.085
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- lod2file LoD2_32_550_5802_1_ni.gml 549000,5801000,552000,5804000
```

| Stage | Previous build | Development build |
| --- | ---: | ---: |
| Read and select 13 buildings, 462 surfaces | 600 ms | 433 ms |
| Managed allocations for that selection | 413.2 MB | 117.3 MB |
| Read and select 986 buildings, 32,798 surfaces | 858 ms | 571 ms |
| Managed allocations for the full selection | 533.4 MB | 168.3 MB |
| Construct geometry for 986 buildings in Rhino | 6.94 s | 4.59 s |

Reader timings include opening the file, parsing and selecting parts. They
exclude the metadata scan. Three paired .NET 10 Release runs used the reader
from `230853f` and the development reader with tiered compilation disabled.
The table gives medians after warm-up across nine small and three full reads.
Allocations are cumulative bytes on the parsing thread. Peak memory can differ.
The ordered records matched by SHA-256 after serialization, including XYZ
coordinates, openings, part ownership, references and attributes.

The timing comparison predates face recovery. It used Rhino 8.16 on macOS,
a metre model and the same
parsed buildings for both builders. In one full-tile run, all 5,155 Breps
were valid. Both builders produced 986 branches and 2,589 closed solids.
Checks compared ordered vertices, loop types, face and edge counts, areas,
solid volumes, branch paths and diagnostics. Both builds reported 85 open
parts, 37 faces that failed conversion and two duplicates. No extra faces
were lost in this comparison.

The builder processes up to two buildings at a time when a layer has at
least eight buildings, multiple processors are available and no reprojection
is needed. Batches of up to 16 return in source order. Run [check_lod2_geometry.py](check_lod2_geometry.py)
in Rhino to check branch order across batches with a mix of boxes, courtyards
and missing roofs. Run `correctness-check` for streamed ZIP entries, inherited
coordinates, malformed XML, cancellation and retry.

These measurements exclude network transfer, a full Grasshopper solution
and viewport display. Native Windows timings remain unmeasured.

## Building API and OSM loading — 2026-12-11

The Release build completes with zero warnings/errors. All fourteen console
suites pass locally, including 26 building-API cases and seven OSM-loading cases;
both suites are included in macOS/Windows CI. Ten component GUIDs and ordered
input/output names remain unchanged.

Native checks used Rhino 8.16 (`8.16.25042.13002`), Grasshopper 1.0.0008 and
arm64 .NET 7.0.0 on macOS, with temporary development assemblies. The original
Dev and package installations were restored byte-for-byte afterwards. No geometry
was baked and the test model contained no objects.

| Check | Observed result |
| --- | --- |
| Live building API | NRW root plus a small Cologne area in EPSG:25832 produced 12 building/part sets and 119 valid Breps. A repeated solve reused its page. |
| Saved definition | The building component saved and reopened with 119 Breps and no archive warnings. |
| OSM categories | Controlled responses produced building, road, water, green and rail geometry, including distinct way/relation IDs and a road also used as rail. |
| Transform reuse | A 5,000-point OSM polyline retained expected placement with a prepared transform. |
| Terrain sampling | A synthetic terrain midpoint retained its expected 3 m placed elevation. Updating terrain changed OSM placement even when the raw OSM data was cached. |

A larger live Core API selection returned two pages, 764 building/part sets and
11,443 surfaces. Live OSM endpoints returned HTTP 502 or an HTML backend error;
therefore the OSM result above establishes controlled loading and conversion,
not live-provider completeness or dense-area performance. Complete multi-layer
studies, vertical reference comparisons and native Windows acceptance remain
separate requirements. Copyable inputs are in the [API example](COMPATIBILITY_WORKFLOWS.md#load-buildings-from-an-api)
and the OSM reproduction notes for that date.

## OSM footprint and recovery follow-up — 2026-12-11

All fourteen automated suites pass locally, with the OSM loading suite expanded
to ten cases. The Release build has zero warnings/errors. Existing component
GUIDs and ordered ports are retained.

[check_osm_geometry.py](check_osm_geometry.py) passed ten checks in native Rhino
8.16 / Grasshopper 1.0.0008 / arm64 .NET 7: building courtyard volume and outward
orientation, green-area holes, plain footprints, reversed rings, disjoint parts,
nested islands, minimum building heights and diagnostics for orphan holes.
The invalid-hole cases returned no fabricated footprint and reported the source ID.

Four additional component checks passed against the installed development build:
119 valid live NRW Breps with page reuse, all five OSM categories from controlled
responses, placement of a 5,000-point polyline and API definition save/reopen with
no archive warnings. Terrain midpoint sampling remained 3 m, and recomputed OSM
geometry reflected updated terrain despite cached raw source data. No geometry
was baked and the model remained empty.

These results validate the targeted changes, not dense-area speed or public
Overpass availability. They precede the request coordination, complete-relation
and bounded geometry changes described below. Loading-stage callbacks are
asynchronous and guarded against obsolete solves; broader visual
progress/cancellation cases remain on the host checklist.

## OSM request and geometry checks — 2026-12-12

The Release build completed without warnings or errors. All 20 automated suites
passed locally, including 69 OSM cases across loading, coordination, relation
downloads, ring assembly and geometry processing. In the tiled water and green
fixture, the loader fetched the shared boundary once. An unchanged repeat
required no HTTP requests. A shuffled 3,000-segment outline retained every vertex.

Twelve additional checks exercised the development geometry builders directly
in Rhino 8 on macOS, with the build loaded separately from the installed plugin.
A 400 m² water outline with a 100 m² island and a separate 16 m² pond produced
two surfaces totaling 316 m². Other cases covered nested and reversed rings,
overlapping water, invalid holes, road merging, cancellation and a coordinate
limit. All 150 disconnected roads produced distinct valid surfaces, with at
most 69 input coordinates in an individual topology operation.

The small live probe on that date
ended with an error page from the service. The [controlled checks](RELIABILITY_WORKFLOWS.md#osm-requests-and-geometry-processing)
establish behavior on known inputs. Dense live studies and normal Grasshopper
solutions still need the checks below.

- [ ] Compare cold/repeated loads and a failed-category retry in a representative dense area; record bytes, requests, relation reuse, parsing and topology measurements.
- [ ] Select an area crossing a larger lake/woodland relation and check complete holes and boundary reuse across neighboring tiles/categories.
- [ ] Compare touching/nearby road regions through cleanup and smoothing; check separate water inside an island remains present.
- [ ] Cancel while waiting for an endpoint, completing a relation and processing geometry; confirm another shared caller can finish and a later normal solve can recover.
- [ ] Exercise an explicit geometry-limit failure and confirm it returns a useful error without silently reducing detail or publishing a complete partial study.
- [ ] Repeat normal component solutions after terrain and unit changes, then save/reopen the definition. Complete native macOS and Windows acceptance separately from console checks.

## First load of a road network — 2026-12-13

The development build produced one valid road surface for each grid in
Rhino 8.16 on macOS. Each grid point starts two 60 m roads, 7 m wide.
Each run started with an empty plan cache. Times include projection, road
widths, merging, smoothing and surface construction. They exclude downloads,
input generation, meshing and viewport display.

| Segments | Previous build | Development build | Openings |
|---:|---:|---:|---:|
| 128 | 0.55 s | 0.06 s | 49 |
| 288 | 1.46–1.57 s | 0.11 s | 121 |
| 512 | 3.03 s | 0.19–0.20 s | 225 |
| 2,048 | Unmeasured | 0.87 s | 961 |
| 5,000 | Unmeasured | 2.25 s | 2,401 |
| 20,000 | Group limit | 11.65 s | 9,801 |

For 512 segments, the boundary edge count fell from 25,009 to 226. Rhino's
memory estimate for the finished surface fell from 71.0 MB to 2.4 MB. The
largest surface measured 94.2 MB. These figures exclude temporary allocations.
Areas matched the previous build within a relative tolerance of 10⁻¹⁰ on
the shared grids. The 128- and 512-segment surfaces retained their openings
after an in-memory serialization round trip and produced valid display meshes.

Separate checks covered 120 disconnected roads and water with an island.
Changing elevation from 3 m to 12 m reused each layer. Editing a road width
or the island outline rebuilt the affected geometry. Areas and opening counts
matched the previous build.

The [offline grid](RELIABILITY_WORKFLOWS.md) also checks the largest case
without Rhino. Smaller fixtures compare coordinates with a continuous union
and test interacting boundaries, cancellation and retry. A live Cologne
request failed at the provider, so these results establish no live download
time. Real street networks, full Grasshopper solves and native Windows
performance still need separate measurements.

## Building part selection — 2026-12-12

For maintainers checking the development build, run `correctness-check` for
part selection and both building API suites for ownership after projection.
Cases include a rectangle between two walls, contact at the selection edge,
a shared polygon, missing references, nested parts, interior shells and holes.

Before automatic joining, checks at `f876590` in Rhino 8.16 on macOS used a metre
model with 1 mm tolerance. No geometry was baked.

| Input | Expected result |
| --- | --- |
| [Hannover study](#stac-and-wrapped-cityjson-delivery--2026-12-11), EPSG:25832 bounds `550039.613,5802446.166,550108.825,5802558.085` | 13 building branches, 33 selected solids, all 462 source faces converted to 468 valid Breps. No skipped faces. |
| One 3DBAG CityJSONFeature with a parent footprint and detailed part | 1,220 of 1,221 faces converted. Of 120 three-point triangles, 119 converted and one with a repeated vertex was reported as malformed. |
| One wall repeated within a solid and shared with a second solid | Two surfaces on the same building branch. Only the duplicate within the first solid was removed. |

## Building solids and OSM updates — 2026-12-12

### Development build

Run [check_lod2_geometry.py](check_lod2_geometry.py) in Rhino 8 with Grasshopper
and the development plug-in loaded. It checks a box, a courtyard and a missing
roof without changing the model. The first two cases also convert the same
geometry to millimetres and feet, then check the original metre output.

Direct checks used the Release geometry builders in isolated assemblies in
Rhino 8.16 on macOS. The metre model used a tolerance of 0.001 m. Output scaling
was exercised in memory. A saved definition, native Windows and normal component
solutions with different document units remain release checks.

| Input | Result |
| --- | --- |
| Hannover selection above | 462 source faces, 33 closed outward solids in 13 branches, no invalid output |
| Detailed 3DBAG example above | 1,220 faces converted, one degenerate triangle reported. The part remained open. Splitting warped faces produced 2,492 valid Breps. The planar base kept all 777 edges and its hole. |
| Box, courtyard and two adjoining boxes | 500, 420 and 1,000 m³ respectively, including after both unit conversions |
| Missing face, separate interior shell, invalid hole | Five, twelve and five usable faces respectively. No solid reported. |
| Four-sided roof with one raised corner | Closed part with a triangulated roof |

Median builder times over three runs after one warm-up, compared with
`f876590`, were 287 to 92 ms for Hannover and 2,531 to 106 ms for the 3DBAG
example. These exclude file reading, parsing, network time and viewport display.

For 120 synthetic road segments in absolute mode, building the surfaces took
373 ms and 125 topology operations. Repeating took 12 ms and changing the
terrain from 3 to 12 m took 10 ms, both with zero topology operations. All 120
surfaces moved to the new height and their combined area stayed the same. Changing a width
triggered 125 operations and changed the area. A separate water polygon kept
its hole and rebuilt when the inner boundary changed. These isolated timings
do not predict live Overpass or dense urban performance.

The controlled `osm-loading-check` study used populated layers. Buildings and
Road took one request together. Adding Water took one further request. Keeping
only Water took none. The suite also checks empty coverage, a shared road and
tram way, retry after failure and changes of provider or bounds.

### Earlier experiments

The following comparisons used `ec379a3` and isolated routines to evaluate
the [roadmap](../docs/ROADMAP.md#complete-buildings-and-faster-updates).

### Can the selected parts close in Rhino?

In the Hannover [STAC study](#stac-and-wrapped-cityjson-delivery--2026-12-11),
the 13 selected buildings contained 52 source solids. Resolving local polygon
references identified 33 solids with at least one face whose XY bounds intersected
the selection. Filtering each face separately removed 142 of their 462 faces,
leaving 16 parts incomplete. Thirty pairs of faces shared the same vertices
across distinct solids within a building. Removing duplicates across the whole
building risks removing a wall needed by a neighboring part.

Each comparison used one join per source solid in Rhino 8.16 on macOS, with
local coordinates in metres and a 1 mm join tolerance. The first two rows add
that join to the existing face conversion. The last two test alternative ways
to construct the faces.

| Input and conversion | Source faces | Faces before joining | Valid, closed, manifold parts | Naked edges |
| --- | ---: | ---: | ---: | ---: |
| Faces passing the area filter | 320 | 326 | 9 of 33 | 426 |
| All faces of selected parts | 462 | 468 | 20 of 33 | 208 |
| All faces split into triangles at original vertices | 462 | 1,373 | 33 of 33 | 0 |
| Keep planar faces and split the remainder | 462 | 583 | 33 of 33 | 0 |

The last approach kept 418 planar faces and divided 44 into 165 triangles.
The strict test allowed a maximum distance of 10⁻⁸ m from the fitted plane.
For split faces, projection determined the triangle indices only. Construction
used the original XYZ coordinates. Each part retained all its source vertices
within 10⁻⁷ m and had positive volume after orienting it outwards.

These parts had no interior rings. Closure and vertex retention alone cannot
establish that every roof, void or volume is faithful to the source. Compare
known volumes, boundary loops and surface coverage on further CityGML and
CityJSON examples before adopting this method. Include a deliberately incomplete
part and verify that it remains visible and is reported as open.

### What causes repeated OSM work?

For a fixed 0.001° square, a local HTTP test returned successful empty results.
Buildings and Roads took one combined request. Adding Water made three separate
requests for Buildings, Roads and Water. Repeating all three took zero requests.
This isolates the effect of changing categories. Verify reuse with populated
responses, multi-category features, expired data and interrupted loads as well.

The original 100 × 100 road grid formed one connected group. Its 100,000
coordinates exceeded the previous 65,536 limit. The [first-load comparison](#first-load-of-a-road-network--2026-12-13)
uses the same grid with batched unions.

## STAC and wrapped CityJSON delivery — 2026-12-11

The Release build completes with zero warnings/errors and all sixteen automated
suites pass locally. `stac-building-check` adds 17 cases and
`cityjson-feature-api-check` adds 13, including the 3DBAG CityObject-count and
empty-intermediate-page profile. Both suites run in macOS and Windows CI.
Component GUIDs and ordered input/output names remain unchanged.

| Live source-reader check | Observed result |
| --- | --- |
| Niedersachsen root + `lod2`, Hannover WGS84 bounds `9.735,52.370,9.736,52.371` | One 49,838,412-byte CityGML tile, 13 buildings / 696 surfaces; repeat reused the checksum-validated file |
| 3DBAG, native EPSG:7415 bounds `85000,446000,85030,446030` | Six building/part sets / 148 surfaces; repeat reused its page |
| 3DBAG, native bounds `85000,446000,85600,446600` | Two pages, 154 building/part sets / 10,055 surfaces; repeat reused both pages |

Additional native Rhino 8.16 / arm64 .NET 7 SDK checks invoked the LoD2 component's
source/conversion backend using isolated development assemblies. The Hannover
area in EPSG:25832 produced 295 valid Breps after surface filtering and duplicate
removal. The small 3DBAG area in EPSG:28992 produced 15 valid Breps. Only temporary
owned Grasshopper documents were created and removed; no geometry was baked and
existing model objects were retained.

These SDK checks do not replace normal Grasshopper task-solver, saved-definition,
installed-package or native Windows acceptance. The existing installed test build
was left in place. The recorded counts come from direct backend invocation.
Complete multi-layer alignment and vertical-reference comparisons remain separate
checks.

## Recorded runtime check — 2026-11-02

All eleven console suites also passed using the arm64 .NET 7.0.0 runtime bundled
with Rhino 8.16 (`8.16.25042.13002`) on macOS, against source commit `c9d5e40`.
An isolated temporary test project compiled the existing Sandbox sources for
`net7.0` and referenced Core's existing `net7.0` target. This included all 52
correctness and 52 service-reliability cases; the Release build had no warnings
or errors. Project targets and the installed plugin were unchanged.

This was standalone console execution using Rhino's bundled runtime. It did not
run inside Rhino or Grasshopper, so it does not complete the interactive,
installed-package, preview, material, baking, saved-definition or model-unit
checks below. The native results below provide additional macOS evidence;
Windows host checks remain pending.

## Native macOS results — 2026-11-02

Tested the development code at `c9d5e40` in Rhino 8.16 (`8.16.25042.13002`),
Grasshopper 1.0.0008 and .NET 7.0.0 on arm64 macOS. Checks used actual
Grasshopper document solutions and serialization, with viewport and map-helper
inspection. Service requests used small synthetic loopback fixtures; these
results do not establish live-provider coverage or Windows host behavior.

42 functional checks passed:

| Area | Observed result |
| --- | --- |
| Components and saved examples | All ten component interfaces instantiated. All six example definitions opened without archive warnings, and their connections survived save/reopen. |
| Sources | WMS, WMTS, single/multipart WCS, OSM roads, GeoPackage courtyard curves, rotated imagery, COG imagery/terrain and CityJSON model/sequence/template files produced valid geometry. A synthetic ATOM building archive downloaded and produced six surfaces. |
| Interrupted loading | WMS/WCS/OSM body transfers stopped about 1.5 s after a scheduled cancellation and published no geometry. Normal-source retries completed in 0.01–0.19 s. Truncated and oversized transfers produced no geometry. |
| Masks and materials | COG terrain left the masked area open and image pixels retained alpha. WMS and rotated-image bakes retained UVs and texture references after `.3dm` save/reopen. Both textures displayed in Rhino's Rendered mode. |
| Saved state | A WMS definition solved after save/reopen. A saved area took precedence over a different file reference within that study; the browser helper displayed a restored rectangle. |

The initial build had two correctness problems and one diagnostic problem
(corrected in the follow-up below):

- **Model-unit scale:** a 128 m WMS footprint in an EPSG:25833 context remained
  128 model units in metre, millimetre and foot documents. Physical widths were
  128 m, 0.128 m and 39.0144 m respectively. That build did not adapt localized
  output to document units.
- **Selection isolation:** two Grasshopper documents with different stored
  areas shared the helper's live selection. Recomputing the first after restoring
  the second returned the second area.
- **Terrain cancellation text:** cancellation stopped the load and retry worked,
  but the component displayed `One or more errors occurred. (A task was canceled.)`.

## Placement and selection regressions — 2026-11-02

After the corrections, the same Rhino 8.16 / Grasshopper 1.0.0008 / arm64 .NET 7
host repeated the 42 functional cases successfully. Additional native SDK checks
and a browser interaction verified the following:

| Check | Observed result |
| --- | --- |
| Physical dimensions | WMS, terrain, GeoPackage vectors, CityJSON buildings, rotated imagery and OSM roads retained their metre-based physical bounds through millimetres → feet → metres → millimetres. This includes repeated cached raster output and XYZ elevations. |
| Absolute placement | A metric WMS footprint in a millimetre model kept the raw source minimum easting of 392000 and width of 128. Absolute mode deliberately does not convert coordinate numbers. |
| Independent studies | Restoring two different saved areas did not change the first. A live helper update changed only its owning component and serialized that selection. |
| Session lifetime | Removing and re-adding a component created a new browser session; the old session returned HTTP 410. A copied saved component retained its area and received a distinct session. |
| Browser clearing | The helper displayed a restored rectangle. `Clear Rectangle` removed the owning component's output and saved selection while the other definition retained its area. |
| Cancellation | WMS/WCS/OSM stopped in about 1.6 s after scheduled cancellation with no runtime errors or geometry. Normal-source retries succeeded in 0.03–0.24 s. Terrain resource-limit errors showed the useful message without an aggregate-task wrapper. |
| Baking and persistence | WMS and rotated-image bakes retained materials and UVs in a foot document and after `.3dm` reopen. The 128 m WMS footprint measured 128 m before and after save. All six example connection graphs survived roundtrip without archive warnings. |
| Google preview conversion | A synthetic mesh/frame retained placement and texture association after output scaling; the source mesh remained unchanged and bake returned no objects. This used no provider request or API key. |

The Release build has zero warnings/errors, and all twelve console suites pass
locally. `context-state-check` adds 24 offline checks for map-session routing,
clearing/removal and linear CRS units, and runs in macOS/Windows CI. These checks
do not substitute for native host measurements.

A full combined provider study, map-reference metadata cancellation, other
coordinate-system variants, live Google preview with a user-managed key and
Windows Rhino validation remain outstanding. The checklist below covers those
broader requirements; the measured cases do not complete every variant.

## General Checks

- RhinoSpatial builds cleanly from `RhinoSpatial.sln`
- sandbox probes from `docs/TEST_SOURCES.md` still run for at least one bounded WFS GetFeature, WMS GetMap, WCS GetCoverage, one CityGML file, one CityJSON file, one Shapefile, and one GeoTIFF file; capabilities-only checks do not count as full source validation
- the sandbox `tiles-selection-check` passes before manual Google 3D Tiles validation
- the sandbox `ogc-request-check`, `reference-source-check` and `context-state-check` pass before service and local-reference validation
- the sandbox `source-reader-check`, `terrain-mesh-check` and `correctness-check` pass before local vector and terrain validation
- compare a courtyard polygon and a multipolygon in GeoJSON, GML, Shapefile and GeoPackage; all boundary curves should remain with their feature and attributes
- confirm an incomplete terrain file shows an error and publishes no partial mesh; check a valid compressed raster and NoData gaps alongside it
- verify supported coordinate aliases give the same placement, CRS84 stays longitude-first, and AdV source heights are unchanged
- component grouping still reads as `Context / Layers / Sources / Viewers`
- icons load correctly for all components
- `Spatial Context` still acts as the shared starting point
- source outputs still align correctly when used together
- status messaging still feels clear and calm rather than overly technical
- opening saved example definitions does not show Grasshopper IO archive warnings
- old working definitions that still contain removed/renamed component parameters are rebuilt by replacing the affected component once

## Spatial Context

- create a `Spatial Context`
- open the map helper
- select an area
- save the Grasshopper file
- reopen the file
- confirm the selected area persists
- confirm reopening the helper redraws the saved selection
- confirm the saved selection takes priority when a different reference source is still connected
- without a saved selection, connect representative WFS, WMS, and WCS references and confirm the helper fits their advertised service/layer/coverage extent
- repeat with local GeoTIFF, Shapefile, GeoJSON, CityJSON, CityGML/GML/XML, Esri ASCII Grid, and XYZ/CSV paths; also test a mixed folder and a LoD ZIP
- confirm the reference is used only to preload the map and infer an SRS; it must not load source geometry or imagery
- with no reference and no saved selection, confirm the helper opens at a neutral world view rather than Frankfurt
- with no inferable project SRS, confirm the component clearly warns that EPSG:3857 is only a fallback

## WFS

- connect a reference WFS URL
- use `List WFS Layers`
- load one selected layer through `Load WFS`
- load multiple layers directly and confirm output branches stay grouped by layer
- connect a local `.shp` file path directly to `Load WFS` and confirm vector geometry aligns to the same `Spatial Context`
- confirm localized placement still works

## WMS

- connect a WMS URL
- use `List WMS Layers`
- load one selected layer through `Load WMS`
- confirm the image aligns to the same `Spatial Context`
- confirm fallback imagery still works when no custom source is provided; the default should try the sharper OSM-style WMS fallback before the broader NASA imagery fallback
- test at least one WMS layer whose advertised CRS differs from the Spatial Context primary SRS and confirm RhinoSpatial can request a supported alternate CRS when the context provides one

## LoD2 Buildings

- load a supported WFS building layer through `Load LoD2 Buildings`
- repeat with local CityGML/GML/XML, CityJSON, a folder and a supported archive
- confirm buildings align with the shared context and terrain in localized and absolute placement
- confirm saved definitions open with the same component GUID and three inputs/two outputs
- check building and surface grouping, roof geometry and conversion diagnostics; do not treat source coverage gaps as conversion failures
- compare kept source bounds and output Brep bounds when investigating missing geometry
- use a small area inside a dense tile and confirm out-of-context files/buildings are filtered before expensive conversion
- confirm buffered WFS query bounds and final output remain consistent with the selected area
- run `lod2-atom-check`, then load a supported building feed and inspect tile selection, progress and cache/download counts
- repeat an ATOM load normally and from the Grasshopper recompute menu on macOS; confirm progress callbacks do not deadlock the UI
- select an area across a known tile boundary and confirm both required tiles load without a misleading partial result
- repeat the solution and restart Rhino; confirm completed building archives are reused
- compare feed-based buildings with matching imagery and vectors; repeat with another supported context CRS
- confirm missing tile metadata, unsupported archives, service failures and interrupted downloads produce clear errors

Use the [building source catalogue](../docs/TEST_SOURCES.md#lod2--citygml-buildings)
for reproducible provider cases. These checks apply to the supported building
workflow across sources; the cases below retain exact inputs for regression work.

<details>
<summary>Recorded source cases for maintainers</summary>

- Connect `https://gdi.berlin.de/data/a_lod2/atom/` directly to `LoD2 Source`, leave `Layer` empty, and select Museum Island in an EPSG:25833 context. The [integration record](../docs/TEST_SOURCES.md#berlin-atom-integration-validation-2026-11-01) saves exact bounds and expected tile names.
- Select an area crossing northing 5820000 to exercise adjacent building tiles. Compare with matching official vector and imagery sources under the same context.
- Run the bounded Sachsen-Anhalt EPSG:4258 probe: geographic axis order must not produce a false empty result, and enclosing `srsDimension="3"` metadata must produce XYZ rings.
- Load the Rotterdam EPSG:28992 or Den Haag EPSG:7415 CityJSON sample: Dutch RD New XY must use an explicit transform rather than bounding-box scaling.

</details>

## Terrain

- load terrain through `Load Terrain`
- confirm terrain aligns with the same `Spatial Context`
- confirm terrain and LoD2 share a sensible local Z reference in localized mode
- confirm absolute mode still keeps real coordinates when requested
- leave the Terrain URL empty and confirm the global fallback returns usable context terrain for a small study area
- try an intentionally large Spatial Context and confirm the fallback fails quickly with a clear status message instead of hanging Grasshopper
- connect a user-provided WCS terrain source and confirm explicit source data still wins over fallback behavior
- confirm ordinary single-part GeoTIFF responses (NRW/PDOK) and multipart GeoTIFF responses (USGS 3DEP) both produce readable terrain rasters
- use a WCS whose capabilities omit WGS84 bounds and confirm `DescribeCoverage` native bounds still preload the Spatial Context map
- connect a local `.tif` / `.tiff` DEM path to `Load Terrain` and confirm it produces an aligned terrain mesh or a clear non-overlap warning
- compare equivalent corner-origin and center-origin ASCII grids; their terrain vertices should coincide at cell centers and the reference map should fit the full raster footprint
- combine terrain in EPSG:25832 or EPSG:28992 with a different supported Spatial Context CRS and confirm imagery/vector alignment in both localized and absolute modes
- load terrain containing NoData holes and confirm no artificial flat patches or invalid OSM building heights appear; repeat at a resolution requiring downsampling and confirm the last row and column remain included
- confirm incomplete ASCII grids, irregular XYZ spacing, and terrain with no usable surface return clear status messages

## GeoTIFF

- load a georeferenced raster through `Load GeoTIFF`
- confirm raster placement aligns to the same `Spatial Context`
- confirm image/material behavior is usable in Rhino / Grasshopper
- confirm alpha/transparency handling still behaves sensibly
- after a successful load, move the study area off the raster footprint: confirm the no-overlap `Status` appears and the `Image Mesh`, `Material` and `Image File` outputs are empty, with no stale mesh or material in the outputs or the viewport preview
- repeat the same no-overlap solve: confirm the outputs stay empty and the status is unchanged
- move the study area back onto the raster: confirm the image loads again with mesh, material and image file restored
- cancel a solve mid-load: confirm the component shows `Cancelled` and keeps its previous output, and that solving again retries the read

## OSM

- load `Buildings` only and confirm the result is usable study geometry
- load `Road` and confirm the road region is continuous and stable
- load `Water`, `Green`, and `Rail`
- confirm category outputs feel trustworthy
- repeat a load and confirm `Status` reports cached tiles and no new requests; disconnect the network and confirm the loaded area still solves
- confirm a study area beyond the 64-tile budget fails with a clear limit instead of a timeout
- confirm status output stays readable during partial tile failures
- with terrain loaded in the same Spatial Context, confirm building bases sit on the terrain (ring-average elevation plus min_height) and road/water planes follow the terrain average; compare against LoD2 on the same area, and check a sloped spot for floating or sunken footprint edges
- confirm emitted geometry stays inside the selected area (clipping) and that buildings missing from the source data are only the documented skips
- confirm narrow standalone ring fragments remain footprints, and touching-hole repairs that split geometry or fail the re-expansion residual check retain the original feature with a status note
- confirm source-valid boundaries that become invalid after projection form valid Breps with a repair remark, using the pre-cleanup projected area as the reference; multi-part, non-finite, or area-changing repairs must retain the skip diagnostic. Retry the recorded `tile/12299550332` area for the native Brep check

## Google 3D Tiles Viewer

- connect a user-managed Google Maps API key
- enable `3D Tiles Viewer (Google)` for a small Spatial Context
- confirm preview meshes and materials appear aligned to the same area
- confirm status clearly communicates viewer behavior and bounded loading
- confirm the component remains disabled and quiet when Enable is false
- confirm the component is presented as a viewer/reference workflow, not as a bake/export/import workflow
- confirm older definitions no longer expose the removed browser/viewer-window inputs or `Viewer URL` output after replacing the component
- confirm the status reports the selected refinement frontier, candidate count, target geometric error, per-tile projection-frame counts, output bounds, and branch-level parent fallback behavior
- confirm decoded tile attribution appears on the component and in the status output
- confirm replacement parent and child tiles are not displayed together; when a refined branch fails, confirm the affected branch is replaced by its nearest usable parent
- confirm small bounds padding is acceptable when it prevents missing chunks inside the selected reference area
- confirm a small Spatial Context stops traversal near its target geometric error without reaching a traversal safety limit
- in localized mode, connect/solve Google before LoD2 and then repeat with LoD2 before Google; confirm both orders use one shared elevation baseline and remain vertically aligned

## Combined Workflow

- use one `Spatial Context`
- load WFS, WMS, LoD2, Terrain, GeoTIFF, OSM, and Google 3D Tiles reference context in the same definition as far as practical
- confirm outputs align in XY
- confirm localized placement still makes the workflow manageable near the Rhino origin
- confirm terrain/building elevation consistency remains acceptable

## Release Package

- run `scripts/build-food4rhino-zip.sh`
- confirm the generated zip includes the `.gha`, runtime files, `RhinoSpatial.Core.dll`, `README.md`, `LICENSE`, `THIRD-PARTY-NOTICES.md`, and `INSTALL.md`
- run `scripts/build-yak.sh` on a machine with Rhino's Yak CLI available
- confirm the generated Yak package includes the same user-facing docs, including `INSTALL.md`
- confirm ignored staging/package artifacts are not committed


## Service and download workflows (development)

Use [COMPATIBILITY_WORKFLOWS.md](COMPATIBILITY_WORKFLOWS.md) and record the Rhino
version/platform and actual results. These host checks remain pending:

- [ ] Existing saved definitions open without changed GUIDs or parameter-layout warnings.
- [ ] API-root layer listing, explicit multi-collection choice and optional single-collection Layer work in Grasshopper.
- [ ] Paging status distinguishes the user cap, unknown totals and an incomplete/failed page.
- [ ] The recorded terrain-feed single- and two-tile windows load with responsive progress; cancellation and retry work.
- [ ] DGM1 mesh, building roofs and WMS agree in XY and Z under one localized context, regardless of solve order.
- [ ] NoData holes stay open and no seam appears at the terrain tile boundary.
- [ ] ATOM/API references orient a fresh map without geometry downloads, while saved selections retain priority.
- [ ] Direct GeoJSON, Shapefile ZIP and CityJSON URLs load; invalid CRS/companions return clear messages.
- [ ] Repeat the relevant checks on Windows before a public release.


## Building and imagery formats (development)

Use the [building and imagery guide](BUILDING_AND_IMAGERY.md). These native checks remain pending:

- [ ] Open existing definitions with unchanged GUIDs and parameter layouts on macOS and Windows.
- [ ] Load each bundled CityJSON/sequence/template example: one six-surface building at the expected coordinates, with no alternate-LoD overlay.
- [ ] Load the rotated PNG with both sidecars, compare its footprint to matching vectors, clip the study area, and verify UV orientation, alpha, preview and baking.
- [ ] Edit a world file while keeping the raster unchanged; recompute and confirm both placement and reference extent update.
- [ ] Verify embedded rotated/PixelIsPoint DEM alignment and cached OSM/building height sampling in localized and absolute modes.
- [ ] List and load the recorded WMTS imagery through existing WMS components, check the selected layer/matrix diagnostics and compare imagery to buildings/vectors in one context.
- [ ] Confirm WMTS Reference Source reads capabilities without tile downloads and saved selections retain priority.
- [ ] Cancel a tile batch and retry; confirm no partial image is presented and cached results remain usable.

## Remote rasters and GeoPackage (development)

The remote raster and GeoPackage suite covers 43 offline cases.
The [technical reference](../docs/technical/REMOTE_RASTERS_AND_GEOPACKAGE.md) and
[how-to](REMOTE_RASTERS_AND_GEOPACKAGE.md) record source URLs, test bounds, limits
and three reproducible fixtures. Live Sentinel/Copernicus range subsets and the
GDAL public GeoPackage were verified; these are not native Rhino screenshots.

Before release:

- [ ] Open an existing definition in Rhino 8 on macOS and Windows; verify unchanged connections/GUIDs and responsive cancellation.
- [ ] Use the fixture range server: compare imagery/terrain mask holes, correct pixel locations, shared baseline and reload behavior in local/absolute placement.
- [ ] Test public Sentinel and Copernicus windows; inspect materials, clipping and bake from the selected PNG window.
- [ ] List/select both GeoPackage layers, verify courtyard and attribute/feature grouping, sole-layer behavior and multi-layer output branches.
- [ ] Use GeoPackage/COG Reference Source on a fresh map, then confirm saved selections retain priority and no geometry is imported.
- [ ] Test installed-package assembly resolution in Rhino on both platforms. Windows platform-provider sandbox CI is useful but does not replace Rhino host validation.

## Reader integrity and placement

[Reader validation](../docs/technical/READER_VALIDATION.md) documents the original
reproductions and regression coverage. The [reliability reference](../docs/technical/SERVICE_RELIABILITY.md)
describes service loading and planned raster extensions. The native checks below
remain pending.

- [ ] Incomplete scanline/tile reads fail without repeating old elevations or publishing partial terrain.
- [ ] Equivalent GeoJSON/GML/Shapefile/GeoPackage polygons retain courtyard boundaries and feature grouping.
- [ ] Unknown CRS identifiers are rejected; supported short/URN/URL forms resolve consistently without an axis-order regression.
- [ ] A known-length/height study is checked in metre, millimetre and foot documents, including save/reopen and supported bake paths; confirm the intended units policy before changing absolute-coordinate behavior.
- [ ] Packaged assemblies are loaded under the actual supported Rhino 8 host runtimes on both platforms; assess Rhino 9 separately rather than assuming the .NET 10 sandbox proves host compatibility.

## Service reliability (development)

Use the [loopback fixture guide](RELIABILITY_WORKFLOWS.md). These host checks remain pending:

- [ ] Cancel WMS, WCS and OSM during a slow body transfer, retry a normal source and verify that no interrupted asset becomes a cache hit.
- [ ] Change the study area while loading; the older solve must not replace current geometry, preview or terrain sampling data.
- [ ] Check request-size errors, WMS size retry, WCS multipart data and explicitly reported OSM category failures.
- [ ] Start map-reference work, change its source or remove the component, and verify that the superseded request does not reopen or reset the map.
- [ ] Repeat with saved definitions and supported installed assemblies on macOS and Windows; keep unit/scale and baking checks separate.
