package io.studyos.app.bells;

import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.Locale;
import java.util.TimeZone;

/**
 * Pure notification text formatting. Times are always shown in Asia/Shanghai, independent of the
 * phone's current time zone. Missing optional fields (teacher, topic, action) are simply omitted;
 * nothing is invented for them.
 */
public final class ReminderText {
    private ReminderText() {}

    public static final String DISPLAY_TIME_ZONE = "Asia/Shanghai";

    public static String formatTime(long epochMs) {
        SimpleDateFormat format = new SimpleDateFormat("HH:mm", Locale.SIMPLIFIED_CHINESE);
        format.setTimeZone(TimeZone.getTimeZone(DISPLAY_TIME_ZONE));
        return format.format(new Date(epochMs));
    }

    /**
     * Collapsed notification title: D2's generated title when supplied, otherwise the original D3
     * rendering of subject and action. The subject is always the first item in both paths.
     */
    public static String title(ReminderEvent event) {
        if (!ReminderEvent.isBlank(event.title)) return event.title.trim();
        String subject = event.subject.trim();
        if (event.type == ReminderType.CLASS_END) {
            return subject + " · 下课";
        }
        if (event.type == ReminderType.WRAP_UP) {
            return subject + " · " + clip(
                    firstNonBlank(event.actionText, "收尾"), 40);
        }
        if (event.type == ReminderType.PREPARATION) {
            return subject + " · " + clip(firstNonBlank(event.actionText, "课前准备"), 40);
        }
        if (event.type == ReminderType.LUNCH_END) {
            return subject + " · " + clip(firstNonBlank(event.actionText, "午休结束"), 40);
        }
        return subject + " · " + clip(firstNonBlank(event.actionText, "上课"), 40);
    }

    /**
     * Expanded body. D2's generated body is used when supplied; if it does not already contain the
     * action text, the first step is appended as its own line so every notification independently
     * states the subject (title), the learning instruction and the class end time. Without D2 copy
     * (for example a click-locator event) the original D3 rendering is kept unchanged.
     */
    public static String body(ReminderEvent event) {
        if (!ReminderEvent.isBlank(event.body)) {
            String text = event.body.trim();
            String action = event.actionText == null ? "" : event.actionText.trim();
            if (!action.isEmpty() && !text.contains(action)) {
                return text + "\n先做：" + clip(action, 120);
            }
            return text;
        }
        String endLine = formatTime(event.sessionEndEpochMs) + " 下课";
        if (event.type == ReminderType.CLASS_END) return endLine;

        StringBuilder body = new StringBuilder(endLine);
        if (!ReminderEvent.isBlank(event.topic)) {
            body.append(" · ").append(clip(event.topic.trim(), 80));
        }
        if (!ReminderEvent.isBlank(event.teacher)) {
            body.append(" · ").append(clip(event.teacher.trim(), 30));
        }
        if (!ReminderEvent.isBlank(event.actionText)) {
            body.append('\n').append("先做：").append(clip(event.actionText.trim(), 120));
        }
        return body.toString();
    }

    public static String collapsedBody(ReminderEvent event) {
        return formatTime(event.sessionEndEpochMs) + " 下课";
    }

    public static String publicTitle() {
        return "StudyOS 课程提醒";
    }

    public static String publicBody() {
        return "打开 StudyOS 查看课程安排";
    }

    private static String firstNonBlank(String value, String fallback) {
        return ReminderEvent.isBlank(value) ? fallback : value.trim();
    }

    private static String clip(String value, int maxCodePoints) {
        int count = value.codePointCount(0, value.length());
        if (count <= maxCodePoints) return value;
        int end = value.offsetByCodePoints(0, maxCodePoints - 1);
        return value.substring(0, end) + "…";
    }
}
