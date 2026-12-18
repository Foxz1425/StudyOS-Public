// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import java.text.SimpleDateFormat;
import java.util.Calendar;
import java.util.Date;
import java.util.Locale;
import java.util.Map;
import java.util.TimeZone;

/**
 * Pure parsing/formatting helpers for the shell-status maps returned by
 * {@code ReminderIntegration.shellStatus(context, now)}. No Android types here: the view layer
 * maps the returned codes to resources, the unit tests pin the data rules.
 */
public final class StudyStatusText {

    private static final TimeZone BEIJING = TimeZone.getTimeZone("Asia/Shanghai");

    private StudyStatusText() {}

    // ------------------------------------------------------------------ map value readers

    public static Long asLong(Object value) {
        if (value instanceof Number) {
            double d = ((Number) value).doubleValue();
            if (Double.isNaN(d) || Double.isInfinite(d)) return null;
            long l = ((Number) value).longValue();
            return l;
        }
        if (value instanceof String) {
            try {
                return Long.parseLong(((String) value).trim());
            } catch (NumberFormatException e) {
                return null;
            }
        }
        return null;
    }

    public static Long asPositiveLong(Object value) {
        Long l = asLong(value);
        return l != null && l > 0L ? l : null;
    }

    public static Boolean asBool(Object value) {
        if (value instanceof Boolean) return (Boolean) value;
        if (value instanceof String) {
            String s = ((String) value).trim();
            if ("true".equalsIgnoreCase(s)) return Boolean.TRUE;
            if ("false".equalsIgnoreCase(s)) return Boolean.FALSE;
        }
        return null;
    }

    public static String asString(Object value) {
        if (value == null) return null;
        if (value instanceof String) return (String) value;
        return String.valueOf(value);
    }

    @SuppressWarnings("unchecked")
    public static Map<String, Object> asMap(Object value) {
        if (value instanceof Map) {
            try {
                return (Map<String, Object>) value;
            } catch (ClassCastException e) {
                return null;
            }
        }
        return null;
    }

    // ------------------------------------------------------------------ Beijing time labels

    public static String formatBeijing(long epochMs, long nowMs) {
        return formatBeijing(epochMs, nowMs, "M月d日 HH:mm", "yyyy年M月d日 HH:mm");
    }

    public static String formatBeijingWithSeconds(long epochMs, long nowMs) {
        return formatBeijing(epochMs, nowMs, "M月d日 HH:mm:ss", "yyyy年M月d日 HH:mm:ss");
    }

    private static String formatBeijing(long epochMs, long nowMs, String sameYear, String otherYear) {
        if (epochMs <= 0L) return "";
        try {
            Calendar at = Calendar.getInstance(BEIJING, Locale.SIMPLIFIED_CHINESE);
            at.setTimeInMillis(epochMs);
            Calendar now = Calendar.getInstance(BEIJING, Locale.SIMPLIFIED_CHINESE);
            now.setTimeInMillis(nowMs > 0L ? nowMs : System.currentTimeMillis());
            boolean same = at.get(Calendar.YEAR) == now.get(Calendar.YEAR);
            SimpleDateFormat format = new SimpleDateFormat(same ? sameYear : otherYear,
                    Locale.SIMPLIFIED_CHINESE);
            format.setTimeZone(BEIJING);
            return format.format(new Date(epochMs));
        } catch (RuntimeException e) {
            return "";
        }
    }

    // ------------------------------------------------------------------ test record summary

    public enum TestCode {
        NONE, PENDING, WAITING_CONFIRM, CONFIRMED, SEEN_ONLY, HEARD_ONLY, CLICKED, BLOCKED, CANCELLED
    }

    public static final class TestSummary {
        public final TestCode code;
        public final Long atEpochMs;

        TestSummary(TestCode code, Long atEpochMs) {
            this.code = code;
            this.atEpochMs = atEpochMs;
        }
    }

    /**
     * Derives only what the native record actually knows: a pending delayed test, a posted test
     * awaiting the user's own seen/heard confirmation, explicit self-reports, or a click. It never
     * infers "heard" from logs or from the absence of evidence.
     */
    public static TestSummary testSummary(Map<String, Object> test) {
        if (test == null || test.isEmpty()) return new TestSummary(TestCode.NONE, null);
        Boolean pending = asBool(test.get("pending"));
        if (Boolean.TRUE.equals(pending)) {
            return new TestSummary(TestCode.PENDING, asPositiveLong(test.get("delayedAtEpochMs")));
        }
        String lastKind = asString(test.get("lastKind"));
        if (!"instant".equals(lastKind) && !"delayed".equals(lastKind)) {
            return new TestSummary(TestCode.NONE, null);
        }
        String outcome = asString(test.get("outcome"));
        if ("notifications_disabled".equals(outcome) || "channel_blocked".equals(outcome)
                || "failed".equals(outcome)) {
            return new TestSummary(TestCode.BLOCKED, asPositiveLong(test.get("planAtEpochMs")));
        }
        if ("cancelled".equals(outcome)) {
            return new TestSummary(TestCode.CANCELLED, asPositiveLong(test.get("planAtEpochMs")));
        }
        Long planAt = asPositiveLong(test.get("planAtEpochMs"));
        Long triggerAt = asPositiveLong(test.get("triggerAtEpochMs"));
        Long postedAt = asPositiveLong(test.get("postedAtEpochMs"));
        Long clickAt = asPositiveLong(test.get("clickAtEpochMs"));
        Long sawAt = asPositiveLong(test.get("userSawAtEpochMs"));
        Long heardAt = asPositiveLong(test.get("userHeardAtEpochMs"));
        if (sawAt != null && heardAt != null) {
            return new TestSummary(TestCode.CONFIRMED, Math.max(sawAt, heardAt));
        }
        if (sawAt != null) return new TestSummary(TestCode.SEEN_ONLY, sawAt);
        if (heardAt != null) return new TestSummary(TestCode.HEARD_ONLY, heardAt);
        if (clickAt != null) return new TestSummary(TestCode.CLICKED, clickAt);
        if (postedAt != null) return new TestSummary(TestCode.WAITING_CONFIRM, postedAt);
        // Scheduled / triggered-but-not-yet-posted delayed tests fall through to waiting.
        Long fallback = triggerAt != null ? triggerAt : planAt;
        return new TestSummary(TestCode.WAITING_CONFIRM, fallback);
    }

    // ------------------------------------------------------------------ restore record

    /** Maps raw restore reasons to compact resource codes (boot/update/time/timezone/exact_alarm/other). */
    public static String restoreReasonCode(String rawReason) {
        if (rawReason == null) return "other";
        String r = rawReason.trim().toLowerCase(Locale.ROOT);
        if (r.contains("boot_completed")) return "boot";
        if (r.contains("my_package_replaced") || r.contains("package_replaced")) return "update";
        if (r.contains("timezone")) return "timezone";
        if (r.contains("time_set")) return "time";
        if (r.contains("exact_alarm") || r.contains("permission_state_changed")) return "exact_alarm";
        return "other";
    }
}
