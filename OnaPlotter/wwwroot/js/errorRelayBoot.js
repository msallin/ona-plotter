// The client-error relay: posts the page's errors to the plugin's log.
// window.__onaErrorRelay.report takes reports from C# (ClientErrorRelay).
//
// A classic script ahead of blazor.webassembly.js, not a module: Blazor
// catches its own exceptions and only console.errors them, and a module
// runs too late for those of the boot.

(function () {
    if (window.__onaErrorRelay) return; // already installed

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
    // A console.error raised inside the wrapper must not recurse.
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
                // Sent also while the page unloads mid-crash.
                keepalive: true,
            }).then(function (resp) {
                if (resp.ok) return;
                if (REFUSALS.indexOf(resp.status) >= 0) relayDisabled = true;
                else pause();
            }).catch(pause);
        } catch (_) { /* best-effort */ }
    }

    // Asked before the payload is built: a render-error storm then costs
    // next to nothing.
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

    window.addEventListener('error', function (e) {
        if (!throttleOk()) return;
        var err = (e && e.error) || e;
        sendOnce(
            (err && err.message) || String((e && e.message) || e || 'unknown'),
            (err && err.stack) || '');
    });

    window.addEventListener('unhandledrejection', function (e) {
        if (!throttleOk()) return;
        var r = e && e.reason;
        sendOnce(
            (r && (r.message || String(r))) || 'unhandledrejection',
            (r && r.stack) || '');
    });

    // Every Razor lifecycle exception comes through console.error only.
    var originalConsoleError = console.error.bind(console);
    var wrapped = function () {
        // Passed on also when the gate drops it, for the devtools.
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

    // The banner is the fallback for an error without a console.error. Its
    // inline style is what Blazor toggles, and reading it forces no style
    // recalculation.
    function attachBannerObserver() {
        var el = document.getElementById('blazor-error-ui');
        if (!el) {
            document.addEventListener('DOMContentLoaded', attachBannerObserver, { once: true });
            return;
        }
        var lastVisible = false;
        var isVisible = function () {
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
        observer.observe(el, {
            attributes: true,
            attributeFilter: ['style', 'class'],
        });
    }
    attachBannerObserver();

    window.__onaErrorRelay = {
        report: function (payload) {
            if (!throttleOk()) return;
            sendOnce(
                (payload && payload.message) || 'manual report',
                (payload && payload.stack) || '');
        }
    };
})();
