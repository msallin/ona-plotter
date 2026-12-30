// The app-wide fullscreen toggle of the topbar button.
//
// iOS has no Fullscreen API for a page, so there the toggle sets
// .ios-fullbleed on <html>, which narrows the sidebar. The full screen on
// an iPad is the app installed to the home screen (manifest.json).

let dotnetRef = null;
let _attachedBtn = null;
let _nativeHandler = null;

function isIos() {
    // iPadOS 13+ fakes "MacIntel" in platform; multi-touch is the tell.
    const ua = navigator.userAgent;
    return /iPad|iPhone|iPod/.test(ua)
        || (navigator.maxTouchPoints > 1 && /Mac/.test(navigator.platform));
}

function isStandalone() {
    // Installed to the home screen: already full.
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

// A native listener, not Blazor's @onclick: requestFullscreen needs the
// call to be synchronous with the user's gesture.
export function attachTrigger(btn) {
    if (!btn || btn === _attachedBtn) return;
    if (_attachedBtn && _nativeHandler) {
        _attachedBtn.removeEventListener('click', _nativeHandler);
    }
    _attachedBtn = btn;
    _nativeHandler = (e) => {
        e.preventDefault();
        toggle();
    };
    btn.addEventListener('click', _nativeHandler);
}

// Whether tapping the button changes anything: not once installed, and on
// iOS by the .ios-fullbleed fallback.
export function isSupported() {
    if (isStandalone()) return false;
    if (isIos()) return true;
    return !!document.fullscreenEnabled;
}
