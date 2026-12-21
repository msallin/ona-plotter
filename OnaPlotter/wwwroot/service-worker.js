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
const CACHE_NAME = 'ona-plotter-v167';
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
const APP_SHELL = [
    SCOPE,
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
    // PNG icons for the iPad / iOS home-screen install path. The SVG
    // is still listed as a manifest icon (Android handles SVG fine)
    // but Safari needs the rasterised versions for apple-touch-icon
    // and PWA splash; precache so the install flow works offline.
    new URL('apple-touch-icon-180.png', SCOPE).toString(),
    new URL('icon-192.png', SCOPE).toString(),
    new URL('icon-512.png', SCOPE).toString(),
    // Vendored Leaflet 1.9.4 (a synchronous unpkg.com load in
    // index.html would block WASM start on slow links AND break
    // PWA offline mode). Precaching the JS + CSS + per-CSS image
    // refs means cold-start fetches one fewer cross-origin asset and
    // the helm can boot the chartplotter offline once the bundle's
    // installed. Bump CACHE_NAME to invalidate stale copies on
    // future Leaflet upgrades.
    new URL('lib/leaflet/dist/leaflet.js', SCOPE).toString(),
    new URL('lib/leaflet/dist/leaflet.css', SCOPE).toString(),
    new URL('lib/leaflet/dist/images/layers.png', SCOPE).toString(),
    new URL('lib/leaflet/dist/images/layers-2x.png', SCOPE).toString(),
    new URL('lib/leaflet/dist/images/marker-icon.png', SCOPE).toString(),
    new URL('lib/leaflet/dist/images/marker-icon-2x.png', SCOPE).toString(),
    new URL('lib/leaflet/dist/images/marker-shadow.png', SCOPE).toString()
];

self.addEventListener('install', (event) => {
    event.waitUntil(
        caches.open(CACHE_NAME).then((cache) => cache.addAll(APP_SHELL))
    );
    self.skipWaiting();
});

self.addEventListener('activate', (event) => {
    event.waitUntil(
        caches.keys().then((keys) =>
            Promise.all(keys
                .filter((k) => k !== CACHE_NAME && k !== TILE_CACHE_NAME)
                .map((k) => caches.delete(k)))
        )
    );
    self.clients.claim();
});

