---
title: Chart engine contract
---

# Chart engine contract

The current contract of the chart engine, the C# map engine
(`OnaPlotter/Engine/`) over its thin WebGL2 renderer
(`OnaPlotter/wwwroot/js/gl/`). Reviews check code against this page, and a
change to the contract changes this page in the same commit.

This page holds the rules that span several types or the C#/JS boundary,
and names the type that owns each one. Constants, edge cases and the
steps of an algorithm are in that type's doc comments. Where a test pins a
rule, the rule names it. "Frame time" is always the `t` from JS
`performance.now()`, in milliseconds.

## 1. Layering and composition

### 1.1 Layers

- **The engine is below the app.** No type in `OnaPlotter.Engine.*`
  references the app (Services, Components, Models), ASP.NET Core or JS
  interop, but for three namespaces whose job is to meet the app: `.Layers`
  (layers that draw app data), `.Facades` (the maps the pages open:
  `HistoryMap` with `HistoryBaseMap`, `MapSession` with `MapLayers`,
  `MapLifetime`, `NoOpLayers`)
  and `.Interop` (`GlBridge`, `[JSImport]`/`[JSExport]`).
  `EngineLayeringTests` enforces it; there is no exception list.
- Data both sides share lives below both, in `OnaPlotter.Utilities`: the
  AIS payload DTOs (`AisUpdatePayload` and its parts), the one shape
  `AisLayerController` pushes and the engine draws. They are typed and hold
  finite numbers only: the controller checks the Signal K values, and the
  engine takes the payload as it comes.
- The engine's own types the app uses live in the engine
  (`IMapEngineHealth`, `RadarStreamState`, `RouteEditState`, the radar
  legend, `RadarOverlayLimits`). Handled errors go through
  `HandledErrorLogging.LogHandledError` (Error, never Critical), which
  belongs to neither side.
- Off the browser a `[JSImport]` function throws. `GlBridge` is nothing but
  such calls, so tests use `IGlBridge` fakes (`FakeGlBridge`). The small page
  modules (`GlRangeScale`, `GlPopupFrame`, `GlPageVisibility`, `GlKeyboard`,
  `GlEditCursor`, `GlPageOverlay`) take their functions as delegates, which
  tests replace; `BrowserPage` gives the chart these in a browser and silent
  ones elsewhere.

### 1.2 Composition

Layers never edit `GlEngineHost`. They register an `IFrameStage` for a
`FramePhase` (`AddStage`), an `IHitSource` (`AddHitSource`), an
`ILabelSource` (`AddLabelSource`) and an `IWakeSource` (`AddWakeSource`),
each with its `Remove*`. Stages run in registration order, after the host's
own work for the phase; Upload and Draw are the host's alone, and
registering while a phase runs throws (`FrameStages`, `FrameStagesTests`).
The host raises three input events: `Gesture`, `HoverChanged` and
`ZoomButton`.

## 2. The frame

### 2.1 Phases

`GlEngineHost.OnFrame(t)` runs the fixed phases of `FramePhase`; each
phase's own steps are on that enum:

1. **Input.** Pointer records go to the gestures, then their tick; hover;
   then the Input stages (the camera animator, §3.3b).
2. **Layers.** The sprite atlas is rebuilt if stale (§5.2), so the rects
   layers read are this frame's; then the layers set their batches.
3. **Glyphs.** The `GlyphAtlas` rasterises what the label sources asked
   for, so the placer measures it in this frame (§5.3).
4. **Labels.** `LabelPlacer.Tick(t)` (§6), then the label layer.
5. **Tiles.** Rings and the active chart, the Tiles stages, vector decoding
   (`VectorTiles.Run`, §8.6), `MapFrame.Tick` (its sink callbacks rebuild,
   remove and re-key tile batches in the same frame, §8.2), and directly
   after it the camera export (§3.3).
6. **Upload.** `SceneBuffers.TakeChanges()`: removals, upserts, then the
   draw order (§4).
7. **Draw.** One `IGlBridge.Draw()`, only when something changed and the
   viewport is visible.

