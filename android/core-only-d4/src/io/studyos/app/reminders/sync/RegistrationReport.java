// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.reminders.sync;

import java.util.ArrayList;
import java.util.List;

/** Results of one {@link ReminderRegistrationPort#apply} call. Missing keys count as pending. */
public final class RegistrationReport {

    public final List<RegistrationResult> results = new ArrayList<>();
    public String detail;

    public RegistrationReport() {
    }

    public RegistrationReport(String detail) {
        this.detail = detail;
    }

    public RegistrationReport add(String eventKey, String state, String detail) {
        results.add(new RegistrationResult(eventKey, state, detail));
        return this;
    }

    public RegistrationResult find(String eventKey) {
        for (RegistrationResult r : results) {
            if (r.eventKey.equals(eventKey)) return r;
        }
        return null;
    }
}
