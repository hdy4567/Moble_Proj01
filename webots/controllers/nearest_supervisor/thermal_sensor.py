"""Forward thermal sensor running inside the supervisor (coredocs 12.4-12.6). The math lives in sim3d/thermal.py
(unit tested); this file is the Webots glue:

  camera "thermal" (Mavic cameraSlot, 320x240, FOV 70, horizon-centred) -> recognition segmentation image in which
  every jet is painted grey = SYNTH temperature x fog attenuation -> noise -> OpenCV threshold + connected components
  -> bearing/elevation from the camera's world orientation (drone attitude x gimbal) -> tracker (collision cue)
  -> POST 127.0.0.1:18080/sensor (the app matches with the data and answers the classes)
  -> HUD: green/yellow/red boxes in the 3D view + text label; small thermal window (Display "thermal_view", key T).

Ground truth for the metrics comes from the supervisor's own knowledge of where each jet is (sim3d.thermal.Metrics).
"""
from __future__ import annotations

import json
import math
import os
import threading
import time
import urllib.request
from typing import Dict, List, Optional

import numpy as np

from sim3d import thermal as th
from sim3d import scaling
from sim3d.render_logic import HIDDEN, PARK
from sim3d import jet_model

SENSOR_URL = "http://127.0.0.1:18080/sensor"
HUD_DIST = 12.0          # HUD boxes are drawn on the line of sight, this far from the camera
POST_PERIOD_S = 0.2
TESTBED_DEF = "TESTBED"
HINT_TEXT = "T를 눌러, 기체를 확인하세요"


def _box_node(i: int) -> str:
    """HUD box: unit square outline in the local y-z plane (faces +x), emissive so fog/lighting do not dim it."""
    return (f"DEF HUD{i} Transform {{ translation 0 0 -1000 children [ Shape {{ castShadows FALSE "
            f"appearance DEF HUD{i}_MAT Appearance {{ material Material {{ diffuseColor 0 0 0 emissiveColor 0 1 0 }} }} "
            f"geometry IndexedLineSet {{ coord Coordinate {{ point [ 0 -0.5 -0.5, 0 0.5 -0.5, 0 0.5 0.5, 0 -0.5 0.5 ] }} "
            f"coordIndex [ 0 1 2 3 0 -1 ] }} }} ] }}")


def testbed_node() -> str:
    """The test-bed jet: same model as the pooled jets, own DEF/name, NOT fed by the data (demo of "unidentified")."""
    return (jet_model.aircraft_node(90, PARK).replace("DEF AC90 ", f"DEF {TESTBED_DEF} ")
            .replace('name "ac90"', 'name "testbed"'))


def _yaw_pitch_axis_angle(yaw: float, pitch: float) -> list:
    cy, sy = math.cos(yaw / 2), math.sin(yaw / 2)
    cp, sp = math.cos(pitch / 2), math.sin(pitch / 2)
    w, x, y, z = cy * cp, -sy * sp, cy * sp, sy * cp
    s = math.sqrt(max(1e-12, 1 - w * w))
    return [x / s, y / s, z / s, 2 * math.acos(max(-1.0, min(1.0, w)))] if s > 1e-6 else [0, 0, 1, 0]


