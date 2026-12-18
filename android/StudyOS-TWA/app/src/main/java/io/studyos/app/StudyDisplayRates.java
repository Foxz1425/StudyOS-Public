// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import java.util.Locale;
import java.util.TreeSet;

/** Pure helpers for reporting the device's real display refresh modes (never a measured fps). */
public final class StudyDisplayRates {

    private StudyDisplayRates() {}

    /** Distinct, positive, ascending refresh rates rounded to 0.01 Hz. */
    public static float[] uniqueSortedRates(float[] raw) {
        if (raw == null) return new float[0];
        TreeSet<Integer> hundredths = new TreeSet<>();
        for (float rate : raw) {
            if (!(rate > 0f) || Float.isNaN(rate) || Float.isInfinite(rate)) continue;
            int key = Math.round(rate * 100f);
            if (key > 0) hundredths.add(key);
        }
        float[] out = new float[hundredths.size()];
        int i = 0;
        for (Integer key : hundredths) out[i++] = key / 100f;
        return out;
    }

    /** "60", "90", "120", "59.94" — at most two decimals, no trailing zeroes. */
    public static String formatRate(float hz) {
        if (!(hz > 0f)) return "";
        float rounded = Math.round(hz * 100f) / 100f;
        if (Math.abs(rounded - Math.round(rounded)) < 0.0001f) {
            return String.valueOf(Math.round(rounded));
        }
        String s = String.format(Locale.US, "%.2f", rounded);
        while (s.endsWith("0")) s = s.substring(0, s.length() - 1);
        if (s.endsWith(".")) s = s.substring(0, s.length() - 1);
        return s;
    }

    /** Joins rates with the Chinese enumeration comma; empty input yields an empty string. */
    public static String formatRateList(float[] raw) {
        float[] rates = uniqueSortedRates(raw);
        if (rates.length == 0) return "";
        // StringBuilder join instead of String.join: minSdk 24 predates java.util.String.join (API 26).
        StringBuilder joined = new StringBuilder();
        for (int i = 0; i < rates.length; i++) {
            if (i > 0) joined.append('、');
            joined.append(formatRate(rates[i]));
        }
        return joined.toString();
    }
}
