# SignalK delta fixtures

`*.jsonl` files in this folder are raw captures from a live SignalK
WebSocket (`subscribe=all`), one envelope per line. Replay them
through `SignalkClient.ProcessMessage` to drive a test against
real-world data without standing up a fake server.

## Capture more

```bash
node capture-sk.mjs \
    wss://openplotter.local/signalk/v1/stream \
    ./capture-{whatever}.jsonl 120
```

Args:

1. WebSocket URL (default `wss://openplotter.local/signalk/v1/stream`)
2. Output file path (default `./capture-{ISO}.jsonl`)
3. Duration seconds (default `120`)

Node 22+ has `WebSocket` built-in; nothing to `npm install`. TLS cert
verification is relaxed because openplotter.local typically uses a
self-signed cert.

## What's here

- `mvt/`: real vector tiles, with a README of their own for the source and
  the licence.

- `capture-sk.mjs` — the capture utility above
- `sk2.31-collision-alerts-and-derived-data.jsonl`,
  `sk2.31-derived-data-only.jsonl` — 25 s from signalk-server 2.31.0 with
  notification management on, SK Derived Data 1.48.0 (CPA calculation and
  notifications on) and Collision Alerts 0.10.1 (enabled / disabled), one
  AIS target closing head-on. Ona's subscription shape
  (`vessels.*` `navigation.closestApproach`, `vessels.self`
  `notifications.*` and `navigation.collisionAlerts.paused`). Pin which
  `$source` each publisher stamps (`DerivedDataCaptureReplayTests`);
  copied to the test output.