// Cache-first for tile URLs. Wraps the inner cache-then-fetch logic
// in a top-level try/catch that always returns *some* Response, so
// the respondWith() promise never rejects. A bare rejection is what
// Firefox surfaces as "ServiceWorker intercepted the request and
// encountered an unexpected error" and renders as a broken tile in
// Leaflet - the cause is hard to pin (Cache-API quota, transient
// IndexedDB corruption, body-clone on a partial 206, ...) but the
// effect is uniform and so is the mitigation: any exception path,
// however unlikely, falls back to a 504 placeholder.
async function tileCacheFirst(request) {
    try {
        return await tileCacheFirstInner(request);
    } catch (_) {
        // Last-resort fallback: a 504 placeholder so Leaflet can
        // render its errorTileUrl rather than the helm seeing the
        // generic Firefox SW-intercept error in the console plus a
        // missing tile. This branch should be unreachable - the
        // inner function has its own per-step guards - but the
        // outer net is what guarantees respondWith() never rejects.
        return new Response('', { status: 504, statusText: 'Tile error' });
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

async function tileCacheFirstInner(request) {
    let cache = null;
    try {
        cache = await getTileCache();
        const cached = await cache.match(request);
        if (cached) {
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

    let response;
    try {
        response = await fetch(request);
    } catch (_) {
        // Offline + no cache entry. Return a harmless 504 so Leaflet
        // shows its errorTileUrl placeholder rather than hanging.
        return new Response('', { status: 504, statusText: 'Offline' });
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
                cache.put(request, clone)
                    .then(() => maybeTrimTileCache(cache))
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
// Release interop bundle (scripts/bundle-interop.mjs), named by its
// content hash: "js/leafletInterop.5QWJ3KXR.js". Debug never has one.
const JS_BUNDLE = /^js\/[\w-]+\.[A-Z0-9]{8}\.js$/;

/**
 * Which strategy serves a same-origin GET for pathname.
 *   'tiles'         chart tiles, cache-first in the tile cache
 *   'signalk'       SignalK API, not intercepted
 *   'navigate'      a page load anywhere under the scope (client routes
 *                   such as /map included): network-first, offline
 *                   falls back to the cached index document
 *   'network-first' js/, css/, the document root, *.html, and the
 *                   unfingerprinted _framework loaders
 *                   (blazor.webassembly.js names the .NET build to boot;
 *                   served stale, an update would run the new js/ and
 *                   css/ against the previous build's C#)
 *   'immutable'     fingerprinted _framework files and the hashed js/
 *                   interop bundle, cache-only once cached
 *   'app-shell'     everything else, cache-first with background refresh
 * scopePath is the registration scope's path ("/" or "/signalk-onaplotter/");
 * mode is the request mode ('navigate' for a document load).
 * The SignalK paths are absolute because the SignalK server owns them
 * regardless of where the webapp is mounted.
 */
function routeFor(pathname, scopePath, mode) {
    if (pathname.startsWith('/signalk/chart-tiles/')) return 'tiles';
    if (pathname === '/signalk' || pathname.startsWith('/signalk/')) return 'signalk';
    const inScope = pathname.startsWith(scopePath);
    const rel = inScope ? pathname.slice(scopePath.length) : null;
    if (mode === 'navigate' && inScope) return 'navigate';
    if (rel !== null && JS_BUNDLE.test(rel)) return 'immutable';
    if (rel === ''
        || pathname === '/'
        || (rel !== null && (rel.startsWith('js/') || rel.startsWith('css/')))
        || pathname.endsWith('.html')) {
        return 'network-first';
    }
    if (rel !== null && rel.startsWith('_framework/')) {
        return FINGERPRINTED_ASSET.test(rel) ? 'immutable' : 'network-first';
    }
    return 'app-shell';
}

self.addEventListener('fetch', (event) => {
    const url = new URL(event.request.url);

    // Only handle GET requests for same-origin resources.
    // Cross-origin (OSM tiles, OpenSeaMap, unpkg.com, MarineTraffic links) must pass
    // through untouched: the browser sends proper Referer headers that some servers
    // (like OSM) require per their usage policy. Intercepting them breaks those requests.
    if (event.request.method !== 'GET' || url.origin !== self.location.origin) {
        return;
    }

    switch (routeFor(url.pathname, SCOPE_PATH, event.request.mode)) {
        // Chart tiles served by signalk-charts-plugin. Cache-on-view so a
        // re-visit to a cove the user sailed through earlier works offline.
        // Separate cache from the app shell so it can be evicted
        // independently and capped by entry count. Cache-first: tiles
        // never invalidate on their own (charts don't change), so a
        // single freshness pass at install / cache-bump is enough. The
        // FIFO cap rolls in newer tiles to displace stale ones over time.
        case 'tiles':
            event.respondWith(tileCacheFirst(event.request));
            return;
        // Other SignalK API calls go straight to the network: nothing is
        // cached, and an intercept would only add a hop per request (the
        // HUD polls several endpoints) and turn a network error into a
        // synthetic 504.
        case 'signalk':
            return;
        // Document loads, including deep links to client routes. The
        // server answers every route under the scope with index.html;
        // that answer is cached under the scope root, which is also the
        // offline fallback for any route.
        case 'navigate':
            event.respondWith(navigationNetworkFirst(event.request));
            return;
        // Network-first for "evolves with C# bundle" assets (JS modules,
        // CSS, the SPA document root). C# code that calls a JS export
        // ships in a content-hashed wasm filename, so the new wasm is
        // always fetched fresh - but the JS module URLs are stable
        // (`./js/leafletInterop.js`, no hash), so a cache-first SW would
        // happily serve yesterday's leafletInterop.js (no new export) to
        // today's wasm (which calls it) and crash on the
        // not-a-function lookup. Network-first fixes that without losing
        // offline launch (cache is the fallback when fetch rejects).
        case 'network-first':
            event.respondWith(networkFirstWithCacheFallback(event.request));
            return;
        // A fingerprinted file's bytes never change under its name, so a
        // cached copy is final: no background re-fetch of the multi-MB
        // runtime on every launch.
        case 'immutable':
            event.respondWith(immutableCacheFirst(event.request));
            return;
        // Cache-first for app shell (icons, fonts, version stamps), network
        // fallback otherwise. Wrapped for the same reason as above:
        // caches.match / caches.open / put can all reject; the outer try
        // guarantees respondWith resolves to a Response.
        default:
            event.respondWith(appShellCacheFirst(event.request));
    }
});

/** Network-first with cache fallback. Always tries network first so
 *  a fresh deploy lands in the helm's browser on the next page load
 *  rather than the load-after-that. The browser-level HTTP cache +
 *  Kestrel's ETag/no-cache headers keep the wire cost down (304 with
 *  no body when unchanged). On network failure (offline / refused /
 *  slow), serves the previously-cached copy so the app still
 *  launches. Caches every successful 2xx response so the offline
 *  fallback has something to fall back to.
 *
 *  Ceiling on the network race: NETWORK_FIRST_TIMEOUT_MS. An
 *  unbounded `await fetch(request)` could block the WASM bootstrap
 *  waiting on a slow upstream - the SignalK Node server on a Pi-class device can stall serving a flurry of /js/*
 *  + /css/* modules immediately after a CACHE_NAME bump emptied the
 *  app-shell cache and forced every module through this handler.
 *  Helm-visible as "the page reloads and then freezes for tens of
 *  seconds" until enough fetches complete for Blazor to mount.
 *  With the timeout, a slow upstream lands the helm on the
 *  previously-cached copy in 2.5 s, the page boots, and a fresh
 *  fetch backfills the cache on the next reload. The window is
 *  long enough that a healthy local LAN/loopback always wins the
 *  race (a same-LAN Kestrel responds in milliseconds; the timeout
 *  only ever triggers when something is genuinely slow). */
const NETWORK_FIRST_TIMEOUT_MS = 2500;

async function networkFirstWithCacheFallback(request) {
    const controller = new AbortController();
    const timeoutId = setTimeout(() => controller.abort(), NETWORK_FIRST_TIMEOUT_MS);
    try {
        const response = await fetch(request, { signal: controller.signal });
        clearTimeout(timeoutId);
        if (response.ok) {
            try {
                const clone = response.clone();
                const cache = await caches.open(CACHE_NAME);
                cache.put(request, clone).catch(() => { /* best-effort */ });
            } catch (_) { /* clone / open / put threw */ }
        }
        return response;
    } catch (_) {
        clearTimeout(timeoutId);
        // Offline / refused / aborted (incl. our own timeout above).
        // Fall back to whatever the cache has from a previous online
        // visit. No background-refresh kicker here: a slow upstream
        // would likely also time out the kicker; the NEXT page load
        // races fresh against another 2.5 s window and naturally
        // catches up when the host is responsive again.
        try {
            const cached = await caches.match(request);
            if (cached) return cached;
        } catch (_) { /* cache layer unavailable */ }
        return new Response('', { status: 504, statusText: 'Offline' });
    }
}

/** Network-first for a document load under the scope, with the same
 *  timeout as networkFirstWithCacheFallback. A deep link such as
 *  /signalk-onaplotter/map has no cache entry of its own; the fresh
 *  index document is stored under the scope root (the precached app
 *  shell entry) and served for any route when the network fails, so
 *  an offline reload on a client route still boots and a deploy
 *  replaces the cached index on the next online load. */
async function navigationNetworkFirst(request) {
    const controller = new AbortController();
    const timeoutId = setTimeout(() => controller.abort(), NETWORK_FIRST_TIMEOUT_MS);
    try {
        const response = await fetch(request, { signal: controller.signal });
        clearTimeout(timeoutId);
        // Only the index document stands in for the scope root, not a
        // file opened directly in a tab (manifest.json, an icon).
        const isHtml = (response.headers.get('content-type') || '').includes('text/html');
        if (response.ok && isHtml) {
            try {
                const clone = response.clone();
                const cache = await caches.open(CACHE_NAME);
                cache.put(SCOPE, clone).catch(() => { /* best-effort */ });
            } catch (_) { /* clone / open / put threw */ }
        }
        return response;
    } catch (_) {
        clearTimeout(timeoutId);
        try {
            const cached = await caches.match(SCOPE);
            if (cached) return cached;
        } catch (_) { /* cache layer unavailable */ }
        return new Response('', { status: 504, statusText: 'Offline' });
    }
}

/** Cache-only once cached, for fingerprinted files whose content is
 *  fixed by their name. A miss fetches, stores and returns the network
 *  response; failures resolve to a 504 so respondWith never rejects. */
async function immutableCacheFirst(request) {
    try {
        const cached = await caches.match(request);
        if (cached) return cached;
    } catch (_) { /* cache layer unavailable */ }
    try {
        const response = await fetch(request);
        if (response.ok) {
            try {
                const clone = response.clone();
                const cache = await caches.open(CACHE_NAME);
                cache.put(request, clone).catch(() => { /* best-effort */ });
            } catch (_) { /* clone / open / put threw */ }
        }
        return response;
    } catch (_) {
        return new Response('', { status: 504, statusText: 'Offline' });
    }
}

/** Cache-first with stale-while-revalidate for the app shell.
 *  Returns the cached Response if present, then refreshes the cache
 *  in the background; on cache miss, awaits the network. Any
 *  exception in the cache layer falls through to a pure-network
 *  attempt; any exception in the network falls through to whatever
 *  cached entry we had (or a 504 placeholder). respondWith never
 *  rejects. */
async function appShellCacheFirst(request) {
    let cached;
    try {
        cached = await caches.match(request);
    } catch (_) { /* cache layer unavailable */ }

    // Background refresh on hit, awaited fetch on miss.
    const fetchPromise = (async () => {
        try {
            const response = await fetch(request);
            if (response.ok) {
                try {
                    const clone = response.clone();
                    const cache = await caches.open(CACHE_NAME);
                    cache.put(request, clone).catch(() => { /* best-effort */ });
                } catch (_) { /* clone / open / put threw */ }
            }
            return response;
        } catch (_) {
            // Network failed; return cached if we have it, else 504.
            return cached ?? new Response('', { status: 504, statusText: 'Offline' });
        }
    })();

    // Cache hit: serve cached + let the refresh run in the background.
    if (cached) {
        // Don't await fetchPromise - let it update the cache silently.
        // .catch keeps an unhandled rejection out of the SW's error
        // bus.
        fetchPromise.catch(() => { /* best-effort */ });
        return cached;
    }
    // Cache miss: await network (or its 504 fallback above).
    return fetchPromise;
}
