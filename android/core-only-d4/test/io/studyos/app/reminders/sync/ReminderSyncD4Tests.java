// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.reminders.sync;

import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.TimeZone;
import java.util.UUID;

/**
 * Self-contained D4 test suite (no JUnit dependency, runs on a plain JDK and in CI):
 *   javac ... && java ...ReminderSyncD4Tests
 * Covers diffing, atomic persistence/recovery, stale/conflicting/duplicate/invalid packets,
 * partial coverage, account switch, logout, permission recovery, restart and exhaustion.
 */
public final class ReminderSyncD4Tests {

    private static final long MIN = 60_000L;
    private static final long HOUR = 3_600_000L;
    private static final long DAY = 86_400_000L;
    /** 2026-12-18 09:00 Asia/Shanghai = 01:00 UTC. */
    private static final long T0 = Iso8601.parseMillis("2026-12-18T01:00:00Z");
    private static final String ACCOUNT = "account:7";

    private static int passed = 0;

    public static void main(String[] args) throws Exception {
        List<File> dirs = new ArrayList<>();
        try {
            passed++;
            jsonAndTimeCodec();
            passed++;
            validationRejectsBadSnapshots();
            passed++;
            applyThenDuplicateDoesNotReregister(dirs);
            passed++;
            rescheduleCancelsOldEvents(dirs);
            passed++;
            cancelledClassRemovesEvents(dirs);
            passed++;
            versionBumpWithoutIdentityChangeDoesNotReRegister(dirs);
            passed++;
            changedCopyUsesUpdateNotAdd(dirs);
            passed++;
            staleRegressionAndConflictAreRejected(dirs);
            passed++;
            partialCoverageKeepsOldPlanBeyondNewCoverage(dirs);
            passed++;
            invalidResponseDoesNotClearPlan(dirs);
            passed++;
            accountSwitchClearsOldAccount(dirs);
            passed++;
            logoutClearsAndRetriesCancellation(dirs);
            passed++;
            restartRecoveryAndCorruptionFallback(dirs);
            passed++;
            coverageExhaustionIsExplicit(dirs);
            passed++;
            permissionFailureThenRecovery(dirs);
            passed++;
            portFailureLeavesPendingAndSyncFailureKeepsPlan(dirs);
            passed++;
            timezoneChangeDoesNotChangeInstants(dirs);
            System.out.println("D4 JAVA TESTS PASSED: " + passed + " test groups");
        } finally {
            for (File d : dirs) deleteRecursively(d);
        }
    }

    // ------------------------------------------------------------------ fixtures

    private static String q(String s) {
        return MiniJson.stringify(s);
    }

    private static String occ(String id, long start, long end, String subject, String topic, String action) {
        return "{\"occurrenceId\":" + q(id) + ",\"startAt\":" + q(Iso8601.formatUtc(start))
                + ",\"endAt\":" + q(Iso8601.formatUtc(end)) + ",\"subject\":" + q(subject)
                + ",\"teacher\":null,\"topic\":" + (topic == null ? "null" : q(topic))
                + ",\"actionText\":" + (action == null ? "null" : q(action)) + "}";
    }

    private static String ev(String occId, String type, long trigger, String version, String title, String body) {
        return "{\"occurrenceId\":" + q(occId) + ",\"eventType\":" + q(type) + ",\"triggerAt\":"
                + q(Iso8601.formatUtc(trigger)) + ",\"version\":" + q(version) + ",\"title\":"
                + (title == null ? "null" : q(title)) + ",\"body\":" + (body == null ? "null" : q(body))
                + ",\"targetOccurrenceId\":" + q(occId) + "}";
    }

    private static String snapshot(String account, String version, long generatedAt, long covStart, long covEnd,
                                   List<String> occurrences, List<String> events) {
        StringBuilder sb = new StringBuilder();
        sb.append("{\"schema\":1,\"accountScope\":").append(q(account))
                .append(",\"planVersion\":").append(q(version))
                .append(",\"generatedAt\":").append(q(Iso8601.formatUtc(generatedAt)))
                .append(",\"coverageStart\":").append(q(Iso8601.formatUtc(covStart)))
                .append(",\"coverageEnd\":").append(q(Iso8601.formatUtc(covEnd)))
                .append(",\"occurrences\":[");
        for (int i = 0; i < occurrences.size(); i++) {
            if (i > 0) sb.append(',');
            sb.append(occurrences.get(i));
        }
        sb.append("],\"events\":[");
        for (int i = 0; i < events.size(); i++) {
            if (i > 0) sb.append(',');
            sb.append(events.get(i));
        }
        sb.append("]}");
        return sb.toString();
    }

    private static List<String> occurrences(long mathStart) {
        List<String> o = new ArrayList<>();
        o.add(occ("session:101", mathStart, mathStart + 50 * MIN, "数学", "函数综合", "先看例题 1-3"));
        o.add(occ("session:102", T0 + 115 * MIN, T0 + 150 * MIN, "英语", "阅读理解", null));
        o.add(occ("session:103", T0 + 10 * DAY, T0 + 10 * DAY + 90 * MIN, "物理", "牛顿定律", "重做错题"));
        return o;
    }

    private static List<String> events(long mathStart) {
        List<String> e = new ArrayList<>();
        e.add(ev("session:101", "start", mathStart, "", "数学 10:00-10:50", "先看例题 1-3"));
        e.add(ev("session:101", "end", mathStart + 50 * MIN, "", "数学下课", "10:50 休息"));
        e.add(ev("session:102", "start", T0 + 115 * MIN, "", "英语 10:55-11:30", "阅读理解"));
        e.add(ev("session:102", "end", T0 + 150 * MIN, "", "英语下课", "11:30 休息"));
        e.add(ev("session:103", "start", T0 + 10 * DAY, "", "物理 19:00-20:30", "重做错题"));
        e.add(ev("session:103", "end", T0 + 10 * DAY + 90 * MIN, "", "物理下课", "20:30 休息"));
        return e;
    }

    private static String base(long generatedAt, long covStart, long covEnd) {
        return snapshot(ACCOUNT, "v1-base", generatedAt, covStart, covEnd, occurrences(T0 + HOUR), events(T0 + HOUR));
    }

    private static File tempDir() {
        File d = new File(System.getProperty("java.io.tmpdir"),
                "d4-reminder-tests-" + UUID.randomUUID().toString().replace("-", ""));
        if (!d.mkdirs()) throw new IllegalStateException("cannot create " + d);
        return d;
    }

    private static ReminderStore store(File dir) {
        return new ReminderStore(dir);
    }

