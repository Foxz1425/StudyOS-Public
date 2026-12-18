package io.studyos.app.bells;

/**
 * Pure decision logic for the v1 -> v2 notification-channel upgrade (U4).
 *
 * <p>Android freezes a channel's sound/importance after creation, and deleting + recreating the
 * same id un-deletes it with the old settings. A new sound therefore needs a new channel id. To
 * respect choices the user already made on the v1 channel, we only switch automatically when the
 * legacy channel is byte-for-byte equivalent to what D3 created (importance, sound, vibration,
 * lights, DND bypass, group, lockscreen visibility, and no user-locked importance/sound/demotion).
 * Any customization keeps the legacy channel active; switching is then an explicit user action.
 */
public final class ReminderChannelPolicy {
    private ReminderChannelPolicy() {}

    public static final String ACTIVE_V1 = "v1";
    public static final String ACTIVE_V2 = "v2";

    public static final String REASON_FRESH_V2 = "fresh_install_v2";
    public static final String REASON_LEGACY_MIGRATED = "legacy_default_migrated_v2";
    public static final String REASON_LEGACY_CUSTOMIZED = "legacy_customized_kept_v1";
    public static final String REASON_V2_PRESENT = "v2_present";
    public static final String REASON_USER_UPGRADED = "user_upgraded_v2";
    public static final String REASON_LEGACY_MISSING = "legacy_missing_v2_created";
    public static final String REASON_V2_RECREATED = "v2_recreated";

    /** Values the user can observe and (mostly) change on a notification channel. */
    public static final class ChannelSnapshot {
        public final int importance;
        public final String soundUri;
        public final boolean vibrates;
        public final boolean showsLights;
        public final boolean canBypassDnd;
        public final String group;
        public final int lockscreenVisibility;
        public final boolean userSetImportance;
        public final boolean userSetSound;
        public final boolean demoted;

        public ChannelSnapshot(int importance, String soundUri, boolean vibrates,
                               boolean showsLights, boolean canBypassDnd, String group,
                               int lockscreenVisibility, boolean userSetImportance,
                               boolean userSetSound, boolean demoted) {
            this.importance = importance;
            this.soundUri = soundUri;
            this.vibrates = vibrates;
            this.showsLights = showsLights;
            this.canBypassDnd = canBypassDnd;
            this.group = group;
            this.lockscreenVisibility = lockscreenVisibility;
            this.userSetImportance = userSetImportance;
            this.userSetSound = userSetSound;
            this.demoted = demoted;
        }
    }

    public static final class Decision {
        public final String activeVersion;
        public final String reason;
        public final boolean createV2;
        public final boolean retireUntouchedLegacy;
        public final boolean legacyCustomized;

        Decision(String activeVersion, String reason, boolean createV2,
                 boolean retireUntouchedLegacy, boolean legacyCustomized) {
            this.activeVersion = activeVersion;
            this.reason = reason;
            this.createV2 = createV2;
            this.retireUntouchedLegacy = retireUntouchedLegacy;
            this.legacyCustomized = legacyCustomized;
        }
    }

    /**
     * @param v1Exists           legacy channel currently exists in NotificationManager
     * @param v2Exists           new channel currently exists
     * @param storedActive       persisted active version ("v1"/"v2") or null before U4
     * @param storedReason       persisted reason or null
     * @param legacyUntouched    legacy channel still matches D3's creation defaults
     */
    public static Decision decide(boolean v1Exists, boolean v2Exists,
                                  String storedActive, String storedReason,
                                  boolean legacyUntouched) {
        boolean customized = v1Exists && !legacyUntouched;
        if (v2Exists) {
            String reason = ACTIVE_V2.equals(storedActive) && storedReason != null
                    ? storedReason : REASON_V2_PRESENT;
            return new Decision(ACTIVE_V2, reason, false,
                    v1Exists && legacyUntouched, customized);
        }
        if (ACTIVE_V2.equals(storedActive)) {
            return new Decision(ACTIVE_V2,
                    storedReason == null ? REASON_V2_RECREATED : storedReason,
                    true, false, customized);
        }
        if (ACTIVE_V1.equals(storedActive)) {
            if (v1Exists) {
                return new Decision(ACTIVE_V1,
                        storedReason == null ? REASON_LEGACY_CUSTOMIZED : storedReason,
                        false, false, true);
            }
            return new Decision(ACTIVE_V2, REASON_LEGACY_MISSING, true, false, false);
        }
        // First run after D7 or a fresh install: no stored state yet.
        if (!v1Exists) {
            return new Decision(ACTIVE_V2, REASON_FRESH_V2, true, false, false);
        }
        if (legacyUntouched) {
            return new Decision(ACTIVE_V2, REASON_LEGACY_MIGRATED, true, true, false);
        }
        return new Decision(ACTIVE_V1, REASON_LEGACY_CUSTOMIZED, false, false, true);
    }

    /**
     * Legacy D3 channels were created with: no vibration, no lights, no DND bypass, no group,
     * lockscreen PRIVATE (some releases report NOT_SET (-1000)), and the given importance and
     * resource sound. On API 30/31+ user-locked importance/sound and Android 13+ demotion are
     * additional signals. PUBLIC (1) or SECRET (-1) lockscreen visibility means the user changed
     * it; NOT_SET (-1000) is accepted as the unfilled creation default.
     */
    public static boolean isLegacyUntouched(ChannelSnapshot channel, int expectedImportance,
                                            String expectedSoundUri) {
        if (channel == null) return false;
        if (channel.importance != expectedImportance) return false;
        if (channel.vibrates || channel.showsLights || channel.canBypassDnd) return false;
        if (channel.group != null && !channel.group.isEmpty()) return false;
        if (channel.lockscreenVisibility == 1 || channel.lockscreenVisibility == -1) return false;
        if (channel.userSetImportance || channel.userSetSound || channel.demoted) return false;
        return expectedSoundUri != null && expectedSoundUri.equals(channel.soundUri);
    }
}
