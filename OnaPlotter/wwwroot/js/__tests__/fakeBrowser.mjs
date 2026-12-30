// A page for the chart's renderer (js/gl/) under node:test: elements with
// listeners, classes and a box, a 2D canvas context, the document and window
// the renderer mounts into, and C#'s exports (GlExports) as a log of calls.

export class FakeElement {
    constructor(tag) {
        this.tagName = tag;
        this.children = [];
        this.listeners = new Map();
        this.style = {};
        this.attributes = {};
        this.className = '';
        this.innerHTML = '';
        this.textContent = '';
        this.offsetWidth = 120;
        this.offsetHeight = 40;
        this.rect = { left: 0, top: 0, width: 800, height: 600 };
        this.parent = null;
        const classes = new Set();
        this.classes = classes;
        this.classList = {
            add: (...c) => c.forEach((x) => classes.add(x)),
            remove: (...c) => c.forEach((x) => classes.delete(x)),
            toggle: (c, on) => (on ? classes.add(c) : classes.delete(c)),
            contains: (c) => classes.has(c),
        };
    }
    get parentElement() { return this.parent; }
    getBoundingClientRect() { return { ...this.rect }; }
    append(...els) { for (const e of els) { e.parent = this; this.children.push(e); } }
    prepend(e) { e.parent = this; this.children.unshift(e); }
    remove() { if (this.parent) this.parent.children = this.parent.children.filter((c) => c !== this); this.parent = null; }
    setAttribute(k, v) { this.attributes[k] = v; }
    removeAttribute(k) { delete this.attributes[k]; }
    addEventListener(type, fn) { this.listeners.set(type, fn); }
    removeEventListener(type, fn) { if (this.listeners.get(type) === fn) this.listeners.delete(type); }
    fire(type, e = {}) {
        let prevented = false;
        this.listeners.get(type)?.({ preventDefault() { prevented = true; }, ...e });
        return prevented;
    }
}

export function fake2d() {
    return { fillStyle: '#000000', measureText: (t) => ({ width: t.length * 6 }), save() {}, restore() {}, translate() {}, beginPath() {}, arc() {}, arcTo() {}, fill() {}, stroke() {}, fillText() {}, strokeText() {}, moveTo() {}, lineTo() {}, closePath() {}, setTransform() {}, clearRect() {}, lost: false, isContextLost() { return this.lost; } };
}

const NET_EXPORTS = [
    'Frame', 'Wake', 'NetworkOnline', 'RendererFailed', 'CameraStep', 'CameraEnd', 'CameraPanBy', 'CameraJump',
    'Pointer', 'PointerLeave', 'CancelInput', 'Resize', 'ReducedMotion', 'ZoomButton', 'TileLoaded', 'TileFailed', 'TileBytesReady', 'ContextLost', 'ContextRestored',
];

/** C#'s exports: each call goes to `calls` as [name, ...args], then to `onCall`. */
export function fakeNet(onCall = () => {}) {
    const net = { calls: [] };
    for (const name of NET_EXPORTS) {
        net[name] = (...args) => { net.calls.push([name, ...args]); onCall(name); };
    }
    return net;
}

/**
 * The page: <html>, <main>, and in it the element #map. The first canvas made
 * gives out `gl` (null: a browser without WebGL2), every one a 2D context.
 */
export function fakePage(gl) {
    const page = new FakeElement('main');
    const parent = new FakeElement('div');
    page.append(parent);
    const doc = new FakeElement('document');
    doc.visibilityState = 'visible';
    doc.documentElement = new FakeElement('html');
    doc.documentElement.append(page);
    // The page's first canvas, the chart's, and what it was asked for.
    const context = { canvas: null, attributes: null };
    const created = [];
    doc.createElement = (tag) => {
        const el = new FakeElement(tag);
        created.push(el);
        if (tag === 'canvas') {
            context.canvas ??= el;
            el.getContext = (kind, attrs) => {
                if (kind !== 'webgl2') return fake2d();
                context.attributes = attrs;
                return gl;
            };
        }
        return el;
    };
    doc.getElementById = (id) => (id === 'map' ? parent : null);
    const win = new FakeElement('window');
    const reducedMotion = Object.assign(new FakeElement('mql'), { matches: false });
    const ratioQueries = [];
    win.matchMedia = (media) => {
        if (media === '(prefers-reduced-motion: reduce)') return reducedMotion;
        const query = Object.assign(new FakeElement('mql'), { media });
        ratioQueries.push(query);
        return query;
    };
    return { doc, win, page, parent, created, reducedMotion, ratioQueries, context };
}
