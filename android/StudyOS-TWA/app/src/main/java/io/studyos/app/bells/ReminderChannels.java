package io.studyos.app.bells;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.content.ContentResolver;
import android.content.Context;
import android.content.SharedPreferences;
import android.media.AudioAttributes;
import android.net.Uri;
import android.os.Build;

import androidx.annotation.Nullable;
import androidx.annotation.VisibleForTesting;

import io.studyos.app.R;

import org.json.JSONException;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.List;

/**
 * Notification channels and their two sound generations.
 *
 * <p>Android freezes channel sound/importance after creation and un-deletes a deleted id with its
 * old settings. v2 therefore uses new channel ids plus U4's original Radar-style chimes. A fresh
 * install starts on v2. An upgrade from D7 (v1):
 * <ul>
 *   <li>if v1 still matches D3's creation defaults, v2 is created and v1 is retired automatically;
 *   <li>if the user changed v1 (mute, lowered importance, custom sound, vibration, lights, DND,
 *       lockscreen, user-locked or demoted), v1 stays active untouched and v2 is not even created.
 *       The UI can then offer an explicit "use the new sound" action; it never switches silently.
 * </ul>
 * Deleting a channel never changes a user's preferences because v1 is only deleted when it was
 * provably untouched; otherwise it is kept (and, after an explicit switch, renamed as inactive).
 */
public final class ReminderChannels {
    private ReminderChannels() {}

    private static final Object LOCK = new Object();
    private static final String PREFS = "studyos_reminder_channel_state";
    private static final String KEY_CORE_ACTIVE = "coreActiveVersion";
    private static final String KEY_CORE_REASON = "coreMigrationReason";
    private static final String KEY_AUX_ACTIVE = "auxActiveVersion";
    private static final String KEY_AUX_REASON = "auxMigrationReason";

    /** D7 channel ids. Kept forever for existing installs; never created on a fresh install. */
    public static final String LEGACY_CORE_CHANNEL_ID = "studyos_class_core_v1";
    public static final String LEGACY_AUX_CHANNEL_ID = "studyos_class_aux_v1";
    /** U4 channel ids (the defaults on a fresh install). */
    public static final String CORE_CHANNEL_ID = "studyos_class_core_v2";
    public static final String AUX_CHANNEL_ID = "studyos_class_aux_v2";

    public static final int CORE_NOTIFICATION_ID = 7301;
    public static final int PREVIEW_NOTIFICATION_ID = 7302;
    public static final String PREVIEW_TAG_CORE = "studyos-preview-core";
    public static final String PREVIEW_TAG_AUX = "studyos-preview-aux";

    public static final String GAP_CORE_CHANNEL_MISSING = "CORE_CHANNEL_MISSING";
    public static final String GAP_CORE_CHANNEL_BLOCKED = "CORE_CHANNEL_BLOCKED";
    public static final String GAP_CORE_CHANNEL_SILENT = "CORE_CHANNEL_SILENT";
    public static final String GAP_CORE_CHANNEL_LOW = "CORE_CHANNEL_TOO_LOW_FOR_SOUND";
    public static final String GAP_AUX_CHANNEL_MISSING = "AUX_CHANNEL_MISSING";
    public static final String GAP_AUX_CHANNEL_BLOCKED = "AUX_CHANNEL_BLOCKED";
    public static final String GAP_AUX_CHANNEL_SILENT = "AUX_CHANNEL_SILENT";
    public static final String GAP_AUX_CHANNEL_LOW = "AUX_CHANNEL_TOO_LOW_FOR_SOUND";

    private static Context appContext(Context context) {
        Context app = context.getApplicationContext();
        return app == null ? context : app;
    }

    private static SharedPreferences prefs(Context context) {
        return appContext(context).getSharedPreferences(PREFS, Context.MODE_PRIVATE);
    }

    private static boolean isAuxiliary(@Nullable ReminderType type) {
        return type != null && type.auxiliary;
    }

    private static String legacyId(boolean auxiliary) {
        return auxiliary ? LEGACY_AUX_CHANNEL_ID : LEGACY_CORE_CHANNEL_ID;
    }

