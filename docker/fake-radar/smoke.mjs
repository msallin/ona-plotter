#!/usr/bin/env node
// End-to-end check of a running fake radar through Ona's own radar
// code: reads the radar list, /capabilities and /state the way
// RadarApi does, opens the spoke socket, decodes every frame with
// radarProtobuf.js and paints the spokes with radarPaint.js's
// RadarPainter (on a stub canvas), then reports what was painted.
//
// Usage (dev stack up with FAKE_RADAR=1):
//   node docker/fake-radar/smoke.mjs [--server http://localhost:3000] [--seconds 4]
// Exits non-zero unless frames arrived, decoded, covered a full
// revolution and painted strong echoes.

import { decodeRadarMessage } from '../../OnaPlotter/wwwroot/js/radarProtobuf.js';
import { RadarPainter } from '../../OnaPlotter/wwwroot/js/radarPaint.js';

const RADARS_PATH = '/signalk/v2/api/vessels/self/radars';

function arg(name, fallback) {
    const i = process.argv.indexOf(name);
    return i >= 0 && process.argv[i + 1] ? process.argv[i + 1] : fallback;
}

// The painter draws through a 2D canvas; Node has none. ImageData is
// a plain buffer, which is all the paint loop writes to.
globalThis.document = {
    createElement: () => ({
        getContext: () => ({
            imageSmoothingEnabled: true,
            createImageData: (w, h) => ({ width: w, height: h, data: new Uint8ClampedArray(w * h * 4) }),
            putImageData: () => {},
        }),
    }),
};
globalThis.requestAnimationFrame ??= (fn) => setTimeout(() => fn(performance.now()), 16);
globalThis.cancelAnimationFrame ??= (h) => clearTimeout(h);

async function getJson(url) {
    const res = await fetch(url);
    if (!res.ok) throw new Error(`GET ${url}: HTTP ${res.status}`);
    return res.json();
}

const server = arg('--server', 'http://localhost:3000').replace(/\/+$/, '');
const seconds = Number(arg('--seconds', '4'));
const list = await getJson(`${server}${RADARS_PATH}`);
const radarId = Object.keys(list.radars ?? {})[0];
if (!radarId) throw new Error(`no radar listed at ${server}${RADARS_PATH}`);
const caps = await getJson(`${server}${RADARS_PATH}/${radarId}/capabilities`);
const state = await getJson(`${server}${RADARS_PATH}/${radarId}/state`);
const heading = await fetch(`${server}/signalk/v1/api/vessels/self/navigation/headingTrue/value`)
    .then(r => (r.ok ? r.json() : null));

const painter = new RadarPainter({
    spokesPerRevolution: caps.spokesPerRevolution,
    maxSpokeLength: caps.maxSpokeLength,
    legend: caps.legend,
    clutterFilter: false,
    hasSparseSpokes: caps.hasSparseSpokes,
});

let frames = 0;
let spokes = 0;
let painted = 0;
const angles = new Set();
const ranges = new Set();
const url = `${server.replace(/^http/, 'ws')}${RADARS_PATH}/${encodeURIComponent(radarId)}/spokes`;
const ws = new WebSocket(url);
ws.binaryType = 'arraybuffer';
await new Promise((resolve, reject) => {
    ws.addEventListener('message', (ev) => {
        frames++;
        for (const s of decodeRadarMessage(new Uint8Array(ev.data)).spokes) {
            spokes++;
            angles.add(s.angle);
            ranges.add(s.range);
            if (painter.paintSpoke(s, typeof heading === 'number' ? heading : null, false, 0)) painted++;
        }
    });
    ws.addEventListener('error', () => reject(new Error(`spoke socket ${url} failed`)));
    ws.addEventListener('close', (ev) => reject(new Error(`spoke socket closed early: ${ev.code} ${ev.reason}`)));
    setTimeout(resolve, seconds * 1000);
});
ws.close();

// Count painted pixels by legend byte band (weak / medium / strong).
const legendRgba = new Map(caps.legend.pixels.map((p, i) => [p.color.toLowerCase(), i]));
const px = painter.imageData.data;
const bands = { weak: 0, medium: 0, strong: 0 };
for (let i = 0; i < px.length; i += 4) {
    if (px[i + 3] === 0) continue;
    const hex = '#' + [px[i], px[i + 1], px[i + 2], px[i + 3]].map(v => v.toString(16).padStart(2, '0')).join('');
    const b = legendRgba.get(hex) ?? 0;
    if (b >= caps.legend.strongReturn) bands.strong++;
    else if (b >= caps.legend.mediumReturn) bands.medium++;
    else bands.weak++;
}

const report = {
    radarId, status: state.status, range: state.controls?.range?.value, heading,
    frames, spokes, painted, distinctAngles: angles.size, spokesPerRevolution: caps.spokesPerRevolution,
    ranges: [...ranges], paintedPixels: bands,
};
console.log(JSON.stringify(report, null, 2));
const ok = frames > 0 && painted > 0 && angles.size === caps.spokesPerRevolution && bands.strong > 0;
if (!ok) {
    console.error('FAIL: expected frames that decode, paint, cover a full revolution and show strong echoes');
    process.exit(1);
}
console.log('OK');
