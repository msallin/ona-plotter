// Phone HUD layout guard.
//
// The map page with an active route, a long chart name in the quick-chip
// band and a weather provider, from a 384 px phone to a desktop. Checks
// geometry AND computed styles: the compact-tier route-card rules once
// lost the cascade to later base rules without any visible overflow on a
// 412 px phone, so the styles are asserted directly, not only the boxes.
// Every case but the light one renders the dark theme (the report was a
// dark phone), and the test checks the theme actually applied.
//
// What a phone report showed, and what each case pins:
//   - VMG under the next-waypoint chevron, its value outside the card
//     -> every metric inside the card and at least 8 px clear of a
//        chevron; compact styles (wrap, 52 px gutters); 2x2 grid on a
//        narrow map; XTE on every tier.
//   - Corner cards covering a quarter of the chart -> phone HUD type and
//     padding (17.6 px values, 10.4 px labels and units, 6 / 10 px
//     padding); Big HUD keeps its larger sizes; tablet and desktop
//     sizes unchanged.
//   - "Overview, TCL2405, Arc" cut mid-letter -> chips are not flex
//     containers and a long name ends in an ellipsis; Harbor's label is
//     whole; the Collision Alerts quiet chip ellipsizes its headline.
//   - "AW/TW 13.6 kn" with no dial -> the label reads AWS.
//   - "101 °" vs "77°T" -> COG / BRG / HDG read "<n>°T".
//   - "296m S" -> "296" + dimmed "m" + "STBD".
//   - "1019→" -> "→ 1019 hPa".
//
//   - An alarm's place aboard is whole in the banner and in the log,
//     however long its message; the message is not cut for it.
//
// WebKit, the iPad's engine, reads one phone, one tablet and the alarm's
// place; the rest is arithmetic and texts that Chromium pins.
//
// Run with:
//   BASE_URL=http://localhost:5282/ npx playwright test phone-hud.spec.js

import { test, expect, chromiumOnly, SHORT_RUN } from './fixtures.js';
import {
    atEachViewport, blockBaseTiles, controllableStream, CORS_HEADERS, expectWeather, mockActiveRoute, mockWeather,
    waitForMapReady, weatherForecast,
} from './helpers.js';

const LONG_CHART = { id: 'tcl2405', name: 'Overview, TCL2405, Arctic Approaches' };

// Computed sizes per variant. Phone values are fixed rem, so they hold at
// any phone height. The iPad / desktop / Big HUD rows are what those
// tiers render without this batch's phone change and must stay byte for
// byte.
const PHONE = {
    value: '17.6px', primary: '17.6px', label: '10.4px', unit: '10.4px', pad: '6px 10px', wx: '12.8px',
    route: '13.6px', routeLabel: '9.6px', routeUnit: '10.4px', total: '10.4px', totalLabel: '9.6px',
};
const SIZES = {
    phone: PHONE,
    big: {
        value: '35.2px', primary: '54.4px', label: '16px', unit: '12px', pad: '10px 16px', wx: '14.4px',
        route: '17.6px', routeLabel: '16px', routeUnit: '12px', total: '12px', totalLabel: '10.4px',
    },
    ipad: {
        value: '19.2px', primary: '28.8px', label: '10.008px', unit: '12px', pad: '10px 16px', wx: '14.4px',
        route: '17.6px', routeLabel: '11.2px', routeUnit: '12px', total: '12px', totalLabel: '10.4px',
    },
    desktop: {
        value: '19.2px', primary: '28.8px', label: '10.8px', unit: '12px', pad: '5px 8px', wx: '14.4px',
        route: '17.6px', routeLabel: '12px', routeUnit: '12px', total: '12px', totalLabel: '10.4px',
    },
};

