"""Explicit configuration and Path-anchored locations for the Slow Loop Gemma Chatbot."""

import os
from pathlib import Path

CHATBOT_DIR = Path(__file__).resolve().parent
REPO_ROOT = CHATBOT_DIR.parent
DATA_DIR = CHATBOT_DIR / "data"
MANUALS_DB_PATH = DATA_DIR / "manuals.db"

# Local Ollama serving & explicit fixed model IDs (no startup model scanning)
OLLAMA_BASE_URL: str = os.environ.get("OLLAMA_BASE_URL", "http://127.0.0.1:11434")
CHAT_MODEL_ID: str = "gemma3:4b"
EMBEDDING_MODEL_ID: str = "nomic-embed-text"
EMBEDDING_DIM: int = 768

# Timeouts & state machine limits
LLM_TIMEOUT_SEC: float = 15.0
EMBED_TIMEOUT_SEC: float = 5.0
BRIDGE_TIMEOUT_SEC: float = 2.0
MAX_TOOL_ITERATIONS: int = 3

# RAG similarity threshold (cosine similarity in [0, 1])
MIN_SIMILARITY_THRESHOLD: float = 0.45

# Parameter guardrails
MIN_SAFETY_KM: float = 1.0
MAX_SAFETY_KM: float = 50.0
ALLOWED_MODES = frozenset({"auto", "manual", "rule_only", "rl_assisted"})

# Dedicated local ports (avoid common 8000 collisions)
CHATBOT_PORT: int = int(os.environ.get("CHATBOT_PORT", "18081"))
RADAR_BRIDGE_URL: str = os.environ.get("RADAR_BRIDGE_URL", "http://127.0.0.1:18080")
