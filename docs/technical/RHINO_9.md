# Rhino 9 and Grasshopper 2

Rhino 9 was released for Windows and Mac in October 2026. It runs .NET plugins on .NET 10 and ships Grasshopper 1 and Grasshopper 2 side by side. This note records how RhinoSpatial builds for each host and what is still unverified. Sources: [Rhino 9 developer links](https://discourse.mcneel.com/t/rhino-9-beta-developer-links/221320), [Grasshopper 2 in Rhino 9](https://discourse.mcneel.com/t/rhino-9-feature-grasshopper-2-beta/221336), [Grasshopper plug-ins discussion](https://discourse.mcneel.com/t/grasshopper-plug-ins/222372), [Rhino 9 what's new](https://www.rhino3d.com/9/new/).

## Build targets

| Target framework | Host | Grasshopper SDK reference |
| --- | --- | --- |
| `net7.0` | Rhino 8, Grasshopper 1 | `Grasshopper` 8.0.23304.9001 |
| `net10.0` | Rhino 9, Grasshopper 1 | `Grasshopper` 9.0.26300.9401 |

`RhinoSpatial/RhinoSpatial.csproj` multi-targets both frameworks and selects the SDK package per target with a condition. `RhinoSpatial.Core` multi-targets `net7.0;net10.0` and has no Rhino or Grasshopper dependency, so all source, projection and geometry logic is shared between hosts. SDK packages are referenced with `ExcludeAssets="runtime"`; the host provides the assemblies when the plugin loads.

Each target references the earliest SDK of its Rhino generation so the package loads on every service release of that generation. Raise the Rhino 9 reference only when a newer API requires it.

## Packaging and local runs

The scripts default to the Rhino 8 build. Override two environment variables for Rhino 9:

```bash
FRAMEWORK=net10.0 RHINO_APP="/Applications/Rhino 9.app" ./scripts/build-yak.sh
FRAMEWORK=net10.0 ./scripts/build-food4rhino-zip.sh
FRAMEWORK=net10.0 RHINO_APP="/Applications/Rhino 9.app" ./scripts/run-rhino.sh
```

Package with the yak binary of the Rhino version you target: it sets the distribution tag in the file name (`rh8_0`, `rh9_0`). Check the produced name before publishing. The food4rhino zip keeps its historic name for `net7.0` and gains a `-net10.0` suffix for other frameworks.

## Verification status

- Both targets compile with zero warnings, and the `net7.0` and `net10.0` output directories contain identical file sets.
- CI builds both targets on macOS and Windows on every push; the sandbox check suites run on .NET 10.
- Unverified: loading and running the `net10.0` package inside Rhino 9 on macOS and Windows. When Rhino 9 is available, install the `rh9` package and run the [validation checklist](../../examples/VALIDATION.md), watching `System.Drawing` (component icons, raster display), Eto UI marshaling, viewport preview and the browser map helper. The README names Rhino 8 as the supported host until this passes. Rhino 9 for Mac requires Apple Silicon.

## Grasshopper 2

Grasshopper 2 ships inside Rhino 9 next to Grasshopper 1 and opens with the `GH2` command. It is a ground-up rewrite with a new solver, data model and API. David Rutten states that the GH1 and GH2 APIs are not compatible; GH2 can host GH1 components by opening `.gh` files or dragging them onto the canvas, but he calls that hosting "a bit of a hack", and custom component UI does not carry across. RhinoSpatial components depend on custom UI — the map helper window, viewport preview, status remarks — so interop hosting is not a supported path for them.

A Grasshopper 2 version is therefore a port, not a recompile:

- Keep `RhinoSpatial.Core` as the shared engine. It already targets `net10.0` and has no host dependency.
- Add a thin GH2 component layer against the `Grasshopper2` NuGet package (stable 9.x releases exist, aligned with Rhino 9 service releases), mirroring the GH1 layer's component names and parameter order so definitions read the same in both.
- RhinoCommon geometry code is shared in principle because GH2 runs inside Rhino 9, but display, UI and document APIs must be re-checked against the GH2 SDK.
- Take the GH2 layer's target framework from McNeel's GH2 plugin documentation at port time. The `Grasshopper2` package currently ships `net8.0` reference assemblies while Rhino 9 hosts .NET plugins on .NET 10.

Grasshopper 1 remains bundled and maintained in Rhino 9, so nothing forces the port. Revisit it when Grasshopper 2 adoption among RhinoSpatial users justifies the work.
