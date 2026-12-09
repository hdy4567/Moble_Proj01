using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Moble_Proj01.Data;

namespace Moble_Proj01.Services
{
    /// <summary>One thermal track reported by the Webots supervisor (bearing/elevation are true, world frame).</summary>
    public sealed record SensorTrack(int Id, double BearingDeg, double ElevDeg, double SizeDeg, bool Closing, double? TtcS);

    /// <summary>A sensor frame: the tracks plus the camera geometry needed to predict where data aircraft should appear.</summary>
    public sealed record SensorFrame(double TimeUnix, double CamHeadingDeg, double CamFovDeg, double CamZ, double OriginZ,
        IReadOnlyList<SensorTrack> Tracks, bool TestBed, double? OwnLat = null, double? OwnLng = null, double? OwnAltM = null);

    public sealed record TrackClass(int Id, string Class, string? Icao24, string? Callsign, bool Closing, double BearingDeg, double ElevDeg, double? TtcS);

    public sealed record DataOnly(string Icao24, string Callsign, double BearingDeg, bool InFov);

    public sealed record SensorPicture(DateTime ReceivedUtc, IReadOnlyList<TrackClass> Tracks, IReadOnlyList<DataOnly> DataOnly)
    {
        public int Matched => Tracks.Count(t => t.Class == SensorFusion.Matched);
        public int Unidentified => Tracks.Count(t => t.Class == SensorFusion.Unidentified);
        public int Closing => Tracks.Count(t => t.Closing);
    }

    /// <summary>
    /// Data (ADS-B/OpenSky nearest-K) x sensor (thermal camera) comparison, coredocs 12.5 step 6. The app decides
    /// (app = brain): every track is MATCHED to a data aircraft within the bearing/elevation tolerance, or is
    /// UNIDENTIFIED (seen, not in the data). Data aircraft with no track are DATA-ONLY (outside the camera FOV or not seen).
    /// The expected elevation uses the same log compression as the 3D world (sim3d/scaling.py), because the camera
    /// looks at the compressed world.
    /// </summary>
    public static class SensorFusion
    {
        public const string Matched = "matched";
        public const string Unidentified = "unidentified";
        public static double BearingTolDeg = 3.0;
        public static double ElevTolDeg = 4.0;

        // sim3d/scaling.py + render_logic.py constants (kept identical; tested)
        private const double HScale = 20.0, HRef = 1000.0, VScale = 6.0, VRef = 500.0, OwnZ = 3.0, AircraftMinZ = 25.0;

        public static SensorFrame Parse(string json)
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            var r = doc.RootElement;
            var cam = r.GetProperty("cam");
            var tracks = new List<SensorTrack>();
            if (r.TryGetProperty("tracks", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in arr.EnumerateArray().Take(64))
                {
                    tracks.Add(new SensorTrack(
                        t.GetProperty("id").GetInt32(), t.GetProperty("bearing").GetDouble(), t.GetProperty("elev").GetDouble(),
                        t.TryGetProperty("size_deg", out var s) ? s.GetDouble() : 0.0,
                        t.TryGetProperty("closing", out var c) && c.ValueKind == JsonValueKind.True,
                        t.TryGetProperty("ttc_s", out var ttc) && ttc.ValueKind == JsonValueKind.Number ? ttc.GetDouble() : null));
                }
            }
            return new SensorFrame(
                r.TryGetProperty("t", out var tt) ? tt.GetDouble() : 0.0,
                cam.GetProperty("heading_deg").GetDouble(), cam.GetProperty("fov_deg").GetDouble(),
                cam.GetProperty("z").GetDouble(), r.TryGetProperty("origin_z", out var oz) ? oz.GetDouble() : cam.GetProperty("z").GetDouble(),
                tracks, r.TryGetProperty("testbed", out var tb) && tb.ValueKind == JsonValueKind.True,
                r.TryGetProperty("own", out var o) ? o.GetProperty("lat").GetDouble() : null,
                r.TryGetProperty("own", out var o2) ? o2.GetProperty("lng").GetDouble() : null,
                r.TryGetProperty("own", out var o3) ? o3.GetProperty("alt_m").GetDouble() : null);
        }

