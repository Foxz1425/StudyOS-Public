// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import android.app.job.JobInfo;
import android.app.job.JobScheduler;
import android.content.Context;
import android.content.SharedPreferences;

import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;

import org.json.JSONObject;
import org.junit.Test;
import org.junit.runner.RunWith;

import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.Locale;
import java.util.Map;
import java.util.TimeZone;

import io.studyos.app.bells.PlanTruthProvider;
import io.studyos.app.bells.ReminderPlan;
import io.studyos.app.bells.ReminderRuntime;
import io.studyos.app.reminders.sync.ReminderSyncEngine;

/**
 * Device-only checks for the D7 background refresh prerequisites that cannot run in plain JVM
 * tests: Android Keystore encryption at rest and real JobScheduler persistence. No network call
 * and no production account is involved.
 */
@RunWith(AndroidJUnit4.class)
public class ReminderBackgroundInstrumentedTest {

    @Test
    public void credentialIsEncryptedAtRestRoundTripsAndLogoutKeepsOnlyTheDeviceKey() {
        Context context = InstrumentationRegistry.getInstrumentation().getTargetContext();
        ReminderDeviceCredentialStore store = new ReminderDeviceCredentialStore(context);
        store.clearAll();

        String deviceKey = store.getOrCreateDeviceKey();
        assertTrue(ReminderRefreshPolicy.isValidDeviceKey(deviceKey));
        assertFalse(store.hasCredential());
        assertNull(store.getToken());
        assertEquals(0L, store.getExpiresAtEpochMs());

        StringBuilder tokenBuilder = new StringBuilder("srd_");
        for (int i = 0; i < 43; i++) tokenBuilder.append((char) ('a' + (i % 26)));
        String token = tokenBuilder.toString();
        long expiry = System.currentTimeMillis() + 24L * 60L * 60L * 1000L;
        assertTrue(store.saveCredential(token, expiry));
        assertEquals(token, store.getToken());
        assertTrue(store.hasCredential());
        assertEquals(expiry, store.getExpiresAtEpochMs());

        // The token must never be stored in clear in SharedPreferences.
        SharedPreferences prefs = context.getSharedPreferences(
                "studyos_reminder_device", Context.MODE_PRIVATE);
        for (Map.Entry<String, ?> entry : prefs.getAll().entrySet()) {
            assertFalse("plaintext token in prefs key " + entry.getKey(),
                    String.valueOf(entry.getValue()).contains(token));
        }
        // Only the requested syntax is accepted; a malformed value does not replace a good one.
        assertFalse(store.saveCredential("not-a-token", expiry));
        assertFalse(store.saveCredential(token, 0L));
        assertEquals(token, store.getToken());

        // Sliding expiry update does not require re-encrypting the token.
        long slid = expiry + 60_000L;
        assertTrue(store.updateExpiry(slid));
        assertEquals(slid, store.getExpiresAtEpochMs());

        store.clearToken();
        assertNull(store.getToken());
        assertFalse(store.hasCredential());
        assertEquals(deviceKey, store.getOrCreateDeviceKey());

        // Simulated corruption: the bad ciphertext is dropped, not returned.
        prefs.edit().putString("tokenIv", "AAAA").putString("tokenCiphertext", "BBBB").apply();
        assertNull(store.getToken());
        assertFalse(prefs.contains("tokenCiphertext"));
        store.clearAll();
    }

    @Test
    public void periodicRefreshJobIsPersistedNetworkBoundAndCancellable() {
        Context context = InstrumentationRegistry.getInstrumentation().getTargetContext();
        ReminderRefreshScheduler.cancel(context);
        JobScheduler scheduler = context.getSystemService(JobScheduler.class);
        assertNotNull(scheduler);
        assertNull(scheduler.getPendingJob(ReminderRefreshScheduler.JOB_ID));

        assertTrue(ReminderRefreshScheduler.ensureScheduled(context));
        JobInfo info = scheduler.getPendingJob(ReminderRefreshScheduler.JOB_ID);
        assertNotNull(info);
        assertTrue(info.isPersisted());
        assertEquals(JobInfo.NETWORK_TYPE_ANY, info.getNetworkType());
        assertEquals(ReminderRefreshPolicy.PERIOD_MS, info.getIntervalMillis());
        // Idempotent: the same pending job is not replaced/reset.
        assertTrue(ReminderRefreshScheduler.ensureScheduled(context));
        assertNotNull(scheduler.getPendingJob(ReminderRefreshScheduler.JOB_ID));

        ReminderRefreshScheduler.cancel(context);
        assertNull(scheduler.getPendingJob(ReminderRefreshScheduler.JOB_ID));
        assertFalse(ReminderRefreshScheduler.isScheduled(context));
    }

