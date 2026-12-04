"""CPA (Closest Point of Approach) calculation and deterministic Hard Interlock evasion."""

from __future__ import annotations

import math
from dataclasses import dataclass
from typing import Sequence, Tuple

from rl.config import (
    CPA_LOOKAHEAD_SEC,
    MAX_DELTA_HEADING_DEG,
    MAX_DELTA_SPEED_MPS,
)


@dataclass(frozen=True)
class AircraftState:
    """2D local-tangent-plane aircraft state (km, deg, m/s)."""

    x_km: float
    y_km: float
    heading_deg: float  # 0 = North (+y), 90 = East (+x)
    speed_mps: float

    def velocity_km_per_sec(self) -> Tuple[float, float]:
        rad = math.radians(self.heading_deg)
        speed_km_s = self.speed_mps / 1000.0
        return speed_km_s * math.sin(rad), speed_km_s * math.cos(rad)


@dataclass(frozen=True)
class CpaResult:
    """Closest Point of Approach metrics between ownship and an intruder."""

    current_dist_km: float
    cpa_dist_km: float
    time_to_cpa_sec: float
    is_interlock_triggered: bool


def compute_cpa(
    own: AircraftState,
    intruder: AircraftState,
    safety_km: float,
    lookahead_sec: float = CPA_LOOKAHEAD_SEC,
) -> CpaResult:
    """Compute CPA distance, time to CPA, and whether Hard Interlock must trigger."""
    rx = intruder.x_km - own.x_km
    ry = intruder.y_km - own.y_km
    current_dist = math.hypot(rx, ry)

    ovx, ovy = own.velocity_km_per_sec()
    ivx, ivy = intruder.velocity_km_per_sec()
    rvx = ivx - ovx
    rvy = ivy - ovy

    rv_sq = rvx * rvx + rvy * rvy
    if rv_sq < 1e-12:
        tcpa = 0.0
        cpa_dist = current_dist
    else:
        tcpa = -(rx * rvx + ry * rvy) / rv_sq
        tcpa_clamped = max(0.0, min(tcpa, lookahead_sec))
        cpa_x = rx + rvx * tcpa_clamped
        cpa_y = ry + rvy * tcpa_clamped
        cpa_dist = math.hypot(cpa_x, cpa_y)

    triggered = current_dist < safety_km or (
        0.0 <= tcpa <= lookahead_sec and cpa_dist < safety_km
    )
    return CpaResult(
        current_dist_km=current_dist,
        cpa_dist_km=cpa_dist,
        time_to_cpa_sec=tcpa,
        is_interlock_triggered=triggered,
    )


def clamp_action(delta_heading_deg: float, delta_speed_mps: float) -> Tuple[float, float]:
    """Clamp control deltas to physical actuator limits."""
    dh = max(-MAX_DELTA_HEADING_DEG, min(MAX_DELTA_HEADING_DEG, delta_heading_deg))
    ds = max(-MAX_DELTA_SPEED_MPS, min(MAX_DELTA_SPEED_MPS, delta_speed_mps))
    return dh, ds


def compute_rule_evasion(
    own: AircraftState,
    intruders: Sequence[AircraftState],
    safety_km: float,
) -> Tuple[float, float, bool]:
    """Deterministic rule-based evasion & Hard Interlock check.

    Returns (delta_heading_deg, delta_speed_mps, interlock_triggered).
    """
    most_critical: Tuple[float, AircraftState, CpaResult] | None = None

    for intr in intruders:
        cpa = compute_cpa(own, intr, safety_km)
        if cpa.is_interlock_triggered:
            score = min(cpa.current_dist_km, cpa.cpa_dist_km)
            if most_critical is None or score < most_critical[0]:
                most_critical = (score, intr, cpa)

    if most_critical is None:
        return 0.0, 0.0, False

    _, intr, _ = most_critical
    # Bearing from ownship to intruder (0=North, 90=East)
    dx = intr.x_km - own.x_km
    dy = intr.y_km - own.y_km
    bearing_to_intr = math.degrees(math.atan2(dx, dy)) % 360.0
    rel_bearing = ((bearing_to_intr - own.heading_deg + 540.0) % 360.0) - 180.0

    # Turn away from intruder; if head-on (|rel_bearing| < 15), turn right (+15 deg)
    if abs(rel_bearing) < 15.0:
        dh = MAX_DELTA_HEADING_DEG
    elif rel_bearing >= 0.0:
        dh = -MAX_DELTA_HEADING_DEG
    else:
        dh = MAX_DELTA_HEADING_DEG

    ds = -MAX_DELTA_SPEED_MPS * 0.5  # Slight deceleration during conflict
    dh, ds = clamp_action(dh, ds)
    return dh, ds, True
