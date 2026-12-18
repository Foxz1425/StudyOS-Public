// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertSame;
import static org.junit.Assert.assertTrue;

import android.content.Context;

import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;

import io.studyos.app.bells.ReminderTestScheduler;

import org.junit.After;
import org.junit.Before;
import org.junit.Test;
import org.junit.runner.RunWith;

import java.util.Arrays;
import java.util.HashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;

/**
 * Instrumentation checks for the native shell status payload and shell-listener ownership.
 * Does not launch the Activity or WebView.
 */
@RunWith(AndroidJUnit4.class)
public class ReminderIntegrationShellStatusInstrumentedTest {
    private static final Set<String> TEST_FIELDS = new HashSet<>(Arrays.asList(
            "pending", "delayedAtEpochMs", "delaySeconds", "lastKind", "planAtEpochMs",
            "triggerAtEpochMs", "postedAtEpochMs", "systemActiveAtEpochMs",
            "userSawAtEpochMs", "userHeardAtEpochMs", "clickAtEpochMs", "clickTarget",
            "outcome", "notificationId", "tag"));

    private Context app;

    @Before
    public void setUp() {
        app = InstrumentationRegistry.getInstrumentation().getTargetContext();
        ReminderIntegration.install(app);
        ReminderIntegration.setShellListener(null);
    }

    @After
    public void tearDown() {
        ReminderIntegration.setShellListener(null);
    }

    @Test
    @SuppressWarnings("unchecked")
    public void shellStatusHasAllStatusSectionsExactTestFieldsAndNoSecrets() throws Exception {
        Map<String, Object> status =
                ReminderIntegration.shellStatus(app, System.currentTimeMillis());
        assertNotNull(status);
        assertEquals(new HashSet<>(Arrays.asList(
                        "native", "sync", "background", "audibility", "test")),
                status.keySet());
        for (String key : status.keySet()) {
            assertTrue(key + " must be a nested map", status.get(key) instanceof Map);
        }
        Map<String, Object> test = (Map<String, Object>) status.get("test");
        assertEquals("test map must contain exactly the CONTRACT fields",
                TEST_FIELDS, test.keySet());
        assertEquals("shellStatus.test must match ReminderTestScheduler.status",
                ReminderTestScheduler.status(app), test);
        assertNoSecretKeysOrTokenValues(status);

        Map<String, Object> background = (Map<String, Object>) status.get("background");
        assertTrue(background.containsKey("credentialPresent"));
        assertFalse(background.containsKey("token"));
    }

    @Test
    public void clearShellListenerOnlyClearsTheCurrentListener() {
        ReminderIntegration.ShellListener first = new ReminderIntegration.ShellListener() {
            @Override
            public void onOpenNative(String target) {}

            @Override
            public void onMotionActiveChanged(boolean active) {}
        };
        ReminderIntegration.ShellListener second = new ReminderIntegration.ShellListener() {
            @Override
            public void onOpenNative(String target) {}

            @Override
            public void onMotionActiveChanged(boolean active) {}
        };
        ReminderIntegration.setShellListener(first);
        assertSame(first, ReminderIntegration.shellListenerForTests());
        ReminderIntegration.setShellListener(second);
        assertSame(second, ReminderIntegration.shellListenerForTests());
        ReminderIntegration.clearShellListener(first);
        assertSame("an old Activity must not clear the newer listener", second,
                ReminderIntegration.shellListenerForTests());
        ReminderIntegration.clearShellListener(second);
        assertNull(ReminderIntegration.shellListenerForTests());
        ReminderIntegration.clearShellListener(second);
        assertNull(ReminderIntegration.shellListenerForTests());
    }

    private static void assertNoSecretKeysOrTokenValues(Object value) {
        if (value instanceof Map) {
            for (Map.Entry<?, ?> entry : ((Map<?, ?>) value).entrySet()) {
                String key = String.valueOf(entry.getKey()).toLowerCase(Locale.US);
                assertFalse("secret-looking key in status: " + key,
                        key.contains("token") || key.contains("ciphertext")
                                || key.contains("secret") || key.equals("iv"));
                assertNoSecretKeysOrTokenValues(entry.getValue());
            }
        } else if (value instanceof List) {
            for (Object item : (List<?>) value) assertNoSecretKeysOrTokenValues(item);
        } else if (value instanceof CharSequence) {
            assertFalse("a device token must never appear in status",
                    value.toString().contains("srd_"));
        }
    }
}
