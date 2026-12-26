// Lets the helm save or open a file from in-app code (GPX import and
// export).

/**
 * Triggers a browser download of the text `content` under the
 * given filename. Uses a Blob + temporary anchor + click pattern that
 * works in every modern browser without prompting for permission and
 * without leaving the URL alive longer than the click handler. The
 * 100 ms revoke delay is the safe minimum across Chromium / WebKit /
 * Firefox - shorter values race the click event on slow tablets.
 */
export function triggerFileDownload(filename, content) {
    const blob = new Blob([content], { type: 'application/octet-stream' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = filename;
    document.body.appendChild(a);
    a.click();
    setTimeout(() => { URL.revokeObjectURL(url); a.remove(); }, 100);
}

/**
 * Shares `text` through the system's share sheet (iPad, Android, Edge and
 * Chrome on Windows), or copies it where there is none (Firefox, desktop
 * Safari, a server on plain http) or where the sheet fails.
 *
 * Returns what happened:
 *   'shared'       - sent through the share sheet
 *   'cancelled'    - the helm closed the sheet
 *   'copied'       - the text is on the clipboard
 *   'unavailable'  - neither worked
 */
export async function shareOrCopy(title, text) {
    // Web Share first. AbortError = the helm cancelled the sheet
    // (still a valid outcome - they saw the sheet, decided not to
    // send). Other errors = the API barfed; fall through to clipboard.
    if (typeof navigator.share === 'function') {
        try {
            await navigator.share({ title, text });
            return 'shared';
        } catch (err) {
            if (err && err.name === 'AbortError') return 'cancelled';
            // Anything else (NotAllowedError on insecure context,
            // DataError on bad payload, etc.) - try clipboard.
        }
    }
    // The Clipboard API needs a secure context (https or localhost) and on
    // some browsers a tap; where it is missing or refuses, copy a selection.
    if (navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
        try {
            await navigator.clipboard.writeText(text);
            return 'copied';
        } catch { /* fall through */ }
    }
    return copyBySelection(text) ? 'copied' : 'unavailable';
}

// A server on plain http, as on many boats, gets neither Web Share nor the
// Clipboard API; copying a selection still works there, after a tap.
function copyBySelection(text) {
    const box = document.createElement('textarea');
    box.value = text;
    box.readOnly = true;   // no on-screen keyboard
    box.style.position = 'fixed';
    box.style.top = '0';
    box.style.left = '0';
    box.style.opacity = '0';
    box.style.fontSize = '16px';   // iOS zooms the page to a smaller one
    const focused = document.activeElement;
    document.body.appendChild(box);
    box.select();
    box.setSelectionRange(0, text.length);   // select() alone is not enough on iOS
    try {
        return document.execCommand('copy');
    } catch {
        return false;
    } finally {
        box.remove();
        focused?.focus?.({ preventScroll: true });
    }
}
