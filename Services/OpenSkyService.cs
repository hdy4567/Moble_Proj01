using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Moble_Proj01.Models;

namespace Moble_Proj01.Services
{
    public class OpenSkyStatusEventArgs : EventArgs
    {
        public bool IsSuccess { get; set; }
        public string Message { get; set; } = string.Empty;
        public int TotalCount { get; set; }
        public DateTime Timestamp { get; set; } = DateTime.Now;
    }

    public enum CircuitState
    {
        Closed,   // 정상 연결
        Open,     // 장애 감지 (서킷 열림 -> 시뮬레이션 자가 치유)
        HalfOpen  // 복구 시험 핑 프로브
    }

    /// <summary>
    /// OpenSky REST API 실시간 통신 및 스마트 자가 회복(Circuit Breaker) 서비스
    /// </summary>
    public class OpenSkyService : IDisposable
    {
        private static readonly HttpClient HttpClient = new HttpClient();
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly Random _rand = new Random();

        private int _consecutiveErrors = 0;
        public CircuitState Circuit { get; private set; } = CircuitState.Closed;

        // 시뮬레이션 가상 항공기 저장소
        private readonly Dictionary<string, FlightDto> _simulatedFlights = new Dictionary<string, FlightDto>();

        public event EventHandler<Dictionary<string, FlightDto>>? OnFlightsUpdated;
        public event EventHandler<OpenSkyStatusEventArgs>? OnStatusUpdated;

        public bool EnableSimulationFallback { get; set; } = true;
        public bool IsRunning { get; private set; }

        static OpenSkyService()
        {
            HttpClient.DefaultRequestHeaders.UserAgent.ParseAdd("MobleTacticalRadar/2.0 (Windows NT 10.0; Win64; x64)");
            HttpClient.Timeout = TimeSpan.FromSeconds(6);
        }

        public OpenSkyService()
        {
            GenerateInitialSimulatedFlights();
        }

        public void Start()
        {
            if (IsRunning) return;
            IsRunning = true;
            Task.Run(PollingLoopAsync, _cts.Token);
        }

        public void Stop()
        {
            IsRunning = false;
            _cts.Cancel();
        }

        private void GenerateInitialSimulatedFlights()
        {
            string[] callsigns = { "KAL101", "AAR202", "JNA303", "TWB404", "ABL505", "JJA606", "AFO001", "USAF99", "EWR77", "DLH882", "ANA512", "CPA400" };
            double baseLat = 37.5665;
            double baseLng = 126.9780;

            for (int i = 0; i < callsigns.Length; i++)
            {
                double angleRad = (i / (double)callsigns.Length) * Math.PI * 2.0;
                double dist = 0.4 + (_rand.NextDouble() * 1.6);
                double lat = baseLat + Math.Sin(angleRad) * dist;
                double lng = baseLng + Math.Cos(angleRad) * dist;
                double track = (_rand.Next(0, 360));

                var flight = new FlightDto
                {
                    Icao24 = $"SIM{i:X4}",
                    Callsign = callsigns[i],
                    Latitude = lat,
                    Longitude = lng,
                    TrueTrack = track,
                    Velocity = 160 + _rand.Next(0, 80),
                    Altitude = 6500 + _rand.Next(0, 3000),
                    LastContact = DateTime.UtcNow
                };

                _simulatedFlights[flight.Icao24] = flight;
            }
        }

        public void UpdateSimulatedFlights(double deltaSeconds = 1.0)
        {
            const double degPerMeter = 1.0 / 111000.0;

            foreach (var flight in _simulatedFlights.Values)
            {
                double headingRad = flight.TrueTrack * Math.PI / 180.0;
                double distDeg = flight.Velocity * deltaSeconds * degPerMeter;

                flight.Latitude += Math.Cos(headingRad) * distDeg;
                flight.Longitude += (Math.Sin(headingRad) * distDeg) / Math.Max(0.1, Math.Cos(flight.Latitude * Math.PI / 180.0));

                if (flight.Latitude < 33.0 || flight.Latitude > 38.8 || flight.Longitude < 124.0 || flight.Longitude > 131.5)
                {
                    flight.TrueTrack = (flight.TrueTrack + 180) % 360;
                }

                if (_rand.NextDouble() < 0.05)
                {
                    flight.TrueTrack = (flight.TrueTrack + _rand.Next(-10, 10) + 360) % 360;
                }
            }
        }

