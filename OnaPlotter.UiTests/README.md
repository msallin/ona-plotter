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

# Fuzz: 40 random steps on the map page with a seeded PRNG. Re-run a
# specific seed to reproduce a failure:
FUZZ_SEED=12345 npm run test:fuzz

# Point at a locally-running dev build instead of the deployed instance:
BASE_URL=http://localhost:5282 npm test
```

## What's tested

Every spec's header says what it covers and what it needs. The
`e2e` job in `.github/workflows/ci.yml` lists the ones CI runs, on the
dev SignalK stack, whose fake radar runs on the Chromium GL leg; the rest are run
by hand, the bench and chart-tile specs among them because they need a
bigger stack. The main ones:

- **smoke.spec.js**: walks every top-level route, exercises all map control
  buttons, opens/closes the layers panel. Fails if the Blazor error banner
  (`#blazor-error-ui`) ever becomes visible, or the page raises errors.
  The MOB its click raises on the server is cleared after the test, as for
  every spec (`fixtures.js`).
- **fuzz.spec.js**: a seeded-PRNG walk over the chart page: buttons, keys,
  gestures, edits, dialogs and, on Engine A, a lost GPU context. It answers
  every write to the server itself, so none reaches it.
- **dom-hooks.spec.js**: the DOM hook contract below on a live map
  (needs the dev SignalK stack for the own position and AIS targets). On
  a canvas engine it taps the own boat and an AIS target where the engine
  draws them (`screenPointOf`) and expects their popups.
- **background-resume.spec.js** (both engines): the Map page back from the
  background: a dead link and the AIS targets come back, a live link is
  kept, one that never opens is closed, and failed or hung chart tiles are
  drawn; how soon is for the unit tests. On Leaflet in WebKit the chart isn't, which its test expects
  (`test.fail`) until `tileRetry.js` asks in a way WebKit sends a request for.
- **hung-tiles.spec.js** (neither engine, a server of its own): after a
  show and after a reload, tiles load past the service worker's requests
  that hang in a dead link. Chromium only, as it counts on that browser's
  connection limit; CI runs it once, on Leaflet.
- **reload-probe.spec.js** (neither engine, a server of its own):
  `onaReloadWouldFail` says what a reload would do, with and without the
  service worker, its cached page and the server. CI runs it on Leaflet.
- **hazard-notice.spec.js** (both engines): a hazard area whose outline the
  server has wrong is not drawn and a notice names it; a valid one is drawn.
- **charts-gl.spec.js** (`MAP_ENGINE=gl`): chart tiles land on their exact
  pixels, and night mode and the chart filters look as the CSS filters on
  Leaflet do. No SignalK server.
- **night-overlays.spec.js** (both engines): night mode dims the overlay
  charts and the rain radar with the base chart. No SignalK server.
- **popups-gl.spec.js** (`MAP_ENGINE=gl`): a tap on an AIS target and on
  an AtoN opens their popups over them; the popup follows a pan; a tap on
  open chart, a second tap on the mark and Escape close it.
- **radar-gl.spec.js** (`MAP_ENGINE=gl`, `RADAR=1`, the fake radar): the
  echoes sit where they are charted, north-up and head-up; a closed spoke
  link clears or keeps the picture by how it closed, and reopens.
- **radar-resume-gl.spec.js** (`MAP_ENGINE=gl`, `RADAR=1`, the fake radar):
  the page shown again after a moment has the last radar picture, not as
  live, until it is 5 s old; after longer it has none until new spokes.
- **notes-regions-gl.spec.js** (`MAP_ENGINE=gl`): saved regions (a concave
  one, a hazard with its glyph, one over the antimeridian) and a note show
  where the server put them; their popups open from a tap and from the
  Layers panel; the note's tooltip; the new region's circle preview.
- **measure-tool.spec.js** (both engines): the ruler from the menu, the
  button, clicks, drags and touch, read from Leaflet's elements or from the
  canvas (`editScene.js`); its leg from the boat follows it.
