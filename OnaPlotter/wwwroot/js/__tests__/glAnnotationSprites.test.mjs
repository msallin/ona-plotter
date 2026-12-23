// Tests for gl/glAnnotationSprites.js: the note pin, the hazard region's
// glyph and the search pin, rasterised into the sprite atlas (glAtlas.js
// rasterizeSprites) on a fake 2D canvas: their geometry, their colours, and
// shadows that stay inside the sprite and never blur a later path.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glAnnotationSprites.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { rasterizeSprites } from '../gl/glAtlas.js';
import { circle } from '../gl/glMarkSprites.js';
import {
    annotationMargin, isAnnotationSprite, SHAPE_NOTE_PIN, SHAPE_REGION_HAZARD, SHAPE_SEARCH_PIN,
} from '../gl/glAnnotationSprites.js';

globalThis.Path2D = class { constructor(d) { this.d = d; } };

const FILL = 0x112233ff;
const STROKE = 0x445566ff;

function fakeCanvasFactory() {
    const canvases = [];
    const create = (w, h) => {
        const ops = [];
        const ctx = new Proxy({ ops }, {
            get(target, prop) {
                if (prop in target) return target[prop];
                if (prop === 'createRadialGradient') {
                    return (...args) => {
                        const gradient = { args, stops: [], addColorStop(at, color) { this.stops.push([at, color]); } };
                        return gradient;
                    };
                }
                return (...args) => ops.push([prop, ...args]);
            },
            set(target, prop, value) { target[prop] = value; ops.push(['set', prop, value]); return true; },
        });
        const canvas = { width: w, height: h, getContext: () => ctx, ctx };
        canvases.push(canvas);
        return canvas;
    };
    return { create, canvases };
}

// One sprite rasterised alone: its rect and the ops that drew it.
function draw(shape, box, dpr = 1) {
    const f = fakeCanvasFactory();
    const r = rasterizeSprites(f.create, 4096, dpr, Float64Array.of(shape, box, 0, FILL, STROKE, 0, 0));
    return { rect: Array.from(r.rects.subarray(0, 4)), ops: f.canvases.at(-1).ctx.ops };
}

// Each path painted, in order: what painted it, its style, the line width of
// a stroke, its data and the shadow in force.
function painted(ops) {
    const state = {};
    const out = [];
    for (const o of ops) {
        if (o[0] === 'set') state[o[1]] = o[2];
        else if (o[0] === 'fill' || o[0] === 'stroke') {
            out.push({
                op: o[0], style: state[o[0] + 'Style'], d: o[1].d, blur: state.shadowBlur ?? 0,
                width: o[0] === 'stroke' ? state.lineWidth : 0,
            });
        }
    }
    return out;
}

test('the three annotation shapes are annotation sprites, and nothing else is', () => {
    for (const s of [SHAPE_NOTE_PIN, SHAPE_REGION_HAZARD, SHAPE_SEARCH_PIN]) assert.ok(isAnnotationSprite(s));
    assert.ok(!isAnnotationSprite(SHAPE_NOTE_PIN - 1));
    assert.ok(!isAnnotationSprite(SHAPE_SEARCH_PIN + 1));
});

test('a sprite has room for its shadow or glow on every side, at the device pixel ratio', () => {
    for (const [shape, box] of [[SHAPE_NOTE_PIN, 28], [SHAPE_REGION_HAZARD, 24], [SHAPE_SEARCH_PIN, 14]]) {
        for (const dpr of [1, 2]) {
            const side = (box + 2 + 2 * annotationMargin(shape)) * dpr;
            assert.deepEqual(draw(shape, box, dpr).rect.slice(2), [side, side], `shape ${shape} at ${dpr}`);
        }
    }
});

test('the note pin is the card and tail of makeNoteIcon in its colours, its tip at the bottom of the box', () => {
    const { ops } = draw(SHAPE_NOTE_PIN, 28);
    const scaled = ops.findIndex((o) => o[0] === 'scale');
    assert.deepEqual(ops.slice(scaled).find((o) => o[0] === 'translate'), ['translate', -11, -14]);
    const p = painted(ops);
    const [shadowed, card, lines, tail, tailEdge] = p;
    assert.equal(p.length, 5);
    // One silhouette throws the shadow, so the tail has none on the card.
    assert.ok(shadowed.blur > 0 && shadowed.d === `${card.d} ${tail.d}`);
    assert.ok(p.slice(1).every((s) => s.blur === 0), 'only the silhouette has a shadow');
    assert.ok(tail.d.includes('11,26'), 'the tail ends on the note');
    assert.equal(tail.style, shadowed.style);
    assert.equal(tailEdge.style, card.style);
    assert.notEqual(shadowed.style, card.style);
    assert.deepEqual([card.width, lines.width, tailEdge.width], [1.2, 1.4, 1.2]);
    assert.equal(lines.d, 'M6,8 H16 M6,12 H16 M6,16 H12');
});

test('a shadow is given in device px, which a canvas does not scale', () => {
    const at = (dpr, prop) => draw(SHAPE_NOTE_PIN, 28, dpr).ops.find((o) => o[0] === 'set' && o[1] === prop)[2];
    for (const prop of ['shadowOffsetY', 'shadowBlur']) assert.equal(at(3, prop), 3 * at(1, prop), prop);
});

test('the hazard glyph is a red disc, whatever colours the slot carries, with a light triangle and mark', () => {
    const { ops } = draw(SHAPE_REGION_HAZARD, 24);
    const p = painted(ops);
    assert.deepEqual([p[0].op, p[0].style, p[0].d], ['fill', 'rgba(220,38,38,0.92)', circle(0, 0, 12)]);
    assert.deepEqual([p[1].op, p[1].d, p[1].width], ['stroke', circle(0, 0, 11), 2]);
    assert.deepEqual(p.slice(2).map((s) => [s.op, s.style]), [['stroke', '#fff7ed'], ['stroke', '#fff7ed'], ['fill', '#fff7ed']]);
    assert.ok(p.slice(1).every((s) => s.blur === 0));
});

test('the search pin is a dot in a halo in a glow that has faded out within its margin', () => {
    const p = painted(draw(SHAPE_SEARCH_PIN, 14).ops);
    assert.deepEqual(p.map((s) => [s.op, s.d, s.width]), [
        ['stroke', circle(0, 0, 11), 8], ['stroke', circle(0, 0, 9), 4], ['fill', circle(0, 0, 7), 0], ['stroke', circle(0, 0, 6), 2],
    ]);
    const glow = p[0].style;
    assert.equal(glow.args.at(-1), 14 / 2 + annotationMargin(SHAPE_SEARCH_PIN));
    assert.deepEqual(glow.stops.at(-1), [1, 'rgba(56,189,248,0)']);
});
