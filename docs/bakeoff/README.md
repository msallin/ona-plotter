---
title: Map engine bake-off
---

# Map engine bake-off: how to run the bench

The bake-off measures the chart engines on the same scene, on the same
devices, with the same code: Engine A (the C# engine with a WebGL2
renderer) against the Leaflet baseline (plan section 3.2,
`plans/map-engine-plan.md`). Every run is one page load of one URL and
produces one `ona-bench/1` JSON file (schema in
`OnaPlotter/Services/Bench/BenchResult.cs`). The results land in this
folder; `decision.md` reads them.

## What a run does

The runner (`Services/Bench/BenchRunner.cs`) is engine-neutral: it
drives the map only through `IBenchApi`, `IMapTestApi`,
`IMapEngineHealth` and `wwwroot/js/bench.js`, which reads and moves the
map only through `window.__onaMap`.

1. Waits for the engine's first frame and takes the **cold start**:
   navigation start to the first frame with no tile in flight. Only a
   page loaded at the bench URL itself has one (a run reached by an
   in-app link would count the whole session, so it reads null).
2. Puts the scene on: the two grid charts (`ona-grid`,
   `ona-grid-overlay`, z12-16) above OSM and OpenSeaMap, a 5000-point
   speed-coloured track, 200 seeded icons with labels, north-up. Waits
   for its tiles.
3. Runs the mode:
   - **loop**: 60 s of the scripted camera loop (pan 400 px / 2 s, zoom
     13 -> 16 -> 13 / 4 s, turn 0 -> 360 / 6 s), replayed in JS from a
     packed camera table with no C# call per frame, the icons re-pushed
     at 1 Hz. Frame times, Long Animation Frames (Chromium) and Event
     Timing are sampled; the first 5 s are warm-up. Then the **zoom
     jump** (13 -> 16 onto tiles the loop never loaded) and the
     **input-to-photon** probe: 20 synthetic pans and 20 pinches with
     the loop stopped, each timed to the frame after the one that drew
     it.
   - **soak**: the loop for 30 minutes, memory sampled at minutes 1, 5,
     10, 15, 20, 25 and 30.
   - **ctxloss**: 20 forced GPU context losses (`WEBGL_lose_context`),
     each timed from the loss to the engine's `ContextLost` (the
     fallback) and from the restore to the first full frame. Leaflet has
     no GPU context: the run records `contextLossApplicable: false`.
4. Alarm evaluation latency (`AlarmEvaluationDriver` in bench mode),
   radar painting, console errors and memory cover the measured part.
5. Shows the results card: the headline numbers, a box per memory sample
   for the process memory you read off the device (below), and **Share /
   copy**, **Download** and **Post to server**.

Leave the screen alone while a run measures: a touch is input the run
did not ask for. (Event Timing, `eventTiming`, only ever sees real
input, so it stays empty on an unattended run.)

**Caches.** The zoom jump goes to tiles the loop never loaded, but only
the first loop run of a device finds them uncached: runs 2 and 3, and an
engine measured after another on the same device, get them from the
service worker's tile cache or the HTTP cache. The table therefore takes
the zoom jump from run 1, and on a device measuring both engines the
second engine's run 1 should follow a cleared tile cache (Safari:
Settings -> Apps -> Safari -> Advanced -> Website Data; Chromium: Site
settings -> Delete data). The OSM and OpenSeaMap base layers come from
the internet, so those rows carry the link's variance; the grid charts
come from the bench stack. A run touches a few hundred OSM tiles, well
inside the OSM tile usage policy for a manual test.

## The URLs

Relative to the app, e.g. `http://<server>:3000/signalk-onaplotter/`.
Settings -> Advanced -> **Bake-off bench** lists exactly these as links
for the device name you type there (remembered), one tap each, so an
installed app without an address bar can start them.

| Run | URL |
|---|---|
| History loop, run 1..3 | `history?bench=loop&device=<device>&run=<n>&mapEngine=<engine>` |
| Chart page loop, run 1..3 (Leaflet rotation baseline) | `map?bench=loop&device=<device>&run=<n>&mapEngine=leaflet` |
| History soak, 30 min | `history?bench=soak&device=<device>&run=1&mapEngine=<engine>` |
| History context loss | `history?bench=ctxloss&device=<device>&run=1&mapEngine=<engine>` |

