---
title: Chart engine contract
---

# Chart engine contract

The current contract of the chart engine, the C# map engine
(`OnaPlotter/Engine/`) over its thin WebGL2 renderer
(`OnaPlotter/wwwroot/js/gl/`). Reviews check code against this page, and a
change to the contract changes this page in the same commit.

Where a test pins a rule, the rule names it. "Frame time" is always the
`t` from JS `performance.now()`, in milliseconds.

## 1. Layering and composition

### 1.1 Layers

- **The engine is below the app.** No type in `OnaPlotter.Engine.*`
  references `OnaPlotter.Services`, `OnaPlotter.Components`,
  `OnaPlotter.Models`, `Microsoft.AspNetCore`, `Microsoft.JSInterop` or
  `System.Runtime.InteropServices.JavaScript`. The exceptions are three
  namespaces whose job is to meet the app:
  - `.Layers`: layers that draw app data;
  - `.Facades`: the maps the pages open and call (`HistoryMap`,
    `MapSession` with its `MapLayers`, `MapLifetime`,
    `NoOpLayers`);
  - `.Interop`: the browser (`GlBridge`, `[JSImport]`/`[JSExport]`).
- `EngineLayeringTests` enforces this by reflection over every signature,
  generic constraint, attribute (with its `typeof` arguments), local and
  IL token, closures and state machines included, and fails on a token it
  cannot resolve. A constant the compiler inlines leaves no reference and
  is not seen. There is no exception list.
- Data both sides share lives below both, in `OnaPlotter.Utilities`: the
  AIS payload DTOs (`AisUpdatePayload`, `AisVesselPayload`,
  `AisVesselStatic`, `AisCpaOverlay`, `AisTone`, `AisLabel`, `BeaconKind`),
  the one shape the `AisLayerController` pushes and the engine draws. They
  are typed (the ship colour an `Rgba`, the glyph a `ShipCategory`, the
  beacon a `BeaconKind`) and hold finite numbers only: the controller
  checks the Signal K values, and the engine takes the payload as it
  comes.
- The engine's own types that the app uses live in the engine:
  `IMapEngineHealth`/`MapEngineHealth`, `RadarStreamState`,
  `RouteEditState`, the radar legend (`RadarLegend`, `LegendPixel`,
  `RadarColor`) and `RadarOverlayLimits`. The engine logs handled errors through
  `LogHandledError` (Error level, never Critical) of `HandledErrorLogging`,
  which the app uses too and which belongs to neither side.
- `GlBridge.cs` is browser-only and never referenced from the tests, which
  use `IGlBridge` fakes (`FakeGlBridge`).

### 1.2 Composition

Layers never edit `GlEngineHost`. They register:

- `IFrameStage` (`void Run(double t)`) for a `FramePhase`, through
  `AddStage(phase, stage)` and `RemoveStage`;
- `IHitSource` (`void Test(HitTester t)`), through `AddHitSource` and
  `RemoveHitSource`;
- `ILabelSource`, through `AddLabelSource` and `RemoveLabelSource`.

Stages run in registration order within their phase, after the host's own
work for that phase. Upload and Draw are the host's alone (registering
throws). Adding or removing a stage while a phase runs throws. Per frame,
running the stages allocates nothing: indexed lists, no LINQ, no closures.
See `FrameStagesTests`.

The host also raises three input events: `Gesture`, `HoverChanged` and
`ZoomButton`.

## 2. The frame

### 2.1 Phases

The order is fixed (`FramePhase`); `GlEngineHost.OnFrame(t)` runs it:

1. **Input.**
   - The pointer records gathered since the last frame go to the gestures
     (`GestureRecognizer.Process`), then `Tick(t)`. When an interaction
     comes to rest the camera runs `MapCamera.Settle()`, which raises
     `WorldRebased`, then `BoundsChanged`.
   - Hover is taken from the same records and raised (`HoverChanged`).
   - Then the Input stages run.
2. **Layers.** The sprite atlas is rebuilt if stale (§5.2), so the rects
   layers read are this frame's. Then the Layers stages set and remove
   their batches for this frame's camera and data.
3. **Glyphs.** The `GlyphAtlas` stage (§5.3). When a label source changed,
   it rasterises every (text, look) pair it has no entry for, so the placer
   measures them in this frame.
4. **Labels.** `LabelPlacer.Tick(t)` over the registered label sources
   (§6), then the Labels stages (the label layer writing what was placed).
5. **Tiles.**
   - The tile layers apply rings and the active chart, then the Tiles
     stages run.
   - Then `MapFrame.Tick(t)` runs. In the same frame its sink callbacks
     rebuild a chart's batch on `DrawChanged`, remove it on
     `SourceRemoved`, and re-key it on `SourceSwapped`.
   - **Before `MapFrame.Tick`**, vector tiles are decoded for a while
     (`VectorTiles.Run`, §8.6), so what is finished is drawn in this frame.
   - **Directly after `MapFrame.Tick`**, the camera export goes to the
     bridge if the camera moved (`CameraExporter.TryExport`, §3.3).
6. **Upload.** `SceneBuffers.TakeChanges()`: removals, then upserts, then
   the draw order if it changed (§4).
7. **Draw.** One `IGlBridge.Draw()`, only when anything changed and the
   viewport is visible.

A layer asks for its next turn in one of three ways. `RequestFrame()`: its
data changed, so run a frame; its stage rewrites its batches and the host
draws if one changed. `Redraw()`: the picture changed though no batch,
camera or slot chain did (new content in a texture a batch names), so draw;
called from a stage it is that same frame's draw, with no second frame.
`RequestPulseFrame(t)`, from a stage: a pulse on screen takes its next step
`PulseIntervalMs` (50) later, by the wake timer. Each frame draws the whole
chart, so a pulse alone runs it 15 to 20 times a second, not at the
screen's rate. The request holds for one frame; a frame that comes earlier
for another reason runs as usual, and the pulse steps in it too.

After the frame, even after one that threw, the host sets the one wake
timer from `MapFrame.NextWakeMs`, the tile-stall deadline and, when no
frame follows, the label pass the placer's interval holds back
(`LabelPlacer.NextWorkMs`, §6.2) and a pulse's next step. It asks for the
next frame while the gestures are busy, the sprite atlas needs a build, or
the placer has work for the next frame (`NextWorkMs(t)` is `t`), and once
after a tick in which a staged source took over or stalled
(`MapFrame.SwapOutcomes` changed), so the layer that staged it sees the
outcome in its next `Layers` stage. While vector tiles wait to be decoded
`VectorTiles` asks for the next frame itself.

A frame in which nothing changed crosses nothing to JS and allocates
nothing on the .NET heap: an idle frame, and steady pan, pinch, wheel and
coast frames (`GlEngineHostTests`), also with stages and a placer at rest
(`FrameStagesTests`).

### 2.2 Failures

- A frame that throws is logged by the bridge's `FailureLog` (the first 3
  in full, then one line per 100) and does not stop retries, inertia or a
  redraw a stage asked for in it.
- `MaxFailedFrames` (3) failures in a row raise `IMapEngineHealth.Failed`,
  and the loop stops asking for frames until the next event.
- A failed engine counts the frames it really draws: after `RecoveryDraws`
  (3) in a row, which it asks for itself, it raises
  `IMapEngineHealth.Recovered`. A frame that throws and a lost context
  start the count again, and a frame that draws nothing (no viewport) does
  not count, so an engine that draws only now and then does not make the
  chart blink.
- An upload that throws re-queues what did not reach the renderer:
  `MarkAllDirty` and the removals not yet made.

### 2.3 Waking

- The frame never wakes itself. The host requests an animation frame after
  every JS reply, every pointer event, every camera mutation, every layer
  change (`RequestFrame`) and `OnNetworkOnline`.
- It keeps one timer for the earliest of `NextWakeMs`, the tile-stall
  deadline and, only when no frame follows, the stages' due work
  (`GlEngineHost.NextStageWakeMs`: the label pass the placer's interval
  holds back, `LabelPlacer.NextWorkMs`, §6.2, a pulse's next step, §2.1,
  and every `IWakeSource`
  registered with `AddWakeSource`, such as the label atlas's due
  compaction or the end of its trial hold, §5.3), checked after every
  frame. The timer is set only for an earlier deadline than the one it
  runs for, from `IGlBridge.Now()`, and never with a zero delay; one that
  fires before the deadline is set again for the rest, without a frame.
- On the browser's `online` event the host calls
  `OnNetworkOnline(performance.now())`, then requests a frame.

### 2.4 Clocks

There are three clocks, one per kind of work, never mixed (AGENTS.md,
"Time"):

1. **Frame time** for everything the frame drives: gestures, the tile
   frame, the label placer's pass interval and every stage. It is taken as
   a parameter, never read, so tests pass plain numbers. Every entry point
   that can arrive late (`OnFrame`, the JS replies, `OnNetworkOnline`,
   `ReplaceSource`) takes JS's `performance.now()`. The host and the frame
   keep the latest value they have seen, so their clock never runs
   backwards.
2. **`TimeProvider`** for async I/O: timers, retries, socket watchdogs.
   Inside the frame, a real tick source appears only to measure a budget
   (`LabelPlacer`'s `budgetClock`).
3. **UTC** for the age of data.

## 3. Input and camera

### 3.1 Pointer records

- JS recognises nothing. `glInput.js` sends **one `OnPointer` call per
  DOM pointer or wheel event**, the moment it happens. The 9 fields are
  `[type, pointerId, x, y, dx, dy, t, buttons, pointerKind]`, where
  pointerKind is Mouse 0, Touch 1 or Pen 2 (`PointerBatch`). Positions are
  canvas CSS px.
- The host gathers the records in a fixed buffer (at most
  `MaxPendingPointerRecords`; more are dropped) and feeds them to the
  gestures at the next frame, before the tick. So the order Process, then
  Tick, holds whatever the event timing. Per event nothing is allocated.
- A page call that reads or sets what a drag moves comes after the records
  gathered before it, so it starts with `GlEngineHost.TakeInput`, which
  processes them at once: every call that sets, moves or clears the anchor
  or reads where it was dragged (§10.4), and every edit and read of
  `EditLayer`. Otherwise a Save right after the lift would miss the end of
  the drag, a drag that was over would undo a server's move in the next
  frame, and one on an anchor cleared since would pan the chart.
- `glInput.js` sets `touch-action: none` and captures the pointer on every
  `pointerdown`, and it starts the frame loop at once.
- It sends Cancel on `lostpointercapture`, and `OnCancelInput` (every
  pointer gone) on window `blur`, on `visibilitychange` to hidden, and on a
  press on an alarm banner (`.alarm-banner-stack`), so a long-press armed
  under a banner that just appeared does not open the menu.
- A wheel's dy is `-wheelDelta(e, pxFactor)` in CSS px (pixel mode divided
  by `wheelPxFactor`, lines ×20, pages ×60).
- The gesture recognizer reads no clock: every record carries its
  timestamp.

### 3.2 Zoom and follow

- Pinch, wheel, double-tap, the zoom buttons and turns pivot on the follow
  anchor: the viewport centre plus `FollowOffset`, CSS px along the screen
  axes (`SetFollowOffset`). The camera takes any offset and keeps it through a
  resize; where the boat goes is the view's to say (§3.3c, the follow anchor).
- Touch slop is 8 px and mouse slop 3 px. A long-press is 700 ms of
  stillness within 8 px. A pan breaks follow: a
  drag, a fling, an arrow key and an animated move of the centre
  (`MapCamera.MoveTo`). A zoom about the anchor keeps follow.
  `HelmPanned` tells of each pan of the helm's own (a drag, a fling, an arrow
  key), following or not, and of no program's (a fit, a search, a focus, a
  popup's auto-pan): `MoveTo` takes whose move it is (`MovedBy`).
- There is no two-finger rotate: a pinch reads only the finger distance.
- A secondary mouse button is `ContextClick`; other buttons are ignored.
  On macOS, `glInput.js` sends a Ctrl+click as the secondary button, as
  the browser's own `contextmenu` treats it.
- `MapCamera.Version` covers centre, zoom, bearing, viewport size and
  visibility. `PixelRatioVersion` bumps on a device pixel ratio change.
  Atlases, glyphs and label metrics cache per that version, and the
  renderer resizes its backing store on `OnResize`.
- A zero-size viewport means not visible.

### 3.3 Camera export

- The host owns a `CameraExporter`. It sends the 7 doubles of
  `CameraExport` (centreX, centreY, scale, sin, cos, W, H) to
  `IGlBridge.SetCamera` only when `MapCamera.Version` changed, directly
  after `MapFrame.Tick` (§2.1).
- JS computes each batch's `origin − centre` in float64, builds the matrix
  with the formula in `CameraExport`'s doc, and only then narrows it to
  float32.
- **Parity:** `WriteWorldToClip(Span<double>)` is the oracle. Per element,
  `|js − cs| <= 1e-12 * max(1, |cs|)`, checked before narrowing.
- A `WorldRebased` event means layers re-unwrap their geometry.
- After a context restore the exporter is invalidated, and the next frame
  sends the camera whatever its version.

### 3.3a Capture and drag

- Every primary press raises `Press` with its `PointerId`. A layer with a
  draggable feature under it calls `GestureRecognizer.TryCapture(id)`
  while that pointer is the only one down and inside the slop.
- A captured pointer neither pans nor long-presses, and a second finger
  does not pinch it. Past the slop it raises `DragStart`, then `DragMove`
  per move, then `DragEnd` on the lift; the camera does not move.
- A cancel raises `DragEnd` with `Cancelled`, dragging or not, and the
  lift or cancel releases the capture. So does the lift of a captured press
  that is no tap: it caught a coasting chart, or came up outside the slop
  with no move on the way.
- A captured press lifted inside the slop is a `Tap` carrying its
  `PointerId` (every `Tap` and `DoubleTap` does), and its double-tap never
  zooms the chart.
- See `GestureRecognizerTests` (capture) and `ViewLayerTests`.

### 3.3b Camera animations

- `CameraAnimator` is an Input stage after the gestures. It asks for the
  next frame while it runs and for none at rest.
- An animation from rest starts its clock at the first frame after the
  call. A move that replaces a running one starts at the last frame, so a
  held arrow key moves on every frame.
- Pan 250 ms (ease-out of power 2), zoom 250 ms
  (`cubic-bezier(0, 0, 0.25, 1)`), `FlyTo` with van Wijk and Nuij's path
  (rho 1.42, power 1.5), turn 500 ms (CSS `ease-out`).
- `SetView` jumps when the change of zoom is beyond 4,
  or when the target lies more than a viewport away. At the same zoom
  that distance is the centre's offset; with a new zoom it is the point
  the zoom keeps in place (the offset over
  `1 - 2^(zoom - target)`). The zoom a running move lands on counts as the
  same zoom here.
- A change of zoom under 1e-6 is a pan that lands on the new zoom, so a
  held arrow key does not stall on what is left of a zoom. A pan that keeps
  its zoom leaves the zoom to a pinch under it.
- The move, the turn and the shift are three channels. A `Press`, an
  `InteractionStart` or follow engaging stops the move, not the turn. A
  move that ends or stops settles the camera once the gestures are idle, and
  so does the end of an eased turn; a turn that snaps does not.
- The shift (`ShiftFollowTo`) takes the follow anchor to a new offset over
  1000 ms (CSS `ease-in-out`), and the boat with it, without breaking follow.
  A new offset in the first half of a shift is taken up at its pace.
  A `Press` or an `InteractionStart` stops it where it is; so does the end of
  follow. It settles as a move does.
- A program that places the camera itself (`GlEngineHost.CameraTaken`:
  `MoveCamera`, a step of the test handle's `setCamera`) stops the move and
  settles the camera itself; a `setCamera` step, which sets the bearing, stops
  the turn too, and its bearing stays until the orientation's angle next
  changes.
- A turn of 10° or more from the last target eases; a smaller one snaps,
  or moves the end of a running turn.
- Per frame nothing is allocated. See `CameraAnimatorTests`.

### 3.3c View, orientation and bounds (`ViewLayer`)

- **Frame input.** The own-ship layer hands the view the page's frame
  before it draws it (`IOwnFrameListener`): the fix for follow, and `UpAngles` (true heading,
  true course) for orientation; the course and the speed for the look-ahead.
  The engine never derives an angle.
  `ViewFrame.From` is the one place that maps the frame: the frame's
  `FrameRotation` (head-up the true heading, course-up the own COG
  vector's true angle, none while the fix is stale).
- **Orientation** (`ChartOrientation`). North is bearing 0. Course-up and
  head-up put their true angle up, and north up when it is missing. A
  frame's angle turns the chart from 1°. A mode switch lands at once.
  Turns go the short way.
- **Follow.**
  - A fix puts the boat on the follow anchor, unless it is within 1.5 px
    already.
  - Follow turned on before the first fix is armed
    (`MapCamera.ArmFollow`), so a pan breaks it then too.
  - Switched on, with a fix or armed, it stops a coast and a move, and a
    finger still panning no longer coasts on what it did before.
  - `SetFollowFromMap` reaches the page when a pan breaks follow or it
    resumes, with the follow there is by then.
  - A `PanTo` to where the boat already is, while following, does
    nothing. Zoom-to-boat zooms about the anchor and
    keeps follow.
- **The follow anchor** (`FollowAnchor`, which places it by `LookAhead`).
  - More chart lies ahead of the boat than astern: the boat is moved astern
    from the middle by the helm's fraction (`SetFollowLookAhead`, 25 % by
    default, 0 for none) of the height, across the screen of the width.
  - On a chart turned to its course or heading, ahead is straight up: a yawing
    bow never moves the boat sideways. On a north-up chart, also one that is
    north up for want of an angle, ahead is the course, and the boat is placed
    anew once it has settled on a course more than 30° off the one it was placed
    for. It has settled (`FrameRotation.SettledCourseRad`) when the mean course
    of the last 10 s is within 6° of that of the 10 s before
    (`RollingDirectionSeries.Settled`): a turn moves the boat once, some 16 s
    after its end, and yaw, waves and a noisy GPS do not. A turn slower than
    about 1.5° a second may move it on the way too.
  - Without a live course the boat goes to the middle, and below 0.5 kn, until
    1.5 kn.
  - "The middle" is that of the part of the chart the HUD leaves free, and the
    boat keeps 48 px from its edges. The page reports the HUD's boxes whenever
    one changes (`observeOverlays` in `hudLayout.js`, then `HudLayout.Boxes`,
    then `SetHudBoxes`; a report counts once C# took it, and one that failed is
    sent again); `HudBoxes` picks the largest free rectangle and stays
    with one that is still free until another is 1.25 times as large, or, once
    the HUD has been still for 10 s, holds all of it. The Layers panel counts as
    HUD here, not for a fit, which comes as the panel closes. Where none
    has 96 px on both sides it is the whole chart.
  - The anchor is worked out with the page's frames, on a mode switch and on a
    settle, never per drawn frame. A new place is a shift (§3.3b), and none
    starts while a gesture runs: the next frame of the page makes up for it.
    Where follow engages, on a chart of another size and once the HUD is
    measured on it the boat is put there at once, so turning the device never
    leaves it off the chart.
- **Resume** (`FollowResume`, `SetFollowResume`; off until the helm picks a
  delay).
  - Only a pan of the helm's own arms it, and only when follow was on before
    the chart left the boat, whoever took it off. It counts from the last touch:
    every gesture but the moves of a drag, every bound key and every settle at
    another centre or zoom starts it anew. A turn alone does not.
  - A move that shows something else ends it: a fit, a search, a MOB's GO, and
    a focus, for which the page calls `LetGoOfBoat` first. The helm's next pan
    arms it again. `SetFollow` ends it too, and after `SetFollow(false)`, the
    helm's own switch, nothing arms it. "Centre on boat" (`PanTo`) only starts
    it anew.
  - When it is due the boat is followed from where it is on the screen, and the
    anchor shifts from there to its place. A boat more than a viewport away is
    shown at once; without a fix follow is armed. While a gesture or a move
    runs it waits once more.
  - It is a `TimeProvider` timer, and ends with the page. While the page is
    hidden it stands still and starts anew when it shows: whoever wakes a tablet
    finds the place they panned to.
    `SetFollowWaiting` tells the page while it is armed (the dot on Free).
- **Hold.** While the helm edits, measures, moves the anchor, reads a popup
  (`SetPopupOpen`, from `MapPopupLayer`) or has a menu, panel, drawer or dialog
  open, on the page or in the layout around it (`SetHelmBusy`; each has
  `<HoldsChart />` in its markup, which counts in `ChartHold` while CSS shows
  it), nothing here moves the chart:
  the resume stands still and starts anew after it, and the follow anchor stays
  where it is, a shift under way included. Two things still do: follow keeps the
  boat on its anchor as it sails, and a boat that would be hidden (a HUD box
  within 20 px, or off the chart) shifts to its place, with no finger down.
- **Commands.**
  - `PanTo` and `FitBounds` use `SetView`. A `PanTo` or an arrow-key pan
    during a zoom, a fit or a fly goes on to the zoom that move lands on,
    and jumps there when it is beyond the animation threshold. A `Go` on a
    popup, zoom-to-boat and the place search count from that zoom too.
  - A fit (a route, a region, the own track) goes into the part of the
    chart the HUD leaves free. The page measures the
    HUD when it asks for the fit (`HudLayout.FreeAreaAsync`: the largest
    rectangle no card, bar, edit panel or alarm banner reaches into,
    `FreeArea`; the touch hint, which goes by itself, does not count) and
    passes the rest as `FitInsets`; the fit keeps 40 px inside it, takes the
    box as it lies on the turned chart (`CameraFit` with the bearing),
    and stops at zoom 16, a region's at 14. Where no
    free rectangle has 200 px on both sides, the fit takes the whole chart,
    with 40 px on all sides, and the HUD may cover part of it. A card that
    comes later moves nothing.
  - The zoom steps are ± the camera's step (`ZoomByStep`, 0.5 on the
    chart) and ± levels (`ZoomByLevels`), snapped to the step. They pivot
    on the centre, or the anchor while following. A press during a zoom
    steps on from its target.
  - The place search flies 600 ms to at least zoom 12.
