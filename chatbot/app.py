"""FastAPI application for the Slow Loop ATC Chatbot."""

from __future__ import annotations

from fastapi import FastAPI
from fastapi.responses import JSONResponse

from chatbot.agent import AtcChatbotAgent, UpstreamServiceError
from chatbot.config import CHAT_MODEL_ID, EMBEDDING_MODEL_ID
from chatbot.schemas import ChatRequest, ControllerResponse, ErrorResponse
from chatbot.tools import ToolValidationError

app = FastAPI(title="Moble ATC Slow-Loop Chatbot", version="2.0.0")
_agent = AtcChatbotAgent()


def get_agent() -> AtcChatbotAgent:
    return _agent


@app.get("/health")
async def health() -> dict:
    return {
        "status": "ok",
        "chat_model": CHAT_MODEL_ID,
        "embedding_model": EMBEDDING_MODEL_ID,
    }


@app.post("/chat", response_model=ControllerResponse, responses={502: {"model": ErrorResponse}, 503: {"model": ErrorResponse}})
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
            ).model_dump(),
        )
