"""Game-style low-poly 3D jet built from the G-map marker for other aircraft (Resources/others.png: a dark-grey
F-35-like stealth fighter seen from above). Nose along +x, z up, length ~6.6 m (model size is exaggerated on
purpose, see scaling.MODEL_LENGTH_M). The own aircraft (white marker, main.png) is the Mavic drone, not this model.

NEAR LOD (real 3D, ~320 triangles, all closed solids with outward faces, back faces culled):
  * fuselage  lofted faceted stealth cross-sections (flat belly, chines, sloped top), pointed nose
  * wings / tailplanes  tapered, with thickness (diamond airfoil: LE -> ridge at 40 % chord -> TE)
  * twin canted fins  same airfoil builder, canted 25 deg outward
  * canopy  faceted bubble, dark gold tint;  side intakes;  single engine nozzle
  Paint = the marker palette (graphite body, near-black details). Temperature (SYNTH) is a secondary cue only:
  the shared DEF AC{i}_APP colour sits on the wing leading-edge strips, fin tips and the exhaust glow. The accent
  Shape is the FIRST child of the NEAR group because the supervisor falls back to "first Shape's appearance"
  when nested DEF lookup fails.
MID LOD: flat marker silhouette (outline()), grey face + thin thermal rim behind it; the supervisor tilts it
  toward the camera (billboard), 2 shapes.
Fade-in transparency (AC{i}_APP.transparency) only affects the thermal parts; the grey paint is opaque.
"""
from __future__ import annotations

import math
from typing import Callable, List, Sequence, Tuple

Vec2 = Tuple[float, float]
Vec3 = Tuple[float, float, float]
Mesh = Tuple[List[Vec3], List[List[int]]]

