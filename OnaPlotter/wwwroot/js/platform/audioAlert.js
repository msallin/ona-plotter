// The alarm sound: a two-tone beep, repeated, over Web Audio.

let audioCtx = null;
let alarmInterval = null;
let secondTone = null;

// Browsers start an AudioContext 'suspended' until the page has seen a
// user gesture, and iOS later moves a running one to 'interrupted'
// (phone call, Siri, another app's audio) or back to 'suspended'
// (backgrounding). Alarms fire from SignalK deltas with no preceding
// tap, so gesture listeners stay on until the context is running: the
// next tap anywhere revives it before an alarm needs it.
// In the capture phase: a handler that stops the tap for itself, as the
// chart's does, does not keep it from here. Passive, so that no browser
// holds a scroll or a tap back until a busy page has answered it.
// Both ends of a press: a finger's pointerdown doesn't count as a gesture
// that may start audio, its pointerup and touchend do.
const GESTURES = ['pointerdown', 'pointerup', 'touchend', 'click', 'keydown'];
const GESTURE_OPTS = { capture: true, passive: true };

const PEAK_GAIN = 0.15;

// Returns null when the page can't make sound: no Web Audio in this
// engine, or the browser refused a context (its per-page limit). The
// alarm banner is the primary signal and must not depend on audio, so
// callers skip the beep instead of throwing into Blazor's error UI.
function ensureContext() {
    if (!audioCtx || audioCtx.state === 'closed') {
        try {
            audioCtx = new window.AudioContext();
        } catch (_) {
            audioCtx = null;
            return null;
        }
        audioCtx.addEventListener('statechange', onStateChange);
    }
    return audioCtx;
}

function onStateChange() {
    if (audioCtx.state !== 'running') {
        armGestureUnlock();
        return;
    }
    disarmGestureUnlock();
    // The beeps dropped while it could not sound: an alarm that is still on
    // is heard at once, not an interval later.
    if (alarmInterval !== null) playAlarmBeep();
}

// Resumes on any non-running state, not just 'suspended': WebKit reports
// 'interrupted'. A resume() that isn't allowed yet may stay pending for
// ever instead of rejecting, so the listeners are on before it is called
// and every later gesture calls it again.
function resumeContext(ctx) {
    if (ctx.state === 'running') return;
    armGestureUnlock();
    try {
        ctx.resume().catch(() => {});
    } catch (_) {
        // Refused outright: the next gesture tries again.
    }
}

function onGesture() {
    const ctx = ensureContext();
    if (ctx) resumeContext(ctx);
}

// Arming twice adds no second listener: the document knows them by function.
function armGestureUnlock() {
    for (const type of GESTURES) document.addEventListener(type, onGesture, GESTURE_OPTS);
}

function disarmGestureUnlock() {
    for (const type of GESTURES) document.removeEventListener(type, onGesture, GESTURE_OPTS);
}

armGestureUnlock();

function playBeep(frequency, durationMs) {
    const ctx = ensureContext();
    if (!ctx) return;
    resumeContext(ctx);
    // A stopped context's clock stands still: beeps scheduled on it would
    // all sound together once it runs, also after the alarm is over.
    if (ctx.state !== 'running') return;

    const osc = ctx.createOscillator();
    const gain = ctx.createGain();
    osc.connect(gain);
    gain.connect(ctx.destination);

    osc.type = 'square';
    osc.frequency.value = frequency;

    // Fade out to avoid click
    gain.gain.setValueAtTime(PEAK_GAIN, ctx.currentTime);
    gain.gain.exponentialRampToValueAtTime(0.001, ctx.currentTime + durationMs / 1000);

    osc.start(ctx.currentTime);
    osc.stop(ctx.currentTime + durationMs / 1000);
}

function playAlarmBeep() {
    clearTimeout(secondTone);
    playBeep(880, 200);
    secondTone = setTimeout(() => playBeep(660, 200), 250);
}

export function startAlarm(intervalMs) {
    stopAlarm();
    playAlarmBeep();
    alarmInterval = setInterval(playAlarmBeep, intervalMs);
}

export function stopAlarm() {
    clearInterval(alarmInterval);
    clearTimeout(secondTone);
    alarmInterval = null;
}
