// Tests for cliEntry.mjs, the entry check the Release build helpers share.
// Run via:
//   node --test scripts/__tests__/cliEntry.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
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
        assert.equal(isEntryPoint(url, undefined), false);
        assert.equal(isEntryPoint(url, ''), false);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});
