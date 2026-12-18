package io.studyos.app.bells;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.After;
import org.junit.Before;
import org.junit.Test;

import io.studyos.app.StudyServerConfig;

/**
 * JVM tests for the pure parts of the reminder test core: test notification copy, delay/ack
 * validation and the stable ids/tags/URLs in the CONTRACT.
 */
public class ReminderTestCoreJvmTest {

    @Before
    public void useTestServer() {
        StudyServerConfig.initialize("https://study.example.test", null);
    }

    @After
    public void resetServer() {
        StudyServerConfig.initialize(StudyServerConfig.FALLBACK_ORIGIN, null);
    }

    @Test
    public void testNotificationCopyIsExplicitlyTestLabelled() {
        assertEquals("StudyOS · 测试提醒", ReminderNotifications.testTitle());
        assertTrue(ReminderNotifications.testInstantBody(false).contains("【测试】"));
        assertTrue(ReminderNotifications.testInstantBody(true).contains("【测试】"));
        assertTrue(ReminderNotifications.testDelayedBody().contains("【测试】"));
        assertTrue(ReminderNotifications.testPublicBody().contains("【测试】"));
        assertEquals(ReminderNotifications.testPublicBody(), ReminderNotifications.testPublicBody());
    }

    @Test
    public void testCopyDoesNotContainRealCourseOrTaskContent() {
        String[] copy = {
                ReminderNotifications.testTitle(),
                ReminderNotifications.testInstantBody(false),
                ReminderNotifications.testInstantBody(true),
                ReminderNotifications.testDelayedBody(),
                ReminderNotifications.testPublicBody()
        };
        for (String text : copy) {
            assertFalse(text.contains("数学"));
            assertFalse(text.contains("英语"));
            assertFalse(text.contains("李老师"));
            assertFalse(text.contains("下课"));
            assertFalse(text.contains("先做"));
            assertFalse(text.contains("Unit"));
        }
    }

    @Test
    public void delayValidationAcceptsOnly15_30_60() {
        assertTrue(ReminderTestScheduler.isSupportedDelaySeconds(15));
        assertTrue(ReminderTestScheduler.isSupportedDelaySeconds(30));
        assertTrue(ReminderTestScheduler.isSupportedDelaySeconds(60));
        assertFalse(ReminderTestScheduler.isSupportedDelaySeconds(0));
        assertFalse(ReminderTestScheduler.isSupportedDelaySeconds(14));
        assertFalse(ReminderTestScheduler.isSupportedDelaySeconds(16));
        assertFalse(ReminderTestScheduler.isSupportedDelaySeconds(31));
        assertFalse(ReminderTestScheduler.isSupportedDelaySeconds(45));
        assertFalse(ReminderTestScheduler.isSupportedDelaySeconds(61));
        assertFalse(ReminderTestScheduler.isSupportedDelaySeconds(-15));
        assertFalse(ReminderTestScheduler.isSupportedDelaySeconds(Integer.MAX_VALUE));
    }

    @Test
    public void ackValidationAcceptsOnlySeenOrHeard() {
        assertTrue(ReminderTestScheduler.isSupportedAckField("seen"));
        assertTrue(ReminderTestScheduler.isSupportedAckField("heard"));
        assertFalse(ReminderTestScheduler.isSupportedAckField(null));
        assertFalse(ReminderTestScheduler.isSupportedAckField(""));
        assertFalse(ReminderTestScheduler.isSupportedAckField("Seen"));
        assertFalse(ReminderTestScheduler.isSupportedAckField("heard "));
        assertFalse(ReminderTestScheduler.isSupportedAckField("clicked"));
    }

    @Test
    public void idsTagsAndClickTargetMatchTheContract() {
        assertEquals(7302, ReminderTestScheduler.INSTANT_NOTIFICATION_ID);
        assertEquals(7303, ReminderTestScheduler.DELAYED_NOTIFICATION_ID);
        assertEquals("studyos-preview-core", ReminderTestScheduler.INSTANT_TAG_CORE);
        assertEquals("studyos-preview-aux", ReminderTestScheduler.INSTANT_TAG_AUX);
        assertEquals("studyos-test-delayed", ReminderTestScheduler.DELAYED_TAG);
        assertEquals("https://study.example.test/reminders", ReminderTestScheduler.remindersUrl());
        assertEquals("/reminders", ReminderTestScheduler.CLICK_TARGET);
        assertEquals("instant", ReminderTestScheduler.KIND_INSTANT);
        assertEquals("delayed", ReminderTestScheduler.KIND_DELAYED);
        assertEquals("posted", ReminderTestScheduler.OUTCOME_POSTED);
        assertEquals("notifications_disabled",
                ReminderTestScheduler.OUTCOME_NOTIFICATIONS_DISABLED);
        assertEquals("failed", ReminderTestScheduler.OUTCOME_FAILED);
    }

    @Test
    public void realReminderConstantsAreUntouched() {
        assertEquals(7301, ReminderChannels.CORE_NOTIFICATION_ID);
        assertEquals(7302, ReminderChannels.PREVIEW_NOTIFICATION_ID);
        assertEquals("studyos-preview-core", ReminderChannels.PREVIEW_TAG_CORE);
        assertEquals("studyos-preview-aux", ReminderChannels.PREVIEW_TAG_AUX);
    }
}
