# OnaPlotter

A touch-first chartplotter for sailors on a [Signal K](https://signalk.org/)
boat. One app for the helm touchscreen, an iPad in the cockpit, or a phone in
a jacket pocket. It runs as a Signal K webapp or standalone in any browser.

**[Documentation](https://msallin.github.io/ona-plotter/)** ·
**[Try it in the browser](https://msallin.github.io/ona-plotter/#try-it-in-the-browser)**

## Features

- **Charts**: raster charts and S-57 vector charts (depth areas, land, buoys,
  beacons, lights, hazards and soundings so far; tap a mark for what the chart
  says of it) from your Signal K server, OpenStreetMap (raster or vector base map),
  OpenSeaMap seamarks and rain radar.
- **Follow mode** with more chart ahead of the boat than astern, clear of
  the cards.
- **AIS and collision alarms** based on CPA/TCPA with COLREGS crossing
  classification ([how it works](docs/collision-detection.md)).
- **Anchor watch** with drag and tide-aware grounding alarms.
- **MOB** in one tap, and an alarm when an AIS SART, MOB or EPIRB beacon
  appears.
- **Routes, waypoints, notes and regions** as standard Signal K resources,
  with GPX import and export. **Share** hands a waypoint, MOB or note to
  another boat as text, which its *Add waypoint* dialog takes when pasted:
  name, description, position, and a line saying which vessel shared it and
  when (also in the GeoJSON export of a waypoint, as `sharedBy` and
  `sharedAt`).
- **Following a route** from any waypoint on and no further than you like,
  with distance, time and arrival at every waypoint.
- **Weather** forecasts at any position and along the active route, and the
  forecast wind on the chart up to 48 hours ahead.
- **Tidal currents** on the chart with their set and drift, for the same hours.
- **Radar overlay** and radar targets from Mayara.
- **Instruments**, **alarms** and **night modes**.
- **Units** as your Signal K server is set to, or a set of your own on each
  device.

The [documentation](https://msallin.github.io/ona-plotter/#features) has
the full list.

## Install

Install **OnaPlotter** from the App Store in the Signal K server admin UI
(npm package [`signalk-onaplotter`](https://www.npmjs.com/package/signalk-onaplotter)),
restart the server, and open it from the *Webapps* page.

## Optional plugins

OnaPlotter works without these; each one adds features when installed. The
[documentation](https://msallin.github.io/ona-plotter/#works-better-with) lists
alternatives and requirements.

| Plugin | Adds |
|---|---|
| [Collision Alerts](https://www.npmjs.com/package/@signalk/collision-alerts) | Collision alarms shared by every plotter aboard |
| [signalk-anchoralarm-plugin](https://github.com/sbender9/signalk-anchoralarm-plugin) v2.0.0+ | Anchor watch |
| [signalk-tides](https://github.com/openwatersio/signalk-tides) | Tides and the grounding alarm at anchor |
| [@signalk/open-meteo-provider](https://github.com/SignalK/openmeteo-provider-plugin) | Weather forecasts |
| [signalk-tidal-currents](https://github.com/marcelrv/signalk-tidal-currents) v0.4.0+ | Tidal current overlay |
| [signalk-parquet](https://github.com/motamman/signalk-parquet) | Track history and passage stats |
| [Mayara](https://github.com/MarineYachtRadar/mayara-server) via its [Signal K plugin](https://github.com/MarineYachtRadar/mayara-server-signalk-plugin) | Radar overlay and radar targets |
| [signalk-buddylist-plugin](https://github.com/sbender9/signalk-buddylist-plugin) | Buddy boats |
| [signalk-flags](https://github.com/panaaj/signalk-flags) | Country flags on AIS targets |

Track history comes from the server's default history provider: with more than
one installed, make the one that holds your trips the default.

## Contributing

See [`AGENTS.md`](AGENTS.md) for the architecture, tests and development setup.

## Licence

[MIT](LICENSE)
