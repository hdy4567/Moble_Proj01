using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GMap.NET;
using GMap.NET.MapProviders;
using GMap.NET.WindowsPresentation;
using Moble_Proj01.Models;
using Image = System.Windows.Controls.Image;

namespace Moble_Proj01.Controls
{
    /// <summary>
    /// Native WPF GMap.NET control restoring original OpenStreetMap + fighter jet markers (main.png / others.png).
    /// </summary>
    public class GMapRadarControl : GMapControl
    {
        private BitmapImage? _mainJetImage;
        private BitmapImage? _otherJetImage;
        private GMapMarker? _ownshipMarker;

        private double _centerLat = 37.5665;
        private double _centerLng = 126.9780;
        private int _zoomLevel = 8;
        private double _playerAngle = 0.0;
        private Dictionary<string, FlightDto> _currentFlights = new();

        public event Action<double, double>? ExplosionScreenRequested;

        public double CenterLat
        {
            get => _centerLat;
            set
            {
                _centerLat = value;
                Position = new PointLatLng(_centerLat, _centerLng);
                UpdateOwnshipMarker();
            }
        }

        public double CenterLng
        {
            get => _centerLng;
            set
            {
                _centerLng = value;
                Position = new PointLatLng(_centerLat, _centerLng);
                UpdateOwnshipMarker();
            }
        }

        public int ZoomLevel
        {
            get => _zoomLevel;
            set
            {
                _zoomLevel = Math.Clamp(value, 4, 18);
                Zoom = _zoomLevel;
            }
        }

        public double PlayerAngle
        {
            get => _playerAngle;
            set
            {
                _playerAngle = value;
                UpdateOwnshipMarker();
            }
        }

        public double AttackRangeDeg { get; set; } = 0.30;
        public bool ShowRadarSweep { get; set; } = true;
        public bool ShowRangeRings { get; set; } = true;
        public bool ShowFlightTags { get; set; } = true;
        public bool ShowShieldPulse { get; set; } = true;

        public Dictionary<string, FlightDto> CurrentFlights
        {
            get => _currentFlights;
            set
            {
                _currentFlights = value ?? new Dictionary<string, FlightDto>();
                RefreshFlightMarkers();
            }
        }

        public GMapRadarControl()
        {
            LoadJetAssets();

            GMapProvider.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) GMap.NET/1.0";
            MapProvider = OpenStreetMapProvider.Instance;
            GMaps.Instance.Mode = AccessMode.ServerAndCache;

            string cachePath = Path.Combine(AppContext.BaseDirectory, "MapCache");
            Directory.CreateDirectory(cachePath);
            CacheLocation = cachePath;

            MinZoom = 4;
            MaxZoom = 24;
            Zoom = _zoomLevel;
            Position = new PointLatLng(_centerLat, _centerLng);
            ShowCenter = false;
            CanDragMap = true;
            DragButton = MouseButton.Left;

            UpdateOwnshipMarker();
        }

        private void LoadJetAssets()
        {
            string baseDir = AppContext.BaseDirectory;
            string mainPath = Path.Combine(baseDir, "assets", "main.png");
            string othersPath = Path.Combine(baseDir, "assets", "others.png");

            if (File.Exists(mainPath))
            {
                _mainJetImage = LoadBitmap(mainPath);
            }
            if (File.Exists(othersPath))
            {
                _otherJetImage = LoadBitmap(othersPath);
            }
        }

        private static BitmapImage LoadBitmap(string path)
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }

        public void UpdateOwnshipPose(double lat, double lng, double angle)
        {
            _centerLat = lat;
            _centerLng = lng;
            _playerAngle = angle;
            Position = new PointLatLng(_centerLat, _centerLng);

            if (_ownshipMarker == null)
            {
                UpdateOwnshipMarker();
                return;
            }

            _ownshipMarker.Position = Position;
            if (_ownshipMarker.Shape is Image img)
            {
                if (img.RenderTransform is RotateTransform rt)
                {
                    rt.Angle = _playerAngle;
                }
                else
                {
                    img.RenderTransform = new RotateTransform(_playerAngle);
                }
            }
        }

        private void UpdateOwnshipMarker()
        {
            if (_ownshipMarker != null)
            {
                Markers.Remove(_ownshipMarker);
            }

            UIElement shape;
            if (_mainJetImage != null)
            {
                shape = new Image
                {
                    Source = _mainJetImage,
                    Width = 38,
                    Height = 38,
                    RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
                    RenderTransform = new RotateTransform(_playerAngle)
                };
            }
            else
            {
                shape = new Border
                {
                    Width = 14,
                    Height = 14,
                    CornerRadius = new CornerRadius(7),
                    Background = System.Windows.Media.Brushes.Cyan
                };
            }

            _ownshipMarker = new GMapMarker(new PointLatLng(_centerLat, _centerLng))
            {
                Shape = shape,
                Offset = new System.Windows.Point(-19, -19),
                ZIndex = 100
            };
            Markers.Add(_ownshipMarker);
        }

        private void RefreshFlightMarkers()
        {
            Markers.Clear();

            foreach (var flight in _currentFlights.Values)
            {
                var panel = new StackPanel { Orientation = System.Windows.Controls.Orientation.Vertical };
                if (_otherJetImage != null)
                {
                    panel.Children.Add(new Image
                    {
                        Source = _otherJetImage,
                        Width = 28,
                        Height = 28,
                        RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
                        RenderTransform = new RotateTransform(flight.TrueTrack)
                    });
                }

                if (ShowFlightTags && !string.IsNullOrWhiteSpace(flight.Callsign))
                {
                    panel.Children.Add(new Border
                    {
                        Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(180, 15, 23, 42)),
                        CornerRadius = new CornerRadius(3),
                        Padding = new Thickness(4, 1, 4, 1),
                        Child = new TextBlock
                        {
                            Text = flight.Callsign,
                            Foreground = System.Windows.Media.Brushes.White,
                            FontSize = 10,
                            FontWeight = FontWeights.Bold
                        }
                    });
                }

                var marker = new GMapMarker(new PointLatLng(flight.Latitude, flight.Longitude))
                {
                    Shape = panel,
                    Offset = new System.Windows.Point(-14, -14),
                    ZIndex = 10
                };
                Markers.Add(marker);
            }

            UpdateOwnshipMarker();
        }

        public void TriggerExplosion(double lat, double lng)
        {
            var pt = FromLatLngToLocal(new PointLatLng(lat, lng));
            ExplosionScreenRequested?.Invoke(pt.X, pt.Y);
        }
    }
}
