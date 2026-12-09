# Thermal sensor benchmark (coredocs 12.7-2..4): main Mavic world, deterministic synthetic traffic, no app needed.
#   FPS with the thermal camera ON vs OFF (--no-sensor) for K=5 and K=10, and detection metrics vs supervisor
#   ground truth (recall / precision per real range, bearing error, OpenCV time per frame).
#   powershell -ExecutionPolicy Bypass -File scripts\bench_sensor.ps1 -Seconds 20 -Repeat 2
# Output: bench_out\sensor\bench.jsonl (FPS) + bench_out\sensor\eval.jsonl (metrics)
param(
    [int]$Seconds = 20,
    [int]$Repeat = 2,
    [int]$Traffic = 100,
    [string]$Webots = "$env:LOCALAPPDATA\Programs\Webots\msys64\mingw64\bin\webots.exe"
)
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$world = Join-Path $repo "webots\worlds\moble_mavic.wbt"
$out = Join-Path $repo "bench_out\sensor"
New-Item -ItemType Directory -Force $out | Out-Null
$bench = ($out + "\bench.jsonl") -replace '\\', '/'
$eval = ($out + "\eval.jsonl") -replace '\\', '/'

foreach ($r in 1..$Repeat) {
    foreach ($k in @(5, 10)) {
        foreach ($cam in @("off", "on")) {
            $label = "k${k}_cam${cam}_r$r"
            $flag = if ($cam -eq "off") { "--no-sensor" } else { "" }
            $env:MOBLE_WEBOTS_ARGS = "--k $k --source synthetic:$Traffic $flag --bench $Seconds --label $label --bench-out $bench --sensor-eval $eval"
            Write-Host "== $label"
            $p = Start-Process $Webots -ArgumentList "--mode=fast", "--batch", "--minimize", "`"$world`"" -PassThru
            if (-not $p.WaitForExit(($Seconds + 90) * 1000)) {
                Write-Host "   timeout: stopping Webots"
                Get-Process webots-bin, webots -ErrorAction SilentlyContinue | Stop-Process -Force
            }
        }
    }
}
# range coverage: sparser traffic puts the nearest aircraft farther away, denser traffic closer (camera on, K=10)
foreach ($n in @(12, 400, 2000)) {
    $label = "range_n${n}_k10"
    $env:MOBLE_WEBOTS_ARGS = "--k 10 --source synthetic:$n --bench $Seconds --label $label --bench-out $bench --sensor-eval $eval"
    Write-Host "== $label"
    $p = Start-Process $Webots -ArgumentList "--mode=fast", "--batch", "--minimize", "`"$world`"" -PassThru
    if (-not $p.WaitForExit(($Seconds + 90) * 1000)) { Get-Process webots-bin, webots -ErrorAction SilentlyContinue | Stop-Process -Force }
}
Remove-Item Env:\MOBLE_WEBOTS_ARGS -ErrorAction SilentlyContinue
Write-Host "results -> $out"
