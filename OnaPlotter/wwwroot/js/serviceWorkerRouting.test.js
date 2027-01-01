// Tests for service-worker.js: request routing (routeFor), the build
// cache's install, how the worker answers each route, and the tile cache
// trim. The worker is a classic script, evaluated in a vm context by
// __tests__/serviceWorkerHarness.mjs with an in-memory CacheStorage.
// Run with: node --test OnaPlotter/wwwroot/js/serviceWorkerRouting.test.js

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { SW_SOURCE, loadWorker, newBrowser, dispatch, fetchEvent, startFetchEvent } from './__tests__/serviceWorkerHarness.mjs';

const SUB = 'http://boat.local:3000/signalk-onaplotter/';
const ROOT = 'http://localhost:5282/';

// A published build's list, as the Release publish writes it.
const PUBLISHED = [
    '_framework/blazor.webassembly.js', '_framework/dotnet.js',
    '_framework/dotnet.native.l9w6gmu0b1.wasm', '_framework/OnaPlotter.fs8ygj2sr2.wasm',
    'js/errorRelayBoot.js', 'js/hudLayout.js', 'js/gl/glInterop.js', 'js/glInterop.7HD2KQ1M.js',
];

const PARTIAL = 'ona-plotter-partial-v1';

/** The worker's own CACHE_NAME for a published build. */
const cacheNameOf = (w) => w.constant('CACHE_NAME');

/** A host that serves `build` (a label) for every in-scope file. */
const urlOf = (request) => (typeof request === 'string' ? request : request.url);
const host = (build) => async (request) => new Response(bodyOf(build, new URL(urlOf(request)).pathname));
/** What it answers: the page boots the app and the configuration is an
 *  object, as the worker checks; every other body names build and path. */
function bodyOf(build, pathname) {
    if (pathname.endsWith('/')) return `${build}:${pathname} <script src="_framework/blazor.webassembly.js"></script>`;
    if (pathname.endsWith('/appsettings.json')) return `{"host":"${build}"}`;
    return `${build}:${pathname}`;
}
const PAGE = '/signalk-onaplotter/';

/** A published worker whose install of `build` has completed. */
async function installed(build = 'N', options = {}) {
    const w = loadWorker(SUB, { publishedAssets: PUBLISHED, fetch: host(build), ...options });
    await dispatch(w, 'install');
    return w;
}

describe('routeFor under the SignalK webapp subpath', () => {
    const w = loadWorker(SUB);
    const r = (p, mode) => w.routeFor(p, w.scopePath, mode);

    it('sends every file of the webapp to the build cache', () => {
        for (const p of ['js/deadman.js', 'css/app.css',
                         '_framework/dotnet.js', '_framework/blazor.webassembly.js',
                         '_framework/dotnet.native.l9w6gmu0b1.wasm', 'OnaPlotter.styles.css',
                         'js/gl/glInterop.js', 'js/glInterop.7HD2KQ1M.js', 'js/gl/glRenderer.js',
                         'index.html', '', 'favicon.svg']) {
            assert.equal(r(`/signalk-onaplotter/${p}`), 'build', p);
        }
    });

    it('keeps the deployment\'s configuration out of the build', () => {
        assert.equal(r('/signalk-onaplotter/appsettings.json'), 'config');
        assert.equal(r('/signalk-onaplotter/appsettings.Production.json'), 'config');
        assert.equal(r('/signalk-onaplotter/js/appsettings.json'), 'build', 'only at the scope root');
        assert.equal(r('/signalk-onaplotter/appsettings.json.bak'), 'build');
    });

    it('routes page loads anywhere under the scope to the build\'s document', () => {
        assert.equal(r('/signalk-onaplotter/map', 'navigate'), 'navigate');
        assert.equal(r('/signalk-onaplotter/settings/display', 'navigate'), 'navigate');
        assert.equal(r('/signalk-onaplotter/', 'navigate'), 'navigate');
        assert.equal(r('/signalk-onaplotter/map', 'cors'), 'build');
    });

    it('routes SignalK API and chart tiles by absolute path', () => {
        assert.equal(r('/signalk/v1/api/vessels/self'), 'passthrough');
        assert.equal(r('/signalk'), 'passthrough');
        assert.equal(r('/signalk/chart-tiles/noaa/12/1/2.png'), 'tiles');
    });

    it('caches every chart provider\'s tiles, wherever it mounts them', () => {
        // Templates from the server's chart list end in {z}/{x}/{y}.
        for (const p of ['/signalk/chart-tiles/noaa/12/1/2.png',
                         '/signalk/v2/api/resources/charts/osm/5/16/10',
                         '/signalk/v1/api/resources/charts/osm/5/16/10.png',
                         '/plugins/signalk-charts-provider-simple/osm/5/16/10.png',
                         '/plugins/charts/seamarks/14/8530/5917.pbf',
                         '/plugins/x/tiles/3/2/1.jpeg', '/plugins/x/tiles/3/2/1.jpg']) {
            assert.equal(r(p), 'tiles', p);
        }
        // Server endpoints that are not tiles keep passing through.
        for (const p of ['/plugins/anchoralarm/dropAnchor', '/signalk/v1/api/vessels/self',
                         '/signalk/v2/api/resources/charts', '/plugins/x/5/16', '/plugins/x/a/16/10.png',
                         '/signalk/v2/api/resources/charts/osm/5/16/10.html']) {
            assert.equal(r(p), 'passthrough', p);
        }
        // A tile-shaped path of the webapp itself stays in the build.
        assert.equal(r('/signalk-onaplotter/plugins/x/1/2/3.png'), 'build');
    });

    it('never answers the server\'s own endpoints from a cache', () => {
        // An offline login-status probe must fail, so the app shows it
        // does not know, instead of reporting the last login it saw.
        assert.equal(r('/skServer/loginStatus'), 'passthrough');
        assert.equal(r('/skServer'), 'passthrough');
        assert.equal(r('/plugins/anchoralarm/dropAnchor'), 'passthrough');
        assert.equal(r('/admin/'), 'passthrough');
        assert.equal(r('/admin/', 'navigate'), 'passthrough');
        // The server root and other webapps are not part of the webapp.
        assert.equal(r('/'), 'passthrough');
        assert.equal(r('/other-app/js/main.js'), 'passthrough');
        assert.equal(r('/other-app/', 'navigate'), 'passthrough');
    });

    it('does not mistake the webapp prefix for the SignalK API', () => {
        assert.equal(r('/signalk-onaplotter/favicon.svg'), 'build');
        assert.equal(r('/signalk-onaplotter/admin/help.html'), 'build');
        assert.equal(r('/skServerX/a.js'), 'passthrough', 'outside the scope, not a server path');
    });

    it('matches what the AGENTS.md cache-stickiness footgun says', () => {
        // The footgun is where contributors learn how the worker serves
        // the app; every _framework/ loader it names must route to the
        // build cache, and it must not name files the publish lacks.
        const agents = readFileSync(fileURLToPath(new URL('../../../AGENTS.md', import.meta.url)), 'utf8');
        const footgun = agents.match(/\*\*Service-worker cache stickiness\.\*\*[\s\S]*?\n\n/)?.[0];
        assert.ok(footgun, 'footgun paragraph present');
        assert.doesNotMatch(footgun, /blazor\.boot\.json/);
        const loaders = [...footgun.matchAll(/`_framework\/([\w.]+\.js)`/g)].map((m) => m[1]);
        assert.deepEqual(loaders, ['blazor.webassembly.js', 'dotnet.js']);
        for (const name of loaders) assert.equal(r(`/signalk-onaplotter/_framework/${name}`), 'build', name);
    });
});

describe('routeFor at the root scope', () => {
    const w = loadWorker(ROOT);
    const r = (p, mode) => w.routeFor(p, w.scopePath, mode);

    it('matches the standalone layout', () => {
        assert.equal(r('/'), 'build');
        assert.equal(r('/js/gl/glInterop.js'), 'build');
        assert.equal(r('/appsettings.json'), 'config');
        assert.equal(r('/map', 'navigate'), 'navigate');
    });

    it('leaves the Signal K server\'s paths alone even though they are in scope', () => {
        // Behind a reverse proxy that serves Signal K and the image on one
        // origin, the root scope covers the server's paths too.
        assert.equal(r('/skServer/loginStatus'), 'passthrough');
        assert.equal(r('/signalk/v1/api/vessels/self'), 'passthrough');
        assert.equal(r('/plugins/anchoralarm/dropAnchor'), 'passthrough');
        assert.equal(r('/admin'), 'passthrough');
        assert.equal(r('/skServer/loginStatus', 'navigate'), 'passthrough');
        assert.equal(r('/signalk-onaplotter-not-a-server-path.css'), 'build');
    });
});

