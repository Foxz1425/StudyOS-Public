// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertTrue;

import android.app.Instrumentation;
import android.content.Context;
import android.os.ParcelFileDescriptor;

import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;

import org.json.JSONArray;
import org.json.JSONObject;
import org.junit.After;
import org.junit.Before;
import org.junit.Test;
import org.junit.runner.RunWith;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.Locale;
import java.util.TimeZone;

import io.studyos.app.bells.PlanTruthProvider;
import io.studyos.app.bells.ReminderPlan;
import io.studyos.app.bells.ReminderRuntime;
import io.studyos.app.reminders.sync.ReminderStore;
import io.studyos.app.reminders.sync.ReminderSyncEngine;
import io.studyos.app.reminders.sync.ReminderSyncState;

/**
 * Real Android AlarmManager acceptance for a timetable edit: the second snapshot carries the
 * SAME session id at a moved time with different task/topic copy. D4's diff must drive the real
 * D3 registration port to remove every old alarm and register the new plan. No fake port,
 * fake AlarmManager, WebView or account token is involved.
 */
@RunWith(AndroidJUnit4.class)
public class ReminderRescheduleInstrumentedTest {
    private Context app;
    private File dir;

    @Before
    public void setUp() {
        Instrumentation instrumentation = InstrumentationRegistry.getInstrumentation();
        app = instrumentation.getTargetContext();
        ReminderRuntime.resetForTests(app);
        dir = new File(app.getCacheDir(), "d7-reschedule-" + System.nanoTime());
    }

    @After
    public void tearDown() {
        ReminderRuntime.resetForTests(app);
        deleteRecursively(dir);
    }

    @Test
    public void movedLessonCancelsEveryOldAlarmAndRegistersNewPlanWithNewCopy() throws Exception {
        long now = (System.currentTimeMillis() / 1000L) * 1000L;
        long min = 60_000L;
        long oldStart = now + 120 * min;
        long oldEnd = oldStart + 50 * min;
        long newStart = oldStart + 7 * min;
        long newEnd = oldEnd + 7 * min;
        long coverageEnd = now + 14L * 24L * 60L * min;

        final ReminderSyncEngine[] holder = new ReminderSyncEngine[1];
        D3ReminderRegistrationPort port = new D3ReminderRegistrationPort(app,
                new D3ReminderRegistrationPort.StateSource() {
                    @Override
                    public ReminderSyncState snapshotState() {
                        return holder[0].snapshotState();
                    }
                });
        ReminderSyncEngine engine = new ReminderSyncEngine(
                new ReminderStore(dir), port, System::currentTimeMillis);
        holder[0] = engine;
        ReminderRuntime.install(app, new PlanTruthProvider() {
            @Override
            public ReminderPlan currentPlan() {
                return ReminderPlanMapper.toD3Plan(holder[0].snapshotState());
            }
        }, null);

        String before = snapshotJson(now, coverageEnd, oldStart, oldEnd, "v-reschedule-before",
                "session:9301", "化学平衡：三段式建模", "先画三段式表格列出起始、变化、平衡量；再检查量纲。");
        ReminderSyncEngine.SyncResult first = engine.acceptSnapshot(before, now);
        assertTrue(first.accepted);
        assertEquals(ReminderSyncEngine.APPLIED, first.outcome);
        assertEquals(4, first.added);
        assertEquals(4, first.registered);
        assertEquals(0, first.failed);

        JSONObject statusBefore = ReminderRuntime.getStatus(app);
        assertEquals(4, statusBefore.getInt("pendingCount"));
        JSONArray pendingBefore = statusBefore.getJSONArray("pending");
        for (int i = 0; i < pendingBefore.length(); i++) {
            JSONObject item = pendingBefore.getJSONObject(i);
            assertEquals("9301", item.getString("sessionId"));
            assertEquals("化学", item.getString("subject"));
            assertEquals("化学平衡：三段式建模", item.getString("topic"));
            assertTrue(item.getString("title").contains("化学"));
            assertTrue(item.getString("body").contains("10:00") || item.getString("body").length() > 0);
        }
        String alarmDumpBefore = shell("dumpsys alarm");
        assertTrue("old start alarm not registered", alarmDumpBefore.contains(String.valueOf(oldStart)));
        assertTrue("old wrap-up alarm not registered", alarmDumpBefore.contains(String.valueOf(oldEnd - 5 * min)));
        assertTrue("old end alarm not registered", alarmDumpBefore.contains(String.valueOf(oldEnd)));

        long receivedAfter = now + 1_000L;
        String after = snapshotJson(now, coverageEnd, newStart, newEnd, "v-reschedule-after",
                "session:9301", "化学平衡：平衡常数专项复盘", "先重算平衡常数并说明三段式每一步；再独立完成变式。");
        ReminderSyncEngine.SyncResult second = engine.acceptSnapshot(after, receivedAfter);
        assertTrue(second.accepted);
        assertEquals(ReminderSyncEngine.APPLIED, second.outcome);
        assertEquals(4, second.removed);
        assertEquals(4, second.added);
        assertEquals(4, second.registered);
        assertEquals(0, second.failed);

        JSONObject statusAfter = ReminderRuntime.getStatus(app);
        assertEquals(4, statusAfter.getInt("pendingCount"));
        JSONArray pendingAfter = statusAfter.getJSONArray("pending");
        boolean sawMovedStart = false;
        for (int i = 0; i < pendingAfter.length(); i++) {
            JSONObject item = pendingAfter.getJSONObject(i);
            long trigger = item.getLong("triggerAtEpochMs");
            assertTrue("old trigger survived: " + trigger,
                    trigger != oldStart && trigger != oldEnd && trigger != oldEnd - 5 * min);
            assertFalse(item.getString("topic").equals("化学平衡：三段式建模"));
            assertFalse(item.getString("title").equals("化学 · 先画三段式表格列出起始、变化、平衡量"));
            assertNotNull(item.getString("body"));
            if ("class_start".equals(item.getString("type"))) {
                sawMovedStart = true;
                assertEquals(newStart, trigger);
                assertEquals("化学平衡：平衡常数专项复盘", item.getString("topic"));
                assertTrue(item.getString("title").startsWith("化学 · 先重算平衡常数"));
                assertTrue(item.getString("actionText").contains("先重算平衡常数"));
            }
        }
        assertTrue("moved start not scheduled", sawMovedStart);

        String alarmDumpAfter = shell("dumpsys alarm");
        assertFalse("old start still in AlarmManager", alarmDumpAfter.contains(String.valueOf(oldStart)));
        assertFalse("old wrap-up still in AlarmManager", alarmDumpAfter.contains(String.valueOf(oldEnd - 5 * min)));
        assertFalse("old end still in AlarmManager", alarmDumpAfter.contains(String.valueOf(oldEnd)));
        assertTrue("new start missing from AlarmManager", alarmDumpAfter.contains(String.valueOf(newStart)));
        assertTrue("new wrap-up missing from AlarmManager", alarmDumpAfter.contains(String.valueOf(newEnd - 5 * min)));
        assertTrue("new end missing from AlarmManager", alarmDumpAfter.contains(String.valueOf(newEnd)));
    }