// One app start per scene: its cases share the device, the theme and the type size.
// width < 720 or height <= 440 is the compact map tier (app.css).
const SCENES = [
    {
        name: 'phone', touch: true, mobile: true, cases: [
            { name: 'phone-320', width: 320, height: 568, sizes: 'phone', footerWraps: true },
            { name: 'phone-384', width: 384, height: 719, sizes: 'phone', webkit: true },
            { name: 'phone-412', width: 412, height: 915, sizes: 'phone' },
            { name: 'phone-landscape', width: 844, height: 390, sizes: 'phone' },
            // Narrow AND short maps (phones in landscape under 720 px): the
            // route card sits between the bottom corner cards (the Wx card is
            // bottom right), so its room is what those leave, not the map width.
            { name: 'phone-se-landscape', width: 568, height: 320, sizes: 'phone', footerWraps: true },
            { name: 'phone-640-landscape', width: 640, height: 360, sizes: 'phone' },
            { name: 'phone-667-landscape', width: 667, height: 375, sizes: 'phone' },
        ],
    },
    { name: 'light phone', touch: true, mobile: true, theme: 'light', cases: [{ name: 'phone-384-light', width: 384, height: 719, sizes: 'phone' }] },
    { name: 'Big HUD phone', touch: true, mobile: true, big: true, cases: [{ name: 'phone-384-big', width: 384, height: 719, sizes: 'big' }] },
    { name: 'iPad', touch: true, mobile: false, cases: [{ name: 'ipad-landscape', width: 1194, height: 834, sizes: 'ipad', webkit: true }] },
    { name: 'desktop', touch: false, mobile: false, cases: [{ name: 'desktop', width: 1440, height: 900, sizes: 'desktop' }] },
];
const [PHONE_320, PHONE_384] = SCENES[0].cases;

// The page's clock starts at noon, so the mock's time to go to the next
// waypoint ends the same day: an arrival after midnight lets the route card's
// metrics take a second row.
const NOON = new Date(2026, 5, 15, 12);

const isCompact = c => c.width < 720 || c.height <= 440;
const isNarrow = c => c.width < 720;
const themeOf = c => c.theme ?? 'dark';

/** Seeds settings for a case (theme, Big HUD, charts) and opens the map
 * with the mocked route, weather and chart. Returns the function that opens it anew. */
