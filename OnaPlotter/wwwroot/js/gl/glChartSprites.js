// The symbols of an electronic chart (S-57) in the sprite atlas (glAtlas.js
// rasterizeSprites): islets, beacons, buoys, topmarks, light flares, wrecks,
// rocks and obstructions, the digits of depths and the rings round them, drawn
// with Canvas 2D. The shape numbers are
// SpriteShape's (SpriteAtlas.cs), pinned by RenderPartsTests.
//
// The module decides no colour: C# hands up to three fills and the edge
// (S57MarkLooks), and a transparent one comes here as null. The geometry is in
// CSS px, x east and y south, (0, 0) at the position of the mark and the
// centre of the sprite's square. Every path is SVG path data (Path2D), with
// absolute coordinates, so a test can read what was drawn.
//
// The caller has moved the origin to the centre of the sprite's box and saved
// the context; drawChartSprite scales by the device pixel ratio.

import { circle, paint } from './glMarkSprites.js';

export const SHAPE_CHART_ISLET = 58;
export const SHAPE_CHART_STAKE = 59;
export const SHAPE_CHART_TOWER = 60;
export const SHAPE_CHART_BUOY_CAN = 61;
export const SHAPE_CHART_BUOY_CONE = 62;
export const SHAPE_CHART_BUOY_SPHERE = 63;
export const SHAPE_CHART_BUOY_PILLAR = 64;
export const SHAPE_CHART_BUOY_SPAR = 65;
export const SHAPE_CHART_BUOY_BARREL = 66;
export const SHAPE_CHART_BUOY_SUPER = 67;
export const SHAPE_CHART_BUOY = 68;
export const SHAPE_CHART_TOP_TRIANGLE_UP = 69;
export const SHAPE_CHART_TOP_TRIANGLE_DOWN = 70;
export const SHAPE_CHART_TOP_SPHERE = 71;
export const SHAPE_CHART_TOP_TWO_SPHERES = 72;
export const SHAPE_CHART_TOP_CAN = 73;
export const SHAPE_CHART_TOP_X = 74;
export const SHAPE_CHART_TOP_CROSS = 75;
export const SHAPE_CHART_TOP_CONES_POINT = 76;
export const SHAPE_CHART_TOP_CONES_BASE = 77;
export const SHAPE_CHART_TOP_DIAMOND = 78;
export const SHAPE_CHART_TOP_SQUARE = 79;
export const SHAPE_CHART_TOP_CONES_UP = 80;
export const SHAPE_CHART_TOP_CONES_DOWN = 81;
export const SHAPE_CHART_TOP_BOARD = 82;
export const SHAPE_CHART_FLARE_WHITE = 83;
export const SHAPE_CHART_FLARE_RED = 84;
export const SHAPE_CHART_FLARE_GREEN = 85;
export const SHAPE_CHART_FLARE_OTHER = 86;
export const SHAPE_CHART_WRECK_DEEP = 87;
export const SHAPE_CHART_ROCK_DEEP = 88;
export const SHAPE_CHART_OBSTRUCTION_DEEP = 89;
export const SHAPE_CHART_WRECK_SHOWING = 90;
export const SHAPE_CHART_ROCK_AWASH = 91;
export const SHAPE_CHART_ROCK_COVERS = 92;
export const SHAPE_CHART_ROCK_DRY = 93;
export const SHAPE_CHART_OBSTRUCTION_COVERS = 94;
export const SHAPE_CHART_OBSTRUCTION_DRY = 95;
export const SHAPE_CHART_WRECK_DANGER = 96;
export const SHAPE_CHART_ROCK_DANGER = 97;
export const SHAPE_CHART_OBSTRUCTION_DANGER = 98;
export const SHAPE_CHART_DIGIT0 = 99;
export const SHAPE_CHART_DIGIT1 = 100;
export const SHAPE_CHART_DIGIT2 = 101;
export const SHAPE_CHART_DIGIT3 = 102;
export const SHAPE_CHART_DIGIT4 = 103;
export const SHAPE_CHART_DIGIT5 = 104;
export const SHAPE_CHART_DIGIT6 = 105;
export const SHAPE_CHART_DIGIT7 = 106;
export const SHAPE_CHART_DIGIT8 = 107;
export const SHAPE_CHART_DIGIT9 = 108;
export const SHAPE_CHART_POINT = 109;
export const SHAPE_CHART_DRY_LINE = 110;
export const SHAPE_CHART_WRECK_DEPTH = 111;
export const SHAPE_CHART_ROCK_DEPTH = 112;
export const SHAPE_CHART_OBSTRUCTION_DEPTH = 113;
export const SHAPE_CHART_AREA_DEPTH = 114;

