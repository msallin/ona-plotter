// The browser measure-map.mjs drives, as far as it asks: a page that runs
// what it is handed here, on a chart that follows the fingers, with frames
// 100 ms apart and no waiting.

/**
 * @param t       the test, which gets its globals back
 * @param follow  'off', 'on', 'waiting' or 'stuck'
 * @param holds   the chart does not move
 * @param breaksAtFrame  the chart's handle throws from this frame on
 * @param onFrame called after each frame
 */
export function fakeBrowser(t, { follow = 'off', holds = false, breaksAtFrame = Infinity, onFrame = () => {} } = {}) {
    const log = [];
    const storage = new Map();
    const fingers = new Map();
    let camera = [50, 5, 10, 0];
    let turning = false;
    let frames = 0;
    let now = 0;

    const span = () => {
        const [a, b] = [...fingers.values()];
        return Math.abs(a - b);
    };
    const canvas = {
        getBoundingClientRect: () => ({ x: 200, y: 100, width: 1080, height: 700 }),
        // One finger drags the chart, two zoom it: fingers that came down on
        // it and that page and chart may take.
        dispatchEvent({ type, pointerId, pointerType, clientX, clientY, buttons, bubbles, cancelable }) {
            const lifted = type === 'pointerup' || type === 'pointercancel';
            if (!lifted && type !== 'pointerdown' && type !== 'pointermove') throw new Error(`no such event: ${type}`);
            if (pointerType !== 'touch' || buttons !== (lifted ? 0 : 1) || !bubbles || !cancelable) return;
            const inside = clientX >= 200 && clientX <= 1280 && clientY >= 100 && clientY <= 800;
            if (type === 'pointerdown' ? !inside : !fingers.has(pointerId)) return;
            const before = fingers.get(pointerId);
            const apart = fingers.size === 2 ? span() : 0;
            if (lifted) fingers.delete(pointerId);
            else fingers.set(pointerId, clientX);
            if (holds || type !== 'pointermove') return;
            if (fingers.size === 2) camera[2] += Math.log2(span() / apart);
            else camera[1] -= (clientX - before) * 360 / (256 * 2 ** camera[2]);
        },
    };
    const map = {
        cameraInto(out) {
            if (frames >= breaksAtFrame) throw new Error('the chart is gone');
            out.set(camera);
        },
        setView(lat, lon, zoom) {
            log.push(`view ${lat},${lon},${zoom}`);
            if (!holds) camera = [lat, lon, zoom, camera[3]];
        },
        setCamera(...to) {
            if (!to.every(Number.isFinite)) throw new Error(`no camera: ${to}`);
            turning = true;
            if (!holds) camera = to;
        },
        endCamera: () => { turning = false; },
    };

    const globals = {
        window: { __onaMap: map, cancelAnimationFrame: clearImmediate },
        document: { querySelector: () => canvas },
        localStorage: { setItem: (name, value) => storage.set(name, value) },
        PointerEvent: class {
            constructor(type, init) {
                Object.assign(this, init, { type });
            }
        },
        requestAnimationFrame: frame => setImmediate(() => {
            frames++;
            frame(now += 100);
            onFrame();
        }),
    };
    const saved = Object.keys(globals).map(name => [name, Object.getOwnPropertyDescriptor(globalThis, name)]);
    for (const [name, value] of Object.entries(globals)) {
        Object.defineProperty(globalThis, name, { value, configurable: true, writable: true });
    }
    t.after(() => {
        for (const [name, was] of saved) {
            if (was) Object.defineProperty(globalThis, name, was);
            else delete globalThis[name];
        }
    });

    let following = follow;
    const followButton = {
        getAttribute: async (name) => name === 'class' && `ctrl-btn${following === 'on' || following === 'stuck' ? ' active' : ''}`
            + `${following === 'waiting' ? ' ctrl-btn-waiting' : ''}`,
        click: async () => {
            if (following === 'stuck') return;
            following = following === 'off' ? 'on' : 'off';
            log.push(`follow ${following}`);
        },
    };
    const initScripts = [];
    const page = {
        addInitScript: async (script, arg) => { initScripts.push(() => script(arg)); },
        goto: async (url) => {
            log.push(`goto ${url}`);
            for (const script of initScripts) script();
        },
        waitForFunction: async (ready) => { if (!ready()) throw new Error('the page has no chart'); },
        waitForTimeout: async (ms) => { log.push(`wait ${ms}`); },
        evaluate: async (script, arg) => script(arg),
        locator: () => followButton,
        context: () => ({
            newCDPSession: async () => ({
                send: async (method, { rate }) => {
                    if (method !== 'Emulation.setCPUThrottlingRate') throw new Error(`no such command: ${method}`);
                    log.push(`cpu ${rate}`);
                },
            }),
        }),
    };
    const browser = {
        contexts: () => [{ pages: () => [page] }],
        newPage: async ({ viewport, ignoreHTTPSErrors }) => {
            log.push(`page ${viewport.width}x${viewport.height}${ignoreHTTPSErrors ? ', any certificate' : ''}`);
            return page;
        },
        close: async () => { log.push('close'); },
    };
    const chromium = {
        launch: async () => { log.push('launch'); return browser; },
        connectOverCDP: async (url) => { log.push(`connect ${url}`); return browser; },
    };
    return { chromium, log, storage, camera: () => camera, fingers: () => [...fingers.keys()], turning: () => turning };
}
