"""Low-poly stealth-fighter model matching the G-map marker icons (Resources/others.png, main.png):
top-down diamond wings, swept tailplanes, twin canted fins, pointed nose. Nose along +x, length ~6.4 m
(model size is exaggerated on purpose, see scaling.MODEL_LENGTH_M).

NEAR LOD: body (thick extruded outline) + spine + 2 canted fins + dark canopy  (5 shapes)
MID  LOD: flat outline only (1 shape, same silhouette as the 2D marker)
The thermal colour goes on the shared appearance (DEF AC{i}_APP); the canopy stays dark grey (no saturation)
so OpenCV still segments the aircraft by colour.
"""
from __future__ import annotations

import math
from typing import List, Sequence, Tuple

Vec2 = Tuple[float, float]
Vec3 = Tuple[float, float, float]

# Right half of the top-down outline, nose -> tail (x forward, y left). Mirrored for the left half.
HALF_OUTLINE: List[Vec2] = [
    (3.2, 0.0),     # nose tip
    (2.0, 0.32),    # nose / chine
    (0.9, 0.55),    # wing leading-edge root
    (-1.0, 2.7),    # wing tip front
    (-1.55, 2.7),   # wing tip back
    (-1.45, 0.75),  # wing trailing-edge root
    (-1.85, 0.8),   # tailplane leading root
    (-2.85, 1.75),  # tailplane tip front
    (-3.2, 1.75),   # tailplane tip back
    (-2.95, 0.42),  # tail root
    (-3.2, 0.25),   # exhaust
]


def outline() -> List[Vec2]:
    """Closed outline, counter-clockwise seen from above (+z), no duplicate points."""
    right = [(x, -y) for x, y in HALF_OUTLINE]          # nose -> tail along y<0
    left = [(x, y) for x, y in reversed(HALF_OUTLINE)]  # tail -> nose along y>0
    pts = right + left[:-1]                              # drop the duplicated nose tip
    if polygon_area(pts) < 0:
        pts.reverse()
    return pts

def polygon_area(pts: Sequence[Vec2]) -> float:
    a = 0.0
    for (x1, y1), (x2, y2) in zip(pts, list(pts[1:]) + [pts[0]]):
        a += x1 * y2 - x2 * y1
    return a / 2.0


def extrude(pts: Sequence[Vec2], z0: float, z1: float) -> Tuple[List[Vec3], List[List[int]]]:
    """Top face, bottom face and side walls of a (possibly non-convex) outline."""
    n = len(pts)
    verts: List[Vec3] = [(x, y, z1) for x, y in pts] + [(x, y, z0) for x, y in pts]
    faces: List[List[int]] = [list(range(n)), list(reversed(range(n, 2 * n)))]
    for i in range(n):
        j = (i + 1) % n
        faces.append([i, n + i, n + j, j])  # outward for a CCW outline
    return verts, faces


def spine() -> Tuple[List[Vec3], List[List[int]]]:
    """Raised fuselage ridge (a long low pyramid-like prism)."""
    v = [(2.6, 0.0, 0.06), (1.2, -0.42, 0.06), (1.2, 0.42, 0.06), (-2.9, -0.4, 0.06), (-2.9, 0.4, 0.06),
         (1.0, 0.0, 0.5), (-2.6, 0.0, 0.42)]
    f = [[0, 1, 5], [0, 5, 2], [1, 3, 6, 5], [2, 5, 6, 4], [3, 4, 6]]
    return v, f


def fin(side: int, cant_deg: float = 25.0) -> Tuple[List[Vec3], List[List[int]]]:
    """Twin vertical tail, canted outward like the F-35/F-22 marker. side = +1 (left) / -1 (right)."""
    y0 = 0.55 * side
    h = 1.25
    c = math.radians(cant_deg) * side
    base = [(-1.75, y0), (-2.95, y0)]
    top = [(-2.55, y0 + math.sin(c) * h), (-3.15, y0 + math.sin(c) * h)]
    zt = math.cos(c) * h + 0.1
    v = [(base[0][0], base[0][1], 0.1), (base[1][0], base[1][1], 0.1), (top[1][0], top[1][1], zt), (top[0][0], top[0][1], zt)]
    return v, [[0, 1, 2, 3]]  # thin plate: emitted double-sided by _ifs(solid=False)


def _ifs(verts: Sequence[Vec3], faces: Sequence[Sequence[int]], convex: bool, solid: bool = True) -> str:
    # Webots' IndexedFaceSet has no `solid` field (back faces are culled), so a double-sided
    # thin part is emitted with every face in both windings.
    faces = list(faces) if solid else list(faces) + [list(reversed(f)) for f in faces]
    coords = ", ".join(f"{x:.3f} {y:.3f} {z:.3f}" for x, y, z in verts)
    idx = " ".join(" ".join(str(i) for i in face) + " -1" for face in faces)
    return (f"IndexedFaceSet {{ coord Coordinate {{ point [ {coords} ] }} coordIndex [ {idx} ] "
            f"convex {'TRUE' if convex else 'FALSE'} creaseAngle 0.2 }}")


def near_shapes(app_def: str, app_use: str) -> str:
    body_v, body_f = extrude(outline(), -0.06, 0.06)
    sv, sf = spine()
    lv, lf = fin(+1)
    rv, rf = fin(-1)
    canopy = ("Pose { translation 1.25 0 0.45 children [ Shape { appearance PBRAppearance { baseColor 0.12 0.12 0.13 "
              "roughness 0.2 metalness 0 } geometry Sphere { radius 0.32 subdivision 2 } castShadows FALSE } ] }")
    return (f"Shape {{ appearance {app_def} geometry {_ifs(body_v, body_f, False)} }} "
            f"Shape {{ appearance {app_use} geometry {_ifs(sv, sf, True, solid=False)} }} "
            f"Shape {{ appearance {app_use} geometry {_ifs(lv, lf, True, solid=False)} }} "
            f"Shape {{ appearance {app_use} geometry {_ifs(rv, rf, True, solid=False)} }} "
            f"{canopy}")


def mid_shape(app_use: str) -> str:
    v, f = extrude(outline(), -0.05, 0.05)
    return f"Shape {{ appearance {app_use} castShadows FALSE geometry {_ifs(v, f[:1], False, solid=False)} }}"


def aircraft_node(i: int, park: Vec3) -> str:
    """Pooled aircraft: DEF AC{i} Pose { NEAR group, MID group }; both start parked (hidden)."""
    app = (f"DEF AC{i}_APP PBRAppearance {{ baseColor 0.5 0.5 0.5 emissiveColor 0.5 0.5 0.5 emissiveIntensity 1 "
           f"roughness 1 metalness 0 }}")
    use = f"USE AC{i}_APP"
    px, py, pz = park
    return (f"DEF AC{i} Pose {{ translation {px} {py} {pz} children [ "
            f"Pose {{ children [ {near_shapes(app, use)} ] }} "
            f"Pose {{ translation {px} {py} {pz} children [ {mid_shape(use)} ] }} ] }}")
