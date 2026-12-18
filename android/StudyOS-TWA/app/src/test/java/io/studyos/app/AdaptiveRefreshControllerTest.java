// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

import static org.junit.Assert.assertEquals;

import org.junit.Test;

/**
 * JVM tests for the pure display-mode selection used by {@link AdaptiveRefreshController}: the
 * highest supported refresh rate with the current resolution must win, and modes with another
 * resolution must never be selected.
 */
public class AdaptiveRefreshControllerTest {

    @Test
    public void selectsHighestRefreshRateWithTheSameResolution() {
        int[] ids = {1, 2, 3, 4};
        int[] widths = {1080, 1080, 1080, 1440};
        int[] heights = {2400, 2400, 2400, 3200};
        float[] rates = {60f, 90f, 120f, 144f};
        int index = AdaptiveRefreshController.selectHighestRefreshModeIndex(
                1080, 2400, ids, widths, heights, rates);
        assertEquals(2, index);
        assertEquals(120f, rates[index], 0.001f);
    }

    @Test
    public void neverChangesResolutionEvenWhenAnotherResolutionIsFaster() {
        int[] ids = {1, 2};
        int[] widths = {1080, 1440};
        int[] heights = {2400, 3200};
        float[] rates = {60f, 120f};
        int index = AdaptiveRefreshController.selectHighestRefreshModeIndex(
                1080, 2400, ids, widths, heights, rates);
        assertEquals(0, index);
    }

    @Test
    public void handlesSwappedOrientationDimensionsForTheSameMode() {
        int[] ids = {11, 12};
        int[] widths = {2400, 2400};
        int[] heights = {1080, 1080};
        float[] rates = {60f, 90f};
        int index = AdaptiveRefreshController.selectHighestRefreshModeIndex(
                1080, 2400, ids, widths, heights, rates);
        assertEquals(1, index);
    }

    @Test
    public void selects90When120IsNotSupportedForThatResolution() {
        int[] ids = {21, 22, 23};
        int[] widths = {1080, 1080, 1264};
        int[] heights = {2400, 2400, 2780};
        float[] rates = {60f, 90f, 120f};
        int index = AdaptiveRefreshController.selectHighestRefreshModeIndex(
                1080, 2400, ids, widths, heights, rates);
        assertEquals(1, index);
        assertEquals(90f, rates[index], 0.001f);
    }

    @Test
    public void returnsMinusOneWhenNoModeIsCompatible() {
        int[] ids = {1, 2};
        int[] widths = {1440, 1264};
        int[] heights = {3200, 2780};
        float[] rates = {60f, 120f};
        assertEquals(-1, AdaptiveRefreshController.selectHighestRefreshModeIndex(
                1080, 2400, ids, widths, heights, rates));
    }

    @Test
    public void returnsMinusOneForEmptyNullOrMalformedInput() {
        assertEquals(-1, AdaptiveRefreshController.selectHighestRefreshModeIndex(
                1080, 2400, new int[0], new int[0], new int[0], new float[0]));
        assertEquals(-1, AdaptiveRefreshController.selectHighestRefreshModeIndex(
                1080, 2400, null, new int[]{1080}, new int[]{2400}, new float[]{120f}));
        assertEquals(-1, AdaptiveRefreshController.selectHighestRefreshModeIndex(
                1080, 2400, new int[]{1}, new int[]{1080}, null, new float[]{120f}));
        assertEquals(-1, AdaptiveRefreshController.selectHighestRefreshModeIndex(
                1080, 2400, new int[]{1}, new int[]{1080}, new int[]{2400}, null));
        assertEquals(-1, AdaptiveRefreshController.selectHighestRefreshModeIndex(
                0, 2400, new int[]{1}, new int[]{1080}, new int[]{2400}, new float[]{120f}));
        assertEquals(-1, AdaptiveRefreshController.selectHighestRefreshModeIndex(
                -1080, 2400, new int[]{1}, new int[]{1080}, new int[]{2400}, new float[]{120f}));
    }

    @Test
    public void ignoresInvalidModeEntriesAndKeepsFirstOnTie() {
        int[] ids = {-1, 0, 5, 6};
        int[] widths = {1080, 1080, 1080, 1080};
        int[] heights = {2400, 2400, 2400, 2400};
        float[] rates = {240f, 240f, 120f, 120f};
        // ids -1/0 are invalid; between the two valid 120 Hz modes the first one wins.
        assertEquals(2, AdaptiveRefreshController.selectHighestRefreshModeIndex(
                1080, 2400, ids, widths, heights, rates));

        int[] badIds = {7, 8};
        float[] badRates = {Float.NaN, 90f};
        assertEquals(1, AdaptiveRefreshController.selectHighestRefreshModeIndex(
                1080, 2400, badIds, new int[]{1080, 1080}, new int[]{2400, 2400}, badRates));

        float[] zeroRates = {0f, -60f, Float.POSITIVE_INFINITY};
        assertEquals(-1, AdaptiveRefreshController.selectHighestRefreshModeIndex(
                1080, 2400, new int[]{1, 2, 3}, new int[]{1080, 1080, 1080},
                new int[]{2400, 2400, 2400}, zeroRates));
    }
}
