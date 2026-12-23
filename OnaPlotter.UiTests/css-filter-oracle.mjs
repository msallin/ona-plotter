#!/usr/bin/env node
// Writes the CSS filter oracle the C# ColorChainTests compare the GL
// chart's slot colour chains against: what Chromium's CSS filter
// functions do to a 16-step cube of colours, read back as 8-bit RGB.
//
// The filter runs through the canvas (CanvasRenderingContext2D.filter),
// which takes the same <filter-function> list and filter pipeline as an
// element's `filter`; a canvas reads back exactly what was filtered, where
// a screenshot of an element would add the compositor's own rounding. The
// chains are the GL chart's: the night chain, the chart filter's example
// and its largest boosts, and both together.
//
//   cd OnaPlotter.UiTests && npm install && npm run install:deps   # once
//   node OnaPlotter.UiTests/css-filter-oracle.mjs
//
// Writes OnaPlotter.Tests/fixtures/css-filter/chromium-canvas.json:
//   { browser, step, chains: { name: { filter, rgb } } }
// where `rgb` is base64 of 3 bytes per colour, the colours in r, g, b
// order (b fastest), each 0, step, 2 step, ... 255.

import { chromium } from '@playwright/test';
import { mkdirSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const STEP = 17;
const CHAINS = {
    night: 'brightness(0.35) sepia(1) hue-rotate(-30deg) saturate(3)',
    filter: 'contrast(1.30) saturate(1.10) brightness(0.95)',
    filterNight: 'contrast(1.30) saturate(1.10) brightness(0.95) brightness(0.35) sepia(1) hue-rotate(-30deg) saturate(3)',
    boosted: 'contrast(2.00) saturate(2.00) brightness(1.50)',
    boostedNight: 'contrast(2.00) saturate(2.00) brightness(1.50) brightness(0.35) sepia(1) hue-rotate(-30deg) saturate(3)',
    cut: 'contrast(0.50) saturate(0.50) brightness(0.50)',
};

const out = join(dirname(fileURLToPath(import.meta.url)), '..', 'OnaPlotter.Tests', 'fixtures', 'css-filter', 'chromium-canvas.json');
const browser = await chromium.launch();
try {
    const page = await browser.newPage();
    const chains = await page.evaluate(({ chains, step }) => {
        const steps = [];
        for (let v = 0; v <= 255; v += step) steps.push(v);
        const n = steps.length ** 3;
        const src = document.createElement('canvas');
        src.width = n;
        src.height = 1;
        const image = src.getContext('2d').createImageData(n, 1);
        let i = 0;
        for (const r of steps) for (const g of steps) for (const b of steps) image.data.set([r, g, b, 255], 4 * i++);
        src.getContext('2d').putImageData(image, 0, 0);
        const result = {};
        for (const [name, filter] of Object.entries(chains)) {
            const dst = document.createElement('canvas');
            dst.width = n;
            dst.height = 1;
            const ctx = dst.getContext('2d');
            ctx.filter = filter;
            ctx.drawImage(src, 0, 0);
            const rgba = ctx.getImageData(0, 0, n, 1).data;
            let bin = '';
            for (let p = 0; p < n; p++) bin += String.fromCharCode(rgba[4 * p], rgba[4 * p + 1], rgba[4 * p + 2]);
            result[name] = { filter, rgb: btoa(bin) };
        }
        return result;
    }, { chains: CHAINS, step: STEP });
    mkdirSync(dirname(out), { recursive: true });
    writeFileSync(out, JSON.stringify({ browser: `chromium ${browser.version()}`, step: STEP, chains }, null, 1) + '\n');
    process.stdout.write(`wrote ${out}\n`);
} finally {
    await browser.close();
}
