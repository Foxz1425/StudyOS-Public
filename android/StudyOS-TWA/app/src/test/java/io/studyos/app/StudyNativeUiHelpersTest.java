// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import org.json.JSONObject;
import org.junit.Test;

import java.util.Calendar;
import java.util.LinkedHashMap;
import java.util.Locale;
import java.util.Map;
import java.util.TimeZone;

/** Pure JVM tests for the native shell helpers (no Android / Robolectric needed). */
public class StudyNativeUiHelpersTest {

    // ------------------------------------------------------------------ theme choice

    @Test
    public void themeChoice_storedWebValueWins_elseSystem() {
        assertTrue(StudyThemeChoice.initialDark("dark", false));
        assertFalse(StudyThemeChoice.initialDark("light", true));
        assertTrue(StudyThemeChoice.initialDark(null, true));
        assertFalse(StudyThemeChoice.initialDark(null, false));
        assertTrue(StudyThemeChoice.initialDark("garbage", true));
        assertFalse(StudyThemeChoice.initialDark("garbage", false));
        assertEquals("dark", StudyThemeChoice.normalize(" DARK "));
        assertEquals("light", StudyThemeChoice.normalize("light"));
        assertNull(StudyThemeChoice.normalize("system"));
    }

    @Test
    public void themeChoice_effectiveMatchesWebU2CurrentTheme() {
        assertEquals("light", StudyThemeChoice.effective("light", false));
        assertEquals("dark", StudyThemeChoice.effective("dark", true));
        assertEquals("light", StudyThemeChoice.effective(null, true));
        assertEquals("dark", StudyThemeChoice.effective(null, false));
        assertEquals("dark", StudyThemeChoice.effective("system", false));
    }

    @Test
    public void themeChoice_cssLuminanceFallback() {
        assertTrue(StudyThemeChoice.isLightCssColor("#F3EEE3"));
        assertTrue(StudyThemeChoice.isLightCssColor("fff"));
        assertFalse(StudyThemeChoice.isLightCssColor("#1A1814"));
        assertFalse(StudyThemeChoice.isLightCssColor(null));
        assertFalse(StudyThemeChoice.isLightCssColor("#12"));
    }

    // ------------------------------------------------------------------ motion contract

    @Test
    public void motion_timingsStayInsideDesignBands() {
        assertTrue(StudyMotion.ICON_TRANSITION_MS >= 180L && StudyMotion.ICON_TRANSITION_MS <= 260L);
        assertTrue(StudyMotion.ALIGN_MS >= 320L && StudyMotion.ALIGN_MS <= 480L);
        assertTrue(StudyMotion.HANDOFF_FADE_MS >= 120L && StudyMotion.HANDOFF_FADE_MS <= 180L);
        assertTrue(StudyMotion.READY_TIMEOUT_MS >= 15_000L);
        assertTrue(StudyMotion.isReducedMotion(0f));
        assertFalse(StudyMotion.isReducedMotion(1f));
        assertFalse(StudyMotion.isReducedMotion(0.5f));
        assertEquals(0.5f, StudyMotion.smooth(0.5f), 0.0001f);
        assertEquals(0f, StudyMotion.smooth(-3f), 0.0001f);
        assertEquals(1f, StudyMotion.smooth(4f), 0.0001f);
        assertEquals(0f, StudyMotion.introProgress(-10L, 420L), 0.0001f);
        assertEquals(1f, StudyMotion.introProgress(420L, 420L), 0.0001f);
        assertEquals(1f, StudyMotion.introProgress(100L, 0L), 0.0001f);
        assertEquals(0.5f, StudyMotion.lerp(0.14f, 0.86f, 0.5f), 0.0001f);
    }

    // ------------------------------------------------------------------ splash model

    private static String pageJson(String kind, long start, long end, long asOf) {
        return "{\"kind\":\"" + kind + "\",\"progressStartMs\":" + start
                + ",\"progressEndMs\":" + end + ",\"hasCountdown\":false,\"countdownEndMs\":0"
                + ",\"asOfMs\":" + asOf + ",\"subject\":\"Secret subject\",\"teacher\":\"Private\"}";
    }

