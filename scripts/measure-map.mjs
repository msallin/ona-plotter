#!/usr/bin/env node
// Drives the chart through a fixed tour and prints how long its frames took,
// leg by leg: a pan by one finger, a pinch in and out, one out and in, and a
// turn. A measuring tool, not a test. The fingers are pointer events made in
// the page, one step a frame: every frame measured is one the chart moved in,
// and the chart takes them as the helm's, so tiles that come meanwhile are
// decoded on the budget of a moving chart.
//
// Follow is switched off for the run, as the boat's next fix would take the
// chart back, and on again at its end, also after Ctrl+C. The run fails when
// the chart is not at --view or does not move as asked.
//
// Usage, with the chart page's address:
//   node scripts/measure-map.mjs --url http://localhost:5282/map [--throttle 4]
//   node scripts/measure-map.mjs --cdp http://localhost:9222     # the page open there
//
//   --url URL       the page to open (with --cdp: navigate the open page to it)
//   --cdp URL       drive a browser that runs already, started with
//                   --remote-debugging-port. Reach a boat's over an SSH tunnel;
//                   never open that port to the boat's network.
//   --throttle N    slow the browser's CPU down N times
//   --view LAT,LON,ZOOM   where to start; else where the chart is
//   --chart ID      the server's chart to draw, in a browser of its own; with
//                   --cdp the charts stay as the helm has them
//   --seconds N     how long it pans (20)
//
// Needs `npm install` in OnaPlotter.UiTests, for Playwright's Chromium. A
// headless browser says something about script time and nothing about the
// GPU of a Pi or an iPad.

/* global window, document, requestAnimationFrame, PointerEvent */

import { createRequire } from 'node:module';
import { parseArgs } from 'node:util';
import { DISMISSED_HINTS } from '../OnaPlotter.UiTests/storage-state.js';
import { isEntryPoint } from './cliEntry.mjs';

/** A frame longer than this is one the helm sees. */
const SLOW_MS = 50;

/** Median, p95, longest and the count of slow ones of the gaps between frames, ms. */
export function summarize(gaps) {
    if (gaps.length === 0) throw new Error('no frames were measured');
    const sorted = [...gaps].sort((a, b) => a - b);
    const at = share => sorted[Math.min(sorted.length - 1, Math.ceil(share * sorted.length) - 1)];
    return {
        frames: sorted.length,
        median: at(0.5),
        p95: at(0.95),
        longest: sorted.at(-1),
        slow: sorted.filter(gap => gap > SLOW_MS).length,
    };
}

/** How far apart two cameras' centres are, in CSS px at the zoom of the first.
 *  A camera is [lat, lon, zoom, bearing], as the map's test handle writes it. */
export function movedPx([lat, lon, zoom], [toLat, toLon]) {
    const perPx = 360 / (256 * 2 ** zoom);
    const east = (((toLon - lon) % 360) + 540) % 360 - 180;
    return Math.hypot(east / perPx, (toLat - lat) / (perPx * Math.cos(lat * Math.PI / 180)));
}

const cameraOf = page => page.evaluate(() => {
    const camera = new Float64Array(4);
    window.__onaMap.cameraInto(camera);
    return [...camera];
});

/** Switches Follow off with its button; true when the chart was following, or
 *  was about to again. */
async function stopFollowing(page) {
    const button = page.locator('.map-controls .ctrl-btn[title^="Follow boat"]');
    const state = async () => {
        const classes = await button.getAttribute('class');
        return { on: /\bactive\b/.test(classes), waiting: classes.includes('ctrl-btn-waiting') };
    };
    const before = await state();
    for (let tries = 0, now = before; now.on || now.waiting; now = await state()) {
        if (++tries > 3) throw new Error('Follow does not switch off');
        await button.click();
        await page.waitForTimeout(500);
    }
    return before.on || before.waiting;
}

