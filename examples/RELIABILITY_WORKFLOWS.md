# Stop, retry and check source loading

These examples use RhinoSpatial 0.5.0 Beta. See the [technical reference](../docs/technical/SERVICE_RELIABILITY.md) for request limits and caching.

The OSM source moved from Overpass queries to pre-rendered vector tiles; see
[OSM context from vector tiles](../docs/technical/OSM_VECTOR_TILES.md). OSM passages below that describe
Overpass requests, relation resolution, category retries or the `osm-probe` command record the previous
behavior and apply to the legacy path until it is retired. Current tile limits are listed below.

## Automated checks

From the repository root:

```sh
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- reliability-check
```

The 52 offline cases cover cancellation during headers/body/retry, late responses, metadata caches, concurrent downloads, checksum corruption, response and decoded-image limits, common image formats, WCS single/multipart data and OSM category failures. They use controlled HTTP responses and temporary files, removed afterwards. No public service is required.

## Try a slow or interrupted source in Rhino

Start the supplied loopback server:

```sh
python3 examples/serve_reliability.py --port 8769 --delay 8
```

The server provides a synthetic colour-pattern image, the existing synthetic terrain fixture and one generated OSM road. It tests transfers, not service-side spatial processing. WCS returns the whole fixture: use EPSG:25833 bounds `392000,5819872,392128,5820000`. For OSM, enable Road and disable the other categories; the generated road lies inside the submitted query bounds.

| Case | WMS URL, layer `site` | WCS URL, coverage `dem` | OSM URL |
| --- | --- | --- | --- |
| Normal | `http://127.0.0.1:8769/normal/wms?SERVICE=WMS` | `http://127.0.0.1:8769/normal/wcs?SERVICE=WCS` | `http://127.0.0.1:8769/normal/osm` |
| Slow body | `http://127.0.0.1:8769/slow/wms?SERVICE=WMS` | `http://127.0.0.1:8769/slow/wcs?SERVICE=WCS` | `http://127.0.0.1:8769/slow/osm` |
| Interrupted body | `http://127.0.0.1:8769/truncated/wms?SERVICE=WMS` | `http://127.0.0.1:8769/truncated/wcs?SERVICE=WCS` | `http://127.0.0.1:8769/truncated/osm` |
| Oversized declaration | `http://127.0.0.1:8769/oversized/wms?SERVICE=WMS` | `http://127.0.0.1:8769/oversized/wcs?SERVICE=WCS` | `http://127.0.0.1:8769/oversized/osm` |

WMS image-size retry is at `/retry/wms?SERVICE=WMS`; WCS multipart data at `/multipart/wcs?SERVICE=WCS`. Stop the server with Ctrl+C. After a completed load, use a fresh suffix such as `/slow-2/wms?SERVICE=WMS` to test a new cache identity.

Start a slow load, cancel the Grasshopper solution or change the selected area, then retry a normal source. A canceled solve must not replace newer output. An interrupted download must not become a cache hit. Repeat with saved definitions and on both platforms. These interactive checks remain pending; console fixtures do not prove Rhino UI or preview behavior.

## Recorded public-service checks

Checked on 2026-11-02 using the new Core clients:

| Source | Observed result |
| --- | --- |
| GeoMet WMS catalogue | 39,668,951 response bytes; 7,606 layers parsed; approximately 13.5 s |
| NRW `nw_dgm`, native EPSG:25832 | 100 × 100 raster, 10,000 finite samples, 1,907-byte TIFF; approximately 1.8 s |
| USGS `DEP3Elevation`, native EPSG:3857 | 100 × 100 raster, 10,000 finite samples, 65,924-byte extracted TIFF; approximately 6.0 s |

