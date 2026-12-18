// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import java.text.SimpleDateFormat;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.Date;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.TimeZone;

import io.studyos.app.StudyServerConfig;
import io.studyos.app.reminders.sync.MiniJson;
import io.studyos.app.reminders.sync.ReminderSyncState;

/**
 * Pure state machine for the single native classroom live notification.
 *
 * <p>All calendar rules use Asia/Shanghai fixed at +08:00 (no DST). The D4 store intentionally
 * prunes occurrences whose end time has passed, so the activity persists a small day cache keyed
 * by planVersion. {@link #reconcileDayCache(DayCache, ReminderSyncState, long)} merges fresh D4
 * occurrences with cached ended-today occurrences of the same plan; {@link #evaluate(
 * ReminderSyncState, DayCache, long, long)} only consumes today's classes and never carries an
 * overnight class into the next day.
 *
 * <p>No Android framework types are referenced here so the complete phase table and click
 * resolution can be covered by plain JVM tests.
 */
public final class ClassroomLiveState {
    private ClassroomLiveState() {}

    /** Matches the web classroom bell duration ({@code BELL_MS = 4000} in motion-policy.js). */
    public static final long BELL_WINDOW_MS = 4000L;
    public static final long PROGRESS_REFRESH_MS = 15000L;

    /** Runtime server origin; never a compile-time author host. */
    public static String baseUrl() {
        return StudyServerConfig.currentOrigin();
    }

    public static String timetableUrl() {
        return StudyServerConfig.url("/timetable");
    }

    public static final long SHANGHAI_OFFSET_MS = 8L * 60L * 60L * 1000L;
    private static final long DAY_MS = 24L * 60L * 60L * 1000L;
    private static final String SHANGHAI_ZONE_ID = "GMT+08:00";

    public enum Phase {
        /** No trustworthy active/next class today or coverage has expired: cancel everything. */
        CANCELLED,
        /** Before today's first class: next class with native countdown, no progress. */
        BEFORE_FIRST,
        /** First bellWindowMs after a reliable class start. Same token as IN_CLASS. */
        START_BELL,
        /** A reliable class is in progress. */
        IN_CLASS,
        /** First bellWindowMs after a class end, when a reliable next class today exists. */
        END_BELL,
        /** Between two reliable classes (short break / long break / lunch). */
        BREAK
    }

    public enum IconKind { NONE, LESSON, BELL, BREAK }

    public enum BreakKind { NONE, SHORT, LONG, LUNCH }

    public static final class LunchWindow {
        public final long startAt;
        public final long endAt;

        public LunchWindow(long startAt, long endAt) {
            this.startAt = startAt;
            this.endAt = endAt;
        }
    }

    public static final class ClassOccurrence {
        public final String occurrenceId;
        public final long startAt;
        public final long endAt;
        public final String subject;
        public final String topic;
        public final String actionText;
        public final long coveredUntil;

        public ClassOccurrence(String occurrenceId, long startAt, long endAt, String subject,
                               String topic, String actionText, long coveredUntil) {
            this.occurrenceId = occurrenceId == null ? "" : occurrenceId;
            this.startAt = startAt;
            this.endAt = endAt;
            this.subject = clean(subject);
            this.topic = clean(topic);
            this.actionText = clean(actionText);
            this.coveredUntil = coveredUntil;
        }
    }

    /** Small per-planVersion cache persisted in the existing studyos_class_live preferences. */
    public static final class DayCache {
        public String planVersion = "";
        public String date = "";
        public List<ClassOccurrence> occurrences = new ArrayList<>();
        public List<LunchWindow> lunches = new ArrayList<>();
    }

    public static final class ClickTarget {
        public final String occurrenceId;
        public final String classId;
        public final String date;
        public final long targetStartAt;

        public ClickTarget(String occurrenceId, String classId, String date, long targetStartAt) {
            this.occurrenceId = occurrenceId;
            this.classId = classId;
            this.date = date;
            this.targetStartAt = targetStartAt;
        }
    }

