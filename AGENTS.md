# AGENTS.md

Pickup notes for contributors and agents. Architecture, decisions, tests,
SignalK setup.

## Scope

Safety-critical marine chartplotter. Blazor WASM, net11.0, no server-side
Blazor. Runs on iPad / phone / 24" helm touchscreen. Any exception reaching
Blazor's error UI is a user-visible failure on a boat with flaky wifi.
Benchmark UX against dedicated commercial chartplotter hardware.

## Architecture

```
SignalK server  --WS deltas-->  SignalkClient
                                   |  fans out
                                   v
                NavigationData    AisStore    TrackBuffer    ServerNotificationStore
                    |                |             |              |
                    +----------------+-------------+--------------+
                    v
            Pages + Components observe these stores; Services/Map/* are
            controllers that diff store state and push to the map engine
            (Engine/*, C#), which draws through JS interop.

JS (js/gl/*): renderer ONLY. C# resolves classification, colour, CPA,
ETA, geometry, etc. and hands JS buffers to draw.
JS-side decisions (e.g. "is this ship a SART?") are a code smell.
```

**SignalkClient** owns the WebSocket (connect, subscribe, reconnect,
staleness) and hands each frame to `Services/Signalk/SignalkDeltaDispatcher`,
which routes it through per-store handlers (`SelfDeltaHandler`,
`AisDeltaHandler`, `AtonDeltaHandler`, `ServerNotificationDeltaHandler`)
into the stores above. New self paths that aren't plain numbers / bools /
strings get an entry in `SelfDeltaHandler.ExactPaths`; don't subscribe
elsewhere. Services that only observe the connection take `ISignalkClient`.

**Subscription tiers.** Single `SubscriptionTier` table near the top of
`SignalkClient.cs`: `SelfFast`, `SelfFastNotifications`, `SelfSlow`, `Ais`,
`Sar`, `ServerNotifications`, `Atons`, `BaseStations`, ... Each entry: context glob, paths, period, policy
(`ideal` vs `instant`). Adding a path = add it to the matching tier or add a
new tier entry. Don't sprinkle ad-hoc `subscribe` calls; reconnect replays
from the table.

**Connect-time seeding.** Deltas only carry changes, so state settled
before the socket opened (vessel names, self URN, active course, draft)
comes from REST: `SignalkConnectSeeding` starts the
`Signalk*Seeder`s per connect. They fetch through `ResourceHttp` and log
through category loggers from the `ILoggerFactory` `SignalkClient` takes.

**Resource lists.** `ResourceStore` reads each list (routes, waypoints,
notes, regions) once at the start, without waiting for the socket. When a
link connects, a list is read again only if its last read failed or began
before that link's attempt (`ISignalkClient.LinkAttempt`). A read begun
during the attempt is enough: signalk-server answers each subscribe with
its cached deltas, which cover the changes and deletes between the read and
the subscribe. Two gaps are accepted: a proxy that holds the handshake
across a server restart, and data changed without a delta (a file edited on
disk, a provider that says nothing), which shows at the next read.

