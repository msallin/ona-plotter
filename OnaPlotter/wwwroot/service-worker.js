// Service worker for OnaPlotter PWA.
// Caches the app shell for faster loads; network-first for API calls.

// v2 -> v3: chartOverzoom module extraction (shape change).
// v3 -> v4: chart-tile cache-as-you-view (new rule below).
// v4 -> v5: errorRelayBoot.js + themeApply.js + index.html shell update;
//           bundle precaches the new boot script so an iPad that
//           loaded an older version doesn't keep serving it offline.
//           Bump CACHE_NAME on EVERY shell-asset change going forward
//           (favicon, css, html, any APP_SHELL entry).
// v5 -> v6: harden tileCacheFirst against Cache API rejections so
//           Firefox no longer surfaces tile fetches as
//           "ServiceWorker intercepted ... unexpected error".
// v6 -> v7: PWA standalone scrollbar fix (sidebar 100dvh + body
//           overflow lock) + sidebar-collapse user toggle. CSS
//           changes only, but APP_SHELL precaches need a refresh.
// v7 -> v8: anchor-on-route-activate JS marker clear (race fix)
//           + in-place route edit forces active-route refetch.
//           Bundled C# changes won't affect SW behaviour but the
//           helm should see the fixed flow on the next reload, so
//           bump triggers an app shell refresh.
// v8 -> v9: sidebar-collapse moved into NavMenu foot; iOS fullbleed
//           map-container fills full viewport (no -3rem topbar gap)
//           so Safari's bottom toolbar no longer overlaps the HUD.
// v9 -> v10: anchor-raise visual feedback (dim marker until SK delta
//            confirms) replaces the optimistic clear that masked
//            errors and raced the next sync tick.
// v10 -> v11: wheel zoom + arrow-step + reverse + save-as-copy in
//             route edit; Stop Navigation now uses the same dim-and-
//             wait pattern as anchor raise instead of optimistically
//             clearing local state.
// v11 -> v12: route activation no longer auto-raises the anchor (only
//             the reverse direction stays); editing the active route
//             temporarily hides the active overlay to avoid double-
//             drawing, restores after Cancel/Save.
// v12 -> v13: tile cache cap 1000 -> 5000 + LRU promotion on hit
//             (delete+re-put moves entries to end of insertion order
//             so trim evicts least-recently-used). keepBuffer 4 -> 6
//             on tile layers for snappier route-planning pans.
// v13 -> v14: post-sail-readiness follow-ups - sidebar-collapse
//             driven by user setting only (no longer forced by
//             :fullscreen / .ios-fullbleed CSS so the chevron toggle
//             works in fullscreen); active-route hides the regular
//             polyline so the dashed-leg overlay isn't double-drawn;
//             route HUD shows passed/total nm; iPad follow centres
//             the boat above the geometric centre; CPA dismiss
//             cooldown 30s -> 15min; PNG PWA icons + apple-touch-icon
//             so iPad install shows the OnaPlotter logo; prev/next
//             waypoint buttons in route HUD; AIS popup autoPan off.
// v14 -> v15: real-browser :fullscreen now hides the topbar (matches
//             .ios-fullbleed) so the 100dvh map-container fits the
//             viewport without 3rem of bottom overflow on Firefox /
//             Chrome / Edge; Settings + other overflowing pages get
//             a main-as-scroll-container fallback under :fullscreen
//             so the helm can scroll Settings while in real
//             fullscreen.
// v15 -> v16: branded boot loading screen (favicon-derived SVG +
//             spinner + build stamp from js/version.g.js); phone
//             first-run default collapses the sidebar to the icon
//             rail; nav menu picks up a tighter @media trim under
//             600px so labels + icons fit without crowding.
// v16 -> v17: drop the body { overflow: hidden } chain we added under
//             :fullscreen for non-map pages. On Firefox the chain
//             ate Settings / History / Resources scroll instead of
//             routing it to <main>; reverting to the natural document
//             scroll restores it. Map page is still locked via the
//             body:has(.map-container) rule.
// v17 -> v18: stop hiding the topbar in :fullscreen / .ios-fullbleed
//             so zoom / night / liveness / exit-fullscreen affordances
//             stay visible while fullscreen. Map-container falls back
//             to its non-fullscreen calc(100dvh - 3rem) height. Also
//             explicit pointer-events: auto on the route prev/next
//             and autopilot buttons inside the non-corner HUDs (the
//             parent .hud / .hud-panel pointer-events: none was
//             swallowing taps on those new buttons).
// v18 -> v19: scoped main-as-scroll-container fix for Settings /
//             Dashboard / History / Resources in fullscreen. Just
//             constrain <main> itself (height 100dvh, overflow-y
//             auto); leaves html / body alone so the chain that
//             tripped Firefox in v17 isn't reintroduced.
// v19 -> v20: outer-try guard on tileCacheFirst: any unhandled
//             throw / sync-rejection from the cache-API path now
//             falls through to a 504 placeholder rather than
//             rejecting respondWith(). Helm reported recurring
//             "ServiceWorker intercepted ... unexpected error" on
//             Firefox; v6 hardened the documented failure modes,
//             v20 catches the residue (clone-throw on quirky
//             Response bodies, sync-throws from cache.put on low-
//             memory Firefox, ...). Also drops the LRU clone+put
//             promotion on cache hits - helm reported "no single
//             tile loads" which points at body-stream contention
//             between the served response and the background put.
//             We accept FIFO eviction and ship reliable tile
//             rendering; LRU was nice-to-have, tile delivery is
//             not negotiable.
// v20 -> v21: tile-cache audit follow-ups.
//             - /signalk/* + WS pass-through and app-shell cache
//               handlers now wrapped (passThroughOrPlaceholder,
//               appShellCacheFirst) so a fetch / Cache-API rejection
//               doesn't bubble into respondWith and trigger the
//               same Firefox SW-intercept error we squashed for
//               tiles in v20.
//             - tile-cache reference module-scoped (getTileCache);
//               eliminates per-request caches.open() spin-up.
//             - trimTileCache throttled (every 50 puts) + single-
//               flight + parallel-delete; was running a full
//               cache.keys() walk on every successful put.
//             - keepBuffer 6 -> 10 on the OSM / OpenSeaMap base
//               and per-chart layers (leafletInterop.js); larger
//               in-DOM tile retention so small route-planning pans
//               don't re-fetch.
// v21 -> v22: network-first for /js/*, /css/*, and the document root.
//             Stale-while-revalidate (the previous strategy) caches
//             a working JS module on first visit AND keeps serving
//             that exact byte-for-byte cached copy on every
//             subsequent visit until the cache is bumped manually.
//             Every deploy that adds a new C#-callable export to a
//             JS module (e.g. setGuardZoneWarningRingVisible in PR
//             #143) crashes the helm's NEXT page load with a
//             Blazor "value is not a function" because the new C#
//             code calls a function the cached old JS doesn't
//             have. The cache eventually refreshes in the
//             background and the helm's NEXT-NEXT load works - but
//             one crashed reload per deploy is one too many; e2e
//             CI surfaces it as a hard failure.
//             Network-first fetches fresh on every online load and
//             only falls back to cache when the network is gone.
//             The 304-revalidation path keeps the bytes-on-the-wire
//             cost low (Kestrel sends ETag, browser sends
//             If-None-Match, server replies 304 with no body when
//             unchanged). Offline launch still works because the
//             network failure surfaces the cached copy.
// v22 -> v23: radar range-ring labels + emphasised active-ring stroke.
//             css/app.css is in APP_SHELL so a stale precache would
//             ship the old (label-less) styles to a freshly-loaded
//             page even with the network-first JS rule overriding the
//             code path. Bump invalidates the shell precache so the
//             helm picks up the new label styling on next launch.
// v23 -> v24: route-total dashed divider scoped to big-screen mode,
//             closing border under the chart-filter Display section.
//             Same APP_SHELL invalidation reasoning as v23.
// v24 -> v25: chart-filter Reset button always visible (with
//             :disabled state styled when at defaults). CSS gained
//             a new :disabled rule, so the precache must refresh.
// v25 -> v26: topbar place-search SearchBox + search-pin overlay
//             (Phase 2 of the geocoder feature). New CSS rules
//             under .topbar-search* / .search-pin* land in the
//             APP_SHELL precache; bump invalidates the stale shell.
// v26 -> v27: Place-search Phase 3 - own-data separator + source
//             badge. Adds .topbar-search-separator + -badge CSS
//             under APP_SHELL.
// v27 -> v28: Place-search Phase 4 - Nominatim fallback + offline
//             empty-state hint. Adds .topbar-search-empty-title
//             / -hint CSS under APP_SHELL.
// v28 -> v29: Place-search dropdown switched to HUD-card tokens
//             (--hud-card-bg / -stroke-in / -stroke-out / -halo /
//             --hud-ink) so the dropdown matches HUD opacity in
//             night / dark themes instead of looking transparent.
// v29 -> v30: SearchBox.razor rewritten to use @bind + request-id
//             counter (was: value="@_query" + manual @oninput +
//             CTS chain). The previous controlled-input pattern
//             raced keystrokes against in-handler StateHasChanged
//             calls, dropping characters and (often) preventing
//             a search request from firing at all.
// v30 -> v31: SearchBox.razor rewritten AGAIN - fully uncontrolled
//             input (no value=, no @bind). The renderer never
//             writes the value attribute, so the helm's typing
//             can't be clobbered. Added searchBoxJs.js for the
//             programmatic clear / fill-on-pick paths.
// v31 -> v32: AnchorEditPanel + HudAnchorCard component shapes
//             changed (manual JS-only fallback removed; plugin
//             v2.0.0+ is the only supported source). The cached
//             v31 WASM still references the dropped CanRaise /
//             OnAutoSetRadius / Manual / ManualRadiusMeters
//             parameters, so a freshly-deployed shell loaded into
//             a stale-WASM browser throws InvalidOperationException
//             at render time. Bump invalidates the precache so the
//             helm pulls the new framework on next launch.
// v32 -> v33: SearchBox state-cleanup pass - explicit
//             StateHasChanged so the spinner shows during the
//             in-flight call; catch-all around SearchAsync so
//             any decorator regression degrades to empty list
//             instead of leaving the dropdown in a half-rendered
//             "stopped working" state.
// v33 -> v34: AnchorEditPanel SetRadius mode reverted to pick-then-
//             Set with on-map preview (was: live-commit, which
//             couldn't show "Auto-grows-as-boat-drifts" without
//             spamming PUTs). Panel gained OnPreviewRadius parameter
//             and an .anchor-edit-set button; lost the SetRadius
//             Close button. Cached v33 WASM passing the old shape
//             would render a panel without preview wiring.
// v34 -> v35: .top-row z-index 1 -> 1000 so the SearchBox typeahead
//             dropdown (which visually overflows from the topbar
//             into the map area) renders ABOVE the leaflet map
//             panes + HUD cards. The dropdown WAS rendering - the
//             helm could see the rows in the HTML inspector - but
//             the parent's stacking context capped its effective
//             z-index at 1, so the chart painted over it.
// v35 -> v36: History page no longer sends a viewport bbox to the
//             track API. Helm-visible: loading "yesterday" while
//             zoomed at home harbour now returns the full passage
//             instead of just the marina pixels. Framework files
//             go through cache-first, so without this bump a
//             helm with the v35 cache would keep loading the
//             old (bbox-sending) WASM after redeploy.
// v36 -> v37: Mobile layout pass.
//             - More menu trims Centre / Fit Track / Legend / Tips
//               on phone + scrolls if it still overflows.
//             - Depth HUD now expands on phone (rows were always
//               hidden by mobile CSS; now hidden only when collapsed).
//             - Topbar tightened (smaller icon buttons, narrower
//               SearchBox, smaller padding).
//             - Search input gets text-overflow: ellipsis on phone.
//             - Alarm-history button replaces text with a clipboard
//               icon + count badge (markup change: alarm-log-icon
//               span replaces alarm-log-label-short).
//             - Active-route HUD hides per-leg TTG / ETA + the
//               prev/next chevron buttons on phone (route-total row
//               carries the macro time).
//             CSS-only + small markup tweak; WASM is unchanged
//             except for the new History icon helper. Bump
//             invalidates the precache so helms pull the new CSS +
//             markup together.
// v37 -> v38: Route HUD spacing + ResourceHttp timeout handling.
//             - Bumped --panel-gap 9 -> 16 px so the bc-stack
//               (anchor + active route) has visible breathing room
//               above the bottom bar.
//             - On phone, lifted .hud-stack-bc by an extra 64 px so
//               it floats ABOVE the depth / heading corner cards
//               instead of sharing the bottom band (route card was
//               340 px wide on a 390-wide viewport, leaving no room
//               for the corners next to it).
//             - ResourceHttp.{Get,Post,Put,Delete,PostCreate} now
//               also catch OperationCanceledException when the
//               caller didn't cancel - that's the HttpClient
//               timeout path, which previously bubbled past the
//               helpers as TaskCanceledException and reached
//               Blazor's renderer error UI ("An unhandled error has
//               occurred"). Failures still surface as toasts; the
//               banner only fires for genuine bugs now.
// v38 -> v39: ResourceStore added: live route / waypoint / note /
//             region sync via SignalkClient.OnResourceDelta + REST
//             reconcile on reconnect. Adds new JS export
//             leafletInterop.updateRoute (in-place setLatLngs +
//             popup refresh + dot rebuild). Stale leafletInterop.js
//             without updateRoute throws "value is not a function"
//             on first remote-route delta; bump invalidates the
//             precache. Closes the multi-plotter route-edit
//             sync gap (plotter A edits, plotter B's polyline now
//             updates without reload).
// v39 -> v40: Mobile layout iteration 2.
//             - --panel-gap 16 -> 4 px and dropped the 64 px phone
//               lift on .hud-stack-bc. Helm: "too much padding".
//             - Expanded HUDs paint OVER the bottom menu + the
//               route/anchor cards via :has(.hud-panel-expanded)
//               -> z-index pop on the parent stack. Tap a corner
//               to expand; details overlay everything; tap again
//               to collapse. Same behaviour on every breakpoint;
//               desktop wasn't seeing the issue today but the
//               policy is consistent.
//             - Chart-quick-bar is no longer hidden on phone -
//               smaller chips (font 0.62rem, padding 2px 8px) so
//               the helm can flip charts without diving into the
//               full Layers panel.
//             - Topbar on phone: overflow-x:auto + scroll-bar-
//               hidden so a still-wide row (auth chip + update
//               chip + search + zoom + night) scrolls horizontally
//               instead of clipping off the right edge on FF
//               Android. Also shrunk topbar-icon-btn 1.75 -> 1.5
//               rem and the SearchBox cap 180 -> 160 px.
// v40 -> v41: .hud-value gets `white-space: nowrap` so the unit
//             suffix span never wraps onto its own line. Helm
//             reported a depth of "38.2 m" rendering as "38.2"
//             on one line, "m" on the next on a narrow BL card;
//             the inline-box boundary between the digit text
//             node and the .hud-unit <span> was a wrap
//             opportunity. The TR wind card already had its own
//             nowrap rule; lifting it onto the base class covers
//             depth, route metrics, and any other corner value
//             with the same shape.
// v41 -> v42: New Layers > Marine services section +
//             marinePoiLayer.js module (OSM Overpass overlay for
//             fuel docks, marinas, harbours, moorings, slipways,
//             piers, chandleries, drinking water, pump-outs).
//             LayersPanel gained ~9 toggle parameters + a new
//             child component; cached v41 WASM passing the old
//             shape into the v42 panel component would render
//             without the new section AND error on unknown
//             parameters during diff. Bump invalidates the
//             precache so the helm pulls the new framework on
//             next launch.
// v42 -> v43: Multi-plotter sync extended to waypoints / notes /
//             regions. Map.razor subscribes to ResourceStore's
//             per-type Changed/Removed events and pushes redraws
//             via MapResourceController.Redraw{Waypoint,Note,
//             Region}Async. ResourceStore.HandleRegionDelta now
//             populates OuterRings on delta-fed regions (mirrors
//             RegionApi.GetAllAsync) so the Leaflet polygon
//             actually renders. Resources page gains a manual
//             Refresh button that calls RefreshAllAsync.
// v43 -> v44: HTML-escape route name + note title before they reach
//             Leaflet's bindTooltip (leafletInterop.js addRoute /
//             updateRoute, noteLayer.js addNoteMarker). Without
//             this, a remote-edited resource name like
//             '<img src=x onerror=...>' executed on hover because
//             bindTooltip writes its string argument straight to
//             innerHTML. waypointLayer was already safe via
//             formatWaypointTooltip's existing esc() calls.
// v44 -> v45: Drop Map.razor's 60 s resourcePollTimer +
//             RefreshServerResourcesAsync. ResourceStore now keeps
//             waypoints / routes / notes / regions live via the
//             resources.* SK delta subscriptions (PR #238) and
//             reconciles via REST on every reconnect, so the
//             page-level poll was redundant work. The
//             ToggleLayersPanel-open path narrows to a radar-only
//             refresh (radar fields aren't published over the SK
//             delta stream). Per-delta handlers now flush the
//             filter cache + topbar-search index when an add /
//             remove changes the cached counts so the panel and
//             search pick up the change without waiting for a pan.
// v45 -> v46: ResourceStore snapshot caching + event-fire cleanup.
//             The Routes / Waypoints / Notes / Regions read
//             properties cache the IReadOnlyList and only rebuild
//             when the underlying dictionary mutates, so a HUD that
//             reads Count + then iterates no longer allocates a
//             fresh list per access. Event invocations route through
//             a shared SafeInvoke helper instead of ~30 inline
//             try/catch sites; Replace{Type} reuses one instance
//             HashSet for the upsert-membership lookup and only
//             allocates the stale-id list when there's actually one
//             to remove.
// v46 -> v47: Resource reconcile observability. RefreshAllAsync
//             gains a `cause` parameter ("startup", "page-mount",
//             "manual", "reconnect") that surfaces in the
//             reconcile-started + reconcile-complete structured
//             logs, so a helm reading the journal can tell why a
//             reconcile fired without correlating timestamps. The
//             reconcile-complete line now reports per-type added /
//             updated / removed counts (not just totals), so it's
//             obvious when "everything stayed the same" vs "5
//             routes deleted server-side". Connection-edge
//             transitions log explicitly so the journal shows when
//             deltas paused / resumed.
// v47 -> v48: ResourceStore extracted to a typed cache primitive
//             (ResourceTypeCache<T>). Per-type duplication -
//             dictionary, snapshot list, Changed/Removed events,
//             subscriber-throw guard, Replace logic - all collapse
//             onto one generic class; ResourceStore composes four
//             instances (one per resource type). The public API
//             (Routes / Waypoints / OnRouteChanged / ...) is
//             unchanged via custom event accessors that forward to
//             the inner cache; existing subscribers keep working
//             without any code change on their side.
// v48 -> v49: Mobile layout helm round.
//             - chart-quick chips: 10-char + ellipsis truncation in
//               C#; combined (pointer:coarse) AND (max-width:600)
//               override drops the touch-floor 44px chip height to
//               28px on phones so the strip doesn't crowd the
//               chart underneath.
//             - prev/next waypoint chevrons re-shown on phones
//               (previously display:none in the phone @media).
//               Per-leg TTG/ETA stays hidden so DTW/BRG/VMG fit
//               on one line.
//             - Route-total row drops the TTG span (variable-width,
//               sometimes wrapped onto a second line on phone);
//               keeps the fixed-width "ETA HH:MM". flex-wrap:
//               nowrap + white-space: nowrap enforce single line.
//             - --ctrl-bar-height bumped per config to match
//               actual rendered bar heights (mobile 48->58,
//               pointer:coarse new override 70). Earlier guesses
//               left the route HUD overlapping the bar; new values
//               place it exactly --panel-gap above the bar's top
//               edge across desktop / iPad / mobile / big-type.
//             - Free/Follow promoted from the More menu's phone-
//               overflow block to the always-visible bar so the
//               phone bar reads [More, Free/Follow, Layers]. The
//               More-menu row carries .ctrl-more-mobile-hide so
//               it's suppressed on phones to avoid duplicating
//               the bar version.
// v49 -> v50: Region popup + map upgrade + Resources active-route pin
//             + global prose dash style.
//             - leafletInterop.addRegion gained five params
//               (isHazard, areaSqM, centerLat, centerLon,
//               radiusMeters, createdAtIso). Cached v49 WASM
//               calls the old 4-arg shape and the new JS would
//               render the popup without metadata; bump invalidates
//               the precache so the helm picks up matched bundles.
//             - Hazard regions render in red with an always-on
//               warning glyph at the centroid; popup includes
//               area, coords, created, hazard chip, plus an Edit
//               button next to Delete.
//             - Resources page pins the active route at the top
//               with View-on-map / Stop actions.
//             - Codebase-wide prose dash style: " -- " (em-dash)
//               replaced with " - " (hyphen) in comments, README,
//               UI strings - helm-readability pass, no behavioural
//               impact.
// v50 -> v51: Range-scale chip now carries the zoom level inline
//             (e.g. "0.5 nm  | z14") so the helm reads distance and
//             zoom from the same chip; the standalone Leaflet
//             zoom-level badge (already display:none for a few
//             revisions) stays hidden. CSS + JS only; bump
//             invalidates the precache so the helm picks up the new
//             .ona-range-scale-zoom rule on next launch.
// v51 -> v52: Anchor Auto formula now factors swing + tide drop.
//             AutoRadiusPreview was "current distance + 5 m" (or
//             "armed-max + 5 m"). New shape is
//             swing + tide-drop + 5 m margin, where:
//               - swing = AnchorPeakRadius (worst-case observed
//                 since drop) -> AnchorCurrentRadius -> haversine,
//                 in priority order.
//               - tide-drop = max(0, TideHeightNow - TideHeightLow)
//                 from environment.tide.* deltas; reflects the
//                 extra effective scope the boat will swing on
//                 between now and the next predicted low water.
//               - 5 m margin: blanket safety pad.
//             AnchorEditPanel gains an AutoBreakdown parameter so
//             the chip's tooltip and the panel's eyebrow both read
//             the same helm-readable summary
//             ("swing 38 m + tide drop 4 m + 5 m margin"); the
//             eyebrow is now computed live (was a static string set
//             at panel-open) so it follows the boat as the swing
//             peak grows and tide ticks.
// v52 -> v53: Marine services master "Show" toggle + Layers panel
//             reorder + Resources Import/Refresh grouping.
//             - MarineServicesSection grows a header "Show" chip
//               that flips MarinePoiOverlayVisible (new persisted
//               setting, defaults true). When off, the controller
//               drops every marker AND skips Overpass fetches; per-
//               category picks survive a hide/show round-trip.
//               IMarinePoiSettings + AppSettingsService extended;
//               existing fakes updated.
//             - Misc section moved to the bottom of the Layers
//               panel (was above Marine services). Helm: chart-
//               related sections cluster at the top, the grab-bag
//               sits last.
//             - Resources page Import + Refresh wrapped in a single
//               flex group so they sit adjacent on the right;
//               previously space-between pushed Import to the
//               middle and Refresh to the far right.
// v53 -> v54: Hazard region warning glyph centring fix.
//             - .region-hazard-glyph picks up box-sizing: border-box
//               so the rendered disk is exactly 24x24 (was 28x28
//               under default content-box, putting the disk's
//               visual centre 2px below-right of the iconAnchor
//               coordinate).
//             - Inner glyph swapped from Unicode U+26A0 to an
//               inline SVG triangle + exclamation. The codepoint's
//               font-dependent baseline metrics rendered off-centre
//               on Safari / Firefox / Chrome each in their own way;
//               the SVG is pixel-deterministic.
// v54 -> v55: Quick-chip + circle-preview helm round.
//             - regionLayer.setCirclePreview switches from
//               colors.region (amber) to colors.current (violet)
//               so the in-progress circle reads as the same
//               "shape I'm drawing" family as route-edit and
//               polygon-edit. Finalised regions still amber.
//             - chart.Name no longer truncated in C# to 10 chars.
//               Truncation moves to a CSS clip (max-width:8em +
//               text-overflow:ellipsis) gated to the phone @media
//               so desktop / iPad get the full name and only a
//               390-wide phone reads "Bahamas No...".
//             - main:has(.big-type) .chart-quick-chip rule added:
//               font 0.92rem, padding 6/14, radius 16 -- ~2pt
//               taller than the default and noticeably bigger than
//               the touch (pointer:coarse) override on the helm
//               console where big-type lives.
// v55 -> v56: Alarms helm round.
//             - Per-rule disable: Settings -> Alarms now lists
//               every registered rule with a switch + a master
//               on/off; AlarmManager.Evaluate skips disabled rules
//               and drops their already-active banners.
//             - Default thresholds retuned for fewer false
//               positives: SHALLOW 3->2 m, ANCHOR TIDE 1->0.5 m,
//               WIND SHIFT 15->30 deg, lookback 5->10 min, min TWS
//               3->5 kn. Existing helms keep their stored values.
//             - APPROACH self-clears on auto-advance: the system's
//               auto-advance now dismisses the latched banner the
//               same way the manual Next-WP tap on the alarm does,
//               so the helm doesn't see a stale APPROACH for a
//               waypoint they just sailed past.
// v56 -> v57: Mobile alarm overlay round.
//             - Phone (<=600px): the floating alarm-banner stack
//               is hidden. Active alarms surface in the alarm-log
//               overlay (see next bullet) and the topbar history
//               button blinks a danger-tinted pulse so the helm's
//               eye still catches a fire.
//             - Alarm-log overlay grows an "Active" section above
//               the existing "Recent" history list - on every
//               layout, not just mobile. Each row carries the same
//               Snooze / Next-WP / Hold-to-dismiss affordances the
//               banner offered, so the overlay is now a complete
//               actionable view instead of read-only history.
//             - Phone overlay goes full-screen (top:0 + 100dvh)
//               instead of the previous 75vh bottom-sheet so the
//               Active rows + the Recent list both fit without a
//               separate scroll container.
//             - Topbar button visibility broadens to include
//               "active alarms exist" -- previously gated on
//               history / snoozed only, which left phones with no
//               affordance for live alarms.
// v57 -> v58: Coalesce ResourceStore.OnRouteChanged storms during
//             reconnect-edge reconcile. The cache fires Changed
//             for every upserted entry on the reconnect-edge
//             reconcile pass; on a 93-route boat that's 93
//             fire-and-forget tasks racing through the same JS-
//             interop path simultaneously, which on the Pi WASM
//             host blew the 5 MB stack ("RuntimeError: memory
//             access out of bounds" in the renderer trace) every
//             time the WS dropped + reconnected. Map.razor's
//             HandleRouteChangedFromStore now queues the id and
//             schedules a single drain via Task.Yield; subsequent
//             events fold into the pending set, the drain
//             serialises the per-id work. Routes were the
//             demonstrated culprit (~93); waypoints / notes /
//             regions stay on the per-id path until they show
//             the same symptom.
// v58 -> v59: Settings -> Alarms hides the empty-title row.
//             ServerNotificationsAlarmRule's Title is "" by
//             design (it's a multi-output bridge that emits
//             per-notification titles), which previously rendered
//             a label-less toggle in the per-rule list. The UI
//             loop now skips empty-title rules so the visible
//             list matches the description above it (server-side
//             notifications stay independently armed). All-off
//             master already short-circuited via the setter's
//             empty-key guard, so its behaviour is unchanged.
// v59 -> v60: Settings page restructured.
//             - Mode -> "HUD & input" header break so the chart
//               upscale / autopilot HUD / radar HUD / keep-screen
//               toggles read as a group instead of squatting
//               under the boat-class header.
//             - Alarms section: per-alarm cards each carry their
//               own Enabled toggle (new AlarmRuleEnableToggle
//               component); standalone "Enable client-side
//               alarms" card removed; master "All on/off" stays
//               at the top.
//             - Map elements (Own/AIS COG vector, radar range
//               rings) and Course (server-side approach,
//               waypoint arrival radius, auto-advance) split
//               out from Alarms into their own headers.
//             - Anchor section: ANCHOR DRAG + ANCHOR TIDE per-
//               rule cards plus the existing tide-alarm setup
//               checklist plus a NEW "Auto anchor radius" card
//               showing the swing+tide+margin formula and a
//               tunable safety-margin field (replaces the 5 m
//               const in Map.razor; new
//               AnchorAutoRadiusSafetyMargin setting persisted
//               under "anchorAutoRadiusSafetyMargin.v1").
//             - Advanced section collapsed by default
//               (advancedOpen field, in-memory only).
// v60 -> v61: Topbar + alarm overlay polish.
//             - .topbar-icon-btn + .alarm-log-btn drop their
//               fixed heights and pick up align-self: stretch so
//               every topbar button fills the full 3 rem row;
//               helm flagged the previous 2 rem-ish buttons as
//               under-using the band + awkward to tap.
//             - Alarm-log button icon switches by state: warning
//               triangle (Icons.Small.Warning, new) when active
//               alarms are firing, clipboard / note-block (the
//               existing History) when only the dismissed-history
//               is non-empty.
//             - Mobile overlay starts at top:3rem (below the
//               topbar) instead of top:0; topbar stays visible so
//               the connection chip + the now-blinking alarm
//               button are still glanceable while reviewing the
//               list. The grab-handle pill is gone -- the X on
//               the right is the single close affordance.
// v61 -> v62: Settings page tighter layout.
//             - Section reorder: Display first, Mode second, HUD
//               third (was Mode -> HUD & input -> ... -> Display
//               at the bottom). Helm asked the look-and-feel
//               picker to be the first thing the page shows.
//             - "HUD & input" renamed to "HUD". The input bits
//               (keep-screen-awake, show keyboard hints) moved
//               into Display alongside Theme + Night Mode + Big
//               screen mode; they're all global look-and-feel
//               knobs.
//             - The big Night Mode card split: Night Mode +
//               presets + Auto-flip in one card; Big screen
//               mode in its own card.
//             - Show tide + Expand all HUD panels moved out of
//               the night-mode card into the HUD section as
//               separate cards.
//             - Most col-12 content cards converted to col-sm-6
//               so two cards fit per row on >= sm breakpoints.
//               Auto anchor radius and Boat polars stay col-12
//               (the formula + the polar plot really need the
//               full width).
// v62 -> v63: Topbar button + dialog rename.
//             - "Alarm History" / "Active N" topbar label unified
//               as "Notifications N" (matches SK v2 vocabulary +
//               how helms talk about the banner stack). Icon +
//               badge already convey active vs history; the label
//               doesn't need to flick between two strings.
//             - Dialog title "Alarms" -> "Notifications". Empty-
//               state strings + the +N-more banner overflow
//               tooltip retitled to match.
// v63 -> v64: Two-layer hardening for the route-storm crash family.
//             (1) Source-side dedup in ResourceTypeCache.Replace:
//                 a content-equality function per resource type
//                 suppresses Changed for entries that didn't
//                 actually mutate during the disconnect window
//                 (steady cruise = zero diffs = zero events).
//             (2) Per-handler coalesce-and-drain extended to
//                 waypoints / notes / regions, mirroring the v58
//                 route fix; the region drain hoists the
//                 RegionStore.SetRegions call out of the per-id
//                 loop so HazardousRegionAlarmRule re-evaluates
//                 once against the final state, not N times.
//             Plus operator-fitness fixes:
//             - NotificationsApi catches per-call OperationCancel-
//               edException so MOB raise / alarm publish / ack /
//               clear surface stalls as ApiResult.Fail instead of
//               faulting the fire-and-forget Task. Was the silent-
//               death cause for the MOB retry loop.
//             - MobService.RunRaiseLoopAsync gets a top-level
//               try/catch + per-attempt retry catch so any
//               unexpected throw logs and continues rather than
//               killing the most life-critical retry path.
//             - AlarmPublisher republishes stable alarms after WS
//               reconnect; previously a SHALLOW that survived a
//               disconnect was invisible to other plotters until
//               something local mutated.
//             - SignalKNotificationAcknowledger logs ack failures
//               via Console.Error (relay -> SK server log) so
//               cross-plotter ack stalls are debuggable.
// v64 -> v65: Wire navigation.course.arrivalCircle (SK v2 Course
//             API) so the chart's arrival ring + the client APPROACH
//             alarm threshold + the route HUD all use the SAME
//             radius the server uses to fire arrivalCircleEntered.
//             Previously each leg's "you've arrived" boundary
//             differed between client (Settings.WaypointArrivalRadiusMeters,
//             default 50m) and server (per-route author's value), so
//             the helm could see APPROACH banner + chart ring in one
//             place while the SK course-provider considered them
//             outside the circle. Local setting becomes a fallback
//             for minimal SK installs that don't publish the path.
// v65 -> v66: Drop the local Settings.WaypointArrivalRadiusMeters
//             fallback. navigation.course.arrivalCircle is now the
//             ONLY source for the chart arrival ring + the client
//             APPROACH alarm threshold. Server silent = ring hidden,
//             client rule dormant. Eliminates the drift class where
//             the helm-set fallback could disagree with what the
//             course-provider plugin used to fire arrivalCircleEntered.
//             AppSettingsService loses the property + storage key
//             ("waypointArrivalRadiusMeters.v1" is intentionally not
//             migrated); IAlarmThresholds + Settings page input gone.
// v66 -> v67: Fix CPA banner trailing "- ," when COLREGS classifier
//             returns Indeterminate / None. Colregs.ShortLabel and
//             RoleLabel now return string? (null) for those cases
//             instead of empty string; CpaAlarmRule's existing
//             `is not null` check now correctly suppresses the
//             comma-separated suffix when there's no useful label.
// v67 -> v68: Three small adjustments.
//             - AisLabelsVisible setting (default ON): toggle vessel
//               name labels independent of harbor mode. Layers panel
//               gets a checkbox under Misc; the JS gate ANDs the
//               flag with !harborMode so harbor mode still hides
//               labels while it's on.
//             - Stop fanning out cache invalidation on every settings
//               change. SignalkClient, MarinePoiController, and
//               Map.HandleSettingsChanged now snapshot the inputs
//               they actually consume and skip the JS interop /
//               OnDataChanged broadcast / fetch reschedule when
//               nothing relevant changed. Previously a font-size
//               toggle re-pushed every JS state and re-scheduled
//               the marine-POI Overpass fetch.
//             - Night mode collapsed to a single binary toggle.
//               Dropped NightModePreset (dusk / soft / amber / red)
//               + the four-step cycle button + the .night-mode-amber
//               and .night-mode-red CSS variants. Helms wanting a
//               non-red dark intermediate use Theme = "dark"
//               instead.
// v68 -> v69: Settings > Anchor: "Auto anchor radius" card narrows
//             from col-12 to col-sm-6 so it pairs with the Tide
//             Alarm setup card on the same row. <pre> formula
//             gets pre-wrap + word-break so half-width on tablet
//             doesn't horizontal-scroll.
// v71 -> v72: Fix "Cannot read properties of undefined (reading
//             'appendChild')" Leaflet crash that emptied the chart
//             after enabling Radar HUD. Three-layer fix:
//             (1) leafletInterop.initMap calls a new
//                 tearDownAllRadarOverlays before map.remove() so
//                 stale radar records can't survive a navigate-away-
//                 and-back pointing at a destroyed map's wiped panes.
//             (2) radarLayer.setRangeRingsConfig defensively checks
//                 each record's map.getPanes().overlayPane and skips
//                 (with a one-shot destroy+log) any record whose map
//                 is dead. Belt-and-braces if a future code path
//                 leaks a record without going through initMap.
//             (3) MapControlsJs.InvokeSafe now also catches
//                 JSException, logs to Console.Error (relay -> SK
//                 server log), and returns. A future JS regression
//                 can no longer take Blazor's renderer down for the
//                 rest of the session.
// v72 -> v73: Radar spokes hot-loop perf:
//             (1) Uint32Array view over imageData.data + byteToRgba
//                 buffers; the paint loop now writes one 32-bit word
//                 per filled pixel instead of four bytes (~1.5x
//                 faster on busy chart conditions). Open-water early-
//                 out is unchanged.
//             (2) Spoke object pool in radarProtobuf - decodeSpoke
//                 resets fields in place on a pooled object instead
//                 of returning a fresh literal per spoke. Cuts
//                 ~1k allocs/sec on a typical recreational radar +
//                 keeps V8's hidden class monomorphic across frames.
//             (3) Hoisted lut/xLut/yLut + spoke.data refs to locals
//                 inside _paintSpoke so the JIT doesn't re-read
//                 them per iteration.
// v75 -> v76: General performance sweep. Three packages:
//             A) AIS push pipeline. AisPushService.BuildSnapshot
//                pools AisVesselPayload instances and writes fields
//                in place; the per-tick allocation drops from 200
//                anonymous-type objects to one array. JS aisLayer
//                reuses a [lat,lon] scratch tuple, skips setLatLng
//                when the position is unchanged, hoists getElement()
//                once per vessel, and rotateMarker caches the inner
//                <svg> + last-applied degree.
//             B) Boot path. Vendored Leaflet 1.9.4 (no longer
//                blocks first paint on cross-origin unpkg fetch;
//                works PWA-offline). atonLayer + marinePoiLayer
//                cache divIcons by category and skip setIcon when
//                the cached ref hasn't changed.
//             C) Per-vessel CPU. AisPalette.ShipTypeColor +
//                ShipTypeCategory + Colregs.FromAisShipType use
//                StringComparison.OrdinalIgnoreCase instead of
//                allocating a lowercased copy. AisSart.CategoryFromAny
//                fast-paths on "no mmsi:9 in context" before the
//                substring extract.
// v76 -> v77: Doubled the auth-status poll cadence: 2s -> 4s while
//             the not-logged-in chip is up, 1min -> 2min when it's
//             not. Halves the auth-probe HTTP traffic at no UX cost.
// v77 -> v78: MOB-as-waypoint refactor. The MOB button now drops a
//             waypoint with isMob=true / isActive=true / mobAlarmId=
//             <notification-id> instead of a dedicated mob-layer
//             marker. Cleared MOBs flip to isActive=false rather
//             than getting deleted, so the chart keeps a persistent
//             MOB history. mobLayer.js is gone; waypointLayer.js
//             carries the pulsing-red icon variant. APP_SHELL
//             precache invalidates so the freshly-loaded page picks
//             up the new wiring.
// v78 -> v79: Prefer environment.depth.belowKeel for HUD + Dashboard
//             + ANCHOR-TIDE math. When the bus publishes belowKeel
//             the LW-clearance math collapses to belowKeel - drop
//             (no draft / transducer-offset bookkeeping); installs
//             that only publish belowTransducer keep the previous
//             conservative formula. Display value + threshold tint
//             on the depth HUD card now show "metres under keel"
//             when available.
// v79 -> v80: Fix MOB icon not rendering after the as-waypoint
//             refactor: leafletInterop.js's addWaypointMarker mux
//             only forwarded 5 args, silently dropping the new
//             isMob / isActive flags before they reached
//             waypointLayer.js. The C# side wired them through
//             correctly all the way to the JS module entry, so the
//             POST + metadata round-tripped fine, but the chart
//             rendered the casualty as a regular grey dot instead
//             of the pulsing red MOB icon. One-line fix to forward
//             all seven args.
// v80 -> v81: Restore the active-MOB visual style + close three
//             safety gaps. (1) Active MOB waypoints now render the
//             alarm-radius circle, dashed boat <-> casualty line,
//             live midpoint bearing/distance label, pinned at-pin
//             "MOB HH:MM:SS / T+12m / lat/lon" label, and a rich
//             popup with GO (pan + zoom in) / Share / own-MMSI -
//             matching the legacy mobLayer style the helm trained
//             on. (2) Edit + Delete refused on MOB waypoints from
//             the popup UI AND the C# JSInvokable trust boundary
//             (popup buttons hidden; C# returns a helm-facing toast
//             on JSInvoke). (3) The race-window-zombie ClearAsync
//             bug: when the helm clears while the notification POST
//             is in flight, the loop now records a ClearRequested
//             flag, lets the POST complete, and fires DELETE on the
//             auto-assigned serverId so the server's WS echo can't
//             re-arm the alarm.
// v81 -> v82: MOB waypoint Edit + Delete affordances refined per
//             helm-feedback. Edit hidden everywhere (popup,
//             LayersPanel, Resources page) - editing strips MOB
//             metadata via the simpler UpdateAsync overload and
//             breaks cross-plotter correlation; Resources still
//             has the C# refusal as defense. Delete still hidden
//             from popup + LayersPanel (don't lose history during
//             a rescue) but allowed from the Resources page (the
//             manage-history surface; explicit pruning of test /
//             obsolete MOB entries belongs there).
// v82 -> v83: History page TripDetailPanel gains a Position section.
//             Trip (moving) segments show start + end lat/lon as
//             DMS-with-hemisphere; stationary segments show one
//             arithmetic-mean position over the segment's points.
// v83 -> v84: Helm-configured arrivalCircle reintroduced (partial
//             revert of the "server is sole source" refactor). The
//             SK v2 Course API spec accepts an arrivalCircle field
//             on Set-Destination / Set-Active-Route bodies; the
//             server adopts it as the effective
//             navigation.course.arrivalCircle. Settings page gains
//             a numeric input (5-1000 m, default 50). Read sites
//             (HUD ring, APPROACH alarm, auto-advance) keep using
//             the SK delta so a peer plotter changing the value
//             mid-passage still propagates.
// v84 -> v85: Anchor radius UI polish. The legacy permanent
//             "RADIUS NOT SET" tooltip on the dropped-but-unarmed
//             marker is gone (helm-flagged as visual noise once
//             the AnchorEditPanel SetRadius dialog took over the
//             instruction surface; amber pulse + dashed ring keep
//             carrying the visual cue). The SetRadius dialog now
//             gains a Close button when opened standalone from the
//             anchor-watch HUD card so the helm has a way out of
//             an accidental "Adjust" tap; the Drop -> SetRadius
//             continuation still has no Close button (helm has
//             already committed to setting one).
// v85 -> v86: COG source split + smoothed/realtime axis. The
//             "Course Over Ground source" setting becomes a four-
//             option dropdown (True / Magnetic crossed with
//             smoothed / realtime); a new "Own COG vector source"
//             dropdown drives the on-map COG vector independently
//             so the helm can pick realtime for immediate steering
//             feedback while keeping the HUD readout smoothed. The
//             legacy preferMagneticCourse.v1 boolean is migrated to
//             the new cogReadoutSource.v1 string on first load.
// v86 -> v87: Server-notification banner cleanup. CPA collision
//             alarms surfaced their target as the sanitised SK
//             context fragment ("urn_mrn_imo_mmsi_338546948") in the
//             banner body. The bridge rule now rewrites that
//             fragment (in either underscore or colon form) to the
//             helm-readable "MMSI 338546948" before rendering. Non-
//             vessel notifications (depth, anchor, MOB) pass
//             through untouched.
// v87 -> v88: Offline-resilient MOB waypoint create. The previous
//             fire-and-forget POST left the chart pin permanently
//             lost when the helm hit MOB while offline (alarm fired
//             via the local synthetic but no resource ever reached
//             the server). MobService now generates a client-side
//             Guid for the waypoint id and PUTs to /resources/
//             waypoints/{id} - SK v2 resources-api accepts PUT-on-
//             not-yet-existing as create, so a retry that lands
//             after the server already received the first attempt
//             just overwrites in place rather than minting a
//             duplicate pin. The create runs as a self-retrying
//             loop (1s/2s/5s/10s/30s/60s, same shape as the
//             notification retry); state is persisted on the
//             pending-raise record so a reload mid-retry resumes
//             the loop on the next session.
// v95 -> v96: XTE perpendicular tick visual indicator dropped. Helm
//             feedback (re-confirmed via openplotter.local live data
//             trace): the fat red bar drawn from own-boat to the
//             side of the active leg used the same red as CPA + MOB
//             overlays and read as a collision warning despite being
//             a navigation-aid. Helm asked to remove it. Other XTE
//             machinery (Xte.Classify thresholds + tests, XTE alarm
//             rule, HUD readout pill) all stay intact - only the
//             chart-overlay bar is gone. courseLineLayer.js reduced
//             to bearing-line + arrival-ring + destination pulse;
//             setCourseLine signature shrinks from 9 args to 5;
//             FrameCourseLine drops PrevLat/PrevLon/Xte/XteSeverity.
//             Reverts the legend entry from one rev ago.
// v94 -> v95: Legend now describes the XTE off-course tick. The
//             fat red line drawn from own-boat perpendicular to the
//             active route leg (cap 200 m visual length) was a real
//             helm-feedback gap - "what is this fat red line, I
//             dont see it in the legend". Same fix shape as the
//             CPA-overlay legend update one rev ago: the rendering
//             was always there, the legend just didn't list it.
//             Single swatch in the offCourse red since that's the
//             worst case; the green/amber/red severity bands are
//             described inline in the legend text.
// v93 -> v94: Legend now describes the CPA crossing-line + X overlay
//             explicitly. The previous "CPA danger" entry only
//             mentioned the marker color and didn't explain the line
//             from target -> projected CPA position; helms reading
//             the legend asked "what's the fat red line?" because it
//             wasn't called out. Added a new "CPA warning" entry
//             (amber, outer-ring band) so the two-band classifier is
//             discoverable from the legend alone.
// v92 -> v93: AP HUD Rudder row: degree sign now matches the
//             DRIFT / HDG err style (same colour and size as the
//             digit, no inline left-margin gap). Was rendering as
//             "+4.0 °" with a small gray degree while the rest of
//             the column showed "0°" tight.
// v91 -> v92: CPA call-graph follow-ups (round 2). Closes the
//             remaining Minor + Nit findings from the post-PR-264
//             review:
//             * EffectiveRadiusNm corruption-recovery (NaN /
//               Infinity / non-positive underwayNm) is now pinned.
//             * MooredVesselTracker.Cleanup catches a torn enumerator
//               instead of over-cleaning (a partial active set used
//               to drop still-moored vessels).
//             * AisPushService.BuildSnapshot threat-band integration
//               tests pin "danger"/"warning"/"none" wire strings end-
//               to-end, including the lazy-COLREGS contract for
//               non-threats.
//             * Per-vessel finite-check skip now logs lat/lon/cog/
//               sog (rate-limited to one log/min) so a recurring
//               offender is reconstructable from the SK server log.
//               Per-vessel try/catch path adds the same context.
//             * SignalkClient.OnSettingsChangedSync gains an explicit
//               re-entrancy guard - a downstream OnDataChanged
//               listener that flips a heading-pref setting no longer
//               causes a double-cascade through every HUD + alarm.
//             * SanitisePerTargetPath uses string.Create for one
//               allocation instead of StringBuilder.
//             * Cpa.cs XML doc structure cleaned up (nested summary
//               that confused IntelliSense routing).
//             * MooredVesselTracker.IsMoored uses
//               CollectionsMarshal.GetValueRefOrAddDefault for one
//               dict lookup on the slow path instead of TryGetValue
//               + indexer-set roundtrip.
//             * aisLayer.js stale "warning factor" comment updated
//               to reference the C#-pushed OuterRingMultiplier.
//             * AisVessel.Apply("buddy", ...) now logs once per
//               context the first time the wire-side spoof attempt
//               is dropped, leaving a forensic trail without
//               flooding the log.
//             Note: m3 (narrow IAisPushSettings) deferred -
//             ISP-style sub-interfaces already exist; a per-consumer
//             slice would add a new abstraction without shrinking
//             the shared FakeSettings test fixture.
// v90 -> v91: CPA call-graph architecture follow-ups from the
//             post-PR-264 review. Closes the highest-impact non-
//             blocker findings:
//             * Cpa.Result now carries CurrentDistanceNm as a free
//               byproduct of the equirectangular projection. The
//               chip pipeline + alarm rule used to each run their
//               own GeoMath.HaversineMeters call - ~1200 redundant
//               trig/sec on a 200-vessel harbour at 3 Hz dropped to
//               zero.
//             * AisPushService.BuildSnapshot extracted into four
//               helpers (TryGuardFiniteInputs / TryBuildOwnContext /
//               ComputeVesselThreat / FillPayload) so each phase can
//               be unit-tested directly.
//             * COLREGS classification is now lazy - only computed
//               when the threat band is Warning or Danger. ~600
//               wasted Colregs.Classify calls/sec saved on a busy
//               harbour, matching the eager-vs-lazy fix already in
//               CpaAlarmRule.Check. A vessel currently outside the
//               outer ring has no helm-actionable COLREGS rule
//               anyway.
//             * aisLayer.dispose() now calls safeRemoveLayer before
//               clearing each per-context dict. The old shape only
//               dropped the JS reference, leaving Leaflet's internal
//               _layers map holding every marker / vector / CPA line
//               / X-marker / label / trail polyline that was alive
//               at dispose time. Route-edit -> re-init cycles
//               leaked.
//             * OuterRingMultiplier is now pushed from C# via
//               setGuardZone(radius, lookahead, multiplier) instead
//               of being hard-coded on both sides. Single source of
//               truth in Cpa.OuterRingMultiplier.
//             * Cpa.Compute(in OwnSnapshot, ...) defends against a
//               hand-built OwnSnapshot with non-finite Vx/Vy/Lat/Lon.
//             Only setGuardZone's wire shape changed (2 args -> 3);
//             the JS coerces a missing third arg to the textbook
//             2.0 default to keep upgrade ordering safe.
// v89 -> v90: CPA blocker fixes from the post-PR-263 code review.
//             Closes six gaps surfaced by the focused review:
//             (1) CpaAlarmRule + chart-overlay now share a single
//             classifier (Cpa.ClassifyThreat with current-distance
//             gate) so the audible klaxon and the chart marker can
//             no longer disagree (the "X gone but alarm rings"
//             pattern); (2) MooredVesselTracker adds a SOG sanity
//             gate so a vessel claiming navigation.state="moored"
//             at 4 kn no longer self-exempts from CPA - the
//             ramming-spoof vector; (3) AisVessel drops the wire-
//             side `buddy` delta path so an AIS context can't
//             flag itself as a friend; (4) AisPushService.BuildSnapshot
//             gains per-vessel IsFinite checks + try/catch so one
//             corrupt record can't poison the whole tick; (5)
//             PushAsync defers cache commit until after a successful
//             push and broadens its catch from JSException to
//             Exception so a stale Leaflet handle no longer empties
//             the chart for the rest of the session; (6) C# pins
//             the "danger"/"warning"/"none" wire string contract
//             so any rename fails at compile time before reaching
//             the JS overlay.
// v96 -> v97: History page gains depth aggregates + per-point
//             hover. TrackSegment now carries DepthAvg/Min/Max so
//             the trip-detail panel shows them alongside SOG, and
//             the on-map polyline tooltip shows the same line plus
//             a live "Depth here: X m" appended on mousemove from
//             the closest underlying TrackPoint.
// v97 -> v98: TrackApi.RichPaths was missing
//             environment.depth.belowTransducer, so the History
//             GET never asked for depth and every TrackPoint came
//             back with Depth=null. The v97 panel + hover code was
//             already wired to render the values; the bug was a
//             column away from the path-set declaration. Fixed
//             RichPaths + the column-index switch + the parser to
//             carry depth through, pinned with a unit test.
// v98 -> v99: Not-logged-in chip now uses the SK admin's new
//             `redirect` hash-query param (signalk-server PR #2647)
//             so the helm lands back on the OnaPlotter page they
//             tapped the chip from. Drops target=_blank: same-tab
//             navigation is the only way the redirect actually
//             returns the user; new-tab would leave a duplicate
//             OnaPlotter tab open. Cross-origin standalone
//             configurations fall back to the bare login URL +
//             the existing visibilitychange handler.
// v99 -> v100: Map reload hang fix. Trace under 4x CPU throttle
//             showed a single 2.5 s main-thread block on reload:
//             96 microtasks (insertMarkup x276 in blazor.webassembly.js)
//             stacked behind one timer-fire because the Map's
//             OnAfterRenderAsync ran the whole bootstrap in one
//             async chain. Two fixes: (a) the route / waypoint /
//             note / region REST fetches are dropped from the
//             Map - those resources are already loaded into
//             ResourceStore at app startup (Program.cs) and kept
//             fresh by SK deltas, so the Map just snapshots from
//             the store on mount; (b) Task.Yield breaks split
//             the remaining bootstrap (marker push, charts /
//             radars / buddies fetch, settings restore, AIS
//             timer, marine POI, deep-link) into 4 separate
//             timer-fires so the browser paints the chart shell
//             before each heavy batch instead of hanging until
//             the whole bootstrap completes.
// v100 -> v101: MOB cross-reload recovery decoupled from Map.razor.
//              Previously routed through Map's HandleConnectionChanged
//              so the GET /notifications recovery ran only when the
//              helm landed on the chart page after reload (a safety
//              regression - reloading on Wind / Settings / History
//              meant another plotter's MOB never reached this banner
//              until the helm opened the chart). MobService now takes
//              SignalkClient and owns its own OnConnectionChanged
//              subscription, kicked once at Program.cs startup; the
//              reconcile re-fires on every WS reconnect edge
//              regardless of page mount. InitializeAsync is split
//              into idempotent session-init (load persisted pending)
//              + repeatable reconcile (REST GET active list) so
//              double-init no longer duplicates retry loops.
//              Drops the duplicate GET on Map mount that the helm
//              saw inside the reload hang.
// v101 -> v102: Map server-track history fetch now uses the slim
//               MapTrack path set (position + SOG only). The renderer
//               colours by speed bucket and ignores COG / heading /
//               wind / depth, so the rich-fetch shape was paying for
//               ~5 extra columns per row on every map reload (server-
//               side join, JSON serialise, C# parse, then discard).
//               History + Stats pages keep the Rich set since their
//               segmenter + trip-detail panel consume those fields.
// v102 -> v103: ServerTrackController no longer flips the Ship-track
//               toggle OFF when the history fetch comes back empty
//               or null. The auto-disable read as "the app decided
//               I didn't want this layer" - helm field-reported.
//               Empty / failed result now just clears the JS
//               polyline and surfaces the "no history" info; the
//               toggle stays where the helm put it. Subsequent
//               duration / resolution changes re-fetch as before.
// v103 -> v104: Performance Hawk review follow-ups.
//               (PERF-001) BuildVesselList in Map.razor now caches
//               the result keyed on AisStore.Version + own-ship
//               state + threshold settings, so a render with
//               unchanged inputs returns the same list reference.
//               COLREGS classification gated behind the same Cpa
//               threat-band check AisPushService uses - on a
//               200-vessel harbour the per-render Colregs.Classify
//               count drops from N to ~5% of N.
//               (PERF-002) Per-id drain handlers (route / waypoint /
//               note / region Changed) build an id->index hint
//               dictionary once per batch so each Apply is O(1)
//               instead of O(M) via List.FindIndex. 90-route
//               reconnect storm drops from O(N*M) to O(N+M).
//               (PERF-003) Removed handlers gain the same coalesce-
//               and-drain pattern that the Changed side already
//               had. Batched RemoveAll (HashSet membership) + one
//               RebuildFilteredLayers + (for regions) one
//               RegionStore.SetRegions per batch, instead of per id.
//               (PERF-004) ServerNotificationStore.TryGet / Contains
//               replace _store.Active.FirstOrDefault / Any in
//               MobService - no more per-mutation allocation of an
//               Active snapshot during a live MOB window.
//               (PERF-005) SubscribedPaths is documented as cold-
//               path / debug-only so a future caller doesn't wire
//               it into the hot path.
// v104 -> v105: Unify "Show local trail" + "Ship track" into one
//               toggle. Helm-feedback: the two were always shown
//               together (the local trail's only purpose is to fill
//               the window between server-track refetches, a perf
//               trick to avoid hammering /history/values every
//               second), so having separate toggles was confusing.
//               Now one "Ship track" checkbox gates both layers in
//               lock-step. ToggleServerTrack seeds the local
//               polyline from TrackBuffer + delegates the server
//               fetch to ServerTrackController; per-tick segments
//               keep filling the cursor between fetches. The
//               periodic 60 s server-track refresh runs whenever
//               the layer is visible (previously gated on active-
//               route too). The route-suppress latch is gone;
//               local + server can overlap by design - that's the
//               unified "live + catch-up" model. Settings key
//               localTrackVisible.v1 is retired (left orphan in
//               localStorage).
// v105 -> v106: Slow down the server-track refresh + trim the local
//               trail seed window. Refresh interval 60 s -> 300 s
//               (5 min) cuts the per-hour load on the SK history
//               plugin from 60 fetches/hr to 12 - plenty of catch-
//               up freshness for cruising motion, the local in-
//               memory trail covers the gap visually. Local trail
//               seed now trims to the most recent ~390 s
//               (LocalTrailRenderWindowSeconds = refresh x 1.3)
//               instead of the full TrackBuffer so the visible
//               polyline doesn't redundantly overlap the server
//               window at cold start. Resilience: after 3
//               consecutive server-track refreshes come back empty
//               / failed the local trail re-seeds with the full
//               buffer so a sustained history-endpoint outage
//               doesn't leave the helm with only 6 min of trail.
//               First success after expansion contracts back. The
//               bool result threads through
//               ServerTrackController.{Toggle,Refresh,Set*}Async
//               (Task<bool> now) so the failure counter sees every
//               fetch outcome, not just the periodic one. 9 new
//               tests pin the bool contract.
// v106 -> v107: GPX trip export gains optional per-trkpt extensions
//               (speed / course / depth) under the Garmin
//               TrackPointExtension v2 namespace - the de-facto
//               standard read by OpenCPN, SeaPilot, Navionics, B&G
//               and Garmin devices. After the helm picks GPX on the
//               History trip Export button, a checkbox multi-select
//               opens with all three pre-checked; un-check any to
//               omit. The bare position+time shape stays
//               byte-identical for a None-options call so a previous
//               consumer reads new exports unchanged. New
//               IConfirmationService.MultiChooseAsync surfaces the
//               checkbox modal generically so future multi-pick
//               flows reuse the same dialog. 18 new tests pin the
//               GPX shape + the multi-choose state machine.
// v107 -> v108: Notification ack: HTTP 400 with "Alarm already
//                acknowledged!" / "Alarm cannot be acknowledged!"
//                is now logged at Info level (Console.WriteLine,
//                not Console.Error) so errorRelayBoot doesn't pipe
//                a benign multi-plotter ack race to the SK server
//                error log. Helm-reported regression: "I get an
//                error when I ack the anchor alarm". The local
//                dismiss already took effect; the server insists
//                the alarm was already acked (by this plotter on a
//                double-tap or by another plotter on the same boat).
//                Also: ResourceHttp.ReadErrorAsync now extracts the
//                SK v2 standard error envelope's `message` field, so
//                non-benign 400s surface the server's actual reason
//                instead of a bare "HTTP 400".
// v108 -> v109: Maintainability review round - nits batch. Doc-only
//                + one-line code grooming. AlarmManager gains a class
//                summary; AlarmInfo / AppSettingsService / SkAdminLoginUrl
//                doc blocks lose PR-numbered changelog narrative;
//                eight Services/Api/*Api.cs classes gain a one-line
//                <summary> per the codebase convention; AisPushService
//                LogSkippedFiniteCheck rationale rewritten so the
//                "shared across vessels" phrasing matches the per-
//                instance field shape; Map.razor.cs WPT / Note /
//                Region default-name stamps now route through the
//                injected TimeProvider so the helm's local clock + a
//                test-time fake clock are honoured.
// v109 -> v110: Route-edit waypoint list now collapsible. The list
//                anchored top-right used to crowd the HUD-tr stack
//                when it grew big - helm-reported as "route points
//                behind the HUDs". Tap the header chip to collapse
//                to a small count chip (HUDs underneath fully
//                visible); tap again to re-expand. The expanded
//                panel z-index also bumps above the expanded-HUD
//                tier so a helm tapping a HUD card mid-edit doesn't
//                see the route list disappear behind it. New
//                window.scrollElementToBottom global helper auto-
//                scrolls the list to the latest waypoint each time
//                the parent appends one, so a long route is not
//                stuck displaying the first few entries while the
//                helm adds at the bottom.
// v110 -> v111: Maintainability review round - minors batch. C#
//                source-side history-flavoured comments groomed
//                across aisLayer.js + CpaAlarmRule + SignalkClient
//                (the "Was X / now Y" / "PR #134" pattern); replaced
//                with present-tense justification. Tests across
//                AlarmManager + AlarmManagerStress + AnchorTideAlarmRule
//                + AlarmManagerSnoozes now use a fixed deterministic
//                clock seed (new TestClock.FixedUtcNow) instead of
//                DateTime.UtcNow so the suite stays Repeatable across
//                DST / leap-second flips. service-worker.js is the
//                intentional changelog of the SW itself and was left
//                untouched.
// v111 -> v112: Measurement-tool segment tooltips now follow the
//                dark / light / high-contrast theme. Helm-reported
//                that the previous amber-bordered + amber-text pill
//                ignored the active theme and read as an out-of-
//                place sandy blob. Dropped the amber accent (the
//                ruler polyline itself is slate-200, not amber, so
//                the tooltip border never matched it); switched to
//                the same neutral surface + var(--sk-text) pattern
//                the rest of the in-app dialogs use, with
//                :root.theme-effective-light and high-contrast
//                overrides for the lighter themes.
// v112 -> v113: Layers panel adjustments.
//                - Charts section grows a "Show all" checkbox that
//                  bypasses the viewport bbox filter so the helm can
//                  find a distant chart without panning first.
//                  Ephemeral (not persisted) - the viewport is the
//                  natural relevance cue.
//                - Marine services loses its master "Show" header
//                  toggle. The overlay is now implicitly visible
//                  whenever at least one category is ticked; untick
//                  everything to hide. IMarinePoiSettings drops
//                  MarinePoiOverlayVisible + setter; the persisted
//                  "marinePoi.overlayVisible.v1" key is no longer
//                  read (stale entries linger in storage but have
//                  no effect).
// v113 -> v114: Night-mode + HUD rework.
//                - Night mode red-shifts the active-WP pulse halo +
//                  tooltip via a new --map-bearing-rgb override,
//                  red-shifts speed-coloured track polylines via a
//                  .speed-track-line filter, nightifies the radar
//                  Transmit border + status chips, the unloaded-tile
//                  backdrop, the Resources tabs, and the route-edit
//                  bar / hint / list.
//                - MainLayout's settings handler calls a new
//                  refreshPalette() JS export so the active route's
//                  polyline + course-line bearing dash pick up the
//                  fresh --map-* tokens on a theme / night-mode
//                  flip rather than waiting for the next SK course
//                  delta.
//                - Follow-mode flips Leaflet's scrollWheelZoom /
//                  touchZoom / doubleClickZoom to 'center' so the
//                  wheel + pinch zoom around the boat instead of the
//                  cursor (no more post-zoom jump-back from the next
//                  position fix).
//                - Cross-track error swatch removed from the legend
//                  (chart tick was already dropped).
//                - SOG HUD details: STW row added; VMG / Drift /
//                  XTE removed (VMG -> Route detail; Drift duplicates
//                  HDG card; XTE moved to HDG details where the
//                  heading reference lives).
//                - HDG HUD details: shows the alternate heading
//                  reference (true when primary is magnetic and
//                  vice versa), the moved XTE row, and the AP
//                  target row gains a magnetic variant (sourced
//                  from steering.autopilot.target.headingMagnetic).
//                  Row order reads top-down: alternate HDG -> Drift
//                  -> XTE -> AP block (state, targets T+M, error,
//                  rudder).
//                - NavigationData adds SpeedThroughWater (from
//                  navigation.speedThroughWater) and
//                  AutopilotTargetHeadingMagnetic; SignalkClient's
//                  fast tier subscribes both.
// v114 -> v115: networkFirstWithCacheFallback gains a 2.5 s timeout
//               so a slow upstream (Pi-class SK Node host serving a
//               flurry of /js/* + /css/* fetches after a CACHE_NAME
//               bump) falls back to the cached copy instead of
//               blocking the WASM bootstrap. Pairs with the publish-
//               time stamp-cache-name.mjs becoming content-based:
//               together they ensure (a) CACHE_NAME only bumps when
//               app-shell contents actually change, and (b) even
//               when it does bump, a slow refill never freezes the
//               page. Helm-visible bug fixed: after deploys, reload
//               would freeze for tens of seconds until enough
//               modules trickled in.
// v115 -> v116: routing resolves against the registration scope, so
//               /js/ + /css/ stay network-first under the
//               /signalk-onaplotter/ subpath; fingerprinted _framework
//               files are served from cache without a background
//               re-fetch; History page map moves to historyMapLayer.js.
// v116 -> v117: AlarmRuleEnableToggle; versioned delta AIS push, MapHud
//               RefreshAsync, MapControls ShouldRender, shortcut table,
//               initMap options (rangeScale.js + trackRuns.js added).
// v117 -> v118: CSS pass (purged bootstrap, Inter subset, keyframes) with
//               both precached for an offline first boot; navigations
//               network-first with index fallback; /signalk/* no longer
//               intercepted; course-up rotation (mapRotation.js), in-icon
//               AIS labels, boatIcons / keyboardShortcuts / ownBoatPopup
//               modules; MapHud depth glyph; night track palette.
// v118 -> v119: Map .map-viewport wrapper (oversized course-up container,
//               upright controls); HudRouteCard / Dashboard TimeProvider;
//               SearchBox expanded-state parameter; seamark overlay pane.
// v119 -> v120: app startup runs as hosted services (WASM assembly shape
//               change); UpdateChecker starts its timer from StartAsync.
// v120 -> v121: stale-data check, login-status poll and snooze rehydration
//               move from MainLayout into hosted services.
// v121 -> v122: dead-code removal (unused components, zoom badge, tile-error
//               counter, route-edit undo, duplicate download helper).
// v122 -> v123: JS module reshuffle (dragGhost.js, wireClick, routeLayer.js;
//               leafletInterop.js re-exports the layer entry points).
// v123 -> v124: HUD / Dashboard re-render gates cover every shown field;
//               chartLabel.js for per-fix labels; CPA-pulse marker fix;
//               rotation snap + AIS / measure / route-edit perf pass.
// v124 -> v125: alarm Mute (banner + log), synced via SignalK silence;
//               server silenced / visual-only notifications stay quiet.
// v125 -> v126: multi-device layout: map size container, compact bar with
//               MOB, phone nav drawer, bottom alarm banner, context-menu
//               placement (OnMapContextMenu gains mapHeight), hudLayout.js.
// v126 -> v127: unfingerprinted _framework loaders go network-first, so
//               an update never boots the previous .NET build under new
//               js/ + css/; Dashboard rows full width again from 768 px.
// v127 -> v128: POSITION LOST alarm (new AlarmRuleId + Settings card);
//               deadman.js attached by MainLayout instead of Map, so input
//               on any page resets DEADMAN.
// v128 -> v129: Collision Alerts plugin as CPA source (new AlarmRuleId,
//               CollisionAlertsSourceToggle on the Settings CPA card, CPA
//               switch also hides the plugin's alarms via "CPA SERVER").
// v129 -> v130: MapControls ServerAlarmsPaused parameter; Harbor mode
//               pauses the Collision Alerts plugin; AIS chips follow it.
// v130 -> v131: CollisionAlertsQuietChip on the map (plugin quiet reason,
//               Resume); Paths page Collision Alerts group.
// v131 -> v132: routeEditLayer.js loads a route for edit in one pass and
//               drops leg labels above 200 legs (long routes froze Edit).
// v132 -> v133: CPA coverage only from the Collision Alerts plugin's own
//               $source (SK Derived Data no longer silences the local CPA
//               alarm); CollisionAlertsSourceToggle names Derived Data.
// v133 -> v134: ANCHOR TIDE judges the lowest low in a look-ahead
//               (Settings "Look-ahead", default 24 h) from the tides
//               resource; tide station distance on the HUD tide row,
//               Dashboard and Settings checklist (far station flagged).
//               Caching only: no tide logic runs in this worker.
// v134 -> v135: CPA judged by crossing ahead with sailing-area limits and
//               hysteresis: CpaAlarmCard replaces the two CPA cards, wire
//               band "awareness" -> "warn" (overlay always drawn),
//               VesselListEntry.Threat, chip follows snooze / Harbor mode
//               / CPA switch / lost fix, popup "Snoozed until" + Unsnooze.
// v135 -> v136: MapHud Editing parameter; HUD hides while editing a route
//               or region, with a depth + SOG strip in its place.
// v136 -> v137: MapChromeState service; on phones the alarm banner moves
//               under the topbar while a bottom edit panel or the anchor
//               alarm card is up, with toasts below it
//               (alarmBannerLayout.js).
// v137 -> v138: hudLayout.js publishes the corner card widths
//               (--br/--bl/--tl-stack-w); on a landscape phone the anchor
//               alarm card slides clear of the autopilot card. MapHud
//               cancels a pending autopilot hold when its button goes;
//               handled errors log without Blazor's error bar.
// v138 -> v139: route / polygon edit hint only until the first point;
//               on compact maps the chart chips step aside while editing,
//               the waypoint list starts collapsed (--map-tier token,
//               window.mapLayoutTier) and the edit bar is opaque;
//               hudLayout.js publishes --safety-strip-h.
// v139 -> v140: weather forecast (HUD card, Dashboard, route waypoints,
//               Forecast here) and the WEATHER alarm.
// v140 -> v141: radar overlay for Radar API 3.4.0 (/spokes, live state
//               from radars.*.controls.*); startRadarOverlay returns a
//               bool and reports stream state; HudRadarCard /
//               RadarsSection / MapHud / LayersPanel take StreamStates
//               (NO DATA / NO HDG chips); radarPane; clutter filter.
// v141 -> v142: Make WP N next in the chart menu on an active-route
//               waypoint; waypoint tap targets widened (route-wp-hit);
//               OnMapContextMenu takes metersPerPixel.
// v142 -> v143: one radar chip (NO DATA / NO HDG replaces the status
//               chip on HudRadarCard / RadarsSection); radarLayer.js
//               logs why spoke sockets close or are replaced and
//               rides through slow-link (1008) spoke stream drops.
// v143 -> v144: forecast wind arrows are a fixed-size SVG (WindArrow).
// v144 -> v145: forecast tables fit a 360 px phone (compact spacing).
// v145 -> v146: route edit keeps coordinatesMeta (point names /
//               descriptions) by origin index (getEditRouteState).
// v146 -> v147: waypoint names / descriptions in saved- and
//               active-route tooltips and the route-edit list;
//               route waypoint tooltips wrap (route-vertex-tooltip).
// v147 -> v148: next active-route waypoint label shows its point text,
//               one line with ellipsis (route-wp-point-next).
// v148 -> v149: anchor dropped without a radius: pin labelled "Radius
//               not set", placeholder ring hidden (anchorLayer.js);
//               amber "Not armed" button and HUD card styles;
//               keyValueStore.js (one-step compare-and-remove).
// v149 -> v150: an open More / Add menu lifts the bottom bar above the
//               edit strip (.map-controls.menu-open).
// v150 -> v151: anchor move handle stacks above the own-boat marker
//               (anchorLayer.js MOVE_HANDLE_Z_OFFSET).
// v151 -> v152: Paths page warning rows (paths-row-warn).
// v152 -> v153: applyFrame removes the current arrow on the frame's
//               clearCurrent.
// v153 -> v154: applyFrame removes the laylines on the frame's
//               clearLaylines.
// v154 -> v155: the Stop Navigation dim restores each course-line part's
//               own opacity and covers parts drawn while it holds
//               (courseLineLayer.js refreshColors).
// v155 -> v156: AIS payload `label` ("declutter" / "always") replaces
//               `labelVisible`; distress beacons stay labelled through
//               harbour mode, labels off and the overview zoom
//               (aisLayer.js labelShown).
// v156 -> v157: a palette or night-mode change recolours the own boat,
//               its COG vector and tip, the current arrow and the
//               laylines in place (laylineLayer.js refreshColors).
// v157 -> v158: laylines draw on the first fix after they are toggled
//               on or the true wind direction is known again.
// v158 -> v159: the Stop Navigation dim is decided in C#: the frame's
//               course.stopping drives the course line, setActiveRoute
//               takes `stopping` and the route keeps it through a redraw.
// v159 -> v160: a map init or a laylines toggle resets the frame
//               builder (MapFrameBuilder.InvalidateRenderer).
// v160 -> v161: own-boat icons built in one place (buildOwnIcons); a
//               palette change re-applies the icon kind and rotation;
//               marker rotation cached in radians.
// v161 -> v162: a palette change recolours the anchor (pin, watch
//               circle, boat-to-anchor line, swing trail) and the
//               measure line in place.
// v162 -> v163: applyFrame applies each overlay on its own and logs a
//               failing one once per streak; false clears are omitted.
// v163 -> v164: aisLayer.js labelShown takes positional arguments and
//               follows C#'s label alone; the AIS labels row says
//               distress beacons always show theirs.
// v164 -> v165: aisLayer.js reads an older build's labelVisible as a
//               decluttering label; a Navigate Here stop stays dimmed
//               until the server clears the destination.
// v165 -> v166: chart draws and turns by true north: applyFrame pos
//               { iconTrueRad, cogTrueRad, headingTrueRad, readout },
//               frame rotation { headUpRad, courseUpRad } and bearingRef;
//               RotationFallbackChip; own-boat ring (OWN_ICON_RING);
//               DirectionValue T / M readouts; AIS popup cogText /
//               headingText / bearingText; directionLabel.js; SailSteer
//               north-up state; forecast / TWD labels carry T.
// v166 -> v167: one app-wide Stop Navigation owner (StopNavigationFlow:
//               Resources page and anchor drop included), dimmed from
//               the tap; a 1 s settle before a clear is confirmed, a
//               warning for a replaced course, reconnect / resume grace,
//               a timer for a quiet stream, a guard against a second
//               stop, and an Undo that restores the route, direction
//               and leg.
// v168 -> v169: offline boot after an update. One build per cache: the
//               Release publish lists every _framework/ file and js/
//               module (PUBLISHED_ASSETS) and stamps CACHE_NAME from them;
//               only that build's install writes the cache, and the worker
//               serves it cache-first, loaders included. No skipWaiting or
//               claim: a new build waits for the next launch or the
//               "Update ready" chip; each window is served from the build
//               it loaded, and only activated builds no window runs are
//               pruned. appsettings*.json network-first in its own cache;
//               Signal K server paths pass through uncached; every
//               same-origin {z}/{x}/{y} tile is cached.
// v169 -> v170: instrument readings go stale per path (wind, heading,
//               COG / SOG, STW, current, depth, anchor distance), with a
//               provisional first reading per $source after a subscribe;
//               the frame's positionStale dims the boat, gives the radar
//               no position (noFix) and marks the popup; "No live X"
//               chips on the HUD, Dashboard, SailSteer and the wind page;
//               DEPTH LOST.
// v170 -> v171: an active MOB's label and popup count from its raise time
//               (the pin's createdAt, top level or feature.properties, else
//               the server's notification stamp, else first seen, never
//               later than first seen; a stamp over a minute ahead is not
//               believed); a malformed createdAt no longer drops the
//               resource list.
// v171 -> v172: anchorLayer: a server move while Move is open drops the
//               drag, and the drag stash stays empty until the first drag,
//               so Set never sends a spot the chart no longer shows.
// v172 -> v173: bake-off bench pages (?bench= on History and the chart
//               page: BenchRunnerCard, BenchResultView); IHistoryMapJs
//               carries Kind / Health / TestApi / Bench and takes
//               IHistoryMapCallbacks; benchSet* exports on both Leaflet
//               maps; Settings lists the runs (BenchLinks); Engine A
//               (WebGL) History map behind mapEngine=gl (js/gl/, flat
//               hashed glInterop bundle, .ona-gl-* CSS); the worker's
//               synthetic offline 504s carry X-Ona-Offline.
// v173 -> v174: Layers "saved, not drawn" chart rows with a Remove
//               (ChartsSection SavedNotDrawn / OnRemoveSaved, LayersPanel
//               SavedCharts / OnRemoveSavedChart, .chart-saved-*).
// v174 -> v175: js/tabHolds.js (drafts open in another tab are not
//               offered); "Stop waiting" on a slow save; fits leave the
//               HUD's cards free (js/hudLayout.js, js/mapRotation.js).
// v175 -> v176: Leaflet zooms to the boat at the first fix; APPROACH
//               arrival banner and auto-advance; a retried tile has a URL of
//               its own (js/tileRetry.js), its key in the tile cache is the
//               tile's.
//               Follow reports the bounds as the chart moves
//               (js/leafletInterop.js).
const CACHE_NAME = 'ona-plotter-v176';
const TILE_CACHE_NAME = 'ona-plotter-tiles-v1';
// Cap on the tile cache. Approx 5000 tiles * ~40 kB = 200 MB which
// is comfortable on iPad / desktop and fits one or two full route-
// planning sessions. Eviction is FIFO by insertion order
// (trimTileCache below deletes from the front of cache.keys()); no LRU
// promotion on hits, because re-putting a hit causes body-stream
// contention between the served response and the background re-put
// ("no single tile loads"). With a 5000 entry
// cap, FIFO is plenty for typical coastal / rivers use - the home
// anchorage tiles fall out only after several sessions of heavy
// route-planning elsewhere. Bump this number rather than switching
// to a separate offline-tiles feature.
const TILE_CACHE_MAX_ENTRIES = 5000;
// Use relative URLs so the worker works both at root and under a subpath
// (SignalK webapp serves at /signalk-onaplotter/).
const SCOPE = self.registration ? self.registration.scope : self.location.href;
// Path the app is served under: "/" standalone, "/signalk-onaplotter/"
// as a SignalK webapp. Route checks below are relative to it.
const SCOPE_PATH = new URL(SCOPE).pathname;
// Every published _framework/ file and js/ module, relative to SCOPE. The
// Release publish writes the list in place of the empty array
// (scripts/stamp-cache-name.mjs) and derives CACHE_NAME from these files,
// so the list and the cache name always ship together.
const PUBLISHED_ASSETS = [];
// A Debug build (`dotnet run`) ships the empty list. Its sources change on
// every save, so the worker caches and answers nothing but chart tiles.
const IS_PUBLISHED_BUILD = PUBLISHED_ASSETS.length > 0;
// One build's files. Only that build's install writes them into
// CACHE_NAME, and the worker answers them from CACHE_NAME alone, so a page
// never mixes two builds and an offline launch finds the whole build. A
// later build reaches the page only once its worker has taken over.
const APP_SHELL = [...new Set([
    SCOPE,
    // The scoped component styles linked from index.html: neither a js/
    // module nor under _framework/.
    new URL('OnaPlotter.styles.css', SCOPE).toString(),
    new URL('css/app.css', SCOPE).toString(),
    // Render-blocking stylesheet and the HUD font: without them an
    // offline first boot after install lays out unstyled.
    new URL('css/bootstrap/bootstrap.min.css', SCOPE).toString(),
    new URL('fonts/InterVariable.woff2', SCOPE).toString(),
    new URL('favicon.svg', SCOPE).toString(),
    new URL('manifest.json', SCOPE).toString(),
    // errorRelayBoot.js is loaded synchronously from index.html before
    // the Blazor runtime so the relay listeners are armed in time to
    // catch boot-time exceptions. Precaching it here means a stale
    // copy is invalidated cleanly when CACHE_NAME bumps; without it
    // the catch-all opportunistic cache could pin an old broken copy.
    new URL('js/errorRelayBoot.js', SCOPE).toString(),
    // The relative-plot fallback's renderer stands in for the chart when
    // the GPU context is lost, which can be offline: it must be in the
    // shell, not left to the opportunistic cache.
    new URL('js/relativePlot.js', SCOPE).toString(),
    // Engine A's renderer entry, so the History map can start on it
    // offline; a Release build also lists it and its hashed bundle in
    // PUBLISHED_ASSETS.
    new URL('js/gl/glInterop.js', SCOPE).toString(),
    // Engine A's keyboard listener, overlay probe, range-scale chip,
    // popup frame and page visibility listener, which C# imports on their
    // own (outside the bundle), and the key filters they import at their
    // own URL.
    new URL('js/gl/glKeyboard.js', SCOPE).toString(),
    new URL('js/gl/glPageOverlay.js', SCOPE).toString(),
    new URL('js/gl/glPopup.js', SCOPE).toString(),
    new URL('js/gl/glRangeScale.js', SCOPE).toString(),
    new URL('js/gl/glVisibility.js', SCOPE).toString(),
    new URL('js/gl/glEditCursor.js', SCOPE).toString(),
    new URL('js/keyboardShortcuts.js', SCOPE).toString(),
    // The chart page's HUD measuring (C# HudLayout): without it an offline
    // start's corner cards do not keep clear of the route card.
    new URL('js/hudLayout.js', SCOPE).toString(),
    // What the app's tabs tell each other (C# TabHolds).
    new URL('js/tabHolds.js', SCOPE).toString(),
    // PNG icons for the iPad / iOS home-screen install path. The SVG
    // is still listed as a manifest icon (Android handles SVG fine)
    // but Safari needs the rasterised versions for apple-touch-icon
    // and PWA splash; precache so the install flow works offline.
    new URL('apple-touch-icon-180.png', SCOPE).toString(),
    new URL('icon-192.png', SCOPE).toString(),
    new URL('icon-512.png', SCOPE).toString(),
    // Vendored Leaflet 1.9.4 (a synchronous unpkg.com load in
    // index.html would block WASM start on slow links AND break
    // PWA offline mode), with the images its CSS references.
    new URL('lib/leaflet/dist/leaflet.js', SCOPE).toString(),
    new URL('lib/leaflet/dist/leaflet.css', SCOPE).toString(),
    new URL('lib/leaflet/dist/images/layers.png', SCOPE).toString(),
    new URL('lib/leaflet/dist/images/layers-2x.png', SCOPE).toString(),
    new URL('lib/leaflet/dist/images/marker-icon.png', SCOPE).toString(),
    new URL('lib/leaflet/dist/images/marker-icon-2x.png', SCOPE).toString(),
    new URL('lib/leaflet/dist/images/marker-shadow.png', SCOPE).toString(),
    // The Set guards against an entry listed twice, which cache.addAll
    // would reject.
    ...PUBLISHED_ASSETS.map((rel) => new URL(rel, SCOPE).toString())
])];
// The deployment's configuration, which staging and the Docker host
// rewrite per deployment without a new build. It is not part of any
// build: fetched network-first and kept in a cache of its own.
const CONFIG_CACHE_NAME = 'ona-plotter-config-v1';
const CONFIG_URLS = [new URL('appsettings.json', SCOPE).toString()];
// What the workers of this registration know about the build caches,
// persisted in one record that every worker reads fresh (two workers, the
// active and a waiting one, share it):
//   activated  every build cache whose worker has activated. Only these
//              are ever pruned, so the active worker never deletes the
//              cache of a build that is still installing or waiting.
//   windows    window id -> { build, recordedAt }: the build cache that
//              window's document came from, so a later worker still
//              serves a window opened under the previous build from that
//              build's cache.
const META_CACHE_NAME = 'ona-plotter-meta-v1';
const META_PATH = '__builds__';
const META_KEY = new URL(META_PATH, SCOPE).toString();
// Caches that outlive a build; every other cache is some build's.
const SHARED_CACHES = new Set([TILE_CACHE_NAME, CONFIG_CACHE_NAME, META_CACHE_NAME]);
// clients.matchAll() does not list a window until its document has
// loaded, so a window recorded at navigation is kept this long before its
// absence from the list counts as closed.
const WINDOW_RECORD_GRACE_MS = 60_000;

