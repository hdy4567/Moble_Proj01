using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;

namespace Moble_Proj01.Services
{
    /// <summary>Keys held for manual flight (MANUAL mode): Space up, X down, ↑/↓ forward/back, ←/→ yaw.</summary>
    [Flags]
    public enum ManualKeys { None = 0, Up = 1, Down = 2, Forward = 4, Back = 8, YawLeft = 16, YawRight = 32 }

    public enum ManualNeed { None, Takeoff, Guided, Land }

    /// <summary>
    /// App -> ArduPilot uplink (the app is the brain, ArduPilot flies, Webots only draws).
    /// Uses the receiver's socket: frames go back to the endpoint the autopilot talks from.
    /// Everything goes through GUIDED mode:
    ///   take-off  = SET_MODE GUIDED -> ARM (retried until the EKF is ready) -> NAV_TAKEOFF
    ///   go to     = SET_POSITION_TARGET_GLOBAL_INT (position)
    ///   RL avoid  = SET_POSITION_TARGET_GLOBAL_INT (velocity + yaw), rate limited
    ///   land/RTL  = SET_MODE
    /// Safety: nothing is sent unless the autopilot heartbeat is fresh; altitude, speed and go-to distance are capped;
    /// RL velocity is only sent while armed, airborne and in GUIDED (it never arms or changes mode by itself).
    /// </summary>
    public sealed class ArduPilotCommander
    {
        private readonly MavlinkOwnshipReceiver _link;
        private readonly ConcurrentDictionary<ushort, TaskCompletionSource<byte>> _pendingAcks = new();
        private DateTime _lastVelocityUtc = DateTime.MinValue;
        // take-off guard: RL must not take over (vd = 0 would stop the climb) until the target altitude is reached
        private double _takeoffAltM;
        private DateTime _takeoffUntilUtc = DateTime.MinValue;
        public TimeSpan TakeoffGuardMax { get; set; } = TimeSpan.FromSeconds(60);

        public double MaxAltM { get; set; } = EnvDouble("MOBLE_SITL_MAX_ALT_M", 120.0);
        public double MaxSpeedMps { get; set; } = EnvDouble("MOBLE_SITL_MAX_SPEED", 350.0);
        public double CruiseSpeedMps { get; set; } = EnvDouble("MOBLE_SITL_CRUISE", 220.0);
        public double MaxGotoKm { get; set; } = EnvDouble("MOBLE_SITL_MAX_GOTO_KM", 50.0);
        public double VelocityPeriodSec { get; set; } = 0.5;
        /// <summary>Drone-scale arrival radius (the RL engine's own "goal reached" is 2 km, built for aircraft).</summary>
        public double GoalReachedM { get; set; } = EnvDouble("MOBLE_SITL_GOAL_REACHED_M", 15.0);
        /// <summary>RL speed delta that maps to x0.5 / x1.5 cruise (profile MaxDeltaSpeedMps; drone 3 m/s).</summary>
        public double MaxDeltaSpeedMps { get; set; } = AvoidanceEngine.MaxDeltaSpeedMps;

