// The chart marks in the sprite atlas (glAtlas.js rasterizeSprites):
// the aids to navigation and the marine points of interest, drawn with Canvas
// 2D in fixed colours. The shape numbers are SpriteShape's (SpriteAtlas.cs),
// pinned by RenderPartsTests.
//
// Each mark is drawn in its SVG's own user space: the caller has moved the
// origin to the centre of the sprite's box; drawMarkSprite scales by the
// device pixel ratio and moves to the SVG's top-left corner. Every path is
// SVG path data (Path2D), so a test can read what was drawn.

export const SHAPE_ATON_NORTH = 9;
export const SHAPE_ATON_EAST = 10;
export const SHAPE_ATON_SOUTH = 11;
export const SHAPE_ATON_WEST = 12;
export const SHAPE_ATON_PORT = 13;
export const SHAPE_ATON_STARBOARD = 14;
export const SHAPE_ATON_PORT_B = 15;
export const SHAPE_ATON_STARBOARD_B = 16;
export const SHAPE_ATON_ISOLATED_DANGER = 17;
export const SHAPE_ATON_SAFE_WATER = 18;
export const SHAPE_ATON_SPECIAL = 19;
export const SHAPE_ATON_BASE_STATION = 20;
export const SHAPE_ATON_UNKNOWN = 21;
export const SHAPE_POI_FUEL = 22;
export const SHAPE_POI_MARINA = 23;
export const SHAPE_POI_HARBOUR = 24;
export const SHAPE_POI_MOORING = 25;
export const SHAPE_POI_SLIPWAY = 26;
export const SHAPE_POI_PIER = 27;
export const SHAPE_POI_CHANDLERY = 28;
export const SHAPE_POI_DRINKING_WATER = 29;
export const SHAPE_POI_PUMP_OUT = 30;
export const VARIANT_VIRTUAL = 2;

// The IALA palette. A port hand mark is red in Region A and green in Region B, a
// starboard hand one the other way round.
const ATON_LATERAL_RED = '#d62828';
const ATON_LATERAL_GREEN = '#06a13a';
const ATON_CARDINAL_Y = '#f4c430';
const ATON_CARDINAL_K = '#1b1b1b';
const ATON_DANGER = '#1b1b1b';
const ATON_DANGER_BAND = '#d62828';
const ATON_SAFE = '#d62828';
const ATON_SPECIAL = '#f4c430';
const ATON_BASE = '#3b82f6';
const ATON_UNKNOWN = '#6b7280';
const ATON_OUTLINE = 1.5;
// A virtual mark's stroke-dasharray.
const VIRTUAL_DASH = [4, 2];
const SOLID = [];

// The POI category palette, each with a white 1.5 px edge.
const POI_STROKE = '#fff';
const POI_OUTLINE = 1.5;

/** Whether `shape` is an AtoN or marine POI mark drawn here. */
export function isMarkSprite(shape) {
    return shape >= SHAPE_ATON_NORTH && shape <= SHAPE_POI_PUMP_OUT;
}

// SVG path data of a circle (two half arcs), so it crosses as one Path2D. It
// starts at 3 o'clock and runs clockwise, as SVG draws a <circle>, which
// fixes where a dashed outline's dashes fall. Example: circle(14, 14, 9) ->
// 'M23,14 A9,9 0 1 1 5,14 A9,9 0 1 1 23,14 Z'
export function circle(cx, cy, r) {
    return `M${cx + r},${cy} A${r},${r} 0 1 1 ${cx - r},${cy} A${r},${r} 0 1 1 ${cx + r},${cy} Z`;
}

function rect(x, y, w, h) {
    return `M${x},${y} H${x + w} V${y + h} H${x} Z`;
}

// Fills, then strokes, as SVG paints a shape; a null fill or stroke is none.
export function paint(ctx, d, fill, stroke, width, dash = SOLID) {
    const path = new globalThis.Path2D(d);
    if (fill) {
        ctx.fillStyle = fill;
        ctx.fill(path);
    }
    if (stroke) {
        ctx.setLineDash(dash);
        ctx.lineWidth = width;
        ctx.strokeStyle = stroke;
        ctx.stroke(path);
        ctx.setLineDash(SOLID);
    }
}

// SVG <text text-anchor="middle" font-weight="bold" fill="#fff"> at (x, y).
function label(ctx, text, x, y, px) {
    ctx.font = `700 ${px}px sans-serif`;
    ctx.textAlign = 'center';
    ctx.textBaseline = 'alphabetic';
    ctx.fillStyle = '#fff';
    ctx.fillText(text, x, y);
}

const CARDINAL = {
    [SHAPE_ATON_NORTH]: { top: ATON_CARDINAL_K, bottom: ATON_CARDINAL_Y, letter: 'N' },
    [SHAPE_ATON_EAST]: { top: ATON_CARDINAL_K, bottom: ATON_CARDINAL_K, letter: 'E' },
    [SHAPE_ATON_SOUTH]: { top: ATON_CARDINAL_Y, bottom: ATON_CARDINAL_K, letter: 'S' },
    [SHAPE_ATON_WEST]: { top: ATON_CARDINAL_Y, bottom: ATON_CARDINAL_Y, letter: 'W' },
};

