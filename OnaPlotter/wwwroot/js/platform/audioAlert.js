// Audio alert via Web Audio API for connection-loss warning.
// Plays a short repeating beep pattern that sounds like a marine alarm.

let audioCtx = null;
let alarmInterval = null;
let secondTone = null;
let unlockArmed = false;

// Browsers start an AudioContext 'suspended' until the page has seen a
// user gesture, and iOS later moves a running one to 'interrupted'
// (phone call, Siri, another app's audio) or back to 'suspended'
// (backgrounding). Alarms fire from SignalK deltas with no preceding
// tap, so gesture listeners stay on until the context is running: the
// next tap anywhere revives it before an alarm needs it.
// Capture + passive so chart pans and Blazor clicks are untouched.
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
        if (typeof window.AudioContext !== 'function') return null;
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
    if (!audioCtx) return;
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
    if (ctx.state === 'running') {
        disarmGestureUnlock();
        return;
    }
    armGestureUnlock();
    try {
        ctx.resume().then(
            () => { if (ctx.state === 'running') disarmGestureUnlock(); },
            () => {});
    } catch (_) {
        // Refused outright: the next gesture tries again.
    }
}

function onGesture() {
    const ctx = ensureContext();
    if (ctx) resumeContext(ctx);
}

function armGestureUnlock() {
    if (unlockArmed || typeof document === 'undefined') return;
    unlockArmed = true;
    for (const type of GESTURES) document.addEventListener(type, onGesture, GESTURE_OPTS);
}

function disarmGestureUnlock() {
    if (!unlockArmed) return;
    unlockArmed = false;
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

// Plays a two-tone alarm beep (high-low pattern).
function playAlarmBeep() {
    clearTimeout(secondTone);
    playBeep(880, 200);
    secondTone = setTimeout(() => playBeep(660, 200), 250);
}

// Start a repeating alarm that beeps every intervalMs.
export function startAlarm(intervalMs) {
    stopAlarm();
    playAlarmBeep();
    alarmInterval = setInterval(playAlarmBeep, intervalMs || 3000);
}

// Stop the repeating alarm.
export function stopAlarm() {
    clearInterval(alarmInterval);
    clearTimeout(secondTone);
    alarmInterval = null;
}