// No skipWaiting: a new build's worker waits until every window of the
// previous build has closed (the next launch), or until the helm taps
// "Update ready" and the page posts SKIP_WAITING and reloads. A worker that
// took over by itself would answer an open chart's next import from the
// new build; one that reloaded the page would do it unattended at the helm.
// The install first takes CACHE_NAME off the activated list: when the host
// rolls back to a build whose cache an old window still runs, the active
// worker must not prune that cache while this build waits to take over
// (activate puts it back).
self.addEventListener('install', (event) => {
    if (!IS_PUBLISHED_BUILD) return;
    event.waitUntil(updateMeta((meta) => { meta.activated = meta.activated.filter((k) => k !== CACHE_NAME); })
        .then(precacheBuild)
        .catch(reportInstallFailure));
});

self.addEventListener('message', (event) => {
    if (event.data?.type === 'SKIP_WAITING') self.skipWaiting();
    if (event.data?.type === 'DROP_TILES') dropTileRequests(event.source.id, event.data.before);
});

/** Tells every open window that this build's install failed (the
 *  Settings note shows it), then fails the install. */
async function reportInstallFailure(err) {
    try {
        const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
        for (const w of windows) w.postMessage({ type: 'INSTALL_FAILED', reason: err?.name ?? 'Error' });
    } catch (_) { /* nobody to tell */ }
    throw err;
}

