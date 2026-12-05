# Collision detection

OnaPlotter runs a proper Closest-Point-of-Approach (CPA) model rather than a
proximity beeper. It classifies every AIS target into one of three bands:

- **None** — not on a closing track, or beyond the awareness window.
- **Awareness** — silent on-chart attention. Cross + hover label, no audio.
  "Watch this one."
- **Alarm** — audible klaxon + red-blink marker + always-on label.
  "Act now."

The two thresholds (alarm + awareness) replace the older single "guard zone"
radius. Awareness is the wider band; alarm is the inner, strict band.

## What you see on the map

```
                      target (red, in alarm tier)
                          ▼
                          ▲  ← 60 s fading trail
       ┌─────────── "0.34 nm · T-8m"  ← midpoint label
       │                  ▲
       │                  │  dashed red from target to its CPA point
       ▼                  ▼
   own-CPA ●          target-CPA ●
       ▲
       │  dashed red from own boat to its CPA point
       │
       ●  ← own boat (magenta arrow)
```

**Own boat** — magenta arrow pointing along heading. A dashed pink vector ahead
shows a configurable look-ahead at current SOG/COG. Optional helm-configured
distance rings (Settings → Display → Distance rings) act as measurement
scaffolding; they have no alarm semantics.

**AIS vessels** — triangles coloured by ship type. A 60-second fading trail
shows recent positions. Vessels in the alarm tier turn red and blink with an
always-visible label; vessels in the awareness tier turn amber with a hover
label only.

**Crossing-situation lines** — drawn when a target's projected CPA falls into
either tier:

1. A dashed line from **own boat** to where own boat will be at the CPA
   timestamp (*own CPA point*).
2. A dashed line from the **target** to where it will be at the same
   timestamp (*target CPA point*).
3. A midpoint label showing the CPA distance in nautical miles and TCPA as
   minutes.

Red for alarm-tier targets, amber for awareness-tier targets.

The colour follows whichever source raises the boat's CPA alarm (see
[Two sources](#two-sources-the-server-plugin-first-this-plotter-for-the-rest)),
so the chart and the banner never disagree: a boat with a showing plugin
alarm is red, one with a plugin warning at least amber, and a boat the
plugin is judging never turns red from OnaPlotter's own thresholds alone,
because OnaPlotter raises no alarm for it. Every other boat is coloured by
OnaPlotter's own thresholds, as its own alarm is.

## The alarm

The top banner surfaces the most pressing threat. For CPA it reads:

> CPA  *BOAT NAME*: CPA 0.34nm T -8′ - Crossing, give way

The COLREGS hint after the dash appears when the encounter resolves into
a rule.

### Two sources: the server plugin first, this plotter for the rest

When the Signal K server runs the
[Collision Alerts](signalk-collision-alerts.md) plugin, the CPA alarm for a
boat comes from one of two places:

- **The plugin**, for the boats it is watching (below). It publishes each
  closing boat's closest approach (`navigation.closestApproach`, at least
  every 10 s) and raises
  `notifications.navigation.closestApproach.<target>` when that boat is a
  risk, first as a warning (amber, `warn`) and then as an alarm. OnaPlotter
  shows it in the format above, counting the time down between the
  plugin's refreshes. Every plotter aboard shows the same alarm, and an
  acknowledge or silence on one reaches all of them.
- **OnaPlotter's own CPA rule**, for every other boat. OnaPlotter leaves a
  boat to the plugin only while it is sure the plugin watches it and would
  alarm: the plugin holds a notification on that boat (an acknowledged one
  for 15 minutes after the acknowledge), or it reported the boat's closest
  approach within the last 45 s (three of its recent shortest refresh
  intervals if it checks less often, at most 3 min) and has held no
  notification on any boat for 2.5 minutes. The plugin alarms on at most
  a few boats at once (its "No more than X boats" setting, default 3) and
  holds back a warning that had to make room for a more urgent one for up
  to 2 minutes, so while it raises anything, and for a while after, the
  boats it only reports come back to the local rule: more local alarms
  in busy waters, never fewer. Every boat
  is the local rule's while the plugin is paused
  (`navigation.collisionAlerts.paused`), while its status heartbeat says
  it is quiet or not evaluating or is stale, while OnaPlotter is
  disconnected from the server, and when the plugin isn't installed
  (also when SK Derived Data publishes on the same paths, below).

