"""Webots supervisor: draws ONLY the nearest-K aircraft around the own drone.

Data: shared memory "Moble_Proj01_NearestK" written by the WinForms app (fallback GET 127.0.0.1:18080/aircraft/nearest),
or --source synthetic:N for reproducible benchmarks. All render decisions live in sim3d/render_logic.py (testable
without Webots); this file only creates the node pool and applies field updates.

controllerArgs (all optional):
  --k N                  pool size / number of aircraft drawn (default 8, "all" = 256)
  --source shm|synthetic:N
  --naive                baseline without the resource-saving techniques (for before/after measurements)
  --bench SECONDS        measure for SECONDS after a 5 s warm-up, write JSON to --bench-out and quit
  --bench-out PATH
  --label TEXT           free text stored in the benchmark JSON
  --capture DIR          save top-camera frames + ground-truth boxes for the OpenCV step (fog disabled)
  --capture-every N      steps between captures (default 30)
"""
from __future__ import annotations

import argparse
import json
import math
import os
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))

REPO = os.path.abspath(os.path.join(HERE, "..", "..", ".."))
if REPO not in sys.path:
    sys.path.insert(0, REPO)

from controller import Supervisor  # noqa: E402  (provided by Webots)

from sim3d import render_logic as rl  # noqa: E402
from sim3d.render_logic import HIDDEN, MID, NEAR, PARK, RenderPlanner  # noqa: E402
from sim3d.shm_reader import NearestSource  # noqa: E402
from sim3d.synthetic import SyntheticTraffic  # noqa: E402
from sim3d.colormap import temp_to_rgb  # noqa: E402
from sim3d import scaling  # noqa: E402
from sim3d import jet_model  # noqa: E402
from sim3d import keymap  # noqa: E402
from sim3d import view_tilt  # noqa: E402

try:
    import psutil  # optional, only for --bench
except ImportError:  # pragma: no cover
    psutil = None


def aircraft_node(i: int) -> str:
    """Pooled jet in the style of the G-map marker (sim3d/jet_model.py). Kinematic Pose only: no Solid, no physics,
    no boundingObject."""
    return jet_model.aircraft_node(i, PARK)


MAP_HALF = 180.0       # the stock Mavic floor is 400 m x 400 m
AIRCRAFT_MIN_Z = 25.0  # jets stay above the stock trees (max 12 m) and buildings
SYNTH_HOVER_M = 30.0   # synthetic source: own drone hovers this high above its home
CHASE_BACK, CHASE_UP, CHASE_TAU = 3.0, 0.5, 0.4  # chase camera (m, m, s); pitch: sim3d/view_tilt.py (Down = look down)
DRAW_DIST = 450.0    # fog visibility range = draw distance (trees, roads and jets fade out by here)
FAR_CLIP = 2000.0    # far clip plane: past the fog only the floor quad is left; hides the cubemap's grey bottom


def _wrap(a: float) -> float:
    return (a + math.pi) % (2 * math.pi) - math.pi


def _yaw_pitch_axis_angle(yaw: float, pitch: float) -> list:
    """Viewpoint orientation (ENU, camera looks along +x): yaw about world z, then pitch about the local y
    (positive = nose down). Returned as a Webots axis-angle rotation."""
    cy, sy = math.cos(yaw / 2), math.sin(yaw / 2)
    cp, sp = math.cos(pitch / 2), math.sin(pitch / 2)
    w, x, y, z = cy * cp, -sy * sp, cy * sp, sy * cp  # q = qz(yaw) * qy(pitch)
    s = math.sqrt(max(1e-12, 1 - w * w))
    return [x / s, y / s, z / s, 2 * math.acos(max(-1.0, min(1.0, w)))] if s > 1e-6 else [0, 0, 1, 0]


