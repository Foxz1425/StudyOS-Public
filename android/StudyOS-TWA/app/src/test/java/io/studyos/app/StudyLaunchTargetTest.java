// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import org.json.JSONArray;
import org.json.JSONObject;
import org.junit.Test;

/** Pure-JVM checks for the one-shot live target and the ported classroom geometry. */
public class StudyLaunchTargetTest {

    private static JSONObject probe(String type, int subject, float q, float phase,
                                    float stageLeft, float stageTop) throws Exception {
        JSONArray stage = new JSONArray();
        stage.put(stageLeft);
        stage.put(stageTop);
        stage.put(390.0);
        stage.put(844.0);
        return new JSONObject()
                .put("v", 1)
                .put("planType", type)
                .put("subject", subject)
                .put("q", q)
                .put("phase", phase)
                .put("p0", 1000.0)
                .put("p1", 1000.0 + 45.0 * 60.0 * 1000.0)
                .put("stage", stage)
                .put("vw", 390)
                .put("vh", 844)
                .put("leader", "lesson".equals(type));
    }

    @Test
    public void mapsViewportAndUsesTheExactWebGeometry() throws Exception {
        float q = 0.4f;
        float phase = 0.3f;
        StudyLaunchTarget target = StudyLaunchTarget.parse(
                probe("lesson", 1, q, phase, 10f, 20f), 100f, 0f, 0f, 2f, 2f, 780f, 1688f);
        assertNotNull(target);
        assertTrue(target.lesson);
        assertTrue(target.leader);
        assertEquals(1, target.subject);
        assertEquals(q, target.markerU(), 1e-6f);
        assertEquals(20f, target.stageLeftPx, 1e-3f);
        assertEquals(40f, target.stageTopPx, 1e-3f);

        for (int k = 0; k < 8; k++) {
            float j = k / 7f;
            for (int i = 0; i <= 24; i++) {
                float u = i / 24f;
                float[] web = StudyLaunchGeometry.lesson(1, u, j, phase);
                assertEquals(10f + web[0], target.x(u, j), 0.01f);
                assertEquals(20f + web[1], target.y(u, j), 0.01f);
            }
        }
        // The marker is on the main string (layer 0) at the classroom's real progress point.
        float[] marker = StudyLaunchGeometry.lesson(1, q, 0f, phase);
        assertEquals(10f + marker[0], target.x(q, 0f), 0.01f);
        assertEquals(20f + marker[1], target.y(q, 0f), 0.01f);
    }

    @Test
    public void advancesPhaseWithMonotonicElapsedTime() throws Exception {
        StudyLaunchTarget target = StudyLaunchTarget.parse(
                probe("lesson", 1, 0.5f, 0.3f, 0f, 0f), 100f, 0f, 0f, 1f, 1f, 390f, 844f);
        assertNotNull(target);
        float beforeY = target.y(0.25f, 0f);
        float[] atCapture = StudyLaunchGeometry.lesson(1, 0.25f, 0f, 0.3f);
        assertEquals(atCapture[1], beforeY, 0.001f);
        target.advanceTo(100f + StudyLaunchTarget.PHASE_PERIOD_MS * 0.1f);
        float afterY = target.y(0.25f, 0f);
        float[] moved = StudyLaunchGeometry.lesson(1, 0.25f, 0f, 0.4f);
        assertEquals(moved[1], afterY, 0.001f);
        assertTrue(Math.abs(afterY - beforeY) > 0.05f);
    }

    @Test
    public void circleTargetUsesTheBreakRingGeometryWithoutLeader() throws Exception {
        StudyLaunchTarget target = StudyLaunchTarget.parse(
                probe("circle", 0, 0.25f, 0.374f, 0f, 0f), 0f, 0f, 0f, 1f, 1f, 390f, 844f);
        assertNotNull(target);
        assertFalse(target.lesson);
        assertFalse(target.leader);
        float[] ring = StudyLaunchGeometry.circle(0.3f, 2f / 7f);
        assertEquals(ring[0], target.x(0.3f, 2f / 7f), 0.01f);
        assertEquals(ring[1], target.y(0.3f, 2f / 7f), 0.01f);
    }

    @Test
    public void markerProgressAdvancesWithTheRealClassWindow() throws Exception {
        JSONObject o = probe("lesson", 3, 0.5f, 0.3f, 0f, 0f);
        o.put("p0", 0L);
        o.put("p1", 100_000L);
        StudyLaunchTarget target = StudyLaunchTarget.parse(o, 100f, 0f, 0f, 1f, 1f, 390f, 844f);
        assertNotNull(target);
        assertEquals(0.5f, target.markerU(), 1e-4f);
        target.advanceTo(100f + 25_000f);
        assertEquals(0.75f, target.markerU(), 1e-4f);
        target.advanceTo(100f + 500_000f);
        assertEquals(1f, target.markerU(), 1e-4f);

        // Before-class/preparation snapshots carry no progress window: the marker stays at 0.
        JSONObject before = probe("lesson", 3, 0f, 0.3f, 0f, 0f);
        before.put("p0", 0L);
        before.put("p1", 0L);
        StudyLaunchTarget staticStart = StudyLaunchTarget.parse(
                before, 100f, 0f, 0f, 1f, 1f, 390f, 844f);
        assertNotNull(staticStart);
        staticStart.advanceTo(5_000f);
        assertEquals(0f, staticStart.markerU(), 1e-5f);
    }

    @Test
    public void portedGeometryIsFiniteAcrossAllSubjectsAndLines() {
        for (int subject = 0; subject < 6; subject++) {
            for (int k = 0; k < 8; k++) {
                for (int i = 0; i <= 32; i++) {
                    float[] p = StudyLaunchGeometry.lesson(subject, i / 32f, k / 7f,
                            0.374 + i * 0.01);
                    assertTrue(Float.isFinite(p[0]));
                    assertTrue(Float.isFinite(p[1]));
                    assertTrue(p[0] >= 0f && p[0] <= 390f);
                }
            }
        }
    }

    @Test
    public void rejectsMissingOrMalformedProbeData() throws Exception {
        JSONObject good = probe("lesson", 1, 0.5f, 0.3f, 0f, 0f);
        assertNull(StudyLaunchTarget.parse(null, 0f, 0f, 0f, 1f, 1f, 390f, 844f));
        assertNull(StudyLaunchTarget.parse(good, 0f, 0f, 0f, 1f, 1f, 0f, 844f));
        assertNull(StudyLaunchTarget.parse(new JSONObject().put("planType", "morph"),
                0f, 0f, 0f, 1f, 1f, 390f, 844f));
        JSONObject badSubject = new JSONObject(good.toString()).put("subject", 9);
        assertNull(StudyLaunchTarget.parse(badSubject, 0f, 0f, 0f, 1f, 1f, 390f, 844f));
        JSONObject badStage = new JSONObject(good.toString())
                .put("stage", new JSONArray().put(0).put(0).put(0).put(844));
        assertNull(StudyLaunchTarget.parse(badStage, 0f, 0f, 0f, 1f, 1f, 390f, 844f));
        JSONObject badKind = new JSONObject(good.toString()).put("planType", "afterSchool");
        assertNull(StudyLaunchTarget.parse(badKind, 0f, 0f, 0f, 1f, 1f, 390f, 844f));
        JSONObject noPhase = new JSONObject(good.toString());
        noPhase.remove("phase");
        assertNull(StudyLaunchTarget.parse(noPhase, 0f, 0f, 0f, 1f, 1f, 390f, 844f));
    }
}