    private static String v2Id(boolean auxiliary) {
        return auxiliary ? AUX_CHANNEL_ID : CORE_CHANNEL_ID;
    }

    private static int legacyImportance(boolean auxiliary) {
        return auxiliary ? NotificationManager.IMPORTANCE_DEFAULT
                : NotificationManager.IMPORTANCE_HIGH;
    }

    private static int v2Importance(boolean auxiliary) {
        return legacyImportance(auxiliary);
    }

    private static String activeKey(boolean auxiliary) {
        return auxiliary ? KEY_AUX_ACTIVE : KEY_CORE_ACTIVE;
    }

    private static String reasonKey(boolean auxiliary) {
        return auxiliary ? KEY_AUX_REASON : KEY_CORE_REASON;
    }

    public static Uri coreSoundUri(Context context) {
        return resourceUri(context, R.raw.studyos_radar_core);
    }

    public static Uri auxSoundUri(Context context) {
        return resourceUri(context, R.raw.studyos_radar_aux);
    }

    public static Uri legacyCoreSoundUri(Context context) {
        return resourceUri(context, R.raw.studyos_core_chime);
    }

    public static Uri legacyAuxSoundUri(Context context) {
        return resourceUri(context, R.raw.studyos_aux_chime);
    }

    private static Uri legacySoundUri(Context context, boolean auxiliary) {
        return auxiliary ? legacyAuxSoundUri(context) : legacyCoreSoundUri(context);
    }

    private static Uri v2SoundUri(Context context, boolean auxiliary) {
        return auxiliary ? auxSoundUri(context) : coreSoundUri(context);
    }

    /**
     * Sound of the currently active generation: the new v2 chime, or the legacy chime when the
     * user kept a customized v1 channel. Used by the pre-Android-8 NotificationCompat fallback.
     */
    public static Uri soundUriFor(Context context, ReminderType type) {
        boolean auxiliary = isAuxiliary(type);
        return isUsingLegacy(context, auxiliary)
                ? legacySoundUri(context, auxiliary)
                : v2SoundUri(context, auxiliary);
    }

    private static boolean isUsingLegacy(Context context, boolean auxiliary) {
        ensureChannels(context);
        return ReminderChannelPolicy.ACTIVE_V1.equals(
                prefs(context).getString(activeKey(auxiliary), null));
    }

    /**
     * @return the channel id currently active for {@code type}: v2 on fresh/untouched installs,
     *         or v1 while a user-customized legacy channel is being preserved.
     */
    public static String channelIdFor(Context context, ReminderType type) {
        boolean auxiliary = isAuxiliary(type);
        ensureChannels(context);
        return activeChannelIdLocked(context, auxiliary);
    }

    /** @deprecated use {@link #channelIdFor(Context, ReminderType)}; kept for older call sites. */
    @Deprecated
    public static String channelIdFor(ReminderType type) {
        return isAuxiliary(type) ? AUX_CHANNEL_ID : CORE_CHANNEL_ID;
    }

    private static String activeChannelIdLocked(Context context, boolean auxiliary) {
        String active = prefs(context).getString(activeKey(auxiliary), null);
        return ReminderChannelPolicy.ACTIVE_V1.equals(active)
                ? legacyId(auxiliary) : v2Id(auxiliary);
    }

    private static Uri resourceUri(Context context, int resourceId) {
        return Uri.parse(ContentResolver.SCHEME_ANDROID_RESOURCE + "://"
                + context.getPackageName() + "/" + resourceId);
    }

    private static AudioAttributes soundAttributes() {
        return new AudioAttributes.Builder()
                .setUsage(AudioAttributes.USAGE_NOTIFICATION_EVENT)
                .setContentType(AudioAttributes.CONTENT_TYPE_SONIFICATION)
                .build();
    }