    @Test
    public void splashModel_sanitizesSnapshotAndStripsPrivateFields() {
        long now = 5_000L;
        String stored = StudySplashModel.storageJsonFromPage(pageJson("inClass", 1000L, 2000L, 1500L), now);
        assertNotNull(stored);
        assertFalse(stored.contains("Secret"));
        assertFalse(stored.contains("teacher"));
        StudySplashModel.Snapshot snapshot = StudySplashModel.parseStored(stored);
        assertNotNull(snapshot);
        assertEquals("inClass", snapshot.kind);
        assertEquals(1000L, snapshot.progressStartMs);
        assertEquals(2000L, snapshot.progressEndMs);
        assertEquals(1500L, snapshot.asOfMs);
        assertEquals(now, snapshot.savedAtMs);
    }

    @Test
    public void splashModel_rejectsMalformedOrUnknownSnapshots() {
        assertNull(StudySplashModel.parseStored(null));
        assertNull(StudySplashModel.parseStored("not-json"));
        assertNull(StudySplashModel.parseStored("{\"kind\":\"mystery\",\"asOfMs\":1500}"));
        assertNull(StudySplashModel.parseStored("{\"kind\":\"inClass\",\"asOfMs\":1500}"));
        assertNull(StudySplashModel.storageJsonFromPage(pageJson("inClass", 0L, 0L, 1500L), 5_000L));
        assertNull(StudySplashModel.storageJsonFromPage(pageJson("break", 2000L, 1000L, 1500L), 5_000L));
        // asOf far in the future relative to the shell clock is not trustworthy.
        assertNull(StudySplashModel.storageJsonFromPage(pageJson("afterSchool", 0L, 0L, 9_000_000L), 5_000L));
        // Non-progress kinds do not need a progress window.
        assertNotNull(StudySplashModel.storageJsonFromPage(pageJson("before", 0L, 0L, 1500L), 5_000L));
    }

    @Test
    public void splashModel_neutralFallbackNeverInventsState() {
        StudySplashModel.Target neutral = StudySplashModel.target(null, 12_345L);
        assertEquals(StudySplashModel.NEUTRAL_ANCHOR, neutral.anchor, 0.0001f);
        assertEquals(StudySplashModel.NEUTRAL_ENERGY, neutral.energy, 0.0001f);
        assertFalse(neutral.fromSnapshot);
    }

    @Test
    public void splashModel_alignsBeadToLessonBreakAndRestStates() {
        StudySplashModel.Snapshot lesson = StudySplashModel.parseStored(
                StudySplashModel.storageJsonFromPage(pageJson("inClass", 1000L, 2000L, 1500L), 5000L));
        StudySplashModel.Target half = StudySplashModel.target(lesson, 5000L);
        assertTrue(half.fromSnapshot);
        assertEquals(0.5f, half.anchor, 0.001f);
        assertEquals(1.0f, half.energy, 0.001f);

        // 500 ms after the cached as-of instant the lesson window is at its end (clamped to 1).
        StudySplashModel.Target done = StudySplashModel.target(lesson, 5500L);
        assertEquals(0.86f, done.anchor, 0.001f);
        StudySplashModel.Target later = StudySplashModel.target(lesson, 9000L);
        assertEquals(0.86f, later.anchor, 0.001f);

        StudySplashModel.Snapshot rest = StudySplashModel.parseStored(
                StudySplashModel.storageJsonFromPage(pageJson("break", 1000L, 3000L, 1500L), 5000L));
        StudySplashModel.Target quarter = StudySplashModel.target(rest, 5000L);
        assertEquals(0.20f + (0.80f - 0.20f) * 0.25f, quarter.anchor, 0.001f);
        assertEquals(0.82f, quarter.energy, 0.001f);

        StudySplashModel.Snapshot before = StudySplashModel.parseStored(
                StudySplashModel.storageJsonFromPage(pageJson("preparation", 0L, 0L, 1500L), 5000L));
        StudySplashModel.Target start = StudySplashModel.target(before, 5000L);
        assertEquals(0.14f, start.anchor, 0.001f);
        assertEquals(0.90f, start.energy, 0.001f);

        StudySplashModel.Snapshot terminal = StudySplashModel.parseStored(
                StudySplashModel.storageJsonFromPage(pageJson("afterSchool", 0L, 0L, 1500L), 5000L));
        StudySplashModel.Target restTarget = StudySplashModel.target(terminal, 5000L);
        assertTrue(restTarget.fromSnapshot);
        assertEquals(StudySplashModel.NEUTRAL_ANCHOR, restTarget.anchor, 0.001f);
        assertEquals(0.82f, restTarget.energy, 0.001f);
    }