    private static final class FakePort implements ReminderRegistrationPort {
        final List<PlanOperation> calls = new ArrayList<>();
        boolean failRegistrations;
        boolean failCancels;
        boolean throwOnApply;

        @Override
        public RegistrationReport apply(List<PlanOperation> operations, long nowMillis) {
            calls.addAll(operations);
            if (throwOnApply) throw new IllegalStateException("port unavailable");
            RegistrationReport report = new RegistrationReport();
            for (PlanOperation op : operations) {
                if (PlanOperation.REMOVE.equals(op.kind)) {
                    if (failCancels) report.add(op.eventKey, RegistrationResult.FAILED, "cancel_failed");
                    else report.add(op.eventKey, RegistrationResult.CANCELLED, null);
                } else if (failRegistrations) {
                    report.add(op.eventKey, RegistrationResult.FAILED, "permission_denied");
                } else {
                    report.add(op.eventKey, RegistrationResult.REGISTERED, null);
                }
            }
            return report;
        }

        int count(String kind) {
            int n = 0;
            for (PlanOperation op : calls) if (kind.equals(op.kind)) n++;
            return n;
        }

        Set<String> keys(String kind) {
            Set<String> s = new HashSet<>();
            for (PlanOperation op : calls) if (kind.equals(op.kind)) s.add(op.eventKey);
            return s;
        }

        void reset() {
            calls.clear();
        }
    }

    private static void check(boolean condition, String message) {
        if (!condition) throw new AssertionError(message);
    }

    private static void eq(Object expected, Object actual, String message) {
        if (expected == null ? actual != null : !expected.equals(actual)) {
            throw new AssertionError(message + ": expected <" + expected + "> but was <" + actual + ">");
        }
    }

    @SafeVarargs
    private static <T> Set<String> set(T... values) {
        Set<String> s = new HashSet<>();
        for (T v : values) s.add(String.valueOf(v));
        return s;
    }

    // ------------------------------------------------------------------ tests

    private static void jsonAndTimeCodec() throws Exception {
        String iso = "2026-12-18T10:20:00+08:00";
        eq(1797L * 0L + Iso8601.parseMillis("2026-12-18T02:20:00Z"), Iso8601.parseMillis(iso), "offset instant");
        eq(Iso8601.parseMillis("2026-12-18T02:20:00.250Z"),
                Iso8601.parseMillis("2026-12-18T10:20:00.25+08:00"), "fraction instant");
        eq("2026-12-18T02:20:00Z", Iso8601.formatUtc(Iso8601.parseMillis(iso)), "format utc");
        eq("2024-02-29T23:59:59.001Z", Iso8601.formatUtc(Iso8601.parseMillis("2024-02-29T23:59:59.001Z")), "leap day");
        expectBadTime("2026-12-18T10:20:00");
        expectBadTime("2026-12-18 10:20:00+08:00");
        expectBadTime("2026-02-30T10:00:00Z");
        expectBadTime("2026-12-18T10:20:60Z");
        expectBadTime("2026-12-18T10:20:00+25:00");

        Map<String, Object> parsed = MiniJson.parseObject("{\"a\":\"中\\n\\\"x\",\"n\":1,\"ok\":true,\"arr\":[null,2.5]}");
        eq("中\n\"x", parsed.get("a"), "json string");
        eq(1L, parsed.get("n"), "json integer");
        eq(Boolean.TRUE, parsed.get("ok"), "json boolean");
        check(parsed.get("arr") instanceof List, "json array");
        check(MiniJson.parse(MiniJson.stringify(parsed)) instanceof Map, "json roundtrip");
        try {
            MiniJson.parse("{bad");
            throw new AssertionError("malformed json accepted");
        } catch (MiniJson.JsonException expected) {
            // ok
        }
        try {
            MiniJson.parseObject("{\"a\":1,\"a\":2}");
            throw new AssertionError("duplicate key accepted");
        } catch (MiniJson.JsonException expected) {
            // ok
        }
    }

    private static void expectBadTime(String text) {
        try {
            Iso8601.parseMillis(text);
            throw new AssertionError("expected invalid time: " + text);
        } catch (IllegalArgumentException expected) {
            // ok
        }
    }

    private static void validationRejectsBadSnapshots() {
        String good = base(T0, T0, T0 + 14 * DAY);
        try {
            ReminderSnapshot parsed = ReminderSnapshot.parse(good);
            eq(ACCOUNT, parsed.accountScope, "account");
            eq(3, parsed.occurrences.size(), "occ count");
            eq(6, parsed.events.size(), "event count");
            eq("session:101", parsed.occurrences.get(0).occurrenceId, "first occ");
            eq(50 * MIN, parsed.occurrences.get(0).endAt - parsed.occurrences.get(0).startAt, "occ duration");
            eq(null, parsed.occurrences.get(1).actionText, "null action keeps unknown");
        } catch (ReminderSnapshot.InvalidSnapshotException e) {
            throw new AssertionError("valid snapshot rejected: " + e.code, e);
        }

        String[] bad = {
                good.replace("\"schema\":1", "\"schema\":2"),
                good.replace("\"accountScope\":\"account:7\"", "\"accountScope\":\"bad account!\""),
                good.replace("\"planVersion\":\"v1-base\"", "\"planVersion\":\"\""),
                good.replace("\"generatedAt\":\"2026-12-18T01:00:00Z\"", "\"generatedAt\":\"2026-12-18T09:00:00\""),
                good.replace("\"occurrenceId\":\"session:102\"", "\"occurrenceId\":\"session:101\""),
                good.replace("\"occurrenceId\":\"session:103\",\"eventType\":\"start\"", "\"occurrenceId\":\"session:999\",\"eventType\":\"start\""),
                good.replace("\"triggerAt\":\"2026-12-18T02:00:00Z\"", "\"triggerAt\":\"2026-12-18T02:00:00Z\",\"triggerAt\":\"2026-12-18T02:00:00Z\""),
        };
        for (int i = 0; i < bad.length; i++) {
            expectInvalid(bad[i], "bad snapshot #" + i);
        }
        StringBuilder huge = new StringBuilder(good);
        while (huge.length() <= ReminderSnapshot.MAX_JSON_CHARS) huge.append(' ');
        expectInvalid(huge.toString(), "oversize snapshot");
        expectInvalid("{\"schema\":1,\"accountScope\":\"account:7\"", "truncated json");
        expectInvalid("", "empty json");
    }

    private static void expectInvalid(String json, String what) {
        try {
            ReminderSnapshot.parse(json);
            throw new AssertionError("expected InvalidSnapshotException for " + what);
        } catch (ReminderSnapshot.InvalidSnapshotException expected) {
            // ok
        }
    }

