// Fuzz test: clicks a random sequence of buttons on the map page using a
// seeded PRNG and asserts nothing ever triggers the Blazor error UI or
// throws on the page. Set FUZZ_SEED=<int> to reproduce a specific run.
//
// Deliberately does NOT drag-pan the map, start route edit, or activate MOB
// (those mutate server state). Safe to run against a live openplotter.

import { test } from '@playwright/test';
import { collectErrors, waitForMapReady, seededRandom } from './helpers.js';

const FUZZ_SEED = parseInt(process.env.FUZZ_SEED ?? `${Date.now() & 0x7fffffff}`, 10);
// Local-default click budget. CI overrides via FUZZ_CLICKS in ci.yml.
const FUZZ_CLICKS = parseInt(process.env.FUZZ_CLICKS ?? '40', 10);

// The test timeout is derived from the click count so it bounds the
// worst case instead of guessing an average. WebKit runs this walk
// 2-3x slower than Chromium on a CI runner (and slower still while the
// other WebKit specs share the CPU), so a fixed cap sized to Chromium's
// pace times out on WebKit without any app fault.
//   setup:     goto + waitForMapReady (30 s selector wait, ~8 s of
//              overlay polling) with headroom.
//   per click: click actionability timeout + the longest settle wait +
//              locator enumeration and the error-UI check.
const CLICK_TIMEOUT_MS = 2000;
const SETTLE_MIN_MS = 80;
const SETTLE_JITTER_MS = 120;
const SETUP_BUDGET_MS = 60_000;
const PER_CLICK_BUDGET_MS = CLICK_TIMEOUT_MS + SETTLE_MIN_MS + SETTLE_JITTER_MS + 500;
// Logs pace every N clicks so a slow run shows how far it got.
const PROGRESS_EVERY = 50;

// Selectors the fuzzer is allowed to click. Each is considered
// non-destructive: it never mutates server-side resources, never
// engages a flow that requires user input to exit (route-edit,
// polygon draw), and never triggers a safety-critical state change
// (anchor drop, MOB, Stop Navigation). Add-menu items render with
// .ctrl-more-item (same shape as the More overflow), so a single
// .ctrl-more-item entry covers both flyouts.
const SAFE_CLICK_SELECTORS = [
    '.map-controls .ctrl-btn:has-text("Follow")',
    '.map-controls .ctrl-btn:has-text("Free")',
    '.map-controls .ctrl-btn[title*="orientation"]',
    '.map-controls .ctrl-btn:has-text("Fit")',
    '.map-controls .ctrl-btn:has-text("Centre")',
    '.map-controls .ctrl-btn:has-text("Layers")',
    '.map-controls .ctrl-btn:has-text("More")',
    '.map-controls .ctrl-btn:has-text("Add")',   // opens Add flyout
    '.map-controls .ctrl-btn:has-text("Race")',  // race-mode only; 0 candidates skips
    '.ctrl-more-item',                           // More + Add flyout entries
    '.chart-quick-chip',
    '.chart-item .chart-item-body',
    '.chart-active-chip .chart-reorder-btn',
    '.vessel-row',
    '.section-toggle',
    '.notes-visible-toggle',                     // toggles notes layer (idempotent)
    '.hud-top-left .hud-panel',                  // HUD click-to-expand
    '.hud-top-right .hud-panel',
    '.hud-bottom-left .hud-panel',
    '.hud-bottom-right .hud-panel',
];

// Title kept static so Playwright's worker process can re-attach to the
// test between retries. Seed is still deterministic via FUZZ_SEED, logged
// below so a caught failure can be reproduced.
test('fuzz map UI', async ({ page, browserName }) => {
    test.setTimeout(SETUP_BUDGET_MS + FUZZ_CLICKS * PER_CLICK_BUDGET_MS);
    console.log(`[${browserName}] FUZZ_SEED=${FUZZ_SEED} FUZZ_CLICKS=${FUZZ_CLICKS}`);
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    const rng = seededRandom(FUZZ_SEED);

    await page.goto('map');
    await waitForMapReady(page);

    const walkStart = Date.now();
    for (let i = 0; i < FUZZ_CLICKS; i++) {
        if (i > 0 && i % PROGRESS_EVERY === 0) {
            const elapsedS = (Date.now() - walkStart) / 1000;
            console.log(`[${browserName}] fuzz ${i}/${FUZZ_CLICKS} clicks, ${elapsedS.toFixed(1)} s`);
        }
        const selector = SAFE_CLICK_SELECTORS[Math.floor(rng() * SAFE_CLICK_SELECTORS.length)];
        const candidates = await page.locator(selector).all();
        if (candidates.length === 0) continue;
        const target = candidates[Math.floor(rng() * candidates.length)];
        try {
            await target.click({ timeout: CLICK_TIMEOUT_MS, force: false });
        } catch {
            // Element might have disappeared mid-click (common with panels that
            // re-render on toggle). Not a crash; continue.
        }
        await page.waitForTimeout(SETTLE_MIN_MS + Math.floor(rng() * SETTLE_JITTER_MS));
        await assertBlazorErrorNotVisible();
    }

    if (errors.length > 0) {
        throw new Error(
            `Console errors during fuzz (seed ${FUZZ_SEED}):\n` + errors.join('\n'));
    }
});
