# OSM context from vector tiles

This page is for a contributor reviewing the `Load OSM` vector-tile source and
its geometry/output contracts. `Load OSM` uses pre-rendered vector tiles for
geometry and an optional Overpass query for additional building attributes. The
reference records the current architecture, behavior to preserve, measured
evidence and remaining limits.

## Component contract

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
`width`, `lanes`, `highway`, `railway`.

### Category definitions and output behavior

| Category | Mapped tags | Exclusions | Output |
| --- | --- | --- | --- |
| Buildings | `building` or `building:part` non-empty | invalid footprints skipped with diagnostics | extruded Breps; height from `height` -> `building:height` -> `building:levels` x 3 m -> 4 m default (minimum 4 m); base offset from `min_height` -> `min_level` x 3 m; courtyards preserved |
| Roads | `highway` in motorway, trunk, primary, secondary, tertiary, their `_link` variants, residential, service, unclassified | below-grade features excluded during tile mapping | centerline buffered by width/2 (flat cap, round join), merged per spatial group with cleanup (0.24 x median width, clamped 0.9-6 m) and smoothing (0.35 x median width, clamped 2-10 m); small holes dropped (area threshold clamped 20-180 m2) |
| Water | `natural=water`, `waterway=riverbank`, `water` in river/canal/lake/pond/reservoir, `landuse=reservoir` | `intermittent`/`seasonal`/`covered`=yes, `location`=underground/underwater, any `tunnel`, `waterway` in ditch/drain/culvert | planar surfaces; each feature keeps its own holes (a pond on an island survives); union per spatial group |
| Green | `landuse` in grass/meadow, `leisure=park`, `natural` in wood/grassland | — | planar Breps with holes, no extrusion |
| Rail | `railway` in rail/light_rail/tram/narrow_gauge | `location`=underground/underwater, `covered`=yes, any `tunnel` | centerline curves only |

Road width resolution uses the `width` tag (minimum 4 m) -> `lanes` x 3.25 m
(minimum 6 m) -> per-class defaults (motorway 18, trunk 16, primary 14,
secondary 12, tertiary 10, links 10/9/8/7/6, residential 7, service 5,
unclassified 6.5, other 8 m). Length tags accept feet notation.

A feature can appear in several categories. Roads and water reuse completed plan
surfaces per component. `Status` reports per-category counts, data versus
geometry times, reused or unavailable categories and skipped-feature
diagnostics. Cancellation applies between geometry operations; tile loading and
geometry have separate two-minute operation deadlines and per-request timeouts.

## Implemented architecture

The tile client in `RhinoSpatial.Core` fetches and decodes vector tiles, maps
layers and attributes to the five categories, and emits the `OsmDataSet` consumed
by the output builder. `LoadOsmComponent` retains the component contract above.

```mermaid
flowchart LR
    A["Load OSM component"] --> B["Tile client"]
    B --> C["Tile fetch: bounded parallel HTTPS, disk + memory cache"]
    C --> D["MVT decode + tile-to-WGS84 math"]
    D --> E["Category mapping to OsmDataSet tags"]
    E --> F["Bounded geometry processing + Rhino output builder"]
```

- Tiles carry pre-assembled multipolygon boundaries, so no relation-resolution
  round-trips are needed.
- Tile fetches use six concurrent workers at most, cancellation and
  per-tile byte limits.
- Built-in build-stamped tile URLs are immutable, so their disk entries remain
  valid by presence and length. Explicit custom tile sources expire after seven
  days in both disk and memory caches; promoting a disk entry preserves its
  original timestamp. TileJSON discovery refreshes after twelve hours. Memory
  hits enforce the current per-tile byte limit, and malformed disk entries are
  deleted and refreshed. Cache authorization failures disable caching without
  failing an otherwise successful load. Discovery and tile transfer attempts
  are included in request metrics.

### Source configuration and freshness

An empty `OSM URL` uses the built-in OpenFreeMap TileJSON source. The input also
accepts a TileJSON URL or a `{z}/{x}/{y}` tile template for a self-hosted or
paid provider. The built-in mapping targets the OpenMapTiles schema below;
other schemas need their own mapping. Tile freshness follows the provider's
regeneration schedule. OSM is an orientation source behind official data; use
the WFS/OGC API loaders when newer or authoritative attributes are required.
ODbL and provider attribution are stated in the documentation and `Status`.

