// Tests for scripts/bench-table.mjs (the bake-off results table).
// Run with: node --test scripts/__tests__/bench-table.test.mjs

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, writeFileSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import { tmpdir } from 'node:os';
import { readResults, comparable, bestLoop, firstLoop, sampleBytes, soakGrowth, column, table } from '../bench-table.mjs';

const MB = 1048576;

function loop(overrides = {}) {
    return {
        schema: 'ona-bench/1', engine: 'leaflet', device: 'helm-ipad', page: 'history', mode: 'loop', run: 1,
        build: { hash: 'abc1234', configuration: 'Release', runtime: 'aot' }, swState: 'warm',
        frames: { fpsP50: 58, fpsP5: 40, longOver100PerMinute: 0.5, truncated: false },
        inputToPhoton: { pan: { p95Ms: 33, p95Failed: false }, pinch: { p95Ms: null, timeouts: 3, p95Failed: true } },
        alarmEvalMaxMs: 4.2, coldStartMs: 1830, zoomJumpFirstFullFrameMs: 900, consoleErrors: 0,
        memorySamples: [], contextLoss: null, contextLossApplicable: null, previousRunInterruptedUtc: null,
        ...overrides,
    };
}

describe('bestLoop', () => {
    it('picks the loop run with the highest p50, skipping runs not fit to compare', () => {
        const runs = [
            loop({ run: 1, frames: { fpsP50: 58 } }),
            loop({ run: 2, frames: { fpsP50: 60 } }),
            loop({ run: 3, frames: { fpsP50: 61, truncated: true } }),
            loop({ run: 4, frames: { fpsP50: 70 }, previousRunInterruptedUtc: '2026-12-20T10:00:00Z' }),
            loop({ mode: 'soak', frames: { fpsP50: 90 } }),
        ];
        assert.equal(bestLoop(runs).run, 2);
        assert.equal(bestLoop([]), null);
        assert.equal(firstLoop(runs).run, 1, 'the zoom jump is run 1\'s');
        assert.equal(firstLoop([]), null);
        assert.equal(comparable(runs[2]), false);
        assert.equal(comparable(runs[3]), false);
    });
});

describe('memory', () => {
    it('takes the typed process memory first, then page memory, then the JS heap', () => {
        assert.equal(sampleBytes({ processRssBytes: 3, uaSpecificBytes: 2, jsHeapBytes: 1 }), 3);
        assert.equal(sampleBytes({ processRssBytes: null, uaSpecificBytes: 2, jsHeapBytes: 1 }), 2);
        assert.equal(sampleBytes({ jsHeapBytes: 1 }), 1);
        assert.equal(sampleBytes(undefined), null);
    });

    it('soak growth is minute 5 to 30 in one source', () => {
        const soak = { memorySamples: [
            { minute: 1, processRssBytes: 300 * MB },
            { minute: 5, processRssBytes: 400 * MB, jsHeapBytes: 50 * MB },
            { minute: 30.01, processRssBytes: 420 * MB, jsHeapBytes: 80 * MB },
        ] };
        assert.deepEqual(soakGrowth(soak), { growthPct: 5, endBytes: 420 * MB, source: 'processRssBytes' });
        // Without typed process memory: the JS heap, never a mix.
        const heapOnly = { memorySamples: [{ minute: 5, jsHeapBytes: 40 * MB }, { minute: 30, jsHeapBytes: 50 * MB }] };
        assert.equal(soakGrowth(heapOnly).source, 'jsHeapBytes');
        assert.equal(soakGrowth({ memorySamples: [{ minute: 5, jsHeapBytes: 1 }] }), null);
        assert.equal(soakGrowth(null), null);
    });
});

describe('column', () => {
    it('Leaflet: north-up rows from History, turning rows from the chart page', () => {
        const c = column([
            loop({ cameraTurned: false }),
            loop({ page: 'map', frames: { fpsP50: 30, fpsP5: 12, longOver100PerMinute: 4 } }),
            loop({ mode: 'ctxloss', frames: null, contextLossApplicable: false }),
        ]);
        assert.equal(c['FPS p50 / p5, north-up (History)'], '58.0 / 40.0');
        assert.equal(c['FPS p50 / p5, turning'], '30.0 / 12.0');
        assert.equal(c['Long frames > 100 ms / min, turning'], '4.0');
        assert.equal(c['Input-to-photon p95, pan'], '33 ms');
        assert.equal(c['Input-to-photon p95, pinch'], 'FAILED (3 timeouts)');
        assert.equal(c['Cold start to first full frame'], '1830 ms (SW warm)');
        assert.equal(c['Context loss, fallback max'], 'n/a');
        assert.equal(c['Soak growth min 5 -> 30'], 'n/m');
    });

    it('an engine that turns History: its History rows are the turning rows', () => {
        const c = column([loop({ engine: 'gl', cameraTurned: true, frames: { fpsP50: 55, fpsP5: 45, longOver100PerMinute: 0 } })]);
        assert.equal(c['FPS p50 / p5, turning'], '55.0 / 45.0');
        assert.equal(c['FPS p50 / p5, north-up (History)'], 'n/a (turning)');
    });

    it('context loss: the worst cycle, with the cycles that never came back apart', () => {
        const c = column([loop({
            engine: 'gl', mode: 'ctxloss', frames: null, contextLossApplicable: true,
            contextLoss: [{ fallbackMs: 120, fullPictureMs: 900 }, { fallbackMs: 80, fullPictureMs: null }],
        })]);
        assert.equal(c['Context loss, fallback max'], '120 ms');
        assert.equal(c['Context loss, full picture max'], '900 ms, 1 of 2 never came');
    });
});

describe('table', () => {
    it('one column per engine and device, one row per threshold, the left-out runs listed', () => {
        const text = table([
            { ...loop(), file: 'a.json' },
            { ...loop({ engine: 'gl' }), file: 'b.json' },
            { ...loop({ run: 2, frames: { fpsP50: 1, truncated: true } }), file: 'c.json' },
        ]);
        const lines = text.split('\n');
        assert.equal(lines[0], '| Row | gl helm-ipad | leaflet helm-ipad |');
        assert.ok(lines.some((l) => l.startsWith('| Alarm evaluation max | 4.2 ms | 4.2 ms |')));
        assert.equal(lines.at(-1), 'Not compared (truncated or after a killed page): c.json');
    });

    it('reads only ona-bench/1 files from a folder', () => {
        const dir = mkdtempSync(join(tmpdir(), 'bench-table-'));
        try {
            writeFileSync(join(dir, 'leaflet-x.json'), JSON.stringify(loop()));
            writeFileSync(join(dir, 'other.json'), JSON.stringify({ schema: 'something-else' }));
            writeFileSync(join(dir, 'notes.md'), '# not json');
            const results = readResults(dir);
            assert.deepEqual(results.map((r) => r.file), ['leaflet-x.json']);
        } finally {
            rmSync(dir, { recursive: true, force: true });
        }
    });
});
