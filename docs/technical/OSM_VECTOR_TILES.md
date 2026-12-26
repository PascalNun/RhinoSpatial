# OSM context from vector tiles

This page is for a contributor reviewing the `Load OSM` vector-tile source and
its geometry/output contracts. It records the implemented architecture, the
behavior that must be preserved, measured evidence, and the remaining limits.
The original Overpass geometry loader has been retired; the optional building
attribute-enrichment query described below remains a separate hybrid path.

## Why the source changed

The former loader posted Overpass QL queries to two hardcoded public instances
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

## Former Overpass behavior used as the compatibility baseline

The component keeps GUID `e46bdb4f-3dd1-4cc8-bb32-83076f2a30b3` and the
original seven inputs (`OSM URL`, `Spatial Context`, `Buildings`, `Road`,
`Water`, `Green`, `Rail`) and six outputs (`Buildings`, `Road`, `Water`,
`Green`, `Rail`, `Status`) at their existing indices. Buildings and Road
default to on; the other source categories default to off. Appended inputs
`Plan Curves` and `Attribute Tree`, and appended outputs `Plan Curves` and
`Attributes`, are default off/empty and do not renumber the original contract.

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

Further current behavior to preserve: a feature can
appear in several categories; way and relation IDs are distinct; roads and
water reuse completed plan surfaces per component; `Status` reports per-category
counts, data versus geometry times, reused or unavailable categories, and
skipped-feature diagnostics; cancellation applies between geometry operations;
a two-minute overall deadline covers loading and geometry.

## Implemented architecture

The data source changed while the `OsmDataSet` contract remained intact. The
tile client in `RhinoSpatial.Core` fetches vector tiles, decodes them, maps
layers and attributes to the five categories, and emits the same `OsmDataSet`
the output builder consumes. `LoadOsmComponent` keeps its GUID and original
port indices; the appended plan and attribute outputs are optional additions.

