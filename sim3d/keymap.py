"""Webots 3D view keyboard -> app hotkeys (POST 127.0.0.1:18080/command {"text": "key:<name>"}).

Same keys as the WinForms app (Form/MapView.Compact.cs): the 3D view is the main screen, so the operator does not
have to click the minimap first.
  Space  take-off / land toggle     A  AUTO(RL) <-> MANUAL     H  hold     R  RTL
  M      minimap small <-> large    C  chat panel
Webots reports a held key on every step, so only key-down edges are sent (holding Space must not ping-pong).
"""
from __future__ import annotations

import json
import threading
import urllib.request
from typing import Callable, Iterable, List, Optional, Set

KEYMAP = {
    ord(" "): "space",
    ord("A"): "auto",
    ord("H"): "hold",
    ord("R"): "rtl",
    ord("M"): "expand",
    ord("C"): "chat",
}

COMMAND_URL = "http://127.0.0.1:18080/command"


class KeyEdges:
    """Turns the set of keys held this step into the hotkey names that were just pressed."""

    def __init__(self) -> None:
        self._held: Set[int] = set()

    def update(self, pressed: Iterable[int]) -> List[str]:
        # Webots adds modifier bits (SHIFT/CONTROL/ALT) above 0xFFFF: keys with Ctrl/Alt are Webots shortcuts
        now = set()
        for k in pressed:
            if k < 0 or (k & ~0xFFFF & ~0x10000):   # ignore Ctrl/Alt combos, keep Shift (0x10000)
                continue
            now.add(k & 0xFFFF)
        fired = [KEYMAP[k] for k in sorted(now - self._held) if k in KEYMAP]
        self._held = now
        return fired


def read_keys(keyboard) -> List[int]:
    """All keys Webots reports this step (getKey() until -1)."""
    keys = []
    k = keyboard.getKey()
    while k != -1 and len(keys) < 16:
        keys.append(k)
        k = keyboard.getKey()
    return keys


def post_hotkey(name: str, url: str = COMMAND_URL, timeout: float = 90.0,
                on_reply: Optional[Callable[[str, str], None]] = None) -> threading.Thread:
    """Fire-and-forget (take-off can take ~30-60 s while ArduPilot arms); never blocks the render loop."""

    def run() -> None:
        body = json.dumps({"text": f"key:{name}"}).encode("utf-8")
        req = urllib.request.Request(url, data=body, method="POST", headers={"Content-Type": "application/json"})
        try:
            with urllib.request.urlopen(req, timeout=timeout) as r:
                reply = json.loads(r.read().decode("utf-8")).get("reply", "")
        except Exception as e:  # app not running / bridge busy: show it in the Webots console only
            reply = f"bridge error: {e}"
        if on_reply:
            on_reply(name, reply)

    t = threading.Thread(target=run, name=f"hotkey-{name}", daemon=True)
    t.start()
    return t