/** A cached response the build can serve as is: a redirected response
 *  cannot answer a navigation (its redirect mode is manual), so it is
 *  stored as a plain response with the same status, headers and body. */
const storable = (response) => (response.redirected ? new Response(response.body, response) : response);

/** Fills CACHE_NAME with APP_SHELL and the config cache with
 *  CONFIG_URLS. A fingerprinted file's bytes are fixed by its name, so
 *  an older build's good copy (ok, not redirected) is copied over instead
 *  of fetched: a deploy downloads what changed (the app assembly, the
 *  bundle) rather than the whole runtime from the boat's server again.
 *  Everything else is fetched past the HTTP cache's heuristics
 *  (REVALIDATE); nothing is written until every fetch succeeded. Any
 *  failure (a 404, a dropped link, QuotaExceededError) deletes the
 *  partial CACHE_NAME and rejects, so the previous worker and its
 *  complete cache stay in charge and the next navigation retries. A cache
 *  that existed before (a rollback to a build an open window still runs)
 *  is that window's and stays. */
async function precacheBuild() {
    const existed = await caches.has(CACHE_NAME);
    try {
        const copies = [];
        const toFetch = [];
        await Promise.all(APP_SHELL.map(async (url) => {
            if (isFingerprinted(new URL(url).pathname.slice(SCOPE_PATH.length))) {
                const cached = await caches.match(url);
                if (cached?.ok && !cached.redirected) return copies.push([url, cached]);
            }
            toFetch.push(url);
        }));
        const fetched = await fetchAllOk(toFetch);
        const config = await fetchAllOk(CONFIG_URLS);
        const cache = await caches.open(CACHE_NAME);
        for (const [url, response] of [...copies, ...fetched]) await cache.put(url, storable(response));
        const configCache = await caches.open(CONFIG_CACHE_NAME);
        for (const [url, response] of config) await configCache.put(url, storable(response));
    } catch (err) {
        if (!existed) await caches.delete(CACHE_NAME);
        throw err;
    }
}

