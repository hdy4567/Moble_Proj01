# Nearest-K 3D view, dead reckoning and SITL ownship

The Webots 3D view is the main screen. The WinForms G-map is a small minimap docked at the
bottom-right of the Webots 3D view, like a game minimap. The own aircraft comes from ArduPilot SITL
over MAVLink. The arrow keys remain only as a fallback when no SITL is connected.

![Webots main view with the G-map minimap](img/e2e_webots_minimap.jpg)

*End-to-end run: SITL drone (Mavic 2 PRO model) over the stock Webots Mavic world, the 8 nearest real
OpenSky aircraft as jet silhouettes coloured by SYNTHETIC temperature, and the G-map minimap at the
bottom-right.*

```
OpenSky (10 s) ──► DeadReckoning (100 ms) ──► RTree ──► NearestKSelector (K=5..10, hysteresis)
                                                    │
SITL ──MAVLink UDP 14550──► MavlinkOwnship ─────────┤
                                                    ▼
                     named shared memory "Moble_Proj01_NearestK" (seqlock)  +  GET :18080/aircraft/nearest
                                                    │
                                                    ▼
                         Webots supervisor (Python) ──► pooled jets in the Mavic world

chat box / POST :18080/command ──► FlightCommandParser ──► ArduPilotCommander ──MAVLink──► SITL (GUIDED)
RL avoidance (AUTO, goal set) ──────────────────────────────►┘   (velocity + yaw, 2 Hz)
```

Roles: the app is the brain, ArduPilot flies the drone, and Webots only draws.

## 1. Dead reckoning (`Services/DeadReckoning.cs`)

* Every 100 ms each aircraft is moved along a great circle from its last OpenSky fix
  (`time_position`, otherwise `last_contact`) using its speed and track. Altitude follows the vertical rate.
* When a new fix arrives, the shown position blends from the old prediction to the new track over
  2 s. A jump of more than 5 km snaps instead. Fixes older than the current one are ignored.
* An aircraft with no fix for 30 s is shown as STALE. After 90 s it is removed.
* Markers and the RTree both use the predicted positions.

### OpenSky quota guard (`Services/OpenSkyGate.cs`)

The app polls OpenSky for the whole Korea box every 10 s. Without an account, OpenSky counts the quota per IP, so
every app instance, script and manual request from this PC shares one daily budget. On 2026-12-09 the budget ran
out, and OpenSky answered 429 with `X-Rate-Limit-Retry-After-Seconds: 26413`. Since then:

* **429 back-off:** the retry wait from the server is written to
  `%LOCALAPPDATA%\Moble_Proj01\opensky_block.json`. Every instance and every restart reads it, and no request
  is sent until it has passed.
* **Account lock (default on):** requests are only sent with an OpenSky account, using OAuth2 client
  credentials from `OPENSKY_CLIENT_ID` / `OPENSKY_CLIENT_SECRET` in the environment. Without them nothing is
  sent and the chat log says why. `MOBLE_OPENSKY_ALLOW_ANONYMOUS=1` turns anonymous polling back on.
  Credentials are only read from the environment, never stored or logged.
* **One poller per PC:** the polling instance holds an exclusive lock file. A second app instance does not
  poll.
* **Offline testing:** `MOBLE_OPENSKY_REPLAY=<states.json>` replays a saved or synthetic response and never
  calls OpenSky.

## 2. Synthetic temperature (`Services/SyntheticTemperature.cs`, `sim3d/synth_temp.py`)

The temperature is **fake** and is labelled `SYNTH` in every place it appears: the tooltip, the JSON
`temp_label`, the shared-memory flag and the 3D colours. It is built from three parts:

* the ISA temperature at the aircraft's altitude;
* a per-aircraft hot spot of 20–60 °C, fixed by an FNV-1a hash of `icao24`;
* ±0.5 °C noise that changes once per second.

The C# and Python versions give the same value; a test checks this.

## 3. Nearest-K (`Services/NearestKSelector.cs`, `NearestSharedMemory.cs`)

* `MOBLE_NEAREST_K` sets K, from 5 to 10 (default 8).
* The selector searches the RTree with an expanding box, then queries again at the distance of the
  K-th aircraft.