    /**
     * Creates/migrates channels. Idempotent and safe to call from any component. See the class
     * comment for the exact decision table; the pure decision logic lives in
     * {@link ReminderChannelPolicy}.
     */
    public static void ensureChannels(Context context) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) return;
        Context app = appContext(context);
        synchronized (LOCK) {
            NotificationManager manager = app.getSystemService(NotificationManager.class);
            if (manager == null || app == null) return;
            SharedPreferences prefs = prefs(app);
            ReminderChannelPolicy.Decision core = applySlot(app, manager, false,
                    prefs.getString(KEY_CORE_ACTIVE, null),
                    prefs.getString(KEY_CORE_REASON, null));
            ReminderChannelPolicy.Decision aux = applySlot(app, manager, true,
                    prefs.getString(KEY_AUX_ACTIVE, null),
                    prefs.getString(KEY_AUX_REASON, null));
            prefs.edit()
                    .putString(KEY_CORE_ACTIVE, core.activeVersion)
                    .putString(KEY_CORE_REASON, core.reason)
                    .putString(KEY_AUX_ACTIVE, aux.activeVersion)
                    .putString(KEY_AUX_REASON, aux.reason)
                    .apply();
        }
    }

    private static ReminderChannelPolicy.Decision applySlot(
            Context context, NotificationManager manager, boolean auxiliary,
            @Nullable String storedActive, @Nullable String storedReason) {
        String legacyId = legacyId(auxiliary);
        String v2Id = v2Id(auxiliary);
        NotificationChannel legacy = manager.getNotificationChannel(legacyId);
        NotificationChannel v2 = manager.getNotificationChannel(v2Id);
        String expectedLegacySound = legacySoundUri(context, auxiliary).toString();
        boolean legacyUntouched = legacy != null
                && ReminderChannelPolicy.isLegacyUntouched(snapshot(legacy),
                legacyImportance(auxiliary), expectedLegacySound);
        ReminderChannelPolicy.Decision decision = ReminderChannelPolicy.decide(
                legacy != null, v2 != null, storedActive, storedReason, legacyUntouched);

        if (decision.createV2 && v2 == null) {
            createV2Channel(context, manager, auxiliary);
            v2 = manager.getNotificationChannel(v2Id);
        }
        if (decision.retireUntouchedLegacy && legacy != null) {
            // Re-check immediately before deleting: only an untouched, unused v1 is removed.
            NotificationChannel current = manager.getNotificationChannel(legacyId);
            if (current != null && ReminderChannelPolicy.isLegacyUntouched(snapshot(current),
                    legacyImportance(auxiliary), expectedLegacySound)) {
                manager.deleteNotificationChannel(legacyId);
            }
        }
        if (ReminderChannelPolicy.ACTIVE_V1.equals(decision.activeVersion)
                && manager.getNotificationChannel(legacyId) == null) {
            // Defensive: the legacy channel vanished between decision and use. Never leave the
            // app pointing at a missing channel; fall back to creating v2.
            if (manager.getNotificationChannel(v2Id) == null) {
                createV2Channel(context, manager, auxiliary);
            }
            return new ReminderChannelPolicy.Decision(ReminderChannelPolicy.ACTIVE_V2,
                    ReminderChannelPolicy.REASON_LEGACY_MISSING, false, false, false);
        }
        return decision;
    }

    private static void createV2Channel(Context context, NotificationManager manager,
                                        boolean auxiliary) {
        String name = context.getString(auxiliary
                ? R.string.reminder_channel_aux_v2_name : R.string.reminder_channel_core_v2_name);
        String description = context.getString(auxiliary
                ? R.string.reminder_channel_aux_v2_desc
                : R.string.reminder_channel_core_v2_desc);
        NotificationChannel channel = new NotificationChannel(
                v2Id(auxiliary), name, v2Importance(auxiliary));
        channel.setDescription(description);
        channel.setSound(v2SoundUri(context, auxiliary), soundAttributes());
        channel.enableVibration(false);
        channel.setLockscreenVisibility(Notification.VISIBILITY_PRIVATE);
        manager.createNotificationChannel(channel);
    }

    /**
     * Renames a legacy channel the user explicitly stopped using. Calling
     * createNotificationChannel with an existing id only updates name/description; sound,
     * importance and all user settings remain intact (Android channel contract).
     */
    private static void markLegacyInactive(Context context, NotificationManager manager,
                                           boolean auxiliary) {
        String legacyId = legacyId(auxiliary);
        NotificationChannel legacy = manager.getNotificationChannel(legacyId);
        if (legacy == null) return;
        NotificationChannel renamed = new NotificationChannel(legacyId,
                context.getString(R.string.reminder_channel_legacy_retired_name),
                legacy.getImportance());
        renamed.setDescription(
                context.getString(R.string.reminder_channel_legacy_retired_desc));
        manager.createNotificationChannel(renamed);
    }

    /**
     * Explicit user action from the reminder settings UI: switch both generations to the new
     * sound even when the legacy channel was customized. The legacy channel is kept, renamed as
     * inactive and its settings are not modified; the new v2 channel uses system defaults, so the
     * UI must tell the user to re-check mute/volume choices on the new channel.
     */
    public static boolean upgradeToNewChannels(Context context) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) return false;
        ensureChannels(context);
        Context app = appContext(context);
        synchronized (LOCK) {
            NotificationManager manager = app.getSystemService(NotificationManager.class);
            if (manager == null) return false;
            for (boolean auxiliary : new boolean[]{false, true}) {
                if (manager.getNotificationChannel(v2Id(auxiliary)) == null) {
                    createV2Channel(app, manager, auxiliary);
                }
                if (manager.getNotificationChannel(v2Id(auxiliary)) == null) return false;
                markLegacyInactive(app, manager, auxiliary);
            }
            prefs(app).edit()
                    .putString(KEY_CORE_ACTIVE, ReminderChannelPolicy.ACTIVE_V2)
                    .putString(KEY_CORE_REASON, ReminderChannelPolicy.REASON_USER_UPGRADED)
                    .putString(KEY_AUX_ACTIVE, ReminderChannelPolicy.ACTIVE_V2)
                    .putString(KEY_AUX_REASON, ReminderChannelPolicy.REASON_USER_UPGRADED)
                    .apply();
            return true;
        }
    }

    /** True while at least one slot still uses a user-customized legacy channel. */
    public static boolean isUpgradeAvailable(Context context) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) return false;
        ensureChannels(context);
        Context app = appContext(context);
        SharedPreferences p = prefs(app);
        return ReminderChannelPolicy.ACTIVE_V1.equals(p.getString(KEY_CORE_ACTIVE, null))
                || ReminderChannelPolicy.ACTIVE_V1.equals(p.getString(KEY_AUX_ACTIVE, null));
    }

    private static ReminderChannelPolicy.ChannelSnapshot snapshot(NotificationChannel channel) {
        boolean userSetImportance = false;
        boolean userSetSound = false;
        boolean demoted = false;
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            userSetImportance = channel.hasUserSetImportance();
            userSetSound = channel.hasUserSetSound();
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            demoted = channel.isDemoted();
        }
        Uri sound = channel.getSound();
        return new ReminderChannelPolicy.ChannelSnapshot(
                channel.getImportance(),
                sound == null ? null : sound.toString(),
                channel.shouldVibrate(),
                channel.shouldShowLights(),
                channel.canBypassDnd(),
                channel.getGroup(),
                channel.getLockscreenVisibility(),
                userSetImportance,
                userSetSound,
                demoted);
    }

    public static final class ChannelInfo {
        public final boolean supported;
        public final boolean exists;
        public final boolean blocked;
        public final int importance;
        public final String soundUri;
        public final boolean soundPresent;
        public final String id;
        public final String version;
        public final String migrationReason;
        public final boolean legacyCustomized;
        public final boolean legacyExists;

        ChannelInfo(boolean supported, boolean exists, boolean blocked, int importance,
                    String soundUri, boolean soundPresent, String id, String version,
                    String migrationReason, boolean legacyCustomized, boolean legacyExists) {
            this.supported = supported;
            this.exists = exists;
            this.blocked = blocked;
            this.importance = importance;
            this.soundUri = soundUri;
            this.soundPresent = soundPresent;
            this.id = id;
            this.version = version;
            this.migrationReason = migrationReason;
            this.legacyCustomized = legacyCustomized;
            this.legacyExists = legacyExists;
        }

        public String reasonGap(String prefix) {
            if (!supported) return null;
            if (!exists) return prefix + "_CHANNEL_MISSING";
            if (importance == NotificationManager.IMPORTANCE_NONE) return prefix + "_CHANNEL_BLOCKED";
            if (importance < NotificationManager.IMPORTANCE_DEFAULT) return prefix + "_CHANNEL_TOO_LOW_FOR_SOUND";
            if (!soundPresent) return prefix + "_CHANNEL_SILENT";
            return null;
        }
    }

    public static ChannelInfo channelInfo(Context context, ReminderType type) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) {
            Uri fallbackSound = soundUriFor(context, type);
            return new ChannelInfo(false, true, false, -1, fallbackSound.toString(), true,
                    isAuxiliary(type) ? AUX_CHANNEL_ID : CORE_CHANNEL_ID,
                    ReminderChannelPolicy.ACTIVE_V2, null, false, false);
        }
        ensureChannels(context);
        Context app = appContext(context);
        boolean auxiliary = isAuxiliary(type);
        NotificationManager manager = app.getSystemService(NotificationManager.class);
        String activeId = activeChannelIdLocked(app, auxiliary);
        NotificationChannel channel = manager == null ? null
                : manager.getNotificationChannel(activeId);
        SharedPreferences p = prefs(app);
        String active = p.getString(activeKey(auxiliary), null);
        String reason = p.getString(reasonKey(auxiliary), null);
        NotificationChannel legacy = manager == null ? null
                : manager.getNotificationChannel(legacyId(auxiliary));
        boolean legacyCustomized = legacy != null
                && !ReminderChannelPolicy.isLegacyUntouched(snapshot(legacy),
                legacyImportance(auxiliary), legacySoundUri(app, auxiliary).toString());
        if (channel == null) {
            return new ChannelInfo(true, false, true, NotificationManager.IMPORTANCE_NONE,
                    soundUriFor(context, type).toString(), false, activeId,
                    ReminderChannelPolicy.ACTIVE_V1.equals(active)
                            ? ReminderChannelPolicy.ACTIVE_V1 : ReminderChannelPolicy.ACTIVE_V2,
                    reason, legacyCustomized, legacy != null);
        }
        Uri sound = channel.getSound();
        return new ChannelInfo(true, true,
                channel.getImportance() == NotificationManager.IMPORTANCE_NONE,
                channel.getImportance(),
                sound == null ? "" : sound.toString(),
                sound != null,
                activeId,
                ReminderChannelPolicy.ACTIVE_V1.equals(active)
                        ? ReminderChannelPolicy.ACTIVE_V1 : ReminderChannelPolicy.ACTIVE_V2,
                reason,
                legacyCustomized,
                legacy != null);
    }

    /** Channel-related functional gaps. Read-only; never changes a channel's settings. */
    public static List<String> gaps(Context context) {
        List<String> gaps = new ArrayList<>();
        String core = channelInfo(context, ReminderType.CLASS_START).reasonGap("CORE");
        if (core != null) gaps.add(core);
        String aux = channelInfo(context, ReminderType.WRAP_UP).reasonGap("AUX");
        if (aux != null) gaps.add(aux);
        return gaps;
    }

    /** Status for the settings UI: active ids, migration reasons and legacy-customization flag. */
    public static JSONObject stateJson(Context context) throws JSONException {
        ensureChannels(context);
        Context app = appContext(context);
        JSONObject out = new JSONObject();
        out.put("styleName", "StudyOS 原创雷达风格铃声");
        out.put("core", slotStateJson(app, false));
        out.put("aux", slotStateJson(app, true));
        out.put("upgradeAvailable", isUpgradeAvailable(app));
        return out;
    }

    private static JSONObject slotStateJson(Context app, boolean auxiliary) throws JSONException {
        SharedPreferences p = prefs(app);
        NotificationManager manager = app.getSystemService(NotificationManager.class);
        String active = p.getString(activeKey(auxiliary), null);
        String reason = p.getString(reasonKey(auxiliary), null);
        NotificationChannel legacy = manager == null ? null
                : manager.getNotificationChannel(legacyId(auxiliary));
        boolean legacyUntouched = legacy != null
                && ReminderChannelPolicy.isLegacyUntouched(snapshot(legacy),
                legacyImportance(auxiliary), legacySoundUri(app, auxiliary).toString());
        JSONObject slot = new JSONObject();
        slot.put("activeVersion", ReminderChannelPolicy.ACTIVE_V1.equals(active)
                ? ReminderChannelPolicy.ACTIVE_V1 : ReminderChannelPolicy.ACTIVE_V2);
        slot.put("activeChannelId", activeChannelIdLocked(app, auxiliary));
        slot.put("legacyChannelId", legacyId(auxiliary));
        slot.put("legacyExists", legacy != null);
        slot.put("legacyCustomized", legacy != null && !legacyUntouched);
        slot.put("reason", reason);
        return slot;
    }

    // ---------------------------------------------------------------------------------------
    // Test helpers. They deliberately never run in production paths.
    // ---------------------------------------------------------------------------------------

    /**
     * Deletes both generations and clears the persisted selection. Note Android un-deletes a
     * deleted id with its old settings when it is recreated, so tests that need true
     * fresh-install channel settings must also clear app data (pm clear/uninstall).
     */
    @VisibleForTesting
    public static void resetForTests(Context context) {
        if (context == null) return;
        Context app = appContext(context);
        synchronized (LOCK) {
            prefs(app).edit().clear().apply();
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                NotificationManager manager = app.getSystemService(NotificationManager.class);
                if (manager != null) {
                    manager.deleteNotificationChannel(LEGACY_CORE_CHANNEL_ID);
                    manager.deleteNotificationChannel(LEGACY_AUX_CHANNEL_ID);
                    manager.deleteNotificationChannel(CORE_CHANNEL_ID);
                    manager.deleteNotificationChannel(AUX_CHANNEL_ID);
                }
            }
        }
    }

    /** Recreates D3's exact legacy channel definitions (untouched) for migration tests. */
    @VisibleForTesting
    public static void createLegacyDefaultsForTests(Context context) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) return;
        Context app = appContext(context);
        synchronized (LOCK) {
            NotificationManager manager = app.getSystemService(NotificationManager.class);
            if (manager == null) return;
            for (boolean auxiliary : new boolean[]{false, true}) {
                if (manager.getNotificationChannel(legacyId(auxiliary)) != null) continue;
                String name = app.getString(auxiliary
                        ? R.string.reminder_channel_aux_name
                        : R.string.reminder_channel_core_name);
                String description = app.getString(auxiliary
                        ? R.string.reminder_channel_aux_desc
                        : R.string.reminder_channel_core_desc);
                NotificationChannel channel = new NotificationChannel(
                        legacyId(auxiliary), name, legacyImportance(auxiliary));
                channel.setDescription(description);
                channel.setSound(legacySoundUri(app, auxiliary), soundAttributes());
                channel.enableVibration(false);
                channel.setLockscreenVisibility(Notification.VISIBILITY_PRIVATE);
                manager.createNotificationChannel(channel);
            }
        }
    }

    @VisibleForTesting
    public static boolean isLegacyChannelUntouched(Context context, ReminderType type) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) return false;
        Context app = appContext(context);
        boolean auxiliary = isAuxiliary(type);
        NotificationManager manager = app.getSystemService(NotificationManager.class);
        NotificationChannel legacy = manager == null ? null
                : manager.getNotificationChannel(legacyId(auxiliary));
        return legacy != null && ReminderChannelPolicy.isLegacyUntouched(snapshot(legacy),
                legacyImportance(auxiliary), legacySoundUri(app, auxiliary).toString());
    }

    @VisibleForTesting
    public static void clearPersistedStateForTests(Context context) {
        prefs(appContext(context)).edit().clear().apply();
    }
}
