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
# Smoke: every page loads, every control button clicks, no crash banner.
npm run test:smoke

# Fuzz: 200 random steps on the map page, on demand only (without FUZZ_CLICKS
# it skips). The log names the seed; add it to replay a failure:
FUZZ_CLICKS=200 npm run test:fuzz
FUZZ_CLICKS=200 FUZZ_SEED=12345 npm run test:fuzz

# Point at a locally-running dev build instead of the deployed instance:
BASE_URL=http://localhost:5282 npm test
```

## What's tested

Every spec's header says what it covers and what it needs: the dev SignalK
stack (`scripts/dev-sk.sh`), the fake radar as well (`RADAR=1`), or no server
at all. The `e2e` job in `.github/workflows/ci.yml` lists the specs CI runs,
the slowest in Chromium only; a node test fails for a spec it does not list.
`fuzz.spec.js` runs on demand, with `FUZZ_CLICKS` set. `screenshots.spec.js` is
no test: `npm run screenshots` renders the SignalK App Store images with it.

Specs import `test` and `expect` from `./fixtures.js`, not from
`@playwright/test` (a node test enforces it). That `test` fails every test
whose page showed Blazor's error bar, threw, or logged or relayed an error
(`pageErrors.js` lists the noise it passes over). A test that provokes errors
allows those, `pageErrors.allow(/status of 500/)`; the error bar fails it all
the same. After each test the alarms and MOB waypoints its page raised come off
the server. Alarms from elsewhere (raised by hand, by another plotter) stay, so
a spec that reads only its own stubbed data keeps the server out with
`stubEmptyServer`.

Traces, screenshots, and video (in CI only screenshots) are kept for failed
runs under `test-results/`.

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
it. Box-relative taps on the chart (`weather`, `actions`, `route-wp-next`)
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
