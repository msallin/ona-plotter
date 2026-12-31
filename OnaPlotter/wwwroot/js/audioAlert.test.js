// Tests for platform/audioAlert.js AudioContext unlock / resume.
// Run with: node --test OnaPlotter/wwwroot/js/audioAlert.test.js

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';

// Stand-in AudioContext: resume() is controlled per test and announces the
// new state later, as a browser does; a test dispatches statechange itself
// to mimic iOS interruptions.
class FakeAudioContext extends EventTarget {
    static instances = [];
    static resumeBehaviour = 'ok';     // 'ok' | 'reject' | 'throw' | 'pending'
    constructor() {
        super();
        this.state = 'suspended';
        this.resumeCalls = 0;
        this.tones = [];
        this.currentTime = 10;
        this.destination = {};
        FakeAudioContext.instances.push(this);
    }
    resume() {
        this.resumeCalls++;
        if (FakeAudioContext.resumeBehaviour === 'throw') throw new Error('InvalidStateError');
        if (FakeAudioContext.resumeBehaviour === 'reject') {
            return Promise.reject(new Error('NotAllowedError'));
        }
        if (FakeAudioContext.resumeBehaviour === 'pending') return new Promise(() => {});
        return Promise.resolve().then(() => this.setState('running'));
    }
    setState(state) {
        this.state = state;
        this.dispatchEvent(new Event('statechange'));
    }
    get beeps() { return this.tones.length; }
    /** A tone counts once it is started and goes by a gain to the speaker. */
    createOscillator() {
        const tone = { hz: 0, type: 'sine', from: null, to: null, volume: [] };
        const frequency = { set value(hz) { tone.hz = hz; } };
        const osc = {
            frequency,
            connect: (gain) => { osc.gain = gain; },
            start: (at) => {
                tone.from = at;
                if (osc.gain?.out !== this.destination) return;
                tone.volume = osc.gain.volume;
                this.tones.push(tone);
            },
            stop: (at) => { tone.to = at; },
            set type(type) { tone.type = type; },
        };
        return osc;
    }
    createGain() {
        const node = {
            volume: [],
            connect: (out) => { node.out = out; },
            gain: {
                setValueAtTime: (value, at) => { node.volume.push({ value, at }); },
                exponentialRampToValueAtTime: (value, at) => { node.volume.push({ value, at }); },
            },
        };
        return node;
    }
}

/** A page whose own handlers stop every event: only who listens in the
 *  capture phase hears of it. A browser waits for no listener there: each
 *  says that it stops nothing. */
class StoppingPage extends EventTarget {
    addEventListener(type, fn, options) {
        assert.equal(options?.passive, true, 'a scroll or a tap would wait for it');
        if (options.capture) super.addEventListener(type, fn, options);
    }
}

globalThis.window = { AudioContext: FakeAudioContext };
globalThis.document = new StoppingPage();

const audio = await import('./platform/audioAlert.js');
const tap = () => document.dispatchEvent(new Event('pointerdown'));
const settle = () => new Promise(r => setTimeout(r, 0));

