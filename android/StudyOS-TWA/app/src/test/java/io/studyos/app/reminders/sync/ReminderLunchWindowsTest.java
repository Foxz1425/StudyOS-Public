// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.reminders.sync;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

import java.io.File;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.Map;
import java.util.UUID;

import org.junit.Test;

/**
 * Optional lunchWindows protocol extension: strict parsing, legacy digest compatibility,
 * persistence, account isolation, coverage-aware merging and expiry pruning.
 */
public class ReminderLunchWindowsTest {

    private static final long MIN = 60_000L;
    private static final long HOUR = 3_600_000L;
    private static final long DAY = 86_400_000L;
    /** 2026-12-18 09:00 Asia/Shanghai = 01:00 UTC. */
    private static final long T0 = Iso8601.parseMillis("2026-12-18T01:00:00Z");
    private static final String ACCOUNT = "account:7";
    private static final String LEGACY_PLAN_VERSION = "v1-legacy";
    /** Digest the pre-lunch-windows D4 implementation produced for the fixture below. */
    private static final String LEGACY_DIGEST =
            "39de916270dff379278744d079ff90184a62335602a978adf0dbeca7a32505db";

    // ------------------------------------------------------------------ parsing / digest

    @Test
    public void legacySnapshotWithoutLunchWindowsParsesEmptyAndKeepsLegacyDigest() throws Exception {
        ReminderSnapshot legacy = ReminderSnapshot.parse(legacySnapshot(null));
        assertTrue(legacy.lunches.isEmpty());
        assertEquals(LEGACY_DIGEST, legacy.contentDigest);

        // A new server that sends an empty optional list must be byte-for-byte compatible too.
        ReminderSnapshot explicitEmpty = ReminderSnapshot.parse(legacySnapshot("[]"));
        assertTrue(explicitEmpty.lunches.isEmpty());
        assertEquals(LEGACY_DIGEST, explicitEmpty.contentDigest);
        assertEquals(legacy.contentDigest, explicitEmpty.contentDigest);
    }

    @Test
    public void lunchWindowsAreSortedImmutableAndAffectTheDigestOnlyWhenNonEmpty() throws Exception {
        long morningStart = T0 + 4 * HOUR;
        long morningEnd = morningStart + 45 * MIN;
        long laterStart = T0 + 28 * HOUR;
        long laterEnd = laterStart + 45 * MIN;

        ReminderSnapshot parsed = ReminderSnapshot.parse(
                legacySnapshot(list(lunch(laterStart, laterEnd), lunch(morningStart, morningEnd))));
        assertEquals(2, parsed.lunches.size());
        assertEquals(morningStart, parsed.lunches.get(0).startAt);
        assertEquals(morningEnd, parsed.lunches.get(0).endAt);
        assertEquals(laterStart, parsed.lunches.get(1).startAt);
        assertEquals(laterEnd, parsed.lunches.get(1).endAt);
        assertNotEquals(LEGACY_DIGEST, parsed.contentDigest);

        // Order of the optional list is not part of the content identity.
        ReminderSnapshot ordered = ReminderSnapshot.parse(
                legacySnapshot(list(lunch(morningStart, morningEnd), lunch(laterStart, laterEnd))));
        assertEquals(parsed.contentDigest, ordered.contentDigest);

        // Only the lunch window changes (same account/occurrences/events/planVersion).
        ReminderSnapshot shifted = ReminderSnapshot.parse(
                legacySnapshot(list(lunch(morningStart + 30 * MIN, morningEnd + 30 * MIN),
                        lunch(laterStart, laterEnd))));
        assertNotEquals(parsed.contentDigest, shifted.contentDigest);

        boolean immutable = false;
        try {
            parsed.lunches.clear();
        } catch (UnsupportedOperationException expected) {
            immutable = true;
        }
        assertTrue("snapshot.lunches must be immutable", immutable);

        // Exact coverage boundaries are accepted for a valid window.
        ReminderSnapshot atEnd = ReminderSnapshot.parse(legacySnapshot(
                list(lunch(T0 + 10 * DAY - 45 * MIN, T0 + 10 * DAY))));
        assertEquals(T0 + 10 * DAY, atEnd.lunches.get(0).endAt);
    }