- **Opening view** (`OpeningView`).
  - The chart opens on the saved view, else at the boat at zoom 14, else on
    the world (0, 0 at zoom 3).
  - From the world it goes to the boat at the first fix
    (`ShowFirstFix`), at once and at zoom 14, with follow on or off.
    A waiting follow then puts the boat on its anchor.
  - A view moved before that fix stays, whether the helm moved it or a link
    did, and also when the move has only been asked for. Follow and a resize
    don't count as moves. A drag before the first fix also ends a waiting
    follow.
  - Zooming in and back out before that fix counts as untouched.
  - The world view is never saved, and one saved by an earlier version
    counts as none.
- **Bounds.**
  - The view reports the bounds when it is made.
  - A settle is reported 300 ms later, coalesced. The wait is a
    `TimeProvider` timer, so it runs no frames.
  - Follow reports at once when it has moved the chart a quarter of the
    view's shorter side since the last report: the lists
    and the marine POIs keep up with the boat, and the next start opens
    where it was.
  - In course-up and head-up the report is
    `MapCamera.CircumscribedBounds`, so a turn that snaps needs no new
    report. A switch between north up and a turning mode reports at once,
    and the eased turn that follows reports where it ended: back at north
    up, the upright box.
  - `BoundsChanged` stays a gesture-end event.
- **Context menu** (`ContextMenuLayer`).
  - A long-press or `ContextClick` opens the menu wherever it lands, over
    route lines and AIS targets too (a long-press beside a route puts a
    waypoint there).
  - Only a press that something claimed opens nothing: a pointer a layer
    captured (`TryCapture`, which never long-presses), and any press while
    an edit owns the presses (`IEditSessionState`, the page's
    `MapInitRequest.Edits`: a route or polygon edit, or a measurement,
    whose layer answers its own long-press). An anchor move does not: its
    handle captures its own drag, and the menu opens beside it.
  - While the ruler is on, a long-press or a right-click clears it instead
    (`EditLayer`, §10.9).
  - A long-press whose point an alarm banner or the auth chip covers when
    it fires opens nothing (`IPageOverlay`, `js/gl/glPageOverlay.js`). One
    that opens the menu buzzes for 30 ms.
  - A tap on open chart (a miss of the hit test, §7) dismisses the menu;
    a tap on a feature is that feature's.
  - The page gets the point, the menu position (5 px from the left,
    175 px from the right, inside the height), the map height and the
    metres per CSS px.
- **Keyboard** (`KeyboardLayer`, `js/gl/glKeyboard.js`).
  - The arrows pan a fifth of the viewport (Shift: all of it) in screen
    directions, over 300 ms. A bound key goes to the page, but for Escape
    inside a popup, which closes that popup alone (§10.6).
  - Nothing happens while typing, or with Ctrl, Cmd or Alt held.
  - A disable while the listener loads wins. A chart's teardown takes only
    its own listener away, also when the next chart listens already.
- **Page callbacks** (`PageCalls`).
  - They run after the frame and start in the order posted.
  - None waits for an earlier one to finish, so a page call that awaits
    the network holds back nothing.
  - A failure is logged. Nothing reaches the page after the session's
    `MarkDisposed` (`ViewLayer.ClosePage`), also what was posted
    already, nor after the view's teardown. A page going away
    (`ObjectDisposedException`, `JSDisconnectedException`, a
    cancellation) is not logged.
  - The page is the Map page itself (§10, page callbacks): bounds feed
    its viewport filter, saved view and marine POIs
    (`MarinePoiController.OnBoundsChangedAsync`); a follow break, the
    menu and its dismiss, and keys reach their `[JSInvokable]`s.
- **Range scale** (`RangeScaleLayer`, `js/gl/glRangeScale.js`). The
  chip (`.ona-range-scale`) in the
  chart's upright `.map-viewport`: shown from a zoom's first frame, it
  follows the zoom with `RangeScale.ForCamera` (the ground distance across
  200 px at the centre's latitude, a round step of the helm's distance unit) and fades 700 ms after the camera rests
  (`MapCamera.BoundsChanged`; a programmatic move rests before its first
  frame and still fades). A pan does not show it.
  `SetRangeScaleHidden` asks for a frame, in which the chip takes
  `.ona-range-scale-hidden`. Only a changed reading crosses to JS; zoom
  frames allocate nothing. Each mount answers an
  id that every later call names, so a chart torn down after the next one
  mounted leaves the new chip alone. Outside the browser the chip is
  `NoRangeScaleChip`, so the layer is wired alike in tests.
- **HUD layout** is the page's, not the engine's: the chart page starts
  `hudLayout.js`'s `observeBottomStack` on its map element (C#
  `Services/Js/HudLayout`), so app.css gets the HUD
  stack sizes it lays the overlays out by (`--bc-stack-h`: the bottom
  corner cards above the route card on a map under 1280 px; the Layers
  panel's anchor; the cards above the edit bar), also while the engine is
  loading or has failed. The page ends only its own attachment (the
  generation `observeBottomStack` answers). The engine publishes no HUD
  sizes, and is told what a fit has to leave free and where the HUD lies (the
  follow anchor); the popups read the
  stacks themselves (`HudBands`), to stay clear of them.
- The range-scale chip, the overlay probe and the measuring cursor find the
  map by the element id the page gave (`MapInitRequest.ElementId`,
  `MapLayerContext.ElementId`).
- Per gesture frame, animation frame and 1 Hz frame nothing is allocated
  (`ViewLayerTests`).

### 3.4 World copies

- A feature's first point resolves through `WorldWrap.NearView(p, camera)`,
  the world copy on screen, else the one nearest the viewport. Later points
  follow `WorldWrap.Continue`.
- Labels, popups, the hit tester and every layer share this rule. A source
  that placed its anchor itself says so (`LabelCandidate.AnchorIsPlaced`,
  `IPopupFeature.AnchorIsPlaced`), and it is taken as it is: zoomed out, a
  point far along a line may be on screen in two copies with the line at one.
- A route is one line in one copy: its first point's while that shows it,
  else the copy whose line is nearest the view's centre
  (`RouteShape.Shift`), so the far end of an ocean passage is drawn too. Its
  dots, pulse, label, tooltips, popup and hits take the same copy
  (`HitTester.TestPlacedPolyline`).
- An area chooses the copy by the middle of its box instead (§10.8): one
  wider than the chart would leave it while the camera is over the end far
  from its first point. Such a layer passes the hit tester the `shift` of
  the copy it drew (`TestPolygon`, `TestPlacedPolyline`), so a tap is tested in
  that copy, with the points as the layer unwrapped them.
- A shape wider than half the world is drawn in every copy the view
  reaches (`RegionLayer`): no one copy covers what a pan shows of it.

### 3.5 Test handle

- The per-frame read is `window.__onaMap.cameraInto(out: Float64Array)`:
  - `out[0]` is the centre latitude;
  - `out[1]` is the centre longitude, in [-180, 180);
  - `out[2]` is the 256-px Web-Mercator zoom, `log2(CameraExport[Scale]/256)`;
  - `out[3]` is the bearing, clockwise from north, in [0, 360).
- It reports the camera of the latest drawn frame. Every engine installs
  it for its live map and removes it with that map. It allocates nothing
  beyond the engine's own camera read.
- Next to it, for tests (`mapTestHandle.js` holds the contract):
  - `panBy(dx, dy)` and `setView(lat, lon, zoom)` are C#'s settled moves
    (`CameraPanBy`, `CameraJump`: `MapCamera.JumpTo` through
    `GlEngineHost.MoveCamera`), from the engine's camera, so a second move
    before the next frame adds to the first; `panBy` is in screen axes at
    any bearing, `setView` keeps the bearing. Both are jumps, which leave
    follow as it is: while following, the centre stays on the boat;
  - `screenPointOf(lat, lon)` is where the drawn frame puts a position, in
    client CSS px, on the world copy nearest the centre
    (`glCamera.cameraScreenPoint`: `Projection.ToWorld`, then
    `MapCamera.WorldToScreen`);
  - `loseContext` and `restoreContext` go through `WEBGL_lose_context`.
- The Map and History pages mark their map element `data-map-ready`
  (`"0"`, then `"1"` once both `IMapEngineHealth.FirstFrame` fired and the
  page restored its state; none on a hidden History map, which draws no
  frame) (`MapReadyHook`).

## 4. Scene and batches

### 4.1 Handles

- `SceneBuffers.Create(slot, kind)` returns a `BatchHandle`, an int struct.
  It is the same number C# and the renderer key the batch by. No batch id
  string exists.
- A batch's slot, kind and coverage group are fixed at creation.
- Handles are never reused within a scene, so a stale handle throws; it
  never reaches another batch. `BatchHandle.None` (0) is no batch. Two
  scenes share one number space, so a handle means something only to the
  scene that made it.
- Lifecycle:
  - `Set(handle, origin, vertices, order)` puts data in the scene;
  - `Remove(handle)` takes it out and keeps the handle, so a later `Set`
    brings it back;
  - `Destroy(handle)` takes it out and retires the handle.
- See `SceneBuffersTests`.

### 4.2 Data

- `Set` copies the vertices into pooled storage the batch owns. Identical
  data (origin, order and the bits of every float) is a no-op that returns
  false.
- Storage grows on demand. It shrinks after 8 writes in a row under a
  quarter of capacity, and only from 16 KB up.
- Spans read from the scene are valid until the next `Set`, `Remove` or
  `Destroy` of that handle, so the host uploads what it drained before
  layers write again.
- Upload `VertexBytes`. Send `InDrawOrder()` only when `DrawOrderChanged`.
- Removals are reported only for batches the renderer holds (announced).
  A batch removed and set again before the upload is replaced in place.

### 4.3 Draw order and coverage

- Draw order is (slot, `Order`, coverage group, handle). A coverage group
  is keyed by its first handle (a `ChunkedBatch`'s own handle, made before
  any chunk), so a group's batches are contiguous even when a chunk is
  made after another batch of the same slot and order. Otherwise ties go
  to the order the batches were made in. The slots, bottom to top: BaseCharts, WeatherTiles,
  ChartOverlays, MapNames, RadarSweep, Regions, Tracks, Routes, CpaOverlays,
  Icons, Labels, EditHandles, Measure.
- **Tiles** of every chart in a slot take their `Order` from one scale,
  `ChartOrder.Of(chartZ, tileZoom, part)`: the chart's place in the stack,
  then, for vector tiles, the tile zoom (a tile covers the ancestor that
  stood in for it) and the part: areas, then lines. A layer of images is
  one batch at `ChartOrder.Of(chartZ)`.
- **Coverage groups** (`SceneBatch.CoverageGroup`): a group's pixels are
  painted once however its geometry overlaps (`glDraw.js`).
  - Lines and fills are one group per path. Batches of
    `IndexedTriangles` may be parts of one fill: they share its group
    (`Create(slot, kind, coverageWith)`), and where they overlap the part
    made first, and in it the first triangle, stays.
  - Quads in a tile slot are one group per tile layer, so an ancestor
    under its loaded children shows only through the gaps.
  - Other quads (sprites) have none, and they blend over each other.
- A group's batches are contiguous in the draw order. `FakeGlBridge`
  checks this in every test, and the host's `Debug.Assert` checks it too.
- Opacity is per chart layer (the tile layer's tint), never per tile.
- **Hidden batches** (`SceneBuffers.Show(handle, false)`): in the scene
  with their data, in the renderer with their buffer, and out of the draw
  order. What is set on one uploads when it is shown again. A layer of many
  batches hides those the viewport does not touch (`Layers/ViewBox`, over
  the world copy a feature is drawn in): the AIS trails (§10.1) and the
  history track's segments. They stay batches of their own, not one merged
  batch, because each is a coverage group: where two cross, both show.
  `SceneBuffers` keeps the whole scene sorted, hidden batches included, so
  showing or hiding filters the draw order and only adding, removing or
  reordering a batch sorts it.
- **Moves** (`SceneChanges.Moves`): the same vertices set at another origin
  cross as `MoveBatch` alone; another order crosses with the draw order.

### 4.4 Long lines

- `ChunkedBatch(scene, slot, kind, floatsPerRecord, recordsPerChunk)` keeps
  a record stream as fixed-size chunk batches. Appending a fix dirties one
  chunk.
- Records are self-contained: one segment per line record.
- It takes the absolute index of the first record (`first`) and the first
  record that may have changed (`changedFrom`), or a ring buffer's two
  halves.
- The stream owns one never-drawn `Handle`, its identity for hit targets
  and the coverage group its chunks share. `Remove()` drops the chunks
  and keeps the stream; `Destroy()` also retires its handle, for a stream
  that is gone for good.
- A chunk that leaves the window (the head trimmed past it, a shrink,
  `Remove()`) is kept for the next chunk the stream starts: passed
  straight to it when both happen in the same `Set` (it never leaves the
  scene, so the draw order does not change), else taken out of the scene
  as a spare that the next new chunk takes before it makes a batch.
  `Destroy()` destroys the spares too.
- `Show(false)` hides the stream, the chunks it starts later included
  (§4.3).
- Steady appends allocate nothing, and neither does a ring buffer sliding
  across chunk boundaries (`ChunkedBatchTests`).

### 4.5 Record layouts

The vertex layout per `BatchKind` is in `Render/RecordLayouts.cs`
(`QuadRecord`, `LineRecord`, `TriangleVertex`, `IndexedTriangles`,
`RadarRecord`), mirrored in
`glPrograms.js` and pinned by `RenderPartsTests` (every `BatchKind` has its
`BATCH_*`). A `RadarPolar` batch holds exactly one `RadarRecord` (one radar
picture; §10.5) and takes no coverage group. A tile quad names its texture by the
tile's request id, a sprite by `QuadRecord.AtlasTexture` (-1), a label by
`QuadRecord.GlyphTexture` (-2) and a name of the map by
`QuadRecord.MapNameTexture` (-3). The atlases stay bound for the frame (units 0,
2 and 9), so sprites and labels share one run.

An `IndexedTriangles` batch is one block of floats: two counts, the vertices
(`TriangleVertex`), then the 16-bit indices. The scene keeps, compares and
uploads it like any other data, also after a restored context; the renderer
puts vertices and indices in a buffer each. At most 65 535 vertices, one
fewer than 16 bits name: WebGL2 reads the index 65 535 as a primitive
restart. `Set` refuses a block that is not whole.

**Texture units** (`glPrograms.js` `UNIT_*`, pinned by
`GlInteropParityTests`):

| Unit | Holds | Bound |
|---|---|---|
| 0 | the sprite atlas (§5.2) | for the frame |
| 1 | the tile page of a quad run | per run; the unit left active while batches draw |
| 2 | the label atlas (§5.3) | for the frame |
| 3 and up | created textures (§5.4) | 3 for their uploads; the radar program binds its colour table on 3, its spoke origins on 4 and its cell parts on 5 to 8 at draw time |
| 9 | the atlas of the map's names (§6.4) | for the frame |

Every owner binds on its own unit, whatever unit an upload before left
active (the tile pool sets unit 1 itself), and the drawer rebinds what it
samples every frame, so an upload between frames disturbs no draw. Inside
the draw loop unit 1 stays active: a program that binds units 3 to 8 must
set 1 active again before the next batch.

## 5. Renderer bridge

### 5.1 `IGlBridge`

- Every call is synchronous. Every span is read during the call only: it
  crosses as a `MemoryView` over WASM memory, with no copy.
- The batch calls take the handle's int:
  - `UploadBatch(handle, kind, slot, coverageGroup, origin, bytes)`: the
    slot picks the batch's colour chain (§5.5);
  - `MoveBatch(handle, origin)`: another origin for the records uploaded;
  - `RemoveBatch(handle)` (freeing a handle the GPU does not hold is a
    no-op);
  - `SetDrawOrder(handles)`.
- The atlas calls: `BuildSprites(dpr, reset, specs, rectsOut)` (bool, §5.2), and
  `MaxAtlasSize()`, `MeasureLabels(...)`, `DrawLabels(..., reset)` and
  `IsLightTheme()` (§5.3). `PrefersReducedMotion()` reads the system's
  `prefers-reduced-motion` (§10.1).
- The texture calls (§5.4): `MaxTextureSize()`,
  `CreateTexture(texture, width, height, format)` (bool),
  `UpdateTextureRows(texture, firstRow, rowCount, pixels)` and
  `FreeTexture(texture)`.
- `SetSlotColorMatrix(slot, chain)` (§5.5), which owners reach through
  `GlEngineHost.SetSlotColorMatrix` so the change is drawn.
- The renderer's events come back through `[JSExport]` statics, routed to
  the one connected engine (`IGlRendererEvents`).
- Each `[JSExport]` is an entry point: an exception is logged by the
  connected bridge's own `FailureLog`, never thrown into the animation
  frame. There is no shared static budget: a new map logs in full again.
- `GlInteropParityTests` matches the `[JSImport]` names and arities against
  the JS exports, and the `[JSExport]`s against the renderer's `net.` calls,
  both ways; and the numbers both sides share: `TextureFormat`,
  the `SceneSlot` count, the colour matrix length, its
  stage count and
  identity, the texture units and the quad texture values.

### 5.2 Sprite atlas

- **`SpriteAtlas`** (`glAtlas.js` `rasterizeSprites`) holds the fixed set of
  sprites: markers, chevrons, dots, the radar-target triangle, the
  distress-beacon bullseyes (with their category text, "SART", "MOB",
  "EPIRB", or none), the CPA "×", the own boat's ring without a bow
  (`OwnRing`), and the AtoN and marine POI marks
  (`glMarkSprites.js`, the AtoN and POI SVGs
  in their fixed colours, a virtual AtoN dashed: `SpriteVariant.Virtual`),
  and the annotation symbols (`glAnnotationSprites.js`: the note pin in the
  theme's colours, the hazard region's glyph, the search pin).
  Labels are not in it. A shape with a
  glow or shadow gets that margin around its box (beacon and search pin
  8 px, cross, note pin and hazard glyph 4 px).
- It is rasterised in JS with Canvas 2D at the device pixel ratio, packed
  into one texture of at most 4096 px a side (less where `MAX_TEXTURE_SIZE`
  is smaller), and reported back as rects (`BuildSprites`).
- A new sprite is drawn into the texture's free room, in the Layers phase,
  uploaded alone; the ones there keep their rects. The texture is built
  whole (`reset`), with free room for as many again, when there is no room
  for a new sprite, on a device pixel ratio change and after a context
  restore. A whole build leaves out the sprites of an old theme: those
  neither asked for (`Sprite`) nor read (`SpriteRect`) since
  `ThemeChanged`, once the layers have had a build to read them again. A
  sprite left out keeps its index and is drawn again in the frame after it
  is read. With no sprite nothing crosses. `Version` counts builds and
  additions, and a layer that wrote rects rewrites them on a new version.
  See `RenderPartsTests`.

### 5.3 Label atlas

- **`GlyphAtlas`** is the label texture and the placer's `ILabelMetrics`.
  It holds one entry per distinct (text, `LabelLook`), drawn by the
  browser's text engine at the device pixel ratio. `MapLifetime.Start`
  makes one per engine, attaches it (`Attach(host)`: the Glyphs phase, no
  host edit, and `ContextRestored`), and releases
  it after the session's layers and before the host. The chart session
  starts with `placesLabels: true`, so the atlas is the host's label
  metrics and a layer that labels only adds its source; the layers reach it
  as `MapLayerContext.Glyphs`. The History map places no labels (no
  placer). See `MapSessionTests` and `HistoryMapTests`.
- **Per frame.** When the source set or a `LabelVersion` changed, it reads
  the placer's sources (and the sources added to it directly, which it
  rasterises without placing): the Danger prefixes' Distress candidates,
  then their Danger ones, then the rest. Every pair without an entry is
  measured (`MeasureLabels`, one call) and drawn (`DrawLabels`, one call),
  each into its own shelf slot with a sub-rect upload, before
  `LabelPlacer.Tick` in the same frame. Nothing else in the texture
  changes, and `Version` stays. A frame with no source change crosses
  nothing and allocates nothing; so do `TryMeasure` and `LookMetrics`.
- **No labels.** When the last label goes (a zoom out past the name zoom,
  the labels toggle, harbour mode) every entry goes stale in its slot, so
  labels that come back cross nothing and make no entry. The first frame
  that runs `EmptyKeepMs` (30 s) of frame time later and still has no
  label frees the texture (a rebuild with no live entry), as does any
  rebuild before then. No wake is armed for it: at rest without frames the
  texture stays until the next frame.
- **Stale entries.** An entry no source offers keeps its slot (a label that
  comes back costs nothing) until a new entry needs the room. A new entry
  takes the narrowest slot that fits, a lower label's before a Distress or
  Danger one's; of equals, the least recently offered.
- **Room.** The texture is `MaxWidthPx` (2048) wide, or less where the GPU's
  limit (`MaxAtlasSize`) is smaller. A rebuild sizes its height to the
  live entries plus a quarter, as a power of two from 256 up to that limit.
  When neither free room nor a stale slot fits, the atlas compacts, a
  rebuild that drops the stale entries, while it can grow. At the largest
  size:
  - a lower label compacts when at least an eighth of the atlas is
    stale (`StaleShareForCompaction`), so a crowd leaving one by one does
    not rebuild it per departure, or by the stale-room rule below;
    otherwise it is not added until the room changes;
  - a Danger label takes the slot of the lowest live label;
  - a Distress label also takes that of a Danger label (Danger goes last);
  - a live Distress entry is never evicted;
  - a live label that lost its slot is placed again in the same frame, in
    free room or a stale slot, else left out.

  A left-out label is tried again when room comes that may hold it (below)
  or its priority rises (a name that becomes a CPA target gets its slot in
  that frame). When the priority of a Distress or Danger label holding a
  slot falls, every left-out Distress and Danger label is tried again in
  that frame. A Distress or Danger label is left out only when the
  Distress and Danger labels alone overflow the atlas (over a hundred at
  once on a phone), or it is wider or taller than the atlas, or the renderer
  measures it as nothing. A full atlas logs a warning once per
  spell, a left-out Distress or Danger label an error once per spell
  (`LogGate`). A text the renderer measures as nothing is read again in the
  next two frames, then left out; a compaction in one of them does not count
  twice.
- **Rebuilds** (a new device pixel ratio, a context restore, `SetLooks`,
  `ThemeChanged`, a compaction, `EmptyKeepMs` without labels) re-draw every
  live entry, Distress first, then Danger, then by priority (a compaction:
  the order under "Stale room" below), into a fresh texture, in the frame
  they happen in. A frame uploads once, at its end, however often it
  repacked. All but a compaction re-measure every entry; a compaction
  measures nothing (the frame measured its new labels before it).
  `MaxAtlasSize` is read at each but a stale-room compaction, which keeps
  the size its trial packed for. With no live entry the texture is freed.
  `Version` counts them. `MetricsVersion` moves on every rebuild and every
  frame that added entries. Once its buffers have grown a rebuild allocates
  nothing.
- **Failures.** A renderer call that throws leaves the atlas to be rebuilt
  whole, and the stage requests the next frame itself; the host's
  `MaxFailedFrames` stops a renderer that keeps throwing.
- **Lower labels left out.** The placer keeps a pending lower label at its
  last size for one pass only (`LabelPass`), and a pass that showed one
  asks for another: a lower label the atlas left out leaves the chart
  instead of showing as an empty pill.
- **Pending labels.** A pending label draws the texture its (source, key)
  last drew while that entry is still resident (`TryGetRect`), else
  `EmptyPill(look)`: an entry per look kept while any label is offered.
- **Looks** (`LabelLooks`): the Name pill (11 px at line height
  1.5, padding 2 x 6, radius 4), the CPA chips (a bold 11.5 px title on
  line 1, the 11 px figures on line 2, line height 1.25, padding 3 x 8, a
  1 px `--sev-danger` or `--sev-warn` border), `Vector` (the COG vector's
  tip label: 10 px weight 500, padding 2 x 6, a dark pill and light blue
  ink in every theme and size) and `RangeRing` (10 px bold ink, no box, a
  1 px clear edge so its empty pill has a size). The looks of the map's names
  (`MapCity`, `MapName`, `WaterName`) have no box but a halo (`HaloPx`, stroked
  under the letters and part of the measured box), the last in italics; no other
  look has one, and none letter spacing or a drop shadow. `LabelLooks.For(light, bigType)` gives
  the dark and `.theme-effective-light` tables, each also under
  `.map-container.big-type`. Colours come from the chart's theme
  (`ChartTheme`) at each rebuild. On the chart, `MapStyleLayer` (the
  session's `Style` layer) keeps them in step with the page:
  `IMapStyleLayer.SetBigType`
  (the page pushes `Settings.BigType`; it is recorded and replayed with the
  control state) picks the big-type looks, and a theme change picks the light
  or dark ones (`IGlBridge.IsLightTheme`, the `theme-effective-light` class)
  and redraws them in the new colours (`SetLooks`, `ThemeChanged`). Text sits
  on the alphabetic baseline CSS gives it, and runs of spaces collapse as in
  HTML.
- **Two atlases.** The map's names have a `GlyphAtlas` of their own
  (`texture: QuadRecord.MapNameTexture`, §6.4), with only the sources added to
  it. It adds at most `newPerFrame` (14) new labels in a frame, the rest in the
  next ones (a rebuild draws all there are in one), is at most `maxHeightPx` (1024)
  tall however long the chart is panned, and keeps no empty pill of its looks
  (`LabelLookSet.FirstOfMap`).
  Everything else here holds for both.
- **Texts cross** in a small array for a frame's new labels and a large
  one for rebuilds, so an incremental call does not marshal thousands of
  empty slots.
- **iOS.** Every canvas is released (`width = height = 0`) before the call
  returns, and no texture side exceeds `MAX_TEXTURE_SIZE`.
- **Drawing placed labels.** A layer draws its placed labels through
  `PlacedLabelBatch` (one per source, written from a Labels stage): a
  `GlyphTexture` quad per label at its placed box in `SceneSlot.Labels`,
  the pending fallback above, and a leader per moved label
  (`HasLeader`) from the anchor to `LeaderEnd` in `SceneSlot.CpaOverlays`,
  rewritten on a new `LabelPlacer.Version`, `MetricsVersion` or batch
  origin; a camera change while a leader is drawn rewrites the leaders
  alone (the quads do not depend on the camera). A source the
  placer never moves (no Distress or Danger label) passes a 0 leader
  width and gets no leader batch. A source whose
  labels belong to symbols it draws gives it an `IPlacedLabelStyle`,
  which moves each label's drawn anchor and tints it (the AIS names);
  the source invalidates the batch when that changes.
- **Transitions allocate nothing.** After warm-up, a source flipping its
  labels off and on, texts that change (new entries take stale slots, and
  compact within the largest atlas: bounded and amortised), and sources
  added and removed allocate nothing in the placer, the atlas or the batch,
  each alone and together; so do the labels toggle, harbour mode and the
  name zoom over 200 targets and 100 AtoNs, over AtoNs alone, every label
  going, and a camera change with a leader drawn. What each draws is in
  `LabelFlipTests`, `AisLayerTests`, `AtonLayerTests` and
  `PlacedLabelBatchTests`.
- **Stale room at the largest size.**
  - Every label with no free room looks through the whole list of stale
    slots (the rule under "Stale entries"), the new labels by priority, so
    none keeps another out of a slot that fits it.
  - A slot that goes stale reads again, in the same frame, every left-out
    label it could hold, and every left-out label once the stale share is
    due a compaction.
  - After a frame's labels and after every rebuild, while a label waits (in
    stale slots or the packing's waste), the atlas may try a repack of the
    live labels on spare shelves. The order: Distress, Danger, then every
    label that holds a slot, then the waiting ones, each by priority. So a
    waiting label that would only fit in place of one on the chart, a Warn
    label among names included, neither displaces it nor keeps another
    waiting label out.
  - It compacts when that repack keeps every label that holds a slot and
    takes at least one more in, so it takes no slot away.
  - It also compacts, over lower labels too, when the repack leaves fewer
    Distress or Danger labels out. This serves an alarm wider than every
    lower label's slot.
  - The compaction packs with the trial's code (`Pack`) in the same
    order, measures nothing and does not read the size again, so it holds
    exactly what was tried.
  - The compactions for the stale share and for growth use this order
    too: no waiting lower label, a Warn label among names included, goes
    before one that holds a slot in any compaction.
- **When it tries and compacts** (`AtlasRoomSchedule`).
  - A trial runs only when a repack may come out differently than the last
    one: a slot went stale or came back, a label was measured, a waiting
    one left, a label's priority changed, one moved up in the sources'
    order, or the atlas was rebuilt. A position update over an unchanged set of
    texts costs no trial and no wake, a text offered at two priorities
    included.
  - For lower labels it runs at most once per `RoomTrialHoldMs` (1 s), or
    `MinRoomCompactionIntervalMs` (200 ms) after a rebuild, and once more
    when a compaction held back is due. A change inside the hold is tried at
    its end, if a label still waits then.
  - For a waiting Distress or Danger label it runs in that frame, and
    compacts in it when it takes one more Distress label in, or every
    Distress and Danger label. No interval limits these: alarm texts that
    change every frame in a full atlas may compact it in each. A compaction
    that takes only some of the Danger labels in comes at most once per
    `RoomTrialHoldMs`.
  - For lower labels, a compaction that takes every waiting one in comes no
    sooner than `MinRoomCompactionIntervalMs` (200 ms) after the last room
    compaction. Each one doubles the interval, up to 5 s; the first one after
    a quiet spell sets it back. A spell is quiet once it is a second past the
    last hold (a trial's, or the 200 ms after any rebuild), and the interval,
    `RoomTrialHoldMs` and a second past the last room compaction; a trial
    that then leads to no compaction does not end it. Under steady churn in a
    full atlas that is one room compaction per 5 s. The compactions for the
    stale share and for growth and the full rebuilds come on top: they wait
    for no interval and lengthen none.
  - One that would still leave lower labels out comes no sooner than
    `OverflowRoomCompactionIntervalMs` (5 s) after the last room compaction,
    with one more try 200 ms after it, in the new order.
  - Until the next trial or rebuild the due time only moves earlier; these
    set it afresh. A change after an overflow compaction was held back is
    tried at the end of the hold, not at that later time.
  - The host arms its wake for a due compaction or the end of a hold
    (`IWakeSource`, `GlEngineHost.NextStageWakeMs`) and runs no frames
    meanwhile. The frame at that time tries again, whatever changed in
    between. Nothing is due while no label waits.
- **The full warning.**
  - It is a `LoggerMessage`, so it boxes nothing.
  - It counts the labels that wait for room. One too big for any atlas, or
    measured as nothing, is left out without it.
  - It logs once per spell. A spell ends once no label has waited
    for `FullRecoveredMs` (10 s), a rest without frames included, so texts
    churning at the edge log it at most once.
  - It waits while a compaction or a trial is due: the labels out may only
    be waiting for it, and its frame reports again. So the warning means the
    last trial found no room for them.
- **Other rebuilds.**
  - A full rebuild (a new ratio, new looks, a restore) packs by priority,
    then in the sources' order, whoever held a slot.
  - So a label holding a slot can still lose it when the live labels
    overflow: in a full rebuild, or to a Distress or Danger label, which
    takes a lower one's slot (never a pill's) or repacks over lower ones.
    A compaction may also pack the labels holding slots less closely than
    they lay, and leave out the last of them.
- See `GlyphAtlasRoomTests` and `LabelFlipTests`.
- **Label texts.** The own ship's vector label and the MOB line label
  take their strings from `RecentTexts`, the last eight used (a hit moves
  to the front): a figure
  flipping between values (1.0nm, 1.1nm) costs no string
  (`OwnShipLayerTests`, `WaypointLayerTests`, `RecentTextsTests`). The CPA
  chips and ring labels format a string only when their figures change.
- See `GlyphAtlasTests` and `glAtlas.test.mjs`/`glRenderer.test.mjs`.

### 5.4 Created textures

- **The primitive.** A plain 2D texture an engine layer owns and fills
  row by row from its own memory (`glTextures.js`): the radar picture
  (R8 cells and a colour table), and any later data or
  external-picture layer. It is generic: the bridge knows sizes, formats
  and rows, never what they mean. The tile pool and the atlases are
  separate and keep their units (§4.5).
- **Formats.** `TextureFormat.Rgba8` (4 bytes a texel,
  premultiplied alpha, as the renderer composites) or `R8` (1 byte, read
  as red: an index or a level a shader looks up). Both are
  sampled at the nearest texel and clamp at the edges, with no mipmaps. Storage is
  immutable (`texStorage2D`) and starts at 0.
- **Ids.** `GpuTexture.Id`, from 1, chosen in C# and never reused in the
  app, so a stale id never names another owner's texture.
- **Drawing.** A layer that draws a created texture brings a program of
  its own (the radar's looks its bytes up in the palette), which binds from
  unit 3 up (then unit 1 active again, §4.5) and includes the slot colour
  matrix (§5.5). Its record names the texture by id and the drawer looks it
  up when it draws: a batch whose textures the renderer does not hold (not
  made yet, or not again after a restore) is skipped, and draws once they
  are made, with no re-upload of the batch.
- **Size.** A side is 1 .. `MaxTextureSize()`, the GPU's
  `MAX_TEXTURE_SIZE` itself (not the atlases' 4096 cap). `GpuTexture`
  refuses a larger one (`ArgumentOutOfRangeException`), and the renderer
  makes nothing and answers false. A larger picture (an 8192-spoke radar
  on a 4096 GPU) is its owner's to split or downsample; the radar splits
  (§10.5).
- **GPU memory.** Storage the GPU has no memory for (`OUT_OF_MEMORY` after
  `texStorage2D`, read only there) makes nothing: `CreateTexture` answers
  false and `EnsureCreated` stays false, tried again at each call.
- **Rows.** `UpdateTextureRows` takes `rowCount` tightly packed rows of
  `width x bytes per texel`, uploaded as given (no premultiplication,
  `UNPACK_ALIGNMENT` 1 for the call), on unit 3. The span crosses as a
  `MemoryView` with no copy in C# (an `ArraySegment<byte>` such as
  `RadarPolarImage.RowRun` converts to it); JS copies it into one reused
  staging array (CPU memory, up to twice the largest upload). The upload
  format follows the storage (RED for R8, RGBA for RGBA8). Rows outside
  the texture or a length that does not match throw on both sides; a
  texture the renderer does not hold is a no-op.
- **Owners** use `GpuTexture(bridge, health, width, height,
  format)`, made after the host's `Mount` (before it, and after the
  renderer is gone, `MaxTextureSize()` answers 0 and the constructor
  throws `InvalidOperationException`). Each frame, before uploading:
  `EnsureCreated()` true means the texture is new and clear, so upload
  every row; otherwise `UpdateRows` the rows that changed. Nothing crosses
  while it is not resident. Both allocate nothing. `Dispose` frees what
  the GPU holds.
- **Context loss** takes every created texture: the renderer forgets them
  without deleting, makes none while lost (`CreateTexture` answers false)
  and drops their uploads. `GpuTexture` follows `IMapEngineHealth.ContextLost`,
  so on the restore's first frame (the host requests it) the owner's
  `EnsureCreated()` makes it again under the same id and the owner
  re-uploads everything. Unmount deletes the ones held. The renderer reads
  the GPU's limits again on a restore (another GPU, or software, may have
  taken over), so an owner whose texture could be over the new one asks
  `MaxTextureSize()` again while its textures are not resident; the radar
  splits anew (§10.5). A restored context with under 16 depth bits fails
  as one whose programs do not build (`RendererFailed`).
- See `GpuTextureTests`, `glTextures.test.mjs` and `glRenderer.test.mjs`.

### 5.5 Slot colour chain

- **One per slot.** `GlEngineHost.SetSlotColorMatrix(slot, chain)` sets the
  colour chain of every batch in a `SceneSlot`, whatever its program, and
  redraws (the picture changes though no batch did); it forwards to
  `IGlBridge.SetSlotColorMatrix`. A chain is one to
  `ColorMatrixLayout.MaxStages` (4) stages of 20 floats, each a 4 x 5
  matrix row by row as SVG's `feColorMatrix` `values`, on straight colour
  in 0..1, offsets in 0..1. `ColorMatrixLayout.Identity` (the start of
  every slot) turns it off.
- **One path** (`glColorMatrix.js`). Every fragment shader includes
  `COLOR_MATRIX_GLSL` and ends with
  `if (u_batch.w > 0.5) o_color = applySlotColor(o_color);`: the colour is
  unpremultiplied, run through the stages in turn, clamped to 0..1 after
  each as a CSS filter chain clamps after each function, and premultiplied
  again. A shorter chain is padded with identity stages; the shader runs
  stages up to the slot's last that is not the identity
  (`u_colorStages`, a uniform branch), so the night chain alone costs one
  stage per fragment. The radar program (`RADAR_FS`) does the same. Per
  batch the drawer sets `u_batch.w` (1 when the slot has a chain) and
  uploads the slot's chain (`u_colorMatrix[4]`, column-major mat4s,
  `u_colorOffset[4]` and `u_colorStages`) only when that program holds
  other values.
