"""SQLite + sqlite-vec RAG store for pre-embedded aviation manuals and regulations.

Documents are pre-embedded during ingestion (never re-embedded per query).
Only chunks passing MIN_SIMILARITY_THRESHOLD are injected into LLM context.
"""

from __future__ import annotations

import math
import sqlite3
import struct
from pathlib import Path
from typing import Callable, Coroutine, List, Sequence, Tuple

import sqlite_vec

from chatbot.config import (
    DATA_DIR,
    EMBEDDING_DIM,
    MANUALS_DB_PATH,
    MIN_SIMILARITY_THRESHOLD,
)
from chatbot.schemas import ReferencedManualChunk

DEFAULT_MANUAL_DOCS: List[Tuple[str, str, str]] = [
    (
        "REG-SEP-001",
        "Minimum Horizontal Separation Standard",
        "Standard radar separation minimum is 5.0 km (approx. 3 NM) in terminal airspace. "
        "During high-density traffic or adverse weather, controllers may expand safety_km up to 15.0-25.0 km.",
    ),
    (
        "REG-CPA-002",
        "CPA Hard Interlock Priority Rule",
        "Automated Hard Interlock always overrides RL advisory outputs whenever current distance "
        "or predicted CPA within 60 seconds falls below safety_km. Direct LLM steering is prohibited.",
    ),
    (
        "REG-AI-003",
        "AI Controller Authority Boundaries",
        "The AI assistant operates strictly in the Slow Loop for situational awareness, manual lookup, "
        "and validated parameter tuning (safety_km 1.0..50.0, mode auto/rule_only/rl_assisted).",
    ),
]


def _serialize_f32(vec: Sequence[float]) -> bytes:
    return struct.pack(f"{len(vec)}f", *vec)


def _cosine_similarity_from_l2(l2_distance: float) -> float:
    """For unit-normalized vectors, cos_sim = 1 - (L2^2 / 2), clamped to [0, 1]."""
    sim = 1.0 - (l2_distance * l2_distance) / 2.0
    return max(0.0, min(1.0, sim))


def normalize_vector(vec: Sequence[float]) -> List[float]:
    norm = math.sqrt(sum(x * x for x in vec))
    if norm < 1e-12:
        return [0.0] * len(vec)
    return [float(x / norm) for x in vec]


class ManualRagStore:
    """Pre-embedded SQLite + sqlite-vec vector store for operational manuals."""

    def __init__(
        self,
        db_path: Path = MANUALS_DB_PATH,
        embedding_dim: int = EMBEDDING_DIM,
    ) -> None:
        self.db_path = db_path
        self.embedding_dim = embedding_dim
        self.db_path.parent.mkdir(parents=True, exist_ok=True)
        self._init_schema()

    def _connect(self) -> sqlite3.Connection:
        conn = sqlite3.connect(str(self.db_path))
        conn.enable_load_extension(True)
        sqlite_vec.load(conn)
        conn.enable_load_extension(False)
        return conn

    def _init_schema(self) -> None:
        with self._connect() as conn:
            conn.execute(
                """
                CREATE TABLE IF NOT EXISTS manual_chunks (
                    rowid INTEGER PRIMARY KEY AUTOINCREMENT,
                    doc_id TEXT UNIQUE NOT NULL,
                    title TEXT NOT NULL,
                    content TEXT NOT NULL
                )
                """
            )
            conn.execute(
                f"""
                CREATE VIRTUAL TABLE IF NOT EXISTS manual_vec USING vec0(
                    embedding float[{self.embedding_dim}]
                )
                """
            )
            conn.commit()

    def count_documents(self) -> int:
        with self._connect() as conn:
            row = conn.execute("SELECT COUNT(*) FROM manual_chunks").fetchone()
            return int(row[0]) if row else 0

    def upsert_preembedded_chunk(
        self, doc_id: str, title: str, content: str, embedding: Sequence[float]
    ) -> None:
        """Store a pre-computed embedding into SQLite + sqlite-vec."""
        if len(embedding) != self.embedding_dim:
            raise ValueError(f"Expected embedding dim {self.embedding_dim}, got {len(embedding)}")
        norm_emb = normalize_vector(embedding)
        blob = _serialize_f32(norm_emb)

        with self._connect() as conn:
            existing = conn.execute(
                "SELECT rowid FROM manual_chunks WHERE doc_id = ?", (doc_id,)
            ).fetchone()
            if existing:
                rowid = int(existing[0])
                conn.execute(
                    "UPDATE manual_chunks SET title = ?, content = ? WHERE rowid = ?",
                    (title, content, rowid),
                )
                conn.execute(
                    "UPDATE manual_vec SET embedding = ? WHERE rowid = ?",
                    (blob, rowid),
                )
            else:
                cur = conn.execute(
                    "INSERT INTO manual_chunks (doc_id, title, content) VALUES (?, ?, ?)",
                    (doc_id, title, content),
                )
                rowid = cur.lastrowid
                conn.execute(
                    "INSERT INTO manual_vec (rowid, embedding) VALUES (?, ?)",
                    (rowid, blob),
                )
            conn.commit()

    async def ingest_defaults_if_empty(
        self, embed_fn: Callable[[str], Coroutine[None, None, List[float]]]
    ) -> int:
        """Pre-embed default manuals once if the database is empty."""
        if self.count_documents() > 0:
            return 0
        DATA_DIR.mkdir(parents=True, exist_ok=True)
        inserted = 0
        for doc_id, title, content in DEFAULT_MANUAL_DOCS:
            vec = await embed_fn(f"{title}\n{content}")
            self.upsert_preembedded_chunk(doc_id, title, content, vec)
            inserted += 1
        return inserted

    def search_by_embedding(
        self,
        query_embedding: Sequence[float],
        top_k: int = 3,
        min_similarity: float = MIN_SIMILARITY_THRESHOLD,
    ) -> List[Tuple[ReferencedManualChunk, str]]:
        """Query pre-embedded chunks and filter strictly by similarity threshold."""
        if self.count_documents() == 0:
            return []

        norm_q = normalize_vector(query_embedding)
        blob = _serialize_f32(norm_q)

        with self._connect() as conn:
            rows = conn.execute(
                """
                SELECT c.doc_id, c.title, c.content, v.distance
                FROM manual_vec v
                JOIN manual_chunks c ON c.rowid = v.rowid
                WHERE v.embedding MATCH ? AND k = ?
                ORDER BY v.distance ASC
                """,
                (blob, top_k),
            ).fetchall()

        passed: List[Tuple[ReferencedManualChunk, str]] = []
        for doc_id, title, content, distance in rows:
            sim = _cosine_similarity_from_l2(float(distance))
            if sim >= min_similarity:
                passed.append(
                    (
                        ReferencedManualChunk(doc_id=doc_id, title=title, similarity=round(sim, 4)),
                        content,
                    )
                )
        return passed
