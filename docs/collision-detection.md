# Collision detection

OnaPlotter runs a proper Closest-Point-of-Approach (CPA) model rather than a
proximity beeper. Every AIS (and radar ARPA) target is in one of three bands:

- **None** — nothing to show.
- **Warning** — amber chip and CPA lines, and a banner row that is silent
  unless you turn its sound on. "Watch this one."
- **Alarm** — a beep every second, red chip and CPA lines, and pulse
  rings on the target. "Act now."

Both bands are time-limited: a boat raises a band only when it gets close
within that band's time. Which boats count as close depends on which side
they pass: a boat crossing ahead of the bow is judged on where it crosses
our course line, a boat passing on any other side only on how close it
passes (the *passing distance*). The limits come from the **sailing area**
you pick in Settings, and switch to harbour limits by themselves for slow,
stopped and moored traffic and while you are at anchor.

## What you see on the map

```
                             ┊  ← dashed trail: the last 5 minutes
                             ▼  ← target (red in the alarm band, pulse rings)
                             ┊
                             ┊  dashed: target to its CPA point
                             ┊
       ×──────  FREYA  ──────×  ← CPA points, own (left) and target
       ┊     0.34nm  T -8′        ← chip on the closest-approach line
       ┊
       ┊  dashed: own boat to its CPA point
       ┊
       ▲  ← own boat (magenta arrow)
```

**Own boat** — magenta arrow pointing along heading. A dashed pink vector ahead
shows a configurable look-ahead at current SOG/COG. Optional helm-configured
distance rings (Settings → Display → Distance rings) act as measurement
scaffolding; they have no alarm semantics.

**AIS vessels** — chevrons coloured by ship type, with a glyph for the
type. A dashed grey trail, as strong at its end as at the boat, shows
where each boat was over the last 5 minutes. Vessels in the alarm band
turn red, pulse rings spread from the marker (they hold still under the
system's reduced motion) and the CPA chip always shows; vessels in the
warning band get amber lines, and their chip shows while you hover or
after you tap the lines or crosses, until you tap elsewhere. A snoozed
boat's alarm is capped at amber, unless the server raises it to
`emergency`, and its popup says *Snoozed until hh:mm* with **Unsnooze**.
While OnaPlotter's own CPA alarm raises nothing (Harbour mode, the CPA
switch off, own position lost for 30 s) its own judgement paints nothing
on the chip or in the vessel list either (a server plugin's alarm still
does). The CPA figures stay, except while own position or motion is lost.
Range and bearing go as soon as own position is no longer live.

**Crossing-situation lines** — drawn for every target in either band:

1. A dashed line from **own boat** to where own boat will be at the CPA
   timestamp (*own CPA point*).
2. A dashed line from the **target** to where it will be at the same
   timestamp (*target CPA point*).
3. A solid line between the two CPA points, each marked with a cross: the
   closest approach itself.
4. A chip on the middle of that line with the boat's name and, below it,
   the CPA distance in nautical miles and the minutes to it
   (`0.34nm  T -8′`); just the name while a figure is missing. On a short
   line the chip sits above it.

Red for the alarm band, amber for the warning band.