describe('audio alert unlock', () => {
    it('the first gesture creates and resumes the context', async () => {
        tap();
        await settle();
        const ctx = FakeAudioContext.instances.at(-1);
        assert.equal(ctx.state, 'running');
    });

    it('re-arms after an iOS interruption and resumes on the next tap', async () => {
        const ctx = FakeAudioContext.instances.at(-1);
        ctx.setState('interrupted');
        const before = ctx.resumeCalls;
        tap();
        await settle();
        assert.equal(ctx.resumeCalls, before + 1);
        assert.equal(ctx.state, 'running');
    });

    it('startAlarm resumes an interrupted context, not only a suspended one', async () => {
        const ctx = FakeAudioContext.instances.at(-1);
        ctx.state = 'interrupted';
        const before = ctx.resumeCalls;
        audio.startAlarm(60000);
        audio.stopAlarm();
        await settle();
        assert.ok(ctx.resumeCalls > before);
    });

    it('a rejected resume is handled and the next gesture retries', async () => {
        const ctx = FakeAudioContext.instances.at(-1);
        FakeAudioContext.resumeBehaviour = 'reject';
        ctx.setState('suspended');
        audio.startAlarm(60000);
        audio.stopAlarm();
        await settle();   // an unhandled rejection would fail the run
        FakeAudioContext.resumeBehaviour = 'ok';
        const before = ctx.resumeCalls;
        tap();
        await settle();
        assert.equal(ctx.resumeCalls, before + 1);
        assert.equal(ctx.state, 'running');
    });

    it('a resume that throws leaves the next gesture to retry', async () => {
        const ctx = FakeAudioContext.instances.at(-1);
        FakeAudioContext.resumeBehaviour = 'throw';
        ctx.setState('suspended');
        tap();
        FakeAudioContext.resumeBehaviour = 'ok';
        tap();
        await settle();
        assert.equal(ctx.state, 'running');
    });

    it('a resume that never settles leaves the next gesture to call it again', async () => {
        const ctx = FakeAudioContext.instances.at(-1);
        FakeAudioContext.resumeBehaviour = 'pending';
        ctx.setState('suspended');
        const before = ctx.resumeCalls;
        tap();
        tap();
        await settle();
        assert.equal(ctx.resumeCalls, before + 2);

        FakeAudioContext.resumeBehaviour = 'ok';
        tap();
        await settle();
        assert.equal(ctx.state, 'running');
    });

    it('each kind of gesture alone resumes it, and none is listened to while it runs', async () => {
        const ctx = FakeAudioContext.instances.at(-1);
        for (const type of ['pointerdown', 'pointerup', 'touchend', 'click', 'keydown']) {
            const before = ctx.resumeCalls;
            ctx.state = 'suspended';   // unannounced: a listener still on would resume
            document.dispatchEvent(new Event(type));
            assert.equal(ctx.resumeCalls, before, type);

            ctx.setState('suspended');
            document.dispatchEvent(new Event(type));
            await settle();
            assert.equal(ctx.state, 'running', type);
        }
    });

    it('a stop nobody announced is found by the alarm, and the next gesture retries', async () => {
        const ctx = FakeAudioContext.instances.at(-1);
        FakeAudioContext.resumeBehaviour = 'reject';
        ctx.state = 'interrupted';
        audio.startAlarm(60000);
        audio.stopAlarm();
        FakeAudioContext.resumeBehaviour = 'ok';
        tap();
        await settle();
        assert.equal(ctx.state, 'running');
    });

    it('a context the browser closed is replaced by a new one', async () => {
        const closed = FakeAudioContext.instances.at(-1);
        closed.setState('closed');
        tap();
        await settle();
        const ctx = FakeAudioContext.instances.at(-1);
        assert.notEqual(ctx, closed);
        assert.equal(ctx.state, 'running');
    });

    it('sounds a high and a low square tone of 200 ms, each fading out to its end', (t) => {
        t.mock.timers.enable({ apis: ['setTimeout', 'setInterval'] });
        const ctx = FakeAudioContext.instances.at(-1);
        audio.startAlarm(3000);
        t.mock.timers.tick(250);
        audio.stopAlarm();
        const tones = ctx.tones.slice(-2);
        assert.deepEqual(tones.map((tone) => tone.hz), [880, 660]);
        for (const { type, from, to, volume } of tones) {
            assert.equal(type, 'square');
            assert.deepEqual([from, to], [10, 10.2]);
            const [loud, faded] = volume;
            assert.equal(loud.at, from);
            assert.equal(faded.at, to);
            assert.ok(loud.value > 0.1 && faded.value < 0.01);
        }
    });

    it('makes no beep while blocked, and one pair when the context runs with the alarm on', async (t) => {
        t.mock.timers.enable({ apis: ['setTimeout', 'setInterval'] });
        const ctx = FakeAudioContext.instances.at(-1);
        FakeAudioContext.resumeBehaviour = 'pending';
        ctx.setState('suspended');
        const before = ctx.beeps;
        audio.startAlarm(3000);
        t.mock.timers.tick(9250);
        assert.equal(ctx.beeps, before);

        FakeAudioContext.resumeBehaviour = 'ok';
        ctx.setState('running');
        assert.equal(ctx.beeps, before + 1);
        t.mock.timers.tick(250);
        assert.equal(ctx.beeps, before + 2);
        audio.stopAlarm();
    });

    it('nothing sounds when the context runs after the alarm was stopped', () => {
        const ctx = FakeAudioContext.instances.at(-1);
        FakeAudioContext.resumeBehaviour = 'pending';
        ctx.setState('suspended');
        const before = ctx.beeps;
        audio.startAlarm(60000);
        audio.stopAlarm();
        FakeAudioContext.resumeBehaviour = 'ok';
        ctx.setState('running');
        assert.equal(ctx.beeps, before);
    });

    it('a stop drops the second tone, also for an alarm started again at once', (t) => {
        t.mock.timers.enable({ apis: ['setTimeout', 'setInterval'] });
        const ctx = FakeAudioContext.instances.at(-1);
        let before = ctx.beeps;
        audio.startAlarm(3000);
        t.mock.timers.tick(100);
        audio.stopAlarm();
        t.mock.timers.tick(150);
        assert.equal(ctx.beeps, before + 1);

        before = ctx.beeps;
        audio.startAlarm(3000);
        t.mock.timers.tick(100);
        audio.startAlarm(3000);
        t.mock.timers.tick(150);
        assert.equal(ctx.beeps, before + 2, 'the two first tones, not the old second one');
        t.mock.timers.tick(100);
        assert.equal(ctx.beeps, before + 3);
        audio.stopAlarm();
    });

    it('an alarm started twice beeps at the new interval only, and one stop ends it', (t) => {
        t.mock.timers.enable({ apis: ['setTimeout', 'setInterval'] });
        const ctx = FakeAudioContext.instances.at(-1);
        audio.startAlarm(3000);
        audio.startAlarm(1000);
        const before = ctx.beeps;
        for (let ms = 0; ms < 3500; ms += 250) t.mock.timers.tick(250);
        assert.equal(ctx.beeps, before + 7);
        audio.stopAlarm();
        t.mock.timers.tick(30000);
        assert.equal(ctx.beeps, before + 7);
    });

    it('a running context is left alone', async () => {
        const ctx = FakeAudioContext.instances.at(-1);
        const before = ctx.resumeCalls;
        audio.startAlarm(60000);
        audio.stopAlarm();
        await settle();
        assert.equal(ctx.resumeCalls, before);
    });

    it('beeps every interval until it is stopped', (t) => {
        t.mock.timers.enable({ apis: ['setTimeout', 'setInterval'] });
        const ctx = FakeAudioContext.instances.at(-1);
        const before = ctx.beeps;
        audio.startAlarm(3000);
        assert.equal(ctx.beeps, before + 1);
        t.mock.timers.tick(250);
        assert.equal(ctx.beeps, before + 2, 'the lower second tone');
        t.mock.timers.tick(2750);
        t.mock.timers.tick(250);
        assert.equal(ctx.beeps, before + 4, 'both tones again');
        audio.stopAlarm();
        t.mock.timers.tick(30000);
        assert.equal(ctx.beeps, before + 4);
    });
});
