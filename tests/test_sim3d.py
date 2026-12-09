"""Tests for the Webots-side logic (no Webots needed)."""
import math
import sys
import time
import uuid

import pytest

from sim3d import colormap, render_logic as rl, scaling, synth_temp
from sim3d.shm_reader import (FLAG_STALE, FLAG_SYNTH, Aircraft, Own, Snapshot, snapshot_from_json)
from sim3d.synthetic import SyntheticTraffic

windows_only = pytest.mark.skipif(sys.platform != "win32", reason="named shared memory is Windows only")


# ---- shared memory -----------------------------------------------------------------------------
@windows_only
def test_shm_round_trip_python_writer_reader():
    from sim3d.shm_reader import SharedMemoryReader, SharedMemoryWriter
    name = "Moble_PyTest_" + uuid.uuid4().hex
    w = SharedMemoryWriter(name)
    r = SharedMemoryReader(name)
    own = Own(37.5, 127.0, 100.0, 90.0, 4.0, 1, 21.5, 1.0, -2.0, 12.4)
    ac = [Aircraft("71c001", "KAL123", 37.6, 127.1, 9000.0, 45.0, 230.0, 0.0, 12.25, 14.2, 3, FLAG_SYNTH | FLAG_STALE)]
    w.write(own, ac, 8, ts=1000.0)
    s = r.read()
    assert s is not None and s.k == 8 and s.timestamp_unix == 1000.0
    assert s.own.source == 1 and s.own.lat == 37.5 and abs(s.own.temp_c - 21.5) < 1e-6
    a = s.aircraft[0]
    assert (a.icao24, a.callsign, a.slot) == ("71c001", "KAL123", 3)
    assert a.stale and a.flags & FLAG_SYNTH
    assert s.seq % 2 == 0
    w.close(); r.close()


@windows_only
def test_shm_reader_rejects_half_written_block():
    from sim3d.shm_reader import SharedMemoryReader, SharedMemoryWriter
    name = "Moble_PyTest_" + uuid.uuid4().hex
    w = SharedMemoryWriter(name)
    r = SharedMemoryReader(name, max_retries=20)
    own = Own(0, 0, 0, 0, 0, 0)
    w.write(own, [], 1, ts=1.0)
    w.begin()  # writer mid-update: seq odd
    w.payload(own, [], 1, 2.0)
    assert r.read() is None
    w.end()
    assert r.read().timestamp_unix == 2.0
    w.close(); r.close()


@windows_only
def test_shm_missing_block_reads_none():
    from sim3d.shm_reader import SharedMemoryReader
    r = SharedMemoryReader("Moble_PyTest_" + uuid.uuid4().hex)
    assert r.read() is None  # zero-filled: magic missing
    r.close()


def test_snapshot_from_bridge_json():
    d = {"k": 5, "timestamp_unix": 10.0,
         "own": {"lat": 1.0, "lng": 2.0, "alt_m": 3.0, "heading_deg": 4.0, "speed_mps": 5.0, "source": "SITL",
                 "baro_temp_c": None},
         "aircraft": [{"icao24": "a", "callsign": "X", "slot": 2, "lat": 1.1, "lng": 2.1, "alt_m": 9000,
                       "track_deg": 10, "speed_mps": 200, "vertical_rate_mps": 0, "dist_km": 12.0,
                       "stale": True, "synth_temp_c": 30.5, "temp_label": "SYNTH"}]}
    s = snapshot_from_json(d)
    assert s.source == "http" and s.own.source == 1 and math.isnan(s.own.temp_c)
    assert s.aircraft[0].slot == 2 and s.aircraft[0].stale and s.aircraft[0].synth_temp_c == 30.5


# ---- synthetic temperature parity with C# ------------------------------------------------------
def test_synth_temp_matches_csharp_reference():
    assert synth_temp.fnv1a("a") == 0xE40C292C  # same vector as the C# test
    assert synth_temp.isa_c(0) == 15.0
    assert synth_temp.isa_c(5000) == pytest.approx(-17.5)
    assert synth_temp.isa_c(11000) == pytest.approx(-56.5)
    assert synth_temp.isa_c(12000) == pytest.approx(-56.5)
    t = synth_temp.compute("beef01", 5000, 1234.5)
    assert t == pytest.approx(-17.5 + synth_temp.hot_spot_c("beef01") + synth_temp.noise_c("beef01", 1234.5))
    assert synth_temp.compute("ABC123", 1000, 5.2) == synth_temp.compute("abc123", 1000, 5.9)


