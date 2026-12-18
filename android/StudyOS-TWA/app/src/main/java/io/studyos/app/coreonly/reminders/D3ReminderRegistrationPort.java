// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.coreonly.reminders;

import android.content.Context;

import androidx.annotation.Nullable;

import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;

import io.studyos.app.bells.ReminderApplyResult;
import io.studyos.app.bells.ReminderPlan;
import io.studyos.app.bells.ReminderRuntime;
import io.studyos.app.reminders.sync.PlanOperation;
import io.studyos.app.reminders.sync.RegistrationReport;
import io.studyos.app.reminders.sync.RegistrationResult;
import io.studyos.app.reminders.sync.ReminderRegistrationPort;
import io.studyos.app.reminders.sync.ReminderSyncEngine;
import io.studyos.app.reminders.sync.ReminderSyncState;

/**
 * D6 implementation of D4's registration port on top of D3's whole-plan apply API. D4 still owns
 * diffing and persistence; D3 still owns AlarmManager, channels and permissions. Every outcome in
 * the returned report is derived from D3's real apply result, never from local intent.
 */
public final class D3ReminderRegistrationPort implements ReminderRegistrationPort {
    public interface StateSource {
        ReminderSyncState snapshotState();
    }

    private final Context context;
    private final StateSource stateSource;

    @Nullable
    public volatile String lastAppliedPlanVersion;

    public D3ReminderRegistrationPort(Context context, StateSource stateSource) {
        this.context = context.getApplicationContext();
        this.stateSource = stateSource;
    }

    @Override
    public synchronized RegistrationReport apply(List<PlanOperation> operations, long nowMillis) {
        RegistrationReport report = new RegistrationReport();
        if (operations == null || operations.isEmpty()) return report;

        ReminderSyncState state = stateSource.snapshotState();
        Set<String> excludedD3Keys = new HashSet<>();
        boolean hasRemoval = false;
        boolean hasRegistration = false;
        for (PlanOperation op : operations) {
            if (PlanOperation.REMOVE.equals(op.kind)) {
                hasRemoval = true;
                if (op.eventKey != null) {
                    ReminderSyncState.StoredEvent old = state.findEvent(op.eventKey);
                    if (old != null) {
                        String key = ReminderPlanMapper.d3EventKey(state, old);
                        if (key != null) excludedD3Keys.add(key);
                    }
                }
            } else if (PlanOperation.ADD.equals(op.kind) || PlanOperation.UPDATE.equals(op.kind)) {
                hasRegistration = true;
            }
        }

        ReminderPlan plan = ReminderPlanMapper.toD3Plan(state, excludedD3Keys);
        ReminderApplyResult applied = null;
        boolean cancelAllSucceeded = false;
        try {
            if (plan != null) {
                applied = ReminderRuntime.applyPlan(context, plan);
                if (applied != null && applied.planAccepted) {
                    lastAppliedPlanVersion = plan.planVersion;
                }
            } else if (hasRemoval) {
                ReminderRuntime.cancelAll(context);
                cancelAllSucceeded = true;
            }
        } catch (RuntimeException e) {
            report.detail = "d3_apply_exception";
        }

        boolean planAccepted = applied != null && applied.planAccepted;
        Map<String, ReminderApplyResult.Registration> registrations = new HashMap<>();
        if (applied != null) {
            for (ReminderApplyResult.Registration registration : applied.registrations) {
                registrations.put(registration.eventKey, registration);
            }
        }

        for (PlanOperation op : operations) {
            if (op == null || op.kind == null || op.eventKey == null) continue;
            if (PlanOperation.REMOVE.equals(op.kind)) {
                if (planAccepted || cancelAllSucceeded) {
                    report.add(op.eventKey, RegistrationResult.CANCELLED, "d3_cancelled");
                } else {
                    report.add(op.eventKey, RegistrationResult.FAILED, failureDetail(applied));
                }
                continue;
            }
            if (!hasRegistration) continue;
            ReminderSyncState.StoredEvent stored = op.event;
            if (stored == null) {
                report.add(op.eventKey, RegistrationResult.FAILED, "missing_event");
                continue;
            }
            String d3Key = ReminderPlanMapper.d3EventKey(state, stored);
            if (d3Key == null) {
                report.add(op.eventKey, RegistrationResult.FAILED, "unsupported_event_type");
                continue;
            }
            ReminderApplyResult.Registration registration = registrations.get(d3Key);
            if (registration == null) {
                report.add(op.eventKey,
                        planAccepted ? RegistrationResult.FAILED : RegistrationResult.PENDING,
                        planAccepted ? "not_in_d3_result" : "d3_not_applied");
                continue;
            }
            mapRegistration(report, op.eventKey, registration);
        }
        return report;
    }

    private static void mapRegistration(RegistrationReport report, String eventKey,
                                        ReminderApplyResult.Registration registration) {
        String status = registration.status == null ? "" : registration.status;
        if (ReminderApplyResult.STATUS_ALARM_CLOCK.equals(status)
                || ReminderApplyResult.STATUS_ALLOW_WHILE_IDLE.equals(status)
                || ReminderApplyResult.STATUS_SKIPPED_ALREADY_HANDLED.equals(status)) {
            report.add(eventKey, RegistrationResult.REGISTERED, status);
        } else if (status.startsWith("FAILED_") || status.startsWith("SKIPPED_")) {
            String detail = registration.detail == null ? status : status + ":" + registration.detail;
            report.add(eventKey, RegistrationResult.FAILED, detail);
        } else {
            report.add(eventKey, RegistrationResult.PENDING, status);
        }
    }

    private static String failureDetail(@Nullable ReminderApplyResult applied) {
        if (applied == null) return "d3_no_plan";
        if (applied.planError != null) return "plan:" + applied.planError;
        return "d3_apply_failed";
    }
}