/** [url, response] for every url, fetched with REVALIDATE; rejects
 *  unless every response is ok. */
async function fetchAllOk(urls) {
    return Promise.all(urls.map(async (url) => {
        const response = await fetch(revalidating(url));
        if (!response.ok) throw new TypeError(`precache: ${response.status} for ${url}`);
        return [url, response];
    }));
}

// A navigation that finds this worker's build cache gone (the browser
// evicted it) precaches the build again, at most once per worker: a repair
// that fails (storage still full, the host gone) is not repeated on every
// page load. Only while the host still serves this very build (its worker
// carries this CACHE_NAME) and no newer worker is installing or waiting:
// otherwise the host's files are another build's, and the repair would
// fail on this build's fingerprinted files or, worse, mix two builds.
let repairTried = false;
async function repairBuildCache() {
    if (repairTried || self.registration?.installing || self.registration?.waiting) return;
    repairTried = true;
    try {
        const hostWorker = await fetchFromHost(new URL('service-worker.js', SCOPE).toString(), MISS_TIMEOUT_MS);
        if (!hostWorker.ok || !(await hostWorker.text()).includes(`'${CACHE_NAME}'`)) return;
        await precacheBuild();
    } catch (_) { /* offline, or storage still full: the next worker tries again */ }
}

// No clients.claim(): a window keeps the worker (and build) it loaded
// under until it navigates.
self.addEventListener('activate', (event) => {
    event.waitUntil(updateMeta((meta) => {
        if (!meta.activated.includes(CACHE_NAME)) meta.activated.push(CACHE_NAME);
    }).then(() => pruneBuildCaches({ dropUnrecorded: true })));
});

