# Stop, retry and check source loading

These examples use RhinoSpatial 0.5.0 Beta. See the [technical reference](../docs/technical/SERVICE_RELIABILITY.md) for request limits and caching.

## Automated checks

From the repository root:

```sh
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- reliability-check
```

The 41 offline cases cover cancellation during headers/body/retry, late responses, metadata caches, concurrent downloads, checksum corruption, response and decoded-image limits, common image formats and WCS single/multipart data. They use controlled HTTP responses and temporary files, removed afterwards. No public service is required.

## Try a slow or interrupted source in Rhino

Start the supplied loopback server:

```sh
python3 examples/serve_reliability.py --port 8769 --delay 8
```

The server provides a synthetic colour-pattern image and the existing synthetic terrain fixture. It tests transfers, not service-side spatial processing. WCS returns the whole fixture: use EPSG:25833 bounds `392000,5819872,392128,5820000`.

| Case | WMS URL, layer `site` | WCS URL, coverage `dem` |
| --- | --- | --- |
| Normal | `http://127.0.0.1:8769/normal/wms?SERVICE=WMS` | `http://127.0.0.1:8769/normal/wcs?SERVICE=WCS` |
| Slow body | `http://127.0.0.1:8769/slow/wms?SERVICE=WMS` | `http://127.0.0.1:8769/slow/wcs?SERVICE=WCS` |
| Interrupted body | `http://127.0.0.1:8769/truncated/wms?SERVICE=WMS` | `http://127.0.0.1:8769/truncated/wcs?SERVICE=WCS` |
| Oversized declaration | `http://127.0.0.1:8769/oversized/wms?SERVICE=WMS` | `http://127.0.0.1:8769/oversized/wcs?SERVICE=WCS` |

WMS image-size retry is at `/retry/wms?SERVICE=WMS`; WCS multipart data at `/multipart/wcs?SERVICE=WCS`. Stop the server with Ctrl+C. After a completed load, use a fresh suffix such as `/slow-2/wms?SERVICE=WMS` to test a new cache identity.

Start a slow load, cancel the Grasshopper solution or change the selected area, then retry a normal source. A canceled solve must not replace newer output. An interrupted download must not become a cache hit. Repeat with saved definitions and on both platforms. These interactive checks remain pending; console fixtures do not prove Rhino UI or preview behavior.

## Recorded public-service checks

Checked on 2026-11-02 using the new Core clients:

| Source | Observed result |
| --- | --- |
| GeoMet WMS catalogue | 39,668,951 response bytes; 7,606 layers parsed; approximately 13.5 s |
| NRW `nw_dgm`, native EPSG:25832 | 100 × 100 raster, 10,000 finite samples, 1,907-byte TIFF; approximately 1.8 s |
| USGS `DEP3Elevation`, native EPSG:3857 | 100 × 100 raster, 10,000 finite samples, 65,924-byte extracted TIFF; approximately 6.0 s |

The USGS HTTP response was also inspected directly: HTTP 200, `multipart/related`, boundary `wcs`, 68,591 body bytes. A forced EPSG:4326 request returned HTTP 404 and was not accepted as coverage; the recorded native-coordinate request succeeded. The terrain component uses advertised native coverage coordinates.

```sh
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- probe wms 'https://geo.weather.gc.ca/geomet?SERVICE=WMS&REQUEST=GetCapabilities'

dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- wcscoverage 'https://www.wcs.nrw.de/geobasis/wcs_nw_dgm?SERVICE=WCS&REQUEST=GetCapabilities' nw_dgm '392000,5819900,392100,5820000' EPSG:25832

dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- wcscoverage 'https://elevation.nationalmap.gov/arcgis/services/3DEPElevation/ImageServer/WCSServer?SERVICE=WCS&REQUEST=GetCapabilities' DEP3Elevation '-8238310,4969950,-8238210,4970050' EPSG:3857
```

These are metadata/download/parser checks, not Rhino alignment or scale measurements. Public services and timings can change. Source bytes are not committed.

