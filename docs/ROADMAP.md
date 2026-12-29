# RhinoSpatial roadmap

The next priority is a site model you can keep working on. Change the study
area, replace the survey, add a layer or reopen a definition and the parts
of the model should still fit together. Where data is missing, it should be
clear what you can use and what needs attention.

This page sets priorities for designers and contributors. For the components
you can use today, see [Working with project data](WORKING_WITH_PROJECT_DATA.md).

## Current release

[0.5.0 Beta](https://github.com/PascalNun/RhinoSpatial/releases/tag/v0.5.0)
is available through Rhino’s Package Manager, Food4Rhino and GitHub. It covers
maps, project imagery, terrain, vectors, 3D buildings and OSM in one shared
`Spatial Context`. The [package checks](../examples/VALIDATION.md#050-beta-package-checks--2026-12-14)
record the macOS installation, upgrade and example results.

The development version on `main` uses [vector tiles for OSM](technical/OSM_VECTOR_TILES.md)
and can reuse complete road and water surfaces. The [changelog](../CHANGELOG.md)
distinguishes these changes from the published beta. The priorities below
describe proposed work and checks for future releases.

## First priority — reliable placement and recovery

### Keep the site in place

Start with two open Grasshopper definitions covering the same site. Give each
a different terrain source. Load terrain and buildings in both orders, replace
one survey, close one definition and reopen the other.

- Check a known corner and elevation against the survey after each change.
  Repeat in metres and millimetres, near the Rhino origin and with
  `Use Absolute Coordinates`. Preserve the original numbers in absolute mode.
- Keep the local elevation reference consistent across terrain, buildings and
  OSM. A failed replacement must never leave another layer silently sampling
  an old survey. Release unused terrain data when its study closes.
- Repeat across a tile boundary with missing elevation samples. Keep gaps
  visible and distinguish an unknown height reference from a horizontal
  coordinate mismatch.

These checks come before changes to how much terrain is read. A smaller
selection can have a different lowest point from the full survey.

### Make a failed load easy to correct

Give `Status` a consistent first line across components. Say what loaded,
what is missing and what the user can do next. Distinguish an empty study
area, unsupported coordinates, incomplete downloads, processing limits
and geometry that could only be partly converted.

Start with `Load GeoTIFF`. Interrupt a local read, restore access and retry
without changing the file or reconnecting the input. The component should
read the image again. Repeat with a slow service and change the study area
midway through the request. Only the latest selection should reach the model.
Keep complete layers available where their inputs still match.

Use the same small study to measure each component before changing it.
Separate transfer, reading, geometry construction and display. Record the
first load, an unchanged repeat and a change to one layer. This shows which
work a normal edit actually repeats.

## Second priority — useful geometry and responsive editing

### Complete buildings and faster updates

For `Load LoD2 Buildings`, distinguish a closed polysurface, an open part
with usable faces and a face that could not be built. Make the affected
part easy to find by branch and source identifier where available.

Use the [building comparison](../examples/VALIDATION.md#lod2-face-recovery--2026-12-14)
to investigate the remaining failed faces and open parts. Check courtyards,
short roof edges, shared walls and internal voids across CityGML and CityJSON.
Preserve openings, original corners, part ownership and branch order. Leave
ambiguous boundaries open rather than inventing a wall or roof.

Measure an unchanged solve and a small shift of the study area. Compare time
spent finding files, reading parts, constructing Breps and joining faces.
Reuse unchanged work only when the source revision, placement and geometry
settings still match. Compare the result with a fresh import.

### Read only the terrain the study needs

Reject files outside the study area before decoding their elevations. Start
with [local and ATOM terrain windows](technical/SERVICE_RELIABILITY.md#proposed-local-terrain-windows),
then extend the same selection rules to large text grids. Keep enough samples
around each edge for height sampling and adjacent meshes.

Compare elevations, mesh edges, missing values and local zero against the
full reader. Include rotated grids and a low point outside the selection.
Measure decoded blocks and peak memory on a small site within a large file.

### Keep dense studies editable

Time the first solve, first visible frame, pan and zoom, unchanged recompute
and bake separately. Compare preview off, wireframe and shaded views in the
same document. Start with dense roads, then repeat with buildings and terrain.

If display dominates, test smaller preview meshes while keeping the original
Rhino geometry for downstream components and baking. Check narrow openings,
islands and seams at close range. Compare the [road benchmark](technical/OSM_VECTOR_TILES.md#managed-road-benchmark)
with Rhino output before and after the small-opening filter. Record foreground
and background runs separately when investigating timeouts.

## Third priority — easier site studies

| Design task | Next improvement | Check in Rhino |
| --- | --- | --- |
| Prepare a site plan | Keep layer names, feature identifiers, attributes and boundaries together through filtering and baking. | Compare parcels with holes from a service and a local file. Select a baked parcel and trace it back to its source. |
| Place a survey or orthophoto | Make clipping, transparency and texture placement consistent across `Load WMS` and `Load GeoTIFF`. | Check image corners against parcel lines. Replace the image or its positioning file, then save and reopen the model. |
| Change a project source | Explain which source sets the map extent, which saved selection is active and which layers need refreshing. | Replace `Reference Source` without losing the saved study area or unrelated layer choices. |
| Compare the model with its surroundings | Check the Google 3D Tiles reference against terrain and buildings as detail changes. | Inspect edges and elevation while navigating. Keep the viewer temporary and visual only. |

Use the [existing examples](../examples/README.md) to walk through three
studies. Start with an orthophoto and parcels, combine terrain and buildings,
then compare a dense urban study with a smaller selection. Include the
expected result, a placement check and a recovery step in each walkthrough.

## Further source support

Prioritize sources that remove a manual step across several projects.

1. **Indexed building downloads.** Use a published tile index or documented
   grid to select intersecting files. Compare automatic selection with a
   manual download across a tile boundary. Keep manual import available
   when placement cannot be established. See the [provider review](technical/BUILDING_DOWNLOAD_PROVIDERS.md).
2. **Large remote imagery and elevation files.** Bounded remote little-endian
   BigTIFF is implemented on `main`, including directories and tiles beyond the
   4 GiB boundary; the `remote-bigtiff-check` suite verifies that only the
   required ranges are read and that a changed file triggers a fresh request.
   Big-endian BigTIFF remains an explicit limitation. Remaining work is native
   Rhino verification against a real large remote source.
3. **Additional formats.** Extend [building formats](technical/BUILDING_AND_IMAGE_FORMATS.md)
   and [GeoPackage support](technical/REMOTE_RASTERS_AND_GEOPACKAGE.md) when
   a reproducible project file demonstrates a gap. Add the smallest useful
   case to the [source catalogue](TEST_SOURCES.md).

## Before the next release

Run the [validation checklist](../examples/VALIDATION.md) with the packaged
build in Rhino 8 on macOS and Windows. Native Windows installation and a
side-by-side visual comparison of a complete live study remain outstanding.

- Check a clean install and an upgrade from 0.5.0. Open existing definitions
  and verify component identities, connections, settings and output branches.
- Run a complete study with live sources and a repeatable local equivalent.
  Change one input at a time. Cancel, retry, bake and reopen both the
  Grasshopper definition and Rhino model. Check units, materials and attributes.
- Compare first and repeat timings, transfer size and peak memory on the same
  machine and selection. Record geometry differences alongside timings.
  Keep automated results separate from observations in Rhino.
- Check package contents, dependencies and [third-party notices](../THIRD-PARTY-NOTICES.md).
  Review the guides and examples against the packaged build using the
  [documentation guidelines](../CONTRIBUTING.md#write-documentation-for-the-user).
  After publication, verify the default download on GitHub, Food4Rhino and
  Rhino’s Package Manager.

The [project scope](PROJECT_SCOPE.md) explains how new capabilities fit the
existing components and the shared study area.