        /// <summary>Take drone numbers from the profile unless the MOBLE_SITL_* env vars set them.</summary>
        public void ApplyProfile(AvoidanceProfile p)
        {
            if (Environment.GetEnvironmentVariable("MOBLE_SITL_GOAL_REACHED_M") == null) GoalReachedM = p.GoalReachedKm * 1000.0;
            if (Environment.GetEnvironmentVariable("MOBLE_SITL_CRUISE") == null) CruiseSpeedMps = p.CruiseSpeedMps;
            MaxDeltaSpeedMps = p.MaxDeltaSpeedMps;
        }
        public TimeSpan AckTimeout { get; set; } = TimeSpan.FromSeconds(3);
        public TimeSpan ArmTimeout { get; set; } = TimeSpan.FromSeconds(60);
        public TimeSpan ModeTimeout { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>Human-readable log lines ("[AP] ..."), raised on a background thread.</summary>
        public event Action<string>? Log;

        public long VelocityCommandsSent { get; private set; }

        public ArduPilotCommander(MavlinkOwnshipReceiver link)
        {
            _link = link;
            _link.CommandAcked += OnAck;
            _link.StatusText += (sev, text) => Log?.Invoke($"[AP] {text}");
        }

        public bool CanCommand => _link.CanCommand;

        private void OnAck(ushort command, byte result)
        {
            if (_pendingAcks.TryRemove(command, out var tcs)) tcs.TrySetResult(result);
        }

        // ------------------------------------------------------------------ primitives

        /// <summary>Send COMMAND_LONG and wait for its COMMAND_ACK (retried once). Null = no ACK.</summary>
        public async Task<byte?> CommandAsync(ushort command, float p1 = 0, float p7 = 0)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var tcs = new TaskCompletionSource<byte>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingAcks[command] = tcs;
                if (!_link.Send(MavlinkCodec.CommandLong(_link.NextSeq(), _link.AutopilotSysId, 1, command, p1: p1, p7: p7)))
                {
                    _pendingAcks.TryRemove(command, out _);
                    return null;
                }
                var done = await Task.WhenAny(tcs.Task, Task.Delay(AckTimeout)).ConfigureAwait(false);
                if (done == tcs.Task) return tcs.Task.Result;
                _pendingAcks.TryRemove(command, out _);
            }
            return null;
        }

        /// <summary>SET_MODE, then wait until the autopilot heartbeat reports that mode.</summary>
        public async Task<bool> SetModeAsync(uint mode)
        {
            if (_link.Latest?.CustomMode == mode) return true;
            var until = DateTime.UtcNow + ModeTimeout;
            DateTime nextSend = DateTime.MinValue;
            while (DateTime.UtcNow < until)
            {
                if (DateTime.UtcNow >= nextSend)
                {
                    if (!_link.Send(MavlinkCodec.SetMode(_link.NextSeq(), _link.AutopilotSysId, mode))) return false;
                    nextSend = DateTime.UtcNow.AddSeconds(1);
                }
                await Task.Delay(100).ConfigureAwait(false);
                if (_link.Latest?.CustomMode == mode) return true;
            }
            return false;
        }

        // ------------------------------------------------------------------ high-level commands (return a log line)

        // ------------------------------------------------------------------ manual stick (keys held = move)

        public double ManualSpeedMps { get; set; } = EnvDouble("MOBLE_SITL_MANUAL_SPEED", 5.0);
        public double ManualClimbMps { get; set; } = 2.5;
        public double ManualDescendMps { get; set; } = 1.5;
        public double ManualYawStepDeg { get; set; } = 30.0;   // yaw target = heading ± this while held (keeps turning)
        public double ManualTakeoffAltM { get; set; } = 2.5;    // Space on the ground: arm + lift to this, then climb while held
        public double ManualPeriodSec { get; set; } = 0.2;
        private bool _manualMoving;
        private DateTime _lastManualUtc = DateTime.MinValue;
        private ManualKeys _lastManualKeys;

        /// <summary>Held keys -> NED velocity + yaw. Forward/back along the heading, Space up, X down, ←/→ yaw.</summary>
        public static (double Vn, double Ve, double Vd, double YawDeg) ManualVelocity(
            ManualKeys k, double headingDeg, double relAltM, double speedMps, double climbMps, double descendMps,
            double yawStepDeg, double maxAltM)
        {
            int fwd = (k.HasFlag(ManualKeys.Forward) ? 1 : 0) - (k.HasFlag(ManualKeys.Back) ? 1 : 0);
            int up = (k.HasFlag(ManualKeys.Up) ? 1 : 0) - (k.HasFlag(ManualKeys.Down) ? 1 : 0);
            if (up > 0 && relAltM >= maxAltM) up = 0; // altitude cap
            int turn = (k.HasFlag(ManualKeys.YawRight) ? 1 : 0) - (k.HasFlag(ManualKeys.YawLeft) ? 1 : 0);
            double rad = headingDeg * Math.PI / 180.0;
            double vd = up > 0 ? -climbMps : up < 0 ? descendMps : 0.0;
            double yaw = ((headingDeg + turn * yawStepDeg) % 360.0 + 360.0) % 360.0;
            return (fwd * speedMps * Math.Cos(rad), fwd * speedMps * Math.Sin(rad), vd, yaw);
        }