    @Test
    public void malformedLunchWindowsAreRejectedWithSpecificCodes() throws Exception {
        assertInvalid("null", "snapshot_lunch_windows");
        assertInvalid("{}", "snapshot_lunch_windows");
        assertInvalid("[\"x\"]", "lunch_window_type");
        assertInvalid("[{\"endAt\":" + q(Iso8601.formatUtc(T0 + 5 * HOUR)) + "}]", "lunch_window_time");
        assertInvalid("[{\"startAt\":123,\"endAt\":" + q(Iso8601.formatUtc(T0 + 5 * HOUR)) + "}]",
                "lunch_window_time");
        assertInvalid("[" + lunch(T0 + 4 * HOUR, T0 + 4 * HOUR) + "]", "lunch_window_range");
        assertInvalid("[" + lunch(T0 + 4 * HOUR + MIN, T0 + 4 * HOUR) + "]", "lunch_window_range");
        assertInvalid("[" + lunch(T0 + 4 * HOUR, T0 + 8 * HOUR + MIN) + "]", "lunch_window_span");
        assertInvalid("[" + lunch(T0 - MIN, T0 + 45 * MIN) + "]", "lunch_window_outside_coverage");
        assertInvalid("[" + lunch(T0 + 10 * DAY - 30 * MIN, T0 + 10 * DAY + MIN) + "]",
                "lunch_window_outside_coverage");

        StringBuilder tooMany = new StringBuilder("[");
        for (int i = 0; i < ReminderSnapshot.MAX_LUNCH_WINDOWS + 1; i++) {
            if (i > 0) tooMany.append(',');
            tooMany.append(lunch(T0 + 4 * HOUR, T0 + 4 * HOUR + 45 * MIN));
        }
        tooMany.append(']');
        assertInvalid(tooMany.toString(), "snapshot_too_many_lunch_windows");
    }

    // ------------------------------------------------------------------ state persistence

    @Test
    public void stateRoundTripsLunchesDeepCopiesAndReadsLegacyStateFilesAsEmpty() throws Exception {
        ReminderSyncState state = new ReminderSyncState();
        state.accountScope = ACCOUNT;
        state.planVersion = LEGACY_PLAN_VERSION;
        state.lastSnapshotDigest = LEGACY_DIGEST;
        state.generatedAt = T0;
        state.coverageStart = T0;
        state.coverageEnd = T0 + 10 * DAY;
        ReminderSyncState.LunchWindow window = new ReminderSyncState.LunchWindow();
        window.startAt = T0 + 4 * HOUR;
        window.endAt = window.startAt + 45 * MIN;
        state.lunches.add(window);

        String json = MiniJson.stringify(state.toJsonObject());
        Map<String, Object> root = MiniJson.parseObject(json);
        assertTrue(root.containsKey("lunchWindows"));
        ReminderSyncState parsed = ReminderSyncState.fromJsonObject(root);
        assertNotNull(parsed);
        assertEquals(1, parsed.lunches.size());
        assertEquals(window.startAt, parsed.lunches.get(0).startAt);
        assertEquals(window.endAt, parsed.lunches.get(0).endAt);

        ReminderSyncState copy = state.copy();
        assertEquals(1, copy.lunches.size());
        copy.lunches.get(0).startAt = 1L;
        assertEquals(T0 + 4 * HOUR, state.lunches.get(0).startAt);
        copy.lunches.clear();
        assertEquals(1, state.lunches.size());

        // Old state files have no lunchWindows key and parse with an empty list.
        ReminderSyncState noLunch = new ReminderSyncState();
        noLunch.accountScope = ACCOUNT;
        noLunch.coverageEnd = T0 + 10 * DAY;
        Map<String, Object> legacyObject = noLunch.toJsonObject();
        assertFalse(legacyObject.containsKey("lunchWindows"));
        ReminderSyncState legacyParsed = ReminderSyncState.fromJsonObject(
                MiniJson.parseObject(MiniJson.stringify(legacyObject)));
        assertNotNull(legacyParsed);
        assertTrue(legacyParsed.lunches.isEmpty());

        Map<String, Object> bad = state.toJsonObject();
        bad.put("lunchWindows", "not-a-list");
        assertNull(ReminderSyncState.fromJsonObject(bad));
    }

