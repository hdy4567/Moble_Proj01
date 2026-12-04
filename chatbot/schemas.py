"""Pydantic schemas for structured LLM output, API requests, and error responses."""

from __future__ import annotations

from typing import List, Literal, Optional
from pydantic import BaseModel, Field


class ChatRequest(BaseModel):
    """Incoming user query to the ATC assistant."""

    query: str = Field(..., min_length=1, max_length=2000)


class ReferencedManualChunk(BaseModel):
    """Manual/regulation chunk injected into context."""

    doc_id: str
    title: str
    similarity: float = Field(..., ge=0.0, le=1.0)


class ControllerResponse(BaseModel):
    """Strict structured output enforced via Gemini response_schema (no regex parsing)."""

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
    applied_safety_km: Optional[float] = Field(
        default=None, description="Updated safety_km if set_avoidance_params was called."
    )
    applied_mode: Optional[Literal["auto", "rule_only", "rl_assisted"]] = Field(
        default=None, description="Updated avoidance mode if set_avoidance_params was called."
    )


class ErrorResponse(BaseModel):
    """Explicit error payload returned with HTTP 502/503 (never masked as HTTP 200)."""

    error_code: str
    message: str
    guidance: str