// Runs in the page: one leg of the tour, one step a frame for `ms`. Gives the
// times between those frames and the camera at each of them.
function leg({ kind, ms, px, apart, ratio }) {
    const map = window.__onaMap;
    const canvas = document.querySelector('[data-ona-map] .ona-gl-canvas');
    const box = canvas.getBoundingClientRect();
    const x = box.x + box.width / 2, y = box.y + box.height / 2;
    const read = () => {
        const camera = new Float64Array(4);
        map.cameraInto(camera);
        return [...camera];
    };
    const [lat, lon, level, bearing] = read();
    const fingers = new Map();
    const send = (type, id, at) => {
        fingers.set(id, at);
        canvas.dispatchEvent(new PointerEvent(type, {
            pointerId: id, pointerType: 'touch', clientX: at, clientY: y,
            buttons: type === 'pointermove' || type === 'pointerdown' ? 1 : 0, bubbles: true, cancelable: true,
        }));
        if (type === 'pointerup' || type === 'pointercancel') fingers.delete(id);
    };
    const pinch = (type, distance) => {
        send(type, 901, x - distance / 2);
        send(type, 902, x + distance / 2);
    };
    // `there` is how far along the way out and back, 0 to 1 and to 0 again.
    const moves = {
        pan: {
            // Past the slop at once, so that no long press comes of it.
            press: () => { send('pointerdown', 901, x); send('pointermove', 901, x - 10); },
            step: (t, there) => send('pointermove', 901, x - 10 - px * there),
        },
        pinch: {
            press: () => pinch('pointerdown', apart),
            step: (t, there) => pinch('pointermove', apart * ratio ** there),
        },
        // No hand turns the chart: it turns with the boat's heading, whose small
        // steps the chart does not count as moving, so this leg decodes on the
        // budget of a still chart.
        turn: {
            press: () => {},
            step: t => map.setCamera(lat, lon, level, bearing + 360 * t),
        },
    };
    const { press, step } = moves[kind];
    return new Promise((resolve, reject) => {
        const gaps = [], cameras = [];
        let start, last;
        const end = (type) => {
            for (const [id, at] of fingers) send(type, id, at);
            if (kind === 'turn') map.endCamera();
        };
        const fail = (error) => {
            clearInterval(watch);
            window.cancelAnimationFrame(next);
            end('pointercancel');
            reject(error);
        };
        // A tab out of sight gets no frames, its timers still run.
        const watch = setInterval(() => {
            if (window.__onaMeasureStop) fail(new Error('interrupted'));
        }, 500);
        let next;
        const frame = (now) => {
            try {
                if (start === undefined) {
                    start = now;
                    press();
                } else {
                    gaps.push(now - last);
                }
                last = now;
                cameras.push(read());
                const t = Math.min(1, (now - start) / ms);
                step(t, 1 - Math.abs(2 * t - 1));
                if (t < 1) {
                    next = requestAnimationFrame(frame);
                    return;
                }
                clearInterval(watch);
                end('pointerup');
                resolve({ gaps, cameras });
            } catch (error) {
                fail(error);
            }
        };
        next = requestAnimationFrame(frame);
    });
}

/** The seconds --seconds asks for; anything a leg would not end after throws. */
export function panSeconds(value) {
    const seconds = Number(value);
    if (!(seconds > 0 && seconds < Infinity)) throw new Error(`--seconds must be a positive number, not ${value}`);
    return seconds;
}

/** The tour's legs: what each asks of the page, and whether the chart did it. */
export function legs(seconds) {
    const px = 50 * seconds;
    const zoomed = way => (cameras, [, , start]) => cameras.some(camera => (camera[2] - start) * way >= 0.5);
    return [
        {
            name: 'pan', ask: { kind: 'pan', ms: seconds * 1000, px },
            // Zoomed far out the world is narrower than the pan: no place is
            // farther than half of it, and half of that shows that it moves.
            moved: (cameras, start) => cameras.some(camera => movedPx(start, camera) >= Math.min(px / 2, 64 * 2 ** start[2])),
        },
        { name: 'zoom in', ask: { kind: 'pinch', ms: 8000, apart: 100, ratio: 4 }, moved: zoomed(1) },
        { name: 'zoom out', ask: { kind: 'pinch', ms: 8000, apart: 400, ratio: 1 / 4 }, moved: zoomed(-1) },
        { name: 'turn', ask: { kind: 'turn', ms: 6000 }, moved: (cameras, start) => cameras.some(camera => Math.abs(camera[3] - start[3]) > 90) },
    ];
}

/** Each leg's name and frame times. */
async function tour(page, seconds) {
    const measured = [];
    for (const { name, ask, moved } of legs(seconds)) {
        const { gaps, cameras } = await page.evaluate(leg, ask);
        if (!moved(cameras, cameras[0])) throw new Error(`the chart did not ${name}`);
        measured.push([name, summarize(gaps)]);
        // For what the lifted fingers start, to end before the next leg.
        await page.waitForTimeout(2000);
    }
    return measured;
}

