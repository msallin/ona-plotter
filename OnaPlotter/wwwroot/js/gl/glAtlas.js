// The engine's two atlases, drawn with Canvas 2D at the device pixel ratio.
//
// Sprites (SpriteAtlas.cs): the markers and vessel chevrons C# asks for,
// packed here into one texture. A new one goes into the free room after the
// last (addSprites); without room C# asks for a new sheet of all.
//
// Labels (GlyphAtlas.cs): whole strings in a look (font, padding, fill,
// border), drawn by the browser's text engine (shaping, kerning, font
// fallback for free). C# decides where each goes; this module only
// measures a string and draws it into the box it is given, so the renderer
// can upload one new label into its own slot without touching the rest.

import { annotationMargin, drawAnnotationSprite, isAnnotationSprite } from './glAnnotationSprites.js';
import { drawMarkSprite, isMarkSprite } from './glMarkSprites.js';

export const SPRITE_STRIDE = 7;
export const SHAPE_CIRCLE = 0;
export const SHAPE_CHEVRON = 2;
export const SHAPE_RADAR_TARGET = 3;
export const SHAPE_BEACON = 4;
export const SHAPE_SART_BEACON = 5;
export const SHAPE_MOB_BEACON = 6;
export const SHAPE_EPIRB_BEACON = 7;
export const SHAPE_CROSS = 8;
export const SHAPE_OWN_RING = 29;
export const VARIANT_OWN = 1;
export const CATEGORY_SAIL = 1;
export const CATEGORY_FISH = 2;
export const CATEGORY_COMMERCIAL = 3;
export const CATEGORY_SERVICE = 4;

// One device pixel of clear space around every entry, so linear filtering
// never reads a neighbour (GlyphAtlas.PaddingPx for labels).
export const PADDING = 1;

// The look table (LabelLooks.WriteTable): LOOK_STRIDE doubles per look.
export const LOOK_STRIDE = 15;
const LOOK_FONT_PX = 0;
const LOOK_FONT_WEIGHT = 1;
const LOOK_TITLE_PX = 2;
const LOOK_TITLE_WEIGHT = 3;
const LOOK_LINE_HEIGHT = 4;
const LOOK_PAD_X = 5;
const LOOK_PAD_Y = 6;
const LOOK_BORDER = 7;
const LOOK_RADIUS = 8;
const LOOK_FILL = 9;
const LOOK_TEXT = 10;
const LOOK_STROKE = 11;
const LOOK_HALO_PX = 12;
const LOOK_HALO = 13;
const LOOK_ITALIC = 14;

// A label placement (GlyphAtlas.PlacementStride): look, x, y, w, h.
export const PLACEMENT_STRIDE = 5;

/** "rgba(r, g, b, a)" for a packed little-endian RGBA word (Rgba.Packed). */
export function cssRgba(packed) {
    const r = packed & 0xff;
    const g = (packed >>> 8) & 0xff;
    const b = (packed >>> 16) & 0xff;
    const a = (packed >>> 24) & 0xff;
    return `rgba(${r}, ${g}, ${b}, ${a / 255})`;
}

/** Where packing starts in an empty sheet: { x, y, shelf } (the next free
 *  spot on the shelf at y, and that shelf's height). */
const SHEET_START = Object.freeze({ x: PADDING, y: PADDING, shelf: 0 });

/**
 * Shelf packing of the sprites: entries (device px sizes, [w0, h0, w1, h1,
 * ...]) placed tallest first, left to right, a new shelf when a row is
 * full, from `start` on. Returns { width, height, rects: Float64Array
 * [x, y, w, h] per entry, dropped, end } with a zero rect for an entry that
 * does not fit `maxWidth` x `maxHeight`; `dropped` counts those, and `end`
 * is where the next packing starts.
 * Example: sizes [10, 10, 4, 20], max 64 -> entry 1 (the taller) at
 * (1, 1), entry 0 beside it at (6, 1); width 17, height 22.
 */
