#!/usr/bin/env python3
"""Generate StudyOS U4's original, Radar-inspired alarm chimes.

This is NOT an Apple sample. No external or licensed audio is read: every sample is computed
below with the Python standard library.

Sound design brief (an original interpretation of the publicly described "Radar" feel):
  * short, sharp electronic-clock pings with a fast initial attack and a short metallic decay;
  * a continuous train of pulses, 2-5 kHz region for the core alarm, loud first pulse followed
    by a receding group (loud -> soft) that resets at the next group;
  * alternating rising/falling four-tone groups so the pattern undulates instead of being a
    plain message notification;
  * one shared timbre family: the auxiliary chime uses the same voice, lower pitch, slower
    pulses, softer attack and two short groups, so preparation / wrap-up / lunch-end stay
    clearly lighter than the formal class bells.

Usage:
    python tools/generate_radar_chimes.py [output_dir] [--json stats.json]
"""
from __future__ import annotations

import json
import math
import os
import struct
import sys
import wave

SAMPLE_RATE = 44100
CORE_PEAK = 0.72
AUX_PEAK = 0.26
CORE_DURATION_S = 6.4
AUX_DURATION_S = 2.7

# Equal-tempered electronic-clock pitches in the 2-5 kHz region for the alarm; the auxiliary
# chime sits one octave lower so it is lighter but clearly the same instrument family.
E7 = 2637.02
B6 = 1975.53
G6 = 1567.98
E6 = 1318.51


def add_pulse(samples: list[float], start_s: float, frequency: float, length_s: float,
              velocity: float, style: str) -> None:
    """Adds one FM/additive electronic ping with a fast attack and short metallic decay."""
    start = int(round(start_s * SAMPLE_RATE))
    count = int(round(length_s * SAMPLE_RATE))
    if style == "core":
        attack_s, decay_s, glide, glide_tau = 0.0032, 0.060, 0.040, 0.012
        partials = ((1.0, 1.00, 1.00), (2.76, 0.30, 0.55), (5.40, 0.13, 0.34))
        tick_amp, tick_freq, tick_tau = 0.10, 4300.0, 0.0035
    else:
        attack_s, decay_s, glide, glide_tau = 0.0070, 0.095, 0.022, 0.016
        partials = ((1.0, 1.00, 1.00), (2.76, 0.16, 0.50), (5.40, 0.05, 0.28))
        tick_amp, tick_freq, tick_tau = 0.035, 2600.0, 0.0050
    release_s = 0.018
    for i in range(count):
        t = i / SAMPLE_RATE
        if t > length_s:
            break
        attack = min(1.0, t / attack_s)
        release = min(1.0, max(0.0, (length_s - t) / release_s))
        # Frequency glides down quickly after the attack: the "ping" of a sonar-like clock.
        base_phase = 2.0 * math.pi * frequency * (
            t + glide * glide_tau * (1.0 - math.exp(-t / glide_tau)))
        value = 0.0
        for ratio, amplitude, decay_scale in partials:
            tau = decay_s * decay_scale
            value += amplitude * math.exp(-t / tau) * math.sin(base_phase * ratio)
        value += tick_amp * math.exp(-t / tick_tau) * math.sin(
            2.0 * math.pi * tick_freq * t)
        index = start + i
        if 0 <= index < len(samples):
            samples[index] += velocity * attack * release * value


def render_core() -> list[float]:
    samples = [0.0] * int(CORE_DURATION_S * SAMPLE_RATE)
    group_gap = 0.135
    group_period = 1.27
    velocities = (1.00, 0.86, 0.76, 0.67, 0.58, 0.51, 0.45, 0.40)
    # Alternating high->low and low->high four-note groups: a clearly undulating radar sweep.
    group_a = (E7, E7, E7, E7, B6, B6, B6, B6)
    group_b = (B6, B6, B6, B6, E7, E7, E7, E7)
    for group in range(5):
        base = group * group_period
        pitches = group_a if group % 2 == 0 else group_b
        for pulse, frequency in enumerate(pitches):
            add_pulse(samples, base + pulse * group_gap, frequency, 0.150,
                      velocities[pulse], "core")
    return samples


