// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

// Classroom geometry from the finalized StudyOS classroom design.
// Coordinates are in the finalized 390 x 844 design grid; phase is measured in cycles.

export const TAU = Math.PI * 2;
export const SUBJECTS = ['语文', '数学', '英语', '物理', '化学', '生物'];

export const clamp = (value, low = 0, high = 1) => Math.min(high, Math.max(low, value));
export const mix = (a, b, amount) => a + (b - a) * amount;
export const ease = (value) => {
    const v = clamp(value);
    return v * v * (3 - 2 * v);
};

/** Maps the six D7 subjects to their finalized string family. */
export function subjectIndex(subject) {
    const text = String(subject ?? '').trim();
    const exact = SUBJECTS.indexOf(text);
    if (exact >= 0) return exact;
    // D7 currently uses exactly these six names. Be conservative for an unexpected label:
    // stay on the math family rather than inventing a new visual family.
    if (text.includes('语文')) return 0;
    if (text.includes('数学')) return 1;
    if (text.includes('英语') || text.includes('外语')) return 2;
    if (text.includes('物理')) return 3;
    if (text.includes('化学')) return 4;
    if (text.includes('生物')) return 5;
    return 1;
}

export function shape(subject, u, j, t) {
    const i = j - 0.5;
    const b = TAU * t;
    const v = TAU * u;
    const r = Math.sin(b);
    const h = Math.cos(b);
    const m = Math.sin(Math.PI * u);
    switch (subject) {
    case 0:
        // Chinese: long, slow waves with phrase-like pauses.
        return -0.61 * Math.sin(v * 0.83 - 0.62 - b)
            + 0.24 * Math.cos(1.71 * v - 0.6 * r + 0.24)
            + i * (0.76 * Math.sin(0.63 * v - b) - 0.32 * Math.cos(v * 1.36 + 0.3 * r));
    case 1:
        // Mathematics: evenly spaced peaks, constant travel.
        return -0.84 * Math.cos(v - b - 0.16)
            + j * (1.18 * Math.cos(v - b - 0.16 + 0.64) + 0.28 * Math.sin(2 * v - 2 * b + 0.2))
            + 0.15 * (j - 0.38) * Math.cos(v * 2 + b);
    case 2:
        // English: one strong and one weak peak in each group.
        return -0.42 * Math.cos(v - b) - 0.76 * Math.cos(2 * v - 2 * b + 0.5)
            + i * (0.92 * Math.sin(1.5 * v - b - 0.28) - 0.58 * Math.cos(v + b)) + 0.16 * j;
    case 3:
        // Physics: standing wave, fixed nodes, neighbouring spans moving in opposition.
        return Math.sin(v * 1.5) * (0.82 * Math.cos(b - 1.28 * j) + i * 0.4)
            + 0.29 * Math.sin(v * 3) * Math.sin(b + 2 * j);
    case 4:
        // Chemistry: two fine groups approach, interweave, then separate.
        return 0.68 * Math.sin(v * (1.18 + 0.075 * r) + i * 2.7 - 0.5 * b) * Math.cos(0.5 * b + i * 1.7)
            + 0.32 * Math.sin(v * 0.75 - 0.14 + b) + 0.32 * (j - 0.5) * Math.cos(v * 1.16 + b);
    case 5:
        // Biology: opens slowly from the middle and gathers back.
        return (0.73 * Math.sin(v - 0.36) + 0.13 * Math.sin(2 * v + b))
                * (0.64 + 0.34 * Math.cos(b + 0.8 * j))
            + 0.78 * i * (0.3 + 1.3 * m) * Math.sin(v + 0.9 + 0.39 * Math.sin(b))
            + 0.16 * j * h;
    default:
        return 0;
    }
}

const SUBJECT_GAIN = [0.85, 1.04, 0.63, 0.99, 0.89, 0.87];

export function scaled(subject, u, j, t) {
    const r = shape(subject, u, j, t);
    const v = r * SUBJECT_GAIN[subject];
    return v / Math.pow(1 + Math.pow(v, 8), 0.125);
}

/**
 * In-place coordinate writers for the per-frame canvas hot loop. They use the exact same
 * arithmetic and operation order as the array-returning helpers below, so animation output is
 * bit-for-bit equivalent while no per-sample arrays are allocated.
 */
export function lessonInto(out, subject, u, j, phase) {
    out[0] = 390 * u;
    out[1] = 418 + 92 * scaled(subject, u, j, phase);
    return out;
}

/**
 * Hot-path row sampler for the approved lesson family. It evaluates the same formulas as
 * shape()/scaled() for all eight j values while hoisting the per-frame and per-u terms out of the
 * inner loop. Output layout: out[(j * (steps + 1) + n) * 2] = x, +1 = y. The caller reuses the
 * buffer, so the continuous canvas loop allocates nothing. Tests compare this against lessonInto
 * across all six subjects.
 */
const ROW_PRE_A = new Float64Array(8);
const ROW_PRE_B = new Float64Array(8);

