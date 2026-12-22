# OSM context from vector tiles

This page is for a contributor planning or reviewing a change of the `Load OSM`
data source from Overpass API queries to pre-rendered vector tiles. It records
the current behavior that must be preserved, the proposed architecture, and the
open decisions. Nothing here is implemented yet.

## Why change the source

The current loader posts Overpass QL queries to two hardcoded public instances
(`overpass-api.de`, `overpass.private.coffee`). Public Overpass instances are
best-effort: they return capacity errors (HTTP 502), rate limits, or HTML error
pages with HTTP 200 when their backend is down. In live probes of a dense
urban block (Berlin Mitte, about 350 x 550 m), a cold load took 19 seconds,
11 requests, and returned an incomplete result; a smaller area failed
entirely. Both default endpoints were failing at probe time in different ways.
A cold load is seconds by construction (network round-trip, server queue,
query execution, response transfer), so client-side tuning cannot make it
fast. Pre-rendered vector tiles are served from CDNs, are immutable and
cacheable, and remove the query model entirely.

Freshness trade-off, accepted for this product: tile providers regenerate on
a schedule (daily to weekly), while Overpass is minutes behind the planet.
OSM context in RhinoSpatial is an orientation fallback behind official
sources, so days-old data is acceptable. Users who need fresher data can use
official WFS/OGC API sources through the existing vector loaders.

## Current behavior that must be preserved

The component contract is stable: GUID `e46bdb4f-3dd1-4cc8-bb32-83076f2a30b3`,
seven inputs (`OSM URL`, `Spatial Context`, `Buildings`, `Road`, `Water`,
`Green`, `Rail`) and six outputs (`Buildings`, `Road`, `Water`, `Green`,
`Rail`, `Status`). Buildings and Road default to on; the rest default to off.

The loader produces an `OsmDataSet` (Core `Models.cs`): five feature lists plus
metrics, status note, and unavailable/cached category lists. Each feature
carries geometry and a tag dictionary. The output builder
(`RhinoSpatialOsmOutputBuilder.cs`) reads only these tag keys:
`height`, `building:height`, `building:levels`, `min_height`, `min_level`,
`width`, `lanes`, `highway`, `railway`. A tile path that emits the same
`OsmDataSet` contract with equivalent tags leaves the output builder, the
geometry processor, the plan cache, and the component unchanged.

### Category definitions (current tag semantics)

| Category | Included today | Excluded today | Output today |
| --- | --- | --- | --- |
| Buildings | `building` or `building:part` non-empty (ways and relations) | invalid footprints skipped with diagnostics | extruded Breps; height from `height` -> `building:height` -> `building:levels` x 3 m -> 4 m default (minimum 4 m); base offset from `min_height` -> `min_level` x 3 m; courtyards preserved |
| Roads | `highway` in motorway, trunk, primary, secondary, tertiary, their `_link` variants, residential, service, unclassified | — | centerline buffered by width/2 (flat cap, round join), merged per spatial group with cleanup (0.24 x median width, clamped 0.9-6 m) and smoothing (0.35 x median width, clamped 2-10 m); small holes dropped (area threshold clamped 20-180 m2) |
| Water | `natural=water`, `waterway=riverbank`, `water` in river/canal/lake/pond/reservoir, `landuse=reservoir` | `intermittent`/`seasonal`/`covered`=yes, `location`=underground/underwater, any `tunnel`, `waterway` in ditch/drain/culvert | planar surfaces; each feature keeps its own holes (a pond on an island survives); union per spatial group |
| Green | `landuse` in grass/meadow, `leisure=park`, `natural` in wood/grassland | — | planar Breps with holes, no extrusion |
| Rail | `railway` in rail/light_rail/tram/narrow_gauge (the query also selects subway, but the parse filter drops it) | `location`=underground/underwater, `covered`=yes, any `tunnel` | centerline curves only; `ResolveRailWidth` exists but is not used by the output |

Road width resolution today: `width` tag (minimum 4 m) -> `lanes` x 3.25 m
(minimum 6 m) -> per-class defaults (motorway 18, trunk 16, primary 14,
secondary 12, tertiary 10, links 10/9/8/7/6, residential 7, service 5,
unclassified 6.5, other 8 m). Length tags accept feet notation.

Further current behavior to preserve: features are not clipped to the study
bounding box (Overpass returns whole ways that intersect it); a feature can
appear in several categories; way and relation IDs are distinct; roads and
water reuse completed plan surfaces per component; `Status` reports per-category
counts, data versus geometry times, reused or unavailable categories, and
skipped-feature diagnostics; cancellation applies between geometry operations;
a two-minute overall deadline covers loading and geometry.

## Proposed architecture