export function packShelves(sizes, maxWidth, maxHeight = maxWidth, start = SHEET_START) {
    const count = sizes.length / 2;
    const indices = [];
    for (let i = 0; i < count; i++) if (sizes[2 * i] > 0 && sizes[2 * i + 1] > 0) indices.push(i);
    indices.sort((a, b) => sizes[2 * b + 1] - sizes[2 * a + 1] || a - b);
    let dropped = 0;
    const rects = new Float64Array(count * 4);
    let { x, y, shelf } = start;
    let width = 0;
    for (const i of indices) {
        const w = sizes[2 * i];
        const h = sizes[2 * i + 1];
        if (w + 2 * PADDING > maxWidth) {
            dropped++;
            continue;
        }
        if (x + w + PADDING > maxWidth) {
            x = PADDING;
            y += shelf + PADDING;
            shelf = 0;
        }
        if (y + h + PADDING > maxHeight) {
            dropped++;
            continue;
        }
        rects[i * 4] = x;
        rects[i * 4 + 1] = y;
        rects[i * 4 + 2] = w;
        rects[i * 4 + 3] = h;
        x += w + PADDING;
        shelf = Math.max(shelf, h);
        width = Math.max(width, x);
    }
    return { width, height: y + shelf + PADDING, rects, dropped, end: { x, y, shelf } };
}

// What a beacon's category reads as inside its bullseye, by shape.
const BEACON_TEXT = { [SHAPE_SART_BEACON]: 'SART', [SHAPE_MOB_BEACON]: 'MOB', [SHAPE_EPIRB_BEACON]: 'EPIRB' };

function isBeacon(shape) {
    return shape >= SHAPE_BEACON && shape <= SHAPE_EPIRB_BEACON;
}

// CSS px a shape's glow or shadow reaches past its box on each side: the
// beacon's 6 px red drop shadow, the cross's 4 px text shadow, an
// annotation's.
function spriteMargin(shape) {
    if (isBeacon(shape)) return 8;
    if (isAnnotationSprite(shape)) return annotationMargin(shape);
    return shape === SHAPE_CROSS ? 4 : 0;
}

function spriteSize(specs, i, dpr) {
    const o = i * SPRITE_STRIDE;
    const size = specs[o + 1];
    const stroke = specs[o + 2];
    return Math.ceil((size + stroke + 2 + 2 * spriteMargin(specs[o])) * dpr);
}

// A radar target in a size x size box: the dark halo, the open
// triangle stroked in the tone, a dark dot with a tone dot on it.
function drawRadarTarget(ctx, size, fill, dpr) {
    const h = size / 2;
    const hull = new Path2D(`M0,${-(h - 3)} L${h - 4},${h - 5} L${-(h - 4)},${h - 5} Z`);
    ctx.scale(dpr, dpr);
    ctx.lineJoin = 'round';
    ctx.strokeStyle = 'rgba(0,0,0,0.4)';
    ctx.lineWidth = 3.4;
    ctx.stroke(hull);
    ctx.globalAlpha = 0.95;
    ctx.strokeStyle = cssRgba(fill);
    ctx.lineWidth = 1.6;
    ctx.stroke(hull);
    ctx.globalAlpha = 1;
    ctx.beginPath();
    ctx.arc(0, 0, 2.4, 0, Math.PI * 2);
    ctx.fillStyle = 'rgba(0,0,0,0.4)';
    ctx.fill();
    ctx.beginPath();
    ctx.arc(0, 0, 1.6, 0, Math.PI * 2);
    ctx.fillStyle = cssRgba(fill);
    ctx.fill();
}

// A beacon's 44 px bullseye (-22..22) with its glow (drop-shadow 0 0 6px,
// under every part of the icon), then the category in bold 7 px white over a
// dark red stroke (paint-order stroke), letter-spaced 0.05em.
function drawBeacon(ctx, shape, dpr) {
    ctx.scale(dpr, dpr);
    // shadowBlur is in device px: the transform does not scale it.
    ctx.shadowColor = 'rgba(239,68,68,0.65)';
    ctx.shadowBlur = 6 * dpr;
    ctx.beginPath();
    ctx.arc(0, 0, 18, 0, Math.PI * 2);
    ctx.fillStyle = 'rgba(239,68,68,0.18)';
    ctx.fill();
    ctx.lineWidth = 2;
    ctx.strokeStyle = '#ef4444';
    ctx.stroke();
    ctx.beginPath();
    ctx.arc(0, 0, 10, 0, Math.PI * 2);
    ctx.fillStyle = 'rgba(239,68,68,0.35)';
    ctx.fill();
    ctx.lineWidth = 1.2;
    ctx.stroke();
    const text = BEACON_TEXT[shape];
    if (!text) return;
    ctx.font = '700 7px sans-serif';
    ctx.letterSpacing = '0.35px';
    ctx.textAlign = 'center';
    ctx.textBaseline = 'alphabetic';
    ctx.lineWidth = 0.6;
    ctx.strokeStyle = '#7f1d1d';
    ctx.strokeText(text, 0, 3);
    ctx.fillStyle = '#fff';
    ctx.fillText(text, 0, 3);
}

