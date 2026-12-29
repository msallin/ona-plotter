// Helpers of the page, which C# calls by name. A classic script loaded before
// the Blazor runtime, not a module: the map's layout tier is read
// synchronously and the navigator during start-up, and no caller pays an
// import round trip.

(function () {
    // Whether a reload would end on an error page, which never comes back by
    // itself. The chart notice's Reload (ChartUnavailable) asks first. The
    // page is asked for the way a reload gets it: the service worker answers
    // from its build cache, else from the server, else with a 504; without a
    // worker (plain http) the server answers. A 5xx or no answer counts as
    // failing, a redirect as an answer.
    window.onaReloadWouldFail = async function () {
        const giveUp = new AbortController();
        const timer = setTimeout(() => giveUp.abort(), 5000);
        try {
            const answer = await fetch(document.baseURI,
                { cache: 'no-store', redirect: 'manual', signal: giveUp.signal });
            return answer.status >= 500;
        } catch (_) { return true; } finally { clearTimeout(timer); }
    };

    /** The setting `query` (lower case) means: `name` is the element to mark
     *  and `details` the closed text to open for it, each null for none.
     *  Names win over the text below them, a name that starts with the query
     *  over one that contains it. From three letters on, the text behind a
     *  "More" counts too ("mayara", "headingTrue"). */
    function bestMatch(names, hints, details, query) {
        const none = { name: null, details: null };
        if (!query) return none;
        const has = el => el.textContent.toLowerCase().includes(query);
        const name = names.find(el => el.textContent.trim().toLowerCase().startsWith(query))
            ?? names.find(has);
        if (name) return { name, details: null };
        if (query.length < 3) return none;
        const hint = hints.find(has);
        const hidden = hint ? null : details.find(has) ?? null;
        const text = hint ?? hidden;
        return {
            name: text?.closest('.setting-field').querySelector('.setting-name') ?? null,
            details: hidden,
        };
    }

    // The "Find a setting" box of the Settings page, on every keystroke:
    // scrolls to the best match and marks it, opens the "More" it was found
    // behind and closes it again when the query moves on to another setting.
    let opened = null;
    window.onaSettingsFilter = function (query) {
        const page = document.querySelector('.app-page');
        if (!page) return;
        page.querySelectorAll('.settings-highlight')
            .forEach(el => el.classList.remove('settings-highlight'));
        const all = selector => [...page.querySelectorAll(selector)];
        const { name, details } = bestMatch(all('.form-label, .form-check-label'),
            all('.setting-hint'), all('.setting-details'), (query || '').trim().toLowerCase());
        const wanted = details?.closest('.setting-field').querySelector('.setting-more') ?? null;
        const isOpen = more => more.getAttribute('aria-expanded') === 'true';
        if (opened && opened !== wanted) {
            if (opened.isConnected && isOpen(opened)) opened.click();
            opened = null;
        }
        if (wanted && !isOpen(wanted)) {
            wanted.click();
            opened = wanted;
        }
        if (!name) return;
        name.classList.add('settings-highlight');
        name.scrollIntoView({ behavior: 'smooth', block: 'center' });
    };

    // Up and Down step a field for a value with a unit (UnitInput.razor)
    // and must not move its cursor as well.
    document.addEventListener('keydown', e => {
        if ((e.key === 'ArrowUp' || e.key === 'ArrowDown')
            && !e.shiftKey && !e.ctrlKey && !e.altKey && !e.metaKey
            && e.target.matches?.('input[role="spinbutton"]')) e.preventDefault();
    });

    // Scrolls as little as shows the `height` px at `top` of what `el` holds,
    // which a virtual list comes to hold only some frames after it is drawn.
    window.revealInElement = function (el, top, height, frames = 30) {
        if (!el) return;
        if (el.scrollHeight < top + height && frames > 0)
            requestAnimationFrame(() => window.revealInElement(el, top, height, frames - 1));
        else if (top < el.scrollTop) el.scrollTop = top;
        else if (top + height > el.scrollTop + el.clientHeight) el.scrollTop = top + height - el.clientHeight;
    };

    // For a list that got a new last entry: the route's waypoints, and the raw
    // stream, which grows too fast to glide ('instant'). A stale call, on an
    // element that is gone, must not throw into Blazor's render.
    window.scrollElementToBottom = function (el, behavior = 'smooth') {
        try {
            if (el && typeof el.scrollTo === 'function') {
                el.scrollTo({ top: el.scrollHeight, behavior });
            } else if (el) {
                el.scrollTop = el.scrollHeight;
            }
        } catch (_) { /* gone */ }
    };

    // What ClientCapabilitiesService.cs decides on whether this is a slow
    // client; 0 or "" where the browser hides it.
    window.readNavigator = () => ({
        hardwareConcurrency: navigator.hardwareConcurrency || 0,
        userAgent: navigator.userAgent || '',
    });

    // Layout tier of the map an element sits in, from the --map-tier token
    // app.css publishes on the map's children: "compact" on a compact map, ""
    // otherwise. RouteEditPanel reads it once to pick the waypoint list's
    // default, so no breakpoint is repeated in C#.
    window.mapLayoutTier = function (el) {
        try {
            return el ? getComputedStyle(el).getPropertyValue('--map-tier').trim() : '';
        } catch (_) { return ''; }
    };
})();
