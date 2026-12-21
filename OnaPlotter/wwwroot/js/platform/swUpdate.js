// Page side of the service worker's update flow (AppUpdateService in C#).
//
// A new build's worker installs in the background and then waits: it
// never takes over an open page by itself (service-worker.js). This
// module tells C# when such a worker is waiting, so the layout can show
// "Update ready", and hands control to it only when the helm taps the
// chip: then the page reloads into the new build. The page never reloads
// on its own; without a tap the update applies at the next launch. It
// also relays a failed install (the worker posts INSTALL_FAILED) and asks
// the browser to keep the offline caches.
//
// Every function takes the ServiceWorkerContainer (and where needed the
// reload) as a defaulted parameter so tests can pass fakes.

let registration = null;
let notifyIfWaiting = () => {};
let lastFailure = null;
// Removes every listener watchForUpdate attached (stopWatching).
let detach = () => {};

/**
 * Starts watching for a waiting build. Calls
 * dotNetRef.invokeMethodAsync(readyMethod) once while a new build's worker
 * is installed and waiting and this page runs under the current one,
 * including an install already under way when the page starts, and
 * dotNetRef.invokeMethodAsync(failedMethod, reason) when a worker reports
 * a failed install ("QuotaExceededError", "TypeError", ...). Resolves to
 * false when the page has no service worker (unsupported, or not
 * registered yet).
 */
export async function watchForUpdate(dotNetRef, readyMethod, failedMethod, container = globalThis.navigator?.serviceWorker) {
    if (!container) return false;
    const reg = await container.getRegistration();
    if (!reg) return false;
    detach();
    registration = reg;
    lastFailure = null;
    let notified = false;
    let watching = true;
    // C# may have disposed its reference by the time a callback fires;
    // a rejected call is dropped rather than left unhandled.
    const call = (method, ...args) => {
        if (watching) dotNetRef.invokeMethodAsync(method, ...args)?.catch?.(() => {});
    };
    // A worker waiting while another controls this page is an update. On
    // a first install nothing controls the page and nothing waits.
    notifyIfWaiting = () => {
        if (notified || !reg.waiting || !container.controller) return;
        notified = true;
        call(readyMethod);
    };
    const onStateChange = (event) => {
        if (event.target.state === 'installed') notifyIfWaiting();
    };
    const watched = new Set();
    const watchInstalling = (worker) => {
        if (!worker) return;
        watched.add(worker);
        worker.addEventListener('statechange', onStateChange);
    };
    const onMessage = (event) => {
        if (event.data?.type !== 'INSTALL_FAILED') return;
        lastFailure = String(event.data.reason);
        call(failedMethod, lastFailure);
    };
    const onUpdateFound = () => watchInstalling(reg.installing);
    container.addEventListener('message', onMessage);
    reg.addEventListener('updatefound', onUpdateFound);
    watchInstalling(reg.installing);
    detach = () => {
        watching = false;
        container.removeEventListener('message', onMessage);
        reg.removeEventListener('updatefound', onUpdateFound);
        for (const worker of watched) worker.removeEventListener('statechange', onStateChange);
        notifyIfWaiting = () => {};
        detach = () => {};
    };
    notifyIfWaiting();
    return true;
}

/** Stops every callback into C# (its reference is being disposed). */
export function stopWatching() {
    detach();
}

/**
 * One update check (every UpdateChecker tick): reports a waiting build,
 * and while the host has a new build and none is waiting yet, asks the
 * browser to fetch the new worker again (a failed or interrupted install
 * is retried on the next tick). After an install failed for lack of
 * storage it is not retried until the next launch: each try downloads
 * the whole build again only to fail. Offline the update simply fails.
 */
export async function poll(hostHasNewBuild) {
    notifyIfWaiting();
    if (!hostHasNewBuild || !registration || registration.waiting || registration.installing) return;
    if (lastFailure === 'QuotaExceededError') return;
    try { await registration.update(); } catch { /* offline or host gone */ }
    notifyIfWaiting();
}

/**
 * Asks the browser to keep this origin's storage (the build cache the app
 * boots from offline, the chart tiles) when the device runs short of
 * space, instead of evicting it as "best effort" data. Resolves to
 * 'persistent', 'best-effort' (the browser said no) or 'unsupported'.
 */
export async function requestPersistentStorage(storage = globalThis.navigator?.storage) {
    if (!storage?.persist) return 'unsupported';
    try {
        if (await storage.persisted?.()) return 'persistent';
        return (await storage.persist()) ? 'persistent' : 'best-effort';
    } catch {
        return 'unsupported';
    }
}

/**
 * Hands control to the waiting build and reloads into it once it has
 * taken over. Only the page that asked reloads; other open windows keep
 * running their build. Returns false when no build is waiting.
 */
export function applyUpdate(container = globalThis.navigator?.serviceWorker, reload = () => location.reload()) {
    const waiting = registration?.waiting;
    if (!container || !waiting) return false;
    container.addEventListener('controllerchange', () => reload(), { once: true });
    waiting.postMessage({ type: 'SKIP_WAITING' });
    return true;
}
