using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Color = System.Windows.Media.Color;
using Moble_Proj01.Models;
using Moble_Proj01.Services;

namespace Moble_Proj01.Controls
{
    /// <summary>
    /// 폭발 시 튀어나가는 시각 파티클
    /// </summary>
    public class ExplosionParticle
    {
        public double X { get; set; }
        public double Y { get; set; }
        public double Vx { get; set; }
        public double Vy { get; set; }
        public double Life { get; set; } = 1.0; // 1.0 -> 0.0
        public double MaxLife { get; set; } = 1.0;
        public double Size { get; set; } = 4.0;
        public Color Color { get; set; } = Colors.OrangeRed;
    }

    /// <summary>
    /// 충돌 폭발 이벤트 링
    /// </summary>
    public class ShockwaveRing
    {
        public double X { get; set; }
        public double Y { get; set; }
        public double Radius { get; set; } = 5.0;
        public double MaxRadius { get; set; } = 60.0;
        public double Opacity { get; set; } = 1.0;
    }

    /// <summary>
    /// 차세대 하이테크 전술 항공 레이더 캔버스 컨트롤 (WPF 하드웨어 가속 드로잉)
    /// </summary>
    public class RadarCanvas : FrameworkElement
    {
        private readonly VisualCollection _visuals;
        private readonly DrawingVisual _drawingVisual;
        private readonly List<ExplosionParticle> _particles = new List<ExplosionParticle>();
        private readonly List<ShockwaveRing> _shockwaves = new List<ShockwaveRing>();
        private readonly Random _rand = new Random();

        // 에셋 이미지
        private BitmapImage? _mainPlaneImg;
        private BitmapImage? _otherPlaneImg;

        // 레이더 회전 각도
        private double _sweepAngle = 0.0;
        private DateTime _lastFrameTime = DateTime.UtcNow;

        // 플레이어 상태
        public double CenterLat { get; set; } = 37.5665;
        public double CenterLng { get; set; } = 126.9780;
        public double PlayerAngle { get; set; } = 0.0;
        public int ZoomLevel { get; set; } = 8;
        public double AttackRangeDeg { get; set; } = 0.3; // 요격 반경 (0.3도)

        // 옵션 플래그
        public bool ShowRadarSweep { get; set; } = true;
        public bool ShowRangeRings { get; set; } = true;
        public bool ShowFlightTags { get; set; } = true;
        public bool ShowShieldPulse { get; set; } = true;
        public bool ShowDarkMapTiles { get; set; } = true;

        // 항공기 데이터 (렌더링 참조용)
        public Dictionary<string, FlightDto> CurrentFlights { get; set; } = new Dictionary<string, FlightDto>();

        // 타일 서비스
        public MapTileService? TileService { get; set; }

        public RadarCanvas()
        {
            _visuals = new VisualCollection(this);
            _drawingVisual = new DrawingVisual();
            _visuals.Add(_drawingVisual);

            LoadPlaneAssets();

            // 60FPS 렌더 루프
            CompositionTarget.Rendering += OnCompositionRendering;
        }

        private void LoadPlaneAssets()
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string mainPath = Path.Combine(baseDir, "assets", "main.png");
                string othersPath = Path.Combine(baseDir, "assets", "others.png");

