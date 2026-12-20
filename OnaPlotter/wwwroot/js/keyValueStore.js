// localStorage helpers behind C#'s LocalStorageKeyValueStore (the one
// place that touches localStorage; everything else goes through
// IKeyValueStore).

/**
 * Removes `key` only while it still holds exactly `expected`, in one
 * synchronous step, so a value another tab wrote since the caller read
 * it survives. Returns true when it removed.
 * Example: removeIfEquals('ona.anchor.incompleteSince.v1', '{"Latitude":54,...}')
 */
export function removeIfEquals(key, expected) {
    if (localStorage.getItem(key) !== expected) return false;
    localStorage.removeItem(key);
    return true;
}
