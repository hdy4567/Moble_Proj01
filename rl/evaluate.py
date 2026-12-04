"""Quantitative 100-episode fixed-seed benchmark: Rule-Only vs RL + Hard Interlock."""

from __future__ import annotations

import json
import math
import time
from pathlib import Path
from typing import Any, Dict, List

import numpy as np
import onnxruntime as ort

from rl.config import (
    ARTIFACTS_DIR,
    DEFAULT_SAFETY_KM,
    EVAL_REPORT_PATH,
    MAX_DELTA_HEADING_DEG,
    MAX_DELTA_SPEED_MPS,
    ONNX_MODEL_PATH,
)
from rl.cpa import compute_rule_evasion
from rl.env import AirAvoidanceEnv


def _goal_seeking_action(env: AirAvoidanceEnv) -> np.ndarray:
    """Simple proportional goal-seeking baseline (normalized [-1, 1]) for Rule-Only mode."""
    dx = env.goal_km[0] - env.ownship.x_km
    dy = env.goal_km[1] - env.ownship.y_km
    target_hdg = math.degrees(math.atan2(dx, dy)) % 360.0
    err = ((target_hdg - env.ownship.heading_deg + 540.0) % 360.0) - 180.0
    dh_norm = float(np.clip(err / MAX_DELTA_HEADING_DEG, -1.0, 1.0))
    return np.array([dh_norm, 0.2], dtype=np.float32)


def run_benchmark(
    episodes: int = 100,
    base_seed: int = 1000,
    safety_km: float = DEFAULT_SAFETY_KM,
    onnx_path: Path = ONNX_MODEL_PATH,
    report_path: Path = EVAL_REPORT_PATH,
) -> Dict[str, Any]:
    """Run fixed-seed evaluation comparing Rule-Only vs RL + Hard Interlock."""
    if not onnx_path.exists():
        raise FileNotFoundError(f"ONNX policy not found at {onnx_path}")

    session = ort.InferenceSession(str(onnx_path), providers=["CPUExecutionProvider"])
    input_name = session.get_inputs()[0].name

    results: Dict[str, Any] = {
        "episodes": episodes,
        "base_seed": base_seed,
        "safety_km": safety_km,
        "rule_only": {},
        "rl_plus_interlock": {},
    }

    for mode in ("rule_only", "rl_plus_interlock"):
        collisions = 0
        detours: List[float] = []
        latencies_ms: List[float] = []
        interlock_count = 0
        total_steps = 0

        for ep in range(episodes):
            env = AirAvoidanceEnv(safety_km=safety_km, use_hard_interlock=True)
            obs, _ = env.reset(seed=base_seed + ep)
            done = False
            ep_info: Dict[str, Any] = {}

            while not done:
                total_steps += 1
                if mode == "rule_only":
                    t0 = time.perf_counter()
                    rule_dh, rule_ds, triggered = compute_rule_evasion(
                        env.ownship, env.intruders, safety_km
                    )
                    if triggered:
                        action = np.array(
                            [rule_dh / MAX_DELTA_HEADING_DEG, rule_ds / MAX_DELTA_SPEED_MPS],
                            dtype=np.float32,
                        )
                    else:
                        action = _goal_seeking_action(env)
                    latencies_ms.append((time.perf_counter() - t0) * 1000.0)
                else:
                    t0 = time.perf_counter()
                    ort_out = session.run(None, {input_name: obs.reshape(1, -1)})[0][0]
                    latencies_ms.append((time.perf_counter() - t0) * 1000.0)
                    action = np.asarray(ort_out, dtype=np.float32)

                obs, _, terminated, truncated, ep_info = env.step(action)
                if ep_info.get("interlock_active"):
                    interlock_count += 1
                done = terminated or truncated

            if ep_info.get("collision"):
                collisions += 1
            detour = max(0.0, ep_info["total_distance_km"] - ep_info["straight_line_km"])
            detours.append(detour)

        p95_ms = float(np.percentile(latencies_ms, 95)) if latencies_ms else 0.0
        results[mode] = {
            "collision_rate": collisions / episodes,
            "collisions": collisions,
            "avg_detour_km": round(float(np.mean(detours)), 4),
            "p95_inference_ms": round(p95_ms, 4),
            "interlock_rate": round(interlock_count / max(1, total_steps), 4),
        }

    ARTIFACTS_DIR.mkdir(parents=True, exist_ok=True)
    report_path.write_text(json.dumps(results, indent=2), encoding="utf-8")
    return results


if __name__ == "__main__":
    summary = run_benchmark()
    print(json.dumps(summary, indent=2))
