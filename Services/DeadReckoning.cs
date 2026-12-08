using System;
using System.Collections.Generic;
using Moble_Proj01.Data;

namespace Moble_Proj01.Services
{
    /// <summary>
    /// Dead reckoning (추측 항법) math. Pure functions, no UI / clock access, so they are unit-testable.
    /// Positions are WGS-84 lat/lng in degrees, treated on a sphere (mean radius) which is accurate to
    /// well under 0.5 % for the few-km extrapolations done between 10 s OpenSky polls.
    /// </summary>
    public static class DeadReckoning
    {
        public const double EarthRadiusM = 6371008.8;

        /// <summary>Great-circle destination from (lat,lng) after travelling distanceM along bearingDeg (0 = north, clockwise).</summary>
        public static (double Lat, double Lng) Destination(double latDeg, double lngDeg, double bearingDeg, double distanceM)
        {
            if (distanceM == 0) return (latDeg, lngDeg);
            double d = distanceM / EarthRadiusM;
            double th = bearingDeg * Math.PI / 180.0;
            double p1 = latDeg * Math.PI / 180.0;
            double l1 = lngDeg * Math.PI / 180.0;
            double sinP2 = Math.Sin(p1) * Math.Cos(d) + Math.Cos(p1) * Math.Sin(d) * Math.Cos(th);
            double p2 = Math.Asin(Math.Clamp(sinP2, -1.0, 1.0));
            double l2 = l1 + Math.Atan2(Math.Sin(th) * Math.Sin(d) * Math.Cos(p1), Math.Cos(d) - Math.Sin(p1) * sinP2);
            double lng = l2 * 180.0 / Math.PI;
            lng = ((lng + 540.0) % 360.0) - 180.0; // normalise to [-180,180)
            return (p2 * 180.0 / Math.PI, lng);
        }

        /// <summary>Haversine distance in metres.</summary>
        public static double DistanceM(double lat1, double lng1, double lat2, double lng2)
        {
            double p1 = lat1 * Math.PI / 180.0, p2 = lat2 * Math.PI / 180.0;
            double dp = p2 - p1, dl = (lng2 - lng1) * Math.PI / 180.0;
            double a = Math.Sin(dp / 2) * Math.Sin(dp / 2) + Math.Cos(p1) * Math.Cos(p2) * Math.Sin(dl / 2) * Math.Sin(dl / 2);
            return 2 * EarthRadiusM * Math.Asin(Math.Min(1.0, Math.Sqrt(a)));
        }

        /// <summary>
        /// Extrapolate a fix by dtSec using ground speed (m/s), true track (deg) and vertical rate (m/s).
        /// Altitude is clamped at 0.
        /// </summary>
        public static (double Lat, double Lng, double AltM) Predict(
            double latDeg, double lngDeg, double altM, double speedMps, double trackDeg, double verticalRateMps, double dtSec)
        {
            var (lat, lng) = Destination(latDeg, lngDeg, trackDeg, speedMps * dtSec);
            return (lat, lng, Math.Max(0.0, altM + verticalRateMps * dtSec));
        }
    }

    /// <summary>
    /// Per-aircraft dead-reckoning state: last fix + a decaying correction offset used to blend
    /// smoothly toward a new fix instead of snapping.
    /// </summary>
    public sealed class TrackState
    {
        public DTO_flight Fix { get; private set; }
        public double FixTimeUnix { get; private set; }
        /// <summary>Wall clock time (unix s) when the last fix was received; used for removal.</summary>
        public double ReceivedUnix { get; private set; }

        private double _offLat, _offLng, _offAlt; // correction (old predicted − new predicted) at _blendStart
        private double _blendStart;

        public TrackState(DTO_flight fix, double fixTimeUnix, double receivedUnix)
        {
            Fix = fix.Clone();
            FixTimeUnix = fixTimeUnix;
            ReceivedUnix = receivedUnix;
            _blendStart = receivedUnix;
        }

        /// <summary>Raw extrapolation of the current fix (no blending), dt clamped to [0, maxPredictSec].</summary>
        public (double Lat, double Lng, double AltM) PredictRaw(double nowUnix, double maxPredictSec)
        {
            double dt = Math.Clamp(nowUnix - FixTimeUnix, 0.0, maxPredictSec);
            if (Fix.OnGround) dt = 0; // parked / taxiing aircraft: do not extrapolate
            return DeadReckoning.Predict(Fix.Latitude, Fix.Longitude, Fix.AltitudeM, Fix.Velocity, Fix.TrueTrack, Fix.VerticalRate, dt);
        }

        /// <summary>Blend weight of the old-vs-new correction: 1 right after a fix, 0 after blendSeconds.</summary>
        public double BlendWeight(double nowUnix, double blendSeconds)
            => blendSeconds <= 0 ? 0 : Math.Clamp(1.0 - (nowUnix - _blendStart) / blendSeconds, 0.0, 1.0);

