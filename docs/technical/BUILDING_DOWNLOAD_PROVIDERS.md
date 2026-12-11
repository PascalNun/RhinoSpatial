# Building download providers

The aim is the same across providers: connect a source, choose one study area
and load the relevant 3D buildings. Providers deliver those buildings in several
ways. A feature API returns buildings directly; a spatial catalogue returns links
to intersecting files; a processing service prepares a download as a job.

This review checked official documentation and bounded public metadata requests
on 2026-12-11. It distinguishes available data from implemented import support.
No national dataset or large building archive was downloaded for the review.

## Recommended integration order

| Source | Delivery and evidence | Current support and next work |
| --- | --- | --- |
| [NRW](https://ogc-api.nrw.de/3dg/v1) | Area-filtered CityJSON/CityGML API; live geometry and native Rhino loading verified | Implemented in development. Keep it as a regression source for the shared building API reader. |
| [Niedersachsen](https://lod.stac.lgln.niedersachsen.de/) | STAC catalogue with `lod1`/`lod2` collections, item coverage and CityGML assets; bounded search and asset prefix verified | Best next addition: implement shared STAC asset selection and validated downloads through the existing LoD2 input. Its tested AdV UTM32/height identifier is already recognized. |
| [3DBAG, Netherlands](https://docs.3dbag.nl/en/delivery/webservices/) | Building-by-ID and bounding-box API returning wrapped CityJSONFeature content | Add a focused adapter for its response wrapper, native bbox/CRS and paging. The current generic reader does not accept it. |
| [Bavaria](https://geodaten.bayern.de/opengeodata/OpenDataDetail.html?pn=lod2) | Official CityGML downloads, documented 2 km grid and Metalink catalogues | Follow-up for indexed file selection. Reuse download/read infrastructure; do not automate the website's drawing interface or infer an undocumented grid. |
| [Switzerland](https://www.geo.admin.ch/en/rest-interface-stac-api/) | STAC supports bbox searches. Inspected swissBUILDINGS3D 2.0/3.0 Beta assets were DXF, DWG and FileGDB in EPSG:2056 | Useful second STAC catalogue for discovery tests. It is not currently a compatible LoD2 import source: inspected formats and the Swiss CRS require additional support. |
| [Finland](https://www.maanmittauslaitos.fi/en/maps-and-spatial-data/datasets-and-interfaces/product-descriptions/buildings-3d) | NLS lists CityGML buildings through its OGC API Processes file service | Later: job submission/polling, user-supplied API-key handling and explicit EPSG:3067/height-reference support. This is a different delivery protocol from the NRW API. |

Berlin's existing building ATOM workflow remains a useful supported baseline for
spatially selected file downloads. An OGC API label or a 2D building-footprint
collection does not by itself establish access to 3D building surfaces.

## Saved metadata probes

These requests inspect selection and delivery metadata. They are **not** ready
LoD2 component inputs unless explicitly marked supported above.

### Niedersachsen: one intersecting CityGML tile

```text
https://lod.stac.lgln.niedersachsen.de/search?collections=lod2&bbox=9.735,52.370,9.736,52.371&limit=1
```

The unauthenticated response identified `LoD2_32_550_5802_1_ni`. Its `lod2-gml`
asset points to:

```text
https://lod2.s3.eu-de.cloud-object-storage.appdomain.cloud/LoD2_32_550_5802_1_ni.gml
```

A 64 KiB range request returned HTTP 206 and declared
`urn:adv:crs:ETRS89_UTM32*DE_DHHN2016_NH`. The full file is 49,838,412 bytes;
only its prefix was read. A small study can therefore still require a substantial
whole tile. STAC support must enforce file and expanded-data limits, select the
appropriate asset and preserve source heights. No full-tile Rhino import is
claimed for this probe.

### Switzerland: formats matter as well as catalogue support

```text
https://data.geo.admin.ch/api/stac/v1/collections/ch.swisstopo.swissbuildings3d_2/items?bbox=8.54,47.376,8.541,47.377&limit=1
https://data.geo.admin.ch/api/stac/v1/collections/ch.swisstopo.swissbuildings3d_3_0/items?limit=1
```

The first public request returned a DXF ZIP asset; the inspected 3.0 Beta item
advertised DWG and FileGDB ZIP assets. A working spatial search does not make
those files readable by the CityGML/CityJSON importer. Other items may differ;
asset discovery must inspect the actual format rather than choose by provider.

### Other delivery routes

- 3DBAG collection metadata: `https://api.3dbag.nl/collections/pand`. The advertised items MIME is GeoJSON, while its documented building content uses a CityJSONFeature wrapper. Keep this explicit adapter separate from ordinary 2D vector loading.
- Bavaria's published statewide Metalink: `https://geodaten.bayern.de/odd/a/lod2/citygml/meta/metalink/09.meta4`. The provider documents EPSG:25832 and tiles of roughly 10–100 MB. Use the index to select the study's tiles before downloading.
- Finland's file-service root: `https://avoin-paikkatieto.maanmittauslaitos.fi/tiedostopalvelu/ogcproc/v1/`. The [official service description](https://www.maanmittauslaitos.fi/paikkatiedon-tiedostopalvelu) says access is free and uses an API key. No authenticated request was made in this review.

## Shared acceptance criteria

Start with STAC across the existing building source workflow, then the 3DBAG
adapter. Follow advertised search, paging and asset links; select only intersecting
coverage and supported representations. Resolve revisions and duplicate coverage
before downloading. Validate coordinates, bytes, archive contents and required
files before cache publication. A failed required tile must remain visible.

Use small selections, tile boundaries, empty coverage, competing asset formats,
old/new revisions, cancellation and repeated downloads as regression cases.
Verify actual building geometry and placement in Rhino after catalogue tests.
Keep source height references explicit; no catalogue protocol performs a
vertical-datum conversion. The [compatibility reference](SOURCE_COMPATIBILITY.md)
and [source catalogue](../../examples/sources.json) describe current behavior.
