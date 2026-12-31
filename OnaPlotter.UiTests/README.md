# OnaPlotter UI Tests

Playwright smoke + fuzz tests. Runs against a live deployment by default
(the SignalK webapp at `https://openplotter.local`), override with
`BASE_URL=http://localhost:5282`.

## One-time setup

```sh
cd OnaPlotter.UiTests
npm install
npm run install:deps    # downloads chromium and webkit; WebKit also needs
                        # `npx playwright install-deps webkit` (root)
```

## Run

```sh
# Smoke: every page shows the boat, every button of the bar works, no crash banner.
npm run test:smoke

# Fuzz: 200 random steps on the map page, on demand only (without FUZZ_CLICKS
# it skips). The log names the seed; add it to replay a failure:
FUZZ_CLICKS=200 npm run test:fuzz
FUZZ_CLICKS=200 FUZZ_SEED=12345 npm run test:fuzz

# Point at a locally-running dev build instead of the deployed instance:
BASE_URL=http://localhost:5282 npm test
```

## What's tested

Every spec's header says what it covers. Most need the app alone; those that
look at the dev SignalK stack (`scripts/dev-sk.sh`) say so with `server`
(below); the radar's need `RADAR=1` as well. `installed.spec.js` needs the
staged npm package on that stack (`INSTALLED=1`, its header has the command).
The `e2e` jobs in `.github/workflows/ci.yml` list the specs CI runs; a node test
fails for a spec they do not list. Only the leg of the `LIVE` specs, in
Chromium, has the SignalK stack. A shard is made of tests, not of files, so tests
that need their order say `mode: 'serial'`.

WebKit stands for the iPad, a main device on board, so a new test runs there too.
It says `chromiumOnly` (`fixtures.js`) and why when WebKit cannot do what it
needs, another test proves the same there, or it looks at the real server, which
CI gives Chromium alone.

`fuzz.spec.js` runs on demand, with `FUZZ_CLICKS` set. `screenshots.spec.js` is
no test: `npm run screenshots` renders the SignalK App Store images with it.
`boot.spec.js` starts a staged package without a server (`npm run test:boot`);
CI and the release run it before the package goes out. `in-image.sh` runs any
of this in Playwright's own image, as CI does, with no browser installed.

Specs import `test` and `expect` from `./fixtures.js`, not from
`@playwright/test` (a node test enforces it). That `test` fails every test
whose page showed Blazor's error bar, threw, or logged or relayed an error
(`pageErrors.js` lists the noise it passes over). A test that provokes errors
allows those, `pageErrors.allow(/status of 500/)`; the error bar fails it all
the same.

`global-setup.js` signs in at `SK_URL` when `SK_USER` and `SK_PASSWORD` are
set, for the specs in `live` and `write`. Service workers are off: a spec about
the worker says `test.use({ serviceWorkers: 'allow' })`.

Traces, screenshots, and video (in CI only screenshots) are kept for failed
runs under `test-results/`.

## The server of a test

The option `server` of `fixtures.js` says what a test sees of the SignalK
server, on every tab of its browser context (`serverModes.js`). So no test sees
what another one did.

| `server` | The page gets | For |
|---|---|---|
| `quiet` (default) | an empty server that takes every write and keeps none, a silent stream, a signed-in session. No server is needed | all but the two below |
| `live` | the vessels, AtoNs, radars and stream of the real server. Its resources, notifications and course are empty, and every write but the radar's is answered in the test | what must look at the fake scene |
| `write` | the real server. What the test changed of the alarms, resources and course is put back after it, also when it failed. It runs against the dev stack only (the server calls its boat "OnaPlotter Dev") and skips on any other | what only a real server proves |

In every mode OpenStreetMap and OpenSeaMap are one flat tile and every other
address on the internet is refused.

Data in `quiet` comes from the spec, which registers its stubs before
`page.goto`; a `page.route` or `page.routeWebSocket` wins over the mode, and
`route.fallback()` in it hands the request back to the mode (`route.continue()`
sends it to the real server). `helpers.js` has the usual ones: `stubSelfDelta`
and `controllableStream` for the own boat, `serveResources`, `openChartWith` for
charts and regions, `mockWeather`, `mockCurrents`, `mockActiveRoute`;
`routeScene.js` serves a route.

