// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.reminders.sync;

import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.After;
import org.junit.Before;
import org.junit.Test;

import io.studyos.app.StudyServerConfig;

/**
 * JVM tests for the strict validation behind the new v1 bridge message types. MiniJson turns a
 * JSON integer into a Long, so the bridge must reject Integer/Double/String lookalikes.
 */
public class ReminderWebBridgeValidationTest {

    @Before
    public void useTestServer() {
        StudyServerConfig.initialize("https://study.example.test", null);
    }

    @After
    public void resetServer() {
        StudyServerConfig.initialize(StudyServerConfig.FALLBACK_ORIGIN, null);
    }

    @Test
    public void delayedTestAcceptsOnlyJsonIntegers15_30_60() {
        assertTrue(ReminderWebBridge.isAllowedDelaySeconds(Long.valueOf(15L)));
        assertTrue(ReminderWebBridge.isAllowedDelaySeconds(Long.valueOf(30L)));
        assertTrue(ReminderWebBridge.isAllowedDelaySeconds(Long.valueOf(60L)));
    }

    @Test
    public void delayedTestRejectsOtherValuesAndNonJsonIntegerTypes() {
        assertFalse(ReminderWebBridge.isAllowedDelaySeconds(null));
        assertFalse(ReminderWebBridge.isAllowedDelaySeconds(Long.valueOf(0L)));
        assertFalse(ReminderWebBridge.isAllowedDelaySeconds(Long.valueOf(14L)));
        assertFalse(ReminderWebBridge.isAllowedDelaySeconds(Long.valueOf(16L)));
        assertFalse(ReminderWebBridge.isAllowedDelaySeconds(Long.valueOf(31L)));
        assertFalse(ReminderWebBridge.isAllowedDelaySeconds(Long.valueOf(45L)));
        assertFalse(ReminderWebBridge.isAllowedDelaySeconds(Long.valueOf(61L)));
        assertFalse(ReminderWebBridge.isAllowedDelaySeconds(Long.valueOf(-15L)));
        assertFalse(ReminderWebBridge.isAllowedDelaySeconds(Long.valueOf(9007199254740993L)));
        assertFalse(ReminderWebBridge.isAllowedDelaySeconds("15"));
        assertFalse(ReminderWebBridge.isAllowedDelaySeconds(Double.valueOf(15.0)));
        assertFalse(ReminderWebBridge.isAllowedDelaySeconds(Integer.valueOf(15)));
        assertFalse(ReminderWebBridge.isAllowedDelaySeconds(Boolean.TRUE));
    }

    @Test
    public void motionStateRequiresBooleanActiveAndWhitelistedReason() {
        assertTrue(ReminderWebBridge.isAllowedMotionState(Boolean.TRUE, "classroom"));
        assertTrue(ReminderWebBridge.isAllowedMotionState(Boolean.FALSE, "drag"));
        assertFalse(ReminderWebBridge.isAllowedMotionState("true", "classroom"));
        assertFalse(ReminderWebBridge.isAllowedMotionState(Long.valueOf(1L), "drag"));
        assertFalse(ReminderWebBridge.isAllowedMotionState(null, "drag"));
        assertFalse(ReminderWebBridge.isAllowedMotionState(Boolean.TRUE, null));
        assertFalse(ReminderWebBridge.isAllowedMotionState(Boolean.TRUE, "Classroom"));
        assertFalse(ReminderWebBridge.isAllowedMotionState(Boolean.TRUE, "scroll"));
        assertFalse(ReminderWebBridge.isAllowedMotionState(Boolean.TRUE, "classroom "));
        assertFalse(ReminderWebBridge.isAllowedMotionState(Boolean.TRUE, Long.valueOf(1L)));
    }

    @Test
    public void openNativeAcceptsOnlyWhitelistedTargets() {
        assertTrue(ReminderWebBridge.isAllowedNativeTarget("app_info"));
        assertTrue(ReminderWebBridge.isAllowedNativeTarget("startup_background"));
        assertFalse(ReminderWebBridge.isAllowedNativeTarget(null));
        assertFalse(ReminderWebBridge.isAllowedNativeTarget("notifications"));
        assertFalse(ReminderWebBridge.isAllowedNativeTarget("APP_INFO"));
        assertFalse(ReminderWebBridge.isAllowedNativeTarget("app_info "));
        assertFalse(ReminderWebBridge.isAllowedNativeTarget("javascript:alert(1)"));
        assertFalse(ReminderWebBridge.isAllowedNativeTarget(Long.valueOf(1L)));
    }

    @Test
    public void testAckAcceptsOnlySeenOrHeard() {
        assertTrue(ReminderWebBridge.isAllowedTestAckField("seen"));
        assertTrue(ReminderWebBridge.isAllowedTestAckField("heard"));
        assertFalse(ReminderWebBridge.isAllowedTestAckField(null));
        assertFalse(ReminderWebBridge.isAllowedTestAckField(""));
        assertFalse(ReminderWebBridge.isAllowedTestAckField("Seen"));
        assertFalse(ReminderWebBridge.isAllowedTestAckField("heard "));
        assertFalse(ReminderWebBridge.isAllowedTestAckField("clicked"));
        assertFalse(ReminderWebBridge.isAllowedTestAckField(Long.valueOf(1L)));
    }

    @Test
    public void reminderModeSetAcceptsOnlyTheThreeModesAndTwoScopes() {
        assertTrue(ReminderWebBridge.isAllowedReminderMode("home"));
        assertTrue(ReminderWebBridge.isAllowedReminderMode("library"));
        assertTrue(ReminderWebBridge.isAllowedReminderMode("silent"));
        assertFalse(ReminderWebBridge.isAllowedReminderMode(null));
        assertFalse(ReminderWebBridge.isAllowedReminderMode(""));
        assertFalse(ReminderWebBridge.isAllowedReminderMode("Home"));
        assertFalse(ReminderWebBridge.isAllowedReminderMode("home "));
        assertFalse(ReminderWebBridge.isAllowedReminderMode("loud"));
        assertFalse(ReminderWebBridge.isAllowedReminderMode(Long.valueOf(1L)));
        assertTrue(ReminderWebBridge.isAllowedReminderScope("always"));
        assertTrue(ReminderWebBridge.isAllowedReminderScope("today"));
        assertFalse(ReminderWebBridge.isAllowedReminderScope(null));
        assertFalse(ReminderWebBridge.isAllowedReminderScope(""));
        assertFalse(ReminderWebBridge.isAllowedReminderScope("tomorrow"));
        assertFalse(ReminderWebBridge.isAllowedReminderScope("TODAY"));
        assertFalse(ReminderWebBridge.isAllowedReminderScope(Boolean.TRUE));
    }

    @Test
    public void protocolConstantsRemainV1AndLimited() {
        assertTrue(ReminderWebBridge.PROTOCOL == 1);
        assertTrue(ReminderWebBridge.MAX_MESSAGE_CHARS == 640 * 1024);
        assertTrue("StudyOSReminderBridge".equals(ReminderWebBridge.JS_OBJECT));
        assertTrue("https://study.example.test".equals(ReminderWebBridge.trustedOrigin()));
        assertTrue("https://study.example.test".equals(StudyServerConfig.currentOrigin()));
    }
}
