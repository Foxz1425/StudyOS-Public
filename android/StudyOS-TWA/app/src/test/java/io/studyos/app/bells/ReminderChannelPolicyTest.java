package io.studyos.app.bells;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import android.app.Notification;
import android.app.NotificationManager;

import org.junit.Test;

/** U4 pure-JVM tests for the v1 -> v2 channel migration decision table. */
public class ReminderChannelPolicyTest {
    private static final int HIGH = NotificationManager.IMPORTANCE_HIGH;
    private static final int DEFAULT = NotificationManager.IMPORTANCE_DEFAULT;
    private static final String SOUND = "android.resource://io.studyos.app/7";

    private static ReminderChannelPolicy.ChannelSnapshot untouched() {
        return new ReminderChannelPolicy.ChannelSnapshot(
                HIGH, SOUND, false, false, false, null,
                Notification.VISIBILITY_PRIVATE, false, false, false);
    }

    @Test
    public void freshInstallCreatesV2() {
        ReminderChannelPolicy.Decision d = ReminderChannelPolicy.decide(
                false, false, null, null, false);
        assertEquals(ReminderChannelPolicy.ACTIVE_V2, d.activeVersion);
        assertEquals(ReminderChannelPolicy.REASON_FRESH_V2, d.reason);
        assertTrue(d.createV2);
        assertFalse(d.retireUntouchedLegacy);
        assertFalse(d.legacyCustomized);
    }

    @Test
    public void untouchedLegacyMigratesAndRetires() {
        ReminderChannelPolicy.Decision d = ReminderChannelPolicy.decide(
                true, false, null, null, true);
        assertEquals(ReminderChannelPolicy.ACTIVE_V2, d.activeVersion);
        assertEquals(ReminderChannelPolicy.REASON_LEGACY_MIGRATED, d.reason);
        assertTrue(d.createV2);
        assertTrue(d.retireUntouchedLegacy);
        assertFalse(d.legacyCustomized);
    }

    @Test
    public void customizedLegacyIsKeptAndV2IsNotCreated() {
        ReminderChannelPolicy.Decision d = ReminderChannelPolicy.decide(
                true, false, null, null, false);
        assertEquals(ReminderChannelPolicy.ACTIVE_V1, d.activeVersion);
        assertEquals(ReminderChannelPolicy.REASON_LEGACY_CUSTOMIZED, d.reason);
        assertFalse(d.createV2);
        assertFalse(d.retireUntouchedLegacy);
        assertTrue(d.legacyCustomized);
    }

    @Test
    public void persistedLegacyChoiceKeepsV1EvenIfChannelLooksDefaultAgain() {
        ReminderChannelPolicy.Decision d = ReminderChannelPolicy.decide(
                true, false, ReminderChannelPolicy.ACTIVE_V1,
                ReminderChannelPolicy.REASON_LEGACY_CUSTOMIZED, true);
        assertEquals(ReminderChannelPolicy.ACTIVE_V1, d.activeVersion);
        assertFalse("never silently flip a user's kept legacy channel", d.createV2);
    }

    @Test
    public void existingV2WinsAndUntouchedLegacyIsRetired() {
        ReminderChannelPolicy.Decision d = ReminderChannelPolicy.decide(
                true, true, null, null, true);
        assertEquals(ReminderChannelPolicy.ACTIVE_V2, d.activeVersion);
        assertEquals(ReminderChannelPolicy.REASON_V2_PRESENT, d.reason);
        assertFalse(d.createV2);
        assertTrue(d.retireUntouchedLegacy);
    }

    @Test
    public void existingV2KeepsCustomizedLegacyUntouched() {
        ReminderChannelPolicy.Decision d = ReminderChannelPolicy.decide(
                true, true, ReminderChannelPolicy.ACTIVE_V2,
                ReminderChannelPolicy.REASON_USER_UPGRADED, false);
        assertEquals(ReminderChannelPolicy.ACTIVE_V2, d.activeVersion);
        assertEquals(ReminderChannelPolicy.REASON_USER_UPGRADED, d.reason);
        assertFalse(d.createV2);
        assertFalse(d.retireUntouchedLegacy);
        assertTrue(d.legacyCustomized);
    }

    @Test
    public void missingV2RecreatesWhenV2WasPersisted() {
        ReminderChannelPolicy.Decision d = ReminderChannelPolicy.decide(
                false, false, ReminderChannelPolicy.ACTIVE_V2,
                ReminderChannelPolicy.REASON_FRESH_V2, false);
        assertEquals(ReminderChannelPolicy.ACTIVE_V2, d.activeVersion);
        assertTrue(d.createV2);
    }

