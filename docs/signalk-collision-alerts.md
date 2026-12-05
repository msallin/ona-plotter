---
title: Signal K Collision Alerts setup
---

# Setting up Signal K Collision Alerts

OnaPlotter leaves collision alarms to the
[Collision Alerts](https://www.npmjs.com/package/@signalk/collision-alerts)
plugin on your Signal K server when it is installed. The plugin judges
every AIS, radar and camera target once, on the server, so every chart
plotter aboard (OnaPlotter on the helm screen, a phone in the cockpit,
Freeboard, KIP) shows the same alarm for the same boat, and you
acknowledge or silence it once for all of them. OnaPlotter keeps its own
CPA alarm for any boat the plugin is not reporting, so nothing goes
unwatched if the plugin stops. See [collision detection](collision-detection.md)
for how the two fit together.

Work through this list once per boat. Each step says why it matters.

## 1. Signal K server

- [ ] **Signal K server 2.31.0 or later, on Node.js 24 or later.** The
      plugin needs both; the App Store refuses it on older servers.
      **2.38 or later is recommended**: from 2.31 to 2.37 the server
      re-raises a warning that turns into an alarm after someone
      acknowledged it without sound. OnaPlotter sounds such an
      escalation anyway, but Freeboard, KIP and other apps don't.
- [ ] **Notification management on** (*Server → Settings*). With it, an
      alarm acknowledged or silenced on one plotter is acknowledged or
      silenced on all of them. Without it the plugin still raises its
      alarms, but each plotter dismisses them on its own.
- [ ] **OnaPlotter's login has read/write access** (*Security → Users*).
      Dismissing a plugin alarm in OnaPlotter also acknowledges it on the
      server, and Harbor mode pauses the plugin; both are writes. With a
      read-only login the banner still works, but a dismiss stays on that
      one plotter and Harbor mode leaves the plugin's alarms on.

## 2. The plugin

- [ ] **Install Collision Alerts** from the App Store (*Appstore →
      Available*, search for "Collision Alerts") and restart the server.
      It starts by itself; if its plugin page shows it as off, enable it.
- [ ] **Sailing area: "Along the coast"** for everyday sailing, or the
      area you are in. Keep the plugin's own distances and times. Don't
      copy OnaPlotter's CPA settings (0.1 NM / 30 min) into it: the
      plugin judges where a boat will cross ahead of your bow and how
      close it passes alongside, not a plain closest-approach circle, so
      the same numbers mean something different there.
- [ ] **Keep "Send each boat's closest approach to chart apps" on.**
      OnaPlotter reads it to know which boats the plugin is judging.
      With it off, OnaPlotter can't tell, and raises its own CPA alarm,
      with its own thresholds, on boats the plugin judged harmless.
- [ ] **Leave the advanced settings at their defaults** unless you have a
      reason. "No more than X boats raising alarms at the same time"
      (default 3) caps the plugin's alarms. While the plugin raises any
      alarm, and for 2.5 minutes after its last one clears (it holds a
      displaced warning back for up to 2 minutes), OnaPlotter alarms
      itself on the boats the plugin reports without alarming, so a boat
      left out by the cap gets OnaPlotter's own CPA alarm instead.
- [ ] **"When you are moored at your berth"**: keep *Alarms as usual*.
      Choose *Only for boats coming straight at you* only if you run
      signalk-autostate (below) **and** "moored" on your boat really
      means lying at a berth: autostate also reports moored on a buoy, at
      anchor without an anchor position set, and while drifting slowly.
      Don't choose *No alarms* (see below).
- [ ] **"When you are at anchor"**: keep *Alarms as usual*. With *No
      alarms*, a boat dragging onto you raises nothing either (see below).
- [ ] **No silent regions for now.** Leave "When you are inside any of
      these regions" empty and use OnaPlotter's **Harbor mode** when
      entering a marina instead.

**Why the last three, for now.** The plugin (version 0.10.1) does not yet
tell other apps when it is quiet inside a silent region, or moored or at
anchor with *No alarms*. OnaPlotter would then take that silence for "no
risk" and stay quiet too. A status heartbeat that says why the plugin is
quiet is proposed upstream; once a plugin version sends it, OnaPlotter
raises its own CPA alarm whenever the plugin is quiet for any reason, and
these settings become safe to use. The pause switch
(`navigation.collisionAlerts.paused`) is already visible: while the
plugin is paused, OnaPlotter's own CPA alarm covers every boat.

## 3. Companion plugin

- [ ] **Install [signalk-autostate](https://www.npmjs.com/package/@meri-imperiumi/signalk-autostate)**
      (*Automatic Vessel State* in the App Store). It sets your boat's `navigation.state`
      (moored, anchored, sailing, motoring) from its movement, which the
      plugin's "moored" and "at anchor" settings read.

The plugin's own README also suggests Target Fusion (radar and AIS on one
boat raise one alarm) and Charts Provider Simple (no alarms for boats
behind charted land); both are optional.

## 4. Remove duplicate alarm sources

- [ ] **SK Derived Data: turn its CPA / TCPA calculation off.** It
      publishes closest approaches and alarms on the same paths as the
      plugin, with its own thresholds. OnaPlotter never takes them for the
      plugin's (it reads who sent each value), so they never silence its
      own CPA alarm, but its alarms still show beside the plugin's: one
      boat can alarm with two sets of numbers, and Freeboard and KIP show
      both. While Derived Data raises alarms, *Settings → Alarms* says so
      under the CPA card.
- [ ] **Uninstall the older `signalk-collision-alerts` plugin** if it is
      installed, for the same reason. Its settings don't carry over.
- [ ] **mayara (radar):** a current mayara plugin leaves radar collision
      alarms to Collision Alerts by itself. With an older one, set its
      radar collision alarm setting to *Leave to the Collision Alerts
      plugin*.
- [ ] **Update every OnaPlotter aboard to the same version.** Older
      builds raise their own CPA alarm on every boat and share it with
      the other plotters. A current OnaPlotter hides that shared alarm
      for a boat while it shows the plugin's alarm on the same boat at
      the same or a higher level, but
      Freeboard, KIP and the older build itself show both.

## 5. Check it works

- [ ] In the server's *Data Browser*, your own vessel shows
      `navigation.collisionAlerts.paused` (0), and an AIS target within
      range that is closing shows `navigation.closestApproach`.
- [ ] In OnaPlotter, *Settings → Alarms*, the CPA card's line under
      **Use the server's Collision Alerts plugin** reads *Plugin active*
      while targets are around (*Plugin found* with no traffic in range,
      *paused* while the plugin is paused), and no line says *SK Derived
      Data is also raising CPA alarms*.
- [ ] OnaPlotter's *Paths* page lists the plugin's paths under
      **Collision alarms (Collision Alerts plugin)**: the pause flag reads
      *0 (running)*, and `vessels.*.navigation.closestApproach` counts the
      boats the plugin is reporting.
- [ ] Optional: with a boat approaching, the banner reads in OnaPlotter's
      CPA format (`ALPHA: CPA 0.42nm T -6′`), and acknowledging it on one
      plotter clears it on the others.

## What changes in OnaPlotter

- A boat the plugin raises an alarm on gets the plugin's alarm only,
  shown as **CPA** in the usual format, with a warning (amber) before
  the alarm. Its distances and times are the plugin's, not the ones on
  OnaPlotter's CPA card. A boat the plugin only reports (no risk by its
  rules) raises nothing, as long as the plugin has raised no alarm on any
  boat for 2.5 minutes.