describe('install', () => {
    it('precaches the shell and every published asset into CACHE_NAME', async () => {
        const w = await installed();
        const name = cacheNameOf(w);
        for (const p of ['', 'css/app.css', 'css/bootstrap/bootstrap.min.css', 'fonts/InterVariable.woff2',
                         'OnaPlotter.styles.css', ...PUBLISHED]) {
            assert.equal(await w.caches.text(name, `${SUB}${p}`), bodyOf('N', PAGE + p), p);
        }
    });

    it('keeps the configuration in its own cache, not the build\'s', async () => {
        const w = await installed();
        assert.equal(await w.caches.text('ona-plotter-config-v2', `${SUB}appsettings.json`),
            '{"host":"N"}');
        assert.equal(await w.caches.text(cacheNameOf(w), `${SUB}appsettings.json`), undefined);
    });

    it('fetches each file once', async () => {
        const w = await installed();
        const urls = w.fetchCalls.map((c) => c.url);
        assert.equal(new Set(urls).size, urls.length);
    });

    it('fetches past the HTTP cache\'s heuristics', async () => {
        // A host without Cache-Control lets the browser call an old copy
        // fresh; the install must still get this build's files.
        const w = await installed();
        assert.deepEqual([...new Set(w.fetchCalls.map((c) => c.cache))], ['no-cache']);
    });

    it('copies fingerprinted files an older build holds and fetches the rest', async () => {
        // A deploy changes the app assembly and the bundle; the rest of
        // the runtime is already on the device under the same names.
        const w = loadWorker(SUB, { publishedAssets: PUBLISHED, fetch: host('N1') });
        await w.caches.seed('ona-plotter-older', {
            [`${SUB}_framework/dotnet.native.l9w6gmu0b1.wasm`]: 'old runtime',
            [`${SUB}_framework/dotnet.js`]: 'old loader',
            [`${SUB}js/gl/glInterop.js`]: 'old re-export',
        });
        await dispatch(w, 'install');
        const name = cacheNameOf(w);
        assert.equal(await w.caches.text(name, `${SUB}_framework/dotnet.native.l9w6gmu0b1.wasm`), 'old runtime');
        assert.ok(!w.fetchCalls.some((c) => c.url.endsWith('dotnet.native.l9w6gmu0b1.wasm')));
        // Stable names may hold other bytes now: always fetched.
        assert.equal(await w.caches.text(name, `${SUB}_framework/dotnet.js`), 'N1:/signalk-onaplotter/_framework/dotnet.js');
        assert.equal(await w.caches.text(name, `${SUB}js/gl/glInterop.js`), 'N1:/signalk-onaplotter/js/gl/glInterop.js');
    });

    it('takes only a hash at the end of a published name for one that fixes the bytes', () => {
        const { isFingerprinted } = loadWorker(SUB).context;
        for (const [name, expected] of [
            ['_framework/dotnet.native.l9w6gmu0b1.wasm', true], ['js/glInterop.7HD2KQ1M.js', true],
            ['_framework/blazor.webassembly.js', false], ['_framework/dotnet.l9w6gmu0b1.js.map', false],
            ['css/app.l9w6gmu0b1.css', false], ['old/js/glInterop.7HD2KQ1M.js', false],
            ['js/glInterop.7HD2KQ1M.js.map', false],
        ]) assert.equal(isFingerprinted(name), expected, name);
    });

    it('deletes the partial cache and fails when a file cannot be fetched', async () => {
        // The previous worker and its complete cache stay in charge.
        const w = loadWorker(SUB, {
            publishedAssets: PUBLISHED,
            fetch: async (request) => (request.url.endsWith('dotnet.js')
                ? new Response('', { status: 404 }) : new Response('x')),
        });
        await w.caches.seed('ona-plotter-previous', { [SUB]: 'previous index' });
        await assert.rejects(dispatch(w, 'install'));
        assert.equal(await w.caches.has(cacheNameOf(w)), false);
        assert.equal(await w.caches.text('ona-plotter-previous', SUB), 'previous index');
    });

    it('deletes the partial cache and fails when storage is full', async () => {
        const w = loadWorker(SUB, { publishedAssets: PUBLISHED, fetch: host('N') });
        // Full only once the build's own cache holds a part of it.
        w.caches.failPut = (cache, url) => {
            if (cache === cacheNameOf(w) && url.endsWith('.wasm')) throw new DOMException('quota', 'QuotaExceededError');
        };
        await assert.rejects(dispatch(w, 'install'), { name: 'QuotaExceededError' });
        assert.equal(await w.caches.has(cacheNameOf(w)), false);
        assert.equal(await w.caches.has(PARTIAL), false, 'nor what was fetched, which fills it too');
    });

    const RUNTIME = '_framework/dotnet.native.l9w6gmu0b1.wasm';
    const APP = '_framework/OnaPlotter.fs8ygj2sr2.wasm';

    /** A worker whose install failed at the app assembly: `at` answers for it. */
    async function interrupted(at) {
        const w = loadWorker(SUB, {
            publishedAssets: PUBLISHED,
            fetch: async (request) => (request.url.endsWith(APP) ? at() : host('N')(request)),
        });
        await assert.rejects(dispatch(w, 'install'));
        w.fetchImpl = host('N');
        w.fetchCalls.length = 0;
        return w;
    }
    const fetchedNames = (w) => w.fetchCalls.map((c) => c.url.slice(SUB.length));

    it('fetches only the rest of the fingerprinted files after a dropped link', async () => {
        const w = await interrupted(() => Promise.reject(new TypeError('dropped')));
        await dispatch(w, 'install');
        const again = fetchedNames(w);
        assert.ok(again.includes(APP));
        assert.ok(!again.includes(RUNTIME) && !again.includes('js/glInterop.7HD2KQ1M.js'));
        // A name that may stand for other bytes by now is asked for again.
        assert.ok(again.includes('_framework/dotnet.js'));
        for (const p of ['', ...PUBLISHED]) {
            assert.equal(await w.caches.text(cacheNameOf(w), `${SUB}${p}`), bodyOf('N', PAGE + p), p);
        }
        assert.equal(await w.caches.has(PARTIAL), false);
    });

    const signIn = (type = 'text/html; charset=utf-8') => new Response('<!DOCTYPE html><style>body { margin: 0 }</style>Marina Wi-Fi',
        { headers: { 'content-type': type } });
    const redirected = (response) => Object.defineProperty(response, 'redirected', { value: true });

    it('fails on a network\'s sign-in page in place of any file, and installs once the host answers', async () => {
        // Installed as dotnet.js or the page, it would keep the build from
        // booting, offline too, until the helm clears the site's data.
        const everywhere = [...PUBLISHED, '', 'OnaPlotter.styles.css', 'manifest.json', 'icon-192.png', 'appsettings.json'];
        for (const p of everywhere) {
            // A page and a configuration are told by what they hold, a
            // file by the answer's type and by having come directly.
            const isText = p === '' || p === 'appsettings.json';
            for (const answer of [signIn, isText ? () => signIn('text/plain') : () => redirected(new Response('x'))]) {
                const browser = newBrowser();
                await browser.caches.seed('ona-plotter-previous', { [SUB]: 'previous index' });
                await browser.caches.seed('ona-plotter-config-v2', { [`${SUB}appsettings.json`]: '{"previous":1}' });
                const w = loadWorker(SUB, {
                    publishedAssets: PUBLISHED, browser,
                    fetch: async (request) => (request.url === `${SUB}${p}` ? answer() : host('N')(request)),
                });
                await assert.rejects(dispatch(w, 'install'), undefined, p);
                assert.equal(await w.caches.has(cacheNameOf(w)), false, p);
                assert.equal(await w.caches.text('ona-plotter-previous', SUB), 'previous index');
                assert.equal(await w.caches.text('ona-plotter-config-v2', `${SUB}appsettings.json`), '{"previous":1}');

                w.fetchImpl = host('N');
                await dispatch(w, 'install');
                assert.equal(await w.caches.text(cacheNameOf(w), `${SUB}_framework/dotnet.js`), bodyOf('N', `${PAGE}_framework/dotnet.js`));
                if (p !== 'appsettings.json') assert.equal(await w.caches.text(cacheNameOf(w), `${SUB}${p}`), bodyOf('N', PAGE + p), p);
            }
        }
    });

    it('fetches a file again that an older build holds as a sign-in page', async () => {
        const w = loadWorker(SUB, { publishedAssets: PUBLISHED, fetch: host('N1') });
        (await w.caches.open('ona-plotter-older')).entries.set(`${SUB}${RUNTIME}`, signIn());
        await dispatch(w, 'install');
        assert.equal(await w.caches.text(cacheNameOf(w), `${SUB}${RUNTIME}`), bodyOf('N1', PAGE + RUNTIME));
    });

    for (const [name, end] of [['\\n', '\n'], ['\\r\\n', '\r\n'], ['\\r', '\r']]) it(`takes a configuration with comments, as .NET does, its lines ending in ${name}`, async () => {
        const text = `\uFEFF${end}// staging${end}/** the boat's${end} * server */ { "SignalK": { "ServerUrl": "auto", } }`;
        const w = loadWorker(SUB, {
            publishedAssets: PUBLISHED,
            fetch: async (request) => (request.url.endsWith('appsettings.json') ? new Response(text) : host('N')(request)),
        });
        await dispatch(w, 'install');
        assert.equal(await w.caches.has(cacheNameOf(w)), true);
    });

    it('knows the app\'s own page and configuration', async () => {
        const w = loadWorker(SUB);
        const file = (rel) => new Response(readFileSync(fileURLToPath(new URL(`../${rel}`, import.meta.url)), 'utf8'));
        assert.equal(await w.constant('isAppPage')(file('index.html')), true);
        assert.equal(await w.constant('isConfig')(file('appsettings.json')), true);
    });

    it('drops what an interrupted install of another build left, and serves none of it', async () => {
        const w = loadWorker(SUB, { publishedAssets: PUBLISHED, fetch: () => Promise.reject(new TypeError('offline')) });
        const other = '_framework/OnaPlotter.0123456789.wasm';
        await w.caches.seed(PARTIAL, { [`${SUB}${other}`]: 'another build\'s' });
        assert.equal((await fetchEvent(w, other)).status, 504);
        await assert.rejects(dispatch(w, 'install'));
        assert.equal(await w.caches.text(PARTIAL, `${SUB}${other}`), undefined);
    });

    it('caches nothing for a Debug build', async () => {
        // dotnet run serves sources that change on every save.
        const w = loadWorker(SUB, { fetch: host('dev') });
        await dispatch(w, 'install');
        assert.deepEqual(await w.caches.keys(), []);
    });

    it('ships an empty list in source for the publish to fill', () => {
        // stamp-cache-name.mjs needs exactly this one-line declaration.
        assert.equal(SW_SOURCE.match(/^const PUBLISHED_ASSETS = \[.*\];$/gm)?.length, 1);
        assert.match(SW_SOURCE, /^const PUBLISHED_ASSETS = \[\];$/m);
    });

    it('precaches every same-origin asset index.html loads', async () => {
        // A render-blocking stylesheet or boot script the install skips
        // is missing on the first offline boot after an update. Entries
        // under the publish-listed directories are covered in Release.
        const { PRECACHED_DIRS } = await import('../../../scripts/stamp-cache-name.mjs');
        const html = readFileSync(fileURLToPath(new URL('../index.html', import.meta.url)), 'utf8');
        // <link rel="stylesheet" href="css/app.css" /> -> "css/app.css"
        // <script src="_framework/blazor.webassembly.js"> -> "_framework/blazor.webassembly.js"
        const refs = [...html.matchAll(/<(?:link|script)\b[^>]*\s(?:href|src)="([^"]+)"/g)]
            .map((m) => m[1])
            .filter((ref) => !/^[a-z]+:|^\/\//i.test(ref));
        assert.ok(refs.includes('OnaPlotter.styles.css') && refs.includes('_framework/blazor.webassembly.js'),
            `parsed ${refs}`);
        const w = await installed();
        const name = cacheNameOf(w);
        for (const ref of refs) {
            const covered = await w.caches.text(name, `${SUB}${ref}`) !== undefined
                || PRECACHED_DIRS.some((dir) => ref.startsWith(`${dir}/`));
            assert.ok(covered, `${ref} is loaded by index.html but not precached`);
        }
    });
});

describe('serving a published build', () => {
    it('answers the build\'s files from CACHE_NAME even when the host has newer ones', async () => {
        // The interrupted update: build N is installed, the host already
        // serves N+1. Fetching N+1's dotnet.js next to N's assemblies is
        // what booted a mixed build; the worker never asks the host.
        const w = await installed('N');
        w.fetchImpl = host('N+1');
        w.fetchCalls.length = 0;
        for (const p of ['_framework/dotnet.js', '_framework/blazor.webassembly.js', 'js/gl/glInterop.js']) {
            const res = await fetchEvent(w, p);
            assert.equal(await res.text(), bodyOf('N', PAGE + p), p);
        }
        assert.equal(await (await fetchEvent(w, 'map', { mode: 'navigate' })).text(), bodyOf('N', PAGE));
        assert.deepEqual(w.fetchCalls, []);
    });

    it('still boots the installed build offline after an interrupted update', async () => {
        const w = await installed('N');
        w.fetchImpl = () => Promise.reject(new TypeError('offline'));
        assert.equal(await (await fetchEvent(w, 'map', { mode: 'navigate' })).text(), bodyOf('N', PAGE));
        for (const p of PUBLISHED) {
            assert.equal(await (await fetchEvent(w, p)).text(), bodyOf('N', PAGE + p), p);
        }
    });

    it('never writes CACHE_NAME at runtime', async () => {
        // Only the install fills a build's cache, so it holds one build.
        const w = await installed('N');
        const installWrites = w.caches.writes.filter((x) => x.cache === cacheNameOf(w)).length;
        w.fetchImpl = host('N+1');
        await fetchEvent(w, 'map', { mode: 'navigate' });
        await fetchEvent(w, '_framework/dotnet.js');
        await fetchEvent(w, 'js/version.g.js?_=1');
        await fetchEvent(w, 'appsettings.json');
        assert.equal(w.caches.writes.filter((x) => x.cache === cacheNameOf(w)).length, installWrites);
    });

    it('fetches a file the build does not list from the host, uncached', async () => {
        // UpdateChecker polls js/version.g.js with a query string to see
        // the host's build; it must reach the host.
        const w = await installed('N');
        w.fetchImpl = host('N+1');
        const res = await fetchEvent(w, 'js/version.g.js?_=1');
        assert.equal(await res.text(), 'N+1:/signalk-onaplotter/js/version.g.js');
        assert.equal(await w.caches.match(`${SUB}js/version.g.js?_=1`), undefined);
    });

    it('answers a file it cannot fetch with a 504', async () => {
        const w = await installed('N');
        w.fetchImpl = () => Promise.reject(new TypeError('offline'));
        assert.equal((await fetchEvent(w, 'js/version.g.js?_=1')).status, 504);
    });

    it('reads the configuration from the host when online and keeps a copy', async () => {
        const w = await installed('N');
        w.fetchImpl = async () => new Response('{"SignalK":{"ServerUrl":"auto"}}');
        assert.equal(await (await fetchEvent(w, 'appsettings.json')).text(), '{"SignalK":{"ServerUrl":"auto"}}');
        assert.equal(await w.caches.text('ona-plotter-config-v2', `${SUB}appsettings.json`),
            '{"SignalK":{"ServerUrl":"auto"}}');
    });

    it('answers the configuration from its cache in place of a sign-in page, which it does not keep', async () => {
        const w = await installed('N');
        for (const fetch of [async () => new Response('<html>Sign in</html>'), () => Promise.reject(new TypeError('offline'))]) {
            w.fetchImpl = fetch;
            assert.equal(await (await fetchEvent(w, 'appsettings.json')).text(), '{"host":"N"}');
        }
    });

    it('takes neither a sign-in page nor a file with everything commented out for a configuration', async () => {
        const w = await installed('N');
        for (const text of ['<html>Sign in</html>', '// { "SignalK": {} }']) {
            w.fetchImpl = async () => new Response(text);
            const answer = await fetchEvent(w, 'appsettings.Production.json');
            assert.equal(answer.headers.get('X-Ona-Offline'), '1', text);
        }
    });

    it('answers the configuration from its cache when the host fails, and an error as it came without a copy', async () => {
        // A proxy while the host restarts; most hosts have no Production file.
        const w = await installed('N');
        w.fetchImpl = async ({ url }) => new Response('', { status: url.endsWith('/appsettings.json') ? 503 : 404 });
        assert.equal(await (await fetchEvent(w, 'appsettings.json')).text(), '{"host":"N"}');
        assert.equal((await fetchEvent(w, 'appsettings.Production.json')).status, 404);
    });

    it('does not take over the copy an old worker may have stored a sign-in page in', async () => {
        const w = loadWorker(SUB, { publishedAssets: PUBLISHED, fetch: host('N') });
        await w.caches.seed('ona-plotter-config-v1', { [`${SUB}appsettings.json`]: '<html>Sign in</html>' });
        await dispatch(w, 'install');
        w.fetchImpl = () => Promise.reject(new TypeError('offline'));
        assert.equal(await (await fetchEvent(w, 'appsettings.json')).text(), '{"host":"N"}');
    });

    it('answers the configuration from its cache offline', async () => {
        const w = await installed('N');
        w.fetchImpl = () => Promise.reject(new TypeError('offline'));
        assert.equal(await (await fetchEvent(w, 'appsettings.json')).text(), '{"host":"N"}');
    });

    it('stops asking a dead host for a while after one failure', async () => {
        // A boot on a dead host waits out one timeout, not one per request.
        const w = await installed('N');
        w.fetchImpl = () => Promise.reject(new TypeError('offline'));
        w.fetchCalls.length = 0;
        await fetchEvent(w, 'appsettings.json');
        await fetchEvent(w, 'appsettings.Production.json');
        await fetchEvent(w, 'js/version.g.js?_=1');
        w.browser.clock.now += 29_999;
        await fetchEvent(w, 'appsettings.json');
        assert.equal(w.fetchCalls.length, 1);
        w.browser.clock.now++;
        await fetchEvent(w, 'appsettings.json');
        assert.equal(w.fetchCalls.length, 2);
    });

    it('asks a dead host all the same when the page wants to know whether it is back', async () => {
        const w = await installed('N');
        w.fetchImpl = () => Promise.reject(new TypeError('offline'));
        await fetchEvent(w, 'appsettings.json');
        w.fetchImpl = host('N+1');
        assert.equal((await fetchEvent(w, 'js/version.g.js?_=1', { cache: 'no-store' })).status, 200);
        // It is: the other requests ask it again too.
        assert.equal(await (await fetchEvent(w, 'appsettings.json')).text(), '{"host":"N+1"}');
    });

    it('times out a host that stalls after the headers', async () => {
        // The timer runs until the last byte of the body.
        for (const [file, status, ms] of [['appsettings.json', 200, 2500], ['js/version.g.js?_=1', 504, 30_000]]) {
            const w = await installed('N');
            w.fetchImpl = async (request, { signal }) => new Response(new ReadableStream({
                start: (body) => signal.addEventListener('abort', () => body.error(signal.reason)),
            }));
            const pending = fetchEvent(w, file);
            await new Promise((resolve) => setImmediate(resolve));
            w.fireTimers(ms);
            const answer = await pending;
            assert.equal(answer.status, status, file);
            assert.equal(await answer.text(), status === 200 ? '{"host":"N"}' : '');
        }
    });

    it('asks the host itself for the configuration, not the HTTP cache', async () => {
        const w = await installed('N');
        w.fetchCalls.length = 0;
        await fetchEvent(w, 'appsettings.json');
        assert.deepEqual(w.fetchCalls.map((c) => c.cache), ['no-cache']);
        assert.ok(w.timers.every((timer) => timer === null), 'the timeout ended with the answer');
    });

    it('keeps a plugin-served chart tile for offline use', async () => {
        const w = await installed('N');
        const url = '/plugins/signalk-charts-provider-simple/osm/5/16/10.png';
        assert.equal(await (await fetchEvent(w, url)).text(), `N:${url}`);
        await new Promise((resolve) => setImmediate(resolve));
        w.fetchImpl = () => Promise.reject(new TypeError('offline'));
        assert.equal(await (await fetchEvent(w, url)).text(), `N:${url}`);
        assert.equal(await w.caches.text('ona-plotter-tiles-v1', `http://boat.local:3000${url}`), `N:${url}`);
    });

    it('leaves what is no GET of its own origin to the browser', async () => {
        const w = await installed('N');
        assert.equal(await fetchEvent(w, 'appsettings.json', { method: 'POST' }), null);
        assert.equal(await fetchEvent(w, 'https://charts.example/signalk/chart-tiles/noaa/12/1/2.png'), null);
    });

    it('passes on an answer of the host that has no body', async () => {
        const w = await installed('N');
        w.fetchImpl = async () => new Response(null, { status: 204 });
        assert.equal((await fetchEvent(w, 'js/version.g.js?_=1')).status, 204);
    });

    it('asks the host when the cache layer fails', async () => {
        const w = await installed('N');
        w.fetchImpl = host('N+1');
        w.caches.match = () => Promise.reject(new DOMException('corrupt', 'UnknownError'));
        const doc = await fetchEvent(w, 'map', { mode: 'navigate' });
        assert.equal(await doc.text(), 'N+1:/signalk-onaplotter/map');
        const file = await fetchEvent(w, 'js/gl/glInterop.js');
        assert.equal(await file.text(), 'N+1:/signalk-onaplotter/js/gl/glInterop.js');
        assert.equal(await (await fetchEvent(w, 'appsettings.json')).text(), '{"host":"N+1"}');

        w.fetchImpl = () => Promise.reject(new TypeError('offline'));
        assert.equal((await fetchEvent(w, 'appsettings.json')).status, 504);
    });

    it('answers with the host\'s configuration when the copy cannot be stored', async () => {
        const w = await installed('N');
        w.fetchImpl = host('N+1');
        w.caches.failPut = () => { throw new DOMException('quota', 'QuotaExceededError'); };
        assert.equal(await (await fetchEvent(w, 'appsettings.json')).text(), '{"host":"N+1"}');
        assert.equal(await w.caches.text('ona-plotter-config-v2', `${SUB}appsettings.json`), '{"host":"N"}');
    });

    it('leaves the Signal K server\'s paths and other webapps to the browser', async () => {
        const w = await installed('N');
        for (const url of ['/signalk/v1/api/vessels/self', '/skServer/loginStatus',
                           '/plugins/anchoralarm/dropAnchor', '/other-app/js/main.js']) {
            assert.equal(await fetchEvent(w, url), null, url);
        }
    });
});

describe('updates', () => {
    const META = `${SUB}__builds__`;

    /** Build `build`'s worker on the shared browser, serving `label`. */
    function worker(browser, build, label = build) {
        return loadWorker(SUB, { publishedAssets: PUBLISHED, build, fetch: host(label), browser });
    }

    /** A worker that installed and activated: the browser's active build. */
    async function active(browser, build, label = build) {
        const w = worker(browser, build, label);
        await dispatch(w, 'install');
        await dispatch(w, 'activate');
        return w;
    }

    /** A worker that installed (registration.installing meanwhile) and
     *  now waits behind the active one. */
    async function waiting(browser, build, label = build) {
        const w = worker(browser, build, label);
        browser.registration.installing = { state: 'installing' };
        await dispatch(w, 'install');
        browser.registration.installing = null;
        browser.registration.waiting = { state: 'installed' };
        return w;
    }

    /** A host serving build `label` whose service-worker.js carries
     *  CACHE_NAME `ona-plotter-<workerBuild>`. */
    const hostOf = (label, workerBuild) => async (request) => (urlOf(request).endsWith('/service-worker.js')
        ? new Response(`const CACHE_NAME = 'ona-plotter-${workerBuild}';`)
        : host(label)(request));

    /** Opens window `id` under worker w: a navigation it answers; the
     *  window shows up in clients.matchAll() once its document loaded. */
    async function openWindow(w, id) {
        const doc = await fetchEvent(w, 'map', { mode: 'navigate', resultingClientId: id });
        w.browser.windows.push(id);
        return doc.text();
    }

    const closeWindow = (browser, id) => browser.windows.splice(browser.windows.indexOf(id), 1);
    const later = (browser, ms) => { browser.clock.now += ms; };
    const has = (w, build) => w.caches.has(`ona-plotter-${build}`);
    async function meta(w) {
        const stored = await w.caches.match(META, { cacheName: 'ona-plotter-meta-v1' });
        return stored ? stored.json() : null;
    }

    it('installs without taking over', async () => {
        // The new build waits for the next launch or the helm's tap.
        const w = await installed('N+1');
        assert.equal(w.skipWaitingCalls, 0);
    });

    it('takes over when the page asks for it', async () => {
        // The "Update ready" chip posts SKIP_WAITING.
        const w = await installed('N+1');
        await dispatch(w, 'message', { data: { type: 'SKIP_WAITING' } });
        assert.equal(w.skipWaitingCalls, 1);
        await dispatch(w, 'message', { data: { type: 'something-else' } });
        await dispatch(w, 'message', { data: null });
        assert.equal(w.skipWaitingCalls, 1);
    });

    it('does not claim open windows on activate', async () => {
        const browser = newBrowser();
        const n = await active(browser, 'n');
        assert.equal(n.claimCalls, 0);
    });

    it('never deletes the waiting build\'s cache when the active one prunes', async () => {
        // N is active, N+1 waits; the helm reloads instead of tapping the
        // chip. N's prune must leave N+1 alone, or N+1 takes over at the
        // next launch with no cache and the app 504s offline.
        const browser = newBrowser();
        const n = await active(browser, 'n');
        await openWindow(n, 'tab1');
        const n1 = await waiting(browser, 'n1');
        closeWindow(browser, 'tab1');
        later(browser, 61_000);
        assert.equal(await openWindow(n, 'tab2'), bodyOf('n', PAGE), 'the reload still runs N');
        assert.equal(await has(n, 'n'), true);
        assert.equal(await has(n, 'n1'), true);

        // Next launch: every window closed, N+1 takes over and prunes N.
        closeWindow(browser, 'tab2');
        later(browser, 61_000);
        browser.registration.waiting = null;
        await dispatch(n1, 'activate');
        assert.equal(await has(n1, 'n'), false);
        assert.equal(await has(n1, 'n1'), true);

        // ...and boots offline.
        n1.fetchImpl = () => Promise.reject(new TypeError('offline'));
        assert.equal(await openWindow(n1, 'tab3'), bodyOf('n1', PAGE));
        for (const p of PUBLISHED) {
            // N+1's own copy (a fingerprinted file copied over from N).
            const own = await n1.caches.text('ona-plotter-n1', `${SUB}${p}`);
            assert.ok(own, p);
            assert.equal(await (await fetchEvent(n1, p, { clientId: 'tab3' })).text(), own, p);
        }
    });

    it('keeps a just-opened window\'s record though clients.matchAll() does not list it yet', async () => {
        const browser = newBrowser();
        const n = await active(browser, 'n');
        await fetchEvent(n, 'map', { mode: 'navigate', resultingClientId: 'tab1' });
        assert.deepEqual((await meta(n)).windows, [['tab1', { build: 'ona-plotter-n', recordedAt: browser.clock.now }]]);

        // N+1 takes over (the helm tapped "Update ready" in another
        // window) before tab1 shows up: N stays for tab1.
        const n1 = await waiting(browser, 'n1');
        browser.registration.waiting = null;
        await dispatch(n1, 'activate');
        assert.equal(await has(n1, 'n'), true);

        // A window never listed for over a minute is gone.
        later(browser, 60_000);
        await dispatch(n1, 'activate');
        assert.equal(await has(n1, 'n'), true);
        later(browser, 1);
        await dispatch(n1, 'activate');
        assert.equal(await has(n1, 'n'), false);
        assert.deepEqual((await meta(n1)).windows, []);
    });

    it('serves an open window from the build it loaded, a new window from the new build', async () => {
        // Another tab took the update; this one keeps its build intact.
        const browser = newBrowser();
        const n = await active(browser, 'n');
        await openWindow(n, 'old-tab');
        const n1 = await waiting(browser, 'n1');
        browser.registration.waiting = null;
        await dispatch(n1, 'message', { data: { type: 'SKIP_WAITING' } });
        await dispatch(n1, 'activate');
        assert.equal(await has(n1, 'n'), true, 'kept while old-tab runs it');
        const old = await fetchEvent(n1, 'js/gl/glInterop.js', { clientId: 'old-tab' });
        assert.equal(await old.text(), 'n:/signalk-onaplotter/js/gl/glInterop.js');
        assert.equal(await openWindow(n1, 'new-tab'), bodyOf('n1', PAGE));
        const fresh = await fetchEvent(n1, 'js/gl/glInterop.js', { clientId: 'new-tab' });
        assert.equal(await fresh.text(), 'n1:/signalk-onaplotter/js/gl/glInterop.js');
        assert.deepEqual((await meta(n1)).windows.map(([id, rec]) => [id, rec.build]),
            [['old-tab', 'ona-plotter-n'], ['new-tab', 'ona-plotter-n1']]);
    });

    it('deletes the old build\'s cache once its last window has closed', async () => {
        const browser = newBrowser();
        const n = await active(browser, 'n');
        await openWindow(n, 'old-tab');
        const n1 = await waiting(browser, 'n1');
        browser.registration.waiting = null;
        await dispatch(n1, 'activate');
        closeWindow(browser, 'old-tab');
        later(browser, 61_000);
        await openWindow(n1, 'new-tab');
        assert.equal(await has(n1, 'n'), false);
        assert.equal(await has(n1, 'n1'), true);
        assert.equal(await n1.caches.has('ona-plotter-config-v2'), true);
        assert.equal(await n1.caches.has('ona-plotter-meta-v1'), true);
        assert.deepEqual((await meta(n1)).activated, ['ona-plotter-n1']);
    });

    /** Build n's window 'old-tab', open while n1 has taken over. */
    async function openOverAnUpdate() {
        const browser = newBrowser();
        const n = await active(browser, 'n');
        await openWindow(n, 'old-tab');
        const n1 = await waiting(browser, 'n1');
        browser.registration.waiting = null;
        await dispatch(n1, 'activate');
        const read = async () => (await fetchEvent(n1, 'js/gl/glInterop.js', { clientId: 'old-tab' })).text();
        return { browser, n1, read };
    }

    it('keeps an open window\'s build however long it is open', async () => {
        const { browser, n1, read } = await openOverAnUpdate();
        later(browser, 24 * 3_600_000);
        await openWindow(n1, 'new-tab');
        assert.equal(await read(), 'n:/signalk-onaplotter/js/gl/glInterop.js');
    });

    it('goes on answering a window from its build when the browser evicts the record', async () => {
        const { browser, read } = await openOverAnUpdate();
        await read();
        await browser.caches.delete('ona-plotter-meta-v1');
        assert.equal(await read(), 'n:/signalk-onaplotter/js/gl/glInterop.js');
    });

    it('answers a window offline from the new build when its own was evicted', async () => {
        const { browser, n1, read } = await openOverAnUpdate();
        await browser.caches.delete('ona-plotter-n');
        n1.fetchImpl = () => Promise.reject(new TypeError('offline'));
        assert.equal(await read(), 'n1:/signalk-onaplotter/js/gl/glInterop.js');
    });

    it('records no window in a browser that does not name it', async () => {
        const n = await active(newBrowser(), 'n');
        await fetchEvent(n, 'map', { mode: 'navigate' });
        assert.deepEqual((await meta(n)).windows, []);
    });

    it('keeps every old cache while a window of unknown build is open', async () => {
        // A window opened under a worker that kept no record may run any
        // older build.
        const browser = newBrowser();
        const n = await active(browser, 'n');
        browser.windows.push('unknown-tab');
        const n1 = await waiting(browser, 'n1');
        browser.registration.waiting = null;
        await dispatch(n1, 'activate');
        assert.equal(await has(n1, 'n'), true);
        assert.equal(n.claimCalls, 0);
    });

    it('does not let another webapp\'s window hold old caches', async () => {
        // Same origin, outside the scope: the Signal K admin UI.
        const browser = newBrowser();
        const n = await active(browser, 'n');
        const n1 = await waiting(browser, 'n1');
        n1.context.self.clients.matchAll = async () => [{ id: 'admin', type: 'window', url: 'http://boat.local:3000/admin/' }];
        browser.registration.waiting = null;
        await dispatch(n1, 'activate');
        assert.equal(await has(n, 'n'), false);
    });

    it('drops a cache no worker recorded only on activate with no newer worker pending', async () => {
        // A worker that kept no record left ona-plotter-v156 behind. A
        // waiting or installing build's cache is unrecorded too, so it goes
        // only while neither exists, and never on a page load.
        const browser = newBrowser();
        await browser.caches.seed('ona-plotter-v156', { [SUB]: 'legacy' });
        const n = await active(browser, 'n');
        assert.equal(await has(n, 'v156'), false);

        await browser.caches.seed('ona-plotter-v156', { [SUB]: 'legacy' });
        await openWindow(n, 'tab1');
        assert.equal(await has(n, 'v156'), true, 'not on a page load');
        closeWindow(browser, 'tab1');
        browser.registration.installing = { state: 'installing' };
        await dispatch(n, 'activate');
        assert.equal(await has(n, 'v156'), true, 'not while a newer worker installs');
        browser.registration.installing = null;
        await dispatch(n, 'activate');
        assert.equal(await has(n, 'v156'), false);
    });

    it('precaches the build again when a page load finds its cache evicted', async () => {
        const browser = newBrowser();
        const n = await active(browser, 'n');
        n.fetchImpl = hostOf('n', 'n');
        await browser.caches.delete('ona-plotter-n');
        await openWindow(n, 'tab1');
        assert.equal(await n.caches.text('ona-plotter-n', `${SUB}_framework/dotnet.js`), 'n:/signalk-onaplotter/_framework/dotnet.js');
    });

    it('does not repair from a host that serves another build', async () => {
        // Its files are N+1's: the repair would mix two builds.
        const browser = newBrowser();
        const n = await active(browser, 'n');
        n.fetchImpl = hostOf('n1', 'n1');
        n.fetchCalls.length = 0;
        await browser.caches.delete('ona-plotter-n');
        await openWindow(n, 'tab1');
        assert.equal(await has(n, 'n'), false);
        assert.equal(n.fetchCalls.filter((c) => c.url.includes('_framework/')).length, 0, 'no download');
    });

    it('does not repair while a newer worker installs or waits', async () => {
        const browser = newBrowser();
        const n = await active(browser, 'n');
        n.fetchImpl = hostOf('n', 'n');
        await browser.caches.delete('ona-plotter-n');
        browser.registration.waiting = { state: 'installed' };
        await openWindow(n, 'tab1');
        assert.equal(await has(n, 'n'), false);
    });

    it('tries the repair once per worker, not on every page load', async () => {
        // Storage still full or the host gone: no download per reload.
        const browser = newBrowser();
        const n = await active(browser, 'n');
        n.fetchImpl = () => Promise.reject(new TypeError('offline'));
        await browser.caches.delete('ona-plotter-n');
        await openWindow(n, 'tab1');
        n.fetchImpl = hostOf('n', 'n');
        n.fetchCalls.length = 0;
        later(browser, 61_000);
        await openWindow(n, 'tab2');
        assert.equal(n.fetchCalls.filter((c) => c.url.endsWith('/service-worker.js')).length, 0);
        assert.equal(await has(n, 'n'), false);
    });

    it('records both windows of two page loads that overlap', async () => {
        // Restoring two tabs: neither load's prune may drop the other's record.
        const browser = newBrowser();
        const n = await active(browser, 'n');
        await Promise.all([
            fetchEvent(n, 'map', { mode: 'navigate', resultingClientId: 'tab1' }),
            fetchEvent(n, 'map', { mode: 'navigate', resultingClientId: 'tab2' }),
        ]);
        assert.deepEqual((await meta(n)).windows.map(([id]) => id).sort(), ['tab1', 'tab2']);
    });

    it('keeps a rolled-back build\'s cache while its worker waits', async () => {
        // N, then N+1 activated; a window still runs N. The host rolls back
        // to N: N's worker installs again (same CACHE_NAME) and waits. When
        // the old window closes, N+1's prune must not delete N's cache.
        const browser = newBrowser();
        const n = await active(browser, 'n');
        await openWindow(n, 'old-tab');
        const n1 = await waiting(browser, 'n1');
        browser.registration.waiting = null;
        await dispatch(n1, 'activate');
        assert.equal(await has(n1, 'n'), true);
        await waiting(browser, 'n');
        closeWindow(browser, 'old-tab');
        later(browser, 61_000);
        await openWindow(n1, 'tab2');
        assert.equal(await has(n1, 'n'), true, 'the waiting build\'s cache');
        assert.deepEqual((await meta(n1)).activated, ['ona-plotter-n1']);
    });

    it('keeps a cache an open window runs when reinstalling its build fails', async () => {
        const browser = newBrowser();
        const n = await active(browser, 'n');
        await openWindow(n, 'tab1');
        const again = worker(browser, 'n');
        again.fetchImpl = () => Promise.reject(new TypeError('offline'));
        await assert.rejects(dispatch(again, 'install'));
        assert.equal(await has(n, 'n'), true);
    });

    it('leaves other webapps\' caches on the origin alone', async () => {
        const browser = newBrowser();
        await browser.caches.seed('workbox-precache-v2-other', { 'http://boat.local:3000/other/': 'x' });
        await active(browser, 'n');
        assert.equal(await browser.caches.has('workbox-precache-v2-other'), true);
    });

    /** The stored record of the builds, as `text`. */
    const storeMeta = (w, text) => w.caches.seed('ona-plotter-meta-v1', { [META]: text });

    it('deletes no old cache on a page load while the record cannot be read', async () => {
        for (const record of ['not json', '{}', '{"activated":5}']) {
            const w = await installed('N');
            await w.caches.seed('ona-plotter-older', { [SUB]: 'old' });
            await storeMeta(w, record);
            await openWindow(w, 'tab1');
            assert.equal(await w.caches.has('ona-plotter-older'), true, record);
            assert.deepEqual((await meta(w)).windows.map(([id]) => id), ['tab1'], record);
        }
    });

    it('records windows though an earlier change of the record failed', async () => {
        const w = await installed('N');
        await storeMeta(w, '{"windows":[["gone",null]]}');
        for (const id of ['tab1', 'tab2']) {
            await assert.rejects(fetchEvent(w, 'map', { mode: 'navigate', resultingClientId: id }), { name: 'TypeError' });
        }
        assert.deepEqual((await meta(w)).windows.map(([id]) => id), ['gone', 'tab1', 'tab2']);
    });

    it('keeps every old cache while a window cannot be recorded', async () => {
        const browser = newBrowser();
        const n = await active(browser, 'n');
        const n1 = await waiting(browser, 'n1');
        browser.registration.waiting = null;
        browser.caches.failPut = (cache) => {
            if (cache === 'ona-plotter-meta-v1') throw new DOMException('quota', 'QuotaExceededError');
        };
        browser.windows.push('tab1');
        const doc = await fetchEvent(n1, 'map', { mode: 'navigate', resultingClientId: 'tab1' });
        assert.equal(await doc.text(), bodyOf('n1', PAGE));
        assert.equal(await has(n, 'n'), true);
    });

    it('serves a window it has no record of from its own build', async () => {
        const browser = newBrowser();
        const n = await active(browser, 'n');
        const res = await fetchEvent(n, 'js/gl/glInterop.js', { clientId: 'unrecorded' });
        assert.equal(await res.text(), 'n:/signalk-onaplotter/js/gl/glInterop.js');
    });

    it('forgets a closed window whose record has no time', async () => {
        const w = await installed('N');
        await storeMeta(w, JSON.stringify({ activated: [], windows: [['gone', { build: 'ona-plotter-older' }]] }));
        await openWindow(w, 'tab1');
        assert.deepEqual((await meta(w)).windows.map(([id]) => id), ['tab1']);
    });

    it('fails the install with its own error when no window can be told', async () => {
        const w = loadWorker(SUB, { publishedAssets: PUBLISHED });
        w.context.self.clients.matchAll = () => Promise.reject(new Error('no clients'));
        await assert.rejects(dispatch(w, 'install'), { name: 'TypeError', message: 'offline' });
    });

    it('tells open windows why an install failed', async () => {
        // The Settings note shows it (storage full, or a dropped link).
        const browser = newBrowser();
        browser.windows.push('tab1');
        const w = loadWorker(SUB, { publishedAssets: PUBLISHED, build: 'n1', fetch: host('n1'), browser });
        browser.caches.failPut = (cache, url) => {
            if (url.endsWith('.wasm')) throw new DOMException('quota', 'QuotaExceededError');
        };
        await assert.rejects(dispatch(w, 'install'), { name: 'QuotaExceededError' });
        // JSON: the message object comes from the worker's realm.
        assert.equal(JSON.stringify(browser.messages),
            JSON.stringify([{ to: 'tab1', message: { type: 'INSTALL_FAILED', reason: 'QuotaExceededError' } }]));
    });
});

describe('responses the worker stores and passes on', () => {
    it('fetches a fingerprinted file an older build holds only as an error', async () => {
        const w = loadWorker(SUB, { publishedAssets: PUBLISHED, fetch: host('N1') });
        const runtime = `${SUB}_framework/dotnet.native.l9w6gmu0b1.wasm`;
        (await w.caches.open('ona-plotter-older')).entries.set(runtime, new Response('gone', { status: 404 }));
        await dispatch(w, 'install');
        assert.equal(await w.caches.text(cacheNameOf(w), runtime), 'N1:/signalk-onaplotter/_framework/dotnet.native.l9w6gmu0b1.wasm');
    });

    it('stores a redirected page as a plain one, which a navigation can use', async () => {
        const w = loadWorker(SUB, {
            publishedAssets: PUBLISHED,
            fetch: async (request) => {
                const response = await host('N')(request);
                if (request.url === SUB) Object.defineProperty(response, 'redirected', { value: true });
                return response;
            },
        });
        await dispatch(w, 'install');
        const stored = (await w.caches.open(cacheNameOf(w))).entries.get(SUB);
        assert.equal(stored.redirected, false);
        assert.equal(await stored.clone().text(), bodyOf('N', PAGE));
    });

    it('passes a navigation the build cannot answer to the host unchanged', async () => {
        // The browser follows a redirect itself (opaqueredirect).
        const w = await installed('N');
        await w.caches.delete(cacheNameOf(w));
        const redirect = { type: 'opaqueredirect', status: 0 };
        w.fetchImpl = async () => redirect;
        const doc = await fetchEvent(w, 'map', { mode: 'navigate' });
        assert.equal(doc, redirect);
        const navigation = w.fetchCalls.find((c) => c.url.endsWith('/map'));
        assert.equal(navigation.init, undefined, 'the request as the browser made it');
    });

    it('does not count a redirect as a dead host', async () => {
        const w = await installed('N');
        w.fetchImpl = async () => ({ type: 'opaqueredirect', status: 0 });
        assert.equal((await fetchEvent(w, 'js/version.g.js?_=1')).type, 'opaqueredirect');
        w.fetchImpl = host('N');
        w.fetchCalls.length = 0;
        await fetchEvent(w, 'appsettings.json');
        assert.equal(w.fetchCalls.length, 1);
    });
});

describe('serving a Debug build', () => {
    it('leaves the app\'s files to the network and still caches chart tiles', async () => {
        const w = loadWorker(SUB, { fetch: host('dev') });
        assert.equal(await fetchEvent(w, 'js/gl/glInterop.js'), null);
        assert.equal(await fetchEvent(w, 'map', { mode: 'navigate' }), null);
        assert.equal(await fetchEvent(w, 'appsettings.json'), null);
        const tile = await fetchEvent(w, '/signalk/chart-tiles/noaa/12/1/2.png');
        assert.equal(await tile.text(), 'dev:/signalk/chart-tiles/noaa/12/1/2.png');
    });
});

describe('tile requests the page has given up', () => {
    const tile = (x) => `/signalk/chart-tiles/noaa/12/${x}/2.png`;
    const settle = () => new Promise((r) => { setImmediate(r); });

    /** A worker whose requests hang until aborted or answered. */
    function hangingLink() {
        const aborted = [];
        const answers = [];
        const w = loadWorker(SUB, { fetch: (request, { signal }) => new Promise((resolve, reject) => {
            signal.throwIfAborted();
            answers.push(() => resolve(new Response('tile')));
            signal.addEventListener('abort', () => {
                aborted.push(new URL(request.url).pathname);
                reject(signal.reason);
            });
        }) });
        const ask = (x, from = {}) => fetchEvent(w, tile(x), { clientId: 'page', ...from });
        const drop = (before) =>
            dispatch(w, 'message', { data: { type: 'DROP_TILES', before }, source: { id: 'page' } });
        return { w, aborted, answers, ask, drop };
    }

    it('ends one that hangs after 90 s', async () => {
        const { w, aborted, ask } = hangingLink();
        const asked = ask(1);
        await settle();
        w.fireTimers(89_999);
        assert.deepEqual(aborted, []);
        w.fireTimers(90_000);
        assert.equal((await asked).status, 504);
    });

    it('keeps a slow one the page gave up, for when it asks again', async () => {
        const { w, answers, ask } = hangingLink();
        ask(1);
        await settle();
        w.fireTimers(75_000);
        answers[0]();
        await settle();
        assert.equal(await (await ask(1)).text(), 'tile');
        assert.equal(w.fetchCalls.length, 1);
    });

    it('answers both of two requests for one tile', async () => {
        const { answers, ask } = hangingLink();
        const both = [ask(1), ask(1)];
        await settle();
        for (const answer of answers) answer();
        for (const response of await Promise.all(both)) assert.equal(await response.text(), 'tile');
    });

    it('drops all that page asked for before it was shown again', async () => {
        const { w, aborted, ask, drop } = hangingLink();
        ask(1);
        ask(2);
        ask(3, { clientId: 'another page' });
        await settle();
        w.browser.clock.now += 20_000;
        const before = w.browser.clock.now;
        // Overtakes the message.
        ask(4);
        await settle();

        await drop(before);

        assert.deepEqual(aborted, [tile(1), tile(2)]);
    });

    it('drops them too when the clock was set back since', async () => {
        const { w, aborted, ask, drop } = hangingLink();
        ask(1);
        await settle();
        w.browser.clock.now -= 60_000;
        await drop(w.browser.clock.now);
        assert.deepEqual(aborted, [tile(1)]);
    });

    it('drops one still looked up in the cache', async () => {
        const { w, ask, drop } = hangingLink();
        const asked = ask(1);
        await drop(w.browser.clock.now + 1);
        assert.equal((await asked).status, 504);
    });

    it('ends one whose body hangs, whether the cache takes it or not', async () => {
        const aborted = [];
        const w = loadWorker(SUB, { fetch: ({ url }, { signal }) => {
            const { pathname } = new URL(url);
            signal.addEventListener('abort', () => aborted.push(pathname));
            return Promise.resolve(new Response('', { status: pathname === tile(3) ? 404 : 200 }));
        } });
        await fetchEvent(w, tile(1));
        await settle();
        const cache = await w.caches.open('ona-plotter-tiles-v1');
        cache.put = () => new Promise(() => {});
        await fetchEvent(w, tile(2));
        await fetchEvent(w, tile(3));

        w.fireTimers();

        assert.deepEqual(aborted, [tile(2), tile(3)], 'not the one the cache has');
    });

    it('ends one whose request the browser ends', async () => {
        const { aborted, ask } = hangingLink();
        const page = new AbortController();
        const asked = ask(1, { signal: page.signal });
        // Still looked up in the cache.
        page.abort();
        assert.equal((await asked).status, 504);
        assert.deepEqual(aborted, []);
    });
});

describe('which answers become stored tiles', () => {
    const TILE = 'http://boat.local:3000/signalk/chart-tiles/noaa/12/1/2.png';
    const settle = () => new Promise((r) => { setImmediate(r); });

    /** The page's answer and the stored copy when the server answers `response`. */
    async function answered(response) {
        const w = loadWorker(SUB, { fetch: async () => response });
        const answer = await fetchEvent(w, TILE);
        await settle();
        return { answer, stored: await w.caches.text('ona-plotter-tiles-v1', TILE) };
    }

    it('takes a sign-in page for a failed link, ends its request and does not store it', async () => {
        let ended = false;
        const w = loadWorker(SUB, { fetch: async (_, { signal }) => {
            signal.addEventListener('abort', () => { ended = true; });
            return new Response('<html>Sign in', { headers: { 'content-type': 'Text/HTML; charset=utf-8' } });
        } });
        const answer = await fetchEvent(w, TILE);
        await settle();
        assert.equal(answer.headers.get('X-Ona-Offline'), '1');
        assert.equal(answer.statusText, 'Sign-in page');
        assert.equal(await w.caches.text('ona-plotter-tiles-v1', TILE), undefined);
        assert.ok(ended);
    });

    it('passes on a tile the server does not want kept, and does not store it', async () => {
        for (const [control, kept] of [['max-age=60, public', 'tile'], ['private, No-Store', undefined]]) {
            const { answer, stored } = await answered(new Response('tile', { headers: { 'Cache-Control': control } }));
            assert.equal(await answer.text(), 'tile');
            assert.equal(stored, kept, control);
        }
    });

    it('passes on what the server says of a tile it has not, which many say in HTML', async () => {
        const { answer, stored } = await answered(new Response('<html>Cannot GET', { status: 404, headers: { 'content-type': 'text/html' } }));
        assert.equal(answer.status, 404);
        assert.equal(answer.headers.get('X-Ona-Offline'), null);
        assert.equal(stored, undefined);
    });

    it('passes on an answer without a tile and does not store it', async () => {
        const { answer, stored } = await answered(new Response(null, { status: 204 }));
        assert.equal(answer.status, 204);
        assert.equal(stored, undefined);
    });

    it('hands the page its tile when the cache cannot be opened or written', async () => {
        for (const breakCache of [
            (w) => { w.caches.open = () => Promise.reject(new DOMException('corrupt', 'UnknownError')); },
            (w) => { w.caches.failPut = () => { throw new DOMException('quota', 'QuotaExceededError'); }; },
        ]) {
            const w = loadWorker(SUB, { fetch: async () => new Response('tile') });
            breakCache(w);
            assert.equal(await (await fetchEvent(w, TILE)).text(), 'tile');
            await settle();
            assert.equal(w.caches.writes.length, 0);
        }
    });

    it('stores a tile the provider redirected', async () => {
        const tile = new Response('tile', { headers: { 'content-type': 'image/png' } });
        const { answer, stored } = await answered(Object.defineProperty(tile, 'redirected', { value: true }));
        assert.equal(await answer.text(), 'tile');
        assert.equal(stored, 'tile');
    });
});

describe('tiles only the browser has', () => {
    // Those of the session that installed the worker, and those that fell out
    // of the tile cache.
    const TILES = 'ona-plotter-tiles-v1';
    const TILE = 'http://boat.local:3000/signalk/chart-tiles/noaa/12/1/2.png';
    const settle = () => new Promise((r) => { setImmediate(r); });

    it('answers and stores the browser\'s copy without a server, and compares it once that is back', async () => {
        const w = loadWorker(SUB, { browserCopy: async () => new Response('first', { headers: { 'content-type': 'image/png' } }) });
        assert.equal(await (await fetchEvent(w, TILE)).text(), 'first');
        await settle();
        assert.equal(await w.caches.text(TILES, TILE), 'first');

        w.fetchImpl = async () => new Response('second', { headers: { 'content-type': 'image/png' } });
        assert.equal(await (await fetchEvent(w, TILE)).text(), 'first');
        assert.equal(await w.caches.text(TILES, TILE), 'second');
    });

    it('asks the server first', async () => {
        const w = loadWorker(SUB, { fetch: async () => new Response('second'), browserCopy: async () => new Response('first') });
        assert.equal(await (await fetchEvent(w, TILE)).text(), 'second');
    });

    it('takes no copy that is not a tile', async () => {
        for (const copy of [new Response('<html>Sign in', { headers: { 'content-type': 'text/html' } }),
                            new Response('', { status: 404 })]) {
            let ended = false;
            const w = loadWorker(SUB, { browserCopy: async (_, { signal }) => {
                signal.addEventListener('abort', () => { ended = true; });
                return copy;
            } });
            const answer = await fetchEvent(w, TILE);
            await settle();
            assert.ok(ended, 'its body is not waited for');
            assert.equal(answer.headers.get('X-Ona-Offline'), '1');
            assert.equal(await w.caches.text(TILES, TILE), undefined);
        }
    });

    it('answers the copy when the cache cannot be opened', async () => {
        const w = loadWorker(SUB, { browserCopy: async () => new Response('first') });
        w.caches.open = () => Promise.reject(new DOMException('corrupt', 'UnknownError'));
        assert.equal(await (await fetchEvent(w, TILE)).text(), 'first');
    });

    it('waits 5 s at most for a browser that asks the server for a copy it has not', async () => {
        const w = loadWorker(SUB, { browserCopy: (_, { signal }) => new Promise((_resolve, reject) => {
            signal.addEventListener('abort', () => reject(signal.reason));
        }) });
        const asked = fetchEvent(w, TILE);
        await settle();
        w.fireTimers(5000);
        assert.equal((await asked).status, 504);
    });
});

describe('stored tiles that got old', () => {
    const TILES = 'ona-plotter-tiles-v1';
    const DAY = 24 * 60 * 60 * 1000;
    const tile = (x) => `http://boat.local:3000/signalk/chart-tiles/noaa/12/${x}/2.png`;
    const stored = (w, x = 1) => w.caches.text(TILES, tile(x));
    const settle = () => new Promise((r) => { setImmediate(r); });
    const ok = (body) => new Response(body, { headers: { 'content-type': 'image/png' } });

    /** A worker that stored the first edition of tiles 1 to `count` a day ago. */
    async function aDayLater(count = 1) {
        const w = loadWorker(SUB, { fetch: async () => ok('first') });
        for (let x = 1; x <= count; x++) await fetchEvent(w, tile(x));
        await settle();
        w.browser.clock.now += DAY;
        w.fetchCalls.length = 0;
        return w;
    }

    /** Has the link hang until `answers` or an abort ends each request. */
    function hang(w) {
        const answers = [];
        const aborted = [];
        w.fetchImpl = ({ url }, { signal }) => new Promise((resolve, reject) => {
            answers.push(resolve);
            signal.addEventListener('abort', () => { aborted.push(url); reject(signal.reason); });
        });
        return { answers, aborted };
    }

    it('answers an old tile at once and has the server\'s for the next time', async () => {
        const w = await aDayLater();
        const { answers } = hang(w);
        const { answer, done } = startFetchEvent(w, tile(1));
        assert.equal(await (await answer).text(), 'first');

        await settle();
        answers[0](ok('second'));
        await done;

        assert.equal(await (await fetchEvent(w, tile(1))).text(), 'second');
        assert.deepEqual(w.fetchCalls.map((c) => c.cache), ['no-cache']);
    });

    it('asks nothing for a young one', async () => {
        const w = await aDayLater();
        w.browser.clock.now--;
        await fetchEvent(w, tile(1));
        assert.equal(w.fetchCalls.length, 0);
    });

    it('takes one without a time, or from before the clock was set back, for old', async () => {
        const w = await aDayLater();
        await w.caches.seed(TILES, { [tile(2)]: 'no time' });
        w.browser.clock.now -= DAY + 1;
        w.fetchImpl = async () => ok('second');
        await fetchEvent(w, tile(1));
        await fetchEvent(w, tile(2));
        assert.deepEqual([await stored(w, 1), await stored(w, 2)], ['second', 'second']);
    });

    it('keeps the old one for any answer that is not a tile', async () => {
        const w = await aDayLater();
        const html = { 'content-type': 'text/html' };
        for (const answer of [new Response('', { status: 500 }), new Response(null, { status: 204 }),
                              new Response('<html>Sign in', { headers: html }),
                              new Response('empty', { headers: { 'Cache-Control': 'no-store' } }),
                              // The server without its charts plugin, and the plugin before it has
                              // loaded its charts, or without the disk they are on.
                              new Response('<html>Cannot GET', { status: 404, headers: html }),
                              new Response('Not Found', { status: 404, headers: { 'content-type': 'text/plain' } })]) {
            let ended = false;
            w.fetchImpl = async (_, { signal }) => {
                signal.addEventListener('abort', () => { ended = true; });
                return answer;
            };
            await fetchEvent(w, tile(1));
            assert.equal(await stored(w), 'first');
            assert.ok(ended, 'its body is not waited for');
        }
    });

    it('asks for two at a time and for each once', async () => {
        const w = await aDayLater(4);
        const { answers } = hang(w);
        const events = [1, 2, 3, 1, 3, 4].map((x) => startFetchEvent(w, tile(x)));
        for (let answered = 0; answered < 4; answered++) {
            await settle();
            assert.equal(w.fetchCalls.length, Math.min(answered + 2, 4));
            answers[answered](ok('second'));
        }
        await Promise.all(events.map((e) => e.done));

        assert.deepEqual(w.fetchCalls.map((c) => c.url), [1, 2, 3, 4].map(tile));
        for (let x = 1; x <= 4; x++) assert.equal(await stored(w, x), 'second');
    });

    it('keeps them without a link, and gives up on those that wait', async () => {
        const w = await aDayLater(4);
        w.fetchImpl = () => Promise.reject(new TypeError('offline'));
        const events = [1, 2, 3, 4].map((x) => startFetchEvent(w, tile(x)));
        await Promise.all(events.map((e) => e.done));
        assert.ok(w.fetchCalls.length <= 2);
        for (let x = 1; x <= 4; x++) assert.equal(await stored(w, x), 'first');

        // The link is back.
        w.fetchImpl = async () => ok('second');
        await fetchEvent(w, tile(4));
        assert.equal(await stored(w, 4), 'second');
    });

    it('ends one that hangs, when the page drops its requests or after 90 s', async () => {
        const w = await aDayLater();
        const { aborted } = hang(w);
        const ends = [
            () => dispatch(w, 'message', { data: { type: 'DROP_TILES', before: w.browser.clock.now + 1 }, source: { id: 'page' } }),
            () => w.fireTimers(90_000),
        ];
        for (const end of ends) {
            const { done } = startFetchEvent(w, tile(1), { clientId: 'page' });
            await settle();
            await end();
            await done;
        }
        assert.deepEqual(aborted, [tile(1), tile(1)]);
        assert.equal(await stored(w), 'first');
    });

    it('forgets them all when the helm clears them', async () => {
        const w = await aDayLater(3);
        const { answers } = hang(w);
        const events = [1, 2, 3].map((x) => startFetchEvent(w, tile(x)));
        await settle();
        await dispatch(w, 'message', { data: { type: 'CLEAR_TILES' } });
        for (const answer of answers) answer(new Response('', { status: 500 }));
        await Promise.all(events.map((e) => e.done));
        assert.equal(await w.caches.has(TILES), false);
        assert.equal(w.fetchCalls.length, 2, 'the third no longer waits');

        w.fetchImpl = async () => ok('second');
        assert.equal(await (await fetchEvent(w, tile(3))).text(), 'second');
        await settle();
        assert.equal(await stored(w, 3), 'second');
        assert.equal(w.fetchCalls.at(-1).cache, 'no-cache');
    });
});

describe('a tile the page asks for anew', () => {
    // As it does for one whose image was damaged (js/gl/glTiles.js).
    const TILES = 'ona-plotter-tiles-v1';
    const TILE = 'http://boat.local:3000/signalk/chart-tiles/noaa/12/1/2.png';
    const settle = () => new Promise((r) => { setImmediate(r); });
    const ask = (w) => fetchEvent(w, TILE, { cache: 'reload' });

    it('comes from the server past every copy, and takes the stored one\'s place', async () => {
        const w = loadWorker(SUB, { fetch: async () => new Response('good') });
        await w.caches.seed(TILES, { [TILE]: 'damaged' });
        assert.equal(await (await ask(w)).text(), 'good');
        await settle();
        assert.deepEqual(w.fetchCalls.map((c) => c.cache), ['reload']);

        assert.equal(await (await fetchEvent(w, TILE)).text(), 'good');
        assert.equal(w.fetchCalls.length, 1, 'from the store');
    });

    it('fails without the server as one never seen does, and the stored copy stays', async () => {
        const w = loadWorker(SUB, { browserCopy: async () => new Response('damaged') });
        await w.caches.seed(TILES, { [TILE]: 'damaged' });
        const answer = await ask(w);
        await settle();
        assert.equal(answer.headers.get('X-Ona-Offline'), '1');
        assert.equal(await w.caches.text(TILES, TILE), 'damaged');
        assert.equal(w.caches.writes.length, 0);
        assert.equal(w.constant('tileRequests').size, 0);
    });
});

describe('tile requests that have ended', () => {
    const TILE = 'http://boat.local:3000/signalk/chart-tiles/noaa/12/1/2.png';
    const offline = () => Promise.reject(new TypeError('offline'));
    const tile = async () => new Response('tile');
    const signIn = async () => new Response('Sign in', { headers: { 'content-type': 'text/html' } });

    it('leave nothing behind in the worker, however they ended', async () => {
        for (const [how, options, prepare = () => {}] of [
            ['stored', { fetch: tile }],
            ['answered from the cache', {}, (w) => w.caches.seed('ona-plotter-tiles-v1', { [TILE]: 'no time' })],
            ['compared with the server\'s', { fetch: tile }, (w) => w.caches.seed('ona-plotter-tiles-v1', { [TILE]: 'no time' })],
            ['a sign-in page', { fetch: signIn }],
            ['offline', { fetch: offline }],
            ['only the browser\'s copy', { fetch: offline, browserCopy: tile }],
            ['a copy that is a sign-in page', { fetch: offline, browserCopy: signIn }],
            ['a failure of the worker', {}, (w) => { w.context.tileCacheFirstInner = offline; }],
        ]) {
            const w = loadWorker(SUB, options);
            await prepare(w);
            await fetchEvent(w, TILE);
            await new Promise((r) => { setImmediate(r); });
            assert.equal(w.constant('tileRequests').size, 0, how);
            assert.ok(w.timers.every((timer) => timer === null), how);
        }
    });

    it('nor do those the worker gave up', async () => {
        const w = loadWorker(SUB, { fetch: async () => new Response('', { status: 404 }) });
        await fetchEvent(w, TILE);
        w.fireTimers();
        assert.equal(w.constant('tileRequests').size, 0);
    });
});

describe('tile cache trim', () => {
    // Cache stand-in that counts full enumerations.
    function fakeCache(n) {
        const keys = Array.from({ length: n }, (_, i) => `t${i}`);
        return {
            enumerations: 0,
            keys: async function () { this.enumerations++; return [...keys]; },
            delete: async (k) => { keys.splice(keys.indexOf(k), 1); return true; },
            put(k) { keys.push(k); },
            get size() { return keys.length; },
        };
    }

    it('enumerates once to seed the count, then only past the cap', async () => {
        const w = loadWorker(ROOT);
        const cache = fakeCache(10);
        cache.put('a');
        await w.context.maybeTrimTileCache(cache);
        assert.equal(cache.enumerations, 1);
        for (let i = 0; i < 100; i++) {
            cache.put(`b${i}`);
            await w.context.maybeTrimTileCache(cache);
        }
        assert.equal(cache.enumerations, 1, 'no walk while under the cap');
    });

    it('walks the cache again after a trim that failed', async () => {
        const w = loadWorker(ROOT);
        const cache = fakeCache(10);
        const keys = cache.keys;
        cache.keys = () => Promise.reject(new DOMException('corrupt', 'UnknownError'));
        await w.context.maybeTrimTileCache(cache);
        cache.keys = keys;
        await w.context.maybeTrimTileCache(cache);
        assert.equal(cache.enumerations, 1);
    });

    it('walks it once for tiles stored at the same time', async () => {
        const w = loadWorker(ROOT);
        const cache = fakeCache(10);
        await Promise.all([w.context.maybeTrimTileCache(cache), w.context.maybeTrimTileCache(cache)]);
        assert.equal(cache.enumerations, 1);
    });

    it('evicts the oldest down to the low-water mark when over the cap', async () => {
        const w = loadWorker(ROOT);
        const max = w.constant('TILE_CACHE_MAX_ENTRIES');
        const cache = fakeCache(max);
        await w.context.maybeTrimTileCache(cache);
        assert.equal(cache.size, max, 'full is not over');
        cache.put('new');
        await w.context.maybeTrimTileCache(cache);
        assert.equal(cache.size, max - 250);
        // The next puts stay under the cap without another walk.
        const walks = cache.enumerations;
        for (let i = 0; i < 250; i++) {
            cache.put(`c${i}`);
            await w.context.maybeTrimTileCache(cache);
        }
        assert.equal(cache.enumerations, walks);
        cache.put('one more');
        await w.context.maybeTrimTileCache(cache);
        assert.equal(cache.size, max - 250);
    });
});

describe('synthetic offline responses', () => {
    // Every response the worker makes up when the network fails is a 504
    // carrying X-Ona-Offline: 1, so the chart counts the origin as
    // unreachable (status 0) rather than as answering.
    function assertOffline(response, statusText) {
        assert.equal(response.status, 504);
        assert.equal(response.statusText, statusText);
        assert.equal(response.headers.get('X-Ona-Offline'), '1');
    }

    const request = { url: `${SUB}x`, method: 'GET', mode: 'cors' };

    it('a chart tile the network cannot fetch', async () => {
        assertOffline(await loadWorker(SUB).context.tileCacheFirst(request), 'Offline');
    });

    it('a chart tile whose handler throws ("Tile error")', async () => {
        const w = loadWorker(SUB);
        w.context.tileCacheFirstInner = async () => { throw new Error('quota'); };
        assertOffline(await w.context.tileCacheFirst(request), 'Tile error');
    });

    it('a build file, the document and the configuration offline', async () => {
        const w = loadWorker(SUB);
        assertOffline(await w.context.fromBuildOrNetwork(cacheNameOf(w), request.url, request), 'Offline');
        assertOffline(await w.context.serveDocument(request), 'Offline');
        assertOffline(await w.context.configNetworkFirst(request), 'Offline');
    });

    it('the worker makes no 504 anywhere but offlineResponse', () => {
        const code = SW_SOURCE.split('\n').filter((line) => !line.trim().startsWith('//') && !line.trim().startsWith('*'));
        const made = code.filter((line) => /status: 504/.test(line));
        assert.equal(made.length, 1, made.join('\n'));
        assert.match(made[0], /headers: \{ \[OFFLINE_HEADER\]: '1' \}/);
    });

    it('a real server answer passes through untouched, without the header', async () => {
        const w = loadWorker(SUB, { fetch: async () => new Response('', { status: 404 }) });
        const response = await w.context.tileCacheFirst(request);
        assert.equal(response.status, 404);
        assert.equal(response.headers.get('X-Ona-Offline'), null);
    });
});
