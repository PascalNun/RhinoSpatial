# Food4Rhino listing copy

Listing text for RhinoSpatial 0.5.0 Beta.

## Title

RhinoSpatial

## Short Description

Choose a study area in Grasshopper and bring maps, terrain, buildings and project data into one Rhino model.

## Long Description

RhinoSpatial brings maps, terrain, buildings and project data into Rhino and Grasshopper. Select a study area once in **Spatial Context** and connect the layers you need. They share the same coordinates and sit close to the Rhino origin by default.

For a first site study, you might start with an aerial photograph and building outlines. Add terrain and 3D buildings to look at the relationship between the street, the site and the surrounding roofs. You can also bring in your own survey or planning data.

### What’s new in 0.5.0 Beta

Connect a supported building service and RhinoSpatial downloads the data for your study area. Complete LoD2 buildings can come in as closed polysurfaces, including buildings with courtyards. Where a part cannot close, the available faces stay together. The Status output helps you find the parts to check.

The beta also adds GeoPackage layers, WMTS maps, images with world files and terrain tile feeds. Larger building files load in smaller batches, and you can switch OpenStreetMap categories while reusing recently downloaded data.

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

- `RhinoSpatial-0.5.0.zip`

## Repository

https://github.com/PascalNun/RhinoSpatial

## License

MIT