`<engine>` is `leaflet` or `gl`; the parameter picks the engine for that
page load only and never changes the saved choice. `<device>` is
`desktop`, `helm-ipad`, `pi4`, ...

**Why the chart page for Leaflet's rotation rows.** The History map is
north-up only on Leaflet (`SetBearing` is a no-op there), so its History
rows are north-up and Leaflet's turning rows come from the chart page,
which turns the map the way course-up does. The chart page stays the live
page: own boat, its charts as the helm has them (the result's `charts` is
null there), and on the bench stack its 200 live AIS targets beside the
200 bench icons. It also keeps the course-up oversize on for the whole run (a turning
chart's container is larger than the viewport the result records). Its
rows are therefore a heavier page than History's;
read them as "Leaflet turning the live chart", not as History plus
rotation. Engine A turns the History map itself, so it takes no chart
page runs.

## Results

Files are named `<engine>-<device>-<date>-<page>-<mode>-r<run>.json`
(`BenchResultFile`), the same name the card downloads. To get a run off
a device:

- **Share / copy**: the iPad's share sheet (AirDrop to the Mac, Notes,
  Mail); copies to the clipboard where there is no share sheet.
- **Download**: the file, under the name above.
- **Post to server**: stores the result on the Signal K server under the
  signed-in user (sign in under Settings first). Collect every posted
  run from a desk:

  ```sh
  TOKEN=$(curl -s -X POST -H 'Content-Type: application/json' \
      -d '{"username":"admin","password":"admin"}' http://<server>:3000/signalk/v1/auth/login | jq -r .token)
  curl -s -H "Authorization: Bearer $TOKEN" \
      http://<server>:3000/signalk/v1/applicationData/user/onaplotter-bench/1.0 > posted.json
  ```

  `posted.json` holds one key per run (the file name without `.json`);
  `jq -r 'to_entries[] | .key' posted.json` lists them and
  `jq '.["<key>"]' posted.json > <key>.json` writes one out.

Commit the files here unchanged. A run whose card says **TRUNCATED** or
**Previous run did not finish** is kept but not compared.

`node scripts/bench-table.mjs docs/bakeoff` prints the files as the
table `decision.md` quotes (best of the loop runs per device, the zoom
jump of run 1, the soak's growth, the worst context-loss cycle), and
`node scripts/publish-size.mjs deploy/publish/wwwroot <master>/wwwroot`
the publish size row (what a cold client downloads, brotli) against a
master build.

## Desktop baseline (Docker)

Chromium runs in the Playwright image, against the bench stack and the
staged Release bundle, so the desktop rows need no browser on the host.
Release builds AOT-compile and need the `wasm-tools` workload.

```sh
# 1. Bench stack: SignalK, 200 AIS targets, fake radar in standby, grid charts.
scripts/dev-sk.sh bench
scripts/dev-sk-plugins.sh                  # charts plugin + grid charts (and the other test plugins)

# 2. Release bundle, staged as the SignalK webapp.
rm -rf OnaPlotter/obj/Release OnaPlotter/bin/Release deploy/publish
dotnet publish OnaPlotter/OnaPlotter.csproj -c Release -o deploy/publish
pwsh ./deploy/stage-only.ps1
docker compose -f docker/docker-compose.dev.yml -f docker/docker-compose.bench.yml \
               -f docker/docker-compose.testing.yml up -d

# 3. The runs (loop x3 and ctxloss on History and the chart page), then the soak.
scripts/bench-docker.sh
BENCH_PAGES=history BENCH_MODES=soak scripts/bench-docker.sh
```

`scripts/bench-docker.sh` runs `OnaPlotter.UiTests/bench-baseline.spec.js`
(knobs in its header: `BASE_URL`, `BENCH_ENGINE`, `BENCH_PAGES`,
`BENCH_MODES`, `BENCH_RUNS`, `BENCH_DEVICE`, `BENCH_VIEWPORT`, default
1920 x 1080) and writes the files here. Each run is a fresh browser
context, so its service worker is cold unless the run itself installed
it; `swState` says which.

Headless Chromium draws with SwiftShader (software GL) on the CPU, so the
desktop rows are a reference for the same machine and day, not for a
desktop with a GPU. Desktop memory is Chromium's JS heap (`jsHeapBytes`;
`uaSpecificBytes` needs a cross-origin isolated page, which the app is
not).

## Helm iPad

Same day, same build as the other devices; the iPad on the boat LAN
pointed at the staged bundle (`http://<server>:3000/signalk-onaplotter/`),
installed as a home-screen app.