    // ------------------------------------------------------------------ error classification / paths

    @Test
    public void errorPolicy_distinguishesOfflineTimeoutTlsGeneric() {
        assertEquals(StudyErrorPolicy.Kind.TLS,
                StudyErrorPolicy.classifyWebError(StudyErrorPolicy.ERROR_FAILED_SSL_HANDSHAKE, true));
        assertEquals(StudyErrorPolicy.Kind.TIMEOUT,
                StudyErrorPolicy.classifyWebError(StudyErrorPolicy.ERROR_TIMEOUT, true));
        assertEquals(StudyErrorPolicy.Kind.NO_NETWORK,
                StudyErrorPolicy.classifyWebError(StudyErrorPolicy.ERROR_HOST_LOOKUP, false));
        assertEquals(StudyErrorPolicy.Kind.NO_NETWORK,
                StudyErrorPolicy.classifyWebError(StudyErrorPolicy.ERROR_UNKNOWN, false));
        assertEquals(StudyErrorPolicy.Kind.GENERIC,
                StudyErrorPolicy.classifyWebError(StudyErrorPolicy.ERROR_HOST_LOOKUP, true));
        assertEquals(StudyErrorPolicy.Kind.GENERIC,
                StudyErrorPolicy.classifyWebError(StudyErrorPolicy.ERROR_CONNECT, true));
        assertEquals(StudyErrorPolicy.Kind.GENERIC,
                StudyErrorPolicy.classifyWebError(StudyErrorPolicy.ERROR_UNKNOWN, true));
        assertNull(StudyErrorPolicy.classifyHttpStatus(200));
        assertNull(StudyErrorPolicy.classifyHttpStatus(302));
        assertEquals(StudyErrorPolicy.Kind.TIMEOUT, StudyErrorPolicy.classifyHttpStatus(408));
        assertEquals(StudyErrorPolicy.Kind.TIMEOUT, StudyErrorPolicy.classifyHttpStatus(504));
        assertEquals(StudyErrorPolicy.Kind.GENERIC, StudyErrorPolicy.classifyHttpStatus(503));
        assertEquals(StudyErrorPolicy.Kind.GENERIC, StudyErrorPolicy.classifyHttpStatus(404));
    }

    @Test
    public void paths_extractRouteAndClassifySignInReminders() {
        assertEquals("/reminders", StudyPaths.pathOf("https://study.example.test/reminders/?x=1#top"));
        assertEquals("/", StudyPaths.pathOf("https://study.example.test"));
        assertEquals("/login", StudyPaths.pathOf("/login/"));
        assertTrue(StudyPaths.isSignIn("/login"));
        assertTrue(StudyPaths.isSignIn("https://study.example.test/register?x=1"));
        assertTrue(StudyPaths.isSignIn("/forgot-password"));
        assertFalse(StudyPaths.isSignIn("/reminders"));
        assertTrue(StudyPaths.isLogin("/login/"));
        assertFalse(StudyPaths.isLogin("/register"));
        assertTrue(StudyPaths.isReminders("https://study.example.test/reminders?from=push"));
        assertFalse(StudyPaths.isReminders("/"));
    }

    // ------------------------------------------------------------------ status text

    private static long beijing(int year, int month1, int day, int hour, int minute) {
        Calendar calendar = Calendar.getInstance(TimeZone.getTimeZone("Asia/Shanghai"),
                Locale.SIMPLIFIED_CHINESE);
        calendar.clear();
        calendar.set(year, month1 - 1, day, hour, minute, 0);
        return calendar.getTimeInMillis();
    }

    @Test
    public void statusText_formatsBeijingTimeAndYearBoundary() {
        long at = beijing(2026, 12, 18, 12, 30);
        long sameYear = beijing(2026, 12, 18, 13, 0);
        long nextYear = beijing(2027, 1, 2, 9, 0);
        assertEquals("12月18日 12:30", StudyStatusText.formatBeijing(at, sameYear));
        assertEquals("2026年12月18日 12:30", StudyStatusText.formatBeijing(at, nextYear));
        assertEquals("12月18日 12:30:00", StudyStatusText.formatBeijingWithSeconds(at, sameYear));
        assertEquals("", StudyStatusText.formatBeijing(0L, sameYear));
    }

