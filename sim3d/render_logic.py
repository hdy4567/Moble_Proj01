"""Webots-independent render logic for the nearest-K view (GTA-style resource saving).

Techniques implemented here (the Webots adapter only applies the field updates this module emits):

* Object pooling       - a fixed pool of slots, one pre-created Webots node each; aircraft are mapped to
                         slots (C# gives a stable slot index), nodes are never imported/deleted per frame.
* Draw distance + LOD  - by compressed world distance: NEAR (detailed mesh) < 40 m, MID (single low-poly
                         box) < 95 m, beyond that HIDDEN (node parked below the far clip plane -> culled).
* Hysteresis           - LOD bands have a +/-4 m dead zone so an aircraft on a border does not pop.
* Fade-in              - a newly assigned slot fades transparency 1 -> 0 over FADE_S instead of popping in.
* Time slicing         - NEAR slots are updated every step, MID every 2nd, HIDDEN every 8th (staggered
                         by slot index so the work is spread evenly across steps).
* Render interpolation - between data updates the position is extrapolated with the aircraft velocity
                         in ENU and an exponential smoothing removes the remaining correction.
* Dirty flags          - a field update is emitted only when the value changed more than an epsilon
                         (position 2 cm, rotation 0.2 deg, colour 0.5 degC of synthetic temperature).
"""
from __future__ import annotations

import math
from dataclasses import dataclass, field
from typing import Dict, List, Optional, Tuple

from . import scaling
from .colormap import temp_to_rgb
from .shm_reader import Aircraft, Snapshot

NEAR, MID, HIDDEN = 0, 1, 2
LOD_NEAR_M = 40.0
LOD_FAR_M = 95.0
LOD_HYST_M = 4.0
FADE_S = 0.4
SMOOTH_TAU_S = 0.25
POS_EPS = 0.02
ROT_EPS = math.radians(0.2)
TEMP_EPS = 0.5
UPDATE_PERIOD = {NEAR: 1, MID: 2, HIDDEN: 8}
PARK = (0.0, 0.0, -5000.0)


def lod_for(dist_world: float, current: int) -> int:
    """LOD level with hysteresis around the band edges."""
    near_edge = LOD_NEAR_M + (LOD_HYST_M if current == NEAR else -LOD_HYST_M)
    far_edge = LOD_FAR_M + (LOD_HYST_M if current in (NEAR, MID) else -LOD_HYST_M)
    if dist_world < near_edge:
        return NEAR
    if dist_world < far_edge:
        return MID
    return HIDDEN


@dataclass
class Update:
    """One field write for the Webots adapter. kind: pos | rot | color | lod | alpha | park"""
    slot: int
    kind: str
    value: object


@dataclass
class SlotState:
    icao24: Optional[str] = None
    # data sample (ENU metres relative to own, at sample_time) and its ENU velocity
    sample_enu: Tuple[float, float, float] = (0.0, 0.0, 0.0)
    vel_enu: Tuple[float, float, float] = (0.0, 0.0, 0.0)
    sample_time: float = 0.0
    shown_enu: Optional[Tuple[float, float, float]] = None
    yaw: float = 0.0
    temp_c: float = 0.0
    lod: int = HIDDEN
    assigned_at: float = 0.0
    # last values written to Webots (dirty flags)
    w_pos: Optional[Tuple[float, float, float]] = None
    w_yaw: Optional[float] = None
    w_temp: Optional[float] = None
    w_lod: Optional[int] = None
    w_alpha: Optional[float] = None