The USGS HTTP response was also inspected directly: HTTP 200, `multipart/related`, boundary `wcs`, 68,591 body bytes. A forced EPSG:4326 request returned HTTP 404 and was not accepted as coverage; the recorded native-coordinate request succeeded. The terrain component uses advertised native coverage coordinates. The Overpass POST probe returned HTTP 502, so OSM validation here uses offline fixtures.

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
| OSM TileJSON document | Re-fetched at most every 12 hours; tile URLs are build-stamped and immutable |
| Overpass response (legacy path) | 32 MiB, 500,000 elements and two million input/combined output coordinates |
| OSM study responses (legacy path) | 128 MiB across selection and relation requests |
| Selected OSM relations (legacy path) | 4,096; missing boundaries requested in batches of at most 64 IDs |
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

Tile loads cache immutable tiles on disk and decoded layers in memory (bounded entries and weight);
cancellation and resource limits stop the operation, and a failed tile is never cached as complete.

The legacy Overpass path retains explicitly reported category failures and older-data fallback for ordinary provider failures. Fresh data lasts five minutes. Its cache is limited to 64 entries, four million retained coordinates and 128 MiB of estimated geometry/tag storage. Cancellation and resource limits stop the operation. Incomplete-query remarks and reduced category results are not cached as complete successful studies.

Completed relation boundaries have a separate five-minute cache: at most 256
entries, two million coordinates and 32 MiB of estimated geometry/tag storage.
This estimate is not a measurement of retained .NET object memory. Active request
sharing ends when the transfer finishes; it does not replace the completed-data
caches. Requests to one HTTP origin run sequentially. Positive `Retry-After`
seconds/dates on HTTP 429/503 apply to that origin, capped at two minutes and
within the caller's operation deadline. Waiting callers can cancel independently.

## Efficiency measurement

A controlled 16,777,361-byte multipart response containing a tiny valid TIFF plus padding allocated about 301,088 managed bytes and took 35–60 ms locally. Prepared fixture input is excluded; the assertion checks that transport allocation stays below the response size. This isolates transfer/extraction, not large-raster decoding or native geometry. Timing is recorded rather than used as a fragile pass/fail threshold.

WCS uses reusable buffers and spool files instead of whole-response and whole-part byte-array copies. Terrain mesh conversion prepares its coordinate transform once per mesh. Complete the [native checklist](VALIDATION.md) before a release.

## OSM retry and category checks — 2026-12-11

Run the additional deterministic cases with:

```bash
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- osm-loading-check
```

Ten checks cover retrying only failed categories, caching valid empty results,
distinct way/relation IDs, features belonging to several categories, exact area
cache keys, malformed responses and incomplete relation rings. A road request
succeeded once while the failed water category retried; the road was not fetched
again. Partial studies are not cached as complete results.

Native Grasshopper checks produced all five output categories from controlled
OSM responses. Repeated loading reused raw source data while geometry recomputed,
so changing the terrain still changed placed heights. Prepared coordinate
transforms preserve point placement and avoid rebuilding a transform per vertex.
`Status` separates data time from geometry time and reports source feature count.
Unavailable or older cached categories produce a warning.

A small live Cologne probe on the same date did not establish completeness:
`overpass-api.de` returned HTTP 502, and `overpass.private.coffee` returned an HTML
backend error despite HTTP 200. These are provider availability failures. The
loader now gives a clearer error for such pages, but cannot repair the servers.
For a bounded live comparison, use:

```bash
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- osm-probe \
  6.9560,50.9380,6.9563,50.9383
```

Continue checking dense areas, category completeness and endpoint recovery in
Rhino. Start with a small area and the categories needed for the study; compare
cold and repeated data/geometry timings before attributing a slow solve to either
the service or Rhino conversion.


### Footprints, stages and endpoint recovery

The earlier loading checks also verified that rate-limited/unavailable endpoints are not
retried for every category, later loads can recover, and progress distinguishes
request units from reused data. HTTP 429 does not trigger an immediate duplicate
request. Endpoints that exhaust HTTP 502/503 retries or return two non-JSON
responses without a successful batch between them are skipped for the rest of
that load. A new load can retry missing tiles while fresh results remain available.
The coordinated-request work below extends this behavior to concurrent callers
and explicit server backoff.

