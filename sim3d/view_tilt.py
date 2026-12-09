"""Look-down tilt for the 3D view (owner order 2026-12-09): hold Down -> the chase camera and the thermal camera tilt
down together; release -> back to their rest angles. Pure math, unit tested (tests/test_view_tilt.py).

Angles are pitch in radians, positive = nose down (same convention as _yaw_pitch_axis_angle in the supervisor).
The thermal camera follows the chase camera's angle to the horizon, but never looks above the horizon (its rest angle
stays horizon-centred, coredocs 12.4), so at rest the chase camera keeps its slight upward look and the sensor is level.
"""
from __future__ import annotations

import math

CHASE_REST_PITCH = -0.10   # rad, chase camera at rest looks a little upward (aircraft overhead stay in frame)
LOOK_DOWN_PITCH = 0.80     # rad (~46 deg below the horizon) chase camera pitch while Down is held
LOOK_TAU_S = 0.25          # s, smoothing time constant (tilt in and back out)


def step_chase_pitch(current: float, look_down: bool, dt_s: float) -> float:
    """One smoothing step toward LOOK_DOWN_PITCH (held) or CHASE_REST_PITCH (released)."""
    target = LOOK_DOWN_PITCH if look_down else CHASE_REST_PITCH
    a = 1.0 - math.exp(-max(0.0, dt_s) / LOOK_TAU_S)
    nxt = current + a * (target - current)
    return target if abs(target - nxt) < 1e-4 else nxt


def thermal_pitch(chase_pitch: float) -> float:
    """Thermal camera pitch = the chase camera's angle below the horizon, level at rest (never above the horizon)."""
    return max(0.0, chase_pitch)
