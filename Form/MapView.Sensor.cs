using GMap.NET;
using Moble_Proj01.Services;
using System;
using System.Drawing;
using System.Linq;

namespace Moble_Proj01.Form
{
    /// <summary>
    /// Thermal sensor x data (coredocs 12.5/12.6). The Webots supervisor POSTs its tracks to :18080/sensor, the app
    /// matches them to the nearest-K data aircraft and answers with the classes; the minimap draws
    /// yellow = unidentified (seen, not in the data), red = closing, green ring = data aircraft confirmed by the sensor.
    /// </summary>
    public partial class MapView
    {
        private volatile SensorPicture? _sensorPicture;
        private static readonly TimeSpan SensorStale = TimeSpan.FromSeconds(2);

        private object HandleSensorFrame(string body)
        {
            var f = SensorFusion.Parse(body);
            var data = _lastNearest.Select(e => e.Flight).ToList();
            double lat = f.OwnLat ?? gMapControl1.Position.Lat, lng = f.OwnLng ?? gMapControl1.Position.Lng, alt = f.OwnAltM ?? _ownAltM;
            var pic = SensorFusion.Classify(f, lat, lng, alt, data, DateTime.UtcNow);
            var prev = _sensorPicture;
            _sensorPicture = pic;
            if (pic.Closing > 0 && (prev == null || prev.Closing == 0))
                AppendChatLineSafe($"[SENSOR] 접근 경고: 방위 {pic.Tracks.First(t => t.Closing).BearingDeg:F0}° 일정 + 크기 증가");
            return new
            {
                ok = true,
                matched = pic.Matched,
                unidentified = pic.Unidentified,
                closing = pic.Closing,
                tracks = pic.Tracks.Select(t => new { id = t.Id, cls = t.Class, icao24 = t.Icao24, callsign = t.Callsign, closing = t.Closing }),
                data_only = pic.DataOnly.Select(d => new { icao24 = d.Icao24, in_fov = d.InFov }),
            };
        }

        /// <summary>Minimap sensor layer; called from DrawNearestOverlay (centre = own aircraft).</summary>
        private void DrawSensorOverlay(Graphics g, float cx, float cy)
        {
            var pic = _sensorPicture;
            if (pic == null || DateTime.UtcNow - pic.ReceivedUtc > SensorStale) return;
            float r = Math.Min(gMapControl1.Width, gMapControl1.Height) * 0.45f;
            foreach (var t in pic.Tracks)
            {
                Color col = t.Closing ? Color.Red : (t.Class == SensorFusion.Unidentified ? Color.Yellow : Color.Lime);
                if (t.Class == SensorFusion.Matched)
                {
                    var e = _lastNearest.FirstOrDefault(x => x.Flight.icao24 == t.Icao24);
                    if (e == null) continue;
                    GPoint p = gMapControl1.FromLatLngToLocal(new PointLatLng(e.Flight.Latitude, e.Flight.Longitude));
                    using var pen = new Pen(col, 2f);
                    g.DrawEllipse(pen, p.X - 16, p.Y - 16, 32, 32);
                    continue;
                }
                // unidentified: a camera gives bearing only (no range) -> marker on the bearing line at 70 % of the wedge
                double rad = t.BearingDeg * Math.PI / 180.0;
                float px = cx + (float)(Math.Sin(rad) * r * 0.7), py = cy - (float)(Math.Cos(rad) * r * 0.7);
                using (var pen = new Pen(Color.FromArgb(160, col), 1f) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash })
                    g.DrawLine(pen, cx, cy, px, py);
                // owner decision 2026-12-09 (coredocs 17, Q1 = a): the unidentified symbol is the base fighter marker
                // (same image as data aircraft, others.png) tinted yellow / red, instead of a diamond
                DrawTintedMarker(g, others, px, py, 26f, col);
                using var f = new Font("Segoe UI", 8f, FontStyle.Bold);
                using var lb = new SolidBrush(col);
                g.DrawString(t.Closing ? $"? {t.TtcS:F0}s" : "?", f, lb, px + 13, py - 8);
            }
        }
        /// <summary>Draw a marker bitmap centred at (x, y), recoloured to <paramref name="tint"/> (alpha kept).</summary>
        private static void DrawTintedMarker(Graphics g, Image img, float x, float y, float size, Color tint)
        {
            var cm = new System.Drawing.Imaging.ColorMatrix(new[]
            {
                new float[] { 0, 0, 0, 0, 0 },
                new float[] { 0, 0, 0, 0, 0 },
                new float[] { 0, 0, 0, 0, 0 },
                new float[] { 0, 0, 0, 1, 0 },
                new float[] { tint.R / 255f, tint.G / 255f, tint.B / 255f, 0, 1 },
            });
            using var ia = new System.Drawing.Imaging.ImageAttributes();
            ia.SetColorMatrix(cm);
            float h = size * img.Height / Math.Max(1, img.Width);
            g.DrawImage(img, new[] { new PointF(x - size / 2, y - h / 2), new PointF(x + size / 2, y - h / 2), new PointF(x - size / 2, y + h / 2) },
                new RectangleF(0, 0, img.Width, img.Height), GraphicsUnit.Pixel, ia);
        }
    }
}
