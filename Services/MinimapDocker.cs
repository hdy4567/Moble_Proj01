using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;

namespace Moble_Proj01.Services
{
    /// <summary>
    /// Finds the Webots main window and computes where the G-map minimap goes (bottom-right corner of the
    /// Webots 3D view, like a game minimap). The minimap is a separate top-level window OWNED by the Webots
    /// window (GWLP_HWNDPARENT): it stays above Webots and minimises with it, without being global TopMost.
    /// Webots keeps its own OpenGL rendering; the minimap keeps GMap's tile cache/markers — no resource is
    /// duplicated in the other process.
    /// </summary>
    public static class MinimapDocker
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
        private const uint GW_OWNER = 4;
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int index, IntPtr value);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong32(IntPtr hWnd, int index, int value);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT rect, int size);

        private const int GWLP_HWNDPARENT = -8;
        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

        /// <summary>
        /// Largest visible top-level window of a running webots-bin process, or IntPtr.Zero. While a world loads,
        /// Process.MainWindowHandle can be the small "Loading world" dialog, which later hides but stays a valid
        /// handle, so the minimap would dock to the dialog's old frame. Taking the largest visible window avoids that.
        /// </summary>
        public static IntPtr FindWebotsWindow()
        {
            var pids = new System.Collections.Generic.HashSet<uint>();
            foreach (var p in Process.GetProcessesByName("webots-bin"))
            {
                pids.Add((uint)p.Id);
                p.Dispose();
            }
            if (pids.Count == 0) return IntPtr.Zero;
            IntPtr best = IntPtr.Zero;
            long bestArea = 0;
            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out uint pid);
                if (!pids.Contains(pid) || !IsWindowVisible(h) || GetWindow(h, GW_OWNER) != IntPtr.Zero) return true;
                var f = FrameOf(h);
                long area = (long)f.Width * f.Height;
                if (area > bestArea) { bestArea = area; best = h; }
                return true;
            }, IntPtr.Zero);
            return best;
        }

        public static bool IsAlive(IntPtr h) => h != IntPtr.Zero && IsWindow(h);
        /// <summary>Alive and currently shown (a hidden loading dialog is not a valid dock target).</summary>
        public static bool IsUsable(IntPtr h) => IsAlive(h) && (IsWindowVisible(h) || IsIconic(h));
        public static bool IsMinimized(IntPtr h) => IsIconic(h);

        /// <summary>Visible frame of a window (DWM bounds without the invisible resize border).</summary>
        public static Rectangle FrameOf(IntPtr h)
        {
            RECT r;
            if (DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out r, Marshal.SizeOf<RECT>()) != 0)
                GetWindowRect(h, out r);
            return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        }

        /// <summary>
        /// The Webots 3D view is a native child window; it is the largest visible child. Falls back to the
        /// whole Webots window when no child is found.
        /// </summary>
        public static Rectangle Find3DViewRect(IntPtr webots)
        {
            Rectangle best = Rectangle.Empty;
            long bestArea = 0;
            EnumChildWindows(webots, (child, _) =>
            {
                if (!IsWindowVisible(child)) return true;
                if (!GetWindowRect(child, out var r)) return true;
                var rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                long area = (long)rect.Width * rect.Height;
                if (area > bestArea) { bestArea = area; best = rect; }
                return true;
            }, IntPtr.Zero);
            var frame = FrameOf(webots);
            // ignore tiny children and children covering (almost) the whole window (container widgets)
            if (bestArea < 200 * 150 || bestArea > (long)frame.Width * frame.Height * 95 / 100) return frame;
            return best;
        }

        /// <summary>Top-left of a w×h minimap in the bottom-right corner of the given view rectangle.</summary>
        public static Point DockPosition(Rectangle view, Size minimap, int margin)
            => new(view.Right - minimap.Width - margin, view.Bottom - minimap.Height - margin);

        public static void SetOwner(IntPtr window, IntPtr owner)
        {
            if (IntPtr.Size == 8) SetWindowLongPtr64(window, GWLP_HWNDPARENT, owner);
            else SetWindowLong32(window, GWLP_HWNDPARENT, owner.ToInt32());
        }
    }

    /// <summary>C# twin of sim3d/colormap.py: HSV ramp blue (cold) → red (hot) for the SYNTHETIC temperature.</summary>
    public static class ThermalColormap
    {
        public const double TMinC = -40.0, TMaxC = 80.0, HueColdDeg = 240.0;

        public static Color FromTemp(double tC, int alpha = 255)
        {
            double f = (Math.Clamp(tC, TMinC, TMaxC) - TMinC) / (TMaxC - TMinC);
            double h = HueColdDeg * (1.0 - f) / 60.0; // sector 0..4
            int i = (int)Math.Floor(h);
            double frac = h - i;
            double q = 1 - frac, t = frac;
            (double r, double g, double b) = i switch
            {
                0 => (1.0, t, 0.0),
                1 => (q, 1.0, 0.0),
                2 => (0.0, 1.0, t),
                3 => (0.0, q, 1.0),
                _ => (t, 0.0, 1.0), // i == 4 only at exactly 240° → (0,0,1)
            };
            return Color.FromArgb(alpha, (int)Math.Round(r * 255), (int)Math.Round(g * 255), (int)Math.Round(b * 255));
        }
    }
}
