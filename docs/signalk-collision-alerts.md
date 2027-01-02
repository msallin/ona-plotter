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
      server, and Harbour mode pauses the plugin; both are writes. With a
      read-only login the banner still works, but a dismiss stays on that
      one plotter and Harbour mode leaves the plugin's alarms on.

## 2. The plugin

- [ ] **Install Collision Alerts 0.12.0 or later** from the App Store
      (*Appstore → Available*, search for "Collision Alerts") and restart
      the server. It starts by itself; if its plugin page shows it as off,
      enable it. From 0.12.0 it tells other apps when it is quiet, and why.
- [ ] **Sailing area: "Along the coast"** for everyday sailing, or the
      area you are in. Keep the plugin's own distances and times. Pick
      the same sailing area in OnaPlotter (Settings > Alarms > CPA
      alarm): its presets use the plugin's numbers, so a boat handed
      back to OnaPlotter is judged alike.
- [ ] **Keep "Send each boat's closest approach to chart apps" on.**
      OnaPlotter reads it to know which boats the plugin is judging.
      With it off, OnaPlotter can't tell, and raises its own CPA alarm,
      with its own thresholds, on boats the plugin judged harmless.
- [ ] **Leave the advanced settings at their defaults** unless you have a
      reason. "No more than X boats raising alarms at the same time"
      (default 3) caps the plugin's alarms; a boat left out by the cap
      gets OnaPlotter's own CPA alarm instead
      ([how](collision-detection.md#two-sources-the-server-plugin-first-this-plotter-for-the-rest)).
- [ ] **"When you are moored at your berth"**: *Alarms as usual*, or
      *No alarms* with plugin 0.12.0 or later: OnaPlotter's own CPA alarm
      then judges every boat while it is open. Choose *No alarms* or
      *Only for boats coming straight at you* only if you run
      signalk-autostate (below) **and** "moored" on your boat really
      means lying at a berth: autostate also reports moored on a buoy, at
      anchor without an anchor position set, and while drifting slowly.
- [ ] **"When you are at anchor"**: keep *Alarms as usual* unless
      something else watches your anchorage. The plugin spots a boat
      dragging onto you from her positions, even below 0.5 kn; with
      *No alarms* it raises nothing for her. OnaPlotter's own CPA alarm
      (plugin 0.12.0 or later, while OnaPlotter is open) still judges her,
      but not while she reports less than 0.5 kn. If your own boat drags,
      the plugin notices and alarms again.
- [ ] **Silent regions** ("When you are inside any of these regions",
      plugin 0.12.0 or later): regions drawn around your marinas may be
      ticked. The plugin is quiet inside them even under way.

**What OnaPlotter does while the plugin is quiet** (0.12.0 or later). The
plugin publishes why on `navigation.collisionAlerts.status`: inside a
silent region, moored, at anchor or paused. OnaPlotter shows the reason on
a chip on the chart, and its own CPA alarm judges every boat, by its own
limits, unless you switched that alarm off or Harbour mode mutes it. Other
displays (Freeboard, KIP) get nothing from the plugin meanwhile, and with
no OnaPlotter open nothing alarms. With **Use the server's Collision
Alerts plugin** on, **Harbour mode** still pauses the plugin for every
display aboard.

**Before 0.12.0**, don't choose *No alarms* in either setting and leave
the regions empty; use OnaPlotter's **Harbour mode** when entering a
marina instead. Those versions (up to 0.11.1) don't tell other apps when
they are quiet for one of these reasons, so OnaPlotter takes the silence
for "no risk" and may stay quiet too. The pause switch
(`navigation.collisionAlerts.paused`) is visible in every version.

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
- [ ] **Update every OnaPlotter aboard to the same version.** Builds
      from before the plugin support raise their own CPA alarm on every
      boat and share it with the other plotters: Freeboard, KIP and the
      older build show it beside the plugin's.

## 5. Check it works

- [ ] In the server's *Data Browser*, your own vessel shows
      `navigation.collisionAlerts.paused` (0) and, from plugin 0.12.0,
      `navigation.collisionAlerts.status` (with a position and speed:
      `evaluating` true, `quiet` null while nothing silences it). An AIS
      target within range that is closing shows
      `navigation.closestApproach`.
- [ ] In OnaPlotter, *Settings → Alarms*, the CPA card's line under
      **Use the server's Collision Alerts plugin** starts with *Plugin
      active*, and no line says *SK Derived Data is also raising CPA
      alarms*.
      - With plugin 0.12.0 or later the line ends with its sailing area
        (*Sailing area: Along the coast.*), with or without traffic.
        While quiet it names the reason instead, for example *Collision
        Alerts plugin quiet while moored*. *Plugin found, but it reported
        no boat lately* means it is not evaluating (check own position
        and speed, and the course while moving) or its status stopped
        arriving.
      - Before 0.12.0 it reads *Plugin active* only while targets are
        around (*Plugin found* with no traffic in range, *paused* while
        the plugin is paused).
- [ ] OnaPlotter's *Paths* page lists the plugin's paths under
      **Collision alarms (Collision Alerts plugin)**: the pause flag reads
      *0 (running)*, the status (0.12.0 or later) for example
      *evaluating, Along the coast*, and
      `vessels.*.navigation.closestApproach` counts the boats the plugin
      is reporting.
- [ ] Optional: with a boat approaching, the banner reads in OnaPlotter's
      CPA format (`ALPHA: CPA 0.42 nm T -6′`), and acknowledging it on one
      plotter clears it on the others.

## What changes in OnaPlotter

The plugin's alarms show in OnaPlotter's usual CPA format, with an amber
warning before the alarm, and OnaPlotter keeps judging every boat the
plugin doesn't cover. One exception: a buddy's alarms don't show on
OnaPlotter (see Buddies below).
[Collision detection](collision-detection.md) explains:

- [which boats are the plugin's and which OnaPlotter's](collision-detection.md#two-sources-the-server-plugin-first-this-plotter-for-the-rest),
  and the chip that says when the plugin is quiet;
- [SK Derived Data's alarms](collision-detection.md#sk-derived-data-publishes-on-the-same-paths)
  beside the plugin's;
- [Harbour mode](collision-detection.md#harbour-mode-and-the-plugin), which
  pauses the plugin for every display aboard;
- [dismiss, snooze and warnings](collision-detection.md#banner-buttons)
  for both sources;
- [the CPA card in Settings](collision-detection.md#tuning), with the
  switch that hides both sources and the one that stops using the plugin;
- [Mayara radar targets](collision-detection.md#limitations).

## Buddies

OnaPlotter shows no collision alarm for a boat on your buddy list
([signalk-buddylist-plugin](https://github.com/sbender9/signalk-buddylist-plugin)),
except an `emergency`. This is OnaPlotter's own filter: the plugin still
alarms on that boat, and so do Freeboard, KIP and other displays. See
[Buddies](collision-detection.md#buddies).
