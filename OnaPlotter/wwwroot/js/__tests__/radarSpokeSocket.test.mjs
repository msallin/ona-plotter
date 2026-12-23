// Tests for radarSpokeSocket.js: the spoke WebSocket's states, reconnect
// backoff, slow-link (1008) reopen, stale / silent-socket watchdog,
// pause / resume and the reports to C#. Driven directly with a fake
// WebSocket and mocked timers; no map, canvas or decoder is involved.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/radarSpokeSocket.test.mjs

import { test, beforeEach, after } from 'node:test';
import assert from 'node:assert/strict';

class FakeSocket {
    static all = [];
    static failNext = false;
    constructor(url) {
        if (FakeSocket.failNext) {
            FakeSocket.failNext = false;
            throw new Error('blocked');
        }
        this.url = url;
        this.closed = false;
        this.listeners = {};
        FakeSocket.all.push(this);
    }
    addEventListener(type, fn) { (this.listeners[type] ??= []).push(fn); }
    // The browser fires `close` later; tests fire it with fire().
    close() { this.closed = true; }
}
globalThis.WebSocket = FakeSocket;

const {
    RadarSpokeSocket, STALE_MS, DEAD_SOCKET_MS, THROUGHPUT_REOPEN_MS, REJECT, _internal,
} = await import('../radarSpokeSocket.js');

/** Fire a socket event the browser would raise. */
function fire(socket, type, ev = {}) {
    for (const fn of socket.listeners[type] ?? []) fn(ev);
}
const tooSlow = { code: 1008, reason: 'Client cannot keep up with data rate' };

const created = [];
/** A socket under test plus everything it told its owner and C#. */
function make(extra = {}) {
    const rec = { frames: [], lost: 0, states: [] };
    const host = {
        invokeMethodAsync(method, radarId, state) {
            rec.states.push(`${method}:${radarId}:${state}`);
            return Promise.resolve();
        },
    };
    const socket = new RadarSpokeSocket({
        radarId: 'r1', url: 'ws://radar/r1', spokesPerRevolution: 2048, host,
        onFrame: (buffer) => rec.frames.push(buffer),
        onPictureLost: () => { rec.lost++; },
        ...extra,
    });
    created.push(socket);
    rec.socket = socket;
    rec.stateNames = () => rec.states.map(s => s.split(':')[2]);
    return rec;
}

const destroyAll = () => { for (const s of created.splice(0)) s.destroy(); };
after(destroyAll);
beforeEach((t) => {
    destroyAll();
    FakeSocket.all = [];
    FakeSocket.failNext = false;
    t.mock.method(console, 'info', () => {});
    t.mock.method(console, 'warn', () => {});
});

test('connect opens a binary socket on the spoke URL and reports connecting', () => {
    const o = make();
    o.socket.connect();
    assert.equal(FakeSocket.all.length, 1);
    assert.equal(FakeSocket.all[0].url, 'ws://radar/r1');
    assert.equal(FakeSocket.all[0].binaryType, 'arraybuffer');
    assert.deepEqual(o.states, ['OnSpokeStreamState:r1:connecting']);
});

test('a socket created paused reports closed and opens on resume', () => {
    const o = make({ paused: true });
    o.socket.connect();
    assert.equal(FakeSocket.all.length, 0);
    assert.deepEqual(o.stateNames(), ['closed']);
    o.socket.resume();
    assert.equal(FakeSocket.all.length, 1);
    assert.deepEqual(o.stateNames(), ['closed', 'connecting']);
    o.socket.resume();
    assert.equal(FakeSocket.all.length, 1, 'resume is idempotent');
});

test('frames of the current socket reach the owner; a replaced socket is ignored', () => {
    const o = make();
    o.socket.connect();
    const first = FakeSocket.all[0];
    const data = new ArrayBuffer(3);
    fire(first, 'message', { data });
    assert.deepEqual(o.frames, [data]);
    assert.equal(o.socket.framesReceived, 1);

    o.socket.pause();
    o.socket.resume();
    fire(first, 'message', { data: new ArrayBuffer(1) });
    fire(first, 'close', { code: 1006 });
    assert.equal(o.frames.length, 1, 'late frame of the old socket dropped');
    assert.equal(o.socket.ws, FakeSocket.all[1]);
});

