// The Crow's Nest points of interest in the sprite atlas (glAtlas.js
// rasterizeSprites): one slate rounded square for all types, a white glyph for
// the type. Advisory points, so no chart colour and no red or amber. The shape
// numbers are SpriteShape's (SpriteAtlas.cs), pinned by RenderPartsTests.

import { circle, paint } from './glMarkSprites.js';

export const SHAPE_CROWS_NEST_MARINA = 115;
export const SHAPE_CROWS_NEST_BOAT_RAMP = 116;
export const SHAPE_CROWS_NEST_ANCHORAGE = 117;
export const SHAPE_CROWS_NEST_HAZARD = 118;
export const SHAPE_CROWS_NEST_BUSINESS = 119;
export const SHAPE_CROWS_NEST_BRIDGE = 120;
export const SHAPE_CROWS_NEST_LOCK = 121;
export const SHAPE_CROWS_NEST_DAM = 122;
export const SHAPE_CROWS_NEST_FERRY = 123;
export const SHAPE_CROWS_NEST_INLET = 124;
export const SHAPE_CROWS_NEST_LOCAL_KNOWLEDGE = 125;
export const SHAPE_CROWS_NEST_AIRPORT = 126;
export const SHAPE_CROWS_NEST_OTHER = 127;

const SLATE = '#475569';
const WHITE = '#fff';

// A rounded square of 21 units in the 24 unit box.
const PLATE = 'M6,1.5 H18 A4.5,4.5 0 0 1 22.5,6 V18 A4.5,4.5 0 0 1 18,22.5 H6 A4.5,4.5 0 0 1 1.5,18 V6 '
    + 'A4.5,4.5 0 0 1 6,1.5 Z';

// Of each glyph the filled paths and the stroked ones with their widths.
const GLYPHS = {
    [SHAPE_CROWS_NEST_MARINA]: {
        fill: ['M12.8,4.5 L18,14 H12.8 Z', 'M11.2,7.5 L7,14 H11.2 Z', 'M4.5,15.5 H19.5 L16.5,19.5 H7.5 Z'],
    },
    [SHAPE_CROWS_NEST_BOAT_RAMP]: {
        fill: ['M5,11.5 L16.5,6.5 L15.5,11 L8,14.5 Z'],
        line: [['M4,19.5 L20,12.5', 2], ['M11,9 L9,4.5', 1.5]],
    },
    [SHAPE_CROWS_NEST_ANCHORAGE]: {
        line: [[circle(12, 6, 2), 1.5], ['M12,8 V19.5 M8.5,10.5 H15.5', 1.8],
            ['M5,13.5 C5.5,18 8.5,19.5 12,19.5 C15.5,19.5 18.5,18 19,13.5', 1.8]],
    },
    [SHAPE_CROWS_NEST_HAZARD]: { line: [['M12,5 L19.5,18 H4.5 Z', 2]] },
    [SHAPE_CROWS_NEST_BUSINESS]: {
        fill: ['M4.5,10 L6.5,4.5 H17.5 L19.5,10 Z'],
        line: [['M6.5,11 V19 H17.5 V11', 1.5], ['M10.5,19 V14 H13.5 V19', 1.5]],
    },
    [SHAPE_CROWS_NEST_BRIDGE]: {
        line: [['M3.5,8 H20.5', 2.5], ['M6,19 C6,9.5 18,9.5 18,19', 2], ['M4.5,9 V19 M19.5,9 V19', 1.5]],
    },
    [SHAPE_CROWS_NEST_LOCK]: {
        line: [['M5,4.5 V19.5 M19,4.5 V19.5', 2], ['M5,15.5 L12,9 L19,15.5', 2.5]],
    },
    [SHAPE_CROWS_NEST_DAM]: {
        fill: ['M5,4.5 H19 V11.5 H5 Z'],
        line: [['M4,15.5 Q6,13.5 8,15.5 T12,15.5 T16,15.5 T20,15.5', 1.5],
            ['M4,19.5 Q6,17.5 8,19.5 T12,19.5 T16,19.5 T20,19.5', 1.5]],
    },
    [SHAPE_CROWS_NEST_FERRY]: {
        fill: ['M4.5,13 L12,11 L19.5,13 L17,19.5 H7 Z'],
        line: [['M7.5,11.5 V8 H16.5 V11.5', 1.5], ['M12,8 V4', 2]],
    },
    [SHAPE_CROWS_NEST_INLET]: {
        fill: ['M3.5,4.5 H7 C10,9 10,15 7,19.5 H3.5 Z', 'M20.5,4.5 H17 C14,9 14,15 17,19.5 H20.5 Z'],
        line: [['M12,19 V6 M10,8.5 L12,6 L14,8.5', 1.5]],
    },
    [SHAPE_CROWS_NEST_LOCAL_KNOWLEDGE]: {
        fill: [circle(12, 6, 2)],
        line: [['M12,10.5 V18.5', 3], ['M9.5,10.5 H12 M9.5,18.5 H14.5', 1.5]],
    },
    [SHAPE_CROWS_NEST_AIRPORT]: {
        fill: ['M12,3.5 C13,3.5 13.3,5 13.3,6 V9.5 L20,13.5 V15.5 L13.3,13.5 V17 L15.5,19 V20.5 L12,19.5 '
            + 'L8.5,20.5 V19 L10.7,17 V13.5 L4,15.5 V13.5 L10.7,9.5 V6 C10.7,5 11,3.5 12,3.5 Z'],
    },
    [SHAPE_CROWS_NEST_OTHER]: { fill: [circle(12, 12, 3.5)] },
};

/** Whether `shape` is a Crow's Nest mark. */
export function isCrowsNestSprite(shape) {
    return shape >= SHAPE_CROWS_NEST_MARINA && shape <= SHAPE_CROWS_NEST_OTHER;
}

/** Draws mark `shape` in its `box` CSS px square centred on the current
 * origin, at the device pixel ratio. */
export function drawCrowsNestSprite(ctx, shape, box, dpr) {
    ctx.scale(dpr, dpr);
    ctx.translate(-box / 2, -box / 2);
    paint(ctx, PLATE, SLATE, WHITE, 1.5);
    const glyph = GLYPHS[shape];
    for (const d of glyph.fill ?? []) paint(ctx, d, WHITE, null, 0);
    for (const [d, width] of glyph.line ?? []) paint(ctx, d, null, WHITE, width);
}
