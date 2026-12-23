// localStorage helpers behind C#'s LocalStorageKeyValueStore (the one
// place that touches localStorage; everything else goes through
// IKeyValueStore).

/**
 * Writes `value` to `key` only while it still holds exactly `expected`, in
 * one synchronous step, so a value another tab wrote since the caller read
 * it survives. null stands for no value: as `value` it removes the key.
 * Returns false when it held something else.
 * Example: replaceIfEquals('ona.anchor.incompleteSince.v1', '{"Latitude":54,...}', null)
 */
export function replaceIfEquals(key, expected, value) {
    if (localStorage.getItem(key) !== expected) return false;
    if (value === null) localStorage.removeItem(key);
    else localStorage.setItem(key, value);
    return true;
}
