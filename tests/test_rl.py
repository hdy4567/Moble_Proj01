"""RL collision avoidance regression, Hard Interlock, and ONNX latency tests."""

from __future__ import annotations

import time
import numpy as np
import onnxruntime as ort

from rl.config import (
    ACT_DIM,
    MAX_DELTA_HEADING_DEG,
    MAX_DELTA_SPEED_MPS,
    OBS_DIM,
    ONNX_MODEL_PATH,
)
from rl.cpa import AircraftState, clamp_action, compute_cpa, compute_rule_evasion
from rl.env import AirAvoidanceEnv
from rl.evaluate import run_benchmark


def test_env_contract_and_clamping() -> None:
    env = AirAvoidanceEnv()
    obs, _ = env.reset(seed=123)
    assert obs.shape == (OBS_DIM,)
    assert obs.dtype == np.float32
    assert np.all(obs >= -1.0) and np.all(obs <= 1.0)
    assert env.action_space.shape == (ACT_DIM,)

    dh, ds = clamp_action(99.0, -99.0)
    assert dh == MAX_DELTA_HEADING_DEG
    assert ds == -MAX_DELTA_SPEED_MPS


def test_hard_interlock_overrides_rl() -> None:
    env = AirAvoidanceEnv(safety_km=10.0, use_hard_interlock=True)
    env.reset(seed=42)
    # Place an intruder dangerously close head-on
    env.ownship = AircraftState(0.0, 0.0, 0.0, 220.0)
    env.intruders = [AircraftState(0.0, 3.0, 180.0, 220.0)]

    cpa = compute_cpa(env.ownship, env.intruders[0], safety_km=10.0)
    assert cpa.is_interlock_triggered is True

    rule_dh, _, triggered = compute_rule_evasion(env.ownship, env.intruders, safety_km=10.0)
    assert triggered is True
    assert rule_dh == MAX_DELTA_HEADING_DEG

    # Even if RL commands 0 turn (fly straight into intruder), Hard Interlock forces evasion
    _, _, _, _, info = env.step(np.array([0.0, 1.0], dtype=np.float32))
    assert info["interlock_active"] is True
    assert abs(env.ownship.heading_deg - MAX_DELTA_HEADING_DEG) < 1e-4


def test_onnx_inference_under_5ms() -> None:
    assert ONNX_MODEL_PATH.exists(), f"Missing ONNX model at {ONNX_MODEL_PATH}"
    session = ort.InferenceSession(str(ONNX_MODEL_PATH), providers=["CPUExecutionProvider"])
    input_name = session.get_inputs()[0].name
    dummy = np.zeros((1, OBS_DIM), dtype=np.float32)

    # Warmup
    session.run(None, {input_name: dummy})

    latencies = []
    for _ in range(50):
        t0 = time.perf_counter()
        out = session.run(None, {input_name: dummy})[0]
        latencies.append((time.perf_counter() - t0) * 1000.0)
        assert out.shape == (1, ACT_DIM)
        assert np.all(out >= -1.0) and np.all(out <= 1.0)

    p95 = float(np.percentile(latencies, 95))
    assert p95 < 5.0, f"p95 inference latency {p95:.3f}ms exceeded 5ms budget"


def test_100_episode_quantitative_benchmark(tmp_path) -> None:
    report_file = tmp_path / "eval_report.json"
    summary = run_benchmark(episodes=100, base_seed=1000, report_path=report_file)
    assert report_file.exists()
    assert summary["rl_plus_interlock"]["p95_inference_ms"] < 5.0
    assert summary["rl_plus_interlock"]["collision_rate"] <= summary["rule_only"]["collision_rate"]