    /** Immutable notification model produced by {@link #evaluate}. */
    public static final class Result {
        public final Phase phase;
        public final String token;
        public final String subject;
        public final String topic;
        public final String title;
        public final String text;
        public final String bigText;
        public final String publicTitle;
        public final String publicText;
        public final IconKind icon;
        public final BreakKind breakKind;
        public final String targetOccurrenceId;
        public final String targetClassId;
        public final String targetDate;
        public final long targetStartAt;
        public final long countdownTargetAt;
        public final boolean hasCountdown;
        public final boolean hasProgress;
        /** Clamped 0..1; 0 when {@link #hasProgress} is false. */
        public final double progress;
        public final long progressStartAt;
        public final long progressEndAt;

        private Result(Phase phase, String token, String subject, String topic, String title,
                       String text, String bigText, String publicTitle, String publicText,
                       IconKind icon, BreakKind breakKind, String targetOccurrenceId,
                       String targetClassId, String targetDate, long targetStartAt,
                       long countdownTargetAt, boolean hasCountdown, boolean hasProgress,
                       double progress, long progressStartAt, long progressEndAt) {
            this.phase = phase;
            this.token = token;
            this.subject = subject;
            this.topic = topic;
            this.title = title;
            this.text = text;
            this.bigText = bigText;
            this.publicTitle = publicTitle;
            this.publicText = publicText;
            this.icon = icon;
            this.breakKind = breakKind;
            this.targetOccurrenceId = targetOccurrenceId;
            this.targetClassId = targetClassId;
            this.targetDate = targetDate;
            this.targetStartAt = targetStartAt;
            this.countdownTargetAt = countdownTargetAt;
            this.hasCountdown = hasCountdown;
            this.hasProgress = hasProgress;
            this.progress = progress;
            this.progressStartAt = progressStartAt;
            this.progressEndAt = progressEndAt;
        }

        public int progressPercent() {
            if (!hasProgress) return 0;
            long value = Math.round(progress * 100.0);
            if (value < 0L) return 0;
            if (value > 100L) return 100;
            return (int) value;
        }

        private static Result cancelled() {
            return new Result(Phase.CANCELLED, "", "", "", "", "", "", "", "",
                    IconKind.NONE, BreakKind.NONE, "", "", "", 0L, 0L, false, false, 0.0, 0L, 0L);
        }
    }

    // ------------------------------------------------------------------ time helpers

    public static long dayStart(long epochMs) {
        long local = epochMs + SHANGHAI_OFFSET_MS;
        return Math.floorDiv(local, DAY_MS) * DAY_MS - SHANGHAI_OFFSET_MS;
    }

    public static long dayEnd(long epochMs) {
        return dayStart(epochMs) + DAY_MS;
    }

    public static String dateKey(long epochMs) {
        return format("yyyy-MM-dd", epochMs);
    }

    public static String clock(long epochMs) {
        return format("HH:mm", epochMs);
    }

    private static String format(String pattern, long epochMs) {
        SimpleDateFormat f = new SimpleDateFormat(pattern, Locale.ROOT);
        f.setTimeZone(TimeZone.getTimeZone(SHANGHAI_ZONE_ID));
        return f.format(new Date(epochMs));
    }

    // ------------------------------------------------------------------ D4 conversion and cache

    /** Converts every structurally valid stored occurrence, without day filtering. */
    public static List<ClassOccurrence> currentOccurrences(ReminderSyncState state) {
        List<ClassOccurrence> out = new ArrayList<>();
        if (state == null || state.occurrences == null) return out;
        for (ReminderSyncState.StoredOccurrence stored : state.occurrences) {
            ClassOccurrence o = fromStored(stored);
            if (o != null) out.add(o);
        }
        sortOccurrences(out);
        return out;
    }

    private static ClassOccurrence fromStored(ReminderSyncState.StoredOccurrence stored) {
        if (stored == null) return null;
        String id = clean(stored.occurrenceId);
        String subject = clean(stored.subject);
        if (id.isEmpty() || subject.isEmpty()) return null;
        if (stored.startAt <= 0L || stored.endAt <= stored.startAt) return null;
        return new ClassOccurrence(id, stored.startAt, stored.endAt, subject, stored.topic,
                stored.actionText, stored.coveredUntil);
    }

