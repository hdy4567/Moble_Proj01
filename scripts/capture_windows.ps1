# Capture ONLY the Webots window and the docked G-map minimap (PrintWindow), composited as on screen.
# Does not capture the rest of the desktop (no other apps / browser tabs end up in evidence images).
#   powershell -File scripts\capture_windows.ps1 -Out bench_out\e2e\webots_with_minimap.png
param([Parameter(Mandatory = $true)][string]$Out)
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Drawing;
using System.Runtime.InteropServices;
public static class WinCap {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    // largest visible top-level window of a process (Process.MainWindowHandle skips OWNED windows like the minimap)
    public static IntPtr WindowOf(int pid) {
        IntPtr best = IntPtr.Zero; long area = 0;
        EnumWindows((h, l) => {
            uint p; GetWindowThreadProcessId(h, out p);
            if (p == pid && IsWindowVisible(h)) { var f = Frame(h); long a = (long)f.Width * f.Height; if (a > area) { area = a; best = h; } }
            return true; }, IntPtr.Zero);
        return best;
    }
    public static Rectangle Frame(IntPtr h) {
        RECT r; GetWindowRect(h, out r);
        return Rectangle.FromLTRB(r.L, r.T, r.R, r.B);
    }
    public static Bitmap Shot(IntPtr h) {
        var f = Frame(h);
        var bmp = new Bitmap(Math.Max(1, f.Width), Math.Max(1, f.Height));
        using (var g = Graphics.FromImage(bmp)) {
            IntPtr hdc = g.GetHdc();
            PrintWindow(h, hdc, 2); // PW_RENDERFULLCONTENT: works for OpenGL/DirectComposition windows
            g.ReleaseHdc(hdc);
        }
        return bmp;
    }
}
"@ -ReferencedAssemblies System.Drawing

$wb = Get-Process webots-bin -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
$appProc = Get-Process Moble_Proj01 -ErrorAction SilentlyContinue | Select-Object -First 1
$appH = if ($appProc) { [WinCap]::WindowOf($appProc.Id) } else { [IntPtr]::Zero }
if (-not $wb) { throw "Webots window not found" }
$wf = [WinCap]::Frame($wb.MainWindowHandle)
$canvas = [WinCap]::Shot($wb.MainWindowHandle)
$g = [System.Drawing.Graphics]::FromImage($canvas)
if ($appH -ne [IntPtr]::Zero) {
    $af = [WinCap]::Frame($appH)
    $mini = [WinCap]::Shot($appH)
    $g.DrawImage($mini, $af.Left - $wf.Left, $af.Top - $wf.Top)
    $mini.Save(($Out -replace '\.png$', '_minimap_only.png'), [System.Drawing.Imaging.ImageFormat]::Png)
    "minimap at $($af.Left - $wf.Left),$($af.Top - $wf.Top) size $($af.Width)x$($af.Height); webots $($wf.Width)x$($wf.Height)"
}
$g.Dispose()
$canvas.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$canvas.Dispose()