    private static String snapshotJson(long now, long coverageEnd, long start, long end,
                                       String version, String occurrenceId, String topic, String action) throws Exception {
        JSONObject root = new JSONObject();
        root.put("schema", 1);
        root.put("accountScope", "account:93");
        root.put("planVersion", version);
        root.put("generatedAt", iso(now));
        root.put("coverageStart", iso(now - 60_000L));
        root.put("coverageEnd", iso(coverageEnd));
        JSONObject occurrence = new JSONObject();
        occurrence.put("occurrenceId", occurrenceId);
        occurrence.put("startAt", iso(start));
        occurrence.put("endAt", iso(end));
        occurrence.put("subject", "化学");
        occurrence.put("teacher", "示例主讲");
        occurrence.put("topic", topic);
        occurrence.put("actionText", action);
        root.put("occurrences", new JSONArray().put(occurrence));
        JSONArray events = new JSONArray();
        events.put(event(occurrenceId, "preparation", start - 10 * 60_000L, occurrenceId, "化学 · " + action));
        events.put(event(occurrenceId, "class_start", start, occurrenceId, "化学 · " + action));
        events.put(event(occurrenceId, "wrap_up", end - 5 * 60_000L, occurrenceId, "化学 · " + action));
        events.put(event(occurrenceId, "class_end", end, occurrenceId, "化学 · " + action));
        root.put("events", events);
        return root.toString();
    }

    private static JSONObject event(String occurrenceId, String type, long triggerAt,
                                    String target, String title) throws Exception {
        JSONObject event = new JSONObject();
        event.put("occurrenceId", occurrenceId);
        event.put("eventType", type);
        event.put("triggerAt", iso(triggerAt));
        event.put("version", "");
        event.put("title", title);
        event.put("body", "化学 10:00–10:50 上课。");
        event.put("targetOccurrenceId", target);
        return event;
    }

    private static String iso(long millis) {
        SimpleDateFormat format = new SimpleDateFormat("yyyy-MM-dd'T'HH:mm:ss'Z'", Locale.US);
        format.setTimeZone(TimeZone.getTimeZone("UTC"));
        return format.format(new Date(millis));
    }

    private static String shell(String command) {
        ParcelFileDescriptor pfd = InstrumentationRegistry.getInstrumentation()
                .getUiAutomation().executeShellCommand(command);
        try (FileInputStream in = new FileInputStream(pfd.getFileDescriptor())) {
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            byte[] buffer = new byte[1024];
            int read;
            while ((read = in.read(buffer)) > 0) out.write(buffer, 0, read);
            return out.toString("UTF-8");
        } catch (Exception e) {
            throw new RuntimeException("shell failed: " + command, e);
        } finally {
            try { pfd.close(); } catch (Exception ignored) { }
        }
    }

    private static void deleteRecursively(File file) {
        if (file == null || !file.exists()) return;
        File[] children = file.listFiles();
        if (children != null) for (File child : children) deleteRecursively(child);
        file.delete();
    }
}