The colour follows whichever source raises the boat's CPA alarm (see
[Two sources](#two-sources-the-server-plugin-first-this-plotter-for-the-rest)),
so the chart and the banner never disagree: a boat with a showing plugin
alarm is red, one with a plugin warning at least amber, and a boat the
plugin is judging never turns red from OnaPlotter's own thresholds alone,
because OnaPlotter raises no alarm for it. Every other boat is coloured by
OnaPlotter's own judgement, as its own alarm is: the chip, the vessel list
(Layers panel) and the banner all read one judgement, so they can't
disagree.

## The alarm

The top banner surfaces the most pressing threat. For CPA it reads:

> CPA  *BOAT NAME*: CPA 0.34 nm T -8′ - Crossing (S), Give way

The COLREGS hint after the dash names the encounter and your duty, the same as
in the popup and the vessel list. It covers Rules 13 to 15 and, by your own
vessel type in Settings and the target's reported state, Rule 18: you give way
to a vessel not under command, restricted or fishing, and are never told to
stand on for one constrained by her draught. Under power you give way to one
that sails, by her AIS ship type or her reported state.

Until a boat is a risk the hint goes by the bearing of the moment. From then on
the encounter settles once the bearing has said the same for 10 seconds, over
reports of hers at least that far apart, so an unsteady course just then fixes
no wrong duty. An overtaking of yours, within a mile, settles before that too:
you keep clear also when you pass wide.

A settled overtaking stays one until past and clear. A crossing is named by the
side the boat bears on when it first becomes a risk, close to the bow too, and
keeps that side while the bearing wanders over the bow and until the boat has
passed. Once settled it does not become an overtaking of you when a turn or an
unsteady course takes her abaft your beam: if you had to give way you still have
to. It changes when the two come to meet head-on, when the boat turns back from
the other side, or when you come up on her from abaft her beam, as after she
turned onto your course ahead of you: then you overtake her and keep clear.

Where OnaPlotter's own CPA judgement sees no risk (Harbour mode, its CPA alarm
switched off, a boat that passes well clear or that only the plugin warns of),
the hint otherwise goes by the bearing of the moment. There is no hint while
either boat is stopped or moored, while own position or motion is lost, or where
no rule fits; Rules 9, 10, 12 and 19 are not covered.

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
alarm off just because the plugin exists. Plugin 0.12.0 or later sends the
status heartbeat (`navigation.collisionAlerts.status`): whether it is
evaluating, its sailing area and why it is quiet. Earlier versions (up to
0.11.1) don't, so their silent regions and "No alarms" moored / at-anchor
settings are not visible to OnaPlotter. See the
[setup checklist](signalk-collision-alerts.md) for what to set with them.

When the plugin raises no alarms (paused, or, with plugin 0.12.0 or
later, inside a silent region or quiet while moored or at anchor), a
chip at the top of the chart says so and why: *Server collision alarms
off: paused* (or *inside a silent region*, *moored*, *at anchor*), with
what OnaPlotter's own CPA alarm does meanwhile: *active* (it judges every
boat while the plugin is quiet), *muted (Harbour mode)* or *switched off*.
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
and the shared one is an alarm, when only the shared one is an
`emergency`, or when the plugin's alarm is acknowledged or switched off,
the shared one shows. For a boat this plotter tracks, a shared alarm is
that boat's **CPA** alarm: one banner, snooze, mute and dismiss for the
boat with the other CPA sources, chosen between them like Derived Data's
(above); at the same level Derived Data's goes before the shared one.
Dismissing it acknowledges on the server only the alarm that was
showing; the others stay down with it and show again after 15 minutes if
still raised, or at once if one gets worse. For a boat it doesn't track,
the shared alarm is a banner of its own. A snooze of it holds until it
ends, also once the boat comes to be tracked; a snooze of the boat holds
it also once the boat is lost. No snooze holds an `emergency`.

The chart and the vessel list follow every server CPA alarm that raises a
banner: the plugin's, Derived Data's and a shared one, amber for a
warning and red for an alarm. A snoozed boat shows no red but for an
`emergency`, and neither does a boat whose CPA alarm you dismissed, for
as long as the dismiss holds the banner down (below).

### Buddies