In `write` the fixture `serverApi` reads and writes the server's REST API. A
browser context the test opens itself is closed by the test.

A spec with a `live` or `write` test belongs to `LIVE` in `ci.yml`, and those
tests to Chromium. A node test (`scripts/__tests__/uiTests.test.mjs`) checks the
list, and names the two specs that may say `write`.

## DOM hooks

Specs select the chart through `data-ona-*` attributes, never a class of it.
The contract is exactly the attributes and kinds below; other `data-ona-*`
attributes in the app are its own wiring. `wwwroot/js/gl/glRenderer.js` sets
them on the container, `gl/glChrome.js` on the chrome, `MapPopupHost` on the
popups; the attribute names (`ATTR`) and the kinds are spelt once, in
`wwwroot/js/domHookKinds.js`, and specs build their selectors from it
(`popup(POPUP.ais)` in `fixtures.js`).

| Attribute | On | Set |
|---|---|---|
| `data-ona-map` | the map container | once the map and its input handlers (tap, right-click, long-press) are attached; removed with the map |
| `data-ona-attribution` | the element showing the chart credits | with the map |
| `data-ona-zoom-in`, `data-ona-zoom-out` | the map's zoom buttons | on the History map, its own buttons, with the map; on the chart page, the topbar's (`MainLayout`, outside the map), whenever the topbar shows them |
| `data-ona-popup="<kind>"` | a popup's outer element | when the popup is created |
| `data-map-ready` | the Map and History pages' own map element (`#mapDiv`, `#historyMapDiv`) | `"0"` from the page's first render; `"1"` once the chart drew its first frame (`IMapEngineHealth.FirstFrame`; its input handlers are attached by then) and the page restored its state onto it (the chart: routes, resources, controls, first-run overlays decided; History: the trip loaded and fitted), `MapReadyHook`. A page without a map, and the History map hidden behind its table, have none. `waitForMapReady` waits for the layout, then, on a page with the attribute, for `"1"` |

A map feature is drawn on the canvas and has no element. A spec finds it by
its position: `window.__onaMap.screenPointOf(lat, lon)` is where the chart
draws it, and a tap there opens its popup (`data-ona-popup`), whose box
carries `data-ona-placed` once the chart placed it, and in `data-ona-side`
how it sits: `below` its feature, its `tip-hidden`, empty above it. The route
specs share `routeScene.js`: a mocked route, saved or active, and where the
chart draws its waypoints and legs.

`#mapDiv` is the page's own element (Blazor renders it), so specs may measure
it. Box-relative taps on the chart (`weather`, `route-wp-next`)
assume the chart is north-up, as it is at boot.

Popup kinds:

| Kind | Popup |
|---|---|
| `own-boat` | the own boat |
| `ais` | an AIS target |
| `route` | a saved or the active route |
| `waypoint` | a waypoint, cleared MOBs included |
| `mob` | an active MOB |
| `note` | a note |
| `region` | a region |
| `aton` | an AtoN |
| `marine-poi` | a marine POI |
| `chart-mark` | a mark of an electronic chart |

Adding a kind: add it to `domHookKinds.js` and to the table here (a node test
compares the two), name it in `MapPopupHost.razor.cs`, and pin it in
`MapPopupHostTests`.

Camera reads and moves go through `window.__onaMap`
(`wwwroot/js/mapTestHandle.js`, which spells out the contract):
`cameraInto(out)`, `panBy(dx, dy)`, `setView(lat, lon, zoom)`,
`screenPointOf(lat, lon)` (client px), `loseContext()` / `restoreContext()`.
Moves add up (each starts from the chart's camera); one is drawn on the next
frame, so read it back with `expect.poll`. On the chart page the boat pulls a
following view back: tap Follow to Free first.

## Adding a test

Keep selectors stable: if a fuzz test hits a previously unsafe click path,
reproduce it locally with the logged `FUZZ_SEED`, fix the underlying crash
in C#/JS, then add the specific sequence as a new named test in
`smoke.spec.js` so it becomes a regression case.
