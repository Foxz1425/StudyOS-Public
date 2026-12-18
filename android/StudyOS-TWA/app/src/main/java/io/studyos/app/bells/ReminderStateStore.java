package io.studyos.app.bells;

import android.content.Context;
import android.content.SharedPreferences;
import android.util.Log;

import androidx.annotation.Nullable;

import org.json.JSONException;
import org.json.JSONObject;

import java.util.Iterator;
import java.util.LinkedHashMap;
import java.util.Map;

/**
 * D3's own scheduling ledger: pending alarms, handled events, last apply/restore results and the
 * permission fingerprint. This is NOT the plan store (D4 owns that); it only records what D3
 * actually registered or dispatched.
 */
public final class ReminderStateStore {
    private static final String TAG = "StudyOSReminders";
    public static final String PREFS_NAME = "studyos-reminders";
    private static final String KEY_PENDING = "pendingEvents";
    private static final String KEY_HANDLED = "handledEvents";
    private static final String KEY_LAST_APPLY = "lastApply";
    private static final String KEY_LAST_RESTORE = "lastRestore";
    private static final String KEY_FINGERPRINT = "permissionFingerprint";
    public static final long RETENTION_MS = 7L * 24L * 60L * 60L * 1000L;
    private static final int MAX_HANDLED = 400;

    private final SharedPreferences prefs;

    public ReminderStateStore(Context context) {
        this.prefs = context.getApplicationContext()
                .getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
    }

    public static final class HandledEntry {
        public final ReminderEvent event;
        public final long handledAtEpochMs;
        public final long postedAtEpochMs;
        public final String outcome;
        public final long latencyMs;
        public final long deliveryLatencyMs;

        public HandledEntry(ReminderEvent event,
                            long handledAtEpochMs,
                            long postedAtEpochMs,
                            String outcome,
                            long latencyMs,
                            long deliveryLatencyMs) {
            this.event = event;
            this.handledAtEpochMs = handledAtEpochMs;
            this.postedAtEpochMs = postedAtEpochMs;
            this.outcome = outcome;
            this.latencyMs = latencyMs;
            this.deliveryLatencyMs = deliveryLatencyMs;
        }

        public boolean posted() {
            return postedAtEpochMs > 0L;
        }

        /**
         * True when this event was actually consumed (posted, suppressed by permission/channel, or
         * claimed for posting). Stale DROP_* outcomes do not block a newer, valid plan version
         * from scheduling the same identity; duplicate broadcasts of any handled outcome are still
         * rejected before this check by {@code ReminderRuntime.handleAlarm}.
         */
        public boolean blocksReschedule() {
            return outcome.startsWith("POSTED") || outcome.startsWith("SUPPRESSED_")
                    || outcome.equals("DISPATCHING") || outcome.equals("FAILED_POST_NOTIFICATION");
        }

        public JSONObject toJson() {
            try {
                JSONObject o = new JSONObject();
                o.put("event", event.toJson());
                o.put("handledAtEpochMs", handledAtEpochMs);
                o.put("postedAtEpochMs", postedAtEpochMs);
                o.put("outcome", outcome);
                o.put("latencyMs", latencyMs);
                o.put("deliveryLatencyMs", deliveryLatencyMs);
                return o;
            } catch (JSONException e) {
                throw new IllegalStateException("Could not serialise handled reminder", e);
            }
        }

        static HandledEntry fromJson(JSONObject o) {
            try {
                return new HandledEntry(
                        ReminderEvent.fromJson(o.getJSONObject("event")),
                        o.getLong("handledAtEpochMs"),
                        o.optLong("postedAtEpochMs", 0L),
                        o.optString("outcome", ""),
                        o.optLong("latencyMs", 0L),
                        o.optLong("deliveryLatencyMs", -1L));
            } catch (JSONException e) {
                throw new IllegalArgumentException("Invalid handled reminder JSON", e);
            }
        }
    }

    public synchronized Map<String, ReminderEvent> loadPending() {
        Map<String, ReminderEvent> result = new LinkedHashMap<>();
        String raw = prefs.getString(KEY_PENDING, "{}");
        try {
            JSONObject object = new JSONObject(raw);
            Iterator<String> keys = object.keys();
            while (keys.hasNext()) {
                String key = keys.next();
                try {
                    result.put(key, ReminderEvent.fromJson(object.getJSONObject(key)));
                } catch (RuntimeException | JSONException e) {
                    Log.w(TAG, "drop corrupt pending reminder " + key);
                }
            }
        } catch (JSONException e) {
            Log.w(TAG, "corrupt pending reminder store");
        }
        return result;
    }

    public synchronized void savePending(Map<String, ReminderEvent> pending) {
        try {
            JSONObject object = new JSONObject();
            for (Map.Entry<String, ReminderEvent> entry : pending.entrySet()) {
                object.put(entry.getKey(), entry.getValue().toJson());
            }
            prefs.edit().putString(KEY_PENDING, object.toString()).commit();
        } catch (JSONException e) {
            throw new IllegalStateException("Could not save pending reminders", e);
        }
    }

