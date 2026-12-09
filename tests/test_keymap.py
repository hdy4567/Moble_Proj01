"""Webots 3D view hotkeys -> POST /command "key:<name>" (sim3d/keymap.py)."""
import json
import threading
from http.server import BaseHTTPRequestHandler, HTTPServer

from sim3d import keymap

SHIFT, CONTROL, ALT = 0x10000, 0x20000, 0x40000


def test_only_key_down_edges_fire():
    e = keymap.KeyEdges()
    assert e.update([32]) == ["space"]
    assert e.update([32]) == []          # held: Webots repeats it every step
    assert e.update([32]) == []
    assert e.update([]) == []             # released
    assert e.update([32]) == ["space"]   # pressed again


def test_mapping_and_unknown_keys():
    e = keymap.KeyEdges()
    assert e.update([ord("A"), ord("Z")]) == ["auto"]
    assert e.update([]) == []
    assert sorted(e.update([ord("H"), ord("R"), ord("M"), ord("C")])) == ["chat", "expand", "hold", "rtl"]


def test_ctrl_alt_combos_are_webots_shortcuts_shift_is_ok():
    e = keymap.KeyEdges()
    assert e.update([CONTROL | ord("R")]) == []   # Ctrl+R = Webots reset, must not send RTL
    assert e.update([ALT | ord("A")]) == []
    assert e.update([SHIFT | ord("A")]) == ["auto"]
    assert e.update([-1]) == []


def test_read_keys_drains_until_minus_one():
    class Kb:
        def __init__(self, keys):
            self.keys = list(keys) + [-1]

        def getKey(self):
            return self.keys.pop(0)

    assert keymap.read_keys(Kb([32, 65])) == [32, 65]
    assert keymap.read_keys(Kb([])) == []


def test_post_hotkey_sends_key_command_json():
    got = {}

    class H(BaseHTTPRequestHandler):
        def do_POST(self):
            n = int(self.headers["Content-Length"])
            got["path"] = self.path
            got["body"] = json.loads(self.rfile.read(n).decode("utf-8"))
            out = json.dumps({"ok": True, "reply": "이륙 명령 수락"}).encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Length", str(len(out)))
            self.end_headers()
            self.wfile.write(out)

        def log_message(self, *a):
            pass

    srv = HTTPServer(("127.0.0.1", 0), H)
    threading.Thread(target=srv.handle_request, daemon=True).start()
    replies = []
    t = keymap.post_hotkey("space", url=f"http://127.0.0.1:{srv.server_port}/command", timeout=5,
                           on_reply=lambda n, r: replies.append((n, r)))
    t.join(5)
    srv.server_close()
    assert got == {"path": "/command", "body": {"text": "key:space"}}
    assert replies == [("space", "이륙 명령 수락")]


def test_post_hotkey_bridge_down_does_not_raise():
    replies = []
    t = keymap.post_hotkey("hold", url="http://127.0.0.1:9/command", timeout=1,
                           on_reply=lambda n, r: replies.append(r))
    t.join(5)
    assert replies and replies[0].startswith("bridge error")