class PoolNode:
    """Handles to the fields of one aircraft node (looked up once)."""

    def __init__(self, sup: Supervisor, i: int):
        self.node = sup.getFromDef(f"AC{i}")
        ch = self.node.getField("children")
        self.near = ch.getMFNode(0).getField("translation")
        self.mid = ch.getMFNode(1).getField("translation")
        self.trans = self.node.getField("translation")
        self.rot = self.node.getField("rotation")
        app = sup.getFromDef(f"AC{i}.AC{i}_APP")
        if app is None:  # nested DEF lookup not supported: walk to the first Shape
            first = ch.getMFNode(0).getField("children").getMFNode(0)  # NEAR group -> first Shape (body)
            app = first.getField("appearance").getSFNode()
        self.base = app.getField("baseColor")
        self.emis = app.getField("emissiveColor")
        self.alpha = app.getField("transparency")
        self.mid_rot = ch.getMFNode(1).getField("rotation")
        self.lod = None
        self.pos = None
        self.yaw = 0.0

    def apply(self, u: rl.Update) -> None:
        if u.kind == "pos":
            self.pos = tuple(u.value)
            self.trans.setSFVec3f(list(u.value))
        elif u.kind == "rot":
            self.yaw = float(u.value)
            self.rot.setSFRotation([0, 0, 1, self.yaw])
        elif u.kind == "color":
            c = list(u.value)
            self.base.setSFColor(c)
            self.emis.setSFColor(c)
        elif u.kind == "alpha":
            self.alpha.setSFFloat(float(u.value))
        elif u.kind == "lod":
            lod = u.value
            if lod == HIDDEN:
                self.trans.setSFVec3f(list(PARK))
            self.near.setSFVec3f([0, 0, 0] if lod == NEAR else list(PARK))
            self.mid.setSFVec3f([0, 0, 0] if lod == MID else list(PARK))
            self.lod = lod


def parse_args(argv):
    p = argparse.ArgumentParser()
    p.add_argument("--k", default="8")
    p.add_argument("--source", default="shm")
    p.add_argument("--naive", action="store_true")
    p.add_argument("--bench", type=float, default=0.0)
    p.add_argument("--bench-out", default=os.path.join(REPO, "bench_out", "webots_bench.jsonl"))
    p.add_argument("--label", default="")
    p.add_argument("--capture", default="")
    p.add_argument("--capture-every", type=int, default=30)
    p.add_argument("--screenshot", default="", help="save main view (+ _topcam) PNG at the end of --bench")
    p.add_argument("--free-cam", action="store_true", help="do not drive the chase camera (mouse-controlled view)")
    p.add_argument("--duration", type=float, default=0.0, help="quit after N seconds (non-bench runs)")
    p.add_argument("--no-sensor", action="store_true", help="thermal camera off (camera FPS-cost baseline)")
    p.add_argument("--sensor-period", type=int, default=64, help="thermal frame period, ms")
    p.add_argument("--sensor-eval", default="", help="append sensor metrics JSON (recall/precision/bearing error) here at the end")
    p.add_argument("--testbed-unidentified", action="store_true",
                   help="TEST: draw one extra jet that is NOT in the data feed (expected to be classified unidentified)")
    p.add_argument("--window", action="store_true", help="thermal window on at start (key T toggles)")
    return p.parse_args(argv)


