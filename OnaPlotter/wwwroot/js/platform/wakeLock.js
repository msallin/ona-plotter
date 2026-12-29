// Screen Wake Lock, held across the whole app, not only the Map page:
// tied to the map, the lock would release every time the user navigated to Settings /
// Wind / History, defeating the "don't let the helm's tablet sleep
// mid-watch" intent.
//
// Browser support: Chrome / Edge / Safari 16.4+. iOS Safari releases
// the lock when the tab is hidden (switching apps, background); the
// visibilitychange handler below re-acquires on return. Nothing to
// clean up when the feature isn't available - _acquire bails
// silently.

let _sentinel = null;
let _pending = null;
let _wanted = false;
let _visibilityHandlerInstalled = false;

// One request at a time: a second sentinel would replace the first, which
// then nobody could release.
function _acquire() {
    if (!('wakeLock' in navigator) || _sentinel) return Promise.resolve();
    _pending ??= _request().finally(() => { _pending = null; });
    return _pending;
}

async function _request() {
    try {
        const sentinel = await navigator.wakeLock.request('screen');
        // Switched off while the browser was answering.
        if (!_wanted) {
            _letGo(sentinel);
            return;
        }
        _sentinel = sentinel;
        // The 'release' event fires both on manual release and on
        // OS-initiated drop (iOS backgrounding), and may arrive after a
        // later lock was taken.
        sentinel.addEventListener('release', () => { if (_sentinel === sentinel) _sentinel = null; });
    } catch {
        // Permission denied, battery-saver, etc. - no retry;
        // nothing here short of bothering the user.
    }
}

function _letGo(sentinel) {
    sentinel.release().catch(() => { /* already released */ });
}

function _release() {
    const sentinel = _sentinel;
    _sentinel = null;
    if (sentinel) _letGo(sentinel);
}

/**
 * Public API. `on=true` acquires the lock (if the browser supports it
 * and the user has a foreground tab); `on=false` releases. Idempotent.
 */
export async function setWakeLock(on) {
    _wanted = !!on;
    if (!_wanted) {
        _release();
        return;
    }
    if (!_visibilityHandlerInstalled) {
        _visibilityHandlerInstalled = true;
        document.addEventListener('visibilitychange', () => {
            if (_wanted && document.visibilityState === 'visible') _acquire();
        });
    }
    await _acquire();
}
