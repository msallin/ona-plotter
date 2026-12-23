// What this tab holds, told to the app's other tabs when they ask. C#
// TabHolds imports it on its own, outside the bundles.
//
// A BroadcastChannel and not Web Locks: those exist only on https and
// localhost, and a boat's server is mostly plain http. Nothing is stored, so
// a tab that crashed holds nothing any more.
//
// Example, for the ids of route edits:
//   setHeld('ona.routeEdits', ['edit-1']);                  // tab 1
//   await heldElsewhere('ona.routeEdits', 500);             // tab 2: ['edit-1']

const topics = new Map(); // name -> { channel, held }

function topic(name) {
    let t = topics.get(name);
    if (t) return t;
    t = { channel: new BroadcastChannel(name), held: [] };
    t.channel.addEventListener('message', ({ data }) => {
        if (data?.ask && t.held.length > 0) t.channel.postMessage({ answers: data.ask, held: t.held });
    });
    topics.set(name, t);
    return t;
}

/** Replaces what this tab holds in `name`. */
export function setHeld(name, held) {
    topic(name).held = held;
}

/** Everything the other tabs hold in `name`, as far as they answer within
 *  `waitMs`. How many tabs there are is not known, so it always waits that
 *  long. */
export async function heldElsewhere(name, waitMs) {
    const { channel } = topic(name);
    const ask = `${Date.now()}-${Math.random()}`;
    const held = new Set();
    const collect = ({ data }) => {
        if (data?.answers === ask) data.held.forEach((h) => held.add(h));
    };
    channel.addEventListener('message', collect);
    channel.postMessage({ ask });
    await new Promise((done) => setTimeout(done, waitMs));
    channel.removeEventListener('message', collect);
    return [...held];
}
