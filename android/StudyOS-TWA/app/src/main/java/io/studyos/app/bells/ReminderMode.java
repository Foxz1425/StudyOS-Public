package io.studyos.app.bells;

/** The three user-selected reminder environments. */
public enum ReminderMode {
    HOME("home"),
    LIBRARY("library"),
    SILENT("silent");

    public final String wireName;

    ReminderMode(String wireName) {
        this.wireName = wireName;
    }
}