    private static void applyThenDuplicateDoesNotReregister(List<File> dirs) {
        File dir = tempDir();
        dirs.add(dir);
        FakePort port = new FakePort();
        ReminderSyncEngine engine = new ReminderSyncEngine(store(dir), port, () -> T0);
        ReminderSyncEngine.SyncResult first = engine.acceptSnapshot(base(T0, T0, T0 + 14 * DAY), T0);
        eq(ReminderSyncEngine.APPLIED, first.outcome, "first outcome");
        eq(6, first.added, "first added");
        eq(6, first.registered, "first registered");
        eq(0, first.pending, "first pending");
        eq(0, first.failed, "first failed");
        eq(0, first.removed, "first removed");
        eq(6, port.count(PlanOperation.ADD), "port ADD count");
        check(dir.toPath().resolve("state.json").toFile().isFile(), "state.json exists");
        check(dir.toPath().resolve("state.json.bak").toFile().isFile(), "state.json.bak exists");
        ReminderSyncEngine.Status status = engine.getStatus(T0);
        eq(ACCOUNT, status.accountScope, "account scope");
        eq(6, status.registered, "status registered");
        eq(6, status.eventCount, "status event count");
        eq(3, status.occurrenceCount, "status occurrence count");
        eq(T0 + 14 * DAY, status.coverageEnd, "coverage end");
        eq(T0 + 14 * DAY, status.validUntil, "valid until");
        check(!status.coverageExpired, "not exhausted");

        port.reset();
        long t1 = T0 + 5 * MIN;
        String duplicate = base(t1, t1, t1 + 14 * DAY);
        ReminderSyncEngine.SyncResult dup = engine.acceptSnapshot(duplicate, t1);
        eq(ReminderSyncEngine.APPLIED, dup.outcome, "duplicate outcome");
        eq(0, dup.added, "duplicate added");
        eq(0, dup.updated, "duplicate updated");
        eq(0, dup.removed, "duplicate removed");
        eq(6, dup.unchanged, "duplicate unchanged");
        eq(6, dup.registered, "duplicate registered");
        eq(0, port.calls.size(), "duplicate must not touch registrations");
        eq(t1 + 14 * DAY, engine.getStatus(t1).coverageEnd, "duplicate extends coverage");
    }

    private static void rescheduleCancelsOldEvents(List<File> dirs) {
        File dir = tempDir();
        dirs.add(dir);
        FakePort port = new FakePort();
        ReminderSyncEngine engine = new ReminderSyncEngine(store(dir), port, () -> T0);
        engine.acceptSnapshot(base(T0, T0, T0 + 14 * DAY), T0);
        port.reset();

        long t1 = T0 + 10 * MIN;
        long newMath = T0 + 3 * HOUR;
        List<String> ev2 = new ArrayList<>();
        ev2.add(ev("session:101", "start", newMath, "v2-move", "数学 12:00-12:50", "先看例题 1-3"));
        ev2.add(ev("session:101", "end", newMath + 50 * MIN, "v2-move", "数学下课", "12:50 休息"));
        ev2.add(ev("session:102", "start", T0 + 115 * MIN, "v2-move", "英语 10:55-11:30", "阅读理解"));
        ev2.add(ev("session:102", "end", T0 + 150 * MIN, "v2-move", "英语下课", "11:30 休息"));
        ev2.add(ev("session:103", "start", T0 + 10 * DAY, "v2-move", "物理 19:00-20:30", "重做错题"));
        ev2.add(ev("session:103", "end", T0 + 10 * DAY + 90 * MIN, "v2-move", "物理下课", "20:30 休息"));
        String v2 = snapshot(ACCOUNT, "v2-move", t1, t1, t1 + 14 * DAY, occurrences(newMath), ev2);

        ReminderSyncEngine.SyncResult moved = engine.acceptSnapshot(v2, t1);
        eq(ReminderSyncEngine.APPLIED, moved.outcome, "move outcome");
        eq(2, moved.removed, "old math events removed");
        eq(2, moved.added, "new math events added");
        eq(4, moved.unchanged, "english+physics unchanged");
        eq(6, moved.registered, "all registered");
        eq(2, port.count(PlanOperation.REMOVE), "port REMOVE count");
        eq(2, port.count(PlanOperation.ADD), "port ADD count");
        eq(0, port.count(PlanOperation.UPDATE), "no UPDATE on move");

        String oldStartKey = ReminderSnapshot.eventIdentity(ACCOUNT, "session:101", "start", T0 + HOUR);
        String newStartKey = ReminderSnapshot.eventIdentity(ACCOUNT, "session:101", "start", newMath);
        check(!engine.isEventValid(ACCOUNT, oldStartKey, T0 + HOUR).valid, "old event invalid after move");
        eq("unknown_event", engine.isEventValid(ACCOUNT, oldStartKey, T0 + HOUR).reason, "old event reason");
        check(engine.isEventValid(ACCOUNT, newStartKey, newMath).valid, "new event valid at its trigger");
        eq(port.keys(PlanOperation.REMOVE), set(oldStartKey,
                ReminderSnapshot.eventIdentity(ACCOUNT, "session:101", "end", T0 + HOUR + 50 * MIN)), "removed keys");
        eq(newMath, engine.snapshotState().findOccurrence("session:101").startAt, "occurrence moved");
    }

    private static void cancelledClassRemovesEvents(List<File> dirs) {
        File dir = tempDir();
        dirs.add(dir);
        FakePort port = new FakePort();
        ReminderSyncEngine engine = new ReminderSyncEngine(store(dir), port, () -> T0);
        engine.acceptSnapshot(base(T0, T0, T0 + 14 * DAY), T0);
        port.reset();

        long t1 = T0 + 10 * MIN;
        long math = T0 + HOUR;
        List<String> occ3 = new ArrayList<>(occurrences(math));
        occ3.remove(1); // English removed
        List<String> ev3 = new ArrayList<>();
        ev3.add(ev("session:101", "start", math, "v2-cancel", "数学 12:00-12:50", "先看例题 1-3"));
        ev3.add(ev("session:101", "end", math + 50 * MIN, "v2-cancel", "数学下课", "12:50 休息"));
        ev3.add(ev("session:103", "start", T0 + 10 * DAY, "v2-cancel", "物理 19:00-20:30", "重做错题"));
        ev3.add(ev("session:103", "end", T0 + 10 * DAY + 90 * MIN, "v2-cancel", "物理下课", "20:30 休息"));
        String v2 = snapshot(ACCOUNT, "v2-cancel", t1, t1, t1 + 14 * DAY, occ3, ev3);

        ReminderSyncEngine.SyncResult gone = engine.acceptSnapshot(v2, t1);
        eq(ReminderSyncEngine.APPLIED, gone.outcome, "cancel outcome");
        eq(2, gone.removed, "english events removed");
        eq(0, gone.added, "nothing added");
        eq(4, gone.registered, "four remain registered");
        eq(2, engine.getStatus(t1).occurrenceCount, "occurrence count");
        eq(4, engine.getStatus(t1).eventCount, "event count");
        String englishKey = ReminderSnapshot.eventIdentity(ACCOUNT, "session:102", "start", T0 + 115 * MIN);
        eq("unknown_event", engine.isEventValid(ACCOUNT, englishKey, T0 + 115 * MIN).reason, "english invalid");
        eq(2, port.count(PlanOperation.REMOVE), "port got REMOVE for cancelled class");
    }