- **Stamps.** Each slot's chain carries a stamp naming its values (all
  four stages, padding included): a set with the values another slot
  holds takes that slot's stamp, other values a new one, and a stamp's
  values never change. A program remembers the stamp it holds, so slots
  that share a chain upload once per program, not at each slot change in
  the draw order. A slot at the identity costs no upload and no fragment
  work; a steady frame uploads no chain.
- **Composing** (`Render/ColorChain`). A CSS filter chain (`brightness`,
  `contrast`, `saturate`, `sepia`, `hue-rotate`, the Filter Effects 1
  matrices), with a colour multiplied in where one is (`Multiply`, CSS
  `mix-blend-mode: multiply`), becomes stages that are exact, folding
  whenever that provably is: a function folds into the current stage when
  that stage maps the whole colour cube into the cube (checked at the
  cube's corners, where an affine map's range lies), so the clamp between
  them is a no-op, and starts a new stage otherwise. The night chain is
  one stage, with the wash too; each of the chart filter's `contrast`,
  `saturate` and `brightness` above 1 costs one; the longest chart chain
  (all three boosted, then the night) is four. A chain that would need
  more folds the rest into its last stage. Composition is double, narrowed
  once; it allocates nothing. The chain touches only drawn fragments,
  so a non-zero alpha offset (`m[19]`) does not fill the gaps, which show
  the background colour (§9).
- **Who sets it.** `Layers/Charts/SlotColorFilters`: the chart filter, then
  the night chain, on `BaseCharts` and `ChartOverlays`; the night chain alone
  on `WeatherTiles` and `RadarSweep`. On the chart page `BaseCharts` also has
  the night wash between the two (`#b05a40` multiplied in). Icons, labels and
  tracks keep their C# night palettes, so the alarm colours are never
  filtered. Each slot is sent only when its floats change.
- It is the renderer's state, not the GPU's: it survives a context loss,
  and the restored programs take it at their first batch of the slot. C#
  sends it once per change. A slot out of range, or a length that is not
  one to four whole stages, throws.
- **Accuracy.** Against a CSS evaluator that clamps after every function
  the stages match within float32 over the slider range, with and without
  night (`ColorChainTests`); against Chromium's own filter functions on a
  16-step cube (`fixtures/css-filter`, written by
  `OnaPlotter.UiTests/css-filter-oracle.mjs`) within 3.5 / 255, Chromium's
  8-bit rounding between functions, where one folded matrix misses a
  boosted filter by more than 100 / 255.
- See `glColorMatrix.test.mjs`, `glRenderer.test.mjs`, `ColorChainTests`.

## 6. Labels

### 6.1 Sources

- `ILabelSource` exposes three things:
  - `LabelVersion`, which changes whenever the candidates may differ;
  - `LabelCandidates`, most important first;
  - `DangerCount`.
- `DangerCount` is the length of the **Danger prefix**. The prefix holds
  every Distress and Danger candidate and every candidate whose symbol is
  protected (`ProtectsSymbol` with a symbol size). It may hold others.
- Keys are `long`, unique per source, and never reused for another thing.
- `AisLabelCandidates`' first four tiers (beacon names, alarm chips, alarm
  names, alarm symbols) are exactly its prefix.

### 6.2 Placer

`LabelPlacer.Tick(t)` runs once per frame in the Labels phase.

- **Danger stage.** It runs on every Tick in which `MapCamera.Version`, a
  source's `LabelVersion`, the `MetricsVersion` or the source set changed.
  It is unbudgeted but capped.
  - It reads only each source's Danger prefix, so its cost follows the
    alarms, not the names.
  - It places the Distress labels first, then the Danger labels, for that
    frame's camera.
  - A Danger candidate or protected symbol after the prefix is not placed
    and counts in `InvalidCount`.
- **Lower pass.** A budgeted pass over the lower labels starts when the
  camera, the data or the metrics changed, or the camera settled, and at
  least 200 ms **of frame time** have passed since the last pass started.
  - The 4 ms budget per Tick is measured on the injected tick source, and
    it covers only the lower labels.
  - A label counts as off screen, unmeasured, when its anchor lies farther
    outside the viewport than `LabelPass.FarOutsidePx` plus its offset plus
    the widest its text can be. Every other label is measured, and placed
    when its box touches the viewport, so a label comes into view at the
    same pass whichever way it was left out. The symbols of marks and the
    Danger stage are read without this bound.
  - A started pass always publishes. The one exception is a Distress or
    Danger key the Danger stage has not seen before: it may discard the
    running pass, once per published pass.
  - A wanted pass the interval holds back costs no frames:
    `NextWorkMs(t)` gives the frame time it may start, the host arms its
    wake for it instead of asking for frames, and the frame the wake brings
    starts it. `NextWorkMs` is `t` while the next frame has work, null at
    rest.
- **Latency.** A Distress or Danger label shows in the frame that first
  sees it (2 frames at most). A lower label follows within 200 ms plus one
  pass (and, after a wake, the frame it brings).
- **Priorities.** `LabelPriority.Distress` (SART, AIS-MOB, EPIRB, MOB)
  ranks above Danger. Distress symbols and labels are hard obstacles.
- Ordinals count every candidate of every source in reading order, so the
  two stages agree.
- After warm-up the placer allocates nothing, a source flipping its labels
  off and on or added and removed included.
- A2 does not need to call `Settle` after programmatic moves for labels to
  update. `BoundsChanged` stays a gesture-end event.
- With label metrics, the host owns the placer (`GlEngineHost.Labels`).
  Without them, the map has no labels and `AddLabelSource` throws.

- `Place` and `PlaceMajor` rank below all of these and are the map's names',
  which the placer does not see (§6.4).

### 6.3 AIS labels (`AisLayer`)

- The AIS layer's source is `AisLabelCandidates`, rebuilt in its Layers
  stage (so the atlas measures new texts in the same frame): for the
  harbour mode, the labels toggle, the open warning chip and the camera
  zoom, the zoom read only while no gesture runs.
- Distress (SART, AIS-MOB, EPIRB) and Danger (the CPA alarm band) are its
  Danger prefix and pass every chart-wide gate, so they are never hidden.
  The beacon is the controller's classification (`AisVesselStatic.Beacon`,
  from `AisSart`, the test that raises the SART alarm); the label and the
  marker's bullseye both read it.
- Its Labels stage draws what the placer placed through a
  `PlacedLabelBatch` at `AisLayer.LabelOrder` (under an active MOB's
  `WaypointLayer.MobOrder`). As its `IPlacedLabelStyle`, a name or symbol
  label is drawn from its marker as written this frame (so it never lags
  a moving target by a placement pass) and a name fades with the marker
  (`TryResolve`, then `AisScene.Opacities`); a CPA chip stays as placed,
  opaque. Leaders are 1.5 px in the alarm red.