* Hysteresis: a newcomer replaces a member only if it is more than 15 % closer. Each aircraft keeps
  a stable slot, so the 3D nodes are reused.
* The results are written to the Windows named shared memory `Moble_Proj01_NearestK`
  (header 128 B + 256 × 64 B records). A seqlock protects it: an odd sequence number means a write is
  in progress. Python reads it with `mmap(tagname=...)` (`sim3d/shm_reader.py`).
* The same data is served read-only as JSON at `GET http://127.0.0.1:18080/aircraft/nearest`,
  schema `moble.nearest.v1`. `tracked` is the number of aircraft currently tracked.

## 4. ArduPilot SITL ownship

The app decodes `HEARTBEAT`, `GLOBAL_POSITION_INT`, `ATTITUDE`, `SCALED_PRESSURE` and
`BATTERY_STATUS`/`SYS_STATUS` (MAVLink v1 and v2) on UDP `127.0.0.1:14550`. Override the address and
port with `MOBLE_MAVLINK_BIND` and `MOBLE_MAVLINK_PORT`. The app sends `REQUEST_DATA_STREAM` on the
first heartbeat. While SITL is connected, the arrow keys no longer move the own aircraft; the app flies it
through ArduPilot instead (below). If the link is silent for 3 s, the app falls back to keyboard control.

### Commanding ArduPilot from the app (`Services/ArduPilotCommander.cs`)

Commands go back over the same UDP socket, to the endpoint the autopilot talks from. The app sends them
as a ground station (system 255, component 190) and adds a GCS heartbeat at 1 Hz. Every command uses
GUIDED mode, and each step is confirmed by `COMMAND_ACK` or by the mode in the autopilot heartbeat.
ArduPilot `STATUSTEXT` messages (PreArm, Arming motors, …) appear in the chat log.

| Chat text (or `POST :18080/command {"text": ...}`) | What is sent |
| --- | --- |
| `이륙 [m]` / `takeoff [m]` (default 30 m) | `SET_MODE` GUIDED, then arm (retried while the EKF initialises), then `NAV_TAKEOFF` |
| `이동 <lat> <lng> [m]` / `이동 서울`, in MANUAL | `SET_POSITION_TARGET_GLOBAL_INT` (position) |
| `이동 …`, in AUTO | becomes the RL goal; the RL output is sent as velocity + yaw at 2 Hz |
| `정지` / `hold` | position target = current position (hover) |
| `착륙` / `land`, `귀환` / `복귀` / `rtl` | `SET_MODE` LAND or RTL |

Flight commands are handled by the app before the chatbot server, so they work offline too. Other text
goes to the chatbot as before.

The RL engine was built for aircraft: speeds of 60–350 m/s and a 2 km goal radius. Its output is
therefore mapped to drone speeds as follows:

* heading = current heading + the RL heading delta;
* speed = cruise 8 m/s × 0.5–1.5, following the RL speed delta, capped at 12 m/s.

Safety limits (environment variable in brackets):

* Nothing is sent unless the autopilot heartbeat is fresh (under 3 s).
* RL commands are sent only when the drone is armed, above 2 m and in GUIDED. RL never arms the drone or
  changes its mode, so a mode set by the pilot or ArduPilot (LAND, RTL, LOITER, …) is never overridden.
* RL is held off during take-off until 90 % of the target altitude, because its zero vertical speed would
  stop the climb.
* RL sends nothing when there is no goal and no hard interlock, so the drone hovers instead of cruising.
* Take-off altitude is capped at 120 m (`MOBLE_SITL_MAX_ALT_M`).
* Speed is capped at 12 m/s (`MOBLE_SITL_MAX_SPEED`); cruise speed is 8 m/s (`MOBLE_SITL_CRUISE`).
* A go-to farther than 50 km is refused (`MOBLE_SITL_MAX_GOTO_KM`).
* `POST /command` listens on 127.0.0.1 only and accepts at most 200 characters.

**Windows (tested):** runs the native ArduCopter SITL build (Cygwin). It downloads to
`%LOCALAPPDATA%\Moble_Proj01\sitl`, outside the repository.

