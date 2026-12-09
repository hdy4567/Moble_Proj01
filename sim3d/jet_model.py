"""Low-poly stealth-fighter model matching the G-map marker icons (Resources/others.png, main.png):
top-down diamond wings, swept tailplanes, twin canted fins, pointed nose. Nose along +x, length ~6.4 m
(model size is exaggerated on purpose, see scaling.MODEL_LENGTH_M).

NEAR LOD: painted like the dark-grey 2D marker (others.png): graphite body + canted fins, near-black spine
          and canopy. The thermal colour (shared DEF AC{i}_APP) is only on accents: wing / tailplane leading-edge
          strips, fin tips and the exhaust glow. The accent Shape is the FIRST child of the NEAR group because
          the supervisor falls back to "first Shape's appearance" when nested DEF lookup fails.
MID  LOD: flat outline only (1 shape, same silhouette as the 2D marker), fully thermal-coloured so far
          aircraft stay visible through the fog and OpenCV can still segment them by colour.
Fade-in transparency (AC{i}_APP.transparency) only affects the thermal parts; the grey paint is opaque.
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


FIN_CANT_DEG = 25.0


def fin(side: int, cant_deg: float = FIN_CANT_DEG) -> Tuple[List[Vec3], List[List[int]]]:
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


# Marker paint (others.png): graphite body, darker centre spine, glossy near-black canopy. No saturation.
PAINT_BODY = "PBRAppearance { baseColor 0.24 0.25 0.27 roughness 0.55 metalness 0.35 }"
PAINT_SPINE = "PBRAppearance { baseColor 0.09 0.09 0.10 roughness 0.45 metalness 0.3 }"
PAINT_CANOPY = "PBRAppearance { baseColor 0.05 0.05 0.06 roughness 0.15 metalness 0 }"

# Thermal accent strips on the left half (y > 0), mirrored to the right. Each quad lies inside HALF_OUTLINE.
ACCENT_QUADS: List[List[Vec2]] = [
    [(0.85, 0.56), (-0.98, 2.66), (-1.2, 2.62), (0.45, 0.62)],       # wing leading edge
    [(-1.88, 0.82), (-2.85, 1.73), (-3.05, 1.7), (-2.15, 0.85)],     # tailplane leading edge
]
ACCENT_Z = 0.066  # just above/below the body faces (+-0.06): no z-fighting


def accents() -> Tuple[List[Vec3], List[List[int]]]:
    """Leading-edge strips on the top and bottom skin, both wings (thin plates, emit with solid=False)."""
    verts: List[Vec3] = []
    faces: List[List[int]] = []
    for quad in ACCENT_QUADS:
        for side in (+1, -1):
            pts = [(x, y * side) for x, y in quad]
            if polygon_area(pts) < 0:
                pts.reverse()  # CCW from above
            for z in (ACCENT_Z, -ACCENT_Z):
                base = len(verts)
                verts += [(x, y, z) for x, y in pts]
                faces.append([base, base + 1, base + 2, base + 3])
    return verts, faces


def fin_tip(side: int, frac: float = 0.18) -> Tuple[List[Vec3], List[List[int]]]:
    """Top band of a fin (the upper `frac` of its height), slightly proud of the fin plate."""
    v, _ = fin(side)
    b0, b1, t1, t0 = v
    lerp = lambda a, b: tuple(a[k] + (b[k] - a[k]) * (1 - frac) for k in range(3))  # noqa: E731
    quad = [lerp(b0, t0), lerp(b1, t1), t1, t0]
    c = math.radians(FIN_CANT_DEG) * side
    n = (0.0, math.cos(c), -math.sin(c))  # fin plate normal (the fin leans along (0, sin c, cos c))
    verts: List[Vec3] = []
    for off in (0.012, -0.012):  # one band on each face, off the plate to avoid z-fighting
        verts += [(p[0] + n[0] * off, p[1] + n[1] * off, p[2] + n[2] * off) for p in quad]
    return verts, [[0, 1, 2, 3], [4, 5, 6, 7]]


def exhaust() -> str:
    """Twin nozzle glows at the tail (thermal colour = the 'hot' part of the aircraft)."""
    return " ".join(
        f"Pose {{ translation -3.22 {y:.2f} 0.02 children [ Shape {{ appearance USE_APP castShadows FALSE "
        f"geometry Box {{ size 0.1 0.2 0.14 }} }} ] }}" for y in (0.14, -0.14))


def near_shapes(app_def: str, app_use: str) -> str:
    body_v, body_f = extrude(outline(), -0.06, 0.06)
    sv, sf = spine()
    lv, lf = fin(+1)
    rv, rf = fin(-1)
    av, af = accents()
    ltv, ltf = fin_tip(+1)
    rtv, rtf = fin_tip(-1)
    canopy = (f"Pose {{ translation 1.25 0 0.45 children [ Shape {{ appearance {PAINT_CANOPY} "
              f"geometry Sphere {{ radius 0.32 subdivision 2 }} castShadows FALSE }} ] }}")
    return (f"Shape {{ appearance {app_def} castShadows FALSE geometry {_ifs(av, af, True, solid=False)} }} "
            f"Shape {{ appearance {PAINT_BODY} geometry {_ifs(body_v, body_f, False)} }} "
            f"Shape {{ appearance {PAINT_SPINE} geometry {_ifs(sv, sf, True, solid=False)} }} "
            f"Shape {{ appearance {PAINT_BODY} geometry {_ifs(lv, lf, True, solid=False)} }} "
            f"Shape {{ appearance {PAINT_BODY} geometry {_ifs(rv, rf, True, solid=False)} }} "
            f"Shape {{ appearance {app_use} castShadows FALSE geometry {_ifs(ltv, ltf, True, solid=False)} }} "
            f"Shape {{ appearance {app_use} castShadows FALSE geometry {_ifs(rtv, rtf, True, solid=False)} }} "
            f"{exhaust().replace('USE_APP', app_use)} "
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