- OnaPlotter's own CPA alarm, as before, for every other boat: one the
  plugin hasn't reported for 45 s (longer if the plugin checks less
  often), every boat it reports without alarming while it alarms on
  another (and for 2.5 minutes after), and every boat while the plugin
  is paused, while OnaPlotter has no connection to the server, or when
  the plugin isn't installed.
- Dismissing a plugin alarm acknowledges it on the server, so it clears
  on every plotter. If the boat gets worse (a warning turning into an
  alarm), it comes back, with sound. Dismissing keeps the boat down for
  15 minutes on this plotter, whichever source raised it. An
  acknowledged plugin alarm (from OnaPlotter, Freeboard or KIP) stands in
  for the boat for those 15 minutes; after that, if the plugin still
  holds it, OnaPlotter's own CPA alarm judges the boat again.
- The **CPA** switch on the Settings card hides both. The "All client
  alarms" switch leaves the plugin's alarms on: they are server alarms.
  If you had CPA switched off before this version, the card says the
  plugin's alarms still show; switch CPA on and off again to hide them
  too.
- Mayara radar targets: OnaPlotter matches the plugin's alarm to its own
  radar target, so one snooze or dismiss covers both. A radar echo that
  Target Fusion links to an AIS boat is alarmed under the boat by the
  plugin and may still alarm locally as a radar target.
- The chart follows the same split: a boat is red when a CPA alarm can
  be raised for it, by the plugin or by OnaPlotter, and amber for a
  plugin warning.
- **Harbor mode** pauses the plugin while it is on (when the plugin is
  active and the login can write) and resumes it when you turn Harbor
  mode off. The pause is on the server, so it silences the plugin's
  alarms on every display aboard (KIP, Freeboard, phones, other
  OnaPlotters), not just this one. A moored boat the plugin is still
  alarming on stays on the chart. A pause OnaPlotter didn't set, or one still running after a
  reload, is left alone and shown in the More menu (*Harbor (server
  alarms paused)*).
- While the plugin raises no alarms, a chip at the top of the chart
  says why (*paused*; with a plugin that sends the status heartbeat also
  *inside a silent region*, *moored*, *at anchor*) and whether
  OnaPlotter's own CPA alarm is active meanwhile. A paused plugin can be
  resumed from the chip. With the heartbeat, the Settings line also names
  the plugin's sailing area.
- SK Derived Data's CPA alarms, if its calculation is on, show as **CPA**
  too, never in the plugin's place: OnaPlotter's own CPA alarm keeps
  judging those boats, and one banner shows per boat (the more severe).
  Snooze and dismiss cover both. Without the Collision Alerts plugin,
  OnaPlotter raises every CPA alarm itself whatever Derived Data
  publishes.
- Turning **Use the server's Collision Alerts plugin** off makes
  OnaPlotter judge every boat itself again; the plugin's alarms still
  show.

## Developers: the dev Signal K server

`scripts/dev-sk-plugins.sh` installs Collision Alerts and signalk-autostate
into the dev server (`scripts/dev-sk.sh up`) alongside the anchor and tide
plugins, enabled with default settings.
