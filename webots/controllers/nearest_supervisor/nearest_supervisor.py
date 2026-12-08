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

try:
    import psutil  # optional, only for --bench
except ImportError:  # pragma: no cover
    psutil = None


def aircraft_node(i: int, detail: bool = True) -> str:
    """One pooled aircraft: NEAR = detailed (6 shapes), MID = one low-poly box. Kinematic Pose only (no Solid,
    no physics, no boundingObject). Nose points along +x."""
    app = f"DEF AC{i}_APP PBRAppearance {{ baseColor 0.5 0.5 0.5 emissiveColor 0.5 0.5 0.5 emissiveIntensity 1 roughness 1 metalness 0 }}"
    use = f"USE AC{i}_APP"
    sub = 24 if detail else 12
    near = (
        f"Pose {{ children [ "
        f"Pose {{ rotation 0 1 0 1.5708 children [ Shape {{ appearance {app} geometry Cylinder {{ height 6 radius 0.4 subdivision {sub} }} }} ] }} "
        f"Pose {{ translation 3 0 0 children [ Shape {{ appearance {use} geometry Sphere {{ radius 0.4 subdivision 3 }} }} ] }} "
        f"Pose {{ translation 0.3 0 0 children [ Shape {{ appearance {use} geometry Box {{ size 1.6 7.5 0.12 }} }} ] }} "
        f"Pose {{ translation -2.6 0 0.1 children [ Shape {{ appearance {use} geometry Box {{ size 0.8 2.6 0.08 }} }} ] }} "
        f"Pose {{ translation -2.6 0 0.7 children [ Shape {{ appearance {use} geometry Box {{ size 0.9 0.1 1.2 }} }} ] }} "
        f"] }}"
    )
    mid = f"Pose {{ translation {PARK[0]} {PARK[1]} {PARK[2]} children [ Shape {{ appearance {use} castShadows FALSE geometry Box {{ size 6 6 0.8 }} }} ] }}"
    return f"DEF AC{i} Pose {{ translation {PARK[0]} {PARK[1]} {PARK[2]} children [ {near} {mid} ] }}"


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
            first = ch.getMFNode(0).getField("children").getMFNode(0).getField("children").getMFNode(0)
            app = first.getField("appearance").getSFNode()
        self.base = app.getField("baseColor")
        self.emis = app.getField("emissiveColor")
        self.alpha = app.getField("transparency")
        self.lod = None

    def apply(self, u: rl.Update) -> None:
        if u.kind == "pos":
            self.trans.setSFVec3f(list(u.value))
        elif u.kind == "rot":
            self.rot.setSFRotation([0, 0, 1, float(u.value)])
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
    p.add_argument("--duration", type=float, default=0.0, help="quit after N seconds (non-bench runs)")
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
    sun = sup.getFromDef("SUN")
    fog = sup.getFromDef("FOG")
    view = sup.getFromDef("VIEW")
    sun.getField("castShadows").setSFBool(not optimized)            # shadows off (optimized)
    fog.getField("visibilityRange").setSFFloat(230.0 if optimized else 5000.0)  # fog / draw distance
    view.getField("far").setSFFloat(240.0 if optimized else 0.0)    # far clip (0 = infinite)
    if args.capture:
        fog.getField("visibilityRange").setSFFloat(5000.0)  # keep colours unwashed for OpenCV ground truth

    cam = sup.getDevice("topcam")
    cam.enable(dt_ms)  # renders every step: gives a measurable render load

    own_node = sup.getFromDef("OWN")
    own_rot = own_node.getField("rotation")

    pool: list = []
    if optimized:
        # object pooling: import K nodes ONCE
        for i in range(k):
            root_children.importMFNodeFromString(-1, aircraft_node(i, detail=True))
        pool = [PoolNode(sup, i) for i in range(k)]

    planner = RenderPlanner(pool_size=k, optimized=optimized)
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

    while sup.step(dt_ms) != -1:
        now = time.time()
        if now - last_read >= read_period:
            last_read = now
            snap = read()
            if snap is not None:
                planner.ingest(snap, now)
                # own drone attitude (heading) from the shared block
                own_rot.setSFRotation([0, 0, 1, scaling.yaw_from_track(snap.own.heading_deg)])
                if not optimized:
                    # naive baseline: delete and re-import every aircraft node on every data update
                    for node in naive_nodes.values():
                        node.remove()
                    naive_nodes.clear()
                    for i, s in enumerate(planner.slots):
                        if s.icao24 is None:
                            continue
                        root_children.importMFNodeFromString(-1, aircraft_node(i, detail=True))
                        naive_nodes[i] = PoolNode(sup, i)
                        naive_nodes[i].node  # noqa: B018

        updates = planner.plan(now, dt_ms / 1000.0)
        target = pool if optimized else naive_nodes
        for u in updates:
            node = target[u.slot] if optimized else target.get(u.slot)
            if node is not None:
                node.apply(u)

        drawn = sum(1 for s in planner.slots if s.icao24 is not None and s.lod != HIDDEN)
        max_drawn = max(max_drawn, drawn)

        if args.capture and planner.step_index % args.capture_every == 0:
            save_capture(sup, cam, planner, args.capture, capture_i)
            capture_i += 1

        if args.duration and time.perf_counter() - t_start >= args.duration:
            if args.screenshot:
                sup.exportImage(args.screenshot, 90)
                cam.saveImage(args.screenshot.replace(".png", "_topcam.png"), 90)
                sup.step(dt_ms)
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
                    }
                    os.makedirs(os.path.dirname(args.bench_out), exist_ok=True)
                    with open(args.bench_out, "a", encoding="utf-8") as f:
                        f.write(json.dumps(result) + "\n")
                    print("BENCH", json.dumps(result), flush=True)
                    if args.screenshot:
                        sup.exportImage(args.screenshot, 90)  # main 3D view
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
