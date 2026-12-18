package io.studyos.app.bells;

import androidx.annotation.Nullable;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

/** Queryable result of the last {@code applyPlan} call. Stored for status queries. */
public final class ReminderApplyResult {
    public static final String STATUS_ALARM_CLOCK = "SCHEDULED_ALARM_CLOCK";
    public static final String STATUS_ALLOW_WHILE_IDLE = "SCHEDULED_ALLOW_WHILE_IDLE";
    public static final String STATUS_SKIPPED_PAST = "SKIPPED_PAST";
    public static final String STATUS_SKIPPED_ALREADY_HANDLED = "SKIPPED_ALREADY_HANDLED";
    public static final String STATUS_SKIPPED_AUX_SPACING = "SKIPPED_AUX_SPACING";
    public static final String STATUS_SKIPPED_INVALID = "SKIPPED_INVALID";
    public static final String STATUS_SKIPPED_OUTSIDE_COVERAGE = "SKIPPED_OUTSIDE_COVERAGE";
    public static final String STATUS_SKIPPED_DUPLICATE = "SKIPPED_DUPLICATE";
    public static final String STATUS_FAILED_EXACT_PERMISSION = "FAILED_EXACT_ALARM_PERMISSION";
    public static final String STATUS_FAILED_SCHEDULER = "FAILED_SCHEDULER";

    public static final class Registration {
        public final String eventKey;
        public final String type;
        public final String subject;
        public final long triggerAtEpochMs;
        public final String status;
        @Nullable
        public final String detail;

        public Registration(String eventKey, String type, String subject, long triggerAtEpochMs,
                            String status, @Nullable String detail) {
            this.eventKey = eventKey;
            this.type = type;
            this.subject = subject;
            this.triggerAtEpochMs = triggerAtEpochMs;
            this.status = status;
            this.detail = detail;
        }

        boolean scheduled() {
            return STATUS_ALARM_CLOCK.equals(status) || STATUS_ALLOW_WHILE_IDLE.equals(status);
        }

        JSONObject toJson() throws JSONException {
            JSONObject o = new JSONObject();
            o.put("eventKey", eventKey);
            o.put("type", type);
            o.put("subject", subject);
            o.put("triggerAtEpochMs", triggerAtEpochMs);
            o.put("status", status);
            if (detail != null) o.put("detail", detail);
            return o;
        }

        static Registration fromJson(JSONObject o) {
            return new Registration(
                    o.optString("eventKey", ""),
                    o.optString("type", ""),
                    o.optString("subject", ""),
                    o.optLong("triggerAtEpochMs", 0L),
                    o.optString("status", ""),
                    o.has("detail") && !o.isNull("detail") ? o.optString("detail", null) : null);
        }
    }

    public final long appliedAtEpochMs;
    public final boolean planAccepted;
    @Nullable
    public final String planError;
    public final List<String> permissionGaps;
    public final List<Registration> registrations;
    public final int coreScheduled;
    public final int auxScheduled;
    public final int skipped;
    public final int failed;

    public ReminderApplyResult(long appliedAtEpochMs,
                               boolean planAccepted,
                               @Nullable String planError,
                               @Nullable List<String> permissionGaps,
                               @Nullable List<Registration> registrations) {
        this.appliedAtEpochMs = appliedAtEpochMs;
        this.planAccepted = planAccepted;
        this.planError = planError;
        this.permissionGaps = permissionGaps == null
                ? Collections.<String>emptyList()
                : Collections.unmodifiableList(new ArrayList<>(permissionGaps));
        this.registrations = registrations == null
                ? Collections.<Registration>emptyList()
                : Collections.unmodifiableList(new ArrayList<>(registrations));
        int core = 0;
        int aux = 0;
        int skip = 0;
        int fail = 0;
        for (Registration registration : this.registrations) {
            if (STATUS_ALARM_CLOCK.equals(registration.status)) core++;
            else if (STATUS_ALLOW_WHILE_IDLE.equals(registration.status)) aux++;
            else if (registration.status.startsWith("FAILED_")) fail++;
            else skip++;
        }
        this.coreScheduled = core;
        this.auxScheduled = aux;
        this.skipped = skip;
        this.failed = fail;
    }

    public JSONObject toJson() {
        try {
            JSONObject o = new JSONObject();
            o.put("appliedAtEpochMs", appliedAtEpochMs);
            o.put("planAccepted", planAccepted);
            o.put("planError", planError == null ? JSONObject.NULL : planError);
            o.put("coreScheduled", coreScheduled);
            o.put("auxScheduled", auxScheduled);
            o.put("skipped", skipped);
            o.put("failed", failed);
            JSONArray gaps = new JSONArray();
            for (String gap : permissionGaps) gaps.put(gap);
            o.put("permissionGaps", gaps);
            JSONArray regs = new JSONArray();
            for (Registration registration : registrations) regs.put(registration.toJson());
            o.put("registrations", regs);
            return o;
        } catch (JSONException e) {
            throw new IllegalStateException("Could not serialise reminder apply result", e);
        }
    }

    public String toJsonString() {
        return toJson().toString();
    }

    public static ReminderApplyResult fromJson(String json) {
        try {
            JSONObject o = new JSONObject(json);
            List<String> gaps = new ArrayList<>();
            JSONArray gapArray = o.optJSONArray("permissionGaps");
            if (gapArray != null) {
                for (int i = 0; i < gapArray.length(); i++) gaps.add(gapArray.getString(i));
            }
            List<Registration> registrations = new ArrayList<>();
            JSONArray regArray = o.optJSONArray("registrations");
            if (regArray != null) {
                for (int i = 0; i < regArray.length(); i++) {
                    registrations.add(Registration.fromJson(regArray.getJSONObject(i)));
                }
            }
            return new ReminderApplyResult(
                    o.optLong("appliedAtEpochMs", 0L),
                    o.optBoolean("planAccepted", false),
                    o.has("planError") && !o.isNull("planError") ? o.optString("planError", null) : null,
                    gaps,
                    registrations);
        } catch (JSONException e) {
            throw new IllegalArgumentException("Invalid reminder apply result JSON", e);
        }
    }
}
