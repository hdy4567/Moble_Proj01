using System;
using System.Drawing;
using GMap.NET;
using Moble_Proj01.Data;
using Moble_Proj01.Services;

namespace Moble_Proj01.Form
{
    public enum FlightMode
    {
        Manual = 0,
        Auto = 1,
        Defense = 2
    }

    public partial class MapView
    {
        private FlightMode _flightMode = StartInAutoMode ? FlightMode.Auto : FlightMode.Manual;
        private readonly DefensePlanner _defensePlanner = new DefensePlanner();
        private DateTime _defenseTakeoffNextUtc = DateTime.MinValue;
        private DateTime _lastDefenseTickUtc = DateTime.MinValue;

        private void CycleFlightMode()
        {
            FlightMode next = _flightMode switch
            {
                FlightMode.Manual => FlightMode.Auto,
                FlightMode.Auto => FlightMode.Defense,
                _ => FlightMode.Manual
            };
            SetFlightMode(next);
        }

        private void SetFlightMode(FlightMode mode)
        {
            _flightMode = mode;
            _isAutoMode = mode == FlightMode.Auto;

            if (btnAutoMode != null)
            {
                btnAutoMode.Text = mode switch
                {
                    FlightMode.Auto => "MODE: AUTO (1)",
                    FlightMode.Defense => "MODE: DEFENSE (2)",
                    _ => "MODE: MANUAL (0)"
                };
                btnAutoMode.BackColor = mode switch
                {
                    FlightMode.Auto => Color.FromArgb(14, 165, 233),
                    FlightMode.Defense => Color.FromArgb(234, 88, 12),
                    _ => Color.FromArgb(71, 85, 105)
                };
            }

            if (mode == FlightMode.Defense)
            {
                _defensePlanner.Reset();
                _lastDefenseTickUtc = DateTime.UtcNow;
                AppendChatLineSafe("[DEFENSE] 방호 모드 전환: 가장 가까운 테스트베드 기체를 포물선 경로로 요격 후 제자리 정지합니다.");
            }

            _avoidanceEngine.TryUpdateParams(null, _isAutoMode ? AvoidanceMode.Auto : AvoidanceMode.Manual, out _);
            UpdateTelemetryHud();
        }

        /// <summary>
        /// Defense mode movement: intercepts the nearest testbed aircraft along a parabolic path,
        /// records the interception in <see cref="destroyedFlights"/> and <see cref="Score"/>,
        /// and hovers/stops in place.
        /// </summary>
        private void Defense_Move(ref double latitude, ref double longitude)
        {
            var now = DateTime.UtcNow;
            double dt = _lastDefenseTickUtc == DateTime.MinValue
                ? 0.1
                : Math.Clamp((now - _lastDefenseTickUtc).TotalSeconds, 0.02, 0.5);
            _lastDefenseTickUtc = now;

            _defensePlanner.MaxAltM = _commander.MaxAltM;
            double cruise = _commander.CruiseSpeedMps;
            var res = _defensePlanner.Step(latitude, longitude, _ownAltM, cruise, flight_Dict.Values, destroyedFlights);

            if (res.InterceptedTargetId != null)
            {
                flight_Dict.Remove(res.InterceptedTargetId);
                _tracker.Remove(res.InterceptedTargetId);
                destroyedFlights.Add(res.InterceptedTargetId);
                Score += 1;

                var root = new RTreeNode(new RTreeRect(-90, 90, -180, 180));
                foreach (var flight in flight_Dict.Values) root.Insert(flight);
                rtreeRoot = root;
                SyncMarkers();
                gMapControl1.Invalidate();

                AppendChatLineSafe($"[DEFENSE] 요격 완료 ({res.InterceptedTargetId}) → 제자리 정지 | Score: {Score}");

                if (_sitlActive) _commander.TrySendDefenseHold(now);
                else _ownSpeedMps = 0;

                UpdateTelemetryHud();
                return;
            }

            if (!res.HasTarget || res.ShouldHold)
            {
                if (_sitlActive) _commander.TrySendDefenseHold(now);
                else _ownSpeedMps = 0;
                UpdateTelemetryHud();
                return;
            }

            if (_sitlActive)
            {
                var s = _mavlink.Latest;
                if (s == null || !s.Armed || s.RelAltM < 1.0)
                {
                    if (!_flightKeyBusy && _commander.CanCommand && now >= _defenseTakeoffNextUtc)
                    {
                        _defenseTakeoffNextUtc = now.AddSeconds(30);
                        AppendChatLineSafe($"[DEFENSE] 자동 이륙 {AutoTakeoffAltM:F0} m 후 방호 기동 시작");
                        _ = RunAutoTakeoffAsync();
                    }
                    return;
                }
                _commander.TrySendDefenseVelocity(res.HeadingDeg, res.SpeedMps, res.WaypointAltM, now);
                UpdateTelemetryHud();
                return;
            }

            // Non-SITL 2D/3D fallback: step along the parabolic waypoint directly
            double rad = res.HeadingDeg * Math.PI / 180.0;
            double stepM = res.SpeedMps * dt;
            double cosLat = Math.Max(0.1, Math.Cos(latitude * Math.PI / 180.0));
            latitude += (stepM * Math.Cos(rad)) / 111111.0;
            longitude += (stepM * Math.Sin(rad)) / (111111.0 * cosLat);
            mainTrack = (float)res.HeadingDeg;
            _ownSpeedMps = res.SpeedMps;
            _ownAltM = res.WaypointAltM;
            gMapControl1.Position = new PointLatLng(latitude, longitude);
            _avoidanceEngine.UpdateWorldState(latitude, longitude, mainTrack, _ownSpeedMps, rtreeRoot);
            UpdateTelemetryHud();
            gMapControl1.Refresh();
        }
    }
}