A layer asks for its next turn with `RequestFrame()` (its data changed),
`Redraw()` (the picture changed though no batch did: new texture content)
or `RequestPulseFrame(t)` (a pulse steps at most every
`PulseIntervalMs`, not at the screen's rate). After every frame, also one
that threw, the host sets its one wake timer (§2.3) and asks for the next
frame only while something is busy (gestures, a stale atlas, placer work
due now, a swap outcome a layer has not yet seen).

A frame in which nothing changed crosses nothing to JS. A steady frame
(idle, pan, pinch, wheel, coast) allocates nothing on the .NET heap, by
design and review, not by test.

### 2.2 Failures

- A frame that throws is logged through the bridge's `FailureLog` and stops
  nothing else: retries and inertia go on, and the next frame, asked for at
  once, makes up for it, its draw and camera too.
- `MaxFailedFrames` in a row raise `IMapEngineHealth.Failed`;
  `RecoveryDraws` drawn frames in a row raise `Recovered` (`GlEngineHost`).
  From then on the host asks for no frame by itself (an atlas that never
  builds would spin at 60 fps); the next event, JS reply or wake tries again.
- An upload that throws re-queues what did not reach the renderer.

### 2.3 Waking

- The frame never wakes itself: the host requests an animation frame after
  every JS reply, pointer event, camera mutation, `RequestFrame` and
  `OnNetworkOnline` (from the browser's `online` event); and on
  `OnReducedMotion`, the system's `prefers-reduced-motion` having changed.
  The host reads that setting at the mount and holds it
  (`GlEngineHost.ReducedMotion`): layers with a pulse read it in their frame
  stage and the camera animations when one is asked for (§3.3b), never from
  the bridge.
- One timer covers the earliest of `MapFrame.NextWakeMs`, the tile-stall
  deadline and, when no frame follows, the stages' due work
  (`GlEngineHost.NextStageWakeMs`: the placer's held-back pass, §6.2, a
  pulse's next step, every `IWakeSource` such as the label atlas's, §5.3).
  The rules for arming it are on `WakeTimer`.

### 2.4 Clocks

Three clocks, never mixed (AGENTS.md, "Time"):

1. **Frame time** for everything the frame drives. A parameter, never read.
   Every entry point that can arrive late (`OnFrame`, the JS replies,
   `OnNetworkOnline`, `ReplaceSource`) takes JS's `performance.now()`, and
   the host and the frame keep the latest value seen, so their clock never
   runs backwards.
2. **`TimeProvider`** for async I/O. Inside the frame it only measures
   the time budgets for decoding tiles and placing labels (`MapLifetime`'s
   `budgetClock`).
3. **UTC** for the age of data.

## 3. Input and camera

### 3.1 Pointer records

- JS recognises nothing. `glInput.js` sends one `OnPointer` call per DOM
  pointer or wheel event, with the fields of `PointerBatch` (positions, and a
  delta for the wheel only), in canvas CSS px; the gesture recognizer reads no
  clock, every record carries its time.
- The host buffers the records and feeds them to the gestures at the next
  frame, Process before Tick (`GestureRecognizer` says why).
- A page call that reads or sets what a drag moves starts with
  `GlEngineHost.TakeInput`: every anchor call but the look at a drag
  (§10.4), and every edit and read of `EditLayer` (§10.9).
- `glInput.js` owns the DOM side: `touch-action: none`, pointer capture,
  Cancel on `lostpointercapture`, `OnCancelInput` on `blur`, on hidden and
  on a press on an alarm banner, the wheel scale (`wheelDelta`), and the
  macOS Ctrl+click as secondary button.

### 3.2 Zoom and follow

- Every zoom and turn pivots on the follow anchor: the viewport centre plus
  `MapCamera.FollowOffset`. The camera takes any offset; where the boat goes
  is the view's to say (§3.3c, the follow anchor).
- A pan breaks follow (a drag, a fling, an arrow key, an animated move of
  the centre: `MapCamera.MoveTo`); a zoom about the anchor and a jump
  (`MapCamera.JumpTo`) keep it. `HelmPanned` tells of the helm's own pans only (`MovedBy`).
- Slops, long-press, no two-finger rotate, the secondary button: on
  `GestureRecognizer`.
- `MapCamera.Version` covers centre, zoom, bearing, viewport size and
  visibility; `PixelRatioVersion` the pixel ratio. Atlases, glyphs and label
  metrics cache per that version. A zero-size viewport means not visible.

### 3.3 Camera export

- `CameraExporter` sends the doubles of `CameraExport` to
  `IGlBridge.SetCamera` only when `MapCamera.Version` changed, directly
  after `MapFrame.Tick` (§2.1), and once more after a context restore.
- JS takes each batch's `origin − centre` in float64 and narrows the matrix
  to float32 only at the end. **Parity:** `WriteWorldToClip` is the oracle,
  `|js − cs| <= 1e-12 * max(1, |cs|)` per element before narrowing.
- `WorldRebased` means layers re-unwrap their geometry.

### 3.3a Capture and drag

- Every primary press raises `Press` with its `PointerId`. A layer with a
  draggable feature under it calls `GestureRecognizer.TryCapture(id)` while
  that pointer is alone and inside the slop.
- A captured pointer neither pans, pinches nor long-presses: it raises
  `DragStart`, `DragMove`, `DragEnd` (with `Cancelled` on a cancel), and the
  camera does not move. Lifted inside the slop it is a `Tap` with its
  `PointerId`, and never zooms on a double tap.
- See `GestureRecognizerTests` (capture) and `ContextMenuLayerTests`.

### 3.3b Camera animations

- `CameraAnimator`, an Input stage after the gestures, owns the page's eased
  moves, turns and follow shifts (durations, curves, when to jump or snap):
  three channels, and a press or gesture stops the move and the shift, never
  the turn. Follow engaging stops a move of the centre; a zoom goes on, about
  the boat. A move that ends settles the camera.
- Under reduced motion (§2.3) each of them lands at once and settles, and
  follow is kept or broken as by the eased one. One already running when the
  setting changes runs out, and a coast after the helm's own drag stays.
- A program that places the camera itself (`GlEngineHost.CameraTaken`)
  stops the move, and the turn only when it sets the bearing
  (`CameraAnimator.Release`). See `CameraAnimatorTests`.

### 3.3c View, orientation and bounds (`ViewLayer`)

`ViewLayer` owns the camera commands, follow, orientation, the bounds report,
the keyboard and the context menu; its doc comment and those of the types
named below hold the thresholds.

- **Frame input.** The own-ship layer hands the view the page's frame before
  it draws it (`IOwnFrameListener`): the fix, the true up-angles
  (`UpAngles`), course and speed. `ViewFrame.From` is the one place that maps
  it. The engine never derives an angle.
- **Orientation** is `ChartOrientation`'s: north, course, head or waypoint
  up; north up without a true angle, never a held or magnetic one. The one
  held angle, waypoint-up's bearing close to the next point, is decided in the
  page's frame (`WaypointUpBearing`).
- **Follow** (`MapCamera.Follow`, `ArmFollow`). A pan breaks it (§3.2) and
  the page hears it (`SetFollowFromMap`); a zoom about the anchor keeps it.
- **The follow anchor** (`FollowAnchor`, `LookAhead`, `HudBoxes`). More chart
  lies ahead of the boat than astern, inside the part of the chart the HUD
  leaves free; a boat sailing away from the waypoint of a waypoint-up chart
  sits in the middle. The page reports the HUD's boxes (`hudLayout.js`
  `observeOverlays`, `HudLayout.Boxes`, `SetHudBoxes`). The anchor is worked
  out with the page's frames, on a mode switch and on a settle, never per
  drawn frame; a new place is a shift (§3.3b).
- **Resume** (`FollowResume`, `SetFollowResume`). Only a pan of the helm's own
  arms it; a move that shows something else (a fit, a search, a MOB's Show, a
  focus after `LetGoOfBoat`) and the helm's own `SetFollow(false)` end it. It
  is a `TimeProvider` timer and stands still while the page is hidden.
  `SetFollowWaiting` tells the page while it is armed.
- **Hold.** While the helm edits, measures, moves the anchor, reads a popup
  (`SetPopupOpen`) or has a menu, panel, drawer or dialog open, on the page or
  in the layout around it (`SetHelmBusy`, from `ChartHold`: each has
  `<HoldsChart />` in its markup), nothing here moves the chart: the resume
  stands still and the follow anchor stays. Two things still do: follow keeps
  the boat on its anchor as it sails, and a boat that would be hidden (under
  the HUD, or off the chart) shifts to its place.
- **Commands.** `PanTo` and `FitBounds` go through `SetView` (§3.3b). A fit
  goes into the part of the chart the HUD leaves free: the page measures it
  when it asks (`HudLayout.FreeAreaAsync`, `FreeArea`) and passes
  `FitInsets`; `CameraFit` fits the box as it lies on the turned chart.
- **Opening view** (`OpeningView`): the saved view, else the boat, else the
  world until the first fix (`ShowFirstFix`). A view moved before that fix,
  or a move only asked for, stays.
- **Bounds.** Reported when the view is made, on a settle after a
  `TimeProvider` debounce, and at once when follow has moved the chart far
  enough; in course-, head- and waypoint-up they are
  `MapCamera.CircumscribedBounds`.
  `BoundsChanged` stays a gesture-end event.
- **Context menu** (`ContextMenuLayer`). A long-press or `ContextClick` opens
  it wherever it lands; only a press something claimed opens nothing (a
  captured pointer, any press while `IEditSessionState` owns them), and a
  long-press under a page overlay (`IPageOverlay`, `js/gl/glPageOverlay.js`). While the
  ruler is on, it clears the ruler instead (§10.9). A tap dismisses the menu,
  whatever it hits.
- **Keyboard** (`KeyboardLayer`, `js/gl/glKeyboard.js`). The arrows pan; a
  bound key goes to the page, but Escape inside a popup or a question closes
  that alone (§10.6). A chart's teardown takes only its own listener away.
- **Page callbacks** (`PageCalls`). They run after the frame, start in the
  order posted and never wait for each other. Nothing reaches the page after
  the session's `MarkDisposed` (`ViewLayer.ClosePage`), also what was posted
  already. The page is the Map page (§10, page callbacks). The popup host
  (§10.6) and the History map queue their calls the same way, each closed by
  its own `Dispose`.
- **Range scale** (`RangeScaleLayer`, `js/gl/glRangeScale.js`). A DOM chip in
  the upright `.map-viewport`; only a changed reading crosses to JS. The page
  tells it the units and which cards take its place (`IRangeScaleLayer`). Each
  mount answers an id every later call names, so a chart torn down after the
  next one mounted leaves the new chip alone. Outside the browser it is
  `NoRangeScaleChip`.
- **HUD layout** is the page's, not the engine's (`Services/Js/HudLayout`,
  `hudLayout.js` `observeBottomStack`): it runs also while the engine loads or
  has failed. The engine publishes no HUD sizes; it is told what a fit has to
  leave free and where the HUD lies, and the popups read the stacks themselves
  (`HudBands`).
- The range-scale chip, the overlay probe and the measuring cursor find the
  map by the element id the page gave (`MapInitRequest.ElementId`,
  `MapLayerContext.ElementId`).
- Gesture, animation and 1 Hz frames allocate nothing, by design.

### 3.4 World copies

- `WorldWrap` holds the one rule: a feature's first point goes to the copy on
  screen (`NearView`), later points follow `Continue`. Labels, popups, the hit
  tester and every layer share it. A source that placed its anchor itself
  says so (`LabelCandidate.AnchorIsPlaced`, `IPopupFeature.AnchorIsPlaced`)
  and is taken as it is.
- A route is one line in one copy (`WorldLine.Shift`); its dots, pulse,
  label, tooltips, popup and hits take the same copy
  (`HitTester.TestPlacedPolyline`).
- An area chooses its copy by the middle of its box (§10.8) and passes the hit
  tester the `shift` of the copy it drew (`TestPolygon`,
  `TestPlacedPolyline`). A shape wider than half the world is drawn in every
  copy the view reaches (`RegionLayer`).

### 3.5 Test handle

- `window.__onaMap` is the specs' only way into a map; `mapTestHandle.js`
  holds its contract (`cameraInto`, `setCamera`, `panBy`, `setView`,
  `screenPointOf`, `loseContext`, `restoreContext`). Every engine installs it
  for its live map and removes it with that map; `cameraInto` reports the
  latest drawn frame. C# answers `panBy` and `setView` through
  `GlEngineHost.MoveCamera` (`CameraPanBy`, `CameraJump`), `setCamera`
  through `OnCameraStep` / `OnCameraEnd`.
- The Map and History pages mark their map element `data-map-ready`
  (`MapReadyHook`).

## 4. Scene and batches

### 4.1 Handles

- `SceneBuffers.Create(slot, kind)` returns a `BatchHandle`, the same int C#
  and the renderer key the batch by; no batch id string exists. Slot, kind
  and coverage group are fixed at creation. Handles are never reused within a
  scene, so a stale one throws.
- `Set` puts data in, `Remove` takes it out and keeps the handle, `Destroy`
  retires it. See `SceneBuffersTests`.

### 4.2 Data

- `Set` copies into pooled storage the batch owns; identical data is a no-op.
  Spans read from the scene are valid until the next `Set`, `Remove` or
  `Destroy` of that handle, so the host uploads what it drained before layers
  write again.
- Removals are reported only for batches the renderer holds. Upload
  `VertexBytes`; send `InDrawOrder()` only when `DrawOrderChanged`.

### 4.3 Draw order and coverage

- Draw order is (slot, `Order`, coverage group, handle). The slots, bottom to
  top, are `SceneSlot`'s; the renderer draws them in numeric order.
- **Orders in `ChartMarks`:** the soundings at -1, the marks and the depths on
  them at 0.
- **The marks of electronic charts** (`SceneSlot.ChartMarks`) lie over every
  tile slot, the names of the map and the forecast (§10.7a), whose arrows
  would hide a hazard, and under the radar and everything the helm steers by.
  A quad in a tile slot draws with single coverage, so one symbol would cut a
  hole in another, and no slot chain touches them (§5.5).
- **Tiles** of every chart in a slot take their `Order` from one scale,
  `ChartOrder.Of`.
- **Coverage groups** (`SceneBatch.CoverageGroup`): a group's pixels are
  painted once however its geometry overlaps (`glDraw.js`). C# decides the
  group when the batch is made; a group's batches are contiguous in the draw
  order, which `FakeGlBridge` checks in every test and the host's
  `Debug.Assert` checks too.
- **Casing.** Where the chart has a `--map-casing` (the dark theme over a
  chart of images), every line batch from `SceneSlot.Regions` up is drawn twice: first the lines
  of its whole coverage group, then a 1 px rim at their sides, as see-through
  as its line, which the depth test keeps off every line of the group. It is what reads a bright line on a pale
  raster chart; lines of the tile slots are the chart's own and have none. The
  renderer reads the token with the background. It costs a second pass over
  the lines, so it is there only while images lie under them:
  `ChartTheme.SetRaster` marks the canvas (`data-chart-raster`), which the
  token is scoped to, and counts as a theme change. `ChartLayers` and
  `HistoryMap` set it while they hold a raster chart, the raster base map
  included; a chart marked as an overlay does not count, as what is under it
  shows. The same token is the halo of the rings' labels and the edge of the
  History page's dots.
- Opacity is per chart layer (the tile layer's tint), never per tile. A vector
  chart whose style may not fade (`VectorChartStyle.MayFade`) stays opaque.
- **Hidden batches** (`SceneBuffers.Show`) keep their data and their renderer
  buffer and leave the draw order. Layers of many batches hide those the
  viewport does not touch (`Layers/ViewBox`): the AIS trails (§10.1) and the
  history track's segments, kept as batches of their own because each is a
  coverage group.
- **Moves** (`SceneChanges.Moves`): the same vertices at another origin cross
  as `MoveBatch` alone.

### 4.4 Long lines

- `ChunkedBatch` keeps a record stream as fixed-size chunk batches, so
  appending a fix dirties one chunk. Records are self-contained (one segment
  per line record). The stream's never-drawn `Handle` is its identity for hit
  targets and the coverage group its chunks share. `Show(false)` hides the
  stream, later chunks included (§4.3).

### 4.5 Record layouts

The vertex layout per `BatchKind` is in `Render/RecordLayouts.cs`, mirrored in
`glPrograms.js` and pinned by `RenderPartsTests` (every `BatchKind` has its
`BATCH_*`). A quad names its texture by the tile's request id or by the
`QuadRecord` constants for the sprite, label and map-name atlases, which stay
bound for the frame, so sprites and labels share one run. A `RadarPolar` batch
holds one `RadarRecord` (§10.5) and no coverage group. An `IndexedTriangles`
batch is one block of floats with 16-bit indices, at most 65 535 vertices
(WebGL2 reads 65 535 as a primitive restart).

**Texture units** (`glPrograms.js` `UNIT_*`, pinned by
`GlInteropParityTests`):

| Unit | Holds | Bound |
|---|---|---|
| 0 | the sprite atlas (§5.2) | for the frame |
| 1 | the tile page of a quad run | per run; the unit left active while batches draw |
| 2 | the label atlas (§5.3) | for the frame |
| 3 and up | created textures (§5.4) | 3 for their uploads; the radar program binds 3 to 8 at draw time |
| 9 | the atlas of the map's names (§6.4) | for the frame |

Every owner binds on its own unit, and the drawer rebinds what it samples
every frame, so an upload between frames disturbs no draw. A program that
binds units 3 to 8 sets 1 active again before the next batch.

## 5. Renderer bridge

### 5.1 `IGlBridge`

- Every call is synchronous, and every span is read during the call only (a
  `MemoryView` over WASM memory, no copy).
- The batch calls take the handle's int (`UploadBatch`, `MoveBatch`,
  `RemoveBatch`, `SetDrawOrder`); the slot picks the colour chain (§5.5). The
  atlas calls are §5.2 and §5.3, the texture calls §5.4. `SetSlotColorMatrix`
  is reached through `GlEngineHost.SetSlotColorMatrix`, so the change is
  drawn.
- The renderer's events come back through `[JSExport]` statics, routed to the
  one connected engine (`IGlRendererEvents`). Each is an entry point: an
  exception is logged by the connected bridge's `FailureLog`, never thrown
  into the animation frame (`GlExports`).
- `ModuleLoader` loads the renderer's module and the page modules, each once
  for the app; one that failed is asked for again by the next chart. A page
  module may arrive after the chart started, or after it left:
  `PageAttachment` puts what it holds on the page only in between, and takes
  it off once.
- `GlInteropParityTests` matches the `[JSImport]` names and arities against
  the JS exports and the `[JSExport]`s against the renderer's `net.` calls,
  both ways, and the numbers both sides share: `TextureFormat`, the
  `SceneSlot` count, the colour uniform length and stage count, the
  texture units and the quad texture values.

### 5.2 Sprite atlas

- **`SpriteAtlas`** holds the fixed set of sprites (no labels). C# sizes each
  (`SizePx`), packs them (`ShelfPacker`) and hands `BuildSprites` the specs
  with the layout (sheet size, drawn extent, one rect each); JS rasterises
  each into its rect with Canvas 2D at the device pixel ratio (`glAtlas.js`
  `rasterizeSprites`, `glMarkSprites.js`, `glAnnotationSprites.js`,
  `glChartSprites.js`, the symbols of an electronic chart, in colours C# hands
  over). The
  texture's largest side is `MaxAtlasSize()`, read at each whole build. The
  doc comment of `SpriteAtlas` holds the rules for room, whole builds and
  theme changes. See `SpritePackingTests`.
- New sprites are added in the Layers phase (§2.1). With no new sprite
  nothing crosses. `Version` counts builds and additions; a layer that wrote
  rects rewrites them on a new version. See `RenderPartsTests`.

### 5.3 Label atlas

- **`GlyphAtlas`** is the label texture and the placer's `ILabelMetrics`:
  one entry per distinct (text, `LabelLook`), drawn by the browser's text
  engine at the device pixel ratio. Its doc comment holds the rules of room,
  stale entries, rebuilds, failures and pending labels; `GlyphSlots` picks the
  slots and packs them, `AtlasRoomSchedule` holds when a repack is tried and
  when it may compact.
- **Ownership.** `MapLifetime.Start` makes one per engine, attaches it
  (`Attach(host)`: the Glyphs phase and `ContextRestored`, no host edit) and
  releases it after the session's layers and before the host. The chart
  session starts with `placesLabels: true`, so the atlas is the host's label
  metrics, a layer that labels only adds its source, and the layers reach it
  as `MapLayerContext.Glyphs`. The History map places none; it has a placer
  for the names of its base map alone (§6.4). See
  `MapSessionTests` and `HistoryMapTests`.
- **Per frame.** It runs in the Glyphs phase (§2.1): every new pair is
  measured and drawn in one call each, before `LabelPlacer.Tick` in the same
  frame, so the placer never waits a frame for a size. A frame with no
  source change crosses nothing.
- **Priority holds under pressure.** A live Distress entry is never evicted;
  a Danger label takes the slot of the lowest live label, a Distress label
  also a Danger one's. A Distress or Danger label is left out only when they
  alone overflow the atlas, it is larger than the atlas, or the renderer
  measures it as nothing (`LeftOutDangerCount`); it then draws as an empty
  pill and logs an error once per spell. No compaction takes a slot from a
  label on the chart to give it to a waiting one of its priority or lower.
- **Lower labels left out** leave the chart rather than show as an empty
  pill: `LabelPass` keeps a pending lower label at its last size for one
  pass only, and a pass that showed one asks for another.
- **Wakes.** A due compaction or the end of a trial hold is an `IWakeSource`
  (§2.3): the host arms its timer for it and runs no frames meanwhile.
  Freeing the texture after `EmptyKeepMs` without labels arms no wake.
- **The full warning** (a `LoggerMessage`, once per spell) waits while a
  trial or compaction is due, so it means the last trial found no room.
- **Looks** (`LabelLooks`, sizes and colours there). Colours come from the
  chart's theme (`ChartTheme`) at each rebuild. On the chart,
  `MapStyleLayer` (the session's `Style` layer) keeps them in step with the
  page: `IMapStyleLayer.SetBigType` (the page pushes `Settings.BigType`; it
  is recorded and replayed with the control state) picks the big-type looks,
  and a theme or night-mode change picks the looks of `ChartTheme.Kind` and
  redraws (`SetLooks`, `ThemeChanged`); night takes the dark ones. High
  contrast has its own: opaque white boxes with black ink and a black border
  (the CPA chips keep their severity's), and black map names in a white halo.
- **Two atlases.** The map's names have a `GlyphAtlas` of their own
  (`texture: QuadRecord.MapNameTexture`, §6.4) with only the sources added to
  it, a cap on new labels per frame and on height, and no empty pills.
  Everything else here holds for both.
- **JS side** (`glAtlasTextures.js`). Every canvas is released
  (`width = height = 0`) before the call returns, as iOS counts every canvas
  against one small budget, and no texture side exceeds `MAX_TEXTURE_SIZE`.
- **Drawing placed labels.** A layer draws them through `PlacedLabelBatch`
  (one per source, from a Labels stage): quads in `SceneSlot.Labels`, leaders
  in `SceneSlot.CpaOverlays`. A source whose labels belong to symbols it draws
  gives it an `IPlacedLabelStyle` (the AIS names).
- **Label texts.** Layers whose label figures flip take their strings from
  `RecentTexts` (the own ship's vector, the MOB line); the CPA chips format
  only when their figures change (`AisLabelCandidates`).
- See `GlyphAtlasTests`, `GlyphSlotsTests`, `GlyphAtlasRoomTests`,
  `GlyphAtlasFuzzTests`, `LabelFlipTests`, `PlacedLabelBatchTests` and
  `glAtlas.test.mjs`/`glRenderer.test.mjs`.

### 5.4 Created textures

- **The primitive** (`GpuTexture`, `glTextures.js`). A plain 2D texture an
  engine layer owns and fills row by row from its own memory: the radar
  picture (R8 cells and a colour table) and any later data or
  external-picture layer. The bridge knows sizes, formats and rows, never
  what they mean. The tile pool and the atlases are separate and keep their
  units (§4.5).
- **Ids** are chosen in C# (`GpuTexture.Id`, from 1) and never reused, so a
  stale id never names another owner's texture.
- **Drawing.** A layer that draws one brings a program of its own, which
  binds from unit 3 up (then unit 1 active again, §4.5) and includes the
  slot colour matrix (§5.5). Its record names the texture by id and the
  drawer looks it up at draw time: a batch whose textures the renderer does
  not hold is skipped, and draws once they are made, with no re-upload of
  the batch.
- **Size.** A side is at most `MaxTextureSize()`, the GPU's
  `MAX_TEXTURE_SIZE` (not the atlases' 4096 cap); a larger picture is its
  owner's to split or downsample (the radar splits, §10.5).
- **Rows** cross as a `MemoryView` with no copy in C#; JS copies them into
  one reused staging array. Rows outside the texture or a wrong length throw
  on both sides.
- **Context loss** takes every created texture: the renderer forgets them
  without deleting and makes none while lost. `GpuTexture` follows
  `IMapEngineHealth.ContextLost`, so on the restore's first frame the
  owner's `EnsureCreated()` makes it again under the same id and the owner
  re-uploads everything. The renderer reads the GPU's limits again on a
  restore, so an owner asks `MaxTextureSize()` again while its textures are
  not resident (the radar splits anew, §10.5). A restored context with under
  16 depth bits fails as one whose programs do not build (`RendererFailed`).
- See `GpuTextureTests`, `glTextures.test.mjs` and `glRenderer.test.mjs`.

### 5.5 Slot colour chain

- **One per slot.** `GlEngineHost.SetSlotColorMatrix(slot, chain)` sets the
  colour chain of every batch in a `SceneSlot`, whatever its program, and
  redraws; the layout is `ColorMatrixLayout`'s (one to four 4 x 5 stages as
  `feColorMatrix` `values`, clamped after each as a CSS filter chain is).
  `ColorMatrixLayout.Identity` turns it off.
- **Uniforms.** `Render/SlotColorChains` lays each chain out as the shader
  takes it (column-major mat4s, then offsets, identity stages padding),
  counts the stages up to the last that is not the identity (0: off) and
  stamps the values; `SetSlotColorMatrix` on the bridge carries those, and
  JS only keeps and uploads them.
- **One path** (`glColorMatrix.js`). Every fragment shader includes
  `COLOR_MATRIX_GLSL` and ends with
  `if (u_batch.w > 0.5) o_color = applySlotColor(o_color);`; the radar
  program (`RADAR_FS`) does the same. Slots that share a chain share its
  stamp, so a program uploads it once; a slot at the identity costs no upload
  and no fragment work, and a steady frame uploads no chain.
- **Composing** is `Render/ColorChain`'s: exact against the CSS chain,
  folding only where it provably is. The chain touches only drawn
  fragments, so a non-zero alpha offset does not fill the gaps, which show
  the background colour (§9).
- **Who sets it** is `Layers/Charts/SlotColorFilters`: the chart filter on
  the chart slots, night mode on the chart, rain radar and radar slots, the
  night wash on the base charts of the chart page. Icons, labels, tracks and
  the forecast symbols and the marks of electronic charts (`ChartMarks`) keep
  their C# night palettes, so the alarm colours are never filtered.
- **The base charts' limits** (`ChartFilterLimits`, by the look and by what
  is among them), so that what is read on them stays readable. With an
  electronic chart, contrast and brightness go up to 100 % only (above that
  its pale depth shades clip to one colour), and at night contrast stays at
  100 % and brightness goes down to 80 % only (below that the shades fuse).
  With a chart drawn in the look's colours (a vector chart), the light looks
  take contrast from 75 % and brightness from 85 % (below that the dark inks
  vanish on the ground). The setting is kept, overlay charts take it whole,
  and Layers says when the base charts take less or more than the sliders
  say (`DepthShadeFilterTests`, `ChartInkTests`).
- It is the renderer's state, not the GPU's: it survives a context loss,
  and C# sends it once per change.
- See `SlotColorChainsTests`, `glColorMatrix.test.mjs`,
  `glRenderer.test.mjs`, `ColorChainTests`
  (against a CSS evaluator, and against Chromium's own filters through
  `fixtures/css-filter`).

## 6. Labels

### 6.1 Sources

- A layer offers labels as an `ILabelSource`: `LabelVersion`,
  `LabelCandidates` (most important first) and `DangerCount`, the length of
  the **Danger prefix**. The prefix holds every Distress and Danger candidate
  and every candidate whose symbol is protected; one after it is not placed
  (`LabelPlacer.InvalidCount`, which the host logs). The rules are on
  `ILabelSource` and `LabelCandidate`.
- The layer that owns a source brings it up to date before the placer runs;
  the placer never asks a source to rebuild.

### 6.2 Placer

`LabelPlacer.Tick(t)` runs once per frame in the Labels phase; the host owns
the placer (`GlEngineHost.Labels`) when it has label metrics, and without
them `AddLabelSource` throws.

- **Two stages.** The Danger stage places the Distress, then the Danger
  labels in every frame in which the camera or the data changed, unbudgeted
  but capped, reading only the Danger prefixes. Everything else goes in a
  budgeted pass, at most one every 200 ms of frame time, that always
  publishes once started. The rules, the one discard and the budget are on
  `LabelPlacer`, `DangerLabels` and `LabelPass`.
- **Names and hazards.** Besides the other labels, a name pill
  (`LabelLook.Name`) of the budgeted pass goes around
  `LabelPlacer.NameObstacles`, the hazards of the electronic charts (§10.0);
  no other label does. One without room there is left out. They are read at the
  start of a pass, never per frame, and a new version asks for a pass.
- **Latency.** A Distress or Danger label shows in the frame that first sees
  it. A lower label follows within the pass interval plus one pass.
- **Waking.** A pass the interval holds back costs no frames: `NextWorkMs(t)`
  tells the host when to wake (§2.3).
- The placer schedules itself from `MapCamera.Version`: a program's move
  needs no `Settle` for labels, and `BoundsChanged` stays a gesture-end
  event.
- `LabelPriority.Place` and `PlaceMajor` are the map's names', which the
  placer does not see (§6.4).

### 6.3 AIS labels (`AisLayer`)

- The source is `AisLabelCandidates`, rebuilt in the AIS Layers stage so the
  atlas measures new texts in the same frame. Its first four tiers (beacon
  names, alarm chips, alarm names, alarm symbols) are exactly its Danger
  prefix, so Distress (SART, AIS-MOB, EPIRB) and Danger (the CPA alarm band)
  pass every chart-wide gate and are never hidden.
- The beacon is the controller's classification (`AisVesselStatic.Beacon`,
  from `AisSart`, the test that raises the SART alarm); the label and the
  marker's bullseye both read it. The engine decides nothing about a target.
- Its labels are drawn at `AisLayer.LabelOrder`, under an active MOB's
  `WaypointLayer.MobOrder`, from the marker as written this frame, and fade
  with it.

### 6.4 The names of the map (`Engine/Layers/Charts/MapNames`)

The vector base map's names (§8.6). They must never delay, move, hide or crowd
out another label, so they share nothing with those:

- **An atlas** of their own: a view full of names takes no room, no rebuild
  and no `MetricsVersion` of the labels'.
- **A pass** of their own (`LowerLabels`, `LowerLabelPlacer`; the drift
  figures of §10.7a have another, around the names too), after
  `LabelPlacer.Tick`, around what it placed. The placer does not know of it:
  what it places is the same in every frame with names and without
  (`MapNamesTests`).
- **A slot** of their own (`SceneSlot.MapNames`), over the charts and under
  everything else. No slot chain touches it: their ink and halo are CSS
  tokens (`--map-name-*`) that night mode redefines.

Which names and when are on `MapNameList` and `MapNames`. A base chart above
the map, of images or an electronic one, hides its names where it draws tiles
(`TileLayers.IsCovered`), but for the gaps of an electronic one's: a name could
lie on a wreck. The marine POI layer's harbours are not named twice
(`IHarbourNames`). A failure takes the names off, never the chart
(`MapNames.Guard`, §2.2).

## 7. Hit testing

- **One path.** `GlEngineHost.HitTest(point, pointerKind)` asks every
  registered `IHitSource` through one `HitTester` query; the winner follows
  `HitResult.Beats`, a total order. The handlers of one `Gesture` or
  `HoverChanged` share one answer: what the event hit. A source that throws
  is logged and passed over. A lost context ends the hover
  (`HoverChanged(null)`).
- **Targets.** A finger or a pen gets the 44 px floor (`MinTargetPx`), the
  mouse what is drawn plus 1 px. A fill takes its inside only. Bad positions
  never hit. The rules are on `HitTester`.
- **A fill loses to a line or an icon** in any slot: an area would else take
  every tap on what lies in it, as the marks of electronic charts below the
  regions.
- **The top slot wins first.** Among the features within reach, a higher
  slot beats any lower one however near the lower one is; distance decides
  only within a slot. So a layer whose symbols must win a tap (a MOB, the
  own boat, a marker) draws them in a slot above the lines beside them:
  - an active MOB's disc is in `SceneSlot.Labels` at
    `WaypointLayer.MobOrder`, above every label and icon; its labels are
    `LabelPriority.Distress` with the disc as their protected symbol;
  - in move mode the anchor's handle is in `SceneSlot.EditHandles`, above a
    MOB, the own boat and every marker (§10.4); only a drawn handle is hit.
- **GL History** follows this rule (`HistoryMap`): a finger on a track
  within reach of a marker takes the marker.
- **Polylines** have one storage, spans of `WorldPoint`: what layers write
  `LineRecord`s from (`Polylines.WriteRecords`) and offer to
  `HitTester.TestPolyline`.
- See `HitTesterTests` and `HitResultTests`.

## 8. Tiles

### 8.1 `MapFrame` owns all tile state

- It owns the cache, request ids, failures, retries, cancels, the link state
  and swaps, through `TileRetryPolicy`, `OriginLinks` and `SwapCoordinator`.
  The host drives it with JS's replies and one `Tick` per frame; all it tells
  JS goes through `IMapFrameSink`. The rules of §8 are the class remarks of
  the four: requests and waking on `MapFrame`, the others named below.
- Each source's URL template resolves once to its origin (`UrlOrigin.Of`);
  the link state is per origin.
- **Tile zoom** is the rounded camera zoom plus the source's
  `ChartTileSource.ZoomOffset`. A source's zooms are tile zooms.

### 8.2 `IMapFrameSink`

- Nothing allocates per call; spans are valid during the call only.
- `SourceAdded`, `SourceRemoved` (a real removal: the host destroys the
  batch in the same frame), `SourceSwapped` (the layer and its batch stay; no
  `SourceRemoved(old)` follows), `RequestTiles`, `CancelTiles`, `FreeTiles`,
  `DrawChanged`. What each means to JS is on the interface.
- **Re-entrancy:** a callback may read but must not call into the frame;
  every entry point throws while one runs. JS replies are always
  asynchronous.
- The camera is not part of the sink. The host exports it itself (§3.3).

### 8.3 Requests, failures and the link

The rules are on `MapFrame` (requests, their order, cancelling),
`TileRetryPolicy` (failures, the wake grid), `OriginLinks` (link down, probes),
`TileCache` and `TileBudget` (budget, pages, rings) and `glTiles.js` (fetching,
uploads). What both sides must hold:

- **Fetching is JS's, the order C#'s.** JS fetches in the order of
  `RequestTiles`, at most `MAX_FETCHES` per origin
  (`MapFrame.FetchesPerOrigin`), each with `FETCH_TIMEOUT_MS`
  (`MapFrame.FetchTimeoutMs`) from when it is issued, then replies
  `OnTileFailed(id, 0, now)`. A queued tile is in flight to the engine. The
  constants are pinned by `GlInteropParityTests`.
- **Order.** The visible tiles of every chart go out before any ring tile;
  `MapFrame.RingsMayGo` is the one rule for rings. Following the boat and
  turning are no move, so rings load under way.
- **Ids.** One id per request, which also names the texture; never reused
  while live, counting on across `Invalidate`. A reply for a retired id is
  stale, and a stale load gets an immediate `FreeTiles([id])`.
- **Only a 404 means "no such tile".** Every other status is transient and
  retried. `TileReply.Unusable` means that the server answered with a tile that
  is no use. Data (damaged, too large) is failed while retained, in the view as
  in the ring, and never downshifts. An image that did not decode is transient:
  the device may have been short of memory, and what lies under it stays drawn.
  JS fetches it anew then, past the copies of the service worker and the browser,
  but only once: without the server the next request gets the stored copy, which
  may be good.
- **Holes** (`ChartTileSource.Missing`). Where a tile failed, a source shows
  nothing. With `MissingTile.Coarser` the nearest coarser tile there is lies
  under every tile of the view, loaded or not, as a loaded one may have gaps;
  under one that is `TileState.Gapped` lies the next one too, down to the
  source's first zoom. So what a finer tile leaves open shows the coarser
  one's lines and areas, and whoever draws marks of them says which of a
  coarser tile's to leave out (§10.0). `TileSelection.Coarser` has those of them
  that are not loaded: they are requested one level at a time and kept,
  failures included, like visible ones. One that fails 5 times in a row
  (`SwapCoordinator.StallAfterFailures`) is still retried, but the next one up
  is asked for too.
- **What covers the view** (`CoversView`, §8.4) is `TileSelection.Shown`: with
  `MissingTile.Coarser` a loaded tile counts once nothing that belongs under
  it is still to come, a hole once a coarser tile fills it.
- **A missing tile that may exist** (`MapFrame.HasTrouble`): it is no use, its
  last request failed, or its origin is offline. A 404 is no trouble.
  `TroubleVersion` changes with it, but not when a tile loads: that is
  `ChartTiles.TileGeneration`.
- **Link down, per origin.** Status-0 failures in a row take an origin
  offline; it then gets one probe at a time on the wake grid. The service
  worker marks its offline responses `X-Ona-Offline: 1`, and `glTiles.js`
  reports them as status 0. `OnNetworkOnline` (the browser's `online`, the
  page shown again) ends every offline spell and asks anew for what is in
  flight, but for a file of data that has arrived (§8.5). An origin whose
  last source is removed has nothing to probe it, so its spell ends; a caller
  that stages it again asks anew, as often as its own throttle allows. The
  link state survives `Invalidate`.
- **`NextWakeMs`** is null or later than `t` after every `Tick(t)`; the host
  arms its one timer from it (§2.3). A seeded fuzz test holds this.
- **Texture budget.** JS keeps tiles as layers of texture pages
  (`glTilePool.js`), and each reply names the page; `TileCache` evicts whole
  pages, never a retained tile.

### 8.4 Source swap

- A URL change is always a new handle, through `ReplaceSource`. The staged
  source loads its visible tiles while the drawn one keeps drawing; a swap
  never reduces what the helm sees. When it takes over (`SwapPolicy`
  Coverage for charts, Freshness for the rain radar), and when it is stalled,
  is on `SwapCoordinator`. A hole filled from a coarser tile stands only
  against a hole of the drawn source, never against a tile it has that is finer
  than the filler.
  A tile past 5 failures (`SwapCoordinator.StallAfterFailures`) no longer
  holds off `IsSwapStalled`; `MapFrameSwapTests` pins that value.
- **Rules for its callers:**
  - Label the step or edition from the drawn handle.
  - Step the rain radar only while no swap is pending.
  - Nothing asks for a cancelled address again, so the caller remembers it
    and stages it at the next sign that it may load (`StalledSwapRetry`). A
    settled move counts only after a wait that doubles with every stall of
    that address (`StalledAddress`, frame time); the network coming back and
    a doubted address count at once. Each address is logged once.
  - Check `IsOffline` before re-staging a stalled swap.
  - `CancelReplacement` keeps the drawn chart. `RemoveChart` removes the
    chain.

### 8.5 Sources of data

`TileSourceKind.Bytes`, for vector tiles; the kind is the source's and its
replacements', and everything else of §8 holds for both kinds.

- **Hand-over.** `glTiles.js` fetches such a tile as any other and holds the
  file; the host copies it into a pooled buffer of `VectorTileStore`
  (`TakeTileBytes`) and queues it for decoding. A file over
  `DecodeLimits.MaxBytes` is dropped by the renderer as `TileReply.Unusable`.
- **In two steps.** `OnTileArrived` when the file is here, `OnTileLoaded`
  once it is decoded, some frames later. In between the tile is in flight.
  The link hears from the file, not from the decoding. What has arrived is
  neither dropped with the queue of an origin gone offline nor asked anew on
  `OnNetworkOnline`.
- **Gaps.** `OnTileLoaded` and `Restore` say whether a part of the tile's own
  square has no area (`TileCoverage`, seen at 64 x 64 points); the store
  remembers it for a restore (`VectorTileEntry.HasGaps`).
- **Budget.** Such a tile counts in the same `TileBudget` as a page of its own, by
  the bytes of its records on the GPU and of the pooled arrays the scene keeps
  them in (`VectorTileBatches.StorageBytes`).

### 8.6 Vector layers (`VectorTiles`)

A vector layer is a `TileLayer` like the others: `TileLayers` numbers its
sources, plans its rings, counts it among the charts and makes it the active
one, swaps and removes it. Its batch is only its key; its tiles are drawn by
`GlEngineHost.VectorTiles`, which decodes for a share of each frame before
`MapFrame.Tick` (§2.1).

- **Owners.** The pyramid and decoding budget: `VectorTiles`; the next tile:
  `VectorTileStore`; the batches per tile and world copy: `VectorTileBatches`;
  what a tile tells besides its picture: `TileFeatures`;
  the names: `NameReader`, drawn by `MapNames` (§6.4); the marks of electronic
  charts (`VectorChartStyle.HasMarks`, which have no names), their soundings and
  the places for the depths of their wide hazard areas: `S57MarkReader`,
  drawn by `S57Marks` (§10.0); the outlines of waters: `PolygonOutlines`.
- **Facts.** The reader also keeps what a popup tells of each mark but an islet
  (`S57FactReader`), once for a feature: the tile's bytes are gone once it is
  drawn. A text is cut at 300 bytes; past 256 KB a tile's further marks have no
  facts, and are all there; their popups say that details are missing.
- **Styles** (`VectorChartStyle`, listed in `VectorStyles`). A layer has one for
  its life, and everything that differs between vector charts is on it: rules,
  palettes, tile size, holes, whether it may be see-through, and the lines over
  what is enlarged (`ChartLimits`, §10.0). Each style has
  its own decoder, which goes with its last layer. A rule takes a feature by a
  text or by a range of numbers; both are looked up once per layer of a tile,
  never per feature. It draws areas, lines, or points as dots of a fixed size
  (`StylePart.Dot`), which are line records without length.
- **Palettes.** Those of a style have the same colours in the same places, and
  the colours of one all differ: tiles are painted anew in place.
- **The look of the base map** (`OsmBaseStyle`) is a nautical chart's, with
  water in one greyed colour: the tiles have no depths, and no style rule may
  look as if they had. Flats OpenStreetMap lacks mean nothing; only a nautical
  chart tells what dries. Nor does a missing reserve outline or runway: they
  are drawn where OpenStreetMap has them. The `park` layer's class is free
  text, so every one is a reserve but `OsmBaseStyle.NotReserveClasses`.
- **The look of an electronic chart** (`S57Style`). A tile can have charts of
  several scales one over the other and does not tell them apart, so the order of
  the rules puts the shallowest on top, whatever the order in the tile; what has
  no depth looks shallow. Whoever adds a rule keeps to that: the deeper, the
  further down. Its shades keep their order in brightness on every theme; in
  high contrast, for a screen in the sun, each step is at least 1.4 to 1.
- **High contrast** has palettes of its own for both styles, and marks with
  black edges and figures on fills that a black figure reads on.
- **Stretched tiles are not thinned** (`BuilderOptions`): those of the last zoom
  a style's rules draw at (`VectorStyle.LastZoom`), and every tile of a style with
  `MissingTile.Coarser`, as any of them may stand in for a finer one.
- **Dashed outlines** (`StyleOutline.DashPx`) run around each area on its own;
  solid ones are drawn once between two areas (`PolygonOutlines`).
- **No stall.** Tiles being decoded, or waiting for a gesture to end, are in
  flight; a frame with such work counts as progress for `TilesStalled`.
- **The night palette** is far apart in brightness, because the night chain
  (§10.0) dims it as it does images.
- **Failures.** A tile that does not decode is logged and left out
  (`TileReply.Unusable`); the frame goes on.
- **The address.** Tiles in view missing one after another raise
  `AddressDoubted`, but not those of a chart with `MissingTile.Coarser`. With
  `GlEngineHost.NetworkOnline` it is what `MapSession` and `HistoryMap` have the
  app look the tile address up again on; a new one comes as a source swap
  (§8.4), and a stalled one is cancelled (`TileLayers.SettleSwap`) and staged
  again later.

## 9. Context loss

The engine keeps in C# everything it draws, so a lost GPU context costs the
picture and nothing else (`GlEngineHost`, "Context loss"; `MapFrame`).

- **While lost** nothing ticks, pointer records and tile replies are
  dropped, and the wake timer holds only the restore deadline
  (`GlEngineHost.ContextRestoreTimeoutMs`; JS runs its wake timer while
  lost for it). The textures are gone: tile pages, both atlases and every
  created texture (§5.4), whose owners make them again after the restore.
  JS keeps the URL templates and the slot colour chains (§5.5).
- **Background** is JS's alone: the context is opaque and every draw clears
  to the CSS `background-color` of the renderer's element, re-read when a
  theme or night class (`themeClasses.js`) on any of its ancestors changes.
  The canvas is see-through before the first draw and from a loss to the
  first draw after the restore, as an opaque canvas without a picture is
  black (`glRenderer.js`).
- **Restore deadline.** One restore request (`IGlBridge.RestoreContext`) at
  the deadline, `Failed` at the next (`GlEngineHostTests`).
- **The page hidden** (`GlEngineHost.SetPageHidden`, driven by
  `MapLifetime` for the chart and History alike): hidden time counts for
  neither deadline and nothing is reported. Shown again, a lost context gets
  the whole restore deadline again, also after `Failed`, and the tiles a
  whole stall window, their backoffs and in-flight requests restarted as on
  `online` (§8.3). See `GlEngineHostTests` and `MapLifetimeTests`; the
  page's own part of a resume is §9.2.
- **On restore** the host invalidates the sprite atlas, marks the scene
  dirty, invalidates the frame, gives the vector tiles back to it
  (`VectorTiles.OnContextRestored`, `MapFrame.Restore`: nothing fetched, so
  they show again offline; a source with `MissingTile.Coarser` keeps its
  failures for that, which tell the coarser tiles it needs), invalidates the
  camera export, reports the
  bounds, requests a frame and raises `ContextRestored`, on which the
  `GlyphAtlas` rebuilds in that first frame. A `GpuTexture` stopped being
  resident at the loss; its owner's `EnsureCreated` makes it again in that
  first frame (§5.4). Replies from before the loss are stale.
- **Health** (`IMapEngineHealth`): `FirstFrame`, `ContextLost` /
  `ContextRestored` once the engine has stopped or restored itself,
  `TilesStalled`, `Failed` with its `Failure` (`NotLoaded`, `NoWebGl2`,
  `Stopped`), and `Recovered` once a failed engine draws again (§2.2). A map
  that never started does not recover.
- **Creating it.** `MapEngineFactory` never throws: a browser without
  WebGL2, a failed import or a hang gives a map without a renderer, whose
  surfaces take every call and whose start raises `Failed`.
- **On `Failed`** the page shows `ChartUnavailable` in the map's area, by
  `Failure`; on the Map page the relative plot stands in beneath it (§9.1).
  Nothing reloads by itself: the notice's Reload asks the server first
  (`onaReloadWouldFail`). On `Recovered` both go. See
  `MapEngineFactoryTests`, `MapLifetimeTests` and
  `MapPageEngineHealthTests`.

### 9.1 The Map page while the context is lost (`MapEngineRestart`, `Map.EngineHealth.razor.cs`)

- **While lost** `MapEngineRestart.ContextLost` is true: the page shows
  `RelativePlotFallback` beside `#mapDiv`, `.map-container` carries
  `chart-engine-lost`, and each data tick rebuilds the one
  `RelativePlotModel` from the same controllers the chart reads, then
  re-renders the fallback alone.
- **On restore** the engine draws every layer from what it holds, with what
  the page set or removed meanwhile. A loss cancels a drag in progress and
  changes nothing else in an edit (§10.9).

  **Rule for a new layer:** it keeps what it draws in C# and takes its
  calls while lost. Add it to `ContextRestoreTests.Layers` by hand: the test
  notices a new scene slot that stays empty, not a new layer in a slot
  others draw in.
- **Reinit** (`MapSession.Reinit`) drops and restores the context, so the
  page goes through the loss and restore above. A tile stall asks
  `MapEngineRestart.RequestReinit`, which refuses while offline or cooling
  down, and defers while an edit is in progress (`IEditSessionState`). A
  real loss is never deferred and drops a pending reinit.

### 9.2 The Map page back from the background

Within 5 s of a resume the data, the AIS targets and the chart are live
again, for a server that answers a handshake within about a second.
`background-resume.spec.js` checks that they come back, the unit tests
below each deadline on a fake clock.

A resume is the page shown again, or a sleep with the page showing, which
`InstrumentFreshnessWatch.LookForSleep` finds from the two clocks. It does
the same for the data and the link, once per waking.

- **Data** (`SignalkClient.Resume`): every instrument goes stale, and no
  reading counts as live until the server answers a request query over the
  stream, nor each source's next one (`InstrumentReadings`). AIS and radar
  targets age by their own fix time, placed on the server's clock by the
  last hello (`ServerTime`); `ServerClockWatch` reconnects for a new hello
  when that clock or the device's was set. Values of unknown age
  (`ObservationKind`) never count as now. An arrival among the backlog moves
  the route only after the server confirms its leg (`AutoAdvanceService`).
- **The link** (`StreamWatchdog`): a sleep may have cut it unnoticed, so
  after a resume the answer has `ResumeLimit`; a silent or broken link is
  replaced at once, and a reconnect in its backoff goes now. A server that
  does not answer request queries costs a reconnect per resume. See
  `StreamWatchdogTests` and `SignalkClientResumeTests`.
- **Tiles.** The service worker aborts the boat server's chart requests on
  the show, on `online` and when the page goes (`DROP_TILES`), else after
  `TILE_TIMEOUT_MS`: Chromium keeps a request the page dropped, and six take
  every connection to the server. That is longer than the engine waits for a
  tile (§8.3), so a slow one is in the cache when the page asks again
  (`service-worker.js`, `hung-tiles.spec.js`). It answers a tile it stored at
  once; one older than a day (`TILE_FRESH_MS`) it then compares with the
  server's, for the next time the chart asks. One that did not decode is asked
  for with cache `reload`: that comes from the server only, and takes the stored
  one's place.
- **AIS:** pushed soon after the show and a new link (`AisPushTimer`).
- **Radar:** §10.5. **Deadlines of the engine:** §9, the page hidden.

## 10. The chart page (`MapSession`)

- **Layers.** The page and its controllers call the feature that draws, as
  `Layers.X.Method(...)` on the session (`IMapLayerSource`, the contracts in
  `MapLayers.cs`). A call takes effect at once and answers directly; what
  goes wrong is thrown at the call. A feature implements its contract and
  is one line in `MapSession.Wire`, over a `MapLayerContext`, whose
  `Own(layer)` hands the layer's teardown to the session.
- **Silent layers.** Before the start, after a failed start and after
  `MarkDisposed`, `Layers` is `MapLayers.Silent` (`NoOpLayers`: a map
  without the feature). So a caller reads `Layers` at each call and never
  keeps a layer.
- **The view** is on the chart (`ViewLayer`, §3.3c).
- **Page callbacks** (`IMapPageCallbacks`, implemented by `Map.razor`) are
  what the chart reports to the page: the view's, called by the view, and
  the popups' actions, called by the popups. The page hands itself in
  `MapInitRequest.Callbacks`, with the edits that own the presses in
  `MapInitRequest.Edits` (§3.3c). The AIS pushes, the radar and the
  engine's deadlines each follow the tab through `IPageVisibility`.
- **The page's frame** goes to the own-ship layer, whose `frameListeners`
  in `Wire` get it first, in their order (the edit tools, the view, the
  radar); then the own-ship layer draws it, so the boat is drawn in the view
  that follows it (`MapSessionTests.The_View_Is_On_The_Chart_And_Reads_The_Pages_Frame`).
- **State.** What the page sets is kept by the layer that draws it, so a
  context restore needs nothing pushed again.
- **Radar** is on the chart (§10.5), attached to the app's
  `RadarOverlayHost` while the engine runs.
- **Units.** The page sets the helm's `UnitSystem` on every layer with a
  figure in its labels (`IShowsUnits`, `MapLayers.SetUnits`; for the depths of
  electronic charts `Charts`, which hands them to `S57Marks`); an AIS
  target's figures come with their unit, as read (`Figure`). Only texts
  follow it: what a layer draws, and what the page hands it, stays in
  metres, m/s and nautical miles.
- **Chrome.** The chart page sets no zoom-button state, so `glChrome.js`
  builds no zoom buttons there (the topbar has them).
- **Waypoints and MOB** (`WaypointLayer`): see its doc. An MOB's ping is a
  pulse (`RequestPulseFrame`, §2.1); its elapsed time is the age of data,
  on a `TimeProvider` timer, so no frame stage reads a clock. See
  `WaypointLayerTests`.
- See `MapSessionTests` for the wiring and each layer's tests for its stages.

### 10.0 Charts, rain radar, filter and night (`Engine/Layers/Charts`)

- **Wiring.** `ChartLayers` is `Charts` and `RainRadarLayer` is `RainRadar`,
  over one `MapAttribution`, which also says the unit and datum of the depths
  while an electronic chart is on (`DepthCredit`). They drive `TileLayers`;
  `ChartLayerController` calls only the chart methods. Slots, swap
  policies, order, opacity ramp, rebuilds without a blank and one chart
  in the place of another (`RemoveChartLayer(id, coveredBy)`) are
  `ChartLayers`' doc; the tile side is §8.4.
- **Vector charts** (§8.6) take the same slots, order, ramp, filter,
  night chain, credit and rebuilds. The controller draws the vector base
  map in the raster OpenStreetMap's place; the raster one stays when the
  vector one cannot be added. The vector server answers an empty file
  where it has no data, which counts as loaded, so a base-map switch
  completes there too. The server's S-57 charts are switched on like its
  charts of images and go on top.
- **What an electronic chart lacks** (`ChartLimits`, its notice
  `ViewNotice`), for a style with a
  `VectorChartStyle.EnlargedLine`. Upright lines, in the chart's slot and order,
  lie over what is drawn from tiles coarser than the view's; they follow the view
  in every frame that changes its tiles. One notice goes to the page
  (`IMapPageCallbacks.OnChartNotice`), only in a frame at rest: tiles missing
  (`MapFrame.HasTrouble`) or drawn without some areas
  (`TileGeometryBuilder.LostPolygons`) or marks (`S57MarkReader.LacksMarks`), enlarged by how much, or off below the
  chart's first zoom where no other electronic chart is drawn. Any part on screen
  that no opaque chart above hides counts (`TileLayers.CoveredTo`), also a strip so
  narrow that it lies between two lines. A drawn tile on screen whose marks do
  not all read is told as missing under any chart or finer tile too, as hazards
  are drawn over those. It goes by the
  tiles' gaps (`TileFeatures.Gaps`), not by the chart's bounds, which are wider
  than its data: only for *off* there is nothing better than the bounds. That a
  chart has nothing at a place within them is not told. A server that fills its holes
  itself, as charts-provider-simple does, does not tell, so nor does the notice.
- **The marks of electronic charts** (`S57Marks`, `FramePhase.Layers`, before
  `ChartLimits`): buoys, beacons, lights, wrecks, rocks, obstructions and
  islets, each a sprite upright over every tile slot (`SceneSlot.ChartMarks`),
  and the soundings, figures under them.
  `S57Symbols` says what a feature looks like, `S57Shapes` which kind of mark
  that is and how dangerous, `S57MarkLooks` its colours in the theme, and
  `S57MarkList` which are drawn:
  - A buoy, beacon or light of a coarser tile is left out where a finer tile of
    the chart that is drawn has an area (`TileFeatures.HasAreaAt`), unless that
    tile lacks marks. A hazard or an islet is never left out for that: a finer
    tile may not have it again. Only tiles in the draw list are read, so what
    only a coarser tile has goes once finer tiles take its whole place.
  - The same mark in two tiles is drawn once: the same symbol and depth at the
    same place, to a unit of the coarser tile.
  - None is left out for want of room. Where an opaque chart above has areas,
    buoys, beacons and lights are hidden; hazards and islets are not, as the
    chart above may not have them.
  - Islets lie lowest, then the hazards, then beacons, buoys, topmarks and
    flares: a hazard's disc would hide an aid's symbol. The hazards lie by depth,
    whatever they look like, deepest first, so that the shallower symbol is on
    top; over them all what has no depth and does not look deep.
  - A wreck, rock or obstruction of known depth that does not show above the
    water can have its depth on it, in the helm's unit (`Unit.DepthFigure`: cut off,
    never rounded): a dotted ring of its kind, filled as its symbol is (a deep
    one in the deepest water's colour), and the digits, written together
    (`DepthDigits`). A wide area of one has the digits on a plain oval. Without
    the sprites a hazard keeps its symbol.
  - A wreck, rock or obstruction is filled unless the chart proves it deep (or
    calls a wreck not dangerous): what is not known is dangerous.

  - **Which figures show** (`S57FigureList`), of soundings and hazards
    together: the shallowest first, and one is left out for a figure as shallow
    or shallower within 24 px at the zoom rounded down to halves. Without its
    figure a hazard keeps its symbol.
  - **A figure is whole or not there**: not where a symbol drawn over it, another
    figure or another ring meets its box (`S57MarkLooks.HitBox` and `RingBox`:
    what is drawn, not the sprite's box). One not shown for that still counts for
    the distance, so no deeper figure takes its place. Where a hazard's symbol
    would hide a shallower sounding, the hazard's ring shows the sounding's
    figure, on the ring of a dangerous one, if there is room for it; its popup
    tells that sounding whether there is room or not. A hazard without a figure
    says nothing about the depth there.
  - A sounding of a coarser tile is left out where a finer tile has an area, and
    under an opaque chart. Choosing does not depend on the order of the tiles.

  - **Hit** where it is drawn: the box of what was written for it (`HitBox` of
    a symbol, `RingBox` of a ring, none for a mark the atlas has no sprite of),
    in `SceneSlot.ChartMarks`; soundings and islets are not. The drift figures
    (§10.7a) keep clear of the same boxes and of the soundings; the name pills of
    marks, vessels and waypoints of the hazards' boxes only (§6.2).

  Which marks are chosen again only when the tiles drawn of an electronic chart or
  of a base chart above one change, or the stack (`TileLayers.MarksVersion`), and
  the figures then, at a step of the zoom, with a new unit and after a turn of more
  than 3 degrees. A failure
  takes the marks and soundings off, not the chart, until every such chart was
  off, and `ChartLimits` says "Marks missing". It says so too where the atlas has
  no room for a hazard's sprite or a digit; what it can draw stays then. No
  figure is drawn with a digit missing, which would be another depth.
- **The legend's shades** (`IChartLayers.DepthShades`): the style's depth
  colours in the theme's palette after the chain of the base charts
  (`SlotColorFilters.OnBaseChart`: filter, wash and night), so a swatch is as the
  chart is. Empty while no electronic chart is on. `DepthShadeLegend` shows them
  under the first such chart in Layers and in the map legend, in the helm's unit
  (`Unit.DepthText`); they say nothing of a draught or of safety.
- **Rain radar** (`RainRadarLayer`): one frame staged at a time (§8.4), under
  `SwapPolicy.Freshness`, native to zoom 7. A frame has an address and a time
  of its own, and the layer has no clock: `RainRadarController` hands new
  frames over and takes old ones off. `Drawn` is the frame on the chart, never
  the staged one, and `DrawnInFull` is false while its tiles do not cover the
  view as it is: a missing tile is not "no rain". `DrawnChanged` tells when they
  do again, not when they cease to; the controller gives a pan 30 s.
- **Filter and night** are slot chains (§5.5, `SlotColorFilters`). The
  History map has the night chain but no chart filter and no wash.
- **The History map's base** is the vector map and its names, big type
  included, with the seamarks over it. Only where the page starts with no
  known vector address does the raster OpenStreetMap stand in, and it goes
  once the vector map's tiles cover the view. The address is asked for while
  the page is there (`VectorBaseMap.Hold`), not for a map that failed to
  start. The seamarks and the raster map end at their last zoom (19), as on
  the chart page; only the vector map goes deeper. A fit goes no closer than
  `HistoryMap.MaxFitZoom`.
- **The theme.** The layout sets the page's theme classes and announces it
  (`PageTheme`); the Map and the History page then have their map read its
  palette again, from the canvas's chart theme as on the chart page (§10.8).
- **A lost context.** The layers are the engine's state: the restore
  re-requests every tile and re-uploads every batch (§9); the chains are
  the renderer's.

### 10.1 AIS (`Engine/Layers/Ais`)

- `AisLayer` is the chart's `IAisLayer`. A push goes to an `AisScene`,
  which owns the seq/baseSeq protocol; a refusal, or a push that breaks
  the protocol, answers false and the controller resends a full snapshot.
  The layer never throws.
- **Origin and world copies.** Every AIS batch is written relative to one
  `CameraOrigin` (shared with `WaypointLayer`, `MarkSet` and the own ship);
  each target is a feature of its own, its marker in the copy the camera
  shows (`WorldWrap.NearView`) and its lines and crosses continuing from it.
- **Drawing** is `AisTrails` (`Tracks`), `AisLines` (`CpaOverlays`) and
  `AisMarkers` (`Icons`), each documenting its style and costs. The own
  boat's projection to its CPA point starts at the fix the own-ship layer
  feeds (`AisLayer.SetBoatPosition`). Animated targets pulse
  (`RequestPulseFrame`, §2.1, and `IWakeSource` while every ring in view
  is invisible and no beacon is in view) and hold still under `GlEngineHost.ReducedMotion` (§2.3).
- **Colours** follow the theme (`AisColors`, §10.8); the ship-type colours
  (`AisPalette`) keep their hue, darkened on the COG vectors of a light
  chart (`AisColors.VectorScale`: 0.45, high contrast 0.3).
- **Hits.** The key is `AisHitKey` (slot generation, slot, part), so
  `TryResolveHit` never names a vessel that left. `FocusVessel` raises
  `VesselFocused`, which opens the popup (§10.6). See `AisLayerTests`.

### 10.2 AtoNs, marine POIs and Crow's Nest points (`Engine/Layers/Marks`)

- `AtonLayer` (`IAtonLayer`) and `MarinePoiLayer` (`IMarinePoiLayer`) read
  `AtonPayload`s and `MarinePoiPayload`s into a `MarkSet`, which owns the
  snapshot diff, drawing, visibility, names and hits.
- **Names** follow the AIS labels toggle and harbour mode (`IMarkNames`,
  set by the AIS layer). They never take a Danger prefix: a buoy is not an
  alarm, so its symbol never moves a CPA, MOB, warning or own-ship label.
  An AtoN's name is `AtonPayload.Name`, never the popup title's MMSI
  fallback. A floating mark that reports itself off position says so in it, and
  without a name of its own that is its label.
- **Buoyage regions.** `AtonPayload.RegionB` swaps the red and green of the
  lateral marks, nothing else. `IalaRegion` tells it from the position by coarse
  boxes after the map in IALA Recommendation R1001: close to a border between
  the regions a mark may have the other region's colours. Its shape, a can to
  port and a cone to starboard, is right everywhere.
- **Order.** Crow's Nest points under POIs under AtoNs under the AIS layer,
  in `Icons` and in `Labels` alike.
- **Crow's Nest points** (`CrowsNestLayer`, `ICrowsNestLayer`) are advisory:
  a hazard of theirs is no Danger label, takes no severity colour and does not
  look like a chart hazard (one slate square for every type). An empty
  snapshot is "off". They take no name off the base map (`IHarbourNames`):
  the plugin's sources need not have every marina.
- **Hits** go to the popup host (§10.6): `TryResolveHit` gives the
  payload, `TryGetShown` the mark under a key now. See `AtonLayerTests`,
  `MarinePoiLayerTests` and `aton.spec.js`.

### 10.3 Own ship and tracks (`Engine/Layers/OwnShip`)

- **`OwnShipLayer`** (`IOwnShipLayer`) draws the page's `FramePayload` and
  only what the frame resolved (`MapFrameBuilder`): true angles only, and a
  stale fix with no vector, course, current or laylines. A stale fix keeps
  the faded boat and nothing else: the listeners get no position
  (`SetBoatPosition(null, null)`) and the distance rings go.
- **Listeners.** Each fresh fix goes to every `IOwnPositionListener` (the
  waypoints, AIS, the anchor, the edit tools; `Wire` lists them) and the
  frame's track segment to `OwnTrackLayer`.
- **Course parts and routes.** The active route's marker suppresses the
  course's destination marker (`SetCourseMarkerSuppressed`), and editing
  the route hides the course line (`SetCourseOverlayHidden`); the route
  layer (§10.7) calls both. `DestinationMarker` is the one drawing of it
  for both.
- **World copies**: the boat takes `WorldWrap.NearView` and every figure
  moves with it by whole worlds.
- **`OwnTrackLayer`** (`ITrackLayer`) draws the trail and the server track
  in `Tracks`, coloured by speed (`SpeedColor.RampAt`) between the chart
  theme's three speed colours (§10.8); the view's `CameraAnimator` is its `Animator`, so a re-clip
  waits while a camera animation runs.
- **A lost context**: all of it is the layers' state, so the restore
  re-uploads it. See `OwnShipLayerTests` and `OwnTrackLayerTests`.

### 10.4 Anchor watch (`Engine/Layers/Anchor`)

- **`AnchorLayer`** is the chart's `IAnchorLayer` (its own line in `Wire`,
  made before the own ship, which feeds it as an `IOwnPositionListener`).
  It is only the chart's picture: the anchor alarms read `NavigationData`,
  whatever the chart draws.
- **State, not commands.** The page sets state (the anchor, its radius,
  incomplete, previewing, raising, move mode, the fixes); the look is a
  pure function of it (`AnchorLook`), written in the next Layers stage. A
  non-finite position clears the watch, and an anchor without a usable
  radius is drawn unarmed, never as an armed pin without its circle. Every
  call that sets, moves or clears the anchor or commits where it was dragged
  starts with `TakeInput` (§3.1).
- **Drawing** is in `Routes` above the own ship's lines and under every
  marker (`AnchorFigures`); the move handle in `EditHandles` (§7), hit only
  in move mode. "Radius not set" is a `Danger` label, never hidden. Colours
  follow the theme (§10.8); every sprite is in the atlas up front, so a
  state change draws in its own frame.
- **Fixes.** Nothing starts at a stale fix (§10.3): the rode line goes, and
  the alarm look keeps its answer for the last fresh fix. The swing trail
  (`SwingTrail`, `TrailLines`) samples on the monotonic clock, so a
  wall-clock step changes nothing.
- **Move.** What the page commits is what stays drawn: the moved position
  (`GetAnchorMovedLatLng`) is null until the helm drags, and reading it ends
  a drag under way. `AnchorDragPosition` is a look at it in between, for the
  Auto radius: it takes no input, ends no drag and commits nothing. A drag the
  page never read does not outlive move mode, and a server move
  (`SetAnchorPosition`) drops the drag, so a Set never undoes it. The rules are
  on `AnchorLayer`.
- **World copies**: everything is relative to the anchor's copy near the
  view (`WorldWrap.NearView`), so a pan writes nothing.
- **A lost context**: all of it is the layer's state; the restore draws the
  watch, a preview and a dragged anchor as they were.
- See `AnchorLayerTests` and `SwingTrailTests`; `anchor.spec.js` drops,
  previews, drags and sets on the chart, and checks the alarm look both ways.

### 10.5 Radar (`Engine/Layers/Radar`)

- **Wiring.** `RadarLayer` is the chart's `IRadarLayer` (the helm's radar
  settings) and its `IRadarOverlayHost` (`IRadarLayer.Overlays`). The app's
  one `RadarOverlayHost`, which the singleton `RadarOverlayManager` drives,
  forwards to it: the session attaches the wired layer's `Overlays` after
  the layers open and detaches it in `MarkDisposed` and after a failed
  start, so the singleton holds nothing of a gone engine. While none is
  attached a start reports false and the manager retries quietly. The radar
  takes the fix (none while stale) and the true heading from the page's
  frame (`IOwnFrameListener`), never COG or magnetic.
- **One `RadarPicture` per radar** (a dual-range radar's two ranges are two
  pictures), each with its own `RadarStreamStateMachine` (§11) and
  `RadarPolarImage`. A start the chart cannot hold throws
  `RadarOverlayException`, the manager's start failure.
- **Spoke frames** paint the C# picture on the socket's callbacks and ask
  for a frame; nothing crosses to JS there. While the picture's square
  touches the view, the Layers stage uploads the dirty row runs straight from
  the picture's memory and, having uploaded, calls `Redraw()` (§2.1): the
  textures changed, the record did not. Out of view it makes and places the
  picture but sends no content and has nothing drawn; the first frame that
  shows the picture sends all that was painted meanwhile.
- **Placement and true motion** (`RadarPicture`, `RadarSpokeOrigins`): the
  picture is centred on the antenna (fix plus `RadarAntennaOffset`), never on
  the position the spokes carry (§11). An echo stays over the ground where
  its spoke found it; only the rings and the spokes to come go with the
  antenna.
  The antenna is not the middle of the projected square: Mercator stretches
  towards the pole (at 52 degrees 50 m of the ground at 12 nm, 800 m at 48 nm),
  and `RadarRecord.CentreY` tells the shader how far off it is.
- **The stream's states follow the picture.** A frame painted without a live
  fix is `RadarFrameOutcome.Unanchored` (NoFix), one the GPU has no room for
  `Undrawable` (NoGpu); NoFix wins, as an unplaced picture is not drawn
  whatever the GPU. In both, nothing of the
  picture is on the chart and it keeps painting, so it comes back current;
  the chart never shows live over an empty picture.
- **C# and the shader.** `RadarRecord` (`RecordLayouts.cs`) states the
  sampling, from the place in the projected square over the one on the ground
  to the cell; `RADAR_VS` / `RADAR_FS` in `glPrograms.js` implement it, and
  `RadarPolarSampler` is its CPU twin for the tests. The cells are never
  downsampled: a small `MaxTextureSize()` splits the rows over parts
  (`RadarTextureSplit`). The record is in the world, so north-, course- and
  head-up turn it with the chart; the helm's trim turns it in the shader. A
  picture any of whose textures the renderer does not hold is not drawn,
  never in part.
- **Rings and labels** (`RadarRings` in `Routes`, the labels an
  `ILabelSource`) follow the theme (§10.8) and are offered again whenever a
  picture's rings or their place change (`RadarPicture.LabelVersion`).
- **The page hidden** (`IPageVisibility`, `js/gl/glVisibility.js`) closes
  every spoke socket; shown again they reopen, and the picture is kept or
  cleared under the stream's one freshness rule (`RadarStreamStateMachine`,
  `StaleAfter`), decided before the first frame drawn. The NO DATA chip stands
  until a spoke arrives.
