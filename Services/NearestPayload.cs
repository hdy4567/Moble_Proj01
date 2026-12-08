using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Moble_Proj01.Services
{
    /// <summary>JSON shape of GET /aircraft/nearest (immutable; built on the UI thread, served by the bridge thread).</summary>
    public sealed class NearestPayload
    {
        [JsonPropertyName("schema")] public string Schema { get; init; } = "moble.nearest.v1";
        [JsonPropertyName("timestamp_unix")] public double TimestampUnix { get; init; }
        [JsonPropertyName("k")] public int K { get; init; }
        /// <summary>All aircraft currently tracked (the "all aircraft" case of the 3D benchmark).</summary>
        [JsonPropertyName("tracked")] public int Tracked { get; init; }
        [JsonPropertyName("temperature_note")] public string TemperatureNote { get; init; } =
            "synth_temp_c is SYNTHETIC (fake) data: ISA(alt) + per-icao24 hot spot + noise. Not a measurement.";
        [JsonPropertyName("own")] public OwnJson Own { get; init; } = new();
        [JsonPropertyName("aircraft")] public IReadOnlyList<AircraftJson> Aircraft { get; init; } = Array.Empty<AircraftJson>();

        public sealed class OwnJson
        {
            [JsonPropertyName("lat")] public double Lat { get; init; }
            [JsonPropertyName("lng")] public double Lng { get; init; }
            [JsonPropertyName("alt_m")] public double AltM { get; init; }
            [JsonPropertyName("heading_deg")] public double HeadingDeg { get; init; }
            [JsonPropertyName("speed_mps")] public double SpeedMps { get; init; }
            [JsonPropertyName("source")] public string Source { get; init; } = "KEYBOARD";
            [JsonPropertyName("baro_temp_c")] public double? BaroTempC { get; init; }
            [JsonPropertyName("roll_deg")] public double RollDeg { get; init; }
            [JsonPropertyName("pitch_deg")] public double PitchDeg { get; init; }
            [JsonPropertyName("battery_v")] public double? BatteryV { get; init; }
        }

        public sealed class AircraftJson
        {
            [JsonPropertyName("icao24")] public string Icao24 { get; init; } = "";
            [JsonPropertyName("callsign")] public string Callsign { get; init; } = "";
            [JsonPropertyName("slot")] public int Slot { get; init; }
            [JsonPropertyName("lat")] public double Lat { get; init; }
            [JsonPropertyName("lng")] public double Lng { get; init; }
            [JsonPropertyName("alt_m")] public double AltM { get; init; }
            [JsonPropertyName("track_deg")] public double TrackDeg { get; init; }
            [JsonPropertyName("speed_mps")] public double SpeedMps { get; init; }
            [JsonPropertyName("vertical_rate_mps")] public double VerticalRateMps { get; init; }
            [JsonPropertyName("dist_km")] public double DistKm { get; init; }
            [JsonPropertyName("bearing_deg")] public double BearingDeg { get; init; }
            [JsonPropertyName("stale")] public bool Stale { get; init; }
            [JsonPropertyName("synth_temp_c")] public double SynthTempC { get; init; }
            [JsonPropertyName("temp_label")] public string TempLabel { get; init; } = SyntheticTemperature.Label;
        }

        public static NearestPayload Build(OwnshipFrame own, IReadOnlyList<NearestEntry> entries, int k, double nowUnix,
                                           int tracked = 0)
            => new()
            {
                TimestampUnix = nowUnix,
                K = k,
                Tracked = tracked,
                Own = new OwnJson
                {
                    Lat = own.Lat, Lng = own.Lng, AltM = own.AltM, HeadingDeg = own.HeadingDeg, SpeedMps = own.SpeedMps,
                    Source = own.Source == 1 ? "SITL" : "KEYBOARD",
                    BaroTempC = float.IsNaN(own.TempC) ? null : Math.Round(own.TempC, 2),
                    RollDeg = own.RollDeg, PitchDeg = own.PitchDeg,
                    BatteryV = float.IsNaN(own.BatteryV) ? null : Math.Round(own.BatteryV, 2),
                },
                Aircraft = entries.Select(e => new AircraftJson
                {
                    Icao24 = e.Flight.icao24, Callsign = e.Flight.Callsign, Slot = e.Slot,
                    Lat = e.Flight.Latitude, Lng = e.Flight.Longitude, AltM = Math.Round(e.Flight.AltitudeM, 1),
                    TrackDeg = e.Flight.TrueTrack, SpeedMps = e.Flight.Velocity, VerticalRateMps = e.Flight.VerticalRate,
                    DistKm = Math.Round(e.DistanceKm, 3), BearingDeg = Math.Round(e.BearingDeg, 1),
                    Stale = e.Flight.IsStale, SynthTempC = Math.Round(e.Flight.SynthTempC, 2),
                }).ToList(),
            };
    }
}
