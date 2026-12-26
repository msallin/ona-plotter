# Vector tile fixtures

Mapbox vector tiles, unzipped. `RealTileTests` decodes and builds them.

## OpenStreetMap

The planet as [OpenFreeMap](https://openfreemap.org)
serves it, otherwise unchanged.

- Source: `https://tiles.openfreemap.org/planet/20261220_080001_pt/{z}/{x}/{y}.pbf`,
  the build of 2026-12-20, fetched on 2026-12-24. File `8-132-90.pbf` is
  tile `8/132/90`.
- Schema: [OpenMapTiles](https://openmaptiles.org/schema/).

| File | Where | Why |
|---|---|---|
| `8-132-90.pbf` | Lake Geneva, the Jura and the Alps | much land cover: 106 000 points |
| `10-529-365.pbf` | Annecy | lakes, towns and much land cover |
| `12-2127-1458.pbf` | Mont Blanc | rock and ice, hardly anything else |
| `14-8478-5867.pbf` | Savoy | a village: roads, buildings, names |
| `14-8509-5832.pbf` | Argentière glacier | nearly empty |
| `14-8588-5270.pbf` | Cuxhaven | a harbour: basins against the sea, piers, ferries |

### Licence

OpenFreeMap © OpenMapTiles, data from OpenStreetMap.

- The data is © [OpenStreetMap contributors](https://www.openstreetmap.org/copyright),
  under the [Open Database License 1.0](https://opendatacommons.org/licenses/odbl/1-0/).
  These files are extracts of that database and stay under it; the licence of
  the rest of the repository does not cover them.
- The tiles' schema is © [OpenMapTiles](https://github.com/openmaptiles/openmaptiles/blob/master/LICENSE.md),
  its design under CC BY 4.0.

## NOAA ENC

Electronic navigational charts (S-57) of New Bern to Norfolk, usage bands 2 to
5, made into tiles whose layers are the standard's object classes.

- Source: the ENC cells of [NOAA's Office of Coast Survey](https://charts.noaa.gov/ENCs/ENCs.shtml),
  converted with [signalk-charts-provider-simple](https://www.npmjs.com/package/signalk-charts-provider-simple)
  in December 2026.

| File | Where | Why |
|---|---|---|
| `12-1177-1627.pbf` | Cape Lookout | charts of up to three scales one over the other, every depth shade |
| `14-4719-6385.pbf` | Norfolk, the Elizabeth River | quays, piers, dolphins |

NOAA ENC data are in the public domain of the United States. Not for
navigation: the tiles are old, and only a part of the charts.
