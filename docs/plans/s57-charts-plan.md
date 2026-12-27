> Status 2026-12-27: WP-1 to WP-3 are done (#382, #383, #389; released in v0.19.0). Open: WP-4, what is left of WP-5 (its notices shipped with WP-2) and stage 2.
> Local paths in the text refer to the machine the work was done on and are not part of the repository.

# Ona Plotter: S-57 vector charts (NOAA ENC), stage 1

Written 2026-12-26 against `origin/master` bd88a525d, read in a detached
worktree. Plan only: nothing in the product tree changed. The engine contract
(`docs/engine/contract.md`) and the code win over anything here; a work package
that changes the contract changes that page in the same commit.

Legend: **[verified]** read in the code, or measured on the files in
`noaa-charts/out`; **[assumed]** not checked, with how
to check it; **[default]** a choice applied until the user says otherwise.

Goal: NOAA ENC as vector MBTiles, served by a Signal K charts server, drawn by
Ona as a nautical chart. This is stage 1 of issue #354; its safety-depth part
comes directly after it (§6).

## 0. Decisions

1. **Five work packages.** WP-1 engine: more than one vector style, and holes in
   a chart. WP-2: areas and lines, and S-57 charts become switchable. WP-3: buoys,
   beacons, lights, hazards. WP-4: soundings. WP-5: the notices that keep an
   enlarged or incomplete chart honest. Each is one PR.
2. **No release between WP-2 and WP-5.** A chart with depth areas and no wrecks
   looks finished and is not. Until WP-5 an S-57 chart can be switched on only
   with a stored setting that has no control in the page; the UI tests set it, and
   WP-5 removes it. So `master` can be released at any time.
3. **One detection rule for all three servers** (§1.1): vector tiles, and either
   type "S-57" or a layer that every ENC has.
4. **Shoalest on top.** Tiles hold several usage bands on top of each other, in
   no order, with nothing that says which is which (§1.3). Ona therefore paints
   deep water first and shallow water, drying areas and land last. The chart is
   then never deeper than any of its sources. The real cure is in the converter
   (§7, decision 1).
5. **A missing tile shows the chart's next coarser tile**, never a gap (§1.4).
6. **The ENC is opaque**: a depth colour mixed with the map below is a wrong depth
   colour.
7. **Zoom offset 0, not −1.** The minimum zooms in the data were computed for
   256 px tiles. With the base map's −1, buoys and hazards would come one zoom
   later than their SCAMIN allows. The price is measured in §1.5.
8. **Marks and soundings are one batch per chart, not per tile** (§4). This solves
   doubles across tiles, coarse tiles standing in for missing ones, and drawing
   order in one place, and it is one draw call.
9. **Own symbols, drawn in code**, in the manner of S-52. No artwork is copied (§5).
10. **Marks are drawn by their `COLOUR` and shape attributes**, never by
    `CATLAM`, so US waters (IALA Region B, red to starboard) come out right.

## 1. What the data and the servers have [verified]

### 1.1 Servers

| Server | `type` | `format` | layer list | missing tile |
|---|---|---|---|---|
| charts-plugin 3.9.0 | `tilelayer` | `pbf` | v1 `chartLayers`, v2 `layers` | 404 |
| charts-plugin 3.10.0 (on npm since 2026-12-26, has PR #174) | `S-57` | `pbf` | same | 404 |
| charts-provider-simple 2.37.3 | `S-57` | `pbf` | same | built from the parent tile |

Rule: format pbf/mvt **and** (type `S-57`, or `layers`/`chartLayers` contains one
of LNDARE, DEPARE, DEPCNT, COALNE, SOUNDG). In 3.10.0 an explicit metadata type
`tilelayer` wins over the marker layers; Ona's rule still recognises such a chart.
An S-57 type without a vector format stays unsupported.

### 1.2 Tiles (New Bern – Norfolk: 245 MB, 298 cells, z9–16)

- Largest tiles: 660 KB unzipped at z10, 685 KB at z12; up to 5 188 features and
  170 000 points. All within `DecodeLimits` except one that is close: **up to 56
  layers in a tile, the limit is 64**, and the file has about 99 layer names. A tile
  over the limit is refused whole and would be blank water.
- Built with Ona's own decoder and builder and a trial style for areas and lines
  (every tile z9–12, the 1 300 heaviest of each zoom above; .NET on a desktop):
  7 213 tiles, none refused.

  | zoom | ms median / p95 / max | records KB median / p95 / max |
  |---|---|---|
  | 10 | 0.03 / 8.9 / 54 | 0 / 442 / 1 434 |
  | 12 | 0.04 / 4.4 / 47 | 1 / 302 / 1 473 |
  | 14 | 0.4 / 1.8 / 22 | 37 / 143 / 562 |
  | 16 | 0.2 / 0.6 / 2 | 14 / 52 / 148 |

  Decoding is already cut into 3 and 10 ms shares, so heavy tiles take longer to
  appear but do not stall a gesture. How much slower WASM on a Pi 5 and an iPad is
  has not been measured **[assumed acceptable; measured in WP-2]**.
- 392 polygons were dropped, all because they are smaller than half a pixel.
  **Harmless in a base map, not in a chart**: at z12, 2 500 LNDARE and 126 OBSTRN
  polygons are under 2 px. An islet must stay visible (WP-3).
- LNDARE is also a point (1 279 features at z12) and a line (537): islets again.
- Coordinates reach far outside the tile (buffer 1 280 of 4 096 units): a point
  outside the tile's own square belongs to its neighbour and is skipped.

### 1.3 Usage bands overlap

Features carry no band, scale or cell. Tiles are merged in no fixed order. At
sampled points, bands lying on top of each other:

| zoom | points with 2+ bands | a coarser band is shallower | a coarser band is **deeper** | coarse land over fine water |
|---|---|---|---|---|
| 12 | 49 % (of 4 800) | 579 | 46 | 46 |
| 13 | 1 366 points | 82 | 9 | 10 |
| 14 | 1 588 points | 127 | 5 | 8 |
| 15, 16 | none | – | – | – |

- Within one band the areas never overlap, so the edges of NOAA cells are seamless
  and any drawing order is right there.
- In tile order Ona would now and then paint water **deeper** than the best chart
  says. "Shoalest on top" removes that. What it costs: at z12–14 a dredged channel or
  a basin can disappear under a coarser chart's shoal or land.
- Marks double too: at z14, 15 to 29 % of the buoys, beacons, lights and daymarks lie
  within 3 px of another of their class (z15 and z16: next to none), mostly the same
  mark from a second band.

### 1.4 Holes

With charts-plugin the file's gaps are real 404s: a tile exists, but some of its
children do not. z13: 2 491 of 5 068 children missing, z15: 23 995 of 40 116. No
tile lacks a parent. In other tiles there is only a neighbour's buffer and no area
at all (z16: 211 of 8 790, z15: 103 of 2 303 sampled). Today `TilePyramid`
draws nothing for a failed tile, so the open middle of Pamlico Sound, for one, would
be empty from z15.

**The file is also thin off the coast.** Beaufort Inlet and Cape Lookout have
tiles at z9–10 only. The Intracoastal Waterway from New Bern to Norfolk is complete
(checked: Oriental, Belhaven, Alligator River, Coinjock, Great Bridge). Leaving by
Beaufort Inlet, offshore, needs more cells. The metadata bounds
(78–72° W) are much wider than the data; Ona must not take them for coverage.

**Abaco** is one overview cell, US2ATLMB at 1:700 000, z9–11. Anything closer in
is enlargement and has to say so.

### 1.5 What zoom offset 0 costs (iPad view 1 180 × 820, zipped)

| place, camera zoom | offset 0 | offset −1 |
|---|---|---|
| Norfolk 10 | 22 tiles, 2 423 KB | 9 tiles, 465 KB |
| Norfolk 12 | 20 tiles, 2 843 KB, 724 marks, 538 soundings | 9 tiles, 1 094 KB |
| Norfolk 14 | 24 tiles, 385 KB | 8 tiles, 306 KB |
| Oregon Inlet 13 | 24 tiles, 558 KB, 296 marks, 576 soundings | 9 tiles, 650 KB |

So 2.5–5 times as much at zoom 10–12 and about the same from 13. Most of it comes
from the boat's own server. Highest seen: 1 011 marks and 576 soundings in a view.

### 1.6 Attributes used in stage 1

- DEPARE/DRGARE `DRVAL1` (m; negative dries; feet cut to 0.1 m: 1.8, 3.6, 5.4, 9.1).
  Missing `DRVAL1` = unknown = the shallowest shade.
- SOUNDG: one point per sounding, `DEPTH` in metres. 97 % of those under 12 m are
  whole feet cut to 0.1 m (1.8 m is 6 ft).
- WRECKS, OBSTRN, UWTROC: `VALSOU`, `WATLEV`, `CATWRK`, `CATOBS`. **About 70 % of
  wrecks and obstructions have no `VALSOU`**: depth unknown, drawn as dangerous.
  OBSTRN comes as point, line and area.
- Buoys, beacons, daymarks: `COLOUR` as a list in a string (`"3,4,3"`; IHO: 1
  white, 2 black, 3 red, 4 green, 6 yellow, 11 orange), `BOYSHP`, `TOPSHP`. `COLOUR`
  is often empty on BCNSPP.
- LIGHTS: `COLOUR`; several can share one position.
- No datum in the tiles. NOAA's is MLLW; for another producer it is unknown.

## 2. Honesty rules for stage 1

Reference: S-52. These rules are the acceptance list of WP-2 to WP-5, and each has
a test.

**Never hidden or misleading**

1. Water is never drawn deeper than any chart of the tile has it.
2. A wreck, rock or obstruction in the tile is always drawn: not removed by
   decluttering, not by thinning, not behind a sounding or a name. One with unknown
   depth looks at least as dangerous as one with a known depth.
3. An unknown colour, shape or category gets a generic symbol, never nothing.
4. A missing or unreadable tile is filled from a coarser one or shown as missing.
   Loading never clears what is drawn.
5. A chart enlarged beyond its data says so where it is enlarged.
6. Where the chart has nothing, the map below shows, and its water has a grey of
   its own that no depth shade resembles. `UNSARE` has its own look.
7. Soundings are never rounded to a deeper number. Their unit is on the screen.
8. Below the first zoom (z9) the chart is off and the notice says so; the base map
   has no depths.
9. No depth shade is called "safe". Ona does not know the draught in stage 1.
10. The night colours keep the order of the shades and the marks' colours apart.

**Not shown in stage 1.** The list goes in the user documentation and the release
notes, because the chart looks complete:

- light characteristics, ranges and sectors
- clearances of bridges and overhead cables (the bridge or cable itself is drawn)
- restricted, anchorage, traffic separation and caution areas
- submarine cables and pipelines, recommended tracks, currents
- nature of the seabed, seagrass
- names, notes (`INFORM`), quality of the survey (`CATZOC`)
- anything the converter's SCAMIN keeps out of the tile at this zoom

## 3. Work packages 1 and 2

### WP-1 Engine: a chart has a style; holes are filled

No visible change: the base map must look exactly as before.

**Styles.** Everything `VectorTiles`, `VectorTileDecoder` and `ChartLayers` take from
`OsmBaseStyle` today goes into one object per style:

```csharp
public sealed class VectorChartStyle   // Engine/Vector
{
    public string Id { get; }
    public VectorStyle Rules { get; }
    public StylePalette Light, Dark, Night;
    public int ZoomOffset { get; }          // OSM −1, S-57 0
    public MissingTile Missing { get; }     // OSM: Nothing, S-57: Coarser
    public bool MayFade { get; }            // OSM true, S-57 false
}
```

- `ChartSource.VectorStyle` stays the id; `VectorStyles.Find(id)` has the two
  styles. `ChartLayers` refuses an unknown id as it does now.
- `StylePalette` becomes a list of colours indexed by a byte the style names itself,
  in place of ten fixed OSM fields. The rule "all colours of a palette differ" stays,
  as does recolouring in place.
- One decoder per style, made when first needed. The tile's layer gives the style.
- `StyleMatch` learns a number range (`DRVAL1` from–below, with "missing" as a
  choice). `StyleMatcher` resolves the tile's value table once, as for strings now;
  no parsing per feature.
- `AddressDoubted` only for the OSM source. (The cap calibrator already leaves vector
  sources alone.)

**Holes** (changed after the review of the first version). `ChartTileSource` gets
`MissingTile`. For `Coarser`, in `TilePyramid.BuildDrawList`:

- **every** tile of the view, loaded, pending or failed, has the nearest coarser tile
  there is under it, down to the source's first zoom without the limit of 5 levels
  (Beaufort: z16 from z10). About 10 % of the loaded tiles at z15 have gaps, so a rule
  for missing tiles alone is not enough;
- if that coarser tile has gaps itself (`TileState.Gapped`), the next one up lies under
  it as well, and so on. The nearest one alone left 60 of 700 tiles at z16 with places a
  coarser tile could have filled (5 % of the area; z12, z14, z15: 1.5 to 2.2 %). With this
  rule 2 of 700 at z16 are left (slits in a coarser tile, under 1/32 of its side) and none at
  z10 to z15. It costs 1.1 to 1.2 coarser tiles in the chain of each tile;
- the builder tells the gaps (`TileCoverage`, 64 x 64 points, any fill rule counts);
- ancestors are requested one level at a time, siblings once; a 404 is remembered. One
  that fails 5 times in a row is passed over for the next one up, and still retried;
- an edition swap compares loaded with loaded and shown with shown: a hole filled from a
  coarser tile never stands against a tile that the drawn edition has.

**What this means for the later packages:**

- *WP-2, areas and lines:* finer tiles are drawn over coarser ones, zoom before part, so
  a finer fill covers coarser lines and areas. Where the finer tile has no fill the coarser
  one shows, **lines too**. So every fill of the style must be opaque, and each class that
  tells "there is chart data here" needs a fill. Any fill counts as covered, also a
  pier or an obstruction area alone. If one of these may lie on open ground,
  the rule needs a flag "is ground"; check with the real file. A finer tile's lines
  that lie in a gap run over the coarser tile's lines there: the same coast can be seen twice.
- *WP-3, marks:* nearly every view now has two zooms in its draw list, not only one
  with a hole. The rule "a mark of a coarser tile is skipped where a finer drawn tile
  covers it" is therefore needed always, or most marks show twice. "Covers" has to
  mean the finer tile's areas, not its square: in a gap the coarser marks are the only
  ones. The builder's coverage grid can answer that, if the tile keeps it (512 bytes).
  Where in doubt show both: a hazard twice is better than none. Names likewise.
- *WP-4, soundings:* the same rule as for marks.
- *WP-5, enlarged:* a coarser tile in the draw list does not mean that the view is
  enlarged, as every view has one. Lines and notice only for what is seen of it: failed
  tiles and gaps.
- *Memory and requests:* about a quarter more tiles (estimated), more where the chart
  is thin. The ring budget counts them (`TileBudget.RingsFor`).

**Limits.** `DecodeLimits.MaxLayers` 64 → 256. The per-layer array grows with
the tile, not the limit **[verified]**.

Files: `Engine/Vector/{VectorStyle,StyleMatcher,VectorTileDecoder,DecodeLimits,OsmBaseStyle}.cs`,
new `Engine/Vector/VectorChartStyle.cs`, `Engine/Render/{VectorTiles,TileLayers}.cs`,
`Engine/Tiles/{ChartTileSource,TilePyramid,ChartTiles}.cs`,
`Engine/Layers/Charts/ChartLayers.cs`, contract §4.3, 8.3, 8.5, 8.6.

Tests: number matching (int, double, missing, edge of the range); two styles at once
keep their own colours; 404 → parent requested, then drawn; four missing siblings →
one request; no ancestor → nothing drawn, no endless requests; OSM source unchanged
for 404; a tile of 100 layers is decoded. Existing `RealTileTests`, `OsmBaseStyleTests`
and `vector-base.spec.js` pass unchanged.

### WP-2 S-57 charts: areas and lines

**Recognising.** `SignalkChart` reads `layers` and `chartLayers`. `HasVectorStyle`
(bool) becomes `VectorStyleId`: `osm-base` set in code only, `s57` from the rule in
§1.1. Places that ask "is this the vector base map" (`ChartLayerController` order and
`VectorBaseTarget`, `ChartRenderKind.MissingTiles`) ask for `osm-base`. The Layers row
has the badge "S-57". `ChartListMerge.SameChart` compares the new properties. History
keeps leaving vector charts out **[default]**.

**Place in the stack.** An S-57 chart goes on top of the base charts when switched on.
It is always opaque, whatever the ramp in `ChartStack` says for its place. The names of
the base map are withheld under its tiles, as under a raster chart: drop the exception
for vector layers in `TileLayers.IsCovered`, except for the base map itself. It would be
friendlier to keep town names, but a name can lie on a wreck; names return in stage 2
with the hazards as obstacles.

**Style**, bottom to top (`Engine/Vector/S57Style.cs`):

| # | what | look |
|---|---|---|
| 1 | DEPARE, DRGARE from 9.1 m | nearly white |
| 2 | … from 5 m | pale blue |
| 3 | … from 1.8 m | light blue |
| 4 | UNSARE | grey-blue, dashed edge |
| 5 | … from 0 m, or no `DRVAL1` | strong blue |
| 6 | DEPARE below 0 m (dries) | green |
| 7 | DEPCNT | thin grey |
| 8 | LNDARE, over water of any band | buff |
| 9 | LAKARE, RIVERS, CANALS (areas) | water on land, no depth: the base map's grey |
| 10 | SLCONS, PONTON, DAMCON, CAUSWY, OFSPLF (areas), BRIDGE, CBLOHD, PIPOHD, MORFAC, FSHFAC (lines) | dark lines, brown fill |
| 11 | OBSTRN, WRECKS areas | blue with a dotted black edge |
| 12 | COALNE | the strongest line |

- The four depth steps fit both feet charts (contours 1.8, 3.6, 5.4, 9.1 m) and metric
  ones (2, 5, 10 m). Each step is one rule, so "shoalest on top" is simply the order of
  the rules: no sorting, no work per feature.
- Row 9 lies over the land because the ENC draws lakes, rivers and canals without
  depths on top of LNDARE: in 680 sampled points at z15 always over land, never over a
  depth area **[verified]**.
- Dredged areas get a dashed edge.
- Three palettes. Day follows the S-52 order of tones with values of our own. Night
  is tuned after the night filter has run, as was done for the base map.

**Measure here**, on a Pi 5 and an iPad, a published build: time until Norfolk at
camera 10, 12 and 14 is complete, and frame times while panning. If zoom 10–12 is too
slow, lighten the tiles (decision 1 in §7, dropping unused layers and ids in the
converter) before touching the zoom offset.

Files: `Models/{SignalkChart,ChartRenderKind}.cs`,
`Services/Map/{ChartListMerge,ChartLayerController}.cs`, `Utilities/BuiltInCharts.cs`,
`Components/Pages/History.razor`, `Engine/Charts/ChartStack.cs`,
`Engine/Render/TileLayers.cs`, `Engine/Vector/S57Style.cs`, AGENTS.md "Charts" (it
says the base map is the only vector chart), contract §8.

Tests: descriptors of all three servers are recognised, and a plain pbf, a WMS and an
"S-57" without tiles are not; the shade of each depth, at the steps and without
`DRVAL1`; two overlapping bands in both feature orders give the shallower shade and
land on top; the ENC stays opaque in a stack of three; names go under ENC tiles only
where those are drawn. Fixtures: two real NOAA tiles in
`OnaPlotter.Tests/fixtures/mvt` (Norfolk z14; a z12 with three bands), checked in
`RealTileTests`. NOAA ENC data is US public domain; the README there says so.

On screen: new `s57-charts.spec.js` in the manner of `vector-base.spec.js`
(`page.route` serves the tiles, `openChartWithoutServer` the descriptor,
`colorsAt`/`near` read pixels). Add it to the `e2e` list in `.github/workflows/ci.yml`.
Screenshots in light, dark and night of Norfolk, Oregon Inlet, Pamlico Sound and
Abaco, compared by eye with NOAA's own ENC viewer.

## 4. Work packages 3 to 5

### WP-3 Marks: buoys, beacons, lights, hazards

**Reading.** `S57MarkReader` works beside `NameReader` while a tile is decoded and
keeps an array per tile of `S57Mark { float X, Y; S57Symbol Symbol; float DepthM }`
(NaN = none). Points outside the tile's square are skipped. The choice of symbol is
a pure function of the attributes in `S57Symbols`, without anything of the engine.

**Drawing.** `S57Marks`, a frame stage like `MapNames`, holds one quad batch per S-57
chart in the chart's slot above its tiles (`ChartOrder`, top of the chart's range). It
is rewritten only when the drawn tiles, the depth unit or the atlas change, never for
a pan or zoom. Rewriting goes through the draw list from the finest tile down:

- a mark of a coarser tile is skipped where a finer drawn tile covers it. So a tile
  standing in for a hole adds its marks only in the hole. Every view has such coarser
  tiles, and a loaded tile may have gaps: see "What this means" in WP-1;
- the same symbol with the same depth within 4 px is written once (a small grid, reused
  between runs). Different depths are both written;
- order: soundings, buoys and beacons, lights, hazards last, so hazards lie on top.

A view has at most about 1 000 marks: 64 KB of records. During a gesture the batch
rides along; when tiles arrive it is rewritten at most once a frame.

**Symbols**, drawn in code into the sprite atlas (`SpriteShape`, `SpriteAtlas`,
`glMarkSprites.js`), each with a thin outline that keeps it readable on every shade:

- buoys: can, cone, sphere, pillar/spar by `BOYSHP`, in one to three colour bands by
  `COLOUR` (red, green, red-green-red, green-red-green, red-white, yellow, white-orange,
  black-yellow variants, black-red-black, unknown = grey);
- beacons: a stake; the daymark (DAYMAR) is a small triangle or square on top of it, a
  feature of its own, so no lookup between layers is needed;
- lights: a flare at 135° beside the mark, red, green, yellow for white, magenta
  otherwise. One flare per colour and place;
- wreck: dangerous, non-dangerous, showing; rock: awash, underwater, covers; obstruction;
  "danger" for unknown depth; pile (PILPNT); platform; islet (LNDARE point);
- areas thinned away as too small: LNDARE → islet, OBSTRN/WRECKS → their point symbol;
- LNDARE and OBSTRN lines: one more style rule each. **Done in WP-2.** So are plain dots
  (`StylePart.Dot`) for the points of LNDARE, PILPNT, MORFAC, OFSPLF, PYLONS, SLCONS,
  PONTON, HULKES, FSHFAC and MARCUL: take the rule out when a symbol replaces the dot.

The existing AIS AtoN sprites are not reused: they are Region A discs with letters.
Real and AIS marks at one place both show **[default]**.

Tests: the symbol for each attribute combination in the file, from a table, and the
generic one for unknown values; hazard without `VALSOU`; buffer points; doubles from two
bands; coarse tile beside fine ones; tiny islet survives. Playwright: a red and a green
buoy and a wreck of a hand-written tile are at their place in their colour, also after
panning and rotating (marks stay upright).

### WP-4 Soundings and depths of hazards

- SOUNDG and `VALSOU` go through the same batch. Digits are sprites, tinted by the
  palette: dark up to 9.1 m, grey deeper.
- Unit: `IUnitPreferences.Current.Depth` through `Unit.FromSi`. Metres, feet and
  fathoms under 31 have one small lowered decimal, larger numbers none, always cut
  off, never rounded up. Drying heights are underlined.
- For US charts this shows 5₉ where the paper chart has 6, because NOAA stores 6 ft as
  1.8 m (§7, decision 3).
- Too dense: the **shallower** of two overlapping soundings stays. Hazards and their
  depth are never dropped. Same grid as for doubles.
- A change of unit or theme rewrites the batch from the kept marks; nothing is decoded
  or fetched again.
- The credit line reads "S-57 chart, depths in feet at chart datum. Not a replacement
  for official charts" while the chart is on.

Tests: cutting off in every unit at the awkward values (1.8, 5.4, 9.1, 30.9 m, −0.3,
0); shallower one wins; unit change without a request; the credit line follows the unit.

### WP-5 Enlarged, incomplete, off — and the release gate

- `S57ChartState` (pure, from selection and tile states) gives for the view: normal,
  enlarged by a factor, first zoom not reached, tiles that cannot be read or fetched.
- **Enlarged** means drawn 2× or more beyond the tile's own zoom, either past the last
  zoom of the chart or from a coarser tile in a hole or gap (not where it only lies
  under a finer one, as in every view, see WP-1). The place gets thin vertical
  lines as in S-52 (line records per borrowed tile, in the chart's order), and a notice
  names the factor: "Chart enlarged ×8". Abaco from zoom 12 shows both.
- S-57 charts can be enlarged without limit; vector does not blur, and the notice tells.
  This replaces the 4 levels of the base map for this style.
- **Off:** "Zoom in for the S-57 chart" below its first zoom, if the view is in its bounds.
- **Failed tiles:** "Parts of the chart are missing" as long as one in view has failed
  for another reason than 404.
- One notice at a time, the most serious first, in the existing hazard-notice area of the
  page (see `hazard-notice.spec.js`), text in one class with its tests.
- Remove the stored setting that hides S-57 charts (§0.2); user documentation with "Not shown" (§2),
  the MBTiles recipe and a depth-shade legend in the chosen unit on the Layers row.

Tests: each state and their order; Playwright: a chart that ends at z11 seen at zoom
14 shows lines and notice; 500 answers show the missing notice and a later success
clears it. Then a full run against a real charts-plugin 3.10.0 and 3.9.0 and
charts-provider-simple with both files (signalk-testing skill).

## 5. Licences

Ona is MIT.

- NOAA ENC data: US public domain. Usable as test fixtures.
- charts-provider-simple is MIT, but its S-101 portrayal catalogue is IHO material under
  a permission given to that project. Not usable here.
- Freeboard-SK is Apache-2.0, but its S-57 symbol sheet and `chartsymbols.xml` have the
  format of OpenCPN's (GPL) files and no stated origin. Not used, neither artwork nor
  lookup tables.
- So: our own shapes and colour values. The order of tones and the meaning of symbols
  follow the published S-52 and INT 1.

## 6. Stage 2, in this order (outline)

1. **Safety depth** (issue #354): shallow, safety and deep depth as settings. The shades
   follow at once by exchanging palettes, with one colour slot per contour step instead
   of four; a heavy line along the shallow side; hazards and soundings judged against it.
2. **Tap for details**: attributes of what is under the finger, read again from the
   kept tile bytes only when tapped, notes and clearances included.
3. **Light characteristics** (`Fl(2) R 6s`) and sectors; bridge and cable clearances.
4. **Areas**: restricted, anchorage, traffic separation, caution, cables, seabed, grass.
5. **Names** of the ENC and of the base map, with hazards as obstacles.
6. **`CATZOC`**, and the producer's datum and scale if the converter passes them on.

## 7. Decisions for the user

1. **Overlapping bands: also fix them in the converter?** Recommendation: yes. At each
   zoom keep an area or mark only from the best band there. Tiles become smaller, channels
   no longer vanish under coarse shoals, doubles go. It is a change in
   charts-provider-simple (dirkwa), so an issue and perhaps a PR in the user's name; until
   then a step of our own when making the files. Ona stays correct on the safe side
   without it, so this blocks nothing.
2. **Fixed depth shades first, or wait for the safety depth?** Recommendation: release
   stage 1 with fixed shades and a legend, and make the safety depth the next package.
   The alternative holds the release until §6.1 is done.
3. **Feet: 5₉ or 6?** Recommendation: 5₉ (cut off, one decimal), exactly what the
   file says and never too deep. Whole feet as on NOAA's chart would match in 97 % of
   the soundings; the rest could read up to 0.1 m too deep.
4. **More cells for the way out**: add Beaufort Inlet, Cape Lookout and the coast to
   Cape Hatteras in detail? Recommendation: yes, if the passage starts there. No code.

## 8. Risks

- **It looks like an ECDIS and is not one.** §2 is the counterweight; the "not shown"
  list has to be where the user sees it.
- **Speed at zoom 10–12 on the Pi 5**: 2.8 MB of tiles for one view of Norfolk. Not yet
  measured in WASM. WP-2 measures it; the converter fix is the first remedy.
- **Coarse land or shoals over a channel at z12–14** until decision 1 is carried out.
- **Other producers' tiles** may have other attribute types, a datum above MLLW, or no
  SCAMIN. Unknown values fall to the cautious side; only NOAA's were tested.
- **SCAMIN is baked in by the converter.** What it leaves out of a zoom Ona cannot
  know, let alone show.
- **WP-1 touches the base map's path.** Its tests and screenshots must be unchanged.

## Carried into WP-2 from the WP-1 review

- Thinning is skipped at the style's last zoom, not the chart's (`TileGeometryBuilder`,
  `_dataZoom < _style.LastZoom`). A chart ending at z11 (Abaco) is thinned and then
  stretched; so is a coarse stand-in. Pass the chart's `MaxZoom` to the builder, skip
  from the lower of the two, consider no thinning for `Coarser` styles, and correct the
  `VectorTiles.SourceOf` doc in the same commit.

## User decision 2026-12-26: no hidden setting

S-57 charts are switchable from WP-2 on, with no stored setting gating them. The
"chart enlarged" and "parts missing" notices (WP-5) therefore move into WP-2.
"Zoom in" (below z9) goes with them if it is the same mechanism.

## Freeboard-SK 3.6.1 compared (from WP-2, 2026-12-26)

Read at commit 97b0b370, and run on the same tiles beside Ona (screenshots:
`s57-screenshots/*-freeboard.png`). Freeboard is Apache-2.0, but its symbol file and
its conditional rules derive from OpenCPN (GPL) by the links in its source: **nothing
was copied**, code, colours or artwork; only facts of S-52 and S-57 are used.

**Taken in WP-2:** what WATLEV says of obstructions, wrecks and shoreline
constructions (dry: a structure; covers and uncovers: green; else as very shallow, dashed
when under water); the dashed edge of dredged areas; no limit on enlarging vector tiles;
a hint when a chosen chart is off at this zoom.

**Improved in WP-2:** Freeboard sorts depth areas by ascending DRVAL1, so where bands
overlap the *deeper* shade is on top (Beaufort Inlet at z14: the drying flats inside
the inlet are not to be seen); water lies over land; a 404 tile stays blank; nothing says
that a chart is enlarged or a tile missing; the chart's opacity can be turned down;
there is no night palette; charts-plugin 3.9.0's list entry is not recognised.

**The other side of "shallowest on top".** At z14 and below the roads and channels of
Norfolk are one strong blue in Ona, because the approach chart has the whole of
Hampton Roads as 0 to 9.1 m; from z15 on the harbour chart is alone and all is
there. Freeboard shows the channel at z12 too. The tiles do not say which feature is of
which chart. The way out is in the converter: a band or compilation scale per feature
(or per tile, the finest band only where it covers). With it the finest chart could go
on top, as S-52 wants. Worth an issue there; do not guess it from the depth ranges.

**For WP-3:** symbols of OBSTRN, WRECKS and UWTROC by VALSOU, WATLEV and CATWRK;
topmarks; light flares. Freeboard's doubled marks at z12-14 are what §1.3 warns of.

**For WP-4:** Freeboard rounds soundings to the nearest metre, which can read deeper
(4.6 m as 5): cut off instead.

**For WP-5 and later:** areas too narrow for a fill; the notice for a chart below
its first zoom is in WP-2.

**For stage 2:** the helm's shallow, safety and deep depth (defaults 2, 3, 6 m) and the
safety contour, which is the next deeper contour there is and so needs a pass over the
view's tiles before drawing (Freeboard finds it as a side effect of sorting, tile by
tile); light characteristics and sectors; a tap with readable names of attributes;
nature of the seabed, seagrass, names, built-up areas; a choice of layers; a chart that
is hidden under an opaque one need not be fetched. QUAPOS (dashed uncertain coast)
never occurs in these tiles. SCAMIN is applied by the converter in both.

## Open before a release: measure on the real devices

Not done, as it needs the user's hardware: a Raspberry Pi 5 (Chromium, the helm's
resolution) and an iPad (Safari), with the New Bern to Norfolk chart switched on over the
vector base map, a Release build, and the charts served from the boat's server. Compare
each with the chart off, and with master for the base map alone.

- **Pan and pinch** at Norfolk (36.845, -76.29) z12, z14 and z16, 10 s each: frames per
  second and the longest frame (browser's performance recording). Goal: no worse feel
  than the base map; a longest frame over 50 ms during a gesture is a finding.
- **Time until the view is complete** after a jump to a place not seen before, at z12
  (the heaviest tiles: 22.8 to 26.5 ms p95 to decode on a desktop) and z14.
- **Memory** after five minutes of panning at z12 to z14 (Safari reloads a page that takes
  too much: watch for that on the iPad), and that it does not grow on.
- **At rest** (chart on, boat still, one minute): processor load as with the chart off.
- **Enlarged** (Abaco, 26.55, -77.05, z14) and **two S-57 charts one over the other**: pan
  and pinch as above; the lines and the notice follow without a hitch.
- **Reading it**: depth shades, dots and thin lines in sunlight and in night mode, at the
  distance of the helm.

## Added to WP-4 by the user, 2026-12-27 (not started: no tokens; wait for a go)

- Tooltips/popups for chart symbols (lights, buoys, beacons, wrecks, rocks, obstructions,
  etc.), opened like and looking the same as the popups for clicked AtoNs and ships.
  Reuse that popup, do not build a second one. (Pulls "tap for details" forward from stage 2.)