async function loadMeta() {
    try {
        const stored = await caches.match(META_KEY, { cacheName: META_CACHE_NAME });
        if (stored) {
            const meta = await stored.json();
            return { activated: meta.activated ?? [], windows: new Map(meta.windows ?? []) };
        }
    } catch (_) { /* unreadable: no build is known to be prunable */ }
    return { activated: [], windows: new Map() };
}

// Every read-change-write of the record goes through this chain, so two
// navigations of one worker cannot lose each other's window. Two workers
// (the active one and one activating) can still overlap around an
// activation; the loser's window then has no record, which keeps every old
// cache until it closes and serves it from the newest build.
let metaChain = Promise.resolve();

/** Reads the record, applies change, writes it back, in turn with every
 *  other change by this worker. */
function updateMeta(change) {
    const next = metaChain.then(() => applyMetaChange(change));
    metaChain = next.catch(() => {});
    return next;
}

async function applyMetaChange(change) {
    const meta = await loadMeta();
    change(meta);
    try {
        const cache = await caches.open(META_CACHE_NAME);
        await cache.put(META_KEY, new Response(JSON.stringify({
            activated: meta.activated, windows: [...meta.windows],
        })));
    } catch (_) { /* best-effort: an unrecorded window keeps old caches alive */ }
    return meta;
}

