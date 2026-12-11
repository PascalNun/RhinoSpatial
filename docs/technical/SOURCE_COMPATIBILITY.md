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

Development builds accept OGC API building sources through the existing
`Load LoD2 Buildings` input. Connect the API root or collection URL and the shared
Spatial Context. A single supported collection is selected automatically; use
`Layer` for its collection ID when more than one is available.

Discovery follows advertised links and 3D representations rather than a list of
provider domains. Supported collections advertise CityJSON, CityGML or CityJSON
sequences. Ordinary GeoJSON collections belong in the vector workflow. APIs with
custom wrappers, such as the current 3DBAG service, need a separate adapter and
are not accepted as compatible 3D sources merely because they use OGC API routes.

The loader requests the selected longitude/latitude bounds, follows next-page
links in HTTP headers and JSON payloads, and decodes each page independently.
It checks declared coordinates, conflicting duplicate objects, repeated pages
and advertised totals. Required-page failures return an error. Cancellation
stops the load before output publication.

Source XY is transformed into the context CRS. CRS84h/EPSG:4979 and the supported
ETRS89 UTM compound identifiers retain their declared source reference and Z
values. **No vertical-datum conversion is performed.** A shared placement baseline
does not reconcile ellipsoidal and national height systems; check that distinction
when comparing API buildings with terrain or equivalent downloaded files.

### Limits and reuse

Building pages have a 16 MiB response limit and a 64 MiB total transfer budget.
Loads stop at 64 pages, 100,000 building/part sets or four million input
coordinates. Requests allow 30 seconds each within a two-minute operation.
Discovery is limited to 16 metadata documents, 128 collections and 4 MiB per
document. Select a smaller area when a limit is reached.

Fully parsed, transformable pages can be reused for five minutes in session
memory, bounded to 64 entries and 64 MiB of retained text. This is separate from
persistent file-download caches. A failed aggregate is never recorded as a
complete study; validated earlier pages can help a subsequent retry.

### NRW validation — 2026-12-11

The public [NRW building API](https://ogc-api.nrw.de/3dg/v1) requires no account
or API key for the tested requests. It advertises a `building` collection with
CityGML, CityJSON and CityJSON sequence representations.

The complete bounded request for WGS84 bounds `6.955,50.938,6.960,50.942`
returned two pages, 764 building/part sets and 11,443 surfaces. A repeat reused
both pages. A small native Rhino check produced 119 valid Breps and saved and
reopened the Grasshopper definition without archive warnings. These checks
establish loading and persistence; combined terrain alignment and vertical
reference equivalence remain separate checks.

See the [building API example](../../examples/COMPATIBILITY_WORKFLOWS.md#load-buildings-from-an-api)
for copyable component inputs and console commands.

The [NRW CityGML directory](https://www.opengeodata.nrw.de/produkte/geobasis/3dg/lod2_gml/lod2_gml/)
remains a manual file/folder/ZIP source. Automatic selection from an HTML directory
needs a documented spatial index or grid; arbitrary filenames do not establish
coverage. Keep this route for official files and providers without a supported
area-filtered API.

## Spatial catalogues and CityJSONFeature APIs

Development extends the existing building input with two shared delivery paths.
Neither depends on a provider hostname allowlist.

**STAC APIs** follow advertised collection and GET items links. Item requests use
the shared WGS84 area; next pages retain that area. The client validates item
coverage, IDs, totals and asset selection before downloading. It prefers an
unambiguous advertised CityJSON representation, otherwise CityGML, and ignores
thumbnail/metadata assets. Unsupported or equally ranked alternatives, conflicting
item revisions and competing items with identical coverage fail explicitly.

Selection allows 16 metadata documents, 128 collections, 64 item pages and 4,096
items, bounded to 4 MiB per metadata response and 32 MiB per traversal phase.
Downloads allow 32 files and 512 MiB total, including cached-file sizes. The
remaining byte budget applies during transfer. Completed payloads use the existing
checksum-validated persistent cache and file readers; a failed required file does
not produce an aggregate partial result. Discovery allows two minutes and the
file batch five minutes within the existing per-file deadline. Static catalogues
without spatial GET items and POST-only paging remain unsupported.

**Wrapped CityJSONFeature APIs** use an advertised supported 3D/compound storage
CRS as a discovery hint, then require an actual CityJSON header/feature wrapper.
The request bbox is transformed into the advertised native CRS. Each page is
decoded with its own transform and indices; XY is placed into the project CRS,
while Z and the source reference remain unchanged. The shared CityJSON reader
continues to choose detail per object. A 2D GeoJSON response is not converted into
building geometry.

The current 3DBAG 0.1 service counts CityObject rows in `numberMatched`, while
returning top-level CityJSONFeature records. An intermediate page can contain no
records and an empty header. This compatibility profile is identified by its
API/collection version metadata and EPSG:7415 storage reference. It follows all
next links, including empty intermediate pages, and checks unique CityObject IDs
against the total. Ordinary wrapped services retain feature-record total checks.
The behavior was checked against the [provider implementation](https://github.com/3DBAG/3dbag-api/blob/master/app/loading.py)
and live responses; it is not a general relaxation of paging completeness.

Wrapped requests allow 16 MiB per page, 64 MiB total, 64 pages, 100,000 building/part
sets and four million output coordinates, with 30-second requests and a two-minute
operation. Validated decoded pages are reused for five minutes in a 64-entry,
128 MiB weighted memory cache. Failed or incomplete aggregates are not stored as
complete studies; valid earlier pages can support a retry. Source heights are
retained without vertical-datum conversion.

Live Core and Rhino evidence and the remaining cross-provider scope are recorded
in the [examples](../../examples/COMPATIBILITY_WORKFLOWS.md#spatial-building-downloads)
and [validation checklist](../../examples/VALIDATION.md). Further provider work
remains in the [provider comparison](BUILDING_DOWNLOAD_PROVIDERS.md).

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
