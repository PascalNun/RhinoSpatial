# RhinoSpatial roadmap

RhinoSpatial's direction is to make everyday site-context work more dependable: choose one area, connect the project's sources, and work with aligned maps, terrain and geometry in Rhino.

The main source categories are established. Future work will focus on compatibility, output quality, performance and usability within those workflows. See [Working with project data](WORKING_WITH_PROJECT_DATA.md) for user guidance and the [project scope](PROJECT_SCOPE.md) for design principles.

## Released and in development

**0.4.0 is the public release.** It provides the shared study-area workflow, vector and map services, local project data, terrain, LoD2 buildings, OSM and optional Google 3D visual reference. Supported building ATOM feeds can select and download tiles for the study area.

The compatibility work below is merged into `main` for the next release:

| Area | What improves |
| --- | --- |
| Services and downloads | Feature paging, API collection discovery, direct vector/building downloads, terrain ATOM and source metadata |
| Building APIs and OSM | Area-filtered 3D APIs, STAC file selection, wrapped CityJSONFeature delivery, coordinated OSM requests, complete area boundaries and bounded road/water processing |
| Building and image formats | CityJSON detail selection, sequences and templates; affine/world-file imagery; WMTS map services |
| Remote rasters and local vectors | COG image/elevation windows and read-only GeoPackage feature layers |

The development build has automated checks on macOS and Windows. Preview,
materials, baking, installed-package behavior and saved definitions still need
the relevant Rhino checks before publication. The [validation checklist](../examples/VALIDATION.md)
records that work. Merging code into `main` does not change the installed plugin
or published packages.

## Correctness and reliability

Development improves terrain read integrity, courtyard boundaries and coordinate
recognition across the existing source components. Service loads also carry
cancellation, enforce response limits and validate completed downloads before
cache reuse. These changes support the same everyday workflow: load a layer,
inspect it, change the area and retry when needed.