### OpenMapTiles category mapping

| Category | OpenMapTiles layer | Attribute mapping | Current behavior |
| --- | --- | --- | --- |
| Buildings | `building` (z13–z14) | `render_height` -> `height`; `render_min_height` -> `min_height` | Zero/missing height keeps the 4 m default; `hide_3d=true` features are skipped |
| Roads | `transportation` lines, class in motorway/trunk/primary/secondary/tertiary/minor/service; `ramp=1` -> `_link` variants | Class -> `highway`; the schema has no `lanes`, so class width defaults apply | `brunnel=tunnel` or negative `layer` is excluded; positive layers stay at grade |
| Water | `water` polygons, class in lake/pond/river/canal/reservoir; `ocean` uses a separate coastal pass | Class -> `natural`/`water` keys | `intermittent=1`, `brunnel=tunnel` and `swimming_pool` are excluded; ocean is clipped before checked intersection/union |
| Green | `landcover` class=grass (all subclasses) or class=wood | Class/subclass -> `landuse`/`leisure`/`natural` keys | All grass subclasses and wood are included |
| Rail | `transportation` class=rail, subclass in rail/light_rail/tram/narrow_gauge | Subclass -> `railway` | `brunnel=tunnel` is excluded; subway is not emitted |

The mapping writes the `OsmDataSet` tag keys consumed by `ResolveBuildingHeight`,
`ResolveRoadWidth`, the output builder and the exclusion logic.

### Geometry and dedupe

MVT geometries arrive as assembled polygon rings and linestrings in tile-local
coordinates; standard slippy-map math converts them to WGS84, and the existing
EPSG:4326 -> context transform pipeline applies unchanged. Everything is
clipped exactly to the study bbox. Zoom is chosen from the bbox
size with a tile-count budget (at most 64 tiles per load). Tile ranges are
counted arithmetically and checked before list allocation or HTTP requests.
Layer minzoom/maxzoom is respected.

**Provider ids are batch labels, not feature identities.** One tile feature can
contain many disjoint footprints, and the same id can reappear in adjacent
tiles for unrelated batches. Dedupe therefore runs geometrically on individual
polygon parts. Every part is clipped to the study box first, then copies with
identical tags are reunited by STRtree + union-find: across tiles on any
positive-area overlap, within one tile only above half mutual coverage, with a
bit-identical ring hash as a cheap shortcut. The within-tile threshold keeps
distinct neighbors that merely touch or slightly overlap separate. Each result
is emitted as its own `OsmAreaFeature` with exactly one outer ring, so one
invalid ring can hide only one footprint. Line parts retain their per-id
grouping and LineMerger merging, with the same geometric reunite across tiles.
Degenerate, non-finite or failed line clipping is omitted with a category/id
diagnostic and marks the road or rail category unavailable; the component warns
and does not reuse that partial plan as complete.

Inner-ring repair determines ownership before applying the degenerate-hole
rule, so a narrow ring outside every shell remains a standalone footprint. A
valid hole covered by a shell is omitted when its negative buffer at the
existing `1e-8`-degree tolerance is empty; these degenerate slivers can collapse
during Rhino's short-segment cleanup and invalidate planar Brep formation. Touching holes are shrunk only when erosion returns one valid ring without
new holes. If area or perimeter changes by more than 2%,
re-expanding the result must restore the original within a 2% symmetric-difference
residual. Otherwise the original feature is retained for the normal diagnostic and the
status names the rejected repair. Ordinary courtyards remain intact.

At output time, the complete projected shell-and-hole polygon is validated,
not just its individual rings. If projection makes a contacting hole cross its
shell by a numerical ulp, the first fallback shrinks only the contacting holes
with bounded, increasing offsets. The shell and every unaffected hole remain
unchanged; the hole count must stay identical, each repaired hole must remain
inside its original hole, and total area may change only within `1e-5` relative
tolerance. Outside/overlap residuals are limited to `1e-8` relative to the
original hole, and no individual hole may lose more than 2% of its area. A zero-buffer is a last resort and is rejected when it creates multiple parts,
changes the hole count, or exceeds the same area guard. Valid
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