// The CPA cross: a bold 22 px "×" in the severity colour under two dark text
// shadows (2 px at 0.85, 4 px at 0.55), centred in its box.
function drawCross(ctx, fill, dpr) {
    ctx.scale(dpr, dpr);
    ctx.font = '700 22px sans-serif';
    ctx.textAlign = 'center';
    ctx.textBaseline = 'middle';
    ctx.fillStyle = cssRgba(fill);
    ctx.shadowColor = 'rgba(0,0,0,0.55)';
    ctx.shadowBlur = 4 * dpr;
    ctx.fillText('\u00d7', 0, 0);
    ctx.shadowColor = 'rgba(0,0,0,0.85)';
    ctx.shadowBlur = 2 * dpr;
    ctx.fillText('\u00d7', 0, 0);
}

// The own boat's ring in a size x size box scaled by dpr: the
// dark halo, a white ring, the ring in the fill, then the centre dot.
function drawOwnRing(ctx, size, fill, dpr) {
    const r = size / 2 - 6;
    ctx.scale(dpr, dpr);
    const ring = (width, style) => {
        ctx.beginPath();
        ctx.arc(0, 0, r, 0, Math.PI * 2);
        ctx.lineWidth = width;
        ctx.strokeStyle = style;
        ctx.stroke();
    };
    ring(6, 'rgba(0,0,0,0.4)');
    ring(4.4, '#fff');
    ring(2.6, cssRgba(fill));
    ctx.beginPath();
    ctx.arc(0, 0, 2.2, 0, Math.PI * 2);
    ctx.fillStyle = cssRgba(fill);
    ctx.fill();
    ctx.lineWidth = 1;
    ctx.strokeStyle = '#fff';
    ctx.stroke();
}

// A vessel chevron in a size x size box scaled by dpr: the halo,
// then the chevron (filled, outlined by variant), then the type glyph.
function drawChevron(ctx, size, fill, own, category, dpr) {
    const h = size / 2;
    const hull = new Path2D(`M0,${-(h - 2)} L${h - 6},${h - 4} L0,${h - 8} L${-(h - 6)},${h - 4} Z`);
    ctx.scale(dpr, dpr);
    ctx.lineJoin = 'round';
    ctx.strokeStyle = 'rgba(0,0,0,0.4)';
    ctx.lineWidth = own ? 3.4 : 2.8;
    ctx.stroke(hull);
    ctx.globalAlpha = own ? 1 : 0.9;
    ctx.fillStyle = cssRgba(fill);
    ctx.fill(hull);
    ctx.strokeStyle = own ? '#fff' : 'rgba(255,255,255,0.5)';
    ctx.lineWidth = own ? 1.2 : 0.8;
    ctx.stroke(hull);
    ctx.globalAlpha = 1;
    drawGlyph(ctx, category);
}

// The ship-type glyph: 3-4 px marks with a dark stroke.
function drawGlyph(ctx, category) {
    ctx.strokeStyle = 'rgba(0,0,0,0.7)';
    ctx.lineWidth = 0.9;
    ctx.lineCap = 'round';
    ctx.beginPath();
    switch (category) {
        case CATEGORY_SAIL:
            ctx.moveTo(0, -3); ctx.lineTo(2.5, 0); ctx.lineTo(0, 3); ctx.lineTo(-2.5, 0); ctx.closePath();
            ctx.fillStyle = 'rgba(255,255,255,0.85)';
            ctx.fill();
            ctx.stroke();
            break;
        case CATEGORY_FISH:
            ctx.moveTo(-2.5, -2); ctx.lineTo(2.5, 2); ctx.moveTo(-2.5, 2); ctx.lineTo(2.5, -2);
            ctx.stroke();
            break;
        case CATEGORY_COMMERCIAL:
            ctx.arc(0, 0.5, 1.8, 0, Math.PI * 2);
            ctx.fillStyle = 'rgba(0,0,0,0.75)';
            ctx.fill();
            break;
        case CATEGORY_SERVICE:
            ctx.moveTo(-2.5, 0); ctx.lineTo(2.5, 0); ctx.moveTo(0, -2.5); ctx.lineTo(0, 2.5);
            ctx.stroke();
            break;
        default:
            break;
    }
}

