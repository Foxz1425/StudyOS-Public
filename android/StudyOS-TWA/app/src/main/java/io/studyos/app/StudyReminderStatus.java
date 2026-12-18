// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import java.util.Collections;
import java.util.Map;

/**
 * Typed read-only view of the shell status map returned by
 * {@code ReminderIntegration.shellStatus(context, now)}. Unknown / absent fields stay null so the
 * UI can show 未知/尚未同步 instead of stale or invented values. Never contains tokens.
 */
public final class StudyReminderStatus {

    public final boolean available;
    public final Boolean scheduled;
    public final Boolean disabledByUser;
    public final Boolean credentialPresent;
    /** scheduled && !disabledByUser, or null when the status is unavailable. */
    public final Boolean backgroundEnabled;
    public final Long syncedAt;
    public final Long coverageEnd;
    public final Long validUntil;
    public final boolean coverageExpired;
    public final boolean hasValidPlan;
    public final Long lastSuccessAt;
    public final String lastOutcome;
    public final String lastFailure;
    public final Map<String, Object> test;
    public final Map<String, Object> lastRestore;

    private StudyReminderStatus(Map<String, Object> status) {
        Map<String, Object> nativeMap = StudyStatusText.asMap(status.get("native"));
        Map<String, Object> syncMap = StudyStatusText.asMap(status.get("sync"));
        Map<String, Object> backgroundMap = StudyStatusText.asMap(status.get("background"));
        this.available = backgroundMap != null || syncMap != null || nativeMap != null;
        this.scheduled = backgroundMap == null ? null
                : StudyStatusText.asBool(backgroundMap.get("scheduled"));
        this.disabledByUser = backgroundMap == null ? null
                : StudyStatusText.asBool(backgroundMap.get("disabledByUser"));
        this.credentialPresent = backgroundMap == null ? null
                : StudyStatusText.asBool(backgroundMap.get("credentialPresent"));
        this.backgroundEnabled = (scheduled != null && disabledByUser != null)
                ? Boolean.valueOf(scheduled && !disabledByUser) : null;
        this.syncedAt = syncMap == null ? null
                : StudyStatusText.asPositiveLong(syncMap.get("syncedAt"));
        this.coverageEnd = syncMap == null ? null
                : StudyStatusText.asPositiveLong(syncMap.get("coverageEnd"));
        this.validUntil = syncMap == null ? null
                : StudyStatusText.asPositiveLong(syncMap.get("validUntil"));
        this.coverageExpired = syncMap != null
                && Boolean.TRUE.equals(StudyStatusText.asBool(syncMap.get("expired")));
        this.hasValidPlan = syncMap != null
                && Boolean.TRUE.equals(StudyStatusText.asBool(syncMap.get("active")));
        this.lastSuccessAt = backgroundMap == null ? null
                : StudyStatusText.asPositiveLong(backgroundMap.get("lastSuccessAtEpochMs"));
        this.lastOutcome = backgroundMap == null ? null
                : StudyStatusText.asString(backgroundMap.get("lastOutcome"));
        this.lastFailure = syncMap == null ? null : StudyStatusText.asString(syncMap.get("lastFailure"));
        this.test = StudyStatusText.asMap(status.get("test"));
        this.lastRestore = nativeMap == null ? null
                : StudyStatusText.asMap(nativeMap.get("lastRestore"));
    }

    public static StudyReminderStatus from(Map<String, Object> status) {
        if (status == null || status.isEmpty()) {
            return new StudyReminderStatus(Collections.<String, Object>emptyMap());
        }
        return new StudyReminderStatus(status);
    }
}
