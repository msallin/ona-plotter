// The wind barbs and current arrows in the sprite atlas (glAtlas.js
// rasterizeSprites), drawn with Canvas 2D. The shape numbers are SpriteShape's
// (SpriteAtlas.cs) and STAFF_FOOT is WindBarbs.FootPx, pinned by
// RenderPartsTests.
//
// The caller has moved the origin to the centre of the sprite's box and
// saved the context; drawFlowSprite scales by the device pixel ratio.

import { circle, paint } from './glMarkSprites.js';

export const SHAPE_WIND_BARB_0 = 35;
export const SHAPE_WIND_BARB_100 = 55;
export const SHAPE_CURRENT_ARROW = 56;
export const SHAPE_CURRENT_SLACK = 57;

// The staff in its 40 px box, from its foot (the position) up to its top.
export const STAFF_FOOT = 18;
const STAFF_TOP = -13;
// A whole feather: how far out and how far up. A half one is half of it.
const FEATHER_X = 11;
const FEATHER_Y = 4.5;
// Between two feathers, and what a pennant takes of the staff.
const FEATHER_STEP = 4.5;
const PENNANT_STEP = 7;
const INK_PX = 1.7;
const HALO_PX = 4.2;

// The arrow in its 34 px box, up: the water goes to its tip. Its layer draws
// it down to half the size, so nothing of it is thin.
const CURRENT_ARROW = 'M0,-15 L7,-3.5 L2.4,-5.5 V14.5 H-2.4 V-5.5 L-7,-3.5 Z';
const CURRENT_HALO_PX = 3.4;

/** Whether `shape` is drawn here. */
export function isFlowSprite(shape) {
    return shape >= SHAPE_WIND_BARB_0 && shape <= SHAPE_CURRENT_SLACK;
}

/**
 * Draws a flow's sprite centred on the current origin at the device pixel
 * ratio, in `ink` over a wider `halo`.
 */
export function drawFlowSprite(ctx, shape, ink, halo, dpr) {
    ctx.scale(dpr, dpr);
    ctx.lineJoin = 'round';
    ctx.lineCap = 'round';
    if (shape >= SHAPE_CURRENT_ARROW) drawCurrent(ctx, shape === SHAPE_CURRENT_SLACK ? circle(0, 0, 2.2) : CURRENT_ARROW, ink, halo);
    else drawWindBarb(ctx, shape - SHAPE_WIND_BARB_0, ink, halo);
}

function drawCurrent(ctx, path, ink, halo) {
    paint(ctx, path, null, halo, CURRENT_HALO_PX);
    paint(ctx, path, ink, null);
}

/**
 * The paths of a barb of `fives` times 5 kn, from the top of the staff down:
 * the pennants (50 kn, filled), then the staff with its whole feathers (10 kn)
 * and a half one (5 kn). A lone half feather sits a step below the top, so
 * that it is not taken for a whole one.
 * Example: 13 (65 kn) -> one pennant, one whole feather, one half.
 */
export function windBarbPaths(fives) {
    let y = STAFF_TOP;
    let pennants = '';
    for (let n = Math.floor(fives / 10); n > 0; n--) {
        pennants += `M0,${y} L${FEATHER_X},${y} L0,${y + PENNANT_STEP - 1} Z `;
        y += PENNANT_STEP;
    }
    // A feather rises from the staff, so it needs room below a pennant.
    if (pennants) y += FEATHER_Y - 1;
    let lines = `M0,${STAFF_FOOT} V${STAFF_TOP}`;
    for (let n = Math.floor((fives % 10) / 2); n > 0; n--) {
        lines += ` M0,${y} l${FEATHER_X},${-FEATHER_Y}`;
        y += FEATHER_STEP;
    }
    if (fives % 2) {
        if (fives === 1) y += FEATHER_STEP;
        lines += ` M0,${y} l${FEATHER_X / 2},${-FEATHER_Y / 2}`;
    }
    return { pennants: pennants.trim(), lines };
}

// The barb of `fives` times 5 kn; 0 is the ring of a calm.
function drawWindBarb(ctx, fives, ink, halo) {
    const { pennants, lines } = fives > 0 ? windBarbPaths(fives) : { pennants: '', lines: circle(0, 0, 5) };
    // One path, so that a translucent halo does not add up where they meet.
    paint(ctx, `${lines} ${pennants}`.trim(), null, halo, HALO_PX);
    if (pennants) paint(ctx, pennants, ink, null);
    paint(ctx, lines, null, ink, INK_PX);
}
