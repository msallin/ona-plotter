---
title: Map engine go/no-go brief
---

# Engine A: go / no-go brief (DRAFT)

> Status: **template**. The Leaflet desktop baseline is in; the helm iPad
> and Raspberry Pi runs, and every Engine A run, are still to be taken
> (how: `README.md`). The user decides; this brief lays out the numbers,
> the safety gates and the trade-offs, and ends with a recommendation.

## The question

Replace Leaflet with **Engine A** (the C#-owned engine with a thin
WebGL2 renderer, plan section 2.2) as Ona's chart engine, or stay on
Leaflet. MapLibre (Engine B) is the contingency only (plan Appendix B):
it comes back only if Engine A fails a safety gate, or misses a target
by more than a day or two of optimisation can plausibly close, and only
by the user's decision.

## How it was measured

| | |
|---|---|
| Builds | Leaflet: `ab4d9a9` Release AOT (desktop; the devices: `<hash>`). Engine A: `<hash>` Release AOT, plus interpreted on desktop |
| Devices | desktop (Docker Chromium, SwiftShader, 1920 x 1080), helm iPad (`<model>`, iPadOS `<version>`, installed app), Raspberry Pi 4 (Chromium `<version>`, kiosk) |
| Date | all devices the same day: `<date>` |
| Server | bench stack: 200 AIS targets, grid charts z12-16, fake radar in standby |
| Runs | loop x3 per page (best of 3 by p50), soak 30 min, context loss x20, SW warm unless marked |
| Files | `docs/bakeoff/*.json` (`ona-bench/1`); table: `node scripts/bench-table.mjs docs/bakeoff`; publish size: `node scripts/publish-size.mjs` |

Notes that bear on reading the numbers:

- Leaflet's History rows are north-up (its History map cannot turn). Its
  turning rows come from the live chart page, which also draws the helm's
  charts and the stack's 200 live AIS targets beside the bench icons: a
  heavier page than Engine A's History scene. Engine A's rows all come
  from History, turning.
- Desktop numbers are headless Chromium drawing in software on the CPU: a
  same-machine reference, not a desktop GPU. The committed Leaflet desktop
  baseline (build `ab4d9a9`, 2026-12-20) was taken on a shared 8-core
  machine whose load average ran from 8 to 28 during the runs (other
  builds and browsers), so its absolute frame rates are pessimistic. For
  the comparison, take the Leaflet and Engine A desktop rows on the same
  quiet machine, back to back (`scripts/bench-docker.sh`).
- Every desktop run is a fresh browser context, so its service worker is
  cold (`swState: cold`); the SW-warm cold start comes from the devices.
- A "first full frame" is the frame after the last tile of the view is
  drawn at full opacity (Leaflet's 200 ms tile fade-in included).

## Numbers

Thresholds from plan section 3.2. iPad rows are hard, Pi rows soft.
"n/m" = not measured; "n/a" = does not apply.

| Criterion | Threshold (iPad / Pi) | Leaflet desktop | Engine A desktop | Leaflet iPad | Engine A iPad | Leaflet Pi | Engine A Pi |
|---|---|---|---|---|---|---|---|
| FPS p50 / p5, north-up (History) | reference | 10.0 / 4.0 | n/a (turning) | | n/a | | n/a |
| FPS p50 / p5, turning | p50 >= 30, p5 >= 20, p50 >= 0.9 x Leaflet / p50 >= 20, p5 >= 12 | 6.7 / 3.3 (chart page) | | | | | |
| Long frames > 100 ms per minute | <= 2 / <= 6 | 208 (north-up), 305 (chart page) | | | | | |
| Input-to-photon p95, pan | <= 50 ms / <= 80 ms | 340 ms | | | | | |
| Input-to-photon p95, pinch | <= 50 ms / <= 80 ms | 241 ms | | | | | |
| Max alarm evaluation during the loop | <= 250 ms | 18.7 ms | | | | | |
| Cold start to first full frame | SW warm <= 1.2 x Leaflet | 2816 ms (SW cold) | | | | | |
| Tiles after a 3-level zoom jump | <= 1.5 s / <= 3 s | 714 ms (run 1) | | | | | |
| 30-min soak: growth min 5 -> 30 | <= 10 % | -10.7 % (JS heap, 33 -> 28 MB; loop p50 6.7 fps over the 30 min) | | | | | |
| 30-min soak: memory at min 30 | <= 1.5 x Leaflet | 28 MB JS heap (process memory not read on desktop) | | | | | |
| Context loss x20: fallback / full picture | <= 500 ms / <= 2 s after restore | n/a | | n/a | | n/a | |
| Publish size delta vs master (brotli) | <= 500 KB | master 8886 KiB; this build 9128 KiB (+242 KiB: the engine core and the bench are in, Leaflet still draws) | | | | | |
| Engine A interpreted, desktop | p50 >= 30 fps (dev loop, not a ship criterion) | n/a | | n/a | n/a | n/a | n/a |
| Visual: no tile seams, labels upright, icons at the right heading | pass | pass (reference) | | | | | |

## Safety gates

These apply to whichever engine is chosen (plan Appendix B). A miss is
not an automatic no-go for Engine A: say what fixing it would take.

| Gate | Evidence | Engine A | If missed: what fixing it takes |
|---|---|---|---|
| Context loss recovers, 20 of 20 | `contextLoss` in the ctxloss runs; fallback <= 500 ms, full picture <= 2 s, texture bytes back within 5 %, no console errors | | |
| Own boat, MOB and alarms stay visible (fallback during a loss, labels never dropped) | manual check during the ctxloss run and on the boat (plan section 4 checklist) | | |
| Alarm evaluation latency during the loop | `alarmEvalMaxMs` <= 250 ms on every device | | |
| No tab kill in the soak | no "Previous run did not finish" on the run after a soak; memory flat | | |

## Trade-offs

Fill in from the numbers and the plan; the user has said they will
accept trade-offs (lower frame rate, larger download) to own the engine
in C#.

- **Frame rate and input latency**: `<Engine A vs Leaflet, per device>`.
- **Download size**: `<publish size delta, brotli>`.
- **Memory**: `<soak growth and level, per device>`.
- **Ownership**: Engine A puts the camera, gestures, labels and radar in
  C# with deterministic tests and no upstream release cadence to follow;
  Leaflet stays as it is (CSS-rotated, three monkey patches of Leaflet
  privates for course-up).
- **Remaining work**: plan section 3.3 (Outcome A work packages) against
  staying on Leaflet.
- **Risks still open**: plan section 5, as they stand after the runs.

Advisory scoring (plan section 3.2 rule 3, both engines pass): Pi p50
fps, Pi long frames per minute, publish size delta, pan p95, pinch p95,
30-minute memory growth, cold start SW warm; ahead by more than 10 % on
4 of 7 wins, a tie goes to Engine A. Result: `<rows ahead / behind>`.

## Recommendation

`<Go / no-go for Engine A, in one paragraph: which gates it meets, which
targets it misses and by how much, what a fix would take, and what the
user is being asked to accept.>`

**Decision (the user):** `<go / no-go, date>`