# ---- scale rule --------------------------------------------------------------------------------
def test_enu_and_compression():
    lat0, lng0 = 37.5, 127.0
    e, n, u = scaling.enu(lat0, lng0, 100, lat0 + 0.1, lng0, 10100)
    assert e == pytest.approx(0, abs=1e-6) and n == pytest.approx(11119.5, rel=1e-3) and u == 10000
    x, y, z = scaling.compress(0, 10000, 0)
    assert x == pytest.approx(0, abs=1e-9) and y == pytest.approx(20 * math.log(11)) and z == scaling.OWN_Z
    # monotonic and bounded
    ds = [scaling.compress(d, 0, 0)[0] for d in (1000, 5000, 10000, 50000, 100000)]
    assert ds == sorted(ds) and ds[-1] < 95
    assert scaling.decompress_distance(scaling.compress(30000, 0, 0)[0]) == pytest.approx(30000)
    # direction preserved
    x, y, _ = scaling.compress(3000, 4000, 0)
    assert math.atan2(y, x) == pytest.approx(math.atan2(4000, 3000))


def test_yaw_from_track():
    assert scaling.yaw_from_track(90) == pytest.approx(0)          # east = +x
    assert scaling.yaw_from_track(0) == pytest.approx(math.pi / 2)  # north = +y


# ---- colormap ----------------------------------------------------------------------------------
@pytest.mark.parametrize("t", [-40, -10, 0, 25.5, 50, 79])
def test_colormap_round_trip(t):
    r, g, b = colormap.temp_to_rgb(t)
    assert max(r, g, b) == pytest.approx(1.0)
    assert colormap.rgb_to_temp(r, g, b) == pytest.approx(t, abs=0.01)


def test_colormap_cold_blue_hot_red():
    assert colormap.temp_to_rgb(-100) == pytest.approx((0, 0, 1))
    assert colormap.temp_to_rgb(200) == pytest.approx((1, 0, 0))


# ---- render planner (pooling / LOD / hysteresis / dirty flags / time slicing) -------------------
def _snap(items, heading=0.0):
    own = Own(37.5, 127.0, 0.0, heading, 0.0, 0)
    ac = []
    for i, (icao, dist_m, slot) in enumerate(items):
        lat = 37.5 + math.degrees(dist_m / scaling.EARTH_R)
        ac.append(Aircraft(icao, icao, lat, 127.0, 0.0, 0.0, 0.0, 0.0, 20.0, dist_m / 1000, slot))
    return Snapshot(0, 0, len(ac), time.time(), own, ac)


def test_lod_bands_with_hysteresis():
    assert rl.lod_for(10, rl.HIDDEN) == rl.NEAR
    assert rl.lod_for(38, rl.MID) == rl.MID      # needs < 36 to go back to NEAR
    assert rl.lod_for(42, rl.NEAR) == rl.NEAR    # stays NEAR until 44
    assert rl.lod_for(45, rl.NEAR) == rl.MID
    assert rl.lod_for(97, rl.MID) == rl.MID      # stays MID until 99
    assert rl.lod_for(100, rl.MID) == rl.HIDDEN
    assert rl.lod_for(93, rl.HIDDEN) == rl.HIDDEN  # needs < 91 to come back


def test_pool_uses_csharp_slots_and_reuses_them():
    p = rl.RenderPlanner(pool_size=4)
    p.ingest(_snap([("a", 1000, 2), ("b", 2000, 0)]), 0.0)
    assert p.slots[2].icao24 == "a" and p.slots[0].icao24 == "b"
    p.ingest(_snap([("a", 1000, 2), ("c", 3000, 0)]), 0.1)  # b left, c takes the free slot 0
    assert p.slots[0].icao24 == "c" and p.slots[2].icao24 == "a"
    assert sum(1 for s in p.slots if s.icao24) == 2


def test_dirty_flags_skip_unchanged_fields():
    p = rl.RenderPlanner(pool_size=1)
    p.ingest(_snap([("a", 3000, 0)]), 0.0)
    first = p.plan(1.0, 0.032)   # after fade: lod, pos, rot, color, alpha
    kinds = {u.kind for u in first}
    assert {"lod", "pos", "rot", "color", "alpha"} <= kinds
    again = [u for _ in range(16) for u in p.plan(1.0, 0.032)]
    assert again == []           # nothing moved -> no writes at all


