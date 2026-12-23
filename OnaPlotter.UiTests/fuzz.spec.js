// Fuzz test: a seeded random walk over the chart page. It presses buttons and
// keys, drags, turns the wheel, clicks and right-clicks the chart, starts
// edits and dialogs and answers them, and on Engine A takes the GPU context
// away and gives it back. No step may raise the Blazor error UI or write an
// error to the console, and afterwards the page still draws the own boat on
// the engine it started with.
//
// Reads come from the live server; every write to it is answered here with an
// empty 200, so nothing reaches it. The public server of the harbours and
// marinas is never asked: the spec answers for it.
//
//   FUZZ_SEED=<int>    replays a run (default: the clock)
//   FUZZ_CLICKS=<int>  number of steps

import { test, expect, EXPECTED_ENGINE, SLOW_CLIENT_CORES } from './fixtures.js';
import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import {
    CORS_HEADERS, SK_URL, collectErrors, dismissInitialOverlays, fulfillJson, scene, screenPointOf, seededRandom,
    waitForMapReady,
} from './helpers.js';
import { darkChart } from './editScene.js';
import { MAP_ONLY, loseAndRestoreContext, setCamera } from './glPixels.js';

// Leaflet as a Pi runs it, its lines on a canvas.
test.use({ leafletCores: SLOW_CLIENT_CORES });

const FUZZ_SEED = parseInt(process.env.FUZZ_SEED ?? `${Date.now() & 0x7fffffff}`, 10);
const FUZZ_CLICKS = parseInt(process.env.FUZZ_CLICKS ?? '40', 10);

// The test timeout bounds the worst case per step, so the count can be raised
// without another change: WebKit walks 2-3 times slower than Chromium.
const CLICK_TIMEOUT_MS = 1500;
const SETTLE_MIN_MS = 60;
const SETTLE_JITTER_MS = 100;
const SETUP_BUDGET_MS = 120_000;
const PER_STEP_BUDGET_MS = 2 * CLICK_TIMEOUT_MS + 1000;
const PROGRESS_EVERY = 50;
/** Fewer steps than this share done means the walk was stuck, on a dialog say. */
const LEAST_DONE = 0.6;

const BUTTONS = [
    '.map-controls .ctrl-btn:has-text("Follow")',
    '.map-controls .ctrl-btn:has-text("Free")',
    '.map-controls .ctrl-btn[title*="orientation"]',
    '.map-controls .ctrl-btn:has-text("Fit")',
    '.map-controls .ctrl-btn:has-text("Centre")',
    '.map-controls .ctrl-btn:has-text("Layers")',
    '.map-controls .ctrl-btn:has-text("More")',
    '.map-controls .ctrl-btn:has-text("Add")',
    '.map-controls .ctrl-btn:has-text("Race")',
    '.map-controls .ctrl-btn[title^="Measure distance"]',
    '.ctrl-more-item',
    '.ctx-menu-item',
    '.chart-quick-chip',
    '.chart-item .chart-item-body',
    '.chart-active-chip .chart-reorder-btn',
    '.vessel-row',
    '.section-toggle',
    '.notes-visible-toggle',
    '.hud-top-left .hud-panel',
    '.hud-top-right .hud-panel',
    '.hud-bottom-left .hud-panel',
    '.hud-bottom-right .hud-panel',
    '.route-edit-bar .map-btn',
];
const DIALOG_BUTTONS = '.confirm-dialog button';
/** What ends an edit. */
const EDIT_CANCEL = '.map-btn:text-is("Cancel")';
/** The legend and other cards over the whole chart: a tap beside one closes it. */
const CARD_BACKDROP = '.shortcuts-overlay';
const KEYS = ['f', 'n', 'o', 'd', 'l', '+', '-', 'ArrowLeft', 'ArrowUp', 'Escape', 'Escape'];

/** The steps by how often they come. */
const STEPS = [
    ['press', 10], ['click', 5], ['drag', 5], ['wheel', 3], ['doubleClick', 1], ['menu', 3], ['key', 2], ['wayOut', 4],
    ...(EXPECTED_ENGINE === ENGINE.gl ? [['loseContext', 1]] : []),
];

function pickStep(rng) {
    let at = rng() * STEPS.reduce((sum, [, weight]) => sum + weight, 0);
    return STEPS.find(([, weight]) => (at -= weight) < 0)[0];
}

/** The chart with what it holds, and what lies over it while a menu or panel is
 * open: a tap there closes that. */
const CHART = '[data-ona-map], .panel-backdrop, .map-fab-backdrop, .ctrl-more-backdrop';

