// Tests for platform/audioAlert.js when the page can't make sound.
// An alarm must still start (the banner is the primary signal), so a
// missing or refused AudioContext never throws out of startAlarm.
// Separate file from audioAlert.test.js: the module keeps its context
// in module state, and node:test runs each file in its own process.
// Run with: node --test OnaPlotter/wwwroot/js/audioAlertNoWebAudio.test.js

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';

globalThis.window = {};
globalThis.document = new EventTarget();

const audio = await import('./platform/audioAlert.js');
const tap = () => document.dispatchEvent(new Event('pointerdown'));

describe('audio alert without Web Audio', () => {
    it('startAlarm runs silently when the engine has no AudioContext', () => {
        assert.doesNotThrow(() => audio.startAlarm(60000));
        assert.equal(audio.isAlarmActive(), true);
        audio.stopAlarm();
        assert.equal(audio.isAlarmActive(), false);
    });

    it('a gesture without AudioContext is ignored', () => {
        assert.doesNotThrow(tap);
    });

    it('startAlarm runs silently when the browser refuses a context', () => {
        let attempts = 0;
        window.AudioContext = class {
            constructor() {
                attempts++;
                throw new Error('NotSupportedError: too many AudioContexts');
            }
        };
        assert.doesNotThrow(() => audio.startAlarm(60000));
        assert.equal(audio.isAlarmActive(), true);
        audio.stopAlarm();
        // Each beep retries, so audio comes back once the limit clears.
        assert.ok(attempts >= 1);
    });
});
