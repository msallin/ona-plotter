// Tests for the Release publish as a whole: the real wwwroot through the
// real bundle (bundle-interop.mjs) and stamp (stamp-cache-name.mjs) steps,
// read back through the real service worker's install, the MSBuild and
// Docker wiring that runs those steps, and the workflow's npm publish.
// Run via:
//   node --test scripts/__tests__/release-publish.test.mjs

import { after, before, describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { execSync, spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { cpSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, posix, sep } from 'node:path';
import { fileURLToPath } from 'node:url';
import { appCssText } from '../app-css.mjs';
import { parseRules } from '../css-cascade.mjs';
import { bundleInterop, csharpModuleImports } from '../bundle-interop.mjs';
import { stampServiceWorker } from '../stamp-cache-name.mjs';
import { dispatch, loadWorker } from '../../OnaPlotter/wwwroot/js/__tests__/serviceWorkerHarness.mjs';

const REPO = fileURLToPath(new URL('../../', import.meta.url));
const APP = join(REPO, 'OnaPlotter');
const read = (rel) => readFileSync(join(REPO, rel), 'utf8');

describe('Release publish precache', () => {
    // A publish with no dotnet: _framework/ is a stand-in. The service
    // worker it produces must precache every module the app can load at
    // runtime, or an update installed online leaves that module missing
    // offline once activate has deleted the previous cache.
    const scope = 'http://boat.local:3000/signalk-onaplotter/';
    const srcRoot = join(APP, 'wwwroot');
    let out;
    let cached;

    /** Copies the source wwwroot the way the SDK publishes it (tests
     *  excluded, see OnaPlotter.csproj), bundles, adds a _framework/
     *  stand-in and stamps. Returns the published wwwroot. */
    async function publish() {
        const dir = mkdtempSync(join(tmpdir(), 'ona-pub-'));
        const isTest = (p) => /\.test\.m?js$/.test(p) || p.split(sep).includes('__tests__');
        cpSync(srcRoot, dir, { recursive: true, filter: (p) => !isTest(p) });
        await bundleInterop(join(srcRoot, 'js'), join(dir, 'js'));
        mkdirSync(join(dir, '_framework'), { recursive: true });
        for (const name of ['blazor.webassembly.js', 'dotnet.js', 'dotnet.native.l9w6gmu0b1.wasm',
                            'dotnet.native.l9w6gmu0b1.wasm.br', 'OnaPlotter.fs8ygj2sr2.wasm']) {
            writeFileSync(join(dir, '_framework', name), `/* ${name} */`);
        }
        // The SDK bundles the components' scoped CSS into this file.
        writeFileSync(join(dir, 'OnaPlotter.styles.css'), '/* scoped css */');
        stampServiceWorker(join(dir, 'service-worker.js'));
        return dir;
    }

    /** Paths relative to the scope that the stamped worker's install precaches. */
    async function precached(dir) {
        // A first install on a host that serves every file.
        const w = loadWorker(scope, {
            source: readFileSync(join(dir, 'service-worker.js'), 'utf8'),
            fetch: async (request) => new Response(request.url === scope ? readFileSync(join(dir, 'index.html'))
                : request.url.endsWith('appsettings.json') ? '{}' : 'x'),
        });
        await dispatch(w, 'install');
        const build = await w.caches.open(w.constant('CACHE_NAME'));
        return new Set((await build.keys()).map(({ url }) => url.slice(scope.length)));
    }

    /** Modules C# imports, as wwwroot paths ("js/platform/audioAlert.js").
     *  Not the names the build generates ("js/version.g.js"): UpdateChecker
     *  reads that one as text, and before the first build it is not there. */
    const csharpImports = () => new Set(csharpModuleImports(APP)
        .filter((m) => !m.endsWith('.g.js')).map((m) => `js/${m}`));

    /** Closes a set of published modules over their imports:
     *  `import('../glInterop.7HD2KQ1M.js' + hash)`, minified
     *  `from"./glCamera.js"`, `import("./x.js")` and `import "./x.js"`. */
    function withImports(modules) {
        const all = new Set(modules);
        for (const rel of all) {
            const code = readFileSync(join(out, rel), 'utf8');
            for (const m of code.matchAll(/(?:\bfrom|\bimport)\s*\(?\s*["'](\.{1,2}\/[^"']+)["']/g)) {
                all.add(posix.normalize(posix.join(posix.dirname(rel), m[1])));
            }
        }
        return all;
    }

    // One publish for the suite: the tests only read it.
    before(async () => {
        out = await publish();
        cached = await precached(out);
    });
    after(() => rmSync(out, { recursive: true, force: true }));

    it('precaches every module the app imports at runtime and what those import', () => {
        const entries = csharpImports();
        // Sanity: the scan sees the chart, its popups' and the layout's imports.
        for (const rel of ['js/gl/glInterop.js', 'js/gl/glPopup.js', 'js/deadman.js']) {
            assert.ok(entries.has(rel), `C# import scan found ${[...entries]}`);
        }
        for (const rel of entries) assert.ok(existsSync(join(out, rel)), `C# imports missing ${rel}`);

        const runtime = withImports(entries);
        const bundles = [...runtime].filter((rel) => /^js\/glInterop\.[A-Z0-9]{8}\.js$/.test(rel));
        assert.equal(bundles.length, 1, 'the published glInterop.js re-exports its hashed bundle');
        for (const rel of runtime) assert.ok(cached.has(rel), `${rel} is imported at runtime but not precached`);
    });

    it('precaches every hashed bundle, the boot scripts and the runtime', () => {
        const hashed = readdirSync(join(out, 'js')).filter((f) => /\.[A-Z0-9]{8}\.js$/.test(f));
        assert.equal(hashed.filter((f) => /^glInterop\./.test(f)).length, 1, 'one hashed glInterop bundle');
        for (const name of hashed) assert.ok(cached.has(`js/${name}`), name);
        for (const rel of ['', 'js/errorRelayBoot.js', 'js/gl/glInterop.js', 'OnaPlotter.styles.css',
                           '_framework/blazor.webassembly.js', '_framework/dotnet.js',
                           '_framework/dotnet.native.l9w6gmu0b1.wasm', '_framework/OnaPlotter.fs8ygj2sr2.wasm']) {
            assert.ok(cached.has(rel), rel);
        }
        assert.ok(!cached.has('_framework/dotnet.native.l9w6gmu0b1.wasm.br'), 'precompressed siblings stay out');
        assert.ok(!cached.has('js/gl/glRenderer.js'), 'a module the bundle inlines is not shipped on its own');
    });
});

describe('MSBuild and Docker wiring', () => {
    // The image publishes OnaPlotter.Server, which copies the client's
    // wwwroot without running the client's Publish target. The pipeline
    // must run in that publish too, and the image build must refuse a
    // worker it did not stamp.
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

    it('bundles the stylesheet\'s parts into the one file index.html loads', (t) => {
        const target = read(targets).match(/<Target Name="MinifyPublishedCss"[\s\S]*?<\/Target>/)?.[0];
        assert.ok(target, 'MinifyPublishedCss target');
        const dir = mkdtempSync(join(tmpdir(), 'ona-css-'));
        t.after(() => rmSync(dir, { recursive: true, force: true }));
        cpSync(join(APP, 'wwwroot/css'), join(dir, 'wwwroot/css'), { recursive: true });
        const css = join(dir, 'wwwroot/css/app.css');

        // The target's own command, with what MSBuild would fill in.
        const command = target.match(/<Exec Command="([^"]*)"/)[1]
            .replace(/@\(_CssToMinify->.*\)/, `"${css}"`)
            .replaceAll('$(PublishDir)', `${dir}/`)
            .replaceAll('&quot;', '"');
        execSync(command, { cwd: REPO, stdio: 'pipe' });

        const bundle = readFileSync(css, 'utf8');
        const classes = (text) => new Set(parseRules(text).flatMap((r) => r.selector.match(/\.[\w-]+/g) ?? []));
        assert.deepEqual([...classes(bundle)].sort(), [...classes(appCssText())].sort());
        assert.doesNotMatch(bundle, /@import/);
        assert.match(bundle, /url\(\.\.\/fonts\/InterVariable\.woff2\)/);
        // The bundle holds the parts.
        assert.match(target, /<RemoveDir Directories="\$\(PublishDir\)wwwroot\/css\/parts" \/>/);
    });

    it('empties the published wwwroot before the SDK copies a build into it', () => {
        // A republish into the same folder must not keep (and precache)
        // files the new build dropped.
        const target = read(targets).match(/<Target Name="CleanPublishedWwwroot"[\s\S]*?<\/Target>/)?.[0];
        assert.ok(target, 'CleanPublishedWwwroot target');
        assert.match(target, /BeforeTargets="PrepareForPublish"/);
        assert.match(target, /Condition="'\$\(Configuration\)' == 'Release'"/);
        assert.match(target, /<_OnaPublishedWwwroot>\$\(\[MSBuild\]::NormalizeDirectory\('\$\(MSBuildProjectDirectory\)', '\$\(PublishDir\)', 'wwwroot'\)\)<\/_OnaPublishedWwwroot>/);
        assert.match(target, /<RemoveDir Directories="\$\(_OnaPublishedWwwroot\)" \/>/);
        // Never the source tree: the guard comes before the delete.
        assert.ok(target.indexOf('<Error ') < target.indexOf('<RemoveDir '));
        assert.match(target, /'\$\(_OnaPublishedWwwroot\)' == '\$\(_OnaSourceWwwroot\)'/);
    });

    it('builds the image with the pipeline\'s inputs and verifies the published worker', () => {
        const docker = read('Dockerfile');
        const at = (re) => {
            const m = re.exec(docker);
            assert.ok(m, `Dockerfile lacks ${re}`);
            return m.index;
        };
        // Both csproj import the targets file, so the restore needs it.
        // The restore is locked: versions and lock files go with it.
        at(/^COPY OnaPlotter\.slnx global\.json Directory\.Build\.props Directory\.Packages\.props \.\/$/m);
        at(/^COPY OnaPlotter\.Server\/OnaPlotter\.Server\.csproj OnaPlotter\.Server\/packages\.lock\.json OnaPlotter\.Server\/$/m);
        const restoreCopy = at(/^COPY OnaPlotter\/OnaPlotter\.csproj OnaPlotter\/packages\.lock\.json OnaPlotter\/OnaPlotter\.PublishAssets\.targets OnaPlotter\/$/m);
        const restore = at(/^RUN dotnet workload install wasm-tools[^\n]*\\\n\s*&& dotnet restore /m);
        const scriptsCopy = at(/^COPY scripts\/ scripts\/$/m);
        const publish = at(/^RUN dotnet publish OnaPlotter\.Server\/OnaPlotter\.Server\.csproj \\\n\s*-c Release \\\n\s*-o \/app\/publish$/m);
        const verify = at(/^RUN node scripts\/stamp-cache-name\.mjs --verify \/app\/publish\/wwwroot\/service-worker\.js$/m);
        assert.ok(restoreCopy < restore && scriptsCopy < publish && publish < verify);
    });

    it('builds the image on the SDK global.json pins', () => {
        // global.json disables roll-forward, so the floating sdk:11.0 tag
        // breaks the image build as soon as it carries a newer patch.
        const pinned = JSON.parse(read('global.json')).sdk.version;
        const docker = read('Dockerfile');
        assert.match(docker, new RegExp(`^ARG DOTNET_SDK_VERSION=${pinned.replaceAll('.', '\\.')}$`, 'm'));
        assert.match(docker, /^FROM mcr\.microsoft\.com\/dotnet\/sdk:\$\{DOTNET_SDK_VERSION\}-resolute AS build$/m);
    });
});

describe('npm publish workflow', () => {
    const workflow = read('.github/workflows/publish.yml');
    const script = workflow
        .match(/- name: Publish to npm\n[\s\S]*?\n {8}run: \|\n((?: {10}.*\n|\n)+)/)[1]
        .replace(/^ {10}/gm, '');
    const tarballOf = (version) => `signalk-onaplotter-${version}.tgz`;

    /** Runs the step on the tarball the first job handed over, with an `npm`
     *  whose `view` answers as `view` (shell) says. `tested` is what the first
     *  job started. Returns the step's result, the npm calls and what the
     *  release would attach. */
    function run(t, view, { version = '1.2.3', tested = 'built here\n' } = {}) {
        const tarball = tarballOf(version);
        const dir = mkdtempSync(join(tmpdir(), 'ona-npm-'));
        t.after(() => rmSync(dir, { recursive: true, force: true }));
        writeFileSync(join(dir, 'npm'), `#!/bin/sh
echo "$*" >> calls
case "$1" in
    view) ${view} ;;
    pack) echo "from npm" > ${tarball} ;;
esac
`, { mode: 0o755 });
        writeFileSync(join(dir, tarball), 'built here\n');
        writeFileSync(join(dir, 'step.sh'), script);
        writeFileSync(join(dir, 'calls'), '');
        const checksum = `${createHash('sha256').update(tested).digest('hex')}  ${tarball}`;
        // The flags GitHub runs a step's bash with.
        const step = spawnSync('bash', ['-eo', 'pipefail', 'step.sh'], {
            cwd: dir, encoding: 'utf8',
            env: {
                ...process.env, PATH: `${dir}:${process.env.PATH}`,
                VERSION: version, COMMIT: 'c0ffee', CHECKSUM: checksum,
            },
        });
        const calls = readFileSync(join(dir, 'calls'), 'utf8').split('\n').filter(Boolean);
        return { ...step, calls, attached: readFileSync(join(dir, tarball), 'utf8') };
    }

    const notFound = "echo 'npm error code E404' >&2; exit 1";

    it('publishes the packed tarball of a version npm does not have', (t) => {
        const { status, calls } = run(t, notFound);
        assert.equal(status, 0);
        assert.deepEqual(calls, ['view signalk-onaplotter@1.2.3 gitHead',
            `publish ./${tarballOf('1.2.3')} --provenance --access public --tag latest`]);
    });

    it('keeps a pre-release off the latest tag', (t) => {
        const { calls } = run(t, notFound, { version: '1.2.3-rc.1' });
        assert.match(calls.at(-1), /^publish .* --tag rc$/);
    });

    it('publishes nothing but the tarball that was started', (t) => {
        const { status, calls } = run(t, notFound, { tested: 'another\n' });
        assert.equal(status, 1);
        assert.deepEqual(calls, []);
    });

    it('runs the code of other packages only where nothing can be published', () => {
        const jobs = workflow.slice(workflow.indexOf('\njobs:\n')).split(/^ {2}(?=\w+:$)/m).slice(1);
        const [build, publish] = jobs;
        assert.equal(jobs.length, 2);
        assert.match(build, /^ {4}permissions:\n {6}contents: read\n {4}\w/m);
        assert.match(publish, /^ {4}needs: package$/m);
        assert.doesNotMatch(publish, /uses: (actions\/checkout|\.\/)|npm (ci|install|run)|npx|dotnet/);
    });

    it('releases npm\'s tarball of a version it has from this commit', (t) => {
        const { status, calls, attached } = run(t, 'echo c0ffee');
        assert.equal(status, 0);
        assert.deepEqual(calls.slice(1), ['pack signalk-onaplotter@1.2.3']);
        assert.equal(attached, 'from npm\n');
    });

    it('fails for a version npm has from another commit', (t) => {
        const { status, calls, stderr } = run(t, 'echo badcab');
        assert.equal(status, 1);
        assert.match(stderr, /signalk-onaplotter@1\.2\.3 from commit badcab, not from c0ffee/);
        assert.equal(calls.length, 1);
    });

    it('publishes nothing when npm cannot be asked', (t) => {
        const { status, calls, stderr } = run(t, "echo 'npm error code ETIMEDOUT' >&2; exit 1");
        assert.equal(status, 1);
        assert.match(stderr, /ETIMEDOUT/);
        assert.equal(calls.length, 1);
    });
});
