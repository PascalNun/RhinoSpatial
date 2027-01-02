# Food4Rhino listing copy

Listing text for RhinoSpatial 0.6.0 Beta.

## Title

RhinoSpatial

## Short Description

Choose a study area in Grasshopper and bring maps, terrain, buildings and project data into one Rhino model.

## Long Description

RhinoSpatial brings maps, terrain, buildings and project data into Rhino and Grasshopper. Select a study area once in **Spatial Context** and connect the layers you need. They share the same coordinates and sit close to the Rhino origin by default.

For a first site study, you might start with an aerial photograph and building outlines. Add terrain and 3D buildings to look at the relationship between the street, the site and the surrounding roofs. You can also bring in your own survey or planning data.

### What’s new in 0.6.0 Beta

OpenStreetMap context now loads from pre-rendered vector tiles instead of Overpass queries. The built-in source needs no API key, tiles are cached on disk, and repeat loads of the same area — or switching categories — need no network at all, so everyday context loads are much faster and a loaded area keeps working offline. One change to note: the `OSM URL` input now takes a tile source (a TileJSON address or a `{z}/{x}/{y}` tile template), not an Overpass endpoint. A definition that still supplies an Overpass address there fails with a clear error naming that source and produces no geometry. To migrate, clear the input to use the built-in source, or enter a tile source for a self-hosted or paid provider. Component names, connections and saved areas are unchanged.

Terrain is more dependable: only the elevation blocks your study area needs are decoded, cached terrain stays separate between open definitions, and a cancelled or superseded solve can no longer publish into a newer one.

LoD2 buildings recover more faces from official tiles — retraced boundary spikes are repaired exactly and any remaining defect is named in `Status` — and an unchanged local CityGML file reuses its previous result, so solving the same tile again takes a fraction of a second instead of rescanning and rebuilding the geometry.

Remote rasters now include little-endian BigTIFF COGs, read with the same bounded byte ranges as classic TIFF, including directories and tiles above 4 GiB. Big-endian BigTIFF is rejected with a named message, and no whole-file download fallback was added.

`Load GeoTIFF` now clears its previous mesh, material and image file when the study area moves off the raster, instead of leaving them next to the new no-overlap status. Cancelled solves keep their previous output as before.

### Data sources

- Vector data from WFS, OGC API Features, Shapefile, GeoJSON and GeoPackage
- Maps and imagery from WMS, WMTS, GeoTIFF and images with world files
- Terrain from WCS, supported ATOM feeds, GeoTIFF, ASCII Grid and regular XYZ or CSV grids
- 3D buildings from WFS, supported building APIs, STAC catalogues, ATOM feeds, CityGML and CityJSON
- OpenStreetMap buildings, roads, water, green areas and railways

Google Photorealistic 3D Tiles are available as an optional visual reference in the Rhino viewport. The viewer requires your own Google Maps Platform API key and billing setup.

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
- [Working with project data](https://github.com/PascalNun/RhinoSpatial/blob/main/docs/WORKING_WITH_PROJECT_DATA.md) — source choices and workflows.

Support and bug reports:

- https://github.com/PascalNun/RhinoSpatial/issues

## Download

Food4Rhino listing:

- https://www.food4rhino.com/en/app/rhinospatial?lang=en

Rhino Package Manager:

- Open Rhino 8, run `PackageManager`, search for `RhinoSpatial`, and install the package.

Manual installation package

- `RhinoSpatial-0.6.0.zip`

## Repository

https://github.com/PascalNun/RhinoSpatial

## License

MIT