    private static void versionBumpWithoutIdentityChangeDoesNotReRegister(List<File> dirs) {
        File dir = tempDir();
        dirs.add(dir);
        FakePort port = new FakePort();
        ReminderSyncEngine engine = new ReminderSyncEngine(store(dir), port, () -> T0);
        engine.acceptSnapshot(base(T0, T0, T0 + 14 * DAY), T0);
        port.reset();

        long t1 = T0 + 10 * MIN;
        List<String> occ = occurrences(T0 + HOUR);
        occ.set(0, occ("session:101", T0 + HOUR, T0 + HOUR + 50 * MIN, "数学", "函数综合·改", "先看例题 1-3"));
        String v2 = snapshot(ACCOUNT, "v2-metadata", t1, t1, t1 + 14 * DAY, occ, events(T0 + HOUR));

        ReminderSyncEngine.SyncResult res = engine.acceptSnapshot(v2, t1);
        eq(ReminderSyncEngine.APPLIED, res.outcome, "version bump outcome");
        eq(0, res.added, "no ADD on version change");
        eq(0, res.updated, "unchanged copy -> no UPDATE");
        eq(0, res.removed, "no REMOVE");
        eq(6, res.registered, "all still registered");
        eq(0, port.calls.size(), "version-only change must not touch registrations");
        eq("v2-metadata", engine.snapshotState().planVersion, "version updated");
        eq("函数综合·改", engine.snapshotState().findOccurrence("session:101").topic, "occurrence copy updated");
        for (ReminderSyncState.StoredEvent e : engine.snapshotState().events) {
            eq("v2-metadata", e.version, "event version follows snapshot");
        }
        String key = ReminderSnapshot.eventIdentity(ACCOUNT, "session:101", "start", T0 + HOUR);
        check(engine.isEventValid(ACCOUNT, key, T0 + HOUR).valid, "same event still valid");
    }

    private static void changedCopyUsesUpdateNotAdd(List<File> dirs) {
        File dir = tempDir();
        dirs.add(dir);
        FakePort port = new FakePort();
        ReminderSyncEngine engine = new ReminderSyncEngine(store(dir), port, () -> T0);
        engine.acceptSnapshot(base(T0, T0, T0 + 14 * DAY), T0);
        port.reset();

        long t1 = T0 + 10 * MIN;
        List<String> ev = events(T0 + HOUR);
        ev.set(0, ev("session:101", "start", T0 + HOUR, "v2-copy", "数学 10:00-10:50（新提醒）", "先看例题 1-3，再看 4-5"));
        String v2 = snapshot(ACCOUNT, "v2-copy", t1, t1, t1 + 14 * DAY, occurrences(T0 + HOUR), ev);

        ReminderSyncEngine.SyncResult res = engine.acceptSnapshot(v2, t1);
        eq(0, res.added, "copy change must not ADD");
        eq(1, res.updated, "one metadata UPDATE");
        eq(0, res.removed, "no REMOVE");
        eq(6, res.registered, "still registered");
        eq(1, port.count(PlanOperation.UPDATE), "port got one UPDATE");
        eq(0, port.count(PlanOperation.ADD), "port got no ADD");
        String key = ReminderSnapshot.eventIdentity(ACCOUNT, "session:101", "start", T0 + HOUR);
        eq(key, port.calls.get(0).eventKey, "same stable identity in UPDATE");
        eq("数学 10:00-10:50（新提醒）", engine.snapshotState().findEvent(key).title, "new copy stored");
        check(engine.isEventValid(ACCOUNT, key, T0 + HOUR).valid, "event still valid");
    }

