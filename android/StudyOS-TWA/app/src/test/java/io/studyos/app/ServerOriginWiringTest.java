// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.After;
import org.junit.Before;
import org.junit.Test;

import io.studyos.app.bells.ReminderRuntime;
import io.studyos.app.bells.ReminderTestScheduler;
import io.studyos.app.coreonly.reminders.ClassroomLiveState;
import io.studyos.app.coreonly.reminders.ReminderRefreshPolicy;
import io.studyos.app.reminders.sync.ReminderWebBridge;

/**
 * Verifies that every native entry point derives its browser, notification, refresh and WebView
 * trust URL from the same runtime origin and follows a switch immediately.
 */
public class ServerOriginWiringTest {
    @Before
    public void resetBefore() {
        StudyServerConfig.initialize("https://first.example.test:8443", null);
    }

    @After
    public void resetAfter() {
        StudyServerConfig.initialize(StudyServerConfig.FALLBACK_ORIGIN, null);
    }

    @Test
    public void allNativeEntriesUseTheConfiguredOriginAndChangeTogether() {
        String first = "https://first.example.test:8443";
        assertEquals(first, StudyServerConfig.currentOrigin());
        assertEquals(first + "/", ReminderRuntime.rootUrl());
        assertEquals(first, ReminderRuntime.webOrigin());
        assertEquals(first + "/reminders", ReminderTestScheduler.remindersUrl());
        assertEquals(first, ClassroomLiveState.baseUrl());
        assertEquals(first + "/timetable", ClassroomLiveState.timetableUrl());
        assertEquals(first + "/", ClassroomLiveState.clickUrl(null, null));
        assertEquals(first + "/api/reminder-sync/snapshot", ReminderRefreshPolicy.snapshotUrl());
        assertEquals(first + "/api/reminder-sync/devices/current/revoke",
                ReminderRefreshPolicy.selfRevokeUrl());
        assertEquals(first, ReminderWebBridge.trustedOrigin());
        assertTrue(ReminderWebBridge.isTrustedOrigin("https", "first.example.test", 8443, null));
        assertFalse(ReminderWebBridge.isTrustedOrigin("https", "first.example.test", -1, null));
        assertTrue(StudyServerConfig.isTrustedUrl(first + "/today?session=1"));
        assertFalse(StudyServerConfig.isTrustedUrl("https://first.example.test/today"));

        StudyServerConfig.setOrigin("https://second.example.test/");
        String second = "https://second.example.test";
        assertEquals(second, StudyServerConfig.currentOrigin());
        assertEquals(second + "/", ReminderRuntime.rootUrl());
        assertEquals(second, ReminderRuntime.webOrigin());
        assertEquals(second + "/reminders", ReminderTestScheduler.remindersUrl());
        assertEquals(second, ClassroomLiveState.baseUrl());
        assertEquals(second + "/timetable", ClassroomLiveState.timetableUrl());
        assertEquals(second + "/", ClassroomLiveState.clickUrl(null, null));
        assertEquals(second + "/api/reminder-sync/snapshot", ReminderRefreshPolicy.snapshotUrl());
        assertEquals(second + "/api/reminder-sync/devices/current/revoke",
                ReminderRefreshPolicy.selfRevokeUrl());
        assertEquals(second, ReminderWebBridge.trustedOrigin());
        assertTrue(ReminderWebBridge.isTrustedOrigin("https", "second.example.test", -1, null));
        assertTrue(ReminderWebBridge.isTrustedOrigin("https", "second.example.test", 443, null));
        assertFalse(ReminderWebBridge.isTrustedOrigin("https", "first.example.test", 8443, null));
        assertTrue(StudyServerConfig.isTrustedUrl(second + "/reminders"));
        assertFalse(StudyServerConfig.isTrustedUrl(first + "/reminders"));
    }
}
