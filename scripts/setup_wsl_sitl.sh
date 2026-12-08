#!/usr/bin/env bash
# Build ArduCopter SITL inside WSL Ubuntu (run INSIDE WSL):
#   bash scripts/setup_wsl_sitl.sh
# Prerequisite on Windows (admin PowerShell, then reboot):  wsl --install -d Ubuntu
set -euo pipefail

ARDUPILOT_DIR="${ARDUPILOT_DIR:-$HOME/ardupilot}"
BRANCH="${ARDUPILOT_BRANCH:-Copter-4.6}"

sudo apt-get update
sudo apt-get install -y git python3 python3-pip python3-venv

if [ ! -d "$ARDUPILOT_DIR" ]; then
  git clone --recurse-submodules --branch "$BRANCH" --depth 1 --shallow-submodules \
    https://github.com/ArduPilot/ardupilot.git "$ARDUPILOT_DIR"
fi
cd "$ARDUPILOT_DIR"
git submodule update --init --recursive --depth 1

# official prerequisite script (installs toolchain, MAVProxy, pymavlink into ~/.local / venv)
Tools/environment_install/install-prereqs-ubuntu.sh -y
# shellcheck disable=SC1090
. ~/.profile || true

./waf configure --board sitl
./waf copter

echo
echo "Built: $ARDUPILOT_DIR/build/sitl/bin/arducopter"
echo "Run from Windows: powershell -ExecutionPolicy Bypass -File scripts\\run_sitl_wsl.ps1"
