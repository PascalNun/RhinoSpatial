# Component and Source Reference

This page is the detailed reference for RhinoSpatial components, supported source formats, placement behavior, fallbacks, and diagnostics. For a shorter introduction, start with the [README](../README.md) or the [visual workflow guide](SHOWCASE.md).

RhinoSpatial is organized around one rule:

**one selected area, multiple aligned spatial layers**

Every loader consumes the same `Spatial Context`, so maps, vector data, terrain, buildings, rasters, OSM context, and visual reference layers can share one Rhino and Grasshopper study space.

This reference covers **RhinoSpatial 0.5.0 Beta**.

For everyday source selection and troubleshooting, start with
[Working with project data](WORKING_WITH_PROJECT_DATA.md). This page keeps the
exact component behavior and technical limits together.

## Component groups

The Grasshopper tab is organized as:

- `Context`
  - `Spatial Context`
- `Layers`
  - `List WFS Layers`
  - `List WMS Layers`
- `Sources`
  - `Load WFS`
  - `Load WMS`
  - `Load LoD2 Buildings`
  - `Load Terrain`
  - `Load GeoTIFF`
  - `Load OSM`
- `Viewers`
  - `3D Tiles Viewer (Google)`

## Spatial Context

`Spatial Context` is the shared area selector and placement context for the whole toolkit.

### Core workflow

1. Connect a Button to `Open Map`.
2. Open the browser helper.
3. Draw or resize one rectangular study area.
4. Return to Grasshopper.
5. Connect the resulting `Spatial Context` to each loader.

The selected area is saved with the Grasshopper definition. When the helper is opened again, a saved selection takes priority over newly connected reference metadata.

RhinoSpatial keeps each component's map selection independent, including
copied components and separately opened definitions. Clearing the rectangle
removes that component's saved area. A map tab belonging to a removed component
cannot change another study; open a fresh tab from `Open Map` after reopening it.

### Inputs

- `SRS`
  Optional manual coordinate-system override. Enter a value such as `EPSG:25832` when the project coordinate system is already known.
- `Reference Source`
  Optional service URL, local file, folder, or supported ZIP archive used only to infer an initial map extent and coordinate system.
- `Reference Layer`
  Optional single service layer or coverage name. Local files do not normally need it. If multiple entries are connected, RhinoSpatial uses the source-wide extent instead.
- `Open Map`
  Opens the integrated area-selection helper. Connect a Grasshopper Button.
- `Use Absolute Coordinates`
  Keeps original source coordinates when `True`. The default `False` localizes data near the Rhino origin.

The component returns one `Spatial Context` output for all aligned source and viewer components.

Localized geometry in a supported projected CRS is
converted to the active Rhino model's length unit, including elevations. Source
bounds, network requests, saved context text and terrain samples stay in CRS
units. Output conversion uses geometry copies so repeated solves and cached
imagery do not accumulate scale. Standard metre, millimetre and foot documents
are covered by native tests. Custom and unitless documents require a standard
length unit for this localized workflow.