// SpritePattern's numbers.
export const PATTERN_HORIZONTAL = 0;
export const PATTERN_VERTICAL = 1;
export const PATTERN_DIAGONAL = 2;
export const PATTERN_SQUARES = 3;
export const PATTERN_BORDER = 4;
export const PATTERN_BORDERED_SQUARES = 5;

// The share of a shape its border leaves to what is inside.
const INSIDE = 0.55;
const EDGE = 1;
const DOTS = [2, 2];
const SOLID = [];

/** Whether `shape` is a chart symbol drawn here. */
export function isChartSprite(shape) {
    return shape >= SHAPE_CHART_ISLET && shape <= SHAPE_CHART_AREA_DEPTH;
}

function rect(x0, y0, x1, y1) {
    return `M${x0},${y0} L${x1},${y0} L${x1},${y1} L${x0},${y1} Z`;
}

function polygon(...points) {
    return `M${points.map(([x, y]) => `${x},${y}`).join(' L')} Z`;
}

// A shape that bands fill: its outline and the box of that, [x0, y0, x1, y1].
function body(d, x0, y0, x1, y1) {
    return { d, box: [x0, y0, x1, y1] };
}

// A cone of 8 x 5.5, up or down, its middle at (0, m).
function cone(m, up) {
    const base = up ? m + 2.75 : m - 2.75;
    const tip = up ? m - 2.75 : m + 2.75;
    return polygon([-4, base], [4, base], [0, tip]);
}

const UPPER = -25.5;
const LOWER = -18.5;

function cones(upperUp, lowerUp) {
    return body(`${cone(UPPER, upperUp)} ${cone(LOWER, lowerUp)}`, -4, UPPER - 2.75, 4, LOWER + 2.75);
}

// The barrel's rounded corners, radius 3.
const BARREL = 'M-4,-9 L4,-9 A3,3 0 0 1 7,-6 L7,-5 A3,3 0 0 1 4,-2 L-4,-2 A3,3 0 0 1 -7,-5 L-7,-6 A3,3 0 0 1 -4,-9 Z';

