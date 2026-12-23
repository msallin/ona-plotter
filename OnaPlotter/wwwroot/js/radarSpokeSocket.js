// Engine-free spoke stream of one radar overlay: the binary WebSocket,
// its reconnect policy, the stream state reported to C# and the shared
// stale watchdog. Frames are handed to the owner (radarLayer.js) to
// decode and paint; this module never touches a map or a canvas.
//
// Design:
//   * A picture never outlives its data: a socket close, a page
//     pause, or 5 s without a spoke on an open socket asks the owner to
//     clear the picture (onPictureLost). Each socket reports its stream
//     state (connecting, live, stale, closed, noHeading, noFix; dropped when a
//     failing map takes the overlay down) to C# through cfg.host
//     (JsRadarOverlayHost.OnSpokeStreamState, whose strings these are).
//   * A closed socket reconnects with an exponential backoff (3 s
//     doubling to 60 s), reset by the first message, not by `open`.
//   * A socket that stays silent for 30 s (accepted, or stuck in its
//     handshake) is replaced at once, without a backoff gap.
//   * A socket the server closes as too slow (1008) after delivering
//     spokes keeps the picture and state and reopens after 500 ms;
//     the stale watchdog still blanks it 5 s after the last spoke.
//   * Each socket counts frames, accepted and refused spokes and the
//     last refusal reason (integers, reset per socket, no per-frame
//     logging). Its close (info) and a silent-socket replacement (warn)
//     log them, so console output tells why a socket churns. The owner
//     reports spokes through the note* methods while it decodes.
//   * One watchdog interval serves every live socket: started with the
//     first, stopped with the last, so an idle chart runs no timer.
//   * Times are clock(): performance.now() plus what it missed while the
//     device slept. A wall clock set forward (GPS / NTP) reads as a
//     sleep once: the picture goes until the next spoke.

// No spoke for this long on a socket (open, or still in its handshake)
// clears the picture and reports `stale`. A radar turns at 12-48 RPM,
// so 5 s is at least one full revolution missed.
export const STALE_MS = 5000;

// A socket that stays silent for this long - accepted by the server, or
// still in a handshake that never completes - is replaced by a fresh
// one at once: a half-open link (wifi roam, a relay that died without a
// FIN) never fires `close`, and a handshake on a dead link only gives
// up at the browser's TCP timeout (75-120 s). A warming radar sends no
// spokes either, yet its open socket is what tells mayara someone
// watches the antenna (AutoStandby holds a watched radar up), so the
// replacement opens without a backoff gap and the receiver stays
// attached, bar the handshake, until transmit begins.
export const DEAD_SOCKET_MS = 30_000;

// How often the shared watchdog looks for stale sockets.
const WATCHDOG_INTERVAL_MS = 1000;

// Close code signalk-server's binary stream manager sends when the
// client falls behind (ws.bufferedAmount above 256 KB for more than 30
// frames in a row: "Client cannot keep up with data rate"), e.g. on a
// slow relay. Spokes were flowing, so the server is fine: the overlay
// keeps its picture and state and reopens after THROUGHPUT_REOPEN_MS,
// without the backoff, while each socket keeps delivering spokes.
const CLOSE_TOO_SLOW = 1008;
export const THROUGHPUT_REOPEN_MS = 500;

// Why the current socket's last refused spoke (or frame) painted
// nothing; named in the close / replace logs so a churning socket says
// whether spokes arrived and why they never reached the canvas.
export const REJECT = Object.freeze({
    decode: 'decode error',
    emptyFrame: 'frame without spokes',
    emptyData: 'empty data',
    angle: 'angle out of range',
    noHeading: 'no heading',
});

// Sockets the watchdog checks: every RadarSpokeSocket from construction
// to destroy, paused or not.
const liveSockets = new Set();

// Interval handle of the stale watchdog; set only while a socket lives.
let watchdogTimer = null;

// The wall clock ran this much further than performance.now() between two
// looks: the device slept (or the clock was set forward). Less is what a
// clock correction does.
const SLEPT_MS = 2000;

// The last look at both clocks and the sleep seen since the watchdog
// started; see startClock.
let lastMono = 0;
let lastWall = 0;
let sleptMs = 0;

function startClock() {
    lastMono = performance.now();
    lastWall = Date.now();
    sleptMs = 0;
}

/** Milliseconds on a clock that runs on while the device sleeps, which
 *  performance.now() does not everywhere. The watchdog reads it every
 *  second, so a sleep is seen as one jump. */
