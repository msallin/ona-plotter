#!/usr/bin/env node
// End-to-end check of a running fake radar: reads the radar list,
// /capabilities and /state the way RadarApi does, opens the spoke
// socket, decodes every frame and reports the echoes by strength.
//
// Usage (dev stack up with FAKE_RADAR=1):
//   node docker/fake-radar/smoke.mjs [--server http://localhost:3000] [--seconds 4]
// Exits non-zero unless frames arrived, decoded, covered a full
// revolution and carried strong echoes.

import { decodeRadarMessage } from './spokeDecoder.mjs';

const RADARS_PATH = '/signalk/v2/api/vessels/self/radars';

function arg(name, fallback) {
    const i = process.argv.indexOf(name);
    return i >= 0 && process.argv[i + 1] ? process.argv[i + 1] : fallback;
}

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

let frames = 0;
let spokes = 0;
// Echo cells by legend byte band.
const echoes = { weak: 0, medium: 0, strong: 0 };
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
            for (const b of s.data) {
                if (b >= caps.legend.strongReturn) echoes.strong++;
                else if (b >= caps.legend.mediumReturn) echoes.medium++;
                else if (b > 0) echoes.weak++;
            }
        }
    });
    ws.addEventListener('error', () => reject(new Error(`spoke socket ${url} failed`)));
    ws.addEventListener('close', (ev) => reject(new Error(`spoke socket closed early: ${ev.code} ${ev.reason}`)));
    setTimeout(resolve, seconds * 1000);
});
ws.close();

const report = {
    radarId, status: state.status, range: state.controls?.range?.value,
    frames, spokes, distinctAngles: angles.size, spokesPerRevolution: caps.spokesPerRevolution,
    ranges: [...ranges], echoes,
};
console.log(JSON.stringify(report, null, 2));
const ok = frames > 0 && angles.size === caps.spokesPerRevolution && echoes.strong > 0;
if (!ok) {
    console.error('FAIL: expected frames that decode, cover a full revolution and carry strong echoes');
    process.exit(1);
}
console.log('OK');