- **route-edit.spec.js** (both engines): a saved route and a saved region
  opened from the Layers panel, edited and saved; checks the PUT for the
  edit and for everything the edit must keep. No SignalK server.
- **region-edit.spec.js** (both engines): drawing and editing hazard regions
  when a save is refused, unanswered or overtaken by another client; the
  saved region on the chart and its alarm. No SignalK server.
- **route-save.spec.js** (both engines): the same for saving a route, its
  draft, Save & Go, and one edit starting over another. No SignalK server.
- **route-fit.spec.js** (both engines): a route opened from the Resources
  page is fitted clear of the HUD, on a desktop and on a phone on its side.
  No SignalK server.
- **pin-edit.spec.js** (both engines): creating and editing a waypoint and a
  note, and saving a trip as a route on the History page, when the answer is
  lost or the resource is gone. No SignalK server.
- **ais-gl.spec.js** (`MAP_ENGINE=gl`): every AIS target the server
  reports is drawn where it is, in its ship type's colour.
- **phone-hud.spec.js**, **hud-layout.spec.js**, **layout-matrix.spec.js**:
  the chart page's overlays neither overlap nor leave the map, on phones up
  to the helm. CI runs the last two on Leaflet in Chromium only: no engine
  changes what they look at, and WebKit takes many minutes for them.
- **weather.spec.js** (CI: Chromium on Leaflet): the weather card, the
  Dashboard's forecast, the WEATHER alarm and "Forecast here", with and
  without a provider. No SignalK server.
- **screenshots.spec.js**: not a test. Renders the SignalK App Store
  images into `deploy/screenshots/` at 1280x800. Runs only through
  `npm run screenshots`; the header comment has the dev-stack setup.

Traces, screenshots, and video (in CI only screenshots) are kept for failed runs under
`test-results/`.

## Chart engine

`MAP_ENGINE` picks the chart engine under test (`leaflet` or
`gl`; anything else throws): every `page.goto` then carries
`?mapEngine=<engine>`, the app's one-boot override, which never persists
(`mapEngine.js`). Unset, the app boots the persisted engine, as a helm's
would. CI runs a leg per engine and browser every time.

```sh
MAP_ENGINE=gl BASE_URL=http://localhost:5282/ npm test
```

Specs import `test` and `expect` from `./fixtures.js`, not from
`@playwright/test` (a node test enforces it). A navigation the app makes
itself (a tap on Chart) carries no override. A spec that drives
`leafletInterop.js`, or finds a map feature by its own element, calls
`leafletOnly(why)` and is skipped on the other engines.

## DOM hooks

Specs select the chart through `data-ona-*` attributes, never an
engine's own classes (`leaflet-*`; a node test enforces it), so one spec
runs on every engine. The contract is exactly the attributes and kinds
below; other `data-ona-*` attributes in the app are its own wiring. Each
engine sets them (Leaflet: `wwwroot/js/domHooks.leaflet.js`; Engine A:
`wwwroot/js/gl/glRenderer.js` for the container, `gl/glChrome.js` for
the chrome); the attribute names (`ATTR`) and the kinds are spelt once, in
`wwwroot/js/domHookKinds.js`, and specs build their selectors from it
(`feature(FEATURE.aisTarget)` in `fixtures.js`).