// The outlines of what stands on a position, by shape.
const BODIES = {
    [SHAPE_CHART_STAKE]: body(rect(-1.75, -14, 1.75, 0), -1.75, -14, 1.75, 0),
    [SHAPE_CHART_TOWER]: body(polygon([-4.5, 0], [4.5, 0], [2.5, -14], [-2.5, -14]), -4.5, -14, 4.5, 0),
    [SHAPE_CHART_BUOY_CAN]: body(rect(-5, -12, 5, -2), -5, -12, 5, -2),
    [SHAPE_CHART_BUOY_CONE]: body(polygon([-5.5, -2], [5.5, -2], [1.5, -13], [-1.5, -13]), -5.5, -13, 5.5, -2),
    [SHAPE_CHART_BUOY_SPHERE]: body(circle(0, -7.5, 5.5), -5.5, -13, 5.5, -2),
    [SHAPE_CHART_BUOY_PILLAR]: body(
        polygon([-5.5, -2], [5.5, -2], [2, -7], [1.5, -16], [-1.5, -16], [-2, -7]), -5.5, -16, 5.5, -2),
    [SHAPE_CHART_BUOY_SPAR]: body(rect(-1.75, -17, 1.75, -2), -1.75, -17, 1.75, -2),
    [SHAPE_CHART_BUOY_BARREL]: body(BARREL, -7, -9, 7, -2),
    [SHAPE_CHART_BUOY_SUPER]: body(
        polygon([-8, -2], [8, -2], [6, -7], [2, -7], [2, -13], [-2, -13], [-2, -7], [-6, -7]), -8, -13, 8, -2),
    [SHAPE_CHART_BUOY]: body(polygon([-5, -2], [5, -2], [3.5, -11], [-3.5, -11]), -5, -11, 5, -2),
    [SHAPE_CHART_TOP_TRIANGLE_UP]: body(polygon([-6, -16.5], [6, -16.5], [0, -27.5]), -6, -27.5, 6, -16.5),
    [SHAPE_CHART_TOP_TRIANGLE_DOWN]: body(polygon([-6, -27.5], [6, -27.5], [0, -16.5]), -6, -27.5, 6, -16.5),
    [SHAPE_CHART_TOP_SQUARE]: body(rect(-5, -27, 5, -17), -5, -27, 5, -17),
    [SHAPE_CHART_TOP_DIAMOND]: body(polygon([0, -28.5], [6.5, -22], [0, -15.5], [-6.5, -22]), -6.5, -28.5, 6.5, -15.5),
    [SHAPE_CHART_TOP_SPHERE]: body(circle(0, -22, 5), -5, -27, 5, -17),
    [SHAPE_CHART_TOP_CAN]: body(rect(-3.5, -27, 3.5, -17), -3.5, -27, 3.5, -17),
    [SHAPE_CHART_TOP_BOARD]: body(rect(-6, -26, 6, -18), -6, -26, 6, -18),
    [SHAPE_CHART_TOP_TWO_SPHERES]: body(
        `${circle(0, UPPER, 2.75)} ${circle(0, LOWER, 2.75)}`, -2.75, UPPER - 2.75, 2.75, LOWER + 2.75),
    [SHAPE_CHART_TOP_CONES_UP]: cones(true, true),
    [SHAPE_CHART_TOP_CONES_DOWN]: cones(false, false),
    [SHAPE_CHART_TOP_CONES_POINT]: cones(false, true),
    [SHAPE_CHART_TOP_CONES_BASE]: cones(true, false),
};

// The strokes of the X and the upright cross, 9 long.
const CROSSES = {
    [SHAPE_CHART_TOP_X]: 'M-3.2,-25.2 L3.2,-18.8 M3.2,-25.2 L-3.2,-18.8',
    [SHAPE_CHART_TOP_CROSS]: 'M0,-26.5 L0,-17.5 M-4.5,-22 L4.5,-22',
};

// The stem of a topmark, from the position up to it.
const STEM = 'M0,0 L0,-16';
// The foot of a stake.
const FOOT = 'M-4,0 L4,0';
// A buoy's position.
const POSITION_RING = circle(0, 0, 1.6);
// A wreck's hull line with its ribs.
const HULL = 'M-6.5,0 L6.5,0 M-3.5,-2 L-3.5,2 M0,-3.5 L0,3.5 M3.5,-2 L3.5,2';
// The smaller hull inside a dangerous wreck's oval.
const HULL_INSIDE = 'M-5,0 L5,0 M-3,-1.5 L-3,1.5 M0,-3 L0,3 M3,-1.5 L3,1.5';
const WRECK_OVAL = 'M7.5,0 A7.5,5 0 0 1 -7.5,0 A7.5,5 0 0 1 7.5,0 Z';
// The radius of a hazard's disc.
const DISC = 5;
const SHOWING_HULL = polygon([-9, 0], [-7, -5], [7, -3], [6, 0]);
const PLUS = 'M-4.5,0 L4.5,0 M0,-4.5 L0,4.5';
// The plus and the strokes inside a disc.
const PLUS_INSIDE = 'M-3.5,0 L3.5,0 M0,-3.5 L0,3.5';
const AWASH_DOTS = [[-2.4, -2.4], [2.4, -2.4], [-2.4, 2.4], [2.4, 2.4]].map(([x, y]) => circle(x, y, 0.8)).join(' ');
// Three strokes through the middle, 3.5 each way, at 0, 60 and 120 degrees.
const ASTERISK = 'M-3.5,0 L3.5,0 M-1.75,-3 L1.75,3 M1.75,-3 L-1.75,3';
const DRY_ROCK = polygon([-5, 3], [-3, -4], [1, -5], [5, -1], [4, 4]);
const DRY_OBSTRUCTION = rect(-4, -4, 4, 4);
const ISLET = circle(0, 0, 3.5);

