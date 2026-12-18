// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.reminders.sync;

import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.regex.Pattern;

/**
 * Validated, immutable D4 snapshot (see StudyLife.Shared.ReminderSyncDtos.cs for the wire
 * contract). Everything that enters the store is parsed through here first: size, schema,
 * account, identifier charset, time range, coverage range, referential integrity and event
 * identity are checked before any state is touched.
 */
public final class ReminderSnapshot {

    public static final int SCHEMA = 1;
    public static final int MAX_JSON_CHARS = 512 * 1024;
    public static final int MAX_OCCURRENCES = 500;
    public static final int MAX_EVENTS = 2000;
    public static final int MAX_LUNCH_WINDOWS = 32;
    public static final long MAX_LUNCH_WINDOW_MS = 4L * 3600 * 1000;
    public static final int MAX_LATE_TRIGGER_MS = 24 * 3600 * 1000;
    public static final long MAX_COVERAGE_SPAN_MS = 31L * 24 * 3600 * 1000;

    private static final Pattern ID_PATTERN = Pattern.compile("[A-Za-z0-9:._-]{1,160}");
    private static final Pattern VERSION_PATTERN = Pattern.compile("[A-Za-z0-9:._-]{1,128}");
    private static final Pattern EVENT_TYPE_PATTERN = Pattern.compile("[a-z0-9_.-]{1,32}");

    public final String accountScope;
    public final String planVersion;
    public final long generatedAt;
    public final long coverageStart;
    public final long coverageEnd;
    public final List<Occurrence> occurrences;
    public final List<Event> events;
    /** Actual protected lunch windows inside coverage, sorted by start/end; immutable. */
    public final List<LunchWindow> lunches;
    /**
     * SHA-256 of the canonical plan content (occurrences + events + optional lunch windows);
     * excludes coverage/time. Snapshots without lunch windows hash exactly like the legacy form.
     */
    public final String contentDigest;

    private ReminderSnapshot(String accountScope, String planVersion, long generatedAt,
                             long coverageStart, long coverageEnd,
                             List<Occurrence> occurrences, List<Event> events,
                             List<LunchWindow> lunches) {
        this.accountScope = accountScope;
        this.planVersion = planVersion;
        this.generatedAt = generatedAt;
        this.coverageStart = coverageStart;
        this.coverageEnd = coverageEnd;
        this.occurrences = Collections.unmodifiableList(occurrences);
        this.events = Collections.unmodifiableList(events);
        this.lunches = Collections.unmodifiableList(lunches);
        this.contentDigest = computeContentDigest(accountScope, occurrences, events, lunches);
    }

    public static final class Occurrence {
        public final String occurrenceId;
        public final long startAt;
        public final long endAt;
        public final String subject;
        public final String teacher;
        public final String topic;
        public final String actionText;

        Occurrence(String occurrenceId, long startAt, long endAt, String subject,
                   String teacher, String topic, String actionText) {
            this.occurrenceId = occurrenceId;
            this.startAt = startAt;
            this.endAt = endAt;
            this.subject = subject;
            this.teacher = teacher;
            this.topic = topic;
            this.actionText = actionText;
        }
    }

    public static final class Event {
        public final String identity;
        public final String occurrenceId;
        public final String eventType;
        public final long triggerAt;
        public final String version;
        public final String title;
        public final String body;
        public final String targetOccurrenceId;

        Event(String identity, String occurrenceId, String eventType, long triggerAt, String version,
              String title, String body, String targetOccurrenceId) {
            this.identity = identity;
            this.occurrenceId = occurrenceId;
            this.eventType = eventType;
            this.triggerAt = triggerAt;
            this.version = version;
            this.title = title;
            this.body = body;
            this.targetOccurrenceId = targetOccurrenceId;
        }
    }

    public static final class LunchWindow {
        public final long startAt;
        public final long endAt;

        LunchWindow(long startAt, long endAt) {
            this.startAt = startAt;
            this.endAt = endAt;
        }
    }

    public static final class InvalidSnapshotException extends Exception {
        private static final long serialVersionUID = 1L;
        public final String code;

        public InvalidSnapshotException(String code) {
            super(code);
            this.code = code;
        }
    }

