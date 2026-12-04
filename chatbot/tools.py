"""Whitelisted Function Calling tools for the Slow Loop ATC Chatbot.

Strict control boundary:
- Read-only telemetry queries (nearby aircraft, heading/ETA, CPA risk alerts).
- Parameter updates ONLY for (safety_km, mode) within validated guardrails.
- Direct aircraft steering (heading/speed control) is NEVER exposed.
"""

from __future__ import annotations

import math
from dataclasses import dataclass, field
from typing import Any, Callable, Coroutine, Dict, List, Optional

import httpx

from chatbot.config import (
    ALLOWED_MODES,
    BRIDGE_TIMEOUT_SEC,
    MAX_SAFETY_KM,
    MIN_SAFETY_KM,
    RADAR_BRIDGE_URL,
)

WHITELISTED_TOOL_NAMES = frozenset(
    {
        "get_nearby_aircraft",
        "get_flight_heading_and_eta",
        "get_cpa_risk_alerts",
        "set_avoidance_params",
    }
)


@dataclass
class RadarBridgeClient:
    """Async client communicating with the C# Fast Loop telemetry bridge."""

    base_url: str = RADAR_BRIDGE_URL
    safety_km: float = 5.0
    mode: str = "auto"
    _mock_telemetry: Optional[Dict[str, Any]] = field(default=None, repr=False)

    async def fetch_telemetry(self) -> Dict[str, Any]:
        if self._mock_telemetry is not None:
            return self._mock_telemetry
        async with httpx.AsyncClient(timeout=BRIDGE_TIMEOUT_SEC) as client:
            resp = await client.get(f"{self.base_url}/telemetry")
            resp.raise_for_status()
            return resp.json()

    async def push_params(
        self, safety_km: Optional[float], mode: Optional[str]
    ) -> Dict[str, Any]:
        if safety_km is not None:
            self.safety_km = safety_km
        if mode is not None:
            self.mode = mode

        if self._mock_telemetry is not None:
            self._mock_telemetry["SafetyKm"] = self.safety_km
            self._mock_telemetry["Mode"] = self.mode
            return {"ok": True, "safety_km": self.safety_km, "mode": self.mode}

        payload: Dict[str, Any] = {}
        if safety_km is not None:
            payload["safety_km"] = safety_km
        if mode is not None:
            payload["mode"] = mode

        async with httpx.AsyncClient(timeout=BRIDGE_TIMEOUT_SEC) as client:
            resp = await client.post(f"{self.base_url}/params", json=payload)
            resp.raise_for_status()
            return resp.json()


class ToolValidationError(ValueError):
    """Raised when a tool call violates whitelist or parameter range guardrails."""


class ToolDispatcher:
    """Executes only whitelisted tools with strict argument validation."""

    def __init__(self, bridge: RadarBridgeClient) -> None:
        self._bridge = bridge
        self._handlers: Dict[str, Callable[..., Coroutine[Any, Any, Dict[str, Any]]]] = {
            "get_nearby_aircraft": self.get_nearby_aircraft,
            "get_flight_heading_and_eta": self.get_flight_heading_and_eta,
            "get_cpa_risk_alerts": self.get_cpa_risk_alerts,
            "set_avoidance_params": self.set_avoidance_params,
        }

    async def dispatch(self, name: str, args: Dict[str, Any]) -> Dict[str, Any]:
        if name not in WHITELISTED_TOOL_NAMES or name not in self._handlers:
            raise ToolValidationError(f"Tool '{name}' is not in the allowed whitelist.")
        return await self._handlers[name](**args)

    async def get_nearby_aircraft(self, limit: int = 5) -> Dict[str, Any]:
        """Return nearest K aircraft from the Fast Loop R-Tree snapshot."""
        limit = max(1, min(10, int(limit)))
        telemetry = await self._bridge.fetch_telemetry()
        nearby = telemetry.get("NearbyAircraft", [])[:limit]
        return {"count": len(nearby), "aircraft": nearby}

    async def get_flight_heading_and_eta(
        self, callsign: str, target_lat: float, target_lng: float
    ) -> Dict[str, Any]:
        """Compute current heading and estimated time of arrival (minutes) to target point."""
        telemetry = await self._bridge.fetch_telemetry()
        flights: List[Dict[str, Any]] = telemetry.get("NearbyAircraft", [])
        match = next(
            (f for f in flights if str(f.get("Callsign", "")).upper() == callsign.upper()),
            None,
        )
        if match is None:
            return {"found": False, "callsign": callsign}

        lat = float(match.get("Latitude", 0.0))
        lng = float(match.get("Longitude", 0.0))
        spd_mps = max(1.0, float(match.get("Velocity", 200.0)))
        cos_lat = max(0.1, math.cos(math.radians(lat)))
        dy_km = (target_lat - lat) * 111.0
        dx_km = (target_lng - lng) * 111.0 * cos_lat
        dist_km = math.hypot(dx_km, dy_km)
        eta_min = (dist_km * 1000.0 / spd_mps) / 60.0

        return {
            "found": True,
            "callsign": match.get("Callsign"),
            "heading_deg": match.get("TrueTrack"),
            "speed_mps": spd_mps,
            "distance_km": round(dist_km, 2),
            "eta_minutes": round(eta_min, 2),
        }

    async def get_cpa_risk_alerts(self) -> Dict[str, Any]:
        """Return active CPA and Hard Interlock risk alerts."""
        telemetry = await self._bridge.fetch_telemetry()
        alerts = telemetry.get("CpaAlerts", [])
        return {
            "safety_km": telemetry.get("SafetyKm", self._bridge.safety_km),
            "alert_count": len(alerts),
            "alerts": alerts,
        }

    async def set_avoidance_params(
        self,
        safety_km: Optional[float] = None,
        mode: Optional[str] = None,
    ) -> Dict[str, Any]:
        """Validate and update avoidance parameters (1.0 <= safety_km <= 50.0)."""
        if safety_km is None and mode is None:
            raise ToolValidationError("At least one of safety_km or mode must be provided.")

        if safety_km is not None:
            val = float(safety_km)
            if not (MIN_SAFETY_KM <= val <= MAX_SAFETY_KM):
                raise ToolValidationError(
                    f"safety_km={val} out of allowed range [{MIN_SAFETY_KM}, {MAX_SAFETY_KM}]."
                )
            safety_km = val

        if mode is not None:
            norm_mode = str(mode).lower()
            if norm_mode not in ALLOWED_MODES:
                raise ToolValidationError(
                    f"mode='{mode}' not in allowed modes {sorted(ALLOWED_MODES)}."
                )
            mode = norm_mode

        return await self._bridge.push_params(safety_km=safety_km, mode=mode)