    public synchronized Map<String, HandledEntry> loadHandled() {
        Map<String, HandledEntry> result = new LinkedHashMap<>();
        String raw = prefs.getString(KEY_HANDLED, "{}");
        try {
            JSONObject object = new JSONObject(raw);
            Iterator<String> keys = object.keys();
            while (keys.hasNext()) {
                String key = keys.next();
                try {
                    result.put(key, HandledEntry.fromJson(object.getJSONObject(key)));
                } catch (RuntimeException | JSONException e) {
                    Log.w(TAG, "drop corrupt handled reminder " + key);
                }
            }
        } catch (JSONException e) {
            Log.w(TAG, "corrupt handled reminder store");
        }
        return result;
    }

    private synchronized void saveHandled(Map<String, HandledEntry> handled) {
        try {
            JSONObject object = new JSONObject();
            for (Map.Entry<String, HandledEntry> entry : handled.entrySet()) {
                object.put(entry.getKey(), entry.getValue().toJson());
            }
            prefs.edit().putString(KEY_HANDLED, object.toString()).commit();
        } catch (JSONException e) {
            throw new IllegalStateException("Could not save handled reminders", e);
        }
    }

    @Nullable
    public synchronized HandledEntry getHandled(String eventKey) {
        return loadHandled().get(eventKey);
    }

    public synchronized void putHandled(HandledEntry entry) {
        Map<String, HandledEntry> handled = loadHandled();
        handled.put(entry.event.eventKey(), entry);
        if (handled.size() > MAX_HANDLED) {
            String oldestKey = null;
            long oldestAt = Long.MAX_VALUE;
            for (Map.Entry<String, HandledEntry> e : handled.entrySet()) {
                if (e.getValue().handledAtEpochMs < oldestAt) {
                    oldestAt = e.getValue().handledAtEpochMs;
                    oldestKey = e.getKey();
                }
            }
            if (oldestKey != null) handled.remove(oldestKey);
        }
        saveHandled(handled);
    }

    public synchronized void prune(long now) {
        boolean changedHandled = false;
        Map<String, HandledEntry> handled = loadHandled();
        Iterator<Map.Entry<String, HandledEntry>> iterator = handled.entrySet().iterator();
        while (iterator.hasNext()) {
            HandledEntry entry = iterator.next().getValue();
            if (entry.handledAtEpochMs < now - RETENTION_MS) {
                iterator.remove();
                changedHandled = true;
            }
        }
        if (changedHandled) saveHandled(handled);

        Map<String, ReminderEvent> pending = loadPending();
        boolean changedPending = false;
        Iterator<Map.Entry<String, ReminderEvent>> pendingIterator = pending.entrySet().iterator();
        while (pendingIterator.hasNext()) {
            ReminderEvent event = pendingIterator.next().getValue();
            if (event.triggerAtEpochMs < now - RETENTION_MS) {
                pendingIterator.remove();
                changedPending = true;
            }
        }
        if (changedPending) savePending(pending);
    }

    public synchronized void saveLastApply(ReminderApplyResult result) {
        prefs.edit().putString(KEY_LAST_APPLY, result.toJsonString()).commit();
    }

    public synchronized void clearLastApply() {
        prefs.edit().remove(KEY_LAST_APPLY).commit();
    }

    @Nullable
    public synchronized ReminderApplyResult loadLastApply() {
        String raw = prefs.getString(KEY_LAST_APPLY, null);
        if (raw == null) return null;
        try {
            return ReminderApplyResult.fromJson(raw);
        } catch (RuntimeException e) {
            Log.w(TAG, "corrupt last apply result");
            return null;
        }
    }

    public synchronized void saveLastRestore(String reason, long requestedAtEpochMs,
                                             boolean delegatePresent, @Nullable String error) {
        try {
            JSONObject o = new JSONObject();
            o.put("reason", reason);
            o.put("requestedAtEpochMs", requestedAtEpochMs);
            o.put("delegatePresent", delegatePresent);
            o.put("error", error == null ? JSONObject.NULL : error);
            prefs.edit().putString(KEY_LAST_RESTORE, o.toString()).commit();
        } catch (JSONException e) {
            Log.w(TAG, "could not save restore status", e);
        }
    }

    @Nullable
    public synchronized JSONObject loadLastRestore() {
        String raw = prefs.getString(KEY_LAST_RESTORE, null);
        if (raw == null) return null;
        try {
            return new JSONObject(raw);
        } catch (JSONException e) {
            return null;
        }
    }

    @Nullable
    public synchronized String getPermissionFingerprint() {
        return prefs.getString(KEY_FINGERPRINT, null);
    }

    public synchronized void savePermissionFingerprint(String fingerprint) {
        prefs.edit().putString(KEY_FINGERPRINT, fingerprint).commit();
    }

    public synchronized void clearAll() {
        prefs.edit().clear().commit();
    }
}