// Where each flare points, degrees clockwise from up.
const FLARE_ANGLES = {
    [SHAPE_CHART_FLARE_RED]: 110,
    [SHAPE_CHART_FLARE_WHITE]: 135,
    [SHAPE_CHART_FLARE_GREEN]: 160,
    [SHAPE_CHART_FLARE_OTHER]: 185,
};
// Along a flare: its point, where it is widest, its end, and half its width.
const FLARE_FROM = 3;
const FLARE_WIDE = 13.4;
const FLARE_TO = 16;
const FLARE_HALF = 2.6;

const px = (v) => Math.round(v * 1000) / 1000;

// A point `along` a flare's direction and `side` to the right of it.
function flarePoint(angle, along, side) {
    const a = (angle * Math.PI) / 180;
    const [dx, dy] = [Math.sin(a), -Math.cos(a)];
    return `${px(along * dx - side * dy)},${px(along * dy + side * dx)}`;
}

/** The drop of a flare at `angle`: a point at 3, round at its far end. */
export function flarePath(angle) {
    return `M${flarePoint(angle, FLARE_FROM, 0)} L${flarePoint(angle, FLARE_WIDE, -FLARE_HALF)} `
        + `A${FLARE_HALF},${FLARE_HALF} 0 0 1 ${flarePoint(angle, FLARE_WIDE, FLARE_HALF)} Z`;
}

// The half of a flare's drop that lies further out, for its second colour.
function outerHalf(angle) {
    const middle = (FLARE_FROM + FLARE_TO) / 2;
    const corner = (along, side) => flarePoint(angle, along, side);
    return `M${corner(middle, -2 * FLARE_HALF)} L${corner(FLARE_TO + 1, -2 * FLARE_HALF)} `
        + `L${corner(FLARE_TO + 1, 2 * FLARE_HALF)} L${corner(middle, 2 * FLARE_HALF)} Z`;
}

// Fills `b` with its colours in their pattern, clipped to its outline, then
// strokes the outline.
function bands(ctx, b, colors, pattern, edge) {
    const [c1, c2, c3] = colors;
    const [x0, y0, x1, y1] = b.box;
    const path = new globalThis.Path2D(b.d);
    const solid = c2 === null || pattern > PATTERN_BORDERED_SQUARES;
    ctx.save();
    ctx.clip(path);
    const fill = (color, x, y, w, h) => paint(ctx, rect(x, y, x + w, y + h), color, null);
    const [w, h] = [x1 - x0, y1 - y0];
    const squares = (a, z) => {
        fill(a, x0, y0, w / 2, h / 2);
        fill(z, x0 + w / 2, y0, w / 2, h / 2);
        fill(z, x0, y0 + h / 2, w / 2, h / 2);
        fill(a, x0 + w / 2, y0 + h / 2, w / 2, h / 2);
    };
    // Draws with the outline shrunk about its middle.
    const inside = (draw) => {
        ctx.save();
        const [mx, my] = [(x0 + x1) / 2, (y0 + y1) / 2];
        ctx.translate(mx, my);
        ctx.scale(INSIDE, INSIDE);
        ctx.translate(-mx, -my);
        draw();
        ctx.restore();
    };
    if (solid) fill(c1, x0, y0, w, h);
    else if (pattern === PATTERN_SQUARES) squares(c1, c2);
    else if (pattern === PATTERN_BORDER) {
        fill(c1, x0, y0, w, h);
        inside(() => paint(ctx, b.d, c2, null));
    } else if (pattern === PATTERN_BORDERED_SQUARES) {
        fill(c1, x0, y0, w, h);
        inside(() => {
            ctx.clip(path);
            squares(c2, c3 ?? c1);
        });
    } else if (pattern === PATTERN_DIAGONAL) {
        paint(ctx, polygon([x0, y0], [x1, y0], [x0, y1]), c1, null);
        paint(ctx, polygon([x1, y0], [x1, y1], [x0, y1]), c2, null);
    } else {
        const vertical = pattern === PATTERN_VERTICAL;
        const parts = c3 !== null ? [c1, c2, c3] : vertical ? [c1, c2, c1, c2] : [c1, c2];
        parts.forEach((color, i) => {
            if (vertical) fill(color, x0 + (w * i) / parts.length, y0, w / parts.length, h);
            else fill(color, x0, y0 + (h * i) / parts.length, w, h / parts.length);
        });
    }
    ctx.restore();
    paint(ctx, b.d, null, edge, EDGE);
}

