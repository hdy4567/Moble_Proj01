"""Webots -> app shared memory: the manual stick keys held in the 3D view (Services/WebotsInputSharedMemory.cs).

Replaces POST /command "keys:..." (one TCP connection + JSON per change). Latest value wins, so no queue and no
ordering problem: a change is written at once, the same set is re-written every KEEPALIVE_S while held (the app
drops keys older than 0.8 s, so a crashed Webots can never leave the drone flying).

Layout (little endian, 64 B) - keep in sync with the C# side:
   0 u32 magic 'MBWI' (0x4957424D)   4 u32 version (1)   8 u32 seq (seqlock, odd = writing)
  12 u32 held_keys (1 up, 2 down, 4 fwd, 8 back, 16 yaw left, 32 yaw right = C# ManualKeys)
  16 f64 timestamp_unix   24 u32 write_counter   28 u32 writer_pid   32..63 reserved

After each write the named auto-reset event SIGNAL_NAME is set: the app's watcher thread wakes at once
(Services/SharedMemoryWatcher.cs) and only falls back to its 50 ms poll if the event is missed.
Windows only (named mapping + kernel32 event); elsewhere open() returns None and the caller uses HTTP.
"""
from __future__ import annotations

import mmap
import os
import struct
import sys
import time
from dataclasses import dataclass
from typing import Optional

DEFAULT_NAME = "Moble_Proj01_WebotsIn"
SIGNAL_NAME = "Moble_Proj01_WebotsIn_Changed"
MAGIC = 0x4957424D
VERSION = 1
TOTAL_SIZE = 64
KEEPALIVE_S = 0.3

KEY_FLAGS = {"up": 1, "down": 2, "fwd": 4, "back": 8, "left": 16, "right": 32}

_BODY = struct.Struct("<I d I I")  # held_keys, timestamp, counter, pid  (offset 12)


def flags_from_csv(csv: str) -> int:
    """"up,fwd" -> 5. Unknown names are ignored (same rule as ArduPilotCommander.ParseManualKeys)."""
    f = 0
    for part in (csv or "").split(","):
        f |= KEY_FLAGS.get(part.strip().lower(), 0)
    return f


class _Event:
    """Named auto-reset event via kernel32 (create or open, same object the C# EventWaitHandle opens)."""

    def __init__(self, name: str) -> None:
        import ctypes
        from ctypes import wintypes
        k32 = ctypes.WinDLL("kernel32", use_last_error=True)
        k32.CreateEventW.restype = wintypes.HANDLE
        k32.CreateEventW.argtypes = [ctypes.c_void_p, wintypes.BOOL, wintypes.BOOL, wintypes.LPCWSTR]
        k32.SetEvent.argtypes = [wintypes.HANDLE]
        k32.CloseHandle.argtypes = [wintypes.HANDLE]
        self._k32 = k32
        self._h = k32.CreateEventW(None, False, False, name)
        if not self._h:
            raise OSError(ctypes.get_last_error(), f"CreateEventW({name}) failed")

    def set(self) -> None:
        self._k32.SetEvent(self._h)

    def close(self) -> None:
        if self._h:
            self._k32.CloseHandle(self._h)
            self._h = None


@dataclass
class WebotsInput:
    seq: int
    held_keys: int
    timestamp_unix: float
    write_counter: int
    writer_pid: int


class WebotsInputWriter:
    """Seqlock writer + event signal. The only writer of the block (the Webots supervisor)."""

    def __init__(self, name: str = DEFAULT_NAME, signal_name: Optional[str] = SIGNAL_NAME) -> None:
        self._mm = mmap.mmap(-1, TOTAL_SIZE, tagname=name, access=mmap.ACCESS_WRITE)
        self._event = _Event(signal_name) if signal_name else None
        self._counter = 0
        self._pid = os.getpid()

    def write(self, held_keys: int, ts: Optional[float] = None) -> None:
        s = struct.unpack_from("<I", self._mm, 8)[0]
        if s & 1:
            s += 1  # recover from a crashed writer
        struct.pack_into("<I", self._mm, 8, s + 1)
        self._counter = (self._counter + 1) & 0xFFFFFFFF
        struct.pack_into("<I", self._mm, 4, VERSION)
        _BODY.pack_into(self._mm, 12, held_keys, time.time() if ts is None else ts, self._counter, self._pid)
        struct.pack_into("<I", self._mm, 0, MAGIC)
        struct.pack_into("<I", self._mm, 8, s + 2)
        if self._event is not None:
            self._event.set()

    def close(self) -> None:
        if self._event is not None:
            self._event.close()
        self._mm.close()


def read_block(name: str = DEFAULT_NAME, max_retries: int = 100) -> Optional[WebotsInput]:
    """Seqlock read (tests / tools; the app is the real reader)."""
    mm = mmap.mmap(-1, TOTAL_SIZE, tagname=name, access=mmap.ACCESS_WRITE)
    try:
        for _ in range(max_retries):
            s1 = struct.unpack_from("<I", mm, 8)[0]
            if s1 & 1:
                continue
            buf = mm[:TOTAL_SIZE]
            if struct.unpack_from("<I", mm, 8)[0] != s1:
                continue
            if struct.unpack_from("<I", buf, 0)[0] != MAGIC:
                return None
            keys, ts, counter, pid = _BODY.unpack_from(buf, 12)
            return WebotsInput(s1, keys, ts, counter, pid)
        return None
    finally:
        mm.close()


class HeldKeysShmPublisher:
    """Held stick set -> shared memory. A change is written at once from the caller's thread (microseconds, no
    thread hop); tick() re-writes the same set every keepalive while it is not empty. Latest value wins."""

    transport = "shm"

    def __init__(self, writer: Optional[WebotsInputWriter] = None, keepalive: float = KEEPALIVE_S,
                 clock=time.monotonic) -> None:
        self._w = writer or WebotsInputWriter()
        self._keepalive = keepalive
        self._clock = clock
        self._state = ""
        self._last_write = float("-inf")
        self.writes = 0

    def _write(self) -> None:
        self._w.write(flags_from_csv(self._state))
        self._last_write = self._clock()
        self.writes += 1

    def set(self, csv: str) -> None:
        if csv != self._state:
            self._state = csv
            self._write()

    def tick(self) -> None:
        if self._state and self._clock() - self._last_write >= self._keepalive:
            self._write()

    def stop(self) -> None:
        if self._state:
            self._state = ""
            self._write()  # leave "nothing held" behind
        self._w.close()


def open_publisher() -> Optional[HeldKeysShmPublisher]:
    """Shared memory publisher, or None when not on Windows / the mapping cannot be opened."""
    if sys.platform != "win32":
        return None
    try:
        return HeldKeysShmPublisher()
    except (OSError, ValueError, TypeError):
        return None
