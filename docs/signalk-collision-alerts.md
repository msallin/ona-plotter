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

- [ ] **Install Collision Alerts** from the App Store (*Appstore →
      Available*, search for "Collision Alerts") and restart the server.
      It starts by itself; if its plugin page shows it as off, enable it.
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
- [ ] **"When you are moored at your berth"**: keep *Alarms as usual*.
      Choose *Only for boats coming straight at you* only if you run
      signalk-autostate (below) **and** "moored" on your boat really
      means lying at a berth: autostate also reports moored on a buoy, at
      anchor without an anchor position set, and while drifting slowly.
      Don't choose *No alarms* (see below).
- [ ] **"When you are at anchor"**: keep *Alarms as usual*. With *No
      alarms*, a boat dragging onto you raises nothing either (see below).
- [ ] **No silent regions for now.** Leave "When you are inside any of
      these regions" empty and use OnaPlotter's **Harbour mode** when
      entering a marina instead.

**Why the last three, for now.** Released plugin versions (up to 0.11.1)
do not tell other apps when they are quiet inside a silent region, or
moored or at anchor with *No alarms*. OnaPlotter would then take that
silence for "no risk" and stay quiet too. A status heartbeat that says
why the plugin is quiet is proposed upstream; once a plugin version
sends it, OnaPlotter raises its own CPA alarm whenever the plugin is
quiet for any reason, and these settings become safe to use. The pause
switch (`navigation.collisionAlerts.paused`) is already visible: while
the plugin is paused, OnaPlotter's own CPA alarm covers every boat.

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
