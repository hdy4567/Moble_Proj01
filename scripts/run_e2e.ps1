# End-to-end run: ArduCopter SITL (Windows build) + flight demo + WinForms app + Webots (main 3D view,
# G-map docked as minimap bottom-right). Collects screenshots/logs into -Out and stops what it started.
#   powershell -ExecutionPolicy Bypass -File scripts\run_e2e.ps1 -Seconds 120
param(
    [int]$Seconds = 120,
    [int]$K = 8,
    [string]$Out = "",
    [string]$Webots = "$env:LOCALAPPDATA\Programs\Webots\msys64\mingw64\bin\webots.exe"
)
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
if (-not $Out) { $Out = Join-Path $repo "bench_out\e2e" }
New-Item -ItemType Directory -Force $Out | Out-Null
$started = @()


try {
    # 1. SITL
    $sitl = Start-Process powershell -ArgumentList "-ExecutionPolicy","Bypass","-File","`"$repo\scripts\run_sitl_windows.ps1`"" `
        -PassThru -WindowStyle Minimized -RedirectStandardOutput "$Out\sitl.log"
    $started += $sitl
    # 2. app (own aircraft from SITL, nearest-K -> shared memory + 18080)
    $exe = Join-Path $repo "bin\Debug\net6.0-windows\Moble_Proj01.exe"
    if (-not (Test-Path $exe)) { dotnet build (Join-Path $repo "Moble_Proj01.csproj") -nologo -v q | Out-Null }
    $env:MOBLE_NO_DEBUG_POPUP = "1"
    $env:MOBLE_NEAREST_K = "$K"
    $app = Start-Process $exe -PassThru -WorkingDirectory (Split-Path $exe)
    $started += $app
    # 3. flight demo (GUIDED, arm, takeoff, square pattern)
    $fly = Start-Process python -ArgumentList "`"$repo\scripts\sitl_fly_demo.py`"","--minutes","$([math]::Ceiling($Seconds/60)+1)","--radius","120","--alt","30","--speed","8" `
        -PassThru -WindowStyle Hidden -RedirectStandardOutput "$Out\fly.log" -RedirectStandardError "$Out\fly.err"
    $started += $fly
    Start-Sleep 15
    # 4. Webots main view reading the shared memory
    $shot = ("$Out\webots_main.png") -replace '\\', '/'
    $env:MOBLE_WEBOTS_ARGS = "--k $K --source shm --duration $($Seconds + 30) --screenshot $shot"
    $wb = Start-Process $Webots -ArgumentList "--mode=realtime", "--stdout", "--stderr", "--batch", "`"$repo\webots\worlds\moble_mavic.wbt`"" `
        -PassThru -RedirectStandardOutput "$Out\webots.log" -RedirectStandardError "$Out\webots.err"
    $started += $wb

    $half = [math]::Max(20, [int]($Seconds / 2))
    Start-Sleep $half
    & "$repo\scripts\capture_windows.ps1" -Out "$Out\webots_with_minimap_mid.png" | Out-File "$Out\capture.log" -Append
    try { [IO.File]::WriteAllText("$Out\nearest.json", (Invoke-WebRequest -UseBasicParsing "http://127.0.0.1:18080/aircraft/nearest" -TimeoutSec 3).Content) } catch { "bridge error: $_" | Set-Content "$Out\nearest.json" }
    python -c "import sys,json; sys.path.insert(0, r'$repo'); from sim3d.shm_reader import SharedMemoryReader as R; s=R().read(); print(json.dumps({'seq': s.seq, 'k': s.k, 'own_source': s.own.source, 'own': [s.own.lat, s.own.lng, s.own.alt_m, s.own.heading_deg], 'baro_temp_c': s.own.temp_c, 'battery_v': s.own.battery_v, 'n': len(s.aircraft), 'first': s.aircraft[0].__dict__ if s.aircraft else None}, indent=1))" | Set-Content "$Out\shm_read.json" -Encoding utf8
    Start-Sleep ([math]::Max(5, $Seconds - $half - 15))
    & "$repo\scripts\capture_windows.ps1" -Out "$Out\webots_with_minimap_end.png" | Out-File "$Out\capture.log" -Append
    $wb.WaitForExit(60000) | Out-Null
}
finally {
    foreach ($p in $started) {
        try {
            if (-not $p.HasExited) {
                if ($p.MainWindowHandle -ne 0) { $p.CloseMainWindow() | Out-Null; $p.WaitForExit(5000) | Out-Null }
                if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
            }
        } catch {}
    }
    Get-Process ArduCopter -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "*Moble_Proj01\sitl*" } | Stop-Process -Force
    Remove-Item Env:\MOBLE_WEBOTS_ARGS -ErrorAction SilentlyContinue
    Write-Host "evidence -> $Out"
}