`OsmRoadPipeline` owns the shared road-width parsing, shaping-parameter
resolution, projection orchestration, initial buffering and coordinate
accounting. Rhino supplies its native centerline projector; the standalone road
benchmark supplies an explicitly Rhino-free managed projector. The initial
buffer uses `width / 2`, flat caps, round joins, 18 quadrant segments and mitre
limit 2. Cleanup uses 16 quadrant segments and smoothing uses 36; both use
mitre limit 2. Width and cleanup/smoothing formulas are shared with the component.

Ordinary groups use the continuous path: complete buffered regions are
merged in bounded batches, eligible enclosed blocks use the block-wise path,
and other geometry goes through the four checked buffer passes. A large
hole-rich merged component can go directly to bounded tiling. At the
default policy this means at least 64 holes, more than 16,384 component points
and more than 4,096 exterior-ring points. A continuous road-buffer operation or
output limit can also retry through tiling. Reduced custom policies never use
this recovery.

Before the first union, a default-capable group with non-zero shaping and more
than `MaximumOperationCoordinates` input points subdivides its original
buffered contributors, keeping the initial union within the operation budget.
Early tiling and merged-region tiling both start with a 4 x 4 grid, subdivide to
depth 6 and visit at most 256 tiles. The halo is
`4 * (cleanup + smoothing) + 0.01` projected map units. Every clip, union,
buffer and crop retains its operation/output checks, cancellation and cumulative
input accounting. Cleaned and smoothed outputs are assembled separately in
spatially ordered bounded batches.

Tile-local buffer pairs are strict. Any accepted tile with an empty cleaned or
smoothed stage marks the layer ambiguous. Early source tiling rejects that
ambiguity before assembly and never substitutes raw source clips or a nonempty
surviving subset. Merged-region tiling retries the actual continuous whole-region
fallback when that complete input is available, rather than publishing the
survivors. Recursive subdivision and assembly sit outside the retry catches, so
a child failure does not re-enter the same tile and duplicate outputs.

The default production policy has a whole-assembly input allowance of
`4 * MaximumOperationCoordinates` (524,288 points) and aggregate output
allowance of `4 * MaximumOutputCoordinates` (1,048,576 points). Custom policies
retain their literal caps and never enter the coverage recovery path. Normal
topology calls keep their existing operation and output caps. Every
`BuildRoadPlan` result, including block-wise and tiled paths, must satisfy the
aggregate output allowance. Empty geometry is the zero-feature sentinel. A valid
`MultiPolygon` is the accepted merged multipart representation; a nonempty
unmerged `GeometryCollection`, overlapping parts, partial output or a
no-progress assembly is rejected.

Default hierarchical assemblies above 524,288 input points can use the managed
coverage assembler. It snaps coordinates to a 1e-6 projected-map-unit grid,
checks transversal segment crossings, nodes collinear seam vertices, cancels
opposite shared edges and stitches the remaining directed rings. Containment
depth determines ring winding and immediate shell ownership for holes. Duplicate
edges, ambiguous junctions, open or degenerate rings, invalid topology and
crossing boundaries use the established bounded-batch union fallback. Managed
resource exhaustion also uses that fallback; output-cap and correctness
refusals are not retried as optional work.

Managed segment, edge and ring indexes are bounded **per collection** by
`MaximumInputCoordinates` (2,000,000 entries), with the largest reported as
`PeakManagedIndexEntries`. This managed-index bound is separate from NTS call
allowances and from final-output validation. Input, noded-edge, cycle and output
coordinate totals have their own checks. Whole-geometry validation above the
1,048,576-point final-output allowance is not used; `PeakValidationCoordinates`
reports the separate validation peak. No partitioned collection is published to
bypass the aggregate cap.

When stitched output exceeds the aggregate allowance, selective approximation
removes minimum-triangle-area vertices in ring batches of at most 131,072
points. Clearance locks protect narrow openings and contacts. The sum of
absolute triangle areas is at most half of the accepted relative-area budget,
and an exact retained-interval check bounds every original vertex by the
remaining deviation allowance after snapping. Validity and part/hole counts must
be preserved. Approximation runs after smoothing: moving it into the cleaned
source amplified area through the subsequent buffer passes beyond the accepted
tolerance. Global quadrant reduction and simplification of an unmerged
collection are not used.

