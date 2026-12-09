"""FastAPI application for the Slow Loop Gemma State-Machine ATC Chatbot."""

from __future__ import annotations

from fastapi import FastAPI
from fastapi.responses import JSONResponse

from chatbot.agent import AtcChatbotAgent
from chatbot.config import CHAT_MODEL_ID, EMBEDDING_MODEL_ID, OLLAMA_BASE_URL
from chatbot.ollama_client import UpstreamServiceError
from chatbot.schemas import ChatRequest, ControllerResponse, ErrorResponse
from chatbot.tools import ToolValidationError

def _parent_alive(pid: int) -> bool:
    """True while process `pid` exists (Windows: OpenProcess + exit code; elsewhere: signal 0)."""
    import os
    import sys
    if sys.platform == "win32":
        import ctypes
        k = ctypes.windll.kernel32
        h = k.OpenProcess(0x1000, False, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
        if not h:
            return False
        code = ctypes.c_ulong()
        ok = k.GetExitCodeProcess(h, ctypes.byref(code))
        k.CloseHandle(h)
        return bool(ok) and code.value == 259  # STILL_ACTIVE
    try:
        os.kill(pid, 0)
        return True
    except OSError:
        return False


def _watch_parent() -> None:
    """MOBLE_PARENT_PID set by the app: exit when the app is gone (also after a hard kill, where the
    Windows job did not take this process down in a measured hard-kill test, 2026-12-09)."""
    import os
    import threading
    import time
    pid = int(os.environ.get("MOBLE_PARENT_PID", "0") or 0)
    if pid <= 0:
        return

    def loop() -> None:
        while _parent_alive(pid):
            time.sleep(1.0)
        os._exit(0)

    threading.Thread(target=loop, daemon=True, name="parent-watch").start()


_watch_parent()

app = FastAPI(title="Moble ATC Slow-Loop Gemma Chatbot", version="2.1.0")
_agent = AtcChatbotAgent()


def get_agent() -> AtcChatbotAgent:
    return _agent


@app.get("/health")
async def health() -> dict:
    return {
        "status": "ok",
        "runtime": "ollama",
        "ollama_base_url": OLLAMA_BASE_URL,
        "chat_model": CHAT_MODEL_ID,
        "embedding_model": EMBEDDING_MODEL_ID,
    }


@app.post(
    "/chat",
    response_model=ControllerResponse,
    responses={
        400: {"model": ErrorResponse},
        502: {"model": ErrorResponse},
        503: {"model": ErrorResponse},
    },
)
async def chat_endpoint(req: ChatRequest) -> JSONResponse | ControllerResponse:
    agent = get_agent()
    try:
        return await agent.chat(req.query)
    except ToolValidationError as exc:
        return JSONResponse(
            status_code=400,
            content=ErrorResponse(
                error_code="TOOL_VALIDATION_ERROR",
                message=str(exc),
                guidance="Only whitelisted tools and valid parameter ranges are permitted.",
            ).model_dump(),
        )
    except UpstreamServiceError as exc:
        return JSONResponse(
            status_code=exc.status_code,
            content=ErrorResponse(
                error_code=exc.error_code,
                message=exc.message,
                guidance=exc.guidance,
                state_trace=exc.state_trace,
            ).model_dump(),
        )
