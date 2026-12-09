using System;
using System.Collections.Generic;
using System.Linq;
using Moble_Proj01.Data;

namespace Moble_Proj01.Services
{
    public readonly record struct DefenseStepResult(
        bool HasTarget,
        string? TargetId,
        string? InterceptedTargetId,
        bool ShouldHold,
        double WaypointLat,
        double WaypointLng,
        double WaypointAltM,
        double HeadingDeg,
        double SpeedMps,
        double DistToTargetM);

    /// <summary>
    /// Computes a parabolic intercept trajectory toward the nearest active virtual testbed aircraft,
    /// triggers interception within <see cref="InterceptRadiusM"/>, and commands hover-in-place when
    /// an interception occurs or no targets remain.
    /// </summary>
    public sealed class DefensePlanner
    {
        public double InterceptRadiusM { get; set; } = VirtualTestbed.CollisionM;
        public double MinAltM { get; set; } = 15.0;
        public double MaxAltM { get; set; } = 120.0;

        private string? _targetId;
        private double _startLat;
        private double _startLng;
        private double _startAltM;
        private double _totalDistM;

        public string? CurrentTargetId => _targetId;

        public void Reset()
        {
            _targetId = null;
            _totalDistM = 0.0;
        }

        public DefenseStepResult Step(
            double ownLat,
            double ownLng,
            double ownAltM,
            double cruiseSpeedMps,
            IEnumerable<DTO_flight> flights,
            ISet<string> destroyedFlights)
        {
            DTO_flight? nearest = null;
            double nearestDistM = double.MaxValue;

            foreach (var f in flights)
            {
                if (!VirtualTestbed.IsVirtual(f.icao24)) continue;
                if (destroyedFlights.Contains(f.icao24)) continue;
                double d = DeadReckoning.DistanceM(ownLat, ownLng, f.Latitude, f.Longitude);
                if (d < nearestDistM)
                {
                    nearestDistM = d;
                    nearest = f;
                }
            }

            if (nearest == null)
            {
                Reset();
                return new DefenseStepResult(false, null, null, true, ownLat, ownLng, ownAltM, 0, 0, 0);
            }

            if (nearestDistM <= InterceptRadiusM)
            {
                string intercepted = nearest.icao24;
                Reset();
                return new DefenseStepResult(true, intercepted, intercepted, true, ownLat, ownLng, ownAltM, 0, 0, nearestDistM);
            }

            if (_targetId != nearest.icao24 || _totalDistM < 1.0)
            {
                _targetId = nearest.icao24;
                _startLat = ownLat;
                _startLng = ownLng;
                _startAltM = ownAltM;
                _totalDistM = Math.Max(nearestDistM, 1.0);
            }

            double t = Math.Clamp(1.0 - (nearestDistM / _totalDistM), 0.0, 1.0);
            double lookaheadDt = Math.Clamp(Math.Max(cruiseSpeedMps * 0.5, 40.0) / _totalDistM, 0.06, 0.25);
            double tNext = Math.Min(1.0, t + lookaheadDt);

            // Chord point between arc start and current target position
            double chordLat = _startLat + (nearest.Latitude - _startLat) * tNext;
            double chordLng = _startLng + (nearest.Longitude - _startLng) * tNext;

            // Parabolic lateral bow (4 * L * t * (1 - t)) perpendicular to the chord
            double lateralArcM = Math.Clamp(_totalDistM * 0.12, 15.0, 150.0);
            double parabolaFactor = 4.0 * tNext * (1.0 - tNext);
            double lateralOffsetM = lateralArcM * parabolaFactor;

            var (_, chordBearingDeg) = ArduPilotCommander.DistanceBearing(_startLat, _startLng, nearest.Latitude, nearest.Longitude);
            double perpRad = ((chordBearingDeg + 90.0) % 360.0) * Math.PI / 180.0;
            double cosLat = Math.Max(0.1, Math.Cos(chordLat * Math.PI / 180.0));
            double wpLat = chordLat + (lateralOffsetM * Math.Cos(perpRad)) / 111111.0;
            double wpLng = chordLng + (lateralOffsetM * Math.Sin(perpRad)) / (111111.0 * cosLat);

            // Parabolic vertical arc (4 * H * t * (1 - t))
            double targetAlt = Math.Clamp(nearest.AltitudeM > 1.0 ? nearest.AltitudeM : ownAltM, MinAltM, MaxAltM);
            double verticalArcM = Math.Clamp(_totalDistM * 0.08, 10.0, 50.0);
            double wpAltM = Math.Clamp(
                _startAltM + (targetAlt - _startAltM) * tNext + verticalArcM * parabolaFactor,
                MinAltM, MaxAltM);

            var (wpDistM, wpBearingDeg) = ArduPilotCommander.DistanceBearing(ownLat, ownLng, wpLat, wpLng);
            double speed = Math.Min(cruiseSpeedMps, Math.Max(1.0, nearestDistM / 2.0));

            return new DefenseStepResult(
                HasTarget: true,
                TargetId: nearest.icao24,
                InterceptedTargetId: null,
                ShouldHold: false,
                WaypointLat: wpLat,
                WaypointLng: wpLng,
                WaypointAltM: wpAltM,
                HeadingDeg: wpBearingDeg,
                SpeedMps: speed,
                DistToTargetM: nearestDistM);
        }
    }
}