function clock() {
    const mono = performance.now();
    const wall = Date.now();
    const missed = (wall - lastWall) - (mono - lastMono);
    if (missed >= SLEPT_MS) sleptMs += missed;
    lastMono = mono;
    lastWall = wall;
    return mono + sleptMs;
}

function syncWatchdog() {
    if (liveSockets.size > 0 && watchdogTimer === null) {
        startClock();
        watchdogTimer = setInterval(checkAllStale, WATCHDOG_INTERVAL_MS);
    } else if (liveSockets.size === 0 && watchdogTimer !== null) {
        clearInterval(watchdogTimer);
        watchdogTimer = null;
    }
}

function checkAllStale() {
    const now = clock();
    for (const socket of liveSockets) socket.checkStale(now);
}

/** Tests: how many sockets the watchdog serves, and whether it runs. */
export const _internal = {
    liveSocketCount: () => liveSockets.size,
    watchdogRunning: () => watchdogTimer !== null,
};

/**
 * One radar's spoke stream. Create it, then connect(); destroy() it
 * with its overlay.
 */
export class RadarSpokeSocket {
    /**
     * @param {object} cfg
     * @param {string} cfg.radarId              named in the logs and reports
     * @param {string} cfg.url                  absolute ws:// spoke URL
     * @param {number} cfg.spokesPerRevolution  named in the refusal log
     * @param {boolean} [cfg.paused]            page hidden: no socket until resume
     * @param {{invokeMethodAsync: Function}|null} [cfg.host] receives
     *                                          OnSpokeStreamState(radarId, state)
     * @param {(buffer: ArrayBuffer) => void} cfg.onFrame  every frame of
     *                                          the current socket
     * @param {() => void} cfg.onPictureLost    the picture must be cleared
     */
    constructor(cfg) {
        this.radarId = cfg.radarId;
        this.url = cfg.url;
        this.spokes = cfg.spokesPerRevolution;
        this.paused = !!cfg.paused;
        this.host = cfg.host ?? null;
        this._onFrame = cfg.onFrame;
        this._onPictureLost = cfg.onPictureLost;

        this.ws = null;
        this.destroyed = false;
        this._retryTimer = null;
        // Reconnect delay for the next attempt; null = start of the
        // ladder. Reset by the first message, not by `open`.
        this._reconnectMs = null;
        // Sockets the server closed as too slow after delivering
        // spokes (CLOSE_TOO_SLOW), reopened with the picture kept.
        this.throughputReconnects = 0;
        this._warnedSlowLink = false;
        this.resetStats();

        // Stream state reported to C# (see setState); null until the
        // first report.
        this.state = null;
        // clock() at the last frame with a usable spoke, of
        // the current socket's open and of its creation; null = none
        // yet.
        this.lastSpokeAt = null;
        this._openedAt = null;
        this._createdAt = null;

        liveSockets.add(this);
        syncWatchdog();
    }

    /** Open the first socket; created while the page is hidden, it
     *  reports `closed` and waits for resume. */
    connect() {
        this._openWebsocket();
        if (this.paused) this.setState('closed');
    }

    pause() {
        this.paused = true;
        if (this._retryTimer) { clearTimeout(this._retryTimer); this._retryTimer = null; }
        if (this.ws) {
            const ws = this.ws;
            this.ws = null;
            try { ws.close(); } catch { /* ignore */ }
        }
        this._onPictureLost();
        this.setState('closed');
    }

    resume() {
        if (!this.paused) return;
        this.paused = false;
        this._reconnectMs = null;
        if (!this.ws) this._openWebsocket();
    }

    /** A frame carried a usable spoke. */
    noteSpoke() {
        this.lastSpokeAt = clock();
    }

    /** A frame was skipped unread (mid-zoom): the stream is still
     *  alive, so a long pinch never reads as a stall. */
    noteSkippedFrame() {
        if (this.lastSpokeAt !== null) this.lastSpokeAt = clock();
    }

