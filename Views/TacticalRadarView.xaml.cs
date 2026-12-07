using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using UserControl = System.Windows.Controls.UserControl;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Moble_Proj01.Models;
using Moble_Proj01.Models.Spatial;
using Moble_Proj01.Services;

namespace Moble_Proj01.Views
{
    public partial class TacticalRadarView : UserControl
    {
        private readonly OpenSkyService _openSkyService;
        private readonly AvoidanceEngine _avoidanceEngine;
        private readonly TelemetryBridgeServer _telemetryBridge;
        private readonly HashSet<string> _destroyedFlightIds = new HashSet<string>();
        private Dictionary<string, FlightDto> _allFlights = new Dictionary<string, FlightDto>();
        private RTreeNode _spatialTree = new RTreeNode(new GeoRect(-90, 90, -180, 180));

        // 점수 백킹 필드 (무한 재귀 방지)
        private int _score = 0;
        private double _ownSpeedMps = 220.0;
        private AvoidanceCommand? _lastCommand;
        private const double MinOwnSpeedMps = 60.0;
        private const double AutoStepSeconds = 0.5;

        public TacticalRadarView()
        {
            InitializeComponent();

            _openSkyService = new OpenSkyService();
            _openSkyService.OnFlightsUpdated += OpenSkyService_OnFlightsUpdated;
            _openSkyService.OnStatusUpdated += OpenSkyService_OnStatusUpdated;

            _avoidanceEngine = new AvoidanceEngine();
            _avoidanceEngine.OnCommandComputed += AvoidanceEngine_OnCommandComputed;
            _telemetryBridge = new TelemetryBridgeServer(_avoidanceEngine);
            RadarDisplay.ExplosionScreenRequested += (x, y) => EffectsOverlay.TriggerExplosionAtScreen(x, y);

            // 자가 회복 이벤트 실시간 구독
            SelfHealingManager.Instance.OnHealingReported += (s, report) =>
            {
                Dispatcher.Invoke(() =>
                {
                    TxtHealCount.Text = report.TotalHealedCount.ToString();
                    TxtIntegrity.Text = $"{report.SystemIntegrity:F0}%";
                    TxtHealStatus.Text = $"{report.EventType} ({report.TotalHealedCount})";
                });
            };

            // 키보드 포커스 활성화
            Loaded += (s, e) =>
            {
                Focus();
                UpdateTelemetryUI();
                _openSkyService.Start();
                _avoidanceEngine.Start();
                _telemetryBridge.Start();
            };

            Unloaded += (s, e) =>
            {
                _openSkyService.Stop();
                _avoidanceEngine.Stop();
                _avoidanceEngine.OnCommandComputed -= AvoidanceEngine_OnCommandComputed;
            };

            PreviewKeyDown += OnPreviewKeyDown;
        }