    private static void staleRegressionAndConflictAreRejected(List<File> dirs) {
        File dir = tempDir();
        dirs.add(dir);
        FakePort port = new FakePort();
        ReminderSyncEngine engine = new ReminderSyncEngine(store(dir), port, () -> T0);
        engine.acceptSnapshot(base(T0, T0, T0 + 14 * DAY), T0);
        long t10 = T0 + 10 * MIN;
        // moved plan, version v2
        long math = T0 + 3 * HOUR;
        String v2 = snapshot(ACCOUNT, "v2-move", t10, t10, t10 + 14 * DAY, occurrences(math),
                events(math)); // events helper uses fixed english/physics, math events at `math`
        ReminderSyncEngine.SyncResult applied = engine.acceptSnapshot(v2, t10);
        check(applied.accepted, "v2 accepted");

        // 1) older generatedAt arrives late
        String before = base(T0 + 5 * MIN, T0 + 5 * MIN, T0 + 5 * MIN + 14 * DAY);
        ReminderSyncEngine.SyncResult stale = engine.acceptSnapshot(before, t10 + MIN);
        eq(ReminderSyncEngine.REJECTED_STALE, stale.outcome, "stale outcome");
        eq(false, stale.accepted, "stale not accepted");
        eq("v2-move", engine.getStatus(t10 + MIN).planVersion, "version unchanged after stale");
        eq("stale_response", engine.getStatus(t10 + MIN).lastFailure, "stale reason recorded");
        eq(6, engine.getStatus(t10 + MIN).registered, "registrations unchanged by stale");

        // 2) numeric plan version regression with a NEWER generatedAt is refused
        long t20 = T0 + 20 * MIN;
        String numeric7 = snapshot(ACCOUNT, "7", t20, t20, t20 + 14 * DAY, occurrences(T0 + HOUR), events(T0 + HOUR));
        ReminderSyncEngine.SyncResult v7 = engine.acceptSnapshot(numeric7, t20);
        check(v7.accepted, "numeric v7 accepted: " + v7.outcome + "/" + v7.reason);
        long t30 = T0 + 30 * MIN;
        String numeric6 = snapshot(ACCOUNT, "6", t30, t30, t30 + 14 * DAY,
                occurrences(T0 + 2 * HOUR), events(T0 + 2 * HOUR));
        ReminderSyncEngine.SyncResult regress = engine.acceptSnapshot(numeric6, t30);
        eq(ReminderSyncEngine.REJECTED_VERSION_REGRESSION, regress.outcome, "regression outcome");
        eq("7", engine.getStatus(t30).planVersion, "regressed version not applied");
        eq("version_regression", engine.getStatus(t30).lastFailure, "regression reason recorded");

        // 3) same version, different content is a conflict, not applied
        long t40 = T0 + 40 * MIN;
        List<String> occChanged = occurrences(T0 + HOUR);
        occChanged.set(0, occ("session:101", T0 + HOUR, T0 + HOUR + 50 * MIN, "数学", "冲突内容", "先看例题 1-3"));
        String conflict = snapshot(ACCOUNT, "7", t40, t40, t40 + 14 * DAY, occChanged, events(T0 + HOUR));
        ReminderSyncEngine.SyncResult conflictRes = engine.acceptSnapshot(conflict, t40);
        eq(ReminderSyncEngine.REJECTED_VERSION_CONFLICT, conflictRes.outcome, "conflict outcome");
        eq("7", engine.getStatus(t40).planVersion, "conflict not applied");
        check(!engine.snapshotState().findOccurrence("session:101").topic.equals("冲突内容"), "conflict content not stored");
        eq("version_conflict", engine.getStatus(t40).lastFailure, "conflict reason recorded");
        eq(t20, engine.getStatus(t40).lastSuccessAt, "last success unchanged by rejections");

        // 4) replaying an old packet after a cancellation cannot resurrect events
        long t50 = T0 + 50 * MIN;
        List<String> occNoEnglish = new ArrayList<>(occurrences(T0 + HOUR));
        occNoEnglish.remove(1);
        List<String> evNoEnglish = new ArrayList<>();
        for (int i = 0; i < events(T0 + HOUR).size(); i++) if (i != 2 && i != 3) evNoEnglish.add(events(T0 + HOUR).get(i));
        String cancelled = snapshot(ACCOUNT, "8", t50, t50, t50 + 14 * DAY, occNoEnglish, evNoEnglish);
        ReminderSyncEngine.SyncResult c8 = engine.acceptSnapshot(cancelled, t50);
        check(c8.accepted, "v8 cancellation accepted: " + c8.outcome + "/" + c8.reason);
        eq(4, engine.getStatus(t50).eventCount, "english events gone");
        ReminderSyncEngine.SyncResult replay = engine.acceptSnapshot(v2, t50 + MIN);
        eq(ReminderSyncEngine.REJECTED_STALE, replay.outcome, "old packet replay rejected");
        eq(4, engine.getStatus(t50 + MIN).eventCount, "replay did not resurrect");
        String englishKey = ReminderSnapshot.eventIdentity(ACCOUNT, "session:102", "start", T0 + 115 * MIN);
        eq("unknown_event", engine.isEventValid(ACCOUNT, englishKey, T0 + 115 * MIN).reason,
                "english event stays removed");
    }

    private static void partialCoverageKeepsOldPlanBeyondNewCoverage(List<File> dirs) {
        File dir = tempDir();
        dirs.add(dir);
        FakePort port = new FakePort();
        ReminderSyncEngine engine = new ReminderSyncEngine(store(dir), port, () -> T0);
        engine.acceptSnapshot(base(T0, T0, T0 + 14 * DAY), T0);
        port.reset();

        long t1 = T0 + 5 * MIN;
        List<String> occPartial = new ArrayList<>();
        occPartial.add(occ("session:101", T0 + HOUR, T0 + HOUR + 50 * MIN, "数学", "函数综合", "先看例题 1-3"));
        occPartial.add(occ("session:102", T0 + 115 * MIN, T0 + 150 * MIN, "英语", "阅读理解", null));
        List<String> evPartial = new ArrayList<>();
        evPartial.add(ev("session:101", "start", T0 + HOUR, "v2-partial", "数学 10:00-10:50", "先看例题 1-3"));
        evPartial.add(ev("session:101", "end", T0 + HOUR + 50 * MIN, "v2-partial", "数学下课", "10:50 休息"));
        evPartial.add(ev("session:102", "start", T0 + 115 * MIN, "v2-partial", "英语 10:55-11:30", "阅读理解"));
        evPartial.add(ev("session:102", "end", T0 + 150 * MIN, "v2-partial", "英语下课", "11:30 休息"));
        String partial = snapshot(ACCOUNT, "v2-partial", t1, t1, t1 + 3 * DAY, occPartial, evPartial);

        ReminderSyncEngine.SyncResult res = engine.acceptSnapshot(partial, t1);
        eq(ReminderSyncEngine.APPLIED, res.outcome, "partial outcome");
        check(res.coverageShrank, "coverageShrank flag");
        eq(0, res.removed, "partial must not remove classes beyond coverage");
        eq(0, res.added, "no adds");
        eq(0, res.updated, "no updates");
        eq(6, res.registered, "all six stay registered");
        eq(3, engine.getStatus(t1).occurrenceCount, "physics kept provisionally");
        eq(6, engine.getStatus(t1).eventCount, "physics events kept provisionally");
        eq(t1 + 3 * DAY, engine.getStatus(t1).coverageEnd, "confirmed coverage shrank");
        eq(T0 + 14 * DAY, engine.getStatus(t1).validUntil, "validity still reaches old coverage end");
        eq(0, port.calls.size(), "no registration churn on partial");
        String physicsKey = ReminderSnapshot.eventIdentity(ACCOUNT, "session:103", "start", T0 + 10 * DAY);
        check(engine.isEventValid(ACCOUNT, physicsKey, T0 + 10 * DAY).valid,
                "provisional physics reminder remains valid at its trigger");

        // A later full snapshot is authoritative again: the moved physics cancels old alarms.
        long t2 = T0 + 10 * MIN;
        long newPhysics = T0 + 10 * DAY + HOUR;
        List<String> occFull = new ArrayList<>();
        occFull.add(occ("session:101", T0 + HOUR, T0 + HOUR + 50 * MIN, "数学", "函数综合", "先看例题 1-3"));
        occFull.add(occ("session:102", T0 + 115 * MIN, T0 + 150 * MIN, "英语", "阅读理解", null));
        occFull.add(occ("session:103", newPhysics, newPhysics + 90 * MIN, "物理", "牛顿定律", "重做错题"));
        List<String> evFull = new ArrayList<>();
        evFull.add(ev("session:101", "start", T0 + HOUR, "v3-full", "数学 10:00-10:50", "先看例题 1-3"));
        evFull.add(ev("session:101", "end", T0 + HOUR + 50 * MIN, "v3-full", "数学下课", "10:50 休息"));
        evFull.add(ev("session:102", "start", T0 + 115 * MIN, "v3-full", "英语 10:55-11:30", "阅读理解"));
        evFull.add(ev("session:102", "end", T0 + 150 * MIN, "v3-full", "英语下课", "11:30 休息"));
        evFull.add(ev("session:103", "start", newPhysics, "v3-full", "物理 20:00-21:30", "重做错题"));
        evFull.add(ev("session:103", "end", newPhysics + 90 * MIN, "v3-full", "物理下课", "21:30 休息"));
        String full = snapshot(ACCOUNT, "v3-full", t2, t2, t2 + 14 * DAY, occFull, evFull);
        ReminderSyncEngine.SyncResult fullRes = engine.acceptSnapshot(full, t2);
        eq(ReminderSyncEngine.APPLIED, fullRes.outcome, "full outcome");
        eq(2, fullRes.removed, "old physics alarms cancelled");
        eq(2, fullRes.added, "new physics alarms added");
        eq(0, fullRes.updated, "math/english unchanged");
        eq(false, fullRes.coverageShrank, "coverage restored");
        eq(t2 + 14 * DAY, engine.getStatus(t2).coverageEnd, "coverage end restored");
        check(!engine.isEventValid(ACCOUNT, physicsKey, T0 + 10 * DAY).valid, "old physics key invalid");
    }

