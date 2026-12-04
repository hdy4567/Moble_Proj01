"""Explicit State Machine Slow Loop ATC Chatbot powered by local Gemma (Ollama) + RAG.

State transitions:
  INIT -> RAG_RETRIEVE -> TOOL_SELECT <-> TOOL_EXECUTE (max 3) -> RESPOND
  Any upstream/validation failure -> FAIL_SAFE (propagates 502/503/400, never HTTP 200)
"""

from __future__ import annotations

import json
from typing import Any, Dict, List, Optional

from pydantic import ValidationError

from chatbot.config import MAX_TOOL_ITERATIONS, MIN_SIMILARITY_THRESHOLD
from chatbot.ollama_client import OllamaAsyncClient, UpstreamServiceError
from chatbot.rag import ManualRagStore
from chatbot.schemas import AgentState, ControllerResponse, ToolSelectionPlan
from chatbot.tools import (
    WHITELISTED_TOOL_NAMES,
    RadarBridgeClient,
    ToolDispatcher,
    ToolValidationError,
)

SYSTEM_PROMPT = (
    "You are an Air Traffic Control (ATC) Slow-Loop AI assistant running on local Gemma. "
    "You NEVER steer aircraft directly (no heading/speed control). "
    "Available whitelisted tools: "
    "1) get_nearby_aircraft(limit: int=5) "
    "2) get_flight_heading_and_eta(callsign: str, target_lat: float, target_lng: float) "
    "3) get_cpa_risk_alerts() "
    "4) set_avoidance_params(safety_km: float [1.0..50.0], mode: 'auto'|'rule_only'|'rl_assisted'). "
    "Always output valid JSON matching the requested schema."
)


class AtcChatbotAgent:
    """Deterministic state-machine agent for Slow Loop ATC assistance."""

    def __init__(
        self,
        llm_client: Optional[OllamaAsyncClient] = None,
        bridge: Optional[RadarBridgeClient] = None,
        rag_store: Optional[ManualRagStore] = None,
    ) -> None:
        self._llm = llm_client or OllamaAsyncClient()
        self._bridge = bridge or RadarBridgeClient()
        self._dispatcher = ToolDispatcher(self._bridge)
        self._rag = rag_store or ManualRagStore()

    async def chat(self, query: str) -> ControllerResponse:
        """Execute the explicit state machine for a single ATC user query."""
        state_trace: List[str] = []
        state = AgentState.INIT
        state_trace.append(state.value)

        messages: List[Dict[str, str]] = [
            {"role": "system", "content": SYSTEM_PROMPT},
            {"role": "user", "content": query},
        ]
        manual_titles: List[str] = []
        tools_used: List[str] = []
        applied_safety_km: Optional[float] = None
        applied_mode: Optional[str] = None
        tool_iterations = 0
        pending_plan: Optional[ToolSelectionPlan] = None

        try:
            while state not in (AgentState.RESPOND, AgentState.FAIL_SAFE):
                if state == AgentState.INIT:
                    state = AgentState.RAG_RETRIEVE
                    state_trace.append(state.value)

                elif state == AgentState.RAG_RETRIEVE:
                    if self._rag.count_documents() > 0:
                        q_vec = await self._llm.embed(query)
                        hits = self._rag.search_by_embedding(
                            q_vec, top_k=3, min_similarity=MIN_SIMILARITY_THRESHOLD
                        )
                        if hits:
                            lines = ["[Relevant Operational Manual Excerpts]"]
                            for meta, content in hits:
                                manual_titles.append(meta.title)
                                lines.append(f"- {meta.title} (sim={meta.similarity}): {content}")
                            messages.append({"role": "system", "content": "\n".join(lines)})
                    state = AgentState.TOOL_SELECT
                    state_trace.append(state.value)

                elif state == AgentState.TOOL_SELECT:
                    raw_plan = await self._llm.chat_json(
                        messages=messages,
                        json_schema=ToolSelectionPlan.model_json_schema(),
                    )
                    try:
                        pending_plan = ToolSelectionPlan.model_validate_json(raw_plan)
                    except ValidationError as exc:
                        raise UpstreamServiceError(
                            status_code=502,
                            error_code="INVALID_TOOL_PLAN_SCHEMA",
                            message=f"Gemma emitted invalid ToolSelectionPlan JSON: {exc}",
                            guidance="Retry query or verify gemma3:4b JSON schema compliance.",
                        ) from exc

                    if pending_plan.action == "call_tool" and pending_plan.tool_name:
                        state = AgentState.TOOL_EXECUTE
                    else:
                        state = AgentState.RESPOND
                    state_trace.append(state.value)

                elif state == AgentState.TOOL_EXECUTE:
                    assert pending_plan is not None and pending_plan.tool_name is not None
                    tool_name = pending_plan.tool_name
                    if tool_name not in WHITELISTED_TOOL_NAMES:
                        raise ToolValidationError(f"Tool '{tool_name}' is not whitelisted.")

                    result = await self._dispatcher.dispatch(tool_name, pending_plan.tool_args)
                    tools_used.append(tool_name)
                    tool_iterations += 1

                    if tool_name == "set_avoidance_params":
                        if "safety_km" in result:
                            applied_safety_km = float(result["safety_km"])
                        if "mode" in result:
                            applied_mode = str(result["mode"])

                    messages.append(
                        {
                            "role": "system",
                            "content": f"[Tool Result: {tool_name}] {json.dumps(result, ensure_ascii=False)}",
                        }
                    )

                    if tool_iterations >= MAX_TOOL_ITERATIONS:
                        state = AgentState.RESPOND
                    else:
                        state = AgentState.TOOL_SELECT
                    state_trace.append(state.value)

            # RESPOND state: enforce final ControllerResponse JSON schema
            raw_final = await self._llm.chat_json(
                messages=messages,
                json_schema=ControllerResponse.model_json_schema(),
            )
            try:
                parsed = ControllerResponse.model_validate_json(raw_final)
            except ValidationError as exc:
                raise UpstreamServiceError(
                    status_code=502,
                    error_code="INVALID_RESPONSE_SCHEMA",
                    message=f"Gemma emitted invalid ControllerResponse JSON: {exc}",
                    guidance="Retry query or check model JSON output.",
                ) from exc

            parsed.tools_used = tools_used
            parsed.manual_references = manual_titles
            parsed.state_trace = state_trace
            if applied_safety_km is not None:
                parsed.applied_safety_km = applied_safety_km
            if applied_mode is not None:
                parsed.applied_mode = applied_mode  # type: ignore[assignment]
            return parsed

        except UpstreamServiceError as exc:
            state_trace.append(AgentState.FAIL_SAFE.value)
            exc.state_trace = state_trace
            raise
        except ToolValidationError:
            state_trace.append(AgentState.FAIL_SAFE.value)
            raise