    /**
     * @param {boolean} [keepPicture] reopening after a throughput drop:
     *   state and last-spoke time carry over, so the stale watchdog
     *   still blanks the picture STALE_MS after the last spoke.
     */
    _openWebsocket(keepPicture = false) {
        if (this.destroyed || this.paused || this.ws) return;
        let ws;
        try {
            ws = new WebSocket(this.url);
        } catch (err) {
            console.warn('[radar] failed to open spoke WS', this.radarId, err);
            // A reopen after a throughput drop still holds a picture.
            this._onPictureLost();
            this.setState('closed');
            this._retryLater();
            return;
        }
        ws.binaryType = 'arraybuffer';
        this.ws = ws;
        this.resetStats();
        this._openedAt = null;
        this._createdAt = clock();
        if (!keepPicture) {
            this.lastSpokeAt = null;
            this.setState('connecting');
        }
        // The backoff resets on the first message, not on `open`:
        // a server that accepts the upgrade and then drops the socket
        // (radar gone, plugin restarting) must keep stretching the wait.
        ws.addEventListener('open', () => {
            if (this.ws === ws) this._openedAt = clock();
        });
        ws.addEventListener('message', (ev) => {
            if (this.ws !== ws) return;
            this._reconnectMs = null;
            // After a sleep a frame may come before the watchdog: the old
            // picture goes before new spokes paint into it.
            if (this.state !== 'stale') this.checkStale(clock());
            this.framesReceived++;
            this._onFrame(ev.data);
        });
        ws.addEventListener('close', (ev) => {
            // A socket replaced by pause / resume closes late; only the
            // current one clears the picture and schedules a reconnect.
            if (this.destroyed || this.paused || this.ws !== ws) return;
            // A too-slow close with nothing delivered may be a server
            // that never streams; that one backs off like any close.
            const tooSlow = ev.code === CLOSE_TOO_SLOW && this.spokesAccepted > 0;
            if (tooSlow) this.throughputReconnects++;
            // Lifetime from the open, or from the attempt when the
            // handshake never completed.
            console.info('[radar] spoke socket closed', this.radarId, ev.code, ev.reason || '',
                'after', Math.round(clock() - (this._openedAt ?? this._createdAt)), 'ms,',
                this.framesReceived, 'frames,', this.spokesAccepted, 'accepted,',
                this.throughputReconnects, 'throughput reconnects');
            if (tooSlow) this._onThroughputDrop();
            else this._onSocketLost();
        });
        ws.addEventListener('error', () => {
            // onerror always precedes onclose; nothing to do here but
            // avoid an unhandled-promise noise in the console.
        });
    }

    /** The current socket closed: clear, report `closed`, reconnect
     *  with backoff. */
    _onSocketLost() {
        this._dropSocket();
        this._onPictureLost();
        this.setState('closed');
        this._retryLater();
    }

    /** The server dropped a socket that was delivering spokes because
     *  the link can't carry the data rate (CLOSE_TOO_SLOW): keep the
     *  picture and state, reopen after THROUGHPUT_REOPEN_MS. */
    _onThroughputDrop() {
        this._dropSocket();
        if (!this._warnedSlowLink) {
            this._warnedSlowLink = true;
            console.warn('[radar] server dropped the spoke stream: link too slow for the radar data rate (code 1008)',
                this.radarId);
        }
        this._retryTimer = setTimeout(() => {
            this._retryTimer = null;
            this._openWebsocket(true);
        }, THROUGHPUT_REOPEN_MS);
    }

    /** The current socket stayed silent for DEAD_SOCKET_MS (see there),
     *  accepted or still in its handshake: open a fresh one at once,
     *  from the start of the backoff ladder in case it fails. The
     *  picture was cleared when the socket went stale; the state goes
     *  from `stale` to `connecting`. */
    _replaceSilentSocket(silentMs) {
        console.warn('[radar] replacing silent spoke socket', this.radarId,
            this._openedAt === null ? 'handshake never completed;' : 'open;',
            'silent', Math.round(silentMs), 'ms,', this.framesReceived, 'frames,',
            this.spokesAccepted, 'accepted,', this.spokesRejected, 'dropped; last rejected:',
            this.describeLastReject());
        this._dropSocket();
        this._reconnectMs = null;
        this._openWebsocket();
    }

    /** A frame that did not decode: names the refusal and warns once
     *  per socket; the replace log counts the rest. */
    noteBadFrame(err) {
        this.lastReject = REJECT.decode;
        if (!this.warnedBadFrame) {
            this.warnedBadFrame = true;
            console.warn('[radar] bad spoke frame', this.radarId, err);
        }
    }

    /** Names the last refusal (one of REJECT) without counting a
     *  refused spoke: a frame without spokes, a spoke not placed. */
    noteReject(reason) {
        this.lastReject = reason;
    }

    /** A spoke refused for `reason` (one of REJECT); `angle` is the
     *  out-of-range value for REJECT.angle. */
    noteRefused(reason, angle) {
        this.spokesRejected++;
        this.lastReject = reason;
        if (angle !== undefined) this.lastRejectAngle = angle;
    }

