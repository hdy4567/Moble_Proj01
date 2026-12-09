"""Webots -> app held keys over shared memory + event (sim3d/webots_input_shm.py, C# WebotsInputSharedMemory)."""
import struct
import sys
import uuid

import pytest

from sim3d import keymap
from sim3d import webots_input_shm as wi

win_only = pytest.mark.skipif(sys.platform != "win32", reason="named mapping + kernel32 event are Windows only")


def _names():
    tag = uuid.uuid4().hex[:8]
    return f"Moble_Test_WebotsIn_{tag}", f"Moble_Test_WebotsIn_{tag}_evt"


def test_flags_match_csharp_manual_keys():
    # C# ManualKeys: Up 1, Down 2, Forward 4, Back 8, YawLeft 16, YawRight 32
    assert wi.flags_from_csv("up") == 1
    assert wi.flags_from_csv("up,fwd,left") == 1 | 4 | 16
    assert wi.flags_from_csv("down,back,right") == 2 | 8 | 32
    assert wi.flags_from_csv("") == 0
    assert wi.flags_from_csv("up,bogus") == 1


@win_only
def test_write_layout_and_seqlock():
    name, evt = _names()
    w = wi.WebotsInputWriter(name, evt)
    try:
        w.write(5, ts=1234.5)
        import mmap
        mm = mmap.mmap(-1, wi.TOTAL_SIZE, tagname=name, access=mmap.ACCESS_WRITE)
        magic, ver, seq, keys = struct.unpack_from("<IIII", mm, 0)
        ts, counter, pid = struct.unpack_from("<dII", mm, 16)
        mm.close()
        assert (magic, ver, keys, ts, counter) == (wi.MAGIC, 1, 5, 1234.5, 1)
        assert seq % 2 == 0 and seq > 0           # even = finished write
        w.write(0, ts=1235.0)
        r = wi.read_block(name)
        assert (r.held_keys, r.timestamp_unix, r.write_counter) == (0, 1235.0, 2)
        assert r.seq == seq + 2
    finally:
        w.close()


@win_only
def test_write_sets_the_named_event():
    import ctypes
    k32 = ctypes.WinDLL("kernel32")
    k32.CreateEventW.restype = ctypes.c_void_p
    k32.WaitForSingleObject.argtypes = [ctypes.c_void_p, ctypes.c_uint32]
    k32.CloseHandle.argtypes = [ctypes.c_void_p]
    name, evt = _names()
    h = k32.CreateEventW(None, False, False, evt)   # the reader's handle (C# EventWaitHandle opens the same)
    w = wi.WebotsInputWriter(name, evt)
    try:
        assert k32.WaitForSingleObject(h, 0) == 0x102  # WAIT_TIMEOUT: nothing written yet
        w.write(1)
        assert k32.WaitForSingleObject(h, 100) == 0    # WAIT_OBJECT_0: woken by the write
        assert k32.WaitForSingleObject(h, 0) == 0x102  # auto-reset: one write wakes once
    finally:
        w.close()
        k32.CloseHandle(h)


class _FakeWriter:
    def __init__(self):
        self.writes = []
        self.closed = False

    def write(self, keys, ts=None):
        self.writes.append(keys)

    def close(self):
        self.closed = True


def test_publisher_writes_on_change_keepalive_and_release():
    t = [0.0]
    fw = _FakeWriter()
    p = wi.HeldKeysShmPublisher(writer=fw, keepalive=0.3, clock=lambda: t[0])
    p.set("up")
    assert fw.writes == [1]                 # change -> written at once, no thread hop
    p.set("up")
    p.tick()
    assert fw.writes == [1]                 # same set within keepalive -> nothing
    t[0] = 0.31
    p.tick()
    assert fw.writes == [1, 1]              # keepalive while held
    p.set("up,fwd")
    assert fw.writes == [1, 1, 5]
    p.set("")
    t[0] = 5.0
    p.tick()
    assert fw.writes == [1, 1, 5, 0]        # release written once, quiet while nothing is held
    p.set("left")
    p.stop()
    assert fw.writes[-1] == 0 and fw.closed  # stop leaves "nothing held" behind


def test_factory_falls_back_to_http_without_shm(monkeypatch):
    monkeypatch.setattr(wi, "open_publisher", lambda: None)
    pub = keymap.held_keys_publisher()
    try:
        assert pub.transport == "http"
    finally:
        pub.stop()


@win_only
def test_factory_prefers_shm_on_windows():
    pub = keymap.held_keys_publisher()
    try:
        assert pub.transport == "shm"
    finally:
        pub.stop()
