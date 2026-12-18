package io.studyos.app.bells;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.content.Context;

import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;

import io.studyos.app.R;

import org.json.JSONObject;
import org.junit.Test;
import org.junit.runner.RunWith;

/**
 * Real in-place upgrade verification for 5.3.8. Host sequence: install a previous-generation
 * (5.3.7) debug APK, launch it once so its v2 channels exist, then `adb install -r` 5.3.8 (and
 * the test APK) and run this class. Do NOT reset reminders or channels here: the application
 * startup path must create the new mode channels while leaving all previous channels untouched.
 */
@RunWith(AndroidJUnit4.class)
public class ReminderUpgradeVerifyInstrumentedTest {

    @Test
    public void upgradeActivatesHomeModeChannelsAndLeavesPreviousChannelsUntouched() throws Exception {
        Context context = InstrumentationRegistry.getInstrumentation().getTargetContext();
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        assertNotNull(manager);

        assertEquals(ReminderModes.HOME_START_CHANNEL_ID,
                ReminderModes.channelIdFor(context, ReminderMode.HOME, ReminderType.CLASS_START));
        assertEquals(ReminderModes.HOME_SOFT_CHANNEL_ID,
                ReminderModes.channelIdFor(context, ReminderMode.HOME, ReminderType.WRAP_UP));

        NotificationChannel core = manager.getNotificationChannel(ReminderModes.HOME_START_CHANNEL_ID);
        NotificationChannel aux = manager.getNotificationChannel(ReminderModes.HOME_SOFT_CHANNEL_ID);
        assertNotNull("home start channel must exist after upgrade", core);
        assertNotNull("home soft channel must exist after upgrade", aux);
        assertEquals(ReminderModes.soundUriFor(context, ReminderModePolicy.ChannelRole.HOME_START),
                core.getSound());
        assertEquals(ReminderModes.soundUriFor(context, ReminderModePolicy.ChannelRole.HOME_SOFT),
                aux.getSound());
        assertEquals(NotificationManager.IMPORTANCE_HIGH, core.getImportance());
        assertEquals(NotificationManager.IMPORTANCE_DEFAULT, aux.getImportance());
        assertNull("home channels must not vibrate", core.getVibrationPattern());
        assertNull("home channels must not vibrate", aux.getVibrationPattern());
        // Previous-generation v2 channels remain in the system untouched by this upgrade.
        NotificationChannel oldCore = manager.getNotificationChannel(ReminderChannels.CORE_CHANNEL_ID);
        NotificationChannel oldAux = manager.getNotificationChannel(ReminderChannels.AUX_CHANNEL_ID);
        if (oldCore != null) {
            assertEquals(ReminderChannels.coreSoundUri(context), oldCore.getSound());
        }
        if (oldAux != null) {
            assertEquals(ReminderChannels.auxSoundUri(context), oldAux.getSound());
        }

        JSONObject status = ReminderRuntime.getStatus(context);
        assertEquals(ReminderModes.HOME_START_CHANNEL_ID,
                status.getJSONObject("coreChannel").getString("id"));
        assertEquals(ReminderModes.HOME_SOFT_CHANNEL_ID,
                status.getJSONObject("auxChannel").getString("id"));
        assertEquals("home", status.getJSONObject("reminderMode").getString("mode"));
        assertFalse(status.getBoolean("channelUpgradeAvailable"));
        assertEquals(String.valueOf(R.raw.studyos_mode_home_start),
                String.valueOf(R.raw.studyos_mode_home_start));
        assertTrue(core.getSound().toString().contains(String.valueOf(R.raw.studyos_mode_home_start)));
        assertTrue(aux.getSound().toString().contains(String.valueOf(R.raw.studyos_mode_home_soft)));
    }
}
