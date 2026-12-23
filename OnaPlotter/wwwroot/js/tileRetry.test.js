// Tests for tileRetry.js and chartNativeZoom.js on stand-ins for the
// layer, its <img> tiles and the page.
// Run with: node --test OnaPlotter/wwwroot/js/tileRetry.test.js

import { afterEach, beforeEach, describe, it, mock } from 'node:test';
import assert from 'node:assert/strict';

import { calibrateNativeZoom } from './chartNativeZoom.js';
import { FIRST_WAIT_MS, HUNG_KEPT_MS, LONGEST_WAIT_MS, retryFailedTiles } from './tileRetry.js';

/** Counts its listeners, so a test sees them gone. */
class Page extends EventTarget {
    listeners = 0;
    hidden = false;
    addEventListener(...args) { this.listeners++; super.addEventListener(...args); }
    removeEventListener(...args) { this.listeners--; super.removeEventListener(...args); }
}

/** What the URLs of the running test start with: which ones hung is
 *  remembered for as long as the page lives. */
let base = '';
let tests = 0;

/** An <img>: every assignment of src asks for it, and drops what it asked for
 *  before. `asked` holds the URLs, without `base`. */
class Img extends EventTarget {
    asked = [];
    complete = true;
    set src(url) { this.asked.push(url.replace(base, '')); this.complete = false; }
    get src() { return this.asked.length > 0 ? base + this.asked.at(-1) : ''; }
}

/** An L.TileLayer: events, options and one tile per ask(). */
class Layer {
    _handlers = {};
    _map = null;
    _tiles = [];
    options = { minZoom: 1, maxNativeZoom: 14 };
    /** The maxNativeZoom at each new choice of the tile zoom. */
    resets = [];
    on(name, fn) { (this._handlers[name] ??= []).push(fn); }
    fire(name, ev = {}) { for (const fn of this._handlers[name] ?? []) fn(ev); }
    _resetView() { this.resets.push(this.options.maxNativeZoom); }
    add() { this._map = {}; this.fire('add'); return this; }
    remove() {
        this._map = null;
        for (const tile of this._tiles.splice(0)) this.fire('tileunload', { tile });
        this.fire('remove');
    }
    ask(url) {
        const tile = new Img();
        Object.assign(tile, { crossOrigin: 'anonymous', referrerPolicy: 'origin' });
        tile.src = base + url;
        this._tiles.push(tile);
        this.fire('tileloadstart', { tile });
        return tile;
    }
    fail(tile, z = 3) { tile.complete = true; this.fire('tileerror', { tile, coords: { z } }); }
    load(tile) { tile.complete = true; tile.dispatchEvent(new Event('load')); this.fire('tileload', { tile }); }
    /** Two new tiles at the cap fail. */
    failCap() {
        const z = this.options.maxNativeZoom;
        for (const x of [1, 2]) this.fail(this.ask(`${z}/${x}`), z);
    }
}

let layers;
const onMap = (setUp) => {
    const layer = new Layer();
    setUp(layer);
    layers.push(layer.add());
    return layer;
};
const show = (hidden = false) => {
    document.hidden = hidden;
    document.dispatchEvent(new Event('visibilitychange'));
};
const online = () => window.dispatchEvent(new Event('online'));
/** Second by second: a timer set within a tick() counts from its end. */
const passes = (seconds) => { for (let i = 0; i < seconds; i++) mock.timers.tick(1000); };

beforeEach(() => {
    layers = [];
    base = `test${++tests}/`;
    globalThis.document = new Page();
    globalThis.window = new Page();
    mock.timers.enable({ apis: ['setTimeout', 'Date'] });
});
afterEach(() => {
    for (const layer of layers) if (layer._map) layer.remove();
    mock.timers.reset();
    delete globalThis.document;
    delete globalThis.window;
    delete globalThis.Image;
});