@dataclass
class RenderPlanner:
    pool_size: int
    optimized: bool = True
    slots: List[SlotState] = field(default_factory=list)
    step_index: int = 0
    stats: Dict[str, int] = field(default_factory=lambda: {"updates": 0, "skipped_clean": 0, "skipped_slice": 0})
    # where the own drone is on the 3D map (aircraft bubble is centred on it) and the lowest aircraft altitude
    # (keeps jets above trees/buildings of the stock Webots world)
    origin: Tuple[float, float, float] = (0.0, 0.0, 0.0)
    z_floor: Optional[float] = None

    def __post_init__(self) -> None:
        self.slots = [SlotState() for _ in range(self.pool_size)]

    # ---- data side -------------------------------------------------------------------------------
    def ingest(self, snap: Snapshot, now: float) -> None:
        """Map the snapshot's aircraft onto pool slots (C# slot index if valid, else first free)."""
        own = snap.own
        seen = set()
        incoming = {a.icao24 for a in snap.aircraft}
        # release slots of aircraft that left BEFORE assigning newcomers (they may want that slot)
        for i, s in enumerate(self.slots):
            if s.icao24 is not None and s.icao24 not in incoming:
                self.slots[i] = SlotState(w_pos=s.w_pos, w_yaw=s.w_yaw, w_temp=s.w_temp, w_lod=s.w_lod, w_alpha=s.w_alpha)
        free = [i for i, s in enumerate(self.slots) if s.icao24 is None]
        by_id = {s.icao24: i for i, s in enumerate(self.slots) if s.icao24}
        for a in snap.aircraft:
            idx = by_id.get(a.icao24)
            if idx is None:
                if 0 <= a.slot < self.pool_size and self.slots[a.slot].icao24 is None:
                    idx = a.slot
                    if idx in free:
                        free.remove(idx)
                elif free:
                    idx = free.pop(0)
                else:
                    continue  # pool exhausted (more aircraft than pool): ignore extra
            seen.add(idx)
            self._set_sample(idx, a, own, now)
        for i, s in enumerate(self.slots):
            if i not in seen and s.icao24 is not None:
                self.slots[i] = SlotState(w_pos=s.w_pos, w_yaw=s.w_yaw, w_temp=s.w_temp, w_lod=s.w_lod, w_alpha=s.w_alpha)

    def _set_sample(self, idx: int, a: Aircraft, own, now: float) -> None:
        s = self.slots[idx]
        if s.icao24 != a.icao24:
            s.icao24 = a.icao24
            s.assigned_at = now
            s.shown_enu = None
            s.lod = HIDDEN
        s.sample_enu = scaling.enu(own.lat, own.lng, own.alt_m, a.lat, a.lng, a.alt_m)
        s.vel_enu = scaling.enu_velocity(a.speed_mps, a.track_deg, a.vrate_mps)
        s.sample_time = now
        s.yaw = scaling.yaw_from_track(a.track_deg)
        s.temp_c = a.synth_temp_c

    # ---- render side -----------------------------------------------------------------------------
    def plan(self, now: float, dt: float) -> List[Update]:
        """Return the field updates to apply this step."""
        self.step_index += 1
        out: List[Update] = []
        for i, s in enumerate(self.slots):
            if s.icao24 is None:
                if s.w_lod != HIDDEN or not self.optimized:
                    self._emit(out, i, s, "lod", HIDDEN)
                continue

            # render-side interpolation: extrapolate the sample with its velocity, then smooth
            age = max(0.0, now - s.sample_time)
            target = tuple(p + v * age for p, v in zip(s.sample_enu, s.vel_enu)) if self.optimized else s.sample_enu
            if s.shown_enu is None or not self.optimized:
                s.shown_enu = target
            else:
                k = 1.0 - math.exp(-dt / SMOOTH_TAU_S)
                s.shown_enu = tuple(c + (t - c) * k for c, t in zip(s.shown_enu, target))
            rel = scaling.compress(*s.shown_enu)
            dist_world = math.hypot(rel[0], rel[1])
            wz = rel[2] + self.origin[2]
            if self.z_floor is not None:
                wz = max(wz, self.z_floor)
            world = (rel[0] + self.origin[0], rel[1] + self.origin[1], wz)

            if self.optimized:
                s.lod = lod_for(dist_world, s.lod)
                period = UPDATE_PERIOD[s.lod]
                fresh = s.w_lod is None or s.w_lod != s.lod or (now - s.assigned_at) < FADE_S
                if not fresh and (self.step_index + i) % period != 0:
                    self.stats["skipped_slice"] += 1
                    continue
            else:
                s.lod = NEAR  # naive: always full detail, no draw distance

            self._emit(out, i, s, "lod", s.lod)
            if s.lod == HIDDEN:
                continue
            self._emit(out, i, s, "pos", world)
            self._emit(out, i, s, "rot", s.yaw)
            self._emit(out, i, s, "color", s.temp_c)
            alpha = 1.0 - min(1.0, (now - s.assigned_at) / FADE_S) if self.optimized else 0.0
            self._emit(out, i, s, "alpha", alpha)
        return out

    def _emit(self, out: List[Update], i: int, s: SlotState, kind: str, value) -> None:
        if self.optimized and not _changed(s, kind, value):
            self.stats["skipped_clean"] += 1
            return
        if kind == "pos":
            s.w_pos = value
        elif kind == "rot":
            s.w_yaw = value
        elif kind == "color":
            s.w_temp = value
            value = temp_to_rgb(value)
        elif kind == "lod":
            s.w_lod = value
        elif kind == "alpha":
            s.w_alpha = value
        self.stats["updates"] += 1
        out.append(Update(i, kind, value))


def billboard_tilt(pos, yaw: float, eye, max_deg: float = 80.0) -> list:
    """Axis-angle rotation (in the jet's yawed frame) that tilts the flat MID silhouette's top (+z) toward
    the camera at `eye`, keeping the nose roughly on the heading. Without it, far jets near the horizon are
    seen edge-on and vanish into slivers. The tilt is capped at `max_deg`."""
    dx, dy, dz = eye[0] - pos[0], eye[1] - pos[1], eye[2] - pos[2]
    c, s = math.cos(-yaw), math.sin(-yaw)
    lx, ly, lz = c * dx - s * dy, s * dx + c * dy, dz  # camera direction in the jet's local frame
    n = math.sqrt(lx * lx + ly * ly + lz * lz)
    if n < 1e-9:
        return [0.0, 0.0, 1.0, 0.0]
    lx, ly, lz = lx / n, ly / n, lz / n
    ax, ay = -ly, lx  # axis = z x d
    an = math.hypot(ax, ay)
    if an < 1e-9:  # camera straight above (no tilt) or straight below (flip is not wanted either)
        return [0.0, 0.0, 1.0, 0.0]
    angle = min(math.acos(max(-1.0, min(1.0, lz))), math.radians(max_deg))
    return [ax / an, ay / an, 0.0, angle]


def _changed(s: SlotState, kind: str, value) -> bool:
    if kind == "pos":
        return s.w_pos is None or max(abs(a - b) for a, b in zip(s.w_pos, value)) > POS_EPS
    if kind == "rot":
        return s.w_yaw is None or abs(math.remainder(value - s.w_yaw, 2 * math.pi)) > ROT_EPS
    if kind == "color":
        return s.w_temp is None or abs(value - s.w_temp) > TEMP_EPS
    if kind == "lod":
        return s.w_lod != value
    if kind == "alpha":
        return s.w_alpha is None or abs(value - s.w_alpha) > 0.02 or (value == 0.0 and s.w_alpha != 0.0)
    return True