                if (File.Exists(mainPath))
                {
                    _mainPlaneImg = new BitmapImage(new Uri(mainPath, UriKind.Absolute));
                }
                if (File.Exists(othersPath))
                {
                    _otherPlaneImg = new BitmapImage(new Uri(othersPath, UriKind.Absolute));
                }
            }
            catch
            {
                // 누락 시 벡터 도형으로 자체 대체 드로잉
            }
        }

        public void TriggerExplosion(double lat, double lng)
        {
            var (cx, cy) = LatLngToScreen(lat, lng);

            // 충격파 링 생성
            _shockwaves.Add(new ShockwaveRing
            {
                X = cx,
                Y = cy,
                Radius = 10,
                MaxRadius = 70,
                Opacity = 1.0
            });

            // 폭발 파티클 24개 방출
            Color[] fireColors = { Colors.Cyan, Colors.Magenta, Colors.Orange, Colors.Yellow, Colors.White };
            for (int i = 0; i < 24; i++)
            {
                double angle = _rand.NextDouble() * Math.PI * 2.0;
                double speed = 40.0 + _rand.NextDouble() * 120.0;
                double life = 0.4 + _rand.NextDouble() * 0.5;

                _particles.Add(new ExplosionParticle
                {
                    X = cx,
                    Y = cy,
                    Vx = Math.Cos(angle) * speed,
                    Vy = Math.Sin(angle) * speed,
                    Life = life,
                    MaxLife = life,
                    Size = 2.0 + _rand.NextDouble() * 4.0,
                    Color = fireColors[_rand.Next(fireColors.Length)]
                });
            }
        }

        private void OnCompositionRendering(object? sender, EventArgs e)
        {
            DateTime now = DateTime.UtcNow;
            double dt = (now - _lastFrameTime).TotalSeconds;
            if (dt > 0.1) dt = 0.1;
            _lastFrameTime = now;

            // 레이더 빔 회전 (초당 90도 회전)
            _sweepAngle = (_sweepAngle + dt * 100.0) % 360.0;

            // 파티클 업데이트
            for (int i = _particles.Count - 1; i >= 0; i--)
            {
                var p = _particles[i];
                p.X += p.Vx * dt;
                p.Y += p.Vy * dt;
                p.Life -= dt;
                if (p.Life <= 0)
                {
                    _particles.RemoveAt(i);
                }
            }

            // 충격파 링 업데이트
            for (int i = _shockwaves.Count - 1; i >= 0; i--)
            {
                var ring = _shockwaves[i];
                ring.Radius += 120.0 * dt;
                ring.Opacity = Math.Max(0.0, 1.0 - (ring.Radius / ring.MaxRadius));
                if (ring.Opacity <= 0 || ring.Radius >= ring.MaxRadius)
                {
                    _shockwaves.RemoveAt(i);
                }
            }

            RenderRadar();
        }

        private (double x, double y) LatLngToScreen(double lat, double lng)
        {
            double w = ActualWidth > 0 ? ActualWidth : 800;
            double h = ActualHeight > 0 ? ActualHeight : 600;
            double cx = w / 2.0;
            double cy = h / 2.0;

            var (centerPx, centerPy) = MapTileService.LatLngToPixel(CenterLat, CenterLng, ZoomLevel);
            var (targetPx, targetPy) = MapTileService.LatLngToPixel(lat, lng, ZoomLevel);

            return (cx + (targetPx - centerPx), cy + (targetPy - centerPy));
        }

        private void RenderRadar()
        {
            try
            {
                double width = ActualWidth;
                double height = ActualHeight;
                if (width <= 0 || height <= 0) return;

                double cx = width / 2.0;
                double cy = height / 2.0;
                double maxDim = Math.Max(width, height);

                using (DrawingContext dc = _drawingVisual.RenderOpen())
                {
                    // 1. 깊은 심연의 전술 레이더 배경
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(10, 14, 23)), null, new Rect(0, 0, width, height));

                    // 2. 배경 전술 헥사/사각 그리드 라인
                    DrawTacticalGrid(dc, width, height);

                    // 3. 거리 동심원 (Range Rings) 및 방위각 스포크 (Azimuth Lines)
                    if (ShowRangeRings)
                    {
                        DrawAzimuthAndRangeRings(dc, cx, cy, maxDim);
                    }

                    // 4. 360도 회전 레이더 스위퍼 (Sweep Beam)
                    if (ShowRadarSweep)
                    {
                        DrawRadarSweepBeam(dc, cx, cy, maxDim);
                    }

                    // 5. 플레이어 0.3도 요격 에너지 쉴드 (Bumffercar Field)
                    if (ShowShieldPulse)
                    {
                        DrawPlayerEnergyShield(dc, cx, cy);
                    }

                    // 6. 타깃 항공기들 렌더링
                    DrawTargetFlights(dc, cx, cy);

                    // 7. 플레이어 전투기 본체 렌더링
                    DrawPlayerFighter(dc, cx, cy);

                    // 8. 충격파 링 및 폭발 파티클 이펙트
                    DrawExplosionsAndShockwaves(dc);

                    // 9. 테두리 HUD 프레임 및 나침반 방위각 텍스트
                    DrawHudVignetteAndCompass(dc, width, height, cx, cy);
                }
            }
            catch (Exception ex)
            {
                // 렌더링 결함 자가 치유 (프레임 드롭 방지)
                SelfHealingManager.Instance.RecordHeal("RENDER_GLITCH", $"프레임 렌더링 결함 감지 및 자가 복구: {ex.Message}");
            }
        }

        private void DrawTacticalGrid(DrawingContext dc, double width, double height)
        {
            var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(18, 0, 255, 200)), 1.0);
            gridPen.Freeze();

            double step = 80.0;
            for (double x = 0; x < width; x += step)
            {
                dc.DrawLine(gridPen, new Point(x, 0), new Point(x, height));
            }
            for (double y = 0; y < height; y += step)
            {
                dc.DrawLine(gridPen, new Point(0, y), new Point(width, y));
            }
        }

        private void DrawAzimuthAndRangeRings(DrawingContext dc, double cx, double cy, double maxDim)
        {
            var ringPen = new Pen(new SolidColorBrush(Color.FromArgb(50, 0, 230, 160)), 1.2);
            ringPen.DashStyle = DashStyles.Dash;
            ringPen.Freeze();

            var boldRingPen = new Pen(new SolidColorBrush(Color.FromArgb(75, 0, 255, 175)), 1.5);
            boldRingPen.Freeze();

            // 4단계 동심원
            double[] radii = { 100, 220, 360, 520 };
            string[] distLabels = { "15 KM", "35 KM", "60 KM", "100 KM" };

            var font = new Typeface(new FontFamily("Segoe UI, Consolas"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

            for (int i = 0; i < radii.Length; i++)
            {
                double r = radii[i];
                dc.DrawEllipse(null, (i % 2 == 1) ? boldRingPen : ringPen, new Point(cx, cy), r, r);

                var ft = new FormattedText(distLabels[i], CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    font, 10, new SolidColorBrush(Color.FromArgb(120, 0, 240, 170)), 1.0);
                dc.DrawText(ft, new Point(cx + 6, cy - r + 3));
            }

            // 십자선 (Crosshairs)
            var crossPen = new Pen(new SolidColorBrush(Color.FromArgb(60, 0, 240, 170)), 1.0);
            crossPen.Freeze();
            dc.DrawLine(crossPen, new Point(cx, 0), new Point(cx, ActualHeight));
            dc.DrawLine(crossPen, new Point(0, cy), new Point(ActualWidth, cy));

            // 45도 사선
            var diagPen = new Pen(new SolidColorBrush(Color.FromArgb(25, 0, 240, 170)), 1.0);
            diagPen.DashStyle = DashStyles.Dot;
            diagPen.Freeze();

            double diagLen = maxDim * 0.8;
            for (int a = 45; a < 360; a += 90)
            {
                double rad = a * Math.PI / 180.0;
                dc.DrawLine(diagPen, new Point(cx, cy), new Point(cx + Math.Cos(rad) * diagLen, cy + Math.Sin(rad) * diagLen));
            }
        }

        private void DrawRadarSweepBeam(DrawingContext dc, double cx, double cy, double maxDim)
        {
            double sweepRad = _sweepAngle * Math.PI / 180.0;
            double beamLength = maxDim * 0.75;
            double bx = cx + Math.Cos(sweepRad) * beamLength;
            double by = cy + Math.Sin(sweepRad) * beamLength;

            // 날카로운 리딩 에지 빔 라인
            var beamPen = new Pen(new SolidColorBrush(Color.FromArgb(220, 50, 255, 210)), 1.8);
            beamPen.Freeze();
            dc.DrawLine(beamPen, new Point(cx, cy), new Point(bx, by));

            // 뒤따라오는 은은한 원뿔형 부채꼴 그라데이션 잔상
            var sweepBrush = new RadialGradientBrush
            {
                Center = new Point(0.5, 0.5),
                GradientOrigin = new Point(0.5, 0.5),
                RadiusX = 0.5,
                RadiusY = 0.5
            };
            sweepBrush.GradientStops.Add(new GradientStop(Color.FromArgb(60, 0, 255, 170), 0.0));
            sweepBrush.GradientStops.Add(new GradientStop(Color.FromArgb(25, 0, 200, 150), 0.5));
            sweepBrush.GradientStops.Add(new GradientStop(Colors.Transparent, 1.0));
            sweepBrush.Freeze();

            // 부채꼴 Path
            var streamGeom = new StreamGeometry();
            using (var ctx = streamGeom.Open())
            {
                double trailRad = (_sweepAngle - 45.0) * Math.PI / 180.0;
                double tx = cx + Math.Cos(trailRad) * beamLength;
                double ty = cy + Math.Sin(trailRad) * beamLength;

                ctx.BeginFigure(new Point(cx, cy), true, true);
                ctx.LineTo(new Point(tx, ty), true, false);
                ctx.ArcTo(new Point(bx, by), new Size(beamLength, beamLength), 45.0, false, SweepDirection.Clockwise, true, false);
            }
            streamGeom.Freeze();

            var fanBrush = new SolidColorBrush(Color.FromArgb(28, 0, 255, 180));
            fanBrush.Freeze();
            dc.DrawGeometry(fanBrush, null, streamGeom);
        }

        private void DrawPlayerEnergyShield(DrawingContext dc, double cx, double cy)
        {
            // 0.3도 거리의 픽셀 반경 계산
            var (cPx, cPy) = MapTileService.LatLngToPixel(CenterLat, CenterLng, ZoomLevel);
            var (edgePx, edgePy) = MapTileService.LatLngToPixel(CenterLat, CenterLng + AttackRangeDeg, ZoomLevel);
            double shieldRadius = Math.Abs(edgePx - cPx);
            if (shieldRadius < 15) shieldRadius = 15;

            // 시간에 따른 펄스 파동
            double pulse = Math.Sin(DateTime.UtcNow.TimeOfDay.TotalSeconds * 4.0) * 0.15;
            double r = shieldRadius * (1.0 + pulse);

            // 반투명 네온 퍼플/사이안 에너지 돔
            var shieldPen = new Pen(new SolidColorBrush(Color.FromArgb(140, 168, 85, 247)), 2.0);
            shieldPen.Freeze();

            var innerBrush = new RadialGradientBrush();
            innerBrush.GradientStops.Add(new GradientStop(Color.FromArgb(35, 192, 132, 252), 0.6));
            innerBrush.GradientStops.Add(new GradientStop(Color.FromArgb(70, 147, 51, 234), 0.95));
            innerBrush.GradientStops.Add(new GradientStop(Colors.Transparent, 1.0));
            innerBrush.Freeze();

            dc.DrawEllipse(innerBrush, shieldPen, new Point(cx, cy), r, r);

            // 쉴드 외곽 회전 점선 링
            var dashedPen = new Pen(new SolidColorBrush(Color.FromArgb(100, 216, 180, 254)), 1.2);
            dashedPen.DashStyle = DashStyles.DashDot;
            dashedPen.Freeze();
            dc.DrawEllipse(null, dashedPen, new Point(cx, cy), r + 4, r + 4);
        }

        private void DrawPlayerFighter(DrawingContext dc, double cx, double cy)
        {
            dc.PushTransform(new TranslateTransform(cx, cy));
            dc.PushTransform(new RotateTransform(PlayerAngle));

            // 애프터버너 제트 화염 글로우
            var flameBrush = new RadialGradientBrush();
            flameBrush.GradientStops.Add(new GradientStop(Color.FromArgb(240, 0, 240, 255), 0.0));
            flameBrush.GradientStops.Add(new GradientStop(Color.FromArgb(180, 255, 120, 0), 0.5));
            flameBrush.GradientStops.Add(new GradientStop(Colors.Transparent, 1.0));
            flameBrush.Freeze();

            dc.DrawEllipse(flameBrush, null, new Point(0, 26), 9, 16);

            // 전투기 이미지 렌더링
            if (_mainPlaneImg != null)
            {
                double pw = 48.0;
                double ph = 48.0;
                dc.DrawImage(_mainPlaneImg, new Rect(-pw / 2.0, -ph / 2.0, pw, ph));
            }
            else
            {
                // 벡터 스텔스 전투기 폴리곤 드로잉 (이미지 로드 실패 시에도 완벽한 그래픽)
                var stealthBrush = new LinearGradientBrush(Color.FromRgb(30, 41, 59), Color.FromRgb(15, 23, 42), 90);
                var stealthPen = new Pen(new SolidColorBrush(Color.FromArgb(240, 56, 189, 248)), 2.0);
                stealthBrush.Freeze();
                stealthPen.Freeze();

                var geom = new StreamGeometry();
                using (var gc = geom.Open())
                {
                    gc.BeginFigure(new Point(0, -26), true, true);
                    gc.LineTo(new Point(18, 16), true, false);
                    gc.LineTo(new Point(6, 12), true, false);
                    gc.LineTo(new Point(0, 20), true, false);
                    gc.LineTo(new Point(-6, 12), true, false);
                    gc.LineTo(new Point(-18, 16), true, false);
                }
                geom.Freeze();
                dc.DrawGeometry(stealthBrush, stealthPen, geom);
            }

            dc.Pop(); // Rotate
            dc.Pop(); // Translate
        }

        private void DrawTargetFlights(DrawingContext dc, double cx, double cy)
        {
            var font = new Typeface(new FontFamily("Consolas, Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            var tagBgBrush = new SolidColorBrush(Color.FromArgb(170, 15, 23, 42));
            var tagBorderPen = new Pen(new SolidColorBrush(Color.FromArgb(100, 0, 240, 170)), 1.0);
            tagBgBrush.Freeze();
            tagBorderPen.Freeze();

            var lockOnPen = new Pen(new SolidColorBrush(Color.FromArgb(230, 239, 68, 68)), 1.5);
            lockOnPen.Freeze();

            foreach (var flight in CurrentFlights.Values)
            {
                var (fx, fy) = LatLngToScreen(flight.Latitude, flight.Longitude);

                // 화면 밖 클리핑
                if (fx < -50 || fx > ActualWidth + 50 || fy < -50 || fy > ActualHeight + 50)
                    continue;

                // 플레이어와의 위경도 거리 검사 (요격 범위 내인지)
                double dLat = Math.Abs(flight.Latitude - CenterLat);
                double dLng = Math.Abs(flight.Longitude - CenterLng);
                bool inAttackRange = (dLat <= AttackRangeDeg && dLng <= AttackRangeDeg);

                // 락온 타겟 경고 표시
                if (inAttackRange)
                {
                    double lockR = 24.0 + Math.Sin(DateTime.UtcNow.TimeOfDay.TotalSeconds * 8.0) * 4.0;
                    dc.DrawEllipse(null, lockOnPen, new Point(fx, fy), lockR, lockR);

                    var lockText = new FormattedText("LOCK-ON", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                        font, 9, Brushes.Tomato, 1.0);
                    dc.DrawText(lockText, new Point(fx - 20, fy - lockR - 12));
                }

                // 침로 벡터 선 (TrueTrack)
                double trackRad = flight.TrueTrack * Math.PI / 180.0;
                double vecLen = 22.0;
                var vecPen = new Pen(new SolidColorBrush(Color.FromArgb(140, 255, 180, 0)), 1.2);
                vecPen.Freeze();
                dc.DrawLine(vecPen, new Point(fx, fy), new Point(fx + Math.Sin(trackRad) * vecLen, fy - Math.Cos(trackRad) * vecLen));

                // 항공기 아이콘 렌더링
                dc.PushTransform(new TranslateTransform(fx, fy));
                dc.PushTransform(new RotateTransform(flight.TrueTrack));

                if (_otherPlaneImg != null)
                {
                    double ow = 28.0;
                    double oh = 28.0;
                    dc.DrawImage(_otherPlaneImg, new Rect(-ow / 2.0, -oh / 2.0, ow, oh));
                }
                else
                {
                    var planeBrush = inAttackRange ? Brushes.Red : Brushes.Orange;
                    dc.DrawEllipse(planeBrush, null, new Point(0, 0), 4, 4);
                }

                dc.Pop(); // Rotate
                dc.Pop(); // Translate

                // HUD 데이터 태그 (편명, ICAO, 고도)
                if (ShowFlightTags)
                {
                    string info = $"{flight.Callsign}\nHDG:{flight.TrueTrack:F0}°";
                    var ft = new FormattedText(info, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                        font, 9, inAttackRange ? Brushes.Tomato : new SolidColorBrush(Color.FromRgb(165, 243, 252)), 1.0);

                    var tagRect = new Rect(fx + 14, fy - 16, ft.Width + 8, ft.Height + 4);
                    dc.DrawRoundedRectangle(tagBgBrush, tagBorderPen, tagRect, 3, 3);
                    dc.DrawText(ft, new Point(fx + 18, fy - 14));
                }
            }
        }

        private void DrawExplosionsAndShockwaves(DrawingContext dc)
        {
            // 충격파 링
            foreach (var ring in _shockwaves)
            {
                byte alpha = (byte)(ring.Opacity * 220);
                var ringPen = new Pen(new SolidColorBrush(Color.FromArgb(alpha, 255, 80, 80)), 2.5);
                ringPen.Freeze();
                dc.DrawEllipse(null, ringPen, new Point(ring.X, ring.Y), ring.Radius, ring.Radius);
            }

            // 불꽃 파편 파티클
            foreach (var p in _particles)
            {
                double lifeRatio = p.Life / p.MaxLife;
                byte alpha = (byte)(lifeRatio * 255);
                var pColor = Color.FromArgb(alpha, p.Color.R, p.Color.G, p.Color.B);
                var pBrush = new SolidColorBrush(pColor);
                pBrush.Freeze();

                double size = p.Size * lifeRatio;
                dc.DrawEllipse(pBrush, null, new Point(p.X, p.Y), size, size);
            }
        }

        private void DrawHudVignetteAndCompass(DrawingContext dc, double width, double height, double cx, double cy)
        {
            // 외곽 코너 HUD 꺾쇠 장식
            var cornerPen = new Pen(new SolidColorBrush(Color.FromArgb(160, 0, 240, 170)), 2.0);
            cornerPen.Freeze();
            double cSize = 25.0;
            double pad = 15.0;

            // 좌상단
            dc.DrawLine(cornerPen, new Point(pad, pad), new Point(pad + cSize, pad));
            dc.DrawLine(cornerPen, new Point(pad, pad), new Point(pad, pad + cSize));
            // 우상단
            dc.DrawLine(cornerPen, new Point(width - pad, pad), new Point(width - pad - cSize, pad));
            dc.DrawLine(cornerPen, new Point(width - pad, pad), new Point(width - pad, pad + cSize));
            // 좌하단
            dc.DrawLine(cornerPen, new Point(pad, height - pad), new Point(pad + cSize, height - pad));
            dc.DrawLine(cornerPen, new Point(pad, height - pad), new Point(pad, height - pad - cSize));
            // 우하단
            dc.DrawLine(cornerPen, new Point(width - pad, height - pad), new Point(width - pad - cSize, height - pad));
            dc.DrawLine(cornerPen, new Point(width - pad, height - pad), new Point(width - pad, height - pad - cSize));
        }

        protected override int VisualChildrenCount => _visuals.Count;
        protected override Visual GetVisualChild(int index) => _visuals[index];
    }
}
