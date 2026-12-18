#!/usr/bin/env python3
"""Generate StudyOS D3's two original, short chimes.

No external samples or licensed audio are used: every sample is computed below with the Python
standard library. The core chime is a bright ascending bell figure; the auxiliary chime is softer
and lower in amplitude so the wrap-up cue is clearly lighter.

Usage:
    python tools/generate_chimes.py [output_dir]
"""
from __future__ import annotations

import math
import os
import struct
import sys
import wave

SAMPLE_RATE = 44100
CORE_PEAK = 0.55
AUX_PEAK = 0.20


def bell(duration_s: float, notes: list[tuple[float, float, float]]) -> list[float]:
    """notes: (start_s, frequency_hz, length_s). Returns a mono float signal."""
    count = int(duration_s * SAMPLE_RATE)
    samples = [0.0] * count
    for start_s, frequency, length_s in notes:
        start = int(start_s * SAMPLE_RATE)
        length = int(length_s * SAMPLE_RATE)
        for i in range(length):
            t = i / SAMPLE_RATE
            attack = min(1.0, t / 0.006)
            decay = math.exp(-t / 0.42)
            release = 1.0 if t < length_s - 0.09 else max(0.0, (length_s - t) / 0.09)
            envelope = attack * decay * release
            phase = 2.0 * math.pi * frequency * t
            value = (
                math.sin(phase)
                + 0.32 * math.sin(2.0 * phase)
                + 0.12 * math.sin(3.0 * phase)
            ) * envelope
            index = start + i
            if 0 <= index < count:
                samples[index] += value
    return samples


def soft_note(duration_s: float, notes: list[tuple[float, float, float]]) -> list[float]:
    count = int(duration_s * SAMPLE_RATE)
    samples = [0.0] * count
    for start_s, frequency, length_s in notes:
        start = int(start_s * SAMPLE_RATE)
        length = int(length_s * SAMPLE_RATE)
        for i in range(length):
            t = i / SAMPLE_RATE
            attack = min(1.0, t / 0.022)
            decay = math.exp(-t / 0.55)
            release = 1.0 if t < length_s - 0.12 else max(0.0, (length_s - t) / 0.12)
            envelope = attack * decay * release
            phase = 2.0 * math.pi * frequency * t
            value = (math.sin(phase) + 0.14 * math.sin(2.0 * phase)) * envelope
            index = start + i
            if 0 <= index < count:
                samples[index] += value
    return samples


def normalise(samples: list[float], peak: float) -> list[float]:
    maximum = max(abs(sample) for sample in samples) or 1.0
    return [sample * peak / maximum for sample in samples]


def write_wav(path: str, samples: list[float]) -> None:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with wave.open(path, "wb") as handle:
        handle.setnchannels(1)
        handle.setsampwidth(2)
        handle.setframerate(SAMPLE_RATE)
        frames = bytearray()
        for sample in samples:
            clamped = max(-1.0, min(1.0, sample))
            frames.extend(struct.pack("<h", int(round(clamped * 32767.0))))
        handle.writeframes(bytes(frames))


def main() -> int:
    root = os.path.dirname(os.path.abspath(__file__))
    output_dir = sys.argv[1] if len(sys.argv) > 1 else os.path.join(
        root, "..", "app", "src", "main", "res", "raw")
    output_dir = os.path.abspath(output_dir)

    core = bell(2.6, [
        (0.00, 880.00, 1.10),
        (0.30, 1108.73, 1.10),
        (0.62, 1318.51, 1.60),
    ])
    aux = soft_note(1.7, [
        (0.00, 659.25, 0.90),
        (0.26, 783.99, 1.20),
    ])

    write_wav(os.path.join(output_dir, "studyos_core_chime.wav"), normalise(core, CORE_PEAK))
    write_wav(os.path.join(output_dir, "studyos_aux_chime.wav"), normalise(aux, AUX_PEAK))
    print("wrote studyos_core_chime.wav (2.6s, peak %.2f) and studyos_aux_chime.wav (1.7s, peak %.2f) to %s"
          % (CORE_PEAK, AUX_PEAK, output_dir))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