A buddy (a boat on the list of
[signalk-buddylist-plugin](https://github.com/sbender9/signalk-buddylist-plugin))
raises no CPA alarm on OnaPlotter: not from its own rule, not from the
Collision Alerts plugin, not from SK Derived Data, and not one another
plotter shares. **An alarm the server raises to `emergency` always shows
and sounds**, and only then do the chart and the vessel list show a red
alarm on her.

This applies on OnaPlotter only. The server's plugins don't read the buddy
list here, so they still judge the boat, and Freeboard, KIP and other
displays still alarm. A buddy still counts towards the plugin's limit of
boats alarming at once. With more buddies alarming than that limit, the
plugin may not raise another boat; OnaPlotter then judges her with its own
CPA alarm, which is silent in Harbour mode or with the CPA alarm switched
off. A server alarm OnaPlotter can't match to a boat it tracks as a buddy
shows. Taking a boat off the list brings her alarm back.

### Harbour mode and the plugin

Harbour mode (More → Harbour) mutes OnaPlotter's CPA alarm and hides
moored boats (except one the plugin is alarming on, so the boat in the
banner is always on the chart; a vessel not under command or restricted in
its ability to manoeuvre never counts as moored). When the plugin is in use and active,
turning Harbour mode on also pauses the plugin (`PUT
navigation.collisionAlerts.paused 1`), and turning it off resumes it, so
it doesn't alarm on every hull in the marina either. If the plugin
becomes active only later (no traffic in range when Harbour mode
started), it is paused then, once. **The pause is the server's: Harbour
mode on one plotter silences the plugin on every display aboard (other
OnaPlotters, KIP, Freeboard, phones) until it is turned off or the
pause runs out.** This needs a login with write access; if the server
refuses, a toast says so and the server's alarms stay on. If it doesn't
answer they may be paused: a toast says so, and turning Harbour mode off
resumes them. OnaPlotter only
resumes a pause it set, or may have set, itself: a pause found after a reload (Harbour mode
always starts off) or set from another app stays, and the More menu's
Harbour row reads *Harbour (server alarms paused)* while it lasts. While
the plugin is paused every boat is OnaPlotter's again, which Harbour mode
mutes; when Harbour mode is off, OnaPlotter's own CPA alarm covers every
boat until the plugin resumes. When the plugin's pause runs out while
Harbour mode is still on, a toast says its alarms are back. Plugin alarms
already showing are never hidden by Harbour mode.

An alarm acknowledged on any plotter stays down while it holds the same
level; if it gets worse, it comes back and sounds, also on Signal K
servers 2.31 to 2.37, which re-raise it without sound. A plugin alarm
always sounds on OnaPlotter unless someone silenced it. Fifteen minutes
after an acknowledge, the local rule judges the boat again.

### Banner buttons

- **Dismiss** (on a warning) or **hold the text** for 0.6 s (on an alarm) —
  dismisses it. If the threat is still active on the next tick, the banner
  comes back. A dismissed CPA alarm stays down for 15 minutes for that boat,
  whichever source raised it (one that gets worse still breaks through: a
  warning that becomes an alarm, an alarm the server raises to `emergency`).
  Meanwhile the chart and the vessel list show the boat amber, not red.
  Dismissing a plugin alarm also acknowledges it on the server, which clears it
  on every plotter.
- **Snooze 10 m** — mutes **this specific MMSI** for 10 minutes (Settings
  sets the length), for every CPA source. Another dangerous vessel will
  still trigger the alarm. The snooze survives a page reload (it is kept
  with an expiry in local storage); the chart chip follows it (amber at
  most but for an emergency, popup *Snoozed until hh:mm* / **Unsnooze**). After the expiry the
  boat alarms again if it still qualifies. An alarm the server raises to
  `emergency` has no Snooze, and shows through one.
- **Warning rows** — a local CPA warning shows as a banner row without
  sound (unless *Sound the warning* is on) and can be snoozed or dismissed
  like an alarm. A dismissed warning that turns into an alarm breaks
  through the 15-minute cooldown. The banner shows at most three rows,
  most severe first (among alarms, emergencies before the rest), then most
  imminent. Emergencies never take all three while another danger stands: the
  highest of those has the last row. Silent CPA warnings don't take one of
  those three (an alarm or another rule's warning keeps its row), and show
  beside them, at most three. A warning that beeps (its sound on)
  counts like any alarm.
- **Banner text** — `BOAT: CPA 0.34 nm T -8′`; once the closest approach
  is behind (the alarm holds up to 30 s past it) it reads
  `BOAT: CPA 0.01 nm passing`.

Audio: a beep every
1 s for `danger` (CPA alarms from either source, SHALLOW) and every 3 s for
`warn` (WIND SHIFT, the plugin's CPA warnings, OnaPlotter's own CPA warning
when its sound is on). A single repeating tone so it's obvious to a
sleeping captain. OnaPlotter's own CPA warning is silent by default; the
plugin's warnings sound as the server sends them (its notification's
`method`), which OnaPlotter doesn't change. Only the alarm band is shared
with other plotters (`notifications.security.collision.<boat>`); each
plotter raises its own warnings.

## Tuning

Settings → Alarms, the **CPA alarm** card:

| Setting | Default | What it does |
|---------|---------|--------------|
| Sailing area | Along the coast | A preset of both bands and the passing distance (table below), shown as words ("Alarm within 50 m ahead in 2 min"; metres below 0.1 nm). **Custom** starts from the current numbers and makes them editable. |
| Alarm within … nm ahead in … min | 0.25 nm / 6 min | A boat crossing ahead inside these limits sounds the alarm. Custom only; values below 0.1 nm show their metres beside the input. |
| Warning within … nm ahead in … min | 0.5 nm / 12 min | The same, for the warning; never narrower than the alarm on either axis. |
| Sound the warning (soft pulse) | Off | Off: the warning shows on the banner and the chart without sound. On: it beeps every 3 s. The alarm always sounds. |
| Use the server's Collision Alerts plugin | On | Leave the boats the plugin reports to its alarms (with its own distances and times). Off: this plotter judges every boat itself; the plugin's alarms still show. The line under the switch says whether the plugin is active, found but idle, or not found (without a connection, only that this plotter raises every CPA alarm itself), and a further line names SK Derived Data (or another plugin) while it also raises CPA alarms. |

| Sailing area | Warning | Alarm | Passing distance |
|--------------|---------|-------|------------------|
| In harbour | 100 m / 5 min | 50 m / 2 min | 15 m |
| Along the coast | 0.5 nm / 12 min | 0.25 nm / 6 min | 50 m |
| Offshore | 1 nm / 20 min | 0.5 nm / 10 min | 100 m |
| Custom | yours | yours | 50 m |

The presets are the Collision Alerts plugin's; the plugin's own limits are
set in its settings on the server. The **CPA** switch on the card hides
both sources; the "All client alarms" master switch leaves the plugin's
server alarms on. With plugin 0.12.0 or later, the line under the plugin
switch ends with the plugin's sailing area.

The settings are kept on the device and take effect live. Without a
stored sailing area the limits are *Along the coast*.

## How a boat is judged

### Ahead, astern, passing

For each target OnaPlotter projects both boats on their current course
and speed (the target dead-reckoned from its last fix to now) and
computes the closest approach (CPA, TCPA) and where the target crosses
our course line (the *bow crossing*: distance ahead of the GPS antenna,
negative astern, and the time to it). A band is raised when:

- the target **crosses ahead** within the band's distance and time, or
- it **passes within the passing distance** (capped at the band's
  distance) within the band's time, on any side: head-on, overtaking,
  crossing behind.

A boat crossing behind us, or passing more than the passing distance off,
stays quiet: a head-on boat passing 80 m to starboard along the coast is
no alarm, a boat crossing 200 m ahead in 4 minutes is.

While own ship is stopped (below 0.5 kn, or at anchor) it has no bow:
nothing crosses ahead, so a band is raised by the closest approach alone,
and any approach within the warning distance warns. A stopped boat can't
get out of the way, so the passing distance is at least 50 m. Drifting
(stopped, not at anchor) with a target on your limits (6 kn or more, or
restricted), the alarm takes the whole alarm distance: an 8 kn ship
passing 100 m off a drifting yacht sounds. At anchor, see below.

### Targets without COG

Many transponders drop COG at rest. A target under 0.5 kn without a COG
is judged as stopped (where it is); a moving target without COG can't be
projected and gets no band.

### Hysteresis

A raised band holds until the target is beyond 1.2 × the band's distance
or time, or 30 s past its closest approach. A crossing that COG noise
flips from just ahead to just astern holds the band but never raises it.
So a boat wobbling around the alarm distance sounds once, not every few
seconds, and the banner doesn't drop while the boat is still alongside.
When a target moves to other limits (overtaking begins, both slow under
3 kn) a band already raised holds until it would be released on the old
limits too, so a set switch never drops an alarm in one report.

A band not judged for 30 s (Harbour mode, the CPA alarm switched off)
starts fresh.

### Harbour limits by themselves

OnaPlotter picks the limits per target:

- **Harbour limits** when own ship is stopped (below 0.5 kn) or at anchor,
  when both boats have been under 3 kn for 30 s (released only above
  3 kn + 0.25 m/s), or when the target is stopped or moored (a moored /
  anchored navigation state, or under 1 kn for 60 s without a state that
  says it is under way).
- **Your limits capped to harbour distances** while own ship overtakes a
  slower boat (own speed along its course faster than it, and more than
  22.5° abaft its beam, within 1 nm).
- **Your limits** otherwise, and always for a target not under command,
  restricted in its ability to manoeuvre or aground, and for a target
  making 6 kn or more toward a stopped own ship.

On harbour and capped limits only the alarm is harbour-tight (15 m
passing); the warning keeps your sailing area's passing distance (50 m
along the coast, 100 m offshore), so overtaking a 3 kn boat 40 m off
warns silently and never sounds.

A moored hull is never exempt: motoring at 1.5 kn toward a berthed boat
30 m dead ahead alarms; one 20 m beside the track (outside the 15 m
harbour alarm passing distance) only warns, silently. A stopped boat dead ahead at 6 kn
warns from 5 minutes and alarms from 2 minutes out.

### At anchor

At anchor (the anchor alarm plugin has a drop point and own ship makes
under 1 kn; above that it is under way, anchor alarm left on or not) own
ship counts as stopped and the swing circle is the measure: the passing distance, and
with it the alarm, grows to the anchor alarm's radius (at least 50 m,
never past the warning distance). With harbour limits the warning
shrinks onto the same circle, so a dinghy motoring past 70 m off a 60 m
swing circle is no news, one 55 m off alarms. A fast ferry (6 kn or more)
keeps your limits: passing 300 m off it warns, and only coming inside the
swing circle would sound.