function drawSprite(ctx, specs, i, x, y, px, dpr) {
    const o = i * SPRITE_STRIDE;
    const shape = specs[o];
    const c = px / 2;
    ctx.save();
    ctx.translate(x + c, y + c);
    if (shape === SHAPE_CHEVRON) {
        drawChevron(ctx, specs[o + 1], specs[o + 3], specs[o + 5] === VARIANT_OWN, specs[o + 6], dpr);
        ctx.restore();
        return;
    }
    if (isMarkSprite(shape)) {
        drawMarkSprite(ctx, shape, specs[o + 1], specs[o + 5], dpr);
        ctx.restore();
        return;
    }
    if (isAnnotationSprite(shape)) {
        drawAnnotationSprite(ctx, shape, cssRgba(specs[o + 3]), cssRgba(specs[o + 4]), dpr);
        ctx.restore();
        return;
    }
    if (shape === SHAPE_RADAR_TARGET || shape === SHAPE_CROSS || shape === SHAPE_OWN_RING || isBeacon(shape)) {
        if (shape === SHAPE_RADAR_TARGET) drawRadarTarget(ctx, specs[o + 1], specs[o + 3], dpr);
        else if (shape === SHAPE_OWN_RING) drawOwnRing(ctx, specs[o + 1], specs[o + 3], dpr);
        else if (shape === SHAPE_CROSS) drawCross(ctx, specs[o + 3], dpr);
        else drawBeacon(ctx, shape, dpr);
        ctx.restore();
        return;
    }
    const size = specs[o + 1] * dpr;
    const stroke = specs[o + 2] * dpr;
    ctx.beginPath();
    ctx.arc(0, 0, size / 2, 0, Math.PI * 2);
    ctx.fillStyle = cssRgba(specs[o + 3]);
    ctx.fill();
    if (stroke > 0) {
        ctx.lineWidth = stroke;
        ctx.lineJoin = 'round';
        ctx.strokeStyle = cssRgba(specs[o + 4]);
        ctx.stroke();
    }
    ctx.restore();
}

function spriteSizes(specs, dpr) {
    const sizes = new Float64Array(2 * specs.length / SPRITE_STRIDE);
    for (let i = 0; 2 * i < sizes.length; i++) sizes[2 * i] = sizes[2 * i + 1] = spriteSize(specs, i, dpr);
    return sizes;
}

// The smallest power of two from `min` on that is at least `value`, at most `max`.
function powerOfTwo(value, min, max) {
    let side = min;
    while (side < value) side *= 2;
    return Math.min(side, max);
}

/**
 * Rasterises the sprites into a canvas from `createCanvas(w, h)` for a new
 * sheet. Returns { canvas, width, height, rects, dropped, end } with rects
 * [x, y, w, h] in device px per sprite; the canvas is only as large as what
 * was drawn, the sheet (width x height) has free room for more: powers of
 * two that hold twice the sprites' area and a shelf below the last.
 */
export function rasterizeSprites(createCanvas, maxSize, dpr, specs) {
    const sizes = spriteSizes(specs, dpr);
    let area = 0;
    let tallest = 0;
    for (let i = 0; i < sizes.length; i += 2) {
        area += sizes[i] * sizes[i + 1];
        tallest = Math.max(tallest, sizes[i + 1]);
    }
    const width = powerOfTwo(Math.max(Math.sqrt(2 * area), tallest + 2 * PADDING), Math.min(256, maxSize), maxSize);
    const { width: right, height: bottom, rects, dropped, end } = packShelves(sizes, width, maxSize);
    const canvas = createCanvas(Math.max(1, right), bottom);
    const ctx = canvas.getContext('2d');
    for (let i = 0; i < sizes.length / 2; i++) {
        const r = i * 4;
        if (rects[r + 2] > 0) drawSprite(ctx, specs, i, rects[r], rects[r + 1], rects[r + 2], dpr);
    }
    return { canvas, width, height: powerOfTwo(bottom + tallest, width, maxSize), rects, dropped, end };
}

