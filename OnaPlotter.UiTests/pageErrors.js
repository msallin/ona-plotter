// What a page did wrong during a test; fixtures.js fails the test on it.

import { expect } from '@playwright/test';

/** True for errorRelayBoot.js's POST target, `<base>/log`. */
function isRelayUrl(url) {
    return new URL(url).pathname.endsWith('/log');
}

/**
 * Collects the errors of `page` from now on: exceptions, console errors and
 * what the app relays to the server's log, without the noise of a run
 * without a server.
 */
export function watchPageErrors(page) {
    const isWebKit = page.context().browser().browserType().name() === 'webkit';
    const errors = [];
    // Blazor's crit: lines name the exception behind its error bar. CI
    // records no trace, so the bar's failure message carries them. They are
    // errors too: a page load takes the bar away, but not them.
    const critErrors = [];
    const allowed = [];
    page.on('pageerror', (e) => {
        // WebKit's wording of a CORS failure; the dev host serves the app
        // from another origin than the SignalK server it talks to.
        if (e.message.includes('due to access control checks')) return;
        errors.push(`pageerror: ${e.message}`);
    });
    // errorRelayBoot.js POSTs every client error to <base>/log. On a
    // SignalK server the plugin shim serves that route; the bare dev
    // host answers 405. Read the relayed message off the request (no
    // interception: routing slows WebKit badly on tile-heavy pages) and
    // fail the test with it, so a client error names itself.
    page.on('request', (req) => {
        if (req.method() !== 'POST' || !isRelayUrl(req.url())) return;
        let message = req.postData() ?? '';
        try { message = JSON.parse(message).message ?? message; } catch { /* keep raw body */ }
        // AlarmPublisher sends its [INFO] diagnostics through the relay
        // on purpose, so they reach the SignalK server log.
        if (String(message).startsWith('[INFO]')) return;
        errors.push(`relayed client error: ${String(message).slice(0, 2000)}`);
    });
    page.on('console', (msg) => {
        const text = msg.text();
        if (msg.type() !== 'error') return;
        if (text.includes('crit:')) {
            // Capped, so a 5 KB stack trace doesn't dominate the failure log.
            critErrors.push(text.slice(0, 4000));
            errors.push(`console.error: ${text.slice(0, 4000)}`);
            return;
        }
        // Filter expected noise.
        if (text.includes('favicon')) return;
        if (text.includes('websocket') && text.includes('1006')) return;
        // WebKit logs the links the app itself closes while they connect.
        if (isWebKit && text.includes('WebSocket is closed before the connection is established')) return;
        // The browser auto-logs every failed HTTP response as a generic
        // console error: "Failed to load resource: the server responded
        // with a status of XXX (YYY)". The C# side handles 4xx gracefully
        // (TrackApi returns null on non-2xx, the page says there is no track data),
        // and the error-relay POST to the SignalK plugin's /log endpoint
        // 400s in dev / CI where the plugin isn't loaded - so these are
        // not crashes a test should fail on.
        //
        // Real-world cases we tolerate:
        //   - 404: webapp running at localhost:5282 without a SignalK
        //     server, or v1/applicationData paths the server hasn't
        //     written to yet.
        //   - 400: SignalK history API (/signalk/v2/api/history/values)
        //     when no history provider plugin is installed; or the
        //     error-relay /log endpoint in dev / CI standalone mode.
        //
        // 401/403 stay flagged (auth misconfig is a real issue) and
        // 5xx stays flagged (server crash is a real issue).
        if (text.includes('Failed to load resource')
            && (text.includes('400 (Bad Request)')
                || text.includes('404 (Not Found)'))) return;
        // Transport-level noise: CORS preflight failure, refused
        // connection, generic ERR_FAILED. These fire when running
        // against a dev / CI environment where the SignalK server
        // (and optional Mayara radar port) isn't reachable: no bug of
        // the app.
        if (text.includes('blocked by CORS policy')) return;
        if (text.includes('due to access control checks')) return;
        if (text.includes('net::ERR_FAILED')) return;
        if (text.includes('net::ERR_CONNECTION_REFUSED')) return;
        if (text.includes('Failed to load resource: net::ERR')) return;
        // A failed fetch logs only the status; the location carries the URL.
        const url = msg.location()?.url;
        // The relay POST itself fails against the dev host; its payload
        // is already recorded by the request listener above.
        if (url && isRelayUrl(url) && text.includes('405')) return;
        errors.push(url ? `console.error: ${text} [${url}]` : `console.error: ${text}`);
    });
    return {
        /** Lets the errors that match `pattern` pass, for a test that provokes them. */
        allow(pattern) {
            allowed.push(pattern);
        },
        /** Fails on Blazor's error bar and on any error so far that is not allowed. */
        async expectNone(when = '') {
            const bar = page.locator('#blazor-error-ui');
            if (!page.isClosed() && await bar.isVisible()) {
                const text = (await bar.textContent()) ?? '(empty)';
                const critTail = critErrors.length
                    ? '\n--- Blazor crit logs ---\n' + critErrors.join('\n---\n')
                    : '\n(no crit: console output captured - run it locally for a trace)';
                throw new Error(`Blazor error UI is visible ${when}: ${text.trim()}${critTail}`);
            }
            expect(errors.filter(error => !allowed.some(pattern => pattern.test(error))),
                `console and page errors ${when}`).toEqual([]);
        },
    };
}
