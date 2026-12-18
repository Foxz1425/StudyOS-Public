// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.reminders.sync;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * Mutable on-disk state of the single active account. Everything here is derived from validated
 * snapshot data and registration reports - the file stores absolute epoch milliseconds and
 * plain text only (never a token, cookie, session id, note or completion/timer data).
 */
public final class ReminderSyncState {

    public static final int SCHEMA = 1;

    public String accountScope = "";
    public String planVersion = "";
    /** Content digest of the last accepted snapshot (NOT of the merged store). */
    public String lastSnapshotDigest = "";
    public long generatedAt;
    public long syncedAt;
    public long coverageStart;
    public long coverageEnd;
    public List<StoredOccurrence> occurrences = new ArrayList<>();
    public List<StoredEvent> events = new ArrayList<>();
    /** Actual protected lunch windows in absolute epoch ms, independent of any display zone. */
    public List<LunchWindow> lunches = new ArrayList<>();
    public List<String> pendingRemovals = new ArrayList<>();
    public long lastAttemptAt;
    public long lastSuccessAt;
    public String lastFailure;
    public int lastAdded;
    public int lastUpdated;
    public int lastRemoved;

    public static final class StoredOccurrence {
        public String occurrenceId;
        public long startAt;
        public long endAt;
        public String subject;
        public String teacher;
        public String topic;
        public String actionText;
        public String version;
        public long coveredUntil;
    }

    public static final class StoredEvent {
        public String identity;
        public String occurrenceId;
        public String eventType;
        public long triggerAt;
        public String version;
        public String title;
        public String body;
        public String targetOccurrenceId;
        public long coveredUntil;
        /** pending | registered | failed */
        public String registrationState = "pending";
        public String registrationDetail;
    }

    public static final class LunchWindow {
        public long startAt;
        public long endAt;
    }

    public ReminderSyncState copy() {
        ReminderSyncState c = new ReminderSyncState();
        c.accountScope = accountScope;
        c.planVersion = planVersion;
        c.lastSnapshotDigest = lastSnapshotDigest;
        c.generatedAt = generatedAt;
        c.syncedAt = syncedAt;
        c.coverageStart = coverageStart;
        c.coverageEnd = coverageEnd;
        c.pendingRemovals = new ArrayList<>(pendingRemovals);
        for (LunchWindow l : lunches) {
            LunchWindow n = new LunchWindow();
            n.startAt = l.startAt; n.endAt = l.endAt;
            c.lunches.add(n);
        }
        c.lastAttemptAt = lastAttemptAt;
        c.lastSuccessAt = lastSuccessAt;
        c.lastFailure = lastFailure;
        c.lastAdded = lastAdded;
        c.lastUpdated = lastUpdated;
        c.lastRemoved = lastRemoved;
        for (StoredOccurrence o : occurrences) {
            StoredOccurrence n = new StoredOccurrence();
            n.occurrenceId = o.occurrenceId; n.startAt = o.startAt; n.endAt = o.endAt;
            n.subject = o.subject; n.teacher = o.teacher; n.topic = o.topic; n.actionText = o.actionText;
            n.version = o.version; n.coveredUntil = o.coveredUntil;
            c.occurrences.add(n);
        }
        for (StoredEvent e : events) {
            StoredEvent n = new StoredEvent();
            n.identity = e.identity; n.occurrenceId = e.occurrenceId; n.eventType = e.eventType;
            n.triggerAt = e.triggerAt; n.version = e.version; n.title = e.title; n.body = e.body;
            n.targetOccurrenceId = e.targetOccurrenceId; n.coveredUntil = e.coveredUntil;
            n.registrationState = e.registrationState; n.registrationDetail = e.registrationDetail;
            c.events.add(n);
        }
        return c;
    }

    public StoredEvent findEvent(String identity) {
        for (StoredEvent e : events) if (e.identity.equals(identity)) return e;
        return null;
    }

    public StoredOccurrence findOccurrence(String occurrenceId) {
        for (StoredOccurrence o : occurrences) if (o.occurrenceId.equals(occurrenceId)) return o;
        return null;
    }

    public Map<String, Object> toJsonObject() {
        Map<String, Object> m = new LinkedHashMap<>();
        m.put("schema", (long) SCHEMA);
        m.put("accountScope", accountScope);
        m.put("planVersion", planVersion);
        m.put("lastSnapshotDigest", lastSnapshotDigest);
        m.put("generatedAt", generatedAt);
        m.put("syncedAt", syncedAt);
        m.put("coverageStart", coverageStart);
        m.put("coverageEnd", coverageEnd);
        m.put("lastAttemptAt", lastAttemptAt);
        m.put("lastSuccessAt", lastSuccessAt);
        m.put("lastFailure", lastFailure);
        m.put("lastAdded", (long) lastAdded);
        m.put("lastUpdated", (long) lastUpdated);
        m.put("lastRemoved", (long) lastRemoved);
        List<Object> os = new ArrayList<>();
        for (StoredOccurrence o : occurrences) {
            Map<String, Object> om = new LinkedHashMap<>();
            om.put("occurrenceId", o.occurrenceId);
            om.put("startAt", o.startAt);
            om.put("endAt", o.endAt);
            om.put("subject", o.subject);
            om.put("teacher", o.teacher);
            om.put("topic", o.topic);
            om.put("actionText", o.actionText);
            om.put("version", o.version);
            om.put("coveredUntil", o.coveredUntil);
            os.add(om);
        }
        m.put("occurrences", os);
        List<Object> es = new ArrayList<>();
        for (StoredEvent e : events) {
            Map<String, Object> em = new LinkedHashMap<>();
            em.put("identity", e.identity);
            em.put("occurrenceId", e.occurrenceId);
            em.put("eventType", e.eventType);
            em.put("triggerAt", e.triggerAt);
            em.put("version", e.version);
            em.put("title", e.title);
            em.put("body", e.body);
            em.put("targetOccurrenceId", e.targetOccurrenceId);
            em.put("coveredUntil", e.coveredUntil);
            em.put("registrationState", e.registrationState);
            em.put("registrationDetail", e.registrationDetail);
            es.add(em);
        }
        m.put("events", es);
        if (!lunches.isEmpty()) {
            List<Object> ls = new ArrayList<>();
            for (LunchWindow l : lunches) {
                Map<String, Object> lm = new LinkedHashMap<>();
                lm.put("startAt", l.startAt);
                lm.put("endAt", l.endAt);
                ls.add(lm);
            }
            m.put("lunchWindows", ls);
        }
        m.put("pendingRemovals", new ArrayList<Object>(pendingRemovals));
        return m;
    }

