// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app;

/**
 * Java port of the web classroom's pure waveform geometry (src/.../js/classroom/geometry.js).
 * Used only as the destination of the launch handover, so the native strings can bend into the
 * exact eight strings the live page is drawing at the moment of handoff, including the continuing
 * classroom phase. It contains no copy, teacher, task or other classroom content.
 */
final class StudyLaunchGeometry {

    static final double TAU = Math.PI * 2.0;
    private static final double[] SUBJECT_GAIN = {0.85, 1.04, 0.63, 0.99, 0.89, 0.87};

    private StudyLaunchGeometry() {}

    static float[] lesson(int subject, float u, float j, double phase) {
        double x = 390.0 * u;
        double y = 418.0 + 92.0 * scaled(subject, u, j, phase);
        return new float[]{(float) x, (float) y};
    }

    static float[] circle(float u, float j) {
        double t = TAU * u - Math.PI / 2.0;
        double rad = 157.0 + 15.0 * Math.sin(2.0 * t - 0.33 + 3.4 * j)
                + 9.0 * Math.sin(3.0 * t + 0.2 - 1.45 * j) + 13.0 * (j - 0.5);
        double x = 195.0 + Math.cos(t) * rad;
        double y = 320.0 + Math.sin(t) * rad * (1.07 - 0.1 * j);
        return new float[]{(float) x, (float) y};
    }

    static double scaled(int subject, float u, float j, double phase) {
        double r = shape(subject, u, j, phase);
        double gain = SUBJECT_GAIN[Math.max(0, Math.min(SUBJECT_GAIN.length - 1, subject))];
        double v = r * gain;
        return v / Math.pow(1.0 + Math.pow(v, 8.0), 0.125);
    }

    static double shape(int subject, float u, float j, double t) {
        double i = j - 0.5;
        double b = TAU * t;
        double v = TAU * u;
        double r = Math.sin(b);
        double h = Math.cos(b);
        double m = Math.sin(Math.PI * u);
        switch (subject) {
            case 0:
                return -0.61 * Math.sin(v * 0.83 - 0.62 - b)
                        + 0.24 * Math.cos(1.71 * v - 0.6 * r + 0.24)
                        + i * (0.76 * Math.sin(0.63 * v - b) - 0.32 * Math.cos(v * 1.36 + 0.3 * r));
            case 1:
                return -0.84 * Math.cos(v - b - 0.16)
                        + j * (1.18 * Math.cos(v - b - 0.16 + 0.64)
                        + 0.28 * Math.sin(2.0 * v - 2.0 * b + 0.2))
                        + 0.15 * (j - 0.38) * Math.cos(v * 2.0 + b);
            case 2:
                return -0.42 * Math.cos(v - b) - 0.76 * Math.cos(2.0 * v - 2.0 * b + 0.5)
                        + i * (0.92 * Math.sin(1.5 * v - b - 0.28) - 0.58 * Math.cos(v + b))
                        + 0.16 * j;
            case 3:
                return Math.sin(v * 1.5) * (0.82 * Math.cos(b - 1.28 * j) + i * 0.4)
                        + 0.29 * Math.sin(v * 3.0) * Math.sin(b + 2.0 * j);
            case 4:
                return 0.68 * Math.sin(v * (1.18 + 0.075 * r) + i * 2.7 - 0.5 * b)
                        * Math.cos(0.5 * b + i * 1.7)
                        + 0.32 * Math.sin(v * 0.75 - 0.14 + b)
                        + 0.32 * (j - 0.5) * Math.cos(v * 1.16 + b);
            case 5:
                return (0.73 * Math.sin(v - 0.36) + 0.13 * Math.sin(2.0 * v + b))
                        * (0.64 + 0.34 * Math.cos(b + 0.8 * j))
                        + 0.78 * i * (0.3 + 1.3 * m) * Math.sin(v + 0.9 + 0.39 * Math.sin(b))
                        + 0.16 * j * h;
            default:
                return 0.0;
        }
    }
}