## Limits and cache behavior

| Resource | Default limit |
| --- | --- |
| Service metadata | 64 MiB; accommodates the measured large WMS catalogue |
| WMS image | 64 MiB encoded; 16,777,216 decoded pixels |
| WCS response, including multipart framing | 256 MiB; existing terrain allocation guards still apply |
| OSM vector tile | 16 MiB per tile; 64 tiles per load at zoom 13–14 |
| MVT polygon feature | 65,536 rings; 1,000,000 points; 1,000,000 ring-candidate comparisons |
| OSM TileJSON document | Re-fetched at most every 12 hours; tile URLs are build-stamped and immutable |
| Road/water grouping input | 50,000 shapes and two million coordinates; two million candidate-envelope comparisons |
| Road union batch or connected water group | 65,536 input coordinates |
| Independent road block smoothing | Two million coordinates per step, including the outer boundary |
| Individual union, buffer or difference | 131,072 input coordinates and 262,144 output coordinates |
| Error response | 64 KiB read; at most 1,024 characters in HTTP diagnostics |
| Request including body | WMS requests and WFS metadata: 30 s; WCS/OSM: 60 s |
| Complete source operation | Two minutes across discovery, retries and fallback, with processing checkpoints |

These limits do not bound total Rhino memory or the duration of a geometry call.
Road/water union uses balanced chunks with a 4,096-coordinate target; a single
input shape is not split to fit that target and remains subject to the group/call
limits. Cancellation is checked between operations, including grouping and union
chunks; a geometry-library call in progress cannot be interrupted. Exceeding a
limit returns an explicit error. Select a smaller area or fewer categories before
retrying. Sequential local text-grid reading and local TIFF windowing remain
follow-up work.

Completed metadata has a five-minute lifetime, at most 64 entries and a 128 MiB text-weight budget per cache. That weight is an admission estimate, not measured parsed-object memory. URL path/query case is retained. Canceled/faulted tasks are not cached; another waiter can retry independently. WFS metadata uses the same bounded helper because reference discovery may probe it before WMS/WCS.

Image/coverage downloads use versioned filenames and length/SHA-256 receipts. Only successfully transferred and validated files can become cache hits. Failed temporary files are removed and concurrent callers coordinate publication. Old texture files are preserved, but unverified legacy files are not trusted as new hits. This work adds no automatic disk cleanup or deletion of saved/baked image assets.

Tile loads cache immutable tiles on disk and decoded layers in memory (bounded
entries and weight). Cancellation and resource limits stop the operation, and a
failed tile is never cached as complete. The TileJSON document is re-fetched at
most every 12 hours to discover a new provider build.

## Efficiency measurement

A controlled 16,777,361-byte multipart response containing a tiny valid TIFF plus padding allocated about 301,088 managed bytes and took 35–60 ms locally. Prepared fixture input is excluded; the assertion checks that transport allocation stays below the response size. This isolates transfer/extraction, not large-raster decoding or native geometry. Timing is recorded rather than used as a fragile pass/fail threshold.

WCS uses reusable buffers and spool files instead of whole-response and whole-part byte-array copies. Terrain mesh conversion prepares its coordinate transform once per mesh. Complete the [native checklist](VALIDATION.md) before a release.

## OSM tile checks

Run the deterministic tile cases with:

```bash
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- osm-tile-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- osm-tile-client-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- osm-tile-mapping-check
```

The decoder cases cover MVT parsing, command integers, zigzag values,
malformed payloads, generated batches of 4,097 disjoint rings, nested
exterior/interior assignment through the spatial index, and the comparison
guard for pathological nesting. The client cases cover TileJSON discovery,
template expansion, zoom selection, the tile budget, byte limits, disk and
memory cache reuse, and cancellation. The mapping cases compare mapped
categories against the recorded Berlin fixtures in
`sandbox/fixtures/osm-tiles`: building heights and hidden-part exclusion,
road classes, water and green exclusions, rail classes, cross-tile fragment
union and line merging, and the coordinate budget. Inner-ring cases cover
outside, touching, and tolerance-collapsing holes, preservation of narrow
standalone footprints and ordinary courtyards, and rejection of split holes or
offsets that fail the re-expansion residual check.
These are offline fixture checks, not a public-service or Rhino performance
benchmark. See [OSM context from vector tiles](../docs/technical/OSM_VECTOR_TILES.md)
for the source design and recorded spike measurements.