    public static ReminderSyncState fromJsonObject(Map<String, Object> m) {
        Object schema = m.get("schema");
        if (!(schema instanceof Long) || ((Long) schema).longValue() != SCHEMA) return null;
        try {
            ReminderSyncState s = new ReminderSyncState();
            s.accountScope = str(m.get("accountScope"), "");
            s.planVersion = str(m.get("planVersion"), "");
            s.lastSnapshotDigest = str(m.get("lastSnapshotDigest"), "");
            s.generatedAt = num(m.get("generatedAt"));
            s.syncedAt = num(m.get("syncedAt"));
            s.coverageStart = num(m.get("coverageStart"));
            s.coverageEnd = num(m.get("coverageEnd"));
            s.lastAttemptAt = num(m.get("lastAttemptAt"));
            s.lastSuccessAt = num(m.get("lastSuccessAt"));
            s.lastFailure = m.get("lastFailure") == null ? null : str(m.get("lastFailure"), null);
            s.lastAdded = (int) num(m.get("lastAdded"));
            s.lastUpdated = (int) num(m.get("lastUpdated"));
            s.lastRemoved = (int) num(m.get("lastRemoved"));
            for (Object o : list(m.get("occurrences"))) {
                @SuppressWarnings("unchecked") Map<String, Object> om = (Map<String, Object>) o;
                StoredOccurrence so = new StoredOccurrence();
                so.occurrenceId = str(om.get("occurrenceId"), null);
                so.startAt = num(om.get("startAt"));
                so.endAt = num(om.get("endAt"));
                so.subject = str(om.get("subject"), null);
                so.teacher = om.get("teacher") == null ? null : str(om.get("teacher"), null);
                so.topic = om.get("topic") == null ? null : str(om.get("topic"), null);
                so.actionText = om.get("actionText") == null ? null : str(om.get("actionText"), null);
                so.version = str(om.get("version"), "");
                so.coveredUntil = num(om.get("coveredUntil"));
                if (so.occurrenceId == null || so.subject == null) return null;
                s.occurrences.add(so);
            }
            for (Object e : list(m.get("events"))) {
                @SuppressWarnings("unchecked") Map<String, Object> em = (Map<String, Object>) e;
                StoredEvent se = new StoredEvent();
                se.identity = str(em.get("identity"), null);
                se.occurrenceId = str(em.get("occurrenceId"), null);
                se.eventType = str(em.get("eventType"), null);
                se.triggerAt = num(em.get("triggerAt"));
                se.version = str(em.get("version"), "");
                se.title = em.get("title") == null ? null : str(em.get("title"), null);
                se.body = em.get("body") == null ? null : str(em.get("body"), null);
                se.targetOccurrenceId = str(em.get("targetOccurrenceId"), null);
                se.coveredUntil = num(em.get("coveredUntil"));
                se.registrationState = str(em.get("registrationState"), "pending");
                se.registrationDetail = em.get("registrationDetail") == null ? null : str(em.get("registrationDetail"), null);
                if (se.identity == null || se.occurrenceId == null || se.eventType == null) return null;
                s.events.add(se);
            }
            if (m.containsKey("lunchWindows")) {
                for (Object l : list(m.get("lunchWindows"))) {
                    if (!(l instanceof Map)) return null;
                    @SuppressWarnings("unchecked") Map<String, Object> lm = (Map<String, Object>) l;
                    LunchWindow lw = new LunchWindow();
                    lw.startAt = num(lm.get("startAt"));
                    lw.endAt = num(lm.get("endAt"));
                    if (lw.endAt <= lw.startAt) return null;
                    s.lunches.add(lw);
                }
            }
            for (Object p : list(m.get("pendingRemovals"))) {
                if (!(p instanceof String)) return null;
                s.pendingRemovals.add((String) p);
            }
            return s;
        } catch (RuntimeException e) {
            return null;
        }
    }

    private static String str(Object v, String fallback) {
        if (v == null) return fallback;
        if (!(v instanceof String)) throw new IllegalArgumentException("state_type");
        return (String) v;
    }

    private static long num(Object v) {
        if (!(v instanceof Long)) throw new IllegalArgumentException("state_type");
        return (Long) v;
    }

    @SuppressWarnings("unchecked")
    private static List<Object> list(Object v) {
        if (v == null) return new ArrayList<>();
        if (!(v instanceof List)) throw new IllegalArgumentException("state_type");
        return (List<Object>) v;
    }
}