### 6.4 The names of the map (`Engine/Layers/Charts/MapNames`)

The vector base map's names (§8.6). They must never delay, move, hide or crowd
out another label, so they share nothing with those:

- **An atlas** of their own, so a view full of names takes no room, no rebuild
  and no `MetricsVersion` of the labels'.
- **A pass** of their own (`MapNamePlacer`, a `LabelPass`), in the Labels phase
  after `LabelPlacer.Tick`, around the boxes it has placed and the symbols of its
  sources. 2 ms of a frame at most, none in a frame in which the placer has
  labels left, and at most one every 200 ms; it wakes the host as the placer does.
  The placer does not know of it: what it places is the same in every frame with
  names and without (`MapNamesTests`).
- **A slot** of their own (`SceneSlot.MapNames`), over the charts and under
  everything else. A name that rides under a label until the next pass hides
  nothing. No slot chain touches it: the names' ink and halo are CSS tokens
  (`--map-name-*`) that night mode redefines.

**Which names** (`MapNameList`, `OsmBaseNames`): those on the tiles drawn, from
the zoom of their class on, within a circle a quarter wider than the view; sorted
by class, rank and, for rivers, the length of their course; one of equal texts
within the view's shorter side; at most 200, of a city's quarters and of brooks only
a few. A river's name goes to the piece of it that is nearest the middle of the view
and clear of the names before it. Names whose anchor lies on a tile that a base
chart above the map draws (`TileLayers.IsCovered`) are left out: not by that chart's
bounds, as the map shows through where it has no tile. A tile that stands in for
others while they load counts, so a name in a hole of the chart is away until the
hole is known. The names are drawn opaque, whatever the opacity of the map's layer.

A city, town, island or harbour whose place another layer's label takes goes one step
up or down (`LabelCandidate.AsideYPx`) before it is dropped; it does not make way so
for another name of the map.

**When.** They are on the chart whenever the vector map is; the AIS labels switch and
harbour mode, which hide the names of vessels and marks, do not touch them. The list
is made anew in the Layers stage when `TileLayers.BaseVersion` (the tiles of a vector
layer or a base chart, or their order), the zoom or the viewport changed, or the view
moved by half the margin; never while `GlEngineHost.IsCameraBusy`, whose first frame
at rest it asks for, and at most every 200 ms. For tiles alone it waits while others in
view are being decoded, up to 1.5 s (`LongestWaitMs`). The list keeps its
`LabelVersion` when it comes out the same. A frame without a change costs a few
comparisons, one without a vector layer a check.

**Harbours twice.** While the marine POI layer shows marinas or harbours with their
names (`IHarbourNames`), the map leaves out that kind; docks it always has.

**A failure** in the list, the names' atlas or the pass is caught (`MapNames.Guard`)
and logged once: a stage that throws would fail the frame, and three of those the
chart (§2.2). The names go, and come back when the vector map is next switched on.

## 7. Hit testing

- **One path.** `GlEngineHost.HitTest(point, pointerKind)` begins a
  `HitTester` query and asks every registered `IHitSource`. The winner
  follows `HitResult.Beats`, a total order:
  1. any hit beats a miss;
  2. the higher slot;
  3. then the nearer drawn geometry;
  4. then the higher batch order, then the later handle, then the higher
     key;
  5. then the kind, then the segment.

  The handlers of one `Gesture` or `HoverChanged` share the answer to the
  same question: it is tested once, and anew after a camera move or a
  change of the sources inside the event, not after a change of a layer's
  data: the answer is what the event hit. A layer asks for itself and
  passes no result on. A lost context ends the hover
  (`HoverChanged(null)`). A source that throws is logged, once until a
  test goes well again, and passed over: the others still answer.
- **Targets.** A finger or a pen gets the 44 px floor (`MinTargetPx`). The
  mouse takes what is drawn plus 1 px (`MouseTolerancePx`). Every query
  names its pointer. A source rejects by bounds with the tester's own
  reach (`HitTester.ReachPx`) around its world point (`HitTester.World`).
  - An icon is its sprite rect.
  - A line is its stroke. A single point is a dot of the given diameter,
    hit by distance.
  - A fill is its inside, by the even-odd rule over rings, with no slack
    for a finger: an area is no small target, and slack would answer a tap
    beside it.
  - Bad positions (NaN, infinite) never hit.
- **`HitTarget`** is (slot, order, `BatchHandle`, `long` key). For a
  `ChunkedBatch` it names the stream's own handle.
- **The top slot wins first.** Among the features within reach, a higher
  slot beats any lower one however near the lower one is; distance decides
  only within a slot. So a layer whose symbols must win a tap (a MOB, the
  own boat, a marker) draws them in a slot above the lines beside them.
- **MOB.** An active MOB's disc is drawn and hit in `SceneSlot.Labels`
  at `WaypointLayer.MobOrder`, above every label and icon, so a tap
  within reach of a MOB and anything else picks the MOB; its ping, and a
  cleared MOB, are on top of `SceneSlot.Icons`. Its labels are
  `LabelPriority.Distress` with the disc as their protected symbol.
- **Anchor move handle.** In move mode the anchor's handle is drawn and
  hit in `SceneSlot.EditHandles`, above a MOB, the own boat and every
  marker, so a press on it takes the handle (§10.4); only a drawn handle
  is hit.
- **GL History** follows this rule. Its segments (`Tracks`) and its boat
  and playback markers (`Icons`) are hit sources; a round marker or a dwell
  dot is a single point of its drawn diameter. A finger on a track within
  22 px of a marker takes the marker. Between two segments the nearer one
  wins. The depth readout is the nearer end of the segment under the
  pointer.
- **Polylines** have one storage: spans of `WorldPoint`. It is what layers
  write `LineRecord`s from (`Polylines.WriteRecords`) and what they offer
  to `HitTester.TestPolyline`.
- Allocation free; see `HitTesterTests`, `HitResultTests` and
  `FrameStagesTests`.

## 8. Tiles

### 8.1 `MapFrame` owns all tile state

- It owns the cache, request ids, failures, retries, cancels and swaps.
  It delegates to `TileRetryPolicy`, `OriginLinks` and `SwapCoordinator`.
  `TileCache`, `TileRequestIds` and the calibrator are internal.
- Host calls:
  - `AddChart(source, chart, rings, urlTemplate, policy = SwapPolicy.Coverage,
    kind = TileSourceKind.Texture)`
  - `RemoveChart(source)`
  - `ReplaceSource(current, next, urlTemplate, nowMs, chart?)`
  - `CancelReplacement(source)`
  - `SetActiveChart(source?)`
  - `OnTileLoaded(id, w, h, page, pageLayers, nowMs)`,
    `OnTileFailed(id, httpStatus, nowMs)`; for a source of data also
    `OnTileArrived(id, out key, nowMs)` and
    `OnTileLoaded(id, bytes, nowMs)` (§8.5), and after `Invalidate`
    `Restore(key, bytes?, out id)` (§9)
  - `Invalidate()`, `Tick(nowMs, cameraBusy)`, `OnNetworkOnline(nowMs)`.
    `cameraBusy` is true while a gesture runs (`!Gestures.IsIdle`) or an
    animated move (`GlEngineHost.IsCameraAnimated`, set by `ViewLayer`).
- Read-only: `NextWakeMs`, `IsOffline(source)`, `GridPhaseMs`,
  `IsSwapPending`, `IsSwapStalled(source)`, `CoverageOf(source)`,
  `TextureBytes`, `InFlightTiles`, `IsOverBudget`, `SelectCount`,
  `RetainCount`, `StateOf(key)`, `IsVisible(key)`.
- Construction: `new MapFrame(camera, budget, sink, gridPhaseMs = null)`.
  `gridPhaseMs` is the wake grid's offset, in [0, `RefreshMaxMs`). Null
  draws a random offset, so devices reloaded together don't hit a server
  in step.
- Each source's URL template resolves once, at `AddChart` or
  `ReplaceSource`, to its origin (`UrlOrigin.Of`, the browser's URL
  parsing rules). The link state is kept per origin, as a small int id.
- **Tile zoom** is the rounded camera zoom plus the source's
  `ChartTileSource.ZoomOffset`: 0, or -1 for tiles made to be shown
  512 CSS px wide. A source's `MinZoom`, `MaxNativeZoom` and `MaxZoom` are
  tile zooms.

### 8.2 `IMapFrameSink`

Nothing allocates per call. Spans are valid only during the call.

- `SourceAdded(source, urlTemplate, kind)`, once per source. The template
  uses `{z}`, `{x}` and `{y}`; `kind` says what the renderer does with a tile
  (§8.5).
- `SourceRemoved(source)`: a real removal. JS drops the template, and the
  host destroys the layer's batch in the same frame. It is also sent for a
  dropped staged replacement.
- `SourceSwapped(old, next)`: `next` is the chart's handle from now on.
  JS drops the old template. The layer and its batch stay. No
  `SourceRemoved(old)` follows. In the same frame come the old source's
  `CancelTiles`/`FreeTiles`, then `DrawChanged(next)`.
- `RequestTiles(Span<int>)`: records `[id, source, z, x(wrapped), y]`.
  The visible tiles of every chart come first, then ring tiles (§8.3,
  Order), per chart nearest the centre first. A tile shown in two world
  copies is requested once.
- `CancelTiles(Span<int>)`: JS aborts the fetch, drops the tile if it is
  decoded and waits for its upload, and sends no reply.
- `FreeTiles(Span<int>)`: freeing an id JS doesn't hold is a no-op.
- `DrawChanged(chart)`: rebuild the batch from `Selection.Draw`.
- **Re-entrancy:** a callback may read but must not call into the frame.
  Every entry point throws while a callback runs. JS replies are always
  asynchronous.
- The camera is not part of the sink. The host exports it itself (§3.3).

### 8.3 Requests, failures and the link

- **Fetch timeout.** Every tile fetch has `MapFrame.FetchTimeoutMs`
  (15 s), the same number as `glTiles.js`'s (`GlInteropParityTests`). On
  expiry JS aborts and replies `OnTileFailed(id, 0, now)`. The timer runs
  from when the fetch is issued, not while the tile queues, and ends once
  the file is there.
- **Fetch queue.** JS fetches in the order of `RequestTiles`, at most
  `MAX_FETCHES` (24, `MapFrame.FetchesPerOrigin`) at a time per origin; the others wait in that origin's
  queue. The cap is per origin so that a server that hangs does not keep
  another's tiles waiting. To the engine a queued tile is in flight. A
  cancelled one leaves the queue without a fetch, and a context loss or
  disposal empties it.
- **Order.** The visible tiles of every chart go out before any ring tile.
  `MapFrame.RingsMayGo` is the one rule for rings. They go out when both
  hold:
  - The camera has been still for `RingSettleMs` (250 ms, longer than the
    pause between two wheel steps). Only a gesture or an animated pan, zoom,
    fit or fly counts as moving. Following the boat and turning (course-up,
    eased or not) do not, so rings load under way.
  - No visible tile of any chart, staged ones included, is in flight for the
    first time. A tile that failed before (404, a retry, a refresh) or sits
    on an offline origin holds nothing. A ring tile in flight that came into
    view counts as visible. A tile that hangs holds the rings once, for its
    time in the fetch queue plus one fetch timeout.

  Rings go out in portions: at most `RingPortion` (12) ring tiles are in
  flight per origin, half of its fetches. So the tiles a pan or another chart
  brings into view find fetches free and wait behind one portion at most, plus
  tiles that were in view themselves and are still loading. An origin that
  hangs keeps only its own rings waiting.

  A chart owes its rings until all of them are sent. The reply that makes
  room or ends the hold asks for a frame, which sends more; the settle time
  ends by `NextWakeMs`. No frame polls for it.
- **Uploads.** Decoded tiles queue in `glTiles.js`. Each frame uploads the
  first of them before the engine runs, until 2 MB or 4 ms are reached (at
  least one tile), and replies `OnTileLoaded`; JS asks for another frame
  while the queue holds any. At most 24 bitmaps are held at a time, the
  other files wait undecoded. A hidden page has no frames and uploads at
  once. See `glTiles.test.mjs`.
- **Ids.** There is one id per request, which also names the texture. Ids
  are never reused while live and keep counting across `Invalidate`. A
  reply for a retired id is stale. A stale `OnTileLoaded` gets an immediate
  `FreeTiles([id])`.
- **Cancelling.** Every Retain cancels the in-flight requests whose tile
  left the retained set (Visible ∪ Ring ∪ Draw of every chart).
- **States.** Tiles have three states: Pending, Loaded and Failed. Only a
  Pending tile borrows an ancestor.
- **A 404 on a visible tile** marks it Failed, with no fallback.
  - Under Coverage it is not asked again while retained. Two visible 404s
    at the cap, with no load at the cap in between, downshift the chart (not
    a source of data, whose zooms are known).
  - Under Freshness it is asked again `RefreshBaseMs` (30 s) after the
    404, doubling up to `RefreshMaxMs` (480 s).
- **A 404 on a ring tile** stays Pending.
- **An unusable tile** (`TileReply.Unusable`: damaged, or too large) is
  Failed, in the view as in the ring, and not asked again while retained. It
  neither downshifts the chart nor counts towards offline.
- **Any other status** (0, 5xx, 429, 403…) leaves the tile Pending. It is
  retried at 1, 2, 4, 8 and 16 s, then on the 30 s wake grid.
- **Wake grid.** Every long wait is due at the next point strictly after
  the failure on `GridPhaseMs + k · interval`, where every interval is
  30 s · 2^n.