test('a close clears the picture, reports closed and backs off 3 s doubling to 60 s', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const o = make();
    o.socket.connect();
    // The server accepts the upgrade, then drops the socket: `open`
    // must not reset the ladder.
    fire(FakeSocket.all[0], 'open');
    fire(FakeSocket.all[0], 'close', { code: 1011 });
    assert.equal(o.lost, 1);
    assert.equal(o.socket.state, 'closed');
    assert.equal(o.socket.ws, null);
    const delays = [];
    for (let i = 0; i < 7; i++) {
        let waited = 0;
        while (FakeSocket.all.length === i + 1) { t.mock.timers.tick(1000); waited += 1000; }
        delays.push(waited);
        fire(FakeSocket.all.at(-1), 'open');
        fire(FakeSocket.all.at(-1), 'close', { code: 1006 });
    }
    assert.deepEqual(delays, [3000, 6000, 12000, 24000, 48000, 60000, 60000]);
});

test('the first message resets the backoff ladder', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const o = make();
    o.socket.connect();
    fire(FakeSocket.all[0], 'close', { code: 1006 });
    t.mock.timers.tick(3000);
    fire(FakeSocket.all[1], 'close', { code: 1006 });
    assert.equal(o.socket._reconnectMs, 12000);
    t.mock.timers.tick(6000);
    fire(FakeSocket.all[2], 'message', { data: new ArrayBuffer(0) });
    assert.equal(o.socket._reconnectMs, null);
    fire(FakeSocket.all[2], 'close', { code: 1006 });
    assert.equal(o.socket._reconnectMs, 6000, 'back at the bottom of the ladder');
});

test('a socket the browser refuses to create reports closed and retries', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    FakeSocket.failNext = true;
    const o = make();
    o.socket.connect();
    assert.equal(o.socket.ws, null);
    assert.equal(o.lost, 1);
    assert.deepEqual(o.stateNames(), ['closed']);
    t.mock.timers.tick(3000);
    assert.equal(FakeSocket.all.length, 1);
    assert.deepEqual(o.stateNames(), ['closed', 'connecting']);
});

test('a 1008 after accepted spokes keeps picture and state and reopens after 500 ms', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const o = make();
    o.socket.connect();
    o.socket.spokesAccepted = 3;
    o.socket.noteSpoke();
    o.socket.setState('live');
    const lastSpoke = o.socket.lastSpokeAt;
    fire(FakeSocket.all[0], 'close', tooSlow);
    assert.equal(o.lost, 0, 'picture kept');
    assert.equal(o.socket.state, 'live');
    assert.equal(o.socket.throughputReconnects, 1);
    t.mock.timers.tick(THROUGHPUT_REOPEN_MS - 1);
    assert.equal(FakeSocket.all.length, 1);
    t.mock.timers.tick(1);
    assert.equal(FakeSocket.all.length, 2);
    assert.deepEqual(o.stateNames(), ['connecting', 'live'], 'no connecting for the reopen');
    assert.equal(o.socket.lastSpokeAt, lastSpoke, 'the stale clock carries over');
    assert.equal(o.socket.spokesAccepted, 0, 'the new socket counts afresh');

    // A second slow drop warns no more and still reopens without backoff.
    o.socket.spokesAccepted = 1;
    fire(FakeSocket.all[1], 'close', tooSlow);
    t.mock.timers.tick(THROUGHPUT_REOPEN_MS);
    assert.equal(FakeSocket.all.length, 3);
    assert.equal(o.socket.throughputReconnects, 2);
    const slowWarnings = console.warn.mock.calls.filter(c => String(c.arguments[0]).includes('code 1008'));
    assert.equal(slowWarnings.length, 1);
});

test('a 1008 before any accepted spoke clears and backs off like any close', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const o = make();
    o.socket.connect();
    fire(FakeSocket.all[0], 'close', tooSlow);
    assert.equal(o.lost, 1);
    assert.equal(o.socket.state, 'closed');
    assert.equal(o.socket.throughputReconnects, 0);
    t.mock.timers.tick(THROUGHPUT_REOPEN_MS);
    assert.equal(FakeSocket.all.length, 1, 'no quick reopen');
});

test('the close log names code, reason, lifetime, frames and counts', (t) => {
    let clock = 1000;
    t.mock.method(performance, 'now', () => clock);
    const o = make();
    o.socket.connect();
    clock = 1200;
    fire(FakeSocket.all[0], 'open');
    fire(FakeSocket.all[0], 'message', { data: new ArrayBuffer(0) });
    o.socket.spokesAccepted = 4;
    clock = 2000;
    fire(FakeSocket.all[0], 'close', { code: 1011, reason: 'radar gone' });
    assert.deepEqual(console.info.mock.calls.at(-1).arguments, [
        '[radar] spoke socket closed', 'r1', 1011, 'radar gone', 'after', 800, 'ms,',
        1, 'frames,', 4, 'accepted,', 0, 'throughput reconnects']);
});

