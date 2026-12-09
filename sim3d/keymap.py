"""Webots 3D view keyboard -> app.

Same keys as the WinForms app (Form/MapView.Compact.cs); the 3D view is the main screen, so the operator does not
have to click the minimap first.

Manual stick (MANUAL mode, keys HELD = move, release = stop and hold):
  Space up (on the ground: arm + lift off)   X or Ctrl+Enter down (near the ground: land)   Up forward   Left/Right yaw
  (owner order 2026-12-09: Down no longer flies backward; there is no back key.)
Local view key (HELD, never sent to the app): Down = look down. The 3D chase camera and the thermal camera tilt down
  together while it is held and come back to level on release (KeyEdges.look_down, nearest_supervisor.py).
  Default: shared memory Moble_Proj01_WebotsIn + event (sim3d/webots_input_shm.py). Fallback: POST /command
  {"text": "keys:up,fwd"} (HeldKeysHttpSender). Either way the held set is sent when it changes and re-sent every
  KEEPALIVE_S while not empty; the app drops it after 0.8 s, so a lost "release" can never leave the drone flying.
One-shot keys (key-down edge only) -> {"text": "key:<name>"}:
  A auto<->manual   H hold   R RTL   M minimap small<->large   C chat
Ctrl/Alt combinations are Webots shortcuts (Ctrl+R = reset) and are ignored, except Ctrl+Enter (descend).
"""
from __future__ import annotations

import json
import threading
import urllib.request
from collections import deque
from typing import Callable, Iterable, List, Optional, Set, Tuple

# Webots Keyboard codes: arrows are LEFT 314, UP 315, RIGHT 316, DOWN 317
KEY_LEFT, KEY_UP, KEY_RIGHT, KEY_DOWN = 314, 315, 316, 317
SHIFT, CONTROL, ALT = 0x10000, 0x20000, 0x40000
# Enter: Webots passes Qt key codes masked to 16 bits (Key_Return 0x01000004 -> 4, keypad Key_Enter -> 5); accept the
# ASCII CR/LF too in case a Webots build maps it that way.
ENTER_CODES = frozenset({4, 5, 10, 13})
KEY_CTRL_ENTER = CONTROL | 13  # canonical code _clean() emits for Ctrl+Enter (any Enter variant)

KEYMAP = {  # one-shot
    ord("A"): "auto",
    ord("H"): "hold",
    ord("R"): "rtl",
    ord("M"): "expand",
    ord("C"): "chat",
    ord("T"): "thermal",  # local: thermal window on/off (handled by the supervisor, not sent to the app)
}

MANUAL_KEYS = {  # held
    ord(" "): "up",
    ord("X"): "down",
    KEY_CTRL_ENTER: "down",
    KEY_UP: "fwd",
    KEY_LEFT: "left",
    KEY_RIGHT: "right",
}
MANUAL_ORDER = ["up", "down", "fwd", "back", "left", "right"]  # "back" kept for the wire format, no key sends it
KEY_LOOK_DOWN = KEY_DOWN  # held, local to the 3D view

COMMAND_URL = "http://127.0.0.1:18080/command"
KEEPALIVE_S = 0.3


def _clean(pressed: Iterable[int]) -> Set[int]:
    # Webots adds modifier bits (SHIFT 0x10000, CONTROL 0x20000, ALT 0x40000): drop Ctrl/Alt combos, keep Shift.
    # The one Ctrl combo we use is Ctrl+Enter (descend) -> KEY_CTRL_ENTER.
    now = set()
    for k in pressed:
        if k < 0:
            continue
        mods = k & ~0xFFFF & ~SHIFT
        if mods == CONTROL and (k & 0xFFFF) in ENTER_CODES:
            now.add(KEY_CTRL_ENTER)
            continue
        if mods:
            continue
        now.add(k & 0xFFFF)
    return now