- **Link down, per origin.**
  - After 5 status-0 failures in a row, with no load or HTTP answer from
    that origin in between, the origin is offline.
  - Its requests are then cancelled but for the 24 oldest, whose fetches may
    be under way. The others would each wait for a fetch timeout in the
    fetch queue, with the probe behind them. They are held like the origin's
    other tiles, make no demand, and go out when the origin is back.
  - It then gets one probe at a time, on the grid: first at 30 s, doubling
    to 240 s while the view is still. A demand probe (a visible tile newly
    held) goes at the next 30 s point. A lost probe is retried at the next
    30 s point.
  - A load or HTTP answer from the origin ends its offline state.
    `OnNetworkOnline` (the browser's `online`, the page shown again) ends
    it for every origin.
  - `OnNetworkOnline` also cancels every request in flight, and the next
    `Tick` asks anew: in a link that died they hang until their timeout, and
    would take the origin offline again. One that is only slow can't be told
    from one that hangs.
  - The service worker marks its offline responses `X-Ona-Offline: 1`, and
    `glTiles.js` reports them as status 0.
  - The link state survives `Invalidate`.
- **`NextWakeMs`** is the earliest of:
  - a due retry or refresh of an online origin;
  - the next probe of an offline origin that holds a tile and has no probe
    in flight;
  - a swap deadline;
  - the end of the settle time, while a chart owes its rings;
  - otherwise null.

  A held ring tile's retry does not count: it goes out with the rings.

  After every `Tick(t)` it is null or later than `t`. A seeded fuzz test
  holds this over three origins with dead-link spells.
- **Caching.**
  - A chart re-selects only when the camera `Version`, its metadata, its
    rings or a draw-list dependency changes.
  - It reports a change only when its tile sets or its draw list actually
    changed.
  - Swap checks run on replies, on a staged re-selection and once at the
    deadline.
  - A frame with nothing new does nothing and allocates nothing.
- **Texture budget.** `TileBudget.For`: 96 MB, 48 MB on a slow client, of
  GPU memory really allocated. JS keeps tiles as layers of 16 MB pages, one
  tile size per page, and each reply names the page. A page's memory comes
  back only when its last tile is freed, so over budget `TileCache` evicts
  the least recently used page that holds no retained tile, whole. A
  retained tile is never evicted: with one on every page the frame stays
  over budget (`IsOverBudget`).
- **Rings.** `TileBudget.RingsFor(chartCount, camera, chart)` runs on
  settle, resize, a chart-list change and after a downshift. Only drawn
  charts count. A tile's price is `ChartTileSource.RingTileBytes`, its
  texture's bytes unless whoever draws the source sets another.

### 8.4 Source swap

- A URL change is always a new handle, through `ReplaceSource`. The staged
  source requests its visible tiles only, while the drawn source keeps
  drawing.
- **Coverage** (charts): the staged source takes over when at least one
  visible tile is loaded and it covers what the drawn one has. A 404 never
  counts as covered.
- **Freshness** (weather frames): it takes over when its share of visible
  tiles that are in (loaded, or 404 as no data) is at least the drawn
  one's.
- It takes over as soon as it is complete and covers. From
  `SwapTimeoutMs` (10 s), it also takes over when it covers without being
  complete.
- A `ReplaceSource` while another is staged is queued. `IsSwapStalled` is
  true when the staged source is past its deadline, cannot take over, and
  nothing is in flight or retrying under 5 failures.
- **Rules for its callers:**
  - Label the step or edition from the drawn handle.
  - Step weather only while no swap is pending.
  - Check `IsOffline` before re-staging a stalled swap.
  - `CancelReplacement` keeps the drawn chart. `RemoveChart` removes the
    chain.

### 8.5 Sources of data

`TileSourceKind.Bytes`, for vector tiles; the kind is the source's and its
replacements', and everything else of §8 holds for both kinds.

- **Hand-over.** `glTiles.js` fetches such a tile as any other, holds the
  file and tells its length (`TileBytesReady`). The host rents a pooled buffer
  from `Vectors` (`VectorTileStore`), has the file copied into it
  (`TakeTileBytes`, a span the renderer fills) and queues it for decoding. A
  file over `DecodeLimits.MaxBytes` (8 MB) is dropped by the renderer, which
  replies `TileReply.Unusable`. A cancel, a free and a lost context let go
  what the renderer and the store have of the tile.
- **In two steps.** `OnTileArrived` when a tile's file is here, `OnTileLoaded`
  with the memory it takes once it is decoded, some frames later, or
  `OnTileFailed` with `TileReply.Unusable`. In between the tile is in flight:
  it may be cancelled, it holds the rings, and it is not asked for again.
- **The link** hears from the file, not from the decoding: an arrival is the
  origin's answer. What has arrived is neither dropped with the queue when the
  origin goes offline nor asked anew on `OnNetworkOnline`, and its decoding
  does not end an offline spell that began meanwhile.
- **Budget.** Such a tile counts, in the same `TileBudget`, by the bytes of
  its records in every copy, as a page of its own. One with nothing to draw
  counts 0 and is loaded all the same.

### 8.6 Vector layers (`VectorTiles`)

A vector layer is a `TileLayer` like the others: `TileLayers` numbers its
sources, plans its rings, counts it among the charts and makes it the active
one, swaps and removes it. Its batch is only its key; its tiles are drawn by
`GlEngineHost.VectorTiles`.

- **Pyramid** (`VectorTiles.SourceOf`): 512 CSS px tiles, `ZoomOffset` -1,
  always four zooms past the last with data (`OverzoomLevels`): shapes do not
  blur, so the helm's upscale setting has no say.
- **Decoding** (`VectorTileDecoder`) takes 10 ms of a frame, 3 ms under a
  gesture or an animated move (by the `tileBudgetClock`, §2.4), a step at a
  time: mostly well under a millisecond, a few for indexing a large file and
  for one large polygon. One tile is in work and is never broken
  off for another; `VectorTileStore.PickNext` chooses the next, those in view
  first. Of a feature no style rule draws only the tags are read. At a polygon
  of more than 5000 points it waits for the camera to
  rest, and the others with it. Following the boat and turning are no such
  move.
- **No stall.** Tiles being decoded, or waiting for a gesture to end, are in
  flight; a frame with such work counts as progress for `TilesStalled`.
- **Batches** (`VectorTileBatches`): per tile the areas
  (`IndexedTriangles`, one coverage group) and the lines, relative to the
  tile's corner. They stay while the tile is resident, hidden while it is
  not drawn, so a pan or a zoom back uploads nothing. A tile seen in two world
  copies has batches for each. The tile's eviction, cancel or source removal
  destroys them.
- **Names** (`NameReader`) are read of a tile once its geometry is made, in
  the same steps and time, and kept with its batches: they go with the tile and
  outlive a lost context. Of a feature only the tags that matter for its name are
  read, and what is far larger than real tiles have it goes without a name
  (`NameReader`'s limits). A point, and the middle of a line that comes whole (bays,
  sounds), belongs to the tile it is in; a river has a name per tile, and is a
  brook without an area of water round that name (`RiverAreas`, from tile zoom 9 on).
  The text is the place's own name in Latin letters, or the English one where that is
  several names in one. `MapNames` draws them (§6.4).
- **The look** (`OsmBaseStyle`) is a nautical chart's: plain land, a dark
  coast line as the clearest line, piers, ferries, and few, faint roads; no
  woods or fields, which were most of the points of heavy inland tiles. The
  water is one greyed colour, neither the white nor the clear blues that charts
  give deep and shallow water: the tiles have no depths, and no style rule may
  look as if they had.
- **What dries** lies over the sea, which reaches to the high water line: tidal
  flats (`wetland`, from zoom 7) in the green of marshes, sandbanks and rocks as
  pale as beaches. OpenStreetMap has them for some coasts and not for others, so
  flats that are missing mean nothing: only a nautical chart tells what dries.
  Other waters lie over the marsh around them, so flats in a lagoon mapped as a
  lake (Venice) are not seen.
- **Outlines** (`PolygonOutlines`) run round all the waters of a layer
  together. The sea, a river and a harbour basin are polygons of their own;
  where they meet is no shore, and gets a line in the water's colour that closes
  the seam. Around all but the sea it is thinner where the water is narrow, so a
  ditch is not a bold line. None runs along a tile's edge, nor along the
  slits that zoom 6 tiles have in the sea where its pieces were cut. The
  work is done in steps like the rest, and a tile that takes far more of it than
  real ones do gets its lines round every polygon.
- **Colours** are the light or the dark palette of `OsmBaseStyle` by the
  page's theme, or its night palette, whose colours are far apart in brightness
  because the night chain (§10.0) dims them as it does images and leaves little
  contrast; times the layer's opacity, written into the records. A change
  exchanges them in the tiles drawn, in the others when they are drawn next.
  At an opacity below 1 a road shows the land under it.
- **Rings** are priced (`ChartTileSource.RingTileBytes`) by the mean of the
  tiles in view, in both copies, once the view is complete; at a new tile zoom
  first by the heaviest tile known (4.4 MB). So a coast of thousands of
  islands (the Baltic archipelagos at zooms 8 and 9) has no tiles loaded
  beyond the view, and a pan there shows coarser stand-ins at its leading
  edge until they are decoded.
- **Failures.** A tile that does not decode, or whose decoding throws, is
  logged and left out (`TileReply.Unusable`); the frame goes on.
- **The address.** Five tiles in view missing (404) within 30 s raise
  `AddressDoubted`, at most once in ten minutes. With
  `GlEngineHost.NetworkOnline` it is what `MapSession` has the app
  look the tile address up again on; a new one comes as a source swap (§8.4).

## 9. Context loss

- **While lost:**
  - no ticks;
  - the wake timer holds only the restore deadline,
    `GlEngineHost.ContextRestoreTimeoutMs` (10 s of frame time) after the
    loss (JS runs its wake timer while lost for it);
  - pointer records and tile replies dropped;
  - the textures gone: the tile pages, both atlases and every created
    texture (§5.4), whose owners make it again after the restore.

  JS keeps the URL templates and the slot colour chains (§5.5).
- **Background.** The context is opaque (`alpha: false`), so the
  compositor need not blend the chart over the page. Every draw clears to
  the CSS `background-color` of the renderer's own element, read at mount
  and after a `class` change on any element around it, which also redraws
  at once: C# has no part in it. An opaque canvas without a picture is
  black, so the canvas is see-through (`opacity: 0`) before the first draw
  and from a loss to the first draw after the restore.
- **Restore deadline.** A context still lost at the deadline gets one
  restore request (`IGlBridge.RestoreContext`) and a new deadline; still
  lost then, the engine raises `Failed`. A restore before a deadline
  disarms it (`GlEngineHostTests`).
- **The page hidden** (`GlEngineHost.SetPageHidden`, which `MapLifetime`
  drives from `IPageVisibility` for the chart and History alike). A
  background tab runs no frames, and a sleeping tablet freezes the page and
  may hold the restore back until it wakes, so hidden time counts for
  neither deadline:
  - nothing is reported while hidden: no restore request, no `Failed`, no
    `TilesStalled`;
  - shown again, a context still lost gets the whole restore deadline and
    its one restore request again, also after `Failed`. Browsers give
    contexts back at the show, so each show is a new try: `Failed` needs
    both deadlines to pass in one visible stretch, and a page switched
    away from more often keeps asking, its chart blank;
  - otherwise the tiles get a whole stall window, origins offline and
    waits after transient failures end, and requests in flight start anew,
    as on `online` (§8.3), so tiles the sleep cut off are requested in the
    first frame.

  See `GlEngineHostTests` and `MapLifetimeTests`. The page's own part of
  a resume is §9.2.
- **On restore**, in this order:
  1. `SpriteAtlas.Invalidate()`;
  2. `SceneBuffers.MarkAllDirty()`;
  3. `MapFrame.Invalidate()`;
  4. `VectorTiles.OnContextRestored()`: the scene has the records of the
     vector tiles and the store the files not decoded yet, so the frame is
     given each back (`MapFrame.Restore`) under a new id, loaded or arrived.
     Nothing of them is fetched, so they show again also offline; the tile in
     work starts over. `Restore` throws at any other time: what was uploaded
     before a loss is gone;
  5. the camera export invalidated;
  6. `MapCamera.ReportBounds()` (`BoundsChanged` at once);
  7. a frame requested;
  8. `ContextRestored` raised, on which the `GlyphAtlas` marks itself for a
     rebuild in that first frame's Glyphs phase. A `GpuTexture` lost its
     texture at the loss already; its owner's stage makes it again in that
     first frame (§5.4).

  The timer is re-armed after that first frame. Replies from before the
  loss are stale.
- **Health** (`IMapEngineHealth`):
  - `FirstFrame` on the first draw with a visible viewport;
  - `ContextLost`/`ContextRestored` once the engine has stopped or
    restored itself;
  - `TilesStalled` once, when requests are in flight and none completed
    for 20 s;
  - `Failed` once per failure, `HasFailed` standing until `Recovered`;
    `Failure` says why: `NotLoaded` (the module, or the timeout),
    `NoWebGl2` (the module loaded, the browser gives no fitting context:
    `WebGlUnavailableException`) or `Stopped` (everything after that);
  - `Recovered` once a failed engine draws again (§2.2), after a restore
    as after frames that threw. A map that never started does not recover.
- **Creating it.** `MapEngineFactory` (`CreateAsync` for the chart,
  `CreateHistoryMapAsync` for History) imports the renderer and creates its
  GPU context within `GlLoadTimeout` (12 s). It never throws for a browser
  without WebGL2, an import that fails or a hang: the map is then created
  without a renderer (`MapLifetime` with a null bridge), so its surfaces
  take every call and draw nothing, and its start raises `Failed`. A late
  load is let go, and an import that failed or timed out is tried again by
  the next map. A context rendered in software is accepted: a slow chart
  beats none.
- **On `Failed`**, at the start (no renderer, a start that throws in
  `MapLifetime.Start`) or later (`MaxFailedFrames`, `OnRendererFailed`,
  the restore deadline), the page shows `ChartUnavailable` in the map's
  area: what is wrong and what to do, by `Failure` (check the connection;
  update the browser or turn on hardware acceleration; wait, reload or
  restart the browser), and that everything else goes on working. Nothing
  reloads by itself: a reload could lose what the helm is editing, and
  ends on an error page while the server is down. The notice's Reload
  therefore asks first (`onaReloadWouldFail`, index.html) and stays,
  saying so, when the server does not answer. On the Map page
  the relative plot stands in beneath the message (§9.1), which can be
  closed. On `Recovered` both go and the chart shows again.

  See `MapEngineFactoryTests`, `MapLifetimeTests` and
  `MapPageEngineHealthTests`.

### 9.1 The Map page while the context is lost (`MapEngineRestart`, `Map.EngineHealth.razor.cs`)

- The page subscribes to `ContextLost`, `ContextRestored` and
  `TilesStalled` once the map is initialised (not when it was left during
  the init), and unsubscribes first thing on dispose.
- **While lost:**
  - `MapEngineRestart.ContextLost` is true. The page shows
    `RelativePlotFallback`, a sibling of `#mapDiv` inside `.map-viewport`,
    and `.map-container` carries `chart-engine-lost`.
  - Each data tick, after the chart's own pushes and in its own
    try/catch, builds the page's one `RelativePlotModel` in this order:
    1. `Begin`, with the own ship from the frame's rotation and the
       page's orientation;
    2. `AddTargets(AisLayerController.LatestTargets)`;
    3. `RelativePlotMobs.AddTo`;
    4. `SetLeg(frame.Course)`;
    5. `SetAnchor(ServerAnchorController.RingFor)`;
    6. `End`.

    It then re-renders the fallback alone (`RefreshAsync`). The loss
    itself builds the plot from the last frame's rotation and course.
  - The relative plot relays out on a resize in the next animation
    frame, never inside the observer.
- **On restore:** `ContextLost` drops and the page re-renders the chart
  back in the restore callback. The engine draws every layer from the state
  it holds in C# (§9), with what the page set or removed while the context
  was lost. A loss cancels a drag in progress, which puts its vertex back,
  and changes nothing else in an edit (§10.9).

  **Rule for a new layer:** it keeps what it draws in C# and takes its calls
  while lost. Add it to `ContextRestoreTests.Layers` by hand: the test
  notices a new scene slot that stays empty, but not a new layer in a slot
  that others draw in.
- **Reinit:** `MapSession.Reinit` (`GlEngineHost.Reinit` on the live
  engine, `false` without one) drops the
  context and restores it, so the page goes through the loss and the
  restore above.
  - On `TilesStalled` the page asks `MapEngineRestart.RequestReinit`:
    - `Offline` (no reinit) while the Signal K link is down;
    - `CoolingDown` within `MapEngineRestart.ReinitCooldown` (5 min) of the
      last reinit;
    - deferred while an edit is in progress (`IEditSessionState`: a route
      or polygon edit, a measurement or an anchor move). After every page
      render and data tick, `PollDeferred` runs it once the edit ends;
    - ignored while the context is lost.
  - The page toasts a started or deferred reinit, and says once per page
    when the engine cannot reinit.
  - A real loss is never deferred, and it drops a pending reinit.

### 9.2 The Map page back from the background

Within 5 s of a resume the data, the AIS targets and the chart are live
again. `background-resume.spec.js` checks that they come back, the
unit tests below each deadline on a fake clock. The 5 s assume a server that
answers a handshake within about a second.

The boat server's own charts go through the service worker, and in Chromium
its request outlives the one the page dropped: it would make the new one
wait, and six take every connection to the server, a reload's too. The worker
aborts them on the show, on `online` and when the page goes (`DROP_TILES` in
`service-worker.js`), and after 90 s when no event told that the link is
back. Until then they hold their connections. That is longer than the 15 s
after which the engine drops a hung tile (§8.3), so a tile that is only slow
is in the cache when the page asks again. A browser that tells the worker of
the drop ends both requests at once: nothing is held, and a tile slower than
15 s doesn't load there. `hung-tiles.spec.js` checks the show and a reload
with a real worker.

A device can also sleep with the page showing, and no event tells. Every
second, and before each message, `InstrumentFreshnessWatch` compares both
clocks with its last look: the wall clock 2 s further than the monotonic one,
or 10 s since the last look on either, is a sleep and does what a show does
for the data and the link, once when both tell of one waking. (So does a
wall clock set forward: the instruments blank for an update or two.) The AIS
targets, aged by the wall clock, are pushed again within the usual 3 s.

- **Data:** `SignalkClient.OnResumed` marks every instrument stale and asks
  the server a question over the stream (a request query with an unknown id,
  which it answers with a 404). Everything the browser had queued since
  before the sleep comes before the answer: until then readings are
  provisional (`InstrumentReadings.Backlog`) and the connection chip does
  not count them. An AIS or radar target ages by its own fix time. An
  arrival at a waypoint among them waits until they are through, or their
  link was replaced. Then, and for the first arrival after any connect or
  resume, `AutoAdvanceService` asks the server for its course and moves the
  route only if that is still on the leg of the arrival, and the server
  does not move routes on by itself (`RouteAdvancePolicy`). It does not ask
  before the data was live for 3 s: after another plotter's advance the
  server resets its flags only with the next position. Otherwise it tells
  the helm to check the next waypoint, unless the server resets the arrival
  within 8 s because another plotter was quicker. The flags do not name
  their leg, so a flag that the server does not reset because the GPS is
  silent for longer than 3 s counts for the leg the server is on.
  An arrival within 8 s of the last advance, or one whose request failed,
  is taken up again after those 8 s while the server keeps the arrival; a
  failure is told once. The helm's "Next WP" and "Make WP N next" ask the
  server first every time and refuse if it is on another leg than the
  screen shows. On a banner of a server notification "Next WP" counts only
  for the leg that was held when the notification came in.
  - Each source's next reading after the answer is provisional too. A server
    whose socket was full during the sleep keeps the last value of every
    source and sends those once the socket is drained, which can be after
    its answer. The price is one update period per instrument. For a
    source slower than the grace of 5 s (`ProvisionalGrace`) that is long
    enough for POSITION LOST or DEPTH LOST to show between the two readings,
    as after a reconnect.
  - Queued frames that the browser hands over before the page hears of the
    show count as such after a sleep the clocks tell of (above). After a
    shorter one they are taken for live until `OnResumed` marks them stale.
    An arrival among those is confirmed as after a resume if the page had
    looked at no data for 10 s; after a shorter sleep it moves the route as
    on a page that is awake.
  - A radar target's fix, like an AIS target's, is placed by the server's
    clock as the last hello gave it (`ServerTime`). If that clock or the
    device's is set during a connection, or the hello waited through a
    sleep, new positions read older than the held ones and are ignored, or
    read as from the future. `ServerClockWatch` then reconnects for a new
    hello.
    - It looks at the age of the own boat's data, for each source by itself,
      as a GPS with a clock of its own goes on as before. It reconnects once
      a source was 5 s without data on time after its age jumped, or while no
      other source was on time. A hello that is itself part of a backlog
      isn't believed at all.
    - It may be the source that is wrong (a log played back, a receiver
      whose clock was set). That costs one reconnect; the source isn't
      believed again until a hello tells of a step or it was on time for
      10 min.
    - Steps under 10 s go unnoticed, and so does any while no source has
      timestamps from the server's clock.
  - After a step back the server's cache holds values with stamps ahead of
    its clock. A value more than 10 s ahead tells no age (`Observation`), and
    neither does one out of the cache, in the REST snapshot or a replay, with
    a time the clock showed twice:
    - with the stamp that is held already it is the same reading, and keeps
      the age it had by the old clock, or has one from the first hello on
      that explains the stamp;
    - with another it counts as a reading of unknown age, not as a current
      one, if nothing is held, and is ignored within 10 s of the hello;
    - after those 10 s one with a higher stamp than any before is new, from a
      sender whose clock is ahead, and counts as now. Nothing in the REST
      snapshot is new that way.
  - A Collision Alerts heartbeat that tells no age is no proof that the
    plugin runs. One ahead of the server's clock is if another came before
    it on this connection. Ona's own CPA rule judges the targets until then.
  - A target known only by values that tell no age goes once they are
    certainly older than the remove window: they are at least as old as they
    read.
  - A report that a radar target is lost is ignored if it reads older than
    the target's last position, thus came late. One that reads more than 10 s
    older counts if the clock may have been set back in between: it came
    later than 10 s after the hello, so not out of the cache, or the clock
    showed the time of that position twice. A target that is there after all
    is back with its next report, but not with a value that tells no age.
  - What this leaves, each until the target's next report:
    - after a step forward a silent target reads as older than it is, and one
      not held yet can go at once;
    - a value from before a step back that wasn't held, with a stamp the new
      clock had passed by the hello or passes within 10 s, reads too young by
      the step. So does one a sender repeats live with its old stamp once the
      clock shows that time again; the server repeats none by itself;
    - a radar target lost while the link was down stays, with its age, if the
      clock was set back meanwhile and had passed the time of its last
      position again by the hello. It goes with the remove window;
    - the device's own clock set forward counts as a step back too. Cached
      values of that span then tell no age.
- **The link** (`StreamWatchdog`): a sleep may have cut it without anyone
  noticing. After a resume the answer has 2 s, whatever limit ran before,
  and so has a handshake under way. A silent or broken link is replaced at
  once, and a reconnect in its backoff goes now.
  - The new handshake has 30 s, as every handshake has; if it fails, the
    usual backoff follows.
  - A server that sends nothing is no reason to reconnect as long as it
    answers. One that does not answer request queries (they are in the
    Signal K specification) costs a reconnect per resume, with what every
    reconnect clears and replays (notifications, AtoNs, collision data,
    radar coverage).
  - So does a page hidden again before the answer, if its timers run on,
    and a sleep during which the browser's clock ran past the usual 60 s.

  See `StreamWatchdogTests` and `SignalkClientResumeTests`.
- **AIS:** the page pushes the targets 1 s after it shows and 1 s after a
  new link, rather than up to a whole push interval later (`AisPushTimer`).
- **Radar:** §10.5. **Deadlines of the engine:** §9, the page hidden.

## 10. The chart page (`MapSession`)

- **Layers.** The page and its controllers call the feature that draws, as
  `Layers.X.Method(...)` on the session (`IMapLayerSource`, the contracts in
  `MapLayers.cs`). A call takes effect at once and gives its answer
  directly; what goes wrong is thrown at the call. A feature implements its
  contract and is one line in
  `MapSession.Wire`, which takes a `MapLayerContext` (what
  the session gives every layer: the host, the map's element id, the logger
  and the rest its record lists, and `Own(layer)`, which hands the layer's
  teardown to the session's `Dispose`).
- **Silent layers.** Before the start, after a start that failed and after
  `MarkDisposed`, `Layers` is `MapLayers.Silent`: `NoOpLayers`, which
  answer as a map without the feature (an AIS push is taken; a vessel, a
  centre or an edit state is not found). So a caller reads `Layers` at each
  call and never keeps a layer.
- **The view** is on the chart (`ViewLayer`, §3.3c).
- **Page callbacks** (`IMapPageCallbacks`, which `Map.razor` implements).
  - They are what the chart reports to the Map page, which implements them
    with its own methods: the view (bounds, follow, the context menu and
    its dismiss, keys), called by the view; the AIS popup (COLREGS help,
    buddy, snooze, unsnooze) and the waypoint, note, region and route
    actions, called by the popups.
  - The page hands itself in `MapInitRequest.Callbacks`, with the edits
    that own the presses in `MapInitRequest.Edits` (§3.3c). `MapLayerContext.Page` and `.Edits`
    carry them into the wiring.
  - The page's AIS pushes, the radar and the engine's deadlines each follow
    the tab through `IPageVisibility`.
- **The page's frame** goes to the own-ship layer, whose `frameListeners`
  in `Wire` get it first, in their order: the ruler (its bearings' north),
  the view (follow, orientation) and the radar (its boat). Then the
  own-ship layer draws it, so the boat is drawn in the view that follows it.
  `MapSessionTests.The_View_Is_On_The_Chart_And_Reads_The_Pages_Frame`
  guards it. The range scale reads the view's
  hide flag and units.
- **Units.** The page sets the helm's `UnitSystem` on every layer with a
  figure in its labels (`IShowsUnits`): the view (range scale), the own ship
  (COG vector, distance rings), the waypoints (MOB line), the radar (its rings)
  and the edit tools (`MapLayers.SetUnits`). An AIS target's figures come with
  their unit, as read (`Figure`). Only texts follow it: what a layer
  draws, and what the page hands it, stays in metres, m/s and nautical miles.
- **State.** What the page sets is kept by the layer that draws it.
- **Radar** is on the chart (§10.5). The session attaches its radar
  layer to the app's `RadarOverlayHost` while the engine runs.
- **Chrome.** The chart page sets no zoom-button state, so `glChrome.js`
  builds no zoom buttons there (the topbar has them, `data-ona-zoom-in` /
  `data-ona-zoom-out`); it marks the
  attribution, and `glRenderer.js` the container (`data-ona-map`).
- **Waypoints and MOB** (`WaypointLayer`). Per frame it re-resolves
  each pin's world copy and its batches' shared origin on a camera
  change (the origin, a point near the camera, moves only when a float
  offset from it would err by more than `CameraOrigin.MaxOffsetErrorPx`
  on screen, or the camera centre is over half a world away),
  and rewrites only what changed. An active MOB's ping
  (`MobPulse`, frame time) is one quad rewritten per frame, with its
  next step asked for (`RequestPulseFrame`, §2.1), only while it reaches
  the viewport; otherwise, and on a device set to reduced motion (read when
  a MOB is added), the loop rests. The elapsed time on its label is the
  age of data: a `TimeProvider` timer due at the next shown step updates
  it and asks for a frame, so no frame stage reads a clock. Pins are the layer's
  state: a context restore, and a pin added while the context is lost,
  are drawn in the first frame after it. The own boat's fix reaches it
  through `WaypointLayer.SetBoatPosition` (`IOwnPositionListener`), which
  the own-ship layer feeds with every fix. The position on a MOB's label is in
  the helm's format (`SetPositionFormat`). See `WaypointLayerTests`.
- **Per frame** the session runs the feature
  layers' stages (the view's: its animator, an Input stage; the own ship's,
  its track's, the range scale's, the anchor's, the routes', the regions',
  the notes', the circle preview's, the search pin's and the edit tools':
  Layers stages; the anchor's, the waypoints' and the routes' label writers,
  the edit tools' drawing: Labels stages; the theme colours of §10.8: Input
  stages); steady frames and 1 Hz fixes allocate
  nothing. See `MapSessionTests`,
  `AisLayerTests`, `ViewLayerTests`, `OwnShipLayerTests`,
  `RangeScaleLayerTests`, `AnchorLayerTests`, `RegionLayerTests` and
  `NotesAndPinsTests`.

### 10.0 Charts, weather, filter and night (`Engine/Layers/Charts`)

- **Wiring.** `ChartLayers` is `Charts` and `WeatherLayer` is
  `Weather`, two lines in `Wire` over one `MapAttribution`. They drive
  `TileLayers`; `ChartLayerController` calls only the chart methods.
- **Charts.** A base chart is a
  `BaseCharts` layer, an overlay chart (`SignalkChart.IsOverlay`) a
  `ChartOverlays` layer; both under `SwapPolicy.Coverage` with the
  downshift calibrator (a visible 404 is a hole not asked again while in
  view; two at the native cap downshift the chart,
  `ChartNativeZoomCalibrator`).
  Zoom coercion, bounds (`[west, south, east,
  north]`) and the antimeridian are `ChartTileSource`'s. A new chart is at
  z 50; `SetChartLayerOrder` sets 50 + its rank (unknown ids skipped), ties
  in add order. Opacities are `ChartStack`'s, redone on every add, removal
  and reorder, as whole-layer tints. The active chart is the top base
  chart.
- **Vector charts.** With a `VectorStyle` (`OsmBaseStyle.Id`, the reference
  map) a chart is a vector layer (§8.6): the same slots, order, opacity ramp,
  filter, night chain, credit and rebuilds. A style Ona does not have draws
  nothing, with a warning. The controller draws the vector base map in the
  place of the raster OpenStreetMap, which stays when the vector one cannot
  be added.
- **One chart in the place of another.** `RemoveChartLayer(id, coveredBy)`
  keeps the chart, with its credit, until the chart it names has every tile of
  the view, or is gone too. Meanwhile it lies right below that one, with the
  same opacity and outside the ramp, whatever `SetChartLayerOrder` says of it.
  So a switch between the two base maps shows no gap: a 404 is a hole, through
  which the old one still shows.
  The vector base map's server answers where it has no data with an empty
  file, which counts as loaded, so that map takes over there too.
- **Rebuilds without a blank.** A removal takes effect in the next frame's
  `Layers` stage; an add of the same id before then keeps the layer: the
  same descriptor changes nothing, new URLs or metadata stage the new
  edition with `TileLayers.ReplaceUrl(batch, url, now, chart)`. At most one
  edition is staged (a newer one replaces it, the drawn one asked again
  drops it), so the drawn edition is always known (§8.4: label from the
  drawn handle). The rebuilt layer keeps its place and z (ties paint in batch
  order, so moving it in the ramp alone would split ramp from paint); the
  controller's order push after the rebuild settles it. A rebuild into
  the other slot is a removal and an add. A plain add of a drawn id is ignored
  (the add is refused). A staged edition that stalls is cancelled
  with a warning in the frame the host runs for it (§2.1), and the drawn
  edition and its credit stay; asking for it again stages it again.
- **Weather.** One `WeatherTiles` layer, native to 12,
  drawn to 22, opacity clamped to 0.05..0.95 as a tint, under
  `SwapPolicy.Freshness`. One frame is staged at a time (§8.4): a URL
  that comes meanwhile is held, the newest held one staged once the
  staged frame took over or was dropped. A frame with holes never takes
  over and, once stalled, is cancelled with one log line until a frame
  takes over again. The same URL again changes only the opacity; an
  empty one clears (the opacity unread). The
  drawn frame is fetched again every `RefreshInterval` (10 min) on the
  `TimeProvider` and staged like any frame, since RainViewer's URL names
  no time and the engine keeps its tiles. `Coverage` is
  the staged frame's progress.
- **Filter and night.** The chart filter (`ChartFilter`, clamped to its
  ranges) and night mode are slot chains (§5.5).
  The History map has the night chain too, on its base layers and
  charts (`SetNightMode`), and no chart filter; its track and markers
  keep their colours. It has no wash, which on top of the night chain would be
  twice as dark.
- **Attribution** (`MapAttribution`): a credit shows
  while a layer holds it, the credits joined by ", " in first-added order
  (a credit back on keeps its place), sent only when the line changes
  (`Replace` swaps a layer's credit with one send).
- **A lost context.** The layers are the engine's state: the restore
  re-requests every tile and re-uploads every batch (§9), and the chains
  are the renderer's.
- **Costs.** The frame stages cost a check each while nothing is pending;
  steady and panning frames with charts, weather, filter and night
  allocate nothing.

### 10.1 AIS (`Engine/Layers/Ais`)

- `AisLayer` is the chart's `IAisLayer` (one line in `Wire`). A push
  goes to an `AisScene` (seq/baseSeq acceptance: a full
  snapshot always applies, a delta only on the sequence held) and answers
  whether it was taken; a refusal (a stale base, a null push) answers false
  and the controller resends a full snapshot. A push that breaks the
  protocol (a new vessel without its identity) throws in the scene, part
  applied, and leaves it holding no sequence: the layer answers false, so
  the full snapshot that follows rebuilds the picture. The layer never
  throws: a push that fails logs one warning until a push is taken again.
- **Origin.** Every AIS batch is written relative to one origin near the
  camera (`Render/CameraOrigin`, shared with `WaypointLayer`): it moves to
  the camera centre only when a float offset from it would err by more
  than `CameraOrigin.MaxOffsetErrorPx` on screen, or the centre is over
  half a world from it (a jump over the antimeridian), and then markers, lines
  and every trail are written again. A camera change that shows a target
  in another world copy rewrites the markers and lines too.
- **Drawing**:
  - `Tracks`: per target a `ChunkedBatch` trail (1.2 px, dashed 2 4,
    `#94a3b8` at 0.5; 256 records per chunk, so a trail is one draw, or
    two while it slides over a chunk boundary), in segment numbering, so a
    fix in and one out write one record and upload at most two chunks. A
    trail out of view is hidden (§4.3): no draw, no upload.
    Its path lengths restart from 0 past `AisTrails.LengthRestartWorld`,
    so the dash pattern keeps its precision on a long stay.
  - `CpaOverlays`: the COG vectors (1.5 px dashed 6 4 in the vector tone,
    a 5 px dot at the tip) at order 0; the CPA projections (0.8 px dashed
    2 7 at 0.5) and closest-approach segments (1.6 px at 0.85), red for an
    alarm, amber for a warning, at order 1; the label leaders at order 2.
    The own boat's projection to its CPA point starts at the own fix
    (`AisLayer.SetBoatPosition`, an `IOwnPositionListener` the own-ship
    layer feeds; none from a stale fix); a new fix rewrites the lines alone
    (not the markers), only while an overlay has an own CPA point, and
    allocates nothing.
  - `Icons`: the crosses at order 0; the chevrons in their tone's colour
    with the ship glyph and the radar triangles, turned with the map by
    their course and faded by staleness, at order 1; the animated targets
    at order 2 (the beacons' `sart-pulse`, then the CPA-alarm
    `cpa-danger-pulse` rings over their markers, `AisPulse`): those in view
    are rewritten every frame, the layer asking for their next step
    (`RequestPulseFrame`, §2.1), and while
    every ring in view is in the invisible fifth of its period, and no
    beacon is, the layer names the next ring's start as its wake
    (`IWakeSource`). With none in view it asks for nothing; the camera move
    that brings one into view starts it. Under the
    system's reduced motion (`IGlBridge.PrefersReducedMotion`, read at
    start and with every push taken) they hold still (the ring at 1.8x,
    opaque) and ask for no frame.
  - Every target is a feature of its own: its marker in the copy the
    camera shows (`WorldWrap.NearView`), its lines and crosses continuing
    from it; a trail's points sit next to the origin.
  - Colours follow the theme (`AisColors`: the `--map-*` and `--sev-*`
    tokens through `ThemeColors`, §10.8); the ship-type colours
    (`AisPalette`) are fixed. A new
    sprite is built in the next frame; until then a target keeps the
    sprite it had, and the alarm and buddy tones of every glyph are added
    up front.
- **Hits**: markers and crosses in `Icons`, the closest-approach segment
  in `CpaOverlays`; the key is the vessel's slot generation, slot and part
  (`AisHitKey`), and `TryResolveHit` names the vessel, never one that
  left. A marker is hit where it was last drawn, and only once drawn. A
  CPA-warning chip shows while the mouse hovers its segment or crosses,
  and from a tap on them until a tap elsewhere (`AisLabelView.OpenWarnChip`);
  a hover never shuts a chip a tap opened, and a target leaving the
  warning band takes its chip. An alarm's chip always shows. `FocusVessel` centres the camera
  and raises `VesselFocused`, which opens the vessel's popup (§10.6); the
  popup's flag image reads `SignalKBaseUrl`.
- **Costs**: a push applies the payload; the Layers stage rewrites what
  changed. 200 targets at 1 Hz (every one moving, its trail taking a fix
  and dropping one, every trail crossing a chunk boundary, alarm rings
  pulsing) allocate nothing per update or frame. See `AisLayerTests`.

### 10.2 AtoNs and marine POIs (`Engine/Layers/Marks`)

- `AtonLayer` is the chart's `IAtonLayer` and `MarinePoiLayer` its
  `IMarinePoiLayer`. Both read their payloads (`AtonPayload`,
  `MarinePoiPayload`) into a `MarkSet`: one sprite per mark, in
  `SceneSlot.Icons`, written relative to a `CameraOrigin`, each mark in the
  world copy the camera shows and upright on screen.
- **Payloads.** `AtonLayerController` hands `AtonPayload`s, which carry the
  mark's own name (`Name`) beside the popup's texts, `MarinePoiController`
  hands `MarinePoiPayload`s.
- **Snapshots** are diffed by id: added, updated
  (position, sprite and name each only when they differ), removed when
  missing. An entry without an id or a finite position (or, for POIs, of
  another type) is skipped; of a duplicate id the later entry wins. A
  snapshot equal to what is drawn (the same array, or equal records),
  duplicates included, changes nothing, asks for no frame and allocates
  nothing. Marks keep their arrival order (a removal closes the gap in
  place): a newer mark draws over an older one, as the hit tie-break (the
  later key) picks it.
- **Symbols.** A mark in new colours keeps its old sprite until the atlas
  has the new one, or while it has no room for it (`AtlasSprite`); one of
  another kind never shows the old kind's.
  Every `AtonTypeCatalog` kind and side has its own sprite
  (`AtonLayer.ShapeOf`), real and virtual (dashed 4 2; never the base
  station), 28 px; every `MarinePoiCategory` its own, in its SVG's box
  (`MarinePoiLayer.SizeOf`: 28, 26 or 22 px), centred on the POI. All are in
  the atlas up front. Their colours are fixed, the same in every theme.
- **Visibility** hides the marks, their names and their hits and keeps
  the set: showing them again needs no snapshot. AtoNs start shown, POIs
  hidden.
- **Names.** From `AisLabelCandidates.MinLabelZoom` (read while no gesture
  runs), while the AIS labels toggle is on and harbour mode off
  (`IMarkNames`, which the AIS layer sets), a named mark offers its name `NameGapPx` (the AIS
  names' 4 px) right of its symbol: `LabelPriority.Aton`, the danger
  marks' (isolated danger, the cardinals) first, or `LabelPriority.Poi`.
  Neither source has a Danger prefix: a buoy is not an alarm, and its
  symbol never moves or drops a CPA, MOB, warning or own-ship label. An
  AtoN's symbol, named or not, is kept clear of the AtoN, vessel and POI
  names while names are shown (`KeepsSymbolFromLower`). An
  AtoN's name is `AtonPayload.Name`, never the popup title's MMSI
  fallback. No leader batch is made
  (`PlacedLabelBatch` with a 0 leader width).
- **Order.** POIs (-20) under AtoNs (-10) under the AIS layer (0 and up),
  in `Icons` and in `Labels` alike.
- **Hits**: a mark is its sprite box (the mouse takes that box plus its
  edge, a finger the 44 px floor), where and once it was drawn, and nothing
  while hidden; `TryResolveHit` gives the payload (title, subtitle and detail
  of an AtoN, id and tags of a POI) for the popup host (§10.6), never one that
  left, and `TryGetShown` the mark under a hit's key now (none once it left or
  while the layer is hidden).
- Per frame (pans, origin moves, world copies), per hit test and per
  re-push of known marks nothing is allocated. See `AtonLayerTests` and
  `MarinePoiLayerTests`; `aton.spec.js` checks the marks at the
  server's positions on the fake-data AtoNs (`FAKE_ATONS`).

### 10.3 Own ship and tracks (`Engine/Layers/OwnShip`)

- **`OwnShipLayer`** is the chart's `IOwnShipLayer`, behind the view's tap.
  It draws the page's `FramePayload` as `applyFrame` does, and draws only
  what the frame resolved: true angles from `MapFrameBuilder`, and a stale
  fix with no COG or SOG (so no vector), no course, current or laylines.
  - **Boat** (`OwnShipMarkers`, `Icons` at 900: above the AIS targets and
    the waypoints, under a MOB): the own chevron (`SpriteVariant.Own`, 30 px)
    turned by `IconTrueRad` with the chart (`NorthUp`), or `OwnRing`, never
    turned, without one; at 0.35 on a stale fix, at its last position. No
    boat before the first fix.
  - **Lines** (`OwnShipLines`, `Routes` at 100..104, over the routes): the
    distance rings (`#888` 1 px dashed 2 4 at 0.5, a Mercator circle at the
    boat's latitude, `baseNm` x 1..count up to 8); the laylines (from the
    boat 2 px dashed 10 6 at 0.7, from the waypoint 1.5 px dashed 6 6 at
    0.35, starboard `--map-anchor-ok`, port `--map-mob`); the current arrow
    (`--map-current` 1.5 px dashed 4 3 at 0.5); the course line
    (`--map-bearing`: the bearing 2 px dashed 6 4 at 0.7, the arrival ring
    1 px dashed 4 4 at 0.55, none at radius 0); the COG vector (`--map-own`
    1.5 px dashed 6 4 at 0.85, a 6 px tip dot).
  - **Stop dim**: while `FrameCourseLine.Stopping`, every course part,
    the destination marker included, is drawn at 0.3.
  - **Destination marker** (`Icons` at 800, `DestinationMarker`): the
    24 px disc in `--map-bearing` with a 2 px white edge, steady. The active
    route's marker suppresses it (`SetCourseMarkerSuppressed`), and editing
    the route hides the course line (`SetCourseOverlayHidden`); the route
    layer (§10.7) calls both.
  - **Clears**: a course, current arrow or laylines the frame does not
    carry are taken off. The ship-lines toggle takes the vector and the
    current arrow off at once and draws them again from the last frame when
    turned on.
  - **Labels** (an `ILabelSource`, drawn by a `PlacedLabelBatch` at 50):
    the boat is a protected `OwnShip` symbol, the Danger prefix; the
    vector label (`Vector` look, `OwnShip`) 6 px right of the tip; each
    ring's label (`RangeRing` look, `Poi`) centred on its north edge.
  - **Stale fix**: nothing starts at it but the faded boat. The listeners
    get no position (`SetBoatPosition(null, null)`: the MOB line and its
    bearing label, the AIS own CPA projection go) and the distance rings and
    their labels go, until a fresh fix.
  - **Listeners**: each fresh fix goes to every `IOwnPositionListener`
    (`WaypointLayer`, `AisLayer`, `AnchorLayer`) and the frame's track
    segment to the trail.
  - **World copies**: the boat takes `WorldWrap.NearView`, and every
    figure (all continuous with the boat) moves with it by the same whole
    worlds; the batches share one `CameraOrigin`.
  - **Failures**: a frame step that throws (any exception; a non-finite
    value is the usual one) is logged once until it succeeds again; the
    other steps still draw, the clears included.
  - The rings are written relative to the boat, the batch's origin, so a
    fix moves them by their origin; their chords are written again only
    when the settings or colour change or the latitude moves the largest
    ring by more than 0.25 px.
  - The stop dim multiplies the disc and the ring each by 0.3.
  - A hit on the boat is `IsOwnBoat` (`Icons`, 900); the popup host
    (§10.6) reads `LastFix`, `OwnMmsi` and `OwnCallsign`.
- **`OwnTrackLayer`** is the chart's `ITrackLayer`, in
  `Tracks`, 2.5 px at 0.8 in `SpeedColor.PaletteFor` (night mode from the
  chart's theme, §10.8):
  - the trail (order 0): `TrackRuns` (seed, append, a cap of 1000
    segments) as a ring of line records numbered like its segments, handed to a
    `ChunkedBatch` (128 per chunk) as the ring's halves, so a fix encodes
    one record and uploads at most two chunks;
  - the server track (order 1, over the trail): `TrackSplit`, clipped to
    `TrackSplit.ClipFor` the view when asked, split again when the view
    leaves the clip, checked when the camera rests (`BoundsChanged`) or
    moves while no gesture and no camera animation runs (a follow pan
    counts; the view's `CameraAnimator` is the track's `Animator`).
- **A lost context**: all of it is the layers' state, so the restore
  re-uploads it.
- **Costs**: a steady 1 Hz fix (boat, vector, course, current, laylines,
  rings, a trail at its cap taking a segment), a pulse frame and an idle or
  panning frame allocate nothing; a vector label whose text changes
  allocates its string. See `OwnShipLayerTests` and `OwnTrackLayerTests`.

### 10.4 Anchor watch (`Engine/Layers/Anchor`)

- **`AnchorLayer`** is the chart's `IAnchorLayer` (its own line in `Wire`,
  made before the own ship, which feeds it as an `IOwnPositionListener`).
  The anchor alarms read `NavigationData`, whatever the chart draws.
- **State, not commands.** The page sets state (the anchor, its radius,
  incomplete, previewing, raising, move mode, the fixes); the look is a
  pure function of it (`AnchorLook`), written in the next Layers stage, and
  each call marks only the figures it changes. `SetAnchor` starts a
  new watch: not raising, no preview, no move
  mode, a new trail. A non-finite position clears the watch and draws
  none. An anchor without a usable radius (not finite, not above 0) is
  drawn unarmed (the incomplete look and label), and
  `UpdateAnchorRadius` ignores such a radius. Arming during a raise
  leaves the circle dimmed: the look follows the state.
- **Drawing**, in `Routes` at 110..114 (above the own ship's lines, under
  every marker): the pin (radius 5, edge 3 when fresh, 2 once
  incomplete, 1 once armed after that), the circle's fill and its edge,
  the rode line (boat to anchor, 1.5 px dashed 4 3 at 0.7), the swing trail
  (2 px dashed 2 4 at 0.55).
  - **The circle** is the Mercator circle at the anchor's latitude on the
    mean earth radius (`AnchorLook.RadiusWorld`, the radius the
    haversine distance uses), in the fewest chords (a
    power of two, 64 to 1024) that stay within 0.25 px of it at the zoom.
    The chords are picked again on a zoom and on a change of radius or
    latitude. Its records are written again only when the chords or the look
    change or the radius moves 0.05 px at zoom 24 (so no zoom shows a radius
    kept); a move or a copy change re-sets them at the new origin.
  - **Armed**: `--map-anchor-ok`; the circle 2 px dashed 6 4, fill 0.06,
    `--map-anchor-drag` while the last fresh fix lies outside the radius
    drawn (great-circle distance; a preview radius counts, as the page
    previews through the same `UpdateAnchorRadius`), decided whenever
    the fix, the radius, the anchor or the armed state changes.
  - **Incomplete**: pin, line and trail amber `#f59e0b`; no circle, except
    while a radius previews (`UpdateAnchorRadius` on an incomplete
    anchor): amber 1.5 px dashed 2 8, fill 0.04. An unarmed anchor's
    placeholder radius is never measured. `SetAnchorIncomplete` ends a
    preview either way. "Radius not set" is a `Danger` label (the Danger
    prefix, the pin its protected symbol), 6 px above the pin (`Above`),
    drawn by a `PlacedLabelBatch` at 150: never hidden. It takes the
    `CpaWarn` chip look (amber border and ink, bold). Its label version
    changes only when the label does (a drag of an incomplete pin), never on
    an armed anchor.
  - **Raising**: the pin's edge 0.35 and fill 0.4, the armed circle 0.35
    dashed 4 6 fill 0.02, the line 0.3; the incomplete circle and the trail
    are not dimmed.
  - Colours follow the theme (§10.8); every pin and handle sprite is in the atlas up front.
- **Fixes.** The rode line takes fresh fixes only: null (none, stale,
  non-finite) takes it off. The circle measures the last fresh fix, so a
  radius, a move or arming while the fix is stale is answered for where
  the boat was last seen; before any fresh fix it draws as inside.
  The trail samples fresh fixes on the
  monotonic `TimeProvider` timestamp (`SwingTrail`: a point per 10 s, the
  newest following the boat from 0.5 m, 60 min kept, a fixed ring of 361),
  seeded by the drop, so a wall-clock step changes nothing. It is a
  `ChunkedBatch` of 64-record chunks fed the ring's halves (`TrailLines`),
  relative to its own origin, so a fix writes one record, a sample one
  more, a trim slides the head, and a drag does not touch it. An unchanged
  fix asks for no frame unless the trail sampled or trimmed.
- **Move.** In move mode the handle (a 30 px amber ring over a 0.25
  fill, a 2 px dark ring round it, an 8 px dot) is drawn
  and hit in `EditHandles` (§7). Its `Press` takes the pointer
  (`TryCapture`); from `DragStart` the anchor follows the pointer at the
  screen offset it was taken at (`ScreenToWorld`, so a turned chart lands
  it under the finger). A camera move during the drag leaves the anchor
  where it is on the chart until the pointer moves, so a lift that never
  arrived lets no follow or turn carry it off. The moved position is null
  until the helm drags, then the anchor as drawn (its longitude in
  [-180, 180)), and reading it
  (`GetAnchorMovedLatLng`) ends a drag under way, so what the page
  commits stays drawn. A cancelled drag keeps where it was dragged (a lost
  context included). Move mode off, a new watch or a clear end the drag
  and later moves are ignored. Move mode off puts a drag the page never
  read back where the page last placed it (`SetAnchor`,
  `SetAnchorPosition`), so an uncommitted drag is not left on the
  chart; one it read (the commit) stays until the page next places the
  anchor.
  `SetAnchorPosition` moves the watch, keeps the trail, and in move
  mode takes the handle along and drops the drag: the
  moved position reads null until the helm drags again, so a Set never
  undoes a server move. Outside move mode nothing of the anchor is hit.
- **World copies**: the anchor takes `WorldWrap.NearView`; the pin, circle,
  line and handle are relative to it, the boat end and the trail continuing
  from it, so a pan writes nothing and a copy change re-sets the origins.
- **A lost context**: all of it is the layer's state, so the restore
  re-uploads the watch, a preview circle and a dragged anchor as they were
  (the rebuilt atlas rewrites the pin and the handle), and a call while
  lost is drawn after the restore.
- **Costs**: idle, panning and copy-change frames, 1 Hz fixes (with a
  trail at its cap sampling and trimming), raise toggles and drag moves
  (armed and incomplete) allocate nothing. See `AnchorLayerTests` and
  `SwingTrailTests`; `anchor.spec.js` drops, previews, drags and sets
  on the chart, and checks the alarm look both ways.

### 10.5 Radar (`Engine/Layers/Radar`)

- **Wiring.** `RadarLayer` is the chart's `IRadarLayer` (the helm's
  radar settings) and its `IRadarOverlayHost`
  (`IRadarLayer.Overlays`). The app's one `RadarOverlayHost`, which
  `RadarOverlayManager` drives for the app's life, forwards to it: the
  session attaches the wired layer's `Overlays` after the layers open and
  detaches it in `MarkDisposed` and after a start that failed, so the
  singleton holds nothing of a gone engine. While none is attached a start
  reports false: the manager retries quietly, with no chip or toast. The
  radar takes the fix (none while it is stale) and `FramePos.HeadingTrueRad`
  from the page's frame (`IOwnFrameListener`).
- **One `RadarPicture` per radar** (a dual-range radar's two ranges are two
  pictures), each with its `RadarStreamStateMachine` over the layer's
  transport (`RadarSpokeStream`, `ClientWebSocket`; no JS socket) and its
  `RadarFrameProcessor` into a `RadarPolarImage`. A start throws
  `RadarOverlayException` (the manager's start failure, toasted once per
  episode) for a URL that is not ws/wss, a geometry `RadarPolarImage`
  refuses, or a picture this GPU's `MaxTextureSize()` cannot hold even
  split (below WebGL2's 2048); a second start of an open radar reports its
  state again and answers true.
  The picture starts with its config's wire bearing and clutter filter;
  the settings then reach every picture.
- **Spoke frames** paint the C# picture on the socket's callbacks and ask
  for a frame; nothing crosses to JS there. The picture is painted
  untrimmed (alignment 0); the heading reaches every picture when the
  frame's changes.
- **Placement.** The picture and its rings are centred on the antenna: the
  own boat's fix plus the radar's antenna offset (`RadarAntennaOffset`,
  metres forward and to starboard of the GPS) turned by the true heading, else
  by the one the spokes' bearings carry, else by the last one known (the fix
  itself until there was any). An offset learnt late or corrected takes the
  painted echoes along. The position the spokes carry is
  not used (§11). A painted frame with no live fix is
  `RadarFrameOutcome.Unanchored`: the stream reports `NoFix`
  (`RadarStreamState.NoFix`, the NO FIX chip, ahead of NoGpu: an unplaced
  picture is not drawn whatever the GPU), the picture keeps painting off
  the chart and comes back with the next fix. A picture painted under a
  fix that goes stale stays where it was put until the next frame comes
  without one (cleared then) or the stream
  loses it: on a page shown again every reading is stale until fresh data
  arrives, and the kept picture belongs where the antenna was. Every
  move of the antenna re-places it in the next frame (one record); a swing
  by the heading alone does once it amounts to 0.25 px or
  half a range cell, whichever is smaller.
- **True motion.** An echo stays over the ground where its spoke found it;
  only the rings and the spokes to come go with the antenna.
  `RadarSpokeOrigins` keeps, for each row, where the antenna was when it was
  painted, in 1/16 cells from where it is now; a move of it shifts
  them all the other way (`RadarPolarImage.MoveAntenna`). A row the
  picture's radius or more behind is cleared. At the seam between the
  newest spoke and the oldest the two were sent from different places, so
  a thin wedge there was seen by both, and shows one of them, or by
  neither, and stays empty until the sweep has passed. An empty row
  skipped in a short gap between two spokes is placed with them, so a radar
  that sends only every second one keeps its echoes under way. A skipped
  row's echoes go once they are two revolutions old: after a turn such a
  radar can miss the rows it painted before. While the heading swings,
  younger ones in the skipped rows can still hide some fresh echoes.
- **No GPU room.** While a texture of the picture is not held outside a
  context loss (the GPU made no room for it), nothing of the picture is on
  the chart (no picture, rings or labels) and its painted frames are
  `RadarFrameOutcome.Undrawable`: the stream reports `NoGpu`
  (`RadarStreamState.NoGpu`, the NO OVERLAY chip with a GPU tooltip),
  never live over an empty chart. The picture keeps painting, so it is
  current, uploaded whole, once the textures are made. A refusal counts
  from its second frame in a row: the renderer refuses textures as soon as
  its context goes, a moment before the loss reaches C#.
- **The Layers stage**, per placed picture: makes its textures on first use
  (after the mount), uploads, writes its record and its rings when what
  they show changed (a pan or a turn writes nothing).
  - **Textures.** The cells are R8 parts `CellsPerSpoke` wide, the rows
    split over `RadarTextureSplit` parts no taller than
    `MaxTextureSize()` (1 on 8192 px and up, 2 on 4096, 4 on 2048;
    `RadarRecord.MaxParts`), each part one row run of the picture, never
    downsampled. The colour table is a 256 x 1 RGBA8 texture, the palette
    premultiplied, uploaded again when `RadarPalette.Version` moves (the
    clutter filter: the whole picture at once). The origins are an RGBA8
    texture 64 wide, one texel a row (x and y, 16 bits each), uploaded
    whole when one changed.
  - **Uploads.** Every row when a texture was made in this frame (first
    use, a restore) or an upload threw after rows were taken; else each
    dirty run (`TryTakeDirtyRun`) to its part or parts as `RowRun` views,
    no copy. A stage that uploaded anything calls `GlEngineHost.Redraw()`
    (§2.1): the texture changed, the record did not.
  - **The record** (`RadarRecord`, slot `RadarSweep`): a square
    (the range over 111 320 m a degree,
    the longitude step at the latitude clamped to the Mercator limit,
    projected; widened by the furthest painted origin, `Extent`, so spokes
    sent from behind fit), the antenna the batch origin in the world copy the camera
    shows (`WorldWrap.NearView`), the textures, the sampling, the trim
    (`RadarSpokeMath.BearingTrimSpokes` of the helm's degrees) and the
    opacity of the start config. It is in the world, so north-, course-
    and head-up turn it with the chart.
  - **The rings** (`RadarRings`, `Routes` at 50): `RingsCount` (1..8, 4 by
    default, on by default) rings at even fractions of the picture's range,
    each an ellipse on the
    Mercator plane (between the points the radius due north and south on
    the 6 371 km sphere, centred half way, its east-west radius from
    the longitude span there), inner 1 px dashed 4 5 at 0.4, the outer 2 px
    solid at 0.9, in `--map-radar-ring` (it follows the theme, §10.8);
    rewritten when the count, range or
    colour changes or the latitude moves the outer ring by more than
    0.25 px, otherwise moved by their origin.
- **The shader** (`RADAR_VS` / `RADAR_FS`): the sampling `RadarRecord`
  describes, the spoke and its wrap in integers (`%` on non-negative
  operands only; the exact centre reads spoke 0), found from the spoke's own
  origin in up to six rounds (the first looks from the boat, each next from
  the origin of the row the last one found; origins still more than a cell
  apart after them: hardly ever a place a spoke saw, discarded), `texelFetch` only (no
  filtering), the table on unit 3, the origins on 4 and the parts on 5 to 8,
  then the slot
  chain (`RadarSweep`: the night chain alone). A picture any of whose
  textures the renderer does not hold is not drawn, never in part.
- **Ring labels** (an `ILabelSource`, no Danger prefix, drawn by a
  `PlacedLabelBatch` at 40): each ring's distance (`DistanceRings.LabelText`)
  on its ring's top, the box above it (`LabelAlign.Above`), the inner ones
  `LabelLook.RadarRing`, the outer `LabelLook.RadarRingActive`.
  Offered again whenever a picture's rings or their place change
  (`RadarPicture.LabelVersion`): a new wire or control range
  relabels them in that frame, the boat still or not. Each picture's keys
  are its own (`LabelKeyBase`), whatever starts and stops around it; the
  texts are built per count and range.
- **The page hidden** (`IPageVisibility`, `js/gl/glVisibility.js` through
  `BrowserPage.Visibility`) closes every spoke socket; shown again they
  reopen, and a picture started while hidden opens no socket until then.
  The last picture is shown again under the one freshness rule: while its
  last spoke is under `StaleAfter` (5 s) old, by the monotonic or the wall
  clock, whichever ran further (the first may stand still while the device
  sleeps), it stays; older, or the wall clock now before that spoke, it is
  cleared. At those 5 s every echo from before the hide that no new spoke
  painted over goes (`RadarPolarImage.KeepAsOld` / `ClearOld`), the stream
  live again or not; with no new spoke at all the picture blanks as stale.
  The stream says closed, then connecting, never live before a spoke, so
  the NO DATA chip stands meanwhile, in the Layers panel and on the HUD's
  radar card where the helm shows it. A device that sleeps with the page
  showing drops its old picture at the first frame after waking, or when
  the watchdog looks, within 1 s of waking. That look also replaces the socket
  of a stream already stale for longer than 30 s, sleep included. The canvas
  draws nothing while hidden: kept or cleared is decided at the show, before
  its first frame.
- **Context loss** takes the textures; the picture stays in C# and the
  restore's first frame makes them under the same ids and uploads every
  row and the table. A restored GPU with another `MaxTextureSize()` that
  asks for another split gets new parts and a new record in that frame;
  one the picture does not fit takes it off the chart as NoGpu, until a
  restore on one it fits.
- **Accuracy.** `RadarCanvasOracleTests` replays the F5c capture frame by
  frame through the picture and `RadarPolarSampler` (the shader's sampling
  on the CPU) against what the reference canvas painter showed after the same
  frame (`fixtures/radar/*.canvas.gz`, a frozen recording): every GL pixel's
  colour is on the canvas within 1 px, every canvas pixel's colour is a
  cell under that pixel, and 80 % of the lit pixels over the replay (65 %
  in every frame lighting 200 or more) are the very same colour.
  `RadarLayerTests` samples the uploaded textures with the record's
  values, as the shader does (one part and four), against the picture.
- **Costs.** A spoke frame with its upload, a steady frame, and a fix
  underway with a spoke frame each frame allocate nothing.
- See `RadarLayerTests`, `RadarCanvasOracleTests`, `glDraw.test.mjs`,
  `glPrograms.test.mjs`, `glVisibility.test.mjs` and `radar.spec.js`
  (the fake radar on the chart, through the real shader: a 1008 close
  keeps the picture and reopens after 500 ms, a 1011 and a lost link clear
  it and reopen 3 s later, a 401 on the upgrade shows NO DATA and retries
  3 s later with no error toast, the target is red on its charted spot
  north-up and head-up and not at its mirror image, and it is back after a
  context loss and restore), and `radar-resume.spec.js` (the page
  hidden for under and for over 5 s).

### 10.6 Popups and tooltips (`Engine/Facades/Popups`, `MapPopupHost`)

- **Wiring.** `MapPopupLayer` is one line in `Wire`, after the layers it
  reads: the page's host (`MapInitRequest.Popups`, `MapLayerContext.Popups`),
  the popup frame
  (`BrowserPage.PopupFrame`: `GlPopupFrame` over `js/gl/glPopup.js` in the
  browser, which takes the host in the `.map-viewport` of
  `MapLayerContext.ElementId`; `NoPopupFrame` in tests), the view (its animator and follow
  state), the page's edits, and one `IPopupSource` per layer with popups:
  `OwnBoatPopups`, `AisPopups`, `WaypointPopups`, `MarkPopups.Atons`,
  `MarkPopups.MarinePois`, `NotePopups`, `RegionPopups` (§10.8) and
  `RoutePopups` (§10.7). A layer with popups adds its source to
  that list; a source that opens popups by itself is an `IPopupOpener`:
  `AisPopups` on `FocusVessel`, `NotePopups`
  on `OpenNotePopup`, `RegionPopups` on `FocusRegion`.
- **Taps.** A `Tap` hit-tests (§7) and asks the sources in order; the first
  `IPopupFeature` opens its popup in place of the one shown. A tap on the
  shown feature closes it (`TapCloses`); on
  the shown target's CPA cross or segment it stays. A tap on open chart or on
  a feature without a popup closes it. While an edit owns the presses
  (`IEditSessionState`) a tap opens nothing and closes the popup. Taps on the
  popup itself never reach the canvas.
- **Hover.** `HoverChanged` (mouse only) asks the sources for a tooltip:
  a waypoint's (not an active MOB's), its name and
  position (`bearing-tooltip`), right of the pin; a note's, its title or
  "(untitled)" (`NoteTooltip`), also right of its pin: the one place both
  tooltips have (`PopupPlacement.Tooltip`) stays clear of the popup above the
  pin; and a route's vertex or waypoint (§10.7). Moving on over the same
  feature does nothing; a lost context closes it. A finger or pen cannot
  hover: its tap opens the same tooltip along with the popup; the next tap
  elsewhere, a second one on the feature (which closes its popup) and one
  during an edit close it.
- **Features.** Each open box holds its feature, made on open:
  `TryAnchor` (its world point now, and whether its content changed since
  it was last asked for; false once it left, which closes the box; asked
  every frame, allocation-free), `Content` (a `MapPopup` or `MapTooltip`
  record, `Services/Map/MapPopups.cs`), `GapPx`, `AutoPan`, `TapCloses` and
  `AnchorIsPlaced` (§3.4).
  AIS popups are live (each push's payload, static and the server URL by
  reference) and close when the vessel leaves; a focused vessel is panned
  to through the view's animator, so a move under way does not undo it;
  AtoN and POI popups follow their mark by hit key
  (`TryGetShown`: closed when it leaves or the layer hides; refreshed when
  a re-push changes it); waypoint popups follow the pin by key
  (`WaypointLayer.TryGet`, a `WaypointInfo`): a waypoint, a cleared MOB
  (Go and Share only) or an active MOB (`MobPopup`, with the own MMSI);
  a note's follows its pin, and a region's stands where the region was
  tapped (at its focus from the panel): each stays open over the page's
  redraw, takes new content, and closes when its feature leaves. Another
  tap in an open region moves its popup there;
  the own boat's is the last fix when it opened (`OwnShipLayer.LastFix`,
  `OwnMmsi`, `OwnCallsign`, the AIS layer's `SignalKBaseUrl` for the
  flag), following the boat.
