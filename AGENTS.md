# AGENTS.md

Rules and pointers for contributors and agents. Reasons, thresholds and edge
cases belong in the doc comments of the types named here, or in `docs/`:

- `docs/engine/contract.md`: the map engine. Reviews check code against it, and
  a contract change changes that page in the same commit.
- `docs/collision-detection.md`: the CPA alarms and the server plugin.

## Scope

Safety-critical marine chartplotter. Blazor WASM, net11.0, no server-side
Blazor. Runs on iPad, phone and a 24" helm touchscreen, on a boat with flaky
wifi. Any exception that reaches Blazor's error UI is a user-visible failure.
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
```

- `Components/Pages/*`: the pages; `Map.razor` is split into `Map.*.razor.cs`
  partials. `Components/Map/*`: HUD, controls, Layers panel, popups.
- `Services/Signalk/*`: delta dispatcher, per-store handlers, REST seeders.
- `Services/Api/*Api.cs`: one HTTP client per SignalK resource, over
  `ResourceHttp`.
- `Services/Alarms/*AlarmRule.cs`: one rule per file, DI-registered.
- `Services/Map/*`: diff-and-push controllers and the pure rules beside them.
- `Engine/*`: the C# map engine. `wwwroot/js/gl/*`: its WebGL2 renderer.
- `Utilities/*`: pure math and formatting. `Models/*`: value records.
- `npm/`: the npm package root and the plugin shim. `scripts/`: Release build
  helpers and the dev server.

### Data in

- **New self path**: add it to the matching tier in `SignalkSubscriptions`;
  reconnect replays that table, so no ad-hoc `subscribe`.
  Never send an `unsubscribe`: the server ends the whole connection for one.
  A value that isn't a plain number, bool or string also gets an entry in
  `SelfDeltaHandler.ExactPaths`.
- Deltas carry changes only. State settled before the socket opened is read over
  REST by a `Signalk*Seeder`, started from `SignalkConnectSeeding`.
- Services that only observe the connection take `ISignalkClient`.
- AIS and radar targets take values in the order they were observed: an older
  one (REST snapshot, reconnect replay) never replaces a newer one.

### Map engine

- JS is a renderer only. C# decides classification, colour, CPA and geometry
  and hands JS buffers; a decision in JS is a code smell.
- The engine is a layer below the app: only `.Layers`, `.Facades` and `.Interop`
  may know the app or the browser (`EngineLayeringTests`).
- Never edit `GlEngineHost` for a feature: register frame stages and hit and
  label sources. A chart feature implements its contract in `MapLayers.cs` and
  is one line in `MapSession.Wire`.
- Read the session's `Layers` at each call, never keep a layer: it is a silent
  stand-in before the engine starts and after the page leaves.
- A browser that can't run the chart shows `ChartUnavailable`, and the page goes
  on without it. Nothing reloads by itself.
- The chart does not move by itself while the helm is at something, but for the
  boat it follows (contract §3.3c, Hold). A new menu, panel or dialog over
  the chart has `<HoldsChart />` in its markup.
- A steady frame allocates nothing, by design and review, not by test.

### Charts

`ChartLayerController` reconciles the drawn layers with the helm's choice.
Settings are written from that choice only, never from the outcome of a call,
and saved ids are never pruned against a fetched list: a charts plugin that is
still starting looks the same as a deleted chart. `ChartCatalog` owns the list
and its retries.

Ona draws two kinds of vector chart, each by a style of its own
(`SignalkChart.VectorStyleId`): the vector base map, whose id is set in code and
never read from JSON, and the server's S-57 charts, known by their type or
their layers. A server's vector chart without a style is listed and refused.

An S-57 chart (`S57Style`) is what the helm navigates by. It must never look
deeper or safer than its data: where charts overlap the shallowest is on top,
what has no depth looks shallow, and it is opaque in every stack. A wreck,
rock or obstruction in a tile that is drawn is never left out: not for want of
room, a chart above or a finer tile over its own; one of unknown depth looks
dangerous. (One that only a coarser tile has goes once finer tiles take its
place: the converter dropped that chart there.) A depth is cut off by
`Unit.DepthFigure`, never rounded. A figure of a sounding or of a hazard is left
out for a figure as shallow or shallower near it, or because a symbol or another
figure would cover a part of it: it is shown whole or not at all, and no deeper
figure takes its place. A sounding also goes where a finer tile has an area or
an opaque chart lies above. A hazard itself is never left out. What it leaves
out is said in Layers (`ChartRenderKindText.NotShown`), what is enlarged or
missing on the chart (`ChartLimits`).

### Alarms

- The head of the stack is `(severity desc, life-safety first, TTI asc, priority
  asc)`. Set `AlarmInfo.TimeToEventMinutes` when the rule knows when the event
  comes. A life-safety alarm (`AlarmInfo.IsLifeSafety`: beacons, server
  emergencies) can't be snoozed or muted.
- A new rule needs an `AlarmRuleId`; the checklist is on that type.
- Where aboard an alarm comes from is `AlarmInfo.Place`, never part of `Message`:
  the message tells some alarms apart (`MobAlarm`, the anchor plugin's), and the
  place may change under a standing one.
- An NMEA 2000 alert's path does not name its device: `NmeaAlerts` adds the
  `$source` to the store key, so two devices are two alarms.
- `AlarmEvaluationDriver` also runs on a timer, so rules work while the socket is
  down.
- Dependencies are required, not optional; tests pass fakes.

### Time

Read the clock through the injected `TimeProvider`, or take the instant as a
parameter. No `DateTime.UtcNow` / `DateTime.Now` in services. Three clocks, never
mixed:

1. **Frame time** (`t` from JS `performance.now()`) for everything the engine's
   frame drives. A parameter, never read from a clock.
2. **`TimeProvider`** for async I/O: timers, retries, watchdogs. The app's own
   (`GuardedTimeProvider`) catches and logs what a timer's callback throws, so a
   callback needs no catch to keep the app alive. `TimeProvider.System` has no such
   net: never take a timer from it.
3. **UTC** for the age of data: "as of", alarm windows. Instrument readings are
   the exception (Footguns).

Whatever must age while the device sleeps compares `ClockMoment`s.

### True and magnetic

- The chart and AIS are true north. A magnetic value is corrected with the
  variation or not drawn, never drawn uncorrected. Only the CPA alarm may fall
  back to the uncorrected magnetic COG.
- `Utilities/Directions` is the one place that converts, compares and labels. A
  readout's T / M comes from its reading (`DirectionReading`), or from
  `NavigationData.ShownReference` for directions known in true, never from the
  preference flag. Wind direction and current set stay true (`Directions.AsTrue`).
- `ChartRotation` decides head-up, course-up and waypoint-up. Without a live
  angle the chart shows north up and says so, never the last angle. Close to
  the waypoint, waypoint-up holds its bearing on purpose
  (`WaypointUpBearing`).

### Units

- Everything but the screen is in the units it is stored in: SI from Signal K,
  the unit in a setting's name or doc comment for the settings (`CpaAlarmNm`).
  Alarm rules, requests and exports never see the helm's units.
- `Unit` is the one place that converts, `UnitSystem` the units of the helm. A
  component takes them as a cascading parameter, a service reads
  `IUnitPreferences.Current`, an alarm rule `ctx.Units`, for its text only. Never
  write a unit's symbol or factor into a readout.
- A value the helm enters goes through `UnitInput`, which hands over the stored
  unit. Its setting is stored with every digit: 10 ft is 3.048 m.
- The server's preference is read, never written. A failed read keeps the last
  one.

### CSS

- `css/app.css` imports one part per surface (`css/parts/`), and of equal rules
  the later part wins. In a part: base rules, then states, tiers and Big screen
  mode. A new part gets an import. The Release publish bundles them.
- Stacking uses the `--z-*` tiers, safe areas `--safe-*`, `--app-height` and
  `--content-height`. No hardcoded z-index or `env(safe-area-inset-*)`.
- Chart overlays respond to the map's size (`@container map`), never to `vw` /
  `vh`. The tier list heads `app.css`. `any-pointer: coarse` sizes targets, so a
  touchscreen with a mouse gets them; `pointer: coarse` stands only in the
  compact-device query and the touch hint. Code reads the `--map-tier` token.
  Touch targets are 44 px; `layout-matrix.spec.js` measures them, overlap and
  clipping of the chart on every device, `page-targets.spec.js` the other pages
  and the dialogs.
- A field or dropdown takes its look from the one list in `controls.css`
  (`--field-*`), a checkbox and its text are one `.check-label`, and a choice of
  2 to 4 is a `SegmentedControl`.
- Colours are written in `tokens.css` only. Alarm severity and the accent are
  `--sev-ok`, `--sev-warn`, `--sev-danger`, `--sk-accent` (a tint takes the
  `-rgb` twin), a hairline or a faint fill `--hairline` / `--fill-faint`.
- Corners are `--radius-control`, `--radius-panel` or `--radius-pill`; type
  outside the HUD, the instruments and the alarm banner is a `--text-*` or
  `--figure-*`, also in a `style` attribute (`AppCssTokenTests`).
- A `:hover` rule stands under `@media (hover: hover)`. What folds shows
  `Icons.Fold` in a `.fold-arrow`, which turns by `aria-expanded` or
  `details[open]`.
- A look sets tokens and leaves the component's rules alone. The control bar,
  `.map-btn` and the chart chips have theirs (`--ctrl-*`, `--btn-*`, `--chip-*`);
  a token the light look sets has a night value too (`AppCssTokenTests`).

### Packages

NuGet versions live in `Directory.Packages.props`, exact; a `PackageReference`
has none. Each project's `packages.lock.json` pins the whole graph, and with
`CI=true` (CI, the Docker build) a restore fails where it would differ. After
changing a version or the SDK (`global.json` and the `Dockerfile` together), run
`dotnet restore OnaPlotter.slnx --force-evaluate` and commit the lock files.
Install `wasm-tools` with `--skip-manifest-update`: a newer workload manifest
brings other WebAssembly packs than the SDK's, and rewrites the lock files. So
does one that another SDK of the same feature band left in the same install
directory, which is why the workflows install theirs apart. An explicit `-r`
does not match the lock files either.

### Release build

`dotnet publish -c Release` needs `npm ci` first. It bundles the interop
modules, writes the service worker's precache list and stamps its `CACHE_NAME`;
a new module under `js/` needs no list edited.
Modules the interop bundle inlines are not published on their own; those C#
imports or `index.html` loads, and what they import, stay. The steps are in
`OnaPlotter/OnaPlotter.PublishAssets.targets`, shared with the Docker image.

`npm/package.json` is the published manifest. The App Store scores the
package by its `npm test` and `.github/workflows/signalk-ci.yml`.

Bootstrap is a purged subset: after adding a Bootstrap class, or bumping the
dependency, run `npm run bootstrap:subset`. Classes named in comments don't count.

## Design decisions

- **C# over JS**, with C# tests.
- **Plugin-required, not manual fallback.** A feature that depends on a SignalK
  plugin says "plugin vX.Y+ required" in a toast and on the Paths page, and
  stops. No client-side shadow implementation that drifts from the server.
- **`sealed` by default.**
- **One thread.** The app runs on the browser's one thread, so its state has no
  `lock`, `volatile` or `Interlocked`; those in `GpuTexture` and `PageCalls` are
  for tests that run side by side or on the thread pool.
- **No reflection and no IL emit, anywhere.** All code must be trimmable and
  compile with native AOT. That holds for app code, tools and whatever a
  dependency does on our behalf: don't add one that needs either. Where .NET
  offers a source generator or a hand-written form, take it (JSON:
  `JsonSerializerContext` and `JsonTypeInfo`; regex: `[GeneratedRegex]`). A
  trim or AOT warning is fixed, not silenced; a suppression is only for what the
  framework does itself, and says why it is safe. The trim and AOT analyzers
  (`OnaPlotter.csproj`; `PublishAot` in the server) fail the build, but miss
  `RegexOptions.Compiled` and a type of ours passed through `InvokeAsync`: pass
  primitives, `JsonObject` or `JsonElement` there (`JsAnswer`). Blazor's own
  reflection (interop, router, DI) stays.
- **Persistence through `IKeyValueStore`**, settings keys declared in
  `SettingKeys` (versioning is described there). Settings are never
  migrated. No raw `localStorage` outside `keyValueStore.js` and the boot
  script in `index.html`.
- **`async void` only on Blazor event handlers**, body wrapped in
  `try/catch (ObjectDisposedException)`. One that does more than render also
  catches and logs `Exception`: what leaves it ends the runtime, and the alarms
  with it. The Map page uses `HandleOnRenderer`.
- **A discarded task that fails is logged, but late**, with a garbage collection
  (`UnobservedFaultLog`). What the helm waits for catches its own and says so.
- **One failure stops nothing else.** The Map page and its controllers guard each
  step on its own (`Attempt`, `AttemptAsync`, `ReportFailure`).
- **JS module calls and dispose** go through `InvokeVoidQuietAsync` /
  `DisposeQuietlyAsync`; only an import needs its own `JSDisconnectedException`
  catch. `JsModule` holds a module that is imported once and shared.
- **Zero compiler warnings.** Warnings fail the build.
- **A switch expression over an enum of ours has no default arm.** The
  compiler then reports a new value at every switch that must answer it.
  A default arm is right for data from outside (strings, numbers, codes), for
  patterns over types or tuples, and where a large enum has a few special
  values among many ordinary ones.
- **No history in comments.** They say why the current shape is what it is. No
  "was X, now Y", no PR numbers.

## Testing

CI runs all of it but the browser fuzz. A new Playwright spec goes into a
list of the `e2e` jobs in `.github/workflows/ci.yml`, one that reaches a real
server into `LIVE`; a node test fails while one is missing. Locally, run what
your change touches.

| Surface | Where | For |
|---|---|---|
| Unit (TUnit) | `OnaPlotter.Tests/*.cs` | logic, services, math, stores |
| Component (bUnit) | `OnaPlotter.Tests/Components/` | UX you would describe in helm words; other units with `ShowIn` |
| Fuzz (C#) | `**/*FuzzTests.cs` | invariants a hand-picked case would miss |
| API contract | `*ApiTests.cs`, `ApiTestHelpers.MockClient` | URL, method and body of every call |
| JS (node:test) | `js/*.test.js`, `npm/`, `scripts/`, `docker/` | renderer, page helpers, service worker |
| Browser (Playwright) | `OnaPlotter.UiTests/` | the running app |

- Tests are functional, fast and without duplicates. None asserts allocated
  bytes or wall-clock budgets.
- One file per unit: equivalence classes, boundaries, a realistic case.
- No wall-clock sleeps. Use `FakeTimeProvider` and `TestClock.FixedUtcNow`. For a
  timer armed on a background task use `TimerAwareFakeTimeProvider` and
  `AdvanceWhenArmedAsync`: `Advance` fires only timers that already exist. Await
  the task itself where there is one, and bound every wait so that it throws.
- Fuzz tests seed their PRNG and name the seed of a failure. After a change in a
  fuzzed area hunt with more seeds: a Release build, `ONA_FUZZ_SEEDS=5000`. Fuzzers
  that don't read it (CPA, COLREGS, anchor tide, ...) have a constant to raise.
- Tests that interleave single-threaded app code run on
  `[TestExecutor<SingleThreadedExecutor>]`.

### Fast inner loop

```bash
dotnet build OnaPlotter.Tests
OnaPlotter.Tests/bin/Debug/net11.0/OnaPlotter.Tests            # full suite, seconds
# One class / one test / a pattern (/assembly/namespace/class/test):
dotnet test --project OnaPlotter.Tests --treenode-filter "/*/*/MobServiceTests/*"
dotnet test --project OnaPlotter.Tests --treenode-filter "/*/*/*/*Retry*"
# Rebuild and rerun on every save:
dotnet watch test --project OnaPlotter.Tests -- --treenode-filter "/*/*/ToastServiceTests/*"
# Faster compile, but it reports no analyzer warnings: finish with a plain build.
dotnet build OnaPlotter.Tests -p:RunAnalyzers=false

npm ci                                                         # once per worktree
node --test OnaPlotter/wwwroot/js/*.test.js OnaPlotter/wwwroot/js/__tests__/*.test.mjs \
  npm/*.test.js scripts/__tests__/*.test.mjs docker/fake-data/*.test.mjs \
  docker/fake-radar/*.test.mjs
npm run lint
```

### Browser tests

```bash
cd OnaPlotter.UiTests
npm install && npm run install:deps                 # one-time
BASE_URL=http://localhost:5282 npm run test:smoke   # walks every route
BASE_URL=http://localhost:5282 npx playwright test route-edit pin-edit --project=chromium
# On demand, after a larger change:
BASE_URL=http://localhost:5282 FUZZ_CLICKS=200 npm run test:fuzz
```

- Without `BASE_URL` the tests run against the boat (`openplotter.local`).
- Without `--project` both browsers run, one test at a time: the specs that
  write share one server.
- Specs import `test` from `./fixtures.js`, which fails a test whose page raised
  errors, and find the chart through the `data-ona-*` hooks and the test handle,
  never CSS classes (`OnaPlotter.UiTests/README.md`).
- A spec sees an empty Signal K server of its own (`server: 'quiet'`), and serves
  what it needs itself; `live` and `write` reach the real one, which one leg of
  CI has in each browser (README "The server of a test").
- WebKit stands for the iPad, so a new test runs there too. It is `chromiumOnly`
  when WebKit cannot do what it needs, or another test proves the same there.
- A crash the fuzzer finds becomes a named smoke test, once its root cause is
  fixed.

## SignalK setup for manual testing

### Dev server with fake data

```bash
scripts/dev-sk.sh up              # signalk-server + fake data (down, logs)
scripts/dev-sk-plugins.sh         # anchor, tides, collision alerts, weather, currents, charts
dotnet run --project OnaPlotter   # http://localhost:5282/
```

The server is on `http://localhost:3000`, its admin UI at `/admin/` (`admin` /
`admin`). The plugins survive a `down` / `up`. The WEATHER alarm needs
`signalk-openweather-provider` (API key); the Playwright specs stub the Weather
API (`mockWeather`).

`FAKE_RADAR=1 scripts/dev-sk.sh up` adds a radar: a synthetic sweep, or a replay
of `docker/fake-radar/capture.spokes` when that file exists. Record one on the
boat with `scripts/record-radar-spokes.mjs`. Never commit a capture: it holds the
boat's position. `docker/fake-radar/smoke.mjs` checks the feed.

`node scripts/measure-map.mjs --url http://localhost:5282/map --throttle 4` pans,
zooms and turns the chart and prints how long the frames took.

### Staged bundle

What the helm will actually load (subpath, service worker, PWA manifest):

```bash
rm -rf OnaPlotter/obj/Release OnaPlotter/bin/Release npm/publish
dotnet publish OnaPlotter/OnaPlotter.csproj -c Release -o npm/publish
scripts/stage-webapp.sh webapp npm/publish/wwwroot npm/staging/signalk-onaplotter
docker compose -f docker/docker-compose.dev.yml \
               -f docker/docker-compose.testing.yml up -d --force-recreate sk
```

Served at `http://localhost:3000/signalk-onaplotter/`. `stage-webapp.sh` does not
publish: without that step you ship yesterday's WASM. CI and the releases stage
with the same script.

The other specs run a build, which is not trimmed and has other files than the
package. On this server `installed` tests what only the package has, and `smoke`
walks its pages; `boot` starts it without a server. CI runs the three on every
package, and a release runs `boot` before it publishes:

```bash
cd OnaPlotter.UiTests
INSTALLED=1 BASE_URL=http://localhost:3000/signalk-onaplotter/ npx playwright test installed smoke
WEBAPP=../npm/staging/signalk-onaplotter/public ./in-image.sh xvfb-run -a npm run test:boot
```

## Branching + commits

`master` is the deploy branch and the only long-lived one. Work on a topic branch
and open a pull request against `master`; merge it once CI is green. No
integration branches.

Pull requests are merged by rebase, so every commit lands as it is: squash fixups
first. Semantic subject: `feat(scope):`, `fix(scope):`,
`refactor(scope):`, `chore(scope):`. The helm is the user; quote them in the body
when the change traces back to a verbatim request. Don't mention AI in the text;
the `Co-Authored-By` trailer stays.

## Footguns

Open work and known gaps are GitHub issues. What is safety-adjacent is noted
here.

**Service-worker cache stickiness.** A Release worker serves one build, and only
that build, from its `CACHE_NAME`: the document, the loaders
(`_framework/blazor.webassembly.js` and `_framework/dotnet.js`), `js/`, `css/`.
A deploy reaches the page when the new worker takes over, never file by file, and
it takes over only at the next launch or when the helm taps "Update ready". No
`skipWaiting` on its own, no `clients.claim`, and never reload unattended at the
helm. `CACHE_NAME` is stamped by the publish, never bumped by hand. The host must
serve the app's files without redirects. `appsettings*.json` belongs to the
deployment, not the build, and is network-first. Known gap: a page restored from
the back/forward cache may find its build's cache gone.

**A login belongs to the server that gave it.** The helm can point the app at
another server, so `ITokenStore` and `StoredPasswordFor` keep each credential with
the base URL it came from and hand it out for that address only. Never store one
without its server. `AuthHandler` sends the token to the server's own origin only.
The server answers 401 also for a missing permission, so only its login status
ends a login. `AuthSession` renews one that has an expiry, with the password the
helm let it keep.

**Resource payload shape.**
`{ name, feature: { type, geometry, properties: {...} } }`. `properties` is
mandatory for interop, even when near-empty. Notes are the exception: a bare
`position: { latitude, longitude }`. An edit writes a waypoint's `geometry` only
when the helm changed the position, exactly as entered, and only from where the
helm knows it to be (`WaypointMove.From`, read just before the write: the server
has no conditional one); never a note's `position`.

**Positions.** `CoordinateText` is the one place that writes them, in the helm's
`PositionFormat`, and `CoordinateParser` the one that reads what the helm enters.
The parser refuses a text with two readings, it never picks one.

**A tap in WebKit.** It clicks only what is a control, takes the focus
(`tabindex`) or has a handler of its own, which Blazor's `@onclick` is not. So any
other element with `@onclick` also has an empty `onmousedown=""`, and what closes
at a tap beside it lies on a `Backdrop`. `finger-taps.spec.js` taps each of them.

**Razor string parameters.** On a `string` parameter `Name="routeEditName"`
passes the literal; write `Name="@routeEditName"`. Typed parameters don't have
this trap.

**A distress beacon has two contexts**, `sar.*` and `vessels.*`. Every way in goes
through `AisSart.TrackedContext`, which makes them one target with one alarm.
Alarm rules read `AisStore.GetAlarmTargets()`, which includes a beacon without a
GPS fix; the chart and the lists read `GetVessels()`. AIS base stations go to
`AtonStore`, never to `AisStore`, whose targets CPA judges.

**CPA has two sources and one classifier.**

- `CpaAlarmRule` skips exactly the targets the Collision Alerts plugin is judging
  (`ICollisionAlertSource.CoversTarget`). Keep that per target and fail-open:
  never a global "plugin present, local off" switch. Plugin data must not keep a
  dead target alive.
- SK Derived Data writes the plugin's paths. Only what `ClosestApproachPublishers`
  recognises as the plugin's counts: never key coverage on the path alone.
- `CpaThreatEvaluator` alone decides a target's band, for banner, chip and vessel
  list. It is stateful: call `Assess` for snoozed and plugin-covered targets
  too. Its gates apply to raising, never to holding.
- `EncounterColregs` alone names the COLREGS duty, for the same three. It needs the
  evaluator: only that remembers an overtaking, and the side a crossing began on.
- `TargetThreats` alone turns that band and the server's alarms into the one the
  chart and the vessel list show. It mirrors `CpaAlarmRule`'s split with the
  plugin: they change together.
- A buddy raises no CPA alarm on this plotter, from any source, but a server's
  emergency. Banner (`AlarmEvaluationContext.BuddyHolds`) and chip
  (`TargetThreats`) change together.
- Acknowledged notifications stay in `ServerNotificationStore`; consumers must
  skip them.
- Harbour mode is switched only through `HarborModeFlow`. It never filters
  `CollisionAlertsAlarmRule`, and undoes only a plugin pause of its own.

**Instrument readings go stale per path** (`InstrumentReadings`, thresholds in
`InstrumentFreshness`).

- The `NavigationData` getter of an `InstrumentChannel` is null when its reading
  isn't live. Displays show dashes and a chip (`StaleBadges`), never the last
  value. Nothing else ages (course, tide, `maxRadius`): a new sensor path needs a
  channel. What the course provider calculated goes with its null.
- `Latitude` / `Longitude` are the exception: they keep the last fix. Check
  `IsPositionStale`.
- Alarms ride a short gap on the `*LastKnown` getters, then hand over to
  POSITION LOST and DEPTH LOST.
- Age counts from arrival, on the monotonic clock. The Signal K `timestamp` only
  tells a replay from a new reading.
- A reading from the server's cache (cold start, reconnect, resume) is not live
  until its source sends another.
- Some autopilots send only changes. Only the live getters (`AutopilotState`,
  ...) mean "now"; a last reported state is dimmed, never green, and its Stby
  stays on screen, as a silent pilot may still steer.

**A polar is of speed through the water.** `PolarFigures` alone compares the boat
with it, by the speed `BoatSpeed` picks: the log's, and SOG only on a boat whose
log was never heard. A silent log gives dashes.

**Anchor flow is plugin-driven** (signalk-anchoralarm-plugin v2.0.0+). Only
`AnchorWatchFlow` (one per visit of the Map page) and `AnchorDropFlow` (app-wide)
write the anchor.

- A drop always raises first. The plugin's drop keeps the previous `maxRadius`
  but checks nothing until it is set again, so every client would read "armed".
- Dropped but not armed has one definition, `NavigationData.AnchorIncomplete`.
  CPA treats own ship as anchored only once it is armed.
- Distance to the anchor is `NavigationData.AnchorDistance`: the plugin's, or our
  own fix's from the pin while the plugin is silent, so ANCHOR DRAG goes on. Never
  pair a pin of an earlier connection with a fix of this one, nor a new pin with
  the fix before it.
- A raise goes out at once and stops a Set that is out. No Set is sent until that
  raise is settled.
- Panel taps preview (`OnPreviewRadius`); only Set writes. Every way out of the
  panel ends the preview (`EndPreview`).

Known gaps:

- Another client drops again without a raise, or sets a radius between our raise
  and our drop: all clients read "armed" while the plugin checks nothing.
- A stalled stream brings the pin of an earlier drop after ours was sent: it ends
  our wait, so if ours never lands there is no "NO anchor watch" notice.
- A raise and a new drop arrive as one change: it looks like a moved anchor, our
  raise ends in "still anchored", and an open Adjust panel can give the new anchor
  its radius.
- The network delivers a cancelled request after the raise: a late move brings the
  anchor back without a radius, a late radius stays on the server until our next
  drop, and another client's drop takes it over.
- The helm leaves the Map page with a raise or a Set out: the next visit neither
  holds back Set nor tells what became of the anchor, and that Set can reach a new
  anchor.

**Stop navigation has one owner.** Every course clear goes through
`StopNavigationFlow`, and commands that set a course run through its
`SupersedeWithAsync`. Its Undo brings back the course only while there is no other,
and only on the route as it was. "A course is active" is
`NavigationData.HasActiveCourse`, nothing else.

**Route legs count in the direction of travel.** Turn stored coordinates with
`RouteProgress.InTravelOrder` before indexing them with
`activeRoute.pointIndex`. The server's arrival flags don't name their leg, so
`AutoAdvanceService` and `RouteLegMoves.MoveLegAsync` ask the server which leg it
is on before they move it.

**One chain of distances and times along the active route**,
`RoutePointProgress`: the list of the route's points, the waypoints' tooltips and
the weather along the route. Nothing else adds up legs to tell an arrival.

**Only one moves a route on.** Two that do can skip a waypoint. A server with
`navigation.course.autoAdvance` does it alone, also with a mode Ona doesn't know;
Ona's switch counts only on a server without it. Never decide by the server's
version, and ask `RouteAdvancePolicy`, never the raw setting. While the server has
not told, the course question before a move does.

Such a server sends no arrival at a waypoint it moves on from. `RouteStepWatch`
finds it in the step to the next leg. Each course path is a message of its own and
none names its waypoint: nothing may count on index, next point and distance being
of one leg. Which belongs to which is written down there.

**A route ends early through a copy.** The server follows a route to its last
point, for the autopilot and every plotter, so `RouteEndFlow` stores a temporary
copy that ends there and has the server follow that. The stored route is never
written.

- The boat keeps its next waypoint, and its line on every leg but the first, which
  the server starts at the boat again. One request touches the course, the last
  one; whatever fails before it leaves the route followed as it was.
- A copy belongs to exactly the leg the server was on when it was made. Ask again
  right before that request, and unless the answer is the same follow nothing: on
  another leg the start of the old one may lie ahead of the boat. Nor is a copy
  followed that is not the one that was sent, or one of a leg whose start the server
  does not tell.
- Every waypoint keeps its number and its name. Where the leg began at the boat,
  its start takes the place of the waypoint just passed. That point has a mark of
  its own. No move of the helm's goes back to it or before it, from where the copy
  would lead on through it: `RouteStepBack` refuses and names the stored route.
- On the first leg a boat past WP 1 is refused, by its position too: not every
  server has the plugin that tells `perpendicularPassed`.
- The switch is no new leg: an arrival at the same waypoint is told once, and moves
  on the route followed by then (`AutoAdvanceService`).
- The copy has this app's mark (`TemporaryRoute`), never Freeboard's `temporary`:
  Freeboard keeps only the newest route with that, and would delete its user's.
  For the same reason a route edited or renamed in Ona loses both marks.
- `TemporaryRouteSweeper` deletes only a copy that nobody has followed for ten
  minutes in a row, and that still is what this app wrote. One that was renamed or
  edited, in any app, is an ordinary route.

**What the helm saw is compared once more right before a request acts on it.** A
question, to the helm or to the server, takes time, and other plotters change the
same routes and the same course; a waypoint's number alone is then another place.

- Requests about a chosen waypoint, a step, the Undo of a Stop, and the delete of a
  route, which is refused while it is followed, go through `RouteRequests` (ending
  early through `RouteEndFlow`). They take what the helm saw, the route
  (`RoutePoints`) or the leg with the place of its waypoint (`SeenLeg`), never an id
  and a number.
- Every request about the course goes through `CourseQueue`, one after the other: two
  at a time would each act on a course the other is changing. The helm goes before
  what the plotter does by itself, and a Stop waits for nothing: what was asked for
  before it is not sent any more.
- One `CourseWatch` asks the server and sends. The answer can be overtaken on its way:
  once the stream has told anything of the course since the question, the stream
  counts, also when it stands where it stood before (moved on and back). A stream
  that is only behind has told nothing. Each request says which part of the course it
  depends on; a route that moves on refuses a step, not a waypoint the helm chose.
- A course of this plotter's that the server confirmed is no other client's
  while the stream has yet to tell it. `CourseQueue` remembers it until the
  stream tells another destination, or a Stop: the same destination set again
  by another client is that client's course. A request without a confirmation
  is not remembered, as it may never have arrived.
- An arrival stays with its leg. Only a route ended early takes it over
  (`TemporaryRoute.GoesOnFrom`), no other route to the same place.
- Open, as Signal K has no conditional write: what another client does while a
  request itself is on its way. A move or a Stop is lost under an early end or a
  start, a new start of the leg can hit another course, and a copy that is changed
  or followed in the moment it is deleted is gone; it is followed to its next
  waypoint and no further. No further check closes these.

**Radar needs Radar API 3.4.0+.**

- `RadarOverlayManager` decides, the engine draws. Status and range come from the
  stream; `/state` is polled only for radars the stream doesn't follow.
- The `range` a spoke carries is authoritative for the picture, not the control's.
  Its `lat` / `lon` is not used.
- The picture needs a true heading, or the wire bearing: never COG, never 0.
- Without fresh spokes the picture is cleared, never left standing. Its chips come
  from `RadarStreamChip` only.
- The recordings in `OnaPlotter.Tests/fixtures/radar` are of an independent
  painter and frozen; nothing in the repo makes them again.

**Weather comes from a provider plugin.** Every provider error arrives as a 400,
so retry it with backoff, never treat it as permanent
(`WeatherPoller.IsWarningsNotImplemented` is the one exception). Never key on the
provider's plugin id. Every forecast goes through `PointForecastSource`.

**The tidal current is a prediction for one time.** It comes from the
signalk-tidal-currents plugin.
- Never show arrows of another hour: the chart is cleared until those of the
  chosen one are there (`CurrentOverlayController`).
- 404 is no plugin, 503 a plugin without a dataset. Ask on
  `/signalk/v2/api/currents` only: its `/plugins` mount needs an admin.
- A second source of currents goes behind `TidalCurrentSource`.

**Chart overlays are recognised by name.** @signalk/charts-plugin lists every
`.mbtiles` file as a `tilelayer`, so an overlay needs `overlay` as a whole word
in its file name (`usace-surveys-overlay.mbtiles`), or it draws under the rain
radar and other charts. The rules are in `SignalkChart.IsOverlay`.

**Tuned on the water.** Don't change the long-press time and envelope
(`GestureRecognizer`) without testing on a rocking boat with cold fingers.

**First-run signals.** Welcome card, touch coachmark and offline toast each have
their own key. Don't collapse them.

**Cruise / Race mode is a preset, not a lockout.** Every individual toggle still
works in either mode.

## After a non-trivial change

1. **Review** as if presenting to senior engineers who know the domain:
   correctness, maintainability, performance, UX. Fix what you find; flag larger
   refactors without doing them.
2. **Test** at the right level. 100% of the unit under change.
3. **Sailor-persona check** for larger changes: cruiser and race crew.
