package io.studyos.app.bells;

import androidx.annotation.Nullable;

/**
 * Pure mode/scope/expiry/channel mapping. No Android framework types, so every timing and
 * routing rule is covered by plain JVM tests.
 *
 * <p>"Today" always means the Asia/Shanghai calendar day, independent of the device time zone.
 * After its midnight boundary the override is no longer effective and the choice falls back to
 * HOME without rescheduling or touching the handled ledger.
 */
public final class ReminderModePolicy {
    private ReminderModePolicy() {}

    public static final String SCOPE_ALWAYS = "always";
    public static final String SCOPE_TODAY = "today";
    public static final long BEIJING_OFFSET_MS = 8L * 60L * 60L * 1000L;
    public static final long DAY_MS = 24L * 60L * 60L * 1000L;

    /** Distinct channel purposes; each maps to its own immutable Android channel id. */
    public enum ChannelRole {
        HOME_START,
        HOME_END,
        HOME_SOFT,
        LIBRARY_DOUBLE,
        LIBRARY_SINGLE,
        LIBRARY_QUIET,
        SILENT_VISUAL
    }

    public static boolean isMode(@Nullable String value) {
        return parseMode(value) != null;
    }

    public static boolean isScope(@Nullable String value) {
        return SCOPE_ALWAYS.equals(value) || SCOPE_TODAY.equals(value);
    }

    @Nullable
    public static ReminderMode parseMode(@Nullable String value) {
        if (value == null) return null;
        for (ReminderMode mode : ReminderMode.values()) {
            if (mode.wireName.equals(value)) return mode;
        }
        return null;
    }

    /** First millisecond of the next Asia/Shanghai calendar day. */
    public static long nextShanghaiBoundary(long now) {
        long local = now + BEIJING_OFFSET_MS;
        long day = Math.floorDiv(local, DAY_MS);
        return (day + 1L) * DAY_MS - BEIJING_OFFSET_MS;
    }

    public static final class Resolved {
        public final ReminderMode mode;
        public final String scope;
        public final long expiresAtEpochMs;
        public final boolean expiredOverride;

        Resolved(ReminderMode mode, String scope, long expiresAtEpochMs,
                 boolean expiredOverride) {
            this.mode = mode;
            this.scope = scope;
            this.expiresAtEpochMs = expiresAtEpochMs;
            this.expiredOverride = expiredOverride;
        }
    }

    /**
     * Resolves the effective choice. An expired "today" override yields HOME/always. Corrupt or
     * unknown stored values also yield the safe HOME default rather than a shared audio route.
     */
    public static Resolved resolve(@Nullable String storedMode, @Nullable String storedScope,
                                   long storedExpiresAtEpochMs, long now) {
        ReminderMode mode = parseMode(storedMode);
        if (mode == null) mode = ReminderMode.HOME;
        String scope = isScope(storedScope) ? storedScope : SCOPE_ALWAYS;
        if (SCOPE_TODAY.equals(scope)) {
            if (storedExpiresAtEpochMs > now) {
                return new Resolved(mode, SCOPE_TODAY, storedExpiresAtEpochMs, false);
            }
            return new Resolved(ReminderMode.HOME, SCOPE_ALWAYS, 0L, true);
        }
        return new Resolved(mode, SCOPE_ALWAYS, 0L, false);
    }

    /**
     * Maps every event kind to its channel role for a mode:
     * HOME: start bell / end bell / soft auxiliary sound;
     * LIBRARY: double short vibration (start + lunch end) / single light vibration (end) /
     *          visual-only auxiliary;
     * SILENT: one visual-only channel for every event.
     */
    public static ChannelRole channelRoleFor(ReminderMode mode, @Nullable ReminderType type) {
        ReminderMode safeMode = mode == null ? ReminderMode.HOME : mode;
        ReminderType safeType = type == null ? ReminderType.PREPARATION : type;
        if (safeMode == ReminderMode.SILENT) return ChannelRole.SILENT_VISUAL;
        if (safeMode == ReminderMode.LIBRARY) {
            if (safeType == ReminderType.CLASS_START || safeType == ReminderType.LUNCH_END) {
                return ChannelRole.LIBRARY_DOUBLE;
            }
            if (safeType == ReminderType.CLASS_END) return ChannelRole.LIBRARY_SINGLE;
            return ChannelRole.LIBRARY_QUIET;
        }
        if (safeType == ReminderType.CLASS_START) return ChannelRole.HOME_START;
        if (safeType == ReminderType.CLASS_END) return ChannelRole.HOME_END;
        return ChannelRole.HOME_SOFT;
    }

    /** True only when this channel may play an audible notification. */
    public static boolean isAudibleChannel(ChannelRole role) {
        return role == ChannelRole.HOME_START || role == ChannelRole.HOME_END
                || role == ChannelRole.HOME_SOFT;
    }

    /** True when the channel is designed to vibrate for its event. */
    public static boolean isVibrationChannel(ChannelRole role) {
        return role == ChannelRole.LIBRARY_DOUBLE || role == ChannelRole.LIBRARY_SINGLE;
    }

    /** Short, restrained pulse patterns (milliseconds); null means no vibration. */
    @Nullable
    public static long[] vibrationPattern(ChannelRole role) {
        if (role == ChannelRole.LIBRARY_DOUBLE) return new long[]{0L, 45L, 120L, 45L};
        if (role == ChannelRole.LIBRARY_SINGLE) return new long[]{0L, 35L};
        return null;
    }
}