- **Failures.** A source, a feature or the page's frame that throws closes
  the one box it was for, logged once until a box shows again; the frame,
  the chart and the event's other handlers go on.
- **The page.** Content reaches the host after the frame or event, never
  inside it, in the order posted (`CallsRun` for tests); a box closed
  before its turn is never shown, a replaced one is hidden by its own id.
  The host renders one popup and one
  tooltip, each `data-ona-anchor="<id>"`, the popup
  `data-ona-popup="<kind>"` (`domHookKinds.js` `POPUP`) with its
  class, `maxWidth`, close button (`MapPopupHost.ChromeOf`). The
  content is one view per kind (`AisPopupView`,
  `OwnBoatPopupView`, `WaypointPopupView`, `MobPopupView`,
  `RoutePopupView`, `NotePopupView`, `RegionPopupView`, `MarkPopupView`),
  its texts from `PopupText` and its positions from `CoordinateText`, in the
  helm's format (`MapPopupHost.PositionFormat`). Actions are the page's `IMapPageCallbacks`; a destructive one
  asks twice within 3 s (`PopupConfirmButton`); Activate closes after the
  call, Deactivate and Edit before it; a failing action is logged, never
  thrown. A MOB's GO is `IMapPopupControl.ShowPosition` (centre at zoom 15 or
  closer). The close button, bare Escape inside the popup and the page's Esc
  (`DismissAsync`) close it and tell the engine (`Closed`). Focus stays where
  it is on open and close. The host renders only on its own changes, never on
  the page's data ticks; after the engine's `Detach` or the page's dispose it
  shows nothing.