describe('retryFailedTiles', () => {
    it('asks for a failed tile again on the show, and until it loads', () => {
        const layer = onMap((l) => retryFailedTiles(l));
        const [bad, good] = [layer.ask('a'), layer.ask('b')];
        layer.fail(bad);
        layer.load(good);
        show(true);
        assert.deepEqual(bad.asked, ['a']);
        show();
        assert.deepEqual(bad.asked, ['a', 'a#1']);
        layer.fail(bad);
        mock.timers.tick(FIRST_WAIT_MS);
        assert.deepEqual(bad.asked, ['a', 'a#1', 'a#2']);
        layer.load(bad);
        mock.timers.tick(10 * LONGEST_WAIT_MS);
        show();
        assert.equal(bad.asked.length, 3);
        assert.equal(good.asked.length, 1);
    });

    it('asks again without any event, after waits that double', () => {
        const layer = onMap((l) => retryFailedTiles(l));
        const bad = layer.ask('a');
        layer.fail(bad);
        for (const seconds of [5, 10, 20, 40, 80, 160, 240, 240]) {
            const before = bad.asked.length;
            mock.timers.tick(seconds * 1000 - 1);
            assert.equal(bad.asked.length, before, `before ${seconds} s`);
            mock.timers.tick(1);
            assert.equal(bad.asked.length, before + 1, `after ${seconds} s`);
            layer.fail(bad);
        }
    });

    it('a newly failed tile changes nothing for the others', () => {
        const layer = onMap((l) => retryFailedTiles(l));
        const old = layer.ask('a');
        layer.fail(old);
        passes(5);
        layer.fail(old);
        passes(6);
        const late = layer.ask('b');
        layer.fail(late);
        passes(4);
        assert.deepEqual([old.asked.length, late.asked.length], [3, 1]);
        passes(1);
        assert.deepEqual([old.asked.length, late.asked.length], [3, 2]);
    });

    it('leaves a request on its way alone at first, and drops it after a wait of 40 s', () => {
        const layer = onMap((l) => retryFailedTiles(l));
        const bad = layer.ask('a');
        layer.fail(bad);
        passes(5 + 10 + 20);
        assert.deepEqual(bad.asked, ['a', 'a#1']);
        passes(40);
        assert.deepEqual(bad.asked, ['a', 'a#1', 'a?ona-retry=2']);
    });

    it('drops a first request that hangs, on the show and after a wait of 40 s', () => {
        const layer = onMap((l) => retryFailedTiles(l));
        const slow = layer.ask('a');
        passes(5 + 10 + 20 + 39);
        assert.deepEqual(slow.asked, ['a']);
        passes(1);
        assert.deepEqual(slow.asked, ['a', 'a?ona-retry=1']);
        show();
        assert.deepEqual(slow.asked, ['a', 'a?ona-retry=1', 'a?ona-retry=2']);
        layer.load(slow);
        show();
        passes(LONGEST_WAIT_MS / 1000);
        assert.equal(slow.asked.length, 3);
    });

    it('counts the waits from the first failure, however late it comes', () => {
        const layer = onMap((l) => retryFailedTiles(l));
        const bad = layer.ask('a');
        passes(30);
        layer.fail(bad);
        passes(4);
        assert.deepEqual(bad.asked, ['a']);
        passes(1);
        assert.deepEqual(bad.asked, ['a', 'a#1']);
    });

    it('keeps a URL of its own once a request hung, whose URL may be stuck', () => {
        const layer = onMap((l) => retryFailedTiles(l));
        const bad = layer.ask('a?key=1');
        show();
        layer.fail(bad);
        passes(5);
        assert.deepEqual(bad.asked, ['a?key=1', 'a?key=1&ona-retry=1', 'a?key=1&ona-retry=2']);
    });

    it('drops at once a new tile\'s request for a URL that is stuck, until the URL loads', () => {
        const layer = onMap((l) => retryFailedTiles(l));
        const first = layer.ask('a');
        show();
        layer.load(first);
        const again = layer.ask('a');
        // 1 may be stuck too.
        assert.deepEqual(again.asked, ['a', 'a?ona-retry=2']);
        const other = layer.ask('b');
        assert.deepEqual(other.asked, ['b']);
        // Refused with the parameter, it is asked for without, and loads.
        for (const seconds of [5, 10, 20]) {
            layer.fail(again);
            passes(seconds);
        }
        assert.deepEqual(again.asked.slice(2), ['a?ona-retry=3', 'a?ona-retry=4', 'a#5']);
        layer.load(again);
        assert.deepEqual(layer.ask('a').asked, ['a']);
    });

    it('forgets a URL that hung when it loads as it is, and after a while', () => {
        const layer = onMap((l) => retryFailedTiles(l));
        for (const url of ['a', 'b']) layer.ask(url);
        show();
        for (const tile of layer._tiles) layer.load(tile);
        const cached = new Img();
        cached.src = `${base}a`;
        cached.complete = true;
        layer.fire('tileloadstart', { tile: cached });
        layer.load(cached);
        assert.deepEqual(layer.ask('a').asked, ['a']);

        assert.equal(layer.ask('b').asked.length, 2);
        layer.remove();
        mock.timers.tick(HUNG_KEPT_MS);
        assert.deepEqual(layer.add().ask('b').asked, ['b']);
    });

    it('forgets a URL that hung after a while, however often it is shown meanwhile', () => {
        const layer = onMap((l) => retryFailedTiles(l));
        layer.ask('a');
        show();
        layer.load(layer._tiles.at(-1));
        mock.timers.tick(HUNG_KEPT_MS - 1);
        const again = layer.ask('a');
        assert.deepEqual(again.asked, ['a', 'a?ona-retry=2']);
        layer.load(again);
        mock.timers.tick(1);
        assert.deepEqual(layer.ask('a').asked, ['a']);
    });

    it('goes back to the parameter when the URL without it fails', () => {
        const layer = onMap((l) => retryFailedTiles(l));
        const bad = layer.ask('a');
        show();
        for (const seconds of [5, 10, 20, 40]) {
            layer.fail(bad);
            passes(seconds);
        }
        assert.deepEqual(bad.asked.slice(1), ['a?ona-retry=1', 'a?ona-retry=2',
            'a?ona-retry=3', 'a#4', 'a?ona-retry=5']);
    });

    for (const [name, event] of [['the show', show], ['online', online]]) {
        it(`on ${name} drops a retry that hangs, and starts the waits over`, () => {
            const layer = onMap((l) => retryFailedTiles(l));
            const bad = layer.ask('a');
            layer.fail(bad);
            passes(5);
            event();
            assert.deepEqual(bad.asked, ['a', 'a#1', 'a?ona-retry=2']);
            layer.fail(bad);
            passes(5);
            assert.equal(bad.asked.length, 4);
        });
    }

    it('asks for nothing while the page is hidden', () => {
        const layer = onMap((l) => retryFailedTiles(l));
        const [before, during] = [layer.ask('a'), layer.ask('b')];
        layer.fail(before);
        show(true);
        layer.fail(during);
        mock.timers.tick(LONGEST_WAIT_MS);
        assert.deepEqual([before.asked.length, during.asked.length], [1, 1]);
    });

    for (const gone of ['tileunload', 'tileabort']) {
        it(`leaves a tile alone after ${gone}`, () => {
            const layer = onMap((l) => retryFailedTiles(l));
            const bad = layer.ask('a');
            layer.fail(bad);
            layer.fire(gone, { tile: bad });
            show();
            passes(5);
            assert.equal(bad.asked.length, 1);
        });
    }

    it('listens to the page while the layer is on a map', () => {
        const layer = onMap((l) => retryFailedTiles(l));
        const bad = layer.ask('a');
        layer.fail(bad);
        layer.remove();
        assert.equal(document.listeners + window.listeners, 0);
        mock.timers.tick(LONGEST_WAIT_MS);
        layer.add();
        show();
        assert.equal(bad.asked.length, 1, 'its tiles went with it');
        assert.equal(document.listeners + window.listeners, 2);
    });
});