    private static boolean structurallyValid(ClassOccurrence o) {
        return o != null && !clean(o.occurrenceId).isEmpty() && !clean(o.subject).isEmpty()
                && o.startAt > 0L && o.endAt > o.startAt;
    }

    /** Classes whose start and end both fall inside the same Asia/Shanghai day. */
    private static boolean isToday(ClassOccurrence o, long dayStart, long dayEnd) {
        return structurallyValid(o) && o.startAt >= dayStart && o.startAt < dayEnd
                && o.endAt <= dayEnd;
    }

    private static boolean sameLunch(LunchWindow a, LunchWindow b) {
        return a != null && b != null && a.startAt == b.startAt && a.endAt == b.endAt;
    }

    private static void sortOccurrences(List<ClassOccurrence> list) {
        Collections.sort(list, new Comparator<ClassOccurrence>() {
            @Override
            public int compare(ClassOccurrence a, ClassOccurrence b) {
                int c = Long.compare(a.startAt, b.startAt);
                if (c != 0) return c;
                c = Long.compare(a.endAt, b.endAt);
                if (c != 0) return c;
                return a.occurrenceId.compareTo(b.occurrenceId);
            }
        });
    }

    private static void sortLunches(List<LunchWindow> list) {
        Collections.sort(list, new Comparator<LunchWindow>() {
            @Override
            public int compare(LunchWindow a, LunchWindow b) {
                int c = Long.compare(a.startAt, b.startAt);
                if (c != 0) return c;
                return Long.compare(a.endAt, b.endAt);
            }
        });
    }

    private static List<LunchWindow> freshLunches(ReminderSyncState state, long dayStart, long dayEnd) {
        List<LunchWindow> out = new ArrayList<>();
        if (state == null || state.lunches == null) return out;
        for (ReminderSyncState.LunchWindow l : state.lunches) {
            if (l == null || l.endAt <= l.startAt) continue;
            if (l.startAt >= dayEnd || l.endAt <= dayStart) continue; // only windows overlapping today
            out.add(new LunchWindow(l.startAt, l.endAt));
        }
        return out;
    }

    private static List<LunchWindow> todayLunches(ReminderSyncState state, DayCache cache,
                                                  long nowMs) {
        long dayStart = dayStart(nowMs);
        long dayEnd = dayEnd(nowMs);
        String today = dateKey(nowMs);
        LinkedHashMap<String, LunchWindow> merged = new LinkedHashMap<>();
        boolean cacheUsable = cache != null
                && state != null
                && today.equals(nonNull(cache.date))
                && nonNull(state.planVersion).equals(nonNull(cache.planVersion));
        if (cacheUsable) {
            for (LunchWindow l : cache.lunches) {
                if (l == null || l.endAt <= l.startAt) continue;
                if (l.startAt >= dayEnd || l.endAt <= dayStart) continue;
                merged.put(l.startAt + ":" + l.endAt, l);
            }
        }
        for (LunchWindow l : freshLunches(state, dayStart, dayEnd)) {
            merged.put(l.startAt + ":" + l.endAt, l);
        }
        List<LunchWindow> out = new ArrayList<>(merged.values());
        sortLunches(out);
        return out;
    }