/** Records that the window clientId runs this worker's build. */
async function recordClientBuild(clientId) {
    if (!clientId) return;
    await updateMeta((meta) => meta.windows.set(clientId, { build: CACHE_NAME, recordedAt: Date.now() }));
}

// Window id -> build, as read once: a window's build never changes.
const windowBuilds = new Map();

/** The build cache that answers the window clientId: the build its
 *  document came from while that cache exists, else this worker's. */
async function buildFor(clientId) {
    if (!clientId) return CACHE_NAME;
    if (!windowBuilds.has(clientId)) {
        windowBuilds.set(clientId, (await loadMeta()).windows.get(clientId)?.build ?? CACHE_NAME);
    }
    const build = windowBuilds.get(clientId);
    if (build !== CACHE_NAME && await caches.has(build)) return build;
    return CACHE_NAME;
}

/**
 * Deletes every activated build's cache that no open window runs. A
 * window recorded less than WINDOW_RECORD_GRACE_MS ago counts as open
 * even if clients.matchAll() does not list it yet. An open window with no
 * record may run any older build, so nothing is deleted while one is
 * open. With dropUnrecorded (on activate, and only while no newer worker
 * is installing or waiting), Ona caches no worker ever recorded (left by
 * a worker that kept no record) go too. Runs on activate and after each
 * page load, so a cache goes once the last window of its build has closed.
 */
