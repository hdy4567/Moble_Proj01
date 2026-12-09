using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;

namespace Moble_Proj01.Services
{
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
        public double MaxSpeedMps { get; set; } = EnvDouble("MOBLE_SITL_MAX_SPEED", 12.0);
        public double CruiseSpeedMps { get; set; } = EnvDouble("MOBLE_SITL_CRUISE", 8.0);
        public double MaxGotoKm { get; set; } = EnvDouble("MOBLE_SITL_MAX_GOTO_KM", 50.0);
        public double VelocityPeriodSec { get; set; } = 0.5;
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

        /// <summary>
        /// Space bar = one-key take-off / land toggle.
        /// On the ground (or no state yet) -> Takeoff; airborne -> Land; already landing (LAND mode, still in the air)
        /// -> Takeoff again (climbs back to the take-off altitude in GUIDED, i.e. aborts the landing).
        /// </summary>
        public static FlightCommandKind SpaceAction(OwnshipState? s)
        {
            if (s == null || !s.Armed || s.RelAltM < 1.0) return FlightCommandKind.Takeoff;
            return s.CustomMode == CopterMode.Land ? FlightCommandKind.Takeoff : FlightCommandKind.Land;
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
        public string? TrySendAvoidance(AvoidanceCommand cmd, DateTime nowUtc, bool hasGoal = true)
        {
            var s = _link.Latest;
            if (!CanCommand || s == null) return "link";
            if (!s.Armed || s.RelAltM < 2.0) return "not airborne";
            if (s.CustomMode != CopterMode.Guided) return "not GUIDED";
            if (TakeoffInProgress(s.RelAltM, nowUtc)) return "taking off";
            if (!hasGoal && !cmd.HardInterlockActive) return "no goal";
            if ((nowUtc - _lastVelocityUtc).TotalSeconds < VelocityPeriodSec) return "rate";

            if (cmd.ActiveSource == "GOAL_REACHED")
            {
                _lastVelocityUtc = nowUtc;
                SendPosition(s.Lat, s.Lng, s.RelAltM); // hold at the goal
                return null;
            }
            var (hdg, spd) = VelocityFromAvoidance(s.HeadingDeg, cmd.DeltaHeadingDeg, cmd.DeltaSpeedMps, CruiseSpeedMps, MaxSpeedMps);
            double rad = hdg * Math.PI / 180.0;
            bool ok = _link.Send(MavlinkCodec.PositionTargetGlobal(_link.NextSeq(), _link.AutopilotSysId, 1, MavlinkCodec.MaskVelocityYaw,
                0, 0, 0, vn: (float)(spd * Math.Cos(rad)), ve: (float)(spd * Math.Sin(rad)), vd: 0f, yawRad: (float)rad));
            if (!ok) return "send";
            _lastVelocityUtc = nowUtc;
            VelocityCommandsSent++;
            return null;
        }

        private static double EnvDouble(string name, double fallback) =>
            double.TryParse(Environment.GetEnvironmentVariable(name), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double v) && v > 0 ? v : fallback;
    }
}
