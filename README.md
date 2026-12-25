# OnaPlotter

A touch-first chartplotter for sailors on a [SignalK](https://signalk.org/)
boat. One app for the helm touchscreen, an iPad in the cockpit, or a phone in
a jacket pocket. It runs as a SignalK webapp or standalone in any browser.

**[Documentation](https://msallin.github.io/ona-plotter/)** ·
**[Try it in the browser](https://msallin.github.io/ona-plotter/#try-it-in-the-browser)**

## Features

- **Charts** from any tile source your SignalK server exposes, plus OSM
  (raster or vector), OpenSeaMap seamarks and rain radar.
- **AIS and collision alarms** based on CPA/TCPA with COLREGS crossing
  classification ([how it works](docs/collision-detection.md)).
- **Anchor watch** with drag and tide-aware grounding alarms.
- **MOB** marker with one tap, and an alarm when a SART, MOB or EPIRB beacon
  appears on AIS.
- **Routes, waypoints, notes and regions**, stored as standard SignalK
  resources so other apps see them too. GPX import and export.
- **Weather** at any position and along the active route.
- **Radar overlay** from Mayara.
- **Instruments**: dashboard, gauges, SailSteer, wind rose, track replay and
  passage stats.
- **Alarms** for depth, CPA, wind shift, anchor, deadman and waypoint approach,
  merged with the server's own notifications.
- **Night modes** (soft, amber, red) and a race mode with timer and polar
  performance.

## Install

Install **OnaPlotter** from the App Store in the SignalK server admin UI
(npm package [`signalk-onaplotter`](https://www.npmjs.com/package/signalk-onaplotter)),
restart the server, and open it from the *Webapps* page.

To deploy a local build instead, see [`deploy/README.md`](deploy/README.md).

## Optional plugins

OnaPlotter works without these; each one adds features when installed. The
[documentation](https://msallin.github.io/ona-plotter/#works-better-with) lists
alternatives and requirements.

| Plugin | Adds |
|---|---|
| [signalk-anchoralarm-plugin](https://github.com/sbender9/signalk-anchoralarm-plugin) v2.0.0+ | Anchor watch |
| [signalk-tides](https://github.com/openwatersio/signalk-tides) | Tides and the grounding alarm at anchor |
| [@signalk/open-meteo-provider](https://github.com/SignalK/openmeteo-provider-plugin) | Weather forecasts |
| [signalk-parquet](https://github.com/motamman/signalk-parquet) | Track history and passage stats |
| [Mayara](https://github.com/MarineYachtRadar/mayara-server-signalk-plugin) | Radar overlay and radar targets |
| [signalk-buddylist-plugin](https://github.com/sbender9/signalk-buddylist-plugin) | Buddy boats |
| [signalk-flags](https://github.com/panaaj/signalk-flags) | Country flags on AIS targets |

## Contributing

See [`AGENTS.md`](AGENTS.md) for the architecture, tests and development setup.

## License

[MIT](LICENSE)