    public static String eventIdentity(String accountScope, String occurrenceId, String eventType, long triggerAt) {
        return sha256(accountScope + "\n" + occurrenceId + "\n" + eventType + "\n" + triggerAt);
    }

    public static String sha256(String text) {
        try {
            MessageDigest md = MessageDigest.getInstance("SHA-256");
            byte[] digest = md.digest(text.getBytes(StandardCharsets.UTF_8));
            StringBuilder sb = new StringBuilder(digest.length * 2);
            for (byte b : digest) {
                sb.append(Character.forDigit((b >> 4) & 0xF, 16));
                sb.append(Character.forDigit(b & 0xF, 16));
            }
            return sb.toString();
        } catch (NoSuchAlgorithmException e) {
            throw new IllegalStateException("sha256 unavailable", e);
        }
    }

    public static ReminderSnapshot parse(String json) throws InvalidSnapshotException {
        if (json == null) throw new InvalidSnapshotException("snapshot_null");
        if (json.length() > MAX_JSON_CHARS) throw new InvalidSnapshotException("snapshot_too_large");
        try {
            Map<String, Object> root = MiniJson.parseObject(json);
            Object schema = root.get("schema");
            if (!(schema instanceof Long) || ((Long) schema).longValue() != SCHEMA) {
                throw new InvalidSnapshotException("snapshot_schema");
            }
            String accountScope = requirePattern(root.get("accountScope"), "snapshot_account", ID_PATTERN, 80);
            String planVersion = requirePattern(root.get("planVersion"), "snapshot_version", VERSION_PATTERN, 128);
            long generatedAt = requireTime(root.get("generatedAt"), "snapshot_generated");
            long coverageStart = requireTime(root.get("coverageStart"), "snapshot_coverage");
            long coverageEnd = requireTime(root.get("coverageEnd"), "snapshot_coverage");
            if (coverageEnd <= coverageStart) throw new InvalidSnapshotException("snapshot_coverage");
            if (coverageEnd - coverageStart > MAX_COVERAGE_SPAN_MS) throw new InvalidSnapshotException("snapshot_coverage_span");
            if (Math.abs(coverageStart - generatedAt) > 24L * 3600 * 1000) {
                throw new InvalidSnapshotException("snapshot_coverage_drift");
            }

            List<Object> rawOccurrences = requireList(root.get("occurrences"), "snapshot_occurrences");
            if (rawOccurrences.size() > MAX_OCCURRENCES) throw new InvalidSnapshotException("snapshot_too_many_occurrences");
            List<Occurrence> occurrences = new ArrayList<>(rawOccurrences.size());
            Map<String, Occurrence> byId = new HashMap<>();
            for (Object raw : rawOccurrences) {
                if (!(raw instanceof Map)) throw new InvalidSnapshotException("occurrence_type");
                @SuppressWarnings("unchecked")
                Map<String, Object> m = (Map<String, Object>) raw;
                String id = requirePattern(m.get("occurrenceId"), "occurrence_id", ID_PATTERN, 160);
                if (byId.containsKey(id)) throw new InvalidSnapshotException("occurrence_duplicate");
                long startAt = requireTime(m.get("startAt"), "occurrence_time");
                long endAt = requireTime(m.get("endAt"), "occurrence_time");
                if (endAt <= startAt) throw new InvalidSnapshotException("occurrence_range");
                if (endAt - startAt > 24L * 3600 * 1000) throw new InvalidSnapshotException("occurrence_duration");
                if (endAt <= coverageStart || startAt >= coverageEnd) {
                    throw new InvalidSnapshotException("occurrence_outside_coverage");
                }
                String subject = optionalText(m.get("subject"), "occurrence_subject", 120);
                if (subject == null) throw new InvalidSnapshotException("occurrence_subject");
                String teacher = optionalText(m.get("teacher"), "occurrence_teacher", 120);
                String topic = optionalText(m.get("topic"), "occurrence_topic", 2000);
                String actionText = optionalText(m.get("actionText"), "occurrence_action", 2000);
                Occurrence o = new Occurrence(id, startAt, endAt, subject, teacher, topic, actionText);
                occurrences.add(o);
                byId.put(id, o);
            }

            List<Object> rawEvents = requireList(root.get("events"), "snapshot_events");
            if (rawEvents.size() > MAX_EVENTS) throw new InvalidSnapshotException("snapshot_too_many_events");
            List<Event> events = new ArrayList<>(rawEvents.size());
            Set<String> identities = new HashSet<>();
            for (Object raw : rawEvents) {
                if (!(raw instanceof Map)) throw new InvalidSnapshotException("event_type");
                @SuppressWarnings("unchecked")
                Map<String, Object> m = (Map<String, Object>) raw;
                String occurrenceId = requirePattern(m.get("occurrenceId"), "event_occurrence", ID_PATTERN, 160);
                if (!byId.containsKey(occurrenceId)) throw new InvalidSnapshotException("event_occurrence_unknown");
                String eventType = requirePattern(m.get("eventType"), "event_type", EVENT_TYPE_PATTERN, 32);
                long triggerAt = requireTime(m.get("triggerAt"), "event_time");
                if (triggerAt <= coverageStart - 60_000L || triggerAt > coverageEnd + MAX_LATE_TRIGGER_MS) {
                    throw new InvalidSnapshotException("event_time");
                }
                Object rawVersion = m.get("version");
                String version;
                if (rawVersion == null || "".equals(rawVersion)) version = "";
                else version = requirePattern(rawVersion, "event_version", VERSION_PATTERN, 128);
                if (version.isEmpty()) version = planVersion;
                String title = optionalText(m.get("title"), "event_title", 200);
                String body = optionalText(m.get("body"), "event_body", 1000);
                Object rawTarget = m.get("targetOccurrenceId");
                String target = rawTarget == null ? null : optionalText(rawTarget, "event_target", 160);
                if (target == null) target = occurrenceId;
                if (!byId.containsKey(target)) throw new InvalidSnapshotException("event_target_unknown");
                String identity = eventIdentity(accountScope, occurrenceId, eventType, triggerAt);
                if (!identities.add(identity)) throw new InvalidSnapshotException("event_duplicate");
                events.add(new Event(identity, occurrenceId, eventType, triggerAt, version, title, body, target));
            }

            List<LunchWindow> lunches = new ArrayList<>();
            if (root.containsKey("lunchWindows")) {
                Object rawLunchValue = root.get("lunchWindows");
                if (!(rawLunchValue instanceof List)) {
                    throw new InvalidSnapshotException("snapshot_lunch_windows");
                }
                List<Object> rawLunches = requireList(rawLunchValue, "snapshot_lunch_windows");
                if (rawLunches.size() > MAX_LUNCH_WINDOWS) {
                    throw new InvalidSnapshotException("snapshot_too_many_lunch_windows");
                }
                for (Object raw : rawLunches) {
                    if (!(raw instanceof Map)) throw new InvalidSnapshotException("lunch_window_type");
                    @SuppressWarnings("unchecked")
                    Map<String, Object> m = (Map<String, Object>) raw;
                    long startAt = requireTime(m.get("startAt"), "lunch_window_time");
                    long endAt = requireTime(m.get("endAt"), "lunch_window_time");
                    if (endAt <= startAt) throw new InvalidSnapshotException("lunch_window_range");
                    if (endAt - startAt > MAX_LUNCH_WINDOW_MS) {
                        throw new InvalidSnapshotException("lunch_window_span");
                    }
                    if (startAt < coverageStart || endAt > coverageEnd) {
                        throw new InvalidSnapshotException("lunch_window_outside_coverage");
                    }
                    lunches.add(new LunchWindow(startAt, endAt));
                }
                Collections.sort(lunches, new Comparator<LunchWindow>() {
                    @Override
                    public int compare(LunchWindow a, LunchWindow b) {
                        int c = Long.compare(a.startAt, b.startAt);
                        return c != 0 ? c : Long.compare(a.endAt, b.endAt);
                    }
                });
            }
            return new ReminderSnapshot(accountScope, planVersion, generatedAt, coverageStart, coverageEnd,
                    occurrences, events, lunches);
        } catch (MiniJson.JsonException e) {
            throw new InvalidSnapshotException("snapshot_json_" + e.code);
        }
    }