/**
 * Draws more sprites into the free room of a sheet { width, height, end }
 * (rasterizeSprites's), each into `slot`, a canvas resized to the sprite and
 * its clear padding, handed to `upload(slot, x, y)`. Returns their rects and
 * moves `sheet.end` on; null, with nothing drawn, when not all fit.
 */
export function addSprites(sheet, slot, dpr, specs, upload) {
    const { rects, dropped, end } = packShelves(spriteSizes(specs, dpr), sheet.width, sheet.height, sheet.end);
    if (dropped > 0) return null;
    const ctx = slot.getContext('2d');
    for (let i = 0; i < rects.length / 4; i++) {
        const side = rects[i * 4 + 2];
        // Resizing clears the canvas, padding included.
        slot.width = slot.height = side + 2 * PADDING;
        drawSprite(ctx, specs, i, PADDING, PADDING, side, dpr);
        upload(slot, rects[i * 4] - PADDING, rects[i * 4 + 1] - PADDING);
    }
    sheet.end = end;
    return rects;
}

// ------------------------------------------------------------------ labels

/**
 * The CSS font of line `line` of `look` at the ratio: line 0 is the title.
 * Example: a chip (title 11.5 px bold) at 2 -> "700 23px <family>"; an
 * italic look at 11 px -> "italic 400 22px <family>".
 */
export function lineFont(looks, look, line, family, dpr) {
    const o = look * LOOK_STRIDE;
    const px = line === 0 ? looks[o + LOOK_TITLE_PX] : looks[o + LOOK_FONT_PX];
    const weight = line === 0 ? looks[o + LOOK_TITLE_WEIGHT] : looks[o + LOOK_FONT_WEIGHT];
    return `${looks[o + LOOK_ITALIC] ? 'italic ' : ''}${weight} ${px * dpr}px ${family}`;
}

/** Line `line`'s height in CSS px: the first at least the body's (the CSS strut). */
export function lineHeight(looks, look, line) {
    const o = look * LOOK_STRIDE;
    const px = line === 0 ? Math.max(looks[o + LOOK_FONT_PX], looks[o + LOOK_TITLE_PX]) : looks[o + LOOK_FONT_PX];
    return px * looks[o + LOOK_LINE_HEIGHT];
}

/**
 * The lines of `text` as HTML lays them out (white-space normal or
 * nowrap): split at '\n', each with its runs of spaces collapsed to one and
 * no space at either end.
 * Example: "Freya\n0.12nm  T -9′ " -> ["Freya", "0.12nm T -9′"].
 */
export function labelLines(text) {
    return text.split('\n').map((line) => line.replace(/[ \t\r\f]+/g, ' ').trim());
}

/**
 * The y to draw a line at with the alphabetic baseline, as CSS places it:
 * half the leading above the font's ascent. `metrics` is measureText's
 * result in that font; without font bounding box metrics, null (draw at
 * the line's middle).
 * Example: a 33 px line, ascent 17, descent 5 -> top + 5.5 + 17.
 */
export function baselineY(top, lineHeightPx, metrics) {
    const ascent = metrics.fontBoundingBoxAscent;
    const descent = metrics.fontBoundingBoxDescent;
    if (!(ascent >= 0) || !(descent >= 0)) return null;
    return top + (lineHeightPx - (ascent + descent)) / 2 + ascent;
}

/**
 * Writes the box of `text` in `look`, padding, border and halo included, as
 * whole device px [w, h] into out[at], out[at + 1]. One line per '\n'.
 * Example: "Ona" 18 device px wide in a look with padding 6 x 2, no border,
 * 11 px at line height 1.5, at 1 -> [30, 21] (16.5 + 4, rounded up).
 */
export function measureLabel(ctx, dpr, family, looks, look, text, out, at) {
    const o = look * LOOK_STRIDE;
    const lines = labelLines(text);
    let width = 0;
    let height = 0;
    for (let i = 0; i < lines.length; i++) {
        ctx.font = lineFont(looks, look, i, family, dpr);
        width = Math.max(width, ctx.measureText(lines[i]).width);
        height += lineHeight(looks, look, i);
    }
    const edgeX = looks[o + LOOK_PAD_X] + looks[o + LOOK_BORDER] + looks[o + LOOK_HALO_PX];
    const edgeY = looks[o + LOOK_PAD_Y] + looks[o + LOOK_BORDER] + looks[o + LOOK_HALO_PX];
    out[at] = Math.ceil(width + 2 * edgeX * dpr);
    out[at + 1] = Math.ceil((height + 2 * edgeY) * dpr);
}

