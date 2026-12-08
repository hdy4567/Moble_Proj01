# Webots nearest-K render benchmark: naive vs optimized for K=5, K=10 and "all" aircraft.
# Uses the deterministic synthetic source so every run sees the same traffic (no network / app needed).
#   powershell -ExecutionPolicy Bypass -File scripts\bench_webots.ps1 -AllCount 104 -Seconds 20 -Repeat 2
# Output: bench_out\webots_bench.jsonl (one JSON line per run) + screenshots in bench_out\shots\
param(
    [int]$AllCount = 100,      # "all aircraft" = number of aircraft currently in the OpenSky box
    [int]$Seconds = 20,
    [int]$Repeat = 2,
    [string]$Webots = "$env:LOCALAPPDATA\Programs\Webots\msys64\mingw64\bin\webots.exe"
)
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$world = Join-Path $repo "webots\worlds\moble_mavic_bench.wbt"
$out = Join-Path $repo "bench_out"
New-Item -ItemType Directory -Force (Join-Path $out "shots") | Out-Null
$jsonl = Join-Path $out "webots_bench.jsonl"

$configs = @()
foreach ($k in @(5, 10, $AllCount)) {
    foreach ($mode in @("naive", "optimized")) { $configs += [pscustomobject]@{ K = $k; Mode = $mode } }
}

foreach ($r in 1..$Repeat) {
    foreach ($c in $configs) {
        $label = "k$($c.K)_$($c.Mode)_r$r"
        $shot = (Join-Path $out "shots\$label.png") -replace '\\', '/'
        $naive = if ($c.Mode -eq "naive") { "--naive" } else { "" }
        $env:MOBLE_WEBOTS_ARGS = "--k $($c.K) --source synthetic:$AllCount $naive --bench $Seconds --label $label --bench-out $($jsonl -replace '\\','/') --screenshot $shot"
        Write-Host "== $label"
        # Webots prints harmless warnings (e.g. no OpenAL device) on stderr: do not let "Stop" abort the matrix
        $ErrorActionPreference = "Continue"
        & $Webots --mode=fast --stdout --stderr --batch $world 2>&1 | Select-String "BENCH|Error|Traceback" | ForEach-Object { Write-Host $_ }
        $ErrorActionPreference = "Stop"
    }
}
Remove-Item Env:\MOBLE_WEBOTS_ARGS
Write-Host "results -> $jsonl"