Replace the data source, keep the contract. A new tile client in
`RhinoSpatial.Core` fetches vector tiles, decodes them, maps layers and
attributes to the five categories, and emits the same `OsmDataSet` the output
builder consumes today. `LoadOsmComponent` keeps its GUID, ports, and output
semantics; only the client behind `LoadDataAsync` changes.

```mermaid
flowchart LR
    A["Load OSM component"] --> B["Tile client (new)"]
    B --> C["Tile fetch: bounded parallel HTTPS, disk + memory cache"]
    C --> D["MVT decode + tile-to-WGS84 math"]
    D --> E["Category mapping to OsmDataSet tags"]
    E --> F["OsmGeometryProcessor + RhinoSpatialOsmOutputBuilder (unchanged)"]
```

Key consequences:

- Relations need no resolution. Tiles carry pre-assembled multipolygon
  boundaries, so `OsmRelationResolver`, the relation cache, and the
  relation-completion round-trips are deleted with the Overpass path.
- Tile fetches want bounded parallelism (4-8 concurrent), not the serial
  per-origin coordination used for Overpass politeness. CDNs are built for
  concurrent tile requests.
- Tiles are immutable per z/x/y but their content changes when the provider
  regenerates. Cache honors HTTP caching headers with a cap (proposed: at most
  7 days), and `Status` says when cached tiles were used.

### Candidate providers

Free, no API key, global planet coverage, verified as of writing:
OpenFreeMap (OpenMapTiles schema), Maptoolkit.org (OpenMapTiles schema),
VersaTiles (Shortbread schema). Plan supports the OpenMapTiles schema first;
the `OSM URL` input becomes a tile URL template override (for example
`https://tiles.example.org/planet/{z}/{x}/{y}.pbf`) so users can point at a
self-hosted or paid provider. Shortbread support is a separate mapping and not
part of the first phase. Attribution: ODbL plus provider attribution, stated in
the docs and `Status`.

### Category mapping (hypothesis to verify in the spike)

| Category | OpenMapTiles layer (candidate) | Attribute mapping to today's tag keys | Verify in spike |
| --- | --- | --- | --- |
| Buildings | `building` | `render_height` -> `height`; `render_min_height` -> `min_height`; missing height keeps the 4 m default | layer minzoom, class values, height coverage, whether `building:part` exists |
| Roads | `transportation` (line features) | class -> `highway` values (minor -> residential/unclassified, ramp -> `_link` variants) so today's width defaults still apply; `lanes` if present -> `lanes` | exact class values, ramp attribute, lanes availability |
| Water | `water` (polygons) | class -> `natural`/`water` keys; `intermittent` attribute -> exclusion | class values, intermittent/covered/tunnel attributes |
| Green | `landcover`, `landuse`, `park` | class -> `landuse`/`leisure`/`natural` keys | exact class values per layer |
| Rail | `transportation` (rail classes) | class -> `railway` values; tunnel attribute -> exclusion | rail class values, tunnel attribute; decide the subway question deliberately (today it is selected then dropped) |

The mapping writes today's tag keys, so `ResolveBuildingHeight`,
`ResolveRoadWidth`, and the exclusion logic keep working unchanged. Where a
tile attribute has no equivalent (for example `lanes`), behavior falls back to
today's class defaults, which is also today's behavior for ways without the tag.

### Geometry and dedupe

MVT geometries arrive as assembled polygon rings and linestrings in tile-local
coordinates; standard slippy-map math converts them to WGS84, and the existing
EPSG:4326 -> context transform pipeline applies unchanged. Features are not
clipped to the study bbox, matching today. Features spanning tile boundaries
appear in several tiles and are deduplicated by feature id; if a provider does
not expose stable ids, fall back to a geometry hash (verify in the spike).
Zoom is chosen from the bbox size with a tile-count budget (proposed: at most
64 tiles per load); layer minzoom/maxzoom behavior is verified in the spike.

### MVT decoder

MVT is protobuf-based. Two options: a small purpose-built decoder (layer,
feature, geometry commands, tags; roughly 300-500 lines, fixture-tested), or
the `Mapbox.VectorTile` package (dependency change requires package inspection
and a `THIRD-PARTY-NOTICES.md` update). Repository policy prefers the
purpose-built version unless the spike shows a genuine need. Decision after
the spike.

## Phases

1. **Spike (decision gate).** Fetch tiles for the Berlin probe block from
   OpenFreeMap; record layer names, class values, height/lane/id attributes,
   zoom behavior, URL pattern, and end-to-end latency; compare category counts
   against the Overpass probe (103 buildings). Produces the finalized mapping
   table and a go/no-go on height and width parity. Read-only; recordings
   become offline fixtures.
2. **Core tile client.** Decoder, tile math, bounded-parallel fetcher with
   cancellation and byte limits, disk cache (reuse `SourceDownloadCache`),
   memory cache. Offline fixture suite in the sandbox pattern.
