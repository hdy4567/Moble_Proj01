"""Webots 3D view keys -> POST /command "keys:<held>" / "key:<one-shot>" (sim3d/keymap.py)."""
import json
import threading
import time
from http.server import BaseHTTPRequestHandler, HTTPServer

from sim3d import keymap

SHIFT, CONTROL, ALT = 0x10000, 0x20000, 0x40000
SPACE, X = ord(" "), ord("X")


def test_one_shot_keys_fire_on_key_down_edge_only():
    e = keymap.KeyEdges()
    assert e.update([ord("A")])[0] == ["auto"]
    assert e.update([ord("A")])[0] == []          # held: Webots repeats it every step
    assert e.update([])[0] == []
    assert e.update([ord("A")])[0] == ["auto"]
    assert sorted(e.update([ord("H"), ord("R"), ord("M"), ord("C")])[0]) == ["chat", "expand", "hold", "rtl"]


def test_space_is_held_stick_not_one_shot():
    e = keymap.KeyEdges()
    assert e.update([SPACE]) == ([], "up")
    assert e.update([SPACE]) == ([], "up")         # still held -> still climbing
    assert e.update([SPACE, keymap.KEY_UP, keymap.KEY_LEFT]) == ([], "up,fwd,left")
    assert e.update([X, keymap.KEY_RIGHT]) == ([], "down,right")
    assert e.update([]) == ([], "")                # release = stop


def test_down_arrow_is_local_look_down_not_back():
    # owner order 2026-12-09: Down tilts the cameras down; it is never sent to the app (no back key)
    e = keymap.KeyEdges()
    assert e.update([keymap.KEY_DOWN]) == ([], "")
    assert e.look_down is True
    assert e.update([keymap.KEY_DOWN, keymap.KEY_UP]) == ([], "fwd")
    assert e.look_down is True
    assert e.update([]) == ([], "")
    assert e.look_down is False


def test_ctrl_enter_is_held_descend():
    e = keymap.KeyEdges()
    for enter in (4, 5, 13):                        # Return / keypad Enter / CR
        assert e.update([CONTROL | enter]) == ([], "down")
        assert e.update([CONTROL | SHIFT | enter]) == ([], "down")
    assert e.update([4]) == ([], "")                # plain Enter: nothing
    assert e.update([CONTROL | ALT | 4]) == ([], "")
    assert e.update([CONTROL | 4, SPACE]) == ([], "up,down")


def test_ctrl_alt_combos_are_webots_shortcuts_shift_is_ok():
    e = keymap.KeyEdges()
    assert e.update([CONTROL | ord("R")]) == ([], "")   # Ctrl+R = Webots reset, must not send RTL
    assert e.update([ALT | SPACE]) == ([], "")
    assert e.update([CONTROL | keymap.KEY_DOWN]) == ([], "")
    assert e.look_down is False
    assert e.update([SHIFT | ord("A")]) == (["auto"], "")
    assert e.update([-1]) == ([], "")


def test_read_keys_drains_until_minus_one():
    class Kb:
        def __init__(self, keys):
            self.keys = list(keys) + [-1]

        def getKey(self):
            return self.keys.pop(0)

    assert keymap.read_keys(Kb([32, 65])) == [32, 65]
    assert keymap.read_keys(Kb([])) == []


def test_held_http_sender_order_keepalive_and_release():
    posted = []
    s = keymap.HeldKeysHttpSender(keepalive=0.05, post=posted.append)
    s.set("up")
    time.sleep(0.2)                     # held -> re-sent as keepalive
    s.set("")                           # release -> sent once, then quiet
    time.sleep(0.2)
    n = len(posted)
    time.sleep(0.2)
    s.stop()
    assert posted[0] == "keys:up"
    assert posted.count("keys:up") >= 3
    assert posted[-1] == "keys:"         # the release is the last thing sent (single ordered sender)
    assert len(posted) == n              # nothing more while nothing is held


def test_post_hotkey_sends_key_command_json():
    got = {}

    class H(BaseHTTPRequestHandler):
        def do_POST(self):
            n = int(self.headers["Content-Length"])
            got["path"] = self.path
            got["body"] = json.loads(self.rfile.read(n).decode("utf-8"))
            out = json.dumps({"ok": True, "reply": "MANUAL (0)"}).encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Length", str(len(out)))
            self.end_headers()
            self.wfile.write(out)

        def log_message(self, *a):
            pass

    srv = HTTPServer(("127.0.0.1", 0), H)
    threading.Thread(target=srv.handle_request, daemon=True).start()
    replies = []
    t = keymap.post_hotkey("auto", url=f"http://127.0.0.1:{srv.server_port}/command", timeout=5,
                           on_reply=lambda n, r: replies.append((n, r)))
    t.join(5)
    srv.server_close()
    assert got == {"path": "/command", "body": {"text": "key:auto"}}
    assert replies == [("auto", "MANUAL (0)")]


def test_post_hotkey_bridge_down_does_not_raise():
    replies = []
    t = keymap.post_hotkey("hold", url="http://127.0.0.1:9/command", timeout=1,
                           on_reply=lambda n, r: replies.append(r))
    t.join(5)
    assert replies and replies[0].startswith("bridge error")
