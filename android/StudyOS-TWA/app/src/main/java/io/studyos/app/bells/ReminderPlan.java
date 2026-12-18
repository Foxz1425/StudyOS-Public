package io.studyos.app.bells;

import androidx.annotation.Nullable;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

/**
 * Immutable view of the plan truth that D4/D2 make available to D3.
 *
 * <p>D4 owns persistence and rebuilding. D3 only reads this snapshot to validate an alarm at
 * trigger time. {@code validFromEpochMs} is inclusive and {@code validUntilEpochMs} is exclusive.
 * {@code planVersion} must change whenever the effective plan changes (add/remove/move/cancel) and
 * must stay stable across repeated syncs of an identical plan: it is the invalidation signal for
 * already-registered alarms and the click-time safety check.
 */
public final class ReminderPlan {
    public final String accountScope;
    public final String planVersion;
    public final long syncAtEpochMs;
    public final long validFromEpochMs;
    public final long validUntilEpochMs;
    public final List<ReminderEvent> events;

    public ReminderPlan(String accountScope,
                        String planVersion,
                        long syncAtEpochMs,
                        long validFromEpochMs,
                        long validUntilEpochMs,
                        @Nullable List<ReminderEvent> events) {
        this.accountScope = accountScope == null ? "" : accountScope;
        this.planVersion = planVersion == null ? "" : planVersion;
        this.syncAtEpochMs = syncAtEpochMs;
        this.validFromEpochMs = validFromEpochMs;
        this.validUntilEpochMs = validUntilEpochMs;
        this.events = events == null
                ? Collections.<ReminderEvent>emptyList()
                : Collections.unmodifiableList(new ArrayList<>(events));
    }

    @Nullable
    public String validateShape() {
        if (ReminderEvent.isBlank(accountScope)) return "ACCOUNT_MISSING";
        if (ReminderEvent.isBlank(planVersion)) return "VERSION_MISSING";
        if (validFromEpochMs <= 0L) return "VALID_FROM_MISSING";
        if (validUntilEpochMs <= validFromEpochMs) return "VALID_RANGE_INVALID";
        return null;
    }

    public boolean covers(long epochMs) {
        return epochMs >= validFromEpochMs && epochMs < validUntilEpochMs;
    }

    /** True when the current plan still contains a session with the same id and absolute range. */
    public boolean containsSession(ReminderEvent origin) {
        for (ReminderEvent e : events) {
            if (e.accountScope.equals(origin.accountScope)
                    && e.sessionId.equals(origin.sessionId)
                    && e.sessionStartEpochMs == origin.sessionStartEpochMs
                    && e.sessionEndEpochMs == origin.sessionEndEpochMs) {
                return true;
            }
        }
        return false;
    }

    public JSONObject toJson() {
        try {
            JSONObject o = new JSONObject();
            o.put("accountScope", accountScope);
            o.put("planVersion", planVersion);
            o.put("syncAtEpochMs", syncAtEpochMs);
            o.put("validFromEpochMs", validFromEpochMs);
            o.put("validUntilEpochMs", validUntilEpochMs);
            JSONArray array = new JSONArray();
            for (ReminderEvent event : events) array.put(event.toJson());
            o.put("events", array);
            return o;
        } catch (JSONException e) {
            throw new IllegalStateException("Could not serialise reminder plan", e);
        }
    }

    public String toJsonString() {
        return toJson().toString();
    }

    public static ReminderPlan fromJson(JSONObject o) {
        try {
            List<ReminderEvent> events = new ArrayList<>();
            JSONArray array = o.optJSONArray("events");
            if (array != null) {
                for (int i = 0; i < array.length(); i++) {
                    events.add(ReminderEvent.fromJson(array.getJSONObject(i)));
                }
            }
            return new ReminderPlan(
                    o.getString("accountScope"),
                    o.getString("planVersion"),
                    o.optLong("syncAtEpochMs", 0L),
                    o.getLong("validFromEpochMs"),
                    o.getLong("validUntilEpochMs"),
                    events);
        } catch (JSONException e) {
            throw new IllegalArgumentException("Invalid reminder plan JSON", e);
        }
    }

    public static ReminderPlan fromJson(String json) {
        try {
            return fromJson(new JSONObject(json));
        } catch (JSONException e) {
            throw new IllegalArgumentException("Invalid reminder plan JSON", e);
        }
    }
}
