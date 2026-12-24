// The dev stack's fake radar (docker/fake-radar, FAKE_RADAR=1) on the
// chart, for the radar specs: the chart opened on its scene, the spoke
// sockets, what the stream chip said, and the radar's colours read off the
// canvas. OSM and OpenSeaMap tiles are refused, so the chart is one colour.

import { expect } from './fixtures.js';
import { blockBaseTiles } from './helpers.js';
import { CANVAS_ONLY, installPixelReader, startAt, withoutServerWaypoints } from './chartPixels.js';
import { encodeRadarMessage } from '../docker/fake-radar/spokeEncoder.mjs';
import { FRAME_INTERVAL_MS } from '../docker/fake-radar/radarProvider.mjs';
import { LEGEND, ROTATIONS_PER_MINUTE } from '../docker/fake-radar/syntheticScene.mjs';

/** A spoke stream's URL. */
export const SPOKES = /\/radars\/[^/]+\/spokes/;

/** The radar HUD card, and the chip on it that says how the stream is. */
const PANEL = '.radar-hud-panel';
export const CHIP = `${PANEL} .radar-status-chip`;

/** One canvas screenshot can take 10 s on a loaded machine. */
export const LOOK_TIMEOUT = 30_000;

/** The fake radar's scene centre (docker/docker-compose.dev.yml). */
export const SCENE = { latitude: Number(process.env.FAKE_CENTRE_LAT ?? 43.2), longitude: Number(process.env.FAKE_CENTRE_LON ?? -7.6) };

/** RadarOverlayManager.OverlayOpacity: every overlay draws at it. */
export const OVERLAY_OPACITY = 0.5;

/** The colour (#rrggbb) of the scene's targets and coast. */
export const STRONG_ECHO = LEGEND.pixels.at(-1).color.slice(0, 7);

/** What relaySpokes passes on to the page. */
export const FEED = Object.freeze({
    /** The server's spokes. */
    server: 'server',
    /** One blank spoke for each of the server's frames: the stream is live
     * and paints no echo, so any that show were there before. It lies at
     * the relay's `blankAngle` off the bow, so while the boat turns it wipes
     * or shifts a wedge there, 36 degrees a minute. */
    blank: 'blank',
    /** Nothing. */
    none: 'none',
});
// No range, so the picture keeps its scale; the bearing places it even
// while the boat's heading is unknown.
const blankSpoke = (angle) => Buffer.from(encodeRadarMessage({ spokes: [{ angle, bearing: 0, range: 0, data: [0] }] }));

/**
 * The chart's settings for a radar spec: the view stays on the scene at a
 * zoom that shows it whole, the radar HUD card is up, and what reaches over
 * a target is out of the way: the AtoNs and the vessels' names are off, the
 * course lines a minute long, the shortest there is. Call before openChart.
 */
export async function prepareChart(page) {
    await blockBaseTiles(page);
    await withoutServerWaypoints(page);
    await startAt(page, SCENE, 14);
    await page.addInitScript(() => {
        localStorage.setItem('ona.showRadarHud.v1', 'true');
        localStorage.setItem('ona.atonsVisible.v1', 'false');
        localStorage.setItem('ona.aisLabelsVisible.v1', 'false');
        localStorage.setItem('ona.ownCogVectorMinutes.v1', '1');
        localStorage.setItem('ona.aisCogVectorMinutes.v1', '1');
    });
}

/**
 * Opens the chart and waits for a live stream; then only the canvas shows,
 * so no banner or card lies over the picture (the chip's text still reads).
 */
export async function openChart(page) {
    await page.goto('map');
    await expect(page.locator('[data-ona-map]')).toBeVisible({ timeout: 30_000 });
    await expect(page.locator(CHIP)).toHaveText(/TRANSMIT/i, { timeout: 30_000 });
    await page.addStyleTag({ content: CANVAS_ONLY });
}

/**
 * Sits between the page and the spoke server. Returns { sockets, feed }:
 * every socket the page opened ({ route, server, openedAt, closed ({ at, by
 * ('page' or 'server'), code, reason } of each side that closed it), frames
 * (passed on to the page) }), and the FEED they all carry, which the spec
 * may set.
 * Call before openChart.
 */
export async function relaySpokes(page) {
    const relay = { sockets: [], feed: FEED.server, blankAngle: 0 };
    await page.routeWebSocket(SPOKES, (route) => {
        const socket = { route, server: route.connectToServer(), openedAt: Date.now(), closed: [], frames: 0 };
        relay.sockets.push(socket);
        // A listener takes over the passing on of the close.
        const passOn = (by, from, to) => from.onClose((code, reason) => {
            socket.closed.push({ at: Date.now(), by, code, reason });
            to.close({ code, reason });
        });
        passOn('page', route, socket.server);
        passOn('server', socket.server, route);
        socket.server.onMessage((frame) => {
            if (relay.feed === FEED.none) return;
            socket.frames++;
            route.send(relay.feed === FEED.blank ? blankSpoke(relay.blankAngle) : frame);
        });
    });
    return relay;
}

/** Waits until the page got a whole revolution of `relay`'s spokes from now on: every echo is painted. */
export async function revolution(relay) {
    const revolutionFrames = Math.ceil(60_000 / ROTATIONS_PER_MINUTE / FRAME_INTERVAL_MS) + 1;
    const socket = relay.sockets.at(-1);
    const from = socket.frames;
    await expect.poll(() => socket.frames - from, { message: 'a revolution of spokes', timeout: LOOK_TIMEOUT })
        .toBeGreaterThanOrEqual(revolutionFrames);
}

/**
 * Keeps every text the stream chip shows from now on, however briefly.
 * Returns a function that resolves to them; call after openChart.
 */
export async function recordChip(page) {
    const texts = await page.locator(PANEL).evaluateHandle((panel) => {
        const seen = [];
        const note = () => {
            const text = panel.querySelector('.radar-status-chip')?.textContent.trim() ?? '';
            if (seen.at(-1) !== text) seen.push(text);
        };
        note();
        new MutationObserver(note).observe(panel, { subtree: true, childList: true, characterData: true });
        return seen;
    });
    return () => texts.jsonValue();
}

/** A screenshot of the chart's canvas (base64), the pixel reader ready on the page. */
export async function canvasShot(page) {
    await installPixelReader(page);
    const canvas = page.locator('[data-ona-map] canvas').first();
    return (await canvas.screenshot()).toString('base64');
}

/**
 * The pixels of a canvas shot in one of the radar `colours` (#rrggbb) at
 * the overlay's opacity over the empty chart (the most common colour),
 * within a few levels. The chart's own figures (the boat, labels, HUD
 * cards, the range rings) are none of these.
 */
export async function countRadarPixels(page, shot, colours) {
    return page.evaluate(async ([b64, list, alpha]) => {
        const { decode, background, over } = window.__onaSpecPixels;
        const { d } = await decode(b64);
        const back = background(d);
        const wanted = list.map((hex) => over(hex, back, alpha));
        let n = 0;
        for (let i = 0; i < d.length; i += 4) {
            if (wanted.some((w) => w.every((v, c) => Math.abs(d[i + c] - v) <= 12))) n++;
        }
        return n;
    }, [shot, colours, OVERLAY_OPACITY]);
}

/** countRadarPixels of the canvas now. */
export const radarPixels = async (page, colours) => countRadarPixels(page, await canvasShot(page), colours);
