// Tests for gl/glSession.js: one live renderer, its handle, a new map's
// renderer replacing the old one, and a late unmount with the old handle
// leaving the new renderer alone.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glSession.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createSession } from '../gl/glSession.js';

const renderer = (log, name) => ({ name, unmount: () => log.push(`unmount ${name}`) });

test('a new renderer replaces the live one; the old handle no longer reaches anything', () => {
    const log = [];
    const s = createSession();
    const a = s.create(() => renderer(log, 'a'));
    const b = s.create(() => renderer(log, 'b'));

    assert.notEqual(a, b);
    assert.deepEqual(log, ['unmount a']);
    assert.equal(s.get(a), null);
    assert.equal(s.get(b).name, 'b');
    assert.equal(s.current.name, 'b');
});

test('a late unmount with the old handle leaves the new renderer alone', () => {
    const log = [];
    const s = createSession();
    const a = s.create(() => renderer(log, 'a'));
    const b = s.create(() => renderer(log, 'b'));

    s.release(a);
    assert.equal(s.current.name, 'b');
    s.release(b);
    s.release(b);
    s.release(0);

    assert.deepEqual(log, ['unmount a', 'unmount b']);
    assert.equal(s.current, null);
    assert.equal(s.id, 0);
});

test('a renderer that fails to construct leaves the live one as it was', () => {
    const log = [];
    const s = createSession();
    const a = s.create(() => renderer(log, 'a'));

    assert.throws(() => s.create(() => { throw new Error('no WebGL2'); }));

    assert.equal(s.get(a).name, 'a');
    assert.deepEqual(log, []);
});