The split is per boat and fails open: OnaPlotter never switches its own
alarm off just because the plugin exists. The status heartbeat
(`navigation.collisionAlerts.status`) is a proposed upstream addition;
plugin 0.10.1 doesn't send it, so its silent regions and "No alarms"
moored / at-anchor settings are not visible to OnaPlotter yet. See the
[setup checklist](signalk-collision-alerts.md) for what to set meanwhile.

When the plugin raises no alarms (paused, or, with the status
heartbeat, inside a silent region or quiet while moored or at anchor), a
chip at the top of the chart says so and why: *Server collision alarms
off: paused* (or *inside a silent region*, *moored*, *at anchor*), with
what OnaPlotter's own CPA alarm does meanwhile: *active* (it judges every
boat while the plugin is quiet), *muted (Harbor mode)* or *switched off*.
Tapping the chip of a paused plugin offers **Resume**, which unpauses it
for every plotter aboard. When the reason comes from a status heartbeat
that has stopped arriving, the chip adds *(last reported)*. The chip is
not shown while OnaPlotter is disconnected or the plugin is switched off
in Settings.

#### SK Derived Data publishes on the same paths

SK Derived Data's (deprecated) CPA / TCPA calculation publishes
`navigation.closestApproach` on every boat in range and, with its
notifications on, its own alarms under
`notifications.navigation.closestApproach.<boat>`: the plugin's paths,
with Derived Data's own thresholds and no data block. OnaPlotter tells the
two apart by the `$source` Signal K stamps on every update, which a plugin's
own data carries as its plugin id:

