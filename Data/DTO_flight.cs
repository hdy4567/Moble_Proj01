using System;

namespace Moble_Proj01.Data
{
    public class DTO_flight
    {
        public string icao24 { get; set; } = string.Empty;
        public string Callsign { get; set; } = string.Empty;
        public double Latitude { get; set; }
        public double Longitude { get; set; }
        public double TrueTrack { get; set; }
        public double Velocity { get; set; } = 220.0;

        // --- Added for dead reckoning (all optional; OpenSky may send null) ---

        /// <summary>Altitude in metres (geo_altitude, else baro_altitude). 0 when unknown.</summary>
        public double AltitudeM { get; set; }

        /// <summary>Vertical rate in m/s (OpenSky field 11). 0 when unknown.</summary>
        public double VerticalRate { get; set; }

        /// <summary>
        /// Unix time (s) the position was valid (OpenSky time_position, else last_contact).
        /// null = unknown → the tracker falls back to arrival time.
        /// </summary>
        public double? TimePositionUnix { get; set; }

        public bool OnGround { get; set; }

        // --- Filled by FlightTracker (predicted state) ---

        /// <summary>SYNTHETIC temperature in °C. Fake data, see SyntheticTemperature.</summary>
        public double SynthTempC { get; set; }

        /// <summary>Always "SYNTH": serialized next to SynthTempC so every JSON consumer sees the value is fake.</summary>
        public string SynthTempLabel => "SYNTH";

        /// <summary>True when no fix arrived within FlightTracker.StaleAfterSec; position is frozen.</summary>
        public bool IsStale { get; set; }

        public DTO_flight Clone() => (DTO_flight)MemberwiseClone();
    }
}
