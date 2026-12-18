package io.studyos.app.bells;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.content.Context;
import android.content.SharedPreferences;
import android.media.AudioAttributes;
import android.net.Uri;
import android.os.Build;

import androidx.annotation.Nullable;
import androidx.annotation.VisibleForTesting;

import io.studyos.app.R;

import java.util.ArrayList;
import java.util.List;

/**
 * Persisted reminder mode/scope plus seven independent notification channels.
 *
 * <p>Older v1/v2 channels are never created, modified, renamed or deleted here. That deliberately
 * preserves any user customisation on those channels. The new channels use fixed ids that have
 * never shipped before; an existing channel is skipped on every ensure pass, because Android does
 * not allow the app to overwrite user-edited channel behaviour.
 *
 * <p>Switching a mode writes only this small preference file. It never calls
 * {@link ReminderRuntime#applyPlan}, never schedules/cancels an alarm and never posts a
 * notification. Alarms resolve the current effective mode at delivery time, so a switch is
 * effective immediately for every already-registered event.
 */
public final class ReminderModes {
    private ReminderModes() {}

    private static final Object LOCK = new Object();
    private static final String PREFS = "studyos_reminder_modes";
    private static final String KEY_MODE = "mode";
    private static final String KEY_SCOPE = "scope";
    private static final String KEY_EXPIRES = "expiresAtEpochMs";
    private static final String KEY_UPDATED = "updatedAtEpochMs";

    public static final String HOME_START_CHANNEL_ID = "studyos_mode_home_start_v3";
    public static final String HOME_END_CHANNEL_ID = "studyos_mode_home_end_v3";
    public static final String HOME_SOFT_CHANNEL_ID = "studyos_mode_home_soft_v3";
    public static final String LIBRARY_DOUBLE_CHANNEL_ID = "studyos_mode_library_double_v1";
    public static final String LIBRARY_SINGLE_CHANNEL_ID = "studyos_mode_library_single_v1";
    public static final String LIBRARY_QUIET_CHANNEL_ID = "studyos_mode_library_quiet_v1";
    public static final String SILENT_VISUAL_CHANNEL_ID = "studyos_mode_silent_visual_v1";

    private static Context app(Context context) {
        Context application = context.getApplicationContext();
        return application == null ? context : application;
    }

    private static SharedPreferences prefs(Context context) {
        return app(context).getSharedPreferences(PREFS, Context.MODE_PRIVATE);
    }

    /** Immutable, already-expiry-resolved state. */
    public static final class State {
        public final ReminderMode mode;
        public final String scope;
        public final long expiresAtEpochMs;
        public final long updatedAtEpochMs;
        public final boolean expiredOverride;

        State(ReminderMode mode, String scope, long expiresAtEpochMs, long updatedAtEpochMs,
              boolean expiredOverride) {
            this.mode = mode;
            this.scope = scope;
            this.expiresAtEpochMs = expiresAtEpochMs;
            this.updatedAtEpochMs = updatedAtEpochMs;
            this.expiredOverride = expiredOverride;
        }
    }

    public static State current(Context context, long now) {
        SharedPreferences p = prefs(context);
        ReminderModePolicy.Resolved resolved = ReminderModePolicy.resolve(
                p.getString(KEY_MODE, null),
                p.getString(KEY_SCOPE, null),
                p.getLong(KEY_EXPIRES, 0L),
                now);
        return new State(resolved.mode, resolved.scope, resolved.expiresAtEpochMs,
                p.getLong(KEY_UPDATED, 0L), resolved.expiredOverride);
    }

    /** Current effective mode only, used at notification delivery time. */
    public static ReminderMode currentMode(Context context, long now) {
        return current(context, now).mode;
    }

    /**
     * Persists an explicit user choice and makes sure the new channels exist. Returns false only
     * when the preference commit fails; input validation happens in the bridge and host too.
     */
    public static boolean select(Context context, @Nullable String mode, @Nullable String scope,
                                 long now) {
        if (!ReminderModePolicy.isMode(mode) || !ReminderModePolicy.isScope(scope)) return false;
        Context application = app(context);
        long expiresAt = ReminderModePolicy.SCOPE_TODAY.equals(scope)
                ? ReminderModePolicy.nextShanghaiBoundary(now) : 0L;
        synchronized (LOCK) {
            boolean saved = prefs(application).edit()
                    .putString(KEY_MODE, mode)
                    .putString(KEY_SCOPE, scope)
                    .putLong(KEY_EXPIRES, expiresAt)
                    .putLong(KEY_UPDATED, now)
                    .commit();
            if (!saved) return false;
            ensureChannels(application);
            return true;
        }
    }

