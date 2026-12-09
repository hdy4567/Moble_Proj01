# One program: starts ONLY the app with --all. The app itself starts ArduPilot SITL and Webots
# (--mode=realtime --fullscreen --batch) if they are not running yet, plus the chatbot server, and puts them all in
# a Windows Job Object: closing the app (or killing it) closes SITL, Webots and the chatbot too.
# A second app instance is not started (the running one is brought to the front).
#   powershell -ExecutionPolicy Bypass -File scripts\start_all.ps1            # small minimap
#   powershell -ExecutionPolicy Bypass -File scripts\start_all.ps1 -Large     # large minimap
# Same as running:  bin\Debug\net6.0-windows\Moble_Proj01.exe --all
# Keys (MANUAL): hold Space = climb (lifts off from the ground), X = descend/land, arrows = forward/back/yaw.
# A = AUTO (RL flies to the goal, takes off by itself once a goal is set) <-> MANUAL.
param([switch]$Large)
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $repo "bin\Debug\net6.0-windows\Moble_Proj01.exe"
if (-not (Test-Path $exe)) { throw "build first: dotnet build Moble_Proj01.csproj" }
$env:MOBLE_NO_DEBUG_POPUP = "1"
$appArgs = @("--all")
if ($Large) { $appArgs += "--minimap-large" }
$app = Start-Process $exe -ArgumentList $appArgs -PassThru -WorkingDirectory (Split-Path $exe)
Write-Host "started: app $($app.Id) (it starts SITL + Webots itself)"
