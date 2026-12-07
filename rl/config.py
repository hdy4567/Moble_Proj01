"""Shared constants and path definitions for RL collision avoidance."""

from pathlib import Path

RL_DIR = Path(__file__).resolve().parent
REPO_ROOT = RL_DIR.parent
ARTIFACTS_DIR = RL_DIR / "artifacts"
ASSETS_MODELS_DIR = REPO_ROOT / "assets" / "models"
ONNX_MODEL_PATH = ASSETS_MODELS_DIR / "avoidance_policy.onnx"
EVAL_REPORT_PATH = ARTIFACTS_DIR / "eval_report.json"

# Fixed observation / action contract (must match C# AvoidanceEngine)
K_NEAREST: int = 5
FEATURES_PER_AIRCRAFT: int = 5
OWNSHIP_FEATURES: int = 3
OBS_DIM: int = K_NEAREST * FEATURES_PER_AIRCRAFT + OWNSHIP_FEATURES  # 28
ACT_DIM: int = 2  # (delta_heading_norm, delta_speed_norm)

# Normalization constants
MAX_RANGE_KM: float = 50.0
MAX_REL_SPEED_MPS: float = 500.0
MAX_OWN_SPEED_MPS: float = 350.0
MIN_OWN_SPEED_MPS: float = 60.0

# Physical actuator clamp limits per 100ms-equivalent control step
MAX_DELTA_HEADING_DEG: float = 15.0
MAX_DELTA_SPEED_MPS: float = 10.0

# Hard Interlock & CPA parameters
DEFAULT_SAFETY_KM: float = 5.0
MIN_SAFETY_KM: float = 1.0
MAX_SAFETY_KM: float = 50.0
COLLISION_KM: float = 1.5
CPA_LOOKAHEAD_SEC: float = 60.0
DT_SEC: float = 1.0  # Simulation step in seconds
