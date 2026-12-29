# Contributing to RhinoSpatial

RhinoSpatial helps people assemble maps, terrain, imagery and geometry in one aligned Rhino study. Contributions are most useful when they improve a real workflow: a reproducible source problem, clearer output, a performance issue, better documentation or a practical example.

## Report a problem

Open a [bug report](https://github.com/PascalNun/RhinoSpatial/issues/new/choose) and describe what you expected and what happened. Include:

- the RhinoSpatial and Rhino versions, operating system and affected component;
- the exact `Status` message and steps to reproduce;
- the selected area and coordinate system, if known;
- a public URL or small shareable file that demonstrates the problem.

Keep API keys, authentication links and private project data out of reports and example definitions. A small reproducible case is more helpful than a large unrelated project.

## Propose a change

Read the [project scope](docs/PROJECT_SCOPE.md) and [roadmap](docs/ROADMAP.md). For substantial changes, explain the design task and proposed behavior before expanding the interface. Keep changes focused and preserve component names, GUIDs, parameter layouts and existing definitions.

Reusable readers, source clients and coordinate logic belong in `RhinoSpatial.Core`. Grasshopper orchestration and Rhino geometry belong in `RhinoSpatial`. All aligned sources use the shared Spatial Context. Missing coverage, unsupported coordinates and source failures should produce useful diagnostics.

## Write documentation for the user

Documentation is part of a change, not a separate finishing task. Review the relevant overview, workflow, component reference, examples, source catalogue, validation notes and changelog whenever behavior changes. Update package-facing copy when release or installation guidance changes.

Write for architects and designers who need enough technical detail to choose and use their data:

- Lead with the task and the resulting output, then explain how to connect it.
- Use plain English and the actual component labels. Explain terms such as CRS, layer or COG when they first become useful.
- Keep general workflows applicable to different providers and places. Put exact URLs, coordinates and source quirks in linked examples or the test catalogue.
- Present the toolkit as a whole. Give each source category useful coverage; avoid making the latest fix, one city or one provider the organizing idea of the documentation.
- Describe current behavior in guides and references. Keep development history, individual bug reproductions and dated test results in the changelog and maintainer records.
- Keep documentation about the software and its design decisions. Leave task administration, permission reminders and temporary progress logs out of repository documentation.
- Keep request parameters, implementation details, budgets and probe commands in the technical reference or maintainer notes.
- Distinguish features in the public release from additions on `main`, and automated checks from results actually inspected in Rhino.
- Preserve technical facts, useful examples and license notices when making an introduction shorter.

Use [Working with project data](docs/WORKING_WITH_PROJECT_DATA.md) as the general source guide. Keep links and sample paths usable. Avoid adding another overlapping guide when an existing page can explain the workflow clearly.

## Build and validate

Use .NET SDKs that can build the solution's .NET 7 and .NET 10 targets:

```sh
dotnet build RhinoSpatial.sln -c Release
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- ogc-request-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- reference-source-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- tiles-selection-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- source-reader-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- terrain-mesh-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- correctness-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- reliability-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- building-api-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- stac-building-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- cityjson-feature-api-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- osm-tile-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- osm-tile-client-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- osm-tile-mapping-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- osm-enrichment-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- osm-geometry-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- context-state-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- terrain-cache-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- terrain-window-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- lod2-atom-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- lod2-repeat-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- source-compatibility-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- medium-compatibility-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- low-compatibility-check
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- remote-bigtiff-check
git diff --check
```

For repeatable managed OSM measurements, pass a WGS84 bounding box as `minX minY maxX maxY` (longitude/latitude) and an optional positive iteration count:

```sh
dotnet run --project RhinoSpatial.Sandbox.csproj -c Release --no-build -- osm-tile-bench 13.400 52.520 13.405 52.525 5
```

With no arguments, the benchmark keeps its three built-in scenarios and runs the isolated fixture decode check. It reports first-run and repeated min/median/max timings for mapping and the source-coordinate topology proxy, plus cumulative mapping allocations separately from the retained process managed total after forced garbage collection (not a mapping-only size). These measurements exclude Rhino output conversion and viewport drawing; use the Rhino validation checks for those stages.

Measure the actual projected road pipeline through its separate .NET 10 / NTS 2.6 host:

```sh
dotnet run --project road-bench/RhinoSpatial.RoadBench.csproj -c Release --no-build -- osm-road-bench 13.389 52.511 13.411 52.525 2
```

The road host uses the same NTS binary as the plugin; do not substitute the older sandbox runtime. With no bounding box it runs small, medium, large and countryside scenarios twice. It reports projection, initial buffer, partitioning and per-group road-stage wall time, with inclusive topology and coverage substeps labeled separately so they are never added twice. It also reports exact cleanup/smoothing coordinates, operation and final-validation peaks, per-collection managed-index peaks, cumulative allocations and failed calculations. Continuous references and repeated-result comparisons have explicit point caps and `passed`/`failed`/`incomplete` outcomes; skipped metrics are incomplete, not passes, and failure/incomplete counts are reported separately. Multi-group repeats compare corresponding group plans rather than overlaying an aggregate `GeometryCollection`. The context is localized EPSG:3857 with managed Rhino-free projection, so native Rhino projection, planar Breps, metadata and viewport work still need the Rhino checks. The large regression now completes within its aggregate allowance; comparisons above the symmetric-difference cap remain explicitly incomplete. See [OSM road topology](docs/technical/OSM_VECTOR_TILES.md#managed-road-benchmark) for comparison limits and recorded measurements.

[CI](.github/workflows/validate.yml) runs the build and suites on macOS and Windows. Changes to geometry, preview, materials, UI or saved definitions also need the relevant [Rhino checks](examples/VALIDATION.md). Describe the checks actually performed and any remaining limits when submitting work.

For documentation-only changes, review wording, release labels, links, anchors and example paths. Do not present a documentation check as a runtime test.

RhinoSpatial uses the [MIT License](LICENSE). Keep [third-party notices](THIRD-PARTY-NOTICES.md) current when dependencies change.
