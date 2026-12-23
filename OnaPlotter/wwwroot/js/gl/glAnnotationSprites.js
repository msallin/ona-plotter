// Engine A's annotation symbols in the sprite atlas (glAtlas.js
// rasterizeSprites): the note pin of noteLayer.js makeNoteIcon, a hazard
// region's warning glyph (regionLayer.js, .region-hazard-glyph) and the
// place-search pin (.search-pin-dot), drawn with Canvas 2D from the same
// geometry. The shape numbers are SpriteShape's (SpriteAtlas.cs), pinned by
// RenderPartsTests.
//
// The caller has moved the origin to the centre of the sprite's box and
// saved the context; drawAnnotationSprite scales by the device pixel ratio.
// Canvas shadows ignore the transform, so theirs are in device px.

import { circle, paint } from './glMarkSprites.js';

export const SHAPE_NOTE_PIN = 30;
export const SHAPE_REGION_HAZARD = 31;
export const SHAPE_SEARCH_PIN = 32;

const NOTE_CARD = 'M6,2 H16 A4,4 0 0 1 20,6 V16 A4,4 0 0 1 16,20 H6 A4,4 0 0 1 2,16 V6 A4,4 0 0 1 6,2 Z';
const NOTE_TAIL = 'M8,20 Q11,20 11,26 Q11,20 14,20 Z';
const NOTE_LINES = 'M6,8 H16 M6,12 H16 M6,16 H12';
const HAZARD_INK = '#fff7ed';

/** Whether `shape` is an annotation symbol drawn here. */
export function isAnnotationSprite(shape) {
    return shape >= SHAPE_NOTE_PIN && shape <= SHAPE_SEARCH_PIN;
}

/** CSS px the shadow or glow of `shape` reaches past its box on each side. */
export function annotationMargin(shape) {
    return shape === SHAPE_SEARCH_PIN ? 8 : 4;
}

function shadow(ctx, color, offsetY, blur, dpr) {
    ctx.shadowColor = color;
    ctx.shadowOffsetX = 0;
    ctx.shadowOffsetY = offsetY * dpr;
    ctx.shadowBlur = blur * dpr;
}

function noShadow(ctx) {
    ctx.shadowColor = 'transparent';
    ctx.shadowOffsetY = 0;
    ctx.shadowBlur = 0;
}

// The 22 x 28 pin centred in its 28 px box: its tip is at the box's bottom.
function drawNotePin(ctx, fill, stroke, dpr) {
    ctx.translate(-11, -14);
    // The CSS drop-shadow's radius is a standard deviation, a canvas
    // shadowBlur twice one.
    shadow(ctx, 'rgba(0,0,0,0.35)', 1.5, 4, dpr);
    paint(ctx, `${NOTE_CARD} ${NOTE_TAIL}`, fill, null);
    noShadow(ctx);
    ctx.lineJoin = 'round';
    paint(ctx, NOTE_CARD, null, stroke, 1.2);
    ctx.lineCap = 'round';
    paint(ctx, NOTE_LINES, null, 'rgba(255,255,255,0.92)', 1.4);
    ctx.lineCap = 'butt';
    paint(ctx, NOTE_TAIL, fill, stroke, 1.2);
}

function drawRegionHazard(ctx, dpr) {
    shadow(ctx, 'rgba(0,0,0,0.45)', 1, 3, dpr);
    paint(ctx, circle(0, 0, 12), 'rgba(220,38,38,0.92)', null);
    noShadow(ctx);
    paint(ctx, circle(0, 0, 11), null, 'rgba(255,255,255,0.85)', 2);
    // The 16-unit viewBox drawn 14 px wide.
    ctx.scale(14 / 16, 14 / 16);
    ctx.translate(-8, -8);
    ctx.lineJoin = 'round';
    paint(ctx, 'M8,1.8 L14.4,13 L1.6,13 Z', null, HAZARD_INK, 1.8);
    ctx.lineCap = 'round';
    paint(ctx, 'M8,6 V9.5', null, HAZARD_INK, 1.8);
    paint(ctx, circle(8, 11.4, 0.95), HAZARD_INK, null);
}

// A 14 px dot, its 2 px edge within, in a 4 px halo and an 8 px glow.
function drawSearchPin(ctx, stroke) {
    const glow = ctx.createRadialGradient(0, 0, 7, 0, 0, 15);
    // A blurred edge: half its colour at the dot's edge, gone 8 px out.
    glow.addColorStop(0, 'rgba(56,189,248,0.25)');
    glow.addColorStop(0.25, 'rgba(56,189,248,0.15)');
    glow.addColorStop(0.5, 'rgba(56,189,248,0.08)');
    glow.addColorStop(0.75, 'rgba(56,189,248,0.03)');
    glow.addColorStop(1, 'rgba(56,189,248,0)');
    // Both lie outside the dot, as a box shadow does: a ring 8 px wide round
    // r 11, and one 4 px wide round r 9.
    paint(ctx, circle(0, 0, 11), null, glow, 8);
    paint(ctx, circle(0, 0, 9), null, 'rgba(56,189,248,0.18)', 4);
    paint(ctx, circle(0, 0, 7), 'rgba(56,189,248,0.35)', null);
    paint(ctx, circle(0, 0, 6), null, stroke, 2);
}

/**
 * Draws annotation symbol `shape` centred on the current origin at the
 * device pixel ratio. The note pin takes `fill` and `stroke`, the search pin
 * `stroke`; the hazard glyph's colours are fixed.
 */
export function drawAnnotationSprite(ctx, shape, fill, stroke, dpr) {
    ctx.scale(dpr, dpr);
    if (shape === SHAPE_NOTE_PIN) drawNotePin(ctx, fill, stroke, dpr);
    else if (shape === SHAPE_REGION_HAZARD) drawRegionHazard(ctx, dpr);
    else drawSearchPin(ctx, stroke);
}