class KeyEdges:
    """Set of keys held this step -> one-shot hotkey names just pressed, and the manual stick set held now.
    look_down: the local "look down" key (Down) is held this step (camera tilt, not sent to the app)."""

    def __init__(self) -> None:
        self._held: Set[int] = set()
        self.look_down = False

    def update(self, pressed: Iterable[int]) -> Tuple[List[str], str]:
        now = _clean(pressed)
        fired = [KEYMAP[k] for k in sorted(now - self._held) if k in KEYMAP]
        self._held = now
        self.look_down = KEY_LOOK_DOWN in now
        held = {MANUAL_KEYS[k] for k in now if k in MANUAL_KEYS}
        return fired, ",".join(n for n in MANUAL_ORDER if n in held)


def read_keys(keyboard) -> List[int]:
    """All keys Webots reports this step (getKey() until -1)."""
    keys = []
    k = keyboard.getKey()
    while k != -1 and len(keys) < 16:
        keys.append(k)
        k = keyboard.getKey()
    return keys


def _post(text: str, url: str, timeout: float) -> str:
    body = json.dumps({"text": text}).encode("utf-8")
    req = urllib.request.Request(url, data=body, method="POST", headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=timeout) as r:
        return json.loads(r.read().decode("utf-8")).get("reply", "")


def post_hotkey(name: str, url: str = COMMAND_URL, timeout: float = 90.0,
                on_reply: Optional[Callable[[str, str], None]] = None) -> threading.Thread:
    """One-shot key, fire-and-forget; never blocks the render loop."""

    def run() -> None:
        try:
            reply = _post(f"key:{name}", url, timeout)
        except Exception as e:  # app not running / bridge busy: show it in the Webots console only
            reply = f"bridge error: {e}"
        if on_reply:
            on_reply(name, reply)

    t = threading.Thread(target=run, name=f"hotkey-{name}", daemon=True)
    t.start()
    return t


class HeldKeysHttpSender:
    """HTTP fallback (no shared memory): one background thread posts the latest held set, at once on a change, then
    every KEEPALIVE_S while not empty. A single sender keeps the order (a stale "held" can never arrive after the
    "release"). The default path is sim3d.webots_input_shm.HeldKeysShmPublisher (see held_keys_publisher())."""

    transport = "http"

    def __init__(self, url: str = COMMAND_URL, keepalive: float = KEEPALIVE_S, timeout: float = 2.0,
                 post: Optional[Callable[[str], None]] = None) -> None:
        self._url, self._keepalive, self._timeout = url, keepalive, timeout
        self._post = post or (lambda text: _post(text, self._url, self._timeout))
        self._cv = threading.Condition()
        self._state = ""
        self._dirty = False
        self._stop = False
        self.sent: deque = deque(maxlen=100)  # last states actually posted (tests / debugging)
        self._thread = threading.Thread(target=self._run, name="held-keys", daemon=True)
        self._thread.start()

    def set(self, csv: str) -> None:
        with self._cv:
            if csv != self._state:
                self._state = csv
                self._dirty = True
                self._cv.notify()

    def tick(self) -> None:
        """Keepalive runs on the sender thread; nothing to do per step."""

    def stop(self) -> None:
        with self._cv:
            self._stop = True
            self._cv.notify()
        self._thread.join(2)

    def _run(self) -> None:
        while True:
            with self._cv:
                if not self._dirty and not self._stop:
                    self._cv.wait(self._keepalive if self._state else None)
                if self._stop:
                    return
                state, changed = self._state, self._dirty
                self._dirty = False
            if changed or state:
                try:
                    self._post(f"keys:{state}")
                    self.sent.append(state)
                except Exception:
                    pass  # app down: the next keepalive retries


def held_keys_publisher(prefer_shm: bool = True):
    """Shared memory + event when available (Windows, app or Webots may start first), else the HTTP sender.
    Both expose set(csv), tick() (call every step) and stop()."""
    if prefer_shm:
        from sim3d import webots_input_shm
        pub = webots_input_shm.open_publisher()
        if pub is not None:
            return pub
    return HeldKeysHttpSender()
