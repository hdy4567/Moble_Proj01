"""Pytest gate for Slow Loop Gemma State-Machine Chatbot: schemas, tools, RAG, and failure handling."""

from __future__ import annotations

import json
from typing import Any, Dict, List

import httpx
import pytest
from fastapi.testclient import TestClient
from pydantic import ValidationError

from chatbot import app as app_module
from chatbot.agent import AtcChatbotAgent
from chatbot.config import EMBEDDING_DIM, MAX_TOOL_ITERATIONS
from chatbot.ollama_client import OllamaAsyncClient, UpstreamServiceError
from chatbot.rag import ManualRagStore
from chatbot.schemas import AgentState, ControllerResponse, ToolSelectionPlan
from chatbot.tools import RadarBridgeClient, ToolDispatcher, ToolValidationError


def test_controller_response_and_plan_schemas() -> None:
    valid = ControllerResponse(
        summary="주변 항공기 2대 감시 중입니다.",
        risk_level="ADVISORY",
        recommended_action="안전 이격거리 5.0km 유지 권고",
        tools_used=["get_nearby_aircraft"],
        manual_references=["Minimum Horizontal Separation Standard"],
        state_trace=["INIT", "RAG_RETRIEVE", "TOOL_SELECT", "TOOL_EXECUTE", "TOOL_SELECT", "RESPOND"],
    )
    assert valid.risk_level == "ADVISORY"

    with pytest.raises(ValidationError):
        ControllerResponse(
            summary="invalid risk",
            risk_level="EXTREME_DANGER",  # type: ignore[arg-type]
            recommended_action="none",
        )

    plan = ToolSelectionPlan(action="call_tool", tool_name="get_cpa_risk_alerts", tool_args={})
    assert plan.tool_name == "get_cpa_risk_alerts"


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

    hits = store.search_by_embedding(vec_a, top_k=2, min_similarity=0.5)
    assert len(hits) == 1
    assert hits[0][0].doc_id == "DOC-A"
    assert hits[0][0].similarity >= 0.99


@pytest.mark.asyncio
async def test_gemma_state_machine_max_tool_loop_and_rag(tmp_path) -> None:
    class FakeOllamaClient(OllamaAsyncClient):
        def __init__(self) -> None:
            super().__init__()
            self.chat_calls = 0

        async def embed(self, text: str, timeout_sec: float = 5.0) -> List[float]:
            v = [0.0] * EMBEDDING_DIM
            v[0] = 1.0
            return v

        async def chat_json(
            self,
            messages: List[Dict[str, str]],
            json_schema: Dict[str, Any],
            timeout_sec: float = 15.0,
        ) -> str:
            self.chat_calls += 1
            # If schema is ToolSelectionPlan, keep requesting tool calls to test MAX_TOOL_ITERATIONS cap
            if "action" in json_schema.get("properties", {}):
                return json.dumps(
                    {
                        "action": "call_tool",
                        "tool_name": "get_cpa_risk_alerts",
                        "tool_args": {},
                    }
                )
            return json.dumps(
                {
                    "summary": "CPA 경보 확인 완료.",
                    "risk_level": "NORMAL",
                    "recommended_action": "현재 분리 기준 유지",
                }
            )

    rag = ManualRagStore(db_path=tmp_path / "manuals.db", embedding_dim=EMBEDDING_DIM)
    vec = [0.0] * EMBEDDING_DIM
    vec[0] = 1.0
    rag.upsert_preembedded_chunk("REG-1", "Separation Standard", "Maintain 5km.", vec)

    fake_llm = FakeOllamaClient()
    bridge = RadarBridgeClient(_mock_telemetry={"SafetyKm": 5.0, "NearbyAircraft": [], "CpaAlerts": []})
    agent = AtcChatbotAgent(llm_client=fake_llm, bridge=bridge, rag_store=rag)

    result = await agent.chat("현재 CPA 경보 상태 알려줘")
    assert isinstance(result, ControllerResponse)
    assert fake_llm.chat_calls == MAX_TOOL_ITERATIONS + 1
    assert len(result.tools_used) == MAX_TOOL_ITERATIONS
    assert result.manual_references == ["Separation Standard"]
    assert result.state_trace[0] == AgentState.INIT.value
    assert AgentState.RAG_RETRIEVE.value in result.state_trace
    assert result.state_trace[-1] == AgentState.RESPOND.value


def test_ollama_failures_return_502_and_503_never_200(tmp_path, monkeypatch) -> None:
    class FailingOllamaClient(OllamaAsyncClient):
        def __init__(self, failure_mode: str) -> None:
            super().__init__()
            self._mode = failure_mode

        async def chat_json(
            self,
            messages: List[Dict[str, str]],
            json_schema: Dict[str, Any],
            timeout_sec: float = 15.0,
        ) -> str:
            if self._mode == "timeout":
                raise UpstreamServiceError(
                    status_code=503,
                    error_code="LLM_TIMEOUT",
                    message="Local Gemma (Ollama) request timed out.",
                    guidance="Fast Loop collision avoidance is unaffected.",
                )
            if self._mode == "invalid_json":
                return "{not valid json"
            raise UpstreamServiceError(
                status_code=502,
                error_code="LLM_UPSTREAM_ERROR",
                message="Ollama error",
                guidance="Check Ollama.",
            )

    rag = ManualRagStore(db_path=tmp_path / "empty_api.db", embedding_dim=EMBEDDING_DIM)
    client = TestClient(app_module.app)

    # 1. Upstream 502 error
    monkeypatch.setattr(
        app_module,
        "get_agent",
        lambda: AtcChatbotAgent(llm_client=FailingOllamaClient("error"), rag_store=rag),
    )
    resp_502 = client.post("/chat", json={"query": "주변 항공기 확인"})
    assert resp_502.status_code == 502
    assert resp_502.json()["error_code"] == "LLM_UPSTREAM_ERROR"
    assert AgentState.FAIL_SAFE.value in resp_502.json()["state_trace"]

    # 2. Timeout 503 error
    monkeypatch.setattr(
        app_module,
        "get_agent",
        lambda: AtcChatbotAgent(llm_client=FailingOllamaClient("timeout"), rag_store=rag),
    )
    resp_503 = client.post("/chat", json={"query": "주변 항공기 확인"})
    assert resp_503.status_code == 503
    assert resp_503.json()["error_code"] == "LLM_TIMEOUT"
    assert AgentState.FAIL_SAFE.value in resp_503.json()["state_trace"]
