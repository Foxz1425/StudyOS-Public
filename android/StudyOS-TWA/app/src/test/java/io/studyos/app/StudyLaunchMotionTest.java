// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

/** Pure-JVM checks for the provided launch motion (no Android / Robolectric needed). */
public class StudyLaunchMotionTest {

    private static final StudyLaunchMotion.Target GOAL = new StudyLaunchMotion.Target() {
        @Override
        public float x(float u, float layer) {
            return 390f * u;
        }

        @Override
        public float y(float u, float layer) {
            return (float) (418 + 79 * Math.cos(6.28f * u + 2f * layer));
        }

        @Override
        public float markerU() {
            return 0.4f;
        }
    };

    @Test
    public void timingCombinationsLandExactlyOnTheLiveGeometry() {
        StudyLaunchMotion a = new StudyLaunchMotion();
        for (int hz : new int[]{60, 90, 120, 144}) {
            for (int ready : new int[]{0, 93, 245, 470, 650, 3600}) {
                float max = 1000f / hz;
                float doneAt = -1f;
                for (int frame = 0; ; frame++) {
                    float t = frame * max;
                    a.update(t, ready, false, GOAL);
                    for (float[] line : a.xy) {
                        for (float value : line) assertTrue(Float.isFinite(value));
                    }
                    if (t < ready) assertFalse(a.done);
                    assertTrue(t <= ready + 460f + max + 0.1f);
                    if (a.done) {
                        doneAt = t;
                        break;
                    }
                }
                assertTrue(doneAt >= 0f);
                assertEquals(GOAL.x(0.4f, 0f), a.dotX, 0.01f);
                assertEquals(GOAL.y(0.4f, 0f), a.dotY, 0.01f);
                for (int k = 0; k < 8; k++) {
                    for (int i = 0; i <= StudyLaunchMotion.SAMPLES; i++) {
                        float u = i / (float) StudyLaunchMotion.SAMPLES;
                        assertEquals(GOAL.x(u, k / 7f), a.xy[k][2 * i], 0.01f);
                        assertEquals(GOAL.y(u, k / 7f), a.xy[k][2 * i + 1], 0.01f);
                    }
                }
            }
        }
    }

    @Test
    public void handoverDurationFollowsRealReadiness() {
        StudyLaunchMotion fast = new StudyLaunchMotion();
        StudyLaunchMotion slow = new StudyLaunchMotion();
        float fastDone = -1f;
        float slowDone = -1f;
        for (int f = 0; f < 200; f++) {
            float t = f * (1000f / 120f);
            fast.update(t, 93f, false, GOAL);
            slow.update(t, 650f, false, GOAL);
            if (fastDone < 0f && fast.done) fastDone = t;
            if (slowDone < 0f && slow.done) slowDone = t;
        }
        // Fast content hands over in the short 150 ms band, slow content in the 460 ms band.
        assertTrue("fast=" + fastDone, fastDone >= 93f + 150f - 9f && fastDone <= 93f + 150f + 10f);
        assertTrue("slow=" + slowDone, slowDone >= 650f + 440f && slowDone <= 650f + 460f + 10f);
        assertTrue(slowDone > fastDone + 300f);
    }

    @Test
    public void longWaitBreathesThenShowsHintOnlyAfterOnePointFourSeconds() {
        StudyLaunchMotion a = new StudyLaunchMotion();
        a.update(1000f, -1f, false, null);
        assertFalse(a.done);
        assertEquals(0f, a.hint, 0.0001f);
        assertTrue(a.word > 0.99f);
        a.update(7000f, -1f, false, null);
        assertFalse(a.done);
        assertTrue(a.hint > 0.99f);
        assertEquals(0f, a.join, 0.0001f);
        assertEquals(1f, a.gradient, 0.0001f);
    }

    @Test
    public void reducedMotionAndNullTargetUseImmediateOrShortFallback() {
        StudyLaunchMotion reduced = new StudyLaunchMotion();
        reduced.update(82f, 82f, true, null);
        assertTrue(reduced.done);
        assertEquals(0f, reduced.fallback, 0.0001f);
        assertEquals(0f, reduced.word, 0.0001f);
        StudyLaunchMotion fallback = new StudyLaunchMotion();
        fallback.update(342f, 190f, false, null);
        assertTrue(fallback.done);
        assertEquals(0f, fallback.fallback, 0.0001f);
        fallback.update(190f, 190f, false, null);
        assertEquals(1f, fallback.fallback, 0.0001f);
        fallback.update(265f, 190f, false, null);
        assertTrue(fallback.fallback > 0.1f && fallback.fallback < 0.9f);
    }

    @Test
    public void openedBookStateAtOneSecondIsStable() {
        StudyLaunchMotion a = new StudyLaunchMotion();
        a.update(0f, -1f, false, null);
        assertTrue(a.tile > 0.999f);
        assertTrue(a.spine > 0.999f);
        assertTrue(a.gold > 0.999f);
        assertEquals(0f, a.word, 0.0001f);
        a.update(1000f, -1f, false, null);
        assertEquals(0f, a.tile, 0.0001f);
        assertEquals(0f, a.spine, 0.0001f);
        assertEquals(0f, a.gold, 0.0001f);
        assertTrue(a.word > 0.99f);
        assertTrue(a.gradient > 0.99f);
        assertEquals(0f, a.hint, 0.0001f);
    }
}