    public static boolean select(Context context, ReminderMode mode, String scope, long now) {
        return mode != null && select(context, mode.wireName, scope, now);
    }

    public static String channelId(ReminderModePolicy.ChannelRole role) {
        switch (role) {
            case HOME_START: return HOME_START_CHANNEL_ID;
            case HOME_END: return HOME_END_CHANNEL_ID;
            case HOME_SOFT: return HOME_SOFT_CHANNEL_ID;
            case LIBRARY_DOUBLE: return LIBRARY_DOUBLE_CHANNEL_ID;
            case LIBRARY_SINGLE: return LIBRARY_SINGLE_CHANNEL_ID;
            case LIBRARY_QUIET: return LIBRARY_QUIET_CHANNEL_ID;
            case SILENT_VISUAL:
            default: return SILENT_VISUAL_CHANNEL_ID;
        }
    }

    public static String channelIdFor(Context context, ReminderMode mode, ReminderType type) {
        String resolved = resolveChannelId(app(context), ReminderModePolicy.channelRoleFor(mode, type));
        return resolved == null
                ? channelId(ReminderModePolicy.channelRoleFor(mode, type)) : resolved;
    }

    public static String channelIdFor(Context context, ReminderType type) {
        return channelIdFor(context, currentMode(context, System.currentTimeMillis()), type);
    }

    @Nullable
    public static Uri soundUriFor(Context context, ReminderModePolicy.ChannelRole role) {
        if (!ReminderModePolicy.isAudibleChannel(role)) return null;
        int resource = R.raw.studyos_mode_home_soft;
        if (role == ReminderModePolicy.ChannelRole.HOME_START) {
            resource = R.raw.studyos_mode_home_start;
        } else if (role == ReminderModePolicy.ChannelRole.HOME_END) {
            resource = R.raw.studyos_mode_home_end;
        }
        return Uri.parse(android.content.ContentResolver.SCHEME_ANDROID_RESOURCE + "://"
                + app(context).getPackageName() + "/" + resource);
    }

    @Nullable
    public static Uri soundUriFor(Context context, ReminderMode mode, ReminderType type) {
        return soundUriFor(context, ReminderModePolicy.channelRoleFor(mode, type));
    }

    private static AudioAttributes soundAttributes() {
        return new AudioAttributes.Builder()
                .setUsage(AudioAttributes.USAGE_NOTIFICATION_EVENT)
                .setContentType(AudioAttributes.CONTENT_TYPE_SONIFICATION)
                .build();
    }

