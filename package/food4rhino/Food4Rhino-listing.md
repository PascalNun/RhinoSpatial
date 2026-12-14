# Food4Rhino listing copy

Listing text for RhinoSpatial 0.5.0 Beta.

## Title

RhinoSpatial

## Short Description

Bring maps, terrain, buildings, imagery, and geodata into one aligned Rhino and Grasshopper site context.

## Long Description

RhinoSpatial brings real-world site context directly into Rhino and Grasshopper. Choose your study area once with `Spatial Context`, then add the layers you need. Maps, terrain, imagery, buildings, vector data, and lightweight urban context are placed in one shared spatial framework so they line up.

It is designed for architects, urban designers and landscape architects working on site analysis, context models, concept design and early-stage studies. Familiar Grasshopper components and one shared area selection keep the workflow direct.

### One area, multiple aligned layers

A typical workflow is simple:

1. Define the project area once with `Spatial Context`
2. Add maps, terrain, buildings, imagery, or vector data
3. Combine the aligned results directly in Rhino and Grasshopper

RhinoSpatial can work with:

- official vector and planning data from WFS or OGC API Features
- local Shapefile, GeoJSON and GeoPackage layers
- maps, orthophotos, and imagery from WMS, WMTS, GeoTIFF or images with world files
- terrain from WCS, supported ATOM feeds, GeoTIFF DEM, Esri ASCII Grid, or XYZ/CSV grids
- LoD2 buildings from WFS, ATOM feeds, supported building APIs, STAC catalogues, CityGML, CityJSON, folders, or ZIP archives
- lightweight OpenStreetMap context for buildings, roads, water, green areas, and rail
- Google Photorealistic 3D Tiles as an optional visual reference layer

Public fallback sources make it easier to get oriented and try the workflow, while official or project-specific data remains the preferred path for production work.

### Google 3D Tiles

The Google 3D Tiles component is an optional reference viewer. It requires your own Google Maps Platform API key and billing setup. It displays temporary visual context in the Rhino viewport.

## What’s new in 0.5.0 Beta

Connect a supported building service to download the data covering your study area. Complete LoD2 solids can become closed polysurfaces. If a part cannot close, the component keeps the usable faces together and reports the issue in `Status`.

The beta adds terrain tile feeds, GeoPackage layers, WMTS maps and support for reading selected areas of remote Cloud Optimized GeoTIFFs. Large building files load in smaller batches, and changing OpenStreetMap categories can reuse recently downloaded data.

Source coverage, detail and coordinate support depend on the connected dataset. Start with a small area, inspect each layer and use the component's `Status` output to resolve missing coverage or unsupported data.

Workflow feedback and reproducible source examples are welcome through the support link below.

Created by Pascal Nünninghoff.

## Categories

- Architecture
- Environmental Design
- Import & Export
- Landscape
- Urban Planning & City Modeling

## App GUID

`1b7de011-9623-49c8-b867-3a2116c9549f`

## Website

User guide and examples:

- https://pascalnun.eu/tools/rhinospatial/
- [Working with project data](https://github.com/PascalNun/RhinoSpatial/blob/main/docs/WORKING_WITH_PROJECT_DATA.md) — general source choices and workflows, with release/development features labeled.

Support and bug reports:

- https://github.com/PascalNun/RhinoSpatial/issues

## Download

Food4Rhino listing:

- https://www.food4rhino.com/en/app/rhinospatial?lang=en

Rhino Package Manager:

- Open Rhino 8, run `PackageManager`, search for `RhinoSpatial`, and install the package.

Manual installation package

- `RhinoSpatial-0.5.0.zip`

## Repository

https://github.com/PascalNun/RhinoSpatial

## License

MIT