### Slow targets and old fixes

A class B boat below 2 kn reports every 3 minutes, so its position is
mostly dead reckoned. Raising (never holding) is careful about that:

- a raise extrapolates a fix at most 60 s (display and holding use the
  full 210 s);
- a target under 3 kn judged on harbour limits raises the alarm only once
  its last *reported* position is inside the limits too, or that report is
  40 s old; until then it shows as a warning.

## Limitations

- **Polar regions** — the closest approach is computed on a flat
  (equirectangular) projection around the two boats, which assumes
  `cos(latitude)` is well away from zero. Above ~75° latitude the east-west distance scaling
  starts to drift; CPA distances become unreliable though the "converging
  yes/no" answer stays correct. If you're sailing the NW Passage, file an
  issue.
- **Constant-velocity assumption** — both vessels are assumed to hold current
  course and speed. In reality a vessel manoeuvring defeats the forecast.
  This is the same assumption every AIS/ARPA system makes, including
  commercial ECDIS.
- **Radar ARPA via Mayara.** When [Mayara](https://github.com/MarineYachtRadar/mayara-server)
  publishes radar targets (`radars.<radarId>.targets.<targetId>.*`), they
  run through the same CPA, snooze and banner rules as AIS vessels and
  show as outline triangles. A Collision Alerts alarm on a radar target
  is matched to OnaPlotter's own target, so one snooze or dismiss covers
  both. A radar echo that Target Fusion links to an AIS boat is alarmed
  under the boat by the plugin and may still alarm locally as a radar
  target.
- **Bow crossing from the GPS antenna** — the crossing distance is
  measured from the antenna, not the bow; inside the passing distance this
  doesn't matter, and the ahead/astern call near the bow is held by the
  hysteresis.

## For developers

The rules on this page live in the doc comments of these types; the
table is where to start.

| Concern                        | File                                                      |
|--------------------------------|-----------------------------------------------------------|
| CPA / bow crossing math        | `OnaPlotter/Utilities/Cpa.cs` (`ComputePassage`)          |
| Bands, presets, hysteresis     | `OnaPlotter/Utilities/CpaZones.cs`                        |
| Harbour / cut limits, anchor   | `OnaPlotter/Utilities/CpaLimitSelector.cs`                |
| The one classifier (stateful)  | `OnaPlotter/Services/Alarms/CpaThreatEvaluator.cs`        |
| CPA settings                   | `OnaPlotter/Services/AppSettingsService.cs` (`LoadCpaAsync`, `CpaZoneSet`) |
| Moored classification          | `OnaPlotter/Services/MooredVesselTracker.cs`              |
| Meaning of `navigation.state`  | `OnaPlotter/Services/NavigationStates.cs`                 |
| Alarm pipeline (C#)            | `OnaPlotter/Services/AlarmManager.cs` (`Evaluate`, `DismissAsync`, `SnoozeAsync`); snoozes in `OnaPlotter/Services/Alarms/SnoozeLedger.cs` |
| CPA alarm rule                 | `OnaPlotter/Services/Alarms/CpaAlarmRule.cs`              |
| Server plugin alarms           | `OnaPlotter/Services/Alarms/CollisionAlertsAlarmRule.cs`  |
| Server plugin paths and target keys | `OnaPlotter/Services/ServerNotifications/CollisionAlertPaths.cs` |
| Which boats the plugin covers  | `OnaPlotter/Services/Alarms/CollisionAlertSource.cs`      |
| COLREGS duty shown everywhere  | `OnaPlotter/Services/Alarms/EncounterColregs.cs` (rules in `OnaPlotter/Utilities/Colregs.cs`) |
| Banner text (both sources)     | `OnaPlotter/Services/Alarms/CpaAlarmFormat.cs`            |
| Band shown on chart and list   | `OnaPlotter/Services/Map/TargetThreats.cs`                |
| Chart chip                     | `OnaPlotter/Services/Map/AisPayloadBuilder.cs` (sent by `AisLayerController.cs`) |
| Vessel list                    | `OnaPlotter/Services/Map/VesselListBuilder.cs`            |
| Harbour mode switch, ends off when the chart refuses it | `OnaPlotter/Services/Map/HarborModeFlow.cs` |
| Harbour mode pauses the plugin  | `OnaPlotter/Services/Alarms/CollisionAlertsPauseService.cs` |
| Quiet chip on the map          | `OnaPlotter/Components/Map/CollisionAlertsQuietChip.razor` |
| Alarm audio cadence            | `OnaPlotter/Services/Alarms/AlarmAudioPolicy.cs`          |
| Chip rendering + CPA lines     | `OnaPlotter/Engine/Layers/Ais/AisLayer.cs` (draws what `AisLayerController` pushes; judges nothing) |
| Trail                          | `OnaPlotter/Services/Map/AisTrailBuffer.cs`               |
| Chip text                      | `OnaPlotter/Engine/Map/Ais/AisLabelCandidates.cs` (`ChipText`) |
| Distance rings (helm scaffold) | `OnaPlotter/Engine/Layers/OwnShip/DistanceRings.cs`       |
| Settings UI                    | `OnaPlotter/Components/Settings/CpaAlarmCard.razor`       |
| Tests                          | `OnaPlotter.Tests/CpaScenarioTests.cs` (encounters end to end), `CpaPassageTests.cs`, `CpaZonesTests.cs`, `CpaZonesFuzzTests.cs`, `CpaLimitSelectorTests.cs`, `CpaThreatEvaluatorTests.cs`, `EncounterColregsTests.cs`, `CpaSettingsTests.cs`, `MooredVesselTrackerTests.cs`, `CollisionAlertsPipelineTests.cs`, `DerivedDataCpaTests.cs` |