```mermaid
flowchart LR
    A["Load OSM component"] --> B["Tile client"]
    B --> C["Tile fetch: bounded parallel HTTPS, disk + memory cache"]
    C --> D["MVT decode + tile-to-WGS84 math"]
    D --> E["Category mapping to OsmDataSet tags"]
    E --> F["Bounded geometry processing + Rhino output builder"]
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

### Category mapping (verified in the spike)

| Category | OpenMapTiles layer (verified) | Attribute mapping to today's tag keys | Decisions (2026-12-20) |
| --- | --- | --- | --- |
| Buildings | `building` (z13-z14) | `render_height` -> `height` (0 or missing keeps the 4 m default); `render_min_height` -> `min_height`; feature id present on all features | `hide_3d=true` features skipped for now; a future toggle may include them |
| Roads | `transportation` lines, class in motorway/trunk/primary/secondary/tertiary/minor/service, `ramp=1` -> `_link` variants | class -> `highway` tag so today's width defaults apply; no `lanes` attribute exists, so widths use today's class defaults (also today's behavior for ways without the tag) | `brunnel=tunnel` or negative `layer` excluded (below grade, decision 9); positive layers stay at grade (decision 11) |
| Water | `water` polygons, class in lake/pond/river/canal/reservoir; `ocean` uses a separate bounded coastal pass | class -> `natural`/`water` keys; `intermittent=1` -> exclusion; `brunnel=tunnel` -> exclusion; `id` attribute present | `swimming_pool` class excluded; ocean is clipped before checked intersection/union and never uses building orphan-hole promotion |
| Green | `landcover` class=grass (all subclasses) or class=wood | class/subclass -> `landuse`/`leisure`/`natural` keys | all grass subclasses included (deliberately broader than today's filter: scrub/garden/flowerbed now count as green) |
| Rail | `transportation` class=rail, subclass in rail/light_rail/tram/narrow_gauge | subclass -> `railway` tag; `brunnel=tunnel` -> exclusion | subway dropped for now (parity with today's effective output); a future toggle may include it |

The mapping writes today's tag keys, so `ResolveBuildingHeight`,
`ResolveRoadWidth`, and the exclusion logic keep working unchanged.

### Geometry and dedupe

MVT geometries arrive as assembled polygon rings and linestrings in tile-local
coordinates; standard slippy-map math converts them to WGS84, and the existing
EPSG:4326 -> context transform pipeline applies unchanged. Everything is
clipped exactly to the study bbox (decision 7). Zoom is chosen from the bbox
size with a tile-count budget (at most 64 tiles per load); layer
minzoom/maxzoom behavior is verified in the spike.

**Provider ids are batch labels, not feature identities** (measured during
native testing, 2026-12-23). The provider merges thousands of distinct
buildings with identical attributes into one tile feature — one recorded tile
carries 35 building features holding 2,269 polygon parts, the largest feature
alone 1,814 separate footprints. The same id also reappears in adjacent tiles
for unrelated batches, and the provider sometimes delivers the same footprint
two or three times, both across tiles and within one tile. Dedupe therefore
runs geometrically on individual polygon parts (decision 8): every part is a
footprint candidate, clipped to the study box first (box intersection
distributes over the union of copies, so clipping first is exact), then
reunited by STRtree + union-find when tags are identical and the copies
overlap — across tiles on any positive area overlap (buffer-zone copies),
within one tile only above half mutual coverage (near-complete copies; distinct
neighbours that merely touch or slightly overlap stay separate), with a
bit-identical ring hash as a cheap shortcut. Each resulting footprint is
emitted as its own `OsmAreaFeature` with exactly one outer ring, so one
invalid ring can only ever hide one building — the output builder skips a
whole feature when one ring fails, and batch-sized features hid hundreds of
buildings at once. Line parts keep their per-id grouping and LineMerger
merging, with the same geometric reunite across tiles.

Inner-ring repair determines ownership before applying the degenerate-hole
rule, so a narrow ring outside every shell remains a standalone footprint. A
valid hole covered by a shell is omitted when its negative buffer at the
existing `1e-8`-degree tolerance is empty; these degenerate slivers can collapse
during Rhino's short-segment cleanup and previously caused the whole building
to be skipped. Touching holes are shrunk only when erosion returns one valid
ring without new holes. If area or perimeter changes by more than 2%,
re-expanding the result must restore the original within a 2% symmetric-difference
residual.
Otherwise the original feature is retained for the normal diagnostic and the
status names the rejected repair. Ordinary courtyards remain intact.

At output time, the complete projected shell-and-hole polygon is validated,
not just its individual rings. If projection makes a contacting hole cross its
shell by a numerical ulp, the first fallback shrinks only the contacting holes
with bounded, increasing offsets. The shell and every unaffected hole remain
unchanged; the hole count must stay identical, each repaired hole must remain
inside its original hole, and total area may change only within `1e-5` relative
tolerance. Outside/overlap residuals are limited to `1e-8` relative to the
original hole, and no individual hole may lose more than 2% of its area. A zero-buffer is a last resort and is rejected when it creates
multiple parts, changes the hole count, or exceeds the same area guard. Valid
footprints keep the original Rhino curve path. Post-union water regions get the
same guarded retry when Rhino rejects their planar boundaries. Invalid shells
can reach the guarded zero-buffer fallback even when holes are present; the
fallback still has to preserve the hole count, area and output limits. Repair
hole-pair candidates use envelope indexes, cancellation and the same
comparison/operation budgets as other topology work, and limit exceptions are
not swallowed. Successful repairs are remarks; unsafe repairs retain the skip
diagnostic. Native Rhino Brep validation remains necessary for this output-stage
path.

### Road topology and numerical recovery

Road shaping retains the continuous path for ordinary groups: complete road
regions are merged in balanced batches, eligible enclosed blocks use the
existing block-wise path, and other geometry goes through the four checked
buffer passes. A large hole-rich component can instead go directly to bounded
tiling. At the default policy this means at least 64 holes, more than 16,384
points in the component, and more than 4,096 points in its exterior ring. The
whole merged input must fit the operation budget, and every geometry, coordinate,
chunk and comparison limit must be at least its production default. An operation
or output limit from a continuous **road buffer** can also retry through tiling;
study-wide, shape and comparison failures remain hard limits. Reduced custom
policies never use this fallback.

Tiling covers the **whole merged geometry**, including a `MultiPolygon`; nearby
components are not shaped independently and returned as an overlapping
collection. It starts with a 4 x 4 grid, subdivides to depth 6, and visits at
most 256 tiles. The halo is `4 * (cleanup + smoothing) + 0.01` in projected map
units, allowing for mitred influence across the four buffer passes. Each tile
keeps its original clip, cleaned result and smoothed result. Tile-local buffer
pairs are strict: an empty intermediate stays empty instead of rescuing only
that clip. Cleaned and smoothed leaf outputs are flattened and assembled
separately, so empty-pair fallback is decided for the whole layer, not for one
tile. Original clips are reused only when the whole cleanup pair needs its
fallback. Every clip, buffer and crop retains operation/output checks,
cancellation and a cumulative clipping-input budget.

Assembly always performs its union, validity, area and cancellation checks,
even for one root. The untouched production policy has a separate whole-assembly
input allowance of `4 * MaximumOperationCoordinates` and output allowance of
`4 * MaximumOutputCoordinates`; these do not raise the per-operation buffer cap.
Every customized policy uses its literal operation and output caps instead.
Assembly rejects an area residual above `max(1e-7, inputArea * 1e-7)`. Empty
intermediates follow the explicit whole-pair fallback; failures never publish
partial, unshaped or over-budget output. Assembly also enforces the configured
shape cap; source-batch chunking and whole-assembly accounting are separate
budgets.

The accepted approximation bound is explicit in `OsmGeometryTolerance`: at most
`0.01` projected map units of vertex-to-segment deviation in either direction
and at most `1e-5` relative symmetric-difference area. The recorded real-crop
regression checks both limits, while the internal assembly area guard remains
stricter at `1e-7`. This is an acceptance bound verified by recorded
regressions and probes, **not** a continuous-reference comparison recomputed for
every load. `Status` therefore calls the path approximate and prints the accepted
limits instead of implying bit-identical geometry.

The legacy binary overlay can also reject nearly coincident nodes during a
pairwise union. `UnionPair` retries only that `TopologyException` with
`UnaryUnionOp.Union`, under the same input, output and cancellation checks;
budget errors and other invalid geometry still propagate. `Status` names bounded
road tiling and numerical union retries as informational details, not as an
orange warning by themselves.

The plan cache stores the road-block, tiled-group and union-retry counts with
its surfaces. A cache hit restores those per-layer counts into the new processor,
so a second solve keeps the same approximate-path disclosure and accepted limits
instead of silently presenting cached geometry as continuous. The managed suite
checks recovery-count restoration and validation; the actual two-solve Grasshopper
`Status` check remains a native Rhino acceptance item.

Private tile intersections use `IntersectionKnownValid` only for checked
operation outputs and validated boxes constructed by the tiler. This avoids
repeating full input validity and finite-coordinate scans on the large left-hand
geometry while preserving the overlay order, every coordinate budget,
cancellation checks and output validation. Public `Intersection` calls still
validate arbitrary caller input; non-finite, overflowing, and degenerate tile
bounds fail explicitly, and each small right-hand tile box is validated before
the overlay. In a paired cached-road probe, the normalized geometry hash, area
(`1650528.7465116128`), 324,457 points and 14
parts were identical before and after this change. One paired shaping run moved
from about 4.8 s to 4.5 s; repeated timings varied, so this is local evidence,
not a guaranteed speedup or a removal of the underlying road overlays.

`osm-geometry-check` now has 36 cases. They cover continuous equivalence for
single and multipart tiled fixtures, multipart interaction preservation, the
whole-geometry empty-buffer counterexample, cancellation, reduced budgets,
custom assembly caps, single-root assembly, recovery-count restoration,
invalid tile bounds, public intersection validation and the accepted numerical
tolerance.
A recorded four-polygon numerical-union fixture in `sandbox/fixtures/osm-union-*.wkt`
proves the binary failure, direct unary equivalence, component/hole counts and
negative error paths. `sandbox/fixtures/osm-road-tolerance-*.wkt` records the
real maximum-deviation crop and its continuous reference. Four reported live-tile bounding boxes also completed through the managed
road pipeline. The former large-road budget case produced 324,457 points in 14
valid parts in about 4.8 s; its continuous reference took about 19.4 s. Their
net area difference was 0.0363 square map units (relative `2.2e-8`), while a
4 x 4 per-tile symmetric-difference check totaled 6.2255 square units (relative
`3.8e-6`). The 649,638 vertex samples checked in both directions (stride 1,
including duplicate ring closures) had maximum deviation `0.00345` map units and
none exceeded `0.01`; these measurements are within the
accepted `1e-5` relative-area and `0.01` vertex-deviation limits. Large-area
tiling is explicitly approximate, not bit-identical. The former
non-noded-union case produced 324,525 points in 15 valid parts in about 17.5 s
versus 47.2 s continuously; its net area difference was 0.0233 square units
(relative `1.1e-8`). A separate multipart preservation case remained exactly
equal to its continuous reference (166,484 points, 10 parts, zero
symmetric-difference area). These are managed NTS measurements with the probe's
Rhino-like short-segment cleanup, not native Rhino acceptance; the native point
count and planar-Brep result still need to be checked in Rhino.

### Coastal water and output contracts

`class=ocean` is mapped to `natural=water` and `water=ocean`, but it does not
enter the building-oriented deduplication or inner-ring repair path. Each valid
source part is preflighted, clipped to the study box through the checked
`OsmGeometryProcessor.Intersection` operation, and grouped by intersecting
envelopes. Each group is united with the existing component/chunk/operation/
output budgets. The resulting polygons retain their own exterior and interior
rings, so land holes and nested water islands are not filled or promoted.
Invalid fragments are counted in `Status`; an over-budget connected region
throws a limit instead of emitting raw fragments for a second unbounded union.
Provenance is determined for each emitted part, not for the whole envelope
group. A part with one known contributor retains that contributor's provider
batch ID and tags, including selection-created fragments and disjoint nested
islands. A genuine multi-contributor part uses `SourceType=tile-stitched`;
its metadata says `merged-stitched` and omits `ProviderId` rather than
inventing one identity. Its numeric `Id` is only the internal zero sentinel.
Contributor keys include tile and feature ordinal, so equal provider IDs on
different tiles do not collapse into one identity. Raw clipping input has an
independent cumulative input budget; emitted fragments and final features use
the remaining study budgets, making acceptance independent of candidate order.
The status distinguishes groups that joined into one region from groups that
remained separate parts. Adjacent-tile, selection-cut, full-tile, hole/island,
invalid-fragment, provenance and budget fixtures are in
`osm-tile-mapping-check` (27 cases).

Map helpers can report a selection on an adjacent world copy, such as
`-216.531386` instead of `143.468614`. OSM normalizes both longitude endpoints
together by whole 360-degree turns before tile enumeration, clipping and
enrichment; it never clamps the endpoints independently. The browser map
helper publishes the same normalized interval for every projected bbox. Before
output transformation, OSM compares equivalent branches with the resolved
context and shifts mapped geometry only when another branch is a substantially
better match, keeping the placement origin aligned for geographic and projected
contexts. Ordinary intervals and equivalent world-copy intervals therefore
select the same tiles and geometry. A selection that genuinely crosses the antimeridian
still needs two tile/clipping ranges and is rejected with an explicit
diagnostic. The ocean pass does not join the extreme-east and extreme-west
tiles as though they were adjacent, so coastal support must not be described
as continuous worldwide coverage until wrapped context bounds, tile
enumeration and CRS wrapping are designed together.

The appended `Plan Curves` output transforms mapped source outer/inner rings
and road/rail centerlines to one shared plan Z. It is a flat 2D representation,
not terrain-following geometry and not a plan-surface mode, and it is computed
independently of the road/water Brep caches. Final geometry receives curated
`RhinoSpatial.OSM.*` user strings after model-unit conversion. The optional
`Attributes` tree uses the same records and addresses each item by output
index, geometry path and item ordinal. Provider IDs are labeled as provider
batch IDs, never OSM way IDs; merged road/water outputs carry region-level
provenance only. The normal bake path is followed by a copy of these strings
to baked object attributes. Native bake/save/reopen and legacy-definition
checks remain required.

### Attribute enrichment (hybrid, decided 2026-12-23)

Tiles stay the fast geometry base; an optional query adds the attributes the
tile schema drops. After mapping, one Overpass POST query
(`way["building"]` + `way["building:part"]`, `out tags geom`) fetches full-tag
ways for the study box; they are matched to the deduped footprints
geometrically (intersection over the smaller area above 0.5, best coverage
wins, ties prefer the smaller way then the lower id) because tile feature ids
are provider batch labels, not OSM ids. Measured on the Frankfurter probe box:
893 of 895 ways matched a footprint (892 above 0.9 coverage), 846 of 847
footprints matched a way, and the underground station concourse matched its
footprint at 0.99.

Applied attributes (decision 10): footprints whose best-matched way lies below
grade (any negative layer or level number, including semicolon lists like
`level="-2;-1"`) are filtered out — underground structures no longer appear as
overground buildings; single-value explicit `height`/`min_height` tags override
the tile-rendered values. Height lists and unparseable values are ignored.

The query runs with a 20 s budget, fails over to a mirror instance on capacity
errors (the public instances return 502/503 when busy), and is disk-cached by
query text. A timeout makes one offline pass over at most 16 recently written
response files and 16 MiB in total, newest first. Ways are limited to envelopes
intersecting the study box and deduped by id; cached matching requires coverage
above 0.9, while live matching keeps the 0.5 threshold. `Status` names the
timeout, cached response count and matched/total buildings, and unmatched
footprints stay tile-only. If no cached ways match, or the failure is not a
timeout, the original tile-only fallback and reason remain. Measured cost: 0.3 s
for a small selection (895 ways with geometry), 46-52 s for a large one (5,213
ways) — large selections usually exhaust the budget and fall back. Sandbox suite:
`osm-enrichment-check` (25 cases). Failures are reported with their reason
(HTTP status, timeout, unreachable host), enrichment time appears separately
in `Status`, building skip messages include the footprint location (provider
ids are batch labels shared by many footprints), and a failed cell query is
remembered for two minutes. That cache avoids re-requesting the same failed
cell; it does not imply that every multi-cell solve is instantaneous. HTTP
counters describe returned successful results, not every attempted request, so
cached tiles or a failed enrichment path can report zero requests despite network
activity.

Large areas are split into cells of at most ~800 m latitude (longitude widened
by 1/cos(latitude)), queried with bounded parallelism (3 — the public instances
rate-limit higher concurrency with HTTP 429) and a scaled total budget (20 s up
to 4 cells, +5 s per additional cell, capped at 60 s). Each cell is disk-cached
under its own query key, ways crossing cell borders dedupe by id, and any cell
failure fails the live query. A non-timeout cell failure published before the
total deadline signals a separate internal stop source, cancels queued and active
siblings, observes all workers, and rethrows the original error instead of waiting
for unrelated cells. If workers complete together, that published error has
explicit priority over a sibling timeout. If the total deadline had already
expired when the error was published, the timeout retains priority. User
cancellation is checked on both the early and drained paths. Internal stop
cancellation is not recorded as a cell timeout or a failed query. Timeout-only
coordination is deliberately unchanged: workers drain under the existing budget
and the bounded cached fallback retains its previous coverage behavior.
Succeeded cells stay cached, so repeated attempts make progress cell by cell. On
a timeout, the bounded cached fallback may cover only part of the selection; it
reports that coverage explicitly rather than presenting cached data as a
complete live result. Controlled regressions cover a blocked sibling during an
HTTP 504, a published 504 completing together with a sibling timeout, and cached
fallback across a multi-cell timeout. Measured 2026-12-24: a
tag-narrowed query (only ways carrying layer/level/height tags) returned 4x
fewer ways but the same ~47 s latency on the large box, and even the small box
took 37 s under server load vs 0.3 s when idle — the public server's condition,
not the query shape, dominates latency.
Cell-splitting addresses the size-dependent scan cost when the server has
capacity; it cannot fix contention. A live run of the 4-tile box (9 cells)
failed after 42 s with HTTP 504 while the server was overloaded.

Where a matched way maps both `building:levels` and `roof:levels` and carries
no explicit height, the building height gains 3 m per roof level on top of the
tile-rendered value (decision 12). Verified live on the Frankfurter probe box:
244 buildings raised (8->11 m, 11->14 m, ...), the same 3 underground
footprints filtered as before.

### MVT decoder

MVT is protobuf-based (Tile layers = field 3; Layer name = 1, features = 2,
keys = 3, values = 4, extent = 5, version = 15; Feature id = 1, tags = 2,
type = 3, geometry = 4; Value string = 1, float = 2, double = 3, int = 4,
uint = 5, sint = 6, bool = 7). The spike proved a small purpose-built decoder
is sufficient: ~150 lines for inspection, an estimated 300-400 lines with
full geometry command decoding. **Resolved: purpose-built, no additional
decoder dependency**, fixture-tested in the sandbox pattern. Repository policy
prefers this over adding `Mapbox.VectorTile`, which would also require a
`THIRD-PARTY-NOTICES.md` update.

Polygon features may contain up to 65,536 rings and 1,000,000 points. Features
above 32 rings use the project's existing NetTopologySuite STRtree to supply
envelope candidates; the decoder still applies the same envelope-containment
and ray-casting predicate to each candidate, preserving nesting depth and
smallest-container ownership without an all-pairs scan. Smaller features use
the exhaustive predicate directly. At most 1,000,000 candidate comparisons are
allowed per feature, so pathological nesting fails explicitly instead of
growing without bound. A failed tile is not cached as complete.

## Spike results

Read-only probe against OpenFreeMap on 2026-12-20, Berlin Mitte study box
13.400-13.405 / 52.520-52.525 (the box where the Overpass probe returned 103
buildings from a partial load in 19.2 s). z14, 4 tiles, minimal purpose-built
MVT decoder (~150 lines for inspection; a production decoder with full
geometry decoding is estimated at 300-400 lines, no dependency needed).

- **Fetch:** 298 ms wall time with 4 parallel requests, 1.93 MB total
  (105-428 ms per tile sequentially). Repeat loads from a disk cache need no
  network. Against the 19.2 s incomplete Overpass load this is roughly 60x
  on transfer alone; the 100x end-to-end target is plausible because the
  geometry pipeline is unchanged.
- **Tile URLs are build-stamped** (`.../planet/20261220_080001_pt/{z}/{x}/{y}.pbf`)
  and immutable per build. The TileJSON document advertises the current build
  and the full layer/field schema. Cache keys can use the full URL; freshness
  becomes a TileJSON revalidation interval, not a tile TTL. maxzoom is 14, so
  z14 is the finest available zoom; a site-sized box needs 1-4 tiles.
- **Height parity confirmed.** All 84 tile buildings intersecting the study
  box carry a positive `render_height`; `render_min_height` is present on all
  features (mostly 0, with elevated parts at 2-28 m). The 4 m default remains
  the fallback for 0/missing heights.
- **Feature ids are present on 100% of features in every layer**, and 9,328
  (layer, id) pairs appeared in more than one of the 4 tiles. *Corrected
  2026-12-23 after native testing:* ids identify attribute batches, not
  real-world features (see Geometry and dedupe); dedupe by (layer, id) is
  neither required nor sufficient, and the mapping reunites copies
  geometrically instead.
- **Building count:** 84 tile buildings in the box versus 103 from the
  partial Overpass load. Same order of magnitude; differences are explained
  by the Overpass load being incomplete, `hide_3d` part handling, and bbox
  semantics (Overpass selects ways with a node inside; tiles are tested by
  feature-envelope overlap). Not exact parity — the mapping decisions below
  tune it.
- **Roads:** classes primary/secondary/tertiary/minor/service present (no
  motorway/trunk in this central tile), `ramp=1` on 22, `brunnel=tunnel` on
  225, `brunnel=bridge` on 109. No `lanes` attribute exists in the schema.
- **Rail:** class=rail with subclasses rail/light_rail/tram/subway present;
  `brunnel=tunnel` available for the existing exclusion.
- **Water:** classes pond/lake/river/swimming_pool with `intermittent` and
  `id` on all features; `swimming_pool` is not in today's filter.
- **Green:** landcover class=grass (1,189) with subclasses grass/scrub/park
  (87)/garden/meadow/grassland, class=wood (8). The `park` and `landuse`
  layers carry no classes that today's filter includes.

## Phases

1. **Spike (completed — see Spike results).** Fetched and decoded z14 tiles
   for the Berlin probe block from OpenFreeMap; verified layer names, class
   values, height/id attributes, zoom behavior, URL pattern, and latency;
   compared category counts against the Overpass probe. Produced the verified
   mapping table above and confirmed height parity. Recordings are retained
   as offline fixtures for phase 2.
2. **Core tile client (completed — 678bb30, f2155f1).** Decoder, tile math,
   bounded-parallel fetcher with cancellation and byte limits, disk cache,
   memory cache. Offline fixture suite in the sandbox pattern
   (`osm-tile-check`, `osm-tile-client-check`). The disk cache is a small purpose-built tile
   cache keyed by the build-stamped URL (immutable content, so presence plus
   length is sufficient validation); `SourceDownloadCache` proved ATOM-specific
   on reading (payload inspection for CityGML/ZIP/GeoJSON) and is not reused.
3. **Category mapping (completed — 65b3caa).** Tile layers/attributes ->
   `OsmDataSet` with today's tag keys; dedupe; per-category fixture tests
   including exclusions (tunnel, intermittent, underground)
   (`osm-tile-mapping-check`).
4. **Component wiring (completed — f35d16d).** The client behind
   `LoadDataAsync` is swapped; `Status` source notes updated; the `OSM URL`
   input semantics decision implemented (TileJSON URL or `{z}/{x}/{y}`
   template, empty = built-in OpenFreeMap).
5. **Validation and docs (completed — 07b7845; live timings and native Rhino checks remain on Pascal's checklist).** Documentation updated
   ([COMPONENT_REFERENCE.md](../COMPONENT_REFERENCE.md) Load OSM section,
   [SERVICE_RELIABILITY.md](SERVICE_RELIABILITY.md), README,
   [CHANGELOG](../../CHANGELOG.md),
   [TEST_SOURCES.md](../TEST_SOURCES.md),
   [RELIABILITY_WORKFLOWS.md](../../examples/RELIABILITY_WORKFLOWS.md)).
   Still open: live dense-area cold/warm timings against the 19 s baseline,
   global spot checks (for example Sao Paulo, Seoul), and native Rhino
   checks per the [validation checklist](../../examples/VALIDATION.md) —
   these need Rhino and Pascal's manual run.
   Update [COMPONENT_REFERENCE.md](../COMPONENT_REFERENCE.md) (Load OSM
   section), [SERVICE_RELIABILITY.md](SERVICE_RELIABILITY.md), the README
   table, [CHANGELOG](../../CHANGELOG.md), the
   [TEST_SOURCES.md](../TEST_SOURCES.md) catalogue, and
   [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md) if a decoder
   dependency was added.
6. **Retire the Overpass path (completed — aad153b, on Pascal's go).** Deleted
   `OsmClient` query building, `OsmRequestCoordinator`,
   `OsmRelationResolver`, the relation cache and the five legacy sandbox
   suites. Kept `OsmGeometryProcessor`, the output builder, `OsmPlanCache`,
   and the `OsmDataSet` models; `OsmLoadMetrics` moved to `Models.cs`.
7. **Efficiency pass (completed — on Pascal's go, 2026-12-20).** Driven by
   measurements, not assumptions, using the sandbox `osm-tile-bench` command
   against the live built-in provider (Berlin Mitte fixture box, a 24-tile
   dense box, a sparse countryside box) plus controlled in-process timings.
   Numbers are machine- and network-dependent.

   Measured stage costs:

   | Stage | Measurement |
   | --- | --- |
   | Cold load, 4 tiles / 1.9 MB | ~0.7 s; network latency dominates, and the first load in a process also pays connection setup |
   | Cold load, 15 sparse tiles / 75 KB | ~0.1–1 s, same latency bound; steady-state 15 tiles fetch in ~110 ms |
   | Disk-warm load | decode-bound, ~13–17 ms per tile |
   | Memory-warm load | ~0 ms |
   | Category mapping, 24-tile dense box | ~0.4–1.1 s, dominated by building fragment unions (top 5 groups = 87% of union time; one 1,483-polygon complex alone ~440 ms) |
   | Decode, isolated | ~17 ms/tile all layers, ~3.5 ms/tile building-only; skipped layers cost ~0.5 ms/tile |

   Changes kept, each with measured evidence:

   - The memory cache key now includes the layer-filter signature. A category
     toggle previously reused layers decoded with the previous filter and
     silently dropped newly enabled categories; a regression test covers both
     widening and narrowing the filter.
   - Fragment unions repair invalid rings (zero buffer, one retry) instead of
     crashing the load. Live tile data threw `side location conflict` on two
     building groups; the regression test uses the captured rings and fails on
     the old code.
   - Fragment unions cluster polygons by envelope interaction (STRtree +
     union-find) and union only interacting clusters; disjoint clusters
     concatenate exactly. Controlled same-process measurement on the 24-tile
     box: union stage 1732 ms -> 1043 ms with identical output area; small-box
     mapping unchanged (106 -> 109 ms).
   - Features whose inner rings lie outside every outer ring (tile clipping
     artifacts the decoder classifies by first point) are repaired by local
     re-union instead of being skipped whole by the output builder — one
     skipped feature could hide hundreds of building parts. Measured: orphan
     rings 22 -> 0 on the fixture box and 95 -> 0 on the 24-tile box; mapping
     cost +40-70 ms on the fixture box (106 -> ~150 ms), repair touches only
     the clusters containing an orphan ring. Found during native testing.

   Candidates measured and rejected: coordinate rounding to the source grid
   (no time change, same throw count), higher fetch parallelism (cold-load
   variance is connection warmup, not concurrency), and decoder skip-path
   optimization (skipped layers already cost ~0.5 ms/tile).

   Open follow-ups, deliberately not implemented without native validation: a
   mapped-data cache across repeat solves (memory-warm loads are ~0 ms but
   mapping re-runs on every solve), an NTS upgrade to the newer overlay engine,
   and geometry-stage measurement inside Rhino.
8. **Footprint granularity and geometric dedupe (completed — 2026-12-23,
   native-testing round).** Pascal's native tests showed most buildings
   missing, stacked duplicates and features cut at tile lines. Measurement
   found the root cause: provider ids are batch labels (one tile feature can
   hold 1,814 separate footprints), and the output builder skips a whole
   feature when one ring fails, so one bad ring in a batch hid hundreds of
   buildings. The mapping now treats every polygon part as an individual
   footprint candidate, clips first, reunites copies geometrically (across
   tiles on positive area overlap; within one tile above half mutual coverage;
   identical tags; bit-identical ring hash shortcut) and emits one feature per
   footprint. Measured on a 24-tile dense box: 28,273 individual buildings
   emitted (previously 1,900 batch features that skipped whole batches),
   cross-tile duplicate pairs 3,021 -> ~10 residual (nested same-height source
   overlaps, not delivery copies), mapped area within 2% of the independent
   NTS union probe, zero points outside the box. Warm mapping 1.5 s on the
   24-tile box (36,872 candidates); small areas stay in the tens of
   milliseconds. Known remaining edges: a handful of invalid raw rings still
   produce one skipped building each (previously one skipped batch each), and
   nested same-height source overlaps can still stack. The mapping suite was
   rewritten around an independent area-coverage probe plus structural
   invariants (one outer ring per feature, holes covered, no near-duplicate
   footprints, clipping) — 13 cases.

   Follow-up from the same native round (Schweizer Platz, Frankfurt): the last
   skipped buildings had inner rings touching their outer ring — degenerate
   slivers and courtyards open to the outside, valid for NTS but rejected by
   Rhino's planar Brep formation. The repair now also shrinks such rings by
   about a millimetre (breaking the shared vertices, collapsing slivers,
   preserving real courtyards); verified on the live tiles: 7 touching holes
   -> 0, regression test proven failing pre-fix. Mapping suite now 14 cases.
9. **Attribute enrichment (completed — 2026-12-23, on Pascal's go).** See
   "Attribute enrichment" above and decision 10. New Core pieces:
   `OsmBuildingEnrichment` (query text, response parsing, geometric matching,
   attribute application — pure functions), `OsmEnrichmentClient` (POST,
   20 s budget, mirror failover, disk cache), and the shared `TileDiskCache`
   extracted from the tile client. The component runs the enrichment after
   mapping when buildings are enabled; at this stage, any failure kept the
   tile-only data with a remark. Verified live on the Frankfurter probe box: the underground
   concourse footprint (best match way 392721567, coverage 0.99) and two further
   below-grade footprints are filtered; 846 of 847 footprints matched.
   Sandbox suite `osm-enrichment-check`, 14 cases.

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

## Decisions (2026-12-20)

Resolved by the spike: height parity (confirmed) and the decoder question
(purpose-built, no dependency). Decided with Pascal on 2026-12-20:

1. **`hide_3d` buildings: skipped for now.** Tiles have no separate part
   class; `hide_3d=true` marks duplicate outlines and underground parts.
2. **Subway rail: dropped for now** (parity with today's effective output).
3. **Road tunnels: kept included** (parity; today roads are not
   tunnel-filtered). *Superseded by decision 9.*
4. **Green: all landcover class=grass subclasses plus class=wood.**
   Deliberately broader than today's filter — scrub, garden and flowerbed
   now count as green.
5. **`OSM URL` input: repurposed to a tile URL template** with a migration
   note in the docs; empty input uses the built-in provider.
6. **Freshness: TileJSON re-fetched at most every 6-12 hours**; `Status`
   shows the data build date.

Decided with Pascal on 2026-12-23 after native testing:

7. **Everything is clipped to the selected area.** The tile path initially
   kept whole-feature inclusion (parity with Overpass, which returns whole
   ways that intersect the box), but native testing showed it overloads
   studies: crossing roads and rail lines brought their entire length, and
   envelope-only straddlers were emitted entirely outside the box. All
   categories are now clipped exactly to the study box; features whose
   geometry never enters the box are dropped. Measured cost: ~50-100 ms on
   the 24-tile box (edge-crossing intersections only; features fully inside
   keep their rings untouched).

8. **One feature per footprint, dedupe geometrically** (2026-12-23, after
   native testing showed mass missing buildings). Provider ids are batch
   labels, so the mapping splits batches into individual footprint candidates
   and reunites copies by geometry and tags instead of by id: across tiles on
   any positive area overlap, within one tile only above half mutual coverage
   (protects distinct neighbours), bit-identical rings shortcut. Each footprint
   becomes its own `OsmAreaFeature` (one outer ring plus its holes), because
   the output builder skips a whole feature on one bad ring. `Status` counts
   now name individual buildings, not provider batches.

9. **Below-grade roads are excluded** (2026-12-23,
   decided with Pascal after native testing showed no bridges). The
   transportation layer carries `brunnel` and `layer`, unlike the building
   layer which drops them (measured on the Frankfurter box: 242 tunnel and
   39 bridge line features, layer values -4 to -1 and 1). Road features with
   `brunnel=tunnel` or a negative `layer` are skipped like rail tunnels, and
   `Status` counts the excluded in-box roads. *A bridge elevation via
   layer x 5 m was part of this decision and was reverted by decision 11.*

10. **Attribute enrichment is optional and additive** (2026-12-23, decided with
    Pascal). Tiles remain the geometry base; one Overpass POST query per load
    adds full-tag ways, matched geometrically to the footprints. Applied:
    underground filtering (negative layer/level) and explicit height overrides.
    The query runs whenever buildings are enabled, with a 20 s budget, mirror
    failover and a disk cache; at this stage, failure degraded to tile-only data
    with a `Status` remark. Decision 13 adds the bounded timeout cache fallback.
    Pascal chose "always try" over a small-area restriction
    despite the measured 46-52 s large-area cost.

11. **Roads stay on one shared plane; bridges are not elevated** (2026-12-24,
    Pascal after native testing). The layer x 5 m lift from decision 9 produced
    a road split that reads as invented geometry: OSM maps a bridge span as its
    own way segment and carries no absolute deck height (layer is relative
    stacking), so the lifted ribbon floats without ramps. All roads share the
    shared plan elevation again. Real bridge deck polygons (`class=bridge`
    areas in the transportation layer, 12 in the Frankfurter probe box) remain
    a future option if bridges should be visible as mapped geometry.

12. **Mapped roof levels raise building heights** (2026-12-24, Pascal
    requested). Where a matched way maps `building:levels` and `roof:levels`
    and no explicit height exists, the height gains 3 m per roof level on top
    of the tile-rendered value — the provider ignores `roof:levels` (measured:
    levels=4 with roof=0/1/2/4 all render at 15 m). Explicit height tags win;
    roofs without mapped building levels and level lists are ignored.

13. **Timeouts may use cached enrichment** (2026-12-24, Pascal chose). A
    timeout makes one bounded offline pass over recent responses instead of
    immediately discarding all attributes. Only geometrically matching ways
    above 0.9 coverage are used; `Status` names the cached source and partial
    coverage, and unmatched footprints remain tile-only. Other failures keep
    the original tile-only fallback.

**Future option, not in the current scope:** a single "show hidden" toggle
covering `hide_3d` building parts, subway rail and underground features,
so users can opt into the hidden cluster later. Kept simple for now per
Pascal's instruction.

**Still open:** provider usage policy at plugin scale (monitor and document;
the template input is the self-hosted escape hatch), and the phase 6 gate on
retiring the Overpass path after parity is verified in validation.

## Success metrics

- Cold load of the Berlin probe block under 1 second (today: 19 s and often
  incomplete or failing entirely).
- Repeat load from cache under 100 ms; repeat works offline.
- All five categories present; building counts close to the Overpass baseline;
  road/water/green/rail counts explained by the mapping table.
- Loads succeed in regions where the public Overpass instances fail.
- Component GUID, ports, and saved definitions keep working unchanged.
