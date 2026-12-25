# OnaPlotter

A touch-first chartplotter for sailors on a [SignalK](https://signalk.org/)
boat. One app for a 21" helm touchscreen with keyboard and mouse, an iPad in the cockpit, or a phone
in a jacket pocket - same data, responsive layout, WCAG-sized tap targets.

Built on Blazor WebAssembly, a WebGL2 chart engine of its own and the
SignalK stream. Deploys as a SignalK webapp on a Pi, or runs standalone from
any browser.

## Highlights

- **Standard SignalK interop.** Routes, waypoints, notes, and regions
  round-trip through `/resources/*` using the documented SignalK
  resource shape so peer SignalK clients see them too.
- **Real collision detection.** CPA / TCPA projection with COLREGS crossing
  classification, not a proximity beeper. Judges crossings ahead apart
  from boats passing astern, harbour limits for slow and moored traffic
  and at anchor, hysteresis against flicker, per-target snooze, pulsing
  danger ring, red/amber crossing lines.
  ([deep dive](docs/collision-detection.md))
- **Plugin-aware, not plugin-locked.** Tide, buddy list, anchor alarm,
  radar - each lights up its own UI when the matching SignalK plugin
  is installed; missing plugins surface a clear "plugin vX.Y+ required"
  toast.
- **Touch-first.** Long-press context menu, bottom-sheet panels on phones,
  44 px minimum tap targets, full keyboard parity, branded boot screen.

## Features

### Map

- **Four-corner HUD.** SOG/COG/position, wind (AWA + TWA, direction
  arrows, Beaufort), depth + tide countdown, heading compass. Tap a
  corner to expand (DMS, VMG, XTE, drift, tidal current, autopilot).
- **Own-vessel track**, history-plugin integration, speed-coloured.
- **AIS targets** with COG vector, 60 s fading trail, ship-type colour. Tap a vessel for
  SOG/COG/HDG/bearing/distance/CPA + MarineTraffic / VesselFinder
  deep-links.
- **CPA danger pulse.** Red ring + crossing lines for targets in the
  danger band; two-line vessel + CPA/TCPA label.
- **Anchor watch** via [signalk-anchoralarm-plugin](https://github.com/sbender9/signalk-anchoralarm-plugin). Two-step drop + set-radius with on-map preview as you pick
  the chip. Dropped without a radius, the Anchor button reads "Not armed",
  the chart pin is labelled "Radius not set" and an amber HUD card says the
  alarm is not active (tap it to set the radius). The
  Set-radius panel reopens when the Map page opens. The ANCHOR NOT ARMED
  alarm sounds after 5 min (adjustable) until the radius is set.
- **Tide-aware grounding alarm** at anchor when a tide plugin is feeding
  ([signalk-tides](https://github.com/openwatersio/signalk-tides)
  recommended). It plans for the lowest low water in the next 24 h
  (adjustable), so a night spanning two unequal lows is judged by the
  lower one; that needs the plugin's `tides` resource, otherwise only the
  next low is checked.
- **MOB** - one-tap drop with a pulsing red bullseye; non-snoozeable.
  Same treatment for SART / EPIRB.
- **Route + waypoint editing.** Tap-to-add, drag-to-move with dashed
  ghost + live Δ-distance, numbered waypoint list. Reverse,
  save-as-copy, GPX import/export (decimal-comma coordinates accepted;
  route point names, e.g. PredictWind forecasts, kept as waypoint
  descriptions shown in the waypoint tooltips and the edit list; GPX and
  GeoJSON exports carry the point names and descriptions).
- **Active route re-routing.** Tap a waypoint of the active route to
  make it the next one (confirmed), or long-press / right-click it and
  pick *Make WP N next* (with Undo).
- **Regions.** Circle (radius preset 100 m / 250 m / 500 m / 1 nm /
  2 nm) and polygon (numbered vertices, draggable, area readout in
  m² / ha / km²).
- **Notes** as folded-page pins.
- **Tide card** when `environment.tide.*` is published, with the
  station's distance when the plugin reports it
  (`environment.tide.stationDistance`, signalk-tides); a station more
  than 30 km away is marked as a less reliable prediction.
- **Weather forecast** from the server's Weather API provider plugin
  (see Plugins below): a bottom-right HUD card with the current wind,
  gust and pressure trend that opens to the next 12 h, a Weather
  section on the Dashboard, and **Forecast here** in the chart's
  context menu for any position.
- **Route forecast**: wind, gust and waves at each upcoming waypoint of
  the active route for the time you get there at the current SOG, on
  the waypoint labels, in a Dashboard table and (Big HUD) on the route
  card.
- **Radar overlay** from [Mayara](https://github.com/MarineYachtRadar/mayara-server)
  (needs signalk-server with Radar API 3.4.0+). The sweep is painted
  north-up below routes and the course line, dimmed with the chart in
  night mode, each spoke at the range it carries, with range rings
  that follow it. Status and range arrive
  live on the SignalK stream (`radars.*.controls.*`); the overlay
  opens by itself when the radar transmits (one range of a dual-range
  radar; tick the other in Layers) and clears 5 s after spokes stop.
  It needs a true heading (`navigation.headingTrue`, or
  `headingMagnetic` + `magneticVariation`). The radar card and the
  Layers radar row show **NO DATA** (no usable spokes arriving) or
  **NO HDG** (no true heading, also toasted) when an open overlay
  can't paint. Weak returns show by default;
  Settings can hide those below the radar's medium level (sea
  clutter).
- **Charts**: any tile source SignalK exposes (raster PNG, S-57
  raster, OpenSeaMap), plus OSM base, OpenSeaMap seamarks overlay,
  RainViewer rain radar. Chart overzoom keeps detail past native max
  zoom; quick-pick chips for the top stack.
- **Vector base map** (experimental, off by default; Settings): a
  reference map from OpenStreetMap that stays sharp at every zoom, drawn
  from [OpenFreeMap](https://openfreemap.org/) tiles in place of the OSM
  images. It needs the internet, has no place names yet and is not a
  nautical chart.
- **Tools**: laylines to active waypoint, persistent measurement
  ruler (multi-segment), N↑ / C↑ / H↑ orientation cycle, race timer,
  legend modal.
- **Cruise / Race mode** (Settings): Race adds the race timer and a
  performance card - target boat speed from your polar, optimal TWA.

### Other pages

- **Dashboard** - speed, course, position, depth, wind, tide, polar
  performance at a glance.
- **Gauges** - circular instruments with colour zones, responsive grid.
- **SailSteer** - compass-rose view combining wind, heading, COG,
  laylines, waypoint bearing.
- **Wind Rose** - TWD history with a 15 m / 30 m / 1 h / 3 h window.
- **History** - replay the full track for any window with play / pause
  / step / speed and a scrub bar.
- **Stats** - passage stats (distance, time, max/avg SOG, ...).
- **Paths** - live SignalK path inventory: which paths your boat
  publishes, latest values, source plugin. For diagnosing "why is this
  gauge empty?" without leaving the app.
- **Raw Stream** - live delta viewer with per-path filtering.
- **Settings** - Theme (System / Light / Dark), Night Mode (Soft /
  Amber / Red), sailing mode, alarm thresholds (depth, CPA sailing
  area with alarm and warning limits, wind shift), polar-file upload with live polar
  diagram.

### Alarms

- Stacked banner (up to three), ordered by `(severity, time-to-event,
  priority)` - so SHALLOW at TTI=0 beats pending CPA.
- Snooze 10 min per vessel; snoozed chips show a live countdown.
- Server-side notifications: anything any plugin emits on
  `notifications.*` joins the same banner stack with appropriate
  severity, so plugin alerts don't get lost.
- **Log** button opens the last 20 alarms with dismissal reason.
- Configurable thresholds in Settings; rules: SHALLOW, CPA, WIND SHIFT,
  SART, ANCHOR-TIDE, ANCHOR-DRAG, ANCHOR-NOT-ARMED, DEADMAN, WAYPOINT-APPROACH, WEATHER
  (warnings from the weather provider for the boat's position).

### Connection health

The top-row chip is the single source of truth: **Live** / **Stale** /
**Offline**. WebSocket reconnects with exponential backoff (1 s -> 30 s
cap). If nothing arrives for 5 s while the socket is open, the chip
flips to **Stale** and a soft audio alarm plays; on full disconnect
the alarm repeats every 3 s until recovery.

## Plugins that light up features

Each is probed once and cached. Dependent UI hides when the plugin is
absent.

| Plugin | Lights up |
|---|---|
| [signalk-anchoralarm-plugin](https://github.com/sbender9/signalk-anchoralarm-plugin) v2.0.0+ | Anchor watch, drag detection, incomplete-anchor alarm (while it shows, Ona's own ANCHOR NOT ARMED alarm stays quiet) |
| [signalk-tides](https://github.com/openwatersio/signalk-tides) (recommended) | Tide card in HUD + Dashboard with station distance, anchor-tide grounding alarm over a 24 h look-ahead (offline harmonic predictions, no internet needed; needs a tide station within 100 km of the boat, otherwise it publishes no tide) |
| [signalk-tides-api](https://github.com/joabakk/signalk-tides-api) (alternative, or any `environment.tide.*` publisher) | Same tide card and alarm, without station distance; use it where a national service gives measured levels / surge. The 24 h look-ahead needs its `tides` resource enabled |
| [@signalk/open-meteo-provider](https://github.com/SignalK/openmeteo-provider-plugin) (recommended) | Weather card in the HUD, Dashboard forecast, route waypoint forecast, Forecast here. No API key; needs internet on the server; no weather warnings |
| [signalk-openweather-provider](https://github.com/panaaj/signalk-openweather-provider) | Same forecast (API key needed) plus WEATHER alarms from the national services' warnings |
| [signalk-grib-weather-provider](https://github.com/macjl/signalk-grib-weather-provider) with [Forecast Dataset Provider](https://github.com/macjl/signalk-forecast-dataset-provider) 0.4.0+ | Same forecast offline from downloaded GRIB files: wind, pressure, rain; no waves or warnings |
| [signalk-buddylist](https://github.com/sbender9/signalk-buddylist-plugin) | Buddies section in Layers + star prefix on AIS labels |
| [signalk-parquet](https://github.com/motamman/signalk-parquet) (or another History API provider) | History and Stats pages, server-side track on the map, Wind Rose history |
| [Mayara](https://github.com/MarineYachtRadar/mayara-server) via its [signalk plugin](https://github.com/MarineYachtRadar/mayara-server-signalk-plugin) | Radar overlay with HUD controls and live status (needs a signalk-server with Radar API 3.4.0+, and a true heading for the overlay), radar ARPA targets alongside AIS |
| [signalk-flags](https://github.com/panaaj/signalk-flags) | Country flag in AIS popups |

The weather providers serve the SignalK Weather API (signalk-server 2.10
or later); OnaPlotter asks the server's default provider only.

## Install on a SignalK server

Install **OnaPlotter** from the App Store in the SignalK server admin UI
(npm package [`signalk-onaplotter`](https://www.npmjs.com/package/signalk-onaplotter)).
Documentation: https://msallin.github.io/ona-plotter/

To deploy a local build instead:

```powershell
pwsh ./deploy/deploy.ps1            # publish + scp to pi@openplotter.local
pwsh ./deploy/deploy.ps1 -SkipBuild # reuse the last publish output
```

The script wipes `obj/Release` + `bin/Release` (sidesteps stale-AOT),
patches `<base href>` to the webapp path, and SCPs into
`~/.signalk/node_modules/signalk-onaplotter/` on the target host.
Restart SignalK; OnaPlotter shows up on the Webapps page. Target host
and user live at the top of the script.

Non-PowerShell:

```bash
dotnet publish -c Release OnaPlotter/OnaPlotter.csproj
scp -r OnaPlotter/bin/Release/net11.0/publish/wwwroot/* \
    user@host:~/.signalk/node_modules/signalk-onaplotter/
```

## Keyboard shortcuts (Map page)

| Key   | Action                                   |
|-------|------------------------------------------|
| `F`   | Toggle follow-boat                       |
| `O`   | Cycle orientation (N↑ / C↑ / H↑)         |
| `N`   | Toggle night mode                        |
| `A`   | Toggle anchor watch                      |
| `M`   | Drop MOB marker                          |
| `T`   | Fit track in viewport                    |
| `L`   | Toggle laylines                          |
| `D`   | Toggle measurement (distance) mode       |
| `R`   | Start/stop race timer                    |
| `?`   | Show the shortcut card                   |
| `Esc` | Dismiss overlays / exit measure / cancel |

Double-click the map for a bearing/distance line from own-boat to the
click point. Long-press or right-click for the context menu. Same
actions live on the **Add** button in the bottom control bar.

## Contributing

See [`AGENTS.md`](AGENTS.md) for architecture, design decisions, the
six test surfaces, and SignalK setup for development.

## License

[MIT](LICENSE)
