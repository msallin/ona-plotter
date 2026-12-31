// The page's visibility (C# GlPageVisibility): one document
// visibilitychange listener for every C# watcher, each told the state at
// once and on every change. Imported by C# on its own (not part of the
// glInterop bundle).

const watchers = new Map();
let nextId = 1;
// The document listened to, while anybody watches.
let listening = null;

// One watcher that throws never stops the others, nor a watch.
function tell(onHidden, hidden) {
    try {
        onHidden(hidden);
    } catch (e) {
        console.error('[gl] a page visibility watcher failed', e);
    }
}

function notify() {
    const hidden = listening.hidden;
    for (const onHidden of watchers.values()) tell(onHidden, hidden);
}

/** Calls `onHidden(hidden)` now and on every change; returns its id. */
export function watch(onHidden, doc = globalThis.document) {
    const id = nextId++;
    watchers.set(id, onHidden);
    listening = doc;
    // Adding the listener it has already is nothing.
    doc.addEventListener('visibilitychange', notify);
    tell(onHidden, doc.hidden);
    return id;
}

/** Stops watcher `id`; the listener goes with the last one. */
export function unwatch(id) {
    watchers.delete(id);
    if (watchers.size > 0 || !listening) return;
    listening.removeEventListener('visibilitychange', notify);
    listening = null;
}
