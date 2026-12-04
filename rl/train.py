"""Train PPO collision-avoidance policy and export to ONNX."""

from __future__ import annotations

import argparse
from pathlib import Path

import torch
import torch.nn as nn
from stable_baselines3 import PPO

from rl.config import ARTIFACTS_DIR, ASSETS_MODELS_DIR, OBS_DIM, ONNX_MODEL_PATH
from rl.env import AirAvoidanceEnv


class OnnxPolicyWrapper(nn.Module):
    """Wraps SB3 PPO policy actor to output deterministic clipped action in [-1, 1]."""

    def __init__(self, sb3_policy: nn.Module) -> None:
        super().__init__()
        self.mlp_extractor = sb3_policy.mlp_extractor
        self.action_net = sb3_policy.action_net

    def forward(self, obs: torch.Tensor) -> torch.Tensor:
        latent_pi, _ = self.mlp_extractor(obs)
        raw_action = self.action_net(latent_pi)
        return torch.clamp(raw_action, -1.0, 1.0)


def train_and_export(
    total_timesteps: int = 20_000,
    seed: int = 42,
    onnx_path: Path = ONNX_MODEL_PATH,
) -> Path:
    """Train PPO on AirAvoidanceEnv and export the policy to ONNX."""
    ARTIFACTS_DIR.mkdir(parents=True, exist_ok=True)
    ASSETS_MODELS_DIR.mkdir(parents=True, exist_ok=True)
    onnx_path.parent.mkdir(parents=True, exist_ok=True)

    env = AirAvoidanceEnv(use_hard_interlock=True)
    model = PPO(
        "MlpPolicy",
        env,
        seed=seed,
        n_steps=512,
        batch_size=64,
        learning_rate=3e-4,
        policy_kwargs={"net_arch": [64, 64]},
        verbose=0,
        device="cpu",
    )
    model.learn(total_timesteps=total_timesteps)
    model.save(str(ARTIFACTS_DIR / "ppo_avoidance.zip"))

    wrapper = OnnxPolicyWrapper(model.policy).eval().cpu()
    dummy_input = torch.zeros((1, OBS_DIM), dtype=torch.float32)

    torch.onnx.export(
        wrapper,
        dummy_input,
        str(onnx_path),
        export_params=True,
        opset_version=14,
        do_constant_folding=True,
        input_names=["obs"],
        output_names=["action"],
        dynamic_axes={"obs": {0: "batch_size"}, "action": {0: "batch_size"}},
        dynamo=False,
    )
    return onnx_path


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description="Train PPO and export ONNX policy.")
    parser.add_argument("--timesteps", type=int, default=20_000)
    parser.add_argument("--seed", type=int, default=42)
    args = parser.parse_args()
    out = train_and_export(total_timesteps=args.timesteps, seed=args.seed)
    print(f"Exported ONNX model to {out}")
