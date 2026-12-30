// Screen Wake Lock, held on every page so the helm's tablet stays awake
// mid-watch. The browser drops it when the page is hidden; it is taken
// again when the page shows.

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
        // Also sent when the OS drops the lock, and maybe after a later one
        // was taken.
        sentinel.addEventListener('release', () => { if (_sentinel === sentinel) _sentinel = null; });
    } catch {
        // Refused (permission, battery saver): the screen may sleep.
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

/** Holds the lock (`on`) or lets it go. */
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
