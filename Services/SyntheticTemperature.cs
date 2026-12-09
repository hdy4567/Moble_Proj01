using System;

namespace Moble_Proj01.Services
{
    /// <summary>
    /// SYNTHETIC (fake) per-aircraft temperature. OpenSky has no temperature data; this value only exists so the
    /// 3D view can paint a pseudo-thermal colour that a later OpenCV step can detect. Always label it "SYNTH".
    ///
    ///   T = ISA(alt) + hotSpot(icao24) + noise(icao24, 1 s bucket)
    ///   ISA(alt) = 15 °C − 6.5 °C/km · alt   (alt ≤ 11 km),  −56.5 °C above (tropopause, constant)
    ///   hotSpot  = 20 … 60 °C, fixed per icao24 (engine / exhaust hot spot)
    ///   noise    = ±0.5 °C, deterministic per (icao24, whole second)
    ///
    /// The hash is FNV-1a (not string.GetHashCode, which is randomised per process) so the same aircraft keeps
    /// the same value across updates and across app restarts.
    /// </summary>
    public static class SyntheticTemperature
    {
        public const string Label = "SYNTH";
        public const double SeaLevelC = 15.0;
        public const double LapseRateCPerKm = 6.5;
        public const double TropopauseM = 11000.0;
        public const double HotSpotMinC = 20.0;
        public const double HotSpotMaxC = 60.0;
        public const double NoiseAmplitudeC = 0.5;

        /// <summary>International Standard Atmosphere temperature (°C) for geometric altitude in metres.</summary>
        public static double IsaC(double altM)
        {
            double h = Math.Clamp(altM, 0.0, TropopauseM);
            return SeaLevelC - LapseRateCPerKm * h / 1000.0;
        }

        /// <summary>32-bit FNV-1a over the lower-case icao24.</summary>
        public static uint Fnv1a(string s)
        {
            uint h = 2166136261;
            foreach (char c in s.ToLowerInvariant())
            {
                h ^= c;
                h *= 16777619;
            }
            return h;
        }

        /// <summary>Per-aircraft hot-spot offset in [HotSpotMinC, HotSpotMaxC].</summary>
        public static double HotSpotC(string icao24)
        {
            uint h = Fnv1a(icao24 ?? string.Empty);
            double u = (h & 0xFFFF) / 65535.0;
            return HotSpotMinC + u * (HotSpotMaxC - HotSpotMinC);
        }

        /// <summary>Deterministic noise in [-NoiseAmplitudeC, +NoiseAmplitudeC] for (icao24, whole second).</summary>
        public static double NoiseC(string icao24, double nowUnix)
        {
            long bucket = (long)Math.Floor(nowUnix);
            uint h = Fnv1a((icao24 ?? string.Empty) + ":" + bucket.ToString(System.Globalization.CultureInfo.InvariantCulture));
            double u = (h >> 8) / (double)(1u << 24); // [0,1)
            return (u * 2.0 - 1.0) * NoiseAmplitudeC;
        }

        public static double Compute(string icao24, double altM, double nowUnix)
            => IsaC(altM) + HotSpotC(icao24) + NoiseC(icao24, nowUnix);
    }
}