/** The first of `places` where {@link CHART} is on top. */
const firstOnChart = (page, places) => page.evaluate(([all, chart]) =>
    all.find(({ x, y }) => document.elementFromPoint(x, y)?.closest(chart)), [places, CHART]);

/** The walk's steps: each does its thing and returns what it did, or null when it couldn't. */
function walker(page, rng) {
    const visited = [];
    const below = n => Math.floor(rng() * n);

    /** A spot of the chart nothing covers: half the time one used before,
     * where an edit's point or a popup may be. */
    async function spot() {
        const { width, height } = page.viewportSize();
        // Enough to find what open panels leave of the chart.
        const places = Array.from({ length: 60 }, () => visited.length > 0 && rng() < 0.5
            ? visited[below(visited.length)] : { x: below(width), y: below(height) });
        const at = await firstOnChart(page, places);
        if (!at) return null;
        visited.push(at);
        if (visited.length > 12) visited.shift();
        return at;
    }

    async function pressOneOf(selector, position) {
        const shown = page.locator(selector).filter({ visible: true });
        const count = await shown.count();
        if (count === 0) return null;
        const which = below(count);
        try {
            await shown.nth(which).click({ timeout: CLICK_TIMEOUT_MS, position });
            return `${selector} #${which}`;
        } catch {
            return null;   // Covered, or gone since: panels render anew on each press.
        }
    }

    const isShown = async selector => await page.locator(selector).filter({ visible: true }).count() > 0;

    /** Closes the card or answers the dialog over the whole chart. */
    async function uncover() {
        if (await isShown(CARD_BACKDROP)) return pressOneOf(CARD_BACKDROP, { x: 5, y: 5 });
        return await isShown(DIALOG_BUTTONS) ? pressOneOf(DIALOG_BUTTONS) : 'nothing open';
    }

    const atSpot = async (act) => {
        const at = await spot();
        return at && `${at.x},${at.y}${await act(at) ?? ''}`;
    };

    return {
        uncover,
        async press() {
            const from = below(BUTTONS.length);
            for (let i = 0; i < BUTTONS.length; i++) {
                const selector = BUTTONS[(from + i) % BUTTONS.length];
                if (await page.locator(selector).filter({ visible: true }).count() > 0) return pressOneOf(selector);
            }
            return null;
        },
        click: () => atSpot(async ({ x, y }) => { await page.mouse.click(x, y); }),
        doubleClick: () => atSpot(async ({ x, y }) => { await page.mouse.dblclick(x, y); }),
        drag: () => atSpot(async ({ x, y }) => {
            const [dx, dy] = [below(400) - 200, below(400) - 200];
            await page.mouse.move(x, y);
            await page.mouse.down();
            await page.mouse.move(x + dx, y + dy, { steps: 1 + below(8) });
            await page.mouse.up();
            visited.push({ x: x + dx, y: y + dy });
            return ` by ${dx},${dy}`;
        }),
        wheel: () => atSpot(async ({ x, y }) => {
            const by = below(1200) - 600;
            await page.mouse.move(x, y);
            await page.mouse.wheel(0, by);
            return ` by ${by}`;
        }),
        menu: () => atSpot(async ({ x, y }) => {
            await page.mouse.click(x, y, { button: 'right' });
            return `, then ${await pressOneOf('.ctx-menu-item')}`;
        }),
        async key() {
            const key = KEYS[below(KEYS.length)];
            await page.keyboard.press(key);
            return key;
        },
        async wayOut() {
            const covered = await isShown(CARD_BACKDROP) || await isShown(DIALOG_BUTTONS);
            // Nothing to leave is no failure to leave it.
            return !covered && await isShown(EDIT_CANCEL) ? pressOneOf(EDIT_CANCEL) : uncover();
        },
        async loseContext() {
            await loseAndRestoreContext(page);
            return 'and back';
        },
    };
}

/** Answers every write to the server here, but the sign-in's. */
async function keepWritesHere(page) {
    await page.route(/\/signalk\/v\d+\/(api|applicationData)\//, route => {
        const method = route.request().method();
        return method === 'GET' || method === 'HEAD' || method === 'OPTIONS'
            ? route.fallback()
            : route.fulfill({ status: 200, contentType: 'application/json', headers: CORS_HEADERS, body: '{}' });
    });
}

/** Answers the chart's question for harbours and marinas with some spread over
 * the area asked for. */