export function lessonRowsInto(out, subject, steps, phase, lines = 8) {
    const count = Math.max(1, Math.min(8, lines | 0));
    const total = Math.max(1, steps | 0);
    const b = TAU * phase;
    const sinB = Math.sin(b);
    const cosB = Math.cos(b);
    const preA = ROW_PRE_A;
    const preB = ROW_PRE_B;
    const denom = count > 1 ? count - 1 : 1;
    if (subject === 3) {
        for (let j = 0; j < count; j++) {
            const t = j / denom;
            preA[j] = Math.cos(b - 1.28 * t);
            preB[j] = Math.sin(b + 2 * t);
        }
    } else if (subject === 4) {
        for (let j = 0; j < count; j++) {
            preA[j] = Math.cos(0.5 * b + (j / denom - 0.5) * 1.7);
        }
    } else if (subject === 5) {
        for (let j = 0; j < count; j++) {
            preA[j] = 0.64 + 0.34 * Math.cos(b + 0.8 * (j / denom));
        }
    }
    const gain = SUBJECT_GAIN[subject] ?? SUBJECT_GAIN[1];

    for (let step = 0; step <= total; step++) {
        const u = step / total;
        const v = TAU * u;
        let common0 = 0;
        let common1 = 0;
        let common2 = 0;
        let common3 = 0;
        if (subject === 0) {
            common0 = -0.61 * Math.sin(v * 0.83 - 0.62 - b)
                + 0.24 * Math.cos(1.71 * v - 0.6 * sinB + 0.24);
            common1 = 0.76 * Math.sin(0.63 * v - b)
                - 0.32 * Math.cos(v * 1.36 + 0.3 * sinB);
        } else if (subject === 1) {
            common0 = -0.84 * Math.cos(v - b - 0.16);
            common1 = 1.18 * Math.cos(v - b - 0.16 + 0.64)
                + 0.28 * Math.sin(2 * v - 2 * b + 0.2);
            common2 = 0.15 * Math.cos(2 * v + b);
        } else if (subject === 2) {
            common0 = -0.42 * Math.cos(v - b) - 0.76 * Math.cos(2 * v - 2 * b + 0.5);
            common1 = 0.92 * Math.sin(1.5 * v - b - 0.28) - 0.58 * Math.cos(v + b);
        } else if (subject === 3) {
            common0 = Math.sin(v * 1.5);
            common1 = 0.29 * Math.sin(v * 3);
        } else if (subject === 4) {
            common0 = 0.32 * Math.sin(v * 0.75 - 0.14 + b);
            common1 = 1.18 + 0.075 * sinB;
            common2 = 0.5 * b;
            common3 = Math.cos(v * 1.16 + b);
        } else {
            common0 = 0.73 * Math.sin(v - 0.36) + 0.13 * Math.sin(2 * v + b);
            common1 = 0.78 * (0.3 + 1.3 * Math.sin(Math.PI * u))
                * Math.sin(v + 0.9 + 0.39 * sinB);
            common2 = 0.32 * Math.sin(v * 0.75 - 0.14 + b);
        }
        for (let j = 0; j < count; j++) {
            const t = j / denom;
            let r;
            if (subject === 0) {
                r = common0 + (t - 0.5) * common1;
            } else if (subject === 1) {
                r = common0 + t * common1 + (t - 0.38) * common2;
            } else if (subject === 2) {
                r = common0 + (t - 0.5) * common1 + 0.16 * t;
            } else if (subject === 3) {
                r = common0 * (0.82 * preA[j] + (t - 0.5) * 0.4) + common1 * preB[j];
            } else if (subject === 4) {
                r = 0.68 * Math.sin(v * common1 + (t - 0.5) * 2.7 - common2) * preA[j]
                    + common0 + 0.32 * (t - 0.5) * common3;
            } else {
                r = common0 * preA[j] + (t - 0.5) * common1 + 0.16 * t * cosB;
            }
            const value = r * gain;
            const v2 = value * value;
            const v4 = v2 * v2;
            const v8 = v4 * v4;
            const y = 418 + 92 * (value / Math.sqrt(Math.sqrt(Math.sqrt(1 + v8))));
            const index = (j * (total + 1) + step) * 2;
            out[index] = 390 * u;
            out[index + 1] = y;
        }
    }
    return out;
}

export function circleInto(out, u, j) {
    const t = TAU * u - Math.PI / 2;
    const rad = 157 + 15 * Math.sin(2 * t - 0.33 + 3.4 * j)
        + 9 * Math.sin(3 * t + 0.2 - 1.45 * j) + 13 * (j - 0.5);
    out[0] = 195 + Math.cos(t) * rad;
    out[1] = 320 + Math.sin(t) * rad * (1.07 - 0.1 * j);
    return out;
}

export function cueInto(out, on, u, j) {
    if (on) {
        const a = TAU * u + 0.21 * j;
        out[0] = 195 + (179 - 14 * j) * Math.cos(a) + 14 * Math.sin(2 * a) * j;
        out[1] = 371 + (107 - 34 * j) * Math.sin(2 * a + 0.27 * j)
            - (47 - 119 * j) * Math.cos(a) - 10 * Math.sin(a + 3 * j);
        return out;
    }
    const a = 5.82 * u - 0.85 + j * 0.12;
    const X = 181 * Math.cos(a);
    const Y = (127 - 30 * j) * Math.sin(a) + j * 51 * Math.cos(a);
    out[0] = 195 + X * 0.92 + Y * 0.392;
    out[1] = 371 - X * 0.392 + Y * 0.92 + 8 * Math.sin(2 * a + 0.45 * j);
    return out;
}

