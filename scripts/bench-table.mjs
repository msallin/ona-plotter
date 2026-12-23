#!/usr/bin/env node
/**
 * Bake-off results as the table docs/bakeoff/decision.md quotes: reads
 * every ona-bench/1 file in a folder and prints one markdown row per
 * threshold row of plan section 3.2, one column per engine and device.
 *
 *   node scripts/bench-table.mjs [docs/bakeoff]
 *
 * The statistics themselves are the app's (BenchStats in C#); this only
 * picks and lays out what the files already hold:
 *   - loop rows come from the best of a device's loop runs, the run with
 *     the highest fpsP50 (the plan's "best of 3"), so every loop row of a
 *     column is one run; History gives the north-up rows; the rotation
 *     rows are a History run that turned (cameraTurned, an engine that
 *     turns the History map) or else the chart page runs (Leaflet);
 *   - the zoom jump comes from run 1, the one run whose jump tiles are
 *     not in the tile cache yet;
 *   - the soak row is the growth from minute 5 to minute 30 of the
 *     soak's best memory source (process memory typed on the device,
 *     else the browser's page memory, else the JS heap);
 *   - truncated runs and runs whose page was reloaded under the previous
 *     run are left out of the pick and listed under the table.
 * Example: two Leaflet loop runs on the helm iPad with fpsP50 58 and 60
 * -> the "FPS p50 / p5" cell of column "leaflet helm-ipad" is the 60 run's.
 */

