// Tests for the Release publish asset steps: the interop bundle
// (scripts/bundle-interop.mjs), the service worker's precache list and
// CACHE_NAME (scripts/stamp-cache-name.mjs) and the .br / .gz siblings
// (scripts/precompress.mjs) that deploy/index.js serves.
// Run with: node --test deploy/*.test.js

const { after, describe, it } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('fs');
const os = require('os');
const path = require('path');
const zlib = require('zlib');
const { execFileSync } = require('child_process');
const { pathToFileURL } = require('url');

const repo = path.join(__dirname, '..');
const scripts = path.join(repo, 'scripts');
const appDir = path.join(repo, 'OnaPlotter');
const tmp = () => fs.mkdtempSync(path.join(os.tmpdir(), 'ona-pub-'));

function* walk(dir, skip = () => false) {
    for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
        const full = path.join(dir, entry.name);
        if (skip(full, entry)) continue;
        if (entry.isDirectory()) yield* walk(full, skip);
        else if (entry.isFile()) yield full;
    }
}

describe('bundleInterop', () => {
    // A two-module stand-in for leafletInterop.js and one of its imports.
    function sourceTree() {
        const src = tmp();
        fs.writeFileSync(path.join(src, 'helper.js'), 'export const twice = (x) => x * 2;\n');
        fs.writeFileSync(path.join(src, 'leafletInterop.js'),
            "import { twice } from './helper.js';\nexport function initMap(x) { return twice(x); }\n");
        fs.mkdirSync(path.join(src, 'gl'));
        fs.writeFileSync(path.join(src, 'gl', 'glInterop.js'),
            "import { twice } from '../helper.js';\nexport function start(x) { return twice(x); }\n");
        return src;
    }

    it('writes one hashed bundle and a re-export under the stable name', async () => {
        const { bundleInterop } = await import(pathToFileURL(path.join(scripts, 'bundle-interop.mjs')));
        const src = sourceTree();
        const out = tmp();
        const bundle = (await bundleInterop(src, out, ['leafletInterop.js']))['leafletInterop.js'];
        assert.match(bundle, /^leafletInterop\.[A-Z0-9]{8}\.js$/);
        assert.equal(fs.readFileSync(path.join(out, 'leafletInterop.js'), 'utf8'),
            `export * from './${bundle}';\n`);
        assert.ok(!fs.readFileSync(path.join(out, bundle), 'utf8').includes('import'),
            'static imports are inlined');
        const mod = await import(pathToFileURL(path.join(out, 'leafletInterop.js')));
        assert.equal(mod.initMap(21), 42);
    });

    it('replaces the bundle of a previous publish into the same folder', async () => {
        const { bundleInterop } = await import(pathToFileURL(path.join(scripts, 'bundle-interop.mjs')));
        const src = sourceTree();
        const out = tmp();
        fs.writeFileSync(path.join(out, 'leafletInterop.AAAAAAAA.js'), 'stale');
        // The published entry is already a re-export; the source tree wins.
        fs.writeFileSync(path.join(out, 'leafletInterop.js'), "export * from './leafletInterop.AAAAAAAA.js';\n");
        const bundle = (await bundleInterop(src, out, ['leafletInterop.js']))['leafletInterop.js'];
        const bundles = fs.readdirSync(out).filter((f) => /^leafletInterop\.[A-Z0-9]{8}\.js$/.test(f));
        assert.deepEqual(bundles, [bundle]);
    });

    it('bundles when the CLI runs through a symlinked path', () => {
        // A symlinked checkout must bundle, not exit 0 having written nothing.
        const src = sourceTree();
        const out = tmp();
        // A publish copies js/gl/ before the bundle step rewrites its entry.
        fs.mkdirSync(path.join(out, 'gl'));
        const link = path.join(tmp(), 'bundle-interop.mjs');
        fs.symlinkSync(path.join(scripts, 'bundle-interop.mjs'), link);
        execFileSync('node', [link, src, out]);
        assert.equal(fs.readdirSync(out).filter((f) => /^leafletInterop\.[A-Z0-9]{8}\.js$/.test(f)).length, 1);
        assert.equal(fs.readdirSync(out).filter((f) => /^glInterop\.[A-Z0-9]{8}\.js$/.test(f)).length, 1);
    });
});