| Data | `$source` | Counts as the plugin's |
|------|-----------|------------------------|
| `navigation.closestApproach` | `collision-alerts` / `derived-data` | only `collision-alerts` |
| `navigation.collisionAlerts.paused` | `collision-alerts` | yes |
| plugin alarm, notification management on | `notificationsApi` | yes, by its `data.targetRef` block (or the server id of the plugin's alarm already held) |
| plugin alarm, notification management off | `collision-alerts` | yes |
| Derived Data alarm (either) | `derived-data` | no |

(Seen on signalk-server 2.31.0 and 2.38.0 with Collision Alerts 0.10.1
and Derived Data 1.48.0.) A boat is left to the plugin only on the
plugin's own data, and only once the plugin has shown itself on this
connection: its pause flag (or status heartbeat) from its own `$source`,
which it publishes on start and the server replays to every new
subscriber. Anything else, a missing `$source` included, covers nothing,
so with Derived Data and no Collision Alerts plugin OnaPlotter's own CPA
alarm judges every boat.

Derived Data's alarms still show, as **CPA** for their boat (named from
AIS, never a raw URN), their text led by *SK Derived Data:* since the
numbers are its own. The CPA snooze, mute and dismiss cover them together
with OnaPlotter's own CPA alarm on the same boat, in both directions.
When both alarm on one boat, one banner shows: the more severe; on a tie
an emergency first, then the one already showing stays, and between two
new ones the server's (its dismiss also acknowledges it on the server, for
every plotter), the Collision Alerts plugin's before Derived Data's. A
boat muted under one source stays muted when its banner passes to another
at the same level; an emergency always sounds. Muting silences on the
server only the alarm that was showing when you muted: if the banner
then moves to another source, that one is muted on this plotter only and
keeps sounding on the others. The
CPA switch does not hide them (they are server alarms; switch them off in
Derived Data). Settings names Derived Data under the CPA card while it
raises alarms. Turn its CPA calculation off: see the
[setup checklist](signalk-collision-alerts.md#4-remove-duplicate-alarm-sources).

An OnaPlotter build from before the plugin support, on another device
aboard, still raises its own CPA alarm and shares it as
`notifications.security.collision.<boat>`. While the plugin's alarm on
that boat shows here at the same or a higher level, this plotter hides
the shared one (it is the same boat twice); when the plugin only warns
and the shared one is an alarm, or the plugin's alarm is acknowledged,
snoozed or switched off, the shared one shows.

### Harbor mode and the plugin

Harbor mode (More → Harbor) mutes OnaPlotter's CPA alarm and hides
moored boats (except one the plugin is alarming on, so the boat in the
banner is always on the chart). When the plugin is in use and active,
turning Harbor mode on also pauses the plugin (`PUT
navigation.collisionAlerts.paused 1`), and turning it off resumes it, so
it doesn't alarm on every hull in the marina either. If the plugin
becomes active only later (no traffic in range when Harbor mode
started), it is paused then, once. **The pause is the server's: Harbor
mode on one plotter silences the plugin on every display aboard (other
OnaPlotters, KIP, Freeboard, phones) until it is turned off or the
pause runs out.** This needs a login with write access; if the server
refuses or doesn't answer, a toast says so and the server's alarms stay
on. OnaPlotter only
resumes a pause it set itself: a pause found after a reload (Harbor mode
always starts off) or set from another app stays, and the More menu's
Harbor row reads *Harbor (server alarms paused)* while it lasts. While
the plugin is paused every boat is OnaPlotter's again, which Harbor mode
mutes; when Harbor mode is off, OnaPlotter's own CPA alarm covers every
boat until the plugin resumes. When the plugin's pause runs out while
Harbor mode is still on, a toast says its alarms are back. Plugin alarms
already showing are never hidden by Harbor mode.

An alarm acknowledged on any plotter stays down while it holds the same
level; if it gets worse, it comes back and sounds, also on Signal K
servers 2.31 to 2.37, which re-raise it without sound. A plugin alarm
always sounds on OnaPlotter unless someone silenced it. Fifteen minutes
after an acknowledge, the local rule judges the boat again.

### Banner buttons

- **Click anywhere in the banner** — dismisses the current alarm. If the
  threat is still active on the next tick, the banner comes back. A
  dismissed CPA alarm stays down for 15 minutes for that boat, whichever
  source raised it (a local alarm that is worse than a dismissed plugin
  warning still breaks through). Dismissing a plugin alarm also
  acknowledges it on the server, which clears it on every plotter.
- **Snooze 10 m** — mutes **this specific MMSI** for 10 minutes, for both
  sources. Another dangerous vessel will still trigger the alarm. The
  snooze is in-memory only, cleared by a page reload — a new watch is a
  fresh start.

Audio cadence is set by `Services/Alarms/AlarmAudioPolicy.cs`: a beep every
1 s for `danger` (CPA alarms from either source, SHALLOW) and every 3 s for
`warn` (WIND SHIFT, the plugin's CPA warnings). A single repeating tone so
it's obvious to a sleeping captain. Awareness-tier targets never trigger
audio.

## Tuning

Settings → Alarms:

| Setting               | Default     | What it does                                  |
|-----------------------|-------------|-----------------------------------------------|
| CPA & TCPA Alarm      | 0.1 nm / 30 min | Audible alarm fires when projected CPA is below the distance AND TCPA is inside the window. |
| CPA & TCPA Awareness  | 1.0 nm / 30 min | Silent on-chart cross + hover label. Setter clamps awareness ≥ alarm so the alarm always sits inside an awareness band. |
| Use the server's Collision Alerts plugin | On | Leave the boats the plugin reports to its alarms (with its own distances and times). Off: this plotter judges every boat with the values above; the plugin's alarms still show. The line under the switch says whether the plugin is active, found but idle, or not found, and a further line names SK Derived Data (or another plugin) while it also raises CPA alarms. |
| Depth Alarm           | 2 m         | Overrides CPA in the banner priority order.   |
| Wind Shift Alarm      | 30° / 10 min| TWD change over the lookback, advisory-level (warn). |

The **CPA** switch on the card hides both sources; the "All client alarms"
master switch leaves the plugin's server alarms on. The CPA and
awareness values apply only to the boats this plotter judges itself; the
plugin's limits are set in its own settings on the server. When the
plugin's status heartbeat reports it, the line under the switch ends with
the plugin's sailing area (*In harbour*, *Along the coast*, *Offshore*).

All persisted to `localStorage` via `IAppSettings`; they take effect live —
no reload needed. The classifier runs server-side
(`Cpa.ClassifyThreat` inside `AisLayerController.BuildSnapshot`); the JS layer
just reads the precomputed `cpaThreat` field on each vessel payload.

## How the math works (`OnaPlotter/Utilities/Cpa.cs`)

For short-range crossings — which is every scenario we care about — a local
equirectangular projection is accurate to a fraction of a percent. Polar
regions are the exception (see the *Limitations* section below).

Given two vessels with positions in degrees and (COG, SOG) in (radians from
north, m/s), the math is:

1. Pick a local origin at the midpoint of the two vessels, project both
   positions to metres using `metresPerDegLon = 111_320 · cos(midLat)`.
2. Build 2-D velocity vectors from (COG, SOG):
   `v = (sin(COG) · SOG, cos(COG) · SOG)`.
3. Relative position `dp = own - target`; relative velocity `dv = vₒ − vₜ`.
4. Minimise `|dp + dv·t|²` analytically:
   `t* = −(dp · dv) / (dv · dv)`.
5. If `t* < 0`, the CPA has already happened — vessels are diverging, return
   `null`.
6. Otherwise plug `t*` back in:
   `cpa = |dp + dv·t*|` (metres → nm by dividing by 1852),
   `tcpa = t*` (seconds → minutes by dividing by 60).

Two edge cases:

- **Both stationary** — return `null` (no approach is happening).
- **Parallel courses at same speed** — `|dv|² ≈ 0`; return the current
  separation with `TCPA = 0` (they're already at their minimum distance).

The SOG stationary threshold is 0.1 m/s (~0.2 kn).

## Auto-muting moored vessels

A harbour tug drifting on its lines, a fishing boat jogging on station, or
a ferry waiting for a berth should not keep waking the captain.
`MooredVesselTracker` watches every AIS vessel:

- SOG stays below 0.514 m/s (~1 kn) for 60 s straight → vessel is *moored*
  and skipped by the CPA loop.
- SOG climbs back above the threshold → clock resets, vessel becomes a
  candidate again immediately.
- Vessel drops off AIS range → `Cleanup(activeContexts)` evicts its entry so
  the dictionary doesn't grow without bound.

The dwell is short enough (60 s vs. earlier 120 s) that anchored neighbours
stop chattering the CPA alarm within a minute of settling, but long enough
that a vessel briefly slowing through a turn doesn't get silently exempted
from the projection. See `OnaPlotter.Tests/MooredVesselTrackerTests.cs`.

## Performance

The alarm pipeline is debounced to 1 Hz even if SignalK deltas arrive at 3+
Hz. Work per tick:

- `AisStore.GetVessels()` — a cached array rebuilt only when the backing
  dictionary version changed.
- For each vessel: early-out if position / COG / SOG is null, then the moored
  check (O(1) dictionary lookup), then the snooze check (same), then
  `Cpa.Compute` (constant work). First match raises the alarm and exits.

On a busy coastline with 40 AIS targets that's ~40 constant-time checks per
second — negligible even on a Pi.

## What's drawn in JavaScript

The Leaflet side (`wwwroot/js/leafletInterop.js`) owns the visual crossing
lines so they can update on every position fix without Blazor re-renders.
C# and JS each have their own copy of the CPA math:

- **C# `Utilities/Cpa.cs`** — used by `Services/AlarmManager` (via
  `CpaAlarmRule`) to drive the banner, and by `Map.razor.BuildVesselList`
  to sort the vessel list.
- **JS `geoMath.js:computeCpa`** — used by `updateAisTargets` to colour
  targets and draw crossing lines. Covered by Node's `node:test` suite in
  `geoMath.test.js`.

Both implementations are ported from the same derivation and exercised by
parallel test suites. The JS copy cannot call into Blazor during the AIS
push, which happens at 3 Hz on a fast delta feed.

## Limitations

- **Polar regions** — equirectangular projection assumes `cos(latitude)` is
  well away from zero. Above ~75° latitude the east-west distance scaling
  starts to drift; CPA distances become unreliable though the "converging
  yes/no" answer stays correct. If you're sailing the NW Passage, file an
  issue.
- **Constant-velocity assumption** — both vessels are assumed to hold current
  course and speed. In reality a vessel manoeuvring defeats the forecast.
  This is the same assumption every AIS/ARPA system makes, including
  commercial ECDIS.
- **Radar ARPA via Mayara.** When [Mayara](https://github.com/MarineYachtRadar/mayara-server)
  is feeding `radars.<radarId>.targets.<targetId>.*`, those targets are
  routed into `AisStore` under a synthesised `radar.<rid>.<tid>` context
  and run through the same CPA / snooze / banner pipeline as AIS vessels
  - they render as outline triangles to keep them visually distinct on
  the chart but participate in the same alarm logic.
- **No buddy-list integration yet** — the `BuddyListApi` detects
  `sbender9/signalk-buddylist-plugin`, but the UI doesn't yet mark buddies
  specially or exempt them from CPA alarms. On the roadmap.

## Where things live

| Concern                        | File                                                      |
|--------------------------------|-----------------------------------------------------------|
| CPA math + ClassifyThreat (C#) | `OnaPlotter/Utilities/Cpa.cs`                             |
| CPA math (JS)                  | `OnaPlotter/wwwroot/js/geoMath.js` (`computeCpa`)         |
| Alarm + awareness thresholds   | `OnaPlotter/Services/AppSettingsService.cs` (`CpaAlarmNm`, `TcpaAlarmMin`, `CpaAwarenessNm`, `TcpaAwarenessMin`) |
| Moored auto-mute               | `OnaPlotter/Services/MooredVesselTracker.cs`              |
| Alarm pipeline (C#)            | `OnaPlotter/Services/AlarmManager.cs` (`Evaluate`, `DismissAsync`, `SnoozeActiveAsync`, `SnoozeAsync`) |
| CPA alarm rule                 | `OnaPlotter/Services/Alarms/CpaAlarmRule.cs`              |
| Server plugin alarms           | `OnaPlotter/Services/Alarms/CollisionAlertsAlarmRule.cs`  |
| Which boats the plugin covers  | `OnaPlotter/Services/Alarms/CollisionAlertSource.cs`      |
| Banner text (both sources)     | `OnaPlotter/Services/Alarms/CpaAlarmFormat.cs`            |
| Chip classifier (C#)           | `OnaPlotter/Services/Map/AisLayerController.cs` (`ComputeVesselThreat`, `CombineWithPlugin`, `ThreatToWireString`) |
| Harbor mode pauses the plugin  | `OnaPlotter/Services/Alarms/CollisionAlertsPauseService.cs` |
| Quiet chip on the map          | `OnaPlotter/Components/Map/CollisionAlertsQuietChip.razor` |
| Alarm audio cadence            | `OnaPlotter/Services/Alarms/AlarmAudioPolicy.cs`          |
| Chip rendering + CPA lines     | `OnaPlotter/wwwroot/js/aisLayer.js`                       |
| Distance rings (helm scaffold) | `OnaPlotter/wwwroot/js/aisLayer.js` (`setDistanceRings`)  |
| Settings UI                    | `OnaPlotter/Components/Pages/Settings.razor`              |
| Tests                          | `OnaPlotter.Tests/CpaTests.cs`, `MooredVesselTrackerTests.cs`, `CollisionAlertsPipelineTests.cs`, `geoMath.test.js` |