    // ------------------------------------------------------------------ engine lifecycle

    @Test
    public void engineMergesPersistsCopiesAndClearsLunchesAndRejectsVersionConflict() throws Exception {
        File dir = tempDir();
        try {
            ReminderSyncEngine engine = new ReminderSyncEngine(new ReminderStore(dir), new FakePort(), () -> T0);
            long start = T0 + 4 * HOUR;
            long end = start + 45 * MIN;
            String initial = withLunches("v1-lunch-a", T0, T0, T0 + 10 * DAY,
                    list(lunch(start, end)));

            ReminderSyncEngine.SyncResult accepted = engine.acceptSnapshot(initial, T0);
            assertTrue(accepted.accepted);
            assertEquals(ReminderSyncEngine.APPLIED, accepted.outcome);
            assertEquals(1, engine.snapshotState().lunches.size());
            assertEquals(start, engine.snapshotState().lunches.get(0).startAt);
            assertEquals(end, engine.snapshotState().lunches.get(0).endAt);

            String stateText = new String(
                    Files.readAllBytes(new File(dir, ReminderStore.STATE_FILE).toPath()),
                    StandardCharsets.UTF_8);
            assertTrue(stateText.contains("\"lunchWindows\""));

            ReminderSyncEngine restarted =
                    new ReminderSyncEngine(new ReminderStore(dir), new FakePort(), () -> T0);
            assertEquals(1, restarted.snapshotState().lunches.size());
            assertEquals(start, restarted.snapshotState().lunches.get(0).startAt);
            assertEquals(end, restarted.snapshotState().lunches.get(0).endAt);

            ReminderSyncState returned = engine.snapshotState();
            returned.lunches.get(0).startAt = 0L;
            returned.lunches.clear();
            assertEquals(1, engine.snapshotState().lunches.size());
            assertEquals(start, engine.snapshotState().lunches.get(0).startAt);

            // Same planVersion but different lunch content is a digest conflict: rejected and
            // the previously accepted windows stay untouched.
            long otherStart = T0 + 5 * HOUR;
            long otherEnd = otherStart + 45 * MIN;
            String conflicting = withLunches("v1-lunch-a", T0, T0, T0 + 10 * DAY,
                    list(lunch(otherStart, otherEnd)));
            ReminderSyncEngine.SyncResult conflict = engine.acceptSnapshot(conflicting, T0);
            assertFalse(conflict.accepted);
            assertEquals(ReminderSyncEngine.REJECTED_VERSION_CONFLICT, conflict.outcome);
            assertEquals(start, engine.snapshotState().lunches.get(0).startAt);

            // A new planVersion (as the server computes for changed lunches) is accepted.
            String changed = withLunches("v1-lunch-b", T0, T0, T0 + 10 * DAY,
                    list(lunch(otherStart, otherEnd)));
            ReminderSyncEngine.SyncResult changedResult = engine.acceptSnapshot(changed, T0);
            assertTrue(changedResult.accepted);
            assertEquals(1, engine.snapshotState().lunches.size());
            assertEquals(otherStart, engine.snapshotState().lunches.get(0).startAt);

            // A malformed lunch payload leaves the plan unchanged.
            String invalid = withLunches("v1-invalid", T0, T0, T0 + 10 * DAY,
                    list(lunch(otherStart, otherStart)));
            ReminderSyncEngine.SyncResult rejected = engine.acceptSnapshot(invalid, T0);
            assertFalse(rejected.accepted);
            assertEquals(ReminderSyncEngine.REJECTED_INVALID, rejected.outcome);
            assertEquals("lunch_window_range", rejected.reason);
            assertEquals(otherStart, engine.snapshotState().lunches.get(0).startAt);

            ReminderSyncEngine.ClearResult cleared = engine.clearAccount(T0);
            assertTrue(cleared.persisted);
            assertTrue(engine.snapshotState().lunches.isEmpty());
            ReminderSyncEngine reloaded =
                    new ReminderSyncEngine(new ReminderStore(dir), new FakePort(), () -> T0);
            assertTrue(reloaded.snapshotState().lunches.isEmpty());
        } finally {
            deleteRecursively(dir);
        }
    }