import { readdirSync, readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

export const SCHEMA = 'ona-bench/1';

/** Parsed results of `dir`, skipping files that are not ona-bench/1. */
export function readResults(dir) {
    const out = [];
    for (const name of readdirSync(dir).filter((n) => n.endsWith('.json')).sort()) {
        const r = JSON.parse(readFileSync(join(dir, name), 'utf8'));
        if (r?.schema === SCHEMA) out.push({ ...r, file: name });
    }
    return out;
}

/** True when a run is fit to compare: not truncated, and not the run
 *  after a page that was killed (its own load may be the reload). */
export function comparable(r) {
    return r.frames?.truncated !== true && r.previousRunInterruptedUtc == null;
}

/** The loop run with the highest fpsP50, or null. */
export function bestLoop(runs) {
    let best = null;
    for (const r of runs) {
        if (r.mode !== 'loop' || !comparable(r) || r.frames?.fpsP50 == null) continue;
        if (best === null || r.frames.fpsP50 > best.frames.fpsP50) best = r;
    }
    return best;
}

/** The comparable loop run with the lowest run number, or null: the zoom
 *  jump's tiles are fresh only on a device's first run (later runs find
 *  them in the tile cache). */
export function firstLoop(runs) {
    let first = null;
    for (const r of runs) {
        if (r.mode !== 'loop' || !comparable(r)) continue;
        if (first === null || r.run < first.run) first = r;
    }
    return first;
}

/** Bytes of a memory sample from its best source, or null. */
export function sampleBytes(m) {
    return m?.processRssBytes ?? m?.uaSpecificBytes ?? m?.jsHeapBytes ?? null;
}

/** Soak memory growth from minute 5 to minute 30 in %, with the source
 *  used; null when the soak lacks either minute in the same source.
 *  Example: 400 MB at 5, 420 MB at 30 -> { growthPct: 5, endBytes: 420 MB }. */
export function soakGrowth(soak) {
    // A sample's minute is the elapsed time it was taken at (30.01 for
    // the 30-minute sample), so the nearest within half a minute counts.
    const at = (min) => soak?.memorySamples?.find((m) => Math.abs(m.minute - min) < 0.5) ?? null;
    const five = at(5);
    const thirty = at(30);
    for (const key of ['processRssBytes', 'uaSpecificBytes', 'jsHeapBytes']) {
        const a = five?.[key];
        const b = thirty?.[key];
        if (a > 0 && b != null) return { growthPct: ((b - a) / a) * 100, endBytes: b, source: key };
    }
    return null;
}

const fmt = (v, digits = 0, unit = '') => (v == null ? 'n/m' : `${v.toFixed(digits)}${unit}`);
const mb = (bytes) => (bytes == null ? 'n/m' : `${(bytes / 1048576).toFixed(0)} MB`);
const latency = (s) => {
    if (!s) return 'n/m';
    if (s.p95Failed) return `FAILED (${s.timeouts} timeouts)`;
    return fmt(s.p95Ms, 0, ' ms');
};

/** The cells of one engine + device column, keyed by row label. */
export function column(runs) {
    const history = bestLoop(runs.filter((r) => r.page === 'history'));
    const chartPage = bestLoop(runs.filter((r) => r.page === 'map'));
    // A History run that turned (cameraTurned) is itself the turning row;
    // a north-up one (Leaflet) leaves that to the chart page.
    const historyTurned = history?.cameraTurned === true;
    const turning = historyTurned ? history : chartPage;
    const soak = runs.find((r) => r.mode === 'soak' && comparable(r)) ?? null;
    const ctx = runs.find((r) => r.mode === 'ctxloss' && comparable(r)) ?? null;
    const growth = soakGrowth(soak);
    const cycles = ctx?.contextLoss ?? null;
    // Worst cycle; a cycle whose signal or frame never came is counted
    // apart, not folded into the maximum.
    const worst = (key) => {
        if (ctx?.contextLossApplicable === false) return 'n/a';
        if (!cycles?.length) return 'n/m';
        const seen = cycles.map((c) => c[key]).filter((v) => v != null);
        const missed = cycles.length - seen.length;
        const max = seen.length ? `${Math.max(...seen).toFixed(0)} ms` : 'none';
        return missed === 0 ? max : `${max}, ${missed} of ${cycles.length} never came`;
    };
    const fps = (r) => (r ? `${fmt(r.frames.fpsP50, 1)} / ${fmt(r.frames.fpsP5, 1)}` : 'n/m');
    return {
        'FPS p50 / p5, north-up (History)': history && !historyTurned ? fps(history) : 'n/a (turning)',
        'FPS p50 / p5, turning': fps(turning),
        'Long frames > 100 ms / min': fmt(history?.frames.longOver100PerMinute, 1),
        'Long frames > 100 ms / min, turning': fmt(turning?.frames.longOver100PerMinute, 1),
        'Input-to-photon p95, pan': latency(history?.inputToPhoton?.pan),
        'Input-to-photon p95, pinch': latency(history?.inputToPhoton?.pinch),
        'Alarm evaluation max': fmt(history?.alarmEvalMaxMs, 1, ' ms'),
        'Cold start to first full frame': history?.coldStartMs == null ? 'n/m'
            : `${fmt(history.coldStartMs, 0, ' ms')} (SW ${history.swState})`,
        'Zoom jump, 3 levels (run 1)': fmt(firstLoop(runs.filter((r) => r.page === 'history'))?.zoomJumpFirstFullFrameMs, 0, ' ms'),
        'Soak growth min 5 -> 30': growth ? `${fmt(growth.growthPct, 1, ' %')} (${growth.source})` : 'n/m',
        'Soak memory at min 30': growth ? mb(growth.endBytes) : 'n/m',
        'Context loss, fallback max': worst('fallbackMs'),
        'Context loss, full picture max': worst('fullPictureMs'),
        'Console errors (loop, ctxloss)': `${history?.consoleErrors ?? 'n/m'}, ${ctx?.consoleErrors ?? 'n/m'}`,
        'Build': history ? `${history.build.hash} ${history.build.configuration} ${history.build.runtime}` : 'n/m',
    };
}

/** The markdown table for `results`, columns "<engine> <device>". */
export function table(results) {
    const groups = new Map();
    for (const r of results) {
        const key = `${r.engine} ${r.device}`;
        if (!groups.has(key)) groups.set(key, []);
        groups.get(key).push(r);
    }
    const keys = [...groups.keys()].sort();
    const columns = keys.map((k) => column(groups.get(k)));
    const labels = Object.keys(column([]));
    const lines = [
        `| Row | ${keys.join(' | ')} |`,
        `|---|${keys.map(() => '---').join('|')}|`,
        ...labels.map((label) => `| ${label} | ${columns.map((c) => c[label]).join(' | ')} |`),
    ];
    const left = results.filter((r) => !comparable(r)).map((r) => r.file);
    if (left.length > 0) lines.push('', `Not compared (truncated or after a killed page): ${left.join(', ')}`);
    return lines.join('\n');
}

if (resolve(process.argv[1] ?? '') === fileURLToPath(import.meta.url)) {
    const dir = resolve(process.argv[2] ?? 'docs/bakeoff');
    process.stdout.write(`${table(readResults(dir))}\n`);
}