1. Settings -> Display & Brightness -> Auto-Lock: **Never** for the day
   (a locked screen stops the frames and the soak with them). Charger on.
2. Open the installed app, Settings -> Advanced -> Bake-off bench, type
   `helm-ipad`.
3. For a **SW cold** cold start, first clear the site's data (Settings ->
   Apps -> Safari -> Advanced -> Website Data, delete the server) and load
   the app once in Safari; for SW warm (the normal case), nothing to do.
4. Tap each link in turn; after each run tap **Post to server** (or Share
   it to the Mac), then go back to Settings for the next.
   - Leaflet: History loop 1-3, chart page loop 1-3, History soak,
     History context loss (it records "not applicable").
   - Engine A, once its History slice is in the build: the same list
     under "WebGL (Ona engine)".
5. **Memory for the soak** (the card's process-memory boxes): on a Mac,
   Safari -> Settings -> Advanced -> "Show features for web developers";
   on the iPad, Settings -> Apps -> Safari -> Advanced -> Web Inspector on.
   Connect the iPad by cable, start the soak, then on the Mac Safari ->
   Develop -> <iPad> -> the Ona page -> Timelines, record with the
   **Memory** timeline on. At minutes 1, 5, 15 and 30 of the run (the
   card's minutes) read the total footprint, and when the run finishes
   type each in MB into the box for that minute (a comma decimal is
   fine), then Post or Share. An empty box stays null.
6. If the app reloads by itself during the soak (iOS killed the page),
   the next run's card says **Previous run did not finish**: that is the
   soak row's "jetsam reload" and fails it. Post that next run too.

On the iPad the input probe makes its fingers through WebKit's legacy
touch factories where `new Touch()` is missing (`inputDispatch:
"legacy"`). A Leaflet run whose pan and pinch are all timeouts with
`inputDispatch: "pointer-only"` means this WebKit builds no synthetic
touch at all; the row is then not measured on that device, not failed.

## Raspberry Pi

Chromium in kiosk mode pointed at the staged bundle, the same build.

1. Open Settings -> Advanced -> Bake-off bench, type `pi4`, tap each link
   as on the iPad. (Or open the URLs from the table with
   `chromium-browser --kiosk '<url>'`.)
2. **Memory for the soak**: at minutes 1, 5, 15 and 30 read the page's
   renderer process, either `chrome://memory-internals` in a second
   window (the renderer of the Ona tab, "Private" footprint), or from a
   shell:

   ```sh
   ps -o pid,rss,args -C chromium-browser | grep -- '--type=renderer'   # RSS in KiB
   ```

   Divide KiB by 1024 for MB and type it into the card's box for that
   minute. The card also records Chromium's JS heap by itself.
3. Post or download each result.

## For an engine implementer

The runner needs, from the engine's live map:

- `window.__onaMap.cameraInto(out)`, `setCamera(lat, lon, zoom,
  bearingDeg)` and `endCamera()` (contract in
  `wwwroot/js/mapTestHandle.js`). `setCamera` is one step of a gesture:
  unanimated, unsnapped, called once per frame by the loop, allocating
  nothing beyond the engine's own camera write, and running none of the
  end-of-move work (bounds reports, settle, label placement); `endCamera`
  settles once, as a lifted finger does. Leaflet takes the path of its own
  pinch handler for both.
- `benchProviders.js` `setPendingTilesProvider(() => count)` (an engine
  imports it, never `bench.js`, which must load as one copy): tiles the current
  view needs that are not yet drawn in full (not yet requested, in
  flight, decoding, uploading or re-uploading after a context restore,
  fading in), counted from the moment the camera or context changes. It
  is what "full frame" means for the cold start, the zoom jump and the
  context-loss full picture; without it every frame counts as full. Also
  `setTextureBytesProvider` and `setFrameCostProvider`, each released
  with the map (`release*Provider`).
- `IHistoryMapJs.Kind`, `Health` (`FirstFrame`, and `ContextLost` /
  `ContextRestored` for an engine with a GPU context), `TestApi` (a real
  `LoseContextAsync` / `RestoreContextAsync`) and `Bench` (`IBenchApi`).
- The input probe dispatches synthetic `PointerEvent`s (plus touch
  events) on the map element: `setPointerCapture` throws for a pointer
  id the browser never saw, so an engine must tolerate that failure
  rather than drop the gesture.
