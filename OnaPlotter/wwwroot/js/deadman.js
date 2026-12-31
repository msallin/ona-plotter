// App-wide deadman tracker: stamps the "user is still here" timestamp
// from pure JS. Blazor's @on... attribute handlers would send every
// pointerdown / keydown into WASM, some 16 ms each on a slow tablet;
// the alarm needs minute resolution only, so the input is coalesced
// here and C# told once per window.
//
// Scope: document-level, attached by MainLayout, so input on any page
// (Wind, Instruments, the alarm banner itself) counts as the helm being
// present. Registered on attach (OnAfterRenderAsync) and removed on
// detach (DisposeAsync).

let _detach = null;

// Least time between two upcalls: far below any deadman limit (minutes).
const COALESCE_MS = 5000;

/**
 * Attach the document-level deadman listener. Idempotent: a second
 * attach without a matching detach is a no-op (covers a duplicate
 * OnAfterRenderAsync edge case).
 *
 * @param dotNetRef    DotNetObjectReference<MainLayout>.
 * @param methodName   [JSInvokable] method to invoke (e.g.
 *                     "OnDeadmanTouch") that calls DeadmanTracker.Touch().
 */
export function attachDeadman(dotNetRef, methodName) {
    if (_detach) return;

    let pendingTimer = null;
    const fire = () => {
        pendingTimer = null;
        // catch silently: dispose can race with a queued upcall and
        // surface here as a rejected promise.
        dotNetRef.invokeMethodAsync(methodName).catch(() => {});
    };
    const onInput = () => {
        // Trailing-edge throttle: first event after a quiet period
        // schedules an upcall in COALESCE_MS; subsequent events
        // inside the window are absorbed (the eventual fire stamps
        // "now" on the C# side, which is at most COALESCE_MS ahead
        // of the most recent real event - precise enough for a
        // minute-resolution alarm).
        if (pendingTimer) return;
        pendingTimer = setTimeout(fire, COALESCE_MS);
    };

    // Not in the capture phase: input a deeper handler stops does not
    // count. Passive, so that no browser holds a scroll back until a busy
    // page has answered the press.
    document.addEventListener('pointerdown', onInput, { passive: true });
    document.addEventListener('keydown', onInput);

    _detach = () => {
        document.removeEventListener('pointerdown', onInput);
        document.removeEventListener('keydown', onInput);
        clearTimeout(pendingTimer);
        _detach = null;
    };

    // One upfront upcall: the layout attaches after boot work that can
    // take a while, and stamping now keeps the alarm from firing on a
    // tracker seeded at service construction.
    dotNetRef.invokeMethodAsync(methodName).catch(() => {});
}

/**
 * Tear down the listener and cancel any pending coalesced upcall.
 * Safe to call twice. Called from the page's DisposeAsync before
 * the dotNetRef is disposed - otherwise a queued upcall would race
 * the dispose and log a Blazor invocation error.
 */
export function detachDeadman() {
    if (_detach) _detach();
}