def main():
    # controllerArgs from the world file, or MOBLE_WEBOTS_ARGS (used by scripts/bench_webots.ps1)
    import shlex
    env_args = os.environ.get("MOBLE_WEBOTS_ARGS", "")
    args = parse_args(shlex.split(env_args, posix=(os.name != "nt")) if env_args else sys.argv[1:])
    sup = Supervisor()
    dt_ms = int(sup.getBasicTimeStep())
    k = 256 if args.k == "all" else max(1, min(256, int(args.k)))

    if args.source.startswith("synthetic"):
        n = int(args.source.split(":")[1]) if ":" in args.source else 100
        source = SyntheticTraffic(n=n, k=k)
        k = min(k, n)
        read = source.read
        source_name = f"synthetic:{n}"
    else:
        src = NearestSource()
        read = src.read
        source_name = "shm/http"

    optimized = not args.naive
    root_children = sup.getRoot().getField("children")

    # --- scene-level techniques ---
    # Works with the stock-based Mavic world and the minimal grey world; every DEF is optional.
    sun = sup.getFromDef("SUN")
    fog = sup.getFromDef("FOG")
    view = sup.getFromDef("VIEW")
    forest = sup.getFromDef("FOREST")
    if sun is not None and sun.getField("castShadows") is not None:
        sun.getField("castShadows").setSFBool(not optimized)                 # shadows off (optimized)
    if fog is not None:
        fog.getField("visibilityRange").setSFFloat(DRAW_DIST if optimized else 5000.0)  # fog = draw distance
        if args.capture:
            fog.getField("visibilityRange").setSFFloat(5000.0)  # unwashed colours for OpenCV ground truth
    if view is not None:
        view.getField("far").setSFFloat(FAR_CLIP if optimized else 0.0)  # far clip plane (0 = infinite)
    if forest is not None and optimized:
        # content budget: the stock world plants ~1500 cherry trees (density 0.01); 0.003 keeps the look
        # and cuts the tree draw calls by ~70 % (the PROTO regenerates once, at start-up only)
        forest.getField("density").setSFFloat(0.003)

    # The top camera only exists in nearest_k_bench.wbt (bench / OpenCV capture). The main world has no camera,
    # so there is no camera overlay over the main 3D view and no extra render pass.
    cam = sup.getDevice("topcam") if (args.bench or args.capture) else None
    if cam is not None:
        cam.enable(dt_ms)  # renders every step: measurable render load / OpenCV frames
    elif args.capture:
        raise RuntimeError("--capture needs webots/worlds/nearest_k_bench.wbt (has the top camera)")

    own_node = sup.getFromDef("OWN")
    own_rot = own_node.getField("rotation")
    own_trans = own_node.getField("translation")
    home = None          # first own fix = map origin (SITL home)
    own_world = (0.0, 0.0, 0.1)
    own_yaw = None
    cam_pos = None
    cam_yaw = None
    chase_pitch = view_tilt.CHASE_REST_PITCH
    view_pos = view.getField("position") if view is not None else None
    view_rot = view.getField("orientation") if view is not None else None

    pool: list = []
    if optimized:
        # object pooling: import K nodes ONCE
        for i in range(k):
            root_children.importMFNodeFromString(-1, aircraft_node(i))
        pool = [PoolNode(sup, i) for i in range(k)]

    planner = RenderPlanner(pool_size=k, optimized=optimized, z_floor=AIRCRAFT_MIN_Z)

    # forward thermal sensor (main world only: the Mavic's cameraSlot has the "thermal" camera)
    sensor = None
    if optimized and not args.no_sensor and sup.getDevice("thermal") is not None:
        from thermal_sensor import ThermalSensor  # noqa: E402 (same folder)
        sensor = ThermalSensor(sup, dt_ms, planner, pool, DRAW_DIST if fog is not None else 0.0,
                               period_ms=args.sensor_period, post=(source_name == "shm/http"),
                               testbed=args.testbed_unidentified)
        if args.window:
            sensor.toggle_window()
    last_snap_own = None
    last_read = 0.0
    read_period = 0.1  # data side at 10 Hz like the C# writer
    naive_nodes: dict = {}

    # benchmark state
    t_start = time.perf_counter()
    warm = 5.0
    bench_steps = 0
    bench_t0 = None
    cpu_procs = []
    if args.bench and psutil:
        # this controller + the Webots renderer process (webots-bin.exe does the OpenGL work)
        cpu_procs = [psutil.Process()]
        for proc in psutil.process_iter(["name"]):
            if (proc.info.get("name") or "").lower().startswith("webots-bin"):
                cpu_procs.append(proc)
    rss_samples = []
    max_drawn = 0
    capture_i = 0
    if args.capture:
        os.makedirs(args.capture, exist_ok=True)

    # 3D view keyboard -> app. Manual stick (held): Space up, X or Ctrl+Enter down, Up forward, Left/Right yaw.
    # Local (held, not sent): Down = look down (chase + thermal camera). One-shot: A auto/manual, H hold, R rtl,
    # M minimap size, C chat, T thermal window.
    # Interactive runs only: the bench/capture runs must not send commands to the app.
    keyboard = None
    held_keys = None
    key_edges = keymap.KeyEdges()
    if not (args.bench or args.capture or args.duration) and source_name == "shm/http":
        keyboard = sup.getKeyboard()
        keyboard.enable(dt_ms)
        # held stick keys: shared memory + event (default) or HTTP fallback; one-shot keys stay HTTP (they get a reply)
        held_keys = keymap.held_keys_publisher()
        print(f"MANUAL (hold, {held_keys.transport}): Space=up  X/Ctrl+Enter=down  Up=forward  Left/Right=yaw  "
              "Down=look down | A=auto/manual  H=hold  R=rtl  M=minimap size  C=chat  T=thermal window", flush=True)

    while sup.step(dt_ms) != -1:
        now = time.time()
        if keyboard is not None:
            fired, held = key_edges.update(keymap.read_keys(keyboard))
            held_keys.set(held)
            held_keys.tick()
            for name in fired:
                if name == "thermal":
                    if sensor is not None:
                        sensor.toggle_window()
                    continue
                keymap.post_hotkey(name, on_reply=lambda n, r: print(f"[key {n}] {r}", flush=True))
        # Down held = look down: chase camera and thermal camera tilt together (thermal never above the horizon)
        chase_pitch = view_tilt.step_chase_pitch(chase_pitch, key_edges.look_down, dt_ms / 1000.0)
        if sensor is not None:
            sensor.set_pitch(view_tilt.thermal_pitch(chase_pitch))
        if now - last_read >= read_period:
            last_read = now
            snap = read()
            if snap is not None:
                planner.ingest(snap, now)
                # own drone: real-scale position over the map relative to the first fix (SITL home), clamped to the map
                o = snap.own
                last_snap_own = o
                if home is None or (o.lat == 0 and o.lng == 0):
                    # SITL: the first fix is on the ground. Synthetic own ship has no take-off: show it hovering.
                    home = (o.lat, o.lng, o.alt_m - (SYNTH_HOVER_M if source_name.startswith("synthetic") else 0.0))
                e, n, u = scaling.enu(home[0], home[1], home[2], o.lat, o.lng, o.alt_m)
                own_world = (max(-MAP_HALF, min(MAP_HALF, e)), max(-MAP_HALF, min(MAP_HALF, n)), max(0.1, u + 0.1))
                own_yaw = scaling.yaw_from_track(o.heading_deg)
                planner.origin = (own_world[0], own_world[1], own_world[2])
                if not optimized:
                    # naive baseline: delete and re-import every aircraft node on every data update
                    for pn in naive_nodes.values():
                        pn.node.remove()
                    naive_nodes.clear()
                    for i, s in enumerate(planner.slots):
                        if s.icao24 is None:
                            continue
                        root_children.importMFNodeFromString(-1, aircraft_node(i))
                        naive_nodes[i] = PoolNode(sup, i)

        if own_yaw is not None:
            # teleport the stock Mavic (it has physics; resetPhysics stops gravity from accumulating)
            own_trans.setSFVec3f(list(own_world))
            own_rot.setSFRotation([0, 0, 1, own_yaw])
            own_node.resetPhysics()
            if view is not None and not args.free_cam:
                # chase camera (Viewpoint.follow does not track supervisor teleports): behind the heading,
                # slightly above, looking a little upward so the aircraft overhead stay in frame. Smoothed.
                a = 1.0 - math.exp(-(dt_ms / 1000.0) / CHASE_TAU)
                cyaw = own_yaw if cam_yaw is None else cam_yaw + a * _wrap(own_yaw - cam_yaw)
                want = (own_world[0] - CHASE_BACK * math.cos(cyaw), own_world[1] - CHASE_BACK * math.sin(cyaw),
                        own_world[2] + CHASE_UP)
                cam_pos = want if cam_pos is None else tuple(c + a * (w - c) for c, w in zip(cam_pos, want))
                cam_yaw = cyaw
                view_pos.setSFVec3f(list(cam_pos))
                view_rot.setSFRotation(_yaw_pitch_axis_angle(cam_yaw, chase_pitch))

        updates = planner.plan(now, dt_ms / 1000.0)
        target = pool if optimized else naive_nodes
        for u in updates:
            node = target[u.slot] if optimized else target.get(u.slot)
            if node is not None:
                node.apply(u)

        if optimized and planner.step_index % rl.UPDATE_PERIOD[MID] == 0:
            # MID LOD billboard: far jets sit near the horizon and would be seen edge-on as slivers; tilt the
            # flat silhouette's top toward the camera (heading kept). Same time slice as the other MID updates.
            eye = cam_pos if cam_pos is not None else (tuple(view_pos.getSFVec3f()) if view_pos else None)
            if eye is not None:
                for pn in pool:
                    if pn.lod == MID and pn.pos is not None:
                        pn.mid_rot.setSFRotation(rl.billboard_tilt(pn.pos, pn.yaw, eye))

        if sensor is not None and (bench_t0 is not None or not args.bench):
            sensor.step(now, own_world, own_yaw, last_snap_own)

        drawn = sum(1 for s in planner.slots if s.icao24 is not None and s.lod != HIDDEN)
        max_drawn = max(max_drawn, drawn)

        if args.capture and planner.step_index % args.capture_every == 0:
            save_capture(sup, cam, planner, args.capture, capture_i)
            capture_i += 1

        if args.duration and time.perf_counter() - t_start >= args.duration:
            if sensor is not None and args.sensor_eval:
                with open(args.sensor_eval, "a", encoding="utf-8") as f:
                    f.write(json.dumps({"label": args.label, "k": k, "app_reply": sensor.app_reply, **sensor.summary()}) + "\n")
            if args.screenshot:
                sup.exportImage(args.screenshot, 90)
                sup.step(dt_ms)
            if os.environ.get("MOBLE_DEBUG_OUT"):
                with open(os.environ["MOBLE_DEBUG_OUT"], "w", encoding="utf-8") as f:
                    json.dump({"own_world": own_world, "own_yaw": own_yaw, "own_actual": own_trans.getSFVec3f(),
                               "home": home, "drawn": drawn, "max_drawn": max_drawn, "steps": planner.step_index,
                               "slots": [(s.icao24, s.lod) for s in planner.slots][:10],
                               "ac0": pool[0].trans.getSFVec3f() if pool else None,
                               "view": view.getField("position").getSFVec3f() if view else None}, f)
            print(f"DONE source={getattr(read, '__self__', None).__class__.__name__} steps={planner.step_index} "
                  f"drawn={drawn} max_drawn={max_drawn}", flush=True)
            sup.simulationQuit(0)
            break

        if args.bench:
            el = time.perf_counter() - t_start
            if bench_t0 is None and el >= warm:
                bench_t0 = time.perf_counter()
                bench_steps = 0
                for p in cpu_procs:
                    try:
                        p.cpu_percent(None)
                    except psutil.Error:
                        pass
            elif bench_t0 is not None:
                bench_steps += 1
                if bench_steps % 20 == 0 and cpu_procs:
                    rss_samples.append(sum(_rss(p) for p in cpu_procs))
                if time.perf_counter() - bench_t0 >= args.bench:
                    wall = time.perf_counter() - bench_t0
                    cpu = sum(_cpu(p) for p in cpu_procs)
                    result = {
                        "label": args.label, "optimized": optimized, "k": k, "source": source_name,
                        "steps": bench_steps, "wall_s": round(wall, 2),
                        "fps": round(bench_steps / wall, 1),
                        "cpu_pct_one_core": round(cpu, 1),
                        "cpu_pct_total": round(cpu / (psutil.cpu_count() or 1), 1) if psutil else None,
                        "rss_mb": round(max(rss_samples) / 2**20, 1) if rss_samples else None,
                        "max_drawn": max_drawn, "field_updates": planner.stats["updates"],
                        "skipped_clean": planner.stats["skipped_clean"], "skipped_slice": planner.stats["skipped_slice"],
                        "procs": [p.name() for p in cpu_procs],
                        "thermal_camera": sensor is not None,
                    }
                    if sensor is not None:
                        result["sensor"] = sensor.summary()
                        if args.sensor_eval:
                            with open(args.sensor_eval, "a", encoding="utf-8") as f:
                                f.write(json.dumps({"label": args.label, "k": k, **result["sensor"]}) + "\n")
                    os.makedirs(os.path.dirname(args.bench_out), exist_ok=True)
                    with open(args.bench_out, "a", encoding="utf-8") as f:
                        f.write(json.dumps(result) + "\n")
                    print("BENCH", json.dumps(result), flush=True)
                    if args.screenshot:
                        sup.exportImage(args.screenshot, 90)  # main 3D view
                        if cam is not None:
                            cam.saveImage(args.screenshot.replace(".png", "_topcam.png"), 90)
                        sup.step(dt_ms)
                    sup.simulationQuit(0)
                    break