    @Test
    public void missingLegacyFallsBackToV2WhenLegacyWasPersisted() {
        ReminderChannelPolicy.Decision d = ReminderChannelPolicy.decide(
                false, false, ReminderChannelPolicy.ACTIVE_V1,
                ReminderChannelPolicy.REASON_LEGACY_CUSTOMIZED, false);
        assertEquals(ReminderChannelPolicy.ACTIVE_V2, d.activeVersion);
        assertEquals(ReminderChannelPolicy.REASON_LEGACY_MISSING, d.reason);
        assertTrue(d.createV2);
    }

    @Test
    public void untouchedSnapshotMatchesLegacyDefaults() {
        assertTrue(ReminderChannelPolicy.isLegacyUntouched(untouched(), HIGH, SOUND));
    }

    @Test
    public void notSetLockscreenVisibilityIsAccepted() {
        ReminderChannelPolicy.ChannelSnapshot s = new ReminderChannelPolicy.ChannelSnapshot(
                HIGH, SOUND, false, false, false, null, -1000, false, false, false);
        assertTrue(ReminderChannelPolicy.isLegacyUntouched(s, HIGH, SOUND));
    }

    @Test
    public void importanceOrSoundChangesAreCustomizations() {
        assertFalse(ReminderChannelPolicy.isLegacyUntouched(new ReminderChannelPolicy.ChannelSnapshot(
                DEFAULT, SOUND, false, false, false, null, 0, false, false, false), HIGH, SOUND));
        assertFalse(ReminderChannelPolicy.isLegacyUntouched(new ReminderChannelPolicy.ChannelSnapshot(
                NotificationManager.IMPORTANCE_NONE, SOUND, false, false, false, null, 0,
                false, false, false), HIGH, SOUND));
        assertFalse(ReminderChannelPolicy.isLegacyUntouched(new ReminderChannelPolicy.ChannelSnapshot(
                HIGH, "content://user/custom.mp3", false, false, false, null, 0,
                false, false, false), HIGH, SOUND));
        assertFalse(ReminderChannelPolicy.isLegacyUntouched(new ReminderChannelPolicy.ChannelSnapshot(
                HIGH, null, false, false, false, null, 0, false, false, false), HIGH, SOUND));
    }

    @Test
    public void userLockedOrDemotedFlagsAreCustomizations() {
        assertFalse(ReminderChannelPolicy.isLegacyUntouched(new ReminderChannelPolicy.ChannelSnapshot(
                HIGH, SOUND, false, false, false, null, 0, true, false, false), HIGH, SOUND));
        assertFalse(ReminderChannelPolicy.isLegacyUntouched(new ReminderChannelPolicy.ChannelSnapshot(
                HIGH, SOUND, false, false, false, null, 0, false, true, false), HIGH, SOUND));
        assertFalse(ReminderChannelPolicy.isLegacyUntouched(new ReminderChannelPolicy.ChannelSnapshot(
                HIGH, SOUND, false, false, false, null, 0, false, false, true), HIGH, SOUND));
    }

    @Test
    public void vibrationLightsDndGroupAndLockscreenChangesAreCustomizations() {
        assertFalse(ReminderChannelPolicy.isLegacyUntouched(new ReminderChannelPolicy.ChannelSnapshot(
                HIGH, SOUND, true, false, false, null, 0, false, false, false), HIGH, SOUND));
        assertFalse(ReminderChannelPolicy.isLegacyUntouched(new ReminderChannelPolicy.ChannelSnapshot(
                HIGH, SOUND, false, true, false, null, 0, false, false, false), HIGH, SOUND));
        assertFalse(ReminderChannelPolicy.isLegacyUntouched(new ReminderChannelPolicy.ChannelSnapshot(
                HIGH, SOUND, false, false, true, null, 0, false, false, false), HIGH, SOUND));
        assertFalse(ReminderChannelPolicy.isLegacyUntouched(new ReminderChannelPolicy.ChannelSnapshot(
                HIGH, SOUND, false, false, false, "group", 0, false, false, false), HIGH, SOUND));
        assertFalse(ReminderChannelPolicy.isLegacyUntouched(new ReminderChannelPolicy.ChannelSnapshot(
                HIGH, SOUND, false, false, false, null, Notification.VISIBILITY_PUBLIC,
                false, false, false), HIGH, SOUND));
        assertFalse(ReminderChannelPolicy.isLegacyUntouched(new ReminderChannelPolicy.ChannelSnapshot(
                HIGH, SOUND, false, false, false, null, Notification.VISIBILITY_SECRET,
                false, false, false), HIGH, SOUND));
    }
}
