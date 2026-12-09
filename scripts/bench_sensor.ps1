# Thermal sensor benchmark - ONE light run per call (safe by default).
# 2026-12-09: back-to-back fast-mode Webots runs with the thermal camera hard-froze the PC (UHD 630; EventLog 6008 +
# Kernel-Power 41). So this script now:
#   - kills leftover Webots / ArduCopter first and refuses to run two Webots,
#   - runs exactly one configuration, realtime by default (-Fast to opt in),
#   - has a hard wall-clock limit (-LimitSec, default 60) and aborts early if free RAM < 1.5 GB or CPU > 90 % for 10 s,
#   - always cleans up its Webots on exit.
#   powershell -ExecutionPolicy Bypass -File scripts\bench_sensor.ps1 -K 10 -Camera on -Seconds 20
# Output: bench_out\sensor\bench.jsonl (FPS) + bench_out\sensor\eval.jsonl (detection metrics vs ground truth)
param(
    [int]$K = 10,
    [ValidateSet("on", "off")][string]$Camera = "on",
    [int]$Traffic = 100,
    [int]$Seconds = 20,
    [int]$LimitSec = 60,
    [switch]$Fast,
    [string]$Label = "",
    [string]$Webots = "$env:LOCALAPPDATA\Programs\Webots\msys64\mingw64\bin\webots.exe"
)
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$world = Join-Path $repo "webots\worlds\moble_mavic.wbt"
$out = Join-Path $repo "bench_out\sensor"
New-Item -ItemType Directory -Force $out | Out-Null
if (-not $Label) { $Label = "k${K}_cam${Camera}_n${Traffic}" }
if ($Seconds + 15 -gt $LimitSec) { $Seconds = [math]::Max(5, $LimitSec - 15) }

function Stop-Sims {
    Get-Process webots-bin, webots, ArduCopter -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep 3
}
Stop-Sims

$bench = ($out + "\bench.jsonl") -replace '\\', '/'
$eval = ($out + "\eval.jsonl") -replace '\\', '/'
$flag = if ($Camera -eq "off") { "--no-sensor" } else { "" }
$env:MOBLE_WEBOTS_ARGS = "--k $K --source synthetic:$Traffic $flag --bench $Seconds --label $Label --bench-out $bench --sensor-eval $eval"
$mode = if ($Fast) { "--mode=fast" } else { "--mode=realtime" }
Write-Host "== $Label ($mode, limit $LimitSec s)"
$cpu = New-Object System.Diagnostics.PerformanceCounter("Processor", "% Processor Time", "_Total")
$mem = New-Object System.Diagnostics.PerformanceCounter("Memory", "Available MBytes")
$hot = 0
$reason = "done"
try {
    $p = Start-Process $Webots -ArgumentList $mode, "--batch", "--minimize", "`"$world`"" -PassThru
    $t0 = Get-Date
    while (-not $p.HasExited) {
        Start-Sleep 1
        $c = $cpu.NextValue(); $m = $mem.NextValue()
        $hot = if ($c -gt 90) { $hot + 1 } else { 0 }
        if (((Get-Date) - $t0).TotalSeconds -gt $LimitSec) { $reason = "time limit"; break }
        if ($m -lt 1536) { $reason = "low memory ($([int]$m) MB free)"; break }
        if ($hot -ge 10) { $reason = "CPU > 90 % for 10 s"; break }
    }
}
finally {
    Stop-Sims
    Remove-Item Env:\MOBLE_WEBOTS_ARGS -ErrorAction SilentlyContinue
}
Write-Host "stopped: $reason -> $out"