Absolute mode preserves raw coordinate numbers. Geographic XY values remain
angular; choose a projected CRS for physical modeling. See the
[coordinate guide](WORKING_WITH_PROJECT_DATA.md#keep-coordinates-and-heights-consistent).

### Reference Source behavior

`Reference Source` helps the map open near the project. It does not import the referenced geometry, imagery, buildings, or terrain.

Supported reference metadata includes:

- WFS, WMS, and WCS service URLs
- OGC API Features landing/collection metadata, ATOM feed coverage and WMTS capabilities
- GeoTIFF
- world-file TIFF/PNG/JPEG imagery, local GeoPackage catalog extents and remote COG headers
- Shapefile
- GeoJSON
- CityJSON
- CityGML/GML/XML
- Esri ASCII Grid
- XYZ/CSV terrain grids
- folders containing supported files
- LoD-oriented ZIP archives containing GML/XML/GeoJSON/CityJSON

The startup order is deterministic:

1. restore a saved map selection;
2. otherwise fit a readable `Reference Source` extent;
3. otherwise show a neutral world view.

If no project coordinate system can be inferred, the component reports in `Status` that `EPSG:3857` is only a global fallback. This is the universal default working as designed, so it appears as an informational remark rather than a warning bubble; genuine metadata problems still raise warnings. The component does not silently assume a project location or local coordinate system.

### Localized and absolute placement

Localized placement is the default because very large real-world coordinates can cause display and modeling problems in Rhino. All sources connected to one context use the same relocation logic and remain aligned near the origin.

Enable `Use Absolute Coordinates` only when the definition needs the original source coordinates. Absolute mode keeps real XY and Z coordinates where the source provides them.

Terrain, LoD2 buildings, and localized Google 3D Tiles participate in one shared elevation baseline. The component that solves first may establish that baseline, but connection or Grasshopper solution order must not change the final vertical alignment.

## Layer discovery

### List WFS Layers

Connect a WFS service URL, an OGC API Features root or collection URL, or a local `.gpkg` file to list the available layers. For OGC API Features, the component follows the advertised links to find collection IDs and titles. Each output entry combines the layer name and title. Use `List Item` to select one layer, or explicitly merge several entries for a multi-layer WFS request.

Public interface:

- input: `WFS URL`
- output: `Layer` list in `name | title` form

### List WMS Layers

Connect a WMS service URL to inspect its imagery layers. You can also use WMTS capabilities URLs. Use `List Item` to choose the layer needed by `Load WMS`.

Public interface:

- input: `WMS URL`
- output: `Layer` list in `name | title` form

Most local files can be connected directly to their loader. A GeoPackage can contain several feature layers; use List WFS Layers to select them when needed.

## Load WFS: vector and feature data

Use `Load WFS` for parcels, planning layers, boundaries, roads, building footprints, points, and other feature-based vector data.

The public component name is retained for Grasshopper compatibility, but the accepted source category is broader than WFS:

- WFS service URLs
- OGC API Features collection or items URLs; the loader also accepts API roots and collection lists
- direct GeoJSON URLs and ZIPs containing GeoJSON or complete Shapefile companion sets
- local Shapefiles (`.shp`)
- local GeoJSON (`.geojson` or GeoJSON `.json`)
- local GeoPackage feature layers (`.gpkg`)

Public inputs:

- `WFS URL` — a supported service, direct download, or local vector-file path
- `Layer` — one or more layer entries; optional for a single OGC API collection or sole GeoPackage feature layer and ordinary single files; choose explicitly for multiple collections/GeoPackage layers
- `Max Features` — request limit; the default `0` requests all available features within the bounded query
- `Spatial Context` — the shared selected area and placement context

The `Geometry` output is a tree grouped by layer and feature.

### Local GeoPackage features

Connect a local `.gpkg` path to List WFS Layers and Load WFS. Catalog names identify
actual feature tables; select explicitly for multiple layers, or leave Layer
empty for a sole feature layer. Read-only queries use a standard advertised RTree
when available, otherwise a bounded scan. Declared EPSG organization codes govern
the CRS; polygon exterior/hole rings remain feature-grouped closed curves, with
points/lines/multi-geometries/collections and string attributes in the existing XY
vector contract. Z/M are not a building/elevation import. Raster tables, editing,
SQL, curved/extended geometry and automatic remote GeoPackage downloads are not
supported. See [limits and saved examples](../examples/REMOTE_RASTERS_AND_GEOPACKAGE.md).

### Typical WFS workflow

1. Connect the service URL to `List WFS Layers`.
2. Choose one layer with `List Item`, or merge only the layers you need.
3. Define the area with `Spatial Context`.
4. Connect the service URL, chosen layer, and shared context to `Load WFS`.

For Shapefile/GeoJSON, connect the file path directly to `WFS URL`. `Layer` can remain empty and is used only as a label when provided. OGC API Features URLs can also be connected directly; RhinoSpatial requests GeoJSON features for the context bounding box.

<details>
<summary>Feature paging, download validation and limits</summary>

`Max Features` is a deliberate per-layer cap. `0` follows available pages within the bounded query. OGC API next links and WFS next links are supported; WFS 2 can also advance `STARTINDEX` by the actual returned count. Duplicate ids are removed. Identical records without stable ids remain separate, with a deduplication caveat; declared GeoJSON CRS changes between pages are rejected. Repeated pages, failed required pages and known incomplete responses fail explicitly instead of returning partial selections. Without a matching total, the status states that completeness cannot be independently verified. Legacy WFS without next links cannot be assumed pageable.

Pagination has safety limits of 100 pages, 100,000 unique features, 128 MiB total text and two minutes; a single response is limited to 16 MiB. Hitting a safety limit while more data is advertised returns an error; hitting the user's cap is reported as intentional. These bounds apply to service paging, not a promise that every server implements filtering correctly.

Direct vector downloads are limited to 128 MiB compressed, 256 MiB per expanded file and 1 GiB expanded per archive. ZIPs require `.shp`, `.shx`, `.dbf` and a resolvable `.prj` for each imported Shapefile. Unsafe paths, symlinks, duplicate paths and incomplete transfers are rejected. Validated payloads persist under `RhinoSpatial/VectorDownloadCache`; revisionless URLs refresh after one day. Source JSON is inspected by content, and GeoJSON may contain a FeatureCollection or a single Feature. Unknown declared CRS metadata fails rather than assuming the context.

</details>

### Outputs and parsing

- polygon and line features become Rhino curves;
- point features become Rhino points;
- geometry is grouped by layer and feature in the output tree.

RhinoSpatial prefers GeoJSON where available and falls back to GML where needed. Local GeoJSON defaults to `EPSG:4326` unless it contains a readable older named `crs` member.

GeoJSON features may have `properties: null`. Empty coordinate arrays produce no geometry; they never create a point at the origin. Older named CRS identifiers support EPSG codes in short, URN, and OGC URL forms, including identifiers with a separate version segment.

The compatibility-oriented WFS path retains established EPSG:4326 XY behavior and handles confirmed EPSG:4258 latitude/longitude services explicitly. Provider-specific axis order, geometry encodings, and response formats can still require compatibility work.

## Load WMS: maps and imagery

Use `Load WMS` for orthophotos, aerial imagery, map layers, and raster overlays delivered by a Web Map Service.

### Typical workflow

1. Connect a WMS URL to `List WMS Layers`.
2. Choose one requestable layer.
3. Define the area with `Spatial Context`.
4. Connect the WMS URL, layer, format, and context to `Load WMS`.

You can also use WMTS through these existing components. Use a WMTS capabilities URL with `List WMS Layers` and `Load WMS`; the selected layer uses advertised matrix sets, styles, dimensions and PNG/JPEG formats. `GetMap URL` returns the tile request URLs in WMTS mode. Runtime status reports the selected matrix, resolution, native CRS and tile count.

One component requests one WMS/WMTS layer. Use several components when multiple image layers should remain explicit.

Public inputs:

- `WMS URL` — optional service URL; leave empty for the built-in fallback sequence
- `Layer` — optional requestable layer name; leave empty to let RhinoSpatial choose a usable layer
- `Spatial Context` — the shared selected area and placement context
- `Format` — requested image MIME type; defaults to `image/png`

### Outputs

- an aligned image mesh;
- a Rhino display material with the downloaded image attached;
- the cached image path;
- the final `GetMap` request URL.

If the URL is empty, RhinoSpatial uses an ordered orientation fallback: it first tries a sharper global OpenStreetMap-style WMS and then broader NASA GIBS imagery. Fallback imagery is quick context, not a substitute for official or project-specific imagery.

When a layer does not support the context's primary SRS but advertises another coordinate system already known by the context, RhinoSpatial may request the supported alternative and place the result back into the same local study area.

WMS 1.3 geographic requests use the authority axis order required by the standard.

<details>
<summary>WMTS requests, cache behavior and limits</summary>

WMTS supports KVP GetTile and advertised REST templates. It chooses a resolution near a 1024-pixel study view within 64 tiles and 4,194,304 mosaic pixels (8192 per axis). Limits are 4 MiB per tile, 64 MiB per batch and two minutes per mosaic. Matrix limits and geographic axis order are respected; unsupported CRS, ambiguous dimensions and failed required tiles return explicit errors. Dimension defaults are used; an explicit source-URL query value can select a dimension without a new component parameter. Completed PNG mosaics persist under `RhinoSpatial/WmtsCache`, expire after one day, and are checked against SHA-256 before reuse. Delete the cache while idle to reclaim space. No partial mosaic is published after a required tile failure.

</details>

## Load GeoTIFF: georeferenced rasters

Use `Load GeoTIFF` for a local georeferenced image such as an orthophoto, map export, satellite image, or other raster that should align with the selected study area.

Connect a GeoTIFF path and the shared `Spatial Context`. You can also use world-file TIFF, PNG and JPEG imagery. PNG/JPEG and ordinary TIFF need a matching world file (`.pgw`, `.jgw`, `.tfw`, long-extension variants or `.wld`) and a resolvable `.prj` unless usable geospatial metadata is embedded.

Public inputs:

- `GeoTIFF File` (`GeoTIFF`) — local georeferenced raster path, or supported remote COG URL
- `Spatial Context` — the shared selected area and placement context

Outputs include:

- an aligned image mesh;
- a display material with the raster attached;
- the source image path;
- a status message.

The file must contain readable geospatial metadata. If RhinoSpatial cannot determine the coordinate system or the raster does not overlap the selected context, it returns a clear warning rather than guessing a placement.

<details>
<summary>Affine georeferencing and pixel placement</summary>

Embedded TIFF georeferencing takes priority. The reader supports finite invertible affine transforms, including rotation, shear and reflection. World-file coefficients refer to pixel centers; GeoTIFF PixelIsArea/PixelIsPoint conventions are honored. Reference extents use all four footprint corners. A bounded mesh grid projects the actual footprint through the shared context, clips it with interpolated UVs, and localizes it without stretching the image over its bounding rectangle. Sidecar changes invalidate cached metadata and component results. A world file without a resolvable CRS fails explicitly.

</details>

### Remote COG imagery

The same GeoTIFF input accepts an HTTP(S) `.tif/.tiff` URL, including URL query
parameters. The client validates byte ranges and a stable representation, selects
usable overviews/intersecting tiles, preserves masks/NoData and writes only the
selected PNG window. Status reports resolution, request count and transferred
bytes. The existing mesh/material/image-path outputs retain affine placement,
UV clipping and localization. Remote inputs revalidate on a new solve. Reference
Source reads headers only; saved selections retain priority. Little-endian
BigTIFF is read with the same bounded ranges; big-endian BigTIFF, striped
files, unsupported masks/codecs and range refusal return explicit errors. See
[the complete budgets and recipes](../examples/REMOTE_RASTERS_AND_GEOPACKAGE.md).

## Load Terrain: elevation and ground surfaces

Use `Load Terrain` to create ground geometry aligned with the same study area as imagery, vectors, and buildings.

Supported sources include:

- WCS services
- ATOM feeds containing supported GeoTIFF, ASC or regular XYZ/CSV terrain tiles
- local GeoTIFF DEM (`.tif` or `.tiff`)
- remote single-band COG DEM via HTTP byte ranges
- Esri ASCII Grid (`.asc`)
- regular XYZ or CSV point grids with x, y, z columns
- the built-in quick global land-elevation fallback

Public inputs:

- `Terrain URL` — a WCS service, terrain ATOM feed, remote COG elevation URL or local DEM/grid path. Leave empty for the global fallback.
- `Coverage` — optional WCS coverage id or EPSG override for local text grids
- `Spatial Context` — the shared selected area and placement context

Outputs are the aligned `Terrain` mesh list and a `Status` message.

`Coverage` identifies a WCS coverage where required. For local text grids it can also provide an EPSG override such as `EPSG:25832`; otherwise RhinoSpatial uses the current context SRS.

GeoTIFF terrain vertices use the same affine pixel centers as imagery, and cached elevation sampling inverts that transform. Rotated local DEMs are supported; terrain ATOM mosaics still require compatible north-up grids and reject other grids explicitly.

Terrain coordinates are transformed from the source SRS into the shared context before localization, including when the source uses a different projected CRS. Unsupported transformations and non-overlapping WCS coverage return explicit errors. Missing elevation samples leave holes in the surface, including during downsampling; RhinoSpatial does not replace them with zero-height terrain. A raster without connected usable cells returns an error.

<details>
<summary>Text-grid conventions and missing samples</summary>

Esri ASCII Grid samples are placed at cell centers, while reference metadata describes the full cell footprint. Matching `xllcorner`/`yllcorner` and `xllcenter`/`yllcenter` headers are supported. `NODATA_value` is optional and defaults to `-9999`. Cell values may wrap across text lines; their total must match `ncols × nrows`. Invalid headers, truncated data, and extra cell values are rejected. These conventions follow the [Esri ASCII raster format](https://help.arcgis.com/en/arcgisdesktop/10.0/help/009t/009t0000000z000000.htm).

XYZ/CSV terrain requires finite, evenly spaced X and Y coordinates. Sparse regular grids retain missing cells as NoData; irregularly spaced samples return an error instead of being stretched onto an artificial grid.

</details>

For terrain ATOM, connect the feed directly and leave `Coverage` empty. Text grids require a declared native feed CRS; GeoTIFFs use embedded metadata. Tiles are selected from supported spatial metadata or explicitly declared UTM grids. Compatible north-up grids are cropped to the study area and merged before mesh construction, so adjacent samples and the elevation baseline remain consistent. Incompatible spacing/CRS/alignment and conflicting overlap heights fail explicitly. The mosaic is limited to 4,194,304 cells and eight million aggregate cropped source samples. See the [terrain feed recipe](../examples/COMPATIBILITY_WORKFLOWS.md#berlin-dgm1-terrain-from-atom) for one recorded example. Downloads use the shared ATOM limits below and persist under `RhinoSpatial/TerrainAtomCache`.

The built-in fallback is intended for small-area orientation and short request times. It fails quickly with a useful status when the area is too large, no usable elevation samples are available, or the request cannot complete promptly. Project work should prefer official or project-specific terrain.

The WCS path supports ordinary single-part GeoTIFF responses and multipart GeoTIFF responses. Where capabilities omit a WGS84 extent, RhinoSpatial can use `DescribeCoverage` metadata to orient the context.

## Load LoD2 Buildings: official 3D building context

Use `Load LoD2 Buildings` for building volumes, roof forms and 3D urban context
from an official or project-specific building dataset. Available detail and
coverage depend on the source. A footprint dataset provides outlines and belongs
in the vector workflow.

One `LoD2 Source` input accepts:

- a LoD2 WFS service URL
- an ATOM download-service URL with selectable CityGML tiles; the loader also accepts supported CityJSON tiles
- an OGC API root or collection advertising CityJSON, CityGML or CityJSON sequences
- a spatially searchable STAC collection with supported building assets, or a supported wrapped CityJSONFeature API such as 3DBAG
- a direct supported building-file or ZIP/GMZ download URL
- local CityGML/GML/XML
- local CityJSON
- a folder containing supported building files
- a ZIP archive containing supported building files

For WFS sources, select a building layer when needed. For ATOM and local data, `Layer` can stay empty or be used as an output label.

Public inputs:

- `LoD2 Source` — supported service/API URL, direct building download URL, local file, folder, or ZIP path
- `Layer` — WFS layer name, building API collection ID when needed, or local output label
- `Spatial Context` — the shared selected area and placement context

Outputs are `Buildings` as a tree grouped by layer and building, plus `Status`.

### Typical building workflow

1. Choose a supported 3D building service, file, folder or archive for the project.
2. Select a small area inside its coverage with `Spatial Context`.
3. Connect the source to `LoD2 Source` and the shared context to `Spatial Context`.
4. Choose a building layer for WFS when needed; leave `Layer` empty for ordinary file or feed loading.
5. Inspect the buildings and `Status`, then compare them with the other study layers.

The same workflow applies across supported providers. The [worked examples](../examples/COMPATIBILITY_WORKFLOWS.md)
and [source catalogue](TEST_SOURCES.md#lod2--citygml-buildings) keep specific URLs,
sample areas and observed results together.

### Area-based building APIs

Connect a compatible API root or collection and select a small study area.
The loader discovers advertised 3D formats, requests the area and follows the
required pages. Leave `Layer` empty for one supported collection; otherwise
enter its ID. No additional component or manual tile selection is needed.

`Status` reports pages, reused pages, building/part sets and conversion results.
Validated pages can be reused for five minutes in session memory. A failed
required page returns an error. Large studies may need a smaller area: limits
include 64 pages, 64 MiB of data and a two-minute load deadline.

Declared source heights are retained without vertical-datum conversion. Check
height references before comparing with terrain. The [compatibility reference](technical/SOURCE_COMPATIBILITY.md#area-based-building-apis-and-tile-directories)
contains exact formats and budgets; the [worked example](../examples/COMPATIBILITY_WORKFLOWS.md#load-buildings-from-an-api)
records NRW inputs. Arbitrary HTML directories and custom API wrappers are not
automatically supported.

### Spatial catalogues and wrapped building APIs

STAC collections list files with geographic coverage. Connect an API root or
collection URL: the component requests items for the shared area, selects a
supported CityGML/CityJSON representation and reuses validated file downloads.
For several collections, enter the ID in `Layer`; for Niedersachsen's API root,
use `lod2`. A collection URL can select it directly.

The 3DBAG adapter follows the same component workflow. Its wrapper contains a
CityJSON header and feature records with a native projected bbox. The adapter
transforms the request and decoded XY into the appropriate coordinate systems,
follows required pages and retains source heights. Ordinary GeoJSON remains a
vector source. The adapter recognizes the 3DBAG 0.1 count convention separately
from ordinary feature totals.

STAC requires advertised GET collection-items links, item bboxes and unambiguous
supported assets. Static catalogues without a spatial items endpoint, POST-only
paging, competing revisions and unsupported CAD/GDB assets return explicit errors.
A tiny study can still require a whole file tile. Downloads are limited to 32 files
and 512 MiB total, with bounded metadata and time limits. No height-datum conversion
is performed. See the [copyable examples](../examples/COMPATIBILITY_WORKFLOWS.md#spatial-building-downloads)
and [delivery reference](technical/SOURCE_COMPATIBILITY.md#spatial-catalogues-and-cityjsonfeature-apis).

### Automatic ATOM downloads

An ATOM download service lists data files or tiles. Connect a supported building
feed and the shared context; RhinoSpatial selects the tiles for the study area,
downloads them and loads the building geometry. Completed downloads can be reused.

Choose a feed containing 3D buildings. A provider may publish terrain through a
similar-looking feed, but elevation grids belong in `Load Terrain`. A feed needs
enough spatial metadata to place and select its tiles; an arbitrary list of
download links is not sufficient.

Progress appears on the component. `Status` reports selected tiles, download and
cache use, parsed buildings and conversion diagnostics. A required download or
parse failure returns an error rather than presenting an incomplete study as
complete.

<details>
<summary>Feed coverage, grid conventions and tile selection</summary>

RhinoSpatial follows linked dataset feeds and pagination, then uses the existing
file readers and shared placement path. In the public package, supported building
tiles contain CityGML; the loader also supports the CityJSON variants below.

Tile selection supports GeoRSS Simple boxes/polygons and GeoRSS GML envelopes, including native projected bounds. GeoRSS Simple coordinates are latitude/longitude independently of a dataset's CRS category. GML uses its declared CRS and authority axis order; an omitted CRS defaults to WGS84 latitude/longitude. Relative links and `xml:base` are resolved against the response URL.

Feeds that publish a single dataset extent and many download links need additional tile information. The supported grid convention is a declared square grid size, an EPSG:25832 or EPSG:25833 category, an enclosing geographic extent, and filenames ending in `_EEE_NNNN` with southwest UTM coordinates in kilometres. Coarse enclosing coverage allows a one-declared-tile margin for edge/buffer tiles; distant contradictory grids are rejected. Arbitrary numeric filenames or whole-dataset bounds are never sufficient on their own. A feed with missing, ambiguous or unsupported spatial metadata returns a limitation before downloading building archives. Start from the service feed so its enclosing extent remains available. The [recorded feed case](TEST_SOURCES.md#berlin-atom-integration-validation-2026-11-01) shows how this metadata was checked for one provider.

</details>

<details>
<summary>Download formats, validation, cache behavior and limits</summary>

Building ATOM supports CityGML (`.gml`, `.citygml`, `.xml`) in the public package.
RhinoSpatial supports direct building downloads and CityJSON (`.json`, `.cityjson`),
standard CityJSONSeq (`.city.jsonl`, `.jsonl`) and affine row-major GeometryInstance
templates, including supported ZIP/GMZ containers. Downloaded CityJSON/CityJSONSeq
must declare the header `metadata.referenceSystem`. Downloaded CityGML must declare
a source CRS that can transform into the context. Source coordinates are not
guessed or placed by approximate bounding-box scaling. Supported AdV horizontal
and compound names retain their published heights without vertical-datum conversion;
see [coordinate identifiers](#reader-correctness-and-limits).

Explicit terrain download types return a source-format explanation before building tile selection.

Completed ZIPs persist in the user's local application-data folder under `RhinoSpatial/Lod2AtomCache`. Repeated solutions reuse them, including after restarting Rhino. The cache key includes the download URL and feed entry's `updated` value. With no revision value, archives refresh after one day. Cached length and SHA-256 are checked before reuse. Downloads are written to temporary files, checked for complete transfer and supported readable payloads, and promoted only on success. Failures can be retried; successfully completed tiles remain cached. Delete this cache directory while RhinoSpatial is idle to reclaim space or force fresh downloads. Feed metadata is refreshed after five minutes within the running process.

Limits are 64 feeds, 8 subfeed levels, 50,000 download entries and 32 selected tiles per solution; 512 MiB compressed per archive, 256 MiB per expanded file and 1 GiB total expanded per archive. Feed requests time out after 30 seconds, discovery after two minutes, individual downloads after three minutes and the download batch after five minutes. Reduce the study area or use a more specific spatially indexed feed if a limit is reached.

Connect an ATOM feed to `Spatial Context → Reference Source` to read its coverage
and native coordinate system. Use a service feed containing coverage;
a dataset feed lacking coverage reports that limitation. Reference processing
reads feed metadata without downloading archives. Saved map selections retain
priority.

</details>

### CityJSON detail, templates and sequences

RhinoSpatial reads CityJSON sequences and geometry templates. It selects one
detail level per object. Local files, supported archives and direct downloads use
the same building reader.

<details>
<summary>Detail selection, sequence parsing and limits</summary>

For each CityObject, import all geometry parts at one selected numeric LoD: the highest at or below 2.2, or the lowest higher value if none is available below that threshold. Geometry without any LoD retains legacy behavior; mixing declared and unspecified levels fails because a complete representation cannot be chosen safely. Hierarchy-wide LoD selection and material/texture import are not added.

CityJSONSeq records are streamed with independent vertex indices and shared header transform, CRS and templates. GeometryInstance vertices use the declared matrix followed by the transformed reference-point anchor; template vertices are not quantized a second time. Invalid indices, duplicate building ids, malformed later records and unsupported selected primitives fail explicitly. Limits are 64 × 1024² characters per record, 512 × 1024² stream characters, 100,000 returned building objects and four million selected source surface points. Local/ZIP/direct downloads use the same reader. Reference metadata can stop at a declared header extent without constructing geometry. See the [building format examples](../examples/BUILDING_AND_IMAGERY.md).

</details>

### Filtering and performance

WFS mode requests a small buffered area to reduce provider BBOX edge misses, then keeps buildings that intersect the actual Spatial Context.

For large files, start with a small study area. RhinoSpatial can skip files
whose published extent lies outside the selection. It still needs to read
each intersecting tile, even if you only need one building.

An unchanged solve of a normal local CityGML file reuses its previous verified
result. Each component keeps one bounded repeat entry, keyed on the source
file's path, length and write time, the resolved selection and placement, the
shared elevation baseline, the layer label and the source format. Solving again
with identical inputs skips the scan, parse and Brep construction; `Status`
says the result was reused and reports the repeat key and copy time instead of
the original timings. Grasshopper receives independent copies of the cached
Breps, so downstream edits cannot mutate the cache and Rhino model-unit
conversion still applies at the output. Changing the source file, study area,
context or layer label solves fresh. Only complete solves of fully parsed
sources are retained — a parse failure or dropped file is never cached, while
deterministic conversion diagnostics (failed faces, open parts) on valid
sources are reused with their warning details. An entry is admitted only when
its native Brep memory (`MemoryEstimate`) fits a 128 MiB per-component budget;
the measured reference tile needs about 98 MiB. The revision is re-checked
after the solve, so a file changed mid-solve is not stored. The precise
limitation: a replacement that preserves the file's exact byte length and
last-write time is not detected. Folders, ZIP archives, downloaded tiles, WFS,
ATOM, STAC and building API sources always revalidate and never use this entry;
local CityJSON solves are not cached yet.

RhinoSpatial reads CityGML files and ZIP entries one building at a time.
The loader keeps the original branch order when processing several buildings
together. It selects each part by its horizontal bounds, so a roof or wall
can extend past the study rectangle. When the source
only supplies a group of surfaces, they stay together. This can include geometry
outside the rectangle, especially for irregular footprints.

CityGML solids can refer to polygons by ID within the same building. CityJSON
solids retain their individual boundaries, including interior shells. A shared
wall can appear once for each adjoining solid. Check `Status` for unresolved
references or skipped faces. The [selection checks](../examples/VALIDATION.md#building-part-selection--2026-12-12)
show how to verify the result.

### Outputs and diagnostics

Buildings are converted to Breps grouped by layer and building. The `Status` output distinguishes:

- returned and kept buildings;
- request, query, source, and output bounds;
- converted and skipped surfaces;
- provider coverage gaps;
- local file/context mismatches;
- duplicate or invalid source surfaces;
- conversion failures.

The loader can return a closed polysurface for each solid defined
by the source. Use a projected coordinate system in metres. Your Rhino model
can still use other units in local mode. A single building branch may contain
several solids, separate faces or both.

Read `Status` before measuring volume. It counts closed and unjoined parts.
For up to five conversion failures it identifies the building, part, shell
and face. A courtyard can remain open through a closed building, even when
the source traces both boundaries in a single loop.

If a wall is missing, a boundary crosses itself or joining would move distinct
corners together, the usable faces stay on the building branch. The loader
leaves gaps open. Separate internal shells and collections of surfaces without
a declared solid also remain separate.

<details>
<summary>How the loader checks a solid</summary>

Shared vertices are transformed once per building. Planar faces retain their
boundaries. A planar loop that retraces a connecting edge can define a
courtyard when it separates into two valid, nested loops with opposite winding.
Warped faces can split into triangles using the original vertices. If short
edges or collinear corners prevent a split, the loader can retry with a tighter
tolerance or different diagonals. A split is limited to 4,096 vertices per
face. The loader attempts one join
per eligible part, up to 2,048 faces and 16,384 edges, with a 1 mm tolerance
before conversion to model units. The result must be one valid, closed,
manifold polysurface with matching face and loop counts, outward orientation
and positive volume. Each distinct corner must match a separate vertex within
0.0000001 m to allow for rounding. These checks cannot verify source heights.

</details>

## Load OSM: lightweight contextual geometry

Use `Load OSM` for fast OpenStreetMap context and figure-ground, black-plan, or general site studies.

The component loads pre-rendered OpenStreetMap vector tiles. The built-in source is OpenFreeMap (no API key, global coverage, regenerated on the provider's schedule); `Status` names the source host, zoom and tile count. Build-stamped provider tiles are immutable and cached on disk and in memory, so repeat loads and category changes need no network, and a loaded area keeps working offline. Explicit custom tile sources expire after seven days so mutable URLs are refreshed.

Public inputs are:

- `OSM URL` — optional tile source: a TileJSON URL or a `{z}/{x}/{y}` tile URL template, for example for a self-hosted or paid provider. Leave empty for the built-in source. Definitions that previously used this input as an Overpass endpoint must update it to a tile source.
- `Spatial Context` — the shared selected area and placement context
- `Buildings` — enabled by default
- `Road` — enabled by default
- `Water` — disabled by default
- `Green` — disabled by default
- `Rail` — disabled by default
- `Plan Curves` — disabled by default; adds flat 2D source boundaries and centerlines at one shared plan elevation
- `Attribute Tree` — disabled by default; adds the curated attribute text tree aligned with geometry branches

Available outputs are:

- `Buildings`
- `Road`
- `Water`
- `Green`
- `Rail`
- `Status`
- `Plan Curves` — empty unless its input is enabled; contains curves, not plan surfaces
- `Attributes` — empty unless its input is enabled

The original input and output indices are unchanged. The two inputs and two outputs are appended for compatibility with existing definitions.

Read `Status` before using the result. It leads with the per-category counts, the source and the data/geometry times, and appends raw request metrics when something needs attention or an explicit geometry recovery path was used. It identifies missing categories or older cached data when a source was unavailable.

Final geometry carries curated `RhinoSpatial.OSM.*` user strings, including category, source type, effective building height and truthful provider-batch identifiers where available. Provider IDs are not OSM way IDs. Merged road and water regions are labeled as merged regions rather than being attributed to an arbitrary source way. Multi-contributor ocean outputs are marked `tile-stitched` and `merged-stitched`, and omit a provider ID; outputs with one known contributor retain it. The optional `Attributes` tree exposes the same records as `key=value` text, with output index, geometry path and item ordinal in each branch. The bake path copies these strings to baked object attributes as well.

`Plan Curves` is a true flat 2D view: building, water and green outer/inner boundaries plus road and rail centerlines share one plan Z. It does not follow terrain point-by-point and does not create additional surfaces. Curve generation is independent of the road/water surface cache.

How the tile source maps to the curated categories:

- Buildings come from the tile building layer with their rendered height; missing heights keep the 4 m default and elevated parts use the rendered minimum height. Features marked as hidden in 3D (duplicate outlines, underground parts) are skipped.
- Roads come from the transportation classes motorway through service, with ramps as link roads. Tiles carry no lane counts, so widths use the per-class defaults. Roads below grade (tunnel tag or negative layer) are excluded, like rail tunnels, and `Status` counts the excluded below-grade roads. All roads share one plane; OSM bridges carry no absolute height.
- Water comes from water polygons (lake, pond, river, canal, reservoir) and assembled `ocean` polygons. Ocean fragments are clipped to the selection and stitched in bounded groups before the normal water output; land holes and nested water islands remain distinct. Intermittent and tunnel water and swimming pools are excluded.
- Green includes all grass landcover subclasses plus woodland.
- Rail comes from rail and transit line classes (rail, light rail, tram, narrow gauge); subway stays excluded, as before.

When buildings are enabled, the loader also runs an optional attribute query for the selected area (Overpass, 20-second budget, mirror failover, disk-cached) and matches full-tag ways to tile footprints geometrically. Ordinary matches must cover more than 0.5 of both geometries; a footprint clipped by the study boundary can match its full parent way through the covered footprint fraction. Equally ranked candidates with conflicting height or underground tags are left unmatched, so ambiguity cannot delete or re-attribute a building. Single-value explicit heights override tile heights, and mapped roof levels add 3 m per roof floor on top.

Only consistent, explicitly negative `layer`/`level` values authorize underground filtering; mixed or unparseable values preserve the building. Deletion also requires more than 0.9 coverage of both geometries and no significant above-ground alternative, including a parent that fails the ordinary match score. A near-complete clipped underground match remains eligible; a tiny fraction of a large underground way does not. Large areas are queried in roughly 800 m cells with per-cell caching. A timeout makes one bounded offline pass over cached responses, with matching above 0.9 coverage. Partial cached responses can supply attributes but never authorize underground deletion; `Status` names the cached source, coverage and preserved matches. Successful enrichment responses expire after seven days, including timeout fallback. HTTP-200 error remarks are rejected rather than cached as empty results, and an invalid older cache entry is bypassed and refreshed. Other failures keep tile-only data with the reason in `Status`; a recently failed cell query is remembered for two minutes.

Everything is clipped exactly to the selected area: a feature that touches the boundary is cut there, and features whose geometry never enters the area are left out. The tile provider batches many buildings with identical attributes into single tile features, so the loader works on individual footprints: each building outline becomes its own feature, and copies of the same footprint that tiles deliver more than once (across tile borders or within one tile) are reunited geometrically before output. One invalid outline can therefore only affect its own building, and the building count in `Status` names individual buildings. Line fragments are merged per road. Invalid or non-finite road/rail lines are omitted with a category-specific diagnostic, and the affected category is marked incomplete so a partial plan is not reused as complete. The loader picks zoom 13–14 within a budget of 64 tiles per load; the count is checked before tile-list allocation or HTTP requests, and larger areas hit a clear limit. Network loading and geometry processing have separate two-minute budgets, and timeout messages name the stage that exceeded its limit.

Roads and water are merged in groups that can affect one another. Road cleanup
and smoothing still apply. Large connected road groups can use explicitly
approximate bounded tiles before the first union when their input exceeds the
operation budget; hole-rich merged networks can also use tiling after a
continuous buffer limit. Tiles include a shaping halo and are reassembled in
bounded batches. The accepted limits are 0.01 projected map units of vertex
deviation and 1e-5 relative area residual, checked by recorded regressions.
Every final road plan must still merge to one valid planar geometry within the
aggregate assembly output allowance. If it cannot, the component reports the
limit and returns no partial, unmerged or over-budget plan. A numerical
non-noded-intersection failure in the legacy binary union gets one unary-overlay
retry with the same geometry budgets. `Status` names the approximate tiling path
and its accepted limits as details, not as warnings by themselves; it does not
claim a fresh continuous comparison on every load. Cached plan reuse carries the
recovery counts into `Status`, so a later solve retains the same disclosure.
Cancellation and reduced custom limits still stop the operation rather than
returning partial geometry; customized assembly limits are not raised. Each water feature keeps its own holes, so a pond on an island remains
visible. Buildings and green areas retain courtyards and openings. If projection
makes a complete shell-and-hole footprint invalid, a bounded repair first
shrinks only contacting holes; it must preserve the shell, hole count and area
within a small numerical tolerance. A post-union water region gets the same
guarded retry before Rhino creates its planar Brep. Warnings include examples
of features that could not be converted.

Ocean stitching uses checked intersection and union budgets, with separate
input-work and emitted-output allowances. An over-budget connected coastal
region fails explicitly rather than returning unstitched or truncated geometry.
Each output part keeps its own contributor identity; only genuine merges are
marked `tile-stitched` and omit provider IDs. Equivalent world-copy longitude
intervals are normalized together before tile selection, clipping and
enrichment. The map helper publishes normalized bounds, and the loader aligns
the output longitude branch with the resolved Spatial Context before CRS
placement. Selections that genuinely cross the antimeridian are not currently
split or stitched across the wrap; this is a known limitation, not worldwide
coastal coverage. Road budget errors name the operation and actual/limit point
counts so a connected network can be distinguished from a simply large bbox.

Each road or water boundary can be a single closed
polyline edge. If your definition selects individual segments by edge number,
check those selections. Use `Explode` on the boundary curve to get its segments.

The component can reuse completed road and water surfaces, recalculating
their elevation for the current terrain. A changed road width or water boundary
requires a new surface calculation. Cancellation takes effect between
geometry operations. If a [processing limit](../examples/RELIABILITY_WORKFLOWS.md#limits-and-cache-behavior)
is reached, reduce the study area or enable fewer categories.

OSM is community-maintained and should be treated as contextual reference unless the project explicitly accepts it as a source. Tile data can be days old, which is acceptable for context; use official sources when accuracy matters. The component is intentionally curated and should not become a full OSM query editor.

## 3D Tiles Viewer (Google)

`3D Tiles Viewer (Google)` displays bounded Google Photorealistic 3D Tiles as visual reference context.

It requires:

- the user's own Google Maps Platform project;
- an enabled Map Tiles API;
- a user-managed API key and billing setup;
- the shared `Spatial Context`;
- `Enable` set to `True`.

Public inputs are `API Key`, `Spatial Context`, and `Enable`. Outputs are `Status`, `Active`, `Meshes`, and index-aligned `Materials`.

The component requests and decodes temporary preview meshes and materials for the current Grasshopper session. It does not provide baking, export, extraction, offline caching, or reuse as editable project geometry.

### Detail selection and alignment

RhinoSpatial selects one coherent refinement frontier for the study area so replacement parent and child tiles are not shown together. If a refined branch cannot be decoded, the entire affected branch can fall back to its nearest usable parent. Small bounds padding is acceptable when it avoids missing visual chunks around the selected area.

Decoded tile attribution is displayed on the component and included in its status. Projection-frame, bounds, traversal, candidate, and parent-fallback diagnostics help separate provider coverage, decode, and placement problems.

In localized mode, usable Google mesh vertices can establish or reuse the same shared elevation baseline as terrain and LoD2 buildings. Component connection order must not create a vertical separation.

The viewer is subject to the current [Google Maps Platform Terms of Service](https://cloud.google.com/maps-platform/terms), [Map Tiles API Policies](https://developers.google.com/maps/documentation/tile/policies), and [usage and billing rules](https://developers.google.com/maps/documentation/tile/usage-and-billing). Users are responsible for API restrictions, attribution, billing, and policy compliance.

## Coordinate systems and alignment

RhinoSpatial tries to use a source layer's default coordinate system when possible and transforms supported source data into the shared context.

The map helper currently supports the project-selection SRS values encountered most often in testing, including:

- `EPSG:4326`
- `EPSG:25832`
- `EPSG:25833`
- `EPSG:3857`
- `EPSG:27700`
- `EPSG:4283`
- `EPSG:7423`
- `EPSG:7844`

Source alignment also recognizes Dutch RD New `EPSG:28992` and its NAP compound form `EPSG:7415`. These can transform into a supported shared context without becoming map-helper project-selection options.

CRS support is practical rather than exhaustive. When a provider, format, or project coordinate system cannot be handled safely, the preferred behavior is a clear status message rather than a plausible-looking but incorrect placement.

## Source priority and fallback policy

RhinoSpatial generally prefers:

1. user-provided and official project data;
2. broad contextual fallback data for orientation;
3. clear communication whenever fallback behavior is active.

Fallback data should not be presented as equivalent to richer official sources. It should remain bounded and responsive; when a fallback cannot serve the selected context cleanly, it should fail with useful status text instead of leaving Grasshopper apparently stuck.

For representative providers, known limitations, and regression notes, see the [Test Source Catalogue](TEST_SOURCES.md). For release checks, see the [Validation Checklist](../examples/VALIDATION.md).

### Reference metadata details

Local GeoPackage Reference Source uses all feature-layer catalog extents and
transformable declared EPSG metadata without querying geometry. Missing extents
fail rather than trigger a scan. Remote COG Reference Source reads geospatial TIFF
headers through a tighter range budget without decoding/importing pixels. These
follow the existing rule that saved selections take priority. Explicit WGS84 UTM
north/south EPSG:32601–32660 / 32701–32760 are supported transformations; source
heights are not vertically reinterpreted.

## Service reliability

WMS, WCS and OSM accept cancellation through requests, body transfers and retry/fallback paths. Components capture the current solve token, check before publication and use a two-minute overall deadline. Deliberate cancellation stops fallback rather than reporting cached/partial success. Terrain cancellation no longer displays a wrapped task error; source and request-limit failures retain their useful message. Ordinary OSM provider failures still report unavailable or cached categories explicitly.

Image and coverage files become reusable only after complete transfer, validation and checksum-receipt publication. Failed temporary files are removed. Existing texture files are preserved; no automatic cleanup of saved/baked image assets is added. Completed service metadata uses a bounded five-minute cache; canceled/faulted tasks are not reused. WFS metadata uses the same path for reference discovery. Map reference work is canceled when superseded or removed, with asynchronous UI reporting.

The [service guide](../examples/RELIABILITY_WORKFLOWS.md#limits-and-cache-behavior) records response/decode/geometry budgets, request deadlines, exact examples and limits of cancellation inside synchronous native calls. These are individual resource limits, not a total Rhino memory guarantee. Host behavior still needs the native checklist.

## Reader correctness and limits

GeoJSON, GML, Shapefile and GeoPackage readers retain exterior
and interior boundary curves. Curves stay with their source feature and
attributes; they are not filled polygon surfaces.

Local terrain TIFFs reject failed rows and incomplete tiles rather than returning
partial elevations. The full-raster reader limits its elevation array to 256 MiB
(67,108,864 samples) and each row/tile decode buffer to 32 MiB. Dimensions and
supported sample types are checked before allocation. These are individual
allocation limits, not a guarantee about total decoder or Rhino memory use.
Crop a larger local raster first, or use a supported WCS/remote COG window.

Coordinate identifiers use the same parser for placement, transforms and context
identity. Supported CRS codes can be written as `EPSG:25833`,
`urn:ogc:def:crs:EPSG::25833`, a versioned OGC URN, or an official OGC definition
URL such as `https://www.opengis.net/def/crs/EPSG/0/25833`. CRS84 remains
longitude-first. The known AdV UTM32/33 names, including
`urn:adv:crs:ETRS89_UTM33*DE_DHHN2016_NH`, retain the horizontal CRS and original
source heights. Recognizing identifier syntax does not add support for an
otherwise unsupported CRS. An invalid or unsupported vector transformation
returns an error instead of silently removing points.

See [reader integrity and validation](technical/READER_INTEGRITY.md).

Remote little-endian BigTIFF is supported: the preflight validates the 64-bit
header and directory layout with checked arithmetic before the pinned decoder
reads directories and tiles, including offsets above 4 GiB, within the same
byte, request and time budgets. Big-endian BigTIFF is rejected with a named
diagnostic because the pinned decoder cannot open it. The
`remote-bigtiff-check` suite covers sparse above-4-GiB fixtures, masks,
overviews, malicious counts, truncation, mutation, cancellation and range
refusal; see [service reliability](technical/SERVICE_RELIABILITY.md#remote-bigtiff-support).