# Right half of the top-down marker outline, nose -> tail (x forward, y left). Mirrored for the left half.
# Used for the MID LOD silhouette; the 3D parts below follow the same plan view.
HALF_OUTLINE: List[Vec2] = [
    (3.3, 0.0),     # nose tip
    (2.0, 0.32),    # nose / chine
    (0.9, 0.62),    # wing leading-edge root
    (-1.0, 2.7),    # wing tip front
    (-1.55, 2.7),   # wing tip back
    (-1.45, 0.72),  # wing trailing-edge root
    (-1.85, 0.6),   # tailplane leading root
    (-2.85, 1.75),  # tailplane tip front
    (-3.2, 1.75),   # tailplane tip back
    (-3.0, 0.42),   # tail root
    (-3.3, 0.2),    # nozzle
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


# ---------------------------------------------------------------------------------------------- mesh helpers

def _newell(verts: Sequence[Vec3], face: Sequence[int]) -> Vec3:
    nx = ny = nz = 0.0
    for a, b in zip(face, list(face[1:]) + [face[0]]):
        (x1, y1, z1), (x2, y2, z2) = verts[a], verts[b]
        nx += (y1 - y2) * (z1 + z2)
        ny += (z1 - z2) * (x1 + x2)
        nz += (x1 - x2) * (y1 + y2)
    return nx, ny, nz


def orient_outward(verts: Sequence[Vec3], faces: List[List[int]], centre: Vec3 | None = None) -> List[List[int]]:
    """Flip every face whose normal points toward the part's centre (convex-ish closed parts). Webots culls back
    faces, so a closed solid with outward winding needs no double-sided faces (half the triangles)."""
    if centre is None:
        n = len(verts)
        centre = (sum(v[0] for v in verts) / n, sum(v[1] for v in verts) / n, sum(v[2] for v in verts) / n)
    out = []
    for f in faces:
        nrm = _newell(verts, f)
        fc = [sum(verts[i][k] for i in f) / len(f) for k in range(3)]
        d = sum(nrm[k] * (fc[k] - centre[k]) for k in range(3))
        out.append(list(f) if d >= 0 else list(reversed(f)))
    return out


def loft(rings: Sequence[Sequence[Vec3]], cap_start: bool = True, cap_end: bool = True) -> Mesh:
    """Skin between same-size rings (a ring of 1 point = a tip). Faces are oriented outward afterwards."""
    verts: List[Vec3] = []
    starts = []
    for r in rings:
        starts.append(len(verts))
        verts += list(r)
    faces: List[List[int]] = []
    for a in range(len(rings) - 1):
        ra, rb = rings[a], rings[a + 1]
        sa, sb = starts[a], starts[a + 1]
        if len(ra) == 1:                       # tip -> ring fan
            faces += [[sa, sb + k, sb + (k + 1) % len(rb)] for k in range(len(rb))]
        elif len(rb) == 1:                     # ring -> tip fan
            faces += [[sa + k, sb, sa + (k + 1) % len(ra)] for k in range(len(ra))]
        else:
            n = len(ra)
            faces += [[sa + k, sb + k, sb + (k + 1) % n, sa + (k + 1) % n] for k in range(n)]
    if cap_start and len(rings[0]) > 2:
        faces.append([starts[0] + k for k in range(len(rings[0]))])
    if cap_end and len(rings[-1]) > 2:
        faces.append([starts[-1] + k for k in range(len(rings[-1]))])
    return verts, orient_outward(verts, faces)


def merge(*meshes: Mesh) -> Mesh:
    verts: List[Vec3] = []
    faces: List[List[int]] = []
    for v, f in meshes:
        base = len(verts)
        verts += v
        faces += [[base + i for i in face] for face in f]
    return verts, faces


def triangles(mesh: Mesh) -> int:
    return sum(len(f) - 2 for f in mesh[1])


# ---------------------------------------------------------------------------------------------- parts

# fuselage stations: x, half width, belly z, chine z, top z (faceted stealth section)
FUSELAGE = [
    (2.75, 0.17, -0.11, 0.00, 0.13),
    (2.0, 0.34, -0.20, 0.00, 0.27),
    (1.1, 0.60, -0.29, 0.02, 0.37),
    (0.0, 0.72, -0.32, 0.03, 0.40),
    (-1.2, 0.72, -0.30, 0.03, 0.36),
    (-2.3, 0.56, -0.26, 0.03, 0.30),
    (-3.0, 0.36, -0.20, 0.02, 0.22),
]
NOSE_TIP: Vec3 = (3.3, 0.0, 0.01)


def _section(x: float, w: float, zb: float, zc: float, zt: float) -> List[Vec3]:
    zs = zc + 0.6 * (zt - zc)
    return [(x, -w, zc), (x, -0.55 * w, zb), (x, 0.55 * w, zb), (x, w, zc),
            (x, 0.62 * w, zs), (x, 0.24 * w, zt), (x, -0.24 * w, zt), (x, -0.62 * w, zs)]


def fuselage() -> Mesh:
    return loft([[NOSE_TIP]] + [_section(*s) for s in FUSELAGE])


def _airfoil_ring(le: float, te: float, half_thick: float) -> List[Tuple[float, float]]:
    """(chord x, thickness offset) ring: LE, ridge top (40 % chord), TE, ridge bottom."""
    mid = le + 0.4 * (te - le)
    return [(le, 0.0), (mid, half_thick), (te, 0.0), (mid, -half_thick)]


def lifting_surface(root: Tuple[float, float, float], tip: Tuple[float, float, float], span: float,
                    to_world: Callable[[float, float, float], Vec3]) -> Mesh:
    """root/tip = (LE x, TE x, half thickness); to_world(x, s, t) maps chord x, span s, thickness t."""
    rings = [[to_world(x, s, t) for x, t in _airfoil_ring(*sec)] for sec, s in ((root, 0.0), (tip, span))]
    return loft(rings)


WING_ROOT_Y, WING_Z = 0.5, 0.0
WING_ROOT, WING_TIP, WING_SPAN = (0.9, -1.45, 0.08), (-1.0, -1.55, 0.02), 2.2
TAIL_ROOT_Y, TAIL_Z = 0.45, 0.04
TAIL_ROOT, TAIL_TIP, TAIL_SPAN = (-1.85, -3.0, 0.045), (-2.85, -3.2, 0.015), 1.3
FIN_CANT_DEG, FIN_ROOT_Y, FIN_ROOT_Z = 25.0, 0.42, 0.28
FIN_ROOT, FIN_TIP, FIN_SPAN = (-1.75, -2.95, 0.04), (-2.55, -3.15, 0.015), 1.2


def _wing_map(side: int, root_y: float, z: float) -> Callable[[float, float, float], Vec3]:
    return lambda x, s, t: (x, side * (root_y + s), z + t)


def _fin_map(side: int) -> Callable[[float, float, float], Vec3]:
    c = math.radians(FIN_CANT_DEG)
    # span direction leans outward (side*sin c, cos c); thickness along the plate normal (side*cos c, -sin c)
    return lambda x, s, t: (x, side * (FIN_ROOT_Y + s * math.sin(c) + t * math.cos(c)),
                            FIN_ROOT_Z + s * math.cos(c) - t * math.sin(c))


def wing(side: int) -> Mesh:
    return lifting_surface(WING_ROOT, WING_TIP, WING_SPAN, _wing_map(side, WING_ROOT_Y, WING_Z))


def tailplane(side: int) -> Mesh:
    return lifting_surface(TAIL_ROOT, TAIL_TIP, TAIL_SPAN, _wing_map(side, TAIL_ROOT_Y, TAIL_Z))


def fin(side: int) -> Mesh:
    return lifting_surface(FIN_ROOT, FIN_TIP, FIN_SPAN, _fin_map(side))


def canopy() -> Mesh:
    """Faceted bubble sitting on the fuselage top between x 2.3 and 0.3."""
    def ring(x: float, w: float, zb: float, h: float) -> List[Vec3]:
        return [(x, -w, zb), (x, -0.7 * w, zb + 0.65 * h), (x, 0.0, zb + h), (x, 0.7 * w, zb + 0.65 * h), (x, w, zb)]
    return loft([[(2.35, 0.0, 0.25)], ring(1.8, 0.2, 0.29, 0.15), ring(1.2, 0.25, 0.34, 0.2),
                 ring(0.65, 0.2, 0.37, 0.12), [(0.3, 0.0, 0.40)]])


def intake(side: int) -> Mesh:
    """Side air intake: a wedge on the chine (diverterless bump style), open face painted black separately."""
    y0, y1 = 0.5 * side, 0.74 * side
    front = [(1.45, y0, -0.18), (1.45, y1, -0.14), (1.45, y1, 0.12), (1.45, y0, 0.2)]
    back = [(0.2, y0, -0.24), (0.2, 0.68 * side, -0.2), (0.2, 0.68 * side, 0.1), (0.2, y0, 0.24)]
    return loft([front, back])


def intake_mouth(side: int) -> Mesh:
    """Black inlet face just in front of the intake wedge."""
    y0, y1 = 0.52 * side, 0.72 * side
    v = [(1.46, y0, -0.16), (1.46, y1, -0.12), (1.46, y1, 0.1), (1.46, y0, 0.18)]
    return v, orient_outward(v, [[0, 1, 2, 3]], centre=(0.0, y0, 0.0))


def nozzle() -> Mesh:
    """Single engine nozzle (octagonal, tapering), its exit face is the thermal glow (separate mesh)."""
    def ring(x: float, r: float) -> List[Vec3]:
        return [(x, r * math.cos(a), 0.01 + r * math.sin(a)) for a in (k * math.pi / 4 for k in range(8))]
    return loft([ring(-2.95, 0.27), ring(-3.25, 0.24), ring(-3.45, 0.2)], cap_end=False)


def exhaust_glow() -> Mesh:
    v = [(-3.43, 0.17 * math.cos(a), 0.01 + 0.17 * math.sin(a)) for a in (k * math.pi / 4 for k in range(8))]
    return v, orient_outward(v, [list(range(8))], centre=(0.0, 0.0, 0.01))


# thermal accents: leading-edge strips on the wing/tailplane top surface, fin tips
ACCENT_RAISE = 0.008


def _le_strip(root, tip, span, to_world, f0: float = 0.04, f1: float = 0.3) -> Mesh:
    """Strip on the upper front facet (LE -> ridge), fractions f0..f1 of that facet, lifted to avoid z-fighting."""
    pts = []
    for sec, s in ((root, 0.0), (tip, span)):
        le, te, h = sec
        mid = le + 0.4 * (te - le)
        for f in (f0, f1):
            pts.append(to_world(le + f * (mid - le), s, f * h + ACCENT_RAISE))
    v = [pts[0], pts[1], pts[3], pts[2]]
    return v, orient_outward(v, [[0, 1, 2, 3]], centre=(v[0][0], v[0][1], v[0][2] - 1.0))  # face up


def _fin_tip(side: int, frac: float = 0.2) -> Mesh:
    """Top band of a fin on both faces (closed thin box around the fin tip)."""
    m = _fin_map(side)
    s0, s1 = FIN_SPAN * (1 - frac), FIN_SPAN + 0.01

    def sec(s: float) -> Tuple[float, float, float]:
        k = s / FIN_SPAN
        return tuple(r + (t - r) * min(k, 1.0) for r, t in zip(FIN_ROOT, FIN_TIP))  # type: ignore[return-value]
    rings = []
    for s in (s0, s1):
        le, te, h = sec(s)
        rings.append([m(x, s, t) for x, t in _airfoil_ring(le + 0.01, te - 0.01, h + 0.006)])
    return loft(rings)


def accents() -> Mesh:
    parts = []
    for side in (+1, -1):
        parts.append(_le_strip(WING_ROOT, WING_TIP, WING_SPAN, _wing_map(side, WING_ROOT_Y, WING_Z)))
        parts.append(_le_strip(TAIL_ROOT, TAIL_TIP, TAIL_SPAN, _wing_map(side, TAIL_ROOT_Y, TAIL_Z)))
        parts.append(_fin_tip(side))
    parts.append(exhaust_glow())
    return merge(*parts)


def body() -> Mesh:
    return merge(fuselage(), wing(+1), wing(-1), tailplane(+1), tailplane(-1), fin(+1), fin(-1),
                 intake(+1), intake(-1), nozzle())


def _ifs(verts: Sequence[Vec3], faces: Sequence[Sequence[int]], convex: bool, solid: bool = True) -> str:
    # Webots' IndexedFaceSet has no `solid` field (back faces are culled), so a double-sided
    # thin part is emitted with every face in both windings.
    faces = list(faces) if solid else list(faces) + [list(reversed(f)) for f in faces]
    coords = ", ".join(f"{x:.3f} {y:.3f} {z:.3f}" for x, y, z in verts)
    idx = " ".join(" ".join(str(i) for i in face) + " -1" for face in faces)
    return (f"IndexedFaceSet {{ coord Coordinate {{ point [ {coords} ] }} coordIndex [ {idx} ] "
            f"convex {'TRUE' if convex else 'FALSE'} creaseAngle 0.35 }}")


# Marker paint (others.png): graphite body, near-black intakes/nozzle, dark gold-tinted canopy. No saturation.
PAINT_BODY = "PBRAppearance { baseColor 0.27 0.28 0.30 roughness 0.55 metalness 0.35 }"
PAINT_DARK = "PBRAppearance { baseColor 0.08 0.08 0.09 roughness 0.5 metalness 0.4 }"
PAINT_CANOPY = "PBRAppearance { baseColor 0.16 0.13 0.06 roughness 0.08 metalness 0.7 }"


def near_shapes(app_def: str, app_use: str) -> str:
    av, af = accents()
    bv, bf = body()
    cv, cf = canopy()
    dark = merge(intake_mouth(+1), intake_mouth(-1))
    return (f"Shape {{ appearance {app_def} castShadows FALSE geometry {_ifs(av, af, True)} }} "
            f"Shape {{ appearance {PAINT_BODY} geometry {_ifs(bv, bf, True)} }} "
            f"Shape {{ appearance {PAINT_DARK} castShadows FALSE geometry {_ifs(*dark, True)} }} "
            f"Shape {{ appearance {PAINT_CANOPY} castShadows FALSE geometry {_ifs(cv, cf, True)} }}")


def near_triangles() -> int:
    return sum(triangles(m) for m in (accents(), body(), canopy(), merge(intake_mouth(+1), intake_mouth(-1))))


# MID LOD paint: the marker graphite, slightly self-lit so a far silhouette does not go black against the sky
PAINT_MID = "PBRAppearance { baseColor 0.24 0.25 0.27 emissiveColor 0.12 0.12 0.13 roughness 0.6 metalness 0.3 }"
MID_RIM_SCALE = 1.14  # thermal rim = the same outline 14 % larger, just behind the grey face


def mid_shape(app_use: str) -> str:
    """Flat marker: grey silhouette on top (camera side after the billboard tilt), thermal-coloured rim behind it.
    2 shapes, 2 faces each (double-sided)."""
    pts = outline()
    face_v = [(x, y, 0.03) for x, y in pts]
    rim_v = [(x * MID_RIM_SCALE, y * MID_RIM_SCALE, 0.0) for x, y in pts]
    face = [list(range(len(pts)))]
    return (f"Shape {{ appearance {app_use} castShadows FALSE geometry {_ifs(rim_v, face, False, solid=False)} }} "
            f"Shape {{ appearance {PAINT_MID} castShadows FALSE geometry {_ifs(face_v, face, False, solid=False)} }}")


def aircraft_node(i: int, park: Vec3) -> str:
    """Pooled aircraft: DEF AC{i} Solid { NEAR group, MID group }; both start parked (hidden).
    A Solid (not a Pose) only so the thermal camera's recognition can paint it: recognitionColors = SYNTH temperature
    grey (sim3d/thermal.py). No physics, no boundingObject: still kinematic and collision-free."""
    app = (f"DEF AC{i}_APP PBRAppearance {{ baseColor 0.5 0.5 0.5 emissiveColor 0.5 0.5 0.5 emissiveIntensity 1 "
           f"roughness 1 metalness 0 }}")
    use = f"USE AC{i}_APP"
    px, py, pz = park
    return (f"DEF AC{i} Solid {{ name \"ac{i}\" recognitionColors [ 0.5 0.5 0.5 ] translation {px} {py} {pz} children [ "
            f"Pose {{ children [ {near_shapes(app, use)} ] }} "
            f"Pose {{ translation {px} {py} {pz} children [ {mid_shape(use)} ] }} ] }}")