The [technical documentation](README.md#project-direction-and-maintenance) explains
design decisions, measurements and regression evidence. The public
package remains 0.4.0 until a separately validated release.

## Next engineering priorities

### Complete buildings and faster updates

The next priority is to keep buildings intact at the study boundary and make
small changes to an OSM study inexpensive. The [geometry and loading tests](../examples/VALIDATION.md#building-solids-and-osm-updates--2026-12-12)
guide the following work. These are planned changes to the existing components.

1. **Select complete building parts.** Use the study area to choose parts, then
   keep all their roofs, walls, floors and inner boundaries, even where they
   extend beyond the selection. Preserve CityGML references and CityJSON solid
   membership so adjoining parts can each retain their shared wall.
2. **Create closed polysurfaces automatically.** Aim for one valid solid per
   source volume, grouped under its building. Keep flat faces editable and
   split only faces that need it, using the original 3D vertices. Check shared
   edges, openings, orientation and volume. If a part cannot close reliably,
   keep its usable surfaces and report its ID and the reason. Never invent a
   missing wall or fill a courtyard to get a closed result.
3. **Request only missing OSM layers.** Reuse complete, fresh results from
   combined requests. Adding Water to Buildings and Roads should fetch Water
   alone. Turning a layer off should need no download. Retry failed areas or
   layers separately and distinguish incomplete data from an empty result.
4. **Reuse geometry where it is safe.** Measure repeated solves before caching
   decoded building tiles or processed 2D road and water outlines. Bound memory,
   invalidate changed inputs and recalculate placement when terrain or units
   change. For large connected road networks, test overlapping sections and
   check joins, islands and holes against a single continuous result.

Compare source IDs, faces, holes, elevation and volume alongside solve time,
request counts and memory use. Include multipart buildings, courtyards, missing
faces and tile boundaries across several providers. Keep existing Grasshopper
connections and report open parts separately from closed ones.

### Related work

The [reliability design](technical/SERVICE_RELIABILITY.md) records acceptance
checks and efficiency measurements.

| Order | Work | Everyday benefit |
| --- | --- | --- |
| Implemented in development | Consistent cancellation, bounded WMS/WCS/OSM transfers and reliable cache publication | Stop slow work, change the study area and retry without reusing an interrupted download |
| Implemented in development; continue live/native validation | OSM request sharing/backoff, reusable complete relations, incremental merging and bounded geometry groups | Recover missing categories with less repeated work, preserve holes and identify provider delays or processing limits |
| Implemented in development | Area-based CityGML/CityJSON APIs | Connect an advertised 3D API and let the shared area select the buildings |
| Follow-up | Indexed tile directories and custom building APIs | Extend compatibility where a published index or response convention supports reliable placement |
| Planned | Windowed local terrain reads | Read the selected area without allocating a whole TIFF elevation grid |
| Planned | Bounded remote BigTIFF handling | Use supported large raster products through the existing imagery and terrain components |

Check complete studies in Rhino alongside this work, including model units,
actual host runtimes, materials and saved definitions. Units need measurements
under the documented localized/absolute policy. Native validation remains a
release requirement; the .NET 10 Sandbox is not a substitute for the Rhino host.

## Now: validate complete studies

The next release should be judged through complete workflows as well as isolated source tests.

Native macOS checks reproduced incorrect scale in non-metre documents and shared
selection between open definitions. Both are corrected in development. Localized
metric output follows model units; absolute mode retains original numbers, and
each context owns its map session. Terrain cancellation also has clearer diagnostics.
The [native results](../examples/VALIDATION.md#placement-and-selection-regressions--2026-11-02)
record physical measurements, saved-state checks and the remaining validation scope.

- Compare imagery, vectors, terrain and buildings using one shared context, in localized and absolute placement.
- Check saved definitions, map selection restoration, layer choices and cancellation in Rhino.
- Check materials, transparency, image clipping, geometry grouping and supported bake behavior.
- Verify installation and assembly resolution on macOS and Windows.
- Keep Google 3D Tiles a temporary reference preview, with the same shared placement rules.

The [validation checklist](../examples/VALIDATION.md) records the remaining work. Console checks and metadata probes provide useful evidence, but do not establish Rhino visual correctness.

## Next: improve what projects reveal

### Consistent workflows

Keep source components consistent in naming, grouping, status messages and failure handling. Improve recurring friction in complete studies, including saved state and predictable XY/Z alignment. Small, well-evidenced fixes are more useful than a growing set of speculative options.

### More representative sources

Test actual feature, image and elevation requests across different providers, coordinate systems and file structures. Keep changes in shared readers and placement logic where possible. Distinguish missing source coverage from filtering, parsing and geometry-conversion failures.

Continue collecting varied CityGML and CityJSON examples. Retain conservative building conversion: source problems should remain visible rather than being hidden by invented surfaces.

### Reliable OSM loading

Development reuses successful category data, shares matching active transfers and
serializes requests to each server origin with explicit server backoff. Relations
are selected first, then their complete boundaries are resolved once and reused
across tiles/categories. Typed-ID merging retains multi-category features without
repeatedly copying the complete study.

Road and water regions use bounded spatial groups with cancellation between
topology operations. Existing cleanup/smoothing and source detail are retained;
water holes apply to their own feature before union. Courtyards and landscape
holes remain open, and separate water inside an island is preserved. Loading
stages and measurements help distinguish waiting, transfer, parsing and geometry.

Continue testing dense real-world areas and public endpoint recovery. Record the
loaded build, selected area and enabled categories, then compare cold/repeated
bytes, request counts, relation reuse and geometry work. Synthetic checks do not
establish dense-area performance, live completeness or complete Rhino acceptance.
The [OSM reliability reference](technical/SERVICE_RELIABILITY.md#measurements-and-next-osm-checks)
records remaining checks, including explicit resource limits, cancellation,
terrain changes, saved definitions and native Windows behavior.

### Easier building downloads

The existing building source input now supports APIs advertising CityJSON,
CityGML or CityJSON sequences. The [building delivery reference](technical/SOURCE_COMPATIBILITY.md#area-based-building-apis-and-tile-directories)
records NRW loading checks, shared limits and remaining provider differences.
Indexed directories and custom APIs remain follow-ups; manual file/folder imports
remain useful for equivalent official datasets. The [provider review](technical/BUILDING_DOWNLOAD_PROVIDERS.md)
records implemented STAC asset selection and the 3DBAG response adapter, with live
source checks. Other catalogue protocols and asset formats remain separate
compatibility work.

### Useful outputs

Improve road interpretation, figure-ground studies and grouping within the curated OSM workflow. Keep image materials and transparency consistent across raster components. Strengthen terrain diagnostics and shared elevation behavior, while keeping broad fallbacks small and responsive.

### Performance and maintenance

Avoid repeated requests, unnecessary transformations and geometry conversion outside the selected area. Measure costs before adding dependencies, share source/placement logic, and keep the Grasshopper components focused on the user's task.

### Documentation

Keep introductions practical and broad enough to work with different project sources. Explain necessary technical terms where they first matter; keep protocol details, budgets and test commands in reference pages. Update instructions and examples alongside behavior, and clearly separate the public release from development features.

## Later: additions with a demonstrated need

Possible follow-ups include more representative CityJSON variants, additional GeoPackage extensions, or COG arrangements such as BigTIFF after bounded 64-bit remote metadata handling is established. Output refinements should improve a recurring architectural or site-context task.

These are candidates, not promises or reasons to expand the interface before a useful project example exists.

## Dependencies and releases

Use mature libraries for TIFF decoding, topology, coordinate transforms, vector parsing and glTF. Managed image and SQLite dependencies are part of the development build; their licenses and package expectations must stay documented.

Before a release, inspect Food4Rhino and Yak package contents and size, verify intentional assemblies and supported platforms, update notices, and rebuild from the intended commit. The [contributor guide](../CONTRIBUTING.md) and [release checklist](../examples/VALIDATION.md) provide the checks.

## Product boundaries

RhinoSpatial remains a compact toolkit for aligned site context. It should keep a manageable interface, sensible defaults and clear source limitations. A full GIS desktop, unrestricted OSM query editor or large provider browser is outside the current scope. Google 3D Tiles remain a visual reference workflow with no import, extraction, bake, export or offline-cache path.
