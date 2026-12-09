# App -> ArduPilot uplink end-to-end: SITL + the WinForms app ONLY (no sitl_fly_demo.py).
# Every flight command goes through the app (POST 127.0.0.1:18080/command, same parser as the chat box):
#   take-off -> GUIDED go-to -> RL (AUTO) target with velocity commands -> hold -> land.
# Evidence (timeline + summary JSON) goes to bench_out\uplink. Stops only what it started.
#   powershell -ExecutionPolicy Bypass -File scripts\run_uplink_e2e.ps1
param(
    [string]$Out = "",
    [switch]$Webots,            # also open the Mavic world (main 3D view + minimap) and capture it
    [string]$WebotsExe = "$env:LOCALAPPDATA\Programs\Webots\msys64\mingw64\bin\webots.exe"
)
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
if (-not $Out) { $Out = Join-Path $repo "bench_out\uplink" }
New-Item -ItemType Directory -Force $Out | Out-Null
$started = @()
$timeline = New-Object System.Collections.ArrayList
$t0 = Get-Date

function Write-Event($kind, $data) {
    $e = [ordered]@{ t = [math]::Round(((Get-Date) - $t0).TotalSeconds, 1); kind = $kind; data = $data }
    [void]$timeline.Add($e)
    Write-Host ("[{0,6}s] {1} {2}" -f $e.t, $kind, ($data | ConvertTo-Json -Compress -Depth 4))
}
function Send-Cmd($text) {
    $body = [Text.Encoding]::UTF8.GetBytes((@{ text = $text } | ConvertTo-Json -Compress))
    $r = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:18080/command" -Body $body -ContentType "application/json; charset=utf-8" -TimeoutSec 150
    Write-Event "command" ([ordered]@{ text = $text; reply = $r.reply })
    return $r.reply
}
function Get-Own {
    try { (Invoke-RestMethod -Uri "http://127.0.0.1:18080/aircraft/nearest" -TimeoutSec 3).own } catch { $null }
}
function Get-DistM($lat1, $lng1, $lat2, $lng2) {
    $r = 6371000.0; $p1 = $lat1 * [math]::PI / 180; $p2 = $lat2 * [math]::PI / 180
    $dp = $p2 - $p1; $dl = ($lng2 - $lng1) * [math]::PI / 180
    $a = [math]::Sin($dp / 2) * [math]::Sin($dp / 2) + [math]::Cos($p1) * [math]::Cos($p2) * [math]::Sin($dl / 2) * [math]::Sin($dl / 2)
    return 2 * $r * [math]::Asin([math]::Sqrt($a))
}
function Get-BearingDeg($lat1, $lng1, $lat2, $lng2) {
    $p1 = $lat1 * [math]::PI / 180; $p2 = $lat2 * [math]::PI / 180; $dl = ($lng2 - $lng1) * [math]::PI / 180
    $y = [math]::Sin($dl) * [math]::Cos($p2); $x = [math]::Cos($p1) * [math]::Sin($p2) - [math]::Sin($p1) * [math]::Cos($p2) * [math]::Cos($dl)
    return ([math]::Atan2($y, $x) * 180 / [math]::PI + 360) % 360
}
function Wait-Own([scriptblock]$cond, [int]$timeoutSec, [string]$what) {
    $until = (Get-Date).AddSeconds($timeoutSec)
    while ((Get-Date) -lt $until) {
        $o = Get-Own
        if ($o -and (& $cond $o)) { Write-Event "reached" ([ordered]@{ what = $what; own = $o }); return $o }
        Start-Sleep -Milliseconds 500
    }
    Write-Event "timeout" ([ordered]@{ what = $what; own = (Get-Own) })
    return $null
}

