"""Pseudo-thermal colormap for the SYNTHETIC aircraft temperature.

Fully saturated HSV ramp, cold -> hot = blue (240 deg) -> cyan -> green -> yellow -> red (0 deg).
Chosen over iron/inferno because it is trivially invertible from a camera pixel (hue only) and every
value has full saturation, while the rest of the Webots scene (ground, sky, own drone) is kept grey
(saturation ~0). OpenCV can then threshold S > 0.5 to find aircraft and map hue back to temperature.
"""
from __future__ import annotations

import colorsys
from typing import Tuple

T_MIN_C = -40.0
T_MAX_C = 80.0
HUE_COLD_DEG = 240.0


def temp_to_rgb(t_c: float) -> Tuple[float, float, float]:
    f = (min(max(t_c, T_MIN_C), T_MAX_C) - T_MIN_C) / (T_MAX_C - T_MIN_C)
    hue = HUE_COLD_DEG * (1.0 - f) / 360.0
    return colorsys.hsv_to_rgb(hue, 1.0, 1.0)


def hue_deg_to_temp(hue_deg: float) -> float:
    hue_deg = min(max(hue_deg, 0.0), HUE_COLD_DEG)
    return T_MIN_C + (1.0 - hue_deg / HUE_COLD_DEG) * (T_MAX_C - T_MIN_C)


def rgb_to_temp(r: float, g: float, b: float) -> float:
    h, _s, _v = colorsys.rgb_to_hsv(r, g, b)
    hd = h * 360.0
    if hd > 300.0:  # wrap-around (magenta side) is not produced by the ramp; treat as hot
        hd = 0.0
    return hue_deg_to_temp(hd)