    private static void invalidResponseDoesNotClearPlan(List<File> dirs) {
        File dir = tempDir();
        dirs.add(dir);
        FakePort port = new FakePort();
        ReminderSyncEngine engine = new ReminderSyncEngine(store(dir), port, () -> T0);
        engine.acceptSnapshot(base(T0, T0, T0 + 14 * DAY), T0);
        port.reset();
        long t1 = T0 + 5 * MIN;

        String[] bad = {
                "{",
                "{\"schema\":1}",
                base(t1, t1, t1 + 14 * DAY).replace("\"schema\":1", "\"schema\":99"),
                base(t1, t1, t1 + 14 * DAY).replace("session:101", "bad id!"),
                base(t1, t1, t1 + 14 * DAY).replace("\"teacher\":null", "\"teacher\":12"),
        };
        for (int i = 0; i < bad.length; i++) {
            ReminderSyncEngine.SyncResult res = engine.acceptSnapshot(bad[i], t1 + i * 1000);
            eq(ReminderSyncEngine.REJECTED_INVALID, res.outcome, "invalid outcome #" + i);
            eq(false, res.accepted, "invalid not accepted #" + i);
            eq(6, res.registered, "existing registrations untouched #" + i);
        }
        ReminderSyncEngine.Status status = engine.getStatus(t1 + 10_000);
        eq("v1-base", status.planVersion, "plan kept");
        eq(6, status.eventCount, "events kept");
        eq(6, status.registered, "registrations kept");
        eq(T0, status.lastSuccessAt, "last success unchanged");
        check(status.lastAttemptAt > T0, "attempt time advanced");
        check(status.lastFailure != null && !status.lastFailure.isEmpty(), "failure reason set");
        eq(0, port.calls.size(), "invalid snapshots never reach D3");
    }

    private static void accountSwitchClearsOldAccount(List<File> dirs) {
        File dir = tempDir();
        dirs.add(dir);
        FakePort port = new FakePort();
        ReminderSyncEngine engine = new ReminderSyncEngine(store(dir), port, () -> T0);
        engine.acceptSnapshot(base(T0, T0, T0 + 14 * DAY), T0);
        port.reset();
        String oldKey = ReminderSnapshot.eventIdentity(ACCOUNT, "session:101", "start", T0 + HOUR);

        long t1 = T0 + 10 * MIN;
        List<String> occB = new ArrayList<>();
        occB.add(occ("session:201", T0 + 2 * HOUR, T0 + 2 * HOUR + 40 * MIN, "语文", "文言文", "背诵第一段"));
        List<String> evB = new ArrayList<>();
        evB.add(ev("session:201", "start", T0 + 2 * HOUR, "v1-b", "语文 11:00-11:40", "背诵第一段"));
        String snapB = snapshot("account:8", "v1-b", t1, t1, t1 + 14 * DAY, occB, evB);

        ReminderSyncEngine.SyncResult res = engine.acceptSnapshot(snapB, t1);
        eq(ReminderSyncEngine.ACCOUNT_SWITCH, res.outcome, "switch outcome");
        eq(6, res.removed, "old account events cancelled");
        eq(1, res.added, "new account event added");
        eq(1, res.registered, "new account registered");
        eq("account:8", engine.getStatus(t1).accountScope, "new account active");
        eq(1, engine.getStatus(t1).eventCount, "old events gone");
        eq(6, port.count(PlanOperation.REMOVE), "six REMOVE for old account");
        eq(1, port.count(PlanOperation.ADD), "one ADD for new account");
        eq("account_mismatch", engine.isEventValid(ACCOUNT, oldKey, T0 + HOUR).reason,
                "old account key refused for old scope");
        String newKey = ReminderSnapshot.eventIdentity("account:8", "session:201", "start", T0 + 2 * HOUR);
        check(engine.isEventValid("account:8", newKey, T0 + 2 * HOUR).valid, "new account event valid");
        eq("account_mismatch", engine.isEventValid(ACCOUNT, newKey, T0 + 2 * HOUR).reason,
                "new key refused for old scope");
    }