    private static List<Object> requireList(Object value, String code) throws InvalidSnapshotException {
        if (!(value instanceof List)) throw new InvalidSnapshotException(code);
        @SuppressWarnings("unchecked")
        List<Object> list = (List<Object>) value;
        return list;
    }

    private static long requireTime(Object value, String code) throws InvalidSnapshotException {
        if (!(value instanceof String)) throw new InvalidSnapshotException(code);
        try {
            return Iso8601.parseMillis((String) value);
        } catch (IllegalArgumentException e) {
            throw new InvalidSnapshotException(code);
        }
    }

    private static String requirePattern(Object value, String code, Pattern pattern, int maxLength)
            throws InvalidSnapshotException {
        if (!(value instanceof String)) throw new InvalidSnapshotException(code);
        String s = (String) value;
        if (s.length() > maxLength || !pattern.matcher(s).matches()) throw new InvalidSnapshotException(code);
        return s;
    }

    private static String optionalText(Object value, String code, int maxLength) throws InvalidSnapshotException {
        if (value == null) return null;
        if (!(value instanceof String)) throw new InvalidSnapshotException(code);
        String s = (String) value;
        if (s.length() > maxLength) throw new InvalidSnapshotException(code);
        if (s.trim().isEmpty()) return null;
        return s;
    }