    /** A spoke passed the overlay's checks. */
    noteAccepted() {
        this.spokesAccepted++;
    }

    /** A spoke's wire angle, for the largest one seen. */
    noteAngle(angle) {
        if (angle > this.maxAngleSeen) this.maxAngleSeen = angle;
    }

    /** Zero the current socket's diagnostics (see the close and
     *  replace logs). Integers and one constant string, so counting
     *  costs the frame path nothing. The owner reports spokes through
     *  the note* methods above. */
    resetStats() {
        this.framesReceived = 0;
        this.spokesAccepted = 0;
        this.spokesRejected = 0;
        this.maxAngleSeen = -1;
        this.warnedBadFrame = false;
        /** @type {string|null} one of REJECT */
        this.lastReject = null;
        this.lastRejectAngle = -1;
    }

    /** The last reason a spoke of the current socket was refused, for
     *  the logs. Built only when logging.
     *  Example: "angle out of range (2048, spokesPerRevolution 2048,
     *  max angle seen 4095)". */
    describeLastReject() {
        if (this.lastReject === null) return 'none';
        if (this.lastReject !== REJECT.angle) return this.lastReject;
        return `${REJECT.angle} (${this.lastRejectAngle}, spokesPerRevolution ${this.spokes}, `
            + `max angle seen ${this.maxAngleSeen})`;
    }

    /** Forget and close the current socket. Its late events find
     *  this.ws changed and do nothing. */
    _dropSocket() {
        const ws = this.ws;
        this.ws = null;
        if (ws) { try { ws.close(); } catch { /* ignore */ } }
    }

    _retryLater() {
        // Exponential backoff capped at 60 s. A permanently-dead
        // radar with a flat 3 s retry burns battery on phone helms
        // (waking the radio every three seconds for a connect that
        // will never succeed); doubling each attempt up to a minute
        // matches what a thoughtful operator would tolerate while
        // still recovering quickly when the link comes back. Reset
        // happens on the first message, and when a silent socket is
        // replaced.
        if (this._reconnectMs == null) this._reconnectMs = 3000;
        const delay = this._reconnectMs;
        this._reconnectMs = Math.min(delay * 2, 60000);
        this._retryTimer = setTimeout(() => {
            this._retryTimer = null;
            this._openWebsocket();
        }, delay);
    }

    /**
     * Stale watchdog step, called once a second by the module timer
     * (and directly by tests). A socket that delivered no usable spoke
     * for STALE_MS - since its last spoke, else since it opened, else
     * since it was created (a handshake that never completes) - clears
     * the picture and reports `stale`; after DEAD_SOCKET_MS it is
     * replaced. Closed and paused sockets are already blank.
     *
     * @param {number} now  clock() time
     */
    checkStale(now) {
        if (this.destroyed || !this.ws) return;
        const since = this.lastSpokeAt ?? this._openedAt ?? this._createdAt;
        const silent = now - since;
        if (this.state === 'stale') {
            if (silent > DEAD_SOCKET_MS) this._replaceSilentSocket(silent);
            return;
        }
        if (silent <= STALE_MS) return;
        this._onPictureLost();
        this.setState('stale');
    }

    /**
     * Records a stream state and reports a change to C#
     * (JsRadarOverlayHost.OnSpokeStreamState). A destroyed socket
     * reports nothing: C# stopped it. The host may already be disposed
     * (page navigating away); that failure is of no interest here.
     *
     * @param {'connecting'|'live'|'stale'|'closed'|'noHeading'|'noFix'|'dropped'} state
     */
    setState(state) {
        if (this.destroyed || this.state === state) return;
        this.state = state;
        this.reportState();
    }

    /** Sends the current state to the host, if there is one of each. */
    reportState() {
        const host = this.host;
        if (this.destroyed || !host || this.state === null) return;
        try {
            const pending = host.invokeMethodAsync('OnSpokeStreamState', this.radarId, this.state);
            if (pending && typeof pending.catch === 'function') pending.catch(() => {});
        } catch { /* host disposed */ }
    }

    /** Close for good: no reconnect, no further reports, out of the
     *  watchdog. Idempotent. */
    destroy() {
        this.destroyed = true;
        if (this._retryTimer) { clearTimeout(this._retryTimer); this._retryTimer = null; }
        if (this.ws) {
            try { this.ws.close(); } catch { /* ignore */ }
            this.ws = null;
        }
        liveSockets.delete(this);
        syncWatchdog();
    }
}