    @Test
    public void backgroundSnapshotUsesTheSharedEngineAndA401ClearsTokenPlanAlarmAndJob() throws Exception {
        Context context = InstrumentationRegistry.getInstrumentation().getTargetContext();
        ReminderIntegration.install(context);
        ReminderDeviceCredentialStore store = ReminderIntegration.credentials();
        ReminderSyncEngine engine = ReminderIntegration.currentEngine();
        assertNotNull(store);
        assertNotNull(engine);
        // The D6 integration test may have reset the runtime provider; install our truth provider
        // around the same single composition-root engine (no second engine/store is created).
        ReminderRuntime.install(context, new PlanTruthProvider() {
            @Override
            public ReminderPlan currentPlan() {
                return ReminderPlanMapper.toD3Plan(ReminderIntegration.currentEngine().snapshotState());
            }
        }, null);

        // Start from a clean account/credential without deleting the device key.
        engine.clearAccount(System.currentTimeMillis());
        ReminderRuntime.cancelAll(context);
        store.clearToken();
        ReminderRefreshScheduler.cancel(context);

        StringBuilder tokenBuilder = new StringBuilder("srd_");
        for (int i = 0; i < 43; i++) tokenBuilder.append((char) ('a' + (i % 26)));
        String token = tokenBuilder.toString();
        long now = System.currentTimeMillis();
        long expiry = now + 30L * 24L * 60L * 60L * 1000L;
        assertTrue(store.saveCredential(token, expiry));
        assertTrue(ReminderRefreshScheduler.ensureScheduled(context));

        long start = now + 60L * 60L * 1000L;
        long end = start + 50L * 60L * 1000L;
        long coverageEnd = now + 14L * 24L * 60L * 60L * 1000L;
        String snapshot = oneClassSnapshot(now, coverageEnd, start, end);
        ReminderSyncEngine.SyncResult result = ReminderIntegration.acceptBackgroundSnapshot(
                snapshot, now, token, expiry + 60_000L);
        assertNotNull(result);
        assertTrue(result.accepted);
        assertEquals("account:7", engine.snapshotState().accountScope);
        assertEquals(1, engine.snapshotState().occurrences.size());
        assertEquals(expiry + 60_000L, store.getExpiresAtEpochMs());

        // A stale response for an old token must not replace the account state.
        StringBuilder staleBuilder = new StringBuilder("srd_");
        for (int i = 0; i < 43; i++) staleBuilder.append('b');
        ReminderSyncEngine.SyncResult stale = ReminderIntegration.acceptBackgroundSnapshot(
                snapshot, now + 1_000L, staleBuilder.toString(), expiry);
        assertNull(stale);

        // Simulated server 401/revocation for the current token: token, account plan, alarms and
        // the periodic job are all cleared.
        assertTrue(ReminderIntegration.handleBackgroundAuthRejected(token, now + 2_000L));
        assertNull(store.getToken());
        assertEquals("", engine.snapshotState().accountScope);
        JSONObject status = ReminderRuntime.getStatus(context);
        assertEquals(0, status.getInt("pendingCount"));
        assertFalse(ReminderRefreshScheduler.isScheduled(context));
        // A second 401 for the old token is a no-op and cannot clear a newer credential.
        assertFalse(ReminderIntegration.handleBackgroundAuthRejected(token, now + 3_000L));
    }

    private static String oneClassSnapshot(long now, long coverageEnd, long start, long end) {
        String occurrence = "session:701";
        return "{"
                + "\"schema\":1,"
                + "\"accountScope\":\"account:7\","
                + "\"planVersion\":\"v1-d7-instrumented\","
                + "\"generatedAt\":\"" + iso(now) + "\","
                + "\"coverageStart\":\"" + iso(now - 60_000L) + "\","
                + "\"coverageEnd\":\"" + iso(coverageEnd) + "\","
                + "\"occurrences\":[{\"occurrenceId\":\"" + occurrence
                + "\",\"startAt\":\"" + iso(start) + "\",\"endAt\":\"" + iso(end)
                + "\",\"subject\":\"数学\",\"teacher\":null,\"topic\":\"函数\","
                + "\"actionText\":\"先读题干。\"}],"
                + "\"events\":[{\"occurrenceId\":\"" + occurrence
                + "\",\"eventType\":\"class_start\",\"triggerAt\":\"" + iso(start)
                + "\",\"version\":\"\",\"title\":\"数学 · 先读题干。\",\"body\":\"10:00–10:50 上课。\","
                + "\"targetOccurrenceId\":\"" + occurrence + "\"}]"
                + "}";
    }

    private static String iso(long millis) {
        SimpleDateFormat format = new SimpleDateFormat("yyyy-MM-dd'T'HH:mm:ss'Z'", Locale.US);
        format.setTimeZone(TimeZone.getTimeZone("UTC"));
        return format.format(new Date(millis));
    }
}
