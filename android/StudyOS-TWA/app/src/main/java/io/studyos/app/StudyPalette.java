// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import android.content.Context;
import android.content.res.Configuration;
import android.content.res.Resources;

/**
 * Native colour roles resolved from the copied study_colors.xml resources (values for day and
 * values-night for the night voyage). The night-mode context is
 * built explicitly instead of relying on the Activity's current uiMode, so an app-chosen web theme
 * can override the system setting for the native chrome too. Only the translucent rule/rim tones
 * are derived here because the supplied palette resource carries the solid roles.
 */
public final class StudyPalette {

    public final boolean dark;
    public final int paper;
    public final int ink;
    public final int muted;
    public final int mainString;
    public final int line;
    public final int emphasis;
    public final int card;
    public final int island;
    public final int glyph;

    private final int rule;
    private final int rim;

    private StudyPalette(Context themed, boolean dark) {
        this.dark = dark;
        Resources resources = themed.getResources();
        android.content.res.Resources.Theme theme = themed.getTheme();
        this.paper = resources.getColor(R.color.study_paper, theme);
        this.ink = resources.getColor(R.color.study_ink, theme);
        this.muted = resources.getColor(R.color.study_muted, theme);
        this.mainString = resources.getColor(R.color.study_main_string, theme);
        this.line = resources.getColor(R.color.study_line, theme);
        this.emphasis = resources.getColor(R.color.study_emphasis, theme);
        this.card = resources.getColor(R.color.study_card, theme);
        this.island = resources.getColor(R.color.study_island, theme);
        this.glyph = resources.getColor(R.color.study_glyph, theme);
        // Design rules: --rule #33271421 (day) / #fff6df24 (night); --rim #fff9 (day) / #e0d8c036.
        this.rule = StudyWidgets.withAlpha(line, dark ? 0x24 : 0x21);
        this.rim = dark ? 0x36E0D8C0 : 0x99FFFFFF;
    }

    public static StudyPalette of(Context context, boolean dark) {
        Configuration configuration = new Configuration(context.getResources().getConfiguration());
        configuration.uiMode = (configuration.uiMode & ~Configuration.UI_MODE_NIGHT_MASK)
                | (dark ? Configuration.UI_MODE_NIGHT_YES : Configuration.UI_MODE_NIGHT_NO);
        Context themed = context.createConfigurationContext(configuration);
        return new StudyPalette(themed, dark);
    }

    /** 13-14% ink rule on paper for row separators and hairlines. */
    public int rule() {
        return rule;
    }

    /** Card / circle-button rim highlight. */
    public int rim() {
        return rim;
    }

    /** Decorative glyph colour for icons sitting on the inverted primary pill. */
    public int primaryIcon() {
        return dark ? island : glyph;
    }
}
