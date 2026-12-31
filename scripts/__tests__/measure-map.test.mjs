// What measure-map.mjs works out from the frames it measured and how far the
// chart moved, and a whole run of it in a browser of the test's. Run via:
//   node --test scripts/__tests__/measure-map.test.mjs

import { describe, it, test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { legs, measureMap, movedPx, panSeconds, summarize } from '../measure-map.mjs';
import { fakeBrowser } from './measureMapBrowser.mjs';

describe('movedPx', () => {
    // At zoom 0 the world is 256 px wide.
    it('counts the pixels east and west', () => {
        assert.equal(movedPx([0, 0, 0], [0, 90]), 64);
        assert.equal(movedPx([0, 0, 1], [0, -90]), 128);
    });

    it('takes the short way across the date line', () => {
        assert.equal(movedPx([0, 135, 0], [0, -135]), 64);
    });

    it('stretches north by the latitude', () => {
        assert.ok(Math.abs(movedPx([60, 0, 0], [61, 0]) - 2 * 256 / 360) < 1e-9);
    });
});

describe('panSeconds', () => {
    it('takes a positive number', () => {
        assert.equal(panSeconds('2.5'), 2.5);
    });

    for (const value of ['0', '-1', 'Infinity', 'ten', '']) {
        it(`refuses "${value}", which no pan would end after`, () => {
            assert.throws(() => panSeconds(value), /--seconds/);
        });
    }
});

describe('the pan', () => {
    const [pan] = legs(20);
    const camera = (lon, zoom) => [0, lon, zoom, 0];
    // At zoom 1 the world is 512 px wide, at zoom 13 far wider than the pan.
    it('is enough with a quarter of the world where the world is narrow', () => {
        assert.ok(pan.moved([camera(90, 1)], camera(0, 1)));
        assert.ok(!pan.moved([camera(89, 1)], camera(0, 1)));
    });

    it('asks for half its way where there is room for it', () => {
        const perPx = 360 / (256 * 2 ** 13);
        assert.ok(pan.moved([camera(501 * perPx, 13)], camera(0, 13)));
        assert.ok(!pan.moved([camera(499 * perPx, 13)], camera(0, 13)));
    });
});

describe('the other legs', () => {
    const [, zoomIn, zoomOut, turn] = legs(20);
    const at = (zoom, bearing) => [[0, 0, zoom, bearing]];
    it('count half a zoom level their way as moved', () => {
        assert.deepEqual([10.5, 10.4, 9.5].map(zoom => zoomIn.moved(at(zoom, 0), [0, 0, 10, 0])), [true, false, false]);
        assert.deepEqual([9.5, 9.6, 10.5].map(zoom => zoomOut.moved(at(zoom, 0), [0, 0, 10, 0])), [true, false, false]);
    });

    it('count more than a quarter turn as moved', () => {
        assert.deepEqual([150, 200].map(bearing => turn.moved(at(10, bearing), [0, 0, 10, 60])), [false, true]);
    });
});

describe('summarize', () => {
    it('tells the median, the p95, the longest and how many were slow', () => {
        const gaps = [120, 50, ...Array.from({ length: 18 }, () => 16)];
        assert.deepEqual(summarize(gaps), { frames: 20, median: 16, p95: 50, longest: 120, slow: 1 });
    });

    it('does not count a frame of 50 ms as slow', () => {
        assert.equal(summarize([50, 50.1]).slow, 1);
    });

    it('takes one frame', () => {
        assert.deepEqual(summarize([60]), { frames: 1, median: 60, p95: 60, longest: 60, slow: 1 });
    });

    it('refuses none', () => {
        assert.throws(() => summarize([]), /no frames/);
    });
});

// --- a whole run -----------------------------------------------------------

/** The lines a run prints. */
function printed(t) {
    const lines = [];
    t.mock.method(console, 'log', line => lines.push(line));
    return lines;
}

const run = (browser, ...argv) => measureMap(['--seconds', '1', ...argv], () => browser.chromium);

test('a run in a browser of its own: the chart as asked, the four legs, Follow off and on again', async (t) => {
    const lines = printed(t);
    // The watch for Ctrl+C looks at every frame, and finds none.
    t.mock.timers.enable({ apis: ['setInterval'] });
    const browser = fakeBrowser(t, { follow: 'on', onFrame: () => t.mock.timers.tick(500) });
    await run(browser, '--url', 'http://boat/map', '--throttle', '4', '--view', '52,4,12', '--chart', 'sea');

    assert.deepEqual(browser.log.filter(entry => !entry.startsWith('wait ')), [
        'launch', 'page 1280x800, any certificate', 'goto http://boat/map', 'follow off', 'view 52,4,12',
        'cpu 4', 'cpu 1', 'follow on', 'close',
    ]);
    for (const key of ['enabledChartIds', 'quickBarChartIds', 'chartOrder']) assert.equal(browser.storage.get(`ona.${key}.v1`), 'sea');
    assert.equal(browser.storage.get('ona.chartsSeeded.v1'), 'true');
    assert.ok(browser.storage.size > 4, 'the welcome and the other hints are dismissed');
    assert.equal(lines[0], 'CPU throttled 4x');
    assert.deepEqual(lines.slice(1).map(line => line.split(/ {2,}| \d+ frames/)[0].trim()), ['pan', 'zoom in', 'zoom out', 'turn']);
    assert.match(lines[1], / 10 frames: median 100\.0 ms, p95 100\.0 ms, longest 100\.0 ms, over 50 ms: 10$/);
    assert.deepEqual(browser.fingers(), [], 'every finger is lifted');
    // Out and back, and once round; the pan's first 10 px stay.
    const [, lon, zoom, bearing] = browser.camera();
    assert.ok(Math.abs(movedPx([52, 4, 12], [52, lon]) - 10) < 0.01, `at ${lon}`);
    assert.deepEqual([zoom.toFixed(6), bearing], ['12.000000', 360]);
});

test('a run in a browser that runs already takes its page as it is', async (t) => {
    const lines = printed(t);
    t.mock.timers.enable({ apis: ['setInterval'] });
    const browser = fakeBrowser(t, { onFrame: () => t.mock.timers.tick(500) });
    // As a run that was interrupted leaves it.
    globalThis.window.__onaMeasureStop = true;
    const listeners = process.listenerCount('SIGINT');
    await measureMap(['--cdp', 'http://pi:9222', '--url', 'http://boat/map', '--chart', 'sea'], () => browser.chromium);

    assert.deepEqual(browser.log.filter(entry => !entry.startsWith('wait ')),
        ['connect http://pi:9222', 'goto http://boat/map', 'cpu 1', 'cpu 1', 'close']);
    assert.match(lines[1], /^pan +200 frames/, 'it pans 20 s unless told otherwise');
    assert.equal(browser.storage.size, 0, 'the charts stay as the helm has them');
    assert.equal(process.listenerCount('SIGINT'), listeners);
});

test('Follow that is about to switch on again counts as on', async (t) => {
    printed(t);
    const browser = fakeBrowser(t, { follow: 'waiting' });
    await run(browser, '--cdp', 'http://pi:9222');
    assert.deepEqual(browser.log.filter(entry => entry.startsWith('follow')), ['follow off', 'follow on']);
    assert.ok(!browser.log.some(entry => entry.startsWith('goto')), 'the page stays where it is');
});

test('Follow that stays on fails the run', async (t) => {
    const browser = fakeBrowser(t, { follow: 'stuck' });
    await assert.rejects(run(browser, '--url', 'http://boat/map'), /Follow does not switch off/);
    assert.equal(browser.log.filter(entry => entry === 'wait 500').length, 3, 'three clicks');
    assert.equal(browser.log.at(-1), 'close');
});

test('a chart that is not at --view fails the run, and Follow comes back', async (t) => {
    const browser = fakeBrowser(t, { follow: 'on', holds: true });
    for (const view of ['50,6,10', '50,5,11']) {
        await assert.rejects(run(browser, '--url', 'http://boat/map', '--view', view), { message: `the chart is at 50,5,10, not at ${view}` });
        assert.deepEqual(browser.log.slice(-2), ['follow on', 'close']);
    }
});

test('a chart that does not move as asked fails the run, with the CPU let go', async (t) => {
    const browser = fakeBrowser(t, { holds: true });
    await assert.rejects(run(browser, '--url', 'http://boat/map', '--throttle', '2'), /the chart did not pan/);
    assert.deepEqual(browser.log.filter(entry => entry.startsWith('cpu')), ['cpu 2', 'cpu 1']);
});

test('a page whose chart goes in the middle of a leg fails it with every finger lifted', async (t) => {
    const browser = fakeBrowser(t, { breaksAtFrame: 3 });
    await assert.rejects(run(browser, '--url', 'http://boat/map'), /the chart is gone/);
    assert.deepEqual(browser.fingers(), []);
});

for (const [what, leg, signal] of [['pan', 'a finger down', 'SIGINT'], ['turn', 'the camera turning', 'SIGTERM']]) {
    test(`${signal} on the helm's browser ends the ${what} and puts Follow back`, async (t) => {
        t.mock.timers.enable({ apis: ['setInterval'] });
        printed(t);
        const browser = fakeBrowser(t, {
            follow: 'on',
            onFrame: () => {
                if (leg === 'a finger down' ? browser.fingers().length === 1 : browser.turning()) {
                    process.emit(signal);
                    t.mock.timers.tick(500);
                }
            },
        });
        await assert.rejects(run(browser, '--cdp', 'http://pi:9222'), /interrupted/);
        // No frame that was asked for goes on with the leg.
        await new Promise(resolve => { setImmediate(resolve); });
        assert.deepEqual(browser.fingers(), []);
        assert.equal(browser.turning(), false);
        assert.deepEqual(browser.log.slice(-2), ['follow on', 'close']);
    });
}

test('CLI: without an address it fails with the usage', () => {
    const script = fileURLToPath(new URL('../measure-map.mjs', import.meta.url));
    const { status, stderr } = spawnSync(process.execPath, [script], { encoding: 'utf8' });
    assert.notEqual(status, 0);
    assert.match(stderr, /usage: measure-map\.mjs --url URL \| --cdp URL/);
});
