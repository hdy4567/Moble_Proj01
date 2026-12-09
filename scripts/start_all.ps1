# Start everything for flying: ArduPilot SITL (if not already running) + the app as the compact minimap + Webots
# full screen as the main 3D view.
#   powershell -ExecutionPolicy Bypass -File scripts\start_all.ps1            # small minimap
#   powershell -ExecutionPolicy Bypass -File scripts\start_all.ps1 -Large     # large minimap
# Webots: --fullscreen (3D view fills the screen), --batch (no dialogs that wait for OK), --mode=realtime.
# The app: --minimap (starts as the compact minimap docked bottom-right) or --minimap-large.
# Keys (MANUAL): hold Space = climb (lifts off from the ground), X = descend/land, arrows = forward/back/yaw.
# A = AUTO (RL flies, and takes off by itself once a goal is set) <-> MANUAL.
param(
    [switch]$Large,
    [switch]$NoSitl,
    [string]$WebotsExe = "$env:LOCALAPPDATA\Programs\Webots\msys64\mingw64\bin\webots.exe"
)
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$started = @()

if (-not $NoSitl -and -not (Get-Process ArduCopter -ErrorAction SilentlyContinue)) {
    $sitl = Start-Process powershell -ArgumentList "-ExecutionPolicy", "Bypass", "-File", "`"$repo\scripts\run_sitl_windows.ps1`"" `
        -PassThru -WindowStyle Minimized
    $started += "SITL launcher $($sitl.Id)"
}

$exe = Join-Path $repo "bin\Debug\net6.0-windows\Moble_Proj01.exe"
if (-not (Test-Path $exe)) { throw "build first: dotnet build Moble_Proj01.csproj" }
$env:MOBLE_NO_DEBUG_POPUP = "1"
$app = Start-Process $exe -ArgumentList $(if ($Large) { "--minimap-large" } else { "--minimap" }) `
    -PassThru -WorkingDirectory (Split-Path $exe)
$started += "app $($app.Id)"

$env:MOBLE_WEBOTS_ARGS = "--k 8 --source shm"
$wb = Start-Process $WebotsExe -ArgumentList "--mode=realtime", "--fullscreen", "--batch", "`"$repo\webots\worlds\moble_mavic.wbt`"" -PassThru
Remove-Item Env:\MOBLE_WEBOTS_ARGS -ErrorAction SilentlyContinue
$started += "webots $($wb.Id)"

Write-Host ("started: " + ($started -join ", "))