    /**
     * Refreshes the persisted day cache: fresh D4 occurrences of today plus previously cached
     * ended-today occurrences when planVersion and Shanghai date still match. A different
     * planVersion (or a new day) resets the cache to fresh occurrences. Lunch windows are merged
     * the same way because D4 prunes ended lunch windows on reconcile.
     */
    public static DayCache reconcileDayCache(DayCache cached, ReminderSyncState state, long nowMs) {
        long dayStart = dayStart(nowMs);
        long dayEnd = dayEnd(nowMs);
        String today = dateKey(nowMs);
        String plan = state == null ? "" : nonNull(state.planVersion);
        DayCache out = new DayCache();
        out.planVersion = plan;
        out.date = today;

        boolean reuse = cached != null && today.equals(nonNull(cached.date))
                && plan.equals(nonNull(cached.planVersion));
        LinkedHashMap<String, ClassOccurrence> occurrences = new LinkedHashMap<>();
        if (reuse) {
            for (ClassOccurrence o : cached.occurrences) {
                if (isToday(o, dayStart, dayEnd) && o.endAt <= nowMs) {
                    occurrences.put(o.occurrenceId, o);
                }
            }
        }
        if (state != null) {
            for (ClassOccurrence o : currentOccurrences(state)) {
                if (isToday(o, dayStart, dayEnd)) occurrences.put(o.occurrenceId, o);
            }
        }
        out.occurrences = new ArrayList<>(occurrences.values());
        sortOccurrences(out.occurrences);

        LinkedHashMap<String, LunchWindow> lunches = new LinkedHashMap<>();
        if (reuse) {
            for (LunchWindow l : cached.lunches) {
                if (l == null || l.endAt <= l.startAt) continue;
                if (l.startAt >= dayEnd || l.endAt <= dayStart) continue;
                lunches.put(l.startAt + ":" + l.endAt, l);
            }
        }
        if (state != null && state.lunches != null) {
            for (LunchWindow l : freshLunches(state, dayStart, dayEnd)) {
                lunches.put(l.startAt + ":" + l.endAt, l);
            }
        }
        out.lunches = new ArrayList<>(lunches.values());
        sortLunches(out.lunches);
        return out;
    }

    // ------------------------------------------------------------------ evaluation

    /**
     * Deterministic phase evaluation for one instant.
     *
     * @param state       current D4 snapshot state (accountScope, planVersion, coverageEnd, ...)
     * @param cache       persisted/merged day cache; only same-plan, ended-today entries are
     *                    merged into today's schedule
     * @param nowMs       wall clock epoch milliseconds
     * @param bellWindowMs duration of the start/end bell event state (4000 ms in production)
     */
    public static Result evaluate(ReminderSyncState state, DayCache cache, long nowMs,
                                  long bellWindowMs) {
        if (state == null || clean(state.accountScope).isEmpty()) return Result.cancelled();
        if (state.coverageEnd <= nowMs) return Result.cancelled();

        long dayStart = dayStart(nowMs);
        long dayEnd = dayEnd(nowMs);
        String today = dateKey(nowMs);
        String plan = nonNull(state.planVersion);
        long bell = Math.max(0L, bellWindowMs);

        // Merge fresh D4 occurrences with cached ended-today occurrences of the same plan.
        LinkedHashMap<String, ClassOccurrence> mergedById = new LinkedHashMap<>();
        boolean cacheUsable = cache != null && today.equals(nonNull(cache.date))
                && plan.equals(nonNull(cache.planVersion));
        if (cacheUsable) {
            for (ClassOccurrence o : cache.occurrences) {
                if (isToday(o, dayStart, dayEnd) && o.endAt <= nowMs) {
                    mergedById.put(o.occurrenceId, o);
                }
            }
        }
        for (ClassOccurrence o : currentOccurrences(state)) {
            if (isToday(o, dayStart, dayEnd)) mergedById.put(o.occurrenceId, o);
        }
        List<ClassOccurrence> todayOccurrences = new ArrayList<>(mergedById.values());
        sortOccurrences(todayOccurrences);
        List<LunchWindow> lunches = todayLunches(state, cache, nowMs);

        ClassOccurrence previous = null;
        ClassOccurrence activeAny = null;
        ClassOccurrence active = null;
        ClassOccurrence next = null;
        for (ClassOccurrence o : todayOccurrences) {
            if (o.endAt <= nowMs) {
                if (previous == null || o.endAt > previous.endAt
                        || (o.endAt == previous.endAt && o.startAt > previous.startAt)) {
                    previous = o;
                }
            } else if (o.startAt <= nowMs) { // nowMs < o.endAt
                if (activeAny == null) activeAny = o;
                if (active == null && reliable(o, state, nowMs)) active = o;
            } else { // o.startAt > nowMs
                if (next == null && reliable(o, state, nowMs)) next = o;
            }
        }

        // A class is in progress but its timing is no longer covered: never invent a state.
        if (activeAny != null && active == null) return Result.cancelled();

        if (active != null) {
            return inClass(active, next, state, nowMs, bell);
        }
        if (next != null) {
            if (previous == null) return beforeFirst(next);
            return gap(previous, next, todayOccurrences, lunches, nowMs, bell);
        }
        return Result.cancelled();
    }