        private void OpenSkyService_OnStatusUpdated(object? sender, OpenSkyStatusEventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                TxtStatus.Text = e.Message;
                TxtContactCount.Text = e.TotalCount.ToString();
            });
        }

        private void OpenSkyService_OnFlightsUpdated(object? sender, Dictionary<string, FlightDto> flights)
        {
            Dispatcher.Invoke(() =>
            {
                // 파괴된 블랙리스트 기체 필터링
                var activeDict = new Dictionary<string, FlightDto>();
                var tree = new RTreeNode(new GeoRect(-90, 90, -180, 180));

                foreach (var pair in flights)
                {
                    if (_destroyedFlightIds.Contains(pair.Key))
                        continue;

                    activeDict[pair.Key] = pair.Value;
                    tree.Insert(pair.Value);
                }

                _allFlights = activeDict;
                _spatialTree = tree;
                _avoidanceEngine.UpdateWorldState(RadarDisplay.CenterLat, RadarDisplay.CenterLng, RadarDisplay.PlayerAngle, _ownSpeedMps, _spatialTree);
                RadarDisplay.CurrentFlights = _allFlights;
                TxtContactCount.Text = _allFlights.Count.ToString();

                // 수신 즉시 충돌 검사
                CheckCollisions();
            });
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            double step = 0.04 / Math.Pow(2, RadarDisplay.ZoomLevel - 7);
            bool moved = false;

            switch (e.Key)
            {
                case Key.Up:
                case Key.W:
                    RadarDisplay.CenterLat += step;
                    RadarDisplay.PlayerAngle = 0.0;
                    moved = true;
                    break;

                case Key.Down:
                case Key.S:
                    RadarDisplay.CenterLat -= step;
                    RadarDisplay.PlayerAngle = 180.0;
                    moved = true;
                    break;

                case Key.Left:
                case Key.A:
                    RadarDisplay.CenterLng -= step;
                    RadarDisplay.PlayerAngle = 270.0;
                    moved = true;
                    break;

                case Key.Right:
                case Key.D:
                    RadarDisplay.CenterLng += step;
                    RadarDisplay.PlayerAngle = 90.0;
                    moved = true;
                    break;

                case Key.OemPlus:
                case Key.Add:
                    BtnZoomIn_Click(this, new RoutedEventArgs());
                    break;

                case Key.OemMinus:
                case Key.Subtract:
                    BtnZoomOut_Click(this, new RoutedEventArgs());
                    break;
            }

            if (moved)
            {
                e.Handled = true;
                _avoidanceEngine.UpdateWorldState(RadarDisplay.CenterLat, RadarDisplay.CenterLng, RadarDisplay.PlayerAngle, _ownSpeedMps, _spatialTree);
                UpdateTelemetryUI();
                CheckCollisions();
            }
        }

        /// <summary>
        /// 0.3도 전술 사거리 내의 비행기 충돌 및 격추 판정 (Bumffercar Field)
        /// </summary>
        private void CheckCollisions()
        {
            double pLat = RadarDisplay.CenterLat;
            double pLng = RadarDisplay.CenterLng;
            double range = RadarDisplay.AttackRangeDeg;

            // R-Tree 영역 쿼리
            var searchRect = new GeoRect(pLat - range, pLat + range, pLng - range, pLng + range);
            var candidates = new List<FlightDto>();
            _spatialTree.Query(searchRect, candidates);

            var destroyedNow = new List<FlightDto>();
            foreach (var flight in candidates)
            {
                if (Math.Abs(flight.Latitude - pLat) <= range && Math.Abs(flight.Longitude - pLng) <= range)
                {
                    destroyedNow.Add(flight);
                }
            }

            if (destroyedNow.Count == 0) return;

            // 격추 처리
            foreach (var target in destroyedNow)
            {
                _allFlights.Remove(target.Icao24);
                _destroyedFlightIds.Add(target.Icao24);

                // 환상적인 폭발 파티클 및 충격파 발생!
                RadarDisplay.TriggerExplosion(target.Latitude, target.Longitude);
            }

            // 점수 안전 누적 (무한 재귀 없음!)
            _score += destroyedNow.Count;
            TxtScore.Text = _score.ToString();
            TxtContactCount.Text = _allFlights.Count.ToString();

            // 효과음 알림 (간단한 시스템 사운드)
            try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
        }

        private void UpdateTelemetryUI()
        {
            TxtLat.Text = $"{RadarDisplay.CenterLat:F4}° {(RadarDisplay.CenterLat >= 0 ? "N" : "S")}";
            TxtLng.Text = $"{RadarDisplay.CenterLng:F4}° {(RadarDisplay.CenterLng >= 0 ? "E" : "W")}";

            string headingStr = RadarDisplay.PlayerAngle switch
            {
                0.0 => "000° (NORTH)",
                90.0 => "090° (EAST)",
                180.0 => "180° (SOUTH)",
                270.0 => "270° (WEST)",
                _ => $"{RadarDisplay.PlayerAngle:F1}°"
            };
            TxtHeading.Text = headingStr;
            TxtSpeed.Text = $"{_ownSpeedMps:F0} m/s";
            TxtZoom.Text = RadarDisplay.ZoomLevel.ToString();

            bool isAuto = ToggleAutoMode?.IsChecked == true;
            if (!isAuto)
            {
                TxtAutoSource.Text = "MANUAL";
                TxtAutoSource.Foreground = System.Windows.Media.Brushes.SlateGray;
                TxtRlCommand.Text = "ΔHDG +0.0° | ΔSPD +0.0";
            }
            else if (_lastCommand != null)
            {
                TxtAutoSource.Text = _lastCommand.ActiveSource;
                TxtAutoSource.Foreground = _lastCommand.ActiveSource switch
                {
                    "HARD_INTERLOCK" => System.Windows.Media.Brushes.Crimson,
                    "ONNX_RL" => System.Windows.Media.Brushes.DeepSkyBlue,
                    _ => System.Windows.Media.Brushes.SeaGreen
                };
                TxtRlCommand.Text = $"ΔHDG {_lastCommand.DeltaHeadingDeg:+0.0;-0.0;+0.0}° | ΔSPD {_lastCommand.DeltaSpeedMps:+0.0;-0.0;+0.0}";
            }
        }

        private void BtnMoveUp_Click(object sender, RoutedEventArgs e)
        {
            double step = 0.04 / Math.Pow(2, RadarDisplay.ZoomLevel - 7);
            RadarDisplay.CenterLat += step;
            RadarDisplay.PlayerAngle = 0.0;
            UpdateTelemetryUI();
            CheckCollisions();
            Focus();
        }

        private void BtnMoveDown_Click(object sender, RoutedEventArgs e)
        {
            double step = 0.04 / Math.Pow(2, RadarDisplay.ZoomLevel - 7);
            RadarDisplay.CenterLat -= step;
            RadarDisplay.PlayerAngle = 180.0;
            UpdateTelemetryUI();
            CheckCollisions();
            Focus();
        }

        private void BtnMoveLeft_Click(object sender, RoutedEventArgs e)
        {
            double step = 0.04 / Math.Pow(2, RadarDisplay.ZoomLevel - 7);
            RadarDisplay.CenterLng -= step;
            RadarDisplay.PlayerAngle = 270.0;
            UpdateTelemetryUI();
            CheckCollisions();
            Focus();
        }

        private void BtnMoveRight_Click(object sender, RoutedEventArgs e)
        {
            double step = 0.04 / Math.Pow(2, RadarDisplay.ZoomLevel - 7);
            RadarDisplay.CenterLng += step;
            RadarDisplay.PlayerAngle = 90.0;
            UpdateTelemetryUI();
            CheckCollisions();
            Focus();
        }

        private void BtnZoomIn_Click(object sender, RoutedEventArgs e)
        {
            if (RadarDisplay.ZoomLevel < 14)
            {
                RadarDisplay.ZoomLevel++;
                UpdateTelemetryUI();
            }
            Focus();
        }

        private void BtnZoomOut_Click(object sender, RoutedEventArgs e)
        {
            if (RadarDisplay.ZoomLevel > 4)
            {
                RadarDisplay.ZoomLevel--;
                UpdateTelemetryUI();
            }
            Focus();
        }

        private void BtnCenter_Click(object sender, RoutedEventArgs e)
        {
            RadarDisplay.CenterLat = 37.5665;
            RadarDisplay.CenterLng = 126.9780;
            RadarDisplay.ZoomLevel = 8;
            RadarDisplay.PlayerAngle = 0.0;
            UpdateTelemetryUI();
            CheckCollisions();
            Focus();
        }

        private void ToggleFilter_Changed(object sender, RoutedEventArgs e)
        {
            if (RadarDisplay == null || ToggleSweep == null || ToggleRings == null || ToggleTags == null || ToggleShield == null)
                return;

            RadarDisplay.ShowRadarSweep = (ToggleSweep.IsChecked == true);
            RadarDisplay.ShowRangeRings = (ToggleRings.IsChecked == true);
            RadarDisplay.ShowFlightTags = (ToggleTags.IsChecked == true);
            RadarDisplay.ShowShieldPulse = (ToggleShield.IsChecked == true);
            if (EffectsOverlay != null)
            {
                EffectsOverlay.ShowRadarSweep = RadarDisplay.ShowRadarSweep;
                EffectsOverlay.ShowRangeRings = RadarDisplay.ShowRangeRings;
                EffectsOverlay.ShowShieldPulse = RadarDisplay.ShowShieldPulse;
            }
            Focus();
        }

        private void AvoidanceEngine_OnCommandComputed(object? sender, AvoidanceCommand cmd)
        {
            if (cmd.ActiveSource == "MANUAL")
                return;

            Dispatcher.BeginInvoke(() =>
            {
                if (!IsLoaded)
                    return;

                _lastCommand = cmd;
                double newHeading = ((RadarDisplay.PlayerAngle + cmd.DeltaHeadingDeg) % 360.0 + 360.0) % 360.0;
                double newSpeed = Math.Clamp(_ownSpeedMps + cmd.DeltaSpeedMps, MinOwnSpeedMps, AvoidanceEngine.MaxOwnSpeedMps);
                double rad = newHeading * Math.PI / 180.0;
                double stepKm = (newSpeed / 1000.0) * AutoStepSeconds;
                double cosLat = Math.Max(0.1, Math.Cos(RadarDisplay.CenterLat * Math.PI / 180.0));
                double newLat = RadarDisplay.CenterLat + (stepKm * Math.Cos(rad)) / 111.0;
                double newLng = RadarDisplay.CenterLng + (stepKm * Math.Sin(rad)) / (111.0 * cosLat);

                _ownSpeedMps = newSpeed;
                RadarDisplay.UpdateOwnshipPose(newLat, newLng, newHeading);

                _avoidanceEngine.UpdateWorldState(newLat, newLng, newHeading, _ownSpeedMps, _spatialTree);
                UpdateTelemetryUI();
                CheckCollisions();
            });
        }

        private void ToggleAutoMode_Changed(object sender, RoutedEventArgs e)
        {
            if (_avoidanceEngine == null || ToggleAutoMode == null)
                return;

            bool isAuto = ToggleAutoMode.IsChecked == true;
            ToggleAutoMode.Content = isAuto ? "MODE: AUTO (1)" : "MODE: MANUAL (0)";
            _avoidanceEngine.TryUpdateParams(null, isAuto ? AvoidanceMode.Auto : AvoidanceMode.Manual, out _);
            UpdateTelemetryUI();
            Focus();
        }
    }
}
