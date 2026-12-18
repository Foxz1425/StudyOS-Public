// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import org.json.JSONArray;
import org.json.JSONObject;

/**
 * Live target of the launch handover, read once from the already rendered classroom layer: plan
 * kind, subject family, classroom progress and current phase, plus the real stage rectangle. The
 * destination coordinates use the same pure geometry as the web module (ported in
 * {@link StudyLaunchGeometry}); the phase keeps advancing with the host's monotonic clock so the
 * final native frame lands on the wave the live page is drawing at that instant. No display text
 * or study data is involved.
 */
public final class StudyLaunchTarget implements StudyLaunchMotion.Target {

    public static final float DESIGN_WIDTH = 390f;
    public static final float DESIGN_HEIGHT = 844f;
    public static final float PHASE_PERIOD_MS = 12465f;

    public final int subject;
    public final float capturedMarkerU;
    public final float capturedPhase;
    public final float capturedElapsedMs;
    public final boolean leader;
    public final boolean lesson;
    public final float stageLeftPx;
    public final float stageTopPx;
    public final float stageWidthPx;
    public final float stageHeightPx;
    private final float originX, originY, scaleX, scaleY;
    private final float pxPerCssX, pxPerCssY;
    private final float cssStageLeft, cssStageTop, cssStageWidth, cssStageHeight;
    private final float progressWindowMs;
    private double phase;
    private float markerNow;

    private StudyLaunchTarget(boolean lesson, int subject, float markerU, float phase,
                              float capturedElapsedMs, boolean leader,
                              float originX, float originY, float scaleX, float scaleY,
                              float pxPerCssX, float pxPerCssY,
                              float cssStageLeft, float cssStageTop,
                              float cssStageWidth, float cssStageHeight,
                              float progressWindowMs) {
        this.lesson = lesson;
        this.subject = subject;
        this.capturedMarkerU = markerU;
        this.markerNow = markerU;
        this.capturedPhase = phase;
        this.phase = phase;
        this.capturedElapsedMs = capturedElapsedMs;
        this.leader = leader;
        this.originX = originX;
        this.originY = originY;
        this.scaleX = scaleX;
        this.scaleY = scaleY;
        this.pxPerCssX = pxPerCssX;
        this.pxPerCssY = pxPerCssY;
        this.cssStageLeft = cssStageLeft;
        this.cssStageTop = cssStageTop;
        this.cssStageWidth = cssStageWidth;
        this.cssStageHeight = cssStageHeight;
        this.progressWindowMs = progressWindowMs;
        this.stageLeftPx = cssStageLeft * pxPerCssX;
        this.stageTopPx = cssStageTop * pxPerCssY;
        this.stageWidthPx = cssStageWidth * pxPerCssX;
        this.stageHeightPx = cssStageHeight * pxPerCssY;
    }

    /**
     * Parses the one-shot probe result. Returns null for anything incomplete, malformed or outside
     * the supported geometry contract; the host then takes the short fallback fade instead.
     */
    public static StudyLaunchTarget parse(JSONObject o, float capturedElapsedMs,
                                          float originX, float originY,
                                          float scaleX, float scaleY,
                                          float viewWidth, float viewHeight) {
        if (o == null) return null;
        try {
            String type = o.optString("planType", "");
            boolean lesson = "lesson".equals(type);
            if (!lesson && !"circle".equals(type)) return null;
            int subject = o.optInt("subject", 1);
            if (subject < 0 || subject > 5) return null;
            JSONArray stage = o.optJSONArray("stage");
            if (stage == null || stage.length() != 4) return null;
            double sl = stage.optDouble(0, Double.NaN);
            double st = stage.optDouble(1, Double.NaN);
            double sw = stage.optDouble(2, Double.NaN);
            double sh = stage.optDouble(3, Double.NaN);
            if (!finite(sl) || !finite(st) || !(sw > 0.0) || !(sh > 0.0)) return null;
            double vw = o.optDouble("vw", Double.NaN);
            double vh = o.optDouble("vh", Double.NaN);
            if (!(vw > 0.0) || !(vh > 0.0)) return null;
            if (!(viewWidth > 0f) || !(viewHeight > 0f) || !(scaleX > 0f) || !(scaleY > 0f)) {
                return null;
            }
            float phase = (float) o.optDouble("phase", Double.NaN);
            float q = (float) o.optDouble("q", Double.NaN);
            if (!finite(phase) || !finite(q)) return null;
            double p0 = o.optDouble("p0", 0.0);
            double p1 = o.optDouble("p1", 0.0);
            float window = finite(p0) && finite(p1) && p1 > p0 ? (float) (p1 - p0) : 0f;
            return new StudyLaunchTarget(lesson, subject, clamp01(q), phase,
                    capturedElapsedMs, o.optBoolean("leader", lesson),
                    originX, originY, scaleX, scaleY,
                    (float) (viewWidth / vw), (float) (viewHeight / vh),
                    (float) sl, (float) st, (float) sw, (float) sh, window);
        } catch (RuntimeException e) {
            return null;
        }
    }

    private static boolean finite(double v) {
        return !Double.isNaN(v) && !Double.isInfinite(v);
    }

    private static boolean finite(float v) {
        return !Float.isNaN(v) && !Float.isInfinite(v);
    }

    private static float clamp01(float v) {
        if (!(v > 0f)) return 0f;
        return Math.min(v, 1f);
    }

    /** Advances the classroom phase by the host's monotonic elapsed time. */
    public void advanceTo(float elapsedMs) {
        phase = capturedPhase + (elapsedMs - capturedElapsedMs) / PHASE_PERIOD_MS;
        float delta = progressWindowMs > 0f
                ? (elapsedMs - capturedElapsedMs) / progressWindowMs : 0f;
        markerNow = clamp01(capturedMarkerU + delta);
    }

    @Override
    public float x(float u, float layer) {
        float j = clamp01(layer);
        float[] point = lesson
                ? StudyLaunchGeometry.lesson(subject, u, j, phase)
                : StudyLaunchGeometry.circle(u, j);
        return (cssStageLeft * pxPerCssX + point[0] * stageWidthPx / DESIGN_WIDTH - originX)
                / scaleX;
    }

    @Override
    public float y(float u, float layer) {
        float j = clamp01(layer);
        float[] point = lesson
                ? StudyLaunchGeometry.lesson(subject, u, j, phase)
                : StudyLaunchGeometry.circle(u, j);
        return (cssStageTop * pxPerCssY + point[1] * stageHeightPx / DESIGN_HEIGHT - originY)
                / scaleY;
    }

    @Override
    public float markerU() {
        return markerNow;
    }
}