    /**
     * Creates the seven fixed-id channels once. Existing channels are skipped untouched, so user
     * sound/vibration/importance customisations survive every mode switch, update and reboot.
     */
    public static void ensureChannels(Context context) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) return;
        Context application = app(context);
        synchronized (LOCK) {
            NotificationManager manager = application.getSystemService(NotificationManager.class);
            if (manager == null) return;
            for (ReminderModePolicy.ChannelRole role : ReminderModePolicy.ChannelRole.values()) {
                String id = channelId(role);
                if (manager.getNotificationChannel(id) != null) continue;
                createChannel(application, manager, role, id, channelName(application, role));
            }
        }
    }

    /** Creates one channel definition with explicit, mode-specific sound/vibration behaviour. */
    private static void createChannel(Context application, NotificationManager manager,
                                      ReminderModePolicy.ChannelRole role, String id,
                                      String name) {
        if (manager.getNotificationChannel(id) != null) return;
        NotificationChannel channel = new NotificationChannel(id, name, channelImportance(role));
        channel.setDescription(channelDescription(application, role));
        if (ReminderModePolicy.isAudibleChannel(role)) {
            channel.setSound(soundUriFor(application, role), soundAttributes());
            channel.enableVibration(false);
        } else {
            // Explicit null sound + no vibration is the library/silent invariant. Library
            // vibration channels opt in below with a very short pulse pattern only.
            channel.setSound(null, null);
            long[] pattern = ReminderModePolicy.vibrationPattern(role);
            if (pattern != null) {
                channel.enableVibration(true);
                channel.setVibrationPattern(pattern);
            } else {
                channel.enableVibration(false);
            }
            channel.setBypassDnd(false);
        }
        channel.setLockscreenVisibility(Notification.VISIBILITY_PRIVATE);
        manager.createNotificationChannel(channel);
    }

    private static boolean isSafeNonHomeChannel(ReminderModePolicy.ChannelRole role,
                                                @Nullable NotificationChannel channel) {
        if (channel == null) return false;
        if (channel.getSound() != null) return false;
        if (role == ReminderModePolicy.ChannelRole.LIBRARY_QUIET
                || role == ReminderModePolicy.ChannelRole.SILENT_VISUAL) {
            return !channel.shouldVibrate();
        }
        // For the two library vibration roles an explicit user "vibrate off" is respected (and
        // surfaced as a gap); the safety guard exists to prevent sound, not to fight the user.
        return true;
    }

    /**
     * Resolves a channel for a non-HOME role and guarantees it has no sound even if the user (or
     * another update) changed a channel's sound in system settings. The base id is preferred; if
     * it is unsafe, one or more fresh guard channels are created. A guard is only created once
     * (and skipped untouched thereafter). Returns null only when every guard level is unsafe.
     */
    @Nullable
    private static String resolveChannelId(Context application, ReminderModePolicy.ChannelRole role) {
        String base = channelId(role);
        if (ReminderModePolicy.isAudibleChannel(role) || Build.VERSION.SDK_INT < Build.VERSION_CODES.O) {
            return base;
        }
        NotificationManager manager = application.getSystemService(NotificationManager.class);
        if (manager == null) return base;
        for (int guard = 0; guard <= 5; guard++) {
            String id = guard == 0 ? base : base + "_guard" + guard;
            NotificationChannel channel = manager.getNotificationChannel(id);
            if (channel == null) {
                createChannel(application, manager, role, id,
                        channelName(application, role) + (guard == 0 ? "" : " · 安全备用"));
                channel = manager.getNotificationChannel(id);
            }
            if (channel == null) continue;
            if (isSafeNonHomeChannel(role, channel)) return id;
        }
        return null;
    }

    private static int channelImportance(ReminderModePolicy.ChannelRole role) {
        if (role == ReminderModePolicy.ChannelRole.HOME_START
                || role == ReminderModePolicy.ChannelRole.HOME_END
                || role == ReminderModePolicy.ChannelRole.LIBRARY_DOUBLE
                || role == ReminderModePolicy.ChannelRole.LIBRARY_SINGLE) {
            return NotificationManager.IMPORTANCE_HIGH;
        }
        return NotificationManager.IMPORTANCE_DEFAULT;
    }

    private static String channelName(Context context, ReminderModePolicy.ChannelRole role) {
        switch (role) {
            case HOME_START: return context.getString(R.string.study_mode_ch_home_start);
            case HOME_END: return context.getString(R.string.study_mode_ch_home_end);
            case HOME_SOFT: return context.getString(R.string.study_mode_ch_home_soft);
            case LIBRARY_DOUBLE: return context.getString(R.string.study_mode_ch_library_double);
            case LIBRARY_SINGLE: return context.getString(R.string.study_mode_ch_library_single);
            case LIBRARY_QUIET: return context.getString(R.string.study_mode_ch_library_quiet);
            case SILENT_VISUAL:
            default: return context.getString(R.string.study_mode_ch_silent_visual);
        }
    }

    private static String channelDescription(Context context, ReminderModePolicy.ChannelRole role) {
        switch (role) {
            case HOME_START: return context.getString(R.string.study_mode_ch_home_start_desc);
            case HOME_END: return context.getString(R.string.study_mode_ch_home_end_desc);
            case HOME_SOFT: return context.getString(R.string.study_mode_ch_home_soft_desc);
            case LIBRARY_DOUBLE: return context.getString(R.string.study_mode_ch_library_double_desc);
            case LIBRARY_SINGLE: return context.getString(R.string.study_mode_ch_library_single_desc);
            case LIBRARY_QUIET: return context.getString(R.string.study_mode_ch_library_quiet_desc);
            case SILENT_VISUAL:
            default: return context.getString(R.string.study_mode_ch_silent_visual_desc);
        }
    }

    /** Read-only channel view for current-mode status and gap checks. */
    public static final class ChannelInfo {
        public final boolean supported;
        public final boolean exists;
        public final boolean blocked;
        public final int importance;
        public final String soundUri;
        public final boolean soundPresent;
        public final boolean vibrates;
        public final String id;
        public final String role;

        ChannelInfo(boolean supported, boolean exists, boolean blocked, int importance,
                    String soundUri, boolean soundPresent, boolean vibrates, String id,
                    String role) {
            this.supported = supported;
            this.exists = exists;
            this.blocked = blocked;
            this.importance = importance;
            this.soundUri = soundUri;
            this.soundPresent = soundPresent;
            this.vibrates = vibrates;
            this.id = id;
            this.role = role;
        }
    }

    public static ChannelInfo channelInfo(Context context, ReminderMode mode, ReminderType type) {
        Context application = app(context);
        ReminderModePolicy.ChannelRole role = ReminderModePolicy.channelRoleFor(mode, type);
        String fallbackId = channelId(role);
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) {
            boolean audible = ReminderModePolicy.isAudibleChannel(role);
            Uri uri = soundUriFor(application, role);
            return new ChannelInfo(false, true, false, -1,
                    uri == null ? "" : uri.toString(), audible, false, fallbackId, role.name());
        }
        ensureChannels(application);
        String resolved = resolveChannelId(application, role);
        if (resolved == null) {
            return new ChannelInfo(true, false, true, NotificationManager.IMPORTANCE_NONE,
                    "", false, ReminderModePolicy.isVibrationChannel(role), fallbackId, role.name());
        }
        String id = resolved;
        NotificationManager manager = application.getSystemService(NotificationManager.class);
        NotificationChannel channel = manager == null ? null : manager.getNotificationChannel(id);
        if (channel == null) {
            return new ChannelInfo(true, false, true, NotificationManager.IMPORTANCE_NONE,
                    "", false, ReminderModePolicy.isVibrationChannel(role), id, role.name());
        }
        Uri sound = channel.getSound();
        return new ChannelInfo(true, true,
                channel.getImportance() == NotificationManager.IMPORTANCE_NONE,
                channel.getImportance(),
                sound == null ? "" : sound.toString(),
                sound != null,
                channel.shouldVibrate(),
                id,
                role.name());
    }

    /**
     * Functional gaps for the current effective mode. Library/silent intentionally have no
     * sound, so missing audio is correct there and must never be reported as a defect. A channel
     * the user blocked still is a gap, and a user who enabled more behaviour on a library/silent
     * channel is reported separately in status, never silently "fixed" or overridden.
     */
    public static List<String> gaps(Context context, long now) {
        ReminderMode mode = currentMode(context, now);
        List<String> gaps = new ArrayList<>();
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) return gaps;
        for (ReminderType type : new ReminderType[]{ReminderType.CLASS_START,
                ReminderType.CLASS_END, ReminderType.WRAP_UP, ReminderType.LUNCH_END}) {
            ChannelInfo info = channelInfo(context, mode, type);
            if (!info.exists) {
                gaps.add("MODE_CHANNEL_MISSING");
                break;
            }
            if (info.blocked) {
                gaps.add("MODE_CHANNEL_BLOCKED");
                break;
            }
            if (ReminderModePolicy.isVibrationChannel(ReminderModePolicy.channelRoleFor(mode, type))
                    && !info.vibrates) {
                gaps.add("MODE_CHANNEL_VIBRATION_DISABLED");
                break;
            }
        }
        return gaps;
    }

    /** True when a library or silent channel had audio turned on by an external/user change. */
    public static boolean unsafeChannelOverride(Context context, long now) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) return false;
        ReminderMode mode = currentMode(context, now);
        if (mode == ReminderMode.HOME) return false;
        for (ReminderType type : ReminderType.values()) {
            ChannelInfo info = channelInfo(context, mode, type);
            if (info.soundPresent) return true;
        }
        return false;
    }

    @VisibleForTesting
    public static void resetSelectionForTests(Context context) {
        if (context == null) return;
        synchronized (LOCK) {
            prefs(app(context)).edit().clear().commit();
        }
    }
}
