package io.studyos.app.bells;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.content.Context;
import android.net.Uri;

import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;

import io.studyos.app.R;

import org.json.JSONObject;
import org.junit.Test;
import org.junit.runner.RunWith;

/**
 * U4 upgrade/customization test. Run this class only after a clean install (or `pm clear`) so the
 * legacy channel ids have no stored system settings from an earlier run. It simulates a user who
 * customized the legacy core channel's sound while leaving the legacy auxiliary channel at its
 * defaults; Android Settings UI cannot be driven from here, so the state is injected through the
 * same public NotificationChannel fields the system exposes:
 *
 *  - customized core v1 (custom sound) must stay active, v2 core must NOT be created;
 *  - untouched aux v1 must migrate to v2;
 *  - the explicit "use new sound" action then creates v2, switches both, and keeps the old core
 *    channel with its custom sound/importance intact (renamed inactive).
 */
@RunWith(AndroidJUnit4.class)
public class ReminderChannelMigrationInstrumentedTest {

    @Test
    public void customizedLegacyChannelIsKeptAndExplicitUpgradePreservesIt() throws Exception {
        Context context = InstrumentationRegistry.getInstrumentation().getTargetContext();
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        assertNotNull(manager);

        // Starting point is a fresh U4 process start, which created only v2 channels. Remove
        // that selection and the v2 channels so a legacy v1 install can be simulated.
        ReminderChannels.clearPersistedStateForTests(context);
        manager.deleteNotificationChannel(ReminderChannels.CORE_CHANNEL_ID);
        manager.deleteNotificationChannel(ReminderChannels.AUX_CHANNEL_ID);
        assertNull(manager.getNotificationChannel(ReminderChannels.CORE_CHANNEL_ID));
        assertNull(manager.getNotificationChannel(ReminderChannels.AUX_CHANNEL_ID));

        // The legacy core channel gets a custom sound (the legacy auxiliary chime) while aux
        // stays exactly at D7's defaults (created by the test helper).
        Uri customSound = ReminderChannels.legacyAuxSoundUri(context);
        NotificationChannel customCore = new NotificationChannel(
                ReminderChannels.LEGACY_CORE_CHANNEL_ID, "我的自定义课程铃",
                NotificationManager.IMPORTANCE_HIGH);
        customCore.setSound(customSound, null);
        customCore.enableVibration(false);
        customCore.setLockscreenVisibility(Notification.VISIBILITY_PRIVATE);
        manager.createNotificationChannel(customCore);
        ReminderChannels.createLegacyDefaultsForTests(context);
        assertNotNull(manager.getNotificationChannel(ReminderChannels.LEGACY_CORE_CHANNEL_ID));
        assertNotNull(manager.getNotificationChannel(ReminderChannels.LEGACY_AUX_CHANNEL_ID));
        assertTrue(ReminderChannels.isLegacyChannelUntouched(context, ReminderType.WRAP_UP));

        ReminderChannels.ensureChannels(context);

        // Core: user customization kept, no v2 channel created.
        assertEquals(ReminderChannels.LEGACY_CORE_CHANNEL_ID,
                ReminderChannels.channelIdFor(context, ReminderType.CLASS_START));
        assertNull("v2 core must not be created while a customized v1 is preserved",
                manager.getNotificationChannel(ReminderChannels.CORE_CHANNEL_ID));
        NotificationChannel keptCore = manager.getNotificationChannel(
                ReminderChannels.LEGACY_CORE_CHANNEL_ID);
        assertNotNull(keptCore);
        assertEquals(customSound, keptCore.getSound());
        assertEquals(NotificationManager.IMPORTANCE_HIGH, keptCore.getImportance());

        // Aux: untouched legacy migrates automatically; untouched legacy channel is retired.
        assertEquals(ReminderChannels.AUX_CHANNEL_ID,
                ReminderChannels.channelIdFor(context, ReminderType.WRAP_UP));
        NotificationChannel auxV2 = manager.getNotificationChannel(ReminderChannels.AUX_CHANNEL_ID);
        assertNotNull(auxV2);
        assertEquals(ReminderChannels.auxSoundUri(context), auxV2.getSound());
        assertEquals(NotificationManager.IMPORTANCE_DEFAULT, auxV2.getImportance());
        assertNull("untouched legacy aux channel should be retired after migration",
                manager.getNotificationChannel(ReminderChannels.LEGACY_AUX_CHANNEL_ID));

        // The previous-generation channel selection logic is still intact for its own migration
        // state; current runtime status is deliberately on the new mode-aware channels.
        JSONObject legacy = ReminderChannels.stateJson(context);
        assertEquals("v1", legacy.getJSONObject("core").getString("activeVersion"));
        assertEquals(ReminderChannelPolicy.REASON_LEGACY_CUSTOMIZED,
                legacy.getJSONObject("core").getString("reason"));
        assertTrue(legacy.getJSONObject("core").getBoolean("legacyCustomized"));
        assertEquals("v2", legacy.getJSONObject("aux").getString("activeVersion"));
        assertEquals(ReminderChannelPolicy.REASON_LEGACY_MIGRATED,
                legacy.getJSONObject("aux").getString("reason"));
        assertTrue(legacy.getBoolean("upgradeAvailable"));
        JSONObject status = ReminderRuntime.getStatus(context);
        assertEquals(ReminderModes.HOME_START_CHANNEL_ID,
                status.getJSONObject("coreChannel").getString("id"));
        assertEquals("home", status.getJSONObject("reminderMode").getString("mode"));
        assertFalse(status.getBoolean("channelUpgradeAvailable"));

        // Explicit user action: create v2 core, switch both, keep the old customized channel.
        assertTrue(ReminderChannels.upgradeToNewChannels(context));
        assertEquals(ReminderChannels.CORE_CHANNEL_ID,
                ReminderChannels.channelIdFor(context, ReminderType.CLASS_START));
        assertEquals(ReminderChannels.AUX_CHANNEL_ID,
                ReminderChannels.channelIdFor(context, ReminderType.WRAP_UP));
        assertTrue("idempotent", ReminderChannels.upgradeToNewChannels(context));

        NotificationChannel coreV2 = manager.getNotificationChannel(ReminderChannels.CORE_CHANNEL_ID);
        assertNotNull(coreV2);
        assertEquals(ReminderChannels.coreSoundUri(context), coreV2.getSound());
        assertEquals(NotificationManager.IMPORTANCE_HIGH, coreV2.getImportance());
        assertFalse(coreV2.shouldVibrate());

        NotificationChannel retiredCore = manager.getNotificationChannel(
                ReminderChannels.LEGACY_CORE_CHANNEL_ID);
        assertNotNull("customized legacy channel is kept, not deleted", retiredCore);
        assertEquals("old settings must survive the explicit switch",
                customSound, retiredCore.getSound());
        assertEquals(NotificationManager.IMPORTANCE_HIGH, retiredCore.getImportance());
        assertEquals(context.getString(R.string.reminder_channel_legacy_retired_name),
                String.valueOf(retiredCore.getName()));

        legacy = ReminderChannels.stateJson(context);
        assertEquals("v2", legacy.getJSONObject("core").getString("activeVersion"));
        assertEquals(ReminderChannelPolicy.REASON_USER_UPGRADED,
                legacy.getJSONObject("core").getString("reason"));
        assertEquals("v2", legacy.getJSONObject("aux").getString("activeVersion"));
        assertFalse(legacy.getBoolean("upgradeAvailable"));
        status = ReminderRuntime.getStatus(context);
        assertEquals(ReminderModes.HOME_START_CHANNEL_ID,
                status.getJSONObject("coreChannel").getString("id"));
        assertFalse(status.getBoolean("channelUpgradeAvailable"));
    }
}
