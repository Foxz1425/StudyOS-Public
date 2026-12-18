// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

// StudyOS Sunset ("放学｜落日") geometry. Pure functions only: no DOM, timers or clocks.
// The approved motion.js prototype is a 390x844 reference. Its `end` family and relaxation
// interpolation are kept bit-for-bit, while the preview-only live curve (fixed 生物 / 0.98) is
// replaced by the real lesson family, real phase and real progress point of the last lesson.
// The coordinate grid is the existing finalized 390x844 classroom grid.

import { TAU, clamp, ease, mix, scaled, lessonRowsInto } from './geometry.js';

/** Total background motion lifetime (the prototype stops its timeline at t = 2.8 s). */
export const SUNSET_MS = 2800;
/** 0-360 ms: previous classroom content leaves; the main point starts returning to centre. */
export const SUNSET_PRIOR_MS = 360;

/** The relaxed "landscape" wire family from motion.js yAt(). j is normalised to [0, 1]. */
export function sunsetEndY(u, j) {
    const a = TAU * u;
    return 438
        + 11 * Math.sin(a * 1.1 + 0.05 + 2.6 * j)
        + 12 * Math.sin(a * 1.45 + 1.3 - 2 * j)
        + j * (26 + 17 * Math.cos(a + 0.6))
        + 5 * Math.sin(2 * a + 2 * j);
}

/** The main string time point returns from the real lesson progress to the centre. */
export function sunsetU(u0, s) {
    const settle = ease((s - 0.08) / 1.36);
    return mix(clamp(u0), 0.5, settle);
}

/**
 * One wire sample during the sunset relaxation.
 * s is seconds since the last lesson's end boundary (prototype t - 1).
 * At s = 0 every relaxed amount is 0, so this equals the real lesson frame exactly.
 */
export function sunsetWireY(subject, phase, u, j, s) {
    const b = ease((s - 0.09 * j) / 1.65);
    const live = 418 + 92 * scaled(subject, u, j, phase);
    const end = sunsetEndY(u, j);
    return mix(live, end, b) + 10 * Math.sin(s * 6 - j) * b * (1 - b);
}

/**
 * Timeline values shared by the DOM copy and the canvas artwork. Writes into `out` so the
 * continuous loop allocates nothing.
 */
export function sunsetTimelineInto(out, s) {
    out.exit = ease(s / 0.36);
    out.settle = ease((s - 0.08) / 1.36);
    out.bloom = ease((s - 0.43) / 1.1);
    out.enter = ease((s - 0.29) / 0.77);
    out.link = ease((s - 0.84) / 0.56);
    out.sun = ease(s / 0.25);
    return out;
}

/**
 * In-place eight-wire sampler for the sunset background.
 *
 * `out` must be the controller's existing 8 x (steps + 1) x 2 scratch Float64Array. The live
 * lesson rows are produced by the same optimized sampler the classroom already uses (no
 * per-frame SVG strings, no new arrays), then blended with the relaxed family using the
 * prototype's per-wire staggered relaxation and damped wobble.
 */
export function sunsetRowsInto(out, subject, phase, u0, s, steps) {
    const start = clamp(u0);
    const settle = ease((s - 0.08) / 1.36);
    const stride = (steps + 1) * 2;
    lessonRowsInto(out, subject, steps, phase, 8);
    for (let i = 0; i < 8; i++) {
        const j = i / 7;
        const b = ease((s - 0.09 * j) / 1.65);
        if (b <= 0) continue;
        const wobble = 10 * Math.sin(s * 6 - j) * b * (1 - b);
        const base = i * stride;
        for (let n = 0; n <= steps; n++) {
            const index = base + n * 2;
            const uu = n / steps;
            const end = sunsetEndY(uu, j);
            out[index + 1] = mix(out[index + 1], end, b) + wobble;
        }
    }
    return out;
}

/** The main wire y at the moving point (u), used for the dot, the sun and the glow. */
export function sunsetMainY(subject, phase, u, s) {
    const b = ease(s / 1.65);
    const live = 418 + 92 * scaled(subject, u, 0, phase);
    return mix(live, sunsetEndY(u, 0), b) + 10 * Math.sin(s * 6) * b * (1 - b);
}
