"""Forward thermal sensor (coredocs section 12.4-12.5): image model, OpenCV blob detection, pixel -> bearing/elevation,
frame-to-frame tracking with a collision cue, and the metrics used to grade it against supervisor ground truth.

Pure Python + numpy + OpenCV: no Webots import, so everything here is unit tested (tests/test_thermal.py).

Image model (SYNTHETIC, not a radiometric simulation):
  The Webots camera renders a recognition segmentation image in which every aircraft is painted with a grey level
  = its SYNTH temperature (temp_to_grey), attenuated linearly with distance like the scene fog. Sky / ground / own
  drone are 0 (cold background). Sensor noise is added. This is the "sensor" picture; the display paint of the jets
  (grey body + temperature accents) is a different thing and is not used.
"""
from __future__ import annotations

import math
from dataclasses import dataclass, field
from typing import Dict, List, Optional, Sequence, Tuple

import numpy as np

try:
    import cv2
except ImportError:  # pragma: no cover - the sensor is optional; tests install opencv
    cv2 = None

T_MIN_C, T_MAX_C = -60.0, 80.0   # grey 0..255 range (sky ~ -50 C stays near 0 after the floor below)
GREY_FLOOR = 40                  # hottest-to-coldest aircraft still differ from the 0 background
THRESHOLD = 24                   # binary threshold on the noisy image
MIN_AREA_PX = 3                  # blobs smaller than this are noise
NOISE_SIGMA = 3.0                # sensor noise (grey levels)


def temp_to_grey(temp_c: float, atten: float = 1.0) -> int:
    """SYNTH temperature -> grey level (brighter = hotter), times atmospheric attenuation 0..1."""
    t = min(1.0, max(0.0, (temp_c - T_MIN_C) / (T_MAX_C - T_MIN_C)))
    g = GREY_FLOOR + t * (255 - GREY_FLOOR)
    return int(round(max(0.0, min(1.0, atten)) * g))


def fog_attenuation(dist_world_m: float, visibility_m: float) -> float:
    """Same law as the Webots LINEAR fog: 1 at the camera, 0 at the visibility range."""
    if visibility_m <= 0:
        return 1.0
    return max(0.0, 1.0 - dist_world_m / visibility_m)


def image_from_segmentation(seg_bgra: bytes, w: int, h: int, rng: Optional[np.random.Generator] = None,
                            noise_sigma: float = NOISE_SIGMA) -> np.ndarray:
    """Webots segmentation image (BGRA bytes, recognition colours are grey) -> uint8 thermal image with noise."""
    a = np.frombuffer(seg_bgra, dtype=np.uint8).reshape(h, w, 4)
    img = a[:, :, 2].astype(np.float32)  # R channel (R=G=B for the grey recognition colours)
    if noise_sigma > 0:
        rng = rng or np.random.default_rng()
        img += rng.normal(0.0, noise_sigma, img.shape).astype(np.float32)
    return np.clip(img, 0, 255).astype(np.uint8)


@dataclass
class Blob:
    cx: float
    cy: float
    w: int
    h: int
    area: int
    peak: int


def detect_blobs(img: np.ndarray, threshold: int = THRESHOLD, min_area: int = MIN_AREA_PX) -> List[Blob]:
    """Threshold + connected components (OpenCV) -> hot blobs, largest first."""
    _, bw = cv2.threshold(img, threshold, 255, cv2.THRESH_BINARY)
    # close small gaps first: a near jet's thin wings / tail otherwise come out as separate blobs (measured 2026-12-09:
    # one test-bed jet at ~20 m gave up to 17 tracks)
    bw = cv2.morphologyEx(bw, cv2.MORPH_CLOSE, np.ones((5, 5), np.uint8))
    n, labels, stats, cent = cv2.connectedComponentsWithStats(bw, connectivity=8)
    out: List[Blob] = []
    for i in range(1, n):
        x, y, bw_, bh_, area = (int(v) for v in stats[i])
        if area < min_area:
            continue
        peak = int(img[labels == i].max())
        out.append(Blob(float(cent[i][0]), float(cent[i][1]), bw_, bh_, area, peak))
    out.sort(key=lambda b: -b.area)
    return _merge_nested(out)


def _merge_nested(blobs: List[Blob], pad: float = 0.15) -> List[Blob]:
    """Drop blobs whose centre lies inside a larger blob's box (padded): parts of one aircraft, not another one."""
    kept: List[Blob] = []
    for b in blobs:  # largest first
        inside = False
        for k in kept:
            px, py = k.w * pad + 2, k.h * pad + 2
            if abs(b.cx - k.cx) <= k.w / 2 + px and abs(b.cy - k.cy) <= k.h / 2 + py:
                inside = True
                break
        if not inside:
            kept.append(b)
    return kept


def focal_px(width: int, fov_rad: float) -> float:
    return (width / 2.0) / math.tan(fov_rad / 2.0)


