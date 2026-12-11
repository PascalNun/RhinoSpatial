# Service and download compatibility

Development builds extend source discovery, feature loading and file downloads
through the existing components. The public package remains 0.4.0. For the user
workflow, see [Working with project data](../WORKING_WITH_PROJECT_DATA.md).

## Feature discovery and completeness

OGC API landing pages expose collections through their advertised links. The
layer list and vector loader use those collections without additional component
parameters. WFS and OGC API requests follow supported pages within the selected
area and request limits.

The user's feature cap is distinct from a service or safety limit. Duplicate ids,
repeated pages and incomplete required pages are detected; status distinguishes
an intentional cap from an unknown total or incomplete response. Raw GML remains
available for building imports. Exact request limits and axis conventions are
in the [component reference](../COMPONENT_REFERENCE.md).

## Validated file downloads

Remote GeoJSON, supported vector archives and building files use bounded
downloads and validated cache entries. Validation covers response content,
Shapefile companions, declared coordinates, archive paths and expanded sizes.
Redirects and misleading filename extensions do not bypass format checks.

A remote building file must provide usable coordinate metadata. Unsupported
content, missing companions and incomplete transfers return explicit errors.

## Terrain feeds and reference metadata

Terrain ATOM uses shared feed selection and download infrastructure with
terrain-specific payload checks. Selected tiles retain their sample positions,
NoData and shared elevation baseline. Unsupported placement, incompatible grids
and conflicting overlap heights fail explicitly.

Feed and API references read coverage and coordinate metadata to orient the map.
They do not import geometry or imagery. Saved selections take precedence over
reference extents.

## Area-based building APIs and tile directories

Automatic selection should extend the existing `Load LoD2 Buildings` workflow:
connect a building source URL and the shared Spatial Context, then load only the
buildings needed for that area. Local CityGML files and folders already work;
packing downloaded files into a ZIP is optional.

The next proposed building-delivery extension is OGC API access to CityGML and
CityJSON. This is separate from the current GeoJSON vector API reader and is
not implemented in the building component. An API advertising building formats
can serve a bounded selection without requiring the user to identify file tiles.

An HTML download directory is a different source type. Automatic tile selection
would need a documented grid or spatial index, validated CRS and file coverage,
and bounded listing/download handling. Do not infer arbitrary grids from names
or download every file to discover the coverage. A provider adapter is appropriate
where the published convention is explicit; share the download/cache and parsing
infrastructure with other building sources.

### Proposed behavior

1. Follow advertised collection and CityGML/CityJSON links from a source URL.
   Require the shared study area before requesting building geometry.
2. Apply an area filter and follow all required pages within explicit limits.
   Read paging links in HTTP headers as well as payloads. Decode each CityJSON
   page with its own transform and vertex indices; retain building/part grouping
   and detect repeated pages and duplicate objects.
3. Preserve XYZ, declared horizontal/vertical references and source heights.
   Support the required 3D coordinate identifiers explicitly; do not silently
   reinterpret them as an unrelated 2D reference.
4. Reuse validated downloads, progress and cancellation. A failed page, unsafe
   tile selection or incomplete response must not be presented as complete output.
5. Keep component inputs, GUIDs and shared localization/elevation rules unchanged.
   Compare a bounded automatic load with the equivalent manual file import,
   including a selection crossing a tile boundary.

### NRW feasibility check — 2026-12-11

The [NRW building API](https://ogc-api.nrw.de/3dg/v1) advertises a `building`
collection with CityGML, CityJSON and CityJSON sequence representations. Its
[OpenAPI description](https://ogc-api.nrw.de/3dg/v1/api?f=json) provides `bbox`,
`bbox-crs`, `crs`, `limit` and `offset`. The advertised maximum page size is 10,000
features; child building parts do not count as separate top-level features.

A small request near Cologne returned CityJSON with Solid geometry, a transform,
XYZ vertices and `metadata.referenceSystem` set to `CRS84h`. One top-level building
contained four BuildingPart objects. Following the HTTP `Link: rel="next"` returned
a different building. A separate one-building CityGML request also returned XYZ
geometry with a declared `CRS84h` reference. This establishes service delivery,
not a completed Rhino import or alignment test.

A repeatable bounded probe is:

```text
https://ogc-api.nrw.de/3dg/v1/collections/building/items?f=cityjson&bbox=6.955,50.938,6.960,50.942&limit=1
```

This URL deliberately requests only one top-level building per page. It is not
a complete-area download and is not yet a supported building component input.
The current transforms do not support the default `CRS84h` or the
advertised storage CRS `EPSG:5555`. Requests specifying the advertised projected
CRS URI returned HTTP 400 during this check; resolving CRS negotiation and
preserving the height reference are acceptance requirements, not completed work.

The [NRW CityGML directory](https://www.opengeodata.nrw.de/produkte/geobasis/3dg/lod2_gml/lod2_gml/)
provides individual GML tiles and declares EPSG:25832. The reported manual
file/ZIP workflow works, but automatic selection from that directory remains a
separate proposed route. Prefer the area-filtered API where its 3D format and
coordinate handling can be verified; retain tile access for equivalent official
file imports and sources without a suitable API.

## Validation

`source-compatibility-check` contains 26 deterministic cases for discovery,
pagination, caps, totals, duplicates, redirects, cancellation, downloads,
archives, projected coordinates, terrain mosaics and metadata-only references.
Component GUIDs and input/output layouts are retained from 0.4.0.

The [worked examples](../../examples/COMPATIBILITY_WORKFLOWS.md) record exact live
inputs: API-root discovery, five-page capped feature loading, single- and
two-tile terrain, GeoJSON/Shapefile downloads and declared-CRS CityJSON. A
Delft-hosted sample failed TLS; a cjio fixture supplied the successful download
example. Both outcomes are retained in the source catalogue.

Progress, cancellation, saved definitions, installed assemblies and cross-layer
alignment require the [Rhino checks](../../examples/VALIDATION.md#service-and-download-workflows-development).
Related format behavior is documented in [building and imagery formats](BUILDING_AND_IMAGE_FORMATS.md)
and [remote rasters and GeoPackage](REMOTE_RASTERS_AND_GEOPACKAGE.md).
