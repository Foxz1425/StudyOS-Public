package io.studyos.app.bells;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

import java.time.OffsetDateTime;

/** Plain JVM coverage for every mode, scope, Shanghai expiry and channel routing rule. */
public class ReminderModePolicyTest {
    private static long at(String localIso) {
        return OffsetDateTime.parse(localIso).toInstant().toEpochMilli();
    }

    @Test
    public void defaultAndCorruptStoredValuesResolveToSafeHomeAlways() {
        long now = at("2026-12-18T13:00:00+08:00");
        ReminderModePolicy.Resolved empty =
                ReminderModePolicy.resolve(null, null, 0L, now);
        assertEquals(ReminderMode.HOME, empty.mode);
        assertEquals(ReminderModePolicy.SCOPE_ALWAYS, empty.scope);
        assertEquals(0L, empty.expiresAtEpochMs);
        assertFalse(empty.expiredOverride);

        ReminderModePolicy.Resolved corrupt =
                ReminderModePolicy.resolve("loud", "forever", -1L, now);
        assertEquals(ReminderMode.HOME, corrupt.mode);
        assertEquals(ReminderModePolicy.SCOPE_ALWAYS, corrupt.scope);
        assertEquals(0L, corrupt.expiresAtEpochMs);
    }

    @Test
    public void shanghaiBoundaryIsMidnightBeijingNotDeviceLocalMidnight() {
        long noon = at("2026-12-18T12:00:00+08:00");
        long expected = at("2026-12-19T00:00:00+08:00");
        assertEquals(expected, ReminderModePolicy.nextShanghaiBoundary(noon));
        assertEquals(expected,
                ReminderModePolicy.nextShanghaiBoundary(at("2026-12-18T23:59:59.999+08:00")));
        assertEquals(at("2026-12-20T00:00:00+08:00"),
                ReminderModePolicy.nextShanghaiBoundary(expected));
    }

    @Test
    public void todayScopedChoiceExpiresAtBoundaryAndFallsBackToHomeWithoutRing() {
        long now = at("2026-12-18T13:00:00+08:00");
        long expires = ReminderModePolicy.nextShanghaiBoundary(now);
        ReminderModePolicy.Resolved before =
                ReminderModePolicy.resolve("silent", "today", expires, now);
        assertEquals(ReminderMode.SILENT, before.mode);
        assertEquals("today", before.scope);
        assertEquals(expires, before.expiresAtEpochMs);
        assertFalse(before.expiredOverride);

        ReminderModePolicy.Resolved stillBefore =
                ReminderModePolicy.resolve("library", "today", expires, expires - 1L);
        assertEquals(ReminderMode.LIBRARY, stillBefore.mode);
        assertEquals(expires, stillBefore.expiresAtEpochMs);

        ReminderModePolicy.Resolved atBoundary =
                ReminderModePolicy.resolve("library", "today", expires, expires);
        assertEquals(ReminderMode.HOME, atBoundary.mode);
        assertEquals("always", atBoundary.scope);
        assertEquals(0L, atBoundary.expiresAtEpochMs);
        assertTrue(atBoundary.expiredOverride);

        ReminderModePolicy.Resolved after =
                ReminderModePolicy.resolve("library", "today", expires, expires + 900_000L);
        assertEquals(ReminderMode.HOME, after.mode);
        assertEquals("always", after.scope);
        assertTrue(after.expiredOverride);

        ReminderModePolicy.Resolved missingExpiry =
                ReminderModePolicy.resolve("library", "today", 0L, now);
        assertEquals(ReminderMode.HOME, missingExpiry.mode);
        assertTrue(missingExpiry.expiredOverride);
    }

    @Test
    public void longTermChoiceSurvivesAnyTimeAndStoredTodayExpiryIsIgnored() {
        long now = at("2026-12-18T13:00:00+08:00");
        long expires = ReminderModePolicy.nextShanghaiBoundary(now);
        for (ReminderMode mode : ReminderMode.values()) {
            ReminderModePolicy.Resolved resolved =
                    ReminderModePolicy.resolve(mode.wireName, "always", expires, now + 100_000_000L);
            assertEquals(mode, resolved.mode);
            assertEquals("always", resolved.scope);
            assertEquals(0L, resolved.expiresAtEpochMs);
            assertFalse(resolved.expiredOverride);
        }
    }

    @Test
    public void homeRoutesStartEndAndAllAuxiliariesToDistinctSoundChannels() {
        assertEquals(ReminderModePolicy.ChannelRole.HOME_START,
                ReminderModePolicy.channelRoleFor(ReminderMode.HOME, ReminderType.CLASS_START));
        assertEquals(ReminderModePolicy.ChannelRole.HOME_END,
                ReminderModePolicy.channelRoleFor(ReminderMode.HOME, ReminderType.CLASS_END));
        for (ReminderType type : new ReminderType[]{ReminderType.PREPARATION,
                ReminderType.WRAP_UP, ReminderType.LUNCH_END}) {
            assertEquals(ReminderModePolicy.ChannelRole.HOME_SOFT,
                    ReminderModePolicy.channelRoleFor(ReminderMode.HOME, type));
        }
        assertTrue(ReminderModePolicy.isAudibleChannel(ReminderModePolicy.ChannelRole.HOME_START));
        assertTrue(ReminderModePolicy.isAudibleChannel(ReminderModePolicy.ChannelRole.HOME_END));
        assertTrue(ReminderModePolicy.isAudibleChannel(ReminderModePolicy.ChannelRole.HOME_SOFT));
        assertFalse(ReminderModePolicy.isVibrationChannel(ReminderModePolicy.ChannelRole.HOME_START));
        assertNull(ReminderModePolicy.vibrationPattern(ReminderModePolicy.ChannelRole.HOME_START));
        assertNull(ReminderModePolicy.vibrationPattern(ReminderModePolicy.ChannelRole.HOME_END));
        assertNull(ReminderModePolicy.vibrationPattern(ReminderModePolicy.ChannelRole.HOME_SOFT));
    }

