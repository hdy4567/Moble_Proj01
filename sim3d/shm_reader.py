"""Reader for the C# nearest-K shared memory block (Services/NearestSharedMemory.cs).

Layout (little endian) - keep in sync with the C# side and docs/shared_memory_layout.md:

header 128 B
   0 u32 magic 'MBNK' (0x4B4E424D)   4 u32 version   8 u32 seq (seqlock, odd = writer busy)
  12 u32 count  16 u32 capacity  20 u32 record_size  24 u32 k  28 u32 own_source (0 keyboard, 1 SITL)
  32 f64 timestamp_unix  40 f64 own_lat  48 f64 own_lng  56 f64 own_alt_m  64 f64 own_heading_deg
  72 f64 own_speed_mps  80 f32 own_temp_c (SITL baro, NaN if none)  84 f32 roll  88 f32 pitch
  92 f32 battery_v  96 u32 frame_counter
record 64 B
   0 char[8] icao24  8 char[8] callsign  16 f64 lat  24 f64 lng  32 f32 alt_m  36 f32 track_deg
  40 f32 speed_mps  44 f32 vrate_mps  48 f32 synth_temp_c (SYNTHETIC)  52 f32 dist_km  56 i32 slot  60 u32 flags
flags: bit0 stale, bit1 temperature is synthetic

Seqlock read: copy the block only while seq is even and unchanged before/after the copy.
Windows only (named mapping via mmap tagname); on other OSes use the HTTP fallback.
"""
from __future__ import annotations

import json
import math
import mmap
import struct
import time
import urllib.request
from dataclasses import dataclass, field
from typing import List, Optional

DEFAULT_NAME = "Moble_Proj01_NearestK"
MAGIC = 0x4B4E424D
HEADER_SIZE = 128
RECORD_SIZE = 64
CAPACITY = 256
TOTAL_SIZE = HEADER_SIZE + RECORD_SIZE * CAPACITY
FLAG_STALE = 1
FLAG_SYNTH = 2

_HDR = struct.Struct("<IIIIIIII dddddd ffff I")  # up to offset 100
_REC = struct.Struct("<8s8s dd ffffff iI")
assert _HDR.size == 100, _HDR.size
assert _REC.size == RECORD_SIZE, _REC.size


@dataclass
class Own:
    lat: float
    lng: float
    alt_m: float
    heading_deg: float
    speed_mps: float
    source: int  # 0 keyboard, 1 SITL
    temp_c: float = float("nan")
    roll_deg: float = 0.0
    pitch_deg: float = 0.0
    battery_v: float = float("nan")


@dataclass
class Aircraft:
    icao24: str
    callsign: str
    lat: float
    lng: float
    alt_m: float
    track_deg: float
    speed_mps: float
    vrate_mps: float
    synth_temp_c: float  # SYNTHETIC
    dist_km: float
    slot: int
    flags: int = FLAG_SYNTH

    @property
    def stale(self) -> bool:
        return bool(self.flags & FLAG_STALE)


@dataclass
class Snapshot:
    seq: int
    frame_counter: int
    k: int
    timestamp_unix: float
    own: Own
    aircraft: List[Aircraft] = field(default_factory=list)
    source: str = "shm"


def _cstr(b: bytes) -> str:
    return b.split(b"\0", 1)[0].decode("ascii", "replace")


def parse_block(buf: bytes, seq: int) -> Optional[Snapshot]:
    vals = _HDR.unpack_from(buf, 0)
    magic, _ver, _seq, count, _cap, _rs, k, own_src = vals[:8]
    if magic != MAGIC:
        return None
    ts, lat, lng, alt, hdg, spd = vals[8:14]
    temp, roll, pitch, batt = vals[14:18]
    frame = vals[18]
    own = Own(lat, lng, alt, hdg, spd, own_src, temp, roll, pitch, batt)
    out = []
    for i in range(min(count, CAPACITY)):
        r = _REC.unpack_from(buf, HEADER_SIZE + i * RECORD_SIZE)
        out.append(Aircraft(_cstr(r[0]), _cstr(r[1]), r[2], r[3], r[4], r[5], r[6], r[7],
                            round(r[8], 4), r[9], r[10], r[11]))
    return Snapshot(seq, frame, k, ts, own, out)


class SharedMemoryReader:
    """Opens the named mapping. read() returns None when the C# app has not created/stamped it yet."""

    def __init__(self, name: str = DEFAULT_NAME, max_retries: int = 200):
        self.name = name
        self.max_retries = max_retries
        # If the mapping does not exist yet Windows creates a zero-filled one (magic 0 → "not ready");
        # the C# writer later opens the same mapping with CreateOrOpen.
        self._mm = mmap.mmap(-1, TOTAL_SIZE, tagname=name, access=mmap.ACCESS_WRITE)

    def _seq(self) -> int:
        return struct.unpack_from("<I", self._mm, 8)[0]

    def read(self) -> Optional[Snapshot]:
        for _ in range(self.max_retries):
            s1 = self._seq()
            if s1 & 1:
                continue
            buf = self._mm[:TOTAL_SIZE]  # one copy
            s2 = self._seq()
            if s1 != s2:
                continue
            return parse_block(buf, s1)
        return None

    def close(self) -> None:
        self._mm.close()


