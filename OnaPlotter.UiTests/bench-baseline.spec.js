// Bake-off bench runs (plan WP-F6b): opens the bench URL of each page and
// mode, waits for the results card and writes its ona-bench/1 JSON under
// docs/bakeoff/ as <engine>-<device>-<date>-<page>-<mode>-r<run>.json,
// the name the card downloads it under (BenchResultFile.StemOf).
//
// The run itself is the app's (BenchRunner); this spec only opens the
// page, keeps its hands off the screen and saves the result, so a desktop
// baseline is the same measurement the helm iPad and the Pi take by hand.
//
// Needs the bench stack and the staged Release bundle (see
// docs/bakeoff/README.md, "Desktop baseline"):
//   BENCH_RUN=1 BASE_URL=http://localhost:3000/signalk-onaplotter/ \
//     SK_URL=http://localhost:3000 SK_USER=admin SK_PASSWORD=admin \
//     npx playwright test bench-baseline.spec.js --project chromium
// Knobs: BENCH_DEVICE (default desktop), BENCH_ENGINE (?mapEngine=,
// default MAP_ENGINE, else none: the persisted engine), BENCH_PAGES (history,map),
// BENCH_MODES (loop,ctxloss; add soak for the 30-minute run), BENCH_RUNS
// (3), BENCH_OUT (docs/bakeoff), BENCH_VIEWPORT (1920x1080).
// Without BENCH_RUN=1 the spec skips, so a plain `npx playwright test`
// stays green.

import { test, expect, MAP_ENGINE } from './fixtures.js';
import { mkdir, writeFile } from 'node:fs/promises';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

// A bench measures the machine as it is.
test.use({ leafletCores: null });

const __dirname = dirname(fileURLToPath(import.meta.url));

const list = (v, fallback) => (v ?? fallback).split(',').map((s) => s.trim()).filter(Boolean);

const DEVICE = process.env.BENCH_DEVICE ?? 'desktop';
// fixtures.js puts MAP_ENGINE on every goto, so a different
// BENCH_ENGINE would be overridden there: refuse the pair.
const ENGINE = process.env.BENCH_ENGINE ?? MAP_ENGINE;
if (MAP_ENGINE && ENGINE !== MAP_ENGINE) {
    throw new Error(`BENCH_ENGINE=${ENGINE} contradicts MAP_ENGINE=${MAP_ENGINE}; set one`);
}
const PAGES = list(process.env.BENCH_PAGES, 'history,map');
const MODES = list(process.env.BENCH_MODES, 'loop,ctxloss');
const RUNS = Number(process.env.BENCH_RUNS ?? 3);
const OUT = resolve(process.env.BENCH_OUT ?? join(__dirname, '..', 'docs', 'bakeoff'));
// The desktop reference renders a 24-inch helm screen's 1920 x 1080 CSS
// px; BENCH_VIEWPORT=WxH for another.
const [VIEW_W, VIEW_H] = (process.env.BENCH_VIEWPORT ?? '1920x1080').split('x').map(Number);

// Longest a run may take, per mode: the measured part plus the first
// frame, the scene, the zoom jump and both input probes (each of the
// latter bounded by the runner's own timeouts).
const RUN_TIMEOUT_MS = { loop: 4 * 60_000, soak: 40 * 60_000, ctxloss: 10 * 60_000 };

/** The bench URL of one run, relative to BASE_URL. */
function benchUrl(page, mode, run, device = DEVICE, engine = ENGINE) {
    const q = new URLSearchParams({ bench: mode, device, run: String(run) });
    if (engine) q.set('mapEngine', engine);
    return `./${page}?${q}`;
}

/** File stem of a result, as BenchResultFile.StemOf names it. */
function stemOf(result) {
    const day = result.startedUtc.slice(0, 10);
    return `${result.engine}-${result.device.replaceAll('.', '-')}-${day}-${result.page}-${result.mode}-r${result.run}`;
}

test.describe('bake-off bench', () => {
    test.skip(process.env.BENCH_RUN !== '1', 'needs the bench stack and a staged bundle (BENCH_RUN=1)');
    test.use({ viewport: { width: VIEW_W, height: VIEW_H } });

    for (const page of PAGES) {
        for (const mode of MODES) {
            for (let run = 1; run <= (mode === 'loop' ? RUNS : 1); run++) {
                test(`${page} ${mode} run ${run}`, async ({ page: tab }) => {
                    test.setTimeout(RUN_TIMEOUT_MS[mode] + 60_000);
                    const errors = [];
                    tab.on('pageerror', (e) => errors.push(e.message));
                    await tab.goto(benchUrl(page, mode, run));
                    const card = tab.locator('.bench-card');
                    await expect(card).toHaveAttribute('data-bench-state', /done|failed/, { timeout: RUN_TIMEOUT_MS[mode] });
                    const state = await card.getAttribute('data-bench-state');
                    if (state === 'failed') throw new Error(`bench run failed: ${await card.locator('.bench-error').innerText()}`);

                    const json = await card.locator('[data-bench-json]').inputValue();
                    const result = JSON.parse(json);
                    expect(result.schema).toBe('ona-bench/1');
                    expect(result.mode).toBe(mode);
                    expect(result.page).toBe(page);
                    await mkdir(OUT, { recursive: true });
                    const file = join(OUT, `${stemOf(result)}.json`);
                    await writeFile(file, json.endsWith('\n') ? json : `${json}\n`);
                    test.info().annotations.push({ type: 'result', description: file });
                    expect(errors, 'uncaught page errors').toEqual([]);
                });
            }
        }
    }
});