| Attribute | On | Set |
|---|---|---|
| `data-ona-map="<engine>"` | the map container | once the map and its input handlers (tap, right-click, long-press) are attached; removed with the map. The value is the engine that booted, spelt as `?mapEngine=` spells it |
| `data-ona-attribution` | the element showing the chart credits | with the map |
| `data-ona-zoom-in`, `data-ona-zoom-out` | the map's zoom buttons | on the History map, its own buttons, with the map; on the chart page, the topbar's (`MainLayout`, outside the map), whenever the topbar shows them |
| `data-ona-feature="<kind>"` | a map feature drawn as its own DOM element | when the element is created |
| `data-ona-popup="<kind>"` | a popup's outer element | when the popup is created |
| `data-map-ready` | the Map and History pages' own map element (`#mapDiv`, `#historyMapDiv`) | `"0"` from the page's first render; `"1"` once the engine drew its first frame (`IMapEngineHealth.FirstFrame`; its input handlers are attached by then) and the page restored its state onto it (the chart: routes, resources, controls, first-run overlays decided; History: the trip loaded and fitted), `MapReadyHook`. A page without a map, and the History map hidden behind its table, have none. `waitForMapReady` waits for the layout, then, on a page with the attribute, for `"1"` |
| `data-map-engine="<engine>"` | the same element | once the page has its map: the engine that booted, spelt as `?mapEngine=` spells it (`ENGINE`) |

`data-ona-feature` is on every feature element that takes taps; the
value names the kind, or is empty for a feature no spec names. A tap
on bare chart is a tap on nothing marked `data-ona-feature`,
`data-ona-popup`, `data-ona-attribution` or `data-ona-zoom-*`.

An engine that draws features on a canvas (GL; Leaflet's canvas
renderer on slow clients) has no element to mark for them: there only
the container, popups and chrome carry hooks. A spec finds such a
feature by its position: `window.__onaMap.screenPointOf(lat, lon)` is
where the engine draws it, and a tap there opens its popup
(`data-ona-popup`; on Engine A `MapPopupHost`, whose box carries
`data-ona-placed` once the engine placed it, and in `data-ona-side` how
it sits: `below` its feature, its `tip-hidden`, empty above it). The
feature checks that find a feature by its own element stay
`leafletOnly`. `fixtures.js` makes the browser a fast client on Leaflet
runs, so lines are elements on any runner; `smoke`, `actions` and `fuzz`
run as a slow client (`leafletCores`), as on a Pi. The route specs share
`routeScene.js`: a mocked route, saved or active, and where each engine
draws its waypoints and legs.

`#mapDiv` is the page's own element (Blazor renders it for every
engine), so specs may measure it. Box-relative taps on the chart
(`weather`, `actions`, `route-wp-next`) assume the chart is north-up,
as it is at boot.

Feature kinds:

| Kind | Feature |
|---|---|
| `own-boat` | the own-boat marker |
| `ais-target` | an AIS target's marker (its name label sits inside) |
| `route-hit` | a saved route's wide invisible tap line |
| `active-route-leg` | a drawn leg of the active route (passed or ahead) |
| `active-route-hit` | the active route's wide invisible tap line |
| `active-route-wp-hit` | the invisible tap disc over an active-route waypoint other than the next |
| `anchor-ring` | the anchor alarm ring |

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

Adding a kind: add it to `domHookKinds.js` and to the table here (a node
test compares the two), name it on every engine (on Leaflet through
`onaFeature` / `onaPopup` in the layer's options; chrome in `markMap`),
and pin it in that layer's node test (`activeRouteLayer.test.js`,
`anchorLayer.test.js`, `__tests__/domHookKinds.test.mjs`; the own boat in
`dom-hooks.spec.js`).

Camera reads and moves go through `window.__onaMap`
(`wwwroot/js/mapTestHandle.js`, which spells out the contract), never an
engine's own map object: `cameraInto(out)`, `panBy(dx, dy)`,
`setView(lat, lon, zoom)`, `screenPointOf(lat, lon)` (client px) on
every engine, `loseContext()` / `restoreContext()` on Engine A. Moves
add up (each starts from the engine's camera); one is drawn on the
engine's next frame, so read it back with `expect.poll`. On the chart
page the boat pulls a following view back: tap Follow to Free first.

## Adding a test

Keep selectors stable: if a fuzz test hits a previously unsafe click path,
reproduce it locally with the logged `FUZZ_SEED`, fix the underlying crash
in C#/JS, then add the specific sequence as a new named test in
`smoke.spec.js` so it becomes a regression case.