async function openMap(page, c, { extraValues = [], omitPaths = [], orientation = null } = {}) {
    await page.addInitScript(({ theme, big, orientation }) => {
        localStorage.setItem('ona.sidebarCollapsed.v1', 'true');
        localStorage.setItem('ona.serverTrackVisible.v1', 'false');
        // Charts already seeded: first-run seeding would rewrite the
        // quick-bar list before it reads this one.
        localStorage.setItem('ona.chartsSeeded.v1', 'true');
        localStorage.setItem('ona.enabledChartIds.v1', 'osm\nopenseamap');
        localStorage.setItem('ona.quickBarChartIds.v1', 'osm\nopenseamap\ntcl2405');
        localStorage.setItem('ona.theme.v1', theme);
        if (big) localStorage.setItem('ona.bigType.v1', 'true');
        if (orientation) localStorage.setItem('ona.mapOrientation.v1', orientation);
    }, { theme: themeOf(c), big: !!c.big, orientation });
    // Signal K requests outside the REST API (the login) fail, as without a
    // server; mockActiveRoute answers the rest. Routes registered later take
    // precedence.
    await page.route(/\/signalk\//, route => route.abort());
    const { nextDelta } = await mockActiveRoute(page, { extraValues, omitPaths });
    await page.clock.install({ time: NOON });
    await mockWeather(page, { forecast: weatherForecast(36, NOON) });
    await page.route(/\/signalk\/v[12]\/api\/resources\/charts\/?(\?.*)?$/, route => route.fulfill({
        status: 200,
        contentType: 'application/json',
        headers: CORS_HEADERS,
        body: JSON.stringify({
            [LONG_CHART.id]: { identifier: LONG_CHART.id, name: LONG_CHART.name, tilemapUrl: '/charts/tcl2405/{z}/{x}/{y}.png', minzoom: 3, maxzoom: 16 },
        }),
    }));
    const load = () => loadMap(page, c, nextDelta);
    await load();
    return load;
}

async function loadMap(page, c, nextDelta) {
    await page.goto('map');
    await expect(page.locator('.route-panel')).toBeVisible({ timeout: 40_000 });
    await expect(page.locator('.route-info-item', { hasText: 'XTE' })).toBeVisible();
    // The route itself ("passed / total"): the clock's jump in expectWeather
    // would run out the time limit of its request.
    await expect(page.locator('.route-total-row')).toContainText('/', { timeout: 20_000 });
    await expectWeather(page, 'hPa');
    // That jump aged the readings: wait for the mock's next ones, or the
    // "No live" badges widen the cards.
    await nextDelta();
    await expect(page.locator('.hud-stale-badge')).toHaveCount(0);
    // A source's first reading is provisional until the next delta
    // confirms it (NavigationData): wait for the wind number.
    await expect(page.locator('.hud-stack-tr .hud-card .hud-value')).toBeVisible();
    // The chips draw on the chart page's next render after the settings
    // load; opening and closing Layers provides one.
    const layers = page.locator('.map-controls .ctrl-btn', { has: page.locator('.ctrl-lbl', { hasText: 'Layers' }) });
    await layers.click();
    await expect(page.locator('.chart-panel')).toBeVisible();
    await layers.click();
    await expect(page.locator('.chart-panel')).toHaveCount(0);
    await expect(page.locator('.chart-quick-chip', { hasText: 'TCL2405' })).toBeVisible();
    // The theme must really be the one the case names, or the dark and
    // light cases silently collapse into one rendering.
    const light = await page.evaluate(() => document.documentElement.classList.contains('theme-effective-light'));
    expect(light, `${themeOf(c)} theme applied`).toBe(themeOf(c) === 'light');
}

/**
 * No chart overlay overlaps another, card by card (layout-matrix.spec.js
 * checks the stacks, and has no narrow-and-short map): on a short phone
 * the Wx card above HDG can be wider than the room beside the bar, and
 * the route card shares the height with the chip band.
 */
async function expectNoOverlayOverlaps(page) {
    const overlays = await page.evaluate(() => {
        const sel = '.chart-quick-bar, .hud-stack-tl > .hud-card, .hud-stack-tr > .hud-card, .hud-stack-bl > .hud-card, '
            + '.hud-stack-br > .hud-card, .route-panel, .map-controls';
        return [...document.querySelectorAll(sel)].filter(el => el.offsetParent !== null).map(el => {
            const r = el.getBoundingClientRect();
            return { name: el.className.split(' ').slice(0, 3).join('.'), x: r.left, y: r.top, r: r.right, b: r.bottom };
        }).filter(o => o.r > o.x && o.b > o.y);
    });
    for (let a = 0; a < overlays.length; a++) {
        for (let b = a + 1; b < overlays.length; b++) {
            const p = overlays[a], q = overlays[b];
            const hit = p.r > q.x + 0.5 && p.x < q.r - 0.5 && p.b > q.y + 0.5 && p.y < q.b - 0.5;
            expect(hit, `${p.name} clear of ${q.name}`).toBe(false);
        }
    }
}

/** Switches Harbor mode in the More menu, which closes the menu: turned on,
 * the Harbor chip joins the band. Returns the size of the menu's row. */
async function switchHarborMode(page, on) {
    await page.locator('.map-controls .ctrl-btn', { has: page.locator('.ctrl-lbl', { hasText: 'More' }) }).click();
    const item = page.locator('.ctrl-more-item:has(.ctrl-harbor-label)');
    await expect(item).toBeVisible();
    const size = await item.evaluate(el => ({ minHeight: getComputedStyle(el).minHeight, fontSize: getComputedStyle(el).fontSize }));
    await item.click();
    await expect(page.locator('.chart-quick-bar > .harbor-chip')).toBeVisible({ visible: on });
    return size;
}

function routeCardReport(page) {
    return page.evaluate(() => {
        const box = el => { const r = el.getBoundingClientRect(); return { x: r.left, y: r.top, r: r.right, b: r.bottom }; };
        const card = document.querySelector('.route-panel');
        const row = card.querySelector('.route-info-row');
        const items = [...card.querySelectorAll('.route-info-item')].map(it => ({
            label: it.querySelector('.hud-label').textContent.trim(),
            visible: getComputedStyle(it).display !== 'none',
            box: box(it),
            fits: it.scrollWidth <= it.clientWidth + 1,
            valueFont: getComputedStyle(it.querySelector('.hud-value')).fontSize,
        }));
        const total = card.querySelector('.route-total-row');
        return {
            card: box(card),
            compactCard: card.classList.contains('route-panel-compact'),
            row: { wrap: getComputedStyle(row).flexWrap, padLeft: getComputedStyle(row).paddingLeft },
            items,
            footer: [...card.querySelectorAll('.route-total-row > span')].map(s => ({ label: s.innerText.trim(), box: box(s) })),
            chevrons: [...card.querySelectorAll('.route-wp-step-btn')].map(box),
            total: total && { box: box(total), font: getComputedStyle(total).fontSize },
        };
    });
}

/** Computed HUD sizes, keyed like SIZES, to a thousandth of a px: WebKit
 * reads 54.4px as 54.400002px. */
async function hudSizes(page) {
    const sizes = await page.evaluate(() => {
        const cs = sel => { const el = document.querySelector(sel); return el ? getComputedStyle(el) : null; };
        return {
            value: cs('.hud-stack-tr .hud-card .hud-value').fontSize,
            primary: cs('.hud-stack-tl .hud-card .hud-value.hud-primary').fontSize,
            label: cs('.hud-stack-tr .hud-card .hud-label').fontSize,
            unit: cs('.hud-stack-tr .hud-card .hud-unit').fontSize,
            pad: cs('.hud-stack-tl .hud-card').padding,
            wx: cs('.hud-wx-summary').fontSize,
            route: cs('.route-panel .route-value').fontSize,
            routeLabel: cs('.route-panel .route-info-item .hud-label').fontSize,
            routeUnit: cs('.route-panel .route-value .hud-unit').fontSize,
            total: cs('.route-panel .route-total-row').fontSize,
            totalLabel: cs('.route-panel .route-total-label').fontSize,
        };
    });
    for (const k of Object.keys(sizes)) sizes[k] = sizes[k].replace(/[\d.]+/g, n => String(Math.round(n * 1000) / 1000));
    return sizes;
}

/** The checks of every case, on a map opened by openMap. */
async function expectMapReadsRight(page, c) {
    const compact = isCompact(c);

    // --- HUD sizes ------------------------------------------
    expect(await hudSizes(page), `${c.sizes} HUD sizes`).toEqual(SIZES[c.sizes]);

    // --- No chart overlay overlaps another -------------------
    await expectNoOverlayOverlaps(page);

    // --- Route card -----------------------------------------
    const rc = await routeCardReport(page);
    const visible = rc.items.filter(i => i.visible);
    // Metrics and footer items alike stay inside the card and at
    // least 8 px clear of a chevron on their row.
    for (const i of [...visible, ...rc.footer]) {
        expect(i.box.x >= rc.card.x - 0.5 && i.box.r <= rc.card.r + 0.5
            && i.box.y >= rc.card.y - 0.5 && i.box.b <= rc.card.b + 0.5, `${i.label} lies inside the route card`).toBe(true);
        for (const ch of rc.chevrons) {
            const sameRow = i.box.b > ch.y && i.box.y < ch.b;
            if (!sameRow) continue;
            const gap = i.box.x >= ch.r ? i.box.x - ch.r : ch.x - i.box.r;
            expect(gap, `${i.label} at least 8 px clear of the waypoint chevron`).toBeGreaterThanOrEqual(8);
        }
    }
    if (rc.total) {
        expect(rc.total.box.x >= rc.card.x - 0.5 && rc.total.box.r <= rc.card.r + 0.5, 'route total inside the card').toBe(true);
    }
    // Every metric fits its cell (its content would otherwise spill
    // into the next one while the boxes stay apart), and no two
    // metrics or footer items overlap.
    for (const i of visible) expect(i.fits, `${i.label} fits its cell`).toBe(true);
    const boxes = [...visible, ...rc.footer];
    for (let a = 0; a < boxes.length; a++) {
        for (let b = a + 1; b < boxes.length; b++) {
            const p = boxes[a].box, q = boxes[b].box;
            const hit = p.r > q.x + 0.5 && p.x < q.r - 0.5 && p.b > q.y + 0.5 && p.y < q.b - 0.5;
            expect(hit, `${boxes[a].label} clear of ${boxes[b].label}`).toBe(false);
        }
    }
    // The mock's route ETA is on another day ("ETA dd.MM HH:mm"),
    // the longest footer. It stays on one line ("Total" on a compact
    // map) except where the card is narrower than that (a 320 px
    // phone, the room between the corners at 568x320), where it
    // wraps.
    const footerYs = rc.footer.map(f => f.box.y);
    const footerSpread = Math.max(...footerYs) - Math.min(...footerYs);
    expect(rc.footer.at(-1).label, 'overnight ETA').toMatch(/^ETA \d\d\.\d\d \d\d:\d\d$/);
    if (c.footerWraps) expect(footerSpread, 'footer wraps').toBeGreaterThan(8);
    else expect(footerSpread, 'footer on one line').toBeLessThan(4);
    // "Total" on a compact map; Big HUD (the card's full width) and
    // the wide tiers keep "Route total".
    expect(rc.footer[0].label, 'footer label').toBe(compact && !c.big ? 'TOTAL' : 'ROUTE TOTAL');
    const byLabel = Object.fromEntries(rc.items.map(i => [i.label, i]));
    expect(byLabel.XTE?.visible, 'XTE shown').toBe(true);
    if (compact) {
        expect(rc.row.wrap, 'compact row wraps').toBe('wrap');
        expect(rc.row.padLeft, 'compact gutters').toBe(rc.compactCard ? '52px' : '0px');
        expect(byLabel.TTG.visible, 'per-leg TTG hidden').toBe(false);
        expect(byLabel.ETA.visible, 'per-leg ETA hidden').toBe(false);
        if (isNarrow(c)) {
            expect(byLabel.XTE.box.y, 'XTE below DTW').toBeGreaterThan(byLabel.DTW.box.y);
            // Two exact columns where the cells are a grid (narrow,
            // tall maps). On a short map they are flex cells in the
            // corners' room, which follows the Wx card's width: a
            // metric wider than half the row moves its column by that
            // excess, and a tight room stacks them; fit, overlap and
            // chevron clearance (above) are what hold there.
            if (c.height > 440) {
                expect(Math.abs(byLabel.DTW.box.x - byLabel.XTE.box.x), 'DTW over XTE').toBeLessThan(1);
                expect(Math.abs(byLabel.BRG.box.x - byLabel.VMG.box.x), 'BRG over VMG').toBeLessThan(1);
            }
        }
    } else {
        expect(rc.row.wrap, 'wide row stays on one line').toBe('nowrap');
        expect(rc.row.padLeft, 'wide gutters').toBe(rc.compactCard ? '56px' : '0px');
        expect(visible.length, 'six metrics').toBe(6);
        for (const i of visible) expect(Math.abs(i.box.y - visible[0].box.y), `${i.label} on the metric row`).toBeLessThan(1);
    }
    for (const i of visible) expect(i.valueFont, `${i.label} value size`).toBe(SIZES[c.sizes].route);

    // --- XTE: magnitude, dimmed unit and side ---------------
    const xte = page.locator('.route-info-item', { hasText: 'XTE' }).locator('.hud-value');
    await expect(xte).toHaveClass(/xte-danger/);
    expect(await xte.locator('.hud-unit').allInnerTexts()).toEqual(['m', 'STBD']);

    // --- Bearings: "<n>°" then the dimmed reference ---------
    const squash = s => s.replace(/\s+/g, '');
    const cog = page.locator('.hud-stack-tl .hud-card .hud-value:not(.hud-primary)').first();
    const hdg = page.locator('.hud-stack-br .hud-card:has(.compass-dial) > .hud-value');
    const brg = page.locator('.route-info-item', { hasText: 'BRG' }).locator('.hud-value');
    for (const [name, loc, deg] of [['COG', cog, 101], ['HDG', hdg, 77], ['BRG', brg, 101]]) {
        expect(squash(await loc.innerText()), `${name} reads ${deg}°T`).toBe(`${deg}°T`);
        await expect(loc.locator('.hud-unit'), `${name} reference dimmed`).toHaveText('T');
        // DirectionValue's T / M takes the tier's unit size like
        // every other unit ("kn", "m") on its card.
        const unitSize = await loc.locator('.hud-unit').evaluate(el => getComputedStyle(el).fontSize);
        expect(unitSize, `${name} reference size`).toBe(SIZES[c.sizes][name === 'BRG' ? 'routeUnit' : 'unit']);
    }

    // --- Wind label -----------------------------------------
    expect((await page.locator('.hud-stack-tr .hud-label').innerText()).trim(), 'wind label')
        .toBe(compact ? 'AWS' : 'AW/TW');

    // --- Weather summary ------------------------------------
    expect((await page.locator('.hud-wx-summary').innerText()).trim(), 'weather summary')
        .toMatch(/^\d+\u00a0kn\u00a0\d+°T(\u00a0g\d+)?\u00a0· ([↗↘→]\u00a0)?\d+\u00a0hPa$/);
    // On a short phone the summary wraps after the "·": the dot
    // trails the wind's line and the pressure's line starts with
    // its tendency arrow.
    if (compact && isNarrow(c)) {
        const lines = await page.locator('.hud-wx-summary').evaluate(el => {
            const text = el.firstChild;
            const top = i => { const r = document.createRange(); r.setStart(text, i); r.setEnd(text, i + 1); return r.getBoundingClientRect().top; };
            const s = text.textContent;
            return { first: top(0), dot: top(s.indexOf('·')), arrow: top(s.search(/[↗↘→]/)) };
        });
        if (c.height <= 440) {
            expect(Math.abs(lines.dot - lines.first), '"·" ends the wind line').toBeLessThan(2);
            expect(lines.arrow, 'tendency arrow starts the next line').toBeGreaterThan(lines.dot + 4);
        } else {
            expect(Math.abs(lines.arrow - lines.first), 'one-line summary').toBeLessThan(2);
        }
    }

    // --- Chips ----------------------------------------------
    const moreSize = compact ? await switchHarborMode(page, true) : null;
    if (moreSize) {
        // Big HUD keeps its own larger rows (a state tier).
        expect(moreSize.minHeight, 'compact More row height').toBe(c.big ? '52px' : '48px');
        expect(moreSize.fontSize, 'compact More row type').toBe('16px');
    }
    const chips = await page.evaluate(() => [...document.querySelectorAll('.chart-quick-bar > *')].map(el => ({
        cls: el.className,
        text: el.textContent.trim(),
        display: getComputedStyle(el).display,
        textOverflow: getComputedStyle(el).textOverflow,
        font: getComputedStyle(el).fontSize,
        padding: getComputedStyle(el).padding,
        overflows: el.scrollWidth > el.clientWidth + 1,
        height: el.getBoundingClientRect().height,
        spans: [...el.querySelectorAll(':scope > span')].map(s => ({
            text: s.textContent.trim(), shown: getComputedStyle(s).display !== 'none',
            whole: s.scrollWidth <= s.clientWidth + 1, textOverflow: getComputedStyle(s).textOverflow,
        })),
    })));
    for (const ch of chips.filter(x => x.cls.includes('chart-quick-chip'))) {
        expect(['flex', 'inline-flex'].includes(ch.display), `${ch.text} chip is not a flex container`).toBe(false);
    }
    const long = chips.find(x => x.text === LONG_CHART.name);
    expect(long, 'long chart chip rendered').toBeTruthy();
    // The chip band caps chips on a narrow map; a short, wide one
    // (phone landscape) keeps the wrapping band of wide maps.
    if (isNarrow(c)) {
        expect(long.overflows && long.textOverflow === 'ellipsis', 'long chart name ends in an ellipsis').toBe(true);
    } else {
        expect(long.overflows, 'long chart name whole on a wide map').toBe(false);
    }
    if (compact) {
        const harbor = chips.find(x => x.cls.split(' ').includes('harbor-chip') && !x.cls.includes('collision-quiet-chip'));
        expect(harbor.spans[0].whole, 'HARBOR label whole').toBe(true);
        for (const s of harbor.spans.filter(s => s.shown && !s.whole)) {
            expect(s.textOverflow, `${s.text} ends in an ellipsis`).toBe('ellipsis');
        }
    }
    if (c.touch) {
        for (const ch of chips) expect(ch.height, `${ch.text} chip 44 px tall`).toBeGreaterThanOrEqual(44);
    }
    // Chips scale down with the phone HUD type; Big type keeps its
    // own (chart chips 0.92rem, the Harbor chip the coarse 0.8rem).
    if (compact) {
        for (const ch of chips) {
            const harborFrame = ch.cls.split(' ').includes('harbor-chip');
            const [font, padding] = !c.big ? ['12px', '10px']
                : harborFrame ? ['12.8px', '10px 14px'] : ['14.72px', '6px 14px'];
            expect(ch.font, `${ch.text} chip type`).toBe(font);
            expect(ch.padding, `${ch.text} chip padding`).toBe(padding);
        }
    }

    await page.screenshot({ path: test.info().outputPath(`${c.name}.png`) });
    if (compact) await switchHarborMode(page, false);
}

/**
 * The long chart sits in the quick bar but is not enabled ("hidden, tap
 * to show"). Restoring the enabled charts at page load must not rewrite
 * the persisted quick-bar list to the enabled charts alone, or that chip
 * vanishes on the next load.
 */
async function expectHiddenChartInQuickBar(page) {
    await expect(page.locator('.chart-quick-chip', { hasText: 'TCL2405' })).toHaveAttribute('aria-pressed', 'false');
    const stored = await page.evaluate(() => localStorage.getItem('ona.quickBarChartIds.v1'));
    expect(stored.split('\n').sort()).toEqual(['openseamap', 'osm', 'tcl2405']);
}

for (const { name, cases, ...device } of SCENES) {
    test.describe(`phone HUD [${name}]`, () => {
        const [{ width, height }] = cases;
        test.use({ viewport: { width, height }, hasTouch: device.touch, isMobile: device.mobile, colorScheme: themeOf(device) });

        test('route card, sizes, chips, wind, bearings, XTE and weather read right', async ({ page, browserName }) => {
            const read = browserName === 'webkit' ? cases.filter(c => c.webkit) : cases;
            test.skip(read.length === 0, `Chromium only: ${SHORT_RUN}`);
            const reopen = await openMap(page, device);
            await atEachViewport(page, read, c => expectMapReadsRight(page, { ...device, ...c }), reopen);
            await expectHiddenChartInQuickBar(page);
        });
    });
}

// The Collision Alerts quiet chip on a 320 px phone, driven through the
// plugin's paused flag. The headline ellipsizes inside its cap and the
// "CPA alarm is active" detail is left to the title; with this plotter's
// CPA alarm then switched off in Settings, no alarm judges any boat, so
// both lines show whole and the chip grows (the band scrolls).
test.describe('Collision Alerts quiet chip [phone-320]', () => {
    test.use({ viewport: { width: PHONE_320.width, height: PHONE_320.height }, hasTouch: true, isMobile: true, colorScheme: 'dark' });
    const paused = [{ path: 'navigation.collisionAlerts.paused', value: 1 }];
    const chipReport = page => page.locator('.chart-quick-bar > .collision-quiet-chip').evaluate(el => ({
        cls: el.className,
        font: getComputedStyle(el).fontSize,
        padding: getComputedStyle(el).padding,
        height: el.getBoundingClientRect().height,
        spans: [...el.querySelectorAll(':scope > span')].map(s => ({
            cls: s.className, shown: getComputedStyle(s).display !== 'none',
            overflows: s.scrollWidth > s.clientWidth + 1, textOverflow: getComputedStyle(s).textOverflow,
        })),
    }));

    test('headline ellipsizes; with the local CPA alarm off both lines show whole', async ({ page, browserName }) => {
        chromiumOnly(browserName, SHORT_RUN);
        await openMap(page, PHONE_320, { extraValues: paused });
        const quiet = page.locator('.chart-quick-bar > .collision-quiet-chip');
        await expect(quiet).toBeVisible();
        let chip = await chipReport(page);
        const [headline, detail] = chip.spans;
        expect(headline.cls).toContain('collision-quiet-headline');
        expect(headline.overflows && headline.textOverflow === 'ellipsis', 'headline ends in an ellipsis').toBe(true);
        expect(detail.shown, 'detail left to the title').toBe(false);
        // Same frame and size as the Harbor and chart chips.
        expect([chip.font, chip.padding], 'quiet chip type and padding').toEqual(['12px', '10px']);
        expect(chip.height, 'quiet chip 44 px tall').toBeGreaterThanOrEqual(44);

        await page.evaluate(() => window.Blazor.navigateTo('settings'));
        await page.locator('#alarm-rule-toggle-CPA').uncheck();
        await page.evaluate(() => window.Blazor.navigateTo('map'));
        await expect(quiet).toHaveClass(/\bcollision-quiet-cpa-off\b/);
        chip = await chipReport(page);
        for (const s of chip.spans) {
            expect(s.shown, `${s.cls} shown`).toBe(true);
            expect(s.overflows, `${s.cls} whole`).toBe(false);
        }
    });
});

// Head-up without a true heading shows north up and says so with the
// rotation fallback chip, which wears the Harbor chip's frame: on a
// 384 px phone its "North up" label stays whole, the detail may
// ellipsize, and it takes the compact chip size in a 44 px box.
test.describe('rotation fallback chip [phone-384]', () => {
    test.use({ viewport: { width: PHONE_384.width, height: PHONE_384.height }, hasTouch: true, isMobile: true, colorScheme: 'dark' });

    test('label whole, compact chip size, 44 px box', async ({ page, browserName }) => {
        chromiumOnly(browserName, SHORT_RUN);
        await openMap(page, PHONE_384, { orientation: 'head', omitPaths: ['navigation.headingTrue'] });
        const chip = page.locator('.chart-quick-bar > .rotation-fallback-chip');
        await expect(chip).toBeVisible();
        const r = await chip.evaluate(el => {
            const label = el.querySelector(':scope > .harbor-chip-label');
            const detail = el.querySelector(':scope > .harbor-chip-detail');
            const cs = getComputedStyle(el);
            return {
                labelWhole: label.scrollWidth <= label.clientWidth + 1,
                detailWhole: detail.scrollWidth <= detail.clientWidth + 1,
                detailOverflow: getComputedStyle(detail).textOverflow,
                font: cs.fontSize, padding: cs.padding, height: el.getBoundingClientRect().height,
            };
        });
        expect(r.labelWhole, 'NORTH UP whole').toBe(true);
        if (!r.detailWhole) expect(r.detailOverflow, 'detail ends in an ellipsis').toBe('ellipsis');
        expect([r.font, r.padding], 'compact chip type and padding').toEqual(['12px', '10px']);
        expect(r.height, 'chip 44 px tall').toBeGreaterThanOrEqual(44);
        await expectNoOverlayOverlaps(page);
    });
});

// A phone's banner is the only one it shows, and the place tells which of
// several like sensors gave the alarm.
test.describe('where aboard an alarm comes from', () => {
    const phones = SCENES[0].cases;
    test.use({ viewport: { width: PHONE_320.width, height: PHONE_320.height }, hasTouch: true, isMobile: true, colorScheme: 'dark' });

    const LONG = 'High water in the bilge, the pump has been running for more than ten minutes without getting the level down';
    const PLACE = 'Port engine compartment';

    /** The text as laid out, and how much of it the box or the screen cuts. */
    const layoutOf = box => box.evaluate(el => {
        const outer = el.getBoundingClientRect();
        const range = document.createRange();
        range.selectNodeContents(el);
        const lines = [...range.getClientRects()];
        const place = el.querySelector('.alarm-place').getBoundingClientRect();
        const within = r => r.left >= outer.left - 1 && r.right <= outer.right + 1
            && r.top >= outer.top - 1 && r.bottom <= outer.bottom + 1
            && r.left >= 0 && r.right <= innerWidth && r.top >= 0 && r.bottom <= innerHeight;
        const lineHeight = Math.min(...lines.map(r => r.height));
        return { whole: lines.every(within), placeOnOneLine: place.height < 1.9 * lineHeight };
    });

    test('is whole after a long message, in the banner and in the log', async ({ page }) => {
        await blockBaseTiles(page);
        await controllableStream(page, [{
            path: 'notifications.electrical.bilge',
            value: { state: 'alarm', method: ['visual', 'sound'], message: LONG, location: PLACE },
        }]);
        await page.goto('map');
        await waitForMapReady(page);
        const banner = page.locator('.alarm-banner .alarm-body');
        await expect(banner).toContainText(`${LONG} · ${PLACE}`, { timeout: 30_000 });

        // All of it is the name of what a hold dismisses.
        await expect(banner).toHaveAccessibleName(`BILGE ${LONG} · ${PLACE} hold to dismiss`);

        await atEachViewport(page, phones, async () => {
            expect(await layoutOf(banner), 'banner').toEqual({ whole: true, placeOnOneLine: true });
            await page.locator('.alarm-log-btn').click();
            const row = page.locator('.alarm-log-active .alarm-log-msg');
            await expect(row).toHaveText(`${LONG} · ${PLACE}`);
            // Not in motion any more.
            await page.locator('.alarm-log-panel').evaluate(el => Promise.all(el.getAnimations().map(a => a.finished)));
            expect(await layoutOf(row), 'log').toEqual({ whole: true, placeOnOneLine: true });
            await page.locator('.alarm-log-close').click();
        });
    });
});
