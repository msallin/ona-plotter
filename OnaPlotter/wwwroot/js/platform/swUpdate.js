// Page side of the service worker's update flow (AppUpdateService in C#).
//
// A new build's worker installs in the background and then waits: it
// never takes over an open page by itself (service-worker.js). This
// module tells C# when such a worker is waiting, so the layout can show
// "Update ready", and hands control to it only when the helm taps the
// chip: then the page reloads into the new build. The page never reloads
// on its own; without a tap the update applies at the next launch. It
// also relays a failed install (the worker posts INSTALL_FAILED), asks
// the browser to keep the offline caches and has the worker forget the chart
// tiles.
//
// Every function takes the ServiceWorkerContainer (and where needed the
// reload) as a defaulted parameter so tests can pass fakes.

const nothing = () => {};
let registration = null;
let notifyIfWaiting = nothing;
let lastFailure = null;
// Installs of a host's build are retried further and further apart: each one
// that fails may have downloaded megabytes, over a satellite link too. Counted
// in polls, five minutes each: 1, 2, 4, ... and at most 48 (4 hours).
const MAX_RETRY_POLLS = 48;
let failures = 0;
let pollsToRetry = 0;
// The host's builds seen so far. One that is new here is tried at once.
const seenBuilds = new Set();
// Removes every listener watchForUpdate attached (stopWatching).
let detach = nothing;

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
    failures = 0;
    pollsToRetry = 0;
    seenBuilds.clear();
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
    const watched = new Set();
    // An installing worker ends as 'installed' or, when its install failed
    // or the browser ended it, as 'redundant'.
    const onStateChange = ({ target: worker }) => {
        worker.removeEventListener('statechange', onStateChange);
        watched.delete(worker);
        if (worker.state === 'installed') notifyIfWaiting();
        else pollsToRetry = Math.min(2 ** failures++, MAX_RETRY_POLLS);
    };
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
        notifyIfWaiting = nothing;
        detach = nothing;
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
 * and while the host has a new one (newBuild, its hash; otherwise null) and
 * none is waiting yet, asks the browser to fetch the new worker. After a
 * failed install it asks again ever more rarely (MAX_RETRY_POLLS), but at
 * once for a build the host did not have before. After an install failed
 * for lack of storage it does not ask until the next launch. Offline
 * the update simply fails; that downloads nothing and delays nothing.
 */
export async function poll(newBuild) {
    notifyIfWaiting();
    if (!newBuild || !registration || registration.waiting || registration.installing) return;
    if (lastFailure === 'QuotaExceededError') return;
    if (!seenBuilds.has(newBuild)) {
        seenBuilds.add(newBuild);
        failures = 0;
        pollsToRetry = 0;
    }
    if (--pollsToRetry > 0) return;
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

/** Whether a worker answers this page's requests. It stays so until the page
 *  is loaded again: the worker never claims an open page. */
export function isControlled(container = globalThis.navigator?.serviceWorker) {
    return Boolean(container?.controller);
}

/** Has the worker delete the stored chart tiles. Returns false when no worker
 *  controls the page. */
export function clearTiles(container = globalThis.navigator?.serviceWorker) {
    if (!isControlled(container)) return false;
    container.controller.postMessage({ type: 'CLEAR_TILES' });
    return true;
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