/** measureLabel for the first `count` texts, text i in look lookOf[i], into out[2i]. */
export function measureLabels(ctx, dpr, family, looks, texts, lookOf, count, out) {
    for (let i = 0; i < count; i++) measureLabel(ctx, dpr, family, looks, lookOf[i], texts[i] ?? '', out, 2 * i);
}

function roundedRect(ctx, x, y, w, h, r) {
    ctx.beginPath();
    ctx.moveTo(x + r, y);
    ctx.arcTo(x + w, y, x + w, y + h, r);
    ctx.arcTo(x + w, y + h, x, y + h, r);
    ctx.arcTo(x, y + h, x, y, r);
    ctx.arcTo(x, y, x + w, y, r);
    ctx.closePath();
}

/**
 * Draws `text` in `look` into the device-px box (x, y, w, h): the rounded
 * fill, the border inside the box edge, then each line centred, the title
 * first, as the CSS chip lays them out. A look with a halo has it stroked
 * under each line.
 */
export function drawLabel(ctx, dpr, family, looks, look, text, x, y, w, h) {
    const o = look * LOOK_STRIDE;
    const border = looks[o + LOOK_BORDER] * dpr;
    const radius = Math.max(0, Math.min(looks[o + LOOK_RADIUS] * dpr, w / 2, h / 2));
    roundedRect(ctx, x, y, w, h, radius);
    ctx.fillStyle = cssRgba(looks[o + LOOK_FILL]);
    ctx.fill();
    if (border > 0) {
        roundedRect(ctx, x + border / 2, y + border / 2, w - border, h - border, Math.max(0, radius - border / 2));
        ctx.lineWidth = border;
        ctx.strokeStyle = cssRgba(looks[o + LOOK_STROKE]);
        ctx.stroke();
    }
    ctx.fillStyle = cssRgba(looks[o + LOOK_TEXT]);
    ctx.textAlign = 'center';
    const halo = looks[o + LOOK_HALO_PX] * dpr;
    if (halo > 0) {
        // Half of the stroke lies inside the letter.
        ctx.lineWidth = 2 * halo;
        ctx.lineJoin = 'round';
        ctx.strokeStyle = cssRgba(looks[o + LOOK_HALO]);
    }
    const lines = labelLines(text);
    let top = y + (looks[o + LOOK_PAD_Y] + looks[o + LOOK_BORDER] + looks[o + LOOK_HALO_PX]) * dpr;
    for (let i = 0; i < lines.length; i++) {
        const lh = lineHeight(looks, look, i) * dpr;
        if (lines[i].length > 0) {
            ctx.font = lineFont(looks, look, i, family, dpr);
            const baseline = baselineY(top, lh, ctx.measureText(lines[i]));
            ctx.textBaseline = baseline === null ? 'middle' : 'alphabetic';
            if (halo > 0) ctx.strokeText(lines[i], x + w / 2, baseline ?? top + lh / 2);
            ctx.fillText(lines[i], x + w / 2, baseline ?? top + lh / 2);
        }
        top += lh;
    }
}

/**
 * Draws placements (PLACEMENT_STRIDE doubles each: look, x, y, w, h) of
 * the first `count` texts into one canvas from `createCanvas(w, h)`, as
 * large as the slots reach from (0, 0). Returns that canvas (null with
 * nothing to draw).
 */
export function rasterizeLabels(createCanvas, dpr, family, looks, texts, placements, count) {
    if (count === 0) return null;
    let right = 1;
    let bottom = 1;
    for (let i = 0; i < count; i++) {
        const p = i * PLACEMENT_STRIDE;
        right = Math.max(right, placements[p + 1] + placements[p + 3] + PADDING);
        bottom = Math.max(bottom, placements[p + 2] + placements[p + 4] + PADDING);
    }
    const canvas = createCanvas(right, bottom);
    const ctx = canvas.getContext('2d');
    for (let i = 0; i < count; i++) {
        const p = i * PLACEMENT_STRIDE;
        drawLabel(ctx, dpr, family, looks, placements[p], texts[i] ?? '',
            placements[p + 1], placements[p + 2], placements[p + 3], placements[p + 4]);
    }
    return canvas;
}