The accepted approximation bound remains `0.01` projected map units of
vertex-to-segment deviation in either direction and `1e-5` relative area
residual. Exact assembly area is checked before approximation at
`max(1e-7, inputArea * 1e-7)`. Recorded regressions, internal guards and bounded
benchmark comparisons check the accepted limits; they are not recomputed
continuously for every load. `Status` retains the existing approximate-tiling
disclosure and tolerance text. The legacy binary overlay gets one guarded unary
retry only for its recorded `TopologyException` case, under the same budgets.
Plan-cache hits restore the road-block, tiled-group and union-retry counts used
by that disclosure.

#### Managed road benchmark

Run the projected road pipeline through its separate .NET 10 host:

```sh
dotnet run --project road-bench/RhinoSpatial.RoadBench.csproj -c Release --no-build -- osm-road-bench 13.389 52.511 13.411 52.525 2
```

With no bounding box, the command runs small, medium, large and countryside
scenarios twice. Its NTS 2.6 binary is byte-identical to the plugin's NTS
binary; the older sandbox uses a different NTS runtime and is not interchangeable
with this host. The benchmark uses a localized EPSG:3857 context and 0.01 map
unit tolerance. It measures projection, initial buffer, partitioning and each
`BuildRoadPlan` group with one shared processor, preserving production-wide
input and comparison budgets. Timers and operation counts are per-group deltas.
Road-stage wall timers are mutually exclusive; topology and coverage substeps
are inclusive and are never added to those stages. Operation, final-validation
and per-collection managed-index peaks are reported separately. Cleaned tile
inputs and smoothed input/output coordinates accompany each tiled group.
Cleaned cores are counted for the empty-tile fallback without a separate union;
leaf outputs go directly to the bounded root assembler. Allocations are
cumulative GC allocations, not retained road-only memory. A reported
geometry-dropping skip suppresses the complete managed result. Multi-group
repeats compare corresponding group plans and report aggregate metrics without
overlaying a `GeometryCollection`. Rhino's native projector, planar Brep
creation, metadata, model-unit conversion and viewport work are excluded.

The largest group receives a same-merge continuous reference only when its
input is at most 20,000 points. Full symmetric difference is limited to 10,000
points; vertex checks sample at most 2,000 vertices against targets up to
2,000,000 points. Every comparison prints an `outcome` of `passed`, `failed` or
`incomplete`; skipped metrics make the outcome incomplete, not passed. The final
line reports failure and incomplete counts separately, and only actual failures
set exit code 1. Actual group failures are reported separately from comparison
failures, and partial groups are never published as a complete benchmark result.

Recorded managed measurements follow. Every scenario ran twice on the final
code. Times are milliseconds; group allocations are cumulative MiB. "Largest
group" is the group with the most input points.

| Scenario | Tiles / roads | Projection | Initial buffer | Partition | Largest group | Group allocations |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Small `13.400 52.520 13.405 52.525`, iteration 1 | 4 / 83 | 1.79 | 27.03 | 5.97 | 79.80 | 14.42 |
| Small, iteration 2 | 4 / 83 | 0.32 | 21.13 | 1.52 | 74.43 | 14.43 |
| Medium `13.389 52.511 13.411 52.525`, iteration 1 | 4 / 705 | 2.36 | 77.68 | 14.06 | 1,476.03 | 165.72 |
| Medium, iteration 2 | 4 / 705 | 0.82 | 24.09 | 14.16 | 684.62 | 160.28 |
| Large `13.360 52.490 13.440 52.550`, iteration 1 | 24 / 13,103 | 17.62 | 925.76 | 257.41 | 26,525.45 | 6,924.06 |
| Large, iteration 2 | 24 / 13,103 | 11.24 | 233.30 | 62.16 | 23,646.22 | 6,939.80 |
| Countryside `13.800 52.100 13.850 52.150`, iteration 1 | 15 / 58 | 1.98 | 23.08 | 4.47 | 80.58 | 11.85 |
| Countryside, iteration 2 | 15 / 58 | 0.42 | 11.36 | 1.30 | 66.13 | 11.85 |

Both iterations produced valid managed geometry with identical aggregate metrics:

| Scenario | Parts | Holes | Points | Area |
| --- | ---: | ---: | ---: | ---: |
| Small | 9 | 4 | 6,167 | 36,952.099642511224 |
| Medium | 40 | 110 | 57,258 | 517,467.9196578785 |
| Large | 1,012 | 1,967 | 989,348 | 8,303,192.544952353 |
| Countryside | 5 | 11 | 7,682 | 223,771.0451444433 |