def pixel_to_cam_ray(u: float, v: float, w: int, h: int, fov_rad: float) -> Tuple[float, float, float]:
    """Pixel -> unit ray in the Webots camera frame (x forward, y left, z up)."""
    f = focal_px(w, fov_rad)
    x, y, z = f, -(u - w / 2.0), -(v - h / 2.0)
    n = math.sqrt(x * x + y * y + z * z)
    return x / n, y / n, z / n


def ray_to_bearing_elev(ray_world: Sequence[float]) -> Tuple[float, float]:
    """World ray (ENU: x east, y north, z up) -> (true bearing deg 0..360 CW from north, elevation deg)."""
    e, n, u = ray_world
    b = (math.degrees(math.atan2(e, n)) + 360.0) % 360.0
    el = math.degrees(math.atan2(u, math.hypot(e, n)))
    return b, el


def rotate(R: Sequence[float], v: Sequence[float]) -> Tuple[float, float, float]:
    """3x3 row-major rotation (Webots getOrientation()) times v."""
    return (R[0] * v[0] + R[1] * v[1] + R[2] * v[2],
            R[3] * v[0] + R[4] * v[1] + R[5] * v[2],
            R[6] * v[0] + R[7] * v[1] + R[8] * v[2])


def pixel_to_bearing_elev(u: float, v: float, w: int, h: int, fov_rad: float, R_cam: Sequence[float]) -> Tuple[float, float]:
    """Pixel + camera FOV + camera world orientation (drone attitude x gimbal) -> true bearing / elevation."""
    return ray_to_bearing_elev(rotate(R_cam, pixel_to_cam_ray(u, v, w, h, fov_rad)))


def angular_size_deg(px: float, w: int, fov_rad: float) -> float:
    return math.degrees(2.0 * math.atan((px / 2.0) / focal_px(w, fov_rad)))


def bearing_diff(a: float, b: float) -> float:
    return (a - b + 540.0) % 360.0 - 180.0


def world_point_bearing_elev(cam_pos: Sequence[float], p: Sequence[float]) -> Tuple[float, float]:
    return ray_to_bearing_elev((p[0] - cam_pos[0], p[1] - cam_pos[1], p[2] - cam_pos[2]))


# ---------------------------------------------------------------------------------------------- tracking
@dataclass
class Detection:
    bearing: float
    elev: float
    size_deg: float     # angular width of the blob
    area: int
    peak: int
    cx: float = 0.0
    cy: float = 0.0


@dataclass
class Track:
    id: int
    hist: List[Tuple[float, float, float, float]] = field(default_factory=list)  # (t, bearing, elev, size_deg)
    last_t: float = 0.0
    closing: bool = False
    ttc_s: Optional[float] = None
    bearing_rate: float = 0.0

    @property
    def bearing(self) -> float:
        return self.hist[-1][1]

    @property
    def elev(self) -> float:
        return self.hist[-1][2]

    @property
    def size_deg(self) -> float:
        return self.hist[-1][3]


class Tracker:
    """Nearest-neighbour association in bearing/elevation. Collision cue = line-of-sight angle nearly constant while
    the angular size grows (classic constant-bearing-decreasing-range). TTC ~ size / (d size / dt)."""

    def __init__(self, gate_deg: float = 4.0, drop_s: float = 1.0, window_s: float = 1.5,
                 max_los_rate_dps: float = 2.0, min_growth: float = 1.15):
        self.gate, self.drop_s, self.window_s = gate_deg, drop_s, window_s
        self.max_los_rate, self.min_growth = max_los_rate_dps, min_growth
        self.tracks: Dict[int, Track] = {}
        self._next = 1

    def update(self, t: float, dets: Sequence[Detection]) -> List[Tuple[Detection, Track]]:
        pairs = []
        for d, tr in _greedy(dets, list(self.tracks.values()), self.gate):
            if tr is None:
                tr = Track(self._next)
                self._next += 1
                self.tracks[tr.id] = tr
            tr.hist.append((t, d.bearing, d.elev, d.size_deg))
            tr.last_t = t
            tr.hist = [h for h in tr.hist if t - h[0] <= self.window_s]
            self._assess(tr)
            pairs.append((d, tr))
        for tid in [i for i, tr in self.tracks.items() if t - tr.last_t > self.drop_s]:
            del self.tracks[tid]
        return pairs

    def _assess(self, tr: Track) -> None:
        h = tr.hist
        if len(h) < 4 or h[-1][0] - h[0][0] < 0.5:
            tr.closing, tr.ttc_s = False, None
            return
        dt = h[-1][0] - h[0][0]
        los = math.hypot(bearing_diff(h[-1][1], h[0][1]), h[-1][2] - h[0][2]) / dt
        s0, s1 = max(1e-3, h[0][3]), max(1e-3, h[-1][3])
        growth = s1 / s0
        rate = (s1 - s0) / dt
        tr.bearing_rate = los
        tr.ttc_s = s1 / rate if rate > 1e-6 else None
        tr.closing = los < self.max_los_rate and growth >= self.min_growth