- **Context loss** takes the textures; the picture stays in C# and the
  restore's first frame makes and uploads them whole, split anew for a GPU
  with another limit, or off the chart as NoGpu where it does not fit.
- **Accuracy.** `RadarCanvasOracleTests` replays a frozen capture through the
  picture and `RadarPolarSampler` against a reference canvas painter (its
  tolerances are on the test). `RadarLayerTests` samples the uploaded
  textures with the record's values against the picture.
- See `RadarLayerTests`, `RadarCanvasOracleTests`, `glDraw.test.mjs`,
  `glPrograms.test.mjs`, `glVisibility.test.mjs`, `radar.spec.js` (the fake
  radar through the real shader: closes, reconnects, placement north-up and
  head-up, context loss) and `radar-resume.spec.js` (the page hidden for
  under and for over `StaleAfter`).

### 10.6 Popups and tooltips (`Engine/Facades/Popups`, `MapPopupHost`)

- **Owners.** `MapPopupLayer` decides which feature's box shows and where;
  `PopupPlacement` places it (with `HudBands`); `MapPopupHost` renders it;
  `glPopup.js` only measures and writes. Their doc comments hold the rules
  for taps, hover, auto-pan, flipping and failures.
- **Wiring.** `MapPopupLayer` is one line in `Wire`, after the layers it
  reads: the page's host (`MapLayerContext.Popups`), the popup frame
  (`BrowserPage.PopupFrame`: `GlPopupFrame` in the browser, `NoPopupFrame`
  in tests), the view, the page's edits, and one `IPopupSource` per layer
  with popups, asked in order (`OwnBoatPopups`, `AisPopups`,
  `WaypointPopups`, `MarkPopups.Atons`, `MarkPopups.MarinePois`,
  `MarkPopups.CrowsNest`,
  `ChartMarkPopups` (§10.0: one box per place, shown as an AtoN's),
  `NotePopups`, `RegionPopups` §10.8, `RoutePopups` §10.7). A layer with
  popups adds its source to that list; one that opens popups by itself
  (a focus from the panel) is also an `IPopupOpener`.
- **Taps** hit-test by slot (§7); the first source that answers opens its
  `IPopupFeature`. While an edit owns the presses (`IEditSessionState`) a
  tap opens nothing and closes the popup. Taps on the popup itself never
  reach the canvas. A finger or pen cannot hover: its tap opens the
  tooltip along with the popup.
- **Features** are made on open and asked every frame without allocating
  (`IPopupFeature.TryAnchor`); a feature that leaves the chart closes its
  box. Content is a `MapPopup` or `MapTooltip` record
  (`Services/Map/MapPopups.cs`).
- **C# / JS boundary.** Content reaches the host after the frame or event,
  never inside it, in the order posted (`CallsRun` for tests). JS reports
  each box's size and the HUD bands; C# places, and only a changed place
  crosses (`IPopupFrame.Place`: one transform, the tip's x, `data-ona-side`).
  The order of the HUD elements is shared (`TOP_HUD` / `BOTTOM_HUD` in
  `glPopup.js`, `HudBands`). Following a moving camera allocates nothing
  and re-renders nothing in Blazor.
- **The page.** One popup and one tooltip, each `data-ona-anchor="<id>"`,
  the popup `data-ona-popup="<kind>"` (`domHookKinds.js` `POPUP`,
  `MapPopupHost.ChromeOf`), one view per kind, positions from
  `CoordinateText` in the helm's format. Actions are the page's
  `IMapPageCallbacks`; a failing one is logged, never thrown; the page asks
  before a destructive one (`IConfirmationService`), with the popup left
  open. The host renders only on its own changes, never on the page's data
  ticks.
- **Auto-pan** never runs while the view follows the boat or the helm
  holds the chart (§3.3c), and never undoes a pan of the helm's own.
- **Layering.** The host sits in the chart's upright `.map-viewport` over
  the canvas, under the HUD tier, the controls and the alarm banners, and
  hides with the chart while its context is lost (`app.css`).
- See `MapPopupLayerTests`, `PopupPlacementTests`, `MapPopupHostTests`,
  `glPopup.test.mjs` and `popups.spec.js`.

### 10.7 Routes (`Engine/Layers/Routes`)

- **`RouteLayer`** is the chart's `IRouteLayer`: `SavedRoutes`,
  `ActiveRoute` and the next waypoint's label; `RoutePopups` has the
  popups and tooltips. `ActiveRouteController` drives it.
- **Direction of travel.** The controller hands the active route over in
  travel order: the server counts `pointIndex` that way (from the last
  stored point when the route is reversed), and so does every waypoint
  number the helm sees (AGENTS.md, "Route legs count in the direction of
  travel").
- **One drawing per route.** A route's points are held once, projected
  into one continuous world line (`WorldLine`), and drawn, hit, labelled
  and popped up in the one world copy on screen (§3.4). A route over the
  date line goes the short way.
- **The course line.** While an active route is drawn the course line's
  own marker is off; while the active route is edited
  (`SetActiveOverlayHidden`) neither shows (§10.3, §10.9).
- **Bad data.** A route with a point that is no position is not drawn at
  all, never with the point left out: that would show a leg nobody
  planned. The page asks for no line of such a route either
  (`RouteGeometry.IsWhole`). The helm is told once.
- **The points.** A route that becomes active is drawn from the store's copy;
  the server is asked when the store has none that can be read. A change to
  the route reaches the drawing through the store.
- **Gone or unreadable.** An active route the server no longer has, or with
  a point that cannot be read, leaves the chart; the helm is told once and
  it is asked for again every 30 s. The store's word that it is gone is
  enough (`ActiveRouteController.KeepChanged`); a server that only does not
  answer leaves the last drawing, asked again every 5 s.
- **Taps** go by slot (§7): an AIS target, the own boat, a waypoint pin or
  a note's pin over a route's waypoint wins it; the context menu's rows
  for the waypoint still reach it. A tap on a waypoint of the active
  route other than the next skips to it (`JumpToRouteWaypoint`); a tap on
  a line opens the route's popup.
- **Progress.** How far an active waypoint is, and when the boat is there,
  the popups ask the page as they render (`IMapPageCallbacks.ProgressTo`):
  the engine is pushed no text that changes with every fix.
- **A new palette** keeps the old sprites until the atlas has the new ones
  (`AtlasSprite`, shared with the anchor, waypoints, MOBs, §10.2 marks and
  the search pin).
- See `RouteLayerTests`, `active-route-nav.spec.js`, `route-popup.spec.js`
  and `route-wp-next.spec.js` (through `routeScene.js`).

### 10.7a Forecast flows (`Engine/Layers/Forecast`)

- **Wiring.** `FlowLayer` (`IFlowLayer`) draws any flow over the chart; its
  `IFlowLook` is what differs between two of them. `Wind` is one with
  `WindBarbs`; `Current` (`CurrentLayer`) has one with `CurrentArrows` and
  the `DriftFigures` beside them. It draws the symbols it is handed: which
  positions, which hour and when to ask the server are the page's
  controllers'.
- **Slot.** `SceneSlot.Forecast`, over the charts and their names and under
  the marks of electronic charts, the radar, the routes and the targets. The current is under the wind
  (`FlowLayer.CurrentOrder`, `WindOrder`).
- **Barbs** stand on the position and point where the wind comes from, true
  north up whatever the chart's turn. Knots in every unit system. A sprite
  per 5 kn (`WindBarbs.ShapeFor`), asked of the atlas when it is first
  drawn; the southern hemisphere mirrors the same sprite.
- **Current arrows** are centred on the position and point where the water
  goes: one sprite, drawn 16 to 34 px long by drift, up to 3 kn. Below 0.1 kn
  a dot, which needs no direction.
- **Drift figures** are in the helm's unit (`ICurrentLayer` is an
  `IShowsUnits`), the unit in the legend. They are `LowerLabels` (§6.4) under
  the names of the map: a figure is left out where it would lie on a label, a
  symbol or an arrow or under a wind barb (`BarbObstacles`) or a mark or a
  sounding of an electronic chart (`S57Marks`), and no label ever moves or goes
  for one.
- **A push** is compared by index: equal symbols cost nothing, another hour
  at the same positions projects nothing.
- No hit: a tap goes through to the chart.
- See `FlowLayerTests`, `CurrentLayerTests` and `glFlowSprites.test.mjs`.

### 10.8 Notes, regions, circle preview, search pin

- **Wiring.** `NotesRegionsLayer` (`INotesRegionsLayer`) is one line in
  `Wire`, after the view, which its focus moves and which holds the search
  pin. It makes `RegionLayer`, `CirclePreviewLayer`, `NoteLayer` and
  `SearchPinLayer`. Editing a region's outline is §10.9.
- **One reading of a ring.** `RegionRing` is the one rule for the chart
  and the hazard alarm (`HazardousRegionAlarmRule`), so the alarm sounds
  where the chart shows the hazard: edges the short way round, straight on
  the Mercator plane. `RegionRings` unwraps the points once; nothing wraps
  them again.
- **Fill = hit.** `PolygonFill` fills by the even-odd rule, which is what
  a tap is tested with (`HitTester.TestPolygon`). A ring too tangled to
  fill keeps its edge, which takes the taps. `PolygonFillTests` holds the
  property test.
- **Taps** (§7: the top slot wins). A note's pin wins over a route under
  it, and a route over the region it crosses. A region's popup is on the
  copy of the ring that was tapped.
- **A region the server has wrong.** `RegionApi` keeps only the outer
  rings that are an outline (`RegionRing.IsOutline`), never repaired; a
  region with none left still takes the place of its earlier version, so
  no outline stays on the chart or in the alarm that the server no longer
  has (`ResourceNormalizer.Region`). A region not read whole is not
  editable (`SignalkRegion.IsEditable`). `RegionFlawNotices` tells the
  helm of a hazard missing or partial;
  `UnusableResourceNotices` of a route, note or waypoint the server changed
  to data Ona cannot use (a waypoint, which may be a person overboard,
  stays where it was: `ResourceStore.Unusable`).
- **Re-pushes.** The page redraws by removing and adding; `NoteLayer` and
  `RegionLayer` unlist on remove and drop the batches in the next frame,
  so an unchanged redraw changes, uploads and allocates nothing and an
  open popup stays.
- **Theme.** `ChartTheme` (`GlEngineHost.Theme`) is the one source of the
  chart's colours, of night mode and of the look on a chart (`Kind`: night in
  night mode, else the helm's choice for the chart, `Choice`: dark, light,
  high contrast, or the page's own as its theme classes say, the default). The
  S-57 and base-map palettes, mark colours and label looks are
  picked by `Kind` alone.
- **Chart colour tokens.** Every other colour is a CSS token of `app.css`,
  declared once per chart theme on `[data-chart-theme="dark"]` (also the
  root's default), `light` and `high-contrast`, the light pages matching the
  same blocks, and night's values on the night page over all of them.
  `ChartTheme` writes `Kind` to the canvas (`SetChartTheme`) before it first
  reads a colour and whenever `Kind` changes, and `resolveColor` and the
  canvas's background (`--map-empty`) are the canvas's computed style, so a
  chart's colours are those of its own theme, whatever chrome surrounds it.
  A new chart colour needs a `--map-`, `--ann-` or `--sev-` token in the
  dark block (`AppCssTokenTests`).
  `RefreshPalette`,
  `SetNightMode` and `SetChartTheme` of `IMapStyleLayer`, and the same of
  `HistoryMap`, tell it, and it tells nobody but the host and the label looks.
  A choice changes `Version` only where it changes the look, so not at night
  and not when it is the page's own. Both pages tell the choice as soon as the
  map is mounted, before its first frame, and again when the setting changes
  (`MapDisplaySettingsController` on the chart page). Most
  layers follow it through `ThemeColors`, so the first frame after a change
  is drawn in the new colours. `ThemeColors` tells its layer of every
  `Version`, whether a token's colour differs or not; the charts' night filter
  and marks and the History map compare `Version` themselves. Whatever is drawn
  or cached from `ChartTheme` follows `ThemeColors` or compares `Version`,
  never a colour or a single property: a layer may read `Kind` besides its
  tokens. A rebuild of the label atlas reads no colour again. A hazard's fill
  and glyph red is the same in every theme; its edge takes the theme's danger
  ink.
- **Inks.** Every chart ink, at each opacity it is drawn at, has a contrast
  of 2 to every area of its theme's S-57 and base-map palettes (on the dark
  chart, or an OKLab difference of 13), and of 1.5 wherever the sliders take a
  light chart within its limits (§5.5). On a pale raster chart under the dark
  theme every line has a contrast of 2 by itself or its casing (§4.3), the
  rings' labels by their halo and the History page's dots by their edge, both
  of the same colour. The danger ink also
  differs by 7 in OKLab from every area without red or green. `--map-empty` is
  told from every depth shade (`ChartInkTests`). Dimmed on purpose, and held
  to none of this: the passed leg and the passed dot, a course that is being
  stopped, an anchor that is being raised, the waypoint's laylines, a ruler
  leg to a boat without a fix and a stale own boat. The canvas has its own
  `--sev-danger` on the dark and light charts and `--sev-warn` on the light
  ones; the app keeps its severity colours. The map legend's swatches carry
  the chart's `data-chart-theme` (`IChartLayers.Look`), and those of the
  symbols stand on that look's deep water (`ChartLegendGroundTests`). An
  alarm and a warning differ in the width of their lines and crosses as
  well as in colour.
- See `MapPopupLayerTests`, `glAnnotationSprites.test.mjs` and
  `notes-regions.spec.js` (fills through the real shader, a concave notch
  and the antimeridian included; popups, tooltip, panel focus, preview).

### 10.9 Editing and measuring (`Engine/Layers/Editing`)

- **`EditLayer`** is the chart's `IEditLayer`: route editing, polygon editing
  and the ruler. The geometry is in three sessions without drawing
  (`RouteEditSession`, `PolygonEditSession`, `MeasureSession`,
  `Engine/Map/Editing`); an `EditTool` each draws one and tests its hits. The
  page reads a session back as coordinates with their origins, and as null
  when the tool is off. Taps, drags (§3.3a) and the ruler's point on the boat
  are on `EditLayer`; looks and draw orders on the tools.
- **`DrawingChanged`** tells the page of a changed route or polygon, not of
  the ruler, at most once per frame; the page throttles it
  (`Map.Editing.razor.cs`). Save, Cancel and leaving the page read the
  drawing themselves.
- **What moves the geometry:** the helm's gestures and the page's edit
  calls. No server update reaches a session, and a lost context only
  cancels a drag (§9.1). An edit of the active route stays open through a
  sleep and a lost context, its overlay hidden (§10.7).
- **Undo.** `UndoRouteEdit` takes back one edit at a time, down to the
  route as loaded (`RouteEditSession.Undo`); `UndoLastPolygonVertex` drops
  the polygon's last vertex. During a drag either one cancels the drag.
  Ctrl+Z or Cmd+Z is the button, but not in a field, where it is the
  browser's.
- **Precision.** A vertex that is not moved comes back as the doubles it
  was loaded with, so `RouteApi` and `RegionApi` can tell what the helm left
  alone and keep what the editor does not show (altitudes,
  `coordinatesMeta`, a region's holes and other polygons). Points are matched
  by position (`StoredPoints`); a route that reads the same both ways is
  matched in the direction of its names.
- **What a save goes over.** A save reads the resource from the server
  first and writes over what it read; only what the helm changed is written
  (name, hazard flag, shape each on its own), so another client's change to
  the rest stands. The server has no conditional write: a change that
  reaches it between that read and the write is overwritten. Region saves:
  `RegionEditSession`; route saves, copies and Save & navigate: `RouteEdit` and
  `Map.RouteEditing.razor.cs`; deletes whose answer is lost:
  `ResourceDeletion`.
- **Not over another client's shape.** A route's points and name, and a
  region's outline, are written only over those the edit opened or an
  earlier save of it sent: when another client changed them, nothing is
  written and the helm is told (`RouteApi.UpdateAsync`,
  `RegionApi.UpdatePolygonAsync`); Save copy keeps a route's drawing beside
  theirs.
- **A failed save keeps the edit open**, with what the helm drew; only a
  stored resource ends it. A route save first keeps a draft in the browser
  (`IRouteDraftStore`), shared by the app's tabs (`RouteDraftStore.Hold`,
  `TabHolds`), until the server has it or the helm discards it.
- **One save of a kind at a time** (`SaveGuard`, with its time limit and the
  helm's "Stop waiting"). **One edit at a time, and none is lost without a
  question** (`Map.Editing.razor.cs`: `EnterEditAsync`, `MayEndEditAsync`,
  `NavigationLock`).
- **A new resource is written with PUT at an id made here** (`ResourceId`),
  so a save again after a lost answer (`ApiResult.IsNoAnswer`) writes over it
  instead of making a second one.
- **A MOB waypoint is never edited**: its dialog does not open, and
  `ResourceStore.UpdateWaypointAsync` refuses it by the server's copy. Only
  the Resources page deletes one, and not an active one while a MOB alarm
  shows.
- **A position** is a `ChartPosition`: a waypoint, note or route with any
  other is not created, and an import or export leaves it out and says so.
- **`ResourceStore` is the truth after a write.** A region, route, waypoint
  or note written from any page goes into the store once the server has
  taken it (`ResourceWriter`), so the chart and the hazard alarm follow with
  the WebSocket down too, and a list read or a write answer that crosses a
  delta never undoes what came after it.
- **Draw order.** Every tool's line is in `CpaOverlays` from
  `EditTool.LineOrder` on, above the CPA overlays; the polygon's fill is in
  `Regions` at order 1000, above the saved regions (§4.3).
- **Cursor.** The ruler's crosshair is a class on the map (`GlEditCursor`,
  `js/gl/glEditCursor.js`, styled in `app.css`), as the page's own `editing`
  class is for a route or a polygon.
- **No fix.** A leg at a boat without a live fix is faint and its figures
  are dashes (`MeasureTool`): an old distance never looks like a current one.
- **The date line and the poles.** Routes, the ruler and `PolygonGeometry`
  run the short way; the polygon is read by `RegionRing` and filled by
  `PolygonFill` (§10.8), so it looks as the region saved from it will.
- **Costs.** What did not change is not built again (`EditTool`); a pan or a
  steady frame writes nothing.
- See `EditLayerTests`, `EditTextsTests`, the session tests in
  `OnaPlotter.Tests/Engine/Editing`, `RouteEditTests`, `RegionEditTests`,
  `PinWriteTests`, `SaveGuardTests`, and `measure-tool.spec.js`,
  `region-edit.spec.js`, `route-edit.spec.js` and `route-save.spec.js`
  (through `editScene.js`).

## 11. Radar (`Engine/Radar`)

- `RadarSpokeStream` (behind the one-socket `IRadarSpokeTransport`) feeds
  `RadarStreamStateMachine`, which owns reconnect, stale and the reported
  `RadarStreamState`. `RadarFrameProcessor` is the one owner of the spoke
  checks and decodes (`RadarSpokeDecoder`) into `RadarPolarImage`.
- The picture is centred on own boat's fix plus the antenna offset, never on
  the spokes' `lat` / `lon` (`RadarSpokeDecoder`).
- Repeated warnings go through instance-owned `LogGate`s, never a static.

## 12. Test rules for the engine

- Tests are functional: they check what is drawn, sent or reported.
  Allocating nothing per steady frame is a design goal, kept in the code
  and in review; no test asserts allocated bytes or wall-clock time.
- No test sleeps or polls the wall clock. Tests drive frame time as plain
  numbers and async time with `FakeTimeProvider`, and they await what the
  code dispatched (`HistoryMap.CallbacksRun`).