**Chart restore.** `ChartLayerController` is a declarative
reconciler. Desired state is the helm's choice (the wanted set, saved
as `EnabledChartIds`, and the quick bar) plus the latest chart list;
applied state is the descriptor of each drawn layer (`EnabledCharts` means
"drawn now"). Taps, restores, seeding and list changes only change
desired state, add, remove or rebuild the layers of the ids they
touched, and persist it: a layer is drawn exactly when its chart is
wanted, listed and has tiles (a dropped chart comes off with an info
toast, its choice stays). A layer that throws is logged and toasted once,
and the other charts go on; nothing tries it again but a tap or a list that
changes it. Toasts raised together are one per message naming every chart.
The draw order reaches the chart on one path, after the save, whenever a
layer was added or the saved order ranks the drawn charts differently from
the last push. Settings are only written from
desired state, never from a call's outcome, so no interleaving can save an
outcome over a choice; `ChartLayerControllerFuzzTests` pins that.
Switching on gives a chip and an order slot; only an explicit off
(chip, Layers untick, or the Remove on a "saved, not drawn" Layers row,
`SavedNotDrawn`) removes an id, whatever the chart then does. A chart Ona can't
draw (`SignalkChart.IsRenderable`: vector, style, S-57, WMS, ...) is
refused on a tap or tick with a toast and changes no desired state; a
saved one is skipped quietly and stays saved, so a later descriptor that
can be drawn brings it back. The controller calls only the
layers' `IChartLayers`. The built-ins own `osm` / `openseamap`, and
`osm-vector` while the vector base map is switched on in Settings (`ChartApi` drops server charts that claim a listed
one's id). That map (`VectorBaseMap`, `BuiltInCharts.VectorBase`) is the only
vector chart Ona draws: `SignalkChart.HasVectorStyle` is set in code and never
read from JSON. While it is wanted and has a tile address it is drawn in the
place of the raster `osm`, which would cover it: that one stays saved and comes
back with the vector map off, and a tap on it switches the vector map off. On a
switch the old one stays drawn until the new one has every tile of the view, and
when the new one fails. `OpenFreeMapSource` keeps its tile address, on an `HttpClient`
of its own because the shared one sends the Signal K login along. Never
prune saved ids against a fetched list: `ChartApi` answers a server
that is down, or a charts plugin still scanning its MBTiles (its list
is empty until then, and signalk-server doesn't await a plugin's
start), with the built-ins only, which looks the same as a deleted
chart. The Map page asks for the list as it opens, beside the engine's
start, and draws it once the resources are on the chart; the rest of the
start waits for neither the list nor the buddies.
`ChartCatalog` fetches on start and on each connect edge while
only the built-ins are listed or a saved chart is missing, then retries
after 2, 5, 10, 20 and 30 s while `NeedsRefetch` holds (connected, and a
saved or quick-bar id names a server chart the list lacks), so a boat
without Signal K charts never polls; a chart deleted for good costs
those five retries per connect edge. The schedule restarts on a connect
edge and stops on a disconnect, and an older server answer never
replaces a newer one.

**Services/Map/*** controllers own diff-and-push state for the chart's layers
(`AisLayerController`, `AtonLayerController`, `ActiveRouteController`,
`ServerAnchorController`, `ServerTrackController`, `ChartLayerController`,
...). Pages call into them; controllers decide when the chart needs an
update, so a page render does not redraw it.
`ChartCatalog` owns the Map page's chart list (fetch, connect-edge
re-fetch, bounded retry; the page binds to its `Changed`). Pure rules
sit beside them: `AisVesselPresentation` (name fallbacks, colour roles,
label visibility), `VesselListBuilder` (Layers-panel list, the CPA
band from the same `CpaThreatEvaluator` as `CpaAlarmRule` and the chart),
`LayerLists` (the Layers-panel filter), `RouteShape` (a route's points and
bounds) and `ChartListMerge` (which fetched chart list is kept: never the
built-ins alone over the server's charts).

**AIS delta protocol.** `AisLayerController` pushes `AisUpdatePayload`
(`seq`, `baseSeq`, `vessels`, `removed`). The first push, and any push
after a failure, is a full snapshot (`baseSeq = -1`); later pushes carry
only changed vessels, changed identity fields, trail points appended /
trimmed and removed contexts. `AisScene` refuses a delta whose
`baseSeq` isn't the `seq` it holds, and the controller answers
with a full snapshot on the next tick.

**AIS and radar targets take values in the order they were observed.**
`AisVessel` keeps the instant of position, heading, course, speed, state
and closest approach and refuses an older one (REST snapshot, reconnect
replay, a second receiver's late report), an older null too. A radar
target reported lost stays gone for data no newer than that report
(`AisStore.RemoveContext`). A held instant ahead of the clock blocks
nothing: the client's clock was set back.

**Services/Api/*Api.cs** is one HTTP client per SignalK resource sharing
`ResourceHttp`. Wire-shape contracts are pinned by tests
(`AnchorAlarmApiTests`, `WaypointCourseApiTests`).

**Services/Alarms/*AlarmRule.cs** is rule-per-file, DI-registered,
`IAlarmRule.Check(ctx)` returns 0..N alarms. Manager sorts by
`(severity desc, TTI asc, priority asc)` and surfaces the head. Each
rule and alarm carries an `AlarmRuleId` (stable identity for persisted
disables, Settings toggles, dismiss keys; adding one is a
compiler-guided checklist in `AlarmRuleId.cs`). `AlarmEvaluationDriver`
runs the manager on every delta / server-notification change plus a
timer, so time-based rules (DEADMAN) fire while the socket is down.
`AutoAdvanceService` moves the route on the false -> true edge of the
course provider's `perpendicularPassed` / `arrivalCircleEntered`. The flags
do not name their leg, so it always asks the server first whether it is still
on the leg of the arrival; after a connect, a resume, a gap in the data or a
change of the leg it waits `LiveSettle` before that, for flags of another leg
to be reset. A circle flag counts only if the boat's own position is not far
outside the next waypoint's circle. The APPROACH banner goes by
`NavigationData.LastArrival`, which outlives the move to the next leg, and
stays for 10 s after it. The helm's own moves (`Next WP`,
`Make WP N next`, its undo) go through `RouteLegMoves.MoveLegAsync`, which
always asks. `activeRoute.pointIndex` counts in the direction of travel:
turn a route's stored coordinates with `RouteProgress.InTravelOrder` before
indexing them.
Dependencies are required, not optional; tests pass fakes
(`NoopNotificationsApi`, `NoopPublishedAlarmTracker`).

**Time.** Read the clock through the injected `TimeProvider`, or take
the instant as a parameter (`Format.Eta`); tests use
`FakeTimeProvider`. No `DateTime.UtcNow` / `DateTime.Now` in services.
Three clocks, one per kind of work, never mixed:
1. **Frame time** for everything the map engine's frame drives (gestures,
   the tile frame, the label placer's pass interval, frame stages): the
   `t` from JS `performance.now()` that `GlEngineHost` hands every phase,
   and the `nowMs` every JS reply carries. Taken as a parameter, never
   read from a clock, so tests pass plain numbers. A real tick source
   appears only to measure a budget inside the frame (`LabelPlacer`'s
   `budgetClock`).
2. **`TimeProvider`** for async I/O: timers, retries and backoffs, socket
   watchdogs (`RadarStreamStateMachine`, `WeatherPoller`), tested with
   `FakeTimeProvider`.
3. **UTC** (`TimeProvider.GetUtcNow()`, or a Signal K timestamp) for the
   age of data: staleness, "as of", alarm windows.

**Settings keys.** Every persisted key is declared in `SettingKeys` as
`<name>.vN`. Bump N on a breaking value-format change so a stale value
reads as missing. A renamed key keeps its old spelling as a `Legacy*`
constant plus a `Renamed` row; `KeyValueStoreMigration` moves values on
boot (the new key wins; a storage failure retries next boot).

**JS modules.** `js/gl/glInterop.js` is the engine's one interop entry;
its siblings each do one job (drawing, textures, tiles, input, chrome).
The few modules beside them serve the page: the HUD's measured sizes
(`hudLayout.js`), the relative plot (`relativePlot.js`), keyboard shortcuts,
storage, focus. The canvas fills `#mapDiv` inside the clipping
`.map-viewport` and never turns: course-up and head-up turn the camera
(`MapCamera`), and labels, popups and chrome stay upright. What reads a
place on the chart asks the camera, never the element.

**The map engine.** C# (`OnaPlotter/Engine/`) over a thin WebGL2 renderer
(`wwwroot/js/gl/`). It draws the chart (`/map`) and History. Its current
contract is `docs/engine/contract.md`: reviews check code against it, and a
contract change changes that page in the same commit.
- *Layering.* The engine is a layer below the app: nothing in
  `OnaPlotter.Engine.*` references Services, Components, Models, ASP.NET
  Core or JS interop, except `.Layers`, `.Facades` (the maps the
  pages open and call) and `.Interop` (the browser); `EngineLayeringTests`
  enforces it, with a reasoned allowlist that only shrinks.
  `GlBridge.cs` is browser-only and never referenced from tests, which
  drive `IGlBridge` fakes (`FakeGlBridge`).
- *Composition.* Lanes compose on `GlEngineHost` by registering frame
  stages (`AddStage(FramePhase, IFrameStage)`) and hit and label sources,
  never by editing it. Batches are int `BatchHandle`s; frame code takes
  the frame time `t` (three clocks, above). A slot colour chain (night
  mode, the chart filter) goes through the host's `SetSlotColorMatrix`,
  which redraws, never straight to the bridge.
- *Pages.* `HistoryMap` (History) and `MapSession` (the
  chart) share `MapLifetime`: start once with
  `TileBudget.For(IsSlowClient)` and the test hooks. `MapEngineFactory`
  makes the renderer and GPU context in its create step, within
  `GlLoadTimeout`, and never throws for a browser that can't: the map then
  has no renderer and its start raises `Failed`. So does a start that
  throws, frames that keep failing, and a renderer or a lost context that
  does not come back within `ContextRestoreTimeoutMs` and one restore
  request. On `Failed` the page says so in the map's area
  (`ChartUnavailable`) and goes on without a chart; nothing reloads by
  itself. `Recovered`, after frames really drawn, takes the notice away.
- *Chart features.* The page and its controllers call the feature that
  draws through the session's `Layers` (`MapLayers.cs`: `IViewLayer`,
  `IOwnShipLayer`, ... `IRadarLayer`), read at each call and never kept:
  before the engine starts and after the page leaves it is
  `MapLayers.Silent` (`NoOpLayers`, which do nothing). The layer keeps the
  state, so a lost context needs nothing from the page. A feature implements
  its contract and is one line in `MapSession.Wire` (over
  `MapLayerContext`, whose `Own` hands the layer's teardown to the session).
  Radar is on the
  chart (`Engine/Layers/Radar`, contract §10.5) behind the app's one
  `RadarOverlayHost`: the session attaches its radar layer once wired and
  detaches it when the page leaves; while none is attached starts report
  false and `RadarOverlayManager` retries quietly.
- *Vector tiles* (contract §8.5, §8.6). `Engine/Vector` reads Mapbox vector
  tiles, matches them to a style kept as data (`OsmBaseStyle`: a new layer or
  class is one line there; it looks like a nautical chart, with one water colour
  that claims no depth) and makes triangles and lines of them, in small
  steps; `VectorTiles` (`Engine/Render`) spends a few milliseconds of each
  frame on that and draws the tiles as a `TileLayer` like any other. JS only
  fetches the files and draws the buffers. A tile is uploaded once; pan, zoom
  and rotation move the camera alone.
- *DOM hooks.* `glRenderer.js` sets `data-ona-map` on the map once
  canvas, input and chrome are attached; `glChrome.js` marks the
  attribution, and builds the zoom buttons (`data-ona-zoom-in/out`) only
  when C# first sets their state, which the History map does and the
  chart page (topbar zoom, whose buttons carry the same hooks) never
  does. The chart's popups are Blazor's (`MapPopupHost`, contract §10.6),
  each box `data-ona-popup="<kind>"`, placed by the engine with a CSS
  transform. Names come from `domHookKinds.js` (`ATTR`). The History map sets
  its zoom-button state at mount. Both pages mark their map element
  `data-map-ready` (`"1"` once the engine drew its first frame and the
  page restored its state) through `MapReadyHook`.
- *Tests.* Allocating nothing per steady frame is a design goal, kept
  in the code and in review; tests are functional and don't assert it
  (contract §12).

**The chart is true north.** So is AIS. `MapFrameBuilder` resolves every
own-boat angle that draws or turns something to true
(`FramePos.IconTrueRad`, `CogTrueRad`, `HeadingTrueRad`): a magnetic
value is corrected with `magneticVariation` (`NavigationData.MagneticToTrue`)
and skipped without one, never drawn uncorrected. Head-up turns by the
true heading, course-up by the own COG vector's true angle; a mode
without its angle shows north up with `RotationFallbackChip`, never the
last angle, and an own boat without one is a ring, not an arrow
(`SpriteShape.OwnRing`, never rotated).
`PreferMagnetic*` and the COG readout source change readouts
only (`FramePos.Readout`, labelled with the T / M of the value shown).
`Utilities/Directions` is the one place that converts, compares and
labels true / magnetic: a readout's suffix comes from its
`DirectionReading` (`NavigationData.HeadingReading`,
`CourseOverGroundReading`, `CogSourceResolver.ResolveReading`), never
from the preference flag, and Razor prints it through `DirectionValue`.
Two directions are compared only in one reference
(`Directions.SignedDifference`; null without a variation). Bearings
and courses the app knows in true (BRG, AIS COG / HDG / BRG, vessel
list, anchor bearing, measure tool, MOB line) are printed in the
helm's course reference by `NavigationData.ShownReference`: magnetic
(true minus variation) only when the helm prefers magnetic and a
variation is known, else true, always with T / M. Labels the
engine draws from chart geometry take that reference from the frame
(`BearingRef`); no layer picks one.
Wind direction and current set stay true (`Directions.AsTrue`, T),
forecasts included. `Directions.Text` is table-driven and
allocation-free (`"0°T".."359°M"`); `ShownReference` quantises the
variation to 0.01° so float noise is not a new reference.
Anything heading-up turns by `ChartRotation.HeadUpTrueRad` (chart
head-up, radar, the SailSteer rose); a true-north picture drawn from
the raw COG paths uses `ChartRotation.CourseTrueRad`. The frame's
`FrameRotation` is sent with or without a fix (head-up needs only a
heading); a new north-up cause is a `ChartRotationFallback` value
worded in `RotationFallbackChip`. Own COG against AIS: geometry and
COLREGS take `NavigationData.CourseOverGroundTrueStrict`; only the CPA
alarm band may use the uncorrected magnetic COG
(`CourseOverGroundTrueResolved`, `CourseOverGroundIsApproximate`).
`magneticVariation` beyond ±π is refused (degrees on the wire). The own
track records true (`OwnTrackRecorder`), so GPX `<course>` is true.

**Release bundle.** `dotnet publish -c Release` (needs `npm ci` for
esbuild) minifies JS / CSS, bundles the interop entry (`gl/glInterop.js`)
and its imports into one flat hashed module
(`scripts/bundle-interop.mjs`), writes every
published `_framework/` file and `js/` module into the service worker's
`PUBLISHED_ASSETS` precache list and stamps `CACHE_NAME` from those
contents (`scripts/stamp-cache-name.mjs`; a new bundle or module under
`js/` is precached with no list to edit), deletes the SDK's now-stale `.br` /
`.gz` siblings and regenerates them (`scripts/precompress.mjs`) for
`deploy/index.js` to serve. Debug serves the unbundled modules. The
steps live in `OnaPlotter/OnaPlotter.PublishAssets.targets`, imported by
both `OnaPlotter.csproj` and `OnaPlotter.Server.csproj`: the Docker image
publishes the Server, which never runs the client's Publish target, and
its build fails unless `stamp-cache-name.mjs --verify` accepts the
published worker.

**App Store package.** `deploy/` is the npm package root:
`deploy/package.json` is the published manifest (staging stamps the
version), `index.js` the plugin shim, `screenshots/` the images listed
under `signalk.screenshots`; staging adds the Blazor bundle as
`public/`. The App Store score runs the package's `npm test` from the
tarball and expects the shared SignalK plugin CI
(`.github/workflows/signalk-ci.yml`, `working-directory: deploy`) on
the released commit. Regenerate the screenshots with `npm run
screenshots` in `OnaPlotter.UiTests` (setup in `screenshots.spec.js`).

**CSS tokens.** Stacking uses the `--z-*` tiers in `app.css :root`
(map-layer, hud, quick-bar, controls, popup, topbar, alarm, toast,
modal); safe-area insets come from `--safe-top` / `--safe-bottom` and
the derived `--app-height` / `--content-height` (plus `--safe-left` /
`--safe-right`). No hardcoded z-index or `env(safe-area-inset-*)` in new
rules.

**Layout tiers.** Chart overlays respond to the map's own size through
the `map` size container on `.map-container` (`@container map ...`),
never `vw` / `vh`: compact below 720 px wide or 440 px tall, bottom
corners lift above the bar below 1280 px. Chrome outside the map uses
the compact-device media query `(max-width: 600px), (max-height: 500px)
and (pointer: coarse)`. `pointer: coarse` sizes targets, it never picks a
layout: it matches the iPad and the 24" helm screen alike. The tier list
heads `app.css`; `layout-matrix.spec.js` asserts no overlap, nothing
clipped and 44 px targets across phones, iPads, notebooks and the helm.
A component that must know the tier from code reads the `--map-tier`
token (`compact` or empty, published on the map's children;
`window.mapLayoutTier`), never a breakpoint of its own.

## Design decisions

- **C# over JS.** JS is a thin renderer. Decisions, math, classification
  live in C# with C# tests. JS gets a typed payload and renders it.
- **Plugin-required, not manual fallback.** When a feature depends on a
  SignalK plugin (e.g. signalk-anchoralarm-plugin v2.0.0+), surface a clear
  "plugin vX.Y+ required" toast plus a Paths-page callout and stop. No
  shadow client-side implementation that drifts from server reality.
- **`sealed` by default.** No inheritance hierarchy.
- **Alarm severity is a token, not a colour.** Reference
  `--sev-ok / --sev-warn / --sev-danger` in `app.css :root`. Never hardcode
  red or green.
- **Persistence through `IKeyValueStore`.** No raw `localStorage.*` in JS
  outside `keyValueStore.js`, which is that store's own implementation.
  Keys end in `.v1` so schemas can migrate.
- **`async void` only on Blazor event handlers**, body wrapped in
  `try/catch (ObjectDisposedException)`: page switches tear down the
  SynchronizationContext mid-render. One that does more than render also
  catches and logs `Exception`, since what leaves it ends the runtime and
  the alarms with it. The Map page goes through `HandleOnRenderer`, and
  guards each step on its own (`Attempt`, `AttemptAsync`, the data tick's
  `TickFailureReporter`), as do the map controllers that send several things, which
  report through its `ReportFailure`: one thing the chart cannot draw stops nothing
  else.
- **Calls and dispose on an existing module reference go through the
  quiet helpers.** The `InvokeVoidQuietAsync` / `DisposeQuietlyAsync`
  extensions swallow `JSDisconnectedException` /
  `ObjectDisposedException`, so no hand-written catch for those. A site
  that imports the module and then calls it keeps its own
  `JSDisconnectedException` catch around the import.
- **Zero compiler warnings.** `Directory.Build.props` sets
  `TreatWarningsAsErrors` for every project (NuGet audit warnings
  included), so a warning fails the build. Treat the analyzer as
  authoritative.
- **No history-flavoured comments.** Present-tense rationale only.
  No "was X / now Y", no "from PR #N", no "tech-debt pass dropped Z".
  Git blame carries history; comments carry the *why* of the
  current shape.

## Testing

Six test surfaces, each does one job. Run the appropriate one for the
change you made; CI runs all of them.

### Fast inner loop

Once built, the whole C# suite takes 6 to 14 s on eight cores (longer when
other work fills them), the JS suites 2 to 3 s and lint 2 s. The browser
suites take minutes: run the specs your change touches (section 6). TUnit
runs on Microsoft.Testing.Platform: the test project is an executable,
and `dotnet test --project` passes TUnit's own options straight through.

```bash
dotnet build OnaPlotter.Tests                                  # build once
OnaPlotter.Tests/bin/Debug/net11.0/OnaPlotter.Tests            # full suite, no build check
# One class / one test / a name pattern (/assembly/namespace/class/test):
dotnet test --project OnaPlotter.Tests --treenode-filter "/*/*/MobServiceTests/*"
dotnet test --project OnaPlotter.Tests --treenode-filter "/*/*/MobServiceTests/Late_Sync*"
dotnet test --project OnaPlotter.Tests --treenode-filter "/*/*/*/*Retry*"
# Rebuild + rerun on every save:
dotnet watch test --project OnaPlotter.Tests -- --treenode-filter "/*/*/ToastServiceTests/*"
# Per-test durations (open the .trx, or sort the UnitTestResult durations):
dotnet test --project OnaPlotter.Tests --report-trx --results-directory /tmp/trx
# A test edit compiles in about two thirds of the processor time without analyzers:
dotnet build OnaPlotter.Tests -p:RunAnalyzers=false
```

A build without analyzers says nothing about warnings: finish with a plain
one, which compiles again with them. Switching costs a compile of
everything, so stay on one side while you iterate.

A Debug build avoids work Release keeps: `BuildInfo.BuildUtc` holds the
date only, and assemblies carry no commit and no source link, so neither
the minute nor a commit recompiles the tests. An edit that leaves the
app's signatures alone recompiles the app and not the tests. TUnit finds
the tests by reflection (its source generator is off in the test project),
and writes its HTML report only for `--report-html`.

**Time in tests.** No wall-clock sleeps to "let something happen".
Inject a `TimeProvider` and drive it with `FakeTimeProvider`. For code
that arms a timer on a background task (retry backoffs), use
`TimerAwareFakeTimeProvider` and advance with `AdvanceWhenArmedAsync`:
`Advance` only fires timers that already exist, and "the API call was
recorded" happens before the loop arms its next backoff, so advancing
on that signal can leave the loop parked forever. Await the background
task itself where there is one; poll an observable condition only for
fire-and-forget work, and make every wait throw on a generous real-time
bound (10 s) instead of falling through. A test that still hangs fails by
name after 60 s (assembly-wide TUnit `[Timeout]` in
`TestAssemblySetup.cs`).

**Tests are functional.** They check what the code does, fast and without
duplicates. Don't add tests that assert allocated bytes or wall-clock
budgets: hot paths stay cheap by design and review.

### 1. Unit tests (C#)

`OnaPlotter.Tests/*.cs` (root). Pure logic, services, math, store
classes. TUnit runner.

```bash
dotnet test OnaPlotter.Tests/OnaPlotter.Tests.csproj
```

One file per unit. Equivalence classes + boundaries + a realistic case.
`FakeSettings` is the shared `IAppSettings` stub.
`TestClock.FixedUtcNow` is the shared deterministic time seed
(`2025-01-01T12:00:00Z`); use it instead of `DateTime.UtcNow` when
a test needs a reference instant so the suite stays *Repeatable*
across DST flips and leap seconds.

### 2. Component tests (bUnit)

`OnaPlotter.Tests/Components/*Tests.cs`. Renders Razor components in
isolation (bUnit 2: `BunitContext`, `Render<T>`), exercises DOM +
parameter contracts.

```bash
dotnet test OnaPlotter.Tests/OnaPlotter.Tests.csproj   # same runner
```

For any component whose UX you'd describe in helm-words ("tap chip
previews ring; tap Set commits"), pin the wire contract here. See
`AnchorEditPanelTests`, `HudAnchorCardTests`.

### 3. Fuzz tests (C#)

`OnaPlotter.Tests/**/*FuzzTests.cs`. Property-based: feed a seeded PRNG
of inputs through an invariant, or through a model beside the code. Used
for Cpa, CpaZones, Colregs, RouteProgress, AnchorRadiusHeuristic,
AnchorTideAlarmRule, ChartLayerController, and in the engine.

```bash
dotnet test OnaPlotter.Tests/OnaPlotter.Tests.csproj   # same runner
```

Add when the function under test has algebraic invariants
(commutativity, monotonicity, bounded output range) that a hand-picked
case set wouldn't catch. Seed the PRNG so failures reproduce.
`ChartLayerControllerFuzzTests` and `MobServiceFuzzTests` run 200 seeds
locally and 600 in CI (`ONA_FUZZ_SEEDS`), the chart one each count twice:
plain, and hostile (a chart flipping between vector and raster, the
vector base map coming and going). Tests that drive
single-threaded app code through interleavings (`CoalescingIdQueue`)
run on `SingleThreadedExecutor`
(`[TestExecutor<SingleThreadedExecutor>]`), one logical thread as in the
browser: TUnit's thread pool otherwise runs the extra continuations of a
task several callers await beside the test.

The map engine's fuzzers (`Engine/**/*FuzzTests.cs`) take
`ONA_FUZZ_SEEDS` too and name the seed of a failure, most with the
actions that led to it: `MapSessionFuzzTests` (the whole engine on
`FakeGlBridge`), `GestureFuzzTests`, `ResourceDataFuzzTests` (damaged
regions, routes, marks and tracks), `RadarFrameFuzzTests`,
`EditSessionFuzzTests` and `RouteEditSessionFuzzTests`,
`MapFrameWakeFuzzTests`. Each counts what it reached and fails when a
state it is there for stops coming up. After a change in one of these
areas, hunt with more seeds (a Release build, `ONA_FUZZ_SEEDS=5000`; a
test is stopped after 60 s).

### 4. API contract tests

`OnaPlotter.Tests/*ApiTests.cs`. `ApiTestHelpers.MockClient` captures
URL + method + JSON body for every call. Pin shape so a refactor that
renames an arg or drops a field breaks the test, not the helm trying to
drop anchor at sundown.

### 5. JS unit tests

`OnaPlotter/wwwroot/js/*.test.js` (plus `js/__tests__/*.test.mjs`,
`deploy/*.test.js`, `scripts/__tests__/`). The renderer's modules (`js/gl`),
the page helpers and the service worker. node:test runner. `npm run lint`
covers `OnaPlotter/wwwroot/js`, the service worker, `deploy`, `scripts`,
`docker/fake-radar`, `docker/fake-data` and the Playwright specs in `OnaPlotter.UiTests`.

```bash
node --test OnaPlotter/wwwroot/js/*.test.js OnaPlotter/wwwroot/js/__tests__/*.test.mjs \
  deploy/*.test.js scripts/__tests__/*.test.mjs docker/fake-data/*.test.mjs \
  docker/fake-radar/*.test.mjs
npm run lint
```

JS hosts only renderers + low-level geometry helpers; everything else
is C#. So this surface stays small.

### 6. Smoke + fuzz UI (Playwright)

`OnaPlotter.UiTests/`. End-to-end against a live deployment.

```bash
cd OnaPlotter.UiTests
npm install && npm run install:deps     # one-time
BASE_URL=http://localhost:5282 npm run test:smoke   # walks every route
BASE_URL=http://localhost:5282 npx playwright test route-edit pin-edit --project=chromium
FUZZ_CLICKS=200 npm run test:fuzz                   # on demand: 200 random steps
```

Playwright runs several spec files side by side, one per two cores. On eight
cores CI's Chromium list takes about 4 minutes that way, against 11 one at a
time. Give WebKit `--project=webkit --workers=1` (without `--project` both
browsers run): one page keeps about three cores busy, so four at once save
little (7 minutes against 9), and two tests timed out on a loaded machine.
CI passes `--workers=1` for both: on its runners Chromium draws WebGL on the
CPU too.

- `smoke.spec.js` walks every top-level route, exercises all map
  control buttons, opens/closes layers panel.
- `fuzz.spec.js` is a seeded-PRNG walk over the chart page: buttons,
  keys, gestures, edits, dialogs and a lost GPU context. It answers
  every write itself, so none reaches the server. On demand only, after a
  larger change: it skips without `FUZZ_CLICKS`, and in CI unless the
  workflow is started by hand (`gh workflow run CI --ref <branch>`).
- Feature specs cover the rest; CI's list is in the `e2e` job of
  `.github/workflows/ci.yml`.
- Specs select the chart through the `data-ona-*` DOM hooks
  (`OnaPlotter.UiTests/README.md`, "DOM hooks"), never CSS
  classes: the map's features are pixels, not elements, so a spec reads
  where one is from the test handle (`mapTestHandle.js`) and what it
  looks like from the canvas.
- Specs import `test` from `./fixtures.js`, which fails every test whose
  page showed `#blazor-error-ui` or raised errors; one that provokes
  errors allows them with `pageErrors.allow(pattern)`.
- When fuzz finds a crash, reproduce with the logged `FUZZ_SEED` and the
  same `FUZZ_CLICKS`, fix the C#/JS root cause, then add the specific
  sequence as a named smoke test (so it becomes a regression case rather
  than a fuzz-might-find-it-again case).

Coverage report: `dotnet run --project OnaPlotter.Tests - --coverage`
produces a `.coverage` file; merge with `dotnet-coverage merge ... -f
cobertura` and run `reportgenerator`. Don't chase the overall line rate
(Map.razor is a ~3000-line view plus ~2000 lines of partial
code-behind); target controllers and stateful sub-components instead.

## SignalK setup for manual testing

Two flavours: a **dev SK with fake data** for fast iteration, and a
**staged-bundle deploy** for verifying what the helm will actually see.

### Dev SK with fake data

```bash
scripts/dev-sk.sh up           # signalk-server + fake-data pump
scripts/dev-sk.sh down
scripts/dev-sk.sh logs
```

Position circling 1 km, 5 AIS targets, wind + depth. Seed
deterministic (`FAKE_SEED=42`) so scripted scenarios reproduce. Server
on `http://localhost:3000`, admin UI at `/admin/` (creds `admin /
admin` from `docker/signalk-config/security.json`).

Point OnaPlotter at it: edit `OnaPlotter/wwwroot/appsettings.json` ->
`"SignalK": { "ServerUrl": "http://localhost:3000" }`, then
`dotnet run --project OnaPlotter`. App on
`http://localhost:5282/`.

### Fake radar

`FAKE_RADAR=1 scripts/dev-sk.sh up`
(`FAKE_RADAR_POWER=transmit|standby|off` picks the power at start,
`FAKE_RADAR_ANTENNA=-30,10` mounts the synthetic radar 30 m aft and 10 m to
starboard of the GPS) serves a
radar on the Radar API 3.4 routes through the `docker/fake-radar`
provider plugin: a synthetic sweep (two targets, a coastline north of
the scene centre, clutter), or a replay of
`docker/fake-radar/capture.spokes` when that file exists, its spokes
moved to the own position (the recorded one is logged once). Record one
from the boat with `SIGNALK_PASSWORD=... node
scripts/record-radar-spokes.mjs --server http://openplotter.local:3000
--user ...` (or `--token`); it writes `docker/fake-radar/capture.spokes`
unless `--out` says otherwise, through a `.partial` file renamed only
when the recording succeeds. `*.spokes` is git-ignored repo-wide: a
capture holds the boat's position. `node docker/fake-radar/smoke.mjs
--server http://localhost:3000` decodes the live feed with the
plugin's `spokeDecoder.mjs` and reports its echoes.

### Plugins (anchor, tides, collision alerts, weather)

The fake-data SK doesn't ship plugins. To exercise the anchor /
tide-alarm / server CPA / weather flows you need them installed:

```bash
scripts/dev-sk-plugins.sh      # anchoralarm, tides, collision-alerts, signalk-autostate, open-meteo
```

`signalk-tides` (openwatersio) is the tide plugin to test against: it
publishes `environment.tide.stationDistance` and serves the `tides`
resource that `SignalkTideForecastSeeder` fetches for the ANCHOR TIDE
look-ahead. `signalk-tides-api` (joabakk) serves the same resource but
no distance; everything tide-related must still work, minus those
extras, with only the six classic `environment.tide.*` paths.

`@signalk/open-meteo-provider` serves the Weather API without a key but
needs internet on the server and has no warnings; the WEATHER alarm
needs `signalk-openweather-provider` (API key). The Playwright specs
stub the Weather API instead (`mockWeather` in `helpers.js`).

Idempotent. Lands the plugins in the named volume so they survive a
`down`/`up`.

### Staged-bundle deploy (test instance)

For verifying the deployed shape (subpath base href, service worker,
PWA manifest) the helm will actually load:

```bash
rm -rf OnaPlotter/obj/Release OnaPlotter/bin/Release deploy/publish
dotnet publish OnaPlotter/OnaPlotter.csproj -c Release -o deploy/publish
pwsh ./deploy/stage-only.ps1
docker compose -f docker/docker-compose.dev.yml \
               -f docker/docker-compose.testing.yml restart sk
```

Served at `http://localhost:3000/signalk-onaplotter/`.

`stage-only.ps1` (which `deploy.ps1` calls too) does NOT run `dotnet publish` itself; it stages
whatever's in `deploy/publish/`. Forgetting the publish step ships
yesterday's WASM with today's HTML.

## Layout map

- `Components/Pages/*.razor` + code-behind. `Map.razor.cs` is the resource
  CRUD + routing; the `Map.RouteEditing` / `Map.PolygonEditing` /
  `Map.Editing` / `Map.FirstRun` / `Map.EngineHealth` / `Map.Failures`
  partials split out the rest.
- `Components/Map/*` - HUD, controls, per-resource `*Section.razor` rows in
  LayersPanel.
- `Services/Api/*Api.cs` - one HTTP client per SignalK resource.
- `Services/Alarms/*AlarmRule.cs` - rule-per-file, DI-registered.
- `Services/Map/*` - diff-and-push `*Controller`s that draw on the chart's layers.
- `Services/Signalk/*` - delta dispatcher, per-store handlers, REST seeders.
- `Engine/*` - the C# map engine (contract: `docs/engine/contract.md`):
  camera, frame loop and gestures at its root, `Render`, `Tiles`, `Map`,
  `Charts` and `Radar` below the app, `Layers/*` per feature, `Facades` for what the
  pages open and call, `Interop` to the browser.
- `Utilities/*.cs` - pure math (Cpa, CpaZones, CpaLimitSelector, Colregs,
  Format, AisPalette, GeoMath, RouteProgress).
- `Models/*.cs` - value records (TrackPoint, TrackBbox, ...).
- `wwwroot/js/gl/*` - the C# engine's WebGL2 renderer, input and chrome.
- `scripts/` - Release build helpers (bundle, CACHE_NAME stamp, precompress).

## Branching + commits

`master` is the deploy branch and the only long-lived branch. Commit
directly to `master`. Topic branches under `.claude/worktrees/` are
fine for in-flight work; push them straight to `master` via
`git push origin <branch>:master` (fast-forward only) when ready -
don't open a long-lived integration branch in between. When the local
`master` worktree is locked (worktree dir under `.claude/worktrees/`),
direct push is the only way; don't checkout master from the main
worktree.

Squash before push. Semantic prefix in subject: `feat(scope):`,
`fix(scope):`, `refactor(scope):`, `chore(scope):`. Helm is the user;
quote them in the body when the change traces back to a verbatim request.
Never mention AI.

## Footguns

**A distress beacon has two contexts.** Servers put MMSIs 97xxxxxxx under
`sar.*`, older ones and some parsers under `vessels.*`.
`AisSart.TrackedContext` folds both into the `vessels.` one where data comes
in (`AisDeltaHandler`, `SignalkVesselNamesSeeder`), so nothing behind that
knows of `sar`: one target, one alarm, one dismissal. A new way in must call
it too. A beacon without a GPS fix alarms as well: the rules get
`AisStore.GetAlarmTargets()`, which has it, while the chart and the lists take
`GetVessels()`, whose targets all have a position. The rest of `sar.*` is SAR aircraft and is dropped; tell them by
"not 97x", never by 111, as some send a ship's number. AIS base stations
(`shore.basestations.*`, or `atons.*` with `sensors.ais.class` `BASE`) go to
`AtonStore` under one `atons.` key and never to `AisStore`, whose targets CPA
judges.

**Service-worker cache stickiness.** A Release worker serves its own
build, and only that build, from `CACHE_NAME`: the document, the loaders
(`_framework/blazor.webassembly.js` and `_framework/dotnet.js`, which
embeds the boot config), `js/`, `css/`, the scoped `OnaPlotter.styles.css`
and the rest of the shell come cache-first, and only that build's install
ever writes the cache. A deploy reaches the page when the new build's
worker takes over, never file by file, so a page cannot pair old
components with new C# (`Object of type ... does not have a property
matching the name 'X'`). The new worker never takes over by itself (no
`skipWaiting`, no `clients.claim`): it waits for the next launch, or for
the helm to tap the topbar "Update ready" chip (`UpdateChip`,
`AppUpdateService`, `js/platform/swUpdate.js`), which reloads that window
only. Each `UpdateChecker` tick re-checks for a waiting worker and, while
the host has a new build and none waits, asks the browser to fetch it
again. A failed install is retried after 5 minutes, then ever more rarely (at
most 4 hours apart) as each try costs a download, at once when the host gets
yet another build, and after "storage full" only at the next launch; the
Settings build stamp shows the last failure. Never reload
unattended at the helm. Each window is served from the build it
loaded (the worker records it per window; a window recorded under a
minute ago counts as open, since `clients.matchAll()` lists it only once
loaded). Only caches of builds that activated are ever
pruned, so the active worker never deletes a waiting build's cache;
an install that fails keeps the fingerprinted files it got in a cache of
their own (`PARTIAL_CACHE_NAME`), so the next try fetches only the rest;
it takes no network's sign-in page for a file (a redirect, HTML, a page that
does not boot the app, a configuration that is no object), so a host must
serve the app's files without redirects;
an install takes its build off that list until it activates again (a
rollback), unrecorded `ona-plotter-*` caches go on `activate` with no newer
worker pending, and a page load re-precaches an evicted build once, only
while the host still serves that build. A page restored from the
back/forward cache keeps running its build, but while it was frozen
`clients.matchAll()` did not list it, so its record and build cache may
be gone and its later imports come from the active build; reaching that
state takes leaving the app for another page and coming back with Back.
`appsettings*.json` belongs to the deployment, not the build:
network-first in its own cache. A Release publish stamps `CACHE_NAME` from
the precached contents and the worker's own source, so it is never bumped
by hand; Debug (`dotnet run`) caches nothing but chart tiles. A Release
publish empties `$(PublishDir)wwwroot` before copying the build, and the
stamp still fails if an earlier publish's fingerprinted files turn up there.

**A login belongs to the server that gave it.** The helm can point the app
at another server (Settings, another tab, the deployment's configuration), so
`ITokenStore` and the stored password keep the `ISignalKBaseUrl.BaseUrl` they
came from, and hand themselves out for that address only
(`Token`, `StoredPasswordFor(server)`). Nothing has to be cleared on a change,
and the order in which `OnBaseUrlChanged` reaches its subscribers does not
matter. Store a new credential the same way, never without its server.

**Resource payload shape.**
`{ name, feature: { type, geometry, properties: {...} } }`. `properties`
is mandatory for SignalK resource-API interop, even when near-empty.
Notes are the exception: bare `position: { latitude, longitude }`.

**Razor string-parameter binding.** On a `string`-typed parameter,
`Param="var"` is a literal, not an expression. Typed parameters
(`bool`, `int`, collections) don't have this trap.

```razor
<RouteEditPanel Name="@routeEditName" />   @* correct *@
<RouteEditPanel Name="routeEditName" />    @* passes the 14-char literal *@
```

**Alarm stack order.** `(severity desc, TTI asc, priority asc)`. SHALLOW
at TTI=0 beats pending CPA regardless of rule priority. Set
`AlarmInfo.TimeToEventMinutes` when the rule knows when the event fires.

**CPA has two sources.** `CollisionAlertsAlarmRule` shows the server
Collision Alerts plugin's `notifications.navigation.closestApproach.*`;
`CpaAlarmRule` skips exactly the targets
`ICollisionAlertSource.CoversTarget` says the plugin is judging: a plugin
notification on that target (acknowledged ones for 15 min), or a fresh
`navigation.closestApproach` while the plugin has held no notification at
all for 2.5 min (its alarm cap and displaced warnings). Never while paused, quiet, disconnected or with a
stale heartbeat. Keep it per target and fail-open: never a global
"plugin present, local off" switch, and plugin data must not keep a dead
target alive (it is not in `AisEvidencePaths`). The status heartbeat
(`navigation.collisionAlerts.status`) is a proposed upstream contract,
forward-compatible only. The CPA card switch writes both "CPA" and
"CPA SERVER"; the master switch skips server-sourced ids. Acknowledged
notifications stay in `ServerNotificationStore` (`HiddenByAcknowledge`),
so consumers must skip them. Harbor mode is switched only through
`HarborModeFlow` (a switch the chart refuses never leaves the alarms
muted; at page start a refusal is only logged and Harbor mode stays on); it
pauses the plugin through `CollisionAlertsPauseService` and undoes only a
pause it set, or may have set when no answer came (never one found on startup); `CollisionAlertsAlarmRule` is
never filtered by Harbor
mode. The chart chip follows the same split
(`AisLayerController.CombineWithPlugin`): change one side, change both. An older OnaPlotter's
`notifications.security.collision.<sanitised>` is hidden only while the
plugin's alarm on that target is showing at the same or a higher
severity
(`ServerNotificationsAlarmRule.CollisionPathsShadowedByPlugin`, same
sanitiser as `CpaAlarmRule`).

**CPA bands come from one stateful evaluator.** `CpaThreatEvaluator`
(singleton) holds each target's band for the hysteresis and the limit
selector's slow / overtaking memory; `CpaAlarmRule`, the chart chip
(`AisLayerController`) and the vessel list (`VesselListBuilder`) all ask
it. Never classify CPA anywhere else (a memoryless second classifier lets
chip and banner disagree), and never skip `Assess` for a target the rule
merely doesn't raise (snoozed, plugin-covered): the state must follow the
boat. Gates apply to raising only, never to holding, and a change of
limit set never drops a held band (it is released on the old zones too).
While the local rule raises nothing (Harbor mode, CPA switch off, own fix
lost: `AisLayerController.LocalCpaOff`) the chip and list show no local
band either.

**SK Derived Data writes the plugin's CPA paths.** Its CPA calc publishes
`navigation.closestApproach` on every vessel and plain-delta
`notifications.navigation.closestApproach.<vessel>` alarms. Only data whose
Signal K `$source` is `collision-alerts` (or, for the plugin's managed
notifications, `notificationsApi` plus a `data.targetRef` block / the held
plugin id) is the plugin's: `AisDeltaHandler` drops other closest
approaches, `ServerNotificationDeltaHandler` stores other publishers under
`ClosestApproachPublishers.OtherPublisherKey` (so `CollisionAlertsAlarmRule.Owns`
never matches them), and `CoversTarget` also needs
`NavigationData.CollisionAlertsSeen` (the pause flag or heartbeat from
the plugin's `$source` on this connection). Their alarms show through
`ServerNotificationsAlarmRule` as `AlarmRuleId.OtherServerCpa`, keyed by
vessel, in the CPA cooldown family, one per boat (highest severity);
`AlarmManager` keeps one CPA banner per boat between it and the other two
(on a tie an emergency, then the banner already showing) and holds the
mute per boat for the whole CPA family (`MuteKey`; never on an emergency,
released once no CPA source shows on the boat). Never key coverage on the path alone.

**Long-press gesture.** Fires after 700 ms of stillness within an 8 px
envelope (`GestureRecognizer`), cancelled by a second finger or a camera
gesture.
Don't retune without testing on a rocking boat with cold fingers.

**Three independent first-run signals** (welcome card, touch coachmark,
offline toast) each gate on their own KV key. Don't collapse them.

**Country flag in AIS popup** hits
`/signalk/v2/api/resources/flags/mmsi/{mmsi}` (the `signalk-flags`
plugin). Relative URL resolves against the page origin, which is the SK
server when deployed as a webapp. Pointing at a remote server via
`SignalK:ServerUrl` 404s the flag and hides via `onerror`. Don't make
anything safety-critical depend on it.

**Weather API is provider-plugin data.** `GET
/signalk/v2/api/weather/_providers` answers 200 `{}` when no provider
plugin is installed and 404 only on a server without the Weather API;
`WeatherPoller` requests nothing else until a provider is there. The
router turns every provider exception into a 400 with the exception's
message: "No providers registered!" means the plugin went away, and
every provider throws for an upstream outage, so a provider 400 is
retried with backoff, never treated as permanent. The one exception is
open-meteo's `open-meteo` on warnings (it has none,
`WeatherPoller.IsWarningsNotImplemented`): warnings are not asked for
again until another default provider answers (another name on a probe,
or the provider gone and back) or the app talks to another server; a
reconnect to the same provider asks nothing, `_providers` is re-read
every 15 min meanwhile (the server switches its default on the fly),
and the Paths page reads "not provided by" it. A warning stays up through a
lost link until its window ends, marked "as of" the last fetch.
signalk-openweather-provider builds a warning's `endTime` from its start
(`endTime == startTime`); `WeatherWarningAlarmRule` treats an end at or
before the start as start + 24 h. Warnings carry no id: `WeatherApi.WarningKey` hashes their
content. Only the default provider is asked; never key anything on the
provider's plugin id. Every forecast goes through `PointForecastSource`
(0.05 deg cell cache), so the own-position, route and "Forecast here"
lookups share entries. The route forecast refetches the active route's
waypoints when its resource changes, and a waypoint label is only shown
on a waypoint still where it was planned.

**Chart overlays vs base charts.** `SignalkChart.IsOverlay` (chart
`type` "overlay"; an id with `overlay` as a whole `-` / `_` / `.` / `:`
delimited word, e.g. `usace-surveys-overlay`; built-in `openseamap`; an
id containing `seamark`; or a `/seamark/` tile path; all
case-insensitive) puts a chart in `SceneSlot.ChartOverlays`, above the
weather radar; base charts stay in `SceneSlot.BaseCharts` below it. An
overlay that matches none of these draws under the rain and can be
hidden under a base chart. Footgun: @signalk/charts-plugin copies the
MBTiles-spec `type` ("overlay" | "baselayer") only from a tile
directory's `metadata.json`; a `.mbtiles` file is always listed as
`tilelayer`, whatever its metadata says, and its file name becomes the
id. Convention: name an overlay MBTiles file with an `-overlay` token
(`usace-surveys-overlay.mbtiles`). Only the exact word counts
(`overlays`, `overlayer` stay base charts). Anything else: extend
`IsOverlay` (and `SignalkChartOverlayTests`). Stack opacity
(`ChartStack`): base charts ramp 1.0 (bottom) to 0.45 (top), a lone
base chart stays 1.0, overlays always render at 1.0 because they carry
their own alpha; the descriptor's `Opacity` is only the initial value.
Overzoom is per chart: `ChartLayerController` resolves the upscale levels
(helm setting x the chart's `AllowUpscale`) and `ChartTileSource` applies
them; the built-in OSM / OpenSeaMap opt out.

**Radar overlay needs Radar API 3.4.0+.** `RadarOverlayManager` decides; the
engine draws (the radar pipeline below). Status, range and antenna offset come
from the v1 stream
(`radars.*.controls.power|range|antennaForward|antennaStarboard` ->
`RadarControlDeltaHandler` -> `RadarStateStore`); mayara publishes a control
only on change, so a radar counts as followed once a power or range value for it
arrived on the current connection, and `/state` is polled (every 10 s) only for
radars the stream doesn't follow or whose status or range is still unknown, or
until it answered once since the stream was last lost; the same tick retries a
failed overlay start. Each field carries
the instant it was known; the newest wins. A value not confirmed for 30 s stops
counting, except the antenna offset, which is how the radar is mounted. No
overlay without a list `version` >= 3.4.0 (toast plus the Paths page title) or
real capabilities. It opens by itself on transmit, stays up through warming,
and opens one overlay per physical radar (`RadarGroup.KeyOf`: the lowest id of
a dual-range pair; the helm can tick the other). Geometry: the `range` each
spoke carries is authoritative for the picture and the rings; the control range
is HUD / Layers text (and the picture's size before the first spoke). Heading:
north-up needs a true heading (`NavigationData.HeadingTrueResolved`: true, else
magnetic + variation, never COG or 0); per spoke the opt-in wire bearing, else
angle + heading, else the wire bearing, else the spoke is not painted. The
stream reports its `RadarStreamState` (`Connecting`, `Live`, `Stale`, `Closed`,
`NoHeading`, `NoFix`, and `NoGpu`, a picture the GPU made no room for, shown as
NO OVERLAY); 5 s without spokes or a socket close clears the picture. A socket
that stays silent for 30 s (accepted, or stuck in its handshake) is replaced at
once, never backed off; a socket the server closes backs off, except a 1008
after spokes arrived (signalk-server's binary stream manager: "Client cannot
keep up with data rate", a link too slow for the radar's data rate), which
keeps the picture and state and reopens after 500 ms; the 5 s rule still blanks
it. An attached spoke socket is what keeps mayara's AutoStandby from standing a
warming radar down. The NO DATA / NO HDG chips come from `RadarStreamChip`
only, so the HUD card and Layers agree; one replaces the status chip (one pill
per radar). Weak returns show unless the helm sets "Hide weak radar returns"
(`radarClutterFilter.v1`). A heading silent for 10 s reads null (instrument
freshness below), so a dead compass shows NO HDG; a stale own fix sends the
radar no position, so it shows NO FIX. The picture is centred on the antenna:
own boat's fix plus the radar's `antennaForward` / `antennaStarboard` controls
(metres from the GPS), turned by the true heading (without one, by the one in
the spokes' bearings, else the last known). The `lat` / `lon` on the spokes is
not used, since mayara fills it with the vessel's position plus that offset,
and its position can lag or come from another source than the boat on the
chart. An echo stays over the ground where its spoke found it while the boat
moves on (`RadarSpokeOrigins`, true motion); the rings go with the antenna.

**Instrument readings go stale per path.** Position, SOG, COG (true /
magnetic), heading (true / magnetic), the five wind paths, current set /
drift, depth (keel / transducer / surface), the anchor distance
(`currentRadius`; `maxRadius` is a setting and never ages), the
autopilot's state and targets and the rudder angle are
`InstrumentChannel`s with a threshold each (`InstrumentFreshness`:
position / COG / SOG, wind, depth, anchor distance, autopilot and rudder
15 s, heading 10 s, current 35 s; every channel is lost at 30 s). State lives in
`InstrumentReadings`. Not live (stale, withdrawn by a null delta, not
heard since the tab resumed, or not yet confirmed) means the
`NavigationData` getter reads null, so every display and the smoothed
means (`NavigationAverages` gates each mean on its live reading, and
only samples live readings) show dashes and a "No live X" chip
(`StaleBadges`, one table for HUD, Dashboard, SailSteer and the wind
page) instead of a dead sensor's last value. `Latitude` / `Longitude`
stay readable (the last fix, `IsPositionStale`: dimmed boat, struck
position, nothing drawn from it, no track across the gap). Alarms ride a
short gap on last-known values and hand over at 30 s: CPA reads
`SpeedOverGroundLastKnown` / `CourseOverGroundTrueResolved` (`...StrictLastKnown` for geometry and COLREGS) until
`IsFixOrMotionLost` (POSITION LOST: fix or SOG / COG), SHALLOW reads
`FreshGroundingDepth` until DEPTH LOST, the drag check reads
`AnchorCurrentRadiusLastKnown`. Course-up / head-up without a live angle
shows north up (`ChartRotation`: "heading stale" / "position stale" chip from `FrameRotation`'s C#-only flags), never the last angle. The stale and lost
sets are state, changed only by a reading, a withdrawal,
`RefreshFreshness` (run every second by `InstrumentFreshnessWatch` in
`SignalkClient`, which answers a change with `OnDataChanged`) or
`Resume` (`MainLayout.OnTabVisible`, or `InstrumentFreshnessWatch` on a
device that slept with the page showing, which the browser reports
nowhere: iOS may have suspended the tab and its monotonic clock, so
everything is aged by the missed wall-clock time and reads stale until
fresh data arrives; what was queued during the sleep does not count as
fresh, see `InstrumentReadings.Backlog`). Whatever must age through a sleep
compares `ClockMoment`s, never one clock (the monotonic one may stand
still, the wall clock may be set); a render never sees a value turn null
mid-way.
The clock is arrival time on the monotonic `TimeProvider` timestamp. The
Signal K update `timestamp` is never a clock (hello offset, RTC-less Pi
drift and tablet clock steps are the size of the thresholds); per
channel and `$source` it only tells readings apart: equal or older from
the same source is a replay and ignored, and after each subscribe
(`BeginSubscription`, before the tiers are sent) a source's first
reading is provisional, held (and shown stale) but live only once the
same source sends a newer one, so neither a reconnect nor a cold start
revives a dead sensor from the server's cache. During the backlog of a
resume nothing is live, and after it each source starts provisional as
after a subscribe. Apart from the backlog, a reading without a timestamp
is live at once. A replay is the same timestamp AND value (a publisher
with a frozen stamp stays live); a stamp older than the source's last by
more than the channel's stale threshold is a server clock step, and the
source starts afresh (provisional). A null withdraws a live value only from that
value's own `$source`. A provisional reading holds off "lost" for
`InstrumentReadings.ProvisionalGrace` (5 s), so a wake or reconnect
raises no POSITION / DEPTH LOST before the live update. `Resume` starts
that grace for every channel that wasn't lost before the sleep, unless it
stayed silent since the `Resume` before (a second sleep right after the
first may briefly show it lost); a channel
lost when a subscription began gets none from its replay (its alarm stays
up across reconnects) unless `Resume` aged it and the link died in the sleep. A cold start's
cached reading is lost 30 s after it arrived, unconfirmed ("age
unknown"). SHALLOW judges live keel, live transducer, last-known keel,
last-known transducer, live surface, last-known surface, in that order
(`FreshGroundingDepth`); DEPTH LOST needs every held depth lost. An armed
anchor exempts own motion from "lost" only while the boat lies to it
(`IsLyingToAnchor`: live `currentRadius` within the alarm radius, else
the live fix within it of the anchor). The trail breaks
at gaps longer than `OwnTrackRecorder.MaxTrailGap`. A channel remembers
every `$source` it heard in the last 10 minutes, however many.

**A silent autopilot is dead or has nothing to say.** Many pilots repeat
state and targets every second (N2K, SeaTalk, `signalk-autopilot`);
others send them only when they change (Furuno, pypilot), and the server
neither repeats nor drops them. So `InstrumentReadings.Report` learns per
`$source` whether it repeats itself (3 unchanged readings over an
unbroken run as long as the stale threshold). A repeater that fell silent
is gone: "--" and "No live AP". Of one that never repeated itself the last
word stays (`AutopilotStateReported`, `Reported(channel)`): dimmed, with
a "Last reported" chip, never green, never an active mode button, since
nobody can tell whether it still runs. A last reported heading target
shows only in auto; in another mode it belongs to an earlier leg. Only
the live getters (`AutopilotState`, `AutopilotTargetHeading`, ...) mean
"now". The card and its Stby stay on screen once a pilot was heard, also
while editing (`ap-unconfirmed`) unless its last word is standby or
disabled: a silent pilot may still steer, one that repeated its standby and
fell silent too. State names go through `AutopilotStates`.

**Radar pipeline (`Engine/Radar`).** `RadarSpokeStream` (`ClientWebSocket`,
behind the one-socket `IRadarSpokeTransport`), `RadarStreamStateMachine` (the
reconnect and stale policy, reporting a `RadarStreamState`),
`RadarFrameProcessor` (the one owner of the spoke checks), `RadarSpokeDecoder`
and `RadarPolarImage` (spokes x cells, dirty rows and zero-copy `RowRun`s;
`TryCreate` refuses an unsupported geometry). A hidden page keeps the picture:
shown again it stays until its last spoke is 5 s old, never reported live
before a new one. In the browser `ClientWebSocket` returns a 1000 / 1005 close
as a Close message but throws `WebSocketException` for any other code (1008
included) with `CloseStatus` still set; `RadarSpokeStream` reports both
(pinned by `RadarSpokeStreamTests.Closes` over a scripted `WebSocket`), then
answers a server's close with a close frame, bounded to 1 s. It carries the
same cookie or `?token=` auth as every other request.
`RadarCaptureOracleTests` replays
`OnaPlotter.Tests/fixtures/radar/synthetic-sweep*.spokes.gz` against the
recorded cells, cell by cell, and `RadarCanvasOracleTests` samples the result
as the shader does against the recorded canvas, frame by frame. The recordings
are of an independent painter and frozen: nothing in the repo makes them
again.

**Anchor flow is plugin-driven (v2.0.0+).** Drop = `POST
/plugins/anchoralarm/dropAnchor` (empty body, plugin reads GPS).
SetMaxRadius = `PUT navigation.anchor.maxRadius {value: N}`. Raise =
`PUT navigation.anchor.position {value: null}`. `AnchorWatchFlow` (one per
visit of the Map page) has the rules: which panel is open, the order of the
writes, and what a change from elsewhere does to an open panel. It and
`AnchorDropFlow` alone write the anchor; `Map.Anchor.razor.cs` has the words and
what the panel shows, `ServerAnchorController` the drawing. Panel uses pick-then-Set
with on-map preview: chip taps fire `OnPreviewRadius` (visual only, held
by `ServerAnchorController.PreviewRadius`, so a preview that beats
the anchor's first draw shows with it); Set fires `OnSetRadius` (the PUT).
Set and every close end the preview with `EndPreview`, which redraws
the server's anchor even when nothing changed: the diff state alone can't
see a preview, and a server answering with the radius it already had
would leave the preview drawn. A committed move calls `InvalidateDrawn`
for the same reason. A live preview stays on top of a radius changed
elsewhere (the ring shows what Set would send; the Adjust panel toasts the
change), never on top of an arm or re-drop (those close the panel). While
Move is open a server move moves the handle and drops the drag, so Set
sends no stale spot; opening a panel cancels a move in progress.
Dropped-but-not-armed (pin, no radius) has one definition,
`NavigationData.AnchorIncomplete`; button, HUD card, chart and alarm all
read it. A null `maxRadius` delta nulls the radius only (a fresh
subscription replays it after the pin mid-gap); the pin goes with a null
position. `AnchorPanelReopenPolicy` reopens the Set-radius panel on the
page-local first sighting of that state and remembers a Close per pin for
this Map page visit only (not persisted: coming back to the chart reopens
it, a deliberate bias towards not forgetting step 2).
The pin, radius and peak outlive a lost link. On a connection to another server
address they go at once, as that may be another boat's, and `LastAnchorNotice`
tells the helm when a watch was on; a server that has an anchor sends it with the
subscription. At the same address they stay, also when the server only names the
boat in another form (uuid, `vessels.self`, MMSI); two different MMSIs, or two
different uuids, prove another boat and count as another address
(`SignalkDeltaDispatcher.SetSelfContext`).
`AnchorDropFlow` (app-wide) owns our own drop until its position is on the
stream: one drop at a time, on any page. In between, "no anchor" doesn't
read as "raised elsewhere": the panel stays, Set works, and the Anchor
button reads "Dropping..." and leads back to the panel. After 10 s on one
link, or 30 s over several, without the position the panel closes and a
pinned "NO anchor watch" stays until an anchor shows up or the helm drops
again or taps it away. A drop without an answer (timeout, link lost) is
waited for the same way; only a refusal ends it at once. While the link is
down in the wait, a pinned notice says to treat it as no anchor watch. The
wait does not survive a reload.
The plugin's drop delta omits `maxRadius`, so the server keeps the previous
radius while the plugin does no drag check. `AnchorDropFlow` therefore always
raises first (the plugin accepts that without an anchor too): such a radius
need not have reached us. If the raise fails, no drop is sent. That includes a
server that can't write its settings: it answers with an error although the
anchor is set until its next start, and the answer looks like any other
failure. The raise may have ended a watch we had not heard of, so a drop that
is refused or not sent also leaves a pinned "treat as NO anchor watch" while
no anchor is seen. The raise resets the plugin's
rode counter too: after an automatic drop that we had not seen, the automatic
radius then comes only once more rode goes out.
Not covered: a re-drop without a raise from another client (plugin web UI,
freeboard), which every client, Ona included, reads as "armed". Not
detectable from SK paths (a Move keeps the radius legitimately); needs the
plugin to send `maxRadius: null` on drop. Nor a radius that another client
sets between our raise and our drop, with the same result. Nor a pin of an
earlier drop that a stalled stream brings after ours was sent: it ends the
wait, so if ours then never lands the pin goes as if raised elsewhere, without
the notice.
A first-arm Set-radius panel (opened for an anchor without a radius)
re-checks `AnchorFirstArmGuard` right before the move PUT and again before
the radius PUT, and closes ("Alarm radius was set elsewhere") instead of
overwriting another plotter's arm. Residual window: Signal K has no
compare-and-set, so an arm landing between that check and the PUT still
loses to ours. Where our own moves were sent (`_ownMoves`, until the anchor is
gone) is no move elsewhere, also when unanswered and arriving in a later panel.
The Adjust panel checks at the same two places that the anchor is
there and still has a radius. An anchor raised elsewhere stops a Set that is out,
so that its radius does not reach the next anchor, and the helm is told, also when
an edit closed the panel. Drop / Set own the request (`IsBusy`, cleared only by the
command itself); closing or suspending the panel never clears it, and each
opening is a new `AnchorPanel`, so a late answer leaves a replacement panel
alone.
A raise is sent at once, whatever the chart does, and stops a Set that is out:
it cancels its request and the radius after a move is not sent. From then until
the anchor is gone, the raise is refused, or the watchdog gives up on it, no Set
is sent, as a write after the raise could bring the anchor or its radius back.
The watchdog waits 5 s from the tap, the answer, or the link's return, whichever
is last. A refusal does not settle an earlier raise that got no answer. A raise
without an answer says that the watch may be gone; "Anchor raised" or the
watchdog's "still anchored" follows. A refused raise says so when the anchor is
gone all the same, or another one is down by now. All this is settled on the
message (`FollowMessageAsync`), not in the data tick, which can fail or hang in an
earlier step; for a silent link the 3 s AIS timer calls it too.
Not covered: a raise and a new drop that reach us as one change, because they came
in one message or during an outage. The page then sees an anchor that moved: our
raise ends with "still anchored", an open Adjust panel stays, and its Set gives the
new anchor its radius.
Nor a cancelled request that the network still delivers after the raise.
A late move brings the anchor back, as one without a radius. A late radius leaves
one on the server with no anchor, which shows nowhere; our own next drop clears
it, a drop from another client may take it over.
Nor a raise or a Set from an earlier visit of the Map page: the flow and its drawing are
new with each visit. After leaving the page while a raise is out or without an
answer, Set is not held back, and what became of the anchor is no longer said; the
page shows the anchor as the server has it. A Set that is out goes on, and is not
stopped when its anchor goes: with a new armed one down by its move's answer, the
radius reaches that.
ANCHOR NOT ARMED (`AnchorIncompleteAlarmRule`) times the gap from
`AnchorIncompleteTracker`, a singleton observing the client itself (the
manager skips a disabled rule's Check) that persists the first sighting
per pin in `anchor.incompleteSince.v1` (removed only when the stored
record is still the one this tracker is ending: tabs share the key). The
rule yields to the plugin's own Incomplete Anchor Alarm (exact message
match on `notifications.navigation.anchor`) while that is at least as
severe or silenced / acknowledged on the server, so the banner keeps the
server's actions and audio state; the bridge never hides a plugin
notification. CPA treats own ship as anchored only once the anchor is
armed (`!AnchorIncomplete`): backing down is motion.

**Stop Navigation has one owner.** Every course clear (the chart's Stop
button, chart menu, route popup and anchor drop, the Resources page's
Stop) goes through `Services/StopNavigationFlow`, a scoped service (one
per app in WASM) and the only source of `StopInProgress` /
`CourseStopPending`: request guard, the course recorded at the tap
(`CourseKey`; the Undo's route, direction and leg are kept current until
the clear lands), the watchdog, the warnings. It watches `ISignalkClient`
itself and follows the stop on a one-shot timer too (a quiet stream still
settles or warns; a gap over `SuspendGap` is a resume, a fresh grace).
Pages only read it and listen to `Changed`. On the chart the course line
dims from `FrameCourseLine.Stopping`, the drawn route from
`CourseStopDim` and `setActiveRoute`'s `stopping`, all fed from
`StopInProgress` (dimmed from the tap), so a stop started on another page
is dimmed when the chart opens. A stop is confirmed once the course stays
absent for `ClearSettle` (a replacement can arrive as two frames),
replaced by a different course (warning), or warned about after
`StopTimeout` (restarted on every connection edge). Local course commands
run through `StopNavigationFlow.SupersedeWithAsync`, which puts the stop
back when the command fails. "A course is active" is
`NavigationData.HasActiveCourse`, nothing else.

**Cruise/Race mode is a preset, not a lockout.** Mode flips defaults and
surfaces mode-specific overlays; every individual toggle still works in
either mode.

## After a non-trivial change

Skip rounds with nothing to say.

1. **Review** as if presenting to senior engineers who know the domain:
   correctness, maintainability, performance, UX. Fix what you find;
   flag larger refactors without doing them.
2. **Tests** at the right level (unit / component / fuzz / contract /
   smoke). 100% of the unit under change.
3. **Sailor-persona check** for larger changes: cruiser + race crew.

## Roadmap / known gaps

Tracked as GitHub issues, not here. If something is safety-adjacent or
mid-migration, note it as a footgun above instead.