```powershell
powershell -ExecutionPolicy Bypass -File scripts\run_sitl_windows.ps1        # serial0 -> 14550 (app), serial1 -> 14551
# the app flies it: type "이륙" in the chat box, or
Invoke-RestMethod -Method Post http://127.0.0.1:18080/command -ContentType "application/json; charset=utf-8" `
  -Body ([Text.Encoding]::UTF8.GetBytes('{"text":"이륙 30"}'))
# full check with the app as the only commander (no fly-demo script), evidence in bench_out\uplink
powershell -ExecutionPolicy Bypass -File scripts\run_uplink_e2e.ps1
```

Port 14551 stays free for a ground-station program (QGroundControl or Mission Planner) or for
`scripts/sitl_fly_demo.py`, which flies a test pattern on its own.

**Uplink run (2026-12-09, `run_uplink_e2e.ps1`, the app was the only commander):**

| Step | Result |
| --- | --- |
| `이륙 30` | accepted once the EKF was ready (33 s after the command), then +28.0 m in 16 s with 0 m horizontal drift |
| `수동`, then `이동` 200 m north | within 15 m of the point after 21.5 s (14.4 m) |
| `자동`, then `이동` with a goal 3 km east | over 40 s: closed 285 m at 7.22 m/s, track 88° against a goal bearing of 91.1° |
| `정지` | 0.15 m/s after 8 s |
| `착륙` | landed (back within 1.5 m of home altitude) after 31 s |

**WSL Ubuntu (scripts provided, not run here):** WSL needs a one-time install from an
administrator PowerShell, followed by a reboot:

```powershell
wsl --install -d Ubuntu
```

Then:

```powershell
wsl -d Ubuntu -- bash scripts/setup_wsl_sitl.sh      # builds ArduPilot into ~/ardupilot (not in this repo)
powershell -ExecutionPolicy Bypass -File scripts\run_sitl_wsl.ps1
```

## 5. Webots 3D view (`webots/`, `sim3d/`)

* **World:** `webots/worlds/moble_mavic.wbt` is the stock Webots `mavic_2_pro.wbt` (Apache-2.0). Its
  Mavic 2 PRO is the own drone, moved to the SITL position by the supervisor.
  `moble_mavic_bench.wbt` is the same world with an extra top camera, used for benchmarks.
* **Jet model:** `sim3d/jet_model.py` turns the G-map marker for other aircraft (`Resources/others.png`, a
  dark-grey F-35-like stealth fighter seen from above) into a game-style low-poly 3D jet, about 320 triangles:
  * a lofted, faceted fuselage (flat belly, chines, sloped top) with a pointed nose;
  * tapered wings and tailplanes with thickness (diamond airfoil) and twin fins canted 25°;
  * a dark-tinted canopy, side intakes and a single engine nozzle.

  Every part is a closed solid with outward faces, so back faces are culled and no part needs double-sided
  faces. The plan view follows the marker outline.
  * Base look: the marker palette (graphite body, near-black intakes and nozzle).
  * Temperature (SYNTH) is a secondary cue only: its colour is on the wing and tailplane leading-edge strips,
    the fin tips and the exhaust glow.
  * MID LOD (far): the flat marker silhouette in grey, with a thin temperature-coloured rim behind it. It is
    still tilted toward the camera like a billboard.
  * The own aircraft (white marker) is the Mavic drone and is unchanged.

  ![Before/after: NEAR jet close-up and top camera (MID)](img/marker_jet_before_after.png)
* **Scale rule** (`sim3d/scaling.py`): positions are converted to ENU relative to the own aircraft,
  then compressed:
  * horizontal: `d' = 20·ln(1 + d / 1 km)`;
  * vertical: `u' = 6·ln(1 + |u| / 500 m)`.

  Aircraft 2–100 km away therefore appear at 22–92 m, and are kept above the trees (z ≥ 25 m).