        private async Task PollingLoopAsync()
        {
            while (!_cts.Token.IsCancellationRequested)
            {
                bool apiSuccess = false;
                var resultDict = new Dictionary<string, FlightDto>();

                // 서킷 브레이커가 열려있을 때: 폴링 건너뛰고 자가 시뮬레이션 모드 수행 후 시험 핑 시도
                if (Circuit == CircuitState.Open)
                {
                    SelfHealingManager.Instance.RecordHeal("CIRCUIT_BREAKER", "API 서킷 개방 유지 -> 가상 항공기 자가 비행 시뮬레이션 유지");
                    Circuit = CircuitState.HalfOpen; // 다음 주기에 복구 시험
                }
                else
                {
                    try
                    {
                        string url = "https://opensky-network.org/api/states/all?lamin=33.0&lomin=124.5&lamax=38.5&lomax=131.5";
                        var response = await HttpClient.GetAsync(url, _cts.Token);

                        if (response.IsSuccessStatusCode)
                        {
                            string jsonString = await response.Content.ReadAsStringAsync(_cts.Token);
                            using (var doc = JsonDocument.Parse(jsonString))
                            {
                                if (doc.RootElement.TryGetProperty("states", out var statesElement) &&
                                    statesElement.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var state in statesElement.EnumerateArray())
                                    {
                                        if (state[5].ValueKind == JsonValueKind.Number &&
                                            state[6].ValueKind == JsonValueKind.Number)
                                        {
                                            string icao = state[0].GetString() ?? "";
                                            string callsign = state[1].ValueKind == JsonValueKind.String ? (state[1].GetString()?.Trim() ?? "N/A") : "N/A";
                                            double lng = SelfHealingManager.Sanitize(state[5].GetDouble(), 126.9780);
                                            double lat = SelfHealingManager.Sanitize(state[6].GetDouble(), 37.5665);
                                            double track = state[10].ValueKind == JsonValueKind.Number ? state[10].GetDouble() : 0.0;
                                            double velocity = state[9].ValueKind == JsonValueKind.Number ? state[9].GetDouble() : 0.0;
                                            double altitude = state[7].ValueKind == JsonValueKind.Number ? state[7].GetDouble() : 0.0;

                                            resultDict[icao] = new FlightDto
                                            {
                                                Icao24 = icao,
                                                Callsign = string.IsNullOrWhiteSpace(callsign) ? "CIVIL" : callsign,
                                                Longitude = lng,
                                                Latitude = lat,
                                                TrueTrack = track,
                                                Velocity = velocity,
                                                Altitude = altitude,
                                                LastContact = DateTime.UtcNow
                                            };
                                        }
                                    }

                                    if (Circuit == CircuitState.HalfOpen)
                                    {
                                        SelfHealingManager.Instance.RecordHeal("CIRCUIT_RESTORED", "OpenSky 실시간 링크 복구 성공 -> 서킷 정상 복귀");
                                    }

                                    _consecutiveErrors = 0;
                                    Circuit = CircuitState.Closed;
                                    apiSuccess = true;

                                    OnStatusUpdated?.Invoke(this, new OpenSkyStatusEventArgs
                                    {
                                        IsSuccess = true,
                                        Message = $"LIVE RADAR CONNECTED (OPENSKY 200 OK)",
                                        TotalCount = resultDict.Count
                                    });
                                }
                            }
                        }
                        else
                        {
                            _consecutiveErrors++;
                            if (_consecutiveErrors >= 2 && Circuit == CircuitState.Closed)
                            {
                                Circuit = CircuitState.Open;
                                SelfHealingManager.Instance.RecordHeal("RATE_LIMIT_TRIP", $"HTTP {(int)response.StatusCode} 감지 -> 서킷 브레이커 가동 및 자가 시뮬레이션 전환");
                            }

                            OnStatusUpdated?.Invoke(this, new OpenSkyStatusEventArgs
                            {
                                IsSuccess = false,
                                Message = $"LINK LIMITED ({(int)response.StatusCode}) - 자가 치유 시뮬레이터 가동",
                                TotalCount = resultDict.Count
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        _consecutiveErrors++;
                        if (_consecutiveErrors >= 2 && Circuit == CircuitState.Closed)
                        {
                            Circuit = CircuitState.Open;
                            SelfHealingManager.Instance.RecordHeal("NETWORK_TRIP", $"네트워크 예외 감지({ex.Message}) -> 서킷 브레이커 가동");
                        }

                        OnStatusUpdated?.Invoke(this, new OpenSkyStatusEventArgs
                        {
                            IsSuccess = false,
                            Message = $"OFFLINE ({ex.Message}) - 자가 치유 시뮬레이터 가동",
                            TotalCount = resultDict.Count
                        });
                    }
                }

                // API 데이터가 부족하거나 장애 시 가상 시뮬레이션 항공기 자동 보충
                if (EnableSimulationFallback && resultDict.Count < 6)
                {
                    UpdateSimulatedFlights(10.0);
                    foreach (var sim in _simulatedFlights.Values)
                    {
                        if (!resultDict.ContainsKey(sim.Icao24))
                        {
                            resultDict[sim.Icao24] = sim;
                        }
                    }
                }

                if (resultDict.Count > 0)
                {
                    OnFlightsUpdated?.Invoke(this, resultDict);
                }

                int waitSeconds = apiSuccess ? 10 : Math.Min(25, 10 + (_consecutiveErrors * 4));
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(waitSeconds), _cts.Token);
                }
                catch (TaskCanceledException)
                {
                    break;
                }
            }
        }

        public void Dispose()
        {
            Stop();
            _cts.Dispose();
        }
    }
}
