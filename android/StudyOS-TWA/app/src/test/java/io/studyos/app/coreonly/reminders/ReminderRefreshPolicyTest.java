// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.After;
import org.junit.Before;
import org.junit.Test;

import io.studyos.app.StudyServerConfig;

/** Pure JVM tests for D7's HTTP/credential/snapshot decisions (no Android framework types). */
public class ReminderRefreshPolicyTest {
    @Before
    public void useTestServer() {
        StudyServerConfig.initialize("https://study.example.test", null);
    }

    @After
    public void resetServer() {
        StudyServerConfig.initialize(StudyServerConfig.FALLBACK_ORIGIN, null);
    }

    @Test
    public void fixedJobschedulerAndNetworkContract() {
        assertEquals(73011, ReminderRefreshPolicy.JOB_ID);
        assertEquals(6L * 60L * 60L * 1000L, ReminderRefreshPolicy.PERIOD_MS);
        assertEquals(640 * 1024, ReminderRefreshPolicy.MAX_RESPONSE_BYTES);
        assertEquals(10_000, ReminderRefreshPolicy.CONNECT_TIMEOUT_MS);
        assertEquals(20_000, ReminderRefreshPolicy.READ_TIMEOUT_MS);
        assertEquals("https://study.example.test/api/reminder-sync/snapshot",
                ReminderRefreshPolicy.snapshotUrl());
        assertEquals("https://study.example.test/api/reminder-sync/devices/current/revoke",
                ReminderRefreshPolicy.selfRevokeUrl());
        assertEquals("X-Reminder-Device-Token", ReminderRefreshPolicy.DEVICE_TOKEN_HEADER);
        assertEquals("X-Reminder-Credential-Expires-At-Ms",
                ReminderRefreshPolicy.CREDENTIAL_EXPIRES_HEADER);
    }

    @Test
    public void httpStatusMapsToTheRequiredAction() {
        assertEquals(ReminderRefreshPolicy.HttpAction.PROCESS_SNAPSHOT,
                ReminderRefreshPolicy.classifyHttpStatus(200));
        assertEquals(ReminderRefreshPolicy.HttpAction.AUTH_REJECTED,
                ReminderRefreshPolicy.classifyHttpStatus(401));
        assertEquals(ReminderRefreshPolicy.HttpAction.RETRY_LATER,
                ReminderRefreshPolicy.classifyHttpStatus(408));
        assertEquals(ReminderRefreshPolicy.HttpAction.RETRY_LATER,
                ReminderRefreshPolicy.classifyHttpStatus(429));
        assertEquals(ReminderRefreshPolicy.HttpAction.RETRY_LATER,
                ReminderRefreshPolicy.classifyHttpStatus(500));
        assertEquals(ReminderRefreshPolicy.HttpAction.RETRY_LATER,
                ReminderRefreshPolicy.classifyHttpStatus(503));
        assertEquals(ReminderRefreshPolicy.HttpAction.RETRY_LATER,
                ReminderRefreshPolicy.classifyHttpStatus(599));

        assertEquals(ReminderRefreshPolicy.HttpAction.FAIL_WITHOUT_RETRY,
                ReminderRefreshPolicy.classifyHttpStatus(201));
        assertEquals(ReminderRefreshPolicy.HttpAction.FAIL_WITHOUT_RETRY,
                ReminderRefreshPolicy.classifyHttpStatus(204));
        assertEquals(ReminderRefreshPolicy.HttpAction.FAIL_WITHOUT_RETRY,
                ReminderRefreshPolicy.classifyHttpStatus(302));
        assertEquals(ReminderRefreshPolicy.HttpAction.FAIL_WITHOUT_RETRY,
                ReminderRefreshPolicy.classifyHttpStatus(400));
        assertEquals(ReminderRefreshPolicy.HttpAction.FAIL_WITHOUT_RETRY,
                ReminderRefreshPolicy.classifyHttpStatus(403));
        assertEquals(ReminderRefreshPolicy.HttpAction.FAIL_WITHOUT_RETRY,
                ReminderRefreshPolicy.classifyHttpStatus(404));
        assertEquals(ReminderRefreshPolicy.HttpAction.FAIL_WITHOUT_RETRY,
                ReminderRefreshPolicy.classifyHttpStatus(600));
    }