describe('Release publish precache', () => {
    // A publish of the real wwwroot through the real bundle and stamp
    // steps (no dotnet: _framework/ is a stand-in). The service worker it
    // produces must precache every module the app can load at runtime,
    // or an update installed online leaves that module missing offline
    // once activate has deleted the previous cache.
    const scope = 'http://boat.local:3000/signalk-onaplotter/';
    const srcRoot = path.join(appDir, 'wwwroot');

    /** Copies the source wwwroot the way the SDK publishes it (tests
     *  excluded, see OnaPlotter.csproj), bundles, adds a _framework/
     *  stand-in and stamps. Returns the published wwwroot. */
    async function publish() {
        const { bundleInterop } = await import(pathToFileURL(path.join(scripts, 'bundle-interop.mjs')));
        const out = tmp();
        const isTest = (p) => /\.test\.m?js$/.test(p) || p.split(path.sep).includes('__tests__');
        fs.cpSync(srcRoot, out, { recursive: true, filter: (p) => !isTest(p) });
        await bundleInterop(path.join(srcRoot, 'js'), path.join(out, 'js'));
        fs.mkdirSync(path.join(out, '_framework'), { recursive: true });
        for (const name of ['blazor.webassembly.js', 'dotnet.js', 'dotnet.native.l9w6gmu0b1.wasm',
                            'dotnet.native.l9w6gmu0b1.wasm.br', 'OnaPlotter.fs8ygj2sr2.wasm']) {
            fs.writeFileSync(path.join(out, '_framework', name), `/* ${name} */`);
        }
        // The SDK bundles the components' scoped CSS into this file.
        fs.writeFileSync(path.join(out, 'OnaPlotter.styles.css'), '/* scoped css */');
        execFileSync('node', [path.join(scripts, 'stamp-cache-name.mjs'), path.join(out, 'service-worker.js')]);
        return out;
    }

    /** Paths relative to the scope that the stamped worker's install precaches. */
    async function precached(out) {
        const { loadWorker, dispatch } = await import(pathToFileURL(
            path.join(appDir, 'wwwroot', 'js', '__tests__', 'serviceWorkerHarness.mjs')));
        // A first install on a host that serves every file.
        const w = loadWorker(scope, {
            source: fs.readFileSync(path.join(out, 'service-worker.js'), 'utf8'),
            fetch: async () => new Response('x'),
        });
        await dispatch(w, 'install');
        const build = await w.caches.open(w.constant('CACHE_NAME'));
        return new Set((await build.keys()).map(({ url }) => url.slice(scope.length)));
    }

    /** Modules C# imports, as wwwroot paths. Matches the literals
     *  JS.InvokeAsync("import", ...) receives, e.g.
     *  "./js/platform/audioAlert.js" -> "js/platform/audioAlert.js", and
     *  GlBridge.ModulePath, "js/gl/glInterop.js". */
    function csharpImports() {
        const skip = (p, e) => e.isDirectory() && ['bin', 'obj', 'wwwroot'].includes(e.name);
        const found = new Set();
        for (const file of walk(appDir, skip)) {
            if (!/\.(cs|razor)$/.test(file)) continue;
            for (const m of fs.readFileSync(file, 'utf8').matchAll(/"(?:\.\/)?(js\/[\w./-]+\.js)"/g)) found.add(m[1]);
        }
        return found;
    }

    /** Closes a set of published modules over their imports:
     *  `import('../glInterop.7HD2KQ1M.js' + hash)`, minified
     *  `from"./glCamera.js"`, `import("./x.js")` and `import "./x.js"`. */
    function withImports(out, modules) {
        const all = new Set(modules);
        for (const rel of all) {
            const code = fs.readFileSync(path.join(out, rel), 'utf8');
            for (const m of code.matchAll(/(?:\bfrom|\bimport)\s*\(?\s*["'](\.{1,2}\/[^"']+)["']/g)) {
                all.add(path.posix.normalize(path.posix.join(path.posix.dirname(rel), m[1])));
            }
        }
        return all;
    }

    // A copy of the published wwwroot per test (it holds the vendored
    // lib/, ~10 MB), removed afterwards.
    const outs = [];
    after(() => { for (const out of outs) fs.rmSync(out, { recursive: true, force: true }); });

    it('precaches every module the app imports at runtime and what those import', async () => {
        const out = await publish();
        outs.push(out);
        const cached = await precached(out);
        const entries = csharpImports();
        // Sanity: the scan sees the chart, its popups' and the layout's imports.
        for (const rel of ['js/gl/glInterop.js', 'js/gl/glPopup.js', 'js/deadman.js']) {
            assert.ok(entries.has(rel), `C# import scan found ${[...entries]}`);
        }
        for (const rel of entries) assert.ok(fs.existsSync(path.join(out, rel)), `C# imports missing ${rel}`);

        const runtime = withImports(out, entries);
        const bundles = [...runtime].filter((rel) => /^js\/glInterop\.[A-Z0-9]{8}\.js$/.test(rel));
        assert.equal(bundles.length, 1, 'the published glInterop.js re-exports its hashed bundle');
        for (const rel of runtime) assert.ok(cached.has(rel), `${rel} is imported at runtime but not precached`);
    });

    it('precaches every hashed bundle, the boot scripts and the runtime', async () => {
        const out = await publish();
        outs.push(out);
        const cached = await precached(out);
        const hashed = fs.readdirSync(path.join(out, 'js')).filter((f) => /\.[A-Z0-9]{8}\.js$/.test(f));
        // Engine A's bundle lands flat in js/ beside leafletInterop's.
        assert.equal(hashed.filter((f) => /^glInterop\./.test(f)).length, 1, 'one hashed glInterop bundle');
        for (const name of hashed) assert.ok(cached.has(`js/${name}`), name);
        // The GL entry (a re-export of its bundle) and the modules both
        // bundles import at runtime from js/ rather than inline.
        for (const rel of ['js/gl/glInterop.js', 'js/mapTestHandle.js']) {
            assert.ok(cached.has(rel), rel);
        }
        for (const rel of ['', 'js/errorRelayBoot.js', 'lib/leaflet/dist/leaflet.js', 'OnaPlotter.styles.css',
                           '_framework/blazor.webassembly.js', '_framework/dotnet.js',
                           '_framework/dotnet.native.l9w6gmu0b1.wasm', '_framework/OnaPlotter.fs8ygj2sr2.wasm']) {
            assert.ok(cached.has(rel), rel);
        }
        assert.ok(!cached.has('_framework/dotnet.native.l9w6gmu0b1.wasm.br'), 'precompressed siblings stay out');
    });
});

describe('Docker image publish', () => {
    // The image publishes OnaPlotter.Server, which copies the client's
    // wwwroot without running the client's Publish target. The pipeline
    // must run in that publish too, and the image build must refuse a
    // worker it did not stamp.
    const read = (rel) => fs.readFileSync(path.join(repo, rel), 'utf8');
    const targets = 'OnaPlotter/OnaPlotter.PublishAssets.targets';

    it('runs the client pipeline after either project\'s Publish', () => {
        assert.match(read('OnaPlotter/OnaPlotter.csproj'),
            /<Import Project="OnaPlotter\.PublishAssets\.targets" \/>/);
        assert.match(read('OnaPlotter.Server/OnaPlotter.Server.csproj'),
            /<Import Project="\.\.\\OnaPlotter\\OnaPlotter\.PublishAssets\.targets" \/>/);
        const xml = read(targets);
        assert.match(xml, /<Target Name="MinifyPublishedJs"\s+AfterTargets="Publish"/);
        assert.match(xml, /<Target Name="StampPublishedServiceWorker"/);
        // Imported by the Server, so the client's sources and the scripts
        // resolve from the targets file, not from the importing project
        // (only the publish folder is the importing project's).
        const execs = [...xml.matchAll(/<Exec Command="([^"]*)"/g)].map((m) => m[1]);
        assert.ok(execs.length >= 4);
        for (const command of execs) assert.doesNotMatch(command, /\$\(MSBuildProjectDirectory\)/);
        assert.match(xml, /bundle-interop\.mjs&quot; &quot;\$\(MSBuildThisFileDirectory\)wwwroot\/js&quot;/);
    });

    it('empties the published wwwroot before the SDK copies a build into it', () => {
        // A republish into the same folder must not keep (and precache)
        // files the new build dropped.
        const xml = read(targets);
        const target = xml.match(/<Target Name="CleanPublishedWwwroot"[\s\S]*?<\/Target>/)?.[0];
        assert.ok(target, 'CleanPublishedWwwroot target');
        assert.match(target, /BeforeTargets="PrepareForPublish"/);
        assert.match(target, /Condition="'\$\(Configuration\)' == 'Release'"/);
        assert.match(target, /<_OnaPublishedWwwroot>\$\(\[MSBuild\]::NormalizeDirectory\('\$\(MSBuildProjectDirectory\)', '\$\(PublishDir\)', 'wwwroot'\)\)<\/_OnaPublishedWwwroot>/);
        assert.match(target, /<RemoveDir Directories="\$\(_OnaPublishedWwwroot\)" \/>/);
        // Never the source tree: the guard comes before the delete.
        assert.ok(target.indexOf('<Error ') < target.indexOf('<RemoveDir '));
        assert.match(target, /'\$\(_OnaPublishedWwwroot\)' == '\$\(_OnaSourceWwwroot\)'/);
    });

    it('builds with the pipeline\'s inputs and verifies the published worker', () => {
        const docker = read('Dockerfile');
        const at = (re) => {
            const m = re.exec(docker);
            assert.ok(m, `Dockerfile lacks ${re}`);
            return m.index;
        };
        // Both csproj import the targets file, so the restore needs it.
        const restoreCopy = at(/^COPY OnaPlotter\/OnaPlotter\.csproj OnaPlotter\/OnaPlotter\.PublishAssets\.targets OnaPlotter\/$/m);
        const restore = at(/^RUN dotnet workload install wasm-tools[^\n]*\\\n\s*&& dotnet restore /m);
        const scriptsCopy = at(/^COPY scripts\/ scripts\/$/m);
        const publish = at(/^RUN dotnet publish OnaPlotter\.Server\/OnaPlotter\.Server\.csproj \\\n\s*-c Release \\\n\s*-o \/app\/publish$/m);
        const verify = at(/^RUN node scripts\/stamp-cache-name\.mjs --verify \/app\/publish\/wwwroot\/service-worker\.js$/m);
        assert.ok(restoreCopy < restore && scriptsCopy < publish && publish < verify);
    });

    it('builds on the SDK global.json pins', () => {
        // global.json disables roll-forward, so the floating sdk:11.0 tag
        // breaks the image build as soon as it carries a newer patch.
        const pinned = JSON.parse(read('global.json')).sdk.version;
        const docker = read('Dockerfile');
        assert.match(docker, new RegExp(`^ARG DOTNET_SDK_VERSION=${pinned.replaceAll('.', '\\.')}$`, 'm'));
        assert.match(docker, /^FROM mcr\.microsoft\.com\/dotnet\/sdk:\$\{DOTNET_SDK_VERSION\}-resolute AS build$/m);
    });
});

describe('precompressDir', () => {
    it('writes br and gz siblings that decode to the original', async () => {
        const { precompressDir } = await import(pathToFileURL(path.join(scripts, 'precompress.mjs')));
        const dir = tmp();
        fs.mkdirSync(path.join(dir, 'sub'));
        const css = 'body { color: red; }\n'.repeat(200);
        fs.writeFileSync(path.join(dir, 'sub', 'app.css'), css);
        precompressDir(dir);
        const file = path.join(dir, 'sub', 'app.css');
        assert.equal(zlib.brotliDecompressSync(fs.readFileSync(file + '.br')).toString(), css);
        assert.equal(zlib.gunzipSync(fs.readFileSync(file + '.gz')).toString(), css);
    });

    it('skips images and files that do not shrink', async () => {
        const { precompressDir } = await import(pathToFileURL(path.join(scripts, 'precompress.mjs')));
        const dir = tmp();
        fs.writeFileSync(path.join(dir, 'icon.png'), Buffer.alloc(4096, 7));
        fs.writeFileSync(path.join(dir, 'tiny.js'), 'x');
        precompressDir(dir);
        assert.deepEqual(fs.readdirSync(dir).sort(), ['icon.png', 'tiny.js']);
    });

    it('ignores a missing directory', async () => {
        const { precompressDir } = await import(pathToFileURL(path.join(scripts, 'precompress.mjs')));
        assert.equal(precompressDir(path.join(tmp(), 'nope')), 0);
    });

    it('compresses when the CLI runs through a symlinked path', () => {
        const dir = tmp();
        fs.writeFileSync(path.join(dir, 'app.css'), 'body { color: red; }\n'.repeat(200));
        const link = path.join(tmp(), 'precompress.mjs');
        fs.symlinkSync(path.join(scripts, 'precompress.mjs'), link);
        execFileSync('node', [link, dir]);
        assert.deepEqual(fs.readdirSync(dir).sort(), ['app.css', 'app.css.br', 'app.css.gz']);
    });
});
