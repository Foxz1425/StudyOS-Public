// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertTrue;

import android.content.Context;

import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;

import org.json.JSONObject;
import org.junit.After;
import org.junit.Before;
import org.junit.Test;
import org.junit.runner.RunWith;

import java.io.File;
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
 * D6 end-to-end native seam on the real Android AlarmManager: D4 wire parser + store/engine
 * diff -> D3 registration port -> D3 real plan result. No WebView/account/network is involved.
 */
@RunWith(AndroidJUnit4.class)
public class ReminderIntegrationInstrumentedTest {
    private Context app;
    private File dir;
    private ReminderSyncEngine heldEngine;

    @Before
    public void setUp() {
        app = InstrumentationRegistry.getInstrumentation().getTargetContext();
        ReminderRuntime.resetForTests(app);
        dir = new File(app.getCacheDir(), "d6-reminder-integration-" + System.nanoTime());
    }

    @After
    public void tearDown() {
        ReminderRuntime.resetForTests(app);
        deleteRecursively(dir);
    }

    @Test
    public void d4SnapshotRegistersSixRealD3BellsAndReportsOnlyConfirmedResults() throws Exception {
        long now = System.currentTimeMillis();
        long min = 60_000L;
        long startMath = now + 120 * min;
        long endMath = startMath + 50 * min;
        long startEnglish = endMath + 5 * min;
        long endEnglish = startEnglish + 35 * min;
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
        heldEngine = engine;
        ReminderRuntime.install(app, new PlanTruthProvider() {
            @Override
            public ReminderPlan currentPlan() {
                return ReminderPlanMapper.toD3Plan(holder[0].snapshotState());
            }
        }, null);

        String snapshot = snapshotJson(now, coverageEnd, startMath, endMath, startEnglish, endEnglish);
        ReminderSyncEngine.SyncResult result = engine.acceptSnapshot(snapshot, now);
        assertTrue(result.accepted);
        assertEquals(ReminderSyncEngine.APPLIED, result.outcome);
        assertEquals(6, result.added);
        assertEquals(6, result.registered);
        assertEquals(0, result.pending);
        assertEquals(0, result.failed);
        assertNotNull(port.lastAppliedPlanVersion);

        ReminderSyncState state = engine.snapshotState();
        assertEquals("account:7", state.accountScope);
        assertEquals("v1-instrumented-d6", state.planVersion);
        assertEquals(2, state.occurrences.size());
        assertEquals(6, state.events.size());
        for (ReminderSyncState.StoredEvent event : state.events) {
            assertEquals("registered", event.registrationState);
        }

        JSONObject d3Status = ReminderRuntime.getStatus(app);
        assertEquals(true, d3Status.getBoolean("planProviderInstalled"));
        assertEquals(6, d3Status.getInt("pendingCount"));
        JSONObject lastApply = d3Status.getJSONObject("lastApply");
        assertEquals(true, lastApply.getBoolean("planAccepted"));
        assertEquals(4, lastApply.getInt("coreScheduled"));
        assertEquals(2, lastApply.getInt("auxScheduled"));
        assertEquals(0, lastApply.getInt("failed"));
        assertEquals("v1-instrumented-d6", d3Status.getString("planVersion"));
    }

    private static String snapshotJson(long now, long coverageEnd, long startMath, long endMath,
                                       long startEnglish, long endEnglish) {
        String math = "session:101";
        String english = "session:102";
        return "{"
                + "\"schema\":1,"
                + "\"accountScope\":\"account:7\","
                + "\"planVersion\":\"v1-instrumented-d6\","
                + "\"generatedAt\":\"" + iso(now) + "\","
                + "\"coverageStart\":\"" + iso(now - 60_000L) + "\","
                + "\"coverageEnd\":\"" + iso(coverageEnd) + "\","
                + "\"occurrences\":["
                + "{\"occurrenceId\":\"" + math + "\",\"startAt\":\"" + iso(startMath)
                + "\",\"endAt\":\"" + iso(endMath)
                + "\",\"subject\":\"数学\",\"teacher\":null,\"topic\":\"函数\","
                + "\"actionText\":\"先读题干，标出已知条件。\"},"
                + "{\"occurrenceId\":\"" + english + "\",\"startAt\":\"" + iso(startEnglish)
                + "\",\"endAt\":\"" + iso(endEnglish)
                + "\",\"subject\":\"英语\",\"teacher\":null,\"topic\":\"Unit 3\","
                + "\"actionText\":\"先朗读单词表 10 分钟。\"}"
                + "],\"events\":["
                + event(math, "class_start", startMath, math)
                + "," + event(math, "wrap_up", endMath - 5 * 60_000L, math)
                + "," + event(math, "class_end", endMath, math)
                + "," + event(english, "class_start", startEnglish, english)
                + "," + event(english, "wrap_up", endEnglish - 5 * 60_000L, english)
                + "," + event(english, "class_end", endEnglish, english)
                + "]}";
    }

    private static String event(String occurrenceId, String type, long triggerAt, String target) {
        return "{\"occurrenceId\":\"" + occurrenceId + "\",\"eventType\":\"" + type
                + "\",\"triggerAt\":\"" + iso(triggerAt) + "\",\"version\":\"\","
                + "\"title\":\"t\",\"body\":\"b\",\"targetOccurrenceId\":\"" + target + "\"}";
    }

    private static String iso(long millis) {
        SimpleDateFormat format = new SimpleDateFormat("yyyy-MM-dd'T'HH:mm:ss'Z'", Locale.US);
        format.setTimeZone(TimeZone.getTimeZone("UTC"));
        return format.format(new Date(millis));
    }

    private static void deleteRecursively(File file) {
        if (file == null || !file.exists()) return;
        File[] children = file.listFiles();
        if (children != null) {
            for (File child : children) deleteRecursively(child);
        }
        file.delete();
    }
}