test('silence past STALE_MS clears the picture and reports stale, counted from spoke, open or attempt', (t) => {
    let clock = 1000;
    t.mock.method(performance, 'now', () => clock);
    const o = make();
    o.socket.connect();
    // Handshake never completes: counted from the attempt.
    o.socket.checkStale(1000 + STALE_MS);
    assert.equal(o.socket.state, 'connecting');
    o.socket.checkStale(1000 + STALE_MS + 1);
    assert.equal(o.socket.state, 'stale');
    assert.equal(o.lost, 1);

    // A spoke brings it back; the clock restarts from it.
    clock = 10_000;
    o.socket.noteSpoke();
    o.socket.setState('live');
    o.socket.checkStale(10_000 + STALE_MS);
    assert.equal(o.socket.state, 'live');
    o.socket.checkStale(10_000 + STALE_MS + 1);
    assert.equal(o.socket.state, 'stale');
});

test('an open socket counts silence from its open', (t) => {
    let clock = 1000;
    t.mock.method(performance, 'now', () => clock);
    const o = make();
    o.socket.connect();
    clock = 3000;
    fire(FakeSocket.all[0], 'open');
    o.socket.checkStale(3000 + STALE_MS);
    assert.equal(o.socket.state, 'connecting');
    o.socket.checkStale(3000 + STALE_MS + 1);
    assert.equal(o.socket.state, 'stale');
});

test('a stale socket silent past DEAD_SOCKET_MS is replaced at once, from the bottom of the ladder', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    let clock = 1000;
    t.mock.method(performance, 'now', () => clock);
    const o = make();
    o.socket.connect();
    fire(FakeSocket.all[0], 'open');
    o.socket._reconnectMs = 24_000;
    o.socket.checkStale(1000 + STALE_MS + 1);
    o.socket.checkStale(1000 + DEAD_SOCKET_MS);
    assert.equal(FakeSocket.all.length, 1, 'kept up to the limit');
    o.socket.checkStale(1000 + DEAD_SOCKET_MS + 1);
    assert.equal(FakeSocket.all.length, 2);
    assert.equal(FakeSocket.all[0].closed, true);
    assert.equal(o.socket.ws, FakeSocket.all[1]);
    assert.equal(o.socket._retryTimer, null, 'no backoff gap');
    assert.equal(o.socket._reconnectMs, null);
    assert.deepEqual(o.stateNames(), ['connecting', 'stale', 'connecting']);
    // The old socket's late close changes nothing.
    fire(FakeSocket.all[0], 'close', { code: 1006 });
    assert.equal(o.socket.state, 'connecting');
});

test('the replace log names the last refusal', (t) => {
    let clock = 1000;
    t.mock.method(performance, 'now', () => clock);
    const o = make();
    o.socket.connect();
    o.socket.framesReceived = 2;
    o.socket.noteAngle(4095);
    o.socket.noteRefused(REJECT.emptyData);
    o.socket.noteRefused(REJECT.angle, 2048);
    o.socket.checkStale(1000 + STALE_MS + 1);
    o.socket.checkStale(1000 + DEAD_SOCKET_MS + 1);
    assert.deepEqual(console.warn.mock.calls.at(-1).arguments, [
        '[radar] replacing silent spoke socket', 'r1', 'handshake never completed;',
        'silent', DEAD_SOCKET_MS + 1, 'ms,', 2, 'frames,', 0, 'accepted,', 2, 'dropped; last rejected:',
        'angle out of range (2048, spokesPerRevolution 2048, max angle seen 4095)']);
    assert.equal(o.socket.describeLastReject(), 'none', 'the replacement counts afresh');
    o.socket.noteReject(REJECT.noHeading);
    assert.equal(o.socket.describeLastReject(), 'no heading');
});

