"""Gymnasium environment for RL collision avoidance with fixed I/O contract."""

from __future__ import annotations

import math
from typing import Any, Dict, List, Optional, Tuple

import gymnasium as gym
import numpy as np
from gymnasium import spaces

from rl.config import (
    ACT_DIM,
    COLLISION_KM,
    DEFAULT_SAFETY_KM,
    DT_SEC,
    FEATURES_PER_AIRCRAFT,
    K_NEAREST,
    MAX_DELTA_HEADING_DEG,
    MAX_DELTA_SPEED_MPS,
    MAX_OWN_SPEED_MPS,
    MAX_RANGE_KM,
    MAX_REL_SPEED_MPS,
    MIN_OWN_SPEED_MPS,
    OBS_DIM,
)
from rl.cpa import AircraftState, clamp_action, compute_rule_evasion


class AirAvoidanceEnv(gym.Env):
    """2D airspace navigation & collision avoidance environment.

    Observation: 28-dim float32 vector (K=5 nearest aircraft relative vectors + ownship state).
    Action: 2-dim float32 vector in [-1, 1] -> (delta_heading, delta_speed) clamped to limits.
    """

    metadata = {"render_modes": []}

    def __init__(
        self,
        safety_km: float = DEFAULT_SAFETY_KM,
        num_intruders: int = 8,
        max_steps: int = 120,
        use_hard_interlock: bool = True,
    ) -> None:
        super().__init__()
        self.safety_km = safety_km
        self.num_intruders = num_intruders
        self.max_steps = max_steps
        self.use_hard_interlock = use_hard_interlock

        self.observation_space = spaces.Box(
            low=-1.0, high=1.0, shape=(OBS_DIM,), dtype=np.float32
        )
        self.action_space = spaces.Box(
            low=-1.0, high=1.0, shape=(ACT_DIM,), dtype=np.float32
        )

        self._rng = np.random.default_rng(42)
        self.ownship = AircraftState(0.0, 0.0, 0.0, 220.0)
        self.goal_km = (0.0, 40.0)
        self.intruders: List[AircraftState] = []
        self.step_count = 0
        self.total_distance_km = 0.0
        self.prev_goal_dist_km = 40.0

    def reset(
        self,
        *,
        seed: Optional[int] = None,
        options: Optional[Dict[str, Any]] = None,
    ) -> Tuple[np.ndarray, Dict[str, Any]]:
        super().reset(seed=seed)
        if seed is not None:
            self._rng = np.random.default_rng(seed)

        self.step_count = 0
        self.total_distance_km = 0.0
        self.ownship = AircraftState(
            x_km=0.0,
            y_km=0.0,
            heading_deg=float(self._rng.uniform(-20.0, 20.0) % 360.0),
            speed_mps=float(self._rng.uniform(180.0, 250.0)),
        )
        goal_x = float(self._rng.uniform(-8.0, 8.0))
        goal_y = float(self._rng.uniform(30.0, 42.0))
        self.goal_km = (goal_x, goal_y)
        self.prev_goal_dist_km = math.hypot(goal_x, goal_y)

        self.intruders = []
        for i in range(self.num_intruders):
            # Mix crossing and head-on traffic
            if i < 2:
                ix = float(self._rng.uniform(-6.0, 6.0))
                iy = float(self._rng.uniform(12.0, 28.0))
                ihdg = float(self._rng.uniform(140.0, 220.0))
            else:
                ix = float(self._rng.uniform(-25.0, 25.0))
                iy = float(self._rng.uniform(-5.0, 40.0))
                ihdg = float(self._rng.uniform(0.0, 360.0))
            ispd = float(self._rng.uniform(150.0, 260.0))
            self.intruders.append(AircraftState(ix, iy, ihdg, ispd))

        return self._get_obs(), {}

    def _get_obs(self) -> np.ndarray:
        obs = np.zeros(OBS_DIM, dtype=np.float32)
        ovx, ovy = self.ownship.velocity_km_per_sec()
        ovx_mps, ovy_mps = ovx * 1000.0, ovy * 1000.0

        # Sort intruders by Euclidean distance (simulating R-Tree nearest-K query)
        dists = []
        for intr in self.intruders:
            dx = intr.x_km - self.ownship.x_km
            dy = intr.y_km - self.ownship.y_km
            d = math.hypot(dx, dy)
            dists.append((d, dx, dy, intr))
        dists.sort(key=lambda t: t[0])

        for idx, (d, dx, dy, intr) in enumerate(dists[:K_NEAREST]):
            ivx, ivy = intr.velocity_km_per_sec()
            dvx_mps = ivx * 1000.0 - ovx_mps
            dvy_mps = ivy * 1000.0 - ovy_mps
            base = idx * FEATURES_PER_AIRCRAFT
            obs[base + 0] = float(np.clip(dx / MAX_RANGE_KM, -1.0, 1.0))
            obs[base + 1] = float(np.clip(dy / MAX_RANGE_KM, -1.0, 1.0))
            obs[base + 2] = float(np.clip(dvx_mps / MAX_REL_SPEED_MPS, -1.0, 1.0))
            obs[base + 3] = float(np.clip(dvy_mps / MAX_REL_SPEED_MPS, -1.0, 1.0))
            obs[base + 4] = float(np.clip(d / MAX_RANGE_KM, 0.0, 1.0))

        own_base = K_NEAREST * FEATURES_PER_AIRCRAFT
        rad = math.radians(self.ownship.heading_deg)
        obs[own_base + 0] = float(np.clip(self.ownship.speed_mps / MAX_OWN_SPEED_MPS, 0.0, 1.0))
        obs[own_base + 1] = float(math.sin(rad))
        obs[own_base + 2] = float(math.cos(rad))
        return obs

    def step(self, action: np.ndarray) -> Tuple[np.ndarray, float, bool, bool, Dict[str, Any]]:
        self.step_count += 1
        act = np.asarray(action, dtype=np.float32)
        rl_dh = float(act[0]) * MAX_DELTA_HEADING_DEG
        rl_ds = float(act[1]) * MAX_DELTA_SPEED_MPS
        dh, ds = clamp_action(rl_dh, rl_ds)

        interlock_active = False
        if self.use_hard_interlock:
            rule_dh, rule_ds, triggered = compute_rule_evasion(
                self.ownship, self.intruders, self.safety_km
            )
            if triggered:
                dh, ds = rule_dh, rule_ds
                interlock_active = True

        new_hdg = (self.ownship.heading_deg + dh) % 360.0
        new_spd = float(np.clip(self.ownship.speed_mps + ds, MIN_OWN_SPEED_MPS, MAX_OWN_SPEED_MPS))
        rad = math.radians(new_hdg)
        step_dist_km = (new_spd / 1000.0) * DT_SEC
        new_x = self.ownship.x_km + step_dist_km * math.sin(rad)
        new_y = self.ownship.y_km + step_dist_km * math.cos(rad)
        self.ownship = AircraftState(new_x, new_y, new_hdg, new_spd)
        self.total_distance_km += step_dist_km

        # Advance intruders
        next_intruders: List[AircraftState] = []
        min_dist = float("inf")
        for intr in self.intruders:
            irad = math.radians(intr.heading_deg)
            idist = (intr.speed_mps / 1000.0) * DT_SEC
            nx = intr.x_km + idist * math.sin(irad)
            ny = intr.y_km + idist * math.cos(irad)
            next_intruders.append(AircraftState(nx, ny, intr.heading_deg, intr.speed_mps))
            min_dist = min(min_dist, math.hypot(nx - new_x, ny - new_y))
        self.intruders = next_intruders

        goal_dist = math.hypot(self.goal_km[0] - new_x, self.goal_km[1] - new_y)
        progress = self.prev_goal_dist_km - goal_dist
        self.prev_goal_dist_km = goal_dist

        collision = min_dist < COLLISION_KM
        near_miss = min_dist < self.safety_km
        reached_goal = goal_dist < 2.0

        reward = progress * 2.0 - 0.05
        if near_miss:
            reward -= 2.0
        if collision:
            reward -= 100.0
        if reached_goal:
            reward += 50.0

        terminated = collision or reached_goal
        truncated = self.step_count >= self.max_steps

        info = {
            "collision": collision,
            "near_miss": near_miss,
            "reached_goal": reached_goal,
            "min_dist_km": min_dist,
            "interlock_active": interlock_active,
            "total_distance_km": self.total_distance_km,
            "straight_line_km": math.hypot(self.goal_km[0], self.goal_km[1]),
        }
        return self._get_obs(), float(reward), terminated, truncated, info
