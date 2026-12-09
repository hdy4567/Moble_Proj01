"""Held-key latency, Webots -> app: HTTP POST /command "keys:..." vs shared memory + event.

Needs only the running app (no SITL, no Webots): `bin\\Debug\\net6.0-windows\\Moble_Proj01.exe`.
Without SITL the app reads the keys but sends nothing to a drone (ManualTick returns before the uplink).

  HTTP : round trip of POST /command "keys:up" / "keys:" (the reply is sent after the UI thread has applied the keys,
         so this is an upper bound of the one-way path).
  SHM  : one-way, Python write time -> app UI thread applying the keys (the app records it, GET /webots-in).

    python scripts/bench_key_latency.py --n 200
"""
from __future__ import annotations

import argparse
import json
import os
import statistics
import sys
import time
import urllib.request

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from sim3d import webots_input_shm as wi  # noqa: E402

BASE = "http://127.0.0.1:18080"


def _post_keys(csv: str) -> None:
    req = urllib.request.Request(f"{BASE}/command", data=json.dumps({"text": f"keys:{csv}"}).encode("utf-8"),
                                 method="POST", headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=5) as r:
        r.read()


def _get(path: str) -> dict:
    with urllib.request.urlopen(f"{BASE}{path}", timeout=5) as r:
        return json.loads(r.read().decode("utf-8"))


def _summary(xs):
    s = sorted(xs)
    return {"n": len(s), "p50": round(statistics.median(s), 3), "p95": round(s[int(0.95 * (len(s) - 1) + 0.5)], 3),
            "max": round(s[-1], 3)}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--n", type=int, default=200)
    ap.add_argument("--gap", type=float, default=0.05, help="seconds between writes (keys change every write)")
    a = ap.parse_args()

    before = _get("/webots-in")
    if not before.get("shm"):
        print("app has no shared memory input path", file=sys.stderr)
        return 1

    http = []
    for i in range(a.n):
        t0 = time.perf_counter()
        _post_keys("up" if i % 2 == 0 else "")
        http.append((time.perf_counter() - t0) * 1000.0)
        time.sleep(a.gap)
    _post_keys("")

    w = wi.WebotsInputWriter()
    write_us = []
    try:
        for i in range(a.n):
            t0 = time.perf_counter()
            w.write(wi.flags_from_csv("up" if i % 2 == 0 else ""))
            write_us.append((time.perf_counter() - t0) * 1e6)
            time.sleep(a.gap)
        w.write(0)
        time.sleep(0.3)
    finally:
        w.close()
    after = _get("/webots-in")

    out = {
        "http_round_trip_ms": _summary(http),
        "shm_one_way_ms": after.get("latency_ms"),
        "shm_writer_cost_us": _summary(write_us),
        "shm_updates": after["updates"] - before["updates"],
        "event_wakeups": after["event_wakeups"] - before["event_wakeups"],
        "poll_wakeups": after["poll_wakeups"] - before["poll_wakeups"],
    }
    print(json.dumps(out, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