def render_aux() -> list[float]:
    samples = [0.0] * int(AUX_DURATION_S * SAMPLE_RATE)
    group_gap = 0.200
    group_period = 1.36
    velocities = (0.88, 0.77, 0.67, 0.59, 0.52, 0.46)
    # Same metallic voice, lower register, two soft groups; still an undulating short phrase.
    group_a = (G6, G6, G6, E6, E6, E6)
    group_b = (E6, E6, E6, G6, G6, G6)
    for group in range(2):
        base = group * group_period
        pitches = group_a if group % 2 == 0 else group_b
        for pulse, frequency in enumerate(pitches):
            add_pulse(samples, base + pulse * group_gap, frequency, 0.240,
                      velocities[pulse], "aux")
    return samples


def normalise(samples: list[float], peak: float) -> list[float]:
    maximum = max(abs(sample) for sample in samples) or 1.0
    return [sample * peak / maximum for sample in samples]


def write_wav(path: str, samples: list[float]) -> None:
    os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
    with wave.open(path, "wb") as handle:
        handle.setnchannels(1)
        handle.setsampwidth(2)
        handle.setframerate(SAMPLE_RATE)
        frames = bytearray()
        for sample in samples:
            clamped = max(-1.0, min(1.0, sample))
            frames.extend(struct.pack("<h", int(round(clamped * 32767.0))))
        handle.writeframes(bytes(frames))


def stats(samples: list[float], peak: float) -> dict:
    n = len(samples)
    rms = math.sqrt(sum(sample * sample for sample in samples) / n)
    return {
        "duration_s": round(n / SAMPLE_RATE, 3),
        "sample_rate": SAMPLE_RATE,
        "channels": 1,
        "bits": 16,
        "target_peak": peak,
        "peak_abs": round(max(abs(sample) for sample in samples), 4),
        "rms": round(rms, 4),
    }


def main() -> int:
    root = os.path.dirname(os.path.abspath(__file__))
    args = sys.argv[1:]
    json_path = None
    if "--json" in args:
        index = args.index("--json")
        json_path = args[index + 1]
        del args[index:index + 2]
    output_dir = args[0] if args else os.path.join(
        root, "..", "app", "src", "main", "res", "raw")
    output_dir = os.path.abspath(output_dir)

    core = normalise(render_core(), CORE_PEAK)
    aux = normalise(render_aux(), AUX_PEAK)
    write_wav(os.path.join(output_dir, "studyos_radar_core.wav"), core)
    write_wav(os.path.join(output_dir, "studyos_radar_aux.wav"), aux)

    report = {
        "name": "StudyOS 原创雷达风格铃声（非 Apple 原版）",
        "design": {
            "core": {
                "groups": 5, "pulses_per_group": 8, "pulse_spacing_s": 0.135,
                "group_period_s": 1.27, "pitches_hz": [E7, B6],
                "pattern": "E7x4->B6x4 / B6x4->E7x4 alternating",
                "velocity_envelope": "loud first pulse, receding group, reset at next group",
                **stats(core, CORE_PEAK),
            },
            "aux": {
                "groups": 2, "pulses_per_group": 6, "pulse_spacing_s": 0.200,
                "group_period_s": 1.36, "pitches_hz": [G6, E6],
                "pattern": "G6x3->E6x3 / E6x3->G6x3 alternating",
                "velocity_envelope": "softer, slower, lower register, same timbre family",
                **stats(aux, AUX_PEAK),
            },
        },
    }
    if json_path:
        os.makedirs(os.path.dirname(os.path.abspath(json_path)), exist_ok=True)
        with open(json_path, "w", encoding="utf-8") as handle:
            json.dump(report, handle, ensure_ascii=False, indent=2)
            handle.write("\n")
    print("wrote studyos_radar_core.wav (%.2fs, peak %.2f) and studyos_radar_aux.wav "
          "(%.2fs, peak %.2f) to %s" % (
              len(core) / SAMPLE_RATE, CORE_PEAK, len(aux) / SAMPLE_RATE, AUX_PEAK,
              output_dir))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