    private static void logoutClearsAndRetriesCancellation(List<File> dirs) {
        File dir = tempDir();
        dirs.add(dir);
        FakePort port = new FakePort();
        ReminderSyncEngine engine = new ReminderSyncEngine(store(dir), port, () -> T0);
        engine.acceptSnapshot(base(T0, T0, T0 + 14 * DAY), T0);
        port.reset();
        long t1 = T0 + 15 * MIN;
        ReminderSyncEngine.ClearResult cleared = engine.clearAccount(t1);
        eq(6, cleared.removed, "clear removed");
        eq(6, cleared.cancelled, "clear cancelled");
        eq(0, cleared.pendingRemovals, "clear confirmed");
        eq("", engine.getStatus(t1).accountScope, "account cleared");
        eq(0, engine.getStatus(t1).eventCount, "events cleared");
        eq(6, port.count(PlanOperation.REMOVE), "six REMOVE on logout");
        String oldKey = ReminderSnapshot.eventIdentity(ACCOUNT, "session:101", "start", T0 + HOUR);
        eq("no_plan", engine.isEventValid(ACCOUNT, oldKey, T0 + 2 * HOUR).reason, "no plan after logout");
        port.reset();
        ReminderSyncEngine.ClearResult again = engine.clearAccount(t1 + MIN);
        eq(0, again.removed, "second clear is noop");
        eq(0, again.cancelled, "second clear cancelled");
        eq(0, port.calls.size(), "second clear does not call D3");

        // cancellation failure -> pending, retried by reconcile and next clear
        File dir2 = tempDir();
        dirs.add(dir2);
        FakePort port2 = new FakePort();
        ReminderSyncEngine engine2 = new ReminderSyncEngine(store(dir2), port2, () -> T0);
        engine2.acceptSnapshot(base(T0, T0, T0 + 14 * DAY), T0);
        port2.reset();
        port2.failCancels = true;
        ReminderSyncEngine.ClearResult pending = engine2.clearAccount(T0 + MIN);
        eq(6, pending.removed, "pending: removed");
        eq(0, pending.cancelled, "pending: not confirmed");
        eq(6, pending.pendingRemovals, "pending removals tracked");
        port2.reset();
        port2.failCancels = false;
        ReminderSyncEngine.ReconcileResult rec = engine2.reconcile(T0 + 2 * MIN, false);
        eq(0, rec.pendingRemovals, "reconcile confirms pending removals");
        eq(6, port2.count(PlanOperation.REMOVE), "pending removals retried");
        eq(0, engine2.getStatus(T0 + 2 * MIN).eventCount, "still emptied");
    }

    private static void restartRecoveryAndCorruptionFallback(List<File> dirs) throws Exception {
        File dir = tempDir();
        dirs.add(dir);
        FakePort port = new FakePort();
        ReminderSyncEngine engine = new ReminderSyncEngine(store(dir), port, () -> T0);
        engine.acceptSnapshot(base(T0, T0, T0 + 14 * DAY), T0);

        // "app restart / update": a brand new engine reads the persisted state.
        FakePort port2 = new FakePort();
        ReminderSyncEngine restarted = new ReminderSyncEngine(store(dir), port2, () -> T0 + 20 * MIN);
        eq("v1-base", restarted.getStatus(T0).planVersion, "plan survived restart");
        eq(6, restarted.getStatus(T0).registered, "registration states survived restart");
        eq(3, restarted.getStatus(T0).occurrenceCount, "occurrences survived restart");
        check(restarted.isEventValid(ACCOUNT,
                ReminderSnapshot.eventIdentity(ACCOUNT, "session:101", "start", T0 + HOUR), T0 + HOUR).valid,
                "event valid after restart");
        ReminderSyncEngine.ReconcileResult rec = restarted.reconcile(T0 + 20 * MIN, true);
        eq(6, rec.reRegistered, "all future events re-registered");
        eq(6, rec.registered, "status registered after reconcile");
        eq(6, port2.count(PlanOperation.UPDATE), "reconcile issues idempotent UPDATE");
        eq(0, port2.count(PlanOperation.ADD), "reconcile never re-ADDs");
        check(!restarted.recoveredFromBackup(), "clean load not flagged as recovered");

        // Corrupt main file: the last-good backup is used and the main file re-materialised.
        File main = new File(dir, ReminderStore.STATE_FILE);
        try (FileOutputStream out = new FileOutputStream(main, false)) {
            out.write("{\"schema\":1,\"accountScope\":\"account:7\",\"occ".getBytes(StandardCharsets.UTF_8));
        }
        FakePort port3 = new FakePort();
        ReminderSyncEngine recovered = new ReminderSyncEngine(store(dir), port3, () -> T0);
        check(recovered.recoveredFromBackup(), "recovered from backup flag");
        check(recovered.corruptFileFound(), "corrupt file flag");
        eq("v1-base", recovered.getStatus(T0).planVersion, "backup restored plan");
        eq(6, recovered.getStatus(T0).eventCount, "backup restored events");
        check(new File(dir, "state.json.corrupt").isFile(), "corrupt file quarantined");
        ReminderStore.LoadResult afterRestore = store(dir).load();
        check(!afterRestore.recoveredFromBackup, "main file re-materialised from backup");

        // A leftover temp file from an interrupted write is ignored.
        try (FileOutputStream out = new FileOutputStream(new File(dir, ReminderStore.TEMP_FILE), false)) {
            out.write("partial".getBytes(StandardCharsets.UTF_8));
        }
        ReminderSyncEngine afterTmp = new ReminderSyncEngine(store(dir), new FakePort(), () -> T0);
        eq("v1-base", afterTmp.getStatus(T0).planVersion, "tmp leftover ignored");

        // Missing main + valid backup is recovered too.
        main.delete();
        ReminderStore.LoadResult restored = store(dir).load();
        check(restored.recoveredFromBackup, "missing main recovered from backup");
        eq("v1-base", restored.state.planVersion, "restored from backup content");
    }

