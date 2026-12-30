// AIS targets on the chart: with the dev Signal K stack's fake-data AIS, the
// chart draws a marker in its ship type's colour at every target the server
// reports, draws nothing where no figure can be, and never shows
// #blazor-error-ui. The canvas has no per-target DOM, so the spec reads the
// pixels: it hides the page's chrome over the canvas (HUD cards, the alarm
// banner), takes each target's position from the server and finds drawn
// pixels (the marker, over an empty chart: the built-in charts' tiles are
// refused, so no map shows under the targets) where the target projects.
//
// The fake scene's named targets drift away from the boat for as long as the
// stack runs (docker/fake-data/scene.js), so the spec never assumes where
// they are: it centres the camera on each target in turn, with follow off
// so the camera stays there, and it picks the empty point away from
// everything any target can draw now (emptiestPoint). The CPA alarms and
// the targets' names are off, and the server's AtoNs and own vessel are kept
// off the page: the chart draws nothing else, and
// nothing over a target (the moored one lies by an AtoN, inside the boat's
// circle).
//
//   BASE_URL=http://localhost:5282/ SK_URL=http://localhost:3000 \
//     npx playwright test ais.spec.js --project chromium

import { test, expect, chromiumOnly, SHORT_RUN } from './fixtures.js';
import { waitForMapReady, blockBaseTiles, centreOn, withoutRadar } from './helpers.js';
import { CANVAS_ONLY, drawnAround, emptiestPoint, freshTargets, serverVessels, startAt } from './chartPixels.js';
import { STREAM, relayStream, sceneOnly } from './serverModes.js';

const ZOOM = 12;
// Targets this close to the canvas edge may be drawn half off it.
const EDGE = 16;
// Half the box looked at round a point (CSS px).
const BOX = 10;
// The empty point keeps this far (CSS px) from every point a figure
// covers; figures are sampled every 0.003 degrees or closer, under 12 px
// here.
const CLEAR_PX = 40;
// Looked at one by one, some two seconds each: enough for the dev stack's
// five, a bound on a crowded stack's hundreds.
const MAX_LOOKED_AT = 20;

// The fake scene's ship types (docker/fake-data/scene.js), by AIS code: the
// name a Signal K server gives them and the colour AisPalette draws them in.
const SHIP_TYPES = {
    30: { name: 'Fishing', color: '#d4a850' },
    36: { name: 'Sailing', color: '#e28862' },
    37: { name: 'Pleasure', color: '#f2b785' },
    52: { name: 'Tug', color: '#c0a080' },
    60: { name: 'Passenger ship', color: '#b589b0' },
    70: { name: 'Cargo ship', color: '#7d9b76' },
    80: { name: 'Tanker', color: '#c9a27e' },
};
// Per channel. The markers fill at 0.9, so on the light chart their colour is
// up to 15 off. This keeps the default stack's four types apart, and all but
// Tug and Tanker of a crowded stack's, and none passes for an untyped target.
const COLOR_TOLERANCE = 20;

/**
 * A stream frame with its ship types named, as a server that decodes AIS
 * sends them ({ id, name }): the fake scene sends the bare id, which the app
 * cannot place in its palette.
 */
function withShipTypeNames(frame) {
    if (frame === null || !String(frame).includes('design.aisShipType')) return frame;
    const delta = JSON.parse(String(frame));
    for (const { path, value } of (delta.updates ?? []).flatMap((u) => u.values ?? [])) {
        if (path === 'design.aisShipType' && value) value.name = SHIP_TYPES[value.id]?.name;
    }
    return JSON.stringify(delta);
}

/**
 * A stream frame, or null when it is about an AtoN or the own vessel
 * `selfId`: neither they nor the own vessel's vector then lie over a target.
 */
function withoutAtonsAndSelf(frame, selfId) {
    const { context } = JSON.parse(String(frame));
    return context?.startsWith('atons.') || context === 'vessels.self' || context === `vessels.${selfId}` ? null : frame;
}