    @Test
    public void statusText_readsLooseMapValues() {
        assertEquals(Long.valueOf(42L), StudyStatusText.asLong(Integer.valueOf(42)));
        assertEquals(Long.valueOf(43L), StudyStatusText.asLong("43"));
        assertNull(StudyStatusText.asLong("x"));
        assertNull(StudyStatusText.asPositiveLong(0L));
        assertEquals(Boolean.TRUE, StudyStatusText.asBool("true"));
        assertEquals(Boolean.FALSE, StudyStatusText.asBool(Boolean.FALSE));
        assertNull(StudyStatusText.asBool("maybe"));
        Map<String, Object> map = new LinkedHashMap<>();
        assertTrue(StudyStatusText.asMap(map) == map);
        assertNull(StudyStatusText.asMap("nope"));
    }

    @Test
    public void testSummary_onlyClaimsWhatIsExplicitlyRecorded() {
        assertEquals(StudyStatusText.TestCode.NONE, StudyStatusText.testSummary(null).code);
        assertEquals(StudyStatusText.TestCode.NONE, StudyStatusText.testSummary(new LinkedHashMap<>()).code);

        Map<String, Object> test = new LinkedHashMap<>();
        test.put("pending", true);
        test.put("lastKind", "delayed");
        test.put("delayedAtEpochMs", 9000L);
        StudyStatusText.TestSummary pending = StudyStatusText.testSummary(test);
        assertEquals(StudyStatusText.TestCode.PENDING, pending.code);
        assertEquals(Long.valueOf(9000L), pending.atEpochMs);

        test.clear();
        test.put("pending", false);
        test.put("lastKind", "instant");
        test.put("outcome", "posted");
        test.put("postedAtEpochMs", 1700L);
        test.put("triggerAtEpochMs", 1600L);
        test.put("userSawAtEpochMs", null);
        test.put("userHeardAtEpochMs", null);
        StudyStatusText.TestSummary waiting = StudyStatusText.testSummary(test);
        assertEquals(StudyStatusText.TestCode.WAITING_CONFIRM, waiting.code);
        assertEquals(Long.valueOf(1700L), waiting.atEpochMs);

        test.put("userSawAtEpochMs", 1800L);
        assertEquals(StudyStatusText.TestCode.SEEN_ONLY, StudyStatusText.testSummary(test).code);
        test.put("userHeardAtEpochMs", 1900L);
        StudyStatusText.TestSummary confirmed = StudyStatusText.testSummary(test);
        assertEquals(StudyStatusText.TestCode.CONFIRMED, confirmed.code);
        assertEquals(Long.valueOf(1900L), confirmed.atEpochMs);

        test.remove("userSawAtEpochMs");
        assertEquals(StudyStatusText.TestCode.HEARD_ONLY, StudyStatusText.testSummary(test).code);
        test.remove("userHeardAtEpochMs");
        test.put("clickAtEpochMs", 2000L);
        StudyStatusText.TestSummary clicked = StudyStatusText.testSummary(test);
        assertEquals(StudyStatusText.TestCode.CLICKED, clicked.code);
        assertEquals(Long.valueOf(2000L), clicked.atEpochMs);

        test.put("outcome", "notifications_disabled");
        assertEquals(StudyStatusText.TestCode.BLOCKED, StudyStatusText.testSummary(test).code);
        test.put("outcome", "cancelled");
        assertEquals(StudyStatusText.TestCode.CANCELLED, StudyStatusText.testSummary(test).code);
    }

    @Test
    public void restoreReason_mapsBroadcastActions() {
        assertEquals("boot", StudyStatusText.restoreReasonCode("android.intent.action.BOOT_COMPLETED"));
        assertEquals("update", StudyStatusText.restoreReasonCode("android.intent.action.MY_PACKAGE_REPLACED"));
        assertEquals("timezone", StudyStatusText.restoreReasonCode("android.intent.action.TIMEZONE_CHANGED"));
        assertEquals("time", StudyStatusText.restoreReasonCode("android.intent.action.TIME_SET"));
        assertEquals("exact_alarm", StudyStatusText.restoreReasonCode(
                "android.app.action.SCHEDULE_EXACT_ALARM_PERMISSION_STATE_CHANGED"));
        assertEquals("exact_alarm", StudyStatusText.restoreReasonCode("PERMISSION_STATE_CHANGED"));
        assertEquals("other", StudyStatusText.restoreReasonCode(null));
        assertEquals("other", StudyStatusText.restoreReasonCode("SOMETHING_NEW"));
    }

