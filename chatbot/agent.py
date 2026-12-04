"""Async Slow Loop ATC Chatbot Agent using google-genai (client.aio).

- No list_models() scan on startup; uses explicit fixed model IDs.
- All external calls enforce asyncio.wait_for timeouts.
- Tool calling loop capped at MAX_TOOL_ITERATIONS (3) with strict whitelist.
- Structured output enforced via Pydantic + response_schema (no regex parsing).
- Explicit error propagation (502/503), never masked as HTTP 200.
"""

from __future__ import annotations

import asyncio
import os
from typing import Any, Dict, List, Optional

from google import genai
from google.genai import types

from chatbot.config import (
    CHAT_MODEL_ID,
    EMBEDDING_MODEL_ID,
    EMBED_TIMEOUT_SEC,
    LLM_TIMEOUT_SEC,
    MAX_TOOL_ITERATIONS,
    MIN_SIMILARITY_THRESHOLD,
)
from chatbot.rag import ManualRagStore
from chatbot.schemas import ControllerResponse
from chatbot.tools import (
    WHITELISTED_TOOL_NAMES,
    RadarBridgeClient,
    ToolDispatcher,
    ToolValidationError,
)


class UpstreamServiceError(Exception):
    """Explicit upstream error mapped to HTTP 502/503 (never HTTP 200)."""

    def __init__(self, status_code: int, error_code: str, message: str, guidance: str) -> None:
        super().__init__(message)
        self.status_code = status_code
        self.error_code = error_code
        self.message = message
        self.guidance = guidance


def _build_tool_declarations() -> List[types.Tool]:
    """Declare ONLY the 4 whitelisted tools to Gemini."""
    return [
        types.Tool(
            function_declarations=[
                types.FunctionDeclaration(
                    name="get_nearby_aircraft",
                    description="Get nearest K aircraft from the radar R-Tree snapshot.",
                    parameters=types.Schema(
                        type=types.Type.OBJECT,
                        properties={
                            "limit": types.Schema(type=types.Type.INTEGER, description="Max aircraft (1..10)")
                        },
                    ),
                ),
                types.FunctionDeclaration(
                    name="get_flight_heading_and_eta",
                    description="Get current heading and ETA in minutes for a callsign to target coordinates.",
                    parameters=types.Schema(
                        type=types.Type.OBJECT,
                        properties={
                            "callsign": types.Schema(type=types.Type.STRING),
                            "target_lat": types.Schema(type=types.Type.NUMBER),
                            "target_lng": types.Schema(type=types.Type.NUMBER),
                        },
                        required=["callsign", "target_lat", "target_lng"],
                    ),
                ),
                types.FunctionDeclaration(
                    name="get_cpa_risk_alerts",
                    description="Get active CPA and Hard Interlock risk alerts.",
                    parameters=types.Schema(type=types.Type.OBJECT, properties={}),
                ),
                types.FunctionDeclaration(
                    name="set_avoidance_params",
                    description="Update safety_km (1.0..50.0) and/or avoidance mode (auto, rule_only, rl_assisted). Never steers aircraft directly.",
                    parameters=types.Schema(
                        type=types.Type.OBJECT,
                        properties={
                            "safety_km": types.Schema(type=types.Type.NUMBER),
                            "mode": types.Schema(type=types.Type.STRING),
                        },
                    ),
                ),
            ]
        )
    ]


SYSTEM_INSTRUCTION = (
    "You are an Air Traffic Control (ATC) Slow-Loop AI assistant. "
    "You NEVER steer aircraft directly (no heading/speed control). "
    "You may only read telemetry via whitelisted tools and adjust safety_km (1.0..50.0) or mode. "
    "Always respond strictly matching the ControllerResponse JSON schema."
)


