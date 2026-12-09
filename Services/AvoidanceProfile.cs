using System;
using System.IO;
using System.Text.Json;

namespace Moble_Proj01.Services
{
    /// <summary>
    /// Vehicle-scale numbers for the avoidance engine. The ONNX policy was trained on aircraft (60..350 m/s, goal radius
    /// 2 km, ±10 m/s speed step); a drone flies at 0..15 m/s and must stop within metres of its goal. Values come from
    /// assets/config/avoidance_profiles.json (copied next to the exe); the built-in defaults below are only a fallback.
    /// </summary>
    public sealed record AvoidanceProfile(
        string Name,
        double GoalReachedKm,
        double MinOwnSpeedMps,
        double MaxOwnSpeedMps,
        double MaxDeltaSpeedMps,
        double DefaultSafetyKm,
        double CruiseSpeedMps,
        double MinSafetyKm)
    {
        public static readonly AvoidanceProfile AircraftDefault = new("aircraft", 2.0, 60.0, 350.0, 10.0, 5.0, 220.0, 1.0);
        public static readonly AvoidanceProfile DroneDefault = new("drone", 0.015, 0.0, 15.0, 3.0, 0.3, 8.0, 0.05);

        /// <summary>
        /// Own speed as the model sees it: the profile's speed range is mapped linearly onto the training range
        /// (aircraft 60..350 m/s), then normalised by 350 like in training. Aircraft profile = unchanged.
        /// </summary>
        public double ObsOwnSpeed(double ownSpeedMps)
        {
            double span = Math.Max(1e-6, MaxOwnSpeedMps - MinOwnSpeedMps);
            double t = Math.Clamp((ownSpeedMps - MinOwnSpeedMps) / span, 0.0, 1.0);
            double trainSpd = AvoidanceEngine.MinOwnSpeedMps + t * (AvoidanceEngine.MaxOwnSpeedMps - AvoidanceEngine.MinOwnSpeedMps);
            return Math.Clamp(trainSpd / AvoidanceEngine.MaxOwnSpeedMps, 0.0, 1.0);
        }

        private sealed class FileShape
        {
            public AvoidanceProfile? aircraft { get; set; }
            public AvoidanceProfile? drone { get; set; }
        }

        /// <summary>Load both profiles; any missing/invalid one falls back to the built-in default.</summary>
        public static (AvoidanceProfile Aircraft, AvoidanceProfile Drone) Load(string? path = null)
        {
            path ??= Path.Combine(AppContext.BaseDirectory, "assets", "config", "avoidance_profiles.json");
            try
            {
                if (File.Exists(path))
                {
                    var f = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    return (Valid(f?.aircraft) ?? AircraftDefault, Valid(f?.drone) ?? DroneDefault);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
            return (AircraftDefault, DroneDefault);
        }

        private static AvoidanceProfile? Valid(AvoidanceProfile? p) =>
            p != null && p.GoalReachedKm > 0 && p.MaxOwnSpeedMps > p.MinOwnSpeedMps && p.MaxDeltaSpeedMps > 0
            && p.DefaultSafetyKm > 0 && p.CruiseSpeedMps > 0 && p.MinSafetyKm > 0 && p.MinSafetyKm <= p.DefaultSafetyKm ? p : null;
    }
}
