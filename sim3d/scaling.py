"""Scale rule: lat/lng/alt -> local ENU around the own aircraft -> compressed Webots world coordinates.

Real separations are tens of km, which would make a 40 m airliner a sub-pixel dot. The rule:

1. ENU (east, north, up) in metres around the own aircraft with a local tangent plane
   (equirectangular, error < 0.1 % inside 200 km which is plenty for nearest-K):
       e = dLng * cos(lat0) * R * pi/180,   n = dLat * R * pi/180,   u = alt - alt0
2. Horizontal logarithmic compression, direction preserved:
       d' = H_SCALE * ln(1 + d / H_REF)          (H_SCALE = 20 m, H_REF = 1 km)
       1 km -> 13.9 m, 5 km -> 35.8 m, 10 km -> 48.0 m, 30 km -> 68.7 m, 100 km -> 92.3 m
   Near traffic keeps a readable spacing, far traffic still fits in a ~100 m bubble.
3. Vertical: same idea, smaller scale so the bubble stays flat-ish:
       u' = sign(u) * V_SCALE * ln(1 + |u| / V_REF)   (V_SCALE = 6 m, V_REF = 500 m)
       1 km -> 6.6 m, 10 km -> 18.3 m
4. Aircraft are drawn at a fixed exaggerated size (MODEL_LENGTH_M) independent of distance.

Webots uses ENU (WorldInfo.coordinateSystem "ENU"): x = east, y = north, z = up, yaw about +z
counter-clockwise from +x, so yaw = 90 deg - true_track.
"""
from __future__ import annotations

import math
from typing import Tuple

EARTH_R = 6371008.8
H_SCALE = 20.0
H_REF = 1000.0
V_SCALE = 6.0
V_REF = 500.0
OWN_Z = 3.0  # own drone drawn slightly above the ground plane
MODEL_LENGTH_M = 6.0


def enu(own_lat: float, own_lng: float, own_alt: float, lat: float, lng: float, alt: float) -> Tuple[float, float, float]:
    dlng = (lng - own_lng + 540.0) % 360.0 - 180.0
    e = math.radians(dlng) * math.cos(math.radians(own_lat)) * EARTH_R
    n = math.radians(lat - own_lat) * EARTH_R
    return e, n, alt - own_alt


def compress(e: float, n: float, u: float) -> Tuple[float, float, float]:
    d = math.hypot(e, n)
    if d < 1e-6:
        x = y = 0.0
    else:
        dc = H_SCALE * math.log1p(d / H_REF)
        x, y = e / d * dc, n / d * dc
    z = math.copysign(V_SCALE * math.log1p(abs(u) / V_REF), u) if u else 0.0
    return x, y, z + OWN_Z


def decompress_distance(dc: float) -> float:
    """Inverse of the horizontal compression (world metres -> real metres)."""
    return (math.exp(dc / H_SCALE) - 1.0) * H_REF


def to_world(own_lat: float, own_lng: float, own_alt: float, lat: float, lng: float, alt: float) -> Tuple[float, float, float]:
    return compress(*enu(own_lat, own_lng, own_alt, lat, lng, alt))


def yaw_from_track(track_deg: float) -> float:
    """Webots ENU yaw (rad, CCW from +x/east) from a true track (deg, CW from north)."""
    return math.radians(90.0 - track_deg)


def enu_velocity(speed_mps: float, track_deg: float, vrate_mps: float) -> Tuple[float, float, float]:
    t = math.radians(track_deg)
    return speed_mps * math.sin(t), speed_mps * math.cos(t), vrate_mps
