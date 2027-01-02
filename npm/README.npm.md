# OnaPlotter

A touch-first chartplotter webapp for [Signal K](https://signalk.org/).
One app for a helm touchscreen with keyboard and mouse, a tablet in the
cockpit, or a phone in a jacket pocket: same data, responsive layout,
large tap targets.

## Features

- **Charts**: raster charts from your Signal K server, OpenStreetMap (raster
  or vector base map), OpenSeaMap seamarks and rain radar.
- **AIS and collision alarms** based on CPA/TCPA with COLREGS crossing
  classification ([how it works](https://msallin.github.io/ona-plotter/collision-detection.html)).
- **Anchor watch** with drag and tide-aware grounding alarms.
- **MOB** in one tap, and an alarm when an AIS SART, MOB or EPIRB beacon
  appears.
- **Routes, waypoints, notes and regions** as standard Signal K resources,
  with GPX import and export.
- **Weather** forecasts at any position and along the active route, and the
  forecast wind on the chart up to 48 hours ahead.
- **Tidal currents** on the chart with their set and drift, for the same hours.
- **Radar overlay** and radar targets from Mayara.
- **Instruments**, **alarms** and **night modes**.

The [documentation](https://msallin.github.io/ona-plotter/#features) has
the full list.

## Install

Install **OnaPlotter** from the App Store in the Signal K server admin UI,
or from the server's directory:

```sh
npm install signalk-onaplotter
```

Restart the server and open `http://<your-server>:3000/signalk-onaplotter/`.
It also appears under *Webapps* in the admin UI.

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

## Links

- Documentation: https://msallin.github.io/ona-plotter/
- Source and issues: https://github.com/msallin/ona-plotter

## Licence

MIT