def test_naive_mode_writes_everything_every_step():
    p = rl.RenderPlanner(pool_size=1, optimized=False)
    p.ingest(_snap([("a", 3000, 0)]), 0.0)
    assert len(p.plan(1.0, 0.032)) == 5 and len(p.plan(1.0, 0.032)) == 5


def test_far_aircraft_hidden_and_time_sliced():
    p = rl.RenderPlanner(pool_size=2)
    p.ingest(_snap([("near", 1000, 0), ("far", 200000, 1)]), 0.0)
    p.plan(1.0, 0.032)
    assert p.slots[0].lod == rl.NEAR and p.slots[1].lod == rl.HIDDEN
    for _ in range(16):
        p.plan(1.0, 0.032)
    assert p.stats["skipped_slice"] > 0


def test_fade_in_alpha_ramps():
    p = rl.RenderPlanner(pool_size=1)
    p.ingest(_snap([("a", 3000, 0)]), 10.0)
    a0 = [u.value for u in p.plan(10.0, 0.032) if u.kind == "alpha"][0]
    a1 = [u.value for u in p.plan(10.2, 0.032) if u.kind == "alpha"][0]
    a2 = [u.value for u in p.plan(10.5, 0.032) if u.kind == "alpha"][0]
    assert a0 == pytest.approx(1.0) and 0 < a1 < 1 and a2 == 0.0


def test_render_interpolation_moves_between_samples():
    p = rl.RenderPlanner(pool_size=1)
    s = _snap([("a", 3000, 0)])
    s.aircraft[0].speed_mps = 200.0  # northbound
    p.ingest(s, 0.0)
    p.plan(0.0, 0.032)
    y0 = p.slots[0].shown_enu[1]
    for i in range(1, 30):
        p.plan(i * 0.032, 0.032)
    assert p.slots[0].shown_enu[1] > y0  # extrapolated forward without a new sample


def test_synthetic_traffic_stable_slots_and_k():
    tr = SyntheticTraffic(n=50, k=10)
    a = tr.read(tr.t0 + 1)
    b = tr.read(tr.t0 + 1.1)
    assert len(a.aircraft) == 10 and len({x.slot for x in a.aircraft}) == 10
    sa = {x.icao24: x.slot for x in a.aircraft}
    assert all(sa[x.icao24] == x.slot for x in b.aircraft if x.icao24 in sa)
    assert all(x.flags & FLAG_SYNTH for x in a.aircraft)


def _rotate(axis_angle, v):
    """Rodrigues rotation of v by a Webots axis-angle."""
    x, y, z, a = axis_angle
    c, s = math.cos(a), math.sin(a)
    dot = x * v[0] + y * v[1] + z * v[2]
    cross = (y * v[2] - z * v[1], z * v[0] - x * v[2], x * v[1] - y * v[0])
    return tuple(v[i] * c + cross[i] * s + (x, y, z)[i] * dot * (1 - c) for i in range(3))


def test_billboard_tilt_points_top_face_at_camera():
    pos, yaw = (50.0, 20.0, 40.0), 0.7
    eye = (0.0, 0.0, 31.0)  # camera below and behind: the edge-on case
    r = rl.billboard_tilt(pos, yaw, eye)
    up_local = _rotate(r, (0.0, 0.0, 1.0))
    c, s = math.cos(yaw), math.sin(yaw)
    up_world = (c * up_local[0] - s * up_local[1], s * up_local[0] + c * up_local[1], up_local[2])
    d = [e - p for e, p in zip(eye, pos)]
    n = math.sqrt(sum(x * x for x in d))
    cos_to_eye = sum(u * x / n for u, x in zip(up_world, d))
    assert cos_to_eye > math.cos(math.radians(80.0)) - 1e-6  # within the 80 degree cap
    assert r[3] <= math.radians(80.0) + 1e-9
    assert rl.billboard_tilt(pos, yaw, (50.0, 20.0, 90.0))[3] == 0.0  # straight above: no tilt


def test_planner_origin_and_floor():
    p = rl.RenderPlanner(pool_size=1, optimized=True, origin=(10.0, -5.0, 30.0), z_floor=25.0)
    own = Own(37.5, 127.0, 100.0, 0.0, 0.0, 1)
    ac = Aircraft("abc123", "T1", 37.5, 127.0, 0.0, 90.0, 0.0, 0.0, 15.0, 0.0, 0, FLAG_SYNTH)  # same spot, ground
    p.ingest(Snapshot(1, 1, 1, time.time(), own, [ac]), time.time())
    ups = {u.kind: u.value for u in p.plan(time.time(), 0.032)}
    x, y, z = ups["pos"]
    assert abs(x - 10.0) < 1e-6 and abs(y + 5.0) < 1e-6 and z >= 25.0


