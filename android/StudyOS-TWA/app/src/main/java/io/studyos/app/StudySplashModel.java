// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import org.json.JSONObject;

/**
 * Safe model of the cached classroom snapshot that aligns the splash's main string. The page owns
 * {@code window.StudyOSClassroomSnapshot} with exactly these safe fields (kind, progress window,
 * countdown window, asOfMs); the shell whitelists those fields, adds the wall-clock save time and
 * never stores teacher / date / lesson text. A missing or malformed snapshot yields the neutral
 * target instead of invented classroom state.
 */
public final class StudySplashModel {

    public static final String IN_CLASS = "inClass";
    public static final String WRAP_UP = "wrapUp";
    public static final String BEFORE = "before";
    public static final String PREPARATION = "preparation";
    public static final String BREAK = "break";
    public static final String LUNCH = "lunch";
    public static final String AFTER_SCHOOL = "afterSchool";
    public static final String NO_CLASS = "noClass";
    public static final String UNKNOWN = "unknown";
    public static final String EXPIRED = "expired";

    /** Anchors stay inside the drawn main string so the bead never clips off screen. */
    public static final float NEUTRAL_ANCHOR = 0.3167f;
    public static final float NEUTRAL_ENERGY = 0.92f;
    public static final float ACTIVE_FROM = 0.14f;
    public static final float ACTIVE_TO = 0.86f;

    private static final long FUTURE_SKEW_MS = 5L * 60L * 1000L;

    private StudySplashModel() {}

    public static final class Snapshot {
        public final String kind;
        public final long progressStartMs;
        public final long progressEndMs;
        public final boolean hasCountdown;
        public final long countdownEndMs;
        public final long asOfMs;
        public final long savedAtMs;

        Snapshot(String kind, long progressStartMs, long progressEndMs, boolean hasCountdown,
                 long countdownEndMs, long asOfMs, long savedAtMs) {
            this.kind = kind;
            this.progressStartMs = progressStartMs;
            this.progressEndMs = progressEndMs;
            this.hasCountdown = hasCountdown;
            this.countdownEndMs = countdownEndMs;
            this.asOfMs = asOfMs;
            this.savedAtMs = savedAtMs;
        }
    }

    /** Resolved splash target: bead anchor along the main string, wave energy and provenance. */
    public static final class Target {
        public final float anchor;
        public final float energy;
        public final boolean fromSnapshot;

        Target(float anchor, float energy, boolean fromSnapshot) {
            this.anchor = anchor;
            this.energy = energy;
            this.fromSnapshot = fromSnapshot;
        }
    }

    public static boolean isKnownKind(String kind) {
        return kind != null && (IN_CLASS.equals(kind) || WRAP_UP.equals(kind)
                || BEFORE.equals(kind) || PREPARATION.equals(kind)
                || BREAK.equals(kind) || LUNCH.equals(kind)
                || AFTER_SCHOOL.equals(kind) || NO_CLASS.equals(kind)
                || UNKNOWN.equals(kind) || EXPIRED.equals(kind));
    }

    /** Kinds whose progress window must be a valid positive interval. */
    public static boolean needsProgressWindow(String kind) {
        return IN_CLASS.equals(kind) || WRAP_UP.equals(kind)
                || BREAK.equals(kind) || LUNCH.equals(kind);
    }

    /** Parses the validated persisted form. Returns null for anything malformed or unknown. */
    public static Snapshot parseStored(String json) {
        if (json == null || json.isEmpty()) return null;
        try {
            JSONObject o = new JSONObject(json);
            return fromJson(o, o.optLong("savedAtMs", 0L));
        } catch (Exception e) {
            return null;
        }
    }

    /**
     * Sanitizes the page's snapshot JSON for storage: only the whitelisted safe numeric/kind fields
     * are copied, {@code savedAtMs} is stamped from the shell clock. Returns null when unusable.
     */
    public static String storageJsonFromPage(String rawJson, long nowMs) {
        if (rawJson == null || rawJson.isEmpty()) return null;
        try {
            JSONObject page = new JSONObject(rawJson);
            Snapshot snapshot = fromJson(page, nowMs);
            if (snapshot == null) return null;
            if (snapshot.asOfMs > nowMs + FUTURE_SKEW_MS) return null;
            JSONObject out = new JSONObject();
            out.put("kind", snapshot.kind);
            out.put("progressStartMs", snapshot.progressStartMs);
            out.put("progressEndMs", snapshot.progressEndMs);
            out.put("hasCountdown", snapshot.hasCountdown);
            out.put("countdownEndMs", snapshot.countdownEndMs);
            out.put("asOfMs", snapshot.asOfMs);
            out.put("savedAtMs", nowMs);
            return out.toString();
        } catch (Exception e) {
            return null;
        }
    }

    private static Snapshot fromJson(JSONObject o, long savedAtMs) {
        String kind = o.optString("kind", "");
        if (!isKnownKind(kind)) return null;
        long asOf = o.optLong("asOfMs", 0L);
        if (asOf <= 0L) return null;
        long progressStart = o.optLong("progressStartMs", 0L);
        long progressEnd = o.optLong("progressEndMs", 0L);
        boolean hasCountdown = o.optBoolean("hasCountdown", false);
        long countdownEnd = o.optLong("countdownEndMs", 0L);
        if (progressStart < 0L || progressEnd < 0L || countdownEnd < 0L) return null;
        if (needsProgressWindow(kind)) {
            if (progressStart <= 0L || progressEnd <= progressStart) return null;
        }
        long saved = savedAtMs > 0L ? savedAtMs : asOf;
        return new Snapshot(kind, progressStart, progressEnd, hasCountdown, countdownEnd, asOf, saved);
    }

    /** Resolves the static/model target for the splash at wall-clock {@code nowMs}. */
    public static Target target(Snapshot snapshot, long nowMs) {
        if (snapshot == null) return new Target(NEUTRAL_ANCHOR, NEUTRAL_ENERGY, false);
        long elapsed = nowMs > snapshot.savedAtMs ? nowMs - snapshot.savedAtMs : 0L;
        long effectiveNow = safeAdd(snapshot.asOfMs, elapsed);
        switch (snapshot.kind) {
            case IN_CLASS:
            case WRAP_UP: {
                float q = progress(snapshot.progressStartMs, snapshot.progressEndMs, effectiveNow);
                return new Target(StudyMotion.lerp(ACTIVE_FROM, ACTIVE_TO, q), 1.0f, true);
            }
            case BREAK:
            case LUNCH: {
                float q = progress(snapshot.progressStartMs, snapshot.progressEndMs, effectiveNow);
                return new Target(StudyMotion.lerp(0.20f, 0.80f, q), 0.82f, true);
            }
            case BEFORE:
            case PREPARATION:
                return new Target(ACTIVE_FROM, 0.90f, true);
            default:
                // afterSchool / noClass / unknown / expired: valid state, neutral resting artwork.
                return new Target(NEUTRAL_ANCHOR, 0.82f, true);
        }
    }

    public static float progress(long startMs, long endMs, long nowMs) {
        if (endMs <= startMs) return 0f;
        return StudyMotion.clamp01((nowMs - startMs) / (float) (endMs - startMs));
    }

    private static long safeAdd(long a, long b) {
        if (b <= 0L) return a;
        if (Long.MAX_VALUE - a < b) return Long.MAX_VALUE;
        return a + b;
    }
}
