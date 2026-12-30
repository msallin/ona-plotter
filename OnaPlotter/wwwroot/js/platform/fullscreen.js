// Document-level fullscreen toggle. The topbar button drives this; the
// map has no control of its own, so a single app-level toggle
// covers every page consistently.
//
// iPad Safari caveat: the Fullscreen API only works for <video> (and
// sometimes <iframe>) elements on iOS. Calling requestFullscreen() on
// document.documentElement silently fails / no-ops, and subsequent
// fullscreenchange events never fire - so getState() stays false
// and the topbar toggle is stuck "off" even though the user perceives
// a fullscreen-ish state. We detect iOS and fall back to a class on
// <html> (.ios-fullbleed) that records the state; MainLayout narrows the
// sidebar. A home-screen-installed PWA is the real fullscreen path on
// iPad - see manifest.json.

let dotnetRef = null;
// The topbar button and its native click handler: set by
// attachTrigger(), released by unsubscribe().
let _attachedBtn = null;
let _nativeHandler = null;

function isIos() {
    // iPadOS 13+ fakes "MacIntel" in platform; multi-touch is the tell.
    const ua = navigator.userAgent;
    return /iPad|iPhone|iPod/.test(ua)
        || (navigator.maxTouchPoints > 1 && /Mac/.test(navigator.platform));
}

function isStandalone() {
    // Home-screen installed PWA - already "fullscreen" from the user's
    // point of view. The topbar toggle should reflect that so we don't
    // prompt users to enter a fullscreen they're already in.
    try {
        return window.matchMedia('(display-mode: fullscreen), (display-mode: standalone)').matches
            || window.navigator.standalone === true;
    } catch { return false; }
}

function apiFullscreen() {
    return document.fullscreenElement != null;
}

/** Whether the app fills the screen, as far as the helm can tell. */
export function getState() {
    if (isIos()) {
        return isStandalone() || document.documentElement.classList.contains('ios-fullbleed');
    }
    return apiFullscreen();
}

function notify() {
    // Rejected when the layout was disposed as the call was on its way.
    dotnetRef?.invokeMethodAsync('OnFullscreenChanged', getState()).catch(() => {});
}

export function subscribe(ref) {
    dotnetRef = ref;
    // iOS never fires this for our case (toggle() notifies there itself),
    // but listening costs nothing and keeps one path.
    document.addEventListener('fullscreenchange', notify);
}

export function unsubscribe() {
    document.removeEventListener('fullscreenchange', notify);
    if (_attachedBtn && _nativeHandler) {
        _attachedBtn.removeEventListener('click', _nativeHandler);
    }
    _attachedBtn = null;
    _nativeHandler = null;
    dotnetRef = null;
}

function toggle() {
    if (isIos()) {
        // No fullscreenchange event will fire, so notify here.
        document.documentElement.classList.toggle('ios-fullbleed');
        notify();
        return;
    }
    if (apiFullscreen()) {
        // Rejects when the document already left fullscreen.
        document.exitFullscreen().catch(() => { });
    } else {
        // Rejects without a user gesture or when the embedder forbids it.
        document.documentElement.requestFullscreen().catch(() => { });
    }
}

// Attach a native click listener to the topbar fullscreen button.
// This is what makes requestFullscreen actually work on Safari /
// Chrome: the call needs to be synchronous with the user gesture,
// and Blazor's @onclick dispatcher crosses enough async boundaries
// to lose that context. A vanilla addEventListener inside the button
// keeps the gesture chain intact.
export function attachTrigger(btn) {
    if (!btn || btn === _attachedBtn) return;
    if (_attachedBtn && _nativeHandler) {
        _attachedBtn.removeEventListener('click', _nativeHandler);
    }
    _attachedBtn = btn;
    _nativeHandler = (e) => {
        // Synchronous; user gesture intact.
        e.preventDefault();
        toggle();
    };
    btn.addEventListener('click', _nativeHandler);
}

// True when tapping the button will produce a visible change.
//
// Three cases:
//   1. Standalone PWA - already fullscreen at launch, button is
//      noise. Return false so it's hidden.
//   2. iPad Safari tab - requestFullscreen on the document root
//      silently rejects, BUT toggle() falls back to narrowing the
//      sidebar. That's a real "give me more chart" affordance,
//      worth showing the button for. Return true.
//   3. Desktop / Android Chromium / Firefox - standard
//      Fullscreen API works. Return document.fullscreenEnabled.
export function isSupported() {
    if (isStandalone()) return false;
    if (isIos()) return true;
    return !!document.fullscreenEnabled;
}