* **Colours** (`sim3d/colormap.py`, C# `ThermalColormap`): an HSV ramp from −40 °C (blue) to
  80 °C (red), applied to the SYNTH temperature.

Run it:

```powershell
# 3D only, deterministic synthetic traffic
$env:MOBLE_WEBOTS_ARGS = "--k 10 --source synthetic:100"
& "$env:LOCALAPPDATA\Programs\Webots\msys64\mingw64\bin\webots.exe" webots\worlds\moble_mavic.wbt
# everything: SITL + fly demo + app (minimap) + Webots, evidence in bench_out\e2e
powershell -ExecutionPolicy Bypass -File scripts\run_e2e.ps1 -Seconds 100 -K 8
```

Supervisor options:

| Option | Effect |
| --- | --- |
| `--k N` or `--k all` | number of aircraft to draw |
| `--source shm` (default) or `synthetic:N` | data source |
| `--naive` | baseline with no optimizations |
| `--free-cam` | leave the camera to the mouse instead of the chase camera |
| `--bench S`, `--screenshot`, `--duration` | used by the scripts |

The first load of the Mavic world downloads the stock PROTO assets (about 8 MB) into the Webots cache.
If the progress stays on "Downloading assets", restart Webots: the files already downloaded stay in
the cache.

### Minimap (`Services/MinimapDocker.cs`)

When a Webots window exists, the app window turns into a borderless 340×250 map. It is owned by the
Webots window (`GWLP_HWNDPARENT`), so it stays above Webots and minimises with it without being globally
TopMost. Every 250 ms it moves to the bottom-right of the largest visible Webots child window, which is
the 3D view.

The minimap draws:

* a ±35° forward wedge;
* thermal-coloured rings around the nearest-K aircraft.

Double-click the minimap to switch to the full window and back. `MOBLE_MINIMAP=0` turns the minimap off,
and `MOBLE_MINIMAP_SIZE=WxH` changes its size.

The minimap keeps every function of the full window (`Form/MapView.Compact.cs`):

* a top strip with the AUTO/MANUAL toggle, the flight state (display only: 지상, 비행 12m GUIDED,
  착륙 중 ...), CHAT and ⤢ (small ↔ large);
* small (340×250): a 2-line HUD (altitude, speed, heading, target, K / RL source or the manual keys);
* large (`MOBLE_MINIMAP_SIZE_LARGE`, default 640×470): the full 7-line HUD, with the chat panel on the
  right;
* the chat panel (log and input) works the same as in the full window, including flight commands.

`--minimap` (or `--minimap-large`) on the app command line starts it as the compact minimap right away; until
Webots is up it docks to the bottom-right of the screen. `scripts\start_all.ps1` starts SITL (if not running),
the app with `--minimap` and Webots with `--mode=realtime --fullscreen --batch` (`--batch` = no dialogs that
wait for OK).

### Flying: MANUAL = the pilot, AUTO = the RL autopilot

MANUAL (keys held = stick, release = stop and hold where it is; app window and Webots 3D view):

| Key (held) | Action |
| --- | --- |
| Space | climb 2.5 m/s. On the ground: GUIDED, arm, lift off to 2.5 m, then keeps climbing while held |
| X | descend 1.5 m/s. Below 1.5 m: LAND (touch down, auto disarm) |
| ↑ / ↓ | forward / back along the heading, 5 m/s (`MOBLE_SITL_MANUAL_SPEED`) |
| ← / → | yaw left / right |

One-shot keys: A AUTO ↔ MANUAL, H hold, R RTL, M or F2 minimap size, C chat.

* AUTO: only the RL autopilot flies. Once a goal is set and the drone is on the ground, it takes off to 30 m by
  itself, then RL flies to the goal. Pressing a flight key in AUTO hands control to the pilot (MANUAL), like
  stick override on a real drone.
* The commander never arms or changes mode by itself (`TrySendManual` returns what is needed: take-off,
  GUIDED or LAND); velocity is sent at 5 Hz, altitude is capped at `MOBLE_SITL_MAX_ALT_M`.
* App window: held keys are read with `GetAsyncKeyState` only while the app window is active and no text
  box has focus. Webots: the supervisor (`sim3d/keymap.py`) posts the held set as `keys:up,fwd` when it
  changes and every 0.3 s while held, from one ordered sender thread; the app drops it after 0.8 s, so a
  lost release cannot leave the drone moving. One-shot keys are posted as `key:<name>` on the key-down
  edge. Ctrl/Alt combinations (Webots shortcuts such as Ctrl+R) are ignored. Bench, capture and synthetic
  runs do not enable the keyboard.

Measured on SITL (2026-12-09, via `keys:` posts like the Webots view sends): Space held 4 s → +6.75 m, and
+3.7 m more in the 3 s after release while the climb decelerated; ↑ held 4 s → 5.02 m/s, 0.01 m/s 4 s after release.

### Resource-saving techniques (game style)

| Technique | Where |
| --- | --- |
| Object pooling: K jet nodes are imported once and reused through the C# slots | supervisor `PoolNode` |
| LOD: NEAR full jet below 40 m, MID flat silhouette, HIDDEN parked beyond 95 m (±4 m hysteresis) | `render_logic.lod_for` |
| MID billboard: the far silhouette is tilted toward the camera, so it is not seen edge-on | `render_logic.billboard_tilt` |
| Draw distance: fog 450 m plus far clip plane 2000 m | supervisor `DRAW_DIST`, `FAR_CLIP` |
| Time slicing: NEAR every step, MID every 2nd, HIDDEN every 8th | `UPDATE_PERIOD` |
| Dirty flags: a field is written only when its value changed past an epsilon | `_changed` |
| Render-side interpolation: velocity extrapolation with exponential smoothing (τ 0.25 s), fed by 10 Hz data | `RenderPlanner.plan` |
| Fade-in over 0.4 s, so newcomers do not pop in | `FADE_S` |
| Kinematic Pose nodes only: no Solid, physics or bounding object for the jets | `jet_model.aircraft_node` |
| Shadows off; forest density reduced from 0.01 to 0.003 (content budget) | supervisor scene setup |
| Minimap: the colour-matrix filter is skipped and the map repaints at 5 Hz | `KuzmoMapControl.FilterEnabled` |

## 6. Measurements

Produced by `scripts\bench_webots.ps1 -AllCount 88 -Seconds 20 -Repeat 2` on `moble_mavic_bench.wbt`,
run on this development PC on 2026-12-08. Each figure is the mean of 2 runs; the raw lines are in
`bench_out\webots_bench.jsonl`.

How the runs were set up:

* **Traffic:** deterministic synthetic traffic. "All" = 88 aircraft, the `tracked` count of the
  OpenSky box in the e2e run on the same day.
* **Mode:** Webots `--mode=fast`, so FPS = simulation steps per second (render included). Each run
  measures 20 s after a 5 s warm-up.
* **CPU:** the controller plus `webots-bin`, as a percentage of one core. On this 8-core machine,
  100 % equals one full core.
* **RAM:** peak RSS of the controller plus `webots-bin`.
* **Naive:** every technique is off: re-import all nodes on every data update, full jets, no
  LOD/time slicing/dirty flags, shadows on, full forest, no fog draw distance.

| K | Mode | FPS | CPU (% of one core) | RAM (MB) | Field writes in 20 s | Writes skipped (dirty / slice) |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 5 | naive | 7.7 | 70.5 | 3142 | 5 163 | 0 / 0 |
| 5 | optimized | **47.3** | **22.4** | 3126 | 3 273 | 17 078 / 1 693 |
| 10 | naive | 4.7 | 86.4 | 2937 | 6 050 | 0 / 0 |
| 10 | optimized | **46.5** | **23.4** | 3124 | 5 791 | 28 804 / 4 461 |
| 88 (all) | naive | 0.5 | 105.9 | n/a¹ | 5 940 | 0 / 0 |
| 88 (all) | optimized | **40.2** | **32.7** | 3182 | 16 445 | 161 152 / 48 070 |

¹ Below 1 step/s the 20-step RSS sampler never fired.

What the numbers show:

* Optimized vs naive is ×6 FPS at K=5, ×10 at K=10 and ×80 with all 88 aircraft.
* CPU drops by about two thirds.
* RAM stays about the same, because it is dominated by the stock world's textures, which both modes
  load.
* With all aircraft, LOD hides those beyond the draw distance: at most 69 of 88 were drawn at once.
* Nearest-K (5–10) plus the techniques stays near 47 FPS.

### Marker-style 3D jet: before / after (2026-12-09)

* **What changed:** only the jet model, from the flat thermal slab to the 3D marker jet. The comparison runs
  `moble_mavic_bench.wbt` with synthetic traffic (100 aircraft), optimized, `--mode=fast`, 20 s after a 5 s
  warm-up.
* **Runs:** 3 per row. Before and after were run back-to-back on the same machine, with nothing else running.
* **Why the FPS is higher than in the table above:** on 2026-12-08 other processes were running. Compare
  before and after within this table only.

| K | Model | FPS (mean of 3, range) | CPU (% of one core) | RAM (MB) |
| --- | --- | ---: | ---: | ---: |
| 5 | before (flat slab) | 90.5 (86.3–93.0) | 29.9 | 3126 |
| 5 | after (3D marker jet) | 100.3 (94.3–105.8) | 28.3 | 3069 |
| 10 | before (flat slab) | 86.7 (79.4–99.6) | 30.2 | 2971 |
| 10 | after (3D marker jet) | 83.1 (72.2–88.7) | 29.3 | 3086 |

There is no regression beyond the run-to-run spread: each "after" mean falls inside the "before" range for
the same K. The parts are merged per material, so the NEAR jet has 4 shapes instead of 5, at about 320
closed-solid triangles. The MID marker has 2 flat shapes instead of 1.

## 7. Tests

```powershell
dotnet test tests\Moble_Proj01.Tests\Moble_Proj01.Tests.csproj
python -m pytest tests -q
```

The tests cover:

* dead reckoning;
* synthetic temperature, checked against reference values shared by C# and Python;
* nearest-K selection and hysteresis;
* shared memory, including a Python cross-read and the half-written-block case;
* MAVLink frames, checked against pymavlink reference bytes;
* the uplink: command encoders against pymavlink bytes, COMMAND_ACK and STATUSTEXT parsing, the chat
  command parser, the RL-to-velocity mapping, `POST /command` with a UTF-8 Korean body, and a UDP
  loopback against a fake autopilot (mode change, ACK wait, the take-off, GUIDED and no-goal conditions,
  the go-to distance limit);
* the hotkeys: the Space take-off/land decision, the app key names, and the Webots key edges, Ctrl/Alt
  filtering and the `key:` POST;
* the thermal colormap and the minimap dock position;
* the scale rule, LOD, pooling, dirty flags, time slicing, fade-in and interpolation;
* the billboard tilt;
* the jet model's VRML validity.

## Virtual test bed (practice traffic, removable)

Real OpenSky traffic is usually 10–30 km away and much faster than the drone, so reaching it takes many minutes.
The virtual test bed spawns scripted aircraft 1–3 km around the own drone, anchored at its position and heading
when the scenario starts. Off by default.

| Scenario | Aircraft |
|---|---|
| `headon` | 3 km ahead, coming straight at the drone, 60 m/s |
| `crossing` | 2.5 km at 60° right, crossing right → left, 50 m/s |
| `overtake` | 1 km behind, same heading, 25 m/s, 30 m higher |
| `mix` | the three above + a slow aircraft 1.5 km front-left |

* Start: chat or `POST :18080/command` `testbed headon` (… `crossing`, `overtake`, `mix`), or env `MOBLE_TESTBED=mix`.
* Stop: `testbed off` removes every virtual aircraft at once. Running a scenario again restarts it from the current position.
* Virtual aircraft are ordinary `DTO_flight`s merged into the predicted set every tick, so the minimap, collision
  check, RL avoidance, nearest-K shared memory and the Webots 3D view all see them. Ids start with `tb-`, callsigns with `TEST`.
* **Removing it:** delete `Services/VirtualTestbed.cs`, `Form/MapView.Testbed.cs`,
  `tests/Moble_Proj01.Tests/VirtualTestbedTests.cs` and the three lines marked `VIRTUAL TESTBED HOOK` in `Form/MapView.cs`.