        public (double Lat, double Lng, double AltM) Predict(double nowUnix, double maxPredictSec, double blendSeconds)
        {
            var raw = PredictRaw(nowUnix, maxPredictSec);
            double w = BlendWeight(nowUnix, blendSeconds);
            if (w <= 0) return raw;
            return (raw.Lat + _offLat * w, raw.Lng + _offLng * w, Math.Max(0, raw.AltM + _offAlt * w));
        }

        /// <summary>
        /// Accept a new fix. Returns false (ignored) when the fix is not newer than the current one.
        /// When the correction is larger than snapDistanceM the track snaps (bad data / teleport).
        /// </summary>
        public bool ApplyFix(DTO_flight fix, double fixTimeUnix, double nowUnix, double maxPredictSec, double blendSeconds, double snapDistanceM)
        {
            ReceivedUnix = nowUnix;
            if (fixTimeUnix <= FixTimeUnix)
            {
                // same/older position report: refresh meta data only (callsign etc.)
                Fix.Callsign = fix.Callsign;
                return false;
            }

            var before = Predict(nowUnix, maxPredictSec, blendSeconds);
            Fix = fix.Clone();
            FixTimeUnix = fixTimeUnix;
            var after = PredictRaw(nowUnix, maxPredictSec);

            double jump = DeadReckoning.DistanceM(before.Lat, before.Lng, after.Lat, after.Lng);
            if (jump > snapDistanceM || blendSeconds <= 0)
            {
                _offLat = _offLng = _offAlt = 0;
            }
            else
            {
                _offLat = before.Lat - after.Lat;
                _offLng = before.Lng - after.Lng;
                if (_offLng > 180) _offLng -= 360; else if (_offLng < -180) _offLng += 360;
                _offAlt = before.AltM - after.AltM;
            }
            _blendStart = nowUnix;
            return true;
        }
    }

    /// <summary>
    /// Holds all tracked aircraft and produces predicted snapshots. Not thread-safe: call from the UI thread only
    /// (MapView already marshals OpenSky updates with Invoke). Step() returns NEW DTO objects every call so readers
    /// on other threads (AvoidanceEngine, bridge, shared memory writer) never see a half-updated object.
    /// </summary>
    public sealed class FlightTracker
    {
        public double StaleAfterSec { get; set; } = 30.0;   // stop extrapolating (freeze + mark stale)
        public double RemoveAfterSec { get; set; } = 90.0;  // drop the track entirely
        public double BlendSeconds { get; set; } = 2.0;     // correction blending time
        public double SnapDistanceM { get; set; } = 5000.0; // larger corrections snap instead of blending

        private readonly Dictionary<string, TrackState> _tracks = new();

        public int Count => _tracks.Count;
        public bool TryGet(string icao24, out TrackState state) => _tracks.TryGetValue(icao24, out state!);

        /// <summary>Apply one OpenSky batch. Uses the fix's own timestamp; falls back to nowUnix when absent.</summary>
        public int ApplyFixes(IEnumerable<DTO_flight> fixes, double nowUnix, ISet<string>? excluded = null)
        {
            int applied = 0;
            foreach (var f in fixes)
            {
                if (string.IsNullOrEmpty(f.icao24)) continue;
                if (excluded != null && excluded.Contains(f.icao24)) continue;
                double t = f.TimePositionUnix ?? nowUnix;
                if (_tracks.TryGetValue(f.icao24, out var st))
                {
                    if (st.ApplyFix(f, t, nowUnix, StaleAfterSec, BlendSeconds, SnapDistanceM)) applied++;
                }
                else
                {
                    _tracks[f.icao24] = new TrackState(f, t, nowUnix);
                    applied++;
                }
            }
            return applied;
        }

        public bool Remove(string icao24) => _tracks.Remove(icao24);

        /// <summary>Predict all tracks at nowUnix; drops tracks not heard from for RemoveAfterSec.</summary>
        public List<DTO_flight> Step(double nowUnix)
        {
            var result = new List<DTO_flight>(_tracks.Count);
            List<string>? drop = null;
            foreach (var kv in _tracks)
            {
                var st = kv.Value;
                if (nowUnix - st.ReceivedUnix > RemoveAfterSec)
                {
                    (drop ??= new List<string>()).Add(kv.Key);
                    continue;
                }
                var p = st.Predict(nowUnix, StaleAfterSec, BlendSeconds);
                var dto = st.Fix.Clone();
                dto.Latitude = p.Lat;
                dto.Longitude = p.Lng;
                dto.AltitudeM = p.AltM;
                dto.IsStale = nowUnix - st.FixTimeUnix > StaleAfterSec;
                dto.SynthTempC = SyntheticTemperature.Compute(dto.icao24, p.AltM, nowUnix);
                result.Add(dto);
            }
            if (drop != null) foreach (var k in drop) _tracks.Remove(k);
            return result;
        }
    }
}