        /// <summary>
        /// MANUAL mode stick: call every tick with the keys held now. Returns why nothing was sent (null = sent).
        /// It never arms or changes mode by itself; <paramref name="need"/> tells the caller which async step to run:
        /// Takeoff (Space on the ground), Guided (keys while in LAND/RTL/LOITER = pilot takes over), Land (X near the ground).
        /// Releasing every key sends one zero-velocity command, so the drone stops and holds where it is.
        /// </summary>
        public string? TrySendManual(ManualKeys keys, DateTime nowUtc, out ManualNeed need)
        {
            need = ManualNeed.None;
            var s = _link.Latest;
            if (!CanCommand || s == null) return "link";
            bool airborne = s.Armed && s.RelAltM >= 1.0;
            if (keys == ManualKeys.None)
            {
                if (!_manualMoving) return "idle";
                _manualMoving = false;
                _lastManualKeys = ManualKeys.None;
                if (!airborne || s.CustomMode != CopterMode.Guided) return "idle";
                return SendVelocity(0, 0, 0, s.HeadingDeg, nowUtc) ? null : "send"; // stop + hold here
            }
            if (!airborne)
            {
                if (keys.HasFlag(ManualKeys.Up)) need = ManualNeed.Takeoff;
                return "on ground";
            }
            if (TakeoffInProgress(s.RelAltM, nowUtc)) return "taking off";
            bool downOnly = keys.HasFlag(ManualKeys.Down) && !keys.HasFlag(ManualKeys.Up);
            if (downOnly && s.RelAltM < 1.5)
            {
                if (s.CustomMode != CopterMode.Land) need = ManualNeed.Land; // touch down + auto disarm
                return "landing";
            }
            if (s.CustomMode != CopterMode.Guided)
            {
                need = ManualNeed.Guided;
                return "not GUIDED";
            }
            // a change of the held set goes out at once (event); only repeats of the same set are rate limited
            if (keys == _lastManualKeys && (nowUtc - _lastManualUtc).TotalSeconds < ManualPeriodSec) return "rate";
            var (vn, ve, vd, yaw) = ManualVelocity(keys, s.HeadingDeg, s.RelAltM, Math.Min(ManualSpeedMps, MaxSpeedMps),
                ManualClimbMps, ManualDescendMps, ManualYawStepDeg, MaxAltM);
            if (!SendVelocity(vn, ve, vd, yaw, nowUtc)) return "send";
            _manualMoving = true;
            _lastManualKeys = keys;
            return null;
        }

        private bool SendVelocity(double vn, double ve, double vd, double yawDeg, DateTime nowUtc)
        {
            bool ok = _link.Send(MavlinkCodec.PositionTargetGlobal(_link.NextSeq(), _link.AutopilotSysId, 1, MavlinkCodec.MaskVelocityYaw,
                0, 0, 0, vn: (float)vn, ve: (float)ve, vd: (float)vd, yawRad: (float)(yawDeg * Math.PI / 180.0)));
            if (ok) { _lastManualUtc = nowUtc; VelocityCommandsSent++; }
            return ok;
        }