    private static boolean reliable(ClassOccurrence o, ReminderSyncState state, long nowMs) {
        long coveredUntil = o.coveredUntil > 0L ? o.coveredUntil : state.coverageEnd;
        return state.coverageEnd > nowMs && coveredUntil > nowMs;
    }

    private static Result inClass(ClassOccurrence active, ClassOccurrence next,
                                  ReminderSyncState state, long nowMs, long bell) {
        boolean startBell = nowMs < active.startAt + bell;
        Phase phase = startBell ? Phase.START_BELL : Phase.IN_CLASS;
        String token = "class:" + active.occurrenceId + ":" + active.startAt;
        String title;
        if (startBell) {
            title = active.subject + " 上课";
        } else {
            title = active.subject + (active.topic.isEmpty() ? "" : " · " + active.topic);
        }
        String text = startBell && !active.topic.isEmpty()
                ? active.topic : clock(active.endAt) + " 下课";

        StringBuilder big = new StringBuilder();
        if (!active.topic.isEmpty()) big.append(active.topic).append('\n');
        if (!active.actionText.isEmpty()) big.append(active.actionText).append('\n');
        big.append(clock(active.endAt)).append(" 下课");
        if (next != null) {
            big.append('\n').append("下一节 ").append(clock(next.startAt)).append(' ')
                    .append(next.subject);
        }
        big.append('\n').append("点击进入今日课堂");

        double progress = ratio(nowMs, active.startAt, active.endAt);
        return new Result(phase, token, active.subject, active.topic, title, text,
                big.toString(), "StudyOS", "课堂进行中",
                startBell ? IconKind.BELL : IconKind.LESSON, BreakKind.NONE,
                active.occurrenceId, targetClassId(active, null), dateKey(active.startAt),
                active.startAt, active.endAt, true, true, progress, active.startAt, active.endAt);
    }

    private static Result beforeFirst(ClassOccurrence next) {
        String token = "before:" + next.occurrenceId + ":" + next.startAt;
        String title = "下一节 · " + next.subject;
        String text = clock(next.startAt) + " 上课";
        StringBuilder big = new StringBuilder();
        big.append("下一节 ").append(next.subject);
        if (!next.topic.isEmpty()) big.append('\n').append(next.topic);
        if (!next.actionText.isEmpty()) big.append('\n').append(next.actionText);
        big.append('\n').append(text);
        big.append('\n').append("点击查看课堂");
        return new Result(Phase.BEFORE_FIRST, token, next.subject, next.topic, title, text,
                big.toString(), "StudyOS", "即将上课", IconKind.LESSON, BreakKind.NONE,
                next.occurrenceId, targetClassId(next, null), dateKey(next.startAt),
                next.startAt, next.startAt, true, false, 0.0, 0L, 0L);
    }

