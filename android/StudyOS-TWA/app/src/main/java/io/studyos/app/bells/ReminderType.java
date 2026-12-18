package io.studyos.app.bells;

/**
 * D3 reminder event kinds. Core kinds are the formal class start/end bells; every other kind is a
 * lighter auxiliary reminder (preparation, wrap-up, lunch-end) delivered on the auxiliary channel
 * with setExactAndAllowWhileIdle.
 *
 * <p>The wire names are part of the D2/D4 event identity and must not be renamed. D2's
 * {@code class_end_and_start} has no enum of its own: D6 maps it to one formal CLASS_START bell
 * for the class that is starting, so a back-to-back boundary never rings twice at the same instant.
 */
public enum ReminderType {
    CLASS_END("class_end", false),
    CLASS_START("class_start", false),
    WRAP_UP("wrap_up", true),
    PREPARATION("preparation", true),
    LUNCH_END("lunch_end", true);

    public final String wireName;
    public final boolean auxiliary;

    ReminderType(String wireName, boolean auxiliary) {
        this.wireName = wireName;
        this.auxiliary = auxiliary;
    }

    /** Returns the enum for a wire name, or {@code null} for an unknown name. */
    public static ReminderType fromWire(String wireName) {
        if (wireName == null) return null;
        for (ReminderType type : values()) {
            if (type.wireName.equals(wireName)) return type;
        }
        return null;
    }
}
