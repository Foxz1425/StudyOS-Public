// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

/**
 * Motion contract for the native splash / handoff. All timing is driven from Choreographer frame
 * timestamps in {@link StudySplashView}; these constants and pure easing helpers are unit-tested.
 */
public final class StudyMotion {

    /** Logo / wordmark entrance, within the 180-260 ms design band. */
    public static final long ICON_TRANSITION_MS = 220L;
    /** Main string alignment toward the cached classroom state, within the 320-480 ms band. */
    public static final long ALIGN_MS = 420L;
    /** Optional short fade once the web is ready and alignment is complete. */
    public static final long HANDOFF_FADE_MS = 150L;
    /** Ready / marker polling cadence while a page is loading. */
    public static final long READY_POLL_MS = 50L;
    /** Native timeout when the web app never reports a rendered page. */
    public static final long READY_TIMEOUT_MS = 20_000L;
    /** Live-status refresh cadence for the native Startup & Background page. */
    public static final long STATUS_REFRESH_MS = 1_000L;
    /** How long a requested sync waits for a changed syncedAt / coverage before reporting honestly. */
    public static final long SYNC_REQUEST_TIMEOUT_MS = 9_000L;

    private StudyMotion() {}

    /** Animator duration scale 0 (accessibility "remove animations") means reduced motion. */
    public static boolean isReducedMotion(float animatorDurationScale) {
        return animatorDurationScale == 0f;
    }

    public static float clamp01(float value) {
        if (!(value > 0f)) return 0f;
        if (value > 1f) return 1f;
        return value;
    }

    /** Smoothstep ease used for the 220 ms icon entrance and the 420 ms string alignment. */
    public static float smooth(float value) {
        float v = clamp01(value);
        return v * v * (3f - 2f * v);
    }

    public static float introProgress(long elapsedMs, long durationMs) {
        if (durationMs <= 0L) return 1f;
        return clamp01(elapsedMs / (float) durationMs);
    }

    public static float lerp(float from, float to, float amount) {
        return from + (to - from) * clamp01(amount);
    }
}