async function pruneBuildCaches({ dropUnrecorded = false } = {}) {
    // Only this app's windows: other same-origin windows (the Signal K
    // admin UI, another webapp) run none of its builds.
    const windows = (await self.clients.matchAll({ type: 'window', includeUncontrolled: true }))
        .filter((c) => c.url.startsWith(SCOPE));
    const open = new Set(windows.map((c) => c.id));
    const now = Date.now();
    const meta = await updateMeta((m) => {
        for (const [id, rec] of [...m.windows]) {
            if (!open.has(id) && now - (rec.recordedAt ?? 0) > WINDOW_RECORD_GRACE_MS) m.windows.delete(id);
        }
    });
    if (windows.some((c) => !meta.windows.has(c.id))) return;
    const inUse = new Set([...meta.windows.values()].map((rec) => rec.build));
    const newerPending = self.registration?.installing || self.registration?.waiting;
    const keys = await caches.keys();
    // Only Ona's own caches: other webapps on the same origin keep theirs.
    const doomed = keys.filter((k) => k.startsWith('ona-plotter-') && k !== CACHE_NAME
        && !SHARED_CACHES.has(k) && !inUse.has(k)
        && (meta.activated.includes(k) || (dropUnrecorded && !newerPending)));
    await Promise.all(doomed.map((k) => caches.delete(k)));
    if (doomed.length > 0) {
        await updateMeta((m) => { m.activated = m.activated.filter((k) => !doomed.includes(k)); });
    }
}

// The header on every response this worker makes up because the network
// (or the cache layer) failed. Such a response keeps status 504, which
// Leaflet needs to show its error tile, but no server sent it: Engine A's
// tile loader (js/gl/glTiles.js OFFLINE_HEADER) reads the header and
// reports the tile as status 0, so the engine counts the origin as
// unreachable rather than as a server that answers (plan Appendix E 8).
const OFFLINE_HEADER = 'X-Ona-Offline';

/** A synthetic 504 for a request the network did not answer. */
function offlineResponse(statusText) {
    return new Response('', { status: 504, statusText, headers: { [OFFLINE_HEADER]: '1' } });
}

// Cache-first for tile URLs. Wraps the inner cache-then-fetch logic
// in a top-level try/catch that always returns *some* Response, so
// the respondWith() promise never rejects. A bare rejection is what
// Firefox surfaces as "ServiceWorker intercepted the request and
// encountered an unexpected error" and renders as a broken tile in
// Leaflet - the cause is hard to pin (Cache-API quota, transient
// IndexedDB corruption, body-clone on a partial 206, ...) but the
// effect is uniform and so is the mitigation: any exception path,
// however unlikely, falls back to a 504 placeholder.
async function tileCacheFirst(request, clientId) {
    const asked = { clientId, at: Date.now(), controller: new AbortController(), timeoutId: 0 };
    tileRequests.add(asked);
    // For a browser that does tell the worker: a pan frees its connections.
    request.signal?.addEventListener('abort', () => asked.controller.abort());
    try {
        return await tileCacheFirstInner(request, asked);
    } catch (_) {
        // Last-resort fallback: a 504 placeholder so Leaflet can
        // render its errorTileUrl rather than the helm seeing the
        // generic Firefox SW-intercept error in the console plus a
        // missing tile. This branch should be unreachable - the
        // inner function has its own per-step guards - but the
        // outer net is what guarantees respondWith() never rejects.
        endTileRequest(asked);
        return offlineResponse('Tile error');
    }
}

// Module-scoped cache reference. caches.open() is fast on a hot disk
// but each call still spins up a transaction; on a Pi-class device
// the per-request open shows up in flame-graphs for tile-heavy
// workloads. Cache the resolved Cache object after first open and
// reuse for subsequent requests. The Cache object stays valid across
// the SW's lifetime; if it's ever invalidated (extremely unusual),
// the caller's try/catch falls through to the network path.
let tileCacheRef = null;
async function getTileCache() {
    if (tileCacheRef) return tileCacheRef;
    tileCacheRef = await caches.open(TILE_CACHE_NAME);
    return tileCacheRef;
}

// Entry count of the tile cache, tracked in memory so a put doesn't
// need a cache.keys() walk (up to 5000 Request objects) to know whether
// the cap is reached. null until the first put seeds it with one walk;
// after that the cache is only enumerated when the count passes the
// cap. A trim evicts down to TILE_CACHE_MAX_ENTRIES - TILE_TRIM_BATCH so
// the next few hundred puts don't each trigger another walk. Puts that
// replace an existing entry over-count slightly; the next walk resets
// the count to the real size.
const TILE_TRIM_BATCH = 250;
let tileCount = null;
let trimInFlight = false;

// A page that drops a tile request (js/tileRetry.js, js/gl/glTiles.js)
// doesn't end the worker's: Chromium tells the worker nothing. In a dead link
// the worker's hangs on, makes the next one for the same URL wait, and six of
// them take every connection to the server, a reload's too. So the worker
// ends its own on DROP_TILES (index.html), and after TILE_TIMEOUT_MS when no
// event told that the link is back. A tile that is only slow gets longer than
// a page waits for it at first, so that the page finds it in the cache when it
// asks again: GL gives up after 15 s (js/gl/glTiles.js), Leaflet after 75 s
// and later after longer (js/tileRetry.js). Not in a browser that tells the
// worker: there the request ends with the page's. A second request for a URL
// doesn't tell that the first was given up: two charts can share tiles.
const TILE_TIMEOUT_MS = 90_000;

/** The tile requests that may be on their way. One leaves when it failed or
 *  the cache has all of it; any other's body can hang unseen, so it stays
 *  until its timeout (aborting an answered request does nothing). */
const tileRequests = new Set();

function endTileRequest(asked) {
    clearTimeout(asked.timeoutId);
    tileRequests.delete(asked);
}

/** Aborts what the page asked for before the time `before`. A message and
 *  the page's next requests can overtake each other, hence the time. One
 *  asked for in the future is from before the clock was set back. */
function dropTileRequests(clientId, before) {
    const now = Date.now();
    for (const { clientId: by, at, controller } of tileRequests) {
        if (by === clientId && (at < before || at > now)) controller.abort();
    }
}