        /// <summary>Where a data aircraft appears to the camera: (true bearing, elevation in the compressed 3D world).</summary>
        public static (double BearingDeg, double ElevDeg) Expected(double ownLat, double ownLng, double ownAltM,
            double lat, double lng, double altM, double camZ, double originZ)
        {
            const double R = 6371008.8;
            double dlng = ((lng - ownLng + 540.0) % 360.0) - 180.0;
            double e = dlng * Math.PI / 180.0 * Math.Cos(ownLat * Math.PI / 180.0) * R;
            double n = (lat - ownLat) * Math.PI / 180.0 * R;
            double u = altM - ownAltM;
            double d = Math.Sqrt(e * e + n * n);
            double bearing = (Math.Atan2(e, n) * 180.0 / Math.PI + 360.0) % 360.0;
            double dc = HScale * Math.Log(1.0 + d / HRef);
            double zc = (u == 0 ? 0.0 : Math.Sign(u) * VScale * Math.Log(1.0 + Math.Abs(u) / VRef)) + OwnZ + originZ;
            zc = Math.Max(zc, AircraftMinZ);
            double elev = Math.Atan2(zc - camZ, Math.Max(1e-6, dc)) * 180.0 / Math.PI;
            return (bearing, elev);
        }

        public static double BearingDiff(double a, double b) => ((a - b + 540.0) % 360.0) - 180.0;

        public static SensorPicture Classify(SensorFrame f, double ownLat, double ownLng, double ownAltM, IReadOnlyList<DTO_flight> data, DateTime nowUtc)
        {
            var exp = data.Select(a => (A: a, P: Expected(ownLat, ownLng, ownAltM, a.Latitude, a.Longitude, a.AltitudeM, f.CamZ, f.OriginZ))).ToList();
            var cand = new List<(double Cost, int T, int D)>();
            for (int i = 0; i < f.Tracks.Count; i++)
                for (int j = 0; j < exp.Count; j++)
                {
                    double db = Math.Abs(BearingDiff(f.Tracks[i].BearingDeg, exp[j].P.BearingDeg)) / BearingTolDeg;
                    double de = Math.Abs(f.Tracks[i].ElevDeg - exp[j].P.ElevDeg) / ElevTolDeg;
                    if (db <= 1.0 && de <= 1.0) cand.Add((db * db + de * de, i, j));
                }
            var tUsed = new Dictionary<int, int>();
            var dUsed = new HashSet<int>();
            foreach (var c in cand.OrderBy(c => c.Cost))
            {
                if (tUsed.ContainsKey(c.T) || dUsed.Contains(c.D)) continue;
                tUsed[c.T] = c.D;
                dUsed.Add(c.D);
            }
            var tracks = f.Tracks.Select((t, i) =>
            {
                if (tUsed.TryGetValue(i, out int j))
                    return new TrackClass(t.Id, Matched, exp[j].A.icao24, exp[j].A.Callsign, t.Closing, t.BearingDeg, t.ElevDeg, t.TtcS);
                return new TrackClass(t.Id, Unidentified, null, null, t.Closing, t.BearingDeg, t.ElevDeg, t.TtcS);
            }).ToList();
            var dataOnly = exp.Where((x, j) => !dUsed.Contains(j))
                .Select(x => new DataOnly(x.A.icao24, x.A.Callsign, x.P.BearingDeg,
                    Math.Abs(BearingDiff(x.P.BearingDeg, f.CamHeadingDeg)) <= f.CamFovDeg / 2.0)).ToList();
            return new SensorPicture(nowUtc, tracks, dataOnly);
        }
    }
}