### Footprints and status stages

Run [check_osm_geometry.py](check_osm_geometry.py) in Rhino 8's Python editor after
loading Grasshopper and a current development build. It checks ten cases without
baking: courtyard volume, landscape holes, plain footprints, reversed rings,
disjoint parts, nested islands, minimum heights and invalid-hole diagnostics.
Building volumes must be valid, closed and outward. Repair remarks are captured
separately from skip warnings. Core reader tests alone cannot verify these
Rhino Brep properties.

The component displays network and geometry stages while work runs. Its final
status warns about skipped building/green features and gives example source IDs.
The controlled cases do not establish native acceptance for the tile source or
the projected-boundary fallback; retry the recorded affected area in Rhino for
that check.

<a id="osm-request-and-geometry-processing-development"></a>

## OSM requests and geometry processing

Use a small area with buildings, roads and water. Keep the same study rectangle
for the following checks.

1. Enable only `Buildings` and `Road`. Note the feature count, tile count and
   geometry time in `Status`.
2. Enable `Water`. Cached tiles are reused; only missing tiles are fetched.
3. Disable `Buildings`. The remaining geometry recomputes from the same cached
   tiles.
4. Change the terrain in absolute mode. Compare road and water heights with a
   fresh solve. The outlines should stay in place.

Road/water geometry is processed in spatial groups. Road groups include neighbors
within the possible reach of cleanup and smoothing. Each water polygon includes
its own holes before merging. This keeps a pond on an island visible even when
the island is a hole in the surrounding lake.

Run the controlled checks from the repository root:

```bash
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- osm-tile-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- osm-tile-client-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- osm-tile-mapping-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- osm-geometry-check
```

The tile cases cover decoding, TileJSON discovery, caching, limits and category
mapping against recorded fixtures. Geometry fixtures compare grouped operations
with global operations for overlaps, touching regions, nearby cleanup neighbors,
holes and nested islands. They also exercise cancellation between units, invalid
input and input/output limits. A fixture with thousands of disconnected shapes
checks that independent regions do not enter one large topology call. These are
deterministic behavior checks, not a public-service or Rhino performance
benchmark.

To measure the geometry step alone, run the larger offline road grid separately.
It builds 20,000 segments and checks for a valid polygon with 9,801 openings.
Compare its operation counts and time with the [Rhino test](VALIDATION.md#first-load-of-a-road-network--2026-12-13),
which also includes projection and surface construction.

```bash
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- osm-road-probe
```

For a live comparison, retain the exact WGS84 bounds and categories. Use a dense
urban road study and a small area crossing a larger lake or woodland. Record the
loaded assembly build and the provider build stamp from `Status`. Compare a cold
load with a repeated load; the repeated load should need no network.

| Record | What it helps explain |
| --- | --- |
| Tile count, cache hits and requests started | Transfer volume and cache effectiveness |
| Response bytes and parse time | Transfer volume and decoding cost |
| Data, parsing and geometry time | Whether waiting, decoding or conversion dominates this selection |
| Spatial groups, topology calls and peak call coordinates | How geometry work is distributed and whether a resource limit is near |
| Source/output categories, skipped features and warnings | Whether an apparently finished study is partial or changed during conversion |

Repeat the same study after a terrain change to verify that cached tiles still
produce current placed geometry. Cancel during tile transfer and geometry work;
then retry and confirm that no canceled or partial load becomes a complete cache
hit. Complete these cases through normal Grasshopper solutions on macOS and
Windows before claiming native acceptance or a measured dense-area speedup.