$summary = [ordered]@{}
try {
    # 1. SITL (serial0 -> 14550 = the app). No flight-demo script: the app is the only commander.
    $sitl = Start-Process powershell -ArgumentList "-ExecutionPolicy", "Bypass", "-File", "`"$repo\scripts\run_sitl_windows.ps1`"" `
        -PassThru -WindowStyle Minimized -RedirectStandardOutput "$Out\sitl.log"
    $started += $sitl
    # 2. app
    $exe = Join-Path $repo "bin\Debug\net6.0-windows\Moble_Proj01.exe"
    $env:MOBLE_NO_DEBUG_POPUP = "1"
    $app = Start-Process $exe -PassThru -WorkingDirectory (Split-Path $exe)
    $started += $app
    if ($Webots) {
        $env:MOBLE_WEBOTS_ARGS = "--k 8 --source shm"
        $wb = Start-Process $WebotsExe -ArgumentList "--mode=realtime", "--batch", "`"$repo\webots\worlds\moble_mavic.wbt`"" -PassThru
        $started += $wb
    }

    # 3. wait for the SITL link in the app
    $o = Wait-Own { param($o) $o.source -eq "SITL" -and [math]::Abs($o.lat) -gt 1 } 180 "app receives SITL with a GPS fix"
    if (-not $o) { throw "app never saw SITL" }
    $homeOwn = $o
    $summary.home = [ordered]@{ lat = $homeOwn.lat; lng = $homeOwn.lng; alt_msl = $homeOwn.alt_m }

    # 4. take-off 30 m (GUIDED -> ARM retried until the EKF is ready -> NAV_TAKEOFF)
    $summary.takeoff_reply = Send-Cmd "이륙 30"
    $o = Wait-Own { param($o) $o.alt_m -ge $homeOwn.alt_m + 27 } 90 "altitude +27 m"
    if ($o) { $summary.takeoff_drift_m = [math]::Round((Get-DistM $homeOwn.lat $homeOwn.lng $o.lat $o.lng), 1) }
    $summary.takeoff_ok = [bool]$o
    if ($o) { $summary.takeoff_alt_gain_m = [math]::Round($o.alt_m - $homeOwn.alt_m, 1) }

    # 5. GUIDED go-to ~200 m north (MANUAL mode = position target; the app starts in MANUAL, this keeps the step explicit)
    $summary.manual_reply_1 = Send-Cmd "수동"
    $gLat = [math]::Round($homeOwn.lat + 0.0018, 6); $gLng = $homeOwn.lng
    $summary.goto_reply = Send-Cmd "이동 $gLat $gLng"
    $o = Wait-Own { param($o) (Get-DistM $o.lat $o.lng $gLat $gLng) -lt 15 } 90 "within 15 m of go-to point"
    $summary.goto_ok = [bool]$o
    if ($o) { $summary.goto_final_err_m = [math]::Round((Get-DistM $o.lat $o.lng $gLat $gLng), 1) }

    # 6. AUTO: RL drives with velocity+yaw commands toward a target 3 km east (outside the engine's 2 km goal radius)
    $summary.auto_reply = Send-Cmd "자동"
    $o = Get-Own
    $tLat = [math]::Round($o.lat, 6); $tLng = [math]::Round($o.lng + 0.034, 6)
    $summary.rl_target_reply = Send-Cmd "이동 $tLat $tLng"
    $d0 = Get-DistM $o.lat $o.lng $tLat $tLng
    $samples = @()
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep 1
        $s = Get-Own
        if ($s) { $samples += [pscustomobject]@{ lat = $s.lat; lng = $s.lng; spd = $s.speed_mps; hdg = $s.heading_deg } }
    }
    $last = $samples[-1]; $mid = $samples[[int]($samples.Count / 2)]
    $d1 = Get-DistM $last.lat $last.lng $tLat $tLng
    $summary.rl = [ordered]@{
        target_dist_start_m = [math]::Round($d0, 0); target_dist_after_40s_m = [math]::Round($d1, 0)
        closed_m = [math]::Round($d0 - $d1, 0)
        mean_speed_last_20s_mps = [math]::Round((($samples | Select-Object -Last 20 | Measure-Object spd -Average).Average), 2)
        track_deg_last_20s = [math]::Round((Get-BearingDeg $mid.lat $mid.lng $last.lat $last.lng), 1)
        bearing_to_target_deg = [math]::Round((Get-BearingDeg $last.lat $last.lng $tLat $tLng), 1)
    }
    Write-Event "rl_result" $summary.rl

    # 6b. AUTO arrival with the drone profile: a goal ~150 m away must be reached and held (aircraft radius was 2 km)
    $o = Get-Own
    $aLat = [math]::Round($o.lat + 0.00135, 6); $aLng = [math]::Round($o.lng, 6)
    $summary.arrive_target_reply = Send-Cmd "이동 $aLat $aLng"
    $a0 = Get-DistM $o.lat $o.lng $aLat $aLng
    $tArr = Get-Date
    $arr = Wait-Own { param($o) (Get-DistM $o.lat $o.lng $aLat $aLng) -lt 15 } 90 "AUTO arrival within 15 m"
    $arriveSec = [math]::Round(((Get-Date) - $tArr).TotalSeconds, 1)
    Start-Sleep 10
    $h = Get-Own
    $summary.arrive = [ordered]@{
        start_dist_m = [math]::Round($a0, 0); reached = [bool]$arr; time_s = $arriveSec
        dist_10s_after_m = [math]::Round((Get-DistM $h.lat $h.lng $aLat $aLng), 1); speed_10s_after_mps = [math]::Round($h.speed_mps, 2)
    }
    Write-Event "arrive_result" $summary.arrive

    # 7. MANUAL + hold (GUIDED position = here); RL stops sending, the vehicle stops
    $summary.manual_reply = Send-Cmd "수동"
    $summary.hold_reply = Send-Cmd "정지"
    Start-Sleep 8
    $o = Get-Own
    $summary.hold_speed_after_8s_mps = [math]::Round($o.speed_mps, 2)

    # 8. land
    $summary.land_reply = Send-Cmd "착륙"
    $o = Wait-Own { param($o) $o.alt_m -le $homeOwn.alt_m + 1.5 } 90 "landed (alt within 1.5 m of home)"
    $summary.land_ok = [bool]$o

    if ($Webots) { & "$repo\scripts\capture_windows.ps1" -Out "$Out\webots_uplink.png" | Out-Null }
}
finally {
    [IO.File]::WriteAllText("$Out\timeline.json", ($timeline | ConvertTo-Json -Depth 6))
    [IO.File]::WriteAllText("$Out\summary.json", ($summary | ConvertTo-Json -Depth 6))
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
