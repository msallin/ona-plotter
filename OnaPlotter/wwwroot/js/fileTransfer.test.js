// Tests for platform/fileTransfer.js: the download and share-or-copy.
// Run with: node --test OnaPlotter/wwwroot/js/fileTransfer.test.js

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { triggerFileDownload, shareOrCopy } from './platform/fileTransfer.js';

function withGlobal(t, name, value) {
    const before = Object.getOwnPropertyDescriptor(globalThis, name);
    Object.defineProperty(globalThis, name, { configurable: true, value });
    t.after(() => (before ? Object.defineProperty(globalThis, name, before) : delete globalThis[name]));
}

test('a download keeps its file until the browser has had time to ask and take it', async (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const files = new Map();
    t.mock.method(URL, 'createObjectURL', (blob) => { files.set('blob:1', blob); return 'blob:1'; });
    t.mock.method(URL, 'revokeObjectURL', (url) => files.delete(url));
    const attached = new Set();
    const clicked = [];
    withGlobal(t, 'document', {
        createElement: () => ({
            click() { clicked.push({ href: this.href, name: this.download, attached: attached.has(this) }); },
            remove() { attached.delete(this); },
        }),
        body: { appendChild: (el) => attached.add(el) },
    });

    triggerFileDownload('track.gpx', '<gpx/>');

    assert.deepEqual(clicked, [{ href: 'blob:1', name: 'track.gpx', attached: true }]);
    assert.equal(attached.size, 0);
    assert.equal(await files.get('blob:1').text(), '<gpx/>');
    t.mock.timers.tick(59_999);
    assert.equal(files.size, 1);
    t.mock.timers.tick(1);
    assert.equal(files.size, 0);
});

/** A page whose share sheet, clipboard and copy command behave as given;
 * what reached each is in `got`. */
function sharing(t, { share, writeText, execCommand = () => false }) {
    const got = { shared: [], written: [], copied: [], focused: 0, inDocument: new Set() };
    const navigator = {};
    if (share) navigator.share = async (data) => { await share(); got.shared.push(data); };
    if (writeText) navigator.clipboard = { writeText: async (text) => { await writeText(); got.written.push(text); } };
    withGlobal(t, 'navigator', navigator);
    let box;
    withGlobal(t, 'document', {
        activeElement: { focus: () => got.focused++ },
        createElement: () => (box = {
            style: {},
            select() {},
            setSelectionRange(from, to) { this.selection = [from, to]; },
            remove() { got.inDocument.delete(this); },
        }),
        body: { appendChild: (el) => got.inDocument.add(el) },
        execCommand: (command) => {
            const done = execCommand(command);
            if (done) got.copied.push(box.value.slice(...box.selection));
            return done;
        },
    });
    return got;
}

const fails = (name) => () => { throw Object.assign(new Error(name), { name }); };
const works = () => {};

test('the share sheet takes the text where there is one', async (t) => {
    const got = sharing(t, { share: works, writeText: works });

    assert.equal(await shareOrCopy('Pin', '47.6, -3.5'), 'shared');
    assert.deepEqual(got.shared, [{ title: 'Pin', text: '47.6, -3.5' }]);
    assert.deepEqual(got.written, []);
});

test('a sheet the helm closed copies nothing', async (t) => {
    const got = sharing(t, { share: fails('AbortError'), writeText: works });

    assert.equal(await shareOrCopy('Pin', 'text'), 'cancelled');
    assert.deepEqual(got.written, []);
});

test('a sheet that fails, or none, puts the text on the clipboard', async (t) => {
    const failed = sharing(t, { share: fails('NotAllowedError'), writeText: works });
    assert.equal(await shareOrCopy('Pin', 'one'), 'copied');
    assert.deepEqual(failed.written, ['one']);

    const none = sharing(t, { writeText: works });
    assert.equal(await shareOrCopy('Pin', 'two'), 'copied');
    assert.deepEqual(none.written, ['two']);
});

test('without a clipboard, or one that refuses, a selection is copied and the focus returns', async (t) => {
    for (const writeText of [undefined, fails('NotAllowedError')]) {
        const got = sharing(t, { writeText, execCommand: () => true });

        assert.equal(await shareOrCopy('Pin', '47.6, -3.5'), 'copied');
        assert.deepEqual(got.copied, ['47.6, -3.5']);
        assert.equal(got.inDocument.size, 0);
        assert.equal(got.focused, 1);
    }
});

test('where nothing works the helm is told so', async (t) => {
    for (const execCommand of [() => false, fails('SecurityError')]) {
        const got = sharing(t, { execCommand });

        assert.equal(await shareOrCopy('Pin', 'text'), 'unavailable');
        assert.equal(got.inDocument.size, 0);
    }
});