/** In-class coordinates for a subject, curve parameter u and line j (0 = main string). */
export function lesson(subject, u, j, phase) {
    return lessonInto([0, 0], subject, u, j, phase);
}

/** Closed break ring; j = 0 is the main string. */
export function circle(u, j) {
    return circleInto([0, 0], u, j);
}

/** Cue geometry: on=true is the crossing double ring before class, false the open ring after class. */
export function cue(on, u, j) {
    return cueInto([0, 0], on, u, j);
}

export function marker(progress) {
    return clamp(progress);
}

export function timeCenter(progress) {
    return Math.max(135, Math.min(255, 390 * marker(progress)));
}

export const pad = (value) => String(value).padStart(2, '0');

export function mmss(seconds) {
    const safe = Math.max(0, Math.floor(Number(seconds) || 0));
    return pad(Math.floor(safe / 60)) + ':' + pad(safe % 60);
}

/**
 * Countdown cells: the finalized 5-glyph MM:SS layout for normal boundaries; an HH:MM:SS
 * layout is added only when a pre-class counter legitimately exceeds 99:59.
 */
export function countdownCells(seconds) {
    const safe = Math.max(0, Math.floor(Number(seconds) || 0));
    if (safe >= 3600) {
        const hours = Math.min(99, Math.floor(safe / 3600));
        const minutes = Math.floor((safe % 3600) / 60);
        const secs = safe % 60;
        return { layout: 'hms', text: pad(hours) + ':' + pad(minutes) + ':' + pad(secs), seconds: safe };
    }
    return { layout: 'ms', text: mmss(safe), seconds: safe };
}

/** Small icon paths used by the task card and foot-row affordances. */
export const ICONS = {
    house: 'M3 10.7 10.5 4Q12 2.7 13.5 4L21 10.7V19Q21 21 19 21H14.6V14.8H9.4V21H5Q3 21 3 19Z',
    cal: 'M3 7Q3 4.5 5.5 4.5H18.5Q21 4.5 21 7V18Q21 21 18 21H6Q3 21 3 18ZM3.5 9H20.5M7.5 2.7V6M16.5 2.7V6M7.5 13H8M12 13H12.5M16.5 13H17M7.5 16.7H8M12 16.7H12.5',
    rec: 'M5 19V12M12 19V4M19 19V8',
    bell: 'M3 17Q6 15 6 10Q6 4 12 4T18 10Q18 15 21 17ZM10 20Q12 22 14 20M12 4V2M2 9Q2 6 4 4M22 9Q22 6 20 4',
    go: 'M5 19 19 5M6 5H19V18',
    next: 'M9 5.5 15.5 12 9 18.5',
    flag: 'M5 21V4Q8 2 12 4Q16 6 20 4V14Q16 16 12 14Q8 12 5 14',
    down: 'M5 9L12 16 19 9',
    up: 'M5 15L12 8 19 15',
    pen: 'M5 15L16.5 3.5Q18 2 20 4Q22 6 20.5 7.5L9 19L3 21Z M14 6L18 10',
    moon: 'M18 17A9 9 0 0 1 7 4A9 9 0 1 0 20 17Z',
};

/**
 * Book / bell / tea contours from the finalized icon asset. The same path index across all
 * three icons is the morph correspondence (outer contour, mid line, small strokes).
 */
export const CONTOURS = [
    [
        'M2.2 18.3V4.75Q8.1 3.55 12 6.8Q15.9 3.55 21.8 4.75V18.3',
        'M2.2 18.3Q7.2 17.15 12 20.15Q16.8 17.15 21.8 18.3',
        'M12 6.8V20.15',
        'M15.6 5.25L15.6 12.4L17.2 11.1L18.85 12.4V4.6Z',
        'M2.2 4.75v.01',
        'M21.8 4.75v.01',
        'M21.8 18.3v.01',
    ],
    [
        'M3.9 17.2Q6 14.8 6 10.25C6 2.05 18 2.05 18 10.25Q18 14.8 20.1 17.2',
        'M3.9 17.2H20.1',
        'M12 2V4',
        'M10 20.25Q12 22.1 14 20.25',
        'M1.8 9Q1.9 5.9 4.1 3.88',
        'M22.2 9Q22.1 5.9 19.9 3.88',
        'M20.1 17.2v.01',
    ],
    [
        'M2.4 9V12.2Q2.4 18 7.75 18H11.7Q17 18 17 12.2V9',
        'M2.4 9H17',
        'M9.7 9v.01',
        'M2.7 21H18',
        'M7.2 6C5.35 4.15 8.68 3.75 7.5 1.7',
        'M12.1 6C10.2 4.15 13.6 3.75 12.35 1.7',
        'M17 9.6H19.2C23.3 9.6 22.3 15.5 17 15.2',
    ],
];
