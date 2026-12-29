// Synchronous bootstrap of the client-error relay. Loaded as a
// regular (non-module) <script> in index.html BEFORE
// blazor.webassembly.js so the listeners and console.error wrapper
// are armed before the Blazor runtime starts catching its own
// exceptions. Exposes window.__onaErrorRelay.report for any explicit
// relay calls (the C# ClientErrorRelay service uses it).
//
// Why synchronous inline-style rather than a deferred module:
//   - Blazor WASM logs unhandled component exceptions via
//     console.error, then catches them so window.onerror never
//     fires. If our wrapper isn't installed BEFORE the first
//     console.error fires, that error vanishes from the relay
//     and the helm sees the banner with nothing on the server.
//   - ES module imports run after DOM-ready, often after the first
//     Blazor render tick. Too late for boot-time exceptions.
//
// Self-installs on first execution; the install guard turns
// subsequent loads (e.g. via service worker re-fetch) into no-ops.

(function () {
    if (window.__onaErrorRelay) return; // already installed

    // ---- Constants ----------------------------------------------------
    // At most five reports a second, so a render loop does not flood the
    // log. The banner of an error whose console.error was just sent is
    // dropped: it adds nothing.
    var MIN_INTERVAL_MS = 200;
    // The server cuts each field too (npm/index.js).
    var MAX_MESSAGE_CHARS = 800;
    var MAX_STACK_CHARS = 8000;
    var MAX_BANNER_CHARS = 2000;

    // The gates run on performance.now(): a system clock set back must not
    // silence the relay.
    var lastSendMs = -Infinity;
    var pausedUntilMs = 0;
    var relayUrl = null;
    // Re-entrancy guard: any path inside the wrapper that ends up
    // triggering another console.error (very unlikely but possible
    // if a future contributor adds logging to formatErrorLike or
    // sendOnce) would otherwise crash-loop.
    var inWrapper = false;
    // A server that refuses (no plugin, standalone host, not signed in) is
    // not asked again: each post would add a "Failed to load resource" line.
    var REFUSALS = [400, 401, 403, 404, 405];
    var relayDisabled = false;
    // Any other failure passes: the link drops, or the server is busy.
    var PAUSE_MS = 60000;

    function pause() {
        pausedUntilMs = performance.now() + PAUSE_MS;
    }

    function resolveRelayUrl() {
        if (relayUrl) return relayUrl;
        try {
            // baseHref rather than `base` - the latter reads as a
            // weakly-reserved word and trips up some minifiers /
            // strict-mode passes even though plain ES6 accepts it.
            var baseHref = document.baseURI || (window.location.origin + '/');
            relayUrl = new URL('log', baseHref).toString();
        } catch (_e) {
            relayUrl = '/log';
        }
        return relayUrl;
    }

    function sendOnce(message, stack) {
        if (relayDisabled || performance.now() < pausedUntilMs) return;
        try {
            fetch(resolveRelayUrl(), {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                credentials: 'same-origin',
                body: JSON.stringify({
                    message: message,
                    stack: stack,
                    url: window.location.href,
                    userAgent: navigator.userAgent || '',
                }),
                // keepalive lets the request finish even if the page
                // is unloading mid-crash; otherwise an onerror during
                // tab close would silently drop. Firefox needs >= 116.
                keepalive: true,
            }).then(function (resp) {
                if (resp.ok) return;
                if (REFUSALS.indexOf(resp.status) >= 0) relayDisabled = true;
                else pause();
            }).catch(pause);
        } catch (_) { /* best-effort */ }
    }

    // Returns true iff the throttle gate just opened (and updates the
    // timestamp). Callers do `if (!throttleOk()) return;` BEFORE
    // building the payload so we don't allocate strings + scan
    // arguments on every dropped event during a render-error storm.
    function throttleOk() {
        var now = performance.now();
        if (now - lastSendMs < MIN_INTERVAL_MS) return false;
        lastSendMs = now;
        return true;
    }

    function formatErrorLike(arg) {
        if (arg == null) return '';
        if (arg instanceof Error) {
            return (arg.stack || (arg.name + ': ' + arg.message)).toString();
        }
        if (typeof arg === 'string') return arg;
        try { return JSON.stringify(arg); }
        catch (_) { return String(arg); }
    }

    // window 'error': synchronous global exceptions.
    window.addEventListener('error', function (e) {
        if (!throttleOk()) return;
        var err = (e && e.error) || e;
        sendOnce(
            (err && err.message) || String((e && e.message) || e || 'unknown'),
            (err && err.stack) || '');
    });

    // 'unhandledrejection': orphaned Promise rejections.
    window.addEventListener('unhandledrejection', function (e) {
        if (!throttleOk()) return;
        var r = e && e.reason;
        sendOnce(
            (r && (r.message || String(r))) || 'unhandledrejection',
            (r && r.stack) || '');
    });

    // console.error wrapper: Blazor WASM catches component
    // exceptions internally and only logs via console.error before
    // showing the banner. This is the critical hook - without it,
    // every Razor lifecycle exception vanishes from the relay.
    // The wrapper runs ONLY the throttle check on the hot path; the
    // payload-building only happens when we're actually going to send.
    // NEVER call console.error from inside the wrapper (would
    // recurse infinitely; the inWrapper guard catches that).
    var originalConsoleError = console.error.bind(console);
    var wrapped = function () {
        // Always pass through to the original first so devtools
        // see the entry even if our throttle gate drops it.
        var args = arguments;
        var passthrough = function () {
            return originalConsoleError.apply(console, args);
        };
        if (inWrapper || !throttleOk()) return passthrough();
        inWrapper = true;
        try {
            var argsArr = Array.prototype.slice.call(args);
            var err = null;
            for (var i = 0; i < argsArr.length; i++) {
                if (argsArr[i] instanceof Error) { err = argsArr[i]; break; }
            }
            var message = err
                ? (err.message || err.name || 'Error')
                : argsArr.map(formatErrorLike).join(' ').slice(0, MAX_MESSAGE_CHARS);
            var stack = err
                ? (err.stack || '')
                : argsArr.map(formatErrorLike).join('\n').slice(0, MAX_STACK_CHARS);
            sendOnce('console.error: ' + message, stack);
        } catch (_) { /* never let the relay take the app down */ }
        finally { inWrapper = false; }
        return passthrough();
    };
    // The devtools show it as console.error in a stack, not as an
    // opaque closure.
    try { Object.defineProperty(wrapped, 'name', { value: 'console.error' }); } catch (_) { }
    console.error = wrapped;

    // MutationObserver on the banner: belt-and-braces fallback.
    // If a future Blazor release changes the console.error shape so
    // our extractor misses the stack, at least the timestamp + the
    // banner's own innerText reach the server.
    //
    // Reads `el.style.display` directly rather than getComputedStyle
    // so we don't trigger a synchronous style recalc on every banner
    // mutation - Blazor toggles inline style, so the property read
    // is sufficient and free.
    function attachBannerObserver() {
        var el = document.getElementById('blazor-error-ui');
        if (!el) {
            // DOM not yet parsed; retry on DOMContentLoaded.
            document.addEventListener('DOMContentLoaded', attachBannerObserver, { once: true });
            return;
        }
        var lastVisible = false;
        var isVisible = function () {
            // Blazor sets `style="display: block"` on the banner when
            // it shows; the default empty inline style means hidden
            // (CSS .blazor-error-ui starts at display:none).
            return el.style.display && el.style.display !== 'none';
        };
        var check = function () {
            var visible = isVisible();
            if (visible && !lastVisible && throttleOk()) {
                sendOnce(
                    'blazor-error-ui banner shown (see console.error entries for stack)',
                    (el.innerText || '').slice(0, MAX_BANNER_CHARS));
            }
            lastVisible = visible;
        };
        check();
        var observer = new MutationObserver(check);
        // attributeFilter narrows the wakeup to the only mutations
        // that change visibility; we don't need childList/subtree
        // for that, so they're omitted to keep the observer quiet.
        observer.observe(el, {
            attributes: true,
            attributeFilter: ['style', 'class'],
        });
    }
    attachBannerObserver();

    // Public surface for the C# ClientErrorRelay helper. Anything
    // that wants to relay a custom message from outside this file
    // goes through window.__onaErrorRelay.report({ message, stack }).
    window.__onaErrorRelay = {
        report: function (payload) {
            if (!throttleOk()) return;
            sendOnce(
                (payload && payload.message) || 'manual report',
                (payload && payload.stack) || '');
        }
    };
})();
