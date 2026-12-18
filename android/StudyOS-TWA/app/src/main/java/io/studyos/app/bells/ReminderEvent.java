package io.studyos.app.bells;

import androidx.annotation.Nullable;

import org.json.JSONException;
import org.json.JSONObject;

/**
 * One reminder event handed to D3 by the plan layer.
 *
 * <p>Identity is {@code accountScope + sessionId + type + triggerAtEpochMs}. The plan version is
 * deliberately NOT part of the identity: a plan re-sync that only changes the version must not
 * create a second bell for the same event. The version is compared with the current plan truth
 * immediately before ringing instead.
 *
 * <p>All timestamps are absolute UTC epoch milliseconds. Display is always rendered in
 * {@code Asia/Shanghai} by {@link ReminderText}; the device time zone is not used.
 */
public final class ReminderEvent {
    private static final String FIELD_ACCOUNT = "accountScope";
    private static final String FIELD_VERSION = "planVersion";
    private static final String FIELD_SESSION = "sessionId";
    private static final String FIELD_TYPE = "type";
    private static final String FIELD_TRIGGER = "triggerAtEpochMs";
    private static final String FIELD_START = "sessionStartEpochMs";
    private static final String FIELD_END = "sessionEndEpochMs";
    private static final String FIELD_SUBJECT = "subject";
    private static final String FIELD_TEACHER = "teacher";
    private static final String FIELD_TOPIC = "topic";
    private static final String FIELD_ACTION = "actionText";
    private static final String FIELD_TITLE = "title";
    private static final String FIELD_BODY = "body";

    public final String accountScope;
    public final String planVersion;
    public final String sessionId;
    @Nullable
    public final ReminderType type;
    public final long triggerAtEpochMs;
    public final long sessionStartEpochMs;
    public final long sessionEndEpochMs;
    public final String subject;
    public final String teacher;
    public final String topic;
    public final String actionText;
    /**
     * Optional D2 notification copy. Empty means "not supplied": ReminderText then falls back to
     * the original D3 rendering. These fields never participate in the event identity.
     */
    public final String title;
    public final String body;

    public ReminderEvent(String accountScope,
                         String planVersion,
                         String sessionId,
                         @Nullable ReminderType type,
                         long triggerAtEpochMs,
                         long sessionStartEpochMs,
                         long sessionEndEpochMs,
                         String subject,
                         @Nullable String teacher,
                         @Nullable String topic,
                         @Nullable String actionText) {
        this(accountScope, planVersion, sessionId, type, triggerAtEpochMs, sessionStartEpochMs,
                sessionEndEpochMs, subject, teacher, topic, actionText, null, null);
    }

    public ReminderEvent(String accountScope,
                         String planVersion,
                         String sessionId,
                         @Nullable ReminderType type,
                         long triggerAtEpochMs,
                         long sessionStartEpochMs,
                         long sessionEndEpochMs,
                         String subject,
                         @Nullable String teacher,
                         @Nullable String topic,
                         @Nullable String actionText,
                         @Nullable String title,
                         @Nullable String body) {
        this.accountScope = accountScope == null ? "" : accountScope;
        this.planVersion = planVersion == null ? "" : planVersion;
        this.sessionId = sessionId == null ? "" : sessionId;
        this.type = type;
        this.triggerAtEpochMs = triggerAtEpochMs;
        this.sessionStartEpochMs = sessionStartEpochMs;
        this.sessionEndEpochMs = sessionEndEpochMs;
        this.subject = subject == null ? "" : subject;
        this.teacher = teacher == null ? "" : teacher;
        this.topic = topic == null ? "" : topic;
        this.actionText = actionText == null ? "" : actionText;
        this.title = title == null ? "" : title;
        this.body = body == null ? "" : body;
    }

    /**
     * Stable event identity. The unit separator cannot appear in normal DTO text and keeps the
     * four fields unambiguous without depending on the plan version.
     */
    public String eventKey() {
        return accountScope + "\u001f" + sessionId + "\u001f"
                + (type == null ? "unknown" : type.wireName) + "\u001f" + triggerAtEpochMs;
    }

    /**
     * Request code for the explicit PendingIntent of this event: first four SHA-256 bytes, so a
     * collision between two scheduled events is not a practical concern. Stable across processes.
     */
    public int requestCode() {
        try {
            byte[] digest = java.security.MessageDigest.getInstance("SHA-256")
                    .digest(eventKey().getBytes(java.nio.charset.StandardCharsets.UTF_8));
            return ((digest[0] & 0xFF) << 24)
                    | ((digest[1] & 0xFF) << 16)
                    | ((digest[2] & 0xFF) << 8)
                    | (digest[3] & 0xFF);
        } catch (java.security.NoSuchAlgorithmException e) {
            return eventKey().hashCode();
        }
    }