    private static void coverageExhaustionIsExplicit(List<File> dirs) {
        File dir = tempDir();
        dirs.add(dir);
        FakePort port = new FakePort();
        ReminderSyncEngine engine = new ReminderSyncEngine(store(dir), port, () -> T0);
        long covEnd = T0 + 14 * DAY;
        engine.acceptSnapshot(base(T0, T0, covEnd), T0);
        String key = ReminderSnapshot.eventIdentity(ACCOUNT, "session:101", "start", T0 + HOUR);
        long t = covEnd - 1;
        check(engine.isEventValid(ACCOUNT, key, T0 + HOUR).valid, "valid before coverage ends");
        eq("coverage_expired", engine.isEventValid(ACCOUNT, key, covEnd).reason, "invalid at coverage end");
        ReminderSyncEngine.Status expiredStatus = engine.getStatus(covEnd);
        check(expiredStatus.coverageExpired, "status coverageExpired");
        eq(0, expiredStatus.futureEventCount, "no future events remain");
        check(!engine.getStatus(T0 + HOUR).coverageExpired, "not expired early");
        port.reset();
        ReminderSyncEngine.ReconcileResult rec = engine.reconcile(covEnd, false);
        eq(6, rec.expired, "all six expired");
        eq(6, rec.removed, "all six removed");
        eq(0, rec.registered, "none registered after expiry");
        eq(0, engine.getStatus(covEnd).eventCount, "no events after expiry reconcile");
        eq(0, engine.getStatus(covEnd).pendingRemovals, "past events need no pending cancel");
        eq(0, port.count(PlanOperation.REMOVE), "no cancel for already-past triggers");

        // An event whose trigger lies beyond the coverage end must never be valid.
        File dir2 = tempDir();
        dirs.add(dir2);
        FakePort port2 = new FakePort();
        ReminderSyncEngine engine2 = new ReminderSyncEngine(store(dir2), port2, () -> T0);
        List<String> evLate = events(T0 + HOUR);
        evLate.add(ev("session:103", "late", covEnd + 30 * MIN, "v1-late", "越界提醒", "不应响"));
        String lateSnap = snapshot(ACCOUNT, "v1-late", T0, T0, covEnd, occurrences(T0 + HOUR), evLate);
        ReminderSyncEngine.SyncResult lateRes = engine2.acceptSnapshot(lateSnap, T0);
        check(lateRes.accepted, "late event snapshot accepted for test: " + lateRes.reason);
        String lateKey = ReminderSnapshot.eventIdentity(ACCOUNT, "session:103", "late", covEnd + 30 * MIN);
        eq("coverage_expired", engine2.isEventValid(ACCOUNT, lateKey, covEnd + 31 * MIN).reason,
                "event beyond coverage end invalid at trigger");
        port2.reset();
        ReminderSyncEngine.ReconcileResult rec2 = engine2.reconcile(covEnd, false);
        eq(7, rec2.expired, "all seven events expired with coverage (six past + one future)");
        eq(1, port2.count(PlanOperation.REMOVE), "future expired event is cancelled in D3");
        eq("unknown_event", engine2.isEventValid(ACCOUNT, lateKey, covEnd + 31 * MIN).reason,
                "late event removed by reconcile");
    }

    private static void permissionFailureThenRecovery(List<File> dirs) {
        File dir = tempDir();
        dirs.add(dir);
        FakePort port = new FakePort();
        port.failRegistrations = true;
        ReminderSyncEngine engine = new ReminderSyncEngine(store(dir), port, () -> T0);
        ReminderSyncEngine.SyncResult res = engine.acceptSnapshot(base(T0, T0, T0 + 14 * DAY), T0);
        eq(6, res.added, "added despite permission failure");
        eq(0, res.registered, "nothing registered without permission");
        eq(6, res.failed, "six failed");
        eq(0, res.pending, "failed events are not counted as pending");
        eq(6, engine.getStatus(T0).eventCount, "plan still stored");
        eq(6, engine.getStatus(T0).failed, "status failed count");
        String key = ReminderSnapshot.eventIdentity(ACCOUNT, "session:101", "start", T0 + HOUR);
        check(engine.isEventValid(ACCOUNT, key, T0 + HOUR).valid, "plan validity independent of permission");
        port.failRegistrations = false;
        port.reset();
        ReminderSyncEngine.ReconcileResult rec = engine.reconcile(T0 + MIN, false);
        eq(6, rec.reRegistered, "all six re-registered after permission recovery");
        eq(6, rec.registered, "status registered");
        eq(0, rec.failed, "no failures left");
        eq(6, port.count(PlanOperation.UPDATE), "UPDATE used for retry");
    }

    private static void portFailureLeavesPendingAndSyncFailureKeepsPlan(List<File> dirs) {
        File dir = tempDir();
        dirs.add(dir);
        FakePort port = new FakePort();
        port.throwOnApply = true;
        ReminderSyncEngine engine = new ReminderSyncEngine(store(dir), port, () -> T0);
        ReminderSyncEngine.SyncResult res = engine.acceptSnapshot(base(T0, T0, T0 + 14 * DAY), T0);
        eq(ReminderSyncEngine.APPLIED, res.outcome, "plan applied even if D3 unavailable");
        eq(true, res.persisted, "plan persisted");
        eq(6, res.added, "six added");
        eq(0, res.registered, "none registered on port exception");
        eq(6, res.pending, "six pending");
        eq(0, res.failed, "exception is pending, not false failure");
        long t1 = T0 + 5 * MIN;
        engine.recordSyncFailure(t1, "network");
        ReminderSyncEngine.Status status = engine.getStatus(t1);
        eq("network", status.lastFailure, "network failure recorded");
        eq(T0, status.lastSuccessAt, "last success preserved");
        eq(6, status.eventCount, "plan intact after offline failure");
        eq(6, status.pending, "pending still visible offline");
        String key = ReminderSnapshot.eventIdentity(ACCOUNT, "session:101", "start", T0 + HOUR);
        check(engine.isEventValid(ACCOUNT, key, T0 + HOUR).valid, "offline plan still valid");
        port.throwOnApply = false;
        port.reset();
        engine.recordSyncFailure(t1 + MIN, "bad reason with spaces");
        eq("unknown", engine.getStatus(t1 + MIN).lastFailure, "unsafe reason sanitised");
        ReminderSyncEngine.ReconcileResult rec = engine.reconcile(t1 + 2 * MIN, false);
        eq(6, rec.reRegistered, "pending re-registered when D3 returns");
        eq(6, rec.registered, "registered after reconcile");
    }

    private static void timezoneChangeDoesNotChangeInstants(List<File> dirs) {
        File dir = tempDir();
        dirs.add(dir);
        FakePort port = new FakePort();
        ReminderSyncEngine engine = new ReminderSyncEngine(store(dir), port, () -> T0);
        engine.acceptSnapshot(base(T0, T0, T0 + 14 * DAY), T0);
        String key = ReminderSnapshot.eventIdentity(ACCOUNT, "session:101", "start", T0 + HOUR);
        TimeZone original = TimeZone.getDefault();
        try {
            TimeZone.setDefault(TimeZone.getTimeZone("America/New_York"));
            check(engine.isEventValid(ACCOUNT, key, T0 + HOUR).valid, "valid after timezone change");
            eq(T0 + 14 * DAY, engine.getStatus(T0).coverageEnd, "coverage unchanged by timezone");
            ReminderSyncEngine.SyncResult dup = engine.acceptSnapshot(
                    snapshot(ACCOUNT, "v1-base", T0, T0, T0 + 14 * DAY, occurrences(T0 + HOUR), events(T0 + HOUR)),
                    T0);
            eq(0, dup.added, "no re-registration on timezone change");
        } finally {
            TimeZone.setDefault(original);
        }
    }

    private static void deleteRecursively(File f) {
        if (f == null || !f.exists()) return;
        File[] children = f.listFiles();
        if (children != null) for (File c : children) deleteRecursively(c);
        //noinspection ResultOfMethodCallIgnored
        f.delete();
    }
}