def _greedy(dets: Sequence[Detection], tracks: List[Track], gate: float):
    cand = []
    for i, d in enumerate(dets):
        for j, tr in enumerate(tracks):
            c = math.hypot(bearing_diff(d.bearing, tr.bearing), d.elev - tr.elev)
            if c <= gate:
                cand.append((c, i, j))
    cand.sort()
    used_d, used_t, out = set(), set(), []
    for _, i, j in cand:
        if i in used_d or j in used_t:
            continue
        used_d.add(i)
        used_t.add(j)
        out.append((dets[i], tracks[j]))
    for i, d in enumerate(dets):
        if i not in used_d:
            out.append((d, None))
    return out


# ---------------------------------------------------------------------------------------------- metrics
@dataclass
class GroundTruth:
    key: str           # icao24
    u: float           # pixel centre
    v: float
    size_px: float     # projected size (pixels)
    bearing: float
    elev: float
    range_km: float    # real (data) range
    partial: bool = False  # cut by the image border: counts for recall, not for the bearing error


def match_to_truth(dets: Sequence[Detection], gts: Sequence[GroundTruth], min_gate_px: float = 6.0):
    """Greedy pixel match: a detection is a true positive if its centre is within max(min_gate, 0.75 x size) of a GT
    (0.75 so a jet cut by the image border, whose blob centroid moves inward, still matches)."""
    cand = []
    for i, d in enumerate(dets):
        for j, g in enumerate(gts):
            dist = math.hypot(d.cx - g.u, d.cy - g.v)
            if dist <= max(min_gate_px, 0.75 * g.size_px):
                cand.append((dist, i, j))
    cand.sort()
    ud, ug, pairs = set(), set(), []
    for _, i, j in cand:
        if i in ud or j in ug:
            continue
        ud.add(i)
        ug.add(j)
        pairs.append((dets[i], gts[j]))
    return pairs


class Metrics:
    """Accumulates TP/FP/FN per real-range bin and bearing/elevation errors of the true positives."""

    def __init__(self, bins_km: Sequence[float] = (5.0, 20.0, 60.0)):
        self.bins = list(bins_km)
        self.tp: Dict[str, int] = {}
        self.fn: Dict[str, int] = {}
        self.fp = 0
        self.frames = 0
        self.bearing_err: List[float] = []
        self.elev_err: List[float] = []
        self.bearing_signed: List[float] = []

    def bin_name(self, r_km: float) -> str:
        lo = 0.0
        for b in self.bins:
            if r_km < b:
                return f"{lo:g}-{b:g}km"
            lo = b
        return f">{lo:g}km"

    def add(self, dets: Sequence[Detection], gts: Sequence[GroundTruth]) -> None:
        self.frames += 1
        pairs = match_to_truth(dets, gts)
        hit = {id(g) for _, g in pairs}
        for d, g in pairs:
            k = self.bin_name(g.range_km)
            self.tp[k] = self.tp.get(k, 0) + 1
            if not g.partial:
                self.bearing_err.append(abs(bearing_diff(d.bearing, g.bearing)))
                self.bearing_signed.append(bearing_diff(d.bearing, g.bearing))
                self.elev_err.append(abs(d.elev - g.elev))
        for g in gts:
            if id(g) not in hit:
                k = self.bin_name(g.range_km)
                self.fn[k] = self.fn.get(k, 0) + 1
        self.fp += len(dets) - len(pairs)

    def summary(self) -> dict:
        keys = sorted(set(self.tp) | set(self.fn), key=lambda s: float(s.strip(">").split("-")[0].replace("km", "")))
        per = {}
        for k in keys:
            tp, fn = self.tp.get(k, 0), self.fn.get(k, 0)
            per[k] = {"gt": tp + fn, "tp": tp, "recall": round(tp / (tp + fn), 3) if tp + fn else None}
        tp_all = sum(self.tp.values())
        gt_all = tp_all + sum(self.fn.values())
        be = sorted(self.bearing_err)
        return {
            "frames": self.frames, "gt": gt_all, "tp": tp_all, "fp": self.fp,
            "recall": round(tp_all / gt_all, 3) if gt_all else None,
            "precision": round(tp_all / (tp_all + self.fp), 3) if tp_all + self.fp else None,
            "bearing_err_mean_deg": round(sum(be) / len(be), 3) if be else None,
            "bearing_err_p95_deg": round(be[int(0.95 * (len(be) - 1))], 3) if be else None,
            "bearing_err_signed_mean_deg": round(sum(self.bearing_signed) / len(self.bearing_signed), 3) if self.bearing_signed else None,
            "elev_err_mean_deg": round(sum(self.elev_err) / len(self.elev_err), 3) if self.elev_err else None,
            "per_range": per,
        }