    @Test
    public void snapshotDecisionOnlyAppliesAcceptedSnapshots() {
        assertEquals(ReminderRefreshPolicy.SnapshotAction.APPLY_AND_RECORD_SUCCESS,
                ReminderRefreshPolicy.decideAfterSnapshot(true));
        assertEquals(ReminderRefreshPolicy.SnapshotAction.KEEP_PLAN_AND_RECORD_REJECTED,
                ReminderRefreshPolicy.decideAfterSnapshot(false));
    }

    @Test
    public void deviceTokenFormatOnlyAllowsSrdPlus40To120UrlSafeChars() {
        String body40 = repeat('a', 40);
        String body120 = repeat('Z', 120);
        assertTrue(ReminderRefreshPolicy.isValidDeviceToken("srd_" + body40));
        assertTrue(ReminderRefreshPolicy.isValidDeviceToken("srd_" + body120));
        assertTrue(ReminderRefreshPolicy.isValidDeviceToken("srd_Ab09-_" + repeat('x', 34)));

        assertFalse(ReminderRefreshPolicy.isValidDeviceToken(null));
        assertFalse(ReminderRefreshPolicy.isValidDeviceToken(""));
        assertFalse(ReminderRefreshPolicy.isValidDeviceToken("srd_" + repeat('a', 39)));
        assertFalse(ReminderRefreshPolicy.isValidDeviceToken("srd_" + repeat('a', 121)));
        assertFalse(ReminderRefreshPolicy.isValidDeviceToken("srd_" + repeat('a', 40) + " "));
        assertFalse(ReminderRefreshPolicy.isValidDeviceToken("srd_" + repeat('a', 39) + "/"));
        assertFalse(ReminderRefreshPolicy.isValidDeviceToken("srd_" + repeat('a', 39) + "+"));
        assertFalse(ReminderRefreshPolicy.isValidDeviceToken("SRD_" + repeat('a', 40)));
        assertFalse(ReminderRefreshPolicy.isValidDeviceToken("xrd_" + repeat('a', 40)));
        assertFalse(ReminderRefreshPolicy.isValidDeviceToken(repeat('a', 44)));
        assertFalse(ReminderRefreshPolicy.isValidDeviceToken("srd_" + repeat('a', 40) + "é"));
    }

    @Test
    public void deviceKeyAndExpiryHeaderParsing() {
        assertTrue(ReminderRefreshPolicy.isValidDeviceKey("123e4567-e89b-12d3-a456-426614174000"));
        assertTrue(ReminderRefreshPolicy.isValidDeviceKey(repeat('k', 16)));
        assertTrue(ReminderRefreshPolicy.isValidDeviceKey(repeat('K', 100)));
        assertFalse(ReminderRefreshPolicy.isValidDeviceKey(null));
        assertFalse(ReminderRefreshPolicy.isValidDeviceKey(repeat('k', 15)));
        assertFalse(ReminderRefreshPolicy.isValidDeviceKey(repeat('k', 101)));
        assertFalse(ReminderRefreshPolicy.isValidDeviceKey("has space 1234567890"));
        assertFalse(ReminderRefreshPolicy.isValidDeviceKey("slash/123456789012345"));

        assertEquals(1_797_530_000_000L,
                ReminderRefreshPolicy.parseExpiryHeader(" 1797530000000 "));
        assertEquals(0L, ReminderRefreshPolicy.parseExpiryHeader(null));
        assertEquals(0L, ReminderRefreshPolicy.parseExpiryHeader(""));
        assertEquals(0L, ReminderRefreshPolicy.parseExpiryHeader("0"));
        assertEquals(0L, ReminderRefreshPolicy.parseExpiryHeader("-5"));
        assertEquals(0L, ReminderRefreshPolicy.parseExpiryHeader("abc"));
        assertEquals(0L, ReminderRefreshPolicy.parseExpiryHeader("1e12"));
        assertEquals(0L, ReminderRefreshPolicy.parseExpiryHeader("99999999999999999999"));
    }

    private static String repeat(char c, int count) {
        StringBuilder builder = new StringBuilder(count);
        for (int i = 0; i < count; i++) builder.append(c);
        return builder.toString();
    }
}