    @Test
    public void libraryNeverUsesSoundAndOnlyTheTwoSpecifiedEventsVibrateTwice() {
        assertEquals(ReminderModePolicy.ChannelRole.LIBRARY_DOUBLE,
                ReminderModePolicy.channelRoleFor(ReminderMode.LIBRARY, ReminderType.CLASS_START));
        assertEquals(ReminderModePolicy.ChannelRole.LIBRARY_DOUBLE,
                ReminderModePolicy.channelRoleFor(ReminderMode.LIBRARY, ReminderType.LUNCH_END));
        assertEquals(ReminderModePolicy.ChannelRole.LIBRARY_SINGLE,
                ReminderModePolicy.channelRoleFor(ReminderMode.LIBRARY, ReminderType.CLASS_END));
        assertEquals(ReminderModePolicy.ChannelRole.LIBRARY_QUIET,
                ReminderModePolicy.channelRoleFor(ReminderMode.LIBRARY, ReminderType.PREPARATION));
        assertEquals(ReminderModePolicy.ChannelRole.LIBRARY_QUIET,
                ReminderModePolicy.channelRoleFor(ReminderMode.LIBRARY, ReminderType.WRAP_UP));
        for (ReminderType type : ReminderType.values()) {
            ReminderModePolicy.ChannelRole role =
                    ReminderModePolicy.channelRoleFor(ReminderMode.LIBRARY, type);
            assertFalse(ReminderModePolicy.isAudibleChannel(role));
        }
        assertArrayEquals(new long[]{0L, 45L, 120L, 45L},
                ReminderModePolicy.vibrationPattern(ReminderModePolicy.ChannelRole.LIBRARY_DOUBLE));
        assertArrayEquals(new long[]{0L, 35L},
                ReminderModePolicy.vibrationPattern(ReminderModePolicy.ChannelRole.LIBRARY_SINGLE));
        assertNull(ReminderModePolicy.vibrationPattern(ReminderModePolicy.ChannelRole.LIBRARY_QUIET));
        assertTrue(ReminderModePolicy.isVibrationChannel(ReminderModePolicy.ChannelRole.LIBRARY_DOUBLE));
        assertTrue(ReminderModePolicy.isVibrationChannel(ReminderModePolicy.ChannelRole.LIBRARY_SINGLE));
        assertFalse(ReminderModePolicy.isVibrationChannel(ReminderModePolicy.ChannelRole.LIBRARY_QUIET));
    }

    @Test
    public void silentRoutesEveryEventToTheSingleVisualOnlyChannel() {
        for (ReminderType type : ReminderType.values()) {
            assertEquals(ReminderModePolicy.ChannelRole.SILENT_VISUAL,
                    ReminderModePolicy.channelRoleFor(ReminderMode.SILENT, type));
        }
        ReminderModePolicy.ChannelRole role = ReminderModePolicy.ChannelRole.SILENT_VISUAL;
        assertFalse(ReminderModePolicy.isAudibleChannel(role));
        assertFalse(ReminderModePolicy.isVibrationChannel(role));
        assertNull(ReminderModePolicy.vibrationPattern(role));
        assertNotNull(ReminderModes.channelId(role));
        // Every channel role has its own stable id: modes can never fall back to one another.
        java.util.Set<String> ids = new java.util.HashSet<>();
        for (ReminderModePolicy.ChannelRole each : ReminderModePolicy.ChannelRole.values()) {
            assertTrue(ids.add(ReminderModes.channelId(each)));
        }
        assertEquals(7, ids.size());
    }

    @Test
    public void wireValidationRejectsUnknownModesAndScopes() {
        assertTrue(ReminderModePolicy.isMode("home"));
        assertTrue(ReminderModePolicy.isMode("library"));
        assertTrue(ReminderModePolicy.isMode("silent"));
        assertFalse(ReminderModePolicy.isMode(null));
        assertFalse(ReminderModePolicy.isMode(""));
        assertFalse(ReminderModePolicy.isMode("Home"));
        assertFalse(ReminderModePolicy.isMode("home "));
        assertFalse(ReminderModePolicy.isMode("loud"));
        assertTrue(ReminderModePolicy.isScope("always"));
        assertTrue(ReminderModePolicy.isScope("today"));
        assertFalse(ReminderModePolicy.isScope(null));
        assertFalse(ReminderModePolicy.isScope("tomorrow"));
        assertFalse(ReminderModePolicy.isScope("TODAY"));
    }
}
