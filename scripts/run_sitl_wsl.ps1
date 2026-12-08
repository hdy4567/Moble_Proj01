# Start ArduCopter SITL in WSL with sim_vehicle.py and send MAVLink to Windows.
#   powershell -ExecutionPolicy Bypass -File scripts\run_sitl_wsl.ps1
# WSL2 (NAT) traffic reaches Windows from the WSL virtual adapter, so start the app with
#   $env:MOBLE_MAVLINK_BIND = "0.0.0.0"
# (Windows Firewall may ask once to allow the app on private networks.)
param(
    [string]$Distro = "Ubuntu",
    [string]$Location = "37.5665,126.9780,30,0",
    [string]$ArduPilotDir = "~/ardupilot"
)
$ErrorActionPreference = "Stop"
# Windows host IP as seen from WSL2 = default gateway inside WSL
$winIp = (wsl -d $Distro -- bash -lc "ip route show default | awk '{print \`$3}'").Trim()
if (-not $winIp) { throw "could not determine Windows host IP from WSL" }
Write-Host "Windows host from WSL: $winIp  -> app udp 14550, demo/GCS udp 14551"
wsl -d $Distro -- bash -lc "cd $ArduPilotDir && Tools/autotest/sim_vehicle.py -v ArduCopter -f quad --custom-location=$Location --no-rebuild --out=udp:${winIp}:14550 --out=udp:${winIp}:14551"