- **Place.** `glPopup.js` reports each box's border-box size when it
  appears and when it resizes, and one band per HUD element at the top
  and bottom of the map's viewport, not of the host, which has no box while
  it is empty (`HudBands`: the corner card stacks, as far as their cards
  reach, and the control bar, each its x range and depth) when they, a
  card or the chart resize, and when the map container's children or style
  change: that brings and removes them, and moves them without a resize
  (the quick-chip bar, the stack sizes `hudLayout.js` publishes). A box keeps out of the bands over its own x
  range only.
  Each Layers frame with a measured box, the feature's anchor in the world
  copy the camera shows, or as the feature placed it, gives `PopupPlacement.Popup` (above, the tip's
  point `GapPx` off the anchor; below without room above; the roomier side
  and no tip with room on neither; inside the padded viewport and out of
  the bands, the bands given up only when the box cannot fit between
  them; whole pixels) or `PopupPlacement.Tooltip` (right of the anchor,
  left without room). A popup on its anchor keeps its side until it misses
  the room there (a band beside it included) by more than `FlipPx`, and
  goes back above once it fits there, so an anchor jittering either way
  does not flip it. Only a changed box crosses
  to JS (`IPopupFrame.Place`: one transform, the tip's x and
  `data-ona-side`, each written only when it changed; a box is hidden until
  its first place). Following a moving camera allocates nothing and re-renders
  nothing in Blazor. See `MapPopupLayerTests`.
- **Auto-pan.** A popup whose feature asks for it (`IPopupFeature.AutoPan`:
  every popup but the AtoN's and the POI's) that cannot sit on its anchor
  once first measured pans the chart so it fits above it
  (`PopupPlacement.AutoPan`), once a camera move
  or turn under way has ended. Never while the view follows the boat or the helm
  holds the chart: the popup then sits where it can. A pan of the helm's
  own is never undone:
  the popup stays clamped in the viewport; nor does a live popup's
  growing content pan again. Opening it again (a tap elsewhere on the same
  route) does.
- **Layering.** The host sits in the chart's upright `.map-viewport` over
  the canvas, under the HUD tier, the controls and the alarm banners, and
  hides with the chart while its context is lost.
- See `MapPopupLayerTests`, `PopupPlacementTests`, `MapPopupHostTests`,
  `glPopup.test.mjs`, `popups.spec.js` (a tap on an AIS target and on an
  AtoN opens their popups over them, the popup follows a pan, a tap on open
  chart, a second tap on the mark and Escape close it) and
  `dom-hooks.spec.js` (the own boat and an AIS target).

### 10.7 Routes (`Engine/Layers/Routes`)

- **`RouteLayer`** is the chart's `IRouteLayer`: the saved routes
  (`SavedRoutes`), the active route (`ActiveRoute`), the next waypoint's
  label, and the page's "Make WP N next" by a tap. `ActiveRouteController`
  drives it, and hands the active route over in the direction of travel: the
  server counts `pointIndex` that way, from the last stored point when the
  route is followed in reverse, and so does every waypoint number the helm
  sees of it. A route the server no longer has, or one with a point that
  cannot be read, is taken off, the helm is told once, and it is asked for
  again every 30 s. That the store dropped it is word enough, whether or not
  the server answers just then; a server that only fails to answer leaves the
  route drawn, and is asked again every 5 s. A route's points are held once,
  projected into one continuous world line (`RouteShape`), and drawn in the
  world copy on screen (§3.4).
- **Saved routes** (`Routes`): the line 2.5 px at 0.8 and a dot per vertex,
  in `--ann-route`. `UpdateRoute` draws a route, or replaces
  the one held under its id. They are drawn in the order added.
