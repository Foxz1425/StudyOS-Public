// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Pure frame-scheduling rules for the classroom eight-string visual.
// No DOM, timers, or clocks are touched here so the browser controller and the Node tests share
// exactly the same decisions about when requestAnimationFrame has real motion work to do.

/** Active lesson kinds whose strings keep their approved continuous phase motion. */
export const CLASS_KINDS = Object.freeze(['inClass', 'wrapUp', 'before', 'preparation']);
/** Rest kinds whose closed ring keeps its continuous phase motion. */
export const REST_KINDS = Object.freeze(['break', 'lunch']);
/** Quiet/terminal scenes: no resting ring and no continuous motion once a bell has settled. */
export const TERMINAL_KINDS = Object.freeze(['afterSchool', 'noClass', 'unknown', 'expired']);

const CLASS_LOOKUP = new Set(CLASS_KINDS);
const REST_LOOKUP = new Set(REST_KINDS);
const TERMINAL_LOOKUP = new Set(TERMINAL_KINDS);
const CONTINUOUS_LOOKUP = new Set([...CLASS_KINDS, ...REST_KINDS]);

/** Bell timings shared with the controller (approved 4 s end/start bell). */
export const BELL_MS = 4000;
export const BELL_HOLD_MS = 3120;
export const BELL_FADE_MS = 260;
/** Tap ripple lifetime in milliseconds; same threshold the canvas uses. */
export const TAP_RIPPLE_MS = 1200;

export const isClassKind = (kind) => CLASS_LOOKUP.has(kind);
export const isRestKind = (kind) => REST_LOOKUP.has(kind);
export const isTerminalKind = (kind) => TERMINAL_LOOKUP.has(kind);

/** True for active lesson / rest / preview kinds that animate continuously in full motion. */
export function hasContinuousMotion(kind) {
    return CONTINUOUS_LOOKUP.has(kind);
}

/**
 * Does a live bell need requestAnimationFrame right now?
 * Full motion animates the whole bell. Reduced motion keeps the cue static for the hold and only
 * paints the short fade-out; the hold start and finish are woken by one-shot timeouts instead of
 * a continuously spinning rAF.
 */
export function bellNeedsFrames(elapsedMs, durationMs, reduced) {
    if (!(elapsedMs >= 0) || !(elapsedMs < durationMs)) return false;
    if (!reduced) return true;
    return elapsedMs >= BELL_HOLD_MS && elapsedMs < BELL_HOLD_MS + BELL_FADE_MS;
}

/**
 * Effective-clock delay until the big countdown text next changes value, or Infinity when it is
 * already at 00:00 / there is no countdown. `Math.ceil` matches countdownCells().
 */
export function countdownChangeDelay(nowMs, hasCountdown, countdownEndMs) {
    if (!hasCountdown || !Number.isFinite(countdownEndMs)) return Infinity;
    const remaining = countdownEndMs - nowMs;
    if (!(remaining > 0)) return Infinity;
    const seconds = Math.ceil(remaining / 1000);
    return remaining - (seconds - 1) * 1000;
}

/**
 * Effective-clock delay until the next bell-related wake-up (bell start, reduced-motion fade
 * start/end, finish callback, or the short reduced-motion fade itself). Returns 0 when a frame is
 * currently needed, and Infinity when there is nothing to schedule.
 */
export function nextBellWakeDelay(nowMs, startedAtMs, durationMs, reduced) {
    if (!Number.isFinite(startedAtMs) || !Number.isFinite(durationMs) || !(durationMs > 0)) {
        return Infinity;
    }
    const elapsed = nowMs - startedAtMs;
    if (elapsed < 0) return -elapsed;
    if (elapsed >= durationMs) return 0;
    if (!reduced) return 0;
    if (elapsed < BELL_HOLD_MS) return BELL_HOLD_MS - elapsed;
    if (elapsed < BELL_HOLD_MS + BELL_FADE_MS) return 0;
    return durationMs - elapsed;
}

/**
 * Single source of truth for "does requestAnimationFrame have a reason to keep running?"
 *
 * state = {
 *   active, view, documentHidden, reduced, page,
 *   pageBusy, expandBusy, transitionActive, tapActive,
 *   bellLive, bellElapsed, bellDuration, kind, sunsetActive
 * }
 *
 * - page/expand springs, the scene morph transition, a tap ripple and a live bell always need
 *   frames (in reduced motion springs snap and transitions are never started, so those flags are
 *   false by construction);
 * - the Sunset transition (last lesson end -> 放学) needs frames only while its own 2.8 s
 *   timeline is running; once settled the 放学 page is a static artwork (no resting rAF);
 * - continuous eight-string phase motion needs frames only in full motion while the home stage is
 *   actually visible (page < 0.999), never in the settled timetable page;
 * - terminal / noClass / unknown / expired scenes, hidden views, hidden documents and settled
 *   reduced-motion scenes need no rAF at all.
 */
export function needsAnimationFrame(state) {
    if (!state.active || state.documentHidden || state.view === 'hidden') return false;
    if (state.pageBusy || state.expandBusy) return true;
    if (state.transitionActive && !state.reduced) return true;
    if (state.tapActive) return true;
    if (state.sunsetActive && !state.reduced) return true;
    if (state.bellLive && bellNeedsFrames(state.bellElapsed, state.bellDuration, state.reduced)) {
        return true;
    }
    return !state.reduced
        && state.page < 0.999
        && hasContinuousMotion(state.kind);
}

/**
 * Minimal bridge message for the native adaptive-refresh controller. Only state transitions are
 * posted by the controller; replies ("noted" or anything else) are never awaited here.
 */
export function motionStateMessage(active) {
    return JSON.stringify({
        v: 1,
        type: 'motion-state',
        active: !!active,
        reason: 'classroom',
    });
}

/** Safe, non-sensitive snapshot for native cached-splash alignment (no copy, teacher, date, tokens). */
export function classroomSnapshotFromPayload(payload, fallbackNowMs) {
    if (!payload || typeof payload !== 'object') return null;
    const scene = payload.scene && typeof payload.scene === 'object' ? payload.scene : null;
    if (!scene) return null;
    const finite = (value) => (typeof value === 'number' && Number.isFinite(value) ? value : null);
    const asOf = finite(payload.asOfMs);
    return Object.freeze({
        kind: typeof scene.kind === 'string' ? scene.kind : null,
        progressStartMs: finite(scene.progressStartMs),
        progressEndMs: finite(scene.progressEndMs),
        hasCountdown: scene.hasCountdown === true,
        countdownEndMs: finite(scene.countdownEndMs),
        asOfMs: asOf === null ? fallbackNowMs : asOf,
    });
}