    @Test
    public void engineRespectsCoverageOnMergePrunesEndedWindowsAndIsolatesAccounts() throws Exception {
        File dir = tempDir();
        try {
            ReminderSyncEngine engine = new ReminderSyncEngine(new ReminderStore(dir), new FakePort(), () -> T0);
            long firstStart = T0 + 4 * HOUR;
            long firstEnd = firstStart + 45 * MIN;
            long insideStart = T0 + 2 * DAY;
            long insideEnd = insideStart + 45 * MIN;
            long farStart = T0 + 8 * DAY;
            long farEnd = farStart + 45 * MIN;

            String wide = withLunches("v1-wide", T0, T0, T0 + 10 * DAY,
                    list(lunch(farStart, farEnd), lunch(firstStart, firstEnd), lunch(insideStart, insideEnd)));
            assertTrue(engine.acceptSnapshot(wide, T0).accepted);
            assertEquals(3, engine.snapshotState().lunches.size());
            assertEquals(firstStart, engine.snapshotState().lunches.get(0).startAt);
            assertEquals(insideStart, engine.snapshotState().lunches.get(1).startAt);
            assertEquals(farStart, engine.snapshotState().lunches.get(2).startAt);

            // The newer snapshot covers [T0+1h, T0+5d): it lists the first lunch, omits the
            // inside-coverage lunch (authoritatively removed), and says nothing about the far
            // lunch beyond coverage, which remains valid until its own end.
            String narrow = withLunches("v1-narrow", T0 + HOUR, T0 + HOUR, T0 + 5 * DAY,
                    list(lunch(firstStart, firstEnd)));
            ReminderSyncEngine.SyncResult narrowResult = engine.acceptSnapshot(narrow, T0 + 2 * HOUR);
            assertTrue(narrowResult.accepted);
            assertEquals(2, engine.snapshotState().lunches.size());
            assertEquals(firstStart, engine.snapshotState().lunches.get(0).startAt);
            assertEquals(farStart, engine.snapshotState().lunches.get(1).startAt);

            // endAt is exclusive: at endAt <= now the window is gone, the far one stays.
            ReminderSyncEngine.ReconcileResult firstReconcile = engine.reconcile(firstEnd, false);
            assertTrue(firstReconcile.persisted);
            assertEquals(1, engine.snapshotState().lunches.size());
            assertEquals(farStart, engine.snapshotState().lunches.get(0).startAt);
            engine.reconcile(farEnd, false);
            assertTrue(engine.snapshotState().lunches.isEmpty());

            // Account switch keeps only the new account's windows...
            String account8 = snapshot("account:8", "v1-acc8", T0, T0, T0 + 10 * DAY,
                    occurrences(), events(), list(lunch(firstStart, firstEnd)));
            ReminderSyncEngine.SyncResult switched = engine.acceptSnapshot(account8, T0);
            assertEquals(ReminderSyncEngine.ACCOUNT_SWITCH, switched.outcome);
            assertEquals("account:8", engine.snapshotState().accountScope);
            assertEquals(1, engine.snapshotState().lunches.size());
            assertEquals(firstStart, engine.snapshotState().lunches.get(0).startAt);

            // ...and switching to an account without lunches drops the old account's windows.
            String account9 = snapshot("account:9", "v1-acc9", T0, T0, T0 + 10 * DAY,
                    occurrences(), events(), "[]");
            ReminderSyncEngine.SyncResult switchedAgain = engine.acceptSnapshot(account9, T0);
            assertEquals(ReminderSyncEngine.ACCOUNT_SWITCH, switchedAgain.outcome);
            assertEquals("account:9", engine.snapshotState().accountScope);
            assertTrue(engine.snapshotState().lunches.isEmpty());
        } finally {
            deleteRecursively(dir);
        }
    }

