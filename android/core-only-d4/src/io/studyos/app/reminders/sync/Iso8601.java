// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.reminders.sync;

/**
 * Strict ISO-8601 instant parsing without java.time (android minSdk 24 has no java.time without
 * desugaring). Only the absolute form is accepted: "YYYY-MM-DDTHH:MM:SS[.fraction](Z|+HH:MM|-HH:MM)".
 * Local date-times without an offset are rejected: the sync contract requires absolute instants.
 */
public final class Iso8601 {

    private Iso8601() {
    }

    public static long parseMillis(String text) {
        if (text == null) throw new IllegalArgumentException("time_null");
        String s = text.trim();
        if (s.length() < 20) throw new IllegalArgumentException("time_format");
        int year = digits(s, 0, 4);
        expect(s, 4, '-');
        int month = digits(s, 5, 2);
        expect(s, 7, '-');
        int day = digits(s, 8, 2);
        expect(s, 10, 'T');
        int hour = digits(s, 11, 2);
        expect(s, 13, ':');
        int minute = digits(s, 14, 2);
        expect(s, 16, ':');
        int second = digits(s, 17, 2);
        int pos = 19;
        int millis = 0;
        if (pos < s.length() && s.charAt(pos) == '.') {
            pos++;
            int start = pos;
            while (pos < s.length() && Character.isDigit(s.charAt(pos))) pos++;
            int n = pos - start;
            if (n < 1 || n > 9) throw new IllegalArgumentException("time_fraction");
            int i = 0;
            for (; i < 3; i++) {
                millis = millis * 10 + (i < n ? (s.charAt(start + i) - '0') : 0);
            }
        }
        if (pos >= s.length()) throw new IllegalArgumentException("time_offset");
        int offsetMinutes;
        char c = s.charAt(pos);
        if (c == 'Z' || c == 'z') {
            offsetMinutes = 0;
            pos++;
        } else if (c == '+' || c == '-') {
            int sign = c == '-' ? -1 : 1;
            pos++;
            if (pos + 5 > s.length()) throw new IllegalArgumentException("time_offset");
            int oh = digits(s, pos, 2);
            expect(s, pos + 2, ':');
            int om = digits(s, pos + 3, 2);
            if (oh > 18 || om > 59 || (oh == 18 && om != 0)) throw new IllegalArgumentException("time_offset");
            offsetMinutes = sign * (oh * 60 + om);
            pos += 5;
        } else {
            throw new IllegalArgumentException("time_offset");
        }
        if (pos != s.length()) throw new IllegalArgumentException("time_format");

        if (month < 1 || month > 12) throw new IllegalArgumentException("time_date");
        int maxDay = daysInMonth(year, month);
        if (day < 1 || day > maxDay) throw new IllegalArgumentException("time_date");
        if (hour > 23 || minute > 59 || second > 59) throw new IllegalArgumentException("time_date");

        long days = daysFromCivil(year, month, day);
        long seconds = days * 86400L + hour * 3600L + minute * 60L + second;
        return seconds * 1000L + millis - offsetMinutes * 60_000L;
    }

    /** Canonical UTC form used by diagnostics/tests; not used inside the compact state file. */
    public static String formatUtc(long epochMillis) {
        long seconds = Math.floorDiv(epochMillis, 1000L);
        int millis = (int) Math.floorMod(epochMillis, 1000L);
        long days = Math.floorDiv(seconds, 86400L);
        int secOfDay = (int) Math.floorMod(seconds, 86400L);
        int[] ymd = civilFromDays(days);
        StringBuilder sb = new StringBuilder(24);
        pad(sb, ymd[0], 4);
        sb.append('-');
        pad(sb, ymd[1], 2);
        sb.append('-');
        pad(sb, ymd[2], 2);
        sb.append('T');
        pad(sb, secOfDay / 3600, 2);
        sb.append(':');
        pad(sb, (secOfDay / 60) % 60, 2);
        sb.append(':');
        pad(sb, secOfDay % 60, 2);
        if (millis != 0) {
            sb.append('.');
            pad(sb, millis, 3);
        }
        sb.append('Z');
        return sb.toString();
    }

    private static void pad(StringBuilder sb, int value, int width) {
        String v = Integer.toString(value);
        for (int i = v.length(); i < width; i++) sb.append('0');
        sb.append(v);
    }

    private static int digits(String s, int start, int count) {
        if (start + count > s.length()) throw new IllegalArgumentException("time_format");
        int value = 0;
        for (int i = start; i < start + count; i++) {
            char c = s.charAt(i);
            if (c < '0' || c > '9') throw new IllegalArgumentException("time_format");
            value = value * 10 + (c - '0');
        }
        return value;
    }

    private static void expect(String s, int pos, char c) {
        if (pos >= s.length() || s.charAt(pos) != c) throw new IllegalArgumentException("time_format");
    }

    private static int daysInMonth(int year, int month) {
        switch (month) {
            case 2:
                return isLeap(year) ? 29 : 28;
            case 4:
            case 6:
            case 9:
            case 11:
                return 30;
            default:
                return 31;
        }
    }

    private static boolean isLeap(int year) {
        return (year % 4 == 0 && year % 100 != 0) || year % 400 == 0;
    }

    // Howard Hinnant's civil-date algorithms (proleptic Gregorian, days since 1970-01-01).
    private static long daysFromCivil(int y, int m, int d) {
        long yy = y - (m <= 2 ? 1 : 0);
        long era = (yy >= 0 ? yy : yy - 399) / 400;
        long yoe = yy - era * 400;
        long doy = (153L * (m + (m > 2 ? -3 : 9)) + 2) / 5 + d - 1;
        long doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
        return era * 146097 + doe - 719468;
    }

    private static int[] civilFromDays(long z) {
        long zz = z + 719468;
        long era = (zz >= 0 ? zz : zz - 146096) / 146097;
        long doe = zz - era * 146097;
        long yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
        long y = yoe + era * 400;
        long doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
        long mp = (5 * doy + 2) / 153;
        int d = (int) (doy - (153 * mp + 2) / 5 + 1);
        int m = (int) (mp < 10 ? mp + 3 : mp - 9);
        int year = (int) (y + (m <= 2 ? 1 : 0));
        return new int[] { year, m, d };
    }
}