const seenAt = (page, canvas, point) => drawnAround(page, canvas, null, [point], ZOOM, BOX, EDGE).then(([seen]) => seen);

test.describe('AIS on the chart', () => {
    test.use({ server: 'live' });

    test('draws a marker in its type colour at every AIS target the server reports', async ({ page, request, browserName }) => {
        chromiumOnly(browserName, SHORT_RUN);
        test.setTimeout(180_000);
        // The built-in OSM and OpenSeaMap charts draw on the chart: their
        // tiles are refused, so the most common colour is the empty chart.
        await blockBaseTiles(page);
        await withoutRadar(page);
        // A transponder's static report, the ship type in it, comes apart
        // from its positions, the next one up to a minute later.
        let start;
        await expect.poll(async () => {
            start = await serverVessels(request);
            return freshTargets(start.targets).filter((t) => t.shipType === undefined).map((t) => t.id);
        }, { timeout: 75_000, message: 'every target has reported its ship type' }).toEqual([]);
        expect(start.self).not.toBeNull();
        await page.routeWebSocket(STREAM, (ws) => relayStream(ws,
            (frame) => withShipTypeNames(sceneOnly(withoutAtonsAndSelf(frame, start.self.id)))));
        await page.addInitScript(() => {
            localStorage.setItem('ona.aisLabelsVisible.v1', 'false');
            // No CPA line, and no Danger name moved away from its target
            // (DangerLabels). AlarmRuleId titles, one per line.
            localStorage.setItem('ona.disabledAlarmRules.v1', 'CPA\nCPA SERVER');
        });
        const fresh = freshTargets(start.targets);
        expect(fresh.length).toBeGreaterThanOrEqual(5);
        await startAt(page, start.self, ZOOM);
        await page.goto('map');
        await waitForMapReady(page);
        const canvas = page.locator('[data-ona-map] canvas');
        await expect(canvas).toBeVisible();

        // Only the canvas shows: the chrome over it would read as drawn.
        await page.addStyleTag({ content: CANVAS_ONLY });

        // Each fresh target the server reports, centred north up: its marker is
        // drawn where it projects, in its type's colour. The targets move at
        // 1 Hz, so its position is read again just before each look (it stays
        // well inside the view meanwhile: 10 m/s is a pixel in 3 s here).
        for (const target of fresh.slice(0, MAX_LOOKED_AT)) {
            const { id, shipType } = target;
            const color = SHIP_TYPES[shipType]?.color;
            expect(color, `a colour in SHIP_TYPES for ${id}, type ${shipType}`).toBeDefined();
            await centreOn(page, target, ZOOM);
            await expect.poll(async () => {
                const t = (await serverVessels(request)).targets.find((v) => v.id === id);
                if (!t) return `${id} gone from the server`;
                const seen = await seenAt(page, canvas, { ...t, color, tolerance: COLOR_TOLERANCE });
                return seen.inside && seen.drawn >= 20 && seen.colored >= 20 ? 'drawn'
                    : `${seen.drawn} px drawn, ${seen.colored} in ${color}, at (${seen.px}, ${seen.py})`;
            }, { timeout: 15_000, message: `AIS marker drawn at ${id}` }).toBe('drawn');
        }

        // And nowhere the server reports nothing: back where the page
        // started, the point of the view farthest from everything the server
        // has to draw now is empty.
        await centreOn(page, start.self, ZOOM);
        const empty = await emptiestPoint(page, request, canvas, ZOOM, EDGE + BOX);
        expect(empty.clear, 'an empty point in the view').toBeGreaterThan(CLEAR_PX);
        const far = await seenAt(page, canvas, empty);
        expect(far.inside).toBe(true);
        expect(far.drawn, `nothing drawn at (${far.px}, ${far.py})`).toBe(0);
    });
});
