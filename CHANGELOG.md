# Changelog

RhinoSpatial improves its established source categories through real project use. Earlier releases remain documented on [GitHub Releases](https://github.com/PascalNun/RhinoSpatial/releases).

## Unreleased

### Placement and correctness

- **Shared terrain and elevation caches:** cached terrain rasters and elevation baselines are now kept separate for each open Grasshopper definition. Two definitions covering the same site with different terrain sources no longer sample each other's survey or baseline, in either load order. Changing the terrain source drops the previous raster right away, so a failed replacement cannot leave buildings or OSM layers silently sampling the old survey; the established elevation baseline is retained so local heights stay stable. Closing a definition releases its cached terrain and baseline, and a superseded or cancelled terrain solve can no longer publish into the shared cache after a newer solve has started.
- **Load GeoTIFF:** a failed read is no longer cached. After a transient file or access problem, solving again with the unchanged input reads the image again instead of repeating the cached error.

### Sources and workflows

- **Spatial Context:** the universal EPSG:3857 fallback (no project SRS or reference metadata provided) is reported as an informational remark in `Status` instead of an orange warning bubble, because it is the designed default rather than a problem; genuine metadata problems still raise warnings. The browser map helper no longer shows the confusing "has not passed a preferred SRS yet" note when no SRS was passed, and its side panel scrolls within itself so opening Manual Copy Values no longer pushes the map down. It also normalizes world-copy longitude intervals before publishing geographic and projected bounds, while genuinely wrapped antimeridian selections are rejected explicitly.

- **OSM:** load curated context from pre-rendered vector tiles instead of Overpass queries. The built-in source is OpenFreeMap (no API key, global coverage); the `OSM URL` input now takes a TileJSON URL or a `{z}/{x}/{y}` tile template. Tiles are build-stamped and immutable, cached on disk and in memory, so repeat loads and category changes need no network and loaded areas keep working offline. Fetching is bounded-parallel with per-tile byte limits; zoom 13–14 within a 64-tile budget; network and geometry have separate deadlines that name the stage in timeout messages. Category mapping preserves the curated outputs: rendered building heights with the 4 m default, class-based road widths, water and green exclusions, and the decided handling of hidden building parts, subway rail and road tunnels. `Status` leads with the summary and source, appending raw metrics only with warnings. Definitions that used `OSM URL` as an Overpass endpoint must update it to a tile source. The previous Overpass query path, its request coordination and its relation cache are removed. Category toggles re-decode instead of reusing wrongly filtered cache entries, invalid tile fragments repair instead of crashing a load, and fragment unions skip non-interacting polygons (measured ~40% faster union stage on dense areas). Features with boundary rings outside their footprints are repaired instead of skipped whole. All categories are now clipped exactly to the selected area (previously features were loaded whole, which overloaded studies). The tile provider batches thousands of buildings with identical attributes into single features, so the loader now splits them into individual footprints and reunites duplicate deliveries geometrically (across tile borders and within one tile) instead of trusting provider ids: one invalid outline can only hide its own building instead of a whole batch, stacked duplicates are removed, and the building count in `Status` names individual buildings. Inner rings that touch their outer ring (degenerate slivers, courtyards open to the outside) are shrunk by about a millimetre during the load, because Rhino's planar Brep formation rejects the shared vertices and used to skip those buildings. Road tunnels and other below-grade roads (negative layer) are now excluded like rail tunnels, and the status note counts the excluded below-grade roads. Roads otherwise share one plane; OSM bridges carry no absolute height to elevate them by. An optional attribute enrichment query (Overpass POST, 20-second budget, mirror failover, disk-cached) matches full-tag OSM ways to the tile footprints geometrically: only consistent, unambiguous below-grade matches (negative layer or level) are filtered out, so underground structures such as station concourses no longer appear as overground buildings without risking ambiguous parent/child deletion, and single-value explicit height tags override the tile-rendered heights. If the query fails or times out, the load continues with tile-only data and the status note names the reason. The status also shows enrichment time separately, building skip messages name the footprint location, and a query that failed recently is not retried for two minutes, so repeat solves do not wait again. Large areas are queried in roughly 800 m cells with bounded parallelism and per-cell caching, so first loads of big selections have a chance to succeed where one large query would time out; any cell failure fails the load honestly. Where a matched way maps roof levels, building heights gain 3 m per roof floor on top of the tile-rendered value, because the provider ignores roof levels. Footprints that degenerate at the selection boundary — rings left empty or too short by clipping — are left out with a status note instead of failing the load with an index error, building skip messages cope with footprints that have no usable ring, and a chunked enrichment query that exceeds its time limit reports a timeout rather than a cancellation. When enrichment times out, a bounded newest-first pass over unexpired cached responses can supply geometrically matching attributes above 0.9 coverage; `Status` names the cached source and partial coverage, unmatched buildings stay tile-only, partial cached responses never authorize underground deletion, and other failures keep the original tile-only fallback.

- **OSM decoder:** larger polygon features use spatially indexed ring candidates instead of all-pairs scans, preserving nesting and hole ownership while allowing valid provider batches above the former 4,096-ring limit. The decoder accepts up to 65,536 rings and one million points per feature, with a one-million-comparison guard that reports pathological nesting explicitly.

- **OSM geometry:** valid inner rings that collapse at the established repair tolerance are omitted as degenerate slivers instead of causing the whole building to be skipped. Ownership is checked first so narrow standalone footprints are preserved. Touching-ring repairs that split a hole, create new holes, or fail the 2% re-expansion residual check retain the original geometry and report the rejected repair; outer footprints, tags, roads, and ordinary courtyards are preserved.

- **OSM road topology:** large connected road groups can subdivide their original buffered contributors before the first union, while hole-rich merged networks retain bounded tiling after a continuous buffer limit. Tiles include a shaping halo and are reassembled in bounded batches. Default hierarchical assemblies above 524,288 input points can use directed coverage stitching and selective post-smoothing approximation, with per-collection managed indexes bounded at 2,000,000 entries. The accepted approximation limits remain 0.01 projected map units of vertex deviation and 1e-5 relative area residual, with a visible `Status` disclosure. Every final plan must resolve to one valid planar geometry within the aggregate assembly output allowance; unmerged collections and over-budget results fail explicitly, while ambiguous tile subsets are rejected in favor of a complete whole-region fallback or an honest error instead of publishing partial or partitioned geometry. Reduced custom budgets and cancellation still stop without partial output, and customized assembly caps remain literal. A legacy binary union that rejects nearly coincident nodes gets one unary-overlay retry under the same checks. The geometry suite now has 47 cases. All four managed scenarios completed twice with valid outputs, identical aggregate metrics and zero failures. Small and countryside comparisons passed; medium and large retain explicit `incomplete` outcomes at the documented reference-input and symmetric-difference caps. The large dominant group reduced 1,232,647 smoothed points to 956,005 and passed an independent full-resolution topology, deviation and area comparison. The [technical reference](docs/technical/OSM_VECTOR_TILES.md#road-topology-and-numerical-recovery) records both iterations, stage timings, allocations, comparison limits and the native Rhino checks that remain required.

- **OSM efficiency:** multi-cell attribute enrichment now stops queued and active sibling requests after the first non-timeout cell failure, observes every worker, and rethrows the original error instead of waiting for unrelated cells. A published cell error takes priority over a sibling timeout unless the total deadline had already expired; user cancellation is checked on both early and drained paths. Timeout-only draining, cached fallback, successful-cell caching, and failure classification are preserved. Private road-tile intersections avoid revalidating large, already checked intermediate geometry while retaining explicit tile-bound checks and small-box validation, without changing overlay order, public input validation, coordinate budgets, cancellation, or output checks. Regression coverage includes a blocked-sibling HTTP 504, a mixed cell-error/timeout completion, multi-cell timeout fallback, invalid and degenerate tile bounds, and invalid public intersection inputs. Large road merging and shaping remain the dominant geometry cost; these changes do not claim a universal speedup.

- **OSM correctness and cache freshness:** building enrichment now uses mutual footprint coverage, supports study-boundary-clipped parent ways, and leaves conflicting matches unchanged instead of letting a small underground part delete its parent. Mixed or unparseable underground levels preserve the building; deletion requires more than 0.9 coverage of both geometries and no significant above-ground alternative, while partial cached responses cannot authorize deletion. Tile budgets are checked before list allocation or HTTP requests. HTTP-200 Overpass error remarks, malformed response structures, invalid IDs/coordinates/tag containers, overflowing MVT reads, and out-of-range tile coordinates are rejected; poisoned enrichment entries and corrupt disk tiles are refreshed, warm memory entries obey reduced byte limits, and valid empty responses remain valid. Custom tile sources and successful enrichment responses expire after seven days by default; disk-to-memory promotion preserves the original timestamp. Invalid road/rail lines are rejected before grouping or merging, produce category-specific diagnostics, and mark the affected category incomplete so partial plans are not reused as complete. TileJSON discovery and transfer attempts are included in request metrics. The five OSM suites now contain 141 deterministic cases.

- **OSM projected boundaries:** a source-valid building or green-area ring that becomes invalid after projection now gets a conservative zero-buffer repair. The repair compares against the projected vertices before cleanup, must produce one polygon without new holes, and must preserve finite area within numerical tolerance; the repaired ring is used for the Brep and reported as a remark. Invalid source rings, multi-part repairs, and area-changing repairs keep the existing diagnostic.

- **OSM coastal water:** assembled `class=ocean` polygons now reach the Water output. Valid fragments are clipped through checked intersections and stitched in bounded groups, preserving land holes and nested water islands. Invalid fragments are reported, over-budget connected regions fail without truncated fallback geometry, and wrapped antimeridian selections remain an explicit unsupported case. Equivalent world-copy longitude intervals are normalized together before tile selection, clipping and enrichment, so a map selection such as `-216°` loads the same place as `143°` instead of clamping to `-180°`; output geometry is aligned to the resolved context branch before CRS placement. Raw clipping input and emitted output have independent budgets, making candidate order irrelevant. Provenance is assigned per output part: single-contributor parts retain their batch ID, while genuine multi-contributor merges are labeled `tile-stitched` and omit `ProviderId` rather than inheriting an arbitrary identity.

- **OSM complete boundaries:** projected building and green footprints are validated as complete shell-and-hole polygons. Contacting holes receive a bounded selective shrink that preserves the shell, hole count and area within numerical tolerance; post-union water regions receive the same guarded retry before planar Brep creation. Unsafe multi-part or area-changing repairs remain diagnostics rather than silent geometry loss. Invalid shells with holes can use the guarded zero-buffer fallback, and repair hole-pair work now has envelope indexing, cancellation and enforced comparison/operation budgets.

- **OSM plan and attributes:** appended default-off `Plan Curves` and `Attribute Tree` inputs and appended `Plan Curves`/`Attributes` outputs preserve every original port index. Plan curves are flat shared-Z source boundaries and centerlines, not terrain-following curves or plan surfaces. Final geometry carries curated `RhinoSpatial.OSM.*` user strings after unit conversion, with matching optional Grasshopper text branches and baked-object attribute copying. Provider batch IDs are not presented as OSM way IDs.

- **OSM diagnostics and validation:** road budget errors now name the operation and actual/limit point counts, distinguishing a connected road group from a large selection. The retired OSM commands in CI and `CONTRIBUTING.md` were replaced with the active tile, client, mapping, enrichment and geometry suites. Native Rhino legacy-reopen, planar Brep, Plan/metadata and bake/save/reopen checks remain required.

- **OSM plan reuse:** `Status` now names the reason a road or water plan was not cached — incomplete geometry, an ineligible branch layout, or the measured Brep memory against the budget — instead of silently rebuilding on the next solve. The per-layer budget is 128 MiB of estimated Brep data, sized from a 13,103-road study whose plan measures 86.7 MiB; larger layers still run without reuse. An unchanged solve of that study dropped from about 40 s to 0.27 s with zero repeated topology operations, and a 705-road study from 11.7 s to 0.24 s. Reuse duplicates the cached surfaces into the output, so a large cached solve temporarily holds roughly twice the plan's memory.

### Compatibility

- The Grasshopper plugin now also builds a .NET 10 target against the Rhino 9 SDK, and the packaging scripts accept `FRAMEWORK` and `RHINO_APP` overrides for producing Rhino 9 packages. This prepares Rhino 9 support; it is not yet verified inside Rhino 9, and Rhino 8 remains the supported host.

## 0.5.0 Beta

### Sources and workflows

- **Project vectors:** discover OGC API collections, follow supported feature pages, load direct GeoJSON/Shapefile downloads and read local GeoPackage layers. Keep feature grouping and attributes, and report incomplete results and request limits clearly.
- **Maps and imagery:** use WMTS through the existing map components and place world-file TIFF/PNG/JPEG images, including rotated footprints and clipped texture coordinates.
- **Terrain:** load supported ATOM tile feeds as aligned mosaics, retaining missing elevations and rejecting incompatible grids or conflicting overlap heights.
- **Remote rasters:** read supported COG image and elevation windows with bounded byte ranges, suitable overviews and masks. Unsupported files or servers return clear errors without a whole-file fallback.
- **3D buildings:** load direct building downloads and additional CityJSON variants, including detail selection, sequences and geometry templates. Discover supported 3D API collections, request buildings for the shared area, follow pages and reuse validated responses. NRW is verified without an account or API key.
- **OSM:** reuse fresh category/tile results, share identical active transfers and serialize requests to each server origin with explicit server backoff. Select relation IDs first and reuse their complete boundaries across tiles/categories. Merge typed IDs incrementally, retain multi-category features and separate loading, parsing and geometry measurements.
- **Map orientation:** use additional API, feed, WMTS, GeoPackage and COG reference metadata without importing geometry or imagery. Saved selections retain priority.

- **Spatial building downloads:** select intersecting CityGML/CityJSON assets from supported STAC APIs and reuse validated files. Add a native-CRS CityJSONFeature wrapper adapter, including 3DBAG paging/count handling. Retain the existing LoD2 component and source heights.

### Placement and correctness

- Recognize the coordinate identifier advertised by Hessen DGM1 so the selected area loads in the correct location.
- Join complete LoD2 solids in projected metre coordinates. Keep courtyard openings and report parts that remain open. Convert copies of Grasshopper geometry when scaling to model units.
- Recover LoD2 courtyards traced as a single boundary and retain short edges when splitting warped faces. Keep the original faces if joining would merge distinct corners. Identify failed faces in `Status`.
- Read CityGML files and ZIP entries one building at a time. A single building’s extent can no longer exclude the rest of a tile. Larger LoD2 layers can process two buildings at once while preserving Grasshopper branch order and conversion warnings.
- Reuse complete OSM layers when the selection of categories changes. Reuse unchanged road and water surfaces at the current elevation.
- Speed up the first load of connected streets by merging whole roads in batches and smoothing independent blocks separately. Road and water surfaces can now have one Rhino edge per boundary. Check definitions that select edges by index.
- Stop querying a server that repeatedly returns error pages during an OSM load. Keep successful tiles available for the next attempt.
- Keep the available faces of selected LoD2 parts together at the study boundary. Preserve shared walls across solids and accept CityJSON triangles with three distinct vertices. Report skipped faces across files and building APIs.

- Convert localized metric geometry and preview to Rhino model units across source loaders, including cached imagery and elevations. Keep source requests, terrain caches and absolute coordinate numbers unchanged.
- Keep map selections independent between Spatial Context components and definitions. Preserve saved areas in copies, clear them deliberately and reject updates from closed map sessions.
- Report terrain cancellation without the wrapped task error; preserve useful source and resource-limit diagnostics.

- Reject incomplete terrain reads before returning a raster, and validate dimensions and allocation limits before decoding.
- Preserve courtyard boundaries across vector readers, without duplicate rings in nested GML surface patches.
- Recognize supported coordinate identifiers consistently, including EPSG names, OGC URNs/URLs, CRS84 and AdV aliases. Improve projected Shapefile CRS detection and WGS84 UTM transformations; unsupported transformations fail explicitly.
- Keep affine pixel placement and terrain sampling consistent, refresh placement after sidecar edits and read GDAL missing-value metadata correctly.
- Carry cancellation and deadlines through WMS, WCS and OSM loading so interrupted work does not fall back or replace newer output. Reject incomplete Overpass results and avoid caching reduced category results as complete studies.
- Validate downloaded images and coverages before cache reuse, preserve existing texture assets and avoid reusing failed metadata requests. Stream WCS multipart data with less memory and reuse coordinate transformations during conversion.

- Preserve courtyards and holes in OSM building/green output, retain outward building solids and report skipped footprint conversions. Process roads/water in bounded spatial groups with cancellation between topology calls and explicit geometry limits. Apply water holes to their own feature before union, retaining separate water inside an island. Grouping does not automatically simplify or truncate geometry.
- Show active OSM loading/conversion stages, endpoint waits, relation reuse and topology measurements. Retain prepared transforms and stream absolute-elevation averaging without temporary flattened point lists; rebuild placed geometry against current terrain.

### Documentation, dependencies and validation

- Add a [documentation index](docs/README.md), organize technical references by subject and refresh workflow guides around the complete toolkit. Keep provider-specific examples and detailed format information in supporting material.
- Save worked source examples, synthetic fixtures, reproduction commands and observed results in the [example guides](examples/README.md#additional-workflows-on-main) and [test catalogue](docs/TEST_SOURCES.md).
- Document source formats, reader behavior and resource limits in the [technical documentation](docs/README.md#project-direction-and-maintenance). Windowed local terrain reads and remote BigTIFF remain future work.
- Add managed StbImageNext 1.0.0, Microsoft.Data.Sqlite.Core 8.0.32 and SQLitePCLRaw platform providers. Update dependency notices, license texts and package inspection; no new native SQLite binary is bundled.
- Add offline regression coverage for source discovery, file formats, reader correctness and service reliability, with CI on macOS and Windows. Native preview, materials, baking and installed-package checks remain on the release checklist. Component names, GUIDs and input/output layouts are retained.
- Add controlled OSM request-sharing/backoff, complete-relation and grouped-topology cases. Document comparison inputs and measurements separately from live-provider availability, dense-area performance and native acceptance.
- Record native macOS source, cancellation, material and persistence checks. Repeat the original functional cases after correcting document-unit scale, independent map selection and terrain cancellation diagnostics. Include metre/millimetre/foot measurements, live browser clearing, session removal, copied selections and textured save/reopen in feet.

## 0.4.0 — 2026-11-01

Component names, GUIDs and normal input/output connections are retained. Provider-specific compatibility continues to evolve.

### Automatic LoD2 ATOM downloads

- Added ATOM download services to the existing `Load LoD2 Buildings` source input, preserving the component GUID and input/output layout.
- Follow dataset feeds and pagination, select intersecting tiles from supported spatial metadata or declared UTM kilometre grids, and reuse the existing CityGML ZIP import and shared placement path.
- Added persistent validated archive caching, download progress, cancellation/time limits and explicit diagnostics for missing spatial information, failed transfers and unsupported archives.
- Queue progress updates asynchronously to prevent a Rhino UI/Grasshopper worker deadlock during ATOM loading on macOS.
- Diagnose explicitly advertised terrain downloads as unsuitable for the building loader before evaluating their tile grid.
- Recognize standard AdV UTM32/UTM33 horizontal and compound height-reference identifiers while retaining source heights.
- Added deterministic ATOM regressions and live single- and adjacent-tile checks, including download reuse and filtered CityGML parsing. Interactive loading on macOS was confirmed after the progress fix; detailed cross-layer alignment remains on the manual checklist. Exact inputs and results are preserved in the [recorded integration case](docs/TEST_SOURCES.md#berlin-atom-integration-validation-2026-11-01).

### Terrain and vector correctness

- Corrected Esri ASCII Grid cell-center placement and reference extents, optional NoData headers, and wrapped cell values; malformed dimensions and incomplete or excess data now return clear errors.
- Reject irregular XYZ/CSV terrain spacing and non-finite positions instead of distorting their placement.
- Transform terrain from every supported source CRS into the shared context, preserve downsampled raster edges, and leave NoData areas open instead of creating artificial flat surfaces. Unsupported WCS coordinate systems and non-overlapping coverage fail explicitly.
- Prevent missing terrain elevations from being reused as invalid building-height samples.
- Accept GeoJSON null attributes and empty geometries without fabricating origin points; correctly read versioned EPSG URN and URL identifiers.
- Added deterministic source-reader and terrain-mesh regression checks. Rhino/Grasshopper visual validation is still required for the changed terrain output.

### Documentation and package presentation

- Reorganized the README around the architect and designer workflow, with a shorter introduction, clearer installation path, and progressive links into technical detail.
- Added a complete [Component and Source Reference](docs/COMPONENT_REFERENCE.md) so supported formats, inputs, placement behavior, fallbacks, and diagnostics remain available without overwhelming the first page.
- Refreshed the project scope, roadmap, workflow guide, examples, validation notes, and source catalogue to match the established toolkit scope and current terminology.
- Added a self-contained release-package README and corrected package instructions, links, author name, and user-facing metadata.
- Updated version and installation guidance for 0.4.0; the managed Yak package now targets Rhino 8 on macOS and Windows.
- Added contributor/support guidance, issue forms and a pull request template, and included all six regression suites in GitHub validation.

## 0.3.3-alpha — 2026-07-18

### Highlights

- Stabilized Google Photorealistic 3D Tiles traversal around one coherent refinement frontier, with branch-level coarser-parent fallback instead of mixing unrelated detail levels.
- Added geographic bounds checks and richer projection/traversal diagnostics for missing, oversized, or out-of-context 3D Tiles content.
- Made the shared elevation baseline deterministic so Google 3D Tiles, LoD2 buildings, and terrain remain aligned regardless of Grasshopper connection or solution order.
- Broadened Spatial Context reference metadata to cover WFS, WMS, WCS, GeoTIFF, Shapefile, GeoJSON, CityJSON, CityGML/GML/XML, Esri ASCII Grid, XYZ/CSV terrain grids, folders, and LoD ZIP archives.
- Replaced an implicit project location with a saved-selection/reference-extent/neutral-world startup sequence and an explicit fallback-SRS warning.
- Improved WCS coverage discovery and multipart GeoTIFF extraction, WMS/WFS axis and HTTPS handling, LoD2 CRS inheritance, and EPSG:28992/7415 transforms.
- Expanded tested-source documentation, validation checks, tutorial screenshots, and downloadable Grasshopper examples.

### Compatibility

- Rhino 8 and Grasshopper.
- Google 3D Tiles still require a user-managed Google Maps Platform API key and are intended only as visual reference context.
- This remains an alpha release; provider-specific services and unusual CRS/geometry combinations can still expose edge cases.
