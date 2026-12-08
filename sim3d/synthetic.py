"""Deterministic synthetic traffic source for reproducible Webots benchmarks (no network, no app needed).

N aircraft fly straight lines around the own position at 2-120 km, 1-12 km altitude. K nearest are
selected each read with stable slots (same idea as the C# selector, without hysteresis), so the render
path is exercised exactly as with live data. Temperatures use the SYNTHETIC formula (synth_temp.py).
"""
from __future__ import annotations

import math
import random
import time
from typing import Dict, List, Optional

from . import synth_temp
from .scaling import EARTH_R
from .shm_reader import FLAG_SYNTH, Aircraft, Own, Snapshot


class SyntheticTraffic:
    def __init__(self, n: int, k: int, own_lat: float = 37.5665, own_lng: float = 126.9780, seed: int = 7):
        rnd = random.Random(seed)
        self.own = Own(own_lat, own_lng, 120.0, 0.0, 0.0, 0)
        self.k = min(k, n)
        self.t0 = time.time()
        self.ac = []
        for i in range(n):
            d = rnd.uniform(2000, 120000)
            b = rnd.uniform(0, 360)
            lat = own_lat + math.degrees(d * math.cos(math.radians(b)) / EARTH_R)
            lng = own_lng + math.degrees(d * math.sin(math.radians(b)) / (EARTH_R * math.cos(math.radians(own_lat))))
            self.ac.append(dict(icao24=f"{0x710000 + i:06x}", callsign=f"SYN{i:03d}", lat=lat, lng=lng,
                                alt=rnd.uniform(1000, 12000), spd=rnd.uniform(120, 260),
                                trk=rnd.uniform(0, 360), vr=rnd.choice([0.0, 0.0, 5.0, -5.0])))
        self.slot_of: Dict[str, int] = {}

    def read(self, now: Optional[float] = None) -> Snapshot:
        now = time.time() if now is None else now
        dt = now - self.t0
        cos0 = math.cos(math.radians(self.own.lat))
        out = []
        for a in self.ac:
            dn = a["spd"] * dt * math.cos(math.radians(a["trk"]))
            de = a["spd"] * dt * math.sin(math.radians(a["trk"]))
            lat = a["lat"] + math.degrees(dn / EARTH_R)
            lng = a["lng"] + math.degrees(de / (EARTH_R * cos0))
            alt = max(0.0, a["alt"] + a["vr"] * dt)
            e = math.radians(lng - self.own.lng) * cos0 * EARTH_R
            n = math.radians(lat - self.own.lat) * EARTH_R
            out.append((math.hypot(e, n) / 1000.0, a, lat, lng, alt))
        out.sort(key=lambda x: x[0])
        chosen = out[: self.k]
        ids = {c[1]["icao24"] for c in chosen}
        self.slot_of = {i: s for i, s in self.slot_of.items() if i in ids}
        used = set(self.slot_of.values())
        free = (s for s in range(self.k) if s not in used)
        aircraft: List[Aircraft] = []
        for dist, a, lat, lng, alt in chosen:
            if a["icao24"] not in self.slot_of:
                self.slot_of[a["icao24"]] = next(free)
            aircraft.append(Aircraft(a["icao24"], a["callsign"], lat, lng, alt, a["trk"], a["spd"], a["vr"],
                                     synth_temp.compute(a["icao24"], alt, now), dist,
                                     self.slot_of[a["icao24"]], FLAG_SYNTH))
        return Snapshot(0, 0, self.k, now, self.own, aircraft, source="synthetic")