test('the note methods count spokes and name the last refusal', () => {
    const o = make();
    o.socket.connect();
    o.socket.noteAccepted();
    o.socket.noteAccepted();
    o.socket.noteAngle(10);
    o.socket.noteAngle(4095);
    o.socket.noteAngle(7);
    assert.equal(o.socket.spokesAccepted, 2);
    assert.equal(o.socket.maxAngleSeen, 4095, 'the largest angle seen');

    o.socket.noteRefused(REJECT.angle, 2048);
    o.socket.noteRefused(REJECT.emptyData);
    assert.equal(o.socket.spokesRejected, 2);
    assert.equal(o.socket.lastReject, REJECT.emptyData);
    assert.equal(o.socket.lastRejectAngle, 2048, 'kept by a refusal without an angle');

    // Frame-level refusals and unplaced spokes name a reason only.
    o.socket.noteReject(REJECT.emptyFrame);
    o.socket.noteReject(REJECT.noHeading);
    assert.equal(o.socket.spokesRejected, 2);
    assert.equal(o.socket.describeLastReject(), 'no heading');
});

test('a bad frame names the decode refusal and warns once per socket', () => {
    const o = make();
    o.socket.connect();
    const err = new Error('truncated');
    o.socket.noteBadFrame(err);
    o.socket.noteBadFrame(new Error('again'));
    assert.equal(o.socket.lastReject, REJECT.decode);
    const warns = console.warn.mock.calls.filter(c => c.arguments[0] === '[radar] bad spoke frame');
    assert.deepEqual(warns.map(c => c.arguments), [['[radar] bad spoke frame', 'r1', err]]);

    // A new socket warns afresh.
    o.socket.pause();
    o.socket.resume();
    o.socket.noteBadFrame(err);
    assert.equal(console.warn.mock.calls.filter(c => c.arguments[0] === '[radar] bad spoke frame').length, 2);
});

test('a skipped frame keeps a live stream alive; before the first spoke it proves nothing', (t) => {
    let clock = 1000;
    t.mock.method(performance, 'now', () => clock);
    const o = make();
    o.socket.connect();
    clock = 2000;
    o.socket.noteSkippedFrame();
    assert.equal(o.socket.lastSpokeAt, null);
    o.socket.noteSpoke();
    clock = 5000;
    o.socket.noteSkippedFrame();
    assert.equal(o.socket.lastSpokeAt, 5000);
});

test('pause closes the socket and its pending retry, clears and reports closed', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const o = make();
    o.socket.connect();
    fire(FakeSocket.all[0], 'close', { code: 1006 });
    assert.notEqual(o.socket._retryTimer, null);
    o.socket.pause();
    assert.equal(o.socket._retryTimer, null);
    t.mock.timers.tick(60_000);
    assert.equal(FakeSocket.all.length, 1, 'no reconnect while paused');

    o.socket.resume();
    assert.equal(FakeSocket.all.length, 2);
    o.socket.pause();
    assert.equal(FakeSocket.all[1].closed, true);
    assert.equal(o.socket.state, 'closed');
    // Its late close neither logs nor reconnects.
    const logs = console.info.mock.callCount();
    fire(FakeSocket.all[1], 'close', { code: 1005 });
    assert.equal(console.info.mock.callCount(), logs);
    assert.equal(o.socket._retryTimer, null);
});

test('a pause during the 1008 reopen wait opens nothing', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const o = make();
    o.socket.connect();
    o.socket.spokesAccepted = 1;
    fire(FakeSocket.all[0], 'close', tooSlow);
    o.socket.pause();
    t.mock.timers.tick(THROUGHPUT_REOPEN_MS);
    assert.equal(FakeSocket.all.length, 1);
});

test('states are reported on change only; a failing host never throws', () => {
    const o = make();
    o.socket.connect();
    o.socket.setState('connecting');
    o.socket.setState('live');
    o.socket.setState('live');
    assert.deepEqual(o.stateNames(), ['connecting', 'live']);
    o.socket.reportState();
    assert.deepEqual(o.stateNames(), ['connecting', 'live', 'live'], 'an explicit report repeats');

    for (const host of [
        { invokeMethodAsync() { throw new Error('disposed'); } },
        { invokeMethodAsync: () => Promise.reject(new Error('disposed')) },
        { invokeMethodAsync: () => undefined },
        null,
    ]) {
        const s = make({ host }).socket;
        assert.doesNotThrow(() => s.connect());
        assert.equal(s.state, 'connecting');
    }
});

test('a socket with no state yet reports nothing', () => {
    const o = make({ paused: true });
    o.socket.reportState();
    assert.deepEqual(o.states, []);
});

