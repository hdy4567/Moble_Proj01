# ArduCopter SITL on plain Windows (no WSL): uses the official prebuilt Cygwin SITL binaries that
# Mission Planner uses (https://firmware.ardupilot.org/Tools/MissionPlanner/sitl/).
#   powershell -ExecutionPolicy Bypass -File scripts\run_sitl_windows.ps1
# MAVLink outputs:
#   SERIAL0 -> udp 127.0.0.1:14550  (Moble_Proj01 app: own aircraft)
#   SERIAL1 -> udp 127.0.0.1:14551  (scripts\sitl_fly_demo.py or a GCS such as Mission Planner / QGC)
param(
    [string]$HomeLocation = "37.5665,126.9780,30,0",   # lat,lng,alt(m),heading  (Seoul City Hall)
    [string]$Dir = "$env:LOCALAPPDATA\Moble_Proj01\sitl",
    [switch]$Wipe
)
$ErrorActionPreference = "Stop"
$base = "https://firmware.ardupilot.org/Tools/MissionPlanner/sitl"
$files = @("ArduCopter.elf", "cygatomic-1.dll", "cyggcc_s-1.dll", "cyggcc_s-seh-1.dll", "cyggomp-1.dll",
           "cygiconv-2.dll", "cygintl-8.dll", "cygquadmath-0.dll", "cygssp-0.dll", "cygstdc++-6.dll", "cygwin1.dll")
New-Item -ItemType Directory -Force $Dir | Out-Null
foreach ($f in $files) {
    # the .elf is a Cygwin PE executable; store it as .exe so Windows can start it directly
    $dst = Join-Path $Dir ($f -replace "\.elf$", ".exe")
    if (-not (Test-Path $dst)) {
        Write-Host "download $f"
        curl.exe -s -L -o $dst "$base/$([uri]::EscapeDataString($f))"
    }
}
$parm = Join-Path $Dir "copter.parm"
if (-not (Test-Path $parm)) {
    curl.exe -s -L -o $parm "https://raw.githubusercontent.com/ArduPilot/ardupilot/master/Tools/autotest/default_params/copter.parm"
}
$work = Join-Path $Dir "run"
New-Item -ItemType Directory -Force $work | Out-Null
$sitlArgs = @("--model", "quad", "--home", $HomeLocation, "--defaults", $parm,
          "--serial0", "udpclient:127.0.0.1:14550", "--serial1", "udpclient:127.0.0.1:14551", "-I0")
if ($Wipe) { $sitlArgs += "--wipe" }
Write-Host "ArduCopter SITL -> udp 14550 (app) / 14551 (demo/GCS). Ctrl+C to stop."
Push-Location $work
try { & (Join-Path $Dir "ArduCopter.exe") @sitlArgs } finally { Pop-Location }