Run [check_osm_geometry.py](check_osm_geometry.py) in Rhino 8's Python editor after
loading Grasshopper and RhinoSpatial 0.5.0. It checks ten cases without baking:
courtyard volume, landscape holes, plain footprints, reversed rings, disjoint
parts, nested islands, minimum heights and invalid-hole diagnostics. Building
volumes must be valid, closed and outward. Core reader tests alone cannot verify
these Rhino Brep properties.

The component displays request and geometry stages while work runs. Its final
status warns about skipped building/green features and gives example source IDs.
These earlier native checks predate the request coordination and grouped geometry
changes below; they do not establish native acceptance for those changes.

<a id="osm-request-and-geometry-processing-development"></a>

## OSM requests and geometry processing

Use a small area with buildings, roads and water. Keep the same provider and
study rectangle for the following checks, within five minutes.

1. Enable only `Buildings` and `Road`. Note the feature count and geometry time.
2. Enable `Water`. The loader should request only water and any boundaries it needs.
3. Disable `Buildings`. The remaining downloads should be reusable.
4. Change the terrain in absolute mode. Compare road and water heights with a
   fresh solve. The outlines should stay in place. Check `Status` for reused
   layers and any missing categories.

The loader coordinates identical active transfers, waits for one
request slot per server origin and respects explicit server backoff. Area queries
select relation IDs/tags, then load complete boundaries in batches. A relation
already resolved for one tile/category is reused for another. Results merge
incrementally by source type and ID. This retains complete boundaries within the
budgets above, rather than clipping relation coordinates into incomplete rings.

Road/water geometry is processed in spatial groups. Road groups include neighbors
within the possible reach of cleanup and smoothing. Each water polygon includes
its own holes before merging. This keeps a pond on an island visible even when
the island is a hole in the surrounding lake.

Run the controlled checks from the repository root:

```bash
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- osm-coordination-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- osm-loading-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- osm-pipeline-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- osm-ring-assembly-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- osm-geometry-check
```

The coordination cases cover shared transfers, independent callers, same-origin
queueing, failure recovery, bounded backoff and cancellation. Loading fixtures
exercise complete boundaries across tiles and categories. Boundary checks cover
shuffled ways, touching rings, missing coordinates and a 3,000-segment outline.
Geometry fixtures compare grouped operations with global operations for overlaps,
touching regions, nearby cleanup neighbors, holes and nested islands. They also
exercise cancellation between units, invalid input and input/output limits. A
fixture with thousands of disconnected shapes checks that independent regions do
not enter one large topology call. These are deterministic behavior checks, not a
public-service or Rhino performance benchmark.

To measure the geometry step alone, run the larger offline road grid separately.
It builds 20,000 segments and checks for a valid polygon with 9,801 openings.
Compare its operation counts and time with the [Rhino test](VALIDATION.md#first-load-of-a-road-network--2026-12-13),
which also includes projection and surface construction.

```bash
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release -- osm-road-probe
```

For a live comparison, retain the exact WGS84 bounds and categories. Use a dense
urban road study and a small area crossing a larger lake or woodland. Start with
a small request, respect the provider's limits and record the loaded assembly
build. Compare a cold load, a repeated load and a retry after one category fails.

| Record | What it helps explain |
| --- | --- |
| Waiting/reuse stage and requests started | Shared work, cached data and endpoint/backoff delays |
| Response bytes and fetched/reused relations | Transfer volume and repeated large-boundary work |
| Data, parsing and geometry time | Whether waiting, decoding or conversion dominates this selection |
| Spatial groups, topology calls and peak call coordinates | How geometry work is distributed and whether a resource limit is near |
| Source/output categories, skipped features and warnings | Whether an apparently finished study is partial or changed during conversion |

A shared transfer may have been started by another load, so its request count
must be read alongside waiting/reuse information. Repeat the same study after a
terrain change to verify that cached raw data still produces current placed
geometry. Cancel during endpoint waiting, relation completion and geometry work;
then retry and confirm that no canceled or partial study becomes a complete cache
hit. Complete these cases through normal Grasshopper solutions on macOS and
Windows before claiming native acceptance or a measured dense-area speedup.
