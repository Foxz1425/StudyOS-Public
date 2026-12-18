// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.reminders.sync;

/** One D3 registration outcome. "registered"/"cancelled" are the only success states. */
public final class RegistrationResult {

    public static final String REGISTERED = "registered";
    public static final String CANCELLED = "cancelled";
    public static final String PENDING = "pending";
    public static final String FAILED = "failed";

    public final String eventKey;
    public final String state;
    public final String detail;

    public RegistrationResult(String eventKey, String state, String detail) {
        this.eventKey = eventKey;
        this.state = normalize(state);
        this.detail = detail == null ? null : (detail.length() > 160 ? detail.substring(0, 160) : detail);
    }

    static String normalize(String state) {
        if (CANCELLED.equals(state)) return CANCELLED;
        if (REGISTERED.equals(state)) return REGISTERED;
        if (FAILED.equals(state)) return FAILED;
        return PENDING;
    }
}