const playwright = () => createRequire(new URL('../OnaPlotter.UiTests/package.json', import.meta.url))('@playwright/test').chromium;

/** The command line: the tour `argv` asks for, in the browser `chromium()` gives. */
export async function measureMap(argv, chromium) {
    const { values } = parseArgs({
        args: argv,
        options: {
            url: { type: 'string' },
            cdp: { type: 'string' },
            throttle: { type: 'string', default: '1' },
            view: { type: 'string' },
            chart: { type: 'string' },
            seconds: { type: 'string', default: '20' },
        },
    });
    if (!values.url && !values.cdp) throw new Error('usage: measure-map.mjs --url URL | --cdp URL [--throttle N] [--view LAT,LON,ZOOM] [--chart ID] [--seconds N]');

    const seconds = panSeconds(values.seconds);
    const browser = values.cdp ? await chromium().connectOverCDP(values.cdp) : await chromium().launch();
    try {
        const page = values.cdp ? browser.contexts()[0].pages()[0] : await browser.newPage({ viewport: { width: 1280, height: 800 }, ignoreHTTPSErrors: true });
        if (!values.cdp) {
            // The welcome would cover the chart on a browser's first visit.
            await page.addInitScript((hints) => {
                for (const { name, value } of hints) localStorage.setItem(name, value);
            }, DISMISSED_HINTS);
        }
        if (values.chart && !values.cdp) {
            await page.addInitScript((id) => {
                localStorage.setItem('ona.chartsSeeded.v1', 'true');
                for (const key of ['enabledChartIds', 'quickBarChartIds', 'chartOrder']) localStorage.setItem(`ona.${key}.v1`, id);
            }, values.chart);
        }
        if (values.url) await page.goto(values.url);
        await page.waitForFunction(() => window.__onaMap, undefined, { timeout: 120_000 });
        // For the settings to load, Follow among them, and the boat's first fix.
        await page.waitForTimeout(5000);
        const stop = () => void page.evaluate(() => { window.__onaMeasureStop = true; });
        const signals = values.cdp ? ['SIGINT', 'SIGTERM'] : [];
        if (values.cdp) {
            // Ctrl+C would leave the helm's chart in Free: the leg under way
            // ends instead, and the run with it, through what puts Follow back.
            await page.evaluate(() => { delete window.__onaMeasureStop; });
            // Heard until Follow is back: a second Ctrl+C must not cut that short.
            for (const signal of signals) process.on(signal, stop);
        }
        const wasFollowing = await stopFollowing(page);
        try {
            const view = values.view?.split(',').map(Number);
            if (view) await page.evaluate(([a, o, z]) => window.__onaMap.setView(a, o, z), view);
            // For the tiles of the view to come.
            await page.waitForTimeout(5000);
            if (view) {
                const camera = await cameraOf(page);
                if (!(movedPx(camera, view) <= 2 && Math.abs(camera[2] - view[2]) < 0.01)) {
                    throw new Error(`the chart is at ${camera.slice(0, 3)}, not at ${view}`);
                }
            }
            const rate = Number(values.throttle);
            const session = await page.context().newCDPSession(page);
            await session.send('Emulation.setCPUThrottlingRate', { rate });
            let measured;
            try {
                measured = await tour(page, seconds);
            } finally {
                await session.send('Emulation.setCPUThrottlingRate', { rate: 1 });
            }
            console.log(`CPU throttled ${rate}x`);
            for (const [name, { frames, median, p95, longest, slow }] of measured) {
                console.log(`${name.padEnd(8)} ${frames} frames: median ${median.toFixed(1)} ms, p95 ${p95.toFixed(1)} ms, `
                    + `longest ${longest.toFixed(1)} ms, over ${SLOW_MS} ms: ${slow}`);
            }
        } finally {
            if (wasFollowing) await page.locator('.map-controls .ctrl-btn[title^="Follow boat"]').click();
            for (const signal of signals) process.off(signal, stop);
        }
    } finally {
        // A browser that was running already is only let go of.
        await browser.close();
    }
}

if (isEntryPoint(import.meta.url)) await measureMap(process.argv.slice(2), playwright);