function drawFlare(ctx, angle, c1, c2, edge) {
    const drop = flarePath(angle);
    paint(ctx, drop, c1, null);
    if (c2 !== null) {
        ctx.save();
        ctx.clip(new globalThis.Path2D(drop));
        paint(ctx, outerHalf(angle), c2, null);
        ctx.restore();
    }
    paint(ctx, drop, null, edge, EDGE);
    paint(ctx, circle(0, 0, 1.5), edge, null);
}

// A wreck, rock or obstruction; `fill` is null for a deep one.
function drawHazard(ctx, shape, fill, edge) {
    const dotted = (d) => paint(ctx, d, fill, edge, EDGE, DOTS);
    switch (shape) {
        case SHAPE_CHART_WRECK_DANGER:
            dotted(WRECK_OVAL);
            paint(ctx, HULL_INSIDE, null, edge, 1.25);
            return;
        case SHAPE_CHART_WRECK_DEEP:
            paint(ctx, HULL, null, edge, 1.5);
            return;
        case SHAPE_CHART_WRECK_SHOWING:
            paint(ctx, SHOWING_HULL, fill, edge, EDGE);
            paint(ctx, 'M-1,-4 L2,-12', null, edge, 1.25);
            paint(ctx, 'M-11,0 L11,0', null, edge, 1.25);
            paint(ctx, POSITION_RING, null, edge, EDGE);
            return;
        case SHAPE_CHART_ROCK_DANGER:
        case SHAPE_CHART_ROCK_AWASH:
            dotted(circle(0, 0, DISC));
            paint(ctx, PLUS_INSIDE, null, edge, 1.5);
            if (shape === SHAPE_CHART_ROCK_AWASH) paint(ctx, AWASH_DOTS, edge, null);
            return;
        case SHAPE_CHART_ROCK_COVERS:
            dotted(circle(0, 0, DISC));
            paint(ctx, ASTERISK, null, edge, 1.25);
            return;
        case SHAPE_CHART_ROCK_DEEP:
            paint(ctx, PLUS, null, edge, 1.75);
            return;
        case SHAPE_CHART_ROCK_DRY:
            paint(ctx, DRY_ROCK, fill, edge, 1.5, SOLID);
            return;
        // A plain disc; the deep one is open, with a dot.
        case SHAPE_CHART_OBSTRUCTION_DANGER:
        case SHAPE_CHART_OBSTRUCTION_COVERS:
            dotted(circle(0, 0, DISC));
            return;
        case SHAPE_CHART_OBSTRUCTION_DEEP:
            dotted(circle(0, 0, DISC));
            paint(ctx, circle(0, 0, 1.25), edge, null);
            return;
        default:
            paint(ctx, DRY_OBSTRUCTION, fill, edge, 1.5, SOLID);
    }
}

// A digit's box is the font size and this much.
const DIGIT_ROOM = 4;
// The baseline below the middle of the box, per px of font size: half the
// height of a figure.
const BASELINE = 0.36;
const POINT_RADIUS = 1.2;
const DRY_LINE_WIDTH = 1.25;
// A ring is its box less this wide, and this half high; its strokes this long.
const RING_ROOM = 6;
const RING_HALF_HEIGHT = 8;
const RING_STROKE = 3;