class ThermalSensor:
    def __init__(self, sup, dt_ms: int, planner, pool, fog_visibility: float, period_ms: int = 64,
                 post: bool = True, hud: bool = True, testbed: bool = False, seed: int = 11):
        self.sup = sup
        self.cam = sup.getDevice("thermal")
        if self.cam is None:
            raise RuntimeError("no 'thermal' camera on the robot (webots/worlds/moble_mavic.wbt)")
        self.period_ms = max(dt_ms, (period_ms // dt_ms) * dt_ms)
        self.cam.enable(self.period_ms)
        self.cam.recognitionEnable(self.period_ms)
        self.cam.enableRecognitionSegmentation()
        self.cam_node = sup.getFromDevice(self.cam._tag)  # this Webots Python API takes the device tag
        self.w, self.h, self.fov = self.cam.getWidth(), self.cam.getHeight(), self.cam.getFov()
        self.planner, self.pool = planner, pool
        self.fog_vis = fog_visibility
        self.rng = np.random.default_rng(seed)
        self.tracker = th.Tracker()
        self.metrics = th.Metrics()
        self.last_frame_t = -1.0
        self.frames = 0
        self.proc_ms: List[float] = []
        self.classes: Dict[int, dict] = {}
        self.app_reply: Optional[dict] = None
        self.post_enabled = post
        self._last_post = 0.0
        self._posting = False
        self.display = sup.getDevice("thermal_view")
        self.window_on = False
        self.hud = hud
        root = sup.getRoot().getField("children")
        self.boxes = []
        if hud:
            for i in range(12):
                root.importMFNodeFromString(-1, _box_node(i))
                n = sup.getFromDef(f"HUD{i}")
                mat = sup.getFromDef(f"HUD{i}_MAT").getField("material").getSFNode()
                self.boxes.append((n.getField("translation"), n.getField("rotation"), n.getField("scale")
                                   if n.getField("scale") else None, mat.getField("emissiveColor")))
        self._rec_grey: Dict[int, float] = {}
        # test bed: one jet drawn in 3D but NOT in the data feed -> must come out "unidentified" (and "closing")
        self.testbed = None
        if testbed:
            root.importMFNodeFromString(-1, testbed_node())
            tb = sup.getFromDef(TESTBED_DEF)
            ch = tb.getField("children")
            ch.getMFNode(0).getField("translation").setSFVec3f([0, 0, 0])   # NEAR LOD on
            self.testbed = {"node": tb, "trans": tb.getField("translation"), "rot": tb.getField("rotation"),
                            "rec": tb.getField("recognitionColors"), "t0": None, "temp_c": 45.0}
        # look-down tilt (key Down, sim3d/view_tilt.py): rotate the Camera node about its local y (positive = down).
        # The sensor math reads the camera's world orientation every frame, so bearing/elevation stay correct.
        self._rot_field = self.cam_node.getField("rotation") if self.cam_node is not None else None
        self._pitch = 0.0
        self._clear_display()
        # owner order 2026-12-09: fixed hint under the thermal camera window (top-left, ~0.22 of the view height).
        # labels do not use Webots' fallback fonts, so name the bundled font that has Hangul (resources/fonts/Code2000.ttf)
        sup.setLabel(1, HINT_TEXT, 0.01, 0.23, 0.07, 0x30FF30, 0.0, "Code2000")

    def set_pitch(self, pitch: float) -> None:
        """Camera pitch below the horizon in rad (0 = level, coredocs 12.4). Written only when it changes."""
        if self._rot_field is None or abs(pitch - self._pitch) < 1e-3:
            return
        self._pitch = pitch
        self._rot_field.setSFRotation([0, 1, 0, pitch])

    # ------------------------------------------------------------------ world -> sensor picture
    def _cam_pose(self):
        return self.cam_node.getPosition(), self.cam_node.getOrientation()

    def _update_recognition_colours(self, cam_pos) -> None:
        """Jet grey = SYNTH temperature x fog attenuation (distance in the 3D world, same law as the scene fog)."""
        for i, (s, pn) in enumerate(zip(self.planner.slots, self.pool)):
            if s.icao24 is None or s.w_pos is None or s.w_temp is None or s.lod == HIDDEN:
                continue
            d = math.dist(cam_pos, s.w_pos)
            g = th.temp_to_grey(s.w_temp, th.fog_attenuation(d, self.fog_vis)) / 255.0
            if abs(self._rec_grey.get(i, -1.0) - g) > 1.0 / 255.0:
                pn.node.getField("recognitionColors").setMFColor(0, [g, g, g])
                self._rec_grey[i] = g

    def _move_testbed(self, now: float, own_world, own_yaw: float) -> None:
        """Head-on approach along the drone's heading: 90 m -> 15 m in the world at 3 m/s, then restart."""
        tb = self.testbed
        if tb["t0"] is None:
            tb["t0"] = now
            tb["yaw"] = own_yaw
        d = 90.0 - 3.0 * (now - tb["t0"])
        if d < 15.0:
            tb["t0"], tb["yaw"], d = now, own_yaw, 90.0
        y = tb["yaw"]
        p = [own_world[0] + d * math.cos(y), own_world[1] + d * math.sin(y), own_world[2] + 6.0]
        tb["trans"].setSFVec3f(p)
        tb["rot"].setSFRotation([0, 0, 1, y + math.pi])  # flies toward the drone
        cam_pos, _ = self._cam_pose()
        g = th.temp_to_grey(tb["temp_c"], th.fog_attenuation(math.dist(cam_pos, p), self.fog_vis)) / 255.0
        tb["rec"].setMFColor(0, [g, g, g])
        tb["pos"] = p

    # ------------------------------------------------------------------ per step
    def step(self, now: float, own_world, own_yaw: Optional[float], snap_own=None) -> None:
        if self.testbed is not None and own_yaw is not None:
            self._move_testbed(now, own_world, own_yaw)
        t_sim = self.sup.getTime()
        # process exactly on the steps where Webots refreshed the camera (sim time multiple of the period); reading
        # one step off paired a 1-step-old image with fresh ground truth (measured: precision 0.86 instead of 1.0)
        if int(round(t_sim * 1000.0)) % self.period_ms != 0 or t_sim == self.last_frame_t:
            return
        self.last_frame_t = t_sim
        cam_pos, R = self._cam_pose()
        self._update_recognition_colours(cam_pos)
        seg = self.cam.getRecognitionSegmentationImage()
        if not seg:
            return
        t0 = time.perf_counter()
        img = th.image_from_segmentation(seg, self.w, self.h, self.rng)
        blobs = th.detect_blobs(img)
        dets = []
        for b in blobs:
            br, el = th.pixel_to_bearing_elev(b.cx, b.cy, self.w, self.h, self.fov, R)
            dets.append(th.Detection(br, el, th.angular_size_deg(max(b.w, b.h), self.w, self.fov), b.area, b.peak, b.cx, b.cy))
        pairs = self.tracker.update(t_sim, dets)
        self.proc_ms.append((time.perf_counter() - t0) * 1000.0)
        self.frames += 1
        dump = os.environ.get("MOBLE_THERMAL_DUMP")
        if dump and self.frames % 150 == 1 and th.cv2 is not None:
            os.makedirs(dump, exist_ok=True)
            th.cv2.imwrite(os.path.join(dump, f"thermal_{self.frames:05d}.png"), img)
        self.metrics.add(dets, self._ground_truth(cam_pos, R))
        cam_heading = (90.0 - math.degrees(math.atan2(R[3], R[0]))) % 360.0  # camera +x axis in ENU -> true heading
        self._post(now, pairs, cam_pos, cam_heading, snap_own)
        if self.hud:
            self._draw_hud(pairs, cam_pos)
        if self.window_on and self.display is not None:
            self._draw_window(img, blobs)

    def _ground_truth(self, cam_pos, R) -> List[th.GroundTruth]:
        """Every drawn data jet whose projected box overlaps the image (partly visible jets count; the test-bed jet is
        excluded: it is a demo). Position = the node's actual translation (what the camera rendered)."""
        f = th.focal_px(self.w, self.fov)
        out = []
        for s, pn in zip(self.planner.slots, self.pool):
            if s.icao24 is None or s.w_pos is None or s.lod == HIDDEN or s.shown_enu is None:
                continue
            wp = pn.trans.getSFVec3f()
            v = [p - c for p, c in zip(wp, cam_pos)]
            # world -> camera frame: R^T v  (x fwd, y left, z up)
            x = R[0] * v[0] + R[3] * v[1] + R[6] * v[2]
            y = R[1] * v[0] + R[4] * v[1] + R[7] * v[2]
            z = R[2] * v[0] + R[5] * v[1] + R[8] * v[2]
            if x <= 0.5:
                continue
            u, vv = self.w / 2 - f * y / x, self.h / 2 - f * z / x
            half = f * scaling.MODEL_LENGTH_M / x / 2
            if u + half < 0 or u - half >= self.w or vv + half < 0 or vv - half >= self.h:
                continue
            b, e = th.world_point_bearing_elev(cam_pos, wp)
            partial = u - half < 0 or u + half >= self.w or vv - half < 0 or vv + half >= self.h
            out.append(th.GroundTruth(s.icao24, u, vv, 2 * half, b, e,
                                      math.hypot(s.shown_enu[0], s.shown_enu[1]) / 1000.0, partial))
        return out

    # ------------------------------------------------------------------ app link
    def _post(self, now, pairs, cam_pos, cam_heading, snap_own) -> None:
        if not self.post_enabled or self._posting or now - self._last_post < POST_PERIOD_S:
            return
        self._last_post = now
        body = {
            "t": now, "testbed": self.testbed is not None,
            "cam": {"heading_deg": round(cam_heading, 3), "fov_deg": round(math.degrees(self.fov), 3), "z": round(cam_pos[2], 3)},
            "origin_z": round(self.planner.origin[2], 3),
            "tracks": [{"id": tr.id, "bearing": round(d.bearing, 3), "elev": round(d.elev, 3), "size_deg": round(d.size_deg, 3),
                        "closing": tr.closing, "ttc_s": round(tr.ttc_s, 1) if tr.ttc_s else None} for d, tr in pairs],
        }
        if snap_own is not None:
            body["own"] = {"lat": snap_own.lat, "lng": snap_own.lng, "alt_m": snap_own.alt_m}
        self._posting = True

        def run():
            try:
                req = urllib.request.Request(SENSOR_URL, data=json.dumps(body).encode("utf-8"),
                                             headers={"Content-Type": "application/json"}, method="POST")
                with urllib.request.urlopen(req, timeout=1.0) as r:
                    rep = json.loads(r.read().decode("utf-8"))
                self.app_reply = rep
                self.classes = {t["id"]: t for t in rep.get("tracks", [])}
            except Exception:  # noqa: BLE001 - app not running: the HUD still shows raw tracks
                self.app_reply = None
            finally:
                self._posting = False

        threading.Thread(target=run, daemon=True).start()

    # ------------------------------------------------------------------ display
    def _draw_hud(self, pairs, cam_pos) -> None:
        n_unid = n_close = 0
        for i, (trans, rot, scale, col) in enumerate(self.boxes):
            if i >= len(pairs):
                trans.setSFVec3f([0, 0, -1000])
                continue
            d, tr = pairs[i]
            cls = self.classes.get(tr.id, {}).get("cls")
            if tr.closing:
                c, n_close = [1, 0, 0], n_close + 1
            elif cls == "unidentified":
                c, n_unid = [1, 1, 0], n_unid + 1
            else:
                c = [0, 1, 0]
            b, e = math.radians(d.bearing), math.radians(d.elev)
            dirv = (math.sin(b) * math.cos(e), math.cos(b) * math.cos(e), math.sin(e))
            trans.setSFVec3f([cam_pos[k] + HUD_DIST * dirv[k] for k in range(3)])
            rot.setSFRotation(_yaw_pitch_axis_angle(math.pi / 2 - b, -e))
            side = max(0.25, 2 * HUD_DIST * math.tan(math.radians(d.size_deg) / 2) * 1.6)
            if scale is not None:
                scale.setSFVec3f([1, side, side])
            col.setSFColor(c)
        app = "app OK" if self.app_reply else "app -"
        txt = f"THERMAL {len(pairs)} trk | unidentified {n_unid} | closing {n_close} | {app}"
        if self.testbed is not None:
            txt += "\nTEST BED: 1 jet drawn but NOT in the data feed (expected: unidentified)"
        close = [tr for _, tr in pairs if tr.closing]
        if close:
            ttc = close[0].ttc_s
            txt += f"\nCOLLISION CUE: bearing {close[0].bearing:.0f} deg constant, growing" + (f", TTC ~{ttc:.0f} s" if ttc else "")
        self.sup.setLabel(0, txt, 0.01, 0.01, 0.07, 0xFF3030 if close else 0x30FF30, 0.0, "Lucida Console")

    def toggle_window(self) -> None:
        self.window_on = not self.window_on
        if not self.window_on:
            self._clear_display()

    def _clear_display(self) -> None:
        if self.display is None:
            return
        self.display.setAlpha(0.0)
        self.display.fillRectangle(0, 0, self.display.getWidth(), self.display.getHeight())
        self.display.setAlpha(1.0)

    def _draw_window(self, img: np.ndarray, blobs) -> None:
        bgra = np.dstack([img, img, img, np.full_like(img, 255)]).tobytes()
        ref = self.display.imageNew(bgra, self.display.BGRA, self.w, self.h)
        self.display.imagePaste(ref, 0, 0, False)
        self.display.imageDelete(ref)
        self.display.setColor(0x00FF00)
        for b in blobs:
            self.display.drawRectangle(int(b.cx - b.w / 2) - 2, int(b.cy - b.h / 2) - 2, b.w + 4, b.h + 4)

    def summary(self) -> dict:
        s = self.metrics.summary()
        pm = sorted(self.proc_ms)
        s["sensor_frames"] = self.frames
        s["sensor_period_ms"] = self.period_ms
        s["opencv_ms_mean"] = round(sum(pm) / len(pm), 3) if pm else None
        s["opencv_ms_p95"] = round(pm[int(0.95 * (len(pm) - 1))], 3) if pm else None
        return s