    // ------------------------------------------------------------------ fixtures / helpers

    private static final class FakePort implements ReminderRegistrationPort {
        @Override
        public RegistrationReport apply(List<PlanOperation> operations, long nowMillis) {
            RegistrationReport report = new RegistrationReport();
            for (PlanOperation op : operations) {
                report.add(op.eventKey, PlanOperation.REMOVE.equals(op.kind)
                        ? RegistrationResult.CANCELLED : RegistrationResult.REGISTERED, "ok");
            }
            return report;
        }
    }

    private static void assertInvalid(String lunchWindowsJson, String expectedCode) {
        try {
            ReminderSnapshot.parse(legacySnapshot(lunchWindowsJson));
            fail("expected invalid snapshot: " + expectedCode);
        } catch (ReminderSnapshot.InvalidSnapshotException e) {
            assertEquals(expectedCode, e.code);
        }
    }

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

    private static String lunch(long start, long end) {
        return "{\"startAt\":" + q(Iso8601.formatUtc(start))
                + ",\"endAt\":" + q(Iso8601.formatUtc(end)) + "}";
    }

    private static String list(String... items) {
        StringBuilder sb = new StringBuilder("[");
        for (int i = 0; i < items.length; i++) {
            if (i > 0) sb.append(',');
            sb.append(items[i]);
        }
        sb.append(']');
        return sb.toString();
    }

    private static List<String> occurrences() {
        return Collections.singletonList(
                occ("session:101", T0 + HOUR, T0 + HOUR + 50 * MIN, "数学", "函数", "先看例题"));
    }

    private static List<String> events() {
        return Collections.singletonList(
                ev("session:101", "start", T0 + HOUR, "", "数学", "上课"));
    }

    /**
     * Builds a snapshot with the fixed fixture content. A null lunchWindowsJson omits the field
     * entirely (old server); any other value is inserted verbatim as the JSON value.
     */
    private static String snapshot(String account, String version, long generatedAt, long covStart,
                                   long covEnd, List<String> occurrences, List<String> events,
                                   String lunchWindowsJson) {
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
        sb.append(']');
        if (lunchWindowsJson != null) {
            sb.append(",\"lunchWindows\":").append(lunchWindowsJson);
        }
        sb.append('}');
        return sb.toString();
    }

    private static String withLunches(String version, long generatedAt, long covStart, long covEnd,
                                     String lunchWindowsJson) {
        return snapshot(ACCOUNT, version, generatedAt, covStart, covEnd,
                occurrences(), events(), lunchWindowsJson);
    }

    private static String legacySnapshot(String lunchWindowsJson) {
        return withLunches(LEGACY_PLAN_VERSION, T0, T0, T0 + 10 * DAY, lunchWindowsJson);
    }

    private static File tempDir() {
        File d = new File(System.getProperty("java.io.tmpdir"),
                "d4-lunch-tests-" + UUID.randomUUID().toString().replace("-", ""));
        if (!d.mkdirs()) throw new IllegalStateException("cannot create " + d);
        return d;
    }

    private static void deleteRecursively(File f) {
        if (f == null || !f.exists()) return;
        File[] children = f.listFiles();
        if (children != null) for (File c : children) deleteRecursively(c);
        //noinspection ResultOfMethodCallIgnored
        f.delete();
    }
}