async function serveMarinePois(page) {
    const tags = [{ leisure: 'marina', name: 'Marina' }, { harbour: 'yes' }, { leisure: 'slipway' }];
    await page.route(/overpass-api\.de\//, route => {
        const query = new URLSearchParams(route.request().postData()).get('data');
        const [south, west, north, east] = query.match(/\((-?[\d.]+(?:,-?[\d.]+){3})\)/)[1].split(',').map(Number);
        const elements = Array.from({ length: 12 }, (_, i) => ({
            type: 'node',
            id: i + 1,
            lat: south + (north - south) * (i + 0.5) / 12,
            lon: west + (east - west) * ((i * 5) % 12 + 0.5) / 12,
            tags: tags[i % tags.length],
        }));
        return fulfillJson(route, 200, { elements });
    });
}

/** Waits until the chart shows the own boat: more than the one colour every
 * chart tile has here. */
async function expectBoatDrawn(page, request) {
    await page.addStyleTag({ content: MAP_ONLY });
    await expect.poll(async () => {
        const { self } = await scene(request);
        await setCamera(page, self, 15);
        const { x, y } = await screenPointOf(page, self);
        // Until a frame is drawn there, the boat may still be off the view.
        const { width, height } = page.viewportSize();
        if (x < 0 || y < 0 || x > width || y > height) return 0;
        const png = await page.screenshot({ clip: { x: x - 60, y: y - 60, width: 120, height: 120 } });
        return page.evaluate(async (b64) => {
            const img = new Image();
            img.src = `data:image/png;base64,${b64}`;
            await img.decode();
            const canvas = document.createElement('canvas');
            [canvas.width, canvas.height] = [img.width, img.height];
            const context = canvas.getContext('2d');
            context.drawImage(img, 0, 0);
            const pixels = new Uint32Array(context.getImageData(0, 0, img.width, img.height).data.buffer);
            const counts = new Map();
            for (const p of pixels) counts.set(p, (counts.get(p) ?? 0) + 1);
            return pixels.length - Math.max(...counts.values());
        }, png.toString('base64'));
    }, { message: 'the own boat on the chart after the walk', timeout: 30_000 }).toBeGreaterThan(100);
}

test('a random walk over the chart page', async ({ page, request, browserName }) => {
    test.setTimeout(SETUP_BUDGET_MS + FUZZ_CLICKS * PER_STEP_BUDGET_MS);
    console.log(`[${browserName}] FUZZ_SEED=${FUZZ_SEED} FUZZ_CLICKS=${FUZZ_CLICKS} SK_URL=${SK_URL}`);
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await darkChart(page);
    await keepWritesHere(page);
    await serveMarinePois(page);

    await page.goto('map');
    await waitForMapReady(page);

    const rng = seededRandom(FUZZ_SEED);
    const steps = walker(page, rng);
    const log = [];
    const doneOf = {};
    try {
        for (let i = 0; i < FUZZ_CLICKS; i++) {
            if (i > 0 && i % PROGRESS_EVERY === 0) console.log(`[${browserName}] fuzz ${i}/${FUZZ_CLICKS}`);
            const name = pickStep(rng);
            const did = await steps[name]();
            log.push(`${i} ${name} ${did ?? '- not done'}`);
            doneOf[name] = (doneOf[name] ?? 0) + (did === null ? 0 : 1);
            // What stopped the step may be a dialog over the chart, which would stop the next ones too.
            if (did === null) log.push(`${i} uncover: ${await steps.uncover() ?? 'not done'}`);
            await page.waitForTimeout(SETTLE_MIN_MS + Math.floor(rng() * SETTLE_JITTER_MS));
            await assertBlazorErrorNotVisible();
            expect(errors, `console errors after step ${i}`).toEqual([]);
            // A popup's link leads off the chart.
            if (!new URL(page.url()).pathname.endsWith('/map')) {
                log.push(`${i} left for ${page.url()}`);
                await page.goto('map');
                await waitForMapReady(page);
            }
        }

        console.log(`[${browserName}] steps done: ${JSON.stringify(doneOf)}`);
        const done = Object.values(doneOf).reduce((a, b) => a + b, 0);
        expect(done, `steps done of ${FUZZ_CLICKS}`).toBeGreaterThanOrEqual(LEAST_DONE * FUZZ_CLICKS);

        const chart = page.locator('#mapDiv');
        await expect(chart).toHaveAttribute('data-map-ready', '1');
        await expect(chart).toHaveAttribute('data-map-engine', EXPECTED_ENGINE);
        await dismissInitialOverlays(page);
        await expectBoatDrawn(page, request);
        expect(errors).toEqual([]);
    } catch (e) {
        console.log(`seed ${FUZZ_SEED}, last steps:\n${log.slice(-40).join('\n')}`);
        throw e;
    }
});