def _rss(p) -> int:
    try:
        return p.memory_info().rss
    except Exception:  # noqa: BLE001
        return 0


def _cpu(p) -> float:
    try:
        return p.cpu_percent(None)
    except Exception:  # noqa: BLE001
        return 0.0


def save_capture(sup, cam, planner, out_dir, idx):
    """Save the top camera frame and the ground-truth pixel position / temperature of every drawn aircraft."""
    w, h = cam.getWidth(), cam.getHeight()
    path = os.path.join(out_dir, f"frame_{idx:04d}.png")
    cam.saveImage(path, 100)
    fov = cam.getFov()
    cam_z = sup.getFromDef("SUPERVISOR").getField("translation").getSFVec3f()[2]
    f = (w / 2) / math.tan(fov / 2)
    gt = []
    for i, s in enumerate(planner.slots):
        if s.icao24 is None or s.lod == HIDDEN or s.w_pos is None:
            continue
        x, y, z = s.w_pos
        depth = cam_z - z
        if depth <= 0:
            continue
        # camera looks down (-z), image right = -world y, image down = -world x (rotation about y by +90 deg)
        u = w / 2 + f * (-y) / depth
        v = h / 2 + f * (-x) / depth
        if 0 <= u < w and 0 <= v < h:
            gt.append({"slot": i, "icao24": s.icao24, "u": u, "v": v, "depth": depth,
                       "synth_temp_c": s.w_temp, "rgb": list(temp_to_rgb(s.w_temp)), "lod": s.lod})
    with open(os.path.join(out_dir, f"frame_{idx:04d}.json"), "w", encoding="utf-8") as fh:
        json.dump({"width": w, "height": h, "fov": fov, "aircraft": gt}, fh)


if __name__ == "__main__":
    try:
        main()
    except Exception:  # noqa: BLE001 - make controller crashes visible (Webots console + file)
        import traceback
        msg = traceback.format_exc()
        print(msg, file=sys.stderr, flush=True)
        os.makedirs(os.path.join(REPO, "bench_out"), exist_ok=True)
        with open(os.path.join(REPO, "bench_out", "controller_error.txt"), "w", encoding="utf-8") as fh:
            fh.write(msg)
        raise