3. **Category mapping.** Tile layers/attributes -> `OsmDataSet` with today's
   tag keys; dedupe; per-category fixture tests including exclusions
   (tunnel, intermittent, underground).
4. **Component wiring.** Swap the client behind `LoadDataAsync`; update
   `Status` source notes; implement the `OSM URL` input semantics decision.
5. **Validation and docs.** Rewritten OSM sandbox suites, live dense-area
   cold/warm timings against the 19 s baseline, global spot checks (for
   example Sao Paulo, Seoul), cancellation and limit checks, native Rhino
   checks per the [validation checklist](../../examples/VALIDATION.md).
   Update [COMPONENT_REFERENCE.md](../COMPONENT_REFERENCE.md) (Load OSM
   section), [SERVICE_RELIABILITY.md](SERVICE_RELIABILITY.md), the README
   table, [CHANGELOG](../../CHANGELOG.md), the
   [TEST_SOURCES.md](../TEST_SOURCES.md) catalogue, and
   [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md) if a decoder
   dependency was added.
6. **Retire the Overpass path (decision gate with Pascal).** Delete
   `OsmClient` query building, `OsmRequestCoordinator`,
   `OsmRelationResolver`, and the relation cache after tile parity is
   verified. Keep `OsmGeometryProcessor`, the output builder, `OsmPlanCache`,
   and the `OsmDataSet` models.

## Component and UX suggestions

These are independent of the source change and can be decided separately.
They follow from reading the current implementation.

1. **Lead `Status` with the human summary.** Today the output concatenates
   raw metrics (request counts, KiB, relation reuse, parse and topology
   timings) into one long string. Keep the single `Status` port, but order
   it as: what loaded (per-category counts), source and freshness (provider,
   cached-tile note), then warnings; append raw metrics only when a warning
   is present. The audience reads "103 buildings, 41 roads; tiles cached
   2 h ago", not "HTTP started: 11; response data: 240.2 KiB".
2. **Cause-specific failure messages.** Replace generic advice ("retry later
   or use a smaller area") with the actual cause: provider unreachable, tile
   missing, decode failure, or a named limit reached. Mostly moot once tiles
   replace query timeouts, but the taxonomy should survive the rewrite.
3. **Separate network and geometry deadlines.** One two-minute deadline
   currently covers downloading and geometry processing, so a slow road
   union can masquerade as a network timeout. Give each stage its own budget
   and report which stage hit the limit.
4. **Progressive category results (optional, measure first).** The component
   is already task-capable with progress callbacks; each category could
   publish as it completes instead of all-or-nothing at the end. Only worth
   it if measurements show users waiting on the slowest category.
5. **Small cleanups found while reading** (can ride along with the rewrite):
   `ResolveRailWidth` is defined but unused, because rail outputs centerlines
   only; the rail query selects `subway` while the parse filter drops it (see
   open decisions); the default endpoint constant is duplicated between the
   component and the client.
6. **One shared tile cache in Core.** A single static cache shared by all
   `Load OSM` instances, following the pattern of today's shared Overpass
   cache, so components studying nearby areas reuse the same tiles. Also the
   foundation if a basemap component ever reuses the same tiles; that is out
   of the current scope.
7. **Keep the input name `OSM URL`, change only its description.** The
   stability principle preserves component and parameter names; the
   description should describe the tile URL template once the source changes.

## Open decisions

1. **Height parity.** If tiles lack usable height attributes, extrusion
   falls back to the 4 m default for all buildings — a real functionality
   loss. Gate: spike result; fallback is keeping a hybrid source.
2. **`building:part`.** Likely absent from tiles. Accept massing-only
   buildings, or keep a secondary source for parts. Pascal decides.
3. **`OSM URL` input semantics.** Repurposing it from Overpass endpoint to
   tile URL template breaks existing custom Overpass URLs (the input is
   documented as a legacy/advanced override). Repurpose with a migration note,
   or keep Overpass selectable during a transition. Pascal decides.
4. **Tile freshness cap.** Proposed at most 7 days with HTTP header
   revalidation; `Status` notes cached use. Confirm the cap.
5. **Decoder dependency.** Purpose-built versus `Mapbox.VectorTile`. After
   the spike.
6. **Provider usage policy at plugin scale.** Free providers have fair-use
   expectations; the template input gives a self-hosted escape hatch. Monitor
   and document.
7. **Subway handling.** Today the query selects subway and the parse filter
   drops it. Decide deliberately in the mapping rather than inheriting the
   inconsistency.

## Success metrics

- Cold load of the Berlin probe block under 1 second (today: 19 s and often
  incomplete or failing entirely).
- Repeat load from cache under 100 ms; repeat works offline.
- All five categories present; building counts close to the Overpass baseline;
  road/water/green/rail counts explained by the mapping table.
- Loads succeed in regions where the public Overpass instances fail.
- Component GUID, ports, and saved definitions keep working unchanged.