        /// <summary>"up,fwd,left" (Webots keys:) -> flags. Unknown names are ignored.</summary>
        public static ManualKeys ParseManualKeys(string? csv)
        {
            var k = ManualKeys.None;
            foreach (var part in (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                k |= part.ToLowerInvariant() switch
                {
                    "up" => ManualKeys.Up, "down" => ManualKeys.Down, "fwd" => ManualKeys.Forward, "back" => ManualKeys.Back,
                    "left" => ManualKeys.YawLeft, "right" => ManualKeys.YawRight, _ => ManualKeys.None,
                };
            return k;
        }

        /// <summary>Status text for the flight indicator (display only).</summary>
        public static string FlightStateText(OwnshipState? s, bool linked)
        {
            if (!linked || s == null) return "SITL 미연결";
            if (!s.Armed) return "지상 · Space=이륙";
            if (s.RelAltM < 1.0) return s.CustomMode == CopterMode.Land ? "착지" : "시동 · 이륙 준비";
            return s.CustomMode switch
            {
                CopterMode.Land => $"착륙 중 {s.RelAltM:F0}m",
                CopterMode.Rtl => $"귀환 중 {s.RelAltM:F0}m",
                _ => $"비행 {s.RelAltM:F0}m {CopterMode.Name(s.CustomMode)}",
            };
        }

        public async Task<string> TakeoffAsync(double altM)
        {
            if (!CanCommand) return "SITL(ArduPilot) 미연결: 명령을 보내지 않았습니다.";
            double alt = Math.Clamp(altM, 2.0, MaxAltM);
            var s = _link.Latest;
            if (s != null && s.Armed && s.RelAltM > 1.0)
                return await GotoAsync(s.Lat, s.Lng, alt).ConfigureAwait(false); // already flying: change altitude

            if (!await SetModeAsync(CopterMode.Guided).ConfigureAwait(false))
                return "GUIDED 모드 전환 실패 (응답 없음).";

            // ARM: refused while the EKF/GPS is still initialising -> retry until ArmTimeout
            var until = DateTime.UtcNow + ArmTimeout;
            bool armed = _link.Latest?.Armed == true;
            while (!armed && DateTime.UtcNow < until)
            {
                byte? r = await CommandAsync(CopterMode.CmdArmDisarm, p1: 1).ConfigureAwait(false);
                if (r == 0)
                {
                    for (int i = 0; i < 30 && !armed; i++)
                    {
                        await Task.Delay(100).ConfigureAwait(false);
                        armed = _link.Latest?.Armed == true;
                    }
                }
                if (!armed) await Task.Delay(2000).ConfigureAwait(false);
            }
            if (!armed) return $"시동(ARM) 실패: {ArmTimeout.TotalSeconds:F0}초 안에 준비되지 않았습니다 (PreArm 메시지 확인).";

            byte? t = await CommandAsync(CopterMode.CmdNavTakeoff, p7: (float)alt).ConfigureAwait(false);
            if (t == 0) BeginTakeoffGuard(alt, DateTime.UtcNow);
            return t == 0
                ? $"이륙 명령 수락: 목표 고도 {alt:F0} m (GUIDED)."
                : $"이륙 명령 거부: {(t.HasValue ? CopterMode.ResultName(t.Value) : "ACK 없음")}.";
        }

        public async Task<string> LandAsync() =>
            !CanCommand ? "SITL(ArduPilot) 미연결: 명령을 보내지 않았습니다."
            : await SetModeAsync(CopterMode.Land).ConfigureAwait(false) ? "착륙(LAND) 모드로 전환했습니다." : "LAND 모드 전환 실패.";

        public async Task<string> RtlAsync() =>
            !CanCommand ? "SITL(ArduPilot) 미연결: 명령을 보내지 않았습니다."
            : await SetModeAsync(CopterMode.Rtl).ConfigureAwait(false) ? "귀환(RTL) 모드로 전환했습니다." : "RTL 모드 전환 실패.";

        /// <summary>Stop where we are: GUIDED position target = current position and altitude.</summary>
        public async Task<string> HoldAsync()
        {
            var s = _link.Latest;
            if (!CanCommand || s == null) return "SITL(ArduPilot) 미연결: 명령을 보내지 않았습니다.";
            if (!s.Armed || s.RelAltM < 1.0) return "비행 중이 아닙니다 (먼저 이륙).";
            if (!await SetModeAsync(CopterMode.Guided).ConfigureAwait(false)) return "GUIDED 모드 전환 실패.";
            SendPosition(s.Lat, s.Lng, s.RelAltM);
            return $"현재 위치에서 정지(호버링): 고도 {s.RelAltM:F0} m.";
        }

        public async Task<string> GotoAsync(double lat, double lng, double? altRelM = null)
        {
            var s = _link.Latest;
            if (!CanCommand || s == null) return "SITL(ArduPilot) 미연결: 명령을 보내지 않았습니다.";
            if (!s.Armed || s.RelAltM < 1.0) return "비행 중이 아닙니다: 먼저 '이륙'을 입력하세요.";
            double km = DeadReckoning.DistanceM(s.Lat, s.Lng, lat, lng) / 1000.0;
            if (km > MaxGotoKm) return $"이동 거부: {km:F1} km 는 상한 {MaxGotoKm:F0} km 를 넘습니다 (MOBLE_SITL_MAX_GOTO_KM).";
            double alt = Math.Clamp(altRelM ?? Math.Max(10.0, s.RelAltM), 2.0, MaxAltM);
            if (!await SetModeAsync(CopterMode.Guided).ConfigureAwait(false)) return "GUIDED 모드 전환 실패.";
            SendPosition(lat, lng, alt);
            return $"이동: ({lat:F5}, {lng:F5}) 고도 {alt:F0} m, 거리 {km:F2} km (GUIDED).";
        }

        private bool SendPosition(double lat, double lng, double altRel) =>
            _link.Send(MavlinkCodec.PositionTargetGlobal(_link.NextSeq(), _link.AutopilotSysId, 1, MavlinkCodec.MaskPositionOnly,
                (int)Math.Round(lat * 1e7), (int)Math.Round(lng * 1e7), (float)altRel));

        // ------------------------------------------------------------------ RL avoidance -> velocity

        /// <summary>
        /// RL output (heading/speed deltas, tuned for aircraft speeds) -> drone velocity command.
        /// Heading = current + delta; speed = cruise scaled by the speed delta (±MaxDeltaSpeedMps -> ×0.5..×1.5).
        /// </summary>
        public static (double HeadingDeg, double SpeedMps) VelocityFromAvoidance(
            double currentHeadingDeg, double deltaHeadingDeg, double deltaSpeedMps, double cruiseMps, double maxMps)
        {
            double h = ((currentHeadingDeg + deltaHeadingDeg) % 360.0 + 360.0) % 360.0;
            double scale = 1.0 + Math.Clamp(deltaSpeedMps / AvoidanceEngine.MaxDeltaSpeedMps, -1.0, 1.0) * 0.5;
            return (h, Math.Clamp(cruiseMps * scale, 0.0, maxMps));
        }

        /// <summary>Called after an accepted NAV_TAKEOFF: RL stays off until 90 % of the altitude or TakeoffGuardMax.</summary>
        public void BeginTakeoffGuard(double altM, DateTime nowUtc)
        {
            _takeoffAltM = altM;
            _takeoffUntilUtc = nowUtc + TakeoffGuardMax;
        }

        public bool TakeoffInProgress(double relAltM, DateTime nowUtc)
        {
            if (nowUtc >= _takeoffUntilUtc) return false;
            if (relAltM >= 0.9 * _takeoffAltM) { _takeoffUntilUtc = DateTime.MinValue; return false; }
            return true;
        }

        /// <summary>
        /// Send an RL velocity command if allowed; returns why nothing was sent (null when sent). Conditions:
        /// link up, armed, airborne (>2 m), GUIDED, take-off finished, and something to do — a goal is set or the
        /// hard interlock is active (a drone with no goal and no threat hovers; the engine itself always "cruises"
        /// because it was built for aircraft). Rate limited to 1/VelocityPeriodSec.
        /// </summary>
        public string? TrySendAvoidance(AvoidanceCommand cmd, DateTime nowUtc, bool hasGoal = true,
            double? goalLat = null, double? goalLng = null, bool trafficNear = true)
        {
            var s = _link.Latest;
            if (!CanCommand || s == null) return "link";
            if (!s.Armed || s.RelAltM < 2.0) return "not airborne";
            if (s.CustomMode != CopterMode.Guided) return "not GUIDED";
            if (TakeoffInProgress(s.RelAltM, nowUtc)) return "taking off";
            if (!hasGoal && !cmd.HardInterlockActive) return "no goal";
            if ((nowUtc - _lastVelocityUtc).TotalSeconds < VelocityPeriodSec) return "rate";

            double hdg, spd;
            if (goalLat.HasValue && goalLng.HasValue && !cmd.HardInterlockActive)
            {
                // goal-directed: heading is ABSOLUTE (bearing to the goal), the RL turn is only an offset while traffic is
                // near. Integrating "current + delta" made the drone circle: the aircraft-trained model outputs a steady
                // turn even with an empty sky.
                var (distM, bearing) = DistanceBearing(s.Lat, s.Lng, goalLat.Value, goalLng.Value);
                LastGoalDistM = distM;
                if (distM < GoalReachedM)
                {
                    _lastVelocityUtc = nowUtc;
                    SendPosition(goalLat.Value, goalLng.Value, s.RelAltM); // arrived: hold over the goal
                    LastRlSource = "GOAL_REACHED";
                    return null;
                }
                (hdg, spd) = GoalVelocity(bearing, distM, trafficNear ? cmd.DeltaHeadingDeg : 0.0, cmd.DeltaSpeedMps, CruiseSpeedMps, MaxSpeedMps, MaxDeltaSpeedMps);
            }
            else
            {
                if (cmd.ActiveSource == "GOAL_REACHED")
                {
                    _lastVelocityUtc = nowUtc;
                    SendPosition(s.Lat, s.Lng, s.RelAltM); // hold
                    return null;
                }
                (hdg, spd) = VelocityFromAvoidance(s.HeadingDeg, cmd.DeltaHeadingDeg, cmd.DeltaSpeedMps, CruiseSpeedMps, MaxSpeedMps);
            }
            double rad = hdg * Math.PI / 180.0;
            float vd = (float)HoldAltitudeVd(s.RelAltM, _takeoffAltM);
            bool ok = _link.Send(MavlinkCodec.PositionTargetGlobal(_link.NextSeq(), _link.AutopilotSysId, 1, MavlinkCodec.MaskVelocityYaw,
                0, 0, 0, vn: (float)(spd * Math.Cos(rad)), ve: (float)(spd * Math.Sin(rad)), vd: vd, yawRad: (float)rad));
            if (!ok) return "send";
            _lastVelocityUtc = nowUtc;
            VelocityCommandsSent++;
            LastRlHeadingDeg = hdg;
            LastRlSpeedMps = spd;
            LastRlSource = cmd.ActiveSource;
            return null;
        }

        /// <summary>Send a parabolic defense-intercept velocity command toward a waypoint.</summary>
        public string? TrySendDefenseVelocity(double headingDeg, double speedMps, double targetAltM, DateTime nowUtc)
        {
            var s = _link.Latest;
            if (!CanCommand || s == null) return "link";
            if (!s.Armed || s.RelAltM < 2.0) return "not airborne";
            if (s.CustomMode != CopterMode.Guided) return "not GUIDED";
            if (TakeoffInProgress(s.RelAltM, nowUtc)) return "taking off";
            if ((nowUtc - _lastVelocityUtc).TotalSeconds < VelocityPeriodSec) return "rate";

            double rad = headingDeg * Math.PI / 180.0;
            double spd = Math.Clamp(speedMps, 0.0, MaxSpeedMps);
            float vd = (float)HoldAltitudeVd(s.RelAltM, Math.Clamp(targetAltM, 2.0, MaxAltM));
            bool ok = _link.Send(MavlinkCodec.PositionTargetGlobal(_link.NextSeq(), _link.AutopilotSysId, 1, MavlinkCodec.MaskVelocityYaw,
                0, 0, 0, vn: (float)(spd * Math.Cos(rad)), ve: (float)(spd * Math.Sin(rad)), vd: vd, yawRad: (float)rad));
            if (!ok) return "send";
            _lastVelocityUtc = nowUtc;
            VelocityCommandsSent++;
            LastRlHeadingDeg = headingDeg;
            LastRlSpeedMps = spd;
            LastRlSource = "DEFENSE";
            return null;
        }

        /// <summary>Hover in place at current position/altitude during Defense mode.</summary>
        public string? TrySendDefenseHold(DateTime nowUtc)
        {
            var s = _link.Latest;
            if (!CanCommand || s == null) return "link";
            if (!s.Armed || s.RelAltM < 2.0) return "not airborne";
            if (s.CustomMode != CopterMode.Guided) return "not GUIDED";
            if ((nowUtc - _lastVelocityUtc).TotalSeconds < VelocityPeriodSec) return "rate";

            if (!SendPosition(s.Lat, s.Lng, s.RelAltM)) return "send";
            _lastVelocityUtc = nowUtc;
            LastRlSpeedMps = 0;
            LastRlSource = "DEFENSE_HOLD";
            return null;
        }

        public double LastRlHeadingDeg { get; private set; } = double.NaN;
        public double LastRlSpeedMps { get; private set; }
        public double LastGoalDistM { get; private set; } = double.NaN;
        public string LastRlSource { get; private set; } = "";

        /// <summary>Goal-directed drone velocity: bearing + RL offset, cruise scaled by the RL speed delta, slowing down near the goal.</summary>
        public static (double HeadingDeg, double SpeedMps) GoalVelocity(
            double bearingDeg, double distM, double rlOffsetDeg, double deltaSpeedMps, double cruiseMps, double maxMps,
            double maxDeltaSpeedMps = AvoidanceEngine.MaxDeltaSpeedMps)
        {
            double h = ((bearingDeg + Math.Clamp(rlOffsetDeg, -AvoidanceEngine.MaxDeltaHeadingDeg, AvoidanceEngine.MaxDeltaHeadingDeg)) % 360.0 + 360.0) % 360.0;
            double scale = 1.0 + Math.Clamp(deltaSpeedMps / Math.Max(1e-6, maxDeltaSpeedMps), -1.0, 1.0) * 0.5;
            double spd = Math.Clamp(cruiseMps * scale, 0.0, maxMps);
            spd = Math.Min(spd, Math.Max(1.0, distM / 4.0)); // brake over the last ~30 m
            return (h, spd);
        }

        /// <summary>
        /// Down velocity (NED, + = down): finish the climb to the take-off altitude if the drone is still below it,
        /// otherwise 0 (keep whatever height the pilot left it at — never pull it down).
        /// </summary>
        public static double HoldAltitudeVd(double relAltM, double cruiseAltM)
        {
            if (cruiseAltM <= 0 || relAltM >= cruiseAltM) return 0.0;
            return Math.Max(-2.0, (relAltM - cruiseAltM) * 0.5);
        }

        /// <summary>Flat-earth distance (m) and bearing (deg, 0 = north) — fine over the few km a drone flies.</summary>
        public static (double DistM, double BearingDeg) DistanceBearing(double lat1, double lng1, double lat2, double lng2)
        {
            double dy = (lat2 - lat1) * 111_320.0;
            double dx = (lng2 - lng1) * 111_320.0 * Math.Cos((lat1 + lat2) * 0.5 * Math.PI / 180.0);
            return (Math.Sqrt(dx * dx + dy * dy), (Math.Atan2(dx, dy) * 180.0 / Math.PI + 360.0) % 360.0);
        }

        private static double EnvDouble(string name, double fallback) =>
            double.TryParse(Environment.GetEnvironmentVariable(name), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double v) && v > 0 ? v : fallback;
    }
}
