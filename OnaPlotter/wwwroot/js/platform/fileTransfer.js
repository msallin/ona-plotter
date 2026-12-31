// Lets the helm save or open a file from in-app code (GPX import and
// export).

/** Downloads the text `content` as a file called `filename`. */
export function triggerFileDownload(filename, content) {
    const blob = new Blob([content], { type: 'application/octet-stream' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = filename;
    document.body.appendChild(a);
    a.click();
    a.remove();
    // Safari on an iPad asks "Do you want to download ...?" and reads the
    // file only after the answer, so it has to outlive the question.
    setTimeout(() => URL.revokeObjectURL(url), 60_000);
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
    // A browser without one of these APIs throws a TypeError, which counts
    // as a refusal: the next way is tried.
    try {
        await navigator.share({ title, text });
        return 'shared';
    } catch (err) {
        // The helm saw the sheet and decided not to send.
        if (err.name === 'AbortError') return 'cancelled';
    }
    // The Clipboard API needs a secure context (https or localhost) and on
    // some browsers a tap.
    try {
        await navigator.clipboard.writeText(text);
        return 'copied';
    } catch {
        return copyBySelection(text);
    }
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
        return document.execCommand('copy') ? 'copied' : 'unavailable';
    } catch {
        return 'unavailable';
    } finally {
        box.remove();
        focused?.focus({ preventScroll: true });
    }
}