function oval(rx, ry) {
    return `M${rx},0 A${rx},${ry} 0 0 1 ${-rx},0 A${rx},${ry} 0 0 1 ${rx},0 Z`;
}

// A digit, the point or the line of a depth, in a box of `size`.
function drawFigure(ctx, shape, size, color) {
    if (shape === SHAPE_CHART_DRY_LINE) {
        paint(ctx, `M${-size / 2},0 L${size / 2},0`, null, color, DRY_LINE_WIDTH);
        return;
    }
    const font = size - DIGIT_ROOM;
    if (shape === SHAPE_CHART_POINT) {
        paint(ctx, circle(0, px(BASELINE * font - POINT_RADIUS), POINT_RADIUS), color, null);
        return;
    }
    ctx.font = `600 ${font}px sans-serif`;
    ctx.textAlign = 'center';
    ctx.textBaseline = 'alphabetic';
    ctx.fillStyle = color;
    ctx.fillText(String(shape - SHAPE_CHART_DIGIT0), 0, px(BASELINE * font));
}

// The ring round the depth over a hazard, or the plain oval under an area's.
function drawRing(ctx, shape, size, fill, edge) {
    const [rx, ry] = [(size - RING_ROOM) / 2, RING_HALF_HEIGHT];
    if (shape === SHAPE_CHART_AREA_DEPTH) {
        paint(ctx, oval(rx, ry), fill, null);
        return;
    }
    paint(ctx, oval(rx, ry), fill, edge, EDGE, DOTS);
    if (shape === SHAPE_CHART_WRECK_DEPTH) {
        paint(ctx, `M${-rx - RING_STROKE},0 L${-rx},0 M${rx},0 L${rx + RING_STROKE},0`, null, edge, 1.5);
    } else if (shape === SHAPE_CHART_ROCK_DEPTH) {
        paint(ctx, `M0,${-ry - RING_STROKE} L0,${-ry} M0,${ry} L0,${ry + RING_STROKE}`, null, edge, 1.5);
    }
}

/**
 * Draws chart symbol `shape` centred on the current origin, at the device
 * pixel ratio. `c1` to `c3` are CSS colours or null, `edge` the edge's colour;
 * `pattern` is SpritePattern's number, `size` the box in CSS px.
 */
export function drawChartSprite(ctx, shape, c1, c2, c3, edge, pattern, dpr, size) {
    ctx.scale(dpr, dpr);
    ctx.lineJoin = 'round';
    if (shape >= SHAPE_CHART_WRECK_DEPTH) drawRing(ctx, shape, size, c1, edge);
    else if (shape >= SHAPE_CHART_DIGIT0) drawFigure(ctx, shape, size, c1);
    else if (shape === SHAPE_CHART_ISLET) paint(ctx, ISLET, c1, edge, 1.5);
    else if (shape >= SHAPE_CHART_FLARE_WHITE && shape <= SHAPE_CHART_FLARE_OTHER) {
        drawFlare(ctx, FLARE_ANGLES[shape], c1, c2, edge);
    } else if (shape >= SHAPE_CHART_WRECK_DEEP) drawHazard(ctx, shape, c1, edge);
    else {
        const top = shape >= SHAPE_CHART_TOP_TRIANGLE_UP;
        if (top) paint(ctx, STEM, null, edge, 1.25);
        const strokes = CROSSES[shape];
        if (strokes) {
            ctx.lineCap = 'round';
            paint(ctx, strokes, null, edge, 4.5);
            paint(ctx, strokes, null, c1, 2.5);
            return;
        }
        bands(ctx, BODIES[shape], [c1, c2, c3], pattern, edge);
        if (shape === SHAPE_CHART_STAKE) paint(ctx, FOOT, null, edge, 1.5);
        else if (!top && shape >= SHAPE_CHART_BUOY_CAN) paint(ctx, POSITION_RING, null, edge, EDGE);
    }
}