// One AtoN shape, in a 28 x 28 box.
function drawAton(ctx, shape, dash) {
    const cardinal = CARDINAL[shape];
    if (cardinal) {
        paint(ctx, rect(9, 3, 10, 10), cardinal.top, '#000', ATON_OUTLINE, dash);
        paint(ctx, rect(9, 13, 10, 10), cardinal.bottom, '#000', ATON_OUTLINE, dash);
        label(ctx, cardinal.letter, 14, 18, 11);
        return;
    }
    switch (shape) {
        case SHAPE_ATON_PORT:
        case SHAPE_ATON_PORT_B:
            paint(ctx, rect(6, 6, 16, 16), shape === SHAPE_ATON_PORT ? ATON_LATERAL_RED : ATON_LATERAL_GREEN,
                '#000', ATON_OUTLINE, dash);
            return;
        case SHAPE_ATON_STARBOARD:
        case SHAPE_ATON_STARBOARD_B:
            paint(ctx, 'M14,4 L22,22 L6,22 Z', shape === SHAPE_ATON_STARBOARD ? ATON_LATERAL_GREEN : ATON_LATERAL_RED,
                '#000', ATON_OUTLINE, dash);
            return;
        case SHAPE_ATON_ISOLATED_DANGER:
            paint(ctx, circle(14, 14, 9), ATON_DANGER, '#000', ATON_OUTLINE, dash);
            paint(ctx, rect(5, 11, 18, 6), ATON_DANGER_BAND, null);
            label(ctx, '!', 14, 18, 11);
            return;
        case SHAPE_ATON_SAFE_WATER:
            paint(ctx, circle(14, 14, 9), '#fff', '#000', ATON_OUTLINE, dash);
            paint(ctx, 'M14,5 L14,23', null, ATON_SAFE, 6, SOLID);
            return;
        case SHAPE_ATON_SPECIAL:
            paint(ctx, circle(14, 14, 9), ATON_SPECIAL, '#000', ATON_OUTLINE, dash);
            paint(ctx, 'M9,9 L19,19 M19,9 L9,19', null, '#000', 2, SOLID);
            return;
        case SHAPE_ATON_BASE_STATION:
            // No dash: a base station is never virtual.
            paint(ctx, rect(6, 14, 16, 10), ATON_BASE, '#000', ATON_OUTLINE, SOLID);
            paint(ctx, 'M14,14 L14,4 M10,7 L18,7 M11,4 L17,4', null, ATON_BASE, 2, SOLID);
            return;
        default:
            paint(ctx, 'M14,5 L23,14 L14,23 L5,14 Z', ATON_UNKNOWN, '#000', ATON_OUTLINE, dash);
    }
}

// The marine POI marks, each in its own box of units.
function drawPoi(ctx, shape) {
    switch (shape) {
        case SHAPE_POI_FUEL:
            paint(ctx, circle(14, 14, 11), '#0066cc', POI_STROKE, POI_OUTLINE, SOLID);
            label(ctx, 'F', 14, 19, 14);
            return;
        case SHAPE_POI_MARINA:
            paint(ctx, circle(14, 14, 11), '#5a3fb8', POI_STROKE, POI_OUTLINE, SOLID);
            label(ctx, 'M', 14, 19, 14);
            return;
        case SHAPE_POI_HARBOUR:
            paint(ctx, circle(14, 14, 11), '#0a5b8c', POI_STROKE, POI_OUTLINE, SOLID);
            label(ctx, 'H', 14, 19, 14);
            return;
        case SHAPE_POI_MOORING:
            paint(ctx, circle(11, 11, 8), '#2b8a3e', POI_STROKE, POI_OUTLINE, SOLID);
            paint(ctx, 'M11,3 L11,6', null, POI_STROKE, 2, SOLID);
            return;
        case SHAPE_POI_SLIPWAY:
            paint(ctx, 'M13,4 L23,22 L3,22 Z', '#8a4f00', POI_STROKE, POI_OUTLINE, SOLID);
            label(ctx, 'S', 13, 20, 9);
            return;
        case SHAPE_POI_PIER:
            paint(ctx, rect(4, 9, 18, 8), '#555', POI_STROKE, POI_OUTLINE, SOLID);
            label(ctx, 'P', 13, 16, 9);
            return;
        case SHAPE_POI_CHANDLERY:
            paint(ctx, circle(13, 13, 10), '#b8417e', POI_STROKE, POI_OUTLINE, SOLID);
            label(ctx, 'C', 13, 17, 11);
            return;
        case SHAPE_POI_DRINKING_WATER:
            paint(ctx, circle(11, 11, 8), '#06b6d4', POI_STROKE, POI_OUTLINE, SOLID);
            label(ctx, 'W', 11, 15, 11);
            return;
        default:
            paint(ctx, circle(11, 11, 8), '#777', POI_STROKE, POI_OUTLINE, SOLID);
            label(ctx, 'PO', 11, 15, 9);
    }
}

/**
 * Draws mark `shape` in its `box` CSS px SVG viewBox centred on the current
 * origin, at the device pixel ratio; `variant` VARIANT_VIRTUAL dashes an
 * AtoN's outline.
 */
export function drawMarkSprite(ctx, shape, box, variant, dpr) {
    ctx.scale(dpr, dpr);
    ctx.translate(-box / 2, -box / 2);
    ctx.lineJoin = 'miter';
    if (shape <= SHAPE_ATON_UNKNOWN) drawAton(ctx, shape, variant === VARIANT_VIRTUAL ? VIRTUAL_DASH : SOLID);
    else drawPoi(ctx, shape);
}