/** What js/tileRetry.js adds to a tile's URL to ask again after a request
 *  hung (its RETRY_PARAM). */
const TILE_RETRY = /[?&]ona-retry=\d+$/;

/** What the tile is cached under. */
function tileKeyOf(request) {
    const url = request.url.replace(TILE_RETRY, '');
    return url === request.url ? request : new Request(url, { headers: request.headers });
}

async function tileCacheFirstInner(request, asked) {
    const key = tileKeyOf(request);
    let cache = null;
    try {
        cache = await getTileCache();
        const cached = await cache.match(key);
        if (cached) {
            endTileRequest(asked);
            // Just serve the cached response. No LRU promotion via
            // cache.put(request, cached.clone()): in some browser
            // builds (Firefox in particular) the clone's body stream
            // and the served response share underlying state in a way
            // that the background put can lock, breaking every
            // subsequent tile read ("no single tile loads"). Pure-FIFO
            // eviction without promotion is good enough - with a
            // 5000-tile cap a home anchorage stays in the cache for
            // several sessions of normal use, and the alternative
            // (every-tile failure) is not a trade we'd accept.
            return cached;
        }
    } catch (_) {
        // Cache layer unavailable; degrade to a pure-network path
        // below. cache stays null, the put attempt is skipped.
    }

    asked.timeoutId = setTimeout(() => {
        asked.controller.abort();
        endTileRequest(asked);
    }, TILE_TIMEOUT_MS);
    let response;
    try {
        // Any option resets the referrer to the worker's own URL.
        response = await fetch(request, { signal: asked.controller.signal, referrer: request.referrer });
    } catch (_) {
        endTileRequest(asked);
        // Offline + no cache entry. Return a harmless 504 so Leaflet
        // shows its errorTileUrl placeholder rather than hanging.
        return offlineResponse('Offline');
    }

    // Best-effort cache write. cache.put rejects on partial-content
    // (206), no-store headers, quota exceeded, and a few other Response
    // shapes that the spec disallows. None of those should affect the
    // caller - swallow the rejection and just return the response.
    if (cache && response.ok) {
        try {
            const clone = response.clone();
            // Defensive: cache.put can throw synchronously on some
            // browser versions (Firefox under low-memory, Safari with
            // partial-storage quotas). The .catch chains the async
            // rejection; the try/catch traps the sync throw so the
            // outer respondWith path stays clean.
            try {
                cache.put(key, clone)
                    .then(() => {
                        endTileRequest(asked);
                        return maybeTrimTileCache(cache);
                    })
                    .catch(() => { /* put rejected; tile not cached, fine */ });
            } catch (_) { /* sync throw from cache.put */ }
        } catch (_) { /* clone() threw on a weird response body */ }
    }
    return response;
}

// Single-flight trim after a put (see tileCount).
async function maybeTrimTileCache(cache) {
    if (tileCount !== null) {
        tileCount++;
        if (tileCount <= TILE_CACHE_MAX_ENTRIES) return;
    }
    if (trimInFlight) return;
    trimInFlight = true;
    try {
        const keys = await cache.keys();
        let count = keys.length;
        if (count > TILE_CACHE_MAX_ENTRIES) {
            // Delete oldest in parallel (FIFO: Cache.keys() returns
            // insertion order per the spec). Promise.all rather than
            // sequential awaits: ~10x faster on a Pi-class device.
            const excess = count - (TILE_CACHE_MAX_ENTRIES - TILE_TRIM_BATCH);
            await Promise.all(keys.slice(0, excess).map((k) => cache.delete(k)));
            count -= excess;
        }
        tileCount = count;
    } catch (_) {
        // Trim is best-effort; the cap may be exceeded until the next
        // put triggers another attempt.
    } finally {
        trimInFlight = false;
    }
}

// Fingerprinted Blazor asset name: "<name>.<10-char base36 hash>.<ext>",
// e.g. "dotnet.native.l9w6gmu0b1.wasm" or "System.Runtime.x7k2p0q9ab.wasm".
// Unfingerprinted loaders ("blazor.webassembly.js") do not match.
const FINGERPRINTED_ASSET = /\.[a-z0-9]{10}\.[a-z]+$/;
// Release interop bundles (scripts/bundle-interop.mjs), flat in js/ and
// named by their content hash: "js/leafletInterop.5QWJ3KXR.js",
// "js/glInterop.7HD2KQ1M.js". Debug never has one.
const JS_BUNDLE = /^js\/[\w-]+\.[A-Z0-9]{8}\.js$/;

/** True for a file (path relative to the scope) whose name fixes its
 *  bytes, so any build's cached copy of it is this build's copy too. */
function isFingerprinted(rel) {
    return JS_BUNDLE.test(rel) || (rel.startsWith('_framework/') && FINGERPRINTED_ASSET.test(rel));
}

// Paths the Signal K server owns wherever the webapp is mounted: its API
// (/signalk), its admin endpoints (/skServer, e.g. loginStatus), plugin
// routes (/plugins) and the admin UI (/admin). Their answers are live
// server state, never a cached copy: an offline auth probe has to fail
// (the app then shows that it does not know) rather than report the
// last login it saw.
//   "/skServer/loginStatus", "/signalk", "/plugins/anchoralarm/x" -> match
//   "/signalk-onaplotter/js/a.js", "/skServerX"                   -> no match
const SERVER_PATH = /^\/(?:signalk|skServer|plugins|admin)(?:\/|$)/;
// A chart tile on the Signal K server. The tile templates in the server's
// chart list (ChartApi resolves them against the server origin) end in
// {z}/{x}/{y}, optionally with an image or vector-tile extension, under
// whichever path the chart provider mounts them:
//   "/signalk/chart-tiles/noaa/12/1/2.png"                    -> tile
//   "/signalk/v2/api/resources/charts/osm/5/16/10"             -> tile
//   "/plugins/signalk-charts-provider-simple/osm/5/16/10.png"  -> tile
//   "/plugins/anchoralarm/dropAnchor"                          -> not a tile
const TILE_PATH = /^\/(?:signalk|plugins)\/.+\/\d+\/\d+\/\d+(?:\.(?:png|jpe?g|webp|pbf|mvt))?$/;
// The deployment's configuration files Blazor reads at boot:
//   "appsettings.json", "appsettings.Production.json"
const CONFIG_FILE = /^appsettings(?:\.[\w-]+)?\.json$/;

/**
 * Which strategy serves a same-origin GET for pathname.
 *   'tiles'       chart tiles, cache-first in the tile cache
 *   'passthrough' not intercepted: the Signal K server's own paths
 *                 and anything outside the scope (another webapp, the
 *                 server root), which the browser fetches itself
 *   'navigate'    a page load anywhere under the scope (client routes
 *                 such as /map included): the build's index document
 *   'config'      appsettings*.json: network-first, config cache offline
 *   'build'       every other file under the scope: from the build
 *                 cache of the window that asks (buildFor); one the
 *                 build does not list (a query-string poll of
 *                 js/version.g.js) comes from the network, uncached
 * scopePath is the registration scope's path ("/" or "/signalk-onaplotter/");
 * mode is the request mode ('navigate' for a document load).
 * The Signal K paths are absolute because the server owns them
 * regardless of where the webapp is mounted; they are checked before the
 * scope so a root-scoped install (the Docker image) does not claim them.
 */
function routeFor(pathname, scopePath, mode) {
    if (TILE_PATH.test(pathname)) return 'tiles';
    if (SERVER_PATH.test(pathname)) return 'passthrough';
    if (!pathname.startsWith(scopePath)) return 'passthrough';
    if (mode === 'navigate') return 'navigate';
    if (CONFIG_FILE.test(pathname.slice(scopePath.length))) return 'config';
    return 'build';
}

self.addEventListener('fetch', (event) => {
    const { request } = event;
    const url = new URL(request.url);

    // Only handle GET requests for same-origin resources.
    // Cross-origin (OSM tiles, OpenSeaMap, unpkg.com, MarineTraffic links) must pass
    // through untouched: the browser sends proper Referer headers that some servers
    // (like OSM) require per their usage policy. Intercepting them breaks those requests.
    if (request.method !== 'GET' || url.origin !== self.location.origin) {
        return;
    }

    const route = routeFor(url.pathname, SCOPE_PATH, request.mode);
    // Chart tiles served by signalk-charts-plugin. Cache-on-view so a
    // re-visit to a cove the user sailed through earlier works offline.
    // Separate cache from the build so it can be evicted independently
    // and capped by entry count. Cache-first: tiles never invalidate on
    // their own (charts don't change); the FIFO cap rolls in newer tiles
    // to displace stale ones over time.
    if (route === 'tiles') {
        event.respondWith(tileCacheFirst(request, event.clientId));
        return;
    }
    // The Signal K server's own paths and anything outside the scope go
    // straight to the network: nothing is cached (server state such as
    // the login status must never be answered from a cache), and an
    // intercept would only add a hop per request (the HUD polls several
    // endpoints) and turn a network error into a synthetic 504. A Debug
    // worker leaves the app's own files to the network as well.
    if (route === 'passthrough' || !IS_PUBLISHED_BUILD) return;
    switch (route) {
        // Document loads, including deep links to client routes: the
        // server answers every route under the scope with index.html,
        // which the build holds under the scope root. The new window runs
        // this worker's build from now on.
        case 'navigate':
            event.respondWith(serveDocument(request));
            event.waitUntil((async () => {
                if (!(await caches.has(CACHE_NAME))) await repairBuildCache();
                await recordClientBuild(event.resultingClientId);
                await pruneBuildCaches();
            })());
            return;
        case 'config':
            event.respondWith(configNetworkFirst(request));
            return;
        default:
            event.respondWith(buildFor(event.clientId)
                .then((build) => fromBuildOrNetwork(build, request, request)));
    }
});

// How long the worker waits for the host, headers and body together.
// The configuration is a few hundred bytes: a healthy LAN answers in
// milliseconds, so 2.5 s only ever expires on a host that is slow or
// gone. A file the build does not hold may be large (a cache the browser
// evicted), so its fetch gets far longer before the page sees a 504.
const CONFIG_TIMEOUT_MS = 2500;
const MISS_TIMEOUT_MS = 30000;
// After a fetch to the host fails or times out, later requests skip the
// network for this long and answer from the caches at once, so a boot on
// a dead host does not wait out one timeout after another. A request with
// cache 'no-store' (index.html's onaReloadWouldFail) asks the host anyway:
// it wants to know whether the host is back.
const HOST_RETRY_MS = 30000;
let hostUnreachableUntil = 0;

// Every request the worker makes for a file whose name outlives its
// bytes asks the server, never the browser's HTTP cache alone. A host
// that sends no Cache-Control (the Docker image's Kestrel sends only
// Last-Modified and an ETag) leaves the HTTP cache free to call a copy
// fresh for a tenth of its age, so an install could otherwise store the
// previous build's leafletInterop.js, which re-exports a bundle the new
// build no longer has. 'no-cache' still revalidates (a 304 costs a header).
const REVALIDATE = 'no-cache';
const revalidating = (url) => new Request(url, { cache: REVALIDATE });

// Statuses whose Response must not carry a body.
const NULL_BODY_STATUS = new Set([101, 204, 205, 304]);

/** Fetches request from the host within ms, body included: the timer
 *  runs until the last byte, so a host that sends headers and then
 *  stalls cannot hang the page. Throws on a network error, a timeout,
 *  or, unless the request is a 'no-store' one, while the host counts as
 *  unreachable (HOST_RETRY_MS). */
async function fetchFromHost(request, ms) {
    if (request.cache !== 'no-store' && Date.now() < hostUnreachableUntil) throw new Error('host unreachable');
    const controller = new AbortController();
    const timeoutId = setTimeout(() => controller.abort(), ms);
    try {
        const response = await fetch(request, { signal: controller.signal, cache: REVALIDATE });
        // The host answered: a redirect the page follows itself is not a
        // dead host.
        hostUnreachableUntil = 0;
        if (response.type === 'opaqueredirect') return response;
        const body = NULL_BODY_STATUS.has(response.status) ? null : await response.arrayBuffer();
        // Rebuilt from the bytes read: same status and headers, without
        // the redirected flag a navigation would refuse.
        return new Response(body, response);
    } catch (err) {
        hostUnreachableUntil = Date.now() + HOST_RETRY_MS;
        throw err;
    } finally {
        clearTimeout(timeoutId);
    }
}

/** The copy of key in the build cache `build`; a file the build does not
 *  hold comes from the host, uncached (a build's cache is written only by
 *  its install). Resolves to a 504 when neither answers, so respondWith
 *  never rejects. */
async function fromBuildOrNetwork(build, key, request) {
    try {
        const cached = await caches.match(key, { cacheName: build });
        if (cached) return cached;
    } catch (_) { /* cache layer unavailable */ }
    try {
        return await fetchFromHost(request, MISS_TIMEOUT_MS);
    } catch (_) {
        return offlineResponse('Offline');
    }
}

/** The build's index document for a navigation. If the build cache has
 *  lost it, the navigation goes to the host unchanged, so redirects stay
 *  the browser's to follow; offline that is a 504. */
async function serveDocument(request) {
    try {
        const cached = await caches.match(SCOPE, { cacheName: CACHE_NAME });
        if (cached) return cached;
    } catch (_) { /* cache layer unavailable */ }
    try {
        return await fetch(request);
    } catch (_) {
        return offlineResponse('Offline');
    }
}

/** Network-first for the deployment's configuration, so an online boot
 *  reads what the host serves now; the config cache answers offline. */
async function configNetworkFirst(request) {
    try {
        const response = await fetchFromHost(request, CONFIG_TIMEOUT_MS);
        if (response.ok) {
            try {
                const cache = await caches.open(CONFIG_CACHE_NAME);
                await cache.put(request, response.clone());
            } catch (_) { /* best-effort; the previous copy stays */ }
        }
        return response;
    } catch (_) {
        try {
            const cached = await caches.match(request, { cacheName: CONFIG_CACHE_NAME });
            if (cached) return cached;
        } catch (_) { /* cache layer unavailable */ }
        return offlineResponse('Offline');
    }
}
