/**
 * Label text for a bearing the chart measures from its own geometry
 * (measure tool, MOB line), which is true north. The reference it is
 * shown in is decided in C# (Directions.ShownReference: the helm's
 * course reference, magnetic only with a known variation) and arrives
 * with every frame as { suffix, offsetDeg }; this module only applies
 * it and rounds like C#'s Format.Degrees, so a label here and a number
 * on the HUD read alike.
 *
 * Example: true 95.4 deg, { suffix: 'M', offsetDeg: -12 } -> "83°M".
 */

// True until the first frame says otherwise: the geometry is true.
let shown = { suffix: 'T', offsetDeg: 0 };

/**
 * Takes the frame's reference. Returns true when it changed, so labels
 * already on the chart can be refreshed.
 */
export function setShownReference(ref) {
    if (!ref || (ref.suffix !== 'T' && ref.suffix !== 'M') || !Number.isFinite(ref.offsetDeg)) return false;
    if (ref.suffix === shown.suffix && ref.offsetDeg === shown.offsetDeg) return false;
    shown = { suffix: ref.suffix, offsetDeg: ref.offsetDeg };
    return true;
}

/**
 * Whole degrees 0..359 the way C# Directions.Text arrives at them: the
 * direction is wrapped into 0..360 first (Directions.Normalize), then
 * rounded half up (Format.WholeDegrees on a non-negative value), then
 * taken % 360.
 *
 * Example: 359.6 -> 0, 359.4 -> 359, -0.4 -> 0, -0.5 -> 0, -0.6 -> 359,
 *          -90 -> 270, 89.5 -> 90, 450 -> 90.
 */
export function wholeDegrees(deg) {
    const wrapped = ((deg % 360) + 360) % 360;
    return Math.round(wrapped) % 360;
}

/**
 * A true bearing (degrees) as label text in `ref` (default: the
 * reference the last frame carried), or "--°" for a missing one.
 *
 * Example: directionText(95.4, { suffix: 'T', offsetDeg: 0 }) -> "95°T".
 */
export function directionText(trueDeg, ref = shown) {
    if (!Number.isFinite(trueDeg)) return '--°';
    return `${wholeDegrees(trueDeg + ref.offsetDeg)}°${ref.suffix}`;
}