describe('calibrateNativeZoom', () => {
    /** The <img>s that ask for given-up levels: two for each. */
    let probes;
    const chart = () => onMap((layer) => calibrateNativeZoom(layer, 'chart'));
    const probeOf = (url) => probes.find((img) => img.asked.at(-1).startsWith(`${url}#`));
    const loads = (url) => { const img = probeOf(url); img.complete = true; img.dispatchEvent(new Event('load')); img.onload(); };
    const fails = (url) => { probeOf(url).complete = true; };
    const asked = () => probes.flatMap((img) => img.asked).map((url) => url.replace(/(#|\?ona-retry=)\d+$/, ''));

    beforeEach(() => {
        probes = [];
        mock.method(console, 'warn', () => {});
        mock.method(console, 'info', () => {});
        globalThis.L = { Util: { emptyImageUrl: 'empty' } };
        globalThis.Image = class extends Img {
            constructor() { super(); probes.push(this); }
        };
    });
    afterEach(() => {
        mock.restoreAll();
        delete globalThis.L;
    });

    it('lowers the cap once two tiles fail at it, not by one failing twice', () => {
        const layer = chart();
        const bad = layer.ask('14/1');
        layer.fail(bad, 14);
        show();
        layer.fail(bad, 14);
        layer.fail(layer.ask('14/1'), 14); // the next copy of the world
        layer.fail(layer.ask('12/1'), 12);
        assert.equal(layer.options.maxNativeZoom, 14);
        layer.fail(layer.ask('14/2'), 14);
        assert.equal(layer.options.maxNativeZoom, 13);
        assert.deepEqual(layer.resets, [13]);
        layer.fail(layer.ask('13/1'), 13);
        assert.equal(layer.options.maxNativeZoom, 13);
    });

    it('puts back a level that loads again, and the ones below with it', () => {
        const layer = chart();
        for (let i = 0; i < 3; i++) layer.failCap();
        assert.equal(layer.options.maxNativeZoom, 11);

        show();
        assert.deepEqual(asked(), ['14/1', '14/2', '13/1', '13/2', '12/1', '12/2']);
        loads('13/2');
        assert.equal(layer.options.maxNativeZoom, 13);
        assert.deepEqual(probes[2].asked, ['13/1#1', 'empty'], 'no longer needed');
        assert.deepEqual(layer.resets, [13, 12, 11, 13]);

        // 14 is still given up.
        const before = asked().length;
        fails('14/1');
        fails('14/2');
        passes(5);
        assert.equal(asked().length, before + 2);
        loads('14/1');
        assert.equal(layer.options.maxNativeZoom, 14);
    });

    it('either tile puts the level back, without any event and while the other hangs', () => {
        for (const url of ['14/1', '14/2']) {
            probes = [];
            const layer = chart();
            layer.failCap();
            passes(5);
            loads(url);
            assert.equal(layer.options.maxNativeZoom, 14);
        }
    });

    it('asks anew on the show for a level whose request hangs', () => {
        chart().failCap();
        passes(5);
        show();
        assert.deepEqual(probes.map((img) => img.asked),
            [['14/1#1', '14/1?ona-retry=3'], ['14/2#1', '14/2?ona-retry=3']]);
    });

    it('counts a tile that failed after it hung as the tile it is', () => {
        const layer = chart();
        const slow = layer.ask('14/1');
        show();
        layer.fail(slow, 14);
        layer.fail(layer.ask('14/1'), 14); // the next copy of the world
        assert.equal(layer.options.maxNativeZoom, 14);
        layer.fail(layer.ask('14/2'), 14);
        show();
        assert.deepEqual(asked(), ['14/1', '14/2']);
    });

    it('asks for a given-up level as the layer asked for its tiles', () => {
        chart().failCap();
        assert.deepEqual(probes.map((img) => [img.crossOrigin, img.referrerPolicy]),
            [['anonymous', 'origin'], ['anonymous', 'origin']]);
    });

    it('asks for a given-up level on its own waits, however many follow', () => {
        const layer = chart();
        layer.failCap();
        passes(4);
        layer.failCap();
        passes(1);
        assert.deepEqual(asked(), ['14/1', '14/2']);
        passes(4);
        assert.deepEqual(asked(), ['14/1', '14/2', '13/1', '13/2']);
    });

    it('puts a level back on a chart that is off the map', () => {
        const layer = chart();
        layer.failCap();
        show();
        layer.remove();
        loads('14/1');
        assert.equal(layer.options.maxNativeZoom, 14);
        assert.deepEqual(layer.resets, [13]);
    });

    it('a chart back on the map goes on asking for what lowered its cap', () => {
        const layer = chart();
        layer.failCap();
        layer.remove();
        mock.timers.tick(LONGEST_WAIT_MS);
        assert.deepEqual(asked(), []);
        layer.add();
        passes(5);
        loads('14/1');
        assert.equal(layer.options.maxNativeZoom, 14);
    });
});