    private static Result gap(ClassOccurrence previous, ClassOccurrence next,
                              List<ClassOccurrence> todayOccurrences,
                              List<LunchWindow> lunches, long nowMs, long bell) {
        boolean endBell = nowMs < previous.endAt + bell;
        Phase phase = endBell ? Phase.END_BELL : Phase.BREAK;
        String token = "gap:" + previous.occurrenceId + ":" + previous.endAt + "->"
                + next.occurrenceId + ":" + next.startAt;
        BreakKind breakKind = classifyBreak(previous, next, todayOccurrences, lunches, nowMs);
        String gapInfo = gapInfo(previous, next);

        String title;
        String text;
        StringBuilder big = new StringBuilder();
        if (endBell) {
            title = previous.subject + " 下课";
            text = gapInfo;
            big.append(previous.subject).append(" 下课\n").append(gapInfo);
            big.append('\n').append("下一节 ").append(next.subject);
            if (!next.topic.isEmpty()) big.append('\n').append(next.topic);
            if (!next.actionText.isEmpty()) big.append('\n').append(next.actionText);
            big.append('\n').append("点击查看下一节");
        } else {
            title = breakLabel(breakKind);
            text = clock(next.startAt) + " 上" + next.subject;
            big.append(previous.subject).append(" 下课\n").append(gapInfo);
            big.append('\n').append("下一节 ").append(next.subject);
            if (!next.topic.isEmpty()) big.append('\n').append(next.topic);
            if (!next.actionText.isEmpty()) big.append('\n').append(next.actionText);
            big.append('\n').append("点击查看下一节");
        }

        boolean hasProgress = next.startAt > previous.endAt
                && nowMs >= previous.endAt && nowMs < next.startAt;
        double progress = hasProgress ? ratio(nowMs, previous.endAt, next.startAt) : 0.0;
        String subject = endBell ? previous.subject : next.subject;
        String topic = endBell ? previous.topic : next.topic;
        return new Result(phase, token, subject, topic, title, text, big.toString(),
                "StudyOS", "即将上课", endBell ? IconKind.BELL : IconKind.BREAK, breakKind,
                next.occurrenceId, targetClassId(next, null), dateKey(next.startAt),
                next.startAt, next.startAt, true, hasProgress, progress,
                hasProgress ? previous.endAt : 0L, hasProgress ? next.startAt : 0L);
    }

    private static String gapInfo(ClassOccurrence previous, ClassOccurrence next) {
        long gapMs = Math.max(0L, next.startAt - previous.endAt);
        long minutes = Math.round(gapMs / 60000.0);
        if (minutes <= 0L && gapMs > 0L) minutes = 1L;
        return "休息 " + minutes + " 分钟，" + clock(next.startAt) + " 上" + next.subject;
    }

    private static String breakLabel(BreakKind kind) {
        switch (kind) {
            case LUNCH:
                return "午休";
            case LONG:
                return "大课间";
            case SHORT:
            default:
                return "课间休息";
        }
    }

    private static BreakKind classifyBreak(ClassOccurrence previous, ClassOccurrence next,
                                           List<ClassOccurrence> todayOccurrences,
                                           List<LunchWindow> lunches, long nowMs) {
        // Actual lunch windows only: inside a lunch window, or the gap starts exactly when a
        // lunch window starts. No fixed clock times or durations.
        for (LunchWindow lunch : lunches) {
            if (lunch.startAt <= nowMs && nowMs < lunch.endAt) return BreakKind.LUNCH;
            if (previous.endAt == lunch.startAt) return BreakKind.LUNCH;
        }
        long gapMs = next.startAt - previous.endAt;
        long minOtherGap = Long.MAX_VALUE;
        for (int i = 0; i + 1 < todayOccurrences.size(); i++) {
            ClassOccurrence a = todayOccurrences.get(i);
            ClassOccurrence b = todayOccurrences.get(i + 1);
            if (b.startAt <= a.endAt) continue;
            if (overlapsLunch(a, b, lunches)) continue;
            long g = b.startAt - a.endAt;
            if (g > 0L && g < minOtherGap) minOtherGap = g;
        }
        // Longer than the day's shorter class gaps: at least twice the smallest non-lunch gap.
        if (minOtherGap != Long.MAX_VALUE && gapMs >= 2L * minOtherGap) return BreakKind.LONG;
        return BreakKind.SHORT;
    }

    private static boolean overlapsLunch(ClassOccurrence a, ClassOccurrence b,
                                         List<LunchWindow> lunches) {
        for (LunchWindow lunch : lunches) {
            if (a.endAt < lunch.endAt && b.startAt > lunch.startAt) return true;
        }
        return false;
    }

    private static double ratio(long nowMs, long startAt, long endAt) {
        if (endAt <= startAt || nowMs <= startAt) return 0.0;
        if (nowMs >= endAt) return 1.0;
        double value = (double) (nowMs - startAt) / (double) (endAt - startAt);
        if (value < 0.0) return 0.0;
        if (value > 1.0) return 1.0;
        return value;
    }