Small and countryside passed their continuous references in both iterations
with zero area residual, zero sampled deviation, zero full symmetric difference
and identical validity, part and hole counts. All six small and both countryside
repeat-group comparisons also passed with zero residual and deviation.

Medium had zero area residual and sampled deviation with identical 29 parts and
110 holes in its largest continuous-reference group. Both continuous outcomes
and the dominant repeat-group outcome are `incomplete`, not passes, because full
symmetric difference was skipped at 55,014 points against the 10,000-point cap.
The other 11 medium repeat-group comparisons passed. The repeated aggregate had
identical 40 parts, 110 holes, points and area.

The large continuous reference was skipped in both iterations because its
174,587 input points exceed the 20,000-point reference cap. The repeat compared
all 166 corresponding groups: 165 passed; the dominant group had identical
validity, 844 parts, 1,965 holes, zero area residual and zero sampled deviation,
but its full symmetric check was skipped at 956,005 points and is therefore
`incomplete`. The repeated aggregate was identical. Every scenario finished with
zero calculation and comparison failures; the final incomplete counts were 0
small, 3 medium, 3 large and 0 countryside.

The large dominant group's cleaned tile outputs contained 500,074 points and
its smoothed tiles received 1,232,654 points. Selective approximation removed
276,658 coordinates, leaving 956,005 points. Its absolute approximation area
use was 41.27459488958482, maximum recorded deviation was
0.002443070500695328 and snap deviation was 7.0690960456187E-07 map units. The
largest managed index contained 1,230,294 entries, final validation covered
956,005 points, and 1,298,156 envelope comparisons stayed below the 2,000,000
budget. These coordinates and peaks were identical in both iterations.

Mapping allocated 12.77 MiB small, 15.45 MiB medium, 109.25 MiB large and 1.23
MiB countryside. Retained process managed totals after the two-iteration runs
and forced GC were 15.80, 23.95, 115.67 and 3.91 MiB respectively. These are
process totals, not road-only sizes; the repeated large run also retains the
baseline group plans for repeat comparison. A separate single-iteration large
run retained 77.17 MiB.

The final large dominant group's WKT was byte-identical to the result that
passed an independent comparison against the saved pre-change, full-resolution
NTS union. Both geometries were valid and had 844 parts and 1,965 holes. The
simplified result had 956,005 points and area
8,255,042.032055286; the reference had 1,232,677 points and area
8,255,073.774677888. Forward vertex deviation was 7.031753971752772E-07 map
units, reverse deviation was 0.0024420529147964774, and symmetric relative area
residual was 5.04741236333079E-06. These are within the 0.01 map-unit and 1E-05
area tolerances. This full-resolution check is separate from the benchmark's
capped continuous reference.

`osm-geometry-check` has 47 cases. Alongside the earlier continuous, multipart,
fallback, cancellation and recorded-tolerance checks, they cover early
subdivision before union, crossings exactly on tile boundaries, mixed-width
neighboring chains, openings, zero-distance exact unions, cancellation and fresh
retry, ambiguous early fallback, unmerged-collection rejection, singleton input
caps and the aggregate cap across block-wise assembly. Native Rhino projection,
planar-Brep, cached-status and legacy-definition checks remain separate acceptance
items.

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
`osm-tile-mapping-check` (28 cases).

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
tiles as though they were adjacent. Coastal support is not continuous
worldwide: wrapped context bounds, tile enumeration and CRS wrapping are not
currently combined.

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

### Attribute enrichment

Tiles remain the geometry base; an optional Overpass query adds attributes the
tile schema drops. The query requests `building` and `building:part` ways with
full tags and geometry. Tile feature ids are provider batch labels, so matching
is geometric. Every outer shell and its assigned holes contribute to the match
area; invalid or ambiguous multi-shell topology remains unmatched. Ordinary
matches must cover more than 0.5 of both the tile
footprint and the OSM way. A footprint clipped by the study boundary can match
its full parent way through the covered footprint fraction. Timeout-fallback
matching uses a stricter 0.9 threshold.

Equally ranked candidates with conflicting height, roof, layer or level tags
are ambiguous and remain unmatched. Compatible ties use relative area, building
hierarchy and then way id deterministically. Single-value `height` and
`min_height` tags override tile values; height lists and unparseable values are
ignored. Mapped `building:levels` plus `roof:levels` adds 3 m per roof level
when no explicit height is present.

