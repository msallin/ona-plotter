// The live renderer and its handle. Only one renderer is live at a time
// (one map draws at a time); a map that starts while another's renderer
// is still up replaces it, and the old map's late unmount, carrying the old
// handle, leaves the new renderer alone.

export function createSession() {
    let current = null;
    let currentId = 0;
    let lastId = 0;
    return {
        // For the tests: C# holds the handle create gave it.
        get current() { return current; },
        get id() { return currentId; },

        /** Makes `make()` the live renderer and returns its handle. A
         *  `make` that throws leaves the live renderer as it was. */
        create(make) {
            const renderer = make();
            current?.unmount();
            current = renderer;
            currentId = ++lastId;
            return currentId;
        },

        /** The live renderer if `id` names it, else null. */
        get(id) {
            return id === currentId ? current : null;
        },

        /** Unmounts and drops the renderer `id` names; any other id is a no-op. */
        release(id) {
            if (id !== currentId || current === null) return;
            const renderer = current;
            current = null;
            currentId = 0;
            renderer.unmount();
        },
    };
}
