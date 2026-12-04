using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace Moble_Proj01.Controls
{
    /// <summary>
    /// Transparent HUD effects overlay rendered above GMapRadarControl:
    /// Radar sweep beam, range rings, energy shield pulse, and collision explosion particles/shockwaves.
    /// </summary>
    public class RadarEffectsOverlay : FrameworkElement
    {
        private sealed class Particle
        {
            public double X, Y, Vx, Vy, Life, MaxLife, Size;
            public System.Windows.Media.Color Color;
        }

        private sealed class Shockwave
        {
            public double X, Y, Radius, MaxRadius, Opacity;
        }

        private readonly List<Particle> _particles = new();
        private readonly List<Shockwave> _shockwaves = new();
        private readonly Random _rand = new();
        private DateTime _lastFrame = DateTime.UtcNow;
        private double _sweepAngle = 0.0;

        public bool ShowRadarSweep { get; set; } = true;
        public bool ShowRangeRings { get; set; } = true;
        public bool ShowShieldPulse { get; set; } = true;

        public RadarEffectsOverlay()
        {
            IsHitTestVisible = false;
            CompositionTarget.Rendering += OnRendering;
        }

        public void TriggerExplosionAtScreen(double x, double y)
        {
            _shockwaves.Add(new Shockwave
            {
                X = x,
                Y = y,
                Radius = 10,
                MaxRadius = 85,
                Opacity = 1.0
            });

            System.Windows.Media.Color[] fireColors =
            {
                Colors.Cyan, Colors.Magenta, Colors.Orange, Colors.Yellow, Colors.White
            };
            for (int i = 0; i < 24; i++)
            {
                double angle = _rand.NextDouble() * Math.PI * 2.0;
                double speed = 40.0 + _rand.NextDouble() * 120.0;
                double life = 0.4 + _rand.NextDouble() * 0.5;
                _particles.Add(new Particle
                {
                    X = x,
                    Y = y,
                    Vx = Math.Cos(angle) * speed,
                    Vy = Math.Sin(angle) * speed,
                    Life = life,
                    MaxLife = life,
                    Size = 2.0 + _rand.NextDouble() * 4.0,
                    Color = fireColors[_rand.Next(fireColors.Length)]
                });
            }
        }

        private void OnRendering(object? sender, EventArgs e)
        {
            DateTime now = DateTime.UtcNow;
            double dt = Math.Min(0.1, (now - _lastFrame).TotalSeconds);
            _lastFrame = now;
            _sweepAngle = (_sweepAngle + dt * 100.0) % 360.0;

            for (int i = _shockwaves.Count - 1; i >= 0; i--)
            {
                var sw = _shockwaves[i];
                sw.Radius += 120.0 * dt;
                sw.Opacity = Math.Max(0.0, 1.0 - sw.Radius / sw.MaxRadius);
                if (sw.Opacity <= 0 || sw.Radius >= sw.MaxRadius)
                    _shockwaves.RemoveAt(i);
            }

            for (int i = _particles.Count - 1; i >= 0; i--)
            {
                var p = _particles[i];
                p.X += p.Vx * dt;
                p.Y += p.Vy * dt;
                p.Vx *= 0.96;
                p.Vy *= 0.96;
                p.Life -= dt;
                if (p.Life <= 0)
                    _particles.RemoveAt(i);
            }

            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            double w = ActualWidth;
            double h = ActualHeight;
            if (w <= 0 || h <= 0) return;

            double cx = w / 2.0;
            double cy = h / 2.0;
            double maxDim = Math.Min(w, h) * 0.45;

            if (ShowRangeRings)
            {
                var ringPen = new System.Windows.Media.Pen(
                    new SolidColorBrush(System.Windows.Media.Color.FromArgb(70, 56, 189, 248)), 1.0);
                for (int r = 1; r <= 3; r++)
                {
                    double radius = maxDim * (r / 3.0);
                    dc.DrawEllipse(null, ringPen, new System.Windows.Point(cx, cy), radius, radius);
                }
            }

            if (ShowRadarSweep)
            {
                double rad = _sweepAngle * Math.PI / 180.0;
                var endPt = new System.Windows.Point(cx + Math.Sin(rad) * maxDim, cy - Math.Cos(rad) * maxDim);
                var sweepPen = new System.Windows.Media.Pen(
                    new SolidColorBrush(System.Windows.Media.Color.FromArgb(140, 16, 185, 129)), 2.0);
                dc.DrawLine(sweepPen, new System.Windows.Point(cx, cy), endPt);
            }

            if (ShowShieldPulse)
            {
                double pulse = 24.0 + Math.Sin(DateTime.UtcNow.TimeOfDay.TotalSeconds * 5.0) * 4.0;
                var shieldPen = new System.Windows.Media.Pen(
                    new SolidColorBrush(System.Windows.Media.Color.FromArgb(160, 56, 189, 248)), 1.8);
                dc.DrawEllipse(null, shieldPen, new System.Windows.Point(cx, cy), pulse, pulse);
            }

            foreach (var sw in _shockwaves)
            {
                byte alpha = (byte)(sw.Opacity * 220);
                var pen = new System.Windows.Media.Pen(
                    new SolidColorBrush(System.Windows.Media.Color.FromArgb(alpha, 236, 72, 153)), 2.5);
                dc.DrawEllipse(null, pen, new System.Windows.Point(sw.X, sw.Y), sw.Radius, sw.Radius);
            }

            foreach (var p in _particles)
            {
                byte alpha = (byte)(Math.Clamp(p.Life / p.MaxLife, 0.0, 1.0) * 255);
                var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(alpha, p.Color.R, p.Color.G, p.Color.B));
                dc.DrawEllipse(brush, null, new System.Windows.Point(p.X, p.Y), p.Size, p.Size);
            }
        }
    }
}
