// Tests for cliEntry.mjs, the entry check the scripts/ helpers share, and
// that every helper with a command line runs it behind that check. Run via:
//   node --test scripts/__tests__/cliEntry.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, readdirSync, readFileSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { isEntryPoint } from '../cliEntry.mjs';

/** A temp dir with script.mjs, a symlink to it and an unrelated module. */
function layout() {
    const dir = mkdtempSync(join(tmpdir(), 'cli-entry-'));
    const script = join(dir, 'script.mjs');
    writeFileSync(script, '');
    writeFileSync(join(dir, 'other.mjs'), '');
    symlinkSync(script, join(dir, 'link.mjs'));
    symlinkSync(dir, join(dir, 'dirlink'));
    return { dir, url: pathToFileURL(script).href };
}

test('the script node was started with is the entry point', () => {
    const { dir, url } = layout();
    try {
        assert.equal(isEntryPoint(url, join(dir, 'script.mjs')), true);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('a symlinked script or directory is the entry point too', () => {
    // Node resolves symlinks in import.meta.url but not in argv[1]; a
    // plain comparison would make the helper exit 0 having done nothing.
    const { dir, url } = layout();
    try {
        assert.equal(isEntryPoint(url, join(dir, 'link.mjs')), true);
        assert.equal(isEntryPoint(url, join(dir, 'dirlink', 'script.mjs')), true);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('another script, or no script (node -e, a REPL), is not', () => {
    // Imported by a test or another module, the helper must not run.
    const { dir, url } = layout();
    try {
        assert.equal(isEntryPoint(url, join(dir, 'other.mjs')), false);
        const { stdout } = spawnSync(process.execPath, ['-e',
            `import(${JSON.stringify(new URL('../cliEntry.mjs', import.meta.url))}).then((m) => console.log(m.isEntryPoint('${url}')))`],
            { encoding: 'utf8' });
        assert.equal(stdout, 'false\n');
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('every script with a command line runs it behind isEntryPoint', () => {
    // A script that compares argv[1] itself misses a symlinked path; one
    // that checks nothing runs its command line when a test imports it.
    const dir = fileURLToPath(new URL('../', import.meta.url));
    const clis = readdirSync(dir)
        .filter((name) => name.endsWith('.mjs') && name !== 'cliEntry.mjs')
        .filter((name) => readFileSync(join(dir, name), 'utf8').includes('process.argv'));
    assert.ok(clis.includes('stamp-cache-name.mjs') && clis.includes('bundle-interop.mjs')
        && clis.includes('precompress.mjs'), `found ${clis}`);
    for (const name of clis) {
        const source = readFileSync(join(dir, name), 'utf8');
        assert.match(source, /^import \{ isEntryPoint \} from '\.\/cliEntry\.mjs';$/m, name);
        assert.match(source, /isEntryPoint\(import\.meta\.url\)/, name);
    }
});