- **Active route** (`Routes` at 10..12, over the saved ones, under the own
  ship's lines), in `--map-bearing`: the legs passed 2 px dotted 2 6 at
  0.5; the current and later legs 3 px at 0.8; a dot per waypoint, radius
  5, or 3 with a slate fill at 0.35 once passed; at the next waypoint the
  `DestinationMarker` (`Icons` at 850) instead of a dot. A pending Stop
  Navigation puts lines and dots at 0.3 and leaves the marker.
- **The course line.** While an active route is drawn the course line's own
  marker is off. `SetActiveOverlayHidden(true)` (an edit of the active
  route) takes the route and the course line off, and a push meanwhile is
  dropped and logged; lifting it draws nothing until the page's next push.
- **Label.** `LabelLook.RouteWaypoint`, an `OwnShip`
  candidate 20 px right of the next waypoint with a
  tip, drawn at 60: `WP 2 · <point> · <short forecast>`. The point is cut
  to min(160 px, 30 % of the chart's width) at 6 px a character; a compact
  chart (719 px wide or less, or 440 px high or less) leaves the forecast
  out. The labels stay across redraws and go with `ClearActiveRoute`.
  Reaching a waypoint takes its label off in the same frame; the next one's
  comes with the placer's next pass, at most 200 ms later, as it does when
  the route goes to another world copy or the camera is re-based
  (`MapCamera.WorldRebased`).
- **Taps and hits.** The lines have a 36 px target for the mouse and the
  44 px touch target for a finger; of several in reach the nearest wins. A
  waypoint of the active route has a disc of at most 18 px radius, a third
  of the gap to its neighbours and half the gap to any other waypoint, never
  less than its dot, for a finger too, so a dense route keeps line to tap. A
  tap on a waypoint other than the next calls `JumpToRouteWaypoint`; the
  second tap of a double, a tap during an edit and a course without a route
  resource ask nothing. The next waypoint's marker takes its tap and does
  nothing. A hit before the next frame goes by the camera and the routes as
  they are now.
- **Popups** (`RoutePopups`): a tap on a line opens `RoutePopup` where it
  was tapped, and another tap on it moves it. It follows its route's name,
  waypoint count and length, stays over a redraw and closes when the route
  goes. A course without a route resource has no popup. The tooltip (the
  mouse over it, or a finger's tap, which has the touch target) names a saved
  vertex (`RouteVertexTooltip`) and an active waypoint with its forecast
  (`RouteWaypointTooltip`); for the next one, what its label may leave out.
  How far an active waypoint is, and when the boat is there, the host asks
  the page as it renders (`IMapPageCallbacks.ProgressTo`): the engine is
  pushed no text that changes with every fix.
- **Bad data.** A route with a point that is missing or no position (not
  finite, past a pole, half a pair) is not drawn at all, its older drawing
  goes, and a toast (`MapLayerContext.Notify`) and the log say so, once
  until it is drawn or taken off: without the point it would show a leg
  nobody planned.
  The page asks for no line of such a route: it takes the
  one there is off and tells the helm (`RouteGeometry.IsWhole`).
  An active route of fewer than two points has no leg to miss: it is logged,
  not told. A length that is not finite reads 0.
- **A new palette.** Dots, marker and own boat keep their old sprites until
  the atlas has the new ones, or while it has no room for them
  but still for the old (`AtlasSprite`, which the anchor, the waypoints, the
  MOBs, the marks of §10.2 and the search pin use too).
- **A lost context.** Everything drawn is the layer's state: the restore
  uploads it again.
- **Costs.** An idle, panning or hovering frame and a re-push of the same
  routes allocate nothing, by design. A change of one saved route rewrites
  the saved routes' two batches.
- **Taps, the date line and the label.**
  - Slots decide a tap (§7), so an AIS target, the own boat, a waypoint
    pin or a note's pin over a route's waypoint wins it;
    the context menu's rows for the waypoint still reach it.
  - A tap on a saved vertex opens the route's popup, with a finger along
    with the vertex's tooltip.
  - A tap on the next waypoint's marker closes an open popup.
  - Of two lines within reach of a tap the nearer opens its popup, not the
    one drawn later.
  - A route over the date line is one line drawn the short way.
  - A route with a bad point is not drawn at all (see above).
  - The label may be left out where it would cover a Distress or Danger
    label; its point is cut by characters, not by measured width.
    Its fill has 0.92.
- See `RouteLayerTests`, `active-route-nav.spec.js`, `route-popup.spec.js`
  and `route-wp-next.spec.js` (through `routeScene.js`).

### 10.8 Notes, regions, circle preview, search pin

- **Wiring.** `NotesRegionsLayer` (`INotesRegionsLayer`) is one line in
  `Wire`, after the view, which its focus moves and which holds the search
  pin. It makes `RegionLayer`, `CirclePreviewLayer`, `NoteLayer` and
  `SearchPinLayer`. Editing a region's outline is §10.9.
- **Regions**, in `SceneSlot.Regions`: under the tracks
  and everything above them. Each ring is one `Triangles` batch and, over
  it, one `Lines` batch: `--ann-region` at 18 % with a 1.8 px edge, a
  hazard `#dc2626` at 20 % with 2.4 px, edges at 92 %. A hazard has its
  warning glyph in `Icons` at order 200, at the circle's centre or the
  first ring's area centroid (`RegionCentroid`); it takes no pointer.
  A ring further off the view than `RegionLayer.ViewPad` allows is not in
  the scene. It is triangulated once, when it first comes near; past
  `RegionLayer.MaxFrameWork` of that in one frame, the rings left appear in
  the next ones, and a ring that takes more by itself is cut over several
  frames and appears whole. A ring wider than half the world is in every copy the view
  reaches, a narrower one in the nearest. Where the copies of a ring wider
  than the world overlap, its fill is darker.
- **Taps** (§7: the top slot wins). A note's pin wins over a route's line or
  waypoint disc under it, and a route over the region it crosses. The next
  waypoint's marker is in `Icons`, as a note's pin is: the nearer of the two
  wins there. A region's popup is on the copy of the ring that was tapped
  (`RegionLayer.Drawn`).
- **Reading a ring.** `RegionRing` is the one rule, for the chart and for
  the hazard alarm (`HazardousRegionAlarmRule`), so the alarm sounds where
  the chart shows the hazard. Every edge goes the short way round, so a
  region over the antimeridian is whole however its longitudes are
  written; an edge of exactly 180 degrees goes as given. The whole ring
  keeps its longitudes as given where the short way does not close it (a
  ring round a pole), or where it is given as 360 degrees wide or more and
  the short way folds it to nothing (a band round the world). An
  edge meant to be longer than 180 degrees needs a corner on its way.
  Edges are straight on the Mercator plane, for the alarm as on the chart.
  A ring with a position that is not one, with fewer than two different
  corners, wider than 720 degrees or beyond longitude 36,000 is not drawn;
  the region's others are, and it is logged once until the region is whole
  again. `RegionRing.Contains` passes over a position that is not one, the
  corners beside it joined.
- **A region the server has wrong.** `RegionApi` keeps the outer rings that
  are an outline (`RegionRing.IsOutline`) and leaves the others out, never
  repaired; `SignalkRegion.UnreadOutlines` says which. A region with
  none left is kept without an outline, so it takes the place of the
  version before it: no outline stays on the chart or in the alarm that the
  server no longer has. `RegionFlawNotices` tells the helm of a hazard that
  is missing or partial, by name, once per flaw and in one notice for all,
  whichever the map engine, and that the list of regions could not be read;
  the layer itself tells the helm only of a
  hazard it does not fill (`MapLayerContext.Notify`). A region that is
  not read whole is not saved over. A route or note that the server changes
  to data Ona cannot use leaves the chart, and a waypoint, which may be a
  person overboard, stays where it was; `UnusableResourceNotices` tells the
  helm which.
- **Filling** (`PolygonFill`), by the even-odd rule, which is what a tap
  is tested with. `Earcut` (after mapbox/earcut) for rings that at most
  touch, at a corner both have, `EvenOddTrapezoids` for those that cross
  or overlap (`RingContacts` decides), because ear clipping fills them
  wrongly, for what is slow by ears (`PolygonFill.MaxEarWork`, or less
  if the caller says so), and where the ears do not add up to the
  polygon's area. The triangles do not depend on how the work is divided
  over frames. A ring that crosses itself too often, or needs more than
  `PolygonFill.MaxWork`, is too tangled to fill: it keeps its edge, and
  is logged once until every ring of the region is filled again.
  `PolygonFillTests` holds the property test: over seeded random rings
  (concave, with holes, repeated and collinear corners, self-touching
  and self-crossing, both windings, and the size and place of a harbour)
  every sampled point is covered once if it is inside and never if not.
- **Re-pushes.** The page redraws by removing and adding. `Remove` and
  `Clear` unlist, and the batches go in the next frame; an equal shape
  added before then takes everything back: no fill, no upload, its popup
  stays open, and it keeps its place in the stack. New text or a hazard
  change is taken in place. An `Add` of an id that shows is a no-op.
- **Notes**: a `MarkSet` of pins (§10.2) without names,
  in `Icons` at order -5, over the AtoNs and the POIs and under the AIS
  targets, the pin's tip on its position. Same re-push rules.
- **Circle preview** (`SetCirclePreview`): `--map-current`, dashed 4,4,
  1.6 px, filled at 12 %, in `Regions` over the saved ones, by
  `CircleFigure`, which the anchor's circles use too. It takes no
  pointer. A place or radius that is not usable shows no circle.
- **Search pin**, in `Icons` at order 700: pulses six times when set (never
  under the system's reduced motion), asking for its next step (`RequestPulseFrame`,
  §2.1) only while it pulses on screen, then rests.
- **Theme.** `ChartTheme` (`GlEngineHost.Theme`) is the one source of the
  page's colours and of night mode on a chart: `RefreshPalette` (after
  a theme flip) and `SetNightMode` of `IMapStyleLayer`, and
  `SetNightMode` of `HistoryMap`, tell it, and it
  tells nobody but the host and the label looks. It counts its changes
  (`Version`) and reads each CSS colour from the page once per version,
  whoever asks (`Color`). `ThemeColors`, which most layers use, compares
  the version in the Input phase and calls its layer only when one of the
  layer's tokens changed, so the first frame after a change is drawn in the
  new colours. The colours change together or, when the page cannot resolve
  one, not until the next frame that can. The own track, the edit tools and
  the charts' night filter compare the version or `IsNight` themselves when
  they draw. A rebuild of the label atlas reads no colour again. The hazard
  red and the glyph are the same in every theme.
- **Costs.** Steady frames, a pan and an unchanged redraw are written to
  allocate nothing.
- **Edge cases.** An edge over 180 degrees goes the short way. A second
  search pick pulses the pin anew. A focus on a region of several rings
  opens its popup at the first one drawn. A ring too
  tangled to fill takes a tap on its edge only. A note's mouse target is its
  28 px pin and the usual slack. The half of a
  region's stroke outside its ring takes no tap.
- See also `MapPopupLayerTests`, `glAnnotationSprites.test.mjs` and
  `notes-regions.spec.js` (fills seen through the real shader, a
  concave notch and the antimeridian included; popups, tooltip, panel
  focus, preview).

### 10.9 Editing and measuring (`Engine/Layers/Editing`)

- **`EditLayer`** is the chart's `IEditLayer`: route editing, polygon editing
  and the ruler. The geometry is in three sessions without drawing
  (`RouteEditSession`, `PolygonEditSession`, `MeasureSession`,
  `Engine/Map/Editing`); an `EditTool` each draws one and tests its hits. The
  page reads a session back as coordinates with their origins, and as null
  when the tool is off.
- **`DrawingChanged`** tells the page of a changed route or polygon, not of
  the ruler: from the frame that draws the change, so at most once per frame.
  The edit panel takes the first change at once and further ones every
  150 ms, the last one always; a render of the page in every frame would slow
  the drag down. Save, Cancel and leaving the page read the drawing
  themselves. The page listens while an edit is open.
- **What moves the geometry:** the helm's gestures and the page's edit
  calls. No server update reaches a session, and a lost context only
  cancels a drag (§9.1). The one thing that follows the boat is the ruler's
  point on it. An edit of the active route stays open through a sleep and a
  lost context, its overlay hidden (§10.7): the leg the server is on by then
  is drawn when the edit ends, on the route as saved.
- **Undo.** `RouteEditSession` notes for each edit what takes it back, a drag
  once it ends and only when it moved the vertex, so `UndoRouteEdit` goes back
  one edit at a time to the route as loaded, and a point comes back with its
  origin. The polygon's `UndoLastPolygonVertex` drops its last vertex. During a
  drag either one cancels the drag. Ctrl+Z or Cmd+Z does the same as the
  button, but not in a field, where it is the browser's.
- **Snapping.** A tap on a waypoint of the active route adds the route's,
  the polygon's or the ruler's point at the waypoint's own coordinates
  (`EditLayer.SnapTo`).
- **Precision.** A vertex that is not moved comes back as the doubles it
  was loaded with. So `RouteApi` and `RegionApi` can tell what the helm left
  alone: a save keeps an unmoved route point's altitude and its
  `coordinatesMeta` entry, an unmoved region's stored geometry, and, when
  its outline changed, the altitudes of the vertices that stayed, its holes
  and a MultiPolygon's other polygons. Points are matched by position
  (`StoredPoints`), a spot passed more than once in the order passed, or in
  the opposite order when that fits better (a reversed route).
- **What a save goes over.** A save of a region or a route reads it from the
  server first, and writes over what it read (`ResourceStore`). When it is
  not there any more, nothing is written, the helm is told, and saving again
  stores the drawing as a new one; until then the edit counts as unsaved,
  whatever was changed. The server has no conditional write: a
  change that reaches it between that read and the write, a round trip, is
  overwritten.
- **A delete whose answer is lost**: the server is asked whether it still has
  the resource. If not, it is deleted; otherwise it stays on the chart and the
  helm is told that it may have been deleted (`ResourceDeletion`).
- **Only what the helm changed is written**: the name, the hazard flag and
  the shape each on its own, so another client's change to the rest, and
  to the description, stands. An edit that changed nothing writes nothing,
  says so and closes.
- **Editing a region** (`RegionEditSession`, `RegionEditTests`,
  `region-edit.spec.js`). A region opens for editing only
  when all of it could be read (`SignalkRegion.IsEditable`), which the save
  asks for again: the helm is told before drawing, not after. The editor
  takes its first outline. A save replaces that outline where it is by
  then, found by its vertices, not by its place; also found is what an
  earlier save of this edit sent and the server may have stored. When
  another client changed or removed that outline, the save is refused with
  the reason. A region stored anew because it was gone is without the holes
  and other polygons of the old one. Vertices that would not be read back as
  an outline (`RegionRing.IsOutline`) are not saved.
- **Editing a route** (`RouteEdit`, `RouteEditTests`, `route-save.spec.js`).
  A route opens with two readable points or more; points that
  cannot be read, one past a pole among them, are left out, and the helm is
  told that a save removes them. A save writes the points only over those that
  were opened, or that an earlier save of this edit sent: when another client
  changed them, it is refused, and Save copy keeps the drawing beside theirs.
  A point that did not move keeps the name and description it has on the
  server. A copy, and a drawing stored as a new route because its own is gone,
  keeps what the editor does not show of the original too: altitudes,
  `coordinatesMeta` and other clients' fields. A restored draft reads the
  original when it is saved. When that gets no answer, nothing is saved and
  the helm is told why; when it is gone or Ona cannot use it, the drawing is
  saved without that data and the helm is told so.
- **A region save that fails keeps the edit open**, the circle's dialog too,
  with what the helm drew and entered, to correct or to save again; so does
  one with fewer than three vertices. Only a stored region ends the edit,
  and not that either when the helm changed something while it was being
  saved: the edit goes on from what was stored. Neither Cancel nor Esc ends
  an edit, of a region or a route, while it is being saved; the helm is told
  so. The circle's dialog can be closed, which does not take back what was
  sent.
- **A route save that fails keeps the edit open** too, and only
  a stored route with nothing changed since ends it. A save first keeps the
  route as a draft in the browser (`IRouteDraftStore`), one per edit, until
  the server has it or the helm discards it. With it go the points the edit
  was opened with, those its earlier saves sent, and whether its save writes
  the name and the points: a restored edit knows what it may go over and
  what it has to write. Each start of the chart offers the kept ones, newest
  first, but not one whose edit is open, or whose save is still under way, in
  this tab or another (`RouteDraftStore.Hold`; the tabs ask each other over a
  `BroadcastChannel`, `TabHolds`, for the Web Locks API is missing on plain
  http). Of tabs that offer the same draft the one whose helm answers first
  gets it (`TakeAsync` stamps it in the storage, in one step); the others say
  that it was opened, saved or discarded elsewhere. The question goes with
  the chart page. A tab that the browser has suspended does not answer, so its
  draft is offered; its edit loses nothing by it, and its next save keeps the
  draft again. One that cannot be drawn as a route is dropped. An answer that
  comes after the save was given up clears the draft too, unless a later save
  has kept another by then.
- **A new route has one place** (`RouteEdit.NewId`), a copy too, until one is
  known to be stored there; the draft keeps it over a reload, with the names
  and points that were sent there. After a lost answer the same save again
  first looks there: over a route it finds it writes like a save of that
  route, and otherwise it makes the route. Either way there is one route. When
  another client renamed that route, changed its waypoints or left it
  unreadable, nothing is written, and the next save puts the drawing beside
  it. Other refusals leave the place as it is. After a stored copy the next
  copy is another route, and so is a drawing whose own route turned out to be
  gone. While a copy has no answer, Save on an unchanged route does not end
  the edit, Cancel asks first, and a save that stores the route itself, or
  finds it gone, tells the helm to look for the copy. Save & Go again after a
  lost answer navigates that same route.
- **Save & Go** starts the navigation only when the route was stored and
  read back and the edit closed, the chart is still open without another
  edit, and nobody set another destination since the tap. The server does not
  say which waypoint the boat is steering to, only where it is, so one that
  moves with the route counts as another too. Else the helm is told that the
  navigation was not started.
- **One save of a kind at a time** (`SaveGuard`), one guard for routes and
  one for regions, and one for the dialog of the waypoints and notes. After
  30 s a save is given up, and after 5 s the helm can give up that of a route
  or region ("Stop waiting", beside Cancel), to have the chart back while the
  server hangs: its token is cancelled, it sends nothing more, the edit stays
  open and the helm is told that it may have been saved, or, once the server
  has the route, that what follows the save got no answer. A write that is
  already on its way cannot be called back, so it can still reach the server
  after a later one.
- **One edit at a time, and none is lost without a question.** Starting one
  ends the other first (`EnterEditAsync`). That, Cancel and Esc ask first
  when the edit has something the server is not known to have
  (`MayEndEditAsync`). Leaving the page asks as well, in the app and when
  the browser closes or reloads the tab (`NavigationLock`). An edit whose
  drawing the chart cannot open ends at once, and the helm is told.
- **A new region, waypoint or note** is written with PUT at an id made here
  (`ResourceId`) when its dialog opens, a new route as above, a trip saved as
  a route on the History page at one made with its first try. When the answer
  is lost (none came, or a 408, 502 to 504 or 520 to 524 of a proxy), or the
  save was given up, the helm is told that it may have been saved, and saving
  again writes over it instead of making a second one, unless another client
  changed it since: then the save is refused. An import keeps the ids of a
  file that did not go through whole, so importing it again from the same
  visit of the Resources page adds only what is missing.
- **Waypoints and notes** (`PinDraft`, `PinDialog`, `PinWriteTests`). The
  dialog keeps the place it was opened for. A save writes the name and the
  description each only when the helm changed it, over what the server has;
  one that fails keeps the dialog open with what was entered. A MOB waypoint
  is not edited anywhere: the page and, with the server's copy, the save
  refuse it. It can be deleted on the Resources page, not from the chart.
- **A position** has a finite longitude and a latitude within the poles
  (`ChartPosition`); the longitude may be past 180, across the antimeridian. A
  waypoint, note or route with any other is not created. An import or an
  export leaves it out and says so.
- **A region, route, waypoint or note written here**, from the Map, the
  Resources or the History page, goes into `ResourceStore` once the server has
  taken it (its `Create…`, `Update…` and `Delete…` methods, one
  `ResourceWriter` per type). The chart and the hazard alarm both follow from
  there, with the WebSocket down too; so does what a save read before it
  wrote. Neither a list the server read before that nor the answer to a write
  whose delta has arrived undoes what came after it. When something else
  arrives for the resource during a read or a write, the server is asked
  again; after a write ours is in the store by then, and stays when that gets
  no answer within 5 s; when that read fails, the list is read again, at most
  once a minute. When the connection opens while the lists are being read,
  they are read again.
- **Look.** Route: `--map-current`, 2.5 px at 0.8, dashed 8,6, a length at
  the middle of each leg up to `RouteEditSession.MaxLegLabels` legs.
  Polygon: violet, 2 px, dashed 6,4, filled at 0.18 from three vertices on.
  Both: numbered 24 px handles in `EditHandles`. Ruler, in `Measure`:
  `--map-measure`, 2 px at 0.85, dashed 6,4, 12 px dots, a hollow one on the
  boat, and at each leg's end its bearing, length and the total. A dragged
  vertex leaves a ghost where it was, with a dashed line and the distance
  between. Every tool's line is in `CpaOverlays` from order 100 on, above
  the CPA overlays; the polygon's fill is in `Regions` at order 1000, above
  the saved regions.
- **Taps** go to one tool: the ruler while it is on, else the route, else
  the polygon, whatever feature is under them. On a handle a tap does
  nothing; on the route's line (40 px) or the ruler's (24 px) it inserts a
  point in that leg; anywhere else it adds one. The ruler's point on the own
  boat follows it. Double-tap zoom is off while a tool is on.
- **Drags.** Handles are the layer's only hit targets. A press on one
  captures the pointer (§3.3a) and the drag starts at the slop; the vertex
  keeps the screen offset it was taken at, so a turned chart needs nothing
  special. The ruler's point on the boat does not drag.
- **Cursor.** The ruler shows a crosshair over the chart (`GlEditCursor`,
  `js/gl/glEditCursor.js`: a class on the map, styled in `app.css`), as the
  page's own `editing` class does for a route or a polygon.
- **No fix.** "Measure to here" without a fix says so and starts the ruler
  at that point; a tap on the boat adds nothing and says so. When the fix
  goes stale, the legs at the boat turn faint and their labels, and the
  totals past them, show dashes: an old distance never looks like a current
  one.
- **The date line and the poles.** A route and the ruler run the short way.
  The polygon is read by `RegionRing` and filled by `PolygonFill` (§10.8),
  so it looks as the region saved from it will. `PolygonGeometry`, which
  the panel's area comes from, runs the short way.
- **Costs.** What did not change is not built again: a label's text while it
  reads the same, the polygon's triangles while no vertex moved, the lines
  when only a label or a sprite came into its atlas. A drag frame writes the
  whole tool anew, as does a fix while the ruler has a point on the boat. A
  pan or a steady frame is written to allocate nothing.
- **Edge cases.**
  - A cancelled drag puts the vertex back.
  - The second tap of a double tap adds no second point.
  - A leg's middle and the leg nearest a tap are right over the date line.
  - Repeated taps on the boat add it once.
  - With two tools on, a tap on a handle of the one that does not get the
    taps counts for the one that does.
  - More than 400 handles near the view are drawn without their numbers.
  - Geometry that cannot be read opens no edit, which `EditLayer` throws and
    the page tells the helm, so that a save cannot replace the resource with
    nothing.
- See `EditLayerTests`, `EditTextsTests`, the session tests in
  `OnaPlotter.Tests/Engine/Editing`, `RouteEditTests`, `SaveGuardTests`, and
  `measure-tool.spec.js`, `route-edit.spec.js` and `route-save.spec.js`
  (through `editScene.js`).

## 11. Radar (`Engine/Radar`)

- `RadarSpokeStream` (`ClientWebSocket`, behind the one-socket
  `IRadarSpokeTransport`) feeds `RadarStreamStateMachine`, the
  reconnect and stale policy. The machine reports a
  `RadarStreamState`; a frame its owner painted but could not place (`RadarFrameOutcome.Unanchored`)
  reports `NoFix` and keeps the picture; one it painted
  but cannot draw (`Undrawable`) reports `NoGpu` the
  same way.
- `RadarFrameProcessor` is the one owner of the spoke checks. It decodes
  (`RadarSpokeDecoder`) into `RadarPolarImage`: spokes × cells, dirty rows,
  zero-copy `RowRun`s.
- The picture is centred on own boat's fix plus the radar's antenna offset
  (the `antennaForward` / `antennaStarboard` controls). The decoder skips
  the `lat` / `lon` on the spokes: mayara fills them with the vessel's
  position plus that offset, and its position can lag or come from another
  source than the boat on the chart.
- Repeated warnings and failures go through instance-owned `LogGate`s
  (`Utilities/LogGate.cs`; an interval gate needs the event's time):
  - a bad frame, once per socket;
  - a too-slow link and a bad angle, once;
  - a throwing frame handler, once a minute, with the count kept quiet.

## 12. Test rules for the engine

- Tests are functional: they check what is drawn, sent or reported.
  Allocating nothing per steady frame is a design goal, kept in the code
  and in review; no test asserts allocated bytes or wall-clock time.
- No test sleeps or polls the wall clock. Tests drive frame time as plain
  numbers and async time with `FakeTimeProvider`, and they await what the
  code dispatched (`HistoryMap.CallbacksRun`).
