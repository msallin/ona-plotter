---
title: OnaPlotter
---

# OnaPlotter

A touch-first chartplotter webapp for [Signal K](https://signalk.org/).
One app for a helm touchscreen with keyboard and mouse, a tablet in the
cockpit, or a phone in a jacket pocket: same data, responsive layout,
large tap targets.

## Install

Install **OnaPlotter** from the App Store in the Signal K server admin UI,
or from the server's directory:

```sh
npm install signalk-onaplotter
```

Restart the server and open `http://<your-server>:3000/signalk-onaplotter/`.
It also appears under *Webapps* in the admin UI.

## Try it in the browser

**[Open OnaPlotter](app/)** — the latest build, straight from this site.

To connect it to your boat, open **Settings**, turn on **Standalone mode**
and enter your Signal K server's URL. Two requirements on the server side:

- **HTTPS.** This page is served over HTTPS, so browsers only allow it to
  talk to an `https://` / `wss://` Signal K server, not a plain
  `http://boat.local:3000`. Installing from the App Store above has no
  such limit.
- **CORS.** Allow the origin `https://msallin.github.io` in the Signal K
  server's security settings (*Allowed CORS origins*).

## Features

- **Charts**: raster charts from your Signal K server, overzoomed past
  their native max zoom; S-57 vector charts (see [below](#s-57-charts));
  OpenStreetMap as a raster or a vector base map,
  the latter down to the deepest zoom, with harbours, marinas, airports and
  nature reserves where OpenStreetMap has them (a missing one means
  nothing); OpenSeaMap seamarks and rain radar.
- **A theme for the chart**, apart from the app's (*Layers*, *Charts*): Same as
  app, Dark, Light or High contrast, for the vector base map, S-57 charts and
  the symbols over every chart. Charts made of images keep their own colours,
  and night mode goes before the choice.
- **Follow mode** with more chart ahead of the boat than astern, clear of
  the cards at every screen size, and back to the boat by itself after a
  pan if you want (*Settings*, *Chart elements*).
- **AIS** with COG vectors, trails and CPA/TCPA collision alarms with
  COLREGS crossing classification, on their own or with the server's
  Collision Alerts plugin. See [collision detection](collision-detection.md)
  and [setting up Signal K Collision Alerts](signalk-collision-alerts.md).
- **Anchor watch** with an on-map radius preview, a "Not armed" state
  while the radius isn't set, and a tide-aware grounding alarm.
- **MOB** in one tap, and an alarm when an AIS SART, MOB or EPIRB beacon
  appears.
- **Routes, waypoints, notes and regions**, stored as standard Signal K
  resources so other Signal K apps see them too. A waypoint's position can be
  typed or pasted as decimal degrees, decimal minutes or seconds
  (`47.6375, -3.5`, `47°38,25'N 3°30'W`, `N 47 38 15 W 3 30 0`); one that can
  be read in two ways is refused, not guessed. GPX import and export, with
  route point names and descriptions. Drawing a route has an Undo for every
  step.
- **Passing a place to another boat**: **Share** on a waypoint, MOB or note
  gives a text to send with any messenger. The other plotter takes it in
  *Add waypoint*, through **Paste** or a paste into the name or a position
  field. The waypoint gets the name, description and position, and a line that
  says which vessel sent it and when. A shared MOB arrives as a plain
  waypoint: it raises no alarm.
- **Following a route** from any waypoint on: press the waypoint on the chart,
  pick it in the route's **Points**, or start at the nearest leg. The list has each
  waypoint's distance from the start; for the route you follow, how far it is to
  each waypoint ahead, how long it takes and when you are there.
  **End route here** follows the route no further than that waypoint, also for the
  autopilot and the other plotters: they get a temporary copy that ends there,
  your route stays as it is. A connected OnaPlotter deletes the copy once it has
  seen for ten minutes that nobody follows it. One that you keep on the Resources
  page, rename or edit is your own and stays.
- **Weather**: forecast wind on the chart as barbs, up to 48 hours ahead;
  forecasts on the Dashboard, for any position ("Forecast here") and along the
  active route per waypoint; weather warnings as alarms.
- **Tidal currents**: the predicted set and drift on the chart, as arrows with
  the drift beside them, for the same hours and on the same slider as the wind;
  from data on the server, so also without internet.
- **Radar overlay** from Mayara with HUD controls, and its ARPA targets
  alongside AIS.
- **Instruments**: dashboard, gauges, SailSteer, wind rose, track history
  replay on the vector base map, passage stats, live Signal K path inventory.
- **Units**: every reading, entry and alarm text in the units of the server's
  preset (*Server*, *Settings*, *Unit Preferences* in its admin UI), your own if
  you are signed in, or in a set you pick on the device (*Settings*,
  *Display*): knots, km/h, mph, m/s; nautical miles, km, miles; metres, feet,
  fathoms; hPa, inHg, mmHg. Without a preference on the server: knots, nautical
  miles, metres and hPa. Alarm limits stay the same when the units change.
- **Alarms** for depth, CPA, wind shift, anchor drag, anchor not armed,
  hazardous regions, position lost, deadman, waypoint approach and weather
  warnings, stacked by severity (emergencies first) and time-to-event, merged
  with server-side Signal K notifications, with where aboard they come from ("Highwater ·
  Engine Room") when the server says so.
- **Auto-advance** to the next waypoint of a route: by the server where it has
  the setting, for every plotter aboard, else by OnaPlotter.
- **Night modes** (soft, amber, red) and a Cruise/Race preset, with a race
  timer and polar performance.

## Works better with

Each of these lights up extra UI when installed; OnaPlotter works without
them.

| Plugin | Lights up |
|---|---|
| [Collision Alerts](https://www.npmjs.com/package/@signalk/collision-alerts) with [signalk-autostate](https://www.npmjs.com/package/@meri-imperiumi/signalk-autostate) | Server-side CPA alarms shared by every plotter aboard ([setup](signalk-collision-alerts.md)) |
| [signalk-anchoralarm-plugin](https://github.com/sbender9/signalk-anchoralarm-plugin) v2.0.0+ | Anchor watch, drag detection |
| [signalk-tides](https://github.com/openwatersio/signalk-tides) | Tide card with station distance, anchor-tide grounding alarm over a 24 h look-ahead (needs a tide station within 100 km) |
| [signalk-tides-api](https://github.com/joabakk/signalk-tides-api) | Alternative tide source where a national service gives measured levels / surge (no station distance) |
| [@signalk/open-meteo-provider](https://github.com/SignalK/openmeteo-provider-plugin) | Weather card, wind forecast on the chart, Dashboard and route waypoint forecast, Forecast here (no API key; no weather warnings; all weather providers need signalk-server 2.10+) |
| [signalk-openweather-provider](https://github.com/panaaj/signalk-openweather-provider) | Same forecast (API key) plus WEATHER alarms from weather warnings. The wind forecast on the chart asks for up to 48 places a view, again every 3 hours: up to about 400 requests a day for a chart left on one view, more when you pan. OpenWeather gives 1,000 a day for free and bills the rest |
| [signalk-grib-weather-provider](https://github.com/macjl/signalk-grib-weather-provider) with [Forecast Dataset Provider](https://github.com/macjl/signalk-forecast-dataset-provider) | Same forecast offline from GRIB files (no waves or warnings) |
| [signalk-tidal-currents](https://github.com/marcelrv/signalk-tidal-currents) v0.4.0+ | Tidal current overlay. Download the data of your area in its *Tidal Currents Manager* (*Webapps* page) first, as Forecast (GRIB2) or Astronomical (UTCEF); the legacy harmonic stations are not drawn. It also publishes its prediction for the boat as `environment.current`, which OnaPlotter shows like a measured current; if you have a sensor for that, switch *Publish environment.current* off in the plugin |
| [signalk-buddylist-plugin](https://github.com/sbender9/signalk-buddylist-plugin) | Buddy boats |
| [signalk-parquet](https://github.com/motamman/signalk-parquet) | History and Stats pages, server-side track, Wind Rose history |
| [Mayara](https://github.com/MarineYachtRadar/mayara-server) via its [Signal K plugin](https://github.com/MarineYachtRadar/mayara-server-signalk-plugin) | Radar overlay with HUD controls (needs a signalk-server with Radar API 3.4.0+, and a true heading for the overlay), radar ARPA targets alongside AIS |
| [signalk-flags](https://github.com/panaaj/signalk-flags) | Country flags in AIS popups |

OnaPlotter names no history provider in its requests, so the server's default one
answers. With more than one installed, make the one that holds your trips the
default: otherwise History and Stats show no track data.

## S-57 charts

Charts converted from official S-57 cells to vector tiles
([@signalk/charts-plugin](https://www.npmjs.com/package/@signalk/charts-plugin),
[signalk-charts-provider-simple](https://www.npmjs.com/package/signalk-charts-provider-simple))
have the badge **S-57** in *Layers*, *Charts*. They are an aid, not a replacement for
an official chart system. To get them, see [Make the charts](#make-the-charts).

- **Shown so far**: depth areas in four shades (from 0, 1.8, 5 and 9.1 m), what
  dries (green), contours, dredged and unsurveyed areas, land, coast, and what
  is built in the water. Piles, mooring posts, platforms and the like that
  the chart has as a point are plain dots: whether one shows above the water, or by
  how much, the dot does not say. The shades say how deep it is on the chart, not where
  your boat may go: OnaPlotter does not compare them with your draught.
- **Legend**: the shades as the chart shows them now, in your depth unit, are
  under the chart in *Layers* and in *Legend*, which also explains the
  soundings, the ring of a hazard and the light's flare.
- **Marks**: buoys, beacons, daymarks and topmarks in their shape and colours,
  lights as a flare in their colour, wrecks, rocks, obstructions and islets.
  A hazard filled and ringed with dots is dangerous or of unknown depth, one
  without fill is known to be 20 m deep or more, or a wreck the chart calls not
  dangerous. Filled with green it covers and uncovers, filled with land or brown
  it shows. Buoys, beacons and lights lie over hazards, and every mark over the
  wind and current forecast: it can cover part of a wind barb or an arrow. Where
  charts of several scales overlap, a hazard may show twice. **A hazard can also vanish on zooming
  in**: where a finer chart covers the place, the conversion drops the coarser
  one there, and with it a hazard only that one had. Zoom out to check.
- **Depths**: soundings, and on a wreck, rock or obstruction of known depth the
  depth itself in a dotted ring (small strokes left and right for a wreck, above
  and below for a rock), in your depth unit at chart datum. A figure is cut off,
  never rounded: 9.8 ft reads 9 with a small 8. The small lowered digit is a
  tenth (in fathoms a tenth is written after a point, as 2.3); a line under a
  figure means that the bottom or the hazard dries by that much. Figures keep
  apart from each other, soundings and hazards alike: zoom in for more. Where
  two are close, the shallower one is written, never the deeper. A figure that a
  symbol would cover in part is not written at all, and no deeper one takes its
  place: a sounding under a symbol is not shown, the shade still tells. Where the
  symbol is a hazard's and the sounding under it is shallower than the hazard,
  the hazard's ring shows the sounding's depth, if there is room for it. A
  hazard without a figure keeps its symbol and says nothing about the depth: it,
  or a sounding under it, may be shallower than the figures around. Zoom in.
  Where a figure and a shade differ, **trust the shallower**. The line at the
  foot of the chart names the unit and the datum. A figure on a hazard looks the
  same where the chart calls the depth doubtful, unreliable, only reported, or
  says the least depth is not known: the hazard may be shallower. Tap the mark
  to see it.
- **Where charts of several scales overlap**, the shallowest is shown. At a
  zoom of 14 or less a dredged channel can so disappear under a rougher
  chart's shoal. Zoom in to see it.
- **Tap a mark** (a buoy, beacon, light, wreck, rock or obstruction) for what the
  chart says of the place: name and kind, colours and topmark, each light with
  its rhythm, period, height, range and sectors (and whether it is obscured or
  faint), a hazard's depth, and status and notes. A hazard's **Depth** is its
  own; where its symbol hides a shallower sounding, that is told apart as
  **Sounding**. "unknown" means the chart gives no depth: it may be anything.
  Depths are at chart datum; a light's height is measured as the chart measures
  heights, above high water on NOAA charts. Sector limits are bearings as seen
  from seaward. A tap on a mark inside a region opens the mark's popup, not the
  region's. Soundings and islets have no popup, nor do hazard lines
  and wide hazard areas without a depth of their own. Where a chart tile holds
  more than can be kept, the popup says that details are missing.
- **Not shown yet**: the sectors of lights are not drawn (the popup tells them);
  breakers and overfalls; kelp; dumping grounds; landmarks; clearances of
  bridges and cables; restricted, anchorage and caution areas and traffic
  separation; submarine cables and pipelines, recommended tracks, currents; the
  nature of the seabed; names and notes on the chart itself; the quality of the
  survey; and whatever the conversion leaves out at a zoom.
- **Thin upright lines** and *Chart enlarged* mean that the chart has no finer
  data there and is drawn larger than it was made for. With
  signalk-charts-provider-simple they appear only past the chart's last zoom:
  it fills holes from coarser tiles itself and does not say so. *Parts
  missing* means that tiles could not be fetched or read, so dangers may be
  missing. *Zoom in* means that a part of the view has a chart that is not drawn at
  this zoom.
- **Where a chart ends**: a chart states only a rough rectangle, which is larger
  than what it covers. Inside it, but beyond the chart's data, you see the map
  below, and no notice says that the chart has nothing there.

## Make the charts

Free official charts (ENC cells, as NOAA's for the US) become vector tiles with
[signalk-charts-provider-simple](https://www.npmjs.com/package/signalk-charts-provider-simple),
on the Signal K server itself. It needs Node 24 or newer, internet while it
downloads, and nothing else to be installed. Raster charts will not do: they
have no depths to draw.

1. Install *Charts Provider Simple* from the server's App Store, restart the
   server and open its webapp. Log in as an administrator.
2. On *ENC Charts* press *New*, give the chart set a name and press *Create*.
3. The map opens where the boat is, if the server knows. Tap the chart areas
   you sail in, or drag across them; *Move map* lets you pan.
4. Press *Download & Convert*. One area at Norfolk, 31 cells, took a few minutes
   on a desktop PC and made a file of 44 MB. A small computer takes longer; the
   plugin's documentation says how to convert in a container where memory is
   short.
5. The result is one vector `.mbtiles` file per chart set, in the server's
   `charts-simple` folder, and the plugin serves it. In OnaPlotter it has the
   badge **S-57** in *Layers*, *Charts*.

To serve it with
[@signalk/charts-plugin](https://www.npmjs.com/package/@signalk/charts-plugin)
in its place, copy the `.mbtiles` file into that plugin's `charts` folder in the
server's configuration folder, and restart the server. Version 3.10.0 or newer
is advised; 3.9.0 works too. One provider of charts is enough. With both,
OnaPlotter lists the charts of both. Do not give both the same file: only one of
the two is listed, which one can change, and the tiles stored on the device
for the other are then not used.

Of the *Online Charts* of signalk-charts-provider-simple, OnaPlotter draws those
that come as image tiles. Weather radar and other WMS or WMTS layers that the plugin
does not turn into tiles, and style charts, are listed but cannot be switched on. The
same goes for its S-100 charts.

A chart you add or change in the webapp of signalk-charts-provider-simple shows in
OnaPlotter within seconds, and one you delete there goes after about a minute. After
copying a file into that plugin's folder yourself, restart the plugin, then load the
OnaPlotter page again. @signalk/charts-plugin does not tell of its changes: a new chart
comes with the next connection, and a deleted one stays until the page is loaded again.

OnaPlotter keeps the parts of a chart you have looked at on the device. After you
replace a chart's file with a newer edition, those parts can show the old one for
another day, and once more after that, and parts the new one no longer has stay;
*Settings*, *Clear stored chart tiles* avoids it. Where the button is missing, as
when the page is opened over plain `http://`, the browser keeps them itself, for
up to 90 days with @signalk/charts-plugin: clear its cache instead.

The tiles start at zoom 9: further out OnaPlotter says *Zoom in*. They end where
the cells' scale ends, at zoom 16 for harbour cells; beyond that the chart is
drawn enlarged and says so.

## Keyboard shortcuts (Chart page)

| Key | Action |
|---|---|
| `F` | Toggle follow-boat |
| `O` | Cycle orientation (N↑ / C↑ / H↑ / W↑) |
| `N` | Toggle night mode |
| `A` | Toggle anchor watch |
| `M` | Drop MOB marker |
| `T` | Fit track in viewport |
| `L` | Toggle laylines |
| `D` | Toggle measurement mode |
| `R` | Start/stop race timer |
| `?` | Show the shortcut card |
| `Esc` | Dismiss overlays / exit measure / cancel |

W↑ turns the next waypoint straight up; within 0.1 nm of it the chart keeps the
bearing you came in with. Past a waypoint that is still the next one, the chart
turns to point back at it. Without a waypoint it shows north up.

## Source and issues

[github.com/msallin/ona-plotter](https://github.com/msallin/ona-plotter) · MIT licence
