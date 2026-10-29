using System;

namespace Moble_Proj01.Models
{
    /// <summary>
    /// OpenSky 및 레이더 시스템에서 사용하는 항공기 데이터 모델
    /// </summary>
    public class FlightDto
    {
        public string Icao24 { get; set; } = string.Empty;
        public string Callsign { get; set; } = "UNKNOWN";
        public double Longitude { get; set; }
        public double Latitude { get; set; }
        public double TrueTrack { get; set; } // 침로 (방위각 0~360도)
        public double Velocity { get; set; } // 속도 (m/s)
        public double Altitude { get; set; } // 기압 고도 (m)
        public bool OnGround { get; set; }
        public DateTime LastContact { get; set; } = DateTime.UtcNow;

        // UI 및 시뮬레이션 상태
        public bool IsTargetLocked { get; set; }
        public double DistanceKm { get; set; }
        public double RelativeAngle { get; set; }

        public override string ToString()
        {
            return $"[{Callsign}] {Icao24} ({Latitude:F3}, {Longitude:F3}) HDG:{TrueTrack:F0}°";
        }
    }
}