    // ------------------------------------------------------------------ click resolution / URL

    public static String classIdForOccurrence(String occurrenceId, String fallbackClassId) {
        String id = clean(occurrenceId);
        if (id.startsWith("session:") && id.length() > "session:".length()) {
            return "s:" + id.substring("session:".length());
        }
        String fallback = clean(fallbackClassId);
        if (!fallback.isEmpty()) return fallback;
        return id;
    }

    private static String targetClassId(ClassOccurrence occurrence, String fallbackClassId) {
        return classIdForOccurrence(occurrence.occurrenceId, fallbackClassId);
    }

    /**
     * Resolves a notification tap against the current D4 occurrences and persisted day cache.
     * If the recorded target still exists and has not ended, its current (possibly moved) date is
     * used. An expired or cancelled target falls back to the currently active class, then the
     * next class today, then the app root. No token or other user data enters the URL.
     */
    public static String resolveClickUrl(List<ClassOccurrence> currentOccurrences, DayCache cache,
                                         ClickTarget target, long nowMs) {
        List<ClassOccurrence> current = new ArrayList<>();
        if (currentOccurrences != null) {
            for (ClassOccurrence o : currentOccurrences) {
                if (structurallyValid(o)) current.add(o);
            }
        }
        sortOccurrences(current);

        if (target != null) {
            ClassOccurrence recorded = null;
            String wantedId = clean(target.occurrenceId);
            String wantedClass = clean(target.classId);
            for (ClassOccurrence o : current) {
                if (!wantedId.isEmpty() && wantedId.equals(o.occurrenceId)) {
                    recorded = o;
                    break;
                }
                if (recorded == null && wantedId.isEmpty() && !wantedClass.isEmpty()
                        && wantedClass.equals(classIdForOccurrence(o.occurrenceId, null))) {
                    recorded = o;
                }
            }
            if (recorded != null && nowMs < recorded.endAt) {
                return clickUrl(recorded, target.classId);
            }
        }

        long dayStart = dayStart(nowMs);
        long dayEnd = dayEnd(nowMs);
        LinkedHashMap<String, ClassOccurrence> todayMap = new LinkedHashMap<>();
        boolean cacheUsable = cache != null && dateKey(nowMs).equals(nonNull(cache.date));
        if (cacheUsable) {
            for (ClassOccurrence o : cache.occurrences) {
                if (isToday(o, dayStart, dayEnd) && o.endAt <= nowMs) {
                    todayMap.put(o.occurrenceId, o);
                }
            }
        }
        for (ClassOccurrence o : current) {
            if (isToday(o, dayStart, dayEnd)) todayMap.put(o.occurrenceId, o);
        }
        List<ClassOccurrence> today = new ArrayList<>(todayMap.values());
        sortOccurrences(today);
        for (ClassOccurrence o : today) {
            if (o.startAt <= nowMs && nowMs < o.endAt) return clickUrl(o, null);
        }
        for (ClassOccurrence o : today) {
            if (o.startAt > nowMs) return clickUrl(o, null);
        }
        return StudyServerConfig.rootUrl();
    }

    public static String clickUrl(ClassOccurrence occurrence, String fallbackClassId) {
        if (occurrence == null) return StudyServerConfig.rootUrl();
        String date = dateKey(occurrence.startAt);
        String classId = classIdForOccurrence(occurrence.occurrenceId, fallbackClassId);
        return timetableUrl() + "?date=" + encodeQueryValue(date) + "&lesson="
                + encodeQueryValue(classId);
    }