    // ------------------------------------------------------------------ reminder status model

    @Test
    public void reminderStatus_readsLiveBackgroundSyncAndRestoreWithoutSecrets() {
        Map<String, Object> status = new LinkedHashMap<>();
        Map<String, Object> background = new LinkedHashMap<>();
        background.put("scheduled", true);
        background.put("disabledByUser", false);
        background.put("credentialPresent", true);
        background.put("lastSuccessAtEpochMs", 2000L);
        background.put("token", "must-never-be-read");
        status.put("background", background);
        Map<String, Object> sync = new LinkedHashMap<>();
        sync.put("syncedAt", 1500L);
        sync.put("coverageEnd", 5000L);
        sync.put("validUntil", 6000L);
        sync.put("expired", false);
        sync.put("active", true);
        status.put("sync", sync);
        Map<String, Object> nativeMap = new LinkedHashMap<>();
        Map<String, Object> restore = new LinkedHashMap<>();
        restore.put("reason", "android.intent.action.BOOT_COMPLETED");
        restore.put("requestedAtEpochMs", 1700L);
        nativeMap.put("lastRestore", restore);
        status.put("native", nativeMap);

        StudyReminderStatus parsed = StudyReminderStatus.from(status);
        assertTrue(parsed.available);
        assertEquals(Boolean.TRUE, parsed.backgroundEnabled);
        assertEquals(Boolean.TRUE, parsed.credentialPresent);
        assertEquals(Long.valueOf(1500L), parsed.syncedAt);
        assertEquals(Long.valueOf(5000L), parsed.coverageEnd);
        assertEquals(Long.valueOf(6000L), parsed.validUntil);
        assertEquals(Long.valueOf(2000L), parsed.lastSuccessAt);
        assertFalse(parsed.coverageExpired);
        assertTrue(parsed.hasValidPlan);
        assertNotNull(parsed.lastRestore);
        assertEquals("android.intent.action.BOOT_COMPLETED", parsed.lastRestore.get("reason"));

        background.put("disabledByUser", true);
        assertEquals(Boolean.FALSE, StudyReminderStatus.from(status).backgroundEnabled);
        background.put("scheduled", false);
        background.put("disabledByUser", false);
        assertEquals(Boolean.FALSE, StudyReminderStatus.from(status).backgroundEnabled);

        StudyReminderStatus missing = StudyReminderStatus.from(null);
        assertFalse(missing.available);
        assertNull(missing.backgroundEnabled);
        assertNull(missing.syncedAt);
        assertNull(missing.lastRestore);
    }

    // ------------------------------------------------------------------ display rates

    @Test
    public void displayRates_dedupesSortsAndFormatsDeviceModes() {
        float[] rates = StudyDisplayRates.uniqueSortedRates(
                new float[]{120f, 60f, 60.0f, 90f, 59.94f, 0f, -1f, Float.NaN, 120.001f});
        assertEquals(4, rates.length);
        assertEquals(59.94f, rates[0], 0.001f);
        assertEquals(60f, rates[1], 0.001f);
        assertEquals(90f, rates[2], 0.001f);
        assertEquals(120f, rates[3], 0.001f);
        assertEquals("60", StudyDisplayRates.formatRate(60f));
        assertEquals("120", StudyDisplayRates.formatRate(120.0f));
        assertEquals("59.94", StudyDisplayRates.formatRate(59.94f));
        assertEquals("90", StudyDisplayRates.formatRate(90f));
        assertEquals("", StudyDisplayRates.formatRate(0f));
        assertEquals("59.94、60、90、120", StudyDisplayRates.formatRateList(
                new float[]{120f, 60f, 90f, 59.94f, 60f}));
        assertEquals("", StudyDisplayRates.formatRateList(new float[0]));
        assertNotNull(new JSONObject().toString());
    }
}
