"""Pytest gate for Slow Loop ATC Chatbot: schemas, tools, RAG, and failure handling."""

from __future__ import annotations

import asyncio
import json
from types import SimpleNamespace
from typing import Any, Dict, List

import pytest
from fastapi.testclient import TestClient
from pydantic import ValidationError

from chatbot import app as app_module
from chatbot.agent import AtcChatbotAgent
from chatbot.config import EMBEDDING_DIM, MAX_TOOL_ITERATIONS
from chatbot.rag import ManualRagStore
from chatbot.schemas import ControllerResponse
from chatbot.tools import RadarBridgeClient, ToolDispatcher, ToolValidationError


def test_controller_response_schema_validation() -> None:
    valid = ControllerResponse(
        summary="주변 항공기 2대 감시 중입니다.",
        risk_level="ADVISORY",
        recommended_action="안전 이격거리 5.0km 유지 권고",
        tools_used=["get_nearby_aircraft"],
        manual_references=["Minimum Horizontal Separation Standard"],
    )
    assert valid.risk_level == "ADVISORY"

    with pytest.raises(ValidationError):
        ControllerResponse(
            summary="invalid risk",
            risk_level="EXTREME_DANGER",  # type: ignore[arg-type]
            recommended_action="none",
        )


@pytest.mark.asyncio
async def test_tool_whitelist_and_range_guardrails() -> None:
    bridge = RadarBridgeClient(
        _mock_telemetry={
            "SafetyKm": 5.0,
            "Mode": "auto",
            "NearbyAircraft": [
                {"Callsign": "KAL123", "Latitude": 37.6, "Longitude": 127.0, "TrueTrack": 90.0, "Velocity": 200.0}
            ],
            "CpaAlerts": [],
        }
    )
    dispatcher = ToolDispatcher(bridge)

    # Disallowed steering tool must be rejected
    with pytest.raises(ToolValidationError):
        await dispatcher.dispatch("set_aircraft_heading", {"heading_deg": 180.0})

    # Out-of-range safety_km must be rejected
    with pytest.raises(ToolValidationError):
        await dispatcher.dispatch("set_avoidance_params", {"safety_km": 0.5})
    with pytest.raises(ToolValidationError):
        await dispatcher.dispatch("set_avoidance_params", {"safety_km": 55.0})

    # Invalid mode must be rejected
    with pytest.raises(ToolValidationError):
        await dispatcher.dispatch("set_avoidance_params", {"mode": "direct_llm_pilot"})

    # Valid update succeeds
    res = await dispatcher.dispatch("set_avoidance_params", {"safety_km": 12.5, "mode": "rl_assisted"})
    assert res["ok"] is True
    assert bridge.safety_km == 12.5
    assert bridge.mode == "rl_assisted"


def test_rag_similarity_threshold_filtering(tmp_path) -> None:
    store = ManualRagStore(db_path=tmp_path / "test_manuals.db", embedding_dim=EMBEDDING_DIM)

    vec_a = [0.0] * EMBEDDING_DIM
    vec_a[0] = 1.0
    vec_b = [0.0] * EMBEDDING_DIM
    vec_b[1] = 1.0

    store.upsert_preembedded_chunk("DOC-A", "Separation Rule", "Maintain 5km separation.", vec_a)
    store.upsert_preembedded_chunk("DOC-B", "Unrelated Weather", "Sunny skies.", vec_b)

    # Query aligned with DOC-A -> DOC-A passes threshold, DOC-B (sim=0.0) is filtered out
    hits = store.search_by_embedding(vec_a, top_k=2, min_similarity=0.5)
    assert len(hits) == 1
    assert hits[0][0].doc_id == "DOC-A"
    assert hits[0][0].similarity >= 0.99


@pytest.mark.asyncio
async def test_agent_max_tool_loop_and_structured_output(tmp_path) -> None:
    calls_made = 0

    class FakeModels:
        async def generate_content(self, model: str, contents: Any, config: Any) -> Any:
            nonlocal calls_made
            calls_made += 1
            # Simulate repeated tool calls beyond MAX_TOOL_ITERATIONS
            if getattr(config, "response_schema", None) is None:
                return SimpleNamespace(
                    function_calls=[SimpleNamespace(name="get_cpa_risk_alerts", args={})],
                    candidates=[SimpleNamespace(content={"role": "model", "parts": []})],
                    text="",
                )
            payload = {
                "summary": "CPA 경보 확인 완료.",
                "risk_level": "NORMAL",
                "recommended_action": "현재 분리 기준 유지",
                "tools_used": [],
                "manual_references": [],
            }
            return SimpleNamespace(text=json.dumps(payload), function_calls=[])

    fake_client = SimpleNamespace(aio=SimpleNamespace(models=FakeModels()))
    bridge = RadarBridgeClient(_mock_telemetry={"SafetyKm": 5.0, "NearbyAircraft": [], "CpaAlerts": []})
    rag = ManualRagStore(db_path=tmp_path / "empty.db", embedding_dim=EMBEDDING_DIM)
    agent = AtcChatbotAgent(genai_client=fake_client, bridge=bridge, rag_store=rag)

    result = await agent.chat("현재 CPA 경보 상태 알려줘")
    assert isinstance(result, ControllerResponse)
    # 3 tool loop iterations + 1 final structured output call = 4
    assert calls_made == MAX_TOOL_ITERATIONS + 1
    assert len(result.tools_used) == MAX_TOOL_ITERATIONS


def test_api_failures_return_502_and_503_never_200(tmp_path, monkeypatch) -> None:
    class FailingModels:
        def __init__(self, mode: str) -> None:
            self._mode = mode

        async def generate_content(self, **kwargs: Any) -> Any:
            if self._mode == "timeout":
                await asyncio.sleep(0.05)
                raise asyncio.TimeoutError("simulated timeout")
            raise RuntimeError("simulated 502 upstream failure")

    rag = ManualRagStore(db_path=tmp_path / "empty_api.db", embedding_dim=EMBEDDING_DIM)

    # 1. Upstream API error -> HTTP 502
    bad_agent = AtcChatbotAgent(
        genai_client=SimpleNamespace(aio=SimpleNamespace(models=FailingModels("error"))),
        rag_store=rag,
    )
    monkeypatch.setattr(app_module, "get_agent", lambda: bad_agent)
    client = TestClient(app_module.app)

    resp_err = client.post("/chat", json={"query": "주변 항공기 확인"})
    assert resp_err.status_code == 502
    assert resp_err.json()["error_code"] == "LLM_UPSTREAM_ERROR"

    # 2. Timeout -> HTTP 503
    timeout_agent = AtcChatbotAgent(
        genai_client=SimpleNamespace(aio=SimpleNamespace(models=FailingModels("timeout"))),
        rag_store=rag,
    )
    monkeypatch.setattr(app_module, "get_agent", lambda: timeout_agent)
    resp_to = client.post("/chat", json={"query": "주변 항공기 확인"})
    assert resp_to.status_code == 503
    assert resp_to.json()["error_code"] == "LLM_TIMEOUT"
