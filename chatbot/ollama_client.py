"""Async Ollama client for local Gemma inference and nomic-embed-text embeddings."""

from __future__ import annotations

import asyncio
from typing import Any, Dict, List, Optional

import httpx

from chatbot.config import (
    CHAT_MODEL_ID,
    EMBEDDING_MODEL_ID,
    EMBED_TIMEOUT_SEC,
    LLM_TIMEOUT_SEC,
    OLLAMA_BASE_URL,
)


class UpstreamServiceError(Exception):
    """Explicit upstream error mapped to HTTP 502/503 (never HTTP 200)."""

    def __init__(
        self,
        status_code: int,
        error_code: str,
        message: str,
        guidance: str,
        state_trace: Optional[List[str]] = None,
    ) -> None:
        super().__init__(message)
        self.status_code = status_code
        self.error_code = error_code
        self.message = message
        self.guidance = guidance
        self.state_trace = state_trace or []


class OllamaAsyncClient:
    """Non-blocking async client for local Ollama REST API (no startup model scan)."""

    def __init__(
        self,
        base_url: str = OLLAMA_BASE_URL,
        chat_model: str = CHAT_MODEL_ID,
        embed_model: str = EMBEDDING_MODEL_ID,
    ) -> None:
        self.base_url = base_url.rstrip("/")
        self.chat_model = chat_model
        self.embed_model = embed_model

    async def chat_json(
        self,
        messages: List[Dict[str, str]],
        json_schema: Dict[str, Any],
        timeout_sec: float = LLM_TIMEOUT_SEC,
    ) -> str:
        """Call Ollama /api/chat with explicit JSON Schema format constraint and timeout."""
        payload = {
            "model": self.chat_model,
            "messages": messages,
            "stream": False,
            "format": json_schema,
            "options": {"temperature": 0.1},
        }
        try:
            async with httpx.AsyncClient(timeout=timeout_sec) as client:
                resp = await asyncio.wait_for(
                    client.post(f"{self.base_url}/api/chat", json=payload),
                    timeout=timeout_sec,
                )
                resp.raise_for_status()
                data = resp.json()
                content = data.get("message", {}).get("content", "")
                if not content:
                    raise UpstreamServiceError(
                        status_code=502,
                        error_code="EMPTY_LLM_RESPONSE",
                        message="Ollama returned an empty message content.",
                        guidance="Verify that gemma3:4b is pulled in Ollama.",
                    )
                return str(content)
        except (asyncio.TimeoutError, httpx.TimeoutException) as exc:
            raise UpstreamServiceError(
                status_code=503,
                error_code="LLM_TIMEOUT",
                message="Local Gemma (Ollama) request timed out.",
                guidance="Fast Loop collision avoidance is unaffected. Retry shortly.",
            ) from exc
        except httpx.ConnectError as exc:
            raise UpstreamServiceError(
                status_code=503,
                error_code="OLLAMA_UNAVAILABLE",
                message=f"Cannot connect to local Ollama at {self.base_url}.",
                guidance="Fast Loop remains active. Ensure Ollama is running (`ollama serve`).",
            ) from exc
        except UpstreamServiceError:
            raise
        except Exception as exc:
            raise UpstreamServiceError(
                status_code=502,
                error_code="LLM_UPSTREAM_ERROR",
                message=f"Ollama chat API error: {exc}",
                guidance="Fast Loop collision avoidance is unaffected. Check Ollama logs.",
            ) from exc

    async def embed(self, text: str, timeout_sec: float = EMBED_TIMEOUT_SEC) -> List[float]:
        """Compute embedding via Ollama /api/embed with explicit timeout."""
        payload = {"model": self.embed_model, "input": text}
        try:
            async with httpx.AsyncClient(timeout=timeout_sec) as client:
                resp = await asyncio.wait_for(
                    client.post(f"{self.base_url}/api/embed", json=payload),
                    timeout=timeout_sec,
                )
                resp.raise_for_status()
                data = resp.json()
                embeddings = data.get("embeddings") or []
                if not embeddings:
                    raise UpstreamServiceError(
                        status_code=502,
                        error_code="EMPTY_EMBEDDING_RESPONSE",
                        message="Ollama returned no embeddings.",
                        guidance="Ensure nomic-embed-text is pulled in Ollama.",
                    )
                return [float(x) for x in embeddings[0]]
        except (asyncio.TimeoutError, httpx.TimeoutException) as exc:
            raise UpstreamServiceError(
                status_code=503,
                error_code="EMBEDDING_TIMEOUT",
                message="Local Ollama embedding request timed out.",
                guidance="Fast Loop remains active. Retry shortly.",
            ) from exc
        except httpx.ConnectError as exc:
            raise UpstreamServiceError(
                status_code=503,
                error_code="OLLAMA_UNAVAILABLE",
                message=f"Cannot connect to local Ollama at {self.base_url}.",
                guidance="Fast Loop remains active. Ensure Ollama is running.",
            ) from exc
        except UpstreamServiceError:
            raise
        except Exception as exc:
            raise UpstreamServiceError(
                status_code=502,
                error_code="EMBEDDING_UPSTREAM_ERROR",
                message=f"Ollama embedding API error: {exc}",
                guidance="Fast Loop remains active. Check Ollama embedding model.",
            ) from exc