Only consistent, explicitly negative `layer`/`level` values authorize
underground filtering. Mixed or unparseable values preserve the original
building. Deletion additionally requires more than 0.9 coverage of both
geometries and no significant above-ground alternative, including a parent
rejected by the ordinary match score. Near-complete clipped matches remain
eligible; a small fraction of a large underground way is not proof. Partial
cached responses can supply non-destructive attributes but never authorize
underground deletion; `Status` reports preserved matches and partial coverage.

Successful responses are disk-cached by query or cell key and expire after
seven days by default, including the timeout fallback. HTTP-200 responses with
an error `remark` are rejected instead of being cached as empty successes;
valid empty `elements` arrays remain valid. Invalid older cache entries are
deleted, bypassed and refreshed from the network. A timeout scans at most 16
unexpired response files and 16 MiB, newest first, and reports the cached source
and matched/total buildings. Other failures retain tile-only data and name the
reason. Failed cell queries are remembered for two minutes.

Large areas use cells of at most about 800 m latitude, with longitude adjusted
by latitude, at most three concurrent requests and a total budget of 20 seconds
through four cells, plus five seconds per additional cell up to 60 seconds.
Capacity and unusable responses fail over to the mirror. A non-timeout cell
failure cancels queued and active siblings and preserves the original error; a
published error takes priority over a sibling timeout unless the total deadline
had already expired. User cancellation and timeout-only draining retain their
existing behavior. Successful cells remain cached for subsequent attempts.

`osm-enrichment-check` has 38 deterministic cases covering mutual and clipped
matching, contained underground parts, ambiguous hierarchy, mixed levels,
HTTP-200 errors, poisoned and expiring caches, partial-cache preservation,
cell coordination and timeout fallback. These are managed checks; live provider
latency and native Rhino output remain separate acceptance evidence.

### MVT decoder

The purpose-built decoder adds no decoder dependency. MVT is protobuf-based:
tile layers = field 3; layer name = 1, features = 2, keys = 3, values = 4,
extent = 5, version = 15; feature id = 1, tags = 2, type = 3, geometry = 4;
value string = 1, float = 2, double = 3, int = 4, uint = 5, sint = 6, bool = 7.
Length-delimited reads use overflow-safe bounds checks, and tag indices are
validated before casting.

Polygon features may contain up to 65,536 rings and 1,000,000 points. Features
above 32 rings use the project's existing NetTopologySuite STRtree to supply
envelope candidates; the decoder still applies the same envelope-containment
and ray-casting predicate to each candidate, preserving nesting depth and
smallest-container ownership without an all-pairs scan. Smaller features use
the exhaustive predicate directly. At most 1,000,000 candidate comparisons are
allowed per feature, so pathological nesting fails explicitly instead of
growing without bound. Tile-to-WGS84 conversion rejects non-finite and
out-of-range local coordinates instead of saturating them into valid-looking
geometry. A failed tile is not cached as complete; a corrupt disk entry is
deleted and refreshed.

## Validation and remaining limits

The five deterministic OSM suites contain 141 cases: `osm-tile-check` (13),
`osm-tile-client-check` (15), `osm-tile-mapping-check` (28),
`osm-enrichment-check` (38) and `osm-geometry-check` (47). They cover tile
math and decoding, cache behavior, category mapping and dedupe, attribute
matching, enrichment failures, topology recovery, coverage assembly,
approximation, cancellation and resource limits. The road benchmark separately
uses the plugin's NTS 2.6 binary; the older sandbox runtime is not a substitute.

Managed checks do not certify native Rhino projection, planar Brep creation,
model-unit conversion, metadata alignment, viewport behavior, cached `Status`,
legacy-definition reopening or bake/save/reopen. Those checks remain in the
[Rhino validation checklist](../../examples/VALIDATION.md). Live provider
latency and global source coverage also require separate observations.

Current limits are explicit: an invalid individual footprint can still be
skipped with a diagnostic; nested same-height source overlaps can remain;
`hide_3d` building parts and subway rail are not emitted; roads and bridges
share one plane and bridge deck polygons are not generated; and wrapped
antimeridian/coastline handling is not continuous worldwide. Over-budget,
ambiguous or invalid geometry fails or falls back without publishing partial or
unmerged output.