def test_jet_model_is_valid_webots_vrml():
    from sim3d import jet_model
    node = jet_model.aircraft_node(3, rl.PARK)
    assert "solid" not in node  # Webots' IndexedFaceSet has no `solid` field
    assert "DEF AC3 Solid" in node and "DEF AC3_APP" in node
    assert "recognitionColors" in node and "boundingObject" not in node and "physics" not in node  # thermal-paintable, still kinematic
    pts = jet_model.outline()
    assert jet_model.polygon_area(pts) > 0  # counter-clockwise seen from above -> top face visible
    thin = jet_model._ifs([(0, 0, 0), (1, 0, 0), (1, 1, 0), (0, 1, 0)], [[0, 1, 2, 3]], True, solid=False)
    assert "0 1 2 3 -1 3 2 1 0 -1" in thin  # MID silhouette plates are emitted in both windings


def _point_in_polygon(p, poly):
    x, y = p
    inside = False
    for (x1, y1), (x2, y2) in zip(poly, poly[1:] + poly[:1]):
        if (y1 > y) != (y2 > y) and x < x1 + (y - y1) * (x2 - x1) / (y2 - y1):
            inside = not inside
    return inside


def _outward(mesh):
    """Every face normal points away from its part's centroid (closed solids, back faces culled by Webots)."""
    from sim3d import jet_model
    v, f = mesh
    c = [sum(p[k] for p in v) / len(v) for k in range(3)]
    for face in f:
        n = jet_model._newell(v, face)
        fc = [sum(v[i][k] for i in face) / len(face) for k in range(3)]
        assert sum(n[k] * (fc[k] - c[k]) for k in range(3)) > 0
    return True


def test_jet_is_a_real_3d_game_model():
    from sim3d import jet_model as j
    parts = [j.fuselage(), j.wing(1), j.wing(-1), j.tailplane(1), j.tailplane(-1), j.fin(1), j.fin(-1),
             j.canopy(), j.intake(1), j.intake(-1), j.nozzle()]
    assert all(_outward(m) for m in parts)
    # volume, not a flat slab: fuselage depth and canted fins above it
    fv, _ = j.fuselage()
    assert max(z for *_, z in fv) - min(z for *_, z in fv) > 0.6
    finv, _ = j.fin(1)
    assert max(z for *_, z in finv) > 1.2 and min(y for _, y, _ in finv) > 0.3  # left fin leans outward (+y)
    # the plan view follows the marker silhouette: wing / tail tips sit on the outline's tips
    wv, _ = j.wing(1)
    assert abs(max(y for _, y, _ in wv) - 2.7) < 1e-6
    # cheap enough for Intel UHD 630 at K = 10..88 (closed solids, single-sided faces)
    assert j.near_triangles() < 400


def test_jet_marker_paint_and_thermal_accents():
    from sim3d import jet_model as j
    node = j.aircraft_node(2, rl.PARK)
    near = j.near_shapes("DEF AC2_APP X", "USE AC2_APP")
    # the supervisor's fallback reads the FIRST Shape of the NEAR group -> it must be the thermal one
    assert near.startswith("Shape { appearance DEF AC2_APP")
    assert j.PAINT_BODY in near and j.PAINT_DARK in near and j.PAINT_CANOPY in near
    assert near.count("AC2_APP") == 1                     # thermal only on the accent shape
    assert node.count("DEF AC2_APP") == 1
    mid = j.mid_shape("USE AC2_APP")
    assert mid.startswith("Shape { appearance USE AC2_APP") and j.PAINT_MID in mid  # grey marker + thermal rim
    # accents stay on the aircraft (within the marker plan view, +0.2 m for the 3D fin tips / nozzle), small
    av, af = j.accents()
    outline = j.outline()
    xs, ys = [x for x, _ in outline], [y for _, y in outline]
    assert all(min(xs) - 0.2 <= x <= max(xs) and min(ys) <= y <= max(ys) for x, y, _ in av)
    strips = [p for p in av if p[2] < 0.2 and p[0] > -3.3]  # wing / tailplane leading-edge strips
    assert strips and all(_point_in_polygon((x * 0.999, y * 0.999), outline) for x, y, _ in strips)
    assert j.triangles((av, af)) < j.triangles(j.body()) / 3