    /** Returns null when the event can be scheduled/displayed, otherwise a stable reason code. */
    @Nullable
    public String validateShape() {
        if (isBlank(accountScope)) return "ACCOUNT_MISSING";
        if (isBlank(planVersion)) return "VERSION_MISSING";
        if (isBlank(sessionId)) return "SESSION_MISSING";
        if (type == null) return "TYPE_MISSING";
        if (isBlank(subject)) return "SUBJECT_MISSING";
        if (triggerAtEpochMs <= 0L) return "TRIGGER_MISSING";
        if (sessionStartEpochMs <= 0L || sessionEndEpochMs <= sessionStartEpochMs) {
            return "SESSION_RANGE_INVALID";
        }
        if (type.auxiliary && triggerAtEpochMs > sessionEndEpochMs) {
            return "AUX_AFTER_END";
        }
        if (type == ReminderType.CLASS_START && triggerAtEpochMs > sessionEndEpochMs) {
            return "START_AFTER_END";
        }
        if ((type == ReminderType.PREPARATION || type == ReminderType.LUNCH_END)
                && triggerAtEpochMs > sessionStartEpochMs) {
            return "AUX_AFTER_START";
        }
        return null;
    }

    public JSONObject toJson() {
        try {
            JSONObject o = new JSONObject();
            o.put(FIELD_ACCOUNT, accountScope);
            o.put(FIELD_VERSION, planVersion);
            o.put(FIELD_SESSION, sessionId);
            o.put(FIELD_TYPE, type == null ? JSONObject.NULL : type.wireName);
            o.put(FIELD_TRIGGER, triggerAtEpochMs);
            o.put(FIELD_START, sessionStartEpochMs);
            o.put(FIELD_END, sessionEndEpochMs);
            o.put(FIELD_SUBJECT, subject);
            o.put(FIELD_TEACHER, teacher);
            o.put(FIELD_TOPIC, topic);
            o.put(FIELD_ACTION, actionText);
            o.put(FIELD_TITLE, title);
            o.put(FIELD_BODY, body);
            return o;
        } catch (JSONException e) {
            throw new IllegalStateException("Could not serialise reminder event", e);
        }
    }

    public String toJsonString() {
        return toJson().toString();
    }

    public static ReminderEvent fromJson(JSONObject o) {
        try {
            String wireType = o.isNull(FIELD_TYPE) ? null : o.getString(FIELD_TYPE);
            return new ReminderEvent(
                    o.getString(FIELD_ACCOUNT),
                    o.getString(FIELD_VERSION),
                    o.getString(FIELD_SESSION),
                    ReminderType.fromWire(wireType),
                    o.getLong(FIELD_TRIGGER),
                    o.getLong(FIELD_START),
                    o.getLong(FIELD_END),
                    o.getString(FIELD_SUBJECT),
                    optText(o, FIELD_TEACHER),
                    optText(o, FIELD_TOPIC),
                    optText(o, FIELD_ACTION),
                    optText(o, FIELD_TITLE),
                    optText(o, FIELD_BODY));
        } catch (JSONException e) {
            throw new IllegalArgumentException("Invalid reminder event JSON", e);
        }
    }

    public static ReminderEvent fromJson(String json) {
        try {
            return fromJson(new JSONObject(json));
        } catch (JSONException e) {
            throw new IllegalArgumentException("Invalid reminder event JSON", e);
        }
    }

    public static boolean isBlank(@Nullable String value) {
        return value == null || value.trim().isEmpty();
    }

    private static String optText(JSONObject o, String key) {
        return !o.has(key) || o.isNull(key) ? "" : o.optString(key, "");
    }

    @Override
    public boolean equals(Object other) {
        if (this == other) return true;
        if (!(other instanceof ReminderEvent)) return false;
        ReminderEvent e = (ReminderEvent) other;
        return triggerAtEpochMs == e.triggerAtEpochMs
                && sessionStartEpochMs == e.sessionStartEpochMs
                && sessionEndEpochMs == e.sessionEndEpochMs
                && accountScope.equals(e.accountScope)
                && planVersion.equals(e.planVersion)
                && sessionId.equals(e.sessionId)
                && type == e.type
                && subject.equals(e.subject)
                && teacher.equals(e.teacher)
                && topic.equals(e.topic)
                && actionText.equals(e.actionText)
                && title.equals(e.title)
                && body.equals(e.body);
    }

    @Override
    public int hashCode() {
        int result = accountScope.hashCode();
        result = 31 * result + planVersion.hashCode();
        result = 31 * result + sessionId.hashCode();
        result = 31 * result + (type == null ? 0 : type.hashCode());
        result = 31 * result + Long.hashCode(triggerAtEpochMs);
        result = 31 * result + Long.hashCode(sessionStartEpochMs);
        result = 31 * result + Long.hashCode(sessionEndEpochMs);
        result = 31 * result + subject.hashCode();
        result = 31 * result + teacher.hashCode();
        result = 31 * result + topic.hashCode();
        result = 31 * result + actionText.hashCode();
        result = 31 * result + title.hashCode();
        result = 31 * result + body.hashCode();
        return result;
    }
}