test('destroy closes for good: no reconnect, no reports', (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const o = make();
    o.socket.connect();
    fire(FakeSocket.all[0], 'close', { code: 1006 });
    o.socket.destroy();
    t.mock.timers.tick(60_000);
    assert.equal(FakeSocket.all.length, 1);
    o.socket.setState('live');
    o.socket.reportState();
    assert.deepEqual(o.stateNames(), ['connecting', 'closed']);
    o.socket.resume();
    o.socket.checkStale(Infinity);
    assert.equal(FakeSocket.all.length, 1);

    const p = make();
    p.socket.connect();
    p.socket.destroy();
    assert.equal(FakeSocket.all[1].closed, true);
    fire(FakeSocket.all[1], 'close', { code: 1005 });
    assert.equal(p.lost, 0, 'its late close clears nothing');
    p.socket.destroy();   // idempotent
});

test('one watchdog interval checks every live socket once a second, only while one lives', (t) => {
    t.mock.timers.enable({ apis: ['setInterval', 'setTimeout'] });
    assert.equal(_internal.liveSocketCount(), 0);
    assert.equal(_internal.watchdogRunning(), false);
    const a = make();
    const b = make();
    assert.equal(_internal.liveSocketCount(), 2);
    assert.equal(_internal.watchdogRunning(), true);
    const checks = { a: 0, b: 0 };
    a.socket.checkStale = () => { checks.a++; };
    b.socket.checkStale = () => { checks.b++; };
    t.mock.timers.tick(1000);
    assert.deepEqual(checks, { a: 1, b: 1 });

    a.socket.destroy();
    t.mock.timers.tick(1000);
    assert.deepEqual(checks, { a: 1, b: 2 });
    b.socket.destroy();
    assert.equal(_internal.watchdogRunning(), false);
    t.mock.timers.tick(5000);
    assert.deepEqual(checks, { a: 1, b: 2 });
});

test('a paused socket stays in the watchdog set, so the watchdog keeps running', (t) => {
    t.mock.timers.enable({ apis: ['setInterval', 'setTimeout'] });
    const o = make();
    o.socket.connect();
    o.socket.pause();
    assert.equal(_internal.liveSocketCount(), 1);
    assert.equal(_internal.watchdogRunning(), true);
    let checks = 0;
    o.socket.checkStale = () => { checks++; };
    t.mock.timers.tick(1000);
    assert.equal(checks, 1, 'checked while paused');
    o.socket.resume();
    t.mock.timers.tick(1000);
    assert.equal(checks, 2);
});

test('the watchdog marks a silent socket stale on its own', (t) => {
    t.mock.timers.enable({ apis: ['setInterval', 'setTimeout'] });
    const o = make();
    o.socket.connect();
    fire(FakeSocket.all[0], 'open');
    o.socket._openedAt = performance.now() - 10_000;
    t.mock.timers.tick(1000);
    assert.deepEqual(o.stateNames(), ['connecting', 'stale']);
});

for (const first of ['the watchdog', 'a frame']) {
    test(`a sleep with the page showing costs the picture once ${first} looks`, (t) => {
        // performance.now() stands still while the device sleeps.
        let wall = 1_000_000;
        t.mock.method(performance, 'now', () => 50_000);
        t.mock.method(Date, 'now', () => wall);
        t.mock.timers.enable({ apis: ['setInterval'] });
        const o = make();
        o.socket.connect();
        const ws = FakeSocket.all[0];
        const paint = () => { fire(ws, 'message', { data: new ArrayBuffer(1) }); o.socket.noteSpoke(); o.socket.setState('live'); };
        paint();
        wall += 1500; // a clock correction, no sleep
        t.mock.timers.tick(1000);
        assert.equal(o.lost, 0);

        wall += STALE_MS + 1;
        if (first === 'a frame') paint();
        else t.mock.timers.tick(1000);
        assert.equal(o.lost, 1);
        assert.deepEqual(o.stateNames(), ['connecting', 'live', 'stale', ...(first === 'a frame' ? ['live'] : [])]);
        paint();
        t.mock.timers.tick(1000);
        assert.equal(o.lost, 1);
        assert.equal(o.socket.state, 'live');
        assert.equal(FakeSocket.all.length, 1);
    });
}

test('a frame after a long sleep keeps its socket', (t) => {
    let wall = 1_000_000;
    t.mock.method(performance, 'now', () => 50_000);
    t.mock.method(Date, 'now', () => wall);
    const o = make();
    o.socket.connect();
    o.socket.noteSpoke();
    o.socket.setState('stale');
    wall += DEAD_SOCKET_MS + 1;
    fire(FakeSocket.all[0], 'message', { data: new ArrayBuffer(1) });
    assert.equal(o.frames.length, 1);
    assert.equal(FakeSocket.all.length, 1);
});