    private static String computeContentDigest(String accountScope, List<Occurrence> occurrences,
                                               List<Event> events, List<LunchWindow> lunches) {
        StringBuilder sb = new StringBuilder();
        sb.append("v1\n").append(accountScope).append('\n');
        List<Occurrence> os = new ArrayList<>(occurrences);
        Collections.sort(os, new Comparator<Occurrence>() {
            @Override
            public int compare(Occurrence a, Occurrence b) {
                return a.occurrenceId.compareTo(b.occurrenceId);
            }
        });
        for (Occurrence o : os) {
            sb.append("o\u001f").append(o.occurrenceId).append('\u001f').append(o.startAt)
                    .append('\u001f').append(o.endAt).append('\u001f').append(o.subject)
                    .append('\u001f').append(nullMark(o.teacher))
                    .append('\u001f').append(nullMark(o.topic))
                    .append('\u001f').append(nullMark(o.actionText)).append('\n');
        }
        List<Event> es = new ArrayList<>(events);
        Collections.sort(es, new Comparator<Event>() {
            @Override
            public int compare(Event a, Event b) {
                int c = a.occurrenceId.compareTo(b.occurrenceId);
                if (c != 0) return c;
                c = a.eventType.compareTo(b.eventType);
                if (c != 0) return c;
                c = Long.compare(a.triggerAt, b.triggerAt);
                if (c != 0) return c;
                c = (a.targetOccurrenceId == null ? "" : a.targetOccurrenceId)
                        .compareTo(b.targetOccurrenceId == null ? "" : b.targetOccurrenceId);
                if (c != 0) return c;
                return a.identity.compareTo(b.identity);
            }
        });
        for (Event e : es) {
            sb.append("e\u001f").append(e.occurrenceId).append('\u001f').append(e.eventType)
                    .append('\u001f').append(e.triggerAt).append('\u001f').append(e.version)
                    .append('\u001f').append(nullMark(e.title))
                    .append('\u001f').append(nullMark(e.body))
                    .append('\u001f').append(nullMark(e.targetOccurrenceId)).append('\n');
        }
        // Optional lunch windows are appended only when present: snapshots from servers that do
        // not know lunches (missing field or empty list) keep the exact legacy digest.
        if (!lunches.isEmpty()) {
            List<LunchWindow> ls = new ArrayList<>(lunches);
            Collections.sort(ls, new Comparator<LunchWindow>() {
                @Override
                public int compare(LunchWindow a, LunchWindow b) {
                    int c = Long.compare(a.startAt, b.startAt);
                    return c != 0 ? c : Long.compare(a.endAt, b.endAt);
                }
            });
            for (LunchWindow l : ls) {
                sb.append("l\u001f").append(l.startAt).append('\u001f').append(l.endAt).append('\n');
            }
        }
        return sha256(sb.toString());
    }

    private static String nullMark(String value) {
        return value == null ? "\u0000" : "=" + value;
    }
}
