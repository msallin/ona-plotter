// The wind barbs in the sprite atlas (glAtlas.js rasterizeSprites), drawn
// with Canvas 2D. The shape numbers are SpriteShape's (SpriteAtlas.cs) and
// STAFF_FOOT is WindBarbs.FootPx, pinned by RenderPartsTests.
//
// The caller has moved the origin to the centre of the sprite's box and
// saved the context; drawWindBarb scales by the device pixel ratio.

import { circle, paint } from './glMarkSprites.js';

export const SHAPE_WIND_BARB_0 = 33;
export const SHAPE_WIND_BARB_100 = 53;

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

/** Whether `shape` is a wind barb drawn here. */
export function isWindBarb(shape) {
    return shape >= SHAPE_WIND_BARB_0 && shape <= SHAPE_WIND_BARB_100;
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

/**
 * Draws the barb of `fives` times 5 kn centred on the current origin at the
 * device pixel ratio, in `ink` over a wider `halo`; 0 is the ring of a calm.
 */
export function drawWindBarb(ctx, fives, ink, halo, dpr) {
    ctx.scale(dpr, dpr);
    ctx.lineJoin = 'round';
    ctx.lineCap = 'round';
    const { pennants, lines } = fives > 0 ? windBarbPaths(fives) : { pennants: '', lines: circle(0, 0, 5) };
    // One path, so that a translucent halo does not add up where they meet.
    paint(ctx, `${lines} ${pennants}`.trim(), null, halo, HALO_PX);
    if (pennants) paint(ctx, pennants, ink, null);
    paint(ctx, lines, null, ink, INK_PX);
}