class SharedMemoryWriter:
    """Python writer with the same seqlock protocol (used by tests and the synthetic benchmark source)."""

    def __init__(self, name: str = DEFAULT_NAME):
        self._mm = mmap.mmap(-1, TOTAL_SIZE, tagname=name, access=mmap.ACCESS_WRITE)
        struct.pack_into("<I", self._mm, 4, 1)
        struct.pack_into("<II", self._mm, 16, CAPACITY, RECORD_SIZE)
        struct.pack_into("<I", self._mm, 0, MAGIC)
        self._frame = 0

    def begin(self) -> None:
        s = struct.unpack_from("<I", self._mm, 8)[0]
        if s & 1:
            s += 1
        struct.pack_into("<I", self._mm, 8, s + 1)

    def end(self) -> None:
        s = struct.unpack_from("<I", self._mm, 8)[0]
        struct.pack_into("<I", self._mm, 8, s + 1)

    def payload(self, own: Own, aircraft: List[Aircraft], k: int, ts: float) -> None:
        n = min(len(aircraft), CAPACITY)
        self._frame += 1
        struct.pack_into("<I", self._mm, 12, n)
        struct.pack_into("<II", self._mm, 24, k, own.source)
        struct.pack_into("<dddddd ffff I", self._mm, 32, ts, own.lat, own.lng, own.alt_m, own.heading_deg,
                         own.speed_mps, own.temp_c, own.roll_deg, own.pitch_deg, own.battery_v, self._frame)
        for i, a in enumerate(aircraft[:n]):
            _REC.pack_into(self._mm, HEADER_SIZE + i * RECORD_SIZE, a.icao24.encode("ascii")[:8],
                           a.callsign.encode("ascii", "replace")[:8], a.lat, a.lng, a.alt_m, a.track_deg,
                           a.speed_mps, a.vrate_mps, a.synth_temp_c, a.dist_km, a.slot, a.flags)

    def write(self, own: Own, aircraft: List[Aircraft], k: int, ts: Optional[float] = None) -> None:
        self.begin()
        try:
            self.payload(own, aircraft, k, time.time() if ts is None else ts)
        finally:
            self.end()

    def close(self) -> None:
        self._mm.close()


def snapshot_from_json(d: dict) -> Snapshot:
    """Convert the GET /aircraft/nearest JSON into the same Snapshot type."""
    o = d.get("own", {})
    nan = float("nan")
    own = Own(o.get("lat", 0.0), o.get("lng", 0.0), o.get("alt_m", 0.0), o.get("heading_deg", 0.0),
              o.get("speed_mps", 0.0), 1 if o.get("source") == "SITL" else 0,
              o.get("baro_temp_c") if o.get("baro_temp_c") is not None else nan,
              o.get("roll_deg", 0.0), o.get("pitch_deg", 0.0),
              o.get("battery_v") if o.get("battery_v") is not None else nan)
    ac = [Aircraft(a["icao24"], a.get("callsign", ""), a["lat"], a["lng"], a.get("alt_m", 0.0),
                   a.get("track_deg", 0.0), a.get("speed_mps", 0.0), a.get("vertical_rate_mps", 0.0),
                   a.get("synth_temp_c", 0.0), a.get("dist_km", 0.0), a.get("slot", i),
                   FLAG_SYNTH | (FLAG_STALE if a.get("stale") else 0))
          for i, a in enumerate(d.get("aircraft", []))]
    return Snapshot(0, 0, d.get("k", len(ac)), d.get("timestamp_unix", 0.0), own, ac, source="http")


class NearestSource:
    """Shared memory first; falls back to GET http://127.0.0.1:18080/aircraft/nearest."""

    def __init__(self, name: str = DEFAULT_NAME, url: str = "http://127.0.0.1:18080/aircraft/nearest",
                 http_timeout: float = 0.3, stale_after_s: float = 3.0):
        self.url = url
        self.http_timeout = http_timeout
        self.stale_after_s = stale_after_s
        self.shm: Optional[SharedMemoryReader] = None
        try:
            self.shm = SharedMemoryReader(name)
        except (OSError, ValueError, TypeError):
            self.shm = None
        self.last_source = "none"

    def read(self) -> Optional[Snapshot]:
        if self.shm is not None:
            s = self.shm.read()
            if s is not None and (time.time() - s.timestamp_unix) < self.stale_after_s:
                self.last_source = "shm"
                return s
        try:
            with urllib.request.urlopen(self.url, timeout=self.http_timeout) as r:
                if r.status == 200:
                    self.last_source = "http"
                    return snapshot_from_json(json.loads(r.read().decode("utf-8")))
        except (OSError, ValueError):
            pass
        self.last_source = "none"
        return None


def is_nan(x: float) -> bool:
    return isinstance(x, float) and math.isnan(x)