    /** RFC 3986 percent-encoding for a query value; ':' stays readable (e.g. {@code s:12}). */
    static String encodeQueryValue(String value) {
        if (value == null) return "";
        byte[] bytes;
        try {
            bytes = value.getBytes("UTF-8");
        } catch (java.io.UnsupportedEncodingException e) {
            throw new AssertionError(e);
        }
        StringBuilder out = new StringBuilder(bytes.length);
        for (byte raw : bytes) {
            int b = raw & 0xFF;
            if ((b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z') || (b >= '0' && b <= '9')
                    || b == '-' || b == '_' || b == '.' || b == '~' || b == ':') {
                out.append((char) b);
            } else {
                out.append('%').append(Character.toUpperCase(Character.forDigit((b >> 4) & 0xF, 16)))
                        .append(Character.toUpperCase(Character.forDigit(b & 0xF, 16)));
            }
        }
        return out.toString();
    }

    // ------------------------------------------------------------------ cache JSON codec

    public static String encodeCache(DayCache cache) {
        if (cache == null) return null;
        Map<String, Object> root = new LinkedHashMap<>();
        root.put("planVersion", nonNull(cache.planVersion));
        root.put("date", nonNull(cache.date));
        List<Object> occurrences = new ArrayList<>();
        for (ClassOccurrence o : cache.occurrences) {
            if (!structurallyValid(o)) continue;
            Map<String, Object> item = new LinkedHashMap<>();
            item.put("occurrenceId", o.occurrenceId);
            item.put("startAt", o.startAt);
            item.put("endAt", o.endAt);
            item.put("subject", o.subject);
            item.put("topic", o.topic);
            item.put("actionText", o.actionText);
            item.put("coveredUntil", o.coveredUntil);
            occurrences.add(item);
        }
        root.put("occurrences", occurrences);
        List<Object> lunches = new ArrayList<>();
        for (LunchWindow l : cache.lunches) {
            if (l == null || l.endAt <= l.startAt) continue;
            Map<String, Object> item = new LinkedHashMap<>();
            item.put("startAt", l.startAt);
            item.put("endAt", l.endAt);
            lunches.add(item);
        }
        root.put("lunches", lunches);
        return MiniJson.stringify(root);
    }

    @SuppressWarnings("unchecked")
    public static DayCache decodeCache(String json) {
        if (json == null || json.trim().isEmpty()) return null;
        try {
            Map<String, Object> root = MiniJson.parseObject(json);
            DayCache cache = new DayCache();
            cache.planVersion = string(root.get("planVersion"));
            cache.date = string(root.get("date"));
            Object occValue = root.get("occurrences");
            if (occValue instanceof List) {
                for (Object raw : (List<Object>) occValue) {
                    if (!(raw instanceof Map)) continue;
                    Map<String, Object> item = (Map<String, Object>) raw;
                    String id = string(item.get("occurrenceId"));
                    long startAt = number(item.get("startAt"));
                    long endAt = number(item.get("endAt"));
                    String subject = string(item.get("subject"));
                    if (id.isEmpty() || subject.isEmpty() || startAt <= 0L || endAt <= startAt) {
                        continue;
                    }
                    cache.occurrences.add(new ClassOccurrence(id, startAt, endAt, subject,
                            string(item.get("topic")), string(item.get("actionText")),
                            number(item.get("coveredUntil"))));
                }
            }
            Object lunchValue = root.get("lunches");
            if (lunchValue instanceof List) {
                for (Object raw : (List<Object>) lunchValue) {
                    if (!(raw instanceof Map)) continue;
                    Map<String, Object> item = (Map<String, Object>) raw;
                    long startAt = number(item.get("startAt"));
                    long endAt = number(item.get("endAt"));
                    if (startAt > 0L && endAt > startAt) {
                        cache.lunches.add(new LunchWindow(startAt, endAt));
                    }
                }
            }
            sortOccurrences(cache.occurrences);
            sortLunches(cache.lunches);
            return cache;
        } catch (RuntimeException e) {
            return null;
        } catch (MiniJson.JsonException e) {
            return null;
        }
    }

    private static String string(Object value) {
        return value instanceof String ? clean((String) value) : "";
    }

    private static long number(Object value) {
        return value instanceof Number ? ((Number) value).longValue() : 0L;
    }

    // ------------------------------------------------------------------ text helpers

    private static String nonNull(String value) {
        return value == null ? "" : value;
    }

    private static String clean(String value) {
        if (value == null) return "";
        return value.replace('\n', ' ').replace('\r', ' ').trim();
    }
}
