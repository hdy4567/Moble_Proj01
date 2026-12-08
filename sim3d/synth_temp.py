"""Python port of Services/SyntheticTemperature.cs (SYNTHETIC data, used by the benchmark source).
Must give identical values to the C# version (tested in tests/test_sim3d.py with C# reference vectors)."""
from __future__ import annotations

import math

LABEL = "SYNTH"


def isa_c(alt_m: float) -> float:
    h = min(max(alt_m, 0.0), 11000.0)
    return 15.0 - 6.5 * h / 1000.0


def fnv1a(s: str) -> int:
    h = 2166136261
    for ch in s.lower():
        h ^= ord(ch)
        h = (h * 16777619) & 0xFFFFFFFF
    return h


def hot_spot_c(icao24: str) -> float:
    return 20.0 + ((fnv1a(icao24) & 0xFFFF) / 65535.0) * 40.0


def noise_c(icao24: str, now_unix: float) -> float:
    h = fnv1a(f"{icao24}:{int(math.floor(now_unix))}")
    return (((h >> 8) / float(1 << 24)) * 2.0 - 1.0) * 0.5


def compute(icao24: str, alt_m: float, now_unix: float) -> float:
    return isa_c(alt_m) + hot_spot_c(icao24) + noise_c(icao24, now_unix)
