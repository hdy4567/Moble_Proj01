using System;
using System.Collections.Generic;
using Moble_Proj01.Data;

namespace Moble_Proj01.Services
{
    /// <summary>
    /// VIRTUAL TEST BED (가상 테스트베드): scripted aircraft spawned 1~3 km around the own drone so that
    /// practice / RL / OpenCV runs do not need to fly 20+ km to reach real OpenSky traffic.
    ///
    /// Self-contained and removable:
    ///   - this file (pure logic, no UI) + Form/MapView.Testbed.cs (glue) + three hook lines in MapView.cs
    ///     marked "VIRTUAL TESTBED HOOK". Delete those and the app is exactly as before.
    ///   - off by default. Enabled by env MOBLE_TESTBED=headon|crossing|overtake|mix or the chat command
    ///     "testbed &lt;scenario&gt;" ("testbed off" removes every virtual aircraft at once).
    ///
    /// Virtual aircraft are plain DTO_flight objects merged into the predicted set each tick, so the minimap,
    /// collision check, RL avoidance, nearest-K shared memory and the Webots 3D view all see them.
    /// Every id starts with "tb-" and every callsign with "TEST" so they are never mistaken for real traffic.
    /// </summary>
    public sealed class VirtualTestbed
    {
        public const string IdPrefix = "tb-";
        /// <summary>A virtual aircraft counts as a collision only inside this distance (legacy check uses ~33 km).</summary>
        public const double CollisionM = 50.0;
        public static readonly string[] Scenarios = { "headon", "crossing", "overtake", "mix" };

        /// <summary>One scripted aircraft: start offset from the anchor (bearing relative to own heading).</summary>
        public sealed record Actor(string Id, string Callsign, double RelBearingDeg, double DistM,
                                   double RelTrackDeg, double SpeedMps, double AltOffsetM);

        private readonly List<Actor> _actors = new();
        private double _lat0, _lng0, _alt0, _hdg0, _t0;

        public string? Scenario { get; private set; }
        public bool Active => Scenario != null;

        /// <summary>Actors of a scenario, relative to the own drone (bearing / track relative to own heading).</summary>
        public static List<Actor> Build(string scenario) => scenario switch
        {
            // 정면 접근: 3 km 앞에서 마주 보고 60 m/s
            "headon" => new() { new("tb-head01", "TESTHEAD", 0, 3000, 180, 60, 0) },
            // 측면 끼어들기: 오른쪽 앞 60° / 2.5 km 에서 왼쪽으로 가로지름 (앞 ~1.25 km 지점 통과)
            "crossing" => new() { new("tb-cros01", "TESTCROS", 60, 2500, 270, 50, 0) },
            // 추월: 1 km 뒤에서 같은 방향, 25 m/s, 30 m 위로 지나감
            "overtake" => new() { new("tb-ovtk01", "TESTOVTK", 180, 1000, 0, 25, 30) },
            // 혼합: 위 3개 + 왼쪽 앞 1.5 km 에서 천천히 반대로 지나가는 기체
            "mix" => new()
            {
                new("tb-head01", "TESTHEAD", 0, 3000, 180, 60, 0),
                new("tb-cros01", "TESTCROS", 60, 2500, 270, 50, 0),
                new("tb-ovtk01", "TESTOVTK", 180, 1000, 0, 25, 30),
                new("tb-slow01", "TESTSLOW", -45, 1500, 135, 15, -10),
            },
            _ => throw new ArgumentException($"unknown testbed scenario '{scenario}' (headon|crossing|overtake|mix)"),
        };

        /// <summary>Start (or restart) a scenario anchored at the own drone's current position and heading.</summary>
        public void Start(string scenario, double ownLat, double ownLng, double ownAltM, double ownHeadingDeg, double nowUnix)
        {
            var actors = Build(scenario.Trim().ToLowerInvariant());
            _actors.Clear();
            _actors.AddRange(actors);
            Scenario = scenario.Trim().ToLowerInvariant();
            _lat0 = ownLat; _lng0 = ownLng; _alt0 = Math.Max(30.0, ownAltM); _hdg0 = ownHeadingDeg; _t0 = nowUnix;
        }

        public void Stop()
        {
            Scenario = null;
            _actors.Clear();
        }

        /// <summary>Positions of every virtual aircraft at nowUnix (new objects each call, straight-line motion).</summary>
        public List<DTO_flight> Step(double nowUnix)
        {
            var list = new List<DTO_flight>(_actors.Count);
            if (!Active) return list;
            double dt = Math.Max(0.0, nowUnix - _t0);
            foreach (var a in _actors)
            {
                var (sLat, sLng) = DeadReckoning.Destination(_lat0, _lng0, Norm(_hdg0 + a.RelBearingDeg), a.DistM);
                double track = Norm(_hdg0 + a.RelTrackDeg);
                var (lat, lng) = DeadReckoning.Destination(sLat, sLng, track, a.SpeedMps * dt);
                double alt = _alt0 + a.AltOffsetM;
                list.Add(new DTO_flight
                {
                    icao24 = a.Id,
                    Callsign = a.Callsign,
                    Latitude = lat,
                    Longitude = lng,
                    TrueTrack = track,
                    Velocity = a.SpeedMps,
                    AltitudeM = alt,
                    TimePositionUnix = nowUnix,
                    SynthTempC = SyntheticTemperature.Compute(a.Id, alt, nowUnix),
                });
            }
            return list;
        }

        public static bool IsVirtual(string icao24) => icao24.StartsWith(IdPrefix, StringComparison.Ordinal);

        private static double Norm(double deg) => ((deg % 360.0) + 360.0) % 360.0;
    }
}