class AtcChatbotAgent:
    """Async ATC Chatbot orchestrating RAG, bounded tool calling, and structured output."""

    def __init__(
        self,
        api_key: Optional[str] = None,
        genai_client: Optional[Any] = None,
        bridge: Optional[RadarBridgeClient] = None,
        rag_store: Optional[ManualRagStore] = None,
    ) -> None:
        self._api_key = api_key or os.environ.get("GEMINI_API_KEY", "")
        self._client = genai_client
        self._bridge = bridge or RadarBridgeClient()
        self._dispatcher = ToolDispatcher(self._bridge)
        self._rag = rag_store or ManualRagStore()

    def _get_client(self) -> Any:
        if self._client is not None:
            return self._client
        if not self._api_key:
            raise UpstreamServiceError(
                status_code=503,
                error_code="MISSING_API_KEY",
                message="GEMINI_API_KEY is not configured.",
                guidance="Set GEMINI_API_KEY in your environment before calling /chat.",
            )
        self._client = genai.Client(api_key=self._api_key)
        return self._client

    async def embed_text(self, text: str) -> List[float]:
        """Compute embedding via async google-genai client with explicit timeout."""
        client = self._get_client()
        try:
            resp = await asyncio.wait_for(
                client.aio.models.embed_content(
                    model=EMBEDDING_MODEL_ID,
                    contents=text,
                ),
                timeout=EMBED_TIMEOUT_SEC,
            )
            return list(resp.embeddings[0].values)
        except asyncio.TimeoutError as exc:
            raise UpstreamServiceError(
                status_code=503,
                error_code="EMBEDDING_TIMEOUT",
                message="Gemini embedding request timed out.",
                guidance="Fast Loop remains active. Retry the query shortly.",
            ) from exc
        except UpstreamServiceError:
            raise
        except Exception as exc:
            raise UpstreamServiceError(
                status_code=502,
                error_code="EMBEDDING_UPSTREAM_ERROR",
                message=f"Gemini embedding API failure: {exc}",
                guidance="Fast Loop remains active. Check Gemini API connectivity.",
            ) from exc

    async def _retrieve_manual_context(self, query: str) -> tuple[str, List[str]]:
        """Retrieve pre-embedded manual chunks passing the similarity threshold."""
        if self._rag.count_documents() == 0:
            return "", []

        query_vec = await self.embed_text(query)
        hits = self._rag.search_by_embedding(
            query_vec, top_k=3, min_similarity=MIN_SIMILARITY_THRESHOLD
        )
        if not hits:
            return "", []

        context_lines = ["[Relevant Operational Manual Excerpts]"]
        titles: List[str] = []
        for meta, content in hits:
            titles.append(meta.title)
            context_lines.append(f"- {meta.title} (sim={meta.similarity}): {content}")
        return "\n".join(context_lines), titles

    async def _call_generate(self, contents: Any, config: types.GenerateContentConfig) -> Any:
        client = self._get_client()
        try:
            return await asyncio.wait_for(
                client.aio.models.generate_content(
                    model=CHAT_MODEL_ID,
                    contents=contents,
                    config=config,
                ),
                timeout=LLM_TIMEOUT_SEC,
            )
        except asyncio.TimeoutError as exc:
            raise UpstreamServiceError(
                status_code=503,
                error_code="LLM_TIMEOUT",
                message="Gemini generate_content request timed out.",
                guidance="Fast Loop collision avoidance is unaffected. Please retry.",
            ) from exc
        except UpstreamServiceError:
            raise
        except Exception as exc:
            raise UpstreamServiceError(
                status_code=502,
                error_code="LLM_UPSTREAM_ERROR",
                message=f"Gemini API error: {exc}",
                guidance="Fast Loop collision avoidance is unaffected. Verify API status.",
            ) from exc

    async def chat(self, query: str) -> ControllerResponse:
        """Process an ATC query with RAG, bounded tool calling, and structured JSON output."""
        manual_context, manual_titles = await self._retrieve_manual_context(query)

        prompt_parts = [query]
        if manual_context:
            prompt_parts.append(manual_context)
        full_prompt = "\n\n".join(prompt_parts)

        contents: List[Any] = [full_prompt]
        tools_used: List[str] = []
        applied_safety_km: Optional[float] = None
        applied_mode: Optional[str] = None

        tool_config = types.GenerateContentConfig(
            system_instruction=SYSTEM_INSTRUCTION,
            tools=_build_tool_declarations(),
            temperature=0.1,
        )

        # Bounded tool-calling loop (max MAX_TOOL_ITERATIONS = 3)
        for _ in range(MAX_TOOL_ITERATIONS):
            resp = await self._call_generate(contents, tool_config)
            function_calls = getattr(resp, "function_calls", None) or []
            if not function_calls:
                break

            tool_result_parts: List[types.Part] = []
            for fc in function_calls:
                fc_name = str(fc.name)
                fc_args = dict(fc.args or {})
                if fc_name not in WHITELISTED_TOOL_NAMES:
                    raise ToolValidationError(f"Disallowed tool call: {fc_name}")

                result = await self._dispatcher.dispatch(fc_name, fc_args)
                tools_used.append(fc_name)

                if fc_name == "set_avoidance_params":
                    if "safety_km" in result:
                        applied_safety_km = float(result["safety_km"])
                    if "mode" in result:
                        applied_mode = str(result["mode"])

                tool_result_parts.append(
                    types.Part.from_function_response(name=fc_name, response=result)
                )

            if getattr(resp, "candidates", None):
                contents.append(resp.candidates[0].content)
            contents.append(types.Content(role="user", parts=tool_result_parts))

        # Final structured output enforcement (Pydantic + response_schema)
        structured_config = types.GenerateContentConfig(
            system_instruction=SYSTEM_INSTRUCTION,
            response_mime_type="application/json",
            response_schema=ControllerResponse,
            temperature=0.1,
        )
        final_resp = await self._call_generate(contents, structured_config)
        raw_json = getattr(final_resp, "text", None)
        if not raw_json:
            raise UpstreamServiceError(
                status_code=502,
                error_code="EMPTY_LLM_RESPONSE",
                message="Gemini returned an empty response.",
                guidance="Please retry your request.",
            )

        parsed = ControllerResponse.model_validate_json(raw_json)
        # Ensure deterministic provenance fields reflect actual execution
        parsed.tools_used = tools_used
        parsed.manual_references = manual_titles
        if applied_safety_km is not None:
            parsed.applied_safety_km = applied_safety_km
        if applied_mode is not None:
            parsed.applied_mode = applied_mode  # type: ignore[assignment]
        return parsed
