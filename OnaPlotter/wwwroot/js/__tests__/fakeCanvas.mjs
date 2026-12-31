// A 2D canvas for node:test that keeps the picture, not the calls that made
// it: `canvas.layers` holds each fill, stroke and text painted, in order, as
// one line with all that decides how it looks. Like a browser's, its state is
// saved and restored, a value it cannot read leaves the one before, a path
// grows until the next beginPath, and a resize clears it.
//
//   fill #fff 0.9 M0,0 L4,0 Z          (0.9: the alpha, when not 1)
//   stroke #000 2px round M0,0 L4,0    (width; the joins, then the caps, when
//                                       not mitred and flat; "dash 4,2")
//   fillText #fff 700 11px x center "N" 14,18
//
// before the path, where there is one: "shadow <colour> <y>,<blur>", then
// "at <x>,<y> x<scale>" where the origin and the scale are not the canvas's
// `base`, and "clip <path>" for each clip.

import { rasterizeSprites, SHAPE_CIRCLE } from '../gl/glAtlas.js';

/** The px of a CSS font. Example: "700 23px x" -> 23. */
const fontPx = (font) => Number(/([\d.]+)px/.exec(font)[1]);

const round = (v) => Math.round(v * 1000) / 1000 + 0;
const isColor = (v) => typeof v === 'object' || /^(#[0-9a-f]{3,8}|rgba?\([^)]+\)|transparent)$/.test(v);
const positive = (v) => v > 0;
const oneOf = (...values) => (v) => values.includes(v);

// Each property of the state: what it starts as, and the values it takes.
const STATE = {
    fillStyle: ['#000000', isColor],
    strokeStyle: ['#000000', isColor],
    shadowColor: ['transparent', isColor],
    shadowBlur: [0, (v) => v >= 0],
    shadowOffsetX: [0, Number.isFinite],
    shadowOffsetY: [0, Number.isFinite],
    globalAlpha: [1, (v) => v >= 0 && v <= 1],
    lineWidth: [1, positive],
    lineJoin: ['miter', oneOf('miter', 'round', 'bevel')],
    lineCap: ['butt', oneOf('butt', 'round', 'square')],
    font: ['10px sans-serif', (v) => /[\d.]+px \S/.test(v)],
    letterSpacing: ['0px', (v) => /px$/.test(v)],
    textAlign: ['start', oneOf('start', 'left', 'center', 'right', 'end')],
    textBaseline: ['alphabetic', oneOf('alphabetic', 'middle', 'top', 'bottom')],
};

globalThis.Path2D = class { constructor(d) { this.d = d; } };

/**
 * `ascent` and `descent`: a font's bounding box, as measureText gives it in a
 * browser that has one. A text is half an em a character wide.
 */
export function createCanvas(width, height, { ascent, descent } = {}) {
    let layers, state, saved, path;
    const reset = () => {
        layers = [];
        saved = [];
        path = [];
        state = { x: 0, y: 0, scale: 1, dash: [], clips: [] };
        for (const [name, [initial]] of Object.entries(STATE)) state[name] = initial;
    };
    reset();

    const base = { x: 0, y: 0, scale: 1 };
    const paint = (op, style, detail, shape) => {
        const { globalAlpha, shadowColor, shadowBlur, shadowOffsetX, shadowOffsetY, clips } = state;
        const parts = [op, String(style), ...detail];
        if (globalAlpha !== 1) parts.push(globalAlpha);
        if (shadowColor !== 'transparent' && (shadowBlur || shadowOffsetX || shadowOffsetY)) {
            parts.push(`shadow ${shadowColor} ${round(shadowOffsetY)},${round(shadowBlur)}`);
        }
        const [x, y] = [round((state.x - base.x) / base.scale), round((state.y - base.y) / base.scale)];
        const scale = round(state.scale / base.scale);
        if (x || y || scale !== 1) parts.push(`at ${x},${y} x${scale}`);
        layers.push([...parts, ...clips.map((d) => `clip ${d}`), shape].join(' '));
    };
    const strokeDetail = () => [
        `${round(state.lineWidth)}px`,
        ...(state.lineJoin === 'miter' && state.lineCap === 'butt' ? [] : [state.lineJoin, state.lineCap]),
        ...(state.dash.length ? [`dash ${state.dash}`] : []),
    ];
    const textDetail = () => [
        state.font, state.textAlign, ...(state.textBaseline === 'alphabetic' ? [] : [state.textBaseline]),
        ...(state.letterSpacing === '0px' ? [] : [state.letterSpacing]),
    ];
    const shapeOf = (given) => (given ? given.d : path.join(' '));
    const at = (...points) => points.map(round).join(',');

    const ctx = {
        save() { saved.push({ ...state }); },
        restore() { state = saved.pop(); },
        translate(x, y) { state.x += x * state.scale; state.y += y * state.scale; },
        scale(x, y) {
            if (x !== y) throw new Error('canvas: scaled unevenly');
            state.scale *= x;
        },
        setLineDash(dash) { if (dash.every((v) => v >= 0)) state.dash = dash; },
        clip(given) { state.clips = [...state.clips, given.d]; },
        beginPath() { path = []; },
        moveTo(x, y) { path.push(`M${at(x, y)}`); },
        lineTo(x, y) { path.push(`L${at(x, y)}`); },
        arcTo(x1, y1, x2, y2, r) {
            if (!(r >= 0)) throw new DOMException('a negative radius', 'IndexSizeError');
            path.push(`T${at(x1, y1)} ${at(x2, y2)} r${round(r)}`);
        },
        arc(x, y, r, from, to) { path.push(`O${at(x, y)} r${round(r)}${to - from === 2 * Math.PI ? '' : ` ${from}..${to}`}`); },
        closePath() { path.push('Z'); },
        fill(given) { paint('fill', state.fillStyle, [], shapeOf(given)); },
        stroke(given) { paint('stroke', state.strokeStyle, strokeDetail(), shapeOf(given)); },
        fillText(text, x, y) { paint('fillText', state.fillStyle, textDetail(), `"${text}" ${at(x, y)}`); },
        strokeText(text, x, y) {
            paint('strokeText', state.strokeStyle, [...strokeDetail(), ...textDetail()], `"${text}" ${at(x, y)}`);
        },
        measureText: (text) => ({
            width: text.length * fontPx(state.font) * 0.5, fontBoundingBoxAscent: ascent, fontBoundingBoxDescent: descent,
        }),
        clearRect(x, y, w, h) {
            if (x || y || w !== width || h !== height) throw new Error('canvas: cleared in part');
            layers = [];
        },
        createRadialGradient: (...circles) => {
            const stops = [];
            return {
                addColorStop(offset, color) {
                    if (!isColor(color)) throw new DOMException(`no colour: ${color}`, 'SyntaxError');
                    stops.push(`${offset} ${color}`);
                },
                toString: () => `radial(${circles}: ${stops.join('; ')})`,
            };
        },
        /** Set by the test: the browser dropped this context. */
        lost: false,
        isContextLost() { return this.lost; },
    };
    for (const [name, [, takes]] of Object.entries(STATE)) {
        Object.defineProperty(ctx, name, {
            get: () => state[name],
            set: (value) => { if (takes(value)) state[name] = value; },
        });
    }
    return {
        get width() { return width; },
        set width(v) { width = v; reset(); },
        get height() { return height; },
        set height(v) { height = v; reset(); },
        getContext: (kind) => (kind === '2d' ? ctx : null),
        get layers() { return layers; },
        /** What `layers` give an origin and a scale against. */
        base,
    };
}

/**
 * What the sprite of `spec` (SpriteSpec's record, the rest 0) paints in a
 * square of `side` CSS px at `dpr`, in CSS px (but for the shadows) from its
 * middle, or from `corner` px left of and above that. It is the last of a
 * sheet with another alike and a plain disc before it, so what the first left
 * behind would show, and what is read from the record before its own.
 */
export function spriteLayers(side, spec, { dpr = 1, corner = 0 } = {}) {
    const record = Array.from({ length: 10 }, (_, k) => spec[k] ?? 0);
    const disc = [SHAPE_CIRCLE, side, 0, -1, 0, 0, 0, 0, 0, 0];
    const px = side * dpr;
    const canvas = rasterizeSprites((w, h) => {
        const sheet = createCanvas(w, h);
        Object.assign(sheet.base, { x: 2 * px + 3 + px / 2 - corner * dpr, y: 1 + px / 2 - corner * dpr, scale: dpr });
        return sheet;
    }, 3 * px + 4, px + 2, dpr, Float64Array.from([...record, ...disc, ...record]),
    Float64Array.of(1, 1, px, px, px + 2, 1, px, px, 2 * px + 3, 1, px, px));
    // The disc is one layer.
    return canvas.layers.slice((canvas.layers.length + 1) / 2);
}
