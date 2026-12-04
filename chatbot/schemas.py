"""Pydantic schemas for Gemma state machine, structured output, and error responses."""

from __future__ import annotations

from enum import Enum
from typing import Any, Dict, List, Literal, Optional
from pydantic import BaseModel, Field


class AgentState(str, Enum):
    """Deterministic state machine states for Slow Loop ATC Chatbot."""

    INIT = "INIT"
    RAG_RETRIEVE = "RAG_RETRIEVE"
    TOOL_SELECT = "TOOL_SELECT"
    TOOL_EXECUTE = "TOOL_EXECUTE"
    RESPOND = "RESPOND"
    FAIL_SAFE = "FAIL_SAFE"


class ChatRequest(BaseModel):
    """Incoming user query to the ATC assistant."""

    query: str = Field(..., min_length=1, max_length=2000)


class ReferencedManualChunk(BaseModel):
    """Manual/regulation chunk injected into context."""

    doc_id: str
    title: str
    similarity: float = Field(..., ge=0.0, le=1.0)


class ToolSelectionPlan(BaseModel):
    """Structured decision emitted by Gemma in TOOL_SELECT state."""

    action: Literal["call_tool", "respond"] = Field(
        ..., description="Whether to invoke a whitelisted tool or proceed directly to final response."
    )
    tool_name: Optional[
        Literal[
            "get_nearby_aircraft",
            "get_flight_heading_and_eta",
            "get_cpa_risk_alerts",
            "set_avoidance_params",
        ]
    ] = Field(default=None, description="Whitelisted tool name when action == 'call_tool'.")
    tool_args: Dict[str, Any] = Field(
        default_factory=dict, description="JSON arguments for the selected tool."
    )


class ControllerResponse(BaseModel):
    """Strict structured output enforced via JSON Schema (no regex parsing)."""

    summary: str = Field(..., description="Concise ATC operational answer in Korean or English.")
    risk_level: Literal["NORMAL", "ADVISORY", "WARNING", "CRITICAL"] = Field(
        ..., description="Current airspace conflict risk level."
    )
    recommended_action: str = Field(
        ..., description="Advisory recommendation for human controller (never direct aircraft steering)."
    )
    tools_used: List[str] = Field(
        default_factory=list, description="Whitelisted tool names invoked during this turn."
    )
    manual_references: List[str] = Field(
        default_factory=list, description="Titles of manual chunks that passed similarity threshold."
    )
    state_trace: List[str] = Field(
        default_factory=list, description="Observed state machine transitions for this request."
    )
    applied_safety_km: Optional[float] = Field(
        default=None, description="Updated safety_km if set_avoidance_params was called."
    )
    applied_mode: Optional[Literal["auto", "manual", "rule_only", "rl_assisted"]] = Field(
        default=None, description="Updated avoidance mode if set_avoidance_params was called."
    )


class ErrorResponse(BaseModel):
    """Explicit error payload returned with HTTP 502/503 (never masked as HTTP 200)."""

    error_code: str
    message: str
    guidance: str
    state_trace: List[str] = Field(default_factory=list)
