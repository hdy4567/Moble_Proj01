"""Thermal sensor layer (sim3d/thermal.py): blob -> bearing, tracking / collision cue, ground-truth metrics."""
from __future__ import annotations

import math

import numpy as np
import pytest

from sim3d import thermal as th

W, H, FOV = 320, 240, math.radians(70.0)
# camera looking east (+x world), level: camera frame x fwd -> world x, y left -> world y (north), z up -> z
R_EAST = [1, 0, 0, 0, 1, 0, 0, 0, 1]
# camera looking north: fwd -> +y, left -> -x
R_NORTH = [0, -1, 0, 1, 0, 0, 0, 0, 1]


def test_temp_to_grey_monotonic_and_attenuated():
    assert th.temp_to_grey(-60) == th.GREY_FLOOR
    assert th.temp_to_grey(80) == 255
    assert th.temp_to_grey(10) < th.temp_to_grey(40)
    assert th.temp_to_grey(40, atten=0.5) == pytest.approx(th.temp_to_grey(40) / 2, abs=1)
    assert th.fog_attenuation(0, 450) == 1.0 and th.fog_attenuation(450, 450) == 0.0


def test_centre_pixel_is_camera_heading():
    b, e = th.pixel_to_bearing_elev(W / 2, H / 2, W, H, FOV, R_EAST)
    assert b == pytest.approx(90.0) and e == pytest.approx(0.0, abs=1e-9)
    b, e = th.pixel_to_bearing_elev(W / 2, H / 2, W, H, FOV, R_NORTH)
    assert b == pytest.approx(0.0, abs=1e-9) or b == pytest.approx(360.0)


def test_image_edge_is_half_fov():
    b, _ = th.pixel_to_bearing_elev(W, H / 2, W, H, FOV, R_NORTH)       # right edge
    assert b == pytest.approx(35.0, abs=1e-6)
    b, _ = th.pixel_to_bearing_elev(0, H / 2, W, H, FOV, R_NORTH)       # left edge
    assert b == pytest.approx(325.0, abs=1e-6)
    _, e = th.pixel_to_bearing_elev(W / 2, 0, W, H, FOV, R_NORTH)       # top edge: above horizon
    vfov_half = math.degrees(math.atan((H / 2) / th.focal_px(W, FOV)))
    assert e == pytest.approx(vfov_half, abs=1e-6)


def test_round_trip_world_point_to_pixel_to_bearing():
    cam = (0.0, 0.0, 30.0)
    p = (40.0, 60.0, 38.0)  # north-east, above
    gb, ge = th.world_point_bearing_elev(cam, p)
    # project with the north-looking camera: x_cam = north, y_cam = -east, z_cam = up
    f = th.focal_px(W, FOV)
    u = W / 2 - f * (-(p[0] - cam[0])) / (p[1] - cam[1])
    v = H / 2 - f * (p[2] - cam[2]) / (p[1] - cam[1])
    b, e = th.pixel_to_bearing_elev(u, v, W, H, FOV, R_NORTH)
    assert b == pytest.approx(gb, abs=1e-6) and e == pytest.approx(ge, abs=1e-6)


def _seg_with_squares(squares):
    """BGRA segmentation image with grey squares (cx, cy, half, grey)."""
    a = np.zeros((H, W, 4), np.uint8)
    for cx, cy, hf, g in squares:
        a[cy - hf:cy + hf + 1, cx - hf:cx + hf + 1, :3] = g
    return a.tobytes()


def test_detect_blobs_finds_hot_squares_and_rejects_noise():
    rng = np.random.default_rng(1)
    img = th.image_from_segmentation(_seg_with_squares([(100, 80, 4, 200), (250, 150, 1, 120)]), W, H, rng)
    blobs = th.detect_blobs(img)
    assert len(blobs) == 2
    assert blobs[0].cx == pytest.approx(100, abs=0.5) and blobs[0].cy == pytest.approx(80, abs=0.5)
    assert blobs[0].area >= 81
    # pure noise: nothing
    assert th.detect_blobs(th.image_from_segmentation(_seg_with_squares([]), W, H, rng)) == []


def test_cold_far_aircraft_lost_in_fog():
    g = th.temp_to_grey(-40, th.fog_attenuation(440, 450))  # nearly at the fog limit
    img = th.image_from_segmentation(_seg_with_squares([(160, 120, 3, g)]), W, H, np.random.default_rng(2))
    assert th.detect_blobs(img) == []


def _det(b, e, s):
    return th.Detection(bearing=b, elev=e, size_deg=s, area=10, peak=200)


def test_tracker_collision_cue_constant_bearing_growing():
    tr = th.Tracker()
    for i in range(10):
        t = i * 0.2
        pairs = tr.update(t, [_det(45.0 + 0.05 * i, 1.0, 1.0 + 0.15 * i),     # closing: bearing fixed, growing
                              _det(120.0 + 3.0 * i, 0.0, 1.0)])               # crossing: bearing moves, same size
    by_b = {round(d.bearing): t_ for d, t_ in pairs}
    closing = [t_ for d, t_ in pairs if d.bearing < 90][0]
    crossing = [t_ for d, t_ in pairs if d.bearing > 90][0]
    assert closing.closing and closing.ttc_s is not None and closing.ttc_s > 0
    assert not crossing.closing
    assert len(tr.tracks) == 2 and len(by_b) == 2


def test_tracker_keeps_ids_and_drops_stale():
    tr = th.Tracker()
    a = tr.update(0.0, [_det(10, 0, 1)])[0][1].id
    b = tr.update(0.1, [_det(11, 0, 1)])[0][1].id
    assert a == b
    tr.update(2.0, [])
    assert tr.tracks == {}


def test_metrics_recall_precision_bearing_error():
    m = th.Metrics()
    gts = [th.GroundTruth("a", 100, 100, 10, 30.0, 1.0, 3.0), th.GroundTruth("b", 200, 50, 4, 60.0, 2.0, 30.0)]
    dets = [th.Detection(30.5, 1.2, 1, 10, 200, cx=101, cy=99),     # TP for a, 0.5 deg error
            th.Detection(90.0, 0.0, 1, 10, 200, cx=300, cy=200)]     # FP
    m.add(dets, gts)
    s = m.summary()
    assert s["tp"] == 1 and s["fp"] == 1 and s["gt"] == 2
    assert s["recall"] == 0.5 and s["precision"] == 0.5
    assert s["bearing_err_mean_deg"] == pytest.approx(0.5)
    assert s["per_range"]["0-5km"]["recall"] == 1.0 and s["per_range"]["20-60km"]["recall"] == 0.